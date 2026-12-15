using AgentLimitChecker.Core.Providers;
using AgentLimitChecker.Core.Providers.Codex;

namespace AgentLimitChecker.Tests;

// 子プロセスの作業フォルダーと標準入力の終端は、偽物では確かめられないため、PowerShell の小さなスクリプトを実際に起動して確かめる。
public sealed class CodexProcessInputTests
{
    [Fact]
    public async Task ChildRunsInTheRequestedWorkingDirectoryAndSeesEndOfInputAfterCloseInput()
    {
        using var directory = new ProviderTestDirectory();
        var workDir = Path.Combine(directory.Root, "work"); Directory.CreateDirectory(workDir);
        var script = directory.FileAt("probe.ps1");
        File.WriteAllText(script, "[Console]::WriteLine((Get-Location).ProviderPath)\nwhile ($null -ne [Console]::ReadLine()) { }\n[Console]::WriteLine('eof')\n");
        var info = new CodexStartInfo("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\"", CliPaths.CurrentEnvironment(), workDir);
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var eof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var process = CodexProcess.Start(info);
        process.Output += line => { lines.Enqueue(line); if (line == "eof") eof.TrySetResult(); };
        process.Exited += _ => exited.TrySetResult();
        process.StartReading();
        process.WriteLine("hello");
        await Task.Delay(500);
        Assert.False(eof.Task.IsCompleted);
        process.CloseInput();
        await eof.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(Path.GetFullPath(workDir).TrimEnd('\\').ToLowerInvariant(), lines.First().TrimEnd('\\').ToLowerInvariant());
    }
}
