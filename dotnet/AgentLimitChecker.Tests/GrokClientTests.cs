using System.Text.Json;
using AgentLimitChecker.Core.Providers;
using AgentLimitChecker.Core.Providers.Codex;
using AgentLimitChecker.Core.Providers.Grok;

namespace AgentLimitChecker.Tests;

// 期待値の出所は docs/design.md の「Grok Build の利用状況」の手順(待ち時間は 15 秒と 10 秒)と、initialize 30 秒、billing 20 秒のタイムアウト。
public sealed class GrokClientTests
{
    private const string InitializeParams = "{\"protocolVersion\":1,\"clientCapabilities\":{\"fs\":{\"readTextFile\":false,\"writeTextFile\":false},\"terminal\":false}}";
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(1);

    private static int Percent(JsonElement result) => result.GetProperty("config").GetProperty("creditUsagePercent").GetInt32();
    private static async Task<ProviderException> Fails(GrokClient client) => await Assert.ThrowsAsync<ProviderException>(() => client.FetchBillingAsync());
    private static void AssertShutdownOrder(GrokFakeAgent agent) => Assert.Equal(new[] { "close", "dispose" }, agent.Events);

    [Fact]
    public async Task BillingIsRequestedOnlyAfterInitializeIsAnsweredAndWithTheDocumentedParameters()
    {
        var clock = new GrokVirtualClock();
        var agent = new GrokFakeAgent(clock);
        var billingBeforeInitializeReply = -1;
        agent.OnRequest = (a, request) =>
        {
            if (request.GetProperty("method").GetString() == "initialize")
                clock.RunBeforeNextDelay(() => { billingBeforeInitializeReply = a.Billing.Count(); a.ReplyResult(request, GrokTestData.InitializeJson); });
            else GrokTestData.Succeed(a, request);
        };
        var result = await GrokTestData.Client(agent, clock).FetchBillingAsync();
        Assert.Equal(1, Percent(result));
        Assert.Equal(0, billingBeforeInitializeReply);
        Assert.Equal(new[] { "initialize", "_x.ai/billing" }, agent.Requests.Select(r => r.Message.GetProperty("method").GetString()));
        Assert.Equal(InitializeParams, agent.Requests[0].Message.GetProperty("params").GetRawText());
        Assert.Equal("{}", agent.Requests[1].Message.GetProperty("params").GetRawText());
        Assert.All(agent.Lines, line => Assert.False(line.Contains('\n')));
    }

    [Fact]
    public async Task ChildIsStartedAsGrokAgentStdioWithHomeAsGrokHomeAndWorkingDirectory()
    {
        var clock = new GrokVirtualClock();
        var agent = new GrokFakeAgent(clock) { OnRequest = GrokTestData.Succeed };
        CodexStartInfo? started = null;
        await GrokTestData.Client(agent, clock, capture: info => started = info, home: "C:\\Users\\me\\.grok-work").FetchBillingAsync();
        Assert.Equal("C:\\tools\\grok.exe", started!.FileName);
        Assert.Equal("agent stdio", started.Arguments);
        Assert.Equal("C:\\Users\\me\\.grok-work", started.Environment["GROK_HOME"]);
        Assert.Equal("C:\\Users\\me\\.grok-work", started.WorkingDirectory);
    }

    [Fact]
    public async Task InputIsClosedAndTheProcessEndsWithoutWaitingWhenItExitsOnEndOfInput()
    {
        var clock = new GrokVirtualClock();
        var agent = new GrokFakeAgent(clock) { OnRequest = GrokTestData.Succeed, ExitOnClose = true };
        await GrokTestData.Client(agent, clock).FetchBillingAsync();
        AssertShutdownOrder(agent);
        Assert.True(agent.HasExited);
        Assert.Equal(TimeSpan.Zero, agent.DisposedAt);
    }

    [Fact]
    public async Task ProcessIsForceKilledTenSecondsAfterInputIsClosedWhenItDoesNotExit()
    {
        var clock = new GrokVirtualClock();
        var agent = new GrokFakeAgent(clock) { OnRequest = GrokTestData.Succeed, ExitOnClose = false };
        var result = await GrokTestData.Client(agent, clock).FetchBillingAsync();
        Assert.Equal(1, Percent(result));
        AssertShutdownOrder(agent);
        var waited = agent.DisposedAt!.Value - agent.ClosedAt!.Value;
        Assert.InRange(waited, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10) + Tolerance);
    }

    [Fact]
    public async Task EveryAgentRequestGetsMethodNotFoundAndNotificationsAreIgnoredWhateverTheArrivalOrder()
    {
        var seen = new HashSet<string>();
        for (var seed = 0; seed < 40; seed++)
        {
            try { await RunArrivalOrder(seed, seen); }
            catch (Exception ex) { throw new InvalidOperationException($"seed={seed}: {ex.Message}", ex); }
        }
        // 確かめたい到着順が、種の中で 1 回以上実際に起きたこと。
        foreach (var scenario in new[] { "initialize:before:request", "initialize:after:request", "billing:before:request", "billing:after:request",
            "initialize:before:notification", "billing:after:notification", "billing:before:stringId", "initialize:before:collidingId", "billing:deferred", "initialize:deferred" })
            Assert.Contains(scenario, seen);
    }

    private static async Task RunArrivalOrder(int seed, HashSet<string> seen)
    {
        var rng = new Random(seed);
        var clock = new GrokVirtualClock();
        var agent = new GrokFakeAgent(clock);
        var expectedRejections = new List<string>();
        void Noise(string method, string stage)
        {
            for (var i = rng.Next(0, 4); i > 0; i--)
            {
                switch (rng.Next(5))
                {
                    case 0:
                        agent.Emit("{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{\"n\":1}}"); seen.Add($"{method}:{stage}:notification"); break;
                    case 1:
                        var id = new[] { 1, 2, 7 }[rng.Next(3)];
                        agent.Emit($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"fs/read_text_file\",\"params\":{{}}}}");
                        expectedRejections.Add(id.ToString()); seen.Add($"{method}:{stage}:request"); if (id <= 2) seen.Add($"{method}:{stage}:collidingId"); break;
                    case 2:
                        agent.Emit("{\"jsonrpc\":\"2.0\",\"id\":\"req-a\",\"method\":\"session/request_permission\",\"params\":{}}");
                        expectedRejections.Add("\"req-a\""); seen.Add($"{method}:{stage}:request"); seen.Add($"{method}:{stage}:stringId"); break;
                    case 3: agent.Emit("not json at all"); break;
                    default: agent.Emit("{\"jsonrpc\":\"2.0\",\"id\":99,\"result\":{}}"); break;
                }
            }
        }
        agent.OnRequest = (a, request) =>
        {
            var method = request.GetProperty("method").GetString() == "initialize" ? "initialize" : "billing";
            void Respond()
            {
                Noise(method, "before");
                GrokTestData.Succeed(a, request);
                Noise(method, "after");
            }
            if (rng.Next(3) == 0) { seen.Add(method + ":deferred"); clock.RunBeforeNextDelay(Respond); }
            else Respond();
        };
        var result = await GrokTestData.Client(agent, clock).FetchBillingAsync();
        Assert.Equal(1, Percent(result));
        Assert.Equal(2, agent.Requests.Count);
        Assert.Equal(expectedRejections, agent.Replies.Select(r => r.GetProperty("id").GetRawText()));
        Assert.All(agent.Replies, r =>
        {
            Assert.Equal(-32601, r.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal("Method not found", r.GetProperty("error").GetProperty("message").GetString());
        });
        AssertShutdownOrder(agent);
    }

    [Fact]
    public async Task AuthRequiredErrorIsNeverRetriedAndAsksForGrokLogin()
    {
        var clock = new GrokVirtualClock();
        var agent = new GrokFakeAgent(clock)
        {
            OnRequest = (a, request) =>
            {
                if (request.GetProperty("method").GetString() == "initialize") GrokTestData.Succeed(a, request);
                else a.ReplyError(request, -32000, "Authentication required", "\"Authentication required to fetch billing data\"");
            }
        };
        var error = await Fails(GrokTestData.Client(agent, clock));
        Assert.Equal("grok_unauthorized", error.Code);
        Assert.Contains("ターミナルで grok login を実行してください", error.Message);
        Assert.Single(agent.Billing);
        Assert.Equal(TimeSpan.Zero, agent.BillingTimes.Last());
        AssertShutdownOrder(agent);
    }

    [Fact]
    public async Task InternalErrorIsRetriedOnceWaitingForAuthRewriteOrTenSecondsWhicheverComesFirst()
    {
        var retryOutcomes = new HashSet<string>();
        for (var seed = 0; seed < 40; seed++)
        {
            try { await RunRetry(seed, retryOutcomes); }
            catch (Exception ex) { throw new InvalidOperationException($"seed={seed}: {ex.Message}", ex); }
        }
        foreach (var scenario in new[] { "rewriteBefore10", "noRewrite", "rewriteAfter10", "succeeds", "failsAgain", "unauthorizedAgain" })
            Assert.Contains(scenario, retryOutcomes);
    }

    private static async Task RunRetry(int seed, HashSet<string> outcomes)
    {
        var rng = new Random(seed);
        var clock = new GrokVirtualClock();
        var auth = new GrokFakeAuth(clock);
        double? rewrite = rng.Next(3) == 0 ? null : rng.Next(1, 21) * 0.5;
        auth.RewriteAfter = rewrite == null ? null : TimeSpan.FromSeconds(rewrite.Value);
        outcomes.Add(rewrite == null ? "noRewrite" : rewrite < 10 ? "rewriteBefore10" : "rewriteAfter10");
        var secondAttempt = new[] { "success", "internal", "unauthorized" }[rng.Next(3)];
        var agent = new GrokFakeAgent(clock);
        agent.OnRequest = (a, request) =>
        {
            if (request.GetProperty("method").GetString() == "initialize") { GrokTestData.Succeed(a, request); return; }
            if (a.Billing.Count() == 1) { a.ReplyError(request, -32603, "Internal error", "\"upstream failure\""); return; }
            if (secondAttempt == "success") GrokTestData.Succeed(a, request);
            else if (secondAttempt == "internal") a.ReplyError(request, -32603, "Internal error", "\"upstream failure\"");
            else a.ReplyError(request, -32000, "Authentication required");
        };
        var starts = 0;
        var client = GrokTestData.Client(agent, clock, auth, capture: _ => starts++);
        if (secondAttempt == "success")
        {
            Assert.Equal(1, Percent(await client.FetchBillingAsync()));
            outcomes.Add("succeeds");
        }
        else
        {
            var error = await Fails(client);
            Assert.Equal(secondAttempt == "internal" ? "grok_rpc_error" : "grok_unauthorized", error.Code);
            outcomes.Add(secondAttempt == "internal" ? "failsAgain" : "unauthorizedAgain");
        }
        var times = agent.BillingTimes.ToArray();
        Assert.Equal(2, times.Length);
        Assert.Equal(1, starts);
        Assert.Single(agent.Requests, r => r.Message.GetProperty("method").GetString() == "initialize");
        Assert.Equal(TimeSpan.Zero, times[0]);
        var expected = TimeSpan.FromSeconds(Math.Min(rewrite ?? 10, 10));
        Assert.InRange(times[1], expected, expected + Tolerance);
        AssertShutdownOrder(agent);
    }

    [Theory]
    [InlineData("\"HTTP 401 from upstream\"", "grok_unauthorized")]
    [InlineData("{\"status\":401}", "grok_unauthorized")]
    [InlineData("\"Unauthorized\"", "grok_unauthorized")]
    [InlineData("\"Unauthenticated request\"", "grok_unauthorized")]
    [InlineData("\"upstream failure\"", "grok_rpc_error")]
    [InlineData("{\"status\":503}", "grok_rpc_error")]
    public async Task InternalErrorStillFailingAfterRetryIsUnauthorizedOnlyWhenItsDataMentions401OrUnauthorized(string data, string code)
    {
        var clock = new GrokVirtualClock();
        var agent = new GrokFakeAgent(clock)
        {
            OnRequest = (a, request) =>
            {
                if (request.GetProperty("method").GetString() == "initialize") GrokTestData.Succeed(a, request);
                else a.ReplyError(request, -32603, "Internal error", data);
            }
        };
        var error = await Fails(GrokTestData.Client(agent, clock));
        Assert.Equal(code, error.Code);
        Assert.Equal(2, agent.Billing.Count());
        if (code == "grok_unauthorized") Assert.Contains("grok login", error.Message);
    }

    [Fact]
    public async Task BillingWaitsForTokenRewriteOnlyWhenAnEntryIsAlreadyExpiredAndNeverBeyondFifteenSeconds()
    {
        var seen = new HashSet<string>();
        for (var seed = 0; seed < 40; seed++)
        {
            try { await RunExpiry(seed, seen); }
            catch (Exception ex) { throw new InvalidOperationException($"seed={seed}: {ex.Message}", ex); }
        }
        foreach (var scenario in new[] { "expired", "fresh", "rewriteBefore15", "noRewriteWithin15", "equalToNow", "freshWithRewrite" })
            Assert.Contains(scenario, seen);
    }

    private static async Task RunExpiry(int seed, HashSet<string> seen)
    {
        var rng = new Random(seed);
        var clock = new GrokVirtualClock();
        var auth = new GrokFakeAuth(clock);
        var expired = rng.Next(2) == 0;
        if (expired)
        {
            // 最も新しい expires_at が現在時刻以前のときだけ期限切れで、それより古いエントリがあっても結果は変わらない。
            var kind = rng.Next(3);
            auth.ExpiresAt.Add(kind == 0 ? clock.Now : clock.Now - TimeSpan.FromSeconds(rng.Next(1, 20000)));
            for (var i = rng.Next(0, 3); i > 0; i--) auth.ExpiresAt.Insert(rng.Next(auth.ExpiresAt.Count + 1), clock.Now - TimeSpan.FromSeconds(rng.Next(20001, 40000)));
            if (kind == 0) seen.Add("equalToNow");
        }
        else
        {
            for (var i = rng.Next(0, 4); i > 0; i--) auth.ExpiresAt.Add(clock.Now + TimeSpan.FromMinutes(rng.Next(1, 360)));
        }
        double? rewrite = rng.Next(3) == 0 ? null : rng.Next(1, 41) * 0.5;
        auth.RewriteAfter = rewrite == null ? null : TimeSpan.FromSeconds(rewrite.Value);
        seen.Add(expired ? "expired" : rewrite == null ? "fresh" : "freshWithRewrite");
        if (expired) seen.Add(rewrite is < 15 ? "rewriteBefore15" : "noRewriteWithin15");
        var agent = new GrokFakeAgent(clock) { OnRequest = GrokTestData.Succeed };
        await GrokTestData.Client(agent, clock, auth).FetchBillingAsync();
        var expected = expired ? TimeSpan.FromSeconds(Math.Min(rewrite ?? 15, 15)) : TimeSpan.Zero;
        var billing = agent.BillingTimes.ToArray();
        Assert.Single(billing);
        Assert.InRange(billing[0], expected, expected + (expired ? Tolerance : TimeSpan.Zero));
    }

    [Fact]
    public async Task BillingDoesNotWaitWhenOnlySomeEntriesAreExpiredBecauseTheNewestExpiryIsInTheFuture()
    {
        var clock = new GrokVirtualClock();
        var auth = new GrokFakeAuth(clock);
        auth.ExpiresAt.AddRange([clock.Now - TimeSpan.FromHours(1), clock.Now + TimeSpan.FromHours(1)]);
        var agent = new GrokFakeAgent(clock) { OnRequest = GrokTestData.Succeed };
        await GrokTestData.Client(agent, clock, auth).FetchBillingAsync();
        Assert.Equal(TimeSpan.Zero, Assert.Single(agent.BillingTimes));
    }

    [Fact]
    public async Task BillingDoesNotWaitWhenNoEntryHasAnExpiry()
    {
        var clock = new GrokVirtualClock();
        var agent = new GrokFakeAgent(clock) { OnRequest = GrokTestData.Succeed };
        await GrokTestData.Client(agent, clock, new GrokFakeAuth(clock)).FetchBillingAsync();
        Assert.Equal(TimeSpan.Zero, Assert.Single(agent.BillingTimes));
    }

    private static GrokFakeAgent InternalErrorOnFirstBilling(GrokVirtualClock clock) => new(clock)
    {
        OnRequest = (a, request) =>
        {
            if (request.GetProperty("method").GetString() == "initialize") GrokTestData.Succeed(a, request);
            else if (a.Billing.Count() == 1) a.ReplyError(request, -32603, "Internal error", "\"upstream failure\"");
            else GrokTestData.Succeed(a, request);
        }
    };

    [Fact]
    public async Task UnreadableStampDuringTheRetryWaitIsNotTreatedAsAChange()
    {
        var clock = new GrokVirtualClock();
        var auth = new GrokFakeAuth(clock) { RewriteAfter = TimeSpan.FromSeconds(5), UnreadableFrom = TimeSpan.FromSeconds(1), UnreadableUntil = TimeSpan.FromSeconds(7) };
        var agent = InternalErrorOnFirstBilling(clock);
        await GrokTestData.Client(agent, clock, auth).FetchBillingAsync();
        var second = agent.BillingTimes.ToArray()[1];
        Assert.InRange(second, TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(7) + Tolerance);
    }

    [Fact]
    public async Task UnreadableStampForTheWholeRetryWaitEndsTheWaitAtTenSeconds()
    {
        var clock = new GrokVirtualClock();
        var auth = new GrokFakeAuth(clock) { UnreadableUntil = TimeSpan.FromMinutes(1) };
        var agent = InternalErrorOnFirstBilling(clock);
        await GrokTestData.Client(agent, clock, auth).FetchBillingAsync();
        var second = agent.BillingTimes.ToArray()[1];
        Assert.InRange(second, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10) + Tolerance);
    }

    [Fact]
    public async Task StampBecomingReadableAfterAnUnreadableBaselineCountsAsAChange()
    {
        var clock = new GrokVirtualClock();
        var auth = new GrokFakeAuth(clock) { UnreadableUntil = TimeSpan.FromSeconds(4) };
        var agent = InternalErrorOnFirstBilling(clock);
        await GrokTestData.Client(agent, clock, auth).FetchBillingAsync();
        var second = agent.BillingTimes.ToArray()[1];
        Assert.InRange(second, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(4) + Tolerance);
    }

    [Fact]
    public async Task WaitsPollOnlyTheStampAndReadTheAuthContentOnceBeforeStart()
    {
        var clock = new GrokVirtualClock();
        var auth = new GrokFakeAuth(clock) { RewriteAfter = TimeSpan.FromSeconds(5) };
        auth.ExpiresAt.Add(clock.Now - TimeSpan.FromHours(1));
        var agent = InternalErrorOnFirstBilling(clock);
        await GrokTestData.Client(agent, clock, auth).FetchBillingAsync();
        Assert.Equal(1, auth.ContentReads);
    }

    [Fact]
    public async Task InitializeIsGivenThirtySecondsAndBillingIsNotSentWithoutAnswer()
    {
        var clock = new GrokVirtualClock();
        var agent = new GrokFakeAgent(clock);
        var error = await Fails(GrokTestData.Client(agent, clock));
        Assert.Equal("grok_timeout", error.Code);
        Assert.Empty(agent.Billing);
        Assert.InRange(agent.ClosedAt!.Value, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30) + Tolerance);
        AssertShutdownOrder(agent);
    }

    [Fact]
    public async Task BillingIsGivenTwentySecondsAndIsNotRetriedOnTimeout()
    {
        var clock = new GrokVirtualClock();
        var agent = new GrokFakeAgent(clock)
        {
            OnRequest = (a, request) => { if (request.GetProperty("method").GetString() == "initialize") GrokTestData.Succeed(a, request); }
        };
        var error = await Fails(GrokTestData.Client(agent, clock));
        Assert.Equal("grok_timeout", error.Code);
        Assert.Single(agent.Billing);
        Assert.InRange(agent.ClosedAt!.Value, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20) + Tolerance);
        AssertShutdownOrder(agent);
    }

    [Fact]
    public async Task ProcessExitingBeforeAnswerIsRpcErrorAndStillShutsDownInOrder()
    {
        var clock = new GrokVirtualClock();
        var agent = new GrokFakeAgent(clock)
        {
            OnRequest = (a, request) =>
            {
                if (request.GetProperty("method").GetString() == "initialize") GrokTestData.Succeed(a, request);
                else a.Exit(3);
            }
        };
        var error = await Fails(GrokTestData.Client(agent, clock));
        Assert.Equal("grok_rpc_error", error.Code);
        Assert.Single(agent.Billing);
        Assert.Equal(new[] { "close", "dispose" }, agent.Events);
    }

    [Fact]
    public async Task AnswerWithoutResultIsParseError()
    {
        var clock = new GrokVirtualClock();
        var agent = new GrokFakeAgent(clock)
        {
            OnRequest = (a, request) =>
            {
                if (request.GetProperty("method").GetString() == "initialize") GrokTestData.Succeed(a, request);
                else a.Emit($"{{\"jsonrpc\":\"2.0\",\"id\":{request.GetProperty("id").GetRawText()}}}");
            }
        };
        Assert.Equal("grok_parse_error", (await Fails(GrokTestData.Client(agent, clock))).Code);
        AssertShutdownOrder(agent);
    }

    [Fact]
    public async Task OtherJsonRpcErrorsAreRpcErrorsAndNotRetried()
    {
        var clock = new GrokVirtualClock();
        var agent = new GrokFakeAgent(clock)
        {
            OnRequest = (a, request) =>
            {
                if (request.GetProperty("method").GetString() == "initialize") GrokTestData.Succeed(a, request);
                else a.ReplyError(request, -32602, "Invalid params");
            }
        };
        var error = await Fails(GrokTestData.Client(agent, clock));
        Assert.Equal("grok_rpc_error", error.Code);
        Assert.Single(agent.Billing);
    }

    [Fact]
    public async Task MissingExecutableIsCliMissingAndNothingIsStarted()
    {
        var clock = new GrokVirtualClock();
        var agent = new GrokFakeAgent(clock);
        var error = await Fails(GrokTestData.Client(agent, clock, executable: () => null));
        Assert.Equal("grok_cli_missing", error.Code);
        Assert.Empty(agent.Lines);
        Assert.Empty(agent.Events);
    }
}
