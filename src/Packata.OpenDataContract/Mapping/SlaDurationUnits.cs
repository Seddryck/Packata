using Packata.Core.Contracts;

namespace Packata.OpenDataContract.Mapping;

/// <summary>RFC-0069 duration vocabulary shared by ODCS validation and mapping.</summary>
internal static class SlaDurationUnits
{
    internal static string Resolve(string? token, bool allowLegacy)
    {
        if (Issue(token, allowLegacy) is { } issue) throw new FormatException(issue);
        return LegacyBaseUnit(token) ?? token!;
    }

    internal static string? Issue(string? token, bool allowLegacy)
    {
        if (IsStandard(token)) return null;
        if (token is null) return "A duration requires a unit. Use s, min, h, d, wk, mo or a.";
        if (token.Equals("m", StringComparison.OrdinalIgnoreCase))
            return "The unit 'm' is ambiguous. Use 'min' for minutes or 'mo' for months.";
        if (LegacyBaseUnit(token) is { } legacy)
            return allowLegacy ? null : UseStandard(legacy);
        var lower = token.ToLowerInvariant();
        if (IsStandard(lower) || LegacyBaseUnit(lower) is not null)
            return UseStandard(LegacyBaseUnit(lower) ?? lower);
        return "Unsupported duration unit. Use s, min, h, d, wk, mo or a.";
    }

    internal static bool Matches(DurationDeclaration? declaration, ContractDuration duration)
    {
        if (declaration is null || Issue(declaration.Unit, allowLegacy: true) is not null) return false;
        try { return ServiceCommitmentMapper.ParseDuration(declaration.Value, Resolve(declaration.Unit, allowLegacy: true)) == duration; }
        catch (Exception exception) when (exception is FormatException or OverflowException) { return false; }
    }

    internal static DurationDeclaration StandardDeclaration(ContractDuration duration)
    {
        if (duration.CalendarMonths < 0 || duration.Elapsed < TimeSpan.Zero
            || (duration.CalendarMonths != 0 && duration.Elapsed != TimeSpan.Zero))
            throw new ArgumentException("A single ODCS unit requires a nonnegative calendar or elapsed duration.", nameof(duration));
        if (duration.CalendarMonths > 0)
            return duration.CalendarMonths % 12 == 0 ? new(duration.CalendarMonths / 12, "a") : new(duration.CalendarMonths, "mo");
        var ticks = duration.Elapsed.Ticks;
        foreach (var (size, code) in ElapsedUnits)
            if (ticks > 0 && ticks % size == 0) return new(ticks / size, code);
        return new((decimal)ticks / TimeSpan.TicksPerSecond, "s");
    }

    private static readonly (long Ticks, string Code)[] ElapsedUnits =
    [
        (7 * TimeSpan.TicksPerDay, "wk"), (TimeSpan.TicksPerDay, "d"),
        (TimeSpan.TicksPerHour, "h"), (TimeSpan.TicksPerMinute, "min")
    ];

    private static bool IsStandard(string? token) => token is "s" or "min" or "h" or "d" or "wk" or "mo" or "a";

    private static string UseStandard(string code) =>
        $"Use the case-sensitive duration code '{(code == "ms" ? "s" : code)}'"
            + (code == "ms" ? " and express the value in seconds (1 ms = 0.001 s)." : ".");

    private static string? LegacyBaseUnit(string? unit) => unit switch
    {
        "sec" or "secs" or "second" or "seconds" => "s",
        "mins" or "minute" or "minutes" => "min",
        "hr" or "hrs" or "hour" or "hours" => "h",
        "day" or "days" => "d",
        "w" or "week" or "weeks" => "wk",
        "month" or "months" => "mo",
        "y" or "yr" or "yrs" or "year" or "years" => "a",
        "ms" or "millisecond" or "milliseconds" => "ms",
        _ => null
    };
}
