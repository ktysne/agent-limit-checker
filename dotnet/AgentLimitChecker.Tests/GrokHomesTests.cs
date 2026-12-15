using AgentLimitChecker.Core.Providers.Grok;

namespace AgentLimitChecker.Tests;

// 期待値の出所は docs/design.md の「Grok Build の利用状況」のホーム探索の段落。
public sealed class GrokHomesTests
{
    private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();

    private static ProviderTestDirectory MakeHomeDir()
    {
        var dir = new ProviderTestDirectory();
        dir.FileAt(".grok", "auth.json"); dir.FileAt(".grok-work", "auth.json");
        dir.FileAt(".grok-noauth", "config.toml");
        Directory.CreateDirectory(Path.Combine(dir.Root, ".grok-empty"));
        dir.FileAt(".grokfile");
        dir.FileAt("other", "auth.json"); dir.FileAt(".codex", "auth.json");
        return dir;
    }

    [Fact]
    public void OnlyGrokPrefixedDirectoriesWithAuthJsonAreHomes()
    {
        using var dir = MakeHomeDir();
        var accounts = GrokHomes.DiscoverGrokHomes(dir.Root, Empty);
        Assert.Equal(new[] { ".grok", ".grok-work" }, accounts.Select(a => a.Label).Order());
        Assert.Equal(Path.Combine(dir.Root, ".grok-work"), accounts[1].Home);
        Assert.Equal(Path.Combine(dir.Root, ".grok-work", "auth.json"), accounts[1].AuthFile);
    }

    [Fact]
    public void AccountIdIsGrokColonLowercasedAbsoluteHomePath()
    {
        using var dir = MakeHomeDir();
        var expected = new[] { "grok:" + Path.Combine(dir.Root, ".grok").ToLowerInvariant(), "grok:" + Path.Combine(dir.Root, ".grok-work").ToLowerInvariant() };
        Assert.Equal(expected.Order(), GrokHomes.DiscoverGrokHomes(dir.Root, Empty).Select(a => a.Id).Order());
    }

    [Fact]
    public void SameDirectoryNameInDifferentLocationsGivesDifferentIds()
    {
        using var dir = MakeHomeDir();
        using var elsewhere = new ProviderTestDirectory();
        elsewhere.FileAt(".grok", "auth.json");
        var env = new Dictionary<string, string> { ["GROK_HOME"] = Path.Combine(elsewhere.Root, ".grok") };
        var accounts = GrokHomes.DiscoverGrokHomes(dir.Root, env).Where(a => a.Label == ".grok").ToArray();
        Assert.Equal(2, accounts.Length);
        Assert.NotEqual(accounts[0].Id, accounts[1].Id);
    }

    [Fact]
    public void DefaultHomeIsDotGrokWhenGrokHomeIsUnset()
    {
        using var dir = new ProviderTestDirectory();
        dir.FileAt(".grok-a", "auth.json"); dir.FileAt(".grok", "auth.json");
        var accounts = GrokHomes.DiscoverGrokHomes(dir.Root, Empty);
        Assert.Equal(new[] { (".grok", true), (".grok-a", false) }, accounts.Select(a => (a.Label, a.IsDefault)).Order());
    }

    [Fact]
    public void GrokHomeOverridesTheDefaultAndIsDeduplicatedAgainstTheScannedDirectory()
    {
        using var dir = MakeHomeDir();
        var env = new Dictionary<string, string> { ["GROK_HOME"] = Path.Combine(dir.Root, ".grok-work") };
        var accounts = GrokHomes.DiscoverGrokHomes(dir.Root, env);
        Assert.Equal(new[] { (".grok", false), (".grok-work", true) }, accounts.Select(a => (a.Label, a.IsDefault)).Order());
    }

    [Fact]
    public void GrokHomeOutsideTheUserDirectoryIsAddedWhenItHasAuthJson()
    {
        using var dir = MakeHomeDir();
        using var elsewhere = new ProviderTestDirectory();
        elsewhere.FileAt("custom-grok", "auth.json");
        var env = new Dictionary<string, string> { ["GROK_HOME"] = Path.Combine(elsewhere.Root, "custom-grok") };
        var accounts = GrokHomes.DiscoverGrokHomes(dir.Root, env);
        Assert.Equal(new[] { ".grok", ".grok-work", "custom-grok" }, accounts.Select(a => a.Label).Order());
        var custom = accounts.Single(a => a.Label == "custom-grok");
        Assert.Equal("grok:" + Path.Combine(elsewhere.Root, "custom-grok").ToLowerInvariant(), custom.Id);
        Assert.True(custom.IsDefault);
    }

    [Fact]
    public void SamePathWrittenWithDifferentCaseOrTrailingSeparatorIsOneHome()
    {
        using var dir = MakeHomeDir();
        var env = new Dictionary<string, string> { ["GROK_HOME"] = Path.Combine(dir.Root, ".GROK") + Path.DirectorySeparatorChar };
        var accounts = GrokHomes.DiscoverGrokHomes(dir.Root, env);
        Assert.Single(accounts, a => a.Label.Equals(".grok", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, accounts.Count);
    }

    [Fact]
    public void GrokHomeWithoutAuthJsonIsNotAHome()
    {
        using var dir = MakeHomeDir();
        var env = new Dictionary<string, string> { ["GROK_HOME"] = Path.Combine(dir.Root, "missing") };
        Assert.Equal(new[] { ".grok", ".grok-work" }, GrokHomes.DiscoverGrokHomes(dir.Root, env).Select(a => a.Label).Order());
    }

    [Fact]
    public void NoHomesAreFoundWhenNoDirectoryHasAuthJson()
    {
        using var dir = new ProviderTestDirectory();
        Directory.CreateDirectory(Path.Combine(dir.Root, ".grok"));
        Assert.Empty(GrokHomes.DiscoverGrokHomes(dir.Root, Empty));
    }

    [Theory]
    [InlineData(".grok", "Grok Build")]
    [InlineData(".grok-work", "Grok Build (grok-work)")]
    [InlineData(".grok2", "Grok Build (grok2)")]
    public void DisplayNameDropsTheLeadingDotAndOmitsTheDefaultLabel(string label, string expected) =>
        Assert.Equal(expected, GrokHomes.AccountDisplayName(label));
}
