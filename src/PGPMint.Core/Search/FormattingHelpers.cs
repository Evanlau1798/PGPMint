using System.Globalization;
using System.Text;

namespace PGPMint.Core.Search;

public readonly record struct EtaFormatStrings(
    string LessThanTenthSec,
    string SecondsFormat,
    string MinutesFormat,
    string HoursFormat,
    string DaysFormat,
    string YearsFormat,
    string KiloYearsFormat,
    string OverMillionYears)
{
    public static readonly EtaFormatStrings English = new(
        LessThanTenthSec: "<0.1s",
        SecondsFormat: "~{0}s",
        MinutesFormat: "~{0}m",
        HoursFormat: "~{0}h",
        DaysFormat: "~{0}d",
        YearsFormat: "~{0}y",
        KiloYearsFormat: "~{0}ky",
        OverMillionYears: ">1My");

    public static readonly EtaFormatStrings TraditionalChinese = new(
        LessThanTenthSec: "<0.1 \u79D2",
        SecondsFormat: "~{0} \u79D2",
        MinutesFormat: "~{0} \u5206",
        HoursFormat: "~{0} \u5C0F\u6642",
        DaysFormat: "~{0} \u5929",
        YearsFormat: "~{0} \u5E74",
        KiloYearsFormat: "~{0} \u5343\u5E74",
        OverMillionYears: ">100 \u842C\u5E74");
}

public readonly record struct EtaTooltipStrings(
    string MilestoneFormat,
    string MeanFallbackFormat,
    string MedianFormat,
    string MeanFormat,
    string P90Format,
    string P99Format,
    string EffectiveRateFormat,
    string MemorylessNote)
{
    public static readonly EtaTooltipStrings English = new(
        MilestoneFormat: "To reach {0}% cumulative chance: {1}",
        MeanFallbackFormat: "Expected average wait: {0}",
        MedianFormat: "50% median: {0}",
        MeanFormat: "Average (63.2%): {0}",
        P90Format: "90% conservative: {0}",
        P99Format: "99% upper bound: {0}",
        EffectiveRateFormat: "Effective rate: {0}",
        MemorylessNote: "Each hash is an independent random trial (memoryless).");
}

public static class FormattingHelpers
{
    private static readonly char[] SuperscriptDigits =
    [
        '\u2070', // 0
        '\u00B9', // 1
        '\u00B2', // 2
        '\u00B3', // 3
        '\u2074', // 4
        '\u2075', // 5
        '\u2076', // 6
        '\u2077', // 7
        '\u2078', // 8
        '\u2079'  // 9
    ];

    public static string ToSuperscript(int value)
    {
        string raw = value.ToString(CultureInfo.InvariantCulture);
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (c == '-')
            {
                sb.Append('\u207B');
            }
            else if (c is >= '0' and <= '9')
            {
                sb.Append(SuperscriptDigits[c - '0']);
            }
        }

        return sb.ToString();
    }

    public static string FormatHashRateValue(double hashesPerSecond)
    {
        if (hashesPerSecond <= 0.0 || double.IsNaN(hashesPerSecond) || double.IsInfinity(hashesPerSecond))
        {
            return "0.00";
        }

        double ghs = hashesPerSecond / 1_000_000_000.0;
        if (ghs >= 100.0) return ghs.ToString("F1", CultureInfo.InvariantCulture);
        if (ghs >= 1.0) return ghs.ToString("F2", CultureInfo.InvariantCulture);
        if (ghs >= 0.01) return ghs.ToString("F3", CultureInfo.InvariantCulture);
        return (hashesPerSecond / 1_000_000.0).ToString("F1", CultureInfo.InvariantCulture);
    }

    public static string FormatHashRateUnit(double hashesPerSecond)
    {
        if (hashesPerSecond > 0.0 && hashesPerSecond < 10_000_000.0)
        {
            return "MH/s";
        }

        return "GH/s";
    }

    public static string FormatHashRateCompact(double hashesPerSecond)
    {
        if (hashesPerSecond <= 0.0 || double.IsNaN(hashesPerSecond) || double.IsInfinity(hashesPerSecond))
        {
            return "0.00 GH/s";
        }

        if (hashesPerSecond < 10_000_000.0)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:F1} MH/s", hashesPerSecond / 1_000_000.0);
        }

        double ghs = hashesPerSecond / 1_000_000_000.0;
        return ghs >= 100.0
            ? string.Format(CultureInfo.InvariantCulture, "{0:F1} GH/s", ghs)
            : string.Format(CultureInfo.InvariantCulture, "{0:F2} GH/s", ghs);
    }

    public static string FormatEfficiencyPerWatt(double hashesPerWatt)
    {
        if (hashesPerWatt <= 0.0 || double.IsNaN(hashesPerWatt) || double.IsInfinity(hashesPerWatt))
        {
            return "0.0 MH/W";
        }

        double mhpw = hashesPerWatt / 1_000_000.0;
        if (Math.Round(mhpw + 1e-12, 1, MidpointRounding.AwayFromZero) >= 100.0)
        {
            double ghpw = hashesPerWatt / 1_000_000_000.0;
            if (Math.Round(ghpw + 1e-12, 2, MidpointRounding.AwayFromZero) >= 100.0)
            {
                double rounded1 = Math.Round(ghpw + 1e-12, 1, MidpointRounding.AwayFromZero);
                return string.Format(CultureInfo.InvariantCulture, "{0:F1} GH/W", rounded1);
            }

            double rounded2 = Math.Round(ghpw + 1e-12, 2, MidpointRounding.AwayFromZero);
            return string.Format(CultureInfo.InvariantCulture, "{0:F2} GH/W", rounded2);
        }

        if (Math.Round(mhpw + 1e-12, 2, MidpointRounding.AwayFromZero) >= 1.0)
        {
            double rounded1 = Math.Round(mhpw + 1e-12, 1, MidpointRounding.AwayFromZero);
            return string.Format(CultureInfo.InvariantCulture, "{0:F1} MH/W", rounded1);
        }

        double rounded2Low = Math.Round(mhpw + 1e-12, 2, MidpointRounding.AwayFromZero);
        return string.Format(CultureInfo.InvariantCulture, "{0:F2} MH/W", rounded2Low);
    }

    public static string FormatWatts(double watts)
    {
        if (watts <= 0.0 || double.IsNaN(watts) || double.IsInfinity(watts))
        {
            return "0 W";
        }

        return watts >= 100.0
            ? string.Format(CultureInfo.InvariantCulture, "{0:F0} W", watts)
            : string.Format(CultureInfo.InvariantCulture, "{0:F1} W", watts);
    }

    public static string FormatTemperatureCelsius(double tempCelsius)
    {
        if (tempCelsius <= 0.0 || double.IsNaN(tempCelsius) || double.IsInfinity(tempCelsius))
        {
            return "0\u00B0C";
        }

        double rounded = Math.Round(tempCelsius, MidpointRounding.AwayFromZero);
        return string.Format(CultureInfo.InvariantCulture, "{0:F0}\u00B0C", rounded);
    }

    public static string? BuildEfficiencyBadgeTooltip(
        string? baseTooltip,
        CoordinatorTelemetry telemetry,
        string thermalGuardSuffix,
        string thermalThrottleSuffix,
        string yieldingSuffix)
    {
        var sb = new System.Text.StringBuilder();
        if (!string.IsNullOrEmpty(baseTooltip))
        {
            sb.Append(baseTooltip);
            if (telemetry.HasTemperatureSensor && telemetry.MaxTemperatureCelsius > 0.0)
            {
                sb.Append(" \u00B7 ");
                sb.Append(FormatTemperatureCelsius(telemetry.MaxTemperatureCelsius));
            }
        }
        else if (telemetry.HasTemperatureSensor && telemetry.MaxTemperatureCelsius > 0.0)
        {
            sb.Append(FormatTemperatureCelsius(telemetry.MaxTemperatureCelsius));
        }

        if (telemetry.IsOverloadYielding && !string.IsNullOrEmpty(baseTooltip) &&
            !baseTooltip.Contains(yieldingSuffix, StringComparison.Ordinal))
        {
            sb.Append(" (");
            sb.Append(yieldingSuffix);
            sb.Append(')');
        }

        if (telemetry.IsThermalGuardActive && !string.IsNullOrWhiteSpace(thermalGuardSuffix))
        {
            sb.Append(sb.Length > 0 ? " \u00B7 " : string.Empty);
            sb.Append(thermalGuardSuffix);
        }

        if (telemetry.IsThermalThrottled && !string.IsNullOrWhiteSpace(thermalThrottleSuffix))
        {
            sb.Append(sb.Length > 0 ? " \u00B7 " : string.Empty);
            sb.Append(thermalThrottleSuffix);
        }

        if (telemetry.Devices.Count > 1)
        {
            foreach (GpuTelemetrySnapshot dev in telemetry.Devices)
            {
                if (!dev.IsEnabled)
                {
                    continue;
                }

                string devLine = FormatDeviceStatusSummary(dev, thermalGuardSuffix, thermalThrottleSuffix);
                if (!string.IsNullOrEmpty(devLine))
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(dev.Name);
                    sb.Append(": ");
                    sb.Append(devLine);
                }
            }
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }

    public static string FormatDeviceStatusSummary(
        GpuTelemetrySnapshot dev,
        string? thermalGuardSuffix = null,
        string? thermalThrottleSuffix = null)
    {
        var parts = new List<string>(4);
        if (dev.ActualHps > 0.0)
        {
            parts.Add(FormatHashRateCompact(dev.ActualHps));
        }

        if (dev.HasPowerSensor && dev.PowerWatts > 0.0)
        {
            parts.Add(FormatWatts(dev.PowerWatts));
        }

        if (dev.HasTemperatureSensor && dev.TemperatureCelsius > 0.0)
        {
            parts.Add(FormatTemperatureCelsius(dev.TemperatureCelsius));
        }

        if (dev.IsThermalGuardActive && !string.IsNullOrWhiteSpace(thermalGuardSuffix))
        {
            parts.Add(thermalGuardSuffix);
        }
        else if (dev.IsThermalThrottled && !string.IsNullOrWhiteSpace(thermalThrottleSuffix))
        {
            parts.Add(thermalThrottleSuffix);
        }

        return parts.Count > 0 ? string.Join(" \u00B7 ", parts) : (dev.Error ?? string.Empty);
    }

    public static string FormatCheckedCount(ulong count)
    {
        if (count < 10_000UL)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:N0} H", count);
        }

        int exp = (int)Math.Floor(Math.Log10(count));
        double mantissa = count / Math.Pow(10.0, exp);
        if (Math.Round(mantissa, 2, MidpointRounding.AwayFromZero) >= 10.0)
        {
            exp++;
            mantissa = 1.0;
        }

        return string.Format(CultureInfo.InvariantCulture, "{0:F2} \u00D7 10^{1} H", mantissa, exp);
    }

    public static string FormatCheckedCountExact(ulong count) =>
        string.Format(CultureInfo.InvariantCulture, "{0:N0} H", count);

    public static string FormatProbability(double probability)
    {
        if (probability <= 0.0 || double.IsNaN(probability))
        {
            return "0.00%";
        }

        double pct = Math.Clamp(probability, 0.0, 1.0) * 100.0;
        if (pct >= 99.995)
        {
            return "99.99%";
        }

        if (pct >= 10.0)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:F2}%", pct);
        }

        if (pct >= 0.01)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:F3}%", pct);
        }

        if (pct >= 0.0001)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:F4}%", pct);
        }

        int exp = (int)Math.Floor(Math.Log10(pct));
        double mantissa = exp < -300
            ? (pct * 1e20) / Math.Pow(10.0, exp + 20)
            : pct / Math.Pow(10.0, exp);
        if (Math.Round(mantissa, 2, MidpointRounding.AwayFromZero) >= 10.0)
        {
            exp++;
            mantissa = 1.0;
        }

        return string.Format(CultureInfo.InvariantCulture, "{0:F2}\u00D710^{1}%", mantissa, exp);
    }

    public static string FormatLabeledProbability(double probability, string labelPrefix)
    {
        string value = FormatProbability(probability);
        return string.IsNullOrWhiteSpace(labelPrefix) ? value : $"{labelPrefix} {value}";
    }

    public static string FormatSingleHashProbabilityDetail(int fixedHexLength)
    {
        int k = Math.Clamp(fixedHexLength, 1, KeyIdPattern.KeyIdHexLength);
        double singleProb = Math.Pow(16.0, -k);

        int exp = (int)Math.Floor(Math.Log10(singleProb));
        double mantissa = singleProb / Math.Pow(10.0, exp);
        if (Math.Round(mantissa, 2, MidpointRounding.AwayFromZero) >= 10.0)
        {
            exp++;
            mantissa = 1.0;
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            "1 / 16{0} (\u2248 {1:F2} \u00D7 10{2})",
            ToSuperscript(k),
            mantissa,
            ToSuperscript(exp));
    }

    public static string FormatSingleHashProbabilityDetail(KeyIdPattern pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (!pattern.IsMultiRule && !pattern.HasExtendedPredicates)
        {
            return FormatSingleHashProbabilityDetail(pattern.FixedHexLength);
        }

        double singleProb = Math.Clamp(pattern.HitProbabilityPerCandidate, double.Epsilon, 1.0);
        int exp = (int)Math.Floor(Math.Log10(singleProb));
        double mantissa = singleProb / Math.Pow(10.0, exp);
        if (Math.Round(mantissa, 2, MidpointRounding.AwayFromZero) >= 10.0)
        {
            exp++;
            mantissa = 1.0;
        }

        if (pattern.IsMultiRule)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "{0}x (\u2248 {1:F2} \u00D7 10{2})",
                pattern.EffectiveRuleCount,
                mantissa,
                ToSuperscript(exp));
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            "\u2248 {0:F2} \u00D7 10{1}",
            mantissa,
            ToSuperscript(exp));
    }

    public static string FormatEtaCompact(TimeSpan? eta)
    {
        if (eta is null)
        {
            return "\u2014";
        }

        double seconds = eta.Value.TotalSeconds;
        if (double.IsNaN(seconds) || seconds < 0.0)
        {
            return "\u2014";
        }

        if (double.IsInfinity(seconds) || eta.Value == TimeSpan.MaxValue)
        {
            return ">1My";
        }

        if (seconds < 1.0)
        {
            return "<1s";
        }

        if (seconds < 3600.0)
        {
            long totalSec = (long)Math.Round(seconds, MidpointRounding.AwayFromZero);
            if (totalSec < 60L)
            {
                return string.Format(CultureInfo.InvariantCulture, "~{0}s", totalSec);
            }

            if (totalSec < 3600L)
            {
                long m = totalSec / 60L;
                long s = totalSec % 60L;
                return string.Format(CultureInfo.InvariantCulture, "~{0}m{1:D2}s", m, s);
            }

            return "~1h00m";
        }

        if (seconds < 86_400.0)
        {
            long totalMin = (long)Math.Round(seconds / 60.0, MidpointRounding.AwayFromZero);
            if (totalMin < 1440L)
            {
                long h = totalMin / 60L;
                long m = totalMin % 60L;
                return string.Format(CultureInfo.InvariantCulture, "~{0}h{1:D2}m", h, m);
            }

            return "~1d00h";
        }

        const double secondsPerYear = 365.25 * 86_400.0;
        if (seconds < secondsPerYear)
        {
            long totalHours = (long)Math.Round(seconds / 3600.0, MidpointRounding.AwayFromZero);
            long d = totalHours / 24L;
            long h = totalHours % 24L;
            if (d < 365L)
            {
                return string.Format(CultureInfo.InvariantCulture, "~{0}d{1:D2}h", d, h);
            }

            return "~1y00d";
        }

        double years = seconds / secondsPerYear;
        if (years < 100.0)
        {
            double exactDays = seconds / 86_400.0;
            long y = (long)Math.Floor(exactDays / 365.25);
            long remDays = Math.Clamp((long)Math.Round(exactDays - (y * 365.25), MidpointRounding.AwayFromZero), 0L, 365L);
            if (remDays >= 365L)
            {
                y++;
                remDays = 0L;
            }

            if (y < 100L)
            {
                return string.Format(CultureInfo.InvariantCulture, "~{0}y{1:D2}d", y, remDays);
            }
        }

        if (years < 1_000.0)
        {
            double roundedYears = Math.Round(years, 1, MidpointRounding.AwayFromZero);
            if (roundedYears < 1_000.0)
            {
                return string.Format(CultureInfo.InvariantCulture, "~{0:F1}y", roundedYears);
            }
        }

        if (years < 1_000_000.0)
        {
            double ky = Math.Round(years / 1_000.0, 1, MidpointRounding.AwayFromZero);
            if (ky < 1_000.0)
            {
                return string.Format(CultureInfo.InvariantCulture, "~{0:F1}ky", ky);
            }
        }

        return ">1My";
    }

    public static string? BuildEtaTooltip(SearchTimePrediction? prediction, EtaTooltipStrings strings)
    {
        if (prediction is null || prediction.DisplayWait is null)
        {
            return null;
        }

        var lines = new List<string>(7);
        if (prediction.IsMilestoneCountdown &&
            prediction.NextMilestoneProbability is { } milestoneProb &&
            double.IsFinite(milestoneProb) &&
            milestoneProb > 0.0 &&
            milestoneProb < 1.0)
        {
            int milestonePct = (int)Math.Round(milestoneProb * 100.0, MidpointRounding.AwayFromZero);
            lines.Add(SafeFormatTemplate(
                strings.MilestoneFormat,
                EtaTooltipStrings.English.MilestoneFormat,
                milestonePct,
                FormatEtaCompact(prediction.RemainingToMilestone)));
            lines.Add(SafeFormatTemplate(
                strings.MedianFormat,
                EtaTooltipStrings.English.MedianFormat,
                FormatEtaCompact(prediction.MedianWait)));
            lines.Add(SafeFormatTemplate(
                strings.MeanFormat,
                EtaTooltipStrings.English.MeanFormat,
                FormatEtaCompact(prediction.MeanWait)));
        }
        else
        {
            lines.Add(SafeFormatTemplate(
                strings.MeanFallbackFormat,
                EtaTooltipStrings.English.MeanFallbackFormat,
                FormatEtaCompact(prediction.MeanWait ?? prediction.DisplayWait)));
            lines.Add(SafeFormatTemplate(
                strings.MedianFormat,
                EtaTooltipStrings.English.MedianFormat,
                FormatEtaCompact(prediction.MedianWait)));
        }

        lines.Add(SafeFormatTemplate(
            strings.P90Format,
            EtaTooltipStrings.English.P90Format,
            FormatEtaCompact(prediction.P90Wait)));
        lines.Add(SafeFormatTemplate(
            strings.P99Format,
            EtaTooltipStrings.English.P99Format,
            FormatEtaCompact(prediction.P99Wait)));
        lines.Add(SafeFormatTemplate(
            strings.EffectiveRateFormat,
            EtaTooltipStrings.English.EffectiveRateFormat,
            FormatHashRateCompact(prediction.EffectiveHps)));

        if (!string.IsNullOrWhiteSpace(strings.MemorylessNote))
        {
            lines.Add(strings.MemorylessNote);
        }

        return string.Join('\n', lines);
    }

    private static string SafeFormatTemplate(string template, string fallbackTemplate, params object[] args)
    {
        try
        {
            return string.Format(CultureInfo.InvariantCulture, template, args);
        }
        catch (FormatException)
        {
            return string.Format(CultureInfo.InvariantCulture, fallbackTemplate, args);
        }
    }

    public static string FormatEta(TimeSpan? eta, bool isChinese) =>
        FormatEta(eta, isChinese ? EtaFormatStrings.TraditionalChinese : EtaFormatStrings.English);

    public static string FormatEta(TimeSpan? eta, EtaFormatStrings formats)
    {
        if (eta is null)
        {
            return "\u2014";
        }

        double seconds = eta.Value.TotalSeconds;
        if (seconds < 0.1) return formats.LessThanTenthSec;
        if (seconds < 60.0) return FormatEtaNumber(formats.SecondsFormat, seconds, EtaFormatStrings.English.SecondsFormat);

        double minutes = seconds / 60.0;
        if (minutes < 60.0) return FormatEtaNumber(formats.MinutesFormat, minutes, EtaFormatStrings.English.MinutesFormat);

        double hours = minutes / 60.0;
        if (hours < 24.0) return FormatEtaNumber(formats.HoursFormat, hours, EtaFormatStrings.English.HoursFormat);

        double days = hours / 24.0;
        if (days < 365.25) return FormatEtaNumber(formats.DaysFormat, days, EtaFormatStrings.English.DaysFormat);

        double years = days / 365.25;
        if (years < 1_000.0) return FormatEtaNumber(formats.YearsFormat, years, EtaFormatStrings.English.YearsFormat);
        if (years < 1_000_000.0) return FormatEtaNumber(formats.KiloYearsFormat, years / 1_000.0, EtaFormatStrings.English.KiloYearsFormat);
        return formats.OverMillionYears;
    }

    private static string FormatEtaNumber(string template, double value, string fallbackTemplate)
    {
        string numStr = value.ToString("F1", CultureInfo.InvariantCulture);
        try
        {
            return string.Format(CultureInfo.InvariantCulture, template, numStr);
        }
        catch (FormatException)
        {
            return string.Format(CultureInfo.InvariantCulture, fallbackTemplate, numStr);
        }
    }

    public static string FormatKeyIdSpaced(string keyId16)
    {
        if (string.IsNullOrEmpty(keyId16) || keyId16.Length != 16)
        {
            return keyId16 ?? string.Empty;
        }

        return $"{keyId16[..4]} {keyId16[4..8]} {keyId16[8..12]} {keyId16[12..16]}";
    }
}
