using System.Security;
using System.Text.RegularExpressions;

namespace AgentLimitChecker.Core.Providers.Codex;

public enum BridgeDefinitionStatus { Ok, Disabled, Invalid, Unreadable }

public sealed record BridgeDefinitionReadResult(BridgeDefinitionStatus Status, string? Reason, string? CodexHome);

public static class BridgeAccountUsage
{
    private sealed record DefinitionFile(string Name, string Use);
    private sealed record ReadDefinition(DefinitionFile File, BridgeDefinitionReadResult Result);

    private static readonly DefinitionFile[] DefinitionFiles =
    [
        new("impl-hard", "サブエージェント"),
        new("impl-standard", "サブエージェント"),
        new("impl-light", "サブエージェント"),
        new("codex-subagent", "サブエージェント"),
        new("codex-review", "レビュー")
    ];

    public static BridgeDefinitionReadResult ParseDefinition(string content)
    {
        var fields = ReadFrontMatter(content);
        if (fields is null) return new(BridgeDefinitionStatus.Unreadable, "front-matter-unreadable-user", null);

        fields.TryGetValue("codex_enabled", out var enabled);
        var hasEnabled = fields.ContainsKey("codex_enabled");
        fields.TryGetValue("codex_home", out var codexHome);
        fields.TryGetValue("codex_model", out var model);
        if (string.IsNullOrWhiteSpace(codexHome)) codexHome = null;

        if (hasEnabled && enabled is not ("true" or "false"))
            return new(BridgeDefinitionStatus.Invalid, "bad-enabled", codexHome);
        if (enabled == "false")
            return new(BridgeDefinitionStatus.Disabled, "codex-disabled", codexHome);
        if (string.IsNullOrWhiteSpace(codexHome))
            return new(BridgeDefinitionStatus.Invalid, "codex-home-unset", codexHome);
        if (string.IsNullOrWhiteSpace(model))
            return new(BridgeDefinitionStatus.Disabled, "model-unset", codexHome);
        return new(BridgeDefinitionStatus.Ok, null, codexHome);
    }

    public static IReadOnlyDictionary<string, string> GetSupplements(
        IReadOnlyList<CodexAccount> accounts, IEnumerable<string> missingAccountLabels, string userHome)
    {
        if (string.IsNullOrWhiteSpace(userHome)) return new Dictionary<string, string>();
        var directory = Path.Combine(userHome, ".claude", "gpt-agents");
        if (!Directory.Exists(directory)) return new Dictionary<string, string>();

        var definitions = new List<ReadDefinition>();
        foreach (var file in DefinitionFiles)
        {
            var path = Path.Combine(directory, file.Name + ".md");
            if (!File.Exists(path)) continue;
            try { definitions.Add(new(file, ParseDefinition(File.ReadAllText(path)))); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
            {
                definitions.Add(new(file, new(BridgeDefinitionStatus.Unreadable, "unreadable", null)));
            }
        }

        var supplements = new Dictionary<string, string>();
        // 設定パネルの行はラベルで決まり、同名のホームは先頭を指す。補足も同じアカウントのものにする。
        var seenLabels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var account in accounts)
        {
            if (!seenLabels.Add(account.Label)) continue;
            var supplement = SupplementForHome(definitions, account.Home, userHome);
            if (supplement is not null) supplements[account.Label] = supplement;
        }
        foreach (var label in missingAccountLabels)
        {
            if (!seenLabels.Add(label)) continue;
            var supplement = SupplementForHome(definitions, Path.Combine(userHome, label), userHome);
            if (supplement is not null) supplements[label] = supplement;
        }
        return supplements;
    }

    private static string? SupplementForHome(IReadOnlyList<ReadDefinition> definitions, string home, string userHome)
    {
        string normalizedHome;
        try { normalizedHome = CodexHomes.NormalizeHomePath(home); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        var uses = new List<string>();
        foreach (var use in new[] { "サブエージェント", "レビュー" })
        {
            var matching = definitions.Where(definition => definition.File.Use == use &&
                NormalizeCodexHome(definition.Result.CodexHome, userHome) == normalizedHome).ToArray();
            if (matching.Length == 0) continue;
            uses.Add($"bridge: {use}{(matching.All(definition => definition.Result.Status == BridgeDefinitionStatus.Disabled) ? "(定義で無効)" : "")}");
        }
        return uses.Count == 0 ? null : string.Join(" ・ ", uses);
    }

    /// <summary>定義の codex_home を展開して正規化する。絶対パスにならない値は null を返す。</summary>
    public static string? NormalizeCodexHome(string? codexHome, string userHome)
    {
        if (string.IsNullOrWhiteSpace(codexHome)) return null;
        // 展開の規則は bridge のラッパーと同じにする(TestData/BridgeDefinitions/README.md)。
        var home = userHome.Replace('\\', '/');
        var expanded = codexHome.Replace('\\', '/');
        if (expanded == "~") expanded = home;
        else if (expanded.StartsWith("~/", StringComparison.Ordinal)) expanded = home + "/" + expanded[2..];
        expanded = expanded.Replace("$USERPROFILE", home, StringComparison.Ordinal)
            .Replace("%USERPROFILE%", home, StringComparison.Ordinal);
        // Git Bash の表記(/e/...)は、ラッパーが cygpath で E:/... と同じホームに解決する。
        expanded = Regex.Replace(expanded, "^/([A-Za-z])/", "$1:/");
        if (!Path.IsPathFullyQualified(expanded)) return null;
        try { return CodexHomes.NormalizeHomePath(expanded); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static Dictionary<string, string>? ReadFrontMatter(string content)
    {
        using var reader = new StringReader(content);
        if (reader.ReadLine()?.TrimEnd('\r') != "---") return null;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            line = line.TrimEnd('\r');
            if (line == "---") return fields;
            foreach (var key in new[] { "codex_enabled", "codex_home", "codex_model" })
            {
                var prefix = key + ":";
                if (!line.StartsWith(prefix, StringComparison.Ordinal) || fields.ContainsKey(key)) continue;
                var value = Regex.Replace(line[prefix.Length..], @"\s+#.*$", "").Trim();
                if (value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0])
                    value = value[1..^1];
                fields.Add(key, value);
                break;
            }
        }
        return null;
    }
}
