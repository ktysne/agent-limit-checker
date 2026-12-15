using System.Text.Json;
using AgentLimitChecker.Core.Providers.Codex;
using AgentLimitChecker.Core.Providers.Grok;

namespace AgentLimitChecker.Tests;

internal sealed class GrokVirtualClock
{
    private readonly List<Action> beforeDelay = [];
    internal DateTimeOffset Start { get; } = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
    internal DateTimeOffset Now { get; private set; }
    internal TimeSpan Elapsed => Now - Start;
    internal GrokVirtualClock() => Now = Start;
    internal void RunBeforeNextDelay(Action action) => beforeDelay.Add(action);
    internal Task Delay(TimeSpan span, CancellationToken cancellation)
    {
        var actions = beforeDelay.ToArray(); beforeDelay.Clear();
        foreach (var action in actions) action();
        Now += span;
        return Task.CompletedTask;
    }
}

internal sealed class GrokFakeAuth(GrokVirtualClock clock)
{
    internal TimeSpan? RewriteAfter { get; set; }
    internal List<DateTimeOffset> ExpiresAt { get; } = [];
    internal TimeSpan UnreadableFrom { get; set; }
    internal TimeSpan? UnreadableUntil { get; set; }
    internal int ContentReads { get; private set; }
    private long Stamp => RewriteAfter is { } at && clock.Elapsed >= at ? 2 : 1;
    internal GrokAuthState Read(string home) { ContentReads++; return new(Stamp, ExpiresAt.ToArray()); }
    internal long? ReadStamp(string home) => UnreadableUntil is { } until && clock.Elapsed >= UnreadableFrom && clock.Elapsed < until ? null : Stamp;
}

internal sealed class GrokFakeAgent(GrokVirtualClock clock) : ICodexProcess
{
    public bool HasExited { get; private set; }
    public event Action<string>? Output;
    public event Action<int?>? Exited;
    public event Action? Failed;
    internal List<(TimeSpan At, JsonElement Message)> Requests { get; } = [];
    internal List<JsonElement> Replies { get; } = [];
    internal List<string> Lines { get; } = [];
    internal List<string> Events { get; } = [];
    internal bool ExitOnClose { get; set; } = true;
    internal Action<GrokFakeAgent, JsonElement>? OnRequest { get; set; }
    internal TimeSpan? ClosedAt { get; private set; }
    internal TimeSpan? DisposedAt { get; private set; }
    public void StartReading() { }
    public void CloseInput() { Events.Add("close"); ClosedAt = clock.Elapsed; if (ExitOnClose) Exit(0); }
    internal Action? OnDispose { get; set; }
    public void Dispose() { Events.Add("dispose"); DisposedAt = clock.Elapsed; HasExited = true; OnDispose?.Invoke(); }
    public void WriteLine(string line)
    {
        Lines.Add(line);
        var message = JsonDocument.Parse(line).RootElement.Clone();
        if (message.TryGetProperty("method", out _)) { Requests.Add((clock.Elapsed, message)); OnRequest?.Invoke(this, message); }
        else Replies.Add(message);
    }
    internal void Emit(string line) => Output?.Invoke(line);
    internal void Exit(int code) { HasExited = true; Exited?.Invoke(code); }
    internal void Fail() => Failed?.Invoke();
    internal void ReplyResult(JsonElement request, string result) => Emit($"{{\"jsonrpc\":\"2.0\",\"id\":{request.GetProperty("id").GetRawText()},\"result\":{result}}}");
    internal void ReplyError(JsonElement request, int code, string message = "error", string? data = null) =>
        Emit($"{{\"jsonrpc\":\"2.0\",\"id\":{request.GetProperty("id").GetRawText()},\"error\":{{\"code\":{code},\"message\":\"{message}\"{(data == null ? "" : ",\"data\":" + data)}}}}}");
    internal IEnumerable<JsonElement> Billing => Requests.Where(r => r.Message.GetProperty("method").GetString() == "_x.ai/billing").Select(r => r.Message);
    internal IEnumerable<TimeSpan> BillingTimes => Requests.Where(r => r.Message.GetProperty("method").GetString() == "_x.ai/billing").Select(r => r.At);
}

internal static class GrokTestData
{
    internal const string BillingJson = "{\"config\":{\"creditUsagePercent\":1,\"currentPeriod\":{\"type\":\"USAGE_PERIOD_TYPE_WEEKLY\",\"end\":\"2026-12-22T07:53:49.647+00:00\"},\"prepaidBalance\":{\"val\":0}},\"subscription_tier\":\"SuperGrok Lite\"}";
    internal const string InitializeJson = "{\"protocolVersion\":1,\"agentCapabilities\":{}}";

    internal static void Succeed(GrokFakeAgent agent, JsonElement request)
    {
        switch (request.GetProperty("method").GetString())
        {
            case "initialize": agent.ReplyResult(request, InitializeJson); break;
            case "_x.ai/billing": agent.ReplyResult(request, BillingJson); break;
        }
    }

    internal static GrokClient Client(GrokFakeAgent agent, GrokVirtualClock clock, GrokFakeAuth? auth = null, Action<CodexStartInfo>? capture = null,
        string home = "C:\\grok-home", Func<string?>? executable = null)
    {
        auth ??= new GrokFakeAuth(clock);
        return new GrokClient(home, executable ?? (() => "C:\\tools\\grok.exe"), info => { capture?.Invoke(info); return agent; },
            new Dictionary<string, string> { ["PATH"] = "C:\\Windows", ["SECRET_VAR"] = "x" }, () => clock.Now, clock.Delay, auth.Read, auth.ReadStamp);
    }
}
