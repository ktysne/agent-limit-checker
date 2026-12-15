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
        var config = Child(result, "config", JsonValueKind.Object) ?? throw Fail("config がありません");
        var percent = Child(config, "creditUsagePercent", JsonValueKind.Number) ?? throw Fail("creditUsagePercent がありません");
        var period = Child(config, "currentPeriod", JsonValueKind.Object);
        double? resetsAt = period is { } p ? ParseEnd(p) : null;
        var limit = new RateLimit(percent.GetDouble() / 100, resetsAt);
        var monthly = period is { } q && Child(q, "type", JsonValueKind.String)?.GetString() == MonthlyPeriod;
        return new UsageSnapshot(null, monthly ? null : limit, [], ParseCredits(config), null,
            Child(result, "subscription_tier", JsonValueKind.String)?.GetString(), null, monthly ? limit : null);
    }

    private static double? ParseEnd(JsonElement period)
    {
        var end = Child(period, "end", JsonValueKind.String);
        if (end == null) return null;
        if (!DateTimeOffset.TryParse(end.Value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
            throw Fail("currentPeriod.end を日時として解釈できません");
        return time.ToUnixTimeMilliseconds();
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

    // 項目が無いか null なら null。あっても型が違えば解釈できない応答として扱う。
    private static JsonElement? Child(JsonElement parent, string name, JsonValueKind kind)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        return value.ValueKind == kind ? value : throw Fail($"{name} の型が想定と違います");
    }

    private static ProviderException Fail(string reason) => new("grok_parse_error", "Grok Build の応答を解釈できません: " + reason);
}
