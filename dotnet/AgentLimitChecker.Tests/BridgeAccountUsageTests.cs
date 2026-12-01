using AgentLimitChecker.Core.Providers.Codex;
using System.Text.Json;

namespace AgentLimitChecker.Tests;

public sealed class BridgeAccountUsageTests
{
    [Fact]
    public void ParseDefinition_ReadsFirstFrontMatterValuesAndRemovesCommentsAndQuotes()
    {
        var result = BridgeAccountUsage.ParseDefinition("---\r\ncodex_home: \"~/.codex-subagent\"  # 認証ホーム\r\ncodex_home: ~/.codex-other\r\ncodex_enabled: 'true'\r\ncodex_model: \"model-name\" # モデル\r\n---\r\n本文\r\n");

        Assert.Equal(BridgeDefinitionStatus.Ok, result.Status);
        Assert.Null(result.Reason);
        Assert.Equal("~/.codex-subagent", result.CodexHome);
    }

    [Fact]
    public void ParseDefinition_TreatsMissingEnabledAsEnabled()
    {
        var result = BridgeAccountUsage.ParseDefinition("---\ncodex_home: ~/.codex-subagent\ncodex_model: model\n---\n");

        Assert.Equal(BridgeDefinitionStatus.Ok, result.Status);
        Assert.Null(result.Reason);
    }

    [Fact]
    public void ParseDefinition_ReportsDisabledDefinitionsAndTheirReason()
    {
        var disabledByFlag = BridgeAccountUsage.ParseDefinition("---\ncodex_enabled: false\ncodex_home: ~/.codex-subagent\ncodex_model: model\n---\n");
        var disabledByModel = BridgeAccountUsage.ParseDefinition("---\ncodex_home: ~/.codex-subagent\ncodex_model: \"\"\n---\n");

        Assert.Equal(new(BridgeDefinitionStatus.Disabled, "codex-disabled", "~/.codex-subagent"), disabledByFlag);
        Assert.Equal(new(BridgeDefinitionStatus.Disabled, "model-unset", "~/.codex-subagent"), disabledByModel);
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("TRUE")]
    [InlineData("")]
    public void ParseDefinition_ReportsOtherEnabledValuesAsInvalid(string enabled)
    {
        var result = BridgeAccountUsage.ParseDefinition($"---\ncodex_enabled: {enabled}\ncodex_home: ~/.codex-subagent\ncodex_model: model\n---\n");

        Assert.Equal(BridgeDefinitionStatus.Invalid, result.Status);
        Assert.Equal("bad-enabled", result.Reason);
        Assert.Equal("~/.codex-subagent", result.CodexHome);
    }

    [Theory]
    [InlineData("---\ncodex_model: model\n---\n")]
    [InlineData("---\ncodex_home: \" \"\ncodex_model: model\n---\n")]
    public void ParseDefinition_ReportsMissingHomeAsInvalid(string content)
    {
        var result = BridgeAccountUsage.ParseDefinition(content);

        Assert.Equal(BridgeDefinitionStatus.Invalid, result.Status);
        Assert.Equal("codex-home-unset", result.Reason);
        Assert.Null(result.CodexHome);
    }

    [Theory]
    [InlineData("本文だけ\n")]
    [InlineData("---\ncodex_home: ~/.codex-subagent\n")]
    public void ParseDefinition_ReportsUnreadableFrontMatter(string content)
    {
        var result = BridgeAccountUsage.ParseDefinition(content);

        Assert.Equal(BridgeDefinitionStatus.Unreadable, result.Status);
        Assert.Equal("front-matter-unreadable-user", result.Reason);
        Assert.Null(result.CodexHome);
    }

    [Fact]
    public void ParseDefinition_MatchesEveryBridgeDefinitionContractCase()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "TestData", "BridgeDefinitions");
        var files = Directory.GetFiles(directory, "*.json");
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            var root = document.RootElement;
            var expected = root.GetProperty("expected");
            var result = BridgeAccountUsage.ParseDefinition(root.GetProperty("definition").GetString()!);
            var name = root.GetProperty("description").GetString();

            Assert.True(expected.GetProperty("status").GetString() == result.Status.ToString().ToLowerInvariant(), name);
            Assert.True(expected.GetProperty("reason").GetString() == result.Reason, name);
            Assert.True(expected.GetProperty("codex_home").GetString() == result.CodexHome, name);
            var homeRelative = expected.GetProperty("home_relative").GetString();
            var userHome = Path.Combine(Path.GetTempPath(), "bridge-contract-home");
            var expectedHome = homeRelative is null ? null : CodexHomes.NormalizeHomePath(Path.Combine(userHome, homeRelative));
            Assert.True(expectedHome == BridgeAccountUsage.NormalizeCodexHome(result.CodexHome, userHome), name);
        }
    }

    [Fact]
    public void GetSupplements_CombinesUsesAndMarksAUseDisabledOnlyWhenAllItsDefinitionsAreDisabled()
    {
        using var dir = new ProviderTestDirectory();
        var codexHome = Path.Combine(dir.Root, ".codex-subagent");
        Directory.CreateDirectory(codexHome);
        var definitions = Path.Combine(dir.Root, ".claude", "gpt-agents");
        WriteDefinition(definitions, "impl-hard", "false", "~/.codex-subagent", "model");
        WriteDefinition(definitions, "impl-standard", null, "~/.codex-subagent", "model");
        WriteDefinition(definitions, "codex-subagent", "false", "~/.codex-subagent", "model");
        WriteDefinition(definitions, "codex-review", "false", "~/.codex-subagent", "model");

        var account = Account(codexHome);
        var supplements = BridgeAccountUsage.GetSupplements([account], [], dir.Root);

        Assert.Equal("bridge: サブエージェント ・ bridge: レビュー(定義で無効)", supplements[account.Id]);
    }

    [Fact]
    public void GetSupplements_LeavesUnusedHomesWithoutSupplement()
    {
        using var dir = new ProviderTestDirectory();
        var codexHome = Path.Combine(dir.Root, ".codex-other");
        Directory.CreateDirectory(codexHome);
        var definitions = Path.Combine(dir.Root, ".claude", "gpt-agents");
        WriteDefinition(definitions, "impl-hard", null, "~/.codex-subagent", "model");
        WriteDefinition(definitions, "other", null, "~/.codex-other", "model");

        var account = Account(codexHome);
        var supplements = BridgeAccountUsage.GetSupplements([account], [], dir.Root);

        Assert.Empty(supplements);
    }

    [Fact]
    public void GetSupplements_UsesOnlyKnownDefinitionsAndReturnsNothingWhenBridgeIsNotInstalled()
    {
        using var dir = new ProviderTestDirectory();
        var codexHome = Path.Combine(dir.Root, ".codex-subagent");
        Directory.CreateDirectory(codexHome);
        var account = Account(codexHome);

        Assert.Empty(BridgeAccountUsage.GetSupplements([account], [], dir.Root));
        Assert.Empty(BridgeAccountUsage.GetSupplements([account], [], ""));

        var definitions = Path.Combine(dir.Root, ".claude", "gpt-agents");
        WriteDefinition(definitions, "custom", null, "~/.codex-subagent", "model");
        Assert.Empty(BridgeAccountUsage.GetSupplements([account], [], dir.Root));
    }

    [Fact]
    public void GetSupplements_IncludesMatchingDetailsForMissingAccountRows()
    {
        using var dir = new ProviderTestDirectory();
        var definitions = Path.Combine(dir.Root, ".claude", "gpt-agents");
        WriteDefinition(definitions, "codex-review", null, "~/.codex-retired", "model");

        var supplements = BridgeAccountUsage.GetSupplements([], [".codex-retired"], dir.Root);

        Assert.Equal("bridge: レビュー", supplements[".codex-retired"]);
    }

    [Fact]
    public void GetSupplements_DoesNotMarkInvalidDefinitionsAsDisabled()
    {
        using var dir = new ProviderTestDirectory();
        var codexHome = Path.Combine(dir.Root, ".codex-subagent");
        Directory.CreateDirectory(codexHome);
        var definitions = Path.Combine(dir.Root, ".claude", "gpt-agents");
        WriteDefinition(definitions, "impl-hard", "unexpected", "~/.codex-subagent", "model");

        var account = Account(codexHome);
        var supplements = BridgeAccountUsage.GetSupplements([account], [], dir.Root);

        Assert.Equal("bridge: サブエージェント", supplements[account.Id]);
    }

    [Fact]
    public void GetSupplements_KeysDetectedAccountsByHomeWhenTwoHomesShareALabel()
    {
        using var dir = new ProviderTestDirectory();
        var inUserHome = Path.Combine(dir.Root, ".codex");
        var external = Path.Combine(dir.Root, "accounts", ".codex");
        Directory.CreateDirectory(inUserHome);
        Directory.CreateDirectory(external);
        var definitions = Path.Combine(dir.Root, ".claude", "gpt-agents");
        WriteDefinition(definitions, "codex-review", null, external.Replace('\\', '/'), "model");

        var externalFirst = BridgeAccountUsage.GetSupplements([Account(external), Account(inUserHome)], [], dir.Root);
        var userHomeFirst = BridgeAccountUsage.GetSupplements([Account(inUserHome), Account(external)], [], dir.Root);

        var expected = new Dictionary<string, string> { [CodexHomes.NormalizeHomePath(external)] = "bridge: レビュー" };
        Assert.Equal(expected, externalFirst);
        Assert.Equal(expected, userHomeFirst);
    }

    [Fact]
    public void NormalizeCodexHome_TreatsGitBashDrivePathsLikeWindowsPaths()
    {
        var userHome = Path.Combine(Path.GetTempPath(), "bridge-home");

        Assert.Equal(CodexHomes.NormalizeHomePath(@"E:\Accounts\.codex"),
            BridgeAccountUsage.NormalizeCodexHome("/e/Accounts/.codex", userHome));
        Assert.Null(BridgeAccountUsage.NormalizeCodexHome("relative/.codex", userHome));
    }

    private static CodexAccount Account(string home) => new(
        CodexHomes.NormalizeHomePath(home), Path.GetFileName(home), home, Path.Combine(home, "auth.json"), false);

    private static void WriteDefinition(string directory, string name, string? enabled, string home, string? model)
    {
        Directory.CreateDirectory(directory);
        var lines = new List<string> { "---" };
        if (enabled is not null) lines.Add($"codex_enabled: {enabled}");
        lines.Add($"codex_home: {home}");
        if (model is not null) lines.Add($"codex_model: {model}");
        lines.Add("---");
        File.WriteAllText(Path.Combine(directory, name + ".md"), string.Join('\n', lines));
    }
}
