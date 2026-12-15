using AgentLimitChecker.Core.Providers.Codex;

namespace AgentLimitChecker.Core.Providers.Grok;

public sealed record GrokAccount(string Id, string Label, string Home, string AuthFile, bool IsDefault);

public static class GrokHomes
{
    /// <summary>ラベルが ".grok" なら "Grok Build"、それ以外は先頭の "." を除いたラベルを括弧で添える。</summary>
    public static string AccountDisplayName(string label)
    {
        var suffix = label.TrimStart('.');
        return label == ".grok" || suffix.Length == 0 ? "Grok Build" : $"Grok Build ({suffix})";
    }

    public static string DefaultGrokHome(string? homeDir = null, IReadOnlyDictionary<string, string>? env = null)
    {
        var configured = CliPaths.Get(env ?? CliPaths.CurrentEnvironment(), "GROK_HOME");
        return !string.IsNullOrEmpty(configured) ? configured : Path.Combine(homeDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok");
    }

    public static IReadOnlyList<GrokAccount> DiscoverGrokHomes(string? homeDir = null, IReadOnlyDictionary<string, string>? env = null)
    {
        homeDir ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        env ??= CliPaths.CurrentEnvironment();
        var candidates = new List<string>();
        try { candidates.AddRange(Directory.GetFileSystemEntries(homeDir).Where(p => Path.GetFileName(p).StartsWith(".grok", StringComparison.Ordinal))); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        var configured = CliPaths.Get(env, "GROK_HOME");
        if (!string.IsNullOrEmpty(configured)) candidates.Add(configured);
        var defaultKey = CodexHomes.NormalizeHomePath(DefaultGrokHome(homeDir, env));
        var accounts = new Dictionary<string, GrokAccount>();
        foreach (var candidate in candidates)
        {
            try
            {
                var resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
                var key = CodexHomes.NormalizeHomePath(resolved);
                if (accounts.ContainsKey(key) || !Directory.Exists(resolved)) continue;
                var authFile = Path.Combine(resolved, "auth.json");
                if (!File.Exists(authFile)) continue;
                var label = Path.GetFileName(resolved);
                accounts[key] = new("grok:" + label, label, resolved, authFile, key == defaultKey);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
        }
        return accounts.Values.OrderByDescending(a => a.IsDefault).ThenBy(a => a.Label, StringComparer.CurrentCulture).ToArray();
    }
}
