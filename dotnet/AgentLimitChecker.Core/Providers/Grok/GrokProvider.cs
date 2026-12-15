using AgentLimitChecker.Core.Providers.Codex;

namespace AgentLimitChecker.Core.Providers.Grok;

public sealed class GrokProvider
{
    private readonly Func<string, GrokClient> create;
    private readonly Dictionary<string, Task<UsageSnapshot>> inFlight = new();
    private readonly object gate = new();

    public GrokProvider() : this(executable: null) { }
    internal GrokProvider(Func<string?>? executable = null, Func<string, GrokClient>? create = null) =>
        this.create = create ?? (home => new GrokClient(home, executable));

    /// <summary>同じホームの取得が進行中なら、新しく起動せずその結果を待つ。</summary>
    public Task<UsageSnapshot> FetchAsync(string home)
    {
        var key = CodexHomes.NormalizeHomePath(home);
        lock (gate)
        {
            if (inFlight.TryGetValue(key, out var running)) return running;
            // RunAsync は最初の await で戻り、登録の前に完了しない。
            return inFlight[key] = RunAsync(home, key);
        }
    }

    private async Task<UsageSnapshot> RunAsync(string home, string key)
    {
        try
        {
            await Task.Yield();
            return GrokUsageParser.Parse(await create(home).FetchBillingAsync().ConfigureAwait(false));
        }
        finally { lock (gate) inFlight.Remove(key); }
    }
}
