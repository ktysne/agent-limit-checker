using System.Text;
using AgentLimitChecker.Core.Providers.Grok;

namespace AgentLimitChecker.Tests;

// 実機の auth.json は、トップレベルがエントリの辞書で、各エントリの expires_at が小数 9 桁の UTC 文字列である。
public sealed class GrokAuthStateTests
{
    private static IReadOnlyList<DateTimeOffset> Parse(string json) => GrokAuthState.ParseExpiresAt(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void ExpiresAtWithNineFractionDigitsIsReadAsUtc()
    {
        var expected = new DateTimeOffset(2026, 12, 15, 17, 2, 34, TimeSpan.Zero).AddTicks(9052855);
        Assert.Equal(new[] { expected }, Parse("{\"https://auth.x.ai::id\":{\"key\":\"k\",\"expires_at\":\"2026-12-15T17:02:34.905285500Z\"}}"));
    }

    [Fact]
    public void EveryEntryContributesItsExpiry()
    {
        var times = Parse("{\"a\":{\"expires_at\":\"2026-12-15T01:00:00Z\"},\"b\":{\"expires_at\":\"2026-12-15T02:00:00+00:00\"}}");
        Assert.Equal(new[] { new DateTimeOffset(2026, 12, 15, 1, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 15, 2, 0, 0, TimeSpan.Zero) }, times);
    }

    [Fact]
    public void EntryWithoutExpiresAtContributesNothing() => Assert.Empty(Parse("{\"a\":{\"key\":\"k\"}}"));

    [Fact]
    public void ReadStampReturnsTheWriteTimeWithoutOpeningTheFileAndNullWhenMissing()
    {
        using var dir = new ProviderTestDirectory();
        Assert.Null(GrokAuthState.ReadStamp(dir.Root));
        var file = dir.FileAt("auth.json");
        File.SetLastWriteTimeUtc(file, new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc));
        using var exclusive = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc).Ticks, GrokAuthState.ReadStamp(dir.Root));
    }

    [Fact]
    public void WriteStampChangesWhenTheFileIsRewrittenAndMissingFileHasNoStamp()
    {
        using var dir = new ProviderTestDirectory();
        Assert.Null(GrokAuthState.Read(dir.Root).WriteStamp);
        var file = dir.FileAt("auth.json");
        File.SetLastWriteTimeUtc(file, new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc));
        var before = GrokAuthState.Read(dir.Root);
        File.SetLastWriteTimeUtc(file, new DateTime(2026, 12, 15, 6, 0, 0, DateTimeKind.Utc));
        var after = GrokAuthState.Read(dir.Root);
        Assert.NotNull(before.WriteStamp);
        Assert.NotEqual(before.WriteStamp, after.WriteStamp);
    }
}
