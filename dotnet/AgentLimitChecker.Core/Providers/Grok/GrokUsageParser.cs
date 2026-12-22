using System.Globalization;
using System.Text.Json;

namespace AgentLimitChecker.Core.Providers.Grok;

/// <summary>`_x.ai/billing` の result を UsageSnapshot へ写す。仕様は docs/design.md の「Grok Build の利用状況」。</summary>
internal static class GrokUsageParser
{
    private const string MonthlyPeriod = "USAGE_PERIOD_TYPE_MONTHLY";

    internal static UsageSnapshot Parse(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object) throw Fail("応答がオブジェクトではありません");
        var config = Required(result, "config", JsonValueKind.Object);
        var period = Child(config, "currentPeriod", JsonValueKind.Object);
        var percent = ParsePercent(config, period != null);
        double? resetsAt = period is { } p ? ParseEnd(p) : null;
        var limit = new RateLimit(percent / 100, resetsAt);
        var monthly = period is { } q && Child(q, "type", JsonValueKind.String)?.GetString() == MonthlyPeriod;
        return new UsageSnapshot(null, monthly ? null : limit, [], ParseCredits(config), null,
            Child(result, "subscription_tier", JsonValueKind.String)?.GetString(), null, monthly ? limit : null);
    }

    // proto3 の JSON は値が 0 の項目を省くため、期間があって使用率が無い応答は未使用(0%)を表す。
    private static double ParsePercent(JsonElement config, bool hasPeriod)
    {
        var omitted = !config.TryGetProperty("creditUsagePercent", out var value) || value.ValueKind == JsonValueKind.Null;
        return omitted && hasPeriod ? 0 : Required(config, "creditUsagePercent", JsonValueKind.Number).GetDouble();
    }

    private static double? ParseEnd(JsonElement period)
    {
        var end = Child(period, "end", JsonValueKind.String);
        if (end == null) return null;
        return DateTimeOffset.TryParse(end.Value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time.ToUnixTimeMilliseconds()
            : null;
    }

    private static CreditBalance? ParseCredits(JsonElement config)
    {
        var balance = Child(config, "prepaidBalance", JsonValueKind.Object);
        if (balance == null) return null;
        var value = Child(balance.Value, "val", JsonValueKind.Number);
        if (value == null) return null;
        var amount = Math.Abs(value.Value.GetDouble()) / 100;
        return amount > 0 ? new CreditBalance(amount, "USD", false) : null;
    }

    // 任意の項目。無いか、null か、型が違えば null(項目なし)として扱う。
    private static JsonElement? Child(JsonElement parent, string name, JsonValueKind kind) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == kind ? value : null;

    // 必須の項目。無いか型が違えば解釈できない応答として扱う。
    private static JsonElement Required(JsonElement parent, string name, JsonValueKind kind) =>
        Child(parent, name, kind) ?? throw Fail($"{name} がないか型が想定と違います");

    private static ProviderException Fail(string reason) => new("grok_parse_error", "Grok Build の応答を解釈できません: " + reason);
}
