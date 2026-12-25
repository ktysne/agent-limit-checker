using System.ComponentModel;
using System.Runtime.CompilerServices;
using AgentLimitChecker.Core.Providers;
using AgentLimitChecker.Core.Shell;

namespace AgentLimitChecker.App.ViewModels;

public sealed record MeterViewModel(string Label, string Value, string Color, double Fraction, string Reset, bool Compact);
public sealed record CreditViewModel(string Label, string Value, string Expiry = "");
public sealed record ServiceViewModel(string Title, string Subtitle, string Brand, string Target, string? AccountId,
    string LoginTooltip, bool LoggingIn, bool Loading, string LoadingText, string Caption, string ErrorTitle, string ErrorMessage,
    string ErrorHint, IReadOnlyList<MeterViewModel> Meters, IReadOnlyList<CreditViewModel> Credits)
{
    public bool HasError => ErrorTitle.Length > 0;
    // Grok Build のログインは利用者がターミナルで行い、アプリからは開かない。
    public bool ShowLogin => Target != "grok";
}

public sealed class PopoverViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public IReadOnlyList<ServiceViewModel> Services { get; private set; } = [];
    public string Footer { get; private set; } = "";
    public string DefaultLoginLabel { get; private set; } = "";
    public bool ShowDefaultLogin => DefaultLoginLabel.Length > 0;
    public bool ShowNoAccounts => Services.Count == 0;
    private bool settingsOpen;
    public bool SettingsOpen { get => settingsOpen; set { settingsOpen = value; Changed(); } }

    public void Update(ShellSnapshot snapshot, double now)
    {
        var services = new List<ServiceViewModel>();
        if (snapshot.ShowClaude)
            services.Add(Build("Claude Code", "", "#d97706", "claude", null,
                snapshot.Claude, snapshot.LoginInProgress.Claude, now, snapshot.IsClaudeFetching ? "取得中…" : "未取得", snapshot.ClaudeFetchedAt));
        if (snapshot.ShowCodexLoading)
            services.Add(Build("Codex", "", "#10a37f", "codex", null, null, false, now));
        foreach (var account in snapshot.CodexAccounts)
            services.Add(Build(account.DisplayName, string.IsNullOrEmpty(account.CustomName) ? "" : account.Account.Label,
                "#10a37f", "codex", account.Account.Id, account.Result,
                snapshot.LoginInProgress.Codex.GetValueOrDefault(account.Account.Id), now));
        foreach (var account in snapshot.GrokAccounts)
            services.Add(Build(account.DisplayName, "", "#8a8a8a", "grok", account.Account.Id, account.Result, false, now));
        Services = services;
        Footer = PopoverPresentation.Footer(snapshot.FetchedAt, snapshot.AppVersion);
        DefaultLoginLabel = snapshot.DiscoveredCodexAccounts.Count > 0 && snapshot.CanCreateDefaultCodexHome
            ? $"既定ホーム ({snapshot.CodexDefaultAccount.Label}) にログイン" : "";
        Changed(nameof(Services)); Changed(nameof(Footer)); Changed(nameof(DefaultLoginLabel)); Changed(nameof(ShowDefaultLogin));
        Changed(nameof(ShowNoAccounts));
    }

    private static ServiceViewModel Build(string title, string subtitle, string brand, string target, string? id,
        ServiceResult? result, bool loggingIn, double now, string loadingText = "取得中…", long fetchedAt = 0)
    {
        // Claude はリセット時刻を過ぎた枠の使用率を、今の値のように見せない。
        var staleAware = target == "claude";
        var meters = new List<MeterViewModel>();
        var credits = new List<CreditViewModel>();
        var errorTitle = ""; var errorMessage = ""; var hint = "";
        if (result is { Ok: false })
        {
            var reauth = loggingIn && result.Error?.Code == "claude_unauthorized";
            errorTitle = reauth ? "⟳ ログイン待機中…" : "⚠ 取得失敗";
            errorMessage = reauth ? "開いたターミナルでログインを完了してください。完了すると自動で更新します。" : result.Error?.Message ?? "原因不明";
            if (!reauth) hint = PopoverPresentation.ErrorHint(result.Error?.Code);
        }
        var usage = result is { Ok: true } ? result.Data : null;
        void AddMeter(string label, RateLimit limit, bool compact)
        {
            if (staleAware && limit.ResetsAt is { } reset && double.IsFinite(reset) && reset <= now)
            {
                meters.Add(new(label, TrayPresentation.PercentLabel(null), PopoverPresentation.Color(null), 0,
                    PopoverPresentation.ExpiredResetText, compact));
                return;
            }
            meters.Add(new(label, TrayPresentation.PercentLabel(double.IsFinite(limit.Utilization) ? limit.Utilization : null),
                PopoverPresentation.Color(limit.Utilization), PopoverPresentation.BarFraction(limit.Utilization),
                PopoverPresentation.ResetText(limit.ResetsAt, now), compact));
        }
        if (usage?.FiveHour is { } five) AddMeter("5時間", five, false);
        if (usage?.Weekly is { } weekly) AddMeter(PopoverPresentation.WeeklyLabel(weekly.Utilization, weekly.ResetsAt, now), weekly, true);
        if (usage?.Monthly is { } monthly) AddMeter("月間", monthly, true);
        foreach (var scope in usage?.WeeklyScoped ?? [])
            AddMeter(PopoverPresentation.WeeklyLabel(scope.Utilization, scope.ResetsAt, now, scope.Label), new(scope.Utilization, scope.ResetsAt), true);
        if (usage?.Credits is { } balance && (balance.Unlimited ? "無制限" : PopoverPresentation.Credit(balance.Amount, balance.Currency)) is { } value)
            credits.Add(new("クレジット残高", value));
        if (usage?.ResetCredits is { } reset)
            credits.Add(new("リセット権", $"{reset.AvailableCount} 回", reset.NextExpiresAt is { } expiry && double.IsFinite(expiry) && expiry > now
                ? $"最短 {PopoverPresentation.Local(expiry):M/d} 失効" : ""));
        var caption = target == "claude" ? usage is not null && fetchedAt > 0 ? PopoverPresentation.FetchedAtLabel(fetchedAt, now) : ""
            : usage?.Plan is { Length: > 0 } plan ? $"Plan: {plan}" : "";
        return new(title, subtitle, brand, target, id, target == "claude" ? "claude auth login を実行" : $"{title} の codex login を実行",
            loggingIn, result is null, loadingText, caption, errorTitle, errorMessage, hint, meters, credits);
    }

    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
