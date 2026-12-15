using AgentLimitChecker.Core.Providers;

namespace AgentLimitChecker.Tests;

// 探索順は docs/design.md の「Grok Build の利用状況」: GROK_PATH、PATH の grok.exe、%USERPROFILE%\.grok\bin、WinGet の Links。
public sealed class CliPathsGrokTests
{
    private sealed class Layout : IDisposable
    {
        private readonly ProviderTestDirectory dir = new();
        internal string Configured => dir.FileAt("configured", "grok-custom.exe");
        internal string OnPath => dir.FileAt("pathdir", "grok.exe");
        internal string Profile => dir.FileAt("profile", ".grok", "bin", "grok.exe");
        internal string WinGet => dir.FileAt("local", "Microsoft", "WinGet", "Links", "grok.exe");
        internal IReadOnlyDictionary<string, string> Env(bool configured = false, bool path = false, bool profile = false, bool winGet = false)
        {
            var env = new Dictionary<string, string>
            {
                ["USERPROFILE"] = Path.Combine(dir.Root, "profile"),
                ["LOCALAPPDATA"] = Path.Combine(dir.Root, "local"),
                ["PATH"] = Path.Combine(dir.Root, "empty-path") + Path.PathSeparator + (path ? Path.Combine(dir.Root, "pathdir") : Path.Combine(dir.Root, "no-such"))
            };
            if (configured) env["GROK_PATH"] = Configured;
            if (path) _ = OnPath;
            if (profile) _ = Profile;
            if (winGet) _ = WinGet;
            return env;
        }
        public void Dispose() => dir.Dispose();
    }

    [Fact]
    public void GrokPathWinsOverEveryOtherLocation()
    {
        using var layout = new Layout();
        Assert.Equal(layout.Configured, CliPaths.ResolveGrokExecutable(layout.Env(configured: true, path: true, profile: true, winGet: true)));
    }

    [Fact]
    public void ExecutableOnPathWinsOverUserProfileAndWinGet()
    {
        using var layout = new Layout();
        Assert.Equal(layout.OnPath, CliPaths.ResolveGrokExecutable(layout.Env(path: true, profile: true, winGet: true)));
    }

    [Fact]
    public void UserProfileGrokBinWinsOverWinGetLinks()
    {
        using var layout = new Layout();
        Assert.Equal(layout.Profile, CliPaths.ResolveGrokExecutable(layout.Env(profile: true, winGet: true)));
    }

    [Fact]
    public void WinGetLinksIsTheLastResort()
    {
        using var layout = new Layout();
        Assert.Equal(layout.WinGet, CliPaths.ResolveGrokExecutable(layout.Env(winGet: true)));
    }

    [Fact]
    public void NothingIsFoundWhenNoLocationHasGrokExe()
    {
        using var layout = new Layout();
        Assert.Null(CliPaths.ResolveGrokExecutable(layout.Env()));
    }

    [Fact]
    public void MissingUserProfileAndLocalAppDataAreSkippedWithoutSearchingTheCurrentDirectory()
    {
        Assert.Null(CliPaths.ResolveGrokExecutable(new Dictionary<string, string>()));
    }
}
