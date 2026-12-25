using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentLimitChecker.Core.Providers.Claude;

/// <summary>`claude -p /usage --output-format json` の標準出力を UsageSnapshot にする。解釈できない応答は ProviderException にする。</summary>
internal static partial class ClaudeUsageParser
{
    internal const string NotLocalCode = "claude_usage_not_local";
    internal const string NotLocalMessage = "Claude Code の /usage がローカルコマンドとして実行されたことを確かめられませんでした。";
    private const string UnauthorizedMessage = "Claude Code にサブスクリプションでログインしていません。`claude auth login` でログインしてください。";

    private static readonly string[] MonthNames =
        ["january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december"];

    [GeneratedRegex(@"(?<![\d.])(?<percent>\d+(?:\.\d+)?)%\s+used", RegexOptions.CultureInvariant)]
    private static partial Regex UsedPattern();

    [GeneratedRegex(@"^Current week \((?<name>.+?)\):", RegexOptions.CultureInvariant)]
    private static partial Regex WeekPattern();

    [GeneratedRegex(@"\bresets\s+(?:(?<month>[A-Za-z]+)\.?\s+(?<day>\d{1,2})(?:,\s*(?<year>\d{4}))?(?:,\s*|\s+at\s+))?" +
        @"(?<hour>\d{1,2})(?::(?<minute>\d{2}))?\s*(?<meridiem>[ap]m)\s*\((?<zone>[^)]+)\)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ResetPattern();

    /// <summary>推論が走っていないことを、is_error と終了コードより先に確かめる。失敗として扱うと次の取得でも推論が走るためである。</summary>
    internal static UsageSnapshot Parse(string stdout, int? exitCode, DateTimeOffset now)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(stdout); }
        catch (JsonException)
        {
            throw exitCode is 0 or null ? new ProviderException(NotLocalCode, NotLocalMessage)
                : CliError();
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !RanNoInference(root)) throw new ProviderException(NotLocalCode, NotLocalMessage);
            if (exitCode is not (0 or null) || (root.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True))
                throw CliError();
            var body = root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String ? result.GetString() ?? "" : "";
            return ParseBody(body, now);
        }
    }

    private static ProviderException CliError() => new("claude_cli_error", "Claude Code がエラーを返しました。");

    private static bool RanNoInference(JsonElement root)
    {
        if (!IsZero(root, "num_turns") || !IsZero(root, "total_cost_usd")) return false;
        return !root.TryGetProperty("local_command", out var local) ||
            (local.ValueKind == JsonValueKind.String && local.GetString() == "usage");
    }

    private static bool IsZero(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && number == 0;

    internal static UsageSnapshot ParseBody(string body, DateTimeOffset now)
    {
        RateLimit? fiveHour = null, weekly = null;
        var scoped = new List<WeeklyScopedLimit>();
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("Current session:", StringComparison.Ordinal))
            {
                if (fiveHour is null) fiveHour = ParseLimit(line, now);
            }
            else if (WeekPattern().Match(line) is { Success: true } week && ParseLimit(line, now) is { } limit)
            {
                var name = week.Groups["name"].Value;
                if (name.Equals("all models", StringComparison.OrdinalIgnoreCase)) weekly ??= limit;
                else scoped.Add(new(null, name, limit.Utilization, limit.ResetsAt));
            }
        }
        if (fiveHour is null && weekly is null && scoped.Count == 0)
            throw body.TrimStart().StartsWith("Estimated cost:", StringComparison.Ordinal)
                ? new ProviderException("claude_unauthorized", UnauthorizedMessage)
                : new ProviderException("claude_usage_unavailable", "Claude Code の /usage から使用率を読み取れませんでした。");
        return new(fiveHour, weekly, scoped, null, null, null);
    }

    private static RateLimit? ParseLimit(string line, DateTimeOffset now)
    {
        if (UsedPattern().Match(line) is not { Success: true } used ||
            !double.TryParse(used.Groups["percent"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent)) return null;
        return new(percent / 100, ParseReset(line, now));
    }

    /// <summary>`resets` 以降の日時をミリ秒の UNIX 時刻にする。日付が無ければ現在に最も近い時刻、年が無ければ現在に最も近い年。解釈できなければ null。</summary>
    internal static double? ParseReset(string line, DateTimeOffset now)
    {
        if (ResetPattern().Match(line) is not { Success: true } match) return null;
        var hour12 = int.Parse(match.Groups["hour"].Value, CultureInfo.InvariantCulture);
        var minute = match.Groups["minute"].Success ? int.Parse(match.Groups["minute"].Value, CultureInfo.InvariantCulture) : 0;
        if (hour12 is < 1 or > 12 || minute > 59) return null;
        var hour = hour12 % 12 + (match.Groups["meridiem"].Value.Equals("pm", StringComparison.OrdinalIgnoreCase) ? 12 : 0);
        TimeZoneInfo zone;
        try { zone = TimeZoneInfo.FindSystemTimeZoneById(match.Groups["zone"].Value.Trim()); }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException) { return null; }

        var localNow = TimeZoneInfo.ConvertTime(now, zone);
        if (match.Groups["month"].Success)
        {
            var month = MonthNumber(match.Groups["month"].Value);
            var day = int.Parse(match.Groups["day"].Value, CultureInfo.InvariantCulture);
            if (month == 0) return null;
            var years = match.Groups["year"].Success
                ? new[] { int.Parse(match.Groups["year"].Value, CultureInfo.InvariantCulture) }
                : new[] { localNow.Year - 1, localNow.Year, localNow.Year + 1 };
            double? best = null;
            foreach (var year in years)
            {
                if (Instant(zone, year, month, day, hour, minute) is not { } instant) continue;
                if (best is null || Math.Abs(instant - now.ToUnixTimeMilliseconds()) < Math.Abs(best.Value - now.ToUnixTimeMilliseconds())) best = instant;
            }
            return best;
        }
        // 表示は丸められるので、リセットの直後には過ぎた時刻が出る。後の時刻に限ると、翌日と誤る。
        double? nearest = null;
        for (var offset = -1; offset <= 1; offset++)
        {
            var date = localNow.Date.AddDays(offset);
            if (Instant(zone, date.Year, date.Month, date.Day, hour, minute) is not { } instant) continue;
            if (nearest is null || Math.Abs(instant - now.ToUnixTimeMilliseconds()) < Math.Abs(nearest.Value - now.ToUnixTimeMilliseconds())) nearest = instant;
        }
        return nearest;
    }

    private static int MonthNumber(string name)
    {
        var text = name.ToLowerInvariant();
        if (text is "sept") return 9;
        for (var index = 0; index < MonthNames.Length; index++)
            if (MonthNames[index] == text || (text.Length == 3 && MonthNames[index].StartsWith(text, StringComparison.Ordinal))) return index + 1;
        return 0;
    }

    // 存在しない日付と、夏時間の切り替えで存在しない時刻は null にする。重複する時刻は標準時のオフセットになる。
    private static long? Instant(TimeZoneInfo zone, int year, int month, int day, int hour, int minute)
    {
        if (year is < 1 or > 9999 || day < 1 || day > DateTime.DaysInMonth(year, month)) return null;
        var local = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local)) return null;
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUnixTimeMilliseconds();
    }
}
