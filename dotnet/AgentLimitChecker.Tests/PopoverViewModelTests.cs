using AgentLimitChecker.App.ViewModels;
using AgentLimitChecker.Core.Providers;
using AgentLimitChecker.Core.Providers.Codex;
using AgentLimitChecker.Core.Settings;
using AgentLimitChecker.Core.Shell;

namespace AgentLimitChecker.Tests;

public sealed class PopoverViewModelTests
{
    private const long Now = 1_800_000_000_000;
    private static readonly CodexAccount Default = new("default", ".codex", "C:/test/.codex", "C:/test/.codex/auth.json", true);

    private static ShellSnapshot Snapshot(ServiceResult? claude, long fetchedAt = 0, bool fetching = false, bool loggingIn = false) =>
        new(claude, [], Default, 0, new AppSettings(), false, false, "light", "4.0.0",
            new(loggingIn, new Dictionary<string, bool>()))
        { ClaudeFetchedAt = fetchedAt, IsClaudeFetching = fetching, NowMilliseconds = Now };

    private static ServiceResult Usage(RateLimit? fiveHour, RateLimit? weekly = null, string? plan = null) =>
        new(true, new(fiveHour, weekly, [], null, null, plan));

    private static ServiceViewModel ClaudeCard(ShellSnapshot snapshot)
    {
        var model = new PopoverViewModel();
        model.Update(snapshot, Now);
        return Assert.Single(model.Services, s => s.Target == "claude");
    }

    [Fact]
    public void 一度も取得していないClaudeは未取得と表示し_取得中なら取得中と表示する()
    {
        var idle = ClaudeCard(Snapshot(null));
        var fetching = ClaudeCard(Snapshot(null, fetching: true));

        Assert.True(idle.Loading);
        Assert.Equal("未取得", idle.LoadingText);
        Assert.True(fetching.Loading);
        Assert.Equal("取得中…", fetching.LoadingText);
    }

    [Fact]
    public void Codexの結果待ちは従来どおり取得中と表示する()
    {
        var model = new PopoverViewModel();
        model.Update(Snapshot(null) with { DiscoveredCodexAccounts = [Default], Settings = new AppSettings { ShowClaude = false } }, Now);

        var codex = Assert.Single(model.Services);
        Assert.Equal("取得中…", codex.LoadingText);
    }

    [Fact]
    public void 取得した時刻を当日なら時刻だけ_当日でなければ日付つきで表示する()
    {
        var today = DateTimeOffset.FromUnixTimeMilliseconds(Now).ToLocalTime();
        var earlier = today.AddHours(-1);
        var fetchedToday = ClaudeCard(Snapshot(Usage(new(.1, Now + 3_600_000)), earlier.ToUnixTimeMilliseconds()));
        var yesterday = today.AddDays(-1);
        var fetchedYesterday = ClaudeCard(Snapshot(Usage(new(.1, Now + 3_600_000)), yesterday.ToUnixTimeMilliseconds()));

        Assert.Equal($"{earlier:HH:mm} 時点", fetchedToday.Caption);
        Assert.Equal($"{yesterday.Month}/{yesterday.Day} {yesterday:HH:mm} 時点", fetchedYesterday.Caption);
    }

    [Fact]
    public void 取得に失敗した結果や未取得のときは時点を出さない()
    {
        var failed = ClaudeCard(Snapshot(new(false, Error: new("claude_cli_error", "failed")), Now - 1000));
        var never = ClaudeCard(Snapshot(null));

        Assert.Equal("", failed.Caption);
        Assert.Equal("", never.Caption);
    }

    [Fact]
    public void リセット時刻を過ぎた枠は使用率を隠しバーを空にして更新を促し_未来の枠はそのまま表示する()
    {
        var card = ClaudeCard(Snapshot(Usage(new(.5, Now - 1), new(.2, Now + 2 * 3_600_000)), Now - 10_000));

        Assert.Collection(card.Meters,
            expired =>
            {
                Assert.Equal("5時間", expired.Label);
                Assert.Equal("--%", expired.Value);
                Assert.Equal(0, expired.Fraction);
                Assert.Equal("リセット時刻を過ぎました。更新してください", expired.Reset);
            },
            live =>
            {
                Assert.Equal("20%", live.Value);
                Assert.Equal(.2, live.Fraction);
                Assert.Equal($"あと 2時間0分 ({DateTimeOffset.FromUnixTimeMilliseconds(Now + 2 * 3_600_000).ToLocalTime():HH:mm} リセット)", live.Reset);
            });
    }

    [Fact]
    public void リセット時刻とちょうど同じ時刻の枠も過ぎたものとして扱う()
    {
        var card = ClaudeCard(Snapshot(Usage(new(.5, Now), null), Now - 10_000));

        Assert.Equal("--%", Assert.Single(card.Meters).Value);
    }

    [Fact]
    public void Codexはリセット時刻を過ぎても使用率の表示を変えない()
    {
        var model = new PopoverViewModel();
        var codex = new AccountResult(Default, Usage(new(.9, Now - 1)), "Codex", null, "Codex");
        model.Update(Snapshot(null) with { Settings = new AppSettings { ShowClaude = false }, CodexAccounts = [codex] }, Now);

        var meter = Assert.Single(Assert.Single(model.Services).Meters);

        Assert.Equal("90%", meter.Value);
        Assert.Equal(.9, meter.Fraction);
        Assert.Equal("まもなくリセット", meter.Reset);
    }

    [Fact]
    public void ログイン待ちの表示はClaudeが未ログインのときだけで_案内は実際のコマンドを示す()
    {
        var unauthorized = new ServiceResult(false, Error: new("claude_unauthorized", "not logged in"));
        var waiting = ClaudeCard(Snapshot(unauthorized, loggingIn: true));
        var idle = ClaudeCard(Snapshot(unauthorized));
        var timeout = ClaudeCard(Snapshot(new(false, Error: new("claude_cli_error", "failed")), loggingIn: true));

        Assert.Equal("⟳ ログイン待機中…", waiting.ErrorTitle);
        Assert.Equal("⚠ 取得失敗", idle.ErrorTitle);
        Assert.Contains("claude auth login", idle.ErrorHint);
        Assert.Equal("⚠ 取得失敗", timeout.ErrorTitle);
        Assert.Equal("claude auth login を実行", idle.LoginTooltip);
    }
}
