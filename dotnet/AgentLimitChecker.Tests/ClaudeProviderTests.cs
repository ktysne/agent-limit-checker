using System.ComponentModel;
using System.Globalization;
using AgentLimitChecker.Core.Providers;
using AgentLimitChecker.Core.Providers.Claude;
using AgentLimitChecker.Core.Providers.Codex;

namespace AgentLimitChecker.Tests;

public sealed class ClaudeProviderTests
{
    private const string UsageBody = "Current session: 4% used · resets Dec 25, 8pm (Asia/Tokyo)\nCurrent week (all models): 2% used · resets Dec 30, 7pm (Asia/Tokyo)\n";
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-25T05:00:00Z", CultureInfo.InvariantCulture);
    private const string ExpectedArguments = "-p /usage --output-format json --setting-sources \"\" --no-session-persistence --strict-mcp-config --tools \"\"";
    private static readonly string[] ExpectedArgumentList =
        ["-p", "/usage", "--output-format", "json", "--setting-sources", "", "--no-session-persistence", "--strict-mcp-config", "--tools", ""];

    private static string Json(string body, int turns = 0, string cost = "0", bool isError = false) =>
        $"{{\"is_error\":{(isError ? "true" : "false")},\"num_turns\":{turns},\"total_cost_usd\":{cost},\"local_command\":\"usage\",\"result\":{System.Text.Json.JsonSerializer.Serialize(body)}}}";

    private static IReadOnlyDictionary<string, string> Env() => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["PATH"] = "C:\\Windows", ["SystemRoot"] = "C:\\Windows", ["LOCALAPPDATA"] = "C:\\Users\\u\\AppData\\Local",
        ["APPDATA"] = "C:\\Users\\u\\AppData\\Roaming", ["USERPROFILE"] = "C:\\Users\\u", ["ComSpec"] = "C:\\Windows\\System32\\cmd.exe",
        ["CLAUDE_CONFIG_DIR"] = "D:\\claude-config", ["CLAUDE_CODE_GIT_BASH_PATH"] = "C:\\Git\\bash.exe",
        ["ProgramFiles"] = "C:\\Program Files", ["ProgramFiles(x86)"] = "C:\\Program Files (x86)", ["ProgramW6432"] = "C:\\Program Files",
        ["HTTP_PROXY"] = "http://proxy:8080", ["HTTPS_PROXY"] = "http://proxy:8443", ["NO_PROXY"] = "localhost", ["NODE_EXTRA_CA_CERTS"] = "C:\\ca.pem",
        ["ANTHROPIC_API_KEY"] = "sk-ant-secret", ["ANTHROPIC_AUTH_TOKEN"] = "token", ["ANTHROPIC_BASE_URL"] = "https://example.invalid",
        ["CLAUDE_CODE_OAUTH_TOKEN"] = "oauth", ["CLAUDE_CODE_USE_BEDROCK"] = "1", ["CODEX_HOME"] = "C:\\codex", ["SECRET_VAR"] = "x"
    };

    private sealed class FakeClaudeProcess : ICodexProcess
    {
        private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HasExited { get; private set; }
        public bool Disposed { get; private set; }
        public int StartReadingCalls { get; private set; }
        public int CloseInputCalls { get; private set; }
        public Action<FakeClaudeProcess>? OnStartReading { get; set; }
        public event Action<string>? Output;
        public event Action<int?>? Exited;
        public event Action? Failed;
        public Task OutputDrained => drained.Task;
        public void StartReading() { StartReadingCalls++; OnStartReading?.Invoke(this); }
        public void CloseInput() => CloseInputCalls++;
        public void WriteLine(string line) => throw new InvalidOperationException("標準入力へは書かない");
        public void Dispose() { Disposed = true; HasExited = true; }
        public void Emit(string line) => Output?.Invoke(line);
        public void CompleteOutput() => drained.TrySetResult();
        public void Exit(int code) { HasExited = true; Exited?.Invoke(code); }
        public void Fail() => Failed?.Invoke();
        public FakeClaudeProcess Replies(string stdout, int exitCode = 0)
        {
            OnStartReading = p => { p.Emit(stdout); p.CompleteOutput(); p.Exit(exitCode); };
            return this;
        }
    }

    private static ClaudeProvider Provider(Func<CodexStartInfo, ICodexProcess> start, Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<string?>? executable = null, IReadOnlyDictionary<string, string>? env = null, Action<string>? createDirectory = null) =>
        new(start, executable ?? (() => "C:\\tools\\claude.exe"), env ?? Env(), () => Now, delay ?? ((_, token) => Task.Delay(Timeout.Infinite, token)),
            _ => false, createDirectory ?? (_ => { }));

    private static Task<UsageSnapshot> Fetch(ClaudeProvider provider) => provider.FetchAsync();

    private static async Task<ProviderException> FailureOf(Task<UsageSnapshot> task) =>
        Assert.IsAssignableFrom<ProviderException>(await Record.ExceptionAsync(() => task));

    [Fact]
    public async Task 応答を読んで使用率を返し_標準入力を閉じて子プロセスを片づける()
    {
        var child = new FakeClaudeProcess().Replies(Json(UsageBody));
        using var provider = Provider(_ => child);

        var snapshot = await Fetch(provider);

        Assert.Equal(.04, snapshot.FiveHour!.Utilization);
        Assert.Equal(.02, snapshot.Weekly!.Utilization);
        Assert.Equal(1, child.StartReadingCalls);
        Assert.Equal(1, child.CloseInputCalls);
        Assert.True(child.Disposed);
    }

    [Fact]
    public async Task 起動する引数と作業フォルダーは決まった値になる()
    {
        CodexStartInfo? captured = null;
        string? created = null;
        using var provider = Provider(info => { captured = info; return new FakeClaudeProcess().Replies(Json(UsageBody)); },
            createDirectory: path => created = path);

        await Fetch(provider);

        Assert.Equal("C:\\tools\\claude.exe", captured!.FileName);
        Assert.Equal(ExpectedArguments, captured.Arguments);
        Assert.Equal("C:\\Users\\u\\AppData\\Local\\agent-limit-checker\\claude-usage", captured.WorkingDirectory);
        Assert.Equal(captured.WorkingDirectory, created);
    }

    [Fact]
    public async Task 子プロセスの環境は許可した変数だけで_認証の方式を変える変数は渡さない()
    {
        CodexStartInfo? captured = null;
        using var provider = Provider(info => { captured = info; return new FakeClaudeProcess().Replies(Json(UsageBody)); });

        await Fetch(provider);

        string[] expected = ["PATH", "SystemRoot", "LOCALAPPDATA", "APPDATA", "USERPROFILE", "ComSpec", "CLAUDE_CONFIG_DIR", "CLAUDE_CODE_GIT_BASH_PATH",
            "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "NODE_EXTRA_CA_CERTS"];
        Assert.Equal(expected.Order(StringComparer.OrdinalIgnoreCase), captured!.Environment.Keys.Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal("D:\\claude-config", captured.Environment["CLAUDE_CONFIG_DIR"]);
        Assert.Equal("http://proxy:8443", captured.Environment["HTTPS_PROXY"]);
    }

    [Theory]
    [InlineData("ANTHROPIC_API_KEY")]
    [InlineData("ANTHROPIC_AUTH_TOKEN")]
    [InlineData("ANTHROPIC_BASE_URL")]
    [InlineData("CLAUDE_CODE_OAUTH_TOKEN")]
    [InlineData("CLAUDE_CODE_USE_BEDROCK")]
    [InlineData("CODEX_HOME")]
    [InlineData("SECRET_VAR")]
    public void 許可していない変数は子プロセスの環境に入らない(string name) =>
        Assert.DoesNotContain(name, ClaudeProvider.BuildChildEnv(Env()).Keys, StringComparer.OrdinalIgnoreCase);

    [Theory]
    [InlineData("C:\\tools\\claude.exe", "C:\\tools\\claude.exe", ExpectedArguments)]
    [InlineData("C:\\npm\\claude.cmd", "C:\\Windows\\System32\\cmd.exe", "/d /s /c \"\"C:\\npm\\claude.cmd\" " + ExpectedArguments + "\"")]
    [InlineData("C:\\npm\\claude.bat", "C:\\Windows\\System32\\cmd.exe", "/d /s /c \"\"C:\\npm\\claude.bat\" " + ExpectedArguments + "\"")]
    public void 実行ファイルの種類ごとの起動方法を決める(string exe, string fileName, string arguments)
    {
        var info = ClaudeProvider.BuildStartInfo(exe, Env(), "W", _ => false);

        Assert.Equal(fileName, info.FileName);
        Assert.Equal(arguments, info.Arguments);
        Assert.Equal("W", info.WorkingDirectory);
    }

    [Fact]
    public void ps1だけのときは同じフォルダーのcmdを使い_無ければpowershellのFileで起動する()
    {
        var withCmd = ClaudeProvider.BuildStartInfo("C:\\npm\\claude.ps1", Env(), "W", path => path == "C:\\npm\\claude.cmd");
        var onlyPs1 = ClaudeProvider.BuildStartInfo("C:\\npm\\claude.ps1", Env(), "W", _ => false);

        Assert.Equal("C:\\Windows\\System32\\cmd.exe", withCmd.FileName);
        Assert.Equal("/d /s /c \"\"C:\\npm\\claude.cmd\" " + ExpectedArguments + "\"", withCmd.Arguments);
        Assert.Equal("powershell.exe", onlyPs1.FileName);
        Assert.Equal("-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"C:\\npm\\claude.ps1\" " + ExpectedArguments, onlyPs1.Arguments);
    }

    [Theory]
    [InlineData("claude.ps1")]
    [InlineData("claude.cmd")]
    [InlineData("claude.bat")]
    public void npmのshimの隣に実体があれば実体を直接起動する(string shim)
    {
        const string native = "C:\\npm\\node_modules\\@anthropic-ai\\claude-code\\bin\\claude.exe";

        var info = ClaudeProvider.BuildStartInfo("C:\\npm\\" + shim, Env(), "W", path => path == native);

        Assert.Equal(native, info.FileName);
        Assert.Equal(ExpectedArguments, info.Arguments);
    }

    [Fact]
    public async Task 実行ファイルが無ければ起動せずclaude_cli_missingにする()
    {
        var started = 0;
        using var provider = Provider(_ => { started++; return new FakeClaudeProcess(); }, executable: () => null);

        var error = await FailureOf(Fetch(provider));

        Assert.Equal("claude_cli_missing", error.Code);
        Assert.Equal(0, started);
    }

    [Fact]
    public async Task 作業フォルダーを作れなければ起動せずCLIのエラーにする()
    {
        var started = 0;
        using var provider = Provider(_ => { started++; return new FakeClaudeProcess(); }, createDirectory: _ => throw new IOException("denied"));

        var error = await FailureOf(Fetch(provider));

        Assert.Equal("claude_cli_error", error.Code);
        Assert.Equal(0, started);
    }

    [Fact]
    public async Task 起動に失敗したらCLIのエラーにする()
    {
        using var provider = Provider(_ => throw new Win32Exception(2));

        Assert.Equal("claude_cli_error", (await FailureOf(Fetch(provider))).Code);
    }

    [Fact]
    public async Task 終了しなければ30秒で打ち切り_子プロセスを終了させ_以後は起動しない()
    {
        var child = new FakeClaudeProcess();
        var delays = new List<TimeSpan>();
        var started = 0;
        using var provider = Provider(_ => { started++; return child; }, delay: (span, _) => { delays.Add(span); return Task.CompletedTask; });

        var error = await FailureOf(Fetch(provider));
        var second = await FailureOf(Fetch(provider));

        Assert.Equal("claude_usage_not_local", error.Code);
        Assert.Equal("claude_usage_not_local", second.Code);
        Assert.Equal(1, started);
        Assert.Equal(TimeSpan.FromSeconds(30), Assert.Single(delays));
        Assert.True(child.Disposed);
    }

    [Fact]
    public async Task 終了の通知が最後の出力より先に届いても全行を読んでから解析する()
    {
        var child = new FakeClaudeProcess
        {
            OnStartReading = p =>
            {
                p.Exit(0);
                p.Emit(Json(UsageBody));
                p.CompleteOutput();
            }
        };
        using var provider = Provider(_ => child);

        Assert.Equal(.04, (await Fetch(provider)).FiveHour!.Utilization);
    }

    [Fact]
    public async Task 整形されて複数行に分かれたJSONも連結して読む()
    {
        var pretty = System.Text.Json.JsonSerializer.Serialize(System.Text.Json.JsonDocument.Parse(Json(UsageBody)).RootElement,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        var child = new FakeClaudeProcess
        {
            OnStartReading = p =>
            {
                foreach (var line in pretty.Split('\n')) p.Emit(line.TrimEnd('\r'));
                p.CompleteOutput();
                p.Exit(0);
            }
        };
        using var provider = Provider(_ => child);

        Assert.Equal(.04, (await Fetch(provider)).FiveHour!.Utilization);
    }

    [Fact]
    public async Task 出力を読み切れなければ推論の有無を確かめられないので_以後は起動しない()
    {
        var started = 0;
        using var provider = Provider(_ =>
        {
            started++;
            return new FakeClaudeProcess { OnStartReading = p => { p.Fail(); p.CompleteOutput(); p.Exit(0); } };
        });

        Assert.Equal("claude_usage_not_local", (await FailureOf(Fetch(provider))).Code);
        Assert.Equal("claude_usage_not_local", (await FailureOf(Fetch(provider))).Code);
        Assert.Equal(1, started);
    }

    [Fact]
    public async Task CLIのエラー文言に生の出力を含めない()
    {
        using var provider = Provider(_ => new FakeClaudeProcess().Replies("SECRET-RAW-OUTPUT", 3));

        var error = await FailureOf(Fetch(provider));

        Assert.Equal("claude_cli_error", error.Code);
        Assert.DoesNotContain("SECRET-RAW-OUTPUT", error.Message);
    }

    [Fact]
    public async Task 推論が走った応答の後は_再起動するまでCLIを起動せず同じエラーを返す()
    {
        var started = 0;
        using var provider = Provider(_ =>
        {
            started++;
            return new FakeClaudeProcess().Replies(Json(UsageBody, turns: 1, cost: "0.02"));
        });

        var first = await FailureOf(Fetch(provider));
        var second = await FailureOf(Fetch(provider));
        var third = await FailureOf(Fetch(provider));

        Assert.All(new[] { first, second, third }, e => Assert.Equal("claude_usage_not_local", e.Code));
        Assert.Equal(first.Message, third.Message);
        Assert.Equal(1, started);
    }

    // 結果の種類を固定の種から並べ、安全装置が働いた後に CLI が起動されないことを 1 手ごとに確かめる。
    [Fact]
    public async Task 取得の順序を変えても安全装置の後にCLIが起動しない()
    {
        var random = new Random(20261225);
        for (var round = 0; round < 20; round++)
        {
            var plan = new Queue<string>();
            var started = 0;
            using var provider = Provider(_ =>
            {
                started++;
                return plan.Dequeue() switch
                {
                    "ok" => new FakeClaudeProcess().Replies(Json(UsageBody)),
                    "loggedOut" => new FakeClaudeProcess().Replies(Json("Estimated cost: $0.0000\n")),
                    "exit" => new FakeClaudeProcess().Replies("", 1),
                    "notJson" => new FakeClaudeProcess().Replies("hello", 0),
                    "inference" => new FakeClaudeProcess().Replies(Json(UsageBody, turns: 2, cost: "0.1")),
                    _ => throw new InvalidOperationException()
                };
            });
            var latched = false;
            for (var step = 0; step < 15; step++)
            {
                var kind = new[] { "ok", "loggedOut", "exit", "notJson", "inference" }[random.Next(5)];
                plan.Enqueue(kind);
                var before = started;
                var wasLatched = latched;
                var failure = await Record.ExceptionAsync(() => Fetch(provider));

                var expectedCode = latched ? "claude_usage_not_local" : kind switch
                {
                    "ok" => null, "loggedOut" => "claude_unauthorized", "exit" => "claude_cli_error", _ => "claude_usage_not_local"
                };
                Assert.Equal(expectedCode, (failure as ProviderException)?.Code);
                Assert.Equal(wasLatched ? before : before + 1, started);
                if (wasLatched) plan.Clear();
                if (expectedCode == "claude_usage_not_local") latched = true;
            }
        }
    }

    [Fact]
    public async Task 取得の最中に破棄すると子プロセスを終了させ_待たずに失敗する()
    {
        var child = new FakeClaudeProcess();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        child.OnStartReading = _ => reading.SetResult();
        var provider = Provider(_ => child);
        var fetch = Fetch(provider);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));

        provider.Dispose();
        var error = await FailureOf(fetch).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("claude_cli_error", error.Code);
        Assert.True(child.Disposed);
    }

    [Fact]
    public async Task 破棄した後は取得してもCLIを起動しない()
    {
        var started = 0;
        var provider = Provider(_ => { started++; return new FakeClaudeProcess(); });
        provider.Dispose();

        await FailureOf(Fetch(provider));

        Assert.Equal(0, started);
    }

    [Fact]
    public void 資格情報ファイルの場所は設定フォルダーの環境変数に従う()
    {
        Assert.Equal(Path.Combine("D:\\claude-config", ".credentials.json"), ClaudeProvider.CredentialsPath(Env()));
        var withoutConfig = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", ".credentials.json"),
            ClaudeProvider.CredentialsPath(withoutConfig));
    }

    // 実際の子プロセスを起動し、空文字列の引数が npm の cmd と ps1 のどちらの経路でも空の 1 引数として届くことを確かめる。
    // 起動するのは、引数を記録して固定の JSON を返すだけの偽の claude である。
    [Theory]
    [InlineData("cmd")]
    [InlineData("ps1")]
    public async Task 空文字列の引数が実際の子プロセスにも空の1引数として届く(string shim)
    {
        using var directory = new ProviderTestDirectory();
        var bin = Path.Combine(directory.Root, "npm");
        Directory.CreateDirectory(bin);
        var recorder = string.Join("\r\n",
            "$args | ForEach-Object { '<' + $_ + '>' } | Set-Content -Encoding ASCII \"$PSScriptRoot\\args.txt\"",
            "(Get-Location).Path | Set-Content -Encoding ASCII \"$PSScriptRoot\\cwd.txt\"",
            "[string]$env:ANTHROPIC_API_KEY | Set-Content -Encoding ASCII \"$PSScriptRoot\\key.txt\"",
            "Write-Output '{\"is_error\":false,\"num_turns\":0,\"total_cost_usd\":0,\"local_command\":\"usage\",\"result\":\"Current session: 4% used\"}'");
        string exe;
        if (shim == "cmd")
        {
            File.WriteAllText(Path.Combine(bin, "record.ps1"), recorder);
            exe = Path.Combine(bin, "claude.cmd");
            File.WriteAllText(exe, "@echo off\r\npowershell.exe -NoProfile -ExecutionPolicy Bypass -File \"%~dp0record.ps1\" %*\r\n");
        }
        else
        {
            exe = Path.Combine(bin, "claude.ps1");
            File.WriteAllText(exe, recorder);
        }
        var env = new Dictionary<string, string>(Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string)e.Value!), StringComparer.OrdinalIgnoreCase)
        {
            ["LOCALAPPDATA"] = directory.Root, ["ANTHROPIC_API_KEY"] = "sk-ant-secret"
        };
        using var provider = new ClaudeProvider(null, () => exe, env, () => Now);

        var snapshot = await Fetch(provider).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(.04, snapshot.FiveHour!.Utilization);
        Assert.Equal(ExpectedArgumentList.Select(a => "<" + a + ">"), File.ReadAllLines(Path.Combine(bin, "args.txt")));
        Assert.Equal(Path.Combine(directory.Root, "agent-limit-checker", "claude-usage"), File.ReadAllLines(Path.Combine(bin, "cwd.txt")).Single());
        Assert.Equal("", File.ReadAllLines(Path.Combine(bin, "key.txt")).SingleOrDefault() ?? "");
    }
}
