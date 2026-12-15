using System.Globalization;
using System.Text.Json;

namespace AgentLimitChecker.Core.Providers.Grok;

/// <summary>auth.json の更新時刻(WriteStamp、変化で token の更新を判断する)と全エントリの expires_at。token の値は読まない。</summary>
internal sealed record GrokAuthState(long? WriteStamp, IReadOnlyList<DateTimeOffset> ExpiresAt)
{
    internal static readonly GrokAuthState Missing = new(null, []);

    internal static GrokAuthState Read(string home)
    {
        var path = Path.Combine(home, "auth.json");
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return Missing;
            return new(file.LastWriteTimeUtc.Ticks, ParseExpiresAt(File.ReadAllBytes(path)));
        }
        catch (IOException) { return Missing; }
        catch (UnauthorizedAccessException) { return Missing; }
    }

    /// <summary>トップレベルの各エントリ(オブジェクト)の expires_at を集める。読めない値と欠けた値は無視する。</summary>
    internal static IReadOnlyList<DateTimeOffset> ParseExpiresAt(ReadOnlySpan<byte> json)
    {
        var result = new List<DateTimeOffset>();
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray());
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;
            foreach (var entry in doc.RootElement.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object) continue;
                if (!entry.Value.TryGetProperty("expires_at", out var expires) || expires.ValueKind != JsonValueKind.String) continue;
                if (DateTimeOffset.TryParse(expires.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
                    result.Add(time);
            }
        }
        catch (JsonException) { }
        return result;
    }
}
