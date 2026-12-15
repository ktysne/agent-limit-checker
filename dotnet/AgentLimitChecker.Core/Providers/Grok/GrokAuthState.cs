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
            return new(file.LastWriteTimeUtc.Ticks, ParseExpiresAt(ReadBytes(path)));
        }
        catch (IOException) { return Missing; }
        catch (UnauthorizedAccessException) { return Missing; }
    }

    /// <summary>ファイルを開かずに更新時刻だけを返す。agent が一時ファイルから置き換える rename を妨げないよう、待ちのポーリングはこちらを使う。読めなければ null。</summary>
    internal static long? ReadStamp(string home)
    {
        try
        {
            var file = new FileInfo(Path.Combine(home, "auth.json"));
            return file.Exists ? file.LastWriteTimeUtc.Ticks : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static byte[] ReadBytes(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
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
