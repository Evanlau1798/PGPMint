using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PGPMint.Core.Search;

public sealed record CurveEnvironmentInfo(
    string OsFamily,
    string OsVersion,
    string Arch);

public sealed record CurveGpuMetadata(
    string Model,
    string Slug,
    string Vendor,
    int Count,
    string Backend,
    string KernelVersion,
    string DriverVersion,
    long VramMiB,
    double PowerLimitEnforcedW,
    double PowerLimitDefaultW,
    string PowerCapBucket);

public sealed record CurveWorkloadInfo(
    string PatternMask,
    bool Sliding,
    int SettleSeconds,
    int MeasureSeconds,
    int StabilitySeconds);

public sealed record CurveContentionAudit(
    bool PreflightClean,
    bool MidrunClean,
    bool UiIsolated);

public sealed record CurveDataPoint(
    int TargetPct,
    double ActualGhps,
    double PowerMedianW,
    double PowerMinW,
    double PowerMaxW,
    double Mhpw,
    double GpuUtilPct,
    int? GrClockMhz,
    int? MemClockMhz,
    int? TempC,
    string? PState,
    string? ThrottleFlags);

public sealed record CurveStabilitySummary(
    int DurationSeconds,
    double MeanGhps,
    double MedianGhps,
    double MinGhps,
    double MaxGhps,
    double CvPercent,
    double MeanPowerW,
    double MeanMhpw,
    int? TempStartC,
    int? TempEndC,
    int? TempMaxC,
    int ThermalThrottleSamples,
    int PowerCapSamples);

public sealed record CurveTierSummaryPoint(
    double RateFraction,
    double Ghps,
    double Watts,
    double Mhpw,
    string SelectionMode);

public sealed record CurveRecommendedTiers(
    bool IsHighIdlePowerFloor,
    CurveTierSummaryPoint Eco,
    CurveTierSummaryPoint Balanced,
    CurveTierSummaryPoint Efficiency,
    CurveTierSummaryPoint Max);

/// <summary>
/// Sanitized, minimal v1 efficiency curve submission document (~3-5 KB).
/// Never contains hostnames, usernames, file paths, GPU UUIDs, PCI bus addresses, or key material.
/// </summary>
public sealed record CurveSubmissionDocument(
    int SchemaVersion,
    string AppVersion,
    string MeasuredAtUtc,
    CurveEnvironmentInfo Environment,
    CurveGpuMetadata Gpu,
    CurveWorkloadInfo Workload,
    CurveContentionAudit ContentionAudit,
    IReadOnlyList<CurveDataPoint> Curve,
    CurveStabilitySummary Stability60s,
    CurveRecommendedTiers RecommendedTiers,
    string ContentSha256)
{
    public const int CurrentSchemaVersion = 1;
    public const string CanonicalPatternMask = "1145141919810114";

    private static readonly Regex NonSlugChars = new(@"[^a-z0-9]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public string ToJson() => JsonSerializer.Serialize(this, CurveSubmissionJsonContext.Default.CurveSubmissionDocument);

    public static CurveSubmissionDocument? FromJson(string json) =>
        JsonSerializer.Deserialize(json, CurveSubmissionJsonContext.Default.CurveSubmissionDocument);

    public string ComputeContentSha256() => ComputeContentSha256(this);

    public bool HasValidDigest() =>
        !string.IsNullOrWhiteSpace(ContentSha256) &&
        string.Equals(ContentSha256, ComputeContentSha256(this), StringComparison.OrdinalIgnoreCase);

    public string BuildDefaultFileName()
    {
        string dateStamp = DateTimeOffset.TryParse(MeasuredAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dt)
            ? dt.ToUniversalTime().ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)
            : DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
        string shortHash = ContentSha256.Length >= 8 ? ContentSha256[..8] : "00000000";
        string countSuffix = Gpu.Count > 1 ? $"-x{Gpu.Count}" : string.Empty;
        return $"{dateStamp}-{Gpu.Slug}{countSuffix}-{Gpu.Backend.ToLowerInvariant()}-{shortHash}.json";
    }

    public string BuildSubmissionRepoPath()
    {
        string countSuffix = Gpu.Count > 1 ? $"-x{Gpu.Count}" : string.Empty;
        return $"submissions/{Gpu.Slug}{countSuffix}/{BuildDefaultFileName()}";
    }

    public static string BuildCanonicalDigestPayload(CurveSubmissionDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var sb = new StringBuilder(2048);
        sb.Append("v").Append(doc.SchemaVersion).Append('|')
          .Append(doc.AppVersion).Append('|')
          .Append(doc.MeasuredAtUtc).Append('|')
          .Append(doc.Environment.OsFamily).Append('|')
          .Append(doc.Environment.OsVersion).Append('|')
          .Append(doc.Environment.Arch).Append('\n');

        sb.Append(doc.Gpu.Model).Append('|')
          .Append(doc.Gpu.Slug).Append('|')
          .Append(doc.Gpu.Vendor).Append('|')
          .Append(doc.Gpu.Count.ToString(CultureInfo.InvariantCulture)).Append('|')
          .Append(doc.Gpu.Backend).Append('|')
          .Append(doc.Gpu.KernelVersion).Append('|')
          .Append(doc.Gpu.DriverVersion).Append('|')
          .Append(doc.Gpu.VramMiB.ToString(CultureInfo.InvariantCulture)).Append('|')
          .Append(doc.Gpu.PowerLimitEnforcedW.ToString("F1", CultureInfo.InvariantCulture)).Append('|')
          .Append(doc.Gpu.PowerLimitDefaultW.ToString("F1", CultureInfo.InvariantCulture)).Append('|')
          .Append(doc.Gpu.PowerCapBucket).Append('\n');

        sb.Append(doc.Workload.PatternMask).Append('|')
          .Append(doc.Workload.Sliding ? "1" : "0").Append('|')
          .Append(doc.Workload.SettleSeconds.ToString(CultureInfo.InvariantCulture)).Append('|')
          .Append(doc.Workload.MeasureSeconds.ToString(CultureInfo.InvariantCulture)).Append('|')
          .Append(doc.Workload.StabilitySeconds.ToString(CultureInfo.InvariantCulture)).Append('|')
          .Append(doc.ContentionAudit.PreflightClean ? "1" : "0").Append('|')
          .Append(doc.ContentionAudit.MidrunClean ? "1" : "0").Append('|')
          .Append(doc.ContentionAudit.UiIsolated ? "1" : "0").Append('\n');

        foreach (CurveDataPoint pt in doc.Curve)
        {
            sb.Append(pt.TargetPct.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(pt.ActualGhps.ToString("F3", CultureInfo.InvariantCulture)).Append('|')
              .Append(pt.PowerMedianW.ToString("F2", CultureInfo.InvariantCulture)).Append('|')
              .Append(pt.Mhpw.ToString("F2", CultureInfo.InvariantCulture)).Append('|')
              .Append(pt.GpuUtilPct.ToString("F1", CultureInfo.InvariantCulture)).Append('|')
              .Append(pt.GrClockMhz?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('|')
              .Append(pt.MemClockMhz?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('|')
              .Append(pt.TempC?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('|')
              .Append(pt.PState ?? "-").Append('\n');
        }

        CurveStabilitySummary st = doc.Stability60s;
        sb.Append("stab|")
          .Append(st.DurationSeconds.ToString(CultureInfo.InvariantCulture)).Append('|')
          .Append(st.MeanGhps.ToString("F3", CultureInfo.InvariantCulture)).Append('|')
          .Append(st.MedianGhps.ToString("F3", CultureInfo.InvariantCulture)).Append('|')
          .Append(st.CvPercent.ToString("F2", CultureInfo.InvariantCulture)).Append('|')
          .Append(st.MeanPowerW.ToString("F2", CultureInfo.InvariantCulture)).Append('|')
          .Append(st.ThermalThrottleSamples.ToString(CultureInfo.InvariantCulture)).Append('|')
          .Append(st.PowerCapSamples.ToString(CultureInfo.InvariantCulture));

        return sb.ToString();
    }

    public static string ComputeContentSha256(CurveSubmissionDocument doc)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(BuildCanonicalDigestPayload(doc));
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string NormalizeGpuModelName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return "Unknown GPU";
        }

        string clean = Regex.Replace(rawName.Trim(), @"\s+", " ");
        clean = clean.Replace("(TM)", string.Empty, StringComparison.OrdinalIgnoreCase)
                     .Replace("(R)", string.Empty, StringComparison.OrdinalIgnoreCase)
                     .Trim();
        return Regex.Replace(clean, @"\s+", " ");
    }

    public static string BuildGpuSlug(string normalizedModel)
    {
        string lower = NormalizeGpuModelName(normalizedModel).ToLowerInvariant();
        string slug = NonSlugChars.Replace(lower, "-").Trim('-');
        return string.IsNullOrWhiteSpace(slug) ? "unknown-gpu" : slug;
    }

    public static string InferVendorName(uint vendorId, string modelName)
    {
        if (vendorId == 0x10DEu || modelName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || modelName.Contains("GeForce", StringComparison.OrdinalIgnoreCase) || modelName.Contains("RTX", StringComparison.OrdinalIgnoreCase))
        {
            return "NVIDIA";
        }

        if (vendorId == 0x1002u || modelName.Contains("AMD", StringComparison.OrdinalIgnoreCase) || modelName.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
        {
            return "AMD";
        }

        if (vendorId == 0x106Bu || modelName.Contains("Apple", StringComparison.OrdinalIgnoreCase))
        {
            return "Apple";
        }

        if (vendorId == 0x8086u || modelName.Contains("Intel", StringComparison.OrdinalIgnoreCase))
        {
            return "Intel";
        }

        return "Other";
    }

    public static string DerivePowerCapBucket(double enforcedW, double defaultW)
    {
        if (!double.IsFinite(enforcedW) || enforcedW <= 0.0 ||
            !double.IsFinite(defaultW) || defaultW <= 0.0)
        {
            return "stock";
        }

        double ratio = enforcedW / defaultW;
        if (ratio <= 0.94)
        {
            int rounded = (int)Math.Round(enforcedW, MidpointRounding.AwayFromZero);
            return $"cap-{rounded}w";
        }

        if (ratio >= 1.06)
        {
            int rounded = (int)Math.Round(enforcedW, MidpointRounding.AwayFromZero);
            return $"oc-{rounded}w";
        }

        return "stock";
    }

    public static CurveEnvironmentInfo CaptureSanitizedEnvironment()
    {
        string osFamily;
        string osVersion;
        if (OperatingSystem.IsWindows())
        {
            osFamily = "Windows";
            Version v = System.Environment.OSVersion.Version;
            osVersion = v.Major >= 10 && v.Build >= 22000
                ? "Windows 11"
                : v.Major >= 10 ? "Windows 10" : $"Windows {v.Major}.{v.Minor}";
        }
        else if (OperatingSystem.IsMacOS())
        {
            osFamily = "macOS";
            Version v = System.Environment.OSVersion.Version;
            osVersion = $"macOS {v.Major}.{v.Minor}";
        }
        else if (OperatingSystem.IsLinux())
        {
            osFamily = "Linux";
            osVersion = ReadSanitizedLinuxDistro();
        }
        else
        {
            osFamily = "Other";
            osVersion = "Unknown";
        }

        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
        };

        return new CurveEnvironmentInfo(osFamily, osVersion, arch);
    }

    private static string ReadSanitizedLinuxDistro()
    {
        try
        {
            if (File.Exists("/etc/os-release"))
            {
                string? name = null;
                string? versionId = null;
                foreach (string line in File.ReadLines("/etc/os-release"))
                {
                    if (line.StartsWith("NAME=", StringComparison.Ordinal))
                    {
                        name = line[5..].Trim().Trim('"');
                    }
                    else if (line.StartsWith("VERSION_ID=", StringComparison.Ordinal))
                    {
                        versionId = line[11..].Trim().Trim('"');
                    }
                }

                if (!string.IsNullOrWhiteSpace(name))
                {
                    return string.IsNullOrWhiteSpace(versionId) ? name : $"{name} {versionId}";
                }
            }
        }
        catch
        {
            // Ignore
        }

        return "Linux";
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CurveSubmissionDocument))]
internal sealed partial class CurveSubmissionJsonContext : JsonSerializerContext
{
}
