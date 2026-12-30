using System.ComponentModel;
using System.Text;
using AgentLimitChecker.Core.Providers.Codex;

namespace AgentLimitChecker.Core.Providers.Claude;

/// <summary>呼ばれるたびに公式 CLI の `claude -p /usage` を 1 回だけ実行して使用率を返す。トークンは読まず、API も呼ばない。</summary>
public sealed class ClaudeProvider : IDisposable
{
    internal static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(30);
    internal const string CliArguments = "-p /usage --output-format json --setting-sources \"\" --no-session-persistence --strict-mcp-config --tools \"\"";
    private readonly Func<CodexStartInfo, ICodexProcess> start;
    private readonly Func<string?> executable;
    private readonly IReadOnlyDictionary<string, string> environment;
    private readonly Func<DateTimeOffset> now;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly Func<string, bool> fileExists;
    private readonly Action<string> createDirectory;
    private readonly SemaphoreSlim running = new(1, 1);
    private readonly object gate = new();
    private ICodexProcess? current;
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // 推論が無かったと確かめられない応答の後は、アプリを再起動するまで CLI を起動しない。
    private bool notLocal;
    private bool disposed;

    public ClaudeProvider() : this(null) { }

    internal ClaudeProvider(Func<CodexStartInfo, ICodexProcess>? start, Func<string?>? executable = null,
        IReadOnlyDictionary<string, string>? environment = null, Func<DateTimeOffset>? now = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Func<string, bool>? fileExists = null,
        Action<string>? createDirectory = null)
    {
        this.start = start ?? CodexProcess.Start;
        this.environment = environment ?? CliPaths.CurrentEnvironment();
        this.executable = executable ?? (() => CliPaths.ResolveClaudeExecutable(this.environment));
        this.now = now ?? (() => DateTimeOffset.UtcNow);
        this.delay = delay ?? Task.Delay;
        this.fileExists = fileExists ?? File.Exists;
        this.createDirectory = createDirectory ?? (path => Directory.CreateDirectory(path));
    }

    /// <summary>ログインの完了を、更新時刻と長さの変化だけで検知するためのパス。中身は開かない。</summary>
    public static string CredentialsPath(IReadOnlyDictionary<string, string>? env = null)
    {
        env ??= CliPaths.CurrentEnvironment();
        var dir = CliPaths.Get(env, "CLAUDE_CONFIG_DIR")?.Trim();
        return Path.Combine(string.IsNullOrEmpty(dir) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude") : dir, ".credentials.json");
    }

    // 利用者のプロジェクトを CLI に読ませないため、専用の空のフォルダーで実行する。
    internal static string WorkingDirectory(IReadOnlyDictionary<string, string> env)
    {
        var local = CliPaths.Get(env, "LOCALAPPDATA");
        if (string.IsNullOrEmpty(local)) local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "agent-limit-checker", "claude-usage");
    }

    internal static IReadOnlyDictionary<string, string> BuildChildEnv(IReadOnlyDictionary<string, string> env)
    {
        // ANTHROPIC_API_KEY など、認証の方式を変える変数は通さない。
        string[] allow = ["HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "PROGRAMDATA", "USERNAME", "TEMP", "TMP", "SystemRoot", "windir",
            "PATH", "PATHEXT", "LANG", "LC_ALL", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "CLAUDE_CONFIG_DIR", "CLAUDE_CODE_GIT_BASH_PATH",
            "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "ComSpec", "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "NODE_EXTRA_CA_CERTS"];
        var child = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in allow) if (env.TryGetValue(key, out var value)) child[key] = value;
        return child;
    }

    internal static CodexStartInfo BuildStartInfo(string exe, IReadOnlyDictionary<string, string> env, string workingDirectory,
        Func<string, bool>? fileExists = null)
    {
        fileExists ??= File.Exists;
        var childEnv = BuildChildEnv(env);
        var isScript = exe.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
            exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        if (isScript)
        {
            // npm の shim 越しだと、空文字列の引数が落ちることがある。実体があれば直接起動する。
            var native = Path.Combine(Path.GetDirectoryName(exe) ?? "", "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe");
            if (fileExists(native)) return new(native, CliArguments, childEnv, workingDirectory);
        }
        if (exe.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            var shim = Path.ChangeExtension(exe, ".cmd");
            if (!fileExists(shim))
                return new("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{exe}\" {CliArguments}", childEnv, workingDirectory);
            exe = shim;
        }
        if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            return new(CliPaths.Get(env, "ComSpec") ?? "cmd.exe", $"/d /s /c \"\"{exe}\" {CliArguments}\"", childEnv, workingDirectory);
        return new(exe, CliArguments, childEnv, workingDirectory);
    }

    public async Task<UsageSnapshot> FetchAsync()
    {
        await running.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (gate)
            {
                if (disposed) throw Stopped();
                if (notLocal) throw new ProviderException(ClaudeUsageParser.NotLocalCode, ClaudeUsageParser.NotLocalMessage);
            }
            try { return await RunOnceAsync().ConfigureAwait(false); }
            catch (ProviderException error) when (error.Code == ClaudeUsageParser.NotLocalCode)
            {
                lock (gate) notLocal = true;
                throw;
            }
        }
        finally { running.Release(); }
    }

    private async Task<UsageSnapshot> RunOnceAsync()
    {
        var exe = executable() ?? throw new ProviderException("claude_cli_missing", "Claude Code CLI (claude) が見つかりません。");
        var workingDirectory = WorkingDirectory(environment);
        try { createDirectory(workingDirectory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new ProviderException("claude_cli_error", "Claude Code の作業フォルダーを作成できません。"); }
        ICodexProcess child;
        try { child = start(BuildStartInfo(exe, environment, workingDirectory, fileExists)); }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        { throw new ProviderException("claude_cli_error", "Claude Code を起動できません。"); }
        lock (gate)
        {
            if (disposed) { child.Dispose(); throw Stopped(); }
            current = child;
        }
        var output = new StringBuilder();
        var exited = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ioFailed = false;
        child.Output += line => { lock (output) output.Append(line).Append('\n'); };
        child.Exited += code => exited.TrySetResult(code);
        child.Failed += () => ioFailed = true;
        using var cancel = new CancellationTokenSource();
        try
        {
            child.StartReading();
            child.CloseInput();
            var finished = Task.WhenAll(exited.Task, child.OutputDrained);
            await Task.WhenAny(finished, stopped.Task, delay(CliTimeout, cancel.Token)).ConfigureAwait(false);
            lock (gate) if (disposed) throw Stopped();
            // 打ち切った実行と読み切れなかった応答は、推論が走っていた可能性を否定できない。
            if (!finished.IsCompleted) throw new ProviderException(ClaudeUsageParser.NotLocalCode, "Claude Code の応答がタイムアウトしました。");
            if (ioFailed) throw new ProviderException(ClaudeUsageParser.NotLocalCode, "Claude Code の入出力でエラーが発生しました。");
            string text;
            lock (output) text = output.ToString();
            return ClaudeUsageParser.Parse(text, exited.Task.Result, now());
        }
        finally
        {
            cancel.Cancel();
            lock (gate) current = null;
            child.Dispose();
        }
    }

    private static ProviderException Stopped() => new("claude_cli_error", "Claude Code の取得を停止しました。");

    public void Dispose()
    {
        ICodexProcess? child;
        lock (gate)
        {
            disposed = true;
            child = current;
        }
        stopped.TrySetResult();
        child?.Dispose();
    }
}
