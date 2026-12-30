using AgentLimitChecker.Core.Notifications;
using AgentLimitChecker.Core.Providers;
using AgentLimitChecker.Core.Providers.Codex;
using AgentLimitChecker.Core.Providers.Grok;
using AgentLimitChecker.Core.Settings;

namespace AgentLimitChecker.Core.Shell;

public sealed record ShellError(string Code, string Message);
public sealed record ServiceResult(bool Ok, UsageSnapshot? Data = null, ShellError? Error = null);
public sealed record AccountResult(CodexAccount Account, ServiceResult Result, string DisplayName,
    string? CustomName, string DefaultName);
public sealed record GrokAccountResult(GrokAccount Account, ServiceResult Result, string DisplayName);
public sealed record LoginProgress(bool Claude, IReadOnlyDictionary<string, bool> Codex);
public sealed record ShellSnapshot(ServiceResult? Claude, IReadOnlyList<AccountResult> CodexAccounts,
    CodexAccount CodexDefaultAccount, long FetchedAt, AppSettings Settings, bool AutoLaunchEnabled,
    bool IsPolling, string Theme, string AppVersion, LoginProgress LoginInProgress)
{
    public bool ShowClaude => Settings.ShowClaude;
    /// <summary>Claude の結果を得た時刻。一度も得ていなければ 0。ミリ秒の UNIX 時刻。</summary>
    public long ClaudeFetchedAt { get; init; }
    public bool IsClaudeFetching { get; init; }
    /// <summary>最後に成功した Claude の結果。周期で取り直さないため、失敗してもリセット通知の予約はこの値で保つ。</summary>
    public ServiceResult? LastGoodClaude { get; init; }
    /// <summary>スナップショットを作った時刻。Claude のリセット時刻を過ぎたかの判定に使う。0 のときは過ぎたものとして扱わない。</summary>
    public long NowMilliseconds { get; init; }
    public IReadOnlyList<CodexAccount> DiscoveredCodexAccounts { get; init; } = [];
    public IReadOnlyList<GrokAccountResult> GrokAccounts { get; init; } = [];
    public IReadOnlyList<GrokAccount> DiscoveredGrokAccounts { get; init; } = [];
    public bool ShowCodexLoading => CodexAccounts.Count == 0 &&
        (DiscoveredCodexAccounts.Count == 0 ? FetchedAt == 0 :
            DiscoveredCodexAccounts.Any(a => !Settings.HiddenCodexAccounts.Contains(a.Label)));
    public bool CanCreateDefaultCodexHome => !DiscoveredCodexAccounts.Any(a => a.IsDefault);

    public NotificationSnapshot ToNotificationSnapshot() => new(
        (Claude is { Ok: false } ? LastGoodClaude ?? Claude : Claude) is { } claude ? new("claude", "Claude", claude.Ok, claude.Data) : null,
        CodexAccounts.Select(a => new NotificationServiceSnapshot(a.Account.Id, a.DisplayName, a.Result.Ok, a.Result.Data)).ToArray())
    {
        GrokAccounts = GrokAccounts.Select(a => new NotificationServiceSnapshot(a.Account.Id, a.DisplayName, a.Result.Ok, a.Result.Data)).ToArray()
    };
}

public enum TrayMenuKind { Normal, Separator, Checkbox, Radio }
public sealed record TrayMenuItem(string Label = "", string? Command = null, string? Argument = null,
    bool Enabled = true, bool Checked = false, TrayMenuKind Kind = TrayMenuKind.Normal,
    IReadOnlyList<TrayMenuItem>? Children = null);

public static class TrayPresentation
{
    public const string StartupTooltip = "Agent Limit Checker (起動中…)";
    private const string NoAccounts = "表示するアカウントがありません";
    public static double? Utilization(ServiceResult? service) => service is { Ok: true } ? service.Data?.FiveHour?.Utilization : null;
    public static bool IsExpired(double? resetsAt, long nowMilliseconds) =>
        resetsAt is { } reset && nowMilliseconds > 0 && reset <= nowMilliseconds;
    /// <summary>リセット時刻を過ぎた枠の使用率は古い値なので、null にして「--%」で表す。</summary>
    public static double? ClaudeUtilization(ShellSnapshot snapshot) =>
        snapshot.Claude is { Ok: true, Data.FiveHour: { } limit } && !IsExpired(limit.ResetsAt, snapshot.NowMilliseconds) ? limit.Utilization : null;
    public static double? CodexUtilization(ShellSnapshot snapshot)
    {
        double? worst = null;
        foreach (var account in snapshot.CodexAccounts)
        {
            var utilization = Utilization(account.Result);
            if (utilization is not null && (worst is null || utilization > worst)) worst = utilization;
        }
        return worst;
    }
    public static string PercentLabel(double? utilization) => utilization is null || double.IsNaN(utilization.Value)
        ? "--%" : utilization > 1 ? "100%+" : $"{Math.Floor(Math.Max(0, utilization.Value) * 100 + .5)}%";
    public static string ErrorSummary(ShellError? error) => error?.Code switch
    {
        "claude_unauthorized" or "codex_rpc_error" or "codex_home_missing" => "login required",
        "grok_unauthorized" => "login required",
        "claude_cli_missing" or "codex_cli_missing" or "grok_cli_missing" => "CLI missing",
        "codex_timeout" or "grok_timeout" => "timeout",
        "claude_usage_not_local" => "stopped",
        _ => "error"
    };
    /// <summary>Grok Build は 5 時間枠が無いので、週次、無ければ月次の枠を使う。</summary>
    public static RateLimit? GrokLimit(ServiceResult? service) => service is { Ok: true } ? service.Data?.Weekly ?? service.Data?.Monthly : null;
    public static string GrokStatusLabel(GrokAccountResult account) =>
        $"{account.DisplayName}: {(!account.Result.Ok ? ErrorSummary(account.Result.Error) : PercentLabel(GrokLimit(account.Result)?.Utilization))}";
    public static string ServiceStatusLabel(string name, ServiceResult? service) =>
        $"{name}: {(service is null ? "取得中" : !service.Ok ? ErrorSummary(service.Error) : PercentLabel(Utilization(service)))}";
    // Claude は利用者の操作まで取得しないため、結果が無いときは取得中か未取得かを分ける。
    public static string ClaudeStatusLabel(ShellSnapshot snapshot) =>
        $"Claude: {(snapshot.Claude is null ? ClaudePending(snapshot) : !snapshot.Claude.Ok ? ErrorSummary(snapshot.Claude.Error) : PercentLabel(ClaudeUtilization(snapshot)))}";
    private static string ClaudePending(ShellSnapshot snapshot) => snapshot.IsClaudeFetching ? "取得中" : "未取得";

    public static string Tooltip(ShellSnapshot snapshot)
    {
        var lines = new List<string> { "Agent Limit Checker" };
        if (snapshot.ShowClaude) lines.Add(ClaudeStatusLabel(snapshot));
        if (snapshot.ShowCodexLoading) lines.Add(ServiceStatusLabel("Codex", null));
        lines.AddRange(snapshot.CodexAccounts.Select(a => ServiceStatusLabel(a.DisplayName, a.Result)));
        lines.AddRange(snapshot.GrokAccounts.Select(GrokStatusLabel));
        if (lines.Count == 1) lines.Add(NoAccounts);
        var value = string.Join('\n', lines);
        if (value.Length <= 127) return value;
        var length = char.IsHighSurrogate(value[125]) ? 125 : 126;
        return value[..length] + "…";
    }

    public static TrayMenuItem UsageMenuItem(string name, ServiceResult? service) => new(
        ($"{name} 5h:").PadRight(11) + (service is { Ok: false } ? ErrorSummary(service.Error) : PercentLabel(Utilization(service))), Enabled: false);

    public static TrayMenuItem ClaudeMenuItem(ShellSnapshot snapshot) => new(
        "Claude 5h:".PadRight(11) + (snapshot.Claude is null ? ClaudePending(snapshot) : !snapshot.Claude.Ok
            ? ErrorSummary(snapshot.Claude.Error) : PercentLabel(ClaudeUtilization(snapshot))), Enabled: false);

    public static TrayMenuItem GrokMenuItem(GrokAccountResult account)
    {
        var failed = !account.Result.Ok || account.Result.Data == null;
        var monthly = account.Result.Data is { Weekly: null, Monthly: not null };
        var heading = failed ? $"{account.DisplayName}:" : $"{account.DisplayName} {(monthly ? "月" : "週")}:";
        // 表示名が長くて桁合わせの幅を超えても、値との間に空白を 1 つ残す。
        return new(heading.PadRight(Math.Max(11, heading.Length + 1)) +
            (account.Result.Ok ? PercentLabel(GrokLimit(account.Result)?.Utilization) : ErrorSummary(account.Result.Error)), Enabled: false);
    }

    public static IReadOnlyList<TrayMenuItem> Menu(ShellSnapshot snapshot)
    {
        var accounts = snapshot.CodexAccounts;
        var targets = CodexHomes.CodexLoginTargets(accounts.Select(a => a.Account with { DisplayName = a.DisplayName }).ToArray(),
            snapshot.CanCreateDefaultCodexHome ? snapshot.CodexDefaultAccount : null);
        var items = new List<TrayMenuItem>();
        if (snapshot.ShowClaude) items.Add(ClaudeMenuItem(snapshot));
        if (snapshot.ShowCodexLoading) items.Add(UsageMenuItem("Codex", null));
        items.AddRange(accounts.Select(a => UsageMenuItem(a.DisplayName, a.Result)));
        items.AddRange(snapshot.GrokAccounts.Select(GrokMenuItem));
        if (items.Count == 0) items.Add(new(NoAccounts, Enabled: false));
        items.AddRange([
            new(Kind: TrayMenuKind.Separator), new("詳細を表示", "details"), new("今すぐ更新", "refresh")]);
        if (snapshot.ShowClaude || targets.Count > 0) items.Add(new(Kind: TrayMenuKind.Separator));
        if (snapshot.ShowClaude) items.Add(new("claude auth login (新しいターミナルで実行)", "claude-login"));
        items.AddRange(targets.Select(a => new TrayMenuItem(targets.Count <= 1 && snapshot.DiscoveredCodexAccounts.Count <= 1 &&
            !(snapshot.CanCreateDefaultCodexHome && snapshot.Settings.HiddenCodexAccounts.Contains(a.Label))
            ? "codex login (新しいターミナルで実行)"
            : accounts.All(found => found.Account.Id != a.Id) ? $"codex login {a.Label} (既定ホームを作成)"
            : $"codex login {a.DisplayName} (新しいターミナルで実行)", "codex-login", a.Id)));
        items.AddRange([
            new(Kind: TrayMenuKind.Separator),
            new("ログイン時に自動起動", "auto-launch", Checked: snapshot.AutoLaunchEnabled, Kind: TrayMenuKind.Checkbox),
            new("更新間隔 (Codex・Grok)", Children: new[] { (30, "30秒"), (60, "1分"), (120, "2分"), (300, "5分"), (600, "10分") }
                .Select(p => new TrayMenuItem(p.Item2, "interval", p.Item1.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Checked: snapshot.Settings.PollingIntervalSec == p.Item1, Kind: TrayMenuKind.Radio)).ToArray()),
            new(Kind: TrayMenuKind.Separator), new("終了", "quit")]);
        return items;
    }
}
