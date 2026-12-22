using System.Text.Json;
using AgentLimitChecker.Core.Providers;
using AgentLimitChecker.Core.Providers.Grok;

namespace AgentLimitChecker.Tests;

// 期待値の出所は docs/design.md の「Grok Build の利用状況」の節と、実機の応答(TestData/Grok/billing-weekly.json)からの手計算。
public sealed class GrokUsageParserTests
{
    // テストデータの currentPeriod.end(UTC、ミリ秒つき)を暦から手計算した UNIX 時刻(ミリ秒)。
    private const double WeeklyEnd = 1797926029647;

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;
    private static UsageSnapshot Parse(string text) => GrokUsageParser.Parse(Json(text));
    private static string Billing(string config, string tail = "") => $"{{\"config\":{config}{tail}}}";

    [Fact]
    public void RealWeeklyResponseMapsToWeeklyOnlyWithPlanAndNoCredits()
    {
        var snapshot = GrokUsageParser.Parse(Json(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "Grok", "billing-weekly.json"))));
        Assert.Null(snapshot.FiveHour);
        Assert.Equal(new RateLimit(0.01, WeeklyEnd), snapshot.Weekly);
        Assert.Null(snapshot.Monthly);
        Assert.Null(snapshot.Credits);
        Assert.Equal("SuperGrok Lite", snapshot.Plan);
        Assert.Empty(snapshot.WeeklyScoped);
    }

    [Fact]
    public void RealResponseRightAfterResetOmitsPercentAndMapsToZeroUsage()
    {
        var snapshot = GrokUsageParser.Parse(Json(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "Grok", "billing-weekly-unused.json"))));
        // 1 週間後の同時刻なので、WeeklyEnd に 7 日分のミリ秒を足した値。
        Assert.Equal(new RateLimit(0, 1798530829647), snapshot.Weekly);
        Assert.Null(snapshot.Monthly);
        Assert.Equal("SuperGrok Lite", snapshot.Plan);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"creditUsagePercent\":null,")]
    public void OmittedPercentWithMonthlyPeriodIsZeroMonthlyUsage(string percentField)
    {
        var snapshot = Parse(Billing($"{{{percentField}\"currentPeriod\":{{\"type\":\"USAGE_PERIOD_TYPE_MONTHLY\",\"end\":\"2026-12-22T07:53:49.647+00:00\"}}}}"));
        Assert.Equal(new RateLimit(0, WeeklyEnd), snapshot.Monthly);
        Assert.Null(snapshot.Weekly);
    }

    [Theory]
    [InlineData("0", 0.0)]
    [InlineData("1", 0.01)]
    [InlineData("12.5", 0.125)]
    [InlineData("50", 0.5)]
    [InlineData("100", 1.0)]
    public void UsagePercentIsDividedByOneHundred(string percent, double utilization)
    {
        var snapshot = Parse(Billing($"{{\"creditUsagePercent\":{percent}}}"));
        Assert.Equal(utilization, snapshot.Weekly!.Utilization);
    }

    [Fact]
    public void MonthlyPeriodTypeFillsMonthlyAndLeavesWeeklyEmpty()
    {
        var snapshot = Parse(Billing("{\"creditUsagePercent\":25,\"currentPeriod\":{\"type\":\"USAGE_PERIOD_TYPE_MONTHLY\",\"end\":\"2026-12-22T07:53:49.647+00:00\"}}"));
        Assert.Equal(new RateLimit(0.25, WeeklyEnd), snapshot.Monthly);
        Assert.Null(snapshot.Weekly);
        Assert.Null(snapshot.FiveHour);
    }

    [Theory]
    [InlineData("\"type\":\"USAGE_PERIOD_TYPE_WEEKLY\",")]
    [InlineData("\"type\":\"USAGE_PERIOD_TYPE_DAILY\",")]
    [InlineData("")]
    public void AnyPeriodTypeOtherThanMonthlyIncludingNoTypeIsWeekly(string typeField)
    {
        var snapshot = Parse(Billing($"{{\"creditUsagePercent\":30,\"currentPeriod\":{{{typeField}\"end\":\"2026-12-22T07:53:49.647+00:00\"}}}}"));
        Assert.Equal(new RateLimit(0.3, WeeklyEnd), snapshot.Weekly);
        Assert.Null(snapshot.Monthly);
    }

    [Theory]
    [InlineData("{\"creditUsagePercent\":30}")]
    [InlineData("{\"creditUsagePercent\":30,\"currentPeriod\":{\"type\":\"USAGE_PERIOD_TYPE_WEEKLY\"}}")]
    public void ResetTimeIsNullWithoutPeriodEnd(string config) =>
        Assert.Null(Parse(Billing(config)).Weekly!.ResetsAt);

    [Theory]
    [InlineData("-2550", 25.5)]
    [InlineData("2550", 25.5)]
    [InlineData("-1", 0.01)]
    [InlineData("-10000", 100.0)]
    public void PrepaidBalanceIsAbsoluteCentsConvertedToUsDollars(string cents, double dollars)
    {
        var credits = Parse(Billing($"{{\"creditUsagePercent\":1,\"prepaidBalance\":{{\"val\":{cents}}}}}")).Credits;
        Assert.Equal(new CreditBalance(dollars, "USD", false), credits);
    }

    [Theory]
    [InlineData("{\"creditUsagePercent\":1,\"prepaidBalance\":{\"val\":0}}")]
    [InlineData("{\"creditUsagePercent\":1,\"prepaidBalance\":{}}")]
    [InlineData("{\"creditUsagePercent\":1}")]
    public void ZeroOrMissingBalanceIsNotShown(string config) => Assert.Null(Parse(Billing(config)).Credits);

    [Fact]
    public void PlanComesFromTheTopLevelSubscriptionTierOnly()
    {
        Assert.Equal("SuperGrok", Parse(Billing("{\"creditUsagePercent\":1,\"subscription_tier\":\"nested\"}", ",\"subscription_tier\":\"SuperGrok\"")).Plan);
        Assert.Null(Parse(Billing("{\"creditUsagePercent\":1,\"subscription_tier\":\"nested\"}")).Plan);
    }

    [Fact]
    public void UnknownFieldsAreIgnored()
    {
        var snapshot = Parse(Billing("{\"creditUsagePercent\":10,\"future\":[1,2,{\"a\":null}]}", ",\"productUsage\":{\"items\":[1]},\"x\":\"y\""));
        Assert.Equal(0.1, snapshot.Weekly!.Utilization);
    }

    // 必須でない項目は、型が違えば項目なしとして扱い、必須の 2 項目の値は残す。
    [Theory]
    [InlineData("{\"creditUsagePercent\":20,\"currentPeriod\":\"x\"}")]
    [InlineData("{\"creditUsagePercent\":20,\"currentPeriod\":[]}")]
    [InlineData("{\"creditUsagePercent\":20,\"currentPeriod\":{\"type\":1,\"end\":5}}")]
    [InlineData("{\"creditUsagePercent\":20,\"currentPeriod\":{\"end\":\"not a date\"}}")]
    [InlineData("{\"creditUsagePercent\":20,\"prepaidBalance\":\"x\"}")]
    [InlineData("{\"creditUsagePercent\":20,\"prepaidBalance\":{\"val\":\"100\"}}")]
    public void WronglyTypedOptionalFieldsAreIgnoredWithoutError(string config)
    {
        var snapshot = Parse(Billing(config));
        Assert.Equal(0.2, snapshot.Weekly!.Utilization);
        Assert.Null(snapshot.Weekly.ResetsAt);
        Assert.Null(snapshot.Monthly);
        Assert.Null(snapshot.Credits);
    }

    [Fact]
    public void WronglyTypedSubscriptionTierIsNoPlan() => Assert.Null(Parse(Billing("{\"creditUsagePercent\":1}", ",\"subscription_tier\":3")).Plan);

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"config\":null}")]
    [InlineData("{\"config\":[]}")]
    [InlineData("{\"config\":{}}")]
    [InlineData("{\"config\":{\"creditUsagePercent\":null}}")]
    [InlineData("{\"config\":{\"creditUsagePercent\":\"1\"}}")]
    [InlineData("{\"config\":{\"creditUsagePercent\":\"1\",\"currentPeriod\":{}}}")]
    [InlineData("{\"config\":{\"currentPeriod\":\"x\"}}")]
    public void MissingConfigOrWronglyTypedPercentOrNeitherPercentNorPeriodIsAParseError(string text)
    {
        var error = Assert.Throws<ProviderException>(() => Parse(text));
        Assert.Equal("grok_parse_error", error.Code);
    }
}
