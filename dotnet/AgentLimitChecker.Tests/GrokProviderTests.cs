using System.Text.Json;
using AgentLimitChecker.Core.Providers;
using AgentLimitChecker.Core.Providers.Grok;

namespace AgentLimitChecker.Tests;

// 同じホームの取得は重ねない(進行中なら待つ)。共有か直列かは固定せず、同時に生きる子プロセスの数だけを確かめる。
public sealed class GrokProviderTests
{
    private sealed class Harness
    {
        private readonly object gate = new();
        private readonly List<(GrokFakeAgent Agent, JsonElement Request, string Home)> held = [];
        private int live;
        internal int MaxLive { get; private set; }
        internal int Started { get; private set; }
        internal bool Hold { get; set; }
        internal bool ExecutableMissing { get; set; }
        internal int Percent { get; set; } = 1;
        internal string? BillingOverride { get; set; }
        internal TaskCompletionSource BillingRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal GrokProvider Provider() => new(() => ExecutableMissing ? null : "C:\\grok.exe", home =>
        {
            var clock = new GrokVirtualClock();
            return new GrokClient(home, () => ExecutableMissing ? null : "C:\\grok.exe", _ =>
            {
                var agent = new GrokFakeAgent(clock);
                agent.OnDispose = () => { lock (gate) live--; };
                agent.OnRequest = (a, request) => OnRequest(a, request, home);
                lock (gate) { Started++; live++; MaxLive = Math.Max(MaxLive, live); }
                return agent;
            }, new Dictionary<string, string>(), () => clock.Now, (_, cancel) => Task.Delay(TimeSpan.FromSeconds(3), cancel), _ => GrokAuthState.Missing);
        });

        private void OnRequest(GrokFakeAgent agent, JsonElement request, string home)
        {
            if (request.GetProperty("method").GetString() == "initialize") { agent.ReplyResult(request, GrokTestData.InitializeJson); return; }
            if (Hold)
            {
                Hold = false;
                lock (gate) held.Add((agent, request, home));
                BillingRequested.TrySetResult();
            }
            else agent.ReplyResult(request, Billing(home));
        }

        private string Billing(string home) => BillingOverride ?? $"{{\"config\":{{\"creditUsagePercent\":{Percent}}},\"subscription_tier\":{JsonSerializer.Serialize(home)}}}";

        internal void Release()
        {
            (GrokFakeAgent Agent, JsonElement Request, string Home)[] pending;
            lock (gate) { pending = held.ToArray(); held.Clear(); }
            foreach (var (agent, request, home) in pending) agent.ReplyResult(request, Billing(home));
        }
    }

    [Fact]
    public async Task OverlappingFetchesOfTheSameHomeNeverRunTwoProcessesAtOnce()
    {
        var harness = new Harness { Hold = true, Percent = 10 };
        var provider = harness.Provider();
        var first = provider.FetchAsync("C:\\homes\\.grok");
        await harness.BillingRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = provider.FetchAsync("C:\\HOMES\\.grok\\");
        harness.Release();
        var results = await Task.WhenAll(first, second);
        Assert.Equal(1, harness.MaxLive);
        Assert.All(results, r => Assert.Equal(0.1, r.Weekly!.Utilization));
    }

    [Fact]
    public async Task EachHomeReportsItsOwnUsage()
    {
        var harness = new Harness();
        var provider = harness.Provider();
        harness.Percent = 10;
        var a = await provider.FetchAsync("C:\\homes\\.grok");
        harness.Percent = 20;
        var b = await provider.FetchAsync("C:\\homes\\.grok-work");
        Assert.Equal((0.1, "C:\\homes\\.grok"), (a.Weekly!.Utilization, a.Plan));
        Assert.Equal((0.2, "C:\\homes\\.grok-work"), (b.Weekly!.Utilization, b.Plan));
    }

    [Fact]
    public async Task FetchAfterCompletionAsksAgainInsteadOfReusingTheOldAnswer()
    {
        var harness = new Harness { Percent = 10 };
        var provider = harness.Provider();
        Assert.Equal(0.1, (await provider.FetchAsync("C:\\homes\\.grok")).Weekly!.Utilization);
        harness.Percent = 30;
        Assert.Equal(0.3, (await provider.FetchAsync("C:\\homes\\.grok")).Weekly!.Utilization);
        Assert.Equal(2, harness.Started);
    }

    [Fact]
    public async Task FailedFetchDoesNotBlockTheNextFetchOfTheSameHome()
    {
        var harness = new Harness { ExecutableMissing = true };
        var provider = harness.Provider();
        var error = await Assert.ThrowsAsync<ProviderException>(() => provider.FetchAsync("C:\\homes\\.grok"));
        Assert.Equal("grok_cli_missing", error.Code);
        harness.ExecutableMissing = false;
        Assert.Equal(0.01, (await provider.FetchAsync("C:\\homes\\.grok")).Weekly!.Utilization);
    }

    [Fact]
    public async Task UnparsableBillingResponseIsReportedAsParseError()
    {
        var harness = new Harness { BillingOverride = "{\"config\":{}}" };
        var error = await Assert.ThrowsAsync<ProviderException>(() => harness.Provider().FetchAsync("C:\\homes\\.grok"));
        Assert.Equal("grok_parse_error", error.Code);
    }
}
