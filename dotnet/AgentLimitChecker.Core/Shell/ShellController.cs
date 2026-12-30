using System.Text.Json.Nodes;
using AgentLimitChecker.Core.Notifications;
using AgentLimitChecker.Core.Providers;
using AgentLimitChecker.Core.Providers.Codex;
using AgentLimitChecker.Core.Providers.Grok;
using AgentLimitChecker.Core.Settings;

namespace AgentLimitChecker.Core.Shell;

public sealed class ShellController : IDisposable
{
    public static readonly TimeSpan LoginWatchInterval = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan LoginWatchTimeout = TimeSpan.FromMinutes(5);
    /// <summary>詳細画面を開く操作と「今すぐ更新」で Claude の CLI を続けて起動しない間隔。前回の起動の開始から数える。</summary>
    public static readonly TimeSpan ClaudeMinInterval = TimeSpan.FromSeconds(60);
    private readonly object gate = new();
    private readonly SettingsStore settings;
    private readonly ShellProviders providers;
    private readonly IShellRuntime runtime;
    private readonly ILoginLauncher launcher;
    private readonly IAutoLaunchService autoLaunch;
    private readonly Action<NotificationSnapshot> notify;
    private readonly Action disposeNotifications;
    private readonly Action<string> log;
    private readonly Dictionary<string, LoginWatch> watchers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> visibilityGenerations = new(StringComparer.Ordinal);
    private readonly string version;
    private ServiceResult? claude;
    private IReadOnlyList<AccountResult> accounts = [];
    private IReadOnlyList<CodexAccount> discoveredAccounts = [];
    private IReadOnlyList<GrokAccountResult> grokAccounts = [];
    private IReadOnlyList<GrokAccount> discoveredGrokAccounts = [];
    private HashSet<string> knownHomes = [];
    private long fetchedAt;
    private ServiceResult? lastGoodClaude;
    private long claudeFetchedAt;
    private long? lastClaudeStartAt;
    private bool claudeFetching;
    private Task? claudeTask;
    private int claudeTaskGeneration;
    private bool polling;
    private Task? refreshTask;
    private bool disposed;
    private IDisposable? pollTimer;
    private string theme = "light";

    public event Action<ShellSnapshot>? SnapshotChanged;
    public event Action? ShowDetailsRequested;

    public ShellController(SettingsStore settings, ShellProviders providers, IShellRuntime runtime,
        ILoginLauncher launcher, IAutoLaunchService autoLaunch, Action<NotificationSnapshot> notify,
        Action disposeNotifications, string version, Action<string>? log = null)
    {
        this.settings = settings; this.providers = providers; this.runtime = runtime; this.launcher = launcher;
        this.autoLaunch = autoLaunch; this.notify = notify; this.disposeNotifications = disposeNotifications;
        this.version = version; this.log = log ?? (_ => { });
    }

    public ShellSnapshot Snapshot { get { lock (gate) return BuildSnapshot(); } }

    private ShellSnapshot BuildSnapshot() => new(claude, accounts, providers.DefaultAccount(), fetchedAt,
        settings.Load(), autoLaunch.IsEnabled, polling, theme, version,
        new(watchers.ContainsKey("claude"), watchers.Keys.Where(k => k.StartsWith("codex:", StringComparison.Ordinal))
            .ToDictionary(k => k[6..], _ => true, StringComparer.Ordinal)))
        {
            DiscoveredCodexAccounts = discoveredAccounts, GrokAccounts = grokAccounts, DiscoveredGrokAccounts = discoveredGrokAccounts,
            ClaudeFetchedAt = claudeFetchedAt, IsClaudeFetching = claudeFetching, LastGoodClaude = lastGoodClaude, NowMilliseconds = runtime.NowMilliseconds
        };

    private void Publish() => SnapshotChanged?.Invoke(BuildSnapshot());

    // 起動時と周期の取得では Claude の CLI を起動しない。Claude の取得は利用者の操作を契機にする。
    public async Task StartAsync()
    {
        await RefreshProvidersAsync().ConfigureAwait(false);
        lock (gate) { if (!disposed) RestartPolling(); }
    }

    /// <summary>「今すぐ更新」。Codex と Grok に加えて Claude も取得する。Claude は独立して進み、他の反映を待たせない。</summary>
    public Task RefreshNowAsync() => Task.WhenAll(RefreshProvidersAsync(), RefreshClaudeAsync(throttled: true));

    // 取得中に呼ばれたら新しい取得は始めず、進行中の取得の完了を待って返る。
    private async Task RefreshProvidersAsync()
    {
        Task? running = null;
        TaskCompletionSource? done = null;
        AppSettings configAtStart;
        lock (gate)
        {
            if (disposed) return;
            configAtStart = settings.Load();
            if (polling) running = refreshTask;
            else
            {
                polling = true;
                done = new(TaskCreationOptions.RunContinuationsAsynchronously);
                refreshTask = done.Task;
                Publish();
            }
        }
        if (done is null)
        {
            if (running is not null) await running.ConfigureAwait(false);
            return;
        }
        try { await RunRefreshAsync(configAtStart).ConfigureAwait(false); }
        finally { done.SetResult(); }
    }

    private async Task RunRefreshAsync(AppSettings configAtStart)
    {
        try
        {
            // 探索とプロバイダの同期部分も UI スレッドから離す。
            var (discovered, grokDiscovered) = await Task.Run(() => (providers.DiscoverHomes(), providers.DiscoverGrokHomes())).ConfigureAwait(false);
            var codexTasks = discovered.Select(a => SettleAsync(configAtStart, "codex:" + a.Label,
                config => !config.HiddenCodexAccounts.Contains(a.Label), () => providers.FetchCodex(a.Home))).ToArray();
            // Grok Build は期限切れの token の更新待ちで 15 秒以上かかりうるため、Codex の反映を待たせず、
            // そろった後に別の反映として扱う。
            var grokTasks = grokDiscovered.Select(a => SettleAsync(configAtStart, "grok:" + a.Label,
                config => !config.HiddenGrokAccounts.Contains(a.Label), () => providers.FetchGrok(a.Home))).ToArray();
            await Task.WhenAll(codexTasks).ConfigureAwait(false);
            lock (gate)
            {
                if (disposed) return;
                var config = settings.Load();
                discoveredAccounts = discovered;
                var results = new List<(CodexAccount Account, ServiceResult Result)>();
                var homes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < discovered.Count; i++)
                {
                    var account = discovered[i];
                    var (result, generation) = codexTasks[i].Result;
                    if (config.HiddenCodexAccounts.Contains(account.Label))
                    {
                        StopCodex(account.Home);
                        knownHomes.Remove(account.Home);
                        continue;
                    }
                    if (result is null) continue;
                    if (generation != visibilityGenerations.GetValueOrDefault("codex:" + account.Label))
                    {
                        // 切り替えをまたいだ取得が起動した app-server は、続けて始まる取得で起動し直す。
                        StopCodex(account.Home);
                        knownHomes.Remove(account.Home);
                        continue;
                    }
                    homes.Add(account.Home);
                    results.Add((account, result));
                }
                foreach (var home in knownHomes.Except(homes)) StopCodex(home);
                knownHomes = homes;
                if (discovered.Count == 0)
                {
                    var fallback = providers.DefaultAccount();
                    if (!config.HiddenCodexAccounts.Contains(fallback.Label))
                        results.Add((fallback, new(false, Error: new("codex_home_missing",
                            "Codex のホームディレクトリが見つかりません (~/.codex*)"))));
                }
                accounts = Decorate(results);
                discoveredGrokAccounts = grokDiscovered;
                // Grok の取得が終わるまでは前回の結果を、見つからなくなったか非表示になったものを除いて残す。
                grokAccounts = grokAccounts.Where(a => !config.HiddenGrokAccounts.Contains(a.Account.Label) &&
                    grokDiscovered.Any(d => d.Id == a.Account.Id)).ToArray();
                fetchedAt = runtime.NowMilliseconds;
                // Grok の取得が残っているあいだは、取得を重ねないよう polling を保つ。
                polling = grokTasks.Length > 0;
                notify(BuildSnapshot().ToNotificationSnapshot());
                Publish();
            }
            if (grokTasks.Length == 0) return;
            await Task.WhenAll(grokTasks).ConfigureAwait(false);
            lock (gate)
            {
                if (disposed) return;
                var config = settings.Load();
                var grokResults = new List<GrokAccountResult>();
                for (var i = 0; i < grokDiscovered.Count; i++)
                {
                    var account = grokDiscovered[i];
                    var (result, generation) = grokTasks[i].Result;
                    if (config.HiddenGrokAccounts.Contains(account.Label) || result is null ||
                        generation != visibilityGenerations.GetValueOrDefault("grok:" + account.Label)) continue;
                    grokResults.Add(new(account, result, GrokHomes.AccountDisplayName(account.Label)));
                }
                grokAccounts = grokResults;
                polling = false;
                notify(BuildSnapshot().ToNotificationSnapshot());
                Publish();
            }
        }
        catch
        {
            lock (gate)
            {
                if (disposed) return;
                log("[poll] refresh failed");
                polling = false;
                Publish();
            }
        }
    }

    private async Task<(ServiceResult? Result, int Generation)> SettleAsync(AppSettings configAtStart, string key,
        Func<AppSettings, bool> isVisible, Func<Task<UsageSnapshot>> fetch)
    {
        if (!isVisible(configAtStart)) return (null, -1);
        var generation = -1;
        try
        {
            return await Task.Run<(ServiceResult?, int)>(async () =>
            {
                // プロバイダの同期部分 (app-server の起動など) を gate の外で動かすため、確認と呼び出しの間の切り替えは
                // 結果を反映するときの世代の照合と StopCodex で吸収する。
                lock (gate)
                {
                    if (disposed || !isVisible(settings.Load())) return (null, -1);
                    generation = visibilityGenerations.GetValueOrDefault(key);
                }
                return (new ServiceResult(true, await fetch().ConfigureAwait(false)), generation);
            }).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            var code = (error as ProviderException)?.Code ?? "unknown";
            log("[poll] provider failed " + code);
            return (new(false, Error: new(code, error is ProviderException ? error.Message : "利用状況の取得に失敗しました。")), generation);
        }
    }

    private IReadOnlyList<AccountResult> Decorate(IReadOnlyList<(CodexAccount Account, ServiceResult Result)> results)
    {
        var names = settings.Load().CodexAccountNames;
        var overrides = names.ToDictionary(p => p.Key, p => (object?)p.Value);
        return results.Select(r => new AccountResult(r.Account, r.Result,
            CodexHomes.AccountDisplayName(r.Account, discoveredAccounts, overrides),
            names.TryGetValue(r.Account.Label, out var custom) && custom.Length > 0 ? custom : null,
            CodexHomes.AccountDisplayName(r.Account, discoveredAccounts))).ToArray();
    }

    private void RestartPolling()
    {
        pollTimer?.Dispose();
        pollTimer = runtime.Schedule(TimeSpan.FromSeconds(settings.Load().PollingIntervalSec), RefreshProvidersAsync, repeat: true);
    }

    public void SetPollingInterval(int seconds)
    {
        if (seconds is not (30 or 60 or 120 or 300 or 600)) return;
        lock (gate)
        {
            if (disposed) return;
            settings.Save(new JsonObject { ["pollingIntervalSec"] = seconds });
            RestartPolling();
            notify(BuildSnapshot().ToNotificationSnapshot());
            Publish();
        }
    }

    public void SetAutoLaunch(bool enabled)
    {
        lock (gate)
        {
            if (disposed) return;
            if (autoLaunch.SetEnabled(enabled) && settings.Load().AutoLaunch != enabled)
                settings.Save(new JsonObject { ["autoLaunch"] = enabled });
            Publish();
        }
    }

    public void SetCheckForUpdatesOnStartup(bool enabled)
    {
        lock (gate)
        {
            if (disposed) return;
            settings.Save(new JsonObject { ["checkForUpdatesOnStartup"] = enabled });
            Publish();
        }
    }

    public void SetNtfySettings(JsonObject partial)
    {
        lock (gate)
        {
            if (disposed) return;
            var patch = new JsonObject();
            foreach (var key in new[] { "topicUrl", "accessToken", "notifyFiveHour", "notifyWeekly", "notifyResetCreditsExpiry" })
                if (partial.ContainsKey(key)) patch[key] = partial[key]?.DeepClone();
            settings.Save(new JsonObject { ["ntfy"] = patch });
            notify(BuildSnapshot().ToNotificationSnapshot());
            Publish();
        }
    }

    public void SetAccountName(string label, string name)
    {
        lock (gate)
        {
            if (disposed || accounts.All(a => a.Account.Label != label)) return;
            settings.Save(new JsonObject { ["codexAccountNames"] = new JsonObject { [label] = name } });
            accounts = Decorate(accounts.Select(a => (a.Account, a.Result)).ToArray());
            notify(BuildSnapshot().ToNotificationSnapshot());
            Publish();
        }
    }

    public Task SetClaudeVisible(bool visible)
    {
        lock (gate)
        {
            if (disposed || settings.Load().ShowClaude == visible) return Task.CompletedTask;
            settings.Save(new JsonObject { ["showClaude"] = visible });
            visibilityGenerations["claude"] = visibilityGenerations.GetValueOrDefault("claude") + 1;
            if (!visible)
            {
                claude = null;
                lastGoodClaude = null;
                claudeFetchedAt = 0;
                StopWatcher("claude");
                notify(BuildSnapshot().ToNotificationSnapshot());
            }
            Publish();
        }
        return visible ? RefreshClaudeAsync(throttled: false) : Task.CompletedTask;
    }

    // 同時に動かす取得は 1 つだけ。制限を受ける呼び出しは進行中の取得を共有する。
    // 受けない呼び出しは、自分の要求より前の世代で始まった取得の完了を待って取り直し、後の世代で始まった取得は共有する。
    private async Task RefreshClaudeAsync(bool throttled)
    {
        int requested;
        lock (gate) requested = visibilityGenerations.GetValueOrDefault("claude");
        while (true)
        {
            Task? running = null;
            var share = false;
            TaskCompletionSource? done = null;
            var generation = 0;
            lock (gate)
            {
                if (disposed || !settings.Load().ShowClaude) return;
                var now = runtime.NowMilliseconds;
                if (claudeTask is { IsCompleted: false } inFlight)
                {
                    running = inFlight;
                    share = throttled || claudeTaskGeneration >= requested;
                }
                else if (throttled && lastClaudeStartAt is { } started && now - started < ClaudeMinInterval.TotalMilliseconds) return;
                else
                {
                    done = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    claudeTask = done.Task;
                    claudeFetching = true;
                    lastClaudeStartAt = now;
                    generation = visibilityGenerations.GetValueOrDefault("claude");
                    claudeTaskGeneration = generation;
                    Publish();
                }
            }
            if (done is null)
            {
                await running!.ConfigureAwait(false);
                if (share) return;
                continue;
            }
            try { await RunClaudeFetchAsync(generation).ConfigureAwait(false); }
            finally { done.SetResult(); }
            return;
        }
    }

    private async Task RunClaudeFetchAsync(int generation)
    {
        ServiceResult result;
        try { result = new(true, await Task.Run(providers.FetchClaude).ConfigureAwait(false)); }
        catch (Exception error)
        {
            var code = (error as ProviderException)?.Code ?? "unknown";
            log("[poll] provider failed " + code);
            result = new(false, Error: new(code, error is ProviderException ? error.Message : "利用状況の取得に失敗しました。"));
        }
        lock (gate)
        {
            claudeFetching = false;
            if (disposed) return;
            if (settings.Load().ShowClaude && generation == visibilityGenerations.GetValueOrDefault("claude"))
            {
                claude = result;
                if (result.Ok) lastGoodClaude = result;
                claudeFetchedAt = runtime.NowMilliseconds;
            }
            notify(BuildSnapshot().ToNotificationSnapshot());
            Publish();
        }
    }

    public Task SetCodexAccountVisible(string label, bool visible)
    {
        Task? stale;
        lock (gate)
        {
            if (disposed || (!visible && !discoveredAccounts.Any(a => a.Label == label))) return Task.CompletedTask;
            var hidden = settings.Load().HiddenCodexAccounts.ToList();
            if (visible ? !hidden.Remove(label) : hidden.Contains(label)) return Task.CompletedTask;
            if (!visible) hidden.Add(label);
            settings.Save(new JsonObject
            {
                ["hiddenCodexAccounts"] = new JsonArray(hidden.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray())
            });
            var key = "codex:" + label;
            visibilityGenerations[key] = visibilityGenerations.GetValueOrDefault(key) + 1;
            stale = polling ? refreshTask : null;
            if (!visible)
            {
                accounts = accounts.Where(a => a.Account.Label != label).ToArray();
                foreach (var account in discoveredAccounts.Where(a => a.Label == label))
                {
                    StopWatcher("codex:" + account.Id);
                    StopCodex(account.Home);
                    knownHomes.Remove(account.Home);
                }
                notify(BuildSnapshot().ToNotificationSnapshot());
            }
            Publish();
        }
        return visible ? RefreshAfterAsync(stale) : Task.CompletedTask;
    }

    public Task SetGrokAccountVisible(string label, bool visible)
    {
        Task? stale;
        lock (gate)
        {
            if (disposed || (!visible && !discoveredGrokAccounts.Any(a => a.Label == label))) return Task.CompletedTask;
            var hidden = settings.Load().HiddenGrokAccounts.ToList();
            if (visible ? !hidden.Remove(label) : hidden.Contains(label)) return Task.CompletedTask;
            if (!visible) hidden.Add(label);
            settings.Save(new JsonObject
            {
                ["hiddenGrokAccounts"] = new JsonArray(hidden.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray())
            });
            var key = "grok:" + label;
            visibilityGenerations[key] = visibilityGenerations.GetValueOrDefault(key) + 1;
            stale = polling ? refreshTask : null;
            if (!visible)
            {
                grokAccounts = grokAccounts.Where(a => a.Account.Label != label).ToArray();
                notify(BuildSnapshot().ToNotificationSnapshot());
            }
            Publish();
        }
        return visible ? RefreshAfterAsync(stale) : Task.CompletedTask;
    }

    private async Task RefreshAfterAsync(Task? stale)
    {
        if (stale is not null) await stale.ConfigureAwait(false);
        await RefreshProvidersAsync().ConfigureAwait(false);
    }

    public void SetTheme(string value)
    {
        lock (gate) { if (!disposed) { theme = value == "dark" ? "dark" : "light"; Publish(); } }
    }

    public CodexAccount? ResolveCodexLoginAccount(string? id)
    {
        lock (gate)
        {
            var account = discoveredAccounts.FirstOrDefault(a => a.Id == id)
                ?? discoveredAccounts.FirstOrDefault(a => a.IsDefault)
                ?? providers.DefaultAccount();
            if (!settings.Load().HiddenCodexAccounts.Contains(account.Label)) return account;
            if (discoveredAccounts.Any(a => a.Id == account.Id)) return null;
            // 非表示のまま未検出の既定ホームは、既定ホームの作成を選んだときだけ開く。消えた別ホームの ID からは代わりに開かない。
            return id is null || id == account.Id ? account : null;
        }
    }

    /// <summary>詳細画面を開いたときに呼ぶ。Claude だけを取得する。</summary>
    public Task OnDetailsOpenedAsync() => RefreshClaudeAsync(throttled: true);

    public async Task<bool> OpenLoginAsync(string target, string? accountId = null)
    {
        target = target == "codex" ? "codex" : "claude";
        CodexAccount? account;
        LoginWatch watch;
        string key;
        lock (gate)
        {
            if (disposed) return false;
            account = target == "codex" ? ResolveCodexLoginAccount(accountId) : null;
            if (target == "codex" ? account is null : !settings.Load().ShowClaude) return false;
            key = account is not null ? "codex:" + account.Id : "claude";
            try { if (!launcher.Start(target, account)) return false; }
            catch { log("[login] failed to spawn"); return false; }
            StopWatcher(key);
            watch = new(account);
            watchers[key] = watch;
            Publish();
        }
        var baseline = await runtime.FileSignatureAsync(account?.AuthFile ?? providers.ClaudeCredentialsFile).ConfigureAwait(false);
        lock (gate)
        {
            if (!IsCurrent(key, watch)) return true;
            watch.Baseline = baseline;
            watch.Deadline = runtime.NowMilliseconds + (long)LoginWatchTimeout.TotalMilliseconds;
            watch.Timer = runtime.Schedule(LoginWatchInterval, () => TickLoginAsync(key, watch));
        }
        return true;
    }

    private async Task TickLoginAsync(string key, LoginWatch watch)
    {
        lock (gate) { if (!IsCurrent(key, watch)) return; }
        var signature = await runtime.FileSignatureAsync(watch.Account?.AuthFile ?? providers.ClaudeCredentialsFile).ConfigureAwait(false);
        var completed = false;
        lock (gate)
        {
            if (!IsCurrent(key, watch)) return;
            if (signature is not null && signature != watch.Baseline)
            {
                StopWatcher(key);
                log("[login] credentials updated");
                if (watch.Account is not null) StopCodex(watch.Account.Home);
                completed = true;
            }
            else if (runtime.NowMilliseconds >= watch.Deadline)
            {
                StopWatcher(key);
                log("[login] watch timed out");
            }
            else
            {
                watch.Timer?.Dispose();
                watch.Timer = runtime.Schedule(LoginWatchInterval, () => TickLoginAsync(key, watch));
            }
            Publish();
        }
        if (!completed) return;
        // ログインの完了より前に始まった取得は古い資格情報で動いているので、その結果は反映せず、完了を待ってから取り直す。
        if (watch.Account is null)
        {
            lock (gate)
            {
                visibilityGenerations["claude"] = visibilityGenerations.GetValueOrDefault("claude") + 1;
                // 別のアカウントでログインした場合に、前のアカウントのリセットを通知しない。
                lastGoodClaude = null;
            }
            await RefreshClaudeAsync(throttled: false).ConfigureAwait(false);
        }
        else
        {
            Task? stale;
            lock (gate) stale = polling ? refreshTask : null;
            await RefreshAfterAsync(stale).ConfigureAwait(false);
        }
        lock (gate) { if (!disposed) ShowDetailsRequested?.Invoke(); }
    }

    private bool IsCurrent(string key, LoginWatch watch) => !disposed && watchers.GetValueOrDefault(key) == watch;
    private void StopWatcher(string key) { if (watchers.Remove(key, out var watch)) watch.Timer?.Dispose(); }
    private void StopCodex(string? home) { try { providers.ShutdownCodex(home); } catch { log("[codex] shutdown failed"); } }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            polling = false;
            pollTimer?.Dispose();
            foreach (var key in watchers.Keys.ToArray()) StopWatcher(key);
            disposeNotifications();
            StopCodex(null);
            try { providers.ShutdownClaude(); } catch { log("[claude] shutdown failed"); }
        }
    }

    private sealed class LoginWatch(CodexAccount? account)
    {
        public CodexAccount? Account { get; } = account;
        public string? Baseline { get; set; }
        public long Deadline { get; set; }
        public IDisposable? Timer { get; set; }
    }
}
