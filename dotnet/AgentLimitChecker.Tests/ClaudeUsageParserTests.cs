using System.Globalization;
using AgentLimitChecker.Core.Providers;
using AgentLimitChecker.Core.Providers.Claude;

namespace AgentLimitChecker.Tests;

public sealed class ClaudeUsageParserTests
{
    // 日本時間の 14:00。
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-25T05:00:00Z", CultureInfo.InvariantCulture);

    private static double Ms(string utc) => DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();

    private const string LoggedInBody =
        "You are currently using your subscription to power your Claude Code usage\n\n" +
        "Current session: 4% used · 20m of 5h · resets Dec 25, 8pm (Asia/Tokyo)\n" +
        "Current week (all models): 2% used · day 2 of 7 · resets Dec 30, 7pm (Asia/Tokyo)\n\n" +
        "What's contributing to your usage?\n" +
        "Approximate · sessions on this machine only · shares overlap\n" +
        "63%  See what fills your context\n";

    private const string LoggedOutBody = "Estimated cost:        $0.0000\nTotal duration (API):  0s\nTotal duration (wall): 0s\n";

    private static string Envelope(string body, string extra = "") =>
        "{\"is_error\":false,\"num_turns\":0,\"total_cost_usd\":0,\"subtype\":\"success\",\"local_command\":\"usage\",\"type\":\"result\"," +
        extra + "\"result\":" + System.Text.Json.JsonSerializer.Serialize(body) + "}";

    private static string Code(Action action) => Assert.IsAssignableFrom<ProviderException>(Record.Exception(action)).Code;

    [Fact]
    public void ログイン済みの本文から5時間枠と週次枠の使用率とリセット時刻を読む()
    {
        var snapshot = ClaudeUsageParser.Parse(Envelope(LoggedInBody), 0, Now);

        Assert.Equal(new RateLimit(.04, Ms("2026-12-25T11:00:00Z")), snapshot.FiveHour);
        Assert.Equal(new RateLimit(.02, Ms("2026-12-30T10:00:00Z")), snapshot.Weekly);
        Assert.Empty(snapshot.WeeklyScoped);
        Assert.Null(snapshot.Plan);
        Assert.Null(snapshot.Credits);
        Assert.Null(snapshot.ResetCredits);
    }

    [Fact]
    public void 未ログインの本文はサブスクリプションでログインしていないエラーにする()
    {
        var error = Assert.IsAssignableFrom<ProviderException>(Record.Exception(() => ClaudeUsageParser.Parse(Envelope(LoggedOutBody), 0, Now)));

        Assert.Equal("claude_unauthorized", error.Code);
        Assert.Contains("claude auth login", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Something else entirely\nCurrent session: no figures here")]
    [InlineData("What's contributing to your usage?\n63%  See what fills your context")]
    public void 使用量の行が無い本文は取得できないエラーにする(string body) =>
        Assert.Equal("claude_usage_unavailable", Code(() => ClaudeUsageParser.Parse(Envelope(body), 0, Now)));

    [Fact]
    public void 本文の無い応答も取得できないエラーにする() =>
        Assert.Equal("claude_usage_unavailable", Code(() => ClaudeUsageParser.Parse("{\"is_error\":false,\"num_turns\":0,\"total_cost_usd\":0}", 0, Now)));

    [Fact]
    public void 全モデル以外の週次の行は名前つきの枠にする()
    {
        var body = "Current session: 10% used · resets 8pm (Asia/Tokyo)\n" +
            "Current week (all models): 20% used · resets Dec 30, 7pm (Asia/Tokyo)\n" +
            "Current week (Sonnet 4.5): 30% used · resets Dec 31, 7pm (Asia/Tokyo)\n";

        var snapshot = ClaudeUsageParser.ParseBody(body, Now);

        var scoped = Assert.Single(snapshot.WeeklyScoped);
        Assert.Equal("Sonnet 4.5", scoped.Label);
        Assert.Equal(.3, scoped.Utilization);
        Assert.Equal(Ms("2026-12-31T10:00:00Z"), scoped.ResetsAt);
        Assert.Equal(.2, snapshot.Weekly!.Utilization);
    }

    [Fact]
    public void 小数の使用率を読み_使用率の無い行と行頭が違う行は無視する()
    {
        var body = "Current session: 12.5% used\n" +
            "Current week (all models): usage not available\n" +
            "  Current week (Opus): 50% used\n" +
            "Not Current session: 99% used\n";

        var snapshot = ClaudeUsageParser.ParseBody(body, Now);

        Assert.Equal(.125, snapshot.FiveHour!.Utilization);
        Assert.Null(snapshot.Weekly);
        Assert.Empty(snapshot.WeeklyScoped);
    }

    [Fact]
    public void 同じ種類の行が複数あれば最初の行を使い_改行コードの違いを問わない()
    {
        var body = "Current session: 10% used\r\nCurrent session: 90% used\r\nCurrent week (all models): 20% used\r\n";

        var snapshot = ClaudeUsageParser.ParseBody(body, Now);

        Assert.Equal(.1, snapshot.FiveHour!.Utilization);
        Assert.Equal(.2, snapshot.Weekly!.Utilization);
    }

    [Theory]
    [InlineData("resets Dec 25, 8pm (Asia/Tokyo)", "2026-12-25T11:00:00Z")]
    [InlineData("resets Dec 25, 2026, 8:30pm (Asia/Tokyo)", "2026-12-25T11:30:00Z")]
    [InlineData("resets Dec 25 at 8pm (Asia/Tokyo)", "2026-12-25T11:00:00Z")]
    [InlineData("resets Dec 25, 2027 at 8:05pm (Asia/Tokyo)", "2027-12-25T11:05:00Z")]
    [InlineData("resets December 25, 8pm (Asia/Tokyo)", "2026-12-25T11:00:00Z")]
    [InlineData("RESETS dec 25, 8PM (Asia/Tokyo)", "2026-12-25T11:00:00Z")]
    [InlineData("resets Sept 3, 2026, 1am (Asia/Tokyo)", "2026-09-02T16:00:00Z")]
    public void 日付つきのリセット時刻を指定のタイムゾーンで読む(string text, string expected) =>
        Assert.Equal(Ms(expected), ClaudeUsageParser.ParseReset(text, Now));

    [Theory]
    [InlineData("resets 8pm (Asia/Tokyo)", "2026-12-25T11:00:00Z")]
    [InlineData("resets 1pm (Asia/Tokyo)", "2026-12-26T04:00:00Z")]
    [InlineData("resets 1:01pm (Asia/Tokyo)", "2026-12-25T04:01:00Z")]
    [InlineData("resets 5am (Asia/Tokyo)", "2026-12-25T20:00:00Z")]
    [InlineData("resets 2pm (Asia/Tokyo)", "2026-12-25T05:00:00Z")]
    [InlineData("resets 1:59pm (Asia/Tokyo)", "2026-12-25T04:59:00Z")]
    [InlineData("resets 2:01pm (Asia/Tokyo)", "2026-12-25T05:01:00Z")]
    [InlineData("resets 12am (Asia/Tokyo)", "2026-12-25T15:00:00Z")]
    [InlineData("resets 12pm (Asia/Tokyo)", "2026-12-26T03:00:00Z")]
    public void 日付の無いリセット時刻は1時間前より後の最初のその時刻にする(string text, string expected) =>
        Assert.Equal(Ms(expected), ClaudeUsageParser.ParseReset(text, Now));

    [Theory]
    [InlineData("2026-12-31T16:00:00Z", "resets Dec 31, 11pm (Asia/Tokyo)", "2026-12-31T14:00:00Z")]
    [InlineData("2026-12-31T14:00:00Z", "resets Jan 1, 3am (Asia/Tokyo)", "2026-12-31T18:00:00Z")]
    [InlineData("2026-12-25T05:00:00Z", "resets Jul 4, 9am (America/New_York)", "2026-07-04T13:00:00Z")]
    [InlineData("2026-12-25T05:00:00Z", "resets Jan 4, 9am (America/New_York)", "2027-01-04T14:00:00Z")]
    [InlineData("2027-12-25T05:00:00Z", "resets Feb 29, 8pm (Asia/Tokyo)", "2028-02-29T11:00:00Z")]
    public void 年の無いリセット時刻は現在に最も近い年にする(string now, string text, string expected) =>
        Assert.Equal(Ms(expected), ClaudeUsageParser.ParseReset(text, DateTimeOffset.Parse(now, CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData("resets soon")]
    [InlineData("resets Dec 25, 8pm")]
    [InlineData("resets 8pm (Mars/Olympus)")]
    [InlineData("resets Dec 32, 8pm (Asia/Tokyo)")]
    [InlineData("resets Feb 29, 8pm (Asia/Tokyo)")]
    [InlineData("resets Foo 25, 8pm (Asia/Tokyo)")]
    [InlineData("resets Dec 25 8pm (Asia/Tokyo)")]
    [InlineData("resets 13pm (Asia/Tokyo)")]
    [InlineData("resets 0am (Asia/Tokyo)")]
    [InlineData("resets 8:60pm (Asia/Tokyo)")]
    [InlineData("resets Mar 8, 2026, 2:30am (America/New_York)")]
    [InlineData("4% used")]
    public void 解釈できないリセット時刻は推測せずnullにする(string text) =>
        Assert.Null(ClaudeUsageParser.ParseReset(text, Now));

    [Fact]
    public void リセット時刻が解釈できなくても使用率は表示する()
    {
        var snapshot = ClaudeUsageParser.ParseBody("Current session: 4% used · resets sometime (Asia/Tokyo)\nCurrent week (all models): 2% used", Now);

        Assert.Equal(new RateLimit(.04, null), snapshot.FiveHour);
        Assert.Equal(new RateLimit(.02, null), snapshot.Weekly);
    }

    [Theory]
    [InlineData("{\"is_error\":false,\"num_turns\":1,\"total_cost_usd\":0,\"local_command\":\"usage\"}")]
    [InlineData("{\"is_error\":false,\"num_turns\":0,\"total_cost_usd\":0.0001,\"local_command\":\"usage\"}")]
    [InlineData("{\"is_error\":false,\"num_turns\":0,\"total_cost_usd\":0,\"local_command\":\"cost\"}")]
    [InlineData("{\"is_error\":false,\"num_turns\":0,\"total_cost_usd\":0,\"local_command\":1}")]
    [InlineData("{\"is_error\":false,\"total_cost_usd\":0}")]
    [InlineData("{\"is_error\":false,\"num_turns\":0}")]
    [InlineData("{\"is_error\":false,\"num_turns\":\"0\",\"total_cost_usd\":0}")]
    [InlineData("{\"is_error\":false,\"num_turns\":0,\"total_cost_usd\":null}")]
    [InlineData("{\"is_error\":true,\"num_turns\":3,\"total_cost_usd\":0.2}")]
    public void 推論が走った応答と確かめられない応答は安全装置のエラーにする(string json)
    {
        var error = Assert.IsAssignableFrom<ProviderException>(Record.Exception(() => ClaudeUsageParser.Parse(json, 0, Now)));

        Assert.Equal("claude_usage_not_local", error.Code);
        Assert.DoesNotContain("/usage が通常の問い合わせとして", error.Message);
    }

    [Fact]
    public void 安全装置は終了コードと本文より先に判定する() =>
        Assert.Equal("claude_usage_not_local", Code(() => ClaudeUsageParser.Parse(
            "{\"is_error\":true,\"num_turns\":2,\"total_cost_usd\":0.5,\"result\":\"Estimated cost: $0.5\"}", 1, Now)));

    [Fact]
    public void エラー応答か0以外の終了コードはCLIのエラーにし_生の出力を文言に含めない()
    {
        const string secret = "SECRET-OUTPUT-TEXT";
        var isError = Assert.IsAssignableFrom<ProviderException>(Record.Exception(() => ClaudeUsageParser.Parse(
            "{\"is_error\":true,\"num_turns\":0,\"total_cost_usd\":0,\"result\":\"" + secret + "\"}", 0, Now)));
        var exitCode = Assert.IsAssignableFrom<ProviderException>(Record.Exception(() => ClaudeUsageParser.Parse(Envelope(LoggedInBody), 1, Now)));
        var unreadable = Assert.IsAssignableFrom<ProviderException>(Record.Exception(() => ClaudeUsageParser.Parse(secret, 1, Now)));

        Assert.All(new[] { isError, exitCode, unreadable }, e =>
        {
            Assert.Equal("claude_cli_error", e.Code);
            Assert.DoesNotContain(secret, e.Message);
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json SECRET")]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    public void JSONとして読めない応答は推論の有無を確かめられないので取得を止め_生の出力を文言に含めない(string stdout)
    {
        var error = Assert.IsAssignableFrom<ProviderException>(Record.Exception(() => ClaudeUsageParser.Parse(stdout, 0, Now)));

        Assert.Equal("claude_usage_not_local", error.Code);
        Assert.DoesNotContain("SECRET", error.Message);
    }

    // 応答の各項目を決まった種から組み合わせ、判定の優先順位(安全装置、CLI のエラー、本文)を別に書いた参照実装と照らす。
    [Fact]
    public void 応答の組み合わせごとの判定は参照実装と一致する()
    {
        string?[] turns = ["0", "1", "\"0\"", "null", null];
        string?[] costs = ["0", "0.0", "0.0001", "\"0\"", null];
        string?[] locals = [null, "\"usage\"", "\"cost\"", "1"];
        string?[] errors = [null, "false", "true"];
        int[] exits = [0, 1];
        string[] bodies = [LoggedInBody, LoggedOutBody, "other"];
        var random = new Random(20261225);

        for (var step = 0; step < 500; step++)
        {
            var turn = turns[random.Next(turns.Length)];
            var cost = costs[random.Next(costs.Length)];
            var local = locals[random.Next(locals.Length)];
            var error = errors[random.Next(errors.Length)];
            var exit = exits[random.Next(exits.Length)];
            var body = bodies[random.Next(bodies.Length)];
            var fields = new List<string>();
            if (turn is not null) fields.Add("\"num_turns\":" + turn);
            if (cost is not null) fields.Add("\"total_cost_usd\":" + cost);
            if (local is not null) fields.Add("\"local_command\":" + local);
            if (error is not null) fields.Add("\"is_error\":" + error);
            fields.Add("\"result\":" + System.Text.Json.JsonSerializer.Serialize(body));
            var json = "{" + string.Join(",", fields) + "}";

            var safe = turn == "0" && cost is "0" or "0.0" && local is null or "\"usage\"";
            var expected = !safe ? "claude_usage_not_local"
                : error == "true" || exit != 0 ? "claude_cli_error"
                : ReferenceBodyCode(body);
            var actual = Record.Exception(() => ClaudeUsageParser.Parse(json, exit, Now));

            Assert.True(expected == "ok" ? actual is null : (actual as ProviderException)?.Code == expected,
                $"step {step}: {json} exit={exit} expected {expected} actual {actual?.GetType().Name}:{(actual as ProviderException)?.Code}");
        }
    }

    private static string ReferenceBodyCode(string body) =>
        body.Contains("% used", StringComparison.Ordinal) ? "ok"
        : body.StartsWith("Estimated cost:", StringComparison.Ordinal) ? "claude_unauthorized" : "claude_usage_unavailable";
}
