using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using AgentLimitChecker.Core.Providers.Codex;

namespace AgentLimitChecker.Core.Providers.Grok;

/// <summary>取得ごとに `grok agent stdio` を起動して `_x.ai/billing` の result を返し、終了させる。手順は docs/design.md の「Grok Build の利用状況」。</summary>
internal sealed class GrokClient
{
    private static readonly TimeSpan InitializeTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BillingTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ExpiredTokenWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RetryAuthWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AuthPollInterval = TimeSpan.FromMilliseconds(250);
    private const int MethodNotFound = -32601;
    private const int AuthRequired = -32000;
    private const int InternalError = -32603;
    private const string LoginMessage = "Grok Build にログインしていません。ターミナルで grok login を実行してください。";

    private readonly string home;
    private readonly Func<string?> executable;
    private readonly Func<CodexStartInfo, ICodexProcess> start;
    private readonly IReadOnlyDictionary<string, string> environment;
    private readonly Func<DateTimeOffset> now;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly Func<string, GrokAuthState> readAuth;
    private readonly Func<string, long?> readStamp;

    internal GrokClient(string home, Func<string?>? executable = null, Func<CodexStartInfo, ICodexProcess>? start = null,
        IReadOnlyDictionary<string, string>? environment = null, Func<DateTimeOffset>? now = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Func<string, GrokAuthState>? readAuth = null, Func<string, long?>? readStamp = null)
    {
        this.home = home;
        this.start = start ?? CodexProcess.Start;
        this.environment = environment ?? CliPaths.CurrentEnvironment();
        this.executable = executable ?? (() => CliPaths.ResolveGrokExecutable(this.environment));
        this.now = now ?? (() => DateTimeOffset.UtcNow);
        this.delay = delay ?? Task.Delay;
        this.readAuth = readAuth ?? GrokAuthState.Read;
        this.readStamp = readStamp ?? GrokAuthState.ReadStamp;
    }

    internal static IReadOnlyDictionary<string, string> BuildChildEnv(IReadOnlyDictionary<string, string> env, string home)
    {
        string[] allow = ["HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "PROGRAMDATA", "USERNAME", "TEMP", "TMP", "SystemRoot", "windir", "PATH", "PATHEXT", "LANG", "LC_ALL", "XDG_CONFIG_HOME", "XDG_CACHE_HOME"];
        var child = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in allow) if (env.TryGetValue(key, out var value)) child[key] = value;
        child["GROK_HOME"] = home;
        return child;
    }

    // 作業フォルダーをホームに固定し、利用者のプロジェクトのフォルダーを agent に読ませない。
    internal static CodexStartInfo BuildStartInfo(string exe, IReadOnlyDictionary<string, string> env, string home) =>
        new(exe, "agent stdio", BuildChildEnv(env, home), home);

    internal async Task<JsonElement> FetchBillingAsync()
    {
        var exe = executable() ?? throw new ProviderException("grok_cli_missing", "Grok Build CLI (grok) が見つかりません。");
        var initial = readAuth(home);
        var expired = initial.ExpiresAt.Count > 0 && initial.ExpiresAt.Max() <= now();
        ICodexProcess child;
        try { child = start(BuildStartInfo(exe, environment, home)); }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            throw new ProviderException("grok_rpc_error", "grok agent stdio を起動できません: " + (ex is Win32Exception win32 ? $"Windows エラー {win32.NativeErrorCode}" : "入出力エラー"));
        }
        var session = new Session(child, delay);
        try
        {
            child.StartReading();
            await session.RequestAsync("initialize", new { protocolVersion = 1, clientCapabilities = new { fs = new { readTextFile = false, writeTextFile = false }, terminal = false } }, InitializeTimeout).ConfigureAwait(false);
            if (expired) await WaitForAuthChangeAsync(child, initial.WriteStamp, ExpiredTokenWait).ConfigureAwait(false);
            var baseline = readStamp(home);
            try { return await BillingAsync(session).ConfigureAwait(false); }
            catch (RpcErrorException error) when (error.Code == InternalError)
            {
                await WaitForAuthChangeAsync(child, baseline, RetryAuthWait).ConfigureAwait(false);
                return await BillingAsync(session).ConfigureAwait(false);
            }
        }
        catch (RpcErrorException error) { throw MapError(error); }
        finally { await session.ShutdownAsync(ExitWait).ConfigureAwait(false); }
    }

    private static async Task<JsonElement> BillingAsync(Session session)
    {
        var envelope = await session.RequestAsync("_x.ai/billing", new { }, BillingTimeout).ConfigureAwait(false);
        return envelope.TryGetProperty("result", out var result) ? result.Clone()
            : throw new ProviderException("grok_parse_error", "Grok Build の応答を解釈できません: result がありません");
    }

    private async Task WaitForAuthChangeAsync(ICodexProcess child, long? baseline, TimeSpan limit)
    {
        var deadline = now() + limit;
        while (!child.HasExited)
        {
            if (readStamp(home) is { } stamp && stamp != baseline) return;
            var remaining = deadline - now();
            if (remaining <= TimeSpan.Zero) return;
            await delay(remaining < AuthPollInterval ? remaining : AuthPollInterval, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static ProviderException MapError(RpcErrorException error)
    {
        var unauthorized = error.Code == AuthRequired
            || (error.Code == InternalError && error.Detail is { } data
                && (data.Contains("401", StringComparison.Ordinal) || data.Contains("nauthorized", StringComparison.Ordinal) || data.Contains("nauthenticated", StringComparison.Ordinal)));
        if (unauthorized) return new ProviderException("grok_unauthorized", LoginMessage);
        var message = error.Message.Length > 200 ? error.Message[..200] : error.Message;
        return new ProviderException("grok_rpc_error", $"Grok Build がエラーを返しました (code {error.Code}): {message}");
    }

    private sealed class RpcErrorException(long code, string message, string? data) : Exception(message)
    {
        internal long Code { get; } = code;
        internal string? Detail { get; } = data;
    }

    /// <summary>1 つの子プロセスとの JSON-RPC のやり取り。agent からの要求には method not found を返し、通知は読み捨てる。</summary>
    private sealed class Session
    {
        private readonly ICodexProcess child;
        private readonly Func<TimeSpan, CancellationToken, Task> delay;
        private readonly object writeGate = new();
        private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> pending = new();
        private readonly TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long nextId;
        private volatile bool finished;

        internal Session(ICodexProcess child, Func<TimeSpan, CancellationToken, Task> delay)
        {
            this.child = child;
            this.delay = delay;
            child.Output += OnOutput;
            child.Exited += code =>
            {
                FailAll(new ProviderException("grok_rpc_error", $"grok agent stdio が終了しました (exit {code?.ToString() ?? "null"})"));
                exited.TrySetResult();
            };
            child.Failed += () => FailAll(new ProviderException("grok_rpc_error", "grok agent stdio の入出力でエラーが発生しました"));
        }

        internal async Task<JsonElement> RequestAsync(string method, object parameters, TimeSpan timeout)
        {
            var id = Interlocked.Increment(ref nextId);
            var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending[id] = completion;
            try
            {
                Write(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }));
                if (!completion.Task.IsCompleted)
                {
                    using var cancel = new CancellationTokenSource();
                    await Task.WhenAny(completion.Task, delay(timeout, cancel.Token)).ConfigureAwait(false);
                    if (!completion.Task.IsCompleted) throw new ProviderException("grok_timeout", $"Grok Build の応答がタイムアウトしました ({method})");
                    cancel.Cancel();
                }
                return await completion.Task.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                throw new ProviderException("grok_rpc_error", "grok agent stdio への書き込みに失敗しました");
            }
            finally { pending.TryRemove(id, out _); }
        }

        // 標準入力を閉じてから終了を待ち、終わらなければ破棄(Job ごと強制終了)する。成功と失敗のどちらでも同じ順序で行う。
        internal async Task ShutdownAsync(TimeSpan exitWait)
        {
            finished = true;
            try
            {
                // 拒否応答の書き込みは読み取りのスレッドから来るため、閉じる処理も同じ排他の中で行う。
                try { lock (writeGate) child.CloseInput(); }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
                if (!child.HasExited && !exited.Task.IsCompleted)
                {
                    using var cancel = new CancellationTokenSource();
                    await Task.WhenAny(exited.Task, delay(exitWait, cancel.Token)).ConfigureAwait(false);
                    cancel.Cancel();
                }
            }
            finally { child.Dispose(); }
        }

        private void Write(string line) { lock (writeGate) child.WriteLine(line); }

        private void OnOutput(string line)
        {
            if (finished) return;
            try
            {
                using var json = JsonDocument.Parse(line);
                var message = json.RootElement;
                if (message.ValueKind != JsonValueKind.Object) return;
                var hasId = message.TryGetProperty("id", out var id) && id.ValueKind is JsonValueKind.Number or JsonValueKind.String;
                if (message.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String)
                {
                    if (hasId) Reject(id);
                    return;
                }
                if (!hasId || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var key) || !pending.TryRemove(key, out var entry)) return;
                if (message.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                    entry.TrySetException(ToException(error));
                else entry.TrySetResult(message.Clone());
            }
            catch (JsonException) { }
        }

        private void Reject(JsonElement id)
        {
            try { Write($"{{\"jsonrpc\":\"2.0\",\"id\":{id.GetRawText()},\"error\":{{\"code\":{MethodNotFound},\"message\":\"Method not found\"}}}}"); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        }

        private static RpcErrorException ToException(JsonElement error)
        {
            var code = error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt64(out var value) ? value : 0;
            var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
            var data = error.TryGetProperty("data", out var d) ? d.GetRawText() : null;
            return new RpcErrorException(code, message, data);
        }

        private void FailAll(ProviderException error)
        {
            foreach (var pair in pending) if (pending.TryRemove(pair.Key, out var entry)) entry.TrySetException(error);
        }
    }
}
