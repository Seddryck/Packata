using System.Globalization;
using System.Numerics;
using Packata.Core.Contracts;

namespace Packata.OpenDataContract.Mapping;

/// <summary>RFC-0070 duration vocabulary shared by ODCS validation and mapping.</summary>
internal static class SlaDurationUnits
{
    internal sealed record UnitFinding(string Code, MappingSeverity Severity, string Message);

    internal static UnitFinding? Inspect(string? token, bool allowLegacy)
    {
        if (StandardTicks(token) != 0) return null;
        if (token is null) return Invalid("A duration requires a unit. Use ms, s, min, h, d, wk, mo or a.");
        if (token == "m") return Invalid("The unit 'm' denotes metres in UCUM. Use 'min' for minutes.");
        if (Alias(token) is { } alias) return LegacyFinding(token, alias, allowLegacy);

        var lower = token.ToLowerInvariant();
        if (StandardTicks(lower) != 0 || Alias(lower) is not null)
            return Invalid($"The SLA unit '{token}' has incorrect casing. Use the case-sensitive code '{Alias(lower)?.Code ?? lower}'.");
        return Invalid($"Unsupported SLA duration unit '{token}'. Use ms, s, min, h, d, wk, mo or a.");
    }

    private static UnitFinding LegacyFinding(string token, LegacyAlias alias, bool allowLegacy)
    {
        var migration = alias.Calendar
            ? $"The fixed UCUM code '{alias.Code}' changes its meaning. Use it only if you intend a fixed duration."
            : token is "y" or "yr" or "years"
                ? "Use 'a' for a fixed 365.25-day year. Review commitments that used calendar years in earlier Packata versions."
                : $"Use '{alias.Code}' instead.";
        return allowLegacy
            ? new("ODCS_SLA_UNIT_DEPRECATED", MappingSeverity.Warning, $"Legacy SLA unit '{token}'. {migration}")
            : new("ODCS_SLA_UNIT_POLICY", MappingSeverity.Error,
                $"Strict experimental SLA unit policy disallows the legacy unit '{token}'. {migration}");
    }

    private static UnitFinding Invalid(string message) => new("ODCS_SLA_UNIT", MappingSeverity.Error, message);

    internal static decimal ParseMagnitude(string text)
    {
        var number = decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (SignificantDigits(text) != SignificantDigits(number.ToString(CultureInfo.InvariantCulture)))
            throw new FormatException("Duration magnitude cannot be represented exactly.");
        return number;
    }

    private static (bool Negative, string Digits, long Exponent) SignificantDigits(string text)
    {
        var parts = text.Trim().Split(['e', 'E']);
        var mantissa = parts[0];
        var point = mantissa.IndexOf('.');
        var exponent = parts.Length == 1 ? 0L : long.Parse(parts[1], CultureInfo.InvariantCulture);
        var digits = mantissa.TrimStart('+', '-').Replace(".", "").TrimStart('0');
        if (digits.Length == 0) return default;
        var significant = digits.TrimEnd('0');
        return (mantissa[0] == '-', significant,
            checked(exponent - (point < 0 ? 0 : mantissa.Length - point - 1) + digits.Length - significant.Length));
    }

    internal static ContractDuration Parse(decimal number, string? token, bool allowLegacy)
    {
        if (Inspect(token, allowLegacy) is { Severity: MappingSeverity.Error } issue)
            throw new FormatException(issue.Message);
        if (number < 0) throw new FormatException("Durations cannot be negative.");
        var alias = Alias(token);
        if (alias is { Calendar: true })
            return ServiceCommitmentMapper.ParseDuration(number, token);

        var parts = decimal.GetBits(number);
        var coefficient = (new BigInteger((uint)parts[2]) << 64)
            + (new BigInteger((uint)parts[1]) << 32) + (uint)parts[0];
        var denominator = BigInteger.Pow(10, (parts[3] >> 16) & 0xff);
        var ticks = BigInteger.DivRem(coefficient * StandardTicks(alias?.Code ?? token), denominator, out var remainder);
        if (remainder != 0) throw new FormatException("Duration precision exceeds one tick.");
        if (ticks > long.MaxValue) throw new OverflowException("Duration exceeds the supported elapsed range.");
        return new(0, TimeSpan.FromTicks((long)ticks));
    }

    internal static bool Matches(DurationDeclaration? declaration, ContractDuration duration)
    {
        if (declaration is null) return false;
        try { return Parse(declaration.Value, declaration.Unit, allowLegacy: true) == duration; }
        catch (Exception exception) when (exception is FormatException or OverflowException) { return false; }
    }

    internal static DurationDeclaration StandardDeclaration(ContractDuration duration)
    {
        if (duration.CalendarMonths != 0)
            throw new ArgumentException("A calendar period cannot be exported as a fixed UCUM duration.", nameof(duration));
        if (duration.Elapsed < TimeSpan.Zero)
            throw new ArgumentException("An ODCS duration must be nonnegative.", nameof(duration));
        var ticks = duration.Elapsed.Ticks;
        foreach (var code in ExportUnits)
        {
            var size = StandardTicks(code);
            if (ticks > 0 && ticks % size == 0) return new(ticks / size, code);
        }
        return new((decimal)ticks / TimeSpan.TicksPerSecond, "s");
    }

    private static readonly string[] ExportUnits = ["a", "mo", "wk", "d", "h", "min"];

    private static long StandardTicks(string? unit) => unit switch
    {
        "a" => 31_557_600L * TimeSpan.TicksPerSecond,
        "mo" => 2_629_800L * TimeSpan.TicksPerSecond,
        "wk" => 7 * TimeSpan.TicksPerDay,
        "d" => TimeSpan.TicksPerDay,
        "h" => TimeSpan.TicksPerHour,
        "min" => TimeSpan.TicksPerMinute,
        "s" => TimeSpan.TicksPerSecond,
        "ms" => TimeSpan.TicksPerMillisecond,
        _ => 0
    };

    // RFC-0070 deprecates day, days, y, yr and years. Legacy mode also retains Packata's older aliases.
    private sealed record LegacyAlias(string Code, bool Calendar = false);

    private static LegacyAlias? Alias(string? unit) => unit switch
    {
        "sec" or "secs" or "second" or "seconds" => new("s"),
        "mins" or "minute" or "minutes" => new("min"),
        "hr" or "hrs" or "hour" or "hours" => new("h"),
        "day" or "days" => new("d"),
        "w" or "week" or "weeks" => new("wk"),
        "month" or "months" => new("mo", Calendar: true),
        "y" or "yr" or "years" => new("a"),
        "yrs" or "year" => new("a", Calendar: true),
        "millisecond" or "milliseconds" => new("ms"),
        _ => null
    };
}
