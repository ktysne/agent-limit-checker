using System.Text.Json.Nodes;
using AgentLimitChecker.Core.Notifications;
using AgentLimitChecker.Core.Providers;
using AgentLimitChecker.Core.Providers.Codex;
using AgentLimitChecker.Core.Shell;

namespace AgentLimitChecker.Tests;

// Claude は利用者の操作を契機にだけ取得する。契機、60 秒の制限、進行中の共有、世代の照合、表示を確かめる。
public sealed partial class ShellControllerTests
{
    private const long Minute = 60_000;
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);

    // 取得の開始を数え、結果を返す時機をテストが決める偽の Claude。結果の使用率は取得の通し番号 / 10 になる。
    private sealed class ClaudeProbe
    {
        private readonly object gate = new();
        private readonly List<(int Id, TaskCompletionSource<UsageSnapshot> Source)> pending = [];
        public int Started { get; private set; }
        public int InFlight { get; private set; }
        public int MaxInFlight { get; private set; }
        public bool Manual { get; set; } = true;
        public Func<int, Exception?>? FailWith { get; set; }
        public int Epoch { get; set; }

        public Task<UsageSnapshot> Fetch()
        {
            int id;
            lock (gate)
            {
                id = ++Started;
                InFlight++;
                MaxInFlight = Math.Max(MaxInFlight, InFlight);
            }
            if (FailWith?.Invoke(id) is { } failure) { lock (gate) InFlight--; return Task.FromException<UsageSnapshot>(failure); }
            if (!Manual) { lock (gate) InFlight--; return Task.FromResult(Usage(id / 10d)); }
            var source = new TaskCompletionSource<UsageSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate) pending.Add((id, source));
            return source.Task;
        }

        public int PendingCount { get { lock (gate) return pending.Count; } }

        public void CompleteOldest(UsageSnapshot? usage = null)
        {
            (int Id, TaskCompletionSource<UsageSnapshot> Source) entry;
            lock (gate)
            {
                entry = pending[0];
                pending.RemoveAt(0);
                InFlight--;
            }
            entry.Source.SetResult(usage ?? Usage(entry.Id / 10d));
        }

        public async Task WaitStartedAsync(int count)
        {
            var deadline = DateTime.UtcNow + Soon;
            while (true)
            {
                lock (gate) if (Started >= count) return;
                if (DateTime.UtcNow > deadline) Assert.Fail($"Claude の取得が {count} 回始まらない (現在 {Started})");
                await Task.Delay(1);
            }
        }
    }

    private static async Task WaitUntil(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + Soon;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail(because);
            await Task.Delay(1);
        }
    }

    private static ClaudeProbe ClaudeProbeFor(Harness h, bool manual)
    {
        var probe = new ClaudeProbe { Manual = manual };
        h.ClaudeFetch = probe.Fetch;
        return probe;
    }

    [Fact]
    public async Task 起動と周期の取得ではClaudeのCLIを起動せず_CodexとGrokだけを取得する()
    {
        using var h = new Harness();
        h.GrokHomes = [GrokHome(".grok")];
        var probe = ClaudeProbeFor(h, manual: false);
        var codex = 0;
        var grok = 0;
        h.CodexFetch = _ => { Interlocked.Increment(ref codex); return Task.FromResult(Usage()); };
        h.GrokFetch = _ => { Interlocked.Increment(ref grok); return Task.FromResult(GrokUsage(.3)); };

        await h.Controller.StartAsync();
        for (var i = 0; i < 5; i++)
        {
            h.Runtime.NowMilliseconds += 10 * Minute;
            await h.Runtime.Timers[0].FireAsync();
        }

        Assert.Equal(0, probe.Started);
        Assert.Equal(6, codex);
        Assert.Equal(6, grok);
        Assert.Null(h.Controller.Snapshot.Claude);
        Assert.Equal(0, h.Controller.Snapshot.ClaudeFetchedAt);
        Assert.False(h.Controller.Snapshot.IsClaudeFetching);
    }

    [Fact]
    public async Task 周期の取得は保持しているClaudeの結果と取得時刻と通知の内容を変えない()
    {
        using var h = new Harness();
        var probe = ClaudeProbeFor(h, manual: false);
        await h.Controller.StartAsync();
        await h.Controller.OnDetailsOpenedAsync();
        var held = h.Controller.Snapshot;

        for (var i = 0; i < 3; i++)
        {
            h.Runtime.NowMilliseconds += 10 * Minute;
            await h.Runtime.Timers[0].FireAsync();
        }

        var after = h.Controller.Snapshot;
        Assert.Equal(1, probe.Started);
        Assert.Same(held.Claude, after.Claude);
        Assert.Equal(held.ClaudeFetchedAt, after.ClaudeFetchedAt);
        Assert.Equal(.1, h.Notifications[^1].Claude!.Usage!.FiveHour!.Utilization);
        Assert.Equal(held.Claude!.Data!.FiveHour!.ResetsAt, h.Notifications[^1].Claude!.Usage!.FiveHour!.ResetsAt);
    }

    [Fact]
    public async Task 詳細画面を開くとClaudeだけを取得する()
    {
        using var h = new Harness();
        h.GrokHomes = [GrokHome(".grok")];
        var probe = ClaudeProbeFor(h, manual: false);
        var others = 0;
        h.CodexFetch = _ => { Interlocked.Increment(ref others); return Task.FromResult(Usage()); };
        h.GrokFetch = _ => { Interlocked.Increment(ref others); return Task.FromResult(GrokUsage(.3)); };

        await h.Controller.OnDetailsOpenedAsync();

        Assert.Equal(1, probe.Started);
        Assert.Equal(0, others);
        Assert.True(h.Controller.Snapshot.Claude!.Ok);
    }

    [Fact]
    public async Task 今すぐ更新はClaudeとCodexとGrokを一緒に取得する()
    {
        using var h = new Harness();
        h.GrokHomes = [GrokHome(".grok")];
        var probe = ClaudeProbeFor(h, manual: false);
        var codex = 0;
        var grok = 0;
        h.CodexFetch = _ => { Interlocked.Increment(ref codex); return Task.FromResult(Usage()); };
        h.GrokFetch = _ => { Interlocked.Increment(ref grok); return Task.FromResult(GrokUsage(.3)); };

        await h.Controller.RefreshNowAsync();

        Assert.Equal((1, 1, 1), (probe.Started, codex, grok));
        Assert.True(h.Controller.Snapshot.Claude!.Ok);
        Assert.Single(h.Controller.Snapshot.CodexAccounts);
        Assert.Single(h.Controller.Snapshot.GrokAccounts);
    }

    [Theory]
    [InlineData(false, 0, false)]
    [InlineData(false, 59_000, false)]
    [InlineData(false, 59_999, false)]
    [InlineData(false, 60_000, true)]
    [InlineData(false, 61_000, true)]
    [InlineData(true, 0, false)]
    [InlineData(true, 59_000, false)]
    [InlineData(true, 59_999, false)]
    [InlineData(true, 60_000, true)]
    [InlineData(true, 61_000, true)]
    public async Task 詳細画面と今すぐ更新は前回の起動から60秒が過ぎるまでCLIを起動しない(bool viaRefresh, long elapsedMs, bool starts)
    {
        using var h = new Harness();
        var probe = ClaudeProbeFor(h, manual: false);
        await h.Controller.OnDetailsOpenedAsync();
        var first = h.Controller.Snapshot.Claude;
        h.Runtime.NowMilliseconds += elapsedMs;

        await (viaRefresh ? h.Controller.RefreshNowAsync() : h.Controller.OnDetailsOpenedAsync());

        Assert.Equal(starts ? 2 : 1, probe.Started);
        if (!starts) Assert.Same(first, h.Controller.Snapshot.Claude);
    }

    [Fact]
    public async Task 前回の取得が失敗でも60秒以内は起動せず_失敗の結果をそのまま使う()
    {
        using var h = new Harness();
        var probe = ClaudeProbeFor(h, manual: false);
        probe.FailWith = id => id == 1 ? new ProviderException("claude_cli_error", "failed") : null;
        await h.Controller.OnDetailsOpenedAsync();
        h.Runtime.NowMilliseconds += 59_000;

        await h.Controller.OnDetailsOpenedAsync();

        Assert.Equal(1, probe.Started);
        Assert.Equal("claude_cli_error", h.Controller.Snapshot.Claude!.Error!.Code);

        h.Runtime.NowMilliseconds += 1_000;
        await h.Controller.OnDetailsOpenedAsync();

        Assert.Equal(2, probe.Started);
        Assert.True(h.Controller.Snapshot.Claude!.Ok);
    }

    [Fact]
    public async Task 制限の60秒は前回の起動の開始から数え_完了からは数えない()
    {
        using var h = new Harness();
        var probe = ClaudeProbeFor(h, manual: true);
        var open = h.Controller.OnDetailsOpenedAsync();
        await probe.WaitStartedAsync(1);
        h.Runtime.NowMilliseconds += 50_000;
        probe.CompleteOldest();
        await open.WaitAsync(Soon);

        h.Runtime.NowMilliseconds += 9_999;
        await h.Controller.OnDetailsOpenedAsync();
        Assert.Equal(1, probe.Started);

        h.Runtime.NowMilliseconds += 1;
        var again = h.Controller.OnDetailsOpenedAsync();
        await probe.WaitStartedAsync(2);
        probe.CompleteOldest();
        await again.WaitAsync(Soon);
        Assert.Equal(2, probe.Started);
    }

    [Fact]
    public async Task 取得中の詳細画面と今すぐ更新は進行中の取得を共有し_60秒を過ぎても重ねて起動しない()
    {
        using var h = new Harness();
        var probe = ClaudeProbeFor(h, manual: true);
        var first = h.Controller.OnDetailsOpenedAsync();
        await probe.WaitStartedAsync(1);

        var second = h.Controller.OnDetailsOpenedAsync();
        var refresh = h.Controller.RefreshNowAsync();
        h.Runtime.NowMilliseconds += 5 * Minute;
        var third = h.Controller.OnDetailsOpenedAsync();
        await Task.Delay(20);

        Assert.Equal(1, probe.Started);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.False(third.IsCompleted);
        Assert.True(h.Controller.Snapshot.IsClaudeFetching);

        probe.CompleteOldest();
        await Task.WhenAll(first, second, refresh, third).WaitAsync(Soon);

        Assert.Equal(1, probe.Started);
        Assert.False(h.Controller.Snapshot.IsClaudeFetching);
        Assert.Equal(.1, h.Controller.Snapshot.Claude!.Data!.FiveHour!.Utilization);
    }

    [Fact]
    public async Task 取得の時刻は結果を得たときの時刻で_非表示にすると消える()
    {
        using var h = new Harness();
        var probe = ClaudeProbeFor(h, manual: true);
        Assert.Equal(0, h.Controller.Snapshot.ClaudeFetchedAt);
        var open = h.Controller.OnDetailsOpenedAsync();
        await probe.WaitStartedAsync(1);
        h.Runtime.NowMilliseconds += 5_000;
        probe.CompleteOldest();
        await open.WaitAsync(Soon);

        Assert.Equal(1_005_000, h.Controller.Snapshot.ClaudeFetchedAt);

        await h.Controller.SetClaudeVisible(false);

        Assert.Equal(0, h.Controller.Snapshot.ClaudeFetchedAt);
        Assert.Null(h.Controller.Snapshot.Claude);
    }

    [Fact]
    public async Task 表示をオフからオンにしたときは60秒以内でも取得し_その起動も次の制限の起点になる()
    {
        using var h = new Harness();
        var probe = ClaudeProbeFor(h, manual: false);
        await h.Controller.OnDetailsOpenedAsync();
        await h.Controller.SetClaudeVisible(false);
        h.Runtime.NowMilliseconds += 1_000;

        await h.Controller.SetClaudeVisible(true);

        Assert.Equal(2, probe.Started);
        Assert.True(h.Controller.Snapshot.Claude!.Ok);
        h.Runtime.NowMilliseconds += 59_000;
        await h.Controller.OnDetailsOpenedAsync();
        Assert.Equal(2, probe.Started);
        h.Runtime.NowMilliseconds += 1_000;
        await h.Controller.OnDetailsOpenedAsync();
        Assert.Equal(3, probe.Started);
    }

    [Fact]
    public async Task 取得中に非表示にした結果は反映せず_再表示は完了を待ってから取り直す()
    {
        using var h = new Harness();
        var probe = ClaudeProbeFor(h, manual: true);
        var open = h.Controller.OnDetailsOpenedAsync();
        await probe.WaitStartedAsync(1);

        await h.Controller.SetClaudeVisible(false);
        var show = h.Controller.SetClaudeVisible(true);
        await Task.Delay(20);
        Assert.Equal(1, probe.Started);
        probe.CompleteOldest();
        await open.WaitAsync(Soon);
        await probe.WaitStartedAsync(2);

        Assert.Null(h.Controller.Snapshot.Claude);
        Assert.Null(h.Notifications[^1].Claude);
        probe.CompleteOldest();
        await show.WaitAsync(Soon);
        Assert.Equal(.2, h.Controller.Snapshot.Claude!.Data!.FiveHour!.Utilization);
        Assert.Equal(1, probe.MaxInFlight);
    }

    [Fact]
    public async Task 取得中に非表示にして終わるまで戻さなければ結果は反映されない()
    {
        using var h = new Harness();
        var probe = ClaudeProbeFor(h, manual: true);
        var open = h.Controller.OnDetailsOpenedAsync();
        await probe.WaitStartedAsync(1);

        await h.Controller.SetClaudeVisible(false);
        probe.CompleteOldest();
        await open.WaitAsync(Soon);

        Assert.Null(h.Controller.Snapshot.Claude);
        Assert.Equal(0, h.Controller.Snapshot.ClaudeFetchedAt);
        Assert.Null(h.Notifications[^1].Claude);
    }

    [Fact]
    public async Task ログインの完了は60秒以内でも取り直し_進行中の取得の結果は反映せず完了後に詳細を要求する()
    {
        using var h = new Harness();
        var probe = ClaudeProbeFor(h, manual: true);
        var open = h.Controller.OnDetailsOpenedAsync();
        await probe.WaitStartedAsync(1);
        Assert.True(await h.Controller.OpenLoginAsync("claude"));
        var details = new List<int>();
        h.Controller.ShowDetailsRequested += () => details.Add(probe.Started);
        h.Runtime.Signature = "changed";

        var tick = h.Runtime.Timers[^1].FireAsync();
        await Task.Delay(20);
        Assert.False(tick.IsCompleted);
        probe.CompleteOldest();
        await open.WaitAsync(Soon);
        await probe.WaitStartedAsync(2);

        Assert.Null(h.Controller.Snapshot.Claude);
        probe.CompleteOldest();
        await tick.WaitAsync(Soon);

        Assert.Equal(.2, h.Controller.Snapshot.Claude!.Data!.FiveHour!.Utilization);
        Assert.Equal([2], details);
        Assert.False(h.Controller.Snapshot.LoginInProgress.Claude);
        Assert.Equal(1, probe.MaxInFlight);
    }

    [Fact]
    public async Task Claudeのログインの完了ではCodexとGrokを取得しない()
    {
        using var h = new Harness();
        h.GrokHomes = [GrokHome(".grok")];
        var probe = ClaudeProbeFor(h, manual: false);
        var others = 0;
        h.CodexFetch = _ => { Interlocked.Increment(ref others); return Task.FromResult(Usage()); };
        h.GrokFetch = _ => { Interlocked.Increment(ref others); return Task.FromResult(GrokUsage(.3)); };
        await h.Controller.OpenLoginAsync("claude");
        h.Runtime.Signature = "changed";

        await h.Runtime.Timers[^1].FireAsync();

        Assert.Equal(1, probe.Started);
        Assert.Equal(0, others);
    }

    [Fact]
    public async Task ログインは利用者が押したときだけ始まり_詳細画面を開いても自動では始まらない()
    {
        using var h = new Harness();
        ClaudeProbeFor(h, manual: false).FailWith = _ => new ProviderException("claude_unauthorized", "not logged in");

        for (var i = 0; i < 3; i++)
        {
            await h.Controller.OnDetailsOpenedAsync();
            await h.Controller.RefreshNowAsync();
            h.Runtime.NowMilliseconds += 60 * Minute;
        }

        Assert.Equal("claude_unauthorized", h.Controller.Snapshot.Claude!.Error!.Code);
        Assert.Empty(h.Launcher.Starts);
        Assert.False(h.Controller.Snapshot.LoginInProgress.Claude);

        Assert.True(await h.Controller.OpenLoginAsync("claude"));

        Assert.Equal([("claude", (CodexAccount?)null)], h.Launcher.Starts);
        Assert.True(h.Controller.Snapshot.LoginInProgress.Claude);
    }

    [Fact]
    public async Task 非表示のClaudeは詳細画面でも今すぐ更新でも取得しない()
    {
        using var h = new Harness();
        var probe = ClaudeProbeFor(h, manual: false);
        await h.Controller.SetClaudeVisible(false);

        await h.Controller.OnDetailsOpenedAsync();
        await h.Controller.RefreshNowAsync();

        Assert.Equal(0, probe.Started);
    }

    [Fact]
    public async Task 周期のCodexの取得が進行中でも詳細画面のClaudeの取得は完了を待たずに反映される()
    {
        using var h = new Harness();
        var probe = ClaudeProbeFor(h, manual: false);
        await h.Controller.StartAsync();
        var codex = new TaskCompletionSource<UsageSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.CodexFetch = _ => { started.TrySetResult(); return codex.Task; };
        var periodic = h.Runtime.Timers[0].FireAsync();
        await started.Task.WaitAsync(Soon);

        await h.Controller.OnDetailsOpenedAsync().WaitAsync(Soon);

        Assert.True(h.Controller.Snapshot.IsPolling);
        Assert.True(h.Controller.Snapshot.Claude!.Ok);
        Assert.False(periodic.IsCompleted);
        codex.SetResult(Usage(.9));
        await periodic.WaitAsync(Soon);
        Assert.Equal(.9, Assert.Single(h.Controller.Snapshot.CodexAccounts).Result.Data!.FiveHour!.Utilization);
        Assert.Equal(1, probe.Started);
    }

    [Fact]
    public async Task Claudeの取得が進行中でも周期のCodexとGrokの反映は遅れない()
    {
        using var h = new Harness();
        h.GrokHomes = [GrokHome(".grok")];
        var probe = ClaudeProbeFor(h, manual: true);
        await h.Controller.StartAsync();
        var open = h.Controller.OnDetailsOpenedAsync();
        await probe.WaitStartedAsync(1);
        h.CodexFetch = _ => Task.FromResult(Usage(.7));

        await h.Runtime.Timers[0].FireAsync().WaitAsync(Soon);

        Assert.True(h.Controller.Snapshot.IsClaudeFetching);
        Assert.Null(h.Controller.Snapshot.Claude);
        Assert.Equal(.7, Assert.Single(h.Controller.Snapshot.CodexAccounts).Result.Data!.FiveHour!.Utilization);
        Assert.Single(h.Controller.Snapshot.GrokAccounts);
        probe.CompleteOldest();
        await open.WaitAsync(Soon);
        Assert.Equal(.7, Assert.Single(h.Controller.Snapshot.CodexAccounts).Result.Data!.FiveHour!.Utilization);
    }

    [Fact]
    public async Task 破棄した後はClaudeの結果を反映せず_実行中の取得を終了させる()
    {
        using var h = new Harness();
        var probe = ClaudeProbeFor(h, manual: true);
        var open = h.Controller.OnDetailsOpenedAsync();
        await probe.WaitStartedAsync(1);
        var published = h.Notifications.Count;

        h.Controller.Dispose();
        probe.CompleteOldest();
        await open.WaitAsync(Soon);

        Assert.Equal(1, h.ClaudeShutdowns);
        Assert.Null(h.Controller.Snapshot.Claude);
        Assert.Equal(published, h.Notifications.Count);
    }

    [Fact]
    public async Task 期限を過ぎた枠は表示だけ古い値を隠し_保持している結果と通知の内容は変えない()
    {
        using var h = new Harness();
        ClaudeProbeFor(h, manual: false);
        h.ClaudeFetch = () => Task.FromResult(new UsageSnapshot(new(.5, 1_030_000), new(.2, 1_900_000), [], null, null, null));
        await h.Controller.StartAsync();
        await h.Controller.OnDetailsOpenedAsync();
        Assert.Equal(.5, TrayPresentation.ClaudeUtilization(h.Controller.Snapshot));

        h.Runtime.NowMilliseconds = 1_030_000;
        await h.Runtime.Timers[0].FireAsync();

        var snapshot = h.Controller.Snapshot;
        Assert.Null(TrayPresentation.ClaudeUtilization(snapshot));
        Assert.Contains("Claude: --%", TrayPresentation.Tooltip(snapshot));
        Assert.Equal("Claude 5h: --%", TrayPresentation.Menu(snapshot)[0].Label);
        Assert.Equal(.5, snapshot.Claude!.Data!.FiveHour!.Utilization);
        Assert.Equal(1_030_000, h.Notifications[^1].Claude!.Usage!.FiveHour!.ResetsAt);
        Assert.Equal(1_030_000, snapshot.NowMilliseconds);
    }

    [Fact]
    public async Task 取得に成功した後の失敗ではリセット通知の予約を消さず_非表示にしたら消す()
    {
        NtfyResetNotifier? notifier = null;
        using var h = new Harness(snapshot => notifier!.Update(snapshot));
        var timers = new List<NotifierTimer>();
        notifier = new NtfyResetNotifier(() => h.Settings.Load(), (_, _, _) => Task.FromResult(new NtfySendResult(null, null)),
            () => h.Runtime.NowMilliseconds, (callback, delay) => { var timer = new NotifierTimer(callback, delay); timers.Add(timer); return timer; },
            _ => { }, _ => { }, _ => { });
        using var notifierLifetime = notifier;
        h.Controller.SetNtfySettings(new JsonObject { ["topicUrl"] = "https://ntfy.sh/test", ["notifyFiveHour"] = true });
        var resetAt = h.Runtime.NowMilliseconds + 10 * Minute;
        h.ClaudeFetch = () => Task.FromResult(new UsageSnapshot(new(.5, resetAt), null, [], null, null, null));
        h.CodexFetch = _ => Task.FromResult(new UsageSnapshot(null, null, [], null, null, null));
        await h.Controller.StartAsync();
        await h.Controller.OnDetailsOpenedAsync();
        Assert.Single(timers, t => t.IsActive);

        h.Runtime.NowMilliseconds += Minute;
        h.ClaudeFetch = () => Task.FromException<UsageSnapshot>(new ProviderException("claude_cli_error", "failed"));
        await h.Controller.OnDetailsOpenedAsync();

        Assert.False(h.Controller.Snapshot.Claude!.Ok);
        Assert.Single(timers, t => t.IsActive);

        await h.Controller.SetClaudeVisible(false);
        Assert.DoesNotContain(timers, t => t.IsActive);
    }

    [Fact]
    public async Task 周期の反映で同じリセット時刻が繰り返し渡っても通知を二重に送らず予約も消さない()
    {
        NtfyResetNotifier? notifier = null;
        using var h = new Harness(snapshot => notifier!.Update(snapshot));
        var timers = new List<NotifierTimer>();
        var sent = new List<NtfyMessage>();
        notifier = new NtfyResetNotifier(() => h.Settings.Load(), (_, message, _) => { sent.Add(message); return Task.FromResult(new NtfySendResult(null, null)); },
            () => h.Runtime.NowMilliseconds, (callback, delay) => { var timer = new NotifierTimer(callback, delay); timers.Add(timer); return timer; },
            _ => { }, _ => { }, _ => { });
        using var notifierLifetime = notifier;
        h.Controller.SetNtfySettings(new JsonObject { ["topicUrl"] = "https://ntfy.sh/test", ["notifyFiveHour"] = true });
        var resetAt = h.Runtime.NowMilliseconds + Minute;
        h.ClaudeFetch = () => Task.FromResult(new UsageSnapshot(new(.5, resetAt), null, [], null, null, null));
        h.CodexFetch = _ => Task.FromResult(new UsageSnapshot(null, null, [], null, null, null));
        await h.Controller.StartAsync();
        await h.Controller.OnDetailsOpenedAsync();
        var scheduled = Assert.Single(timers, t => t.IsActive);

        for (var i = 0; i < 4; i++) await h.Runtime.Timers[0].FireAsync();

        Assert.Same(scheduled, Assert.Single(timers, t => t.IsActive));
        Assert.Empty(sent);

        h.Runtime.NowMilliseconds = resetAt;
        scheduled.Run();
        for (var i = 0; i < 4; i++) await h.Runtime.Timers[0].FireAsync();
        await WaitUntil(() => sent.Count == 1, "リセット通知が送られない");
        await Task.Delay(20);

        Assert.Single(sent);
        Assert.DoesNotContain(timers, t => t.IsActive);
    }

    // 操作の順序と到着順を固定の種から変え、1 手ごとに「同時に 1 つ」「非表示なら空」「古い世代を反映しない」
    // 「同じ世代の連続した起動は 60 秒以上離れる」を確かめる。
    [Theory]
    [InlineData(20261225)]
    [InlineData(1)]
    [InlineData(7777)]
    [InlineData(314159)]
    public async Task 操作の順序を変えてもClaudeの取得の不変条件が保たれる(int seed)
    {
        var random = new Random(seed);
        for (var round = 0; round < 3; round++)
        {
            using var h = new Harness();
            var probe = ClaudeProbeFor(h, manual: true);
            await h.Controller.StartAsync();
            var visible = true;
            var loginSerial = 0;
            var tasks = new List<Task>();
            var trace = new List<string>();
            ServiceResult? reflected = null;
            // 取得の開始はコントローラーが公開した時刻と、そのときの世代で記録する。
            var starts = new List<(long At, int Epoch)>();
            var fetching = false;
            h.Controller.SnapshotChanged += snapshot =>
            {
                if (snapshot.IsClaudeFetching && !fetching) lock (starts) starts.Add((snapshot.NowMilliseconds, probe.Epoch));
                fetching = snapshot.IsClaudeFetching;
            };

            for (var step = 0; step < 30; step++)
            {
                var op = random.Next(9);
                trace.Add($"{step}:op{op}(vis={visible},pend={probe.PendingCount},ep={probe.Epoch},t={h.Runtime.NowMilliseconds - 1_000_000})");
                switch (op)
                {
                    case 0: tasks.Add(h.Controller.OnDetailsOpenedAsync()); break;
                    case 1: tasks.Add(h.Controller.RefreshNowAsync()); break;
                    case 2 when visible: probe.Epoch++; visible = false; tasks.Add(h.Controller.SetClaudeVisible(false)); break;
                    case 3 when !visible: probe.Epoch++; visible = true; tasks.Add(h.Controller.SetClaudeVisible(true)); break;
                    case 4 when visible:
                        h.Runtime.Signature = "baseline-" + loginSerial;
                        if (await h.Controller.OpenLoginAsync("claude"))
                        {
                            probe.Epoch++;
                            h.Runtime.Signature = "changed-" + ++loginSerial;
                            tasks.Add(h.Runtime.Timers[^1].FireAsync());
                        }
                        break;
                    case 5 or 6 when probe.PendingCount > 0: probe.CompleteOldest(); break;
                    case 7: h.Runtime.NowMilliseconds += new[] { 1_000L, 30_000, 59_000, 60_000, 61_000 }[random.Next(5)]; break;
                    case 8: tasks.Add(h.Runtime.Timers[0].FireAsync()); break;
                }
                await WaitUntil(() => h.Controller.Snapshot.IsClaudeFetching == (probe.InFlight > 0), "取得中の表示と実際の取得が食い違う");
                await Task.Delay(1);

                var snapshot = h.Controller.Snapshot;
                Assert.True(probe.MaxInFlight <= 1, $"seed {seed} round {round} step {step}: Claude の取得が重なった");
                if (!visible) Assert.Null(snapshot.Claude);
                // 反映された時点の世代と同じ世代で始めた取得の結果だけが、新しく反映される。
                if (!ReferenceEquals(snapshot.Claude, reflected) && snapshot.Claude?.Data?.FiveHour is { } five)
                {
                    var id = (int)Math.Round(five.Utilization * 10);
                    (long At, int Epoch) fetch;
                    lock (starts) fetch = starts[id - 1];
                    Assert.True(fetch.Epoch == probe.Epoch, $"seed {seed} round {round} step {step}: 古い世代の取得 {id} が反映された {string.Join(' ', trace)}");
                }
                reflected = snapshot.Claude;
            }

            var drainDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (probe.PendingCount > 0 || tasks.Any(t => !t.IsCompleted))
            {
                Assert.True(DateTime.UtcNow < drainDeadline, $"seed {seed} round {round}: 操作が完了しない");
                if (probe.PendingCount > 0) probe.CompleteOldest();
                await Task.Delay(1);
            }
            await Task.WhenAll(tasks).WaitAsync(Soon);

            lock (starts)
                for (var i = 1; i < starts.Count; i++)
                {
                    var (previous, current) = (starts[i - 1], starts[i]);
                    Assert.True(current.Epoch != previous.Epoch || current.At - previous.At >= Minute,
                        $"seed {seed} round {round}: 同じ世代の起動 {i} と {i + 1} が 60 秒未満で続いた {string.Join(' ', starts)} // {string.Join(' ', trace)}");
                }
        }
    }

    private sealed class NotifierTimer(Action callback, int delay) : IDisposable
    {
        public int Delay { get; } = delay;
        public bool IsActive { get; private set; } = true;
        public void Run() { if (!IsActive) return; IsActive = false; callback(); }
        public void Dispose() => IsActive = false;
    }
}
