using System.Globalization;
using System.Reflection;

namespace PGPMint.Core;

public readonly record struct SemVer(int Major, int Minor, int Patch, string? Prerelease = null) : IComparable<SemVer>
{
    public bool IsPrerelease => !string.IsNullOrEmpty(Prerelease);

    public string Normalized => IsPrerelease
        ? $"{Major}.{Minor}.{Patch}-{Prerelease}"
        : $"{Major}.{Minor}.{Patch}";

    public int CompareTo(SemVer other)
    {
        int cmp = Major.CompareTo(other.Major);
        if (cmp != 0) return cmp;
        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0) return cmp;
        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0) return cmp;

        if (!IsPrerelease && !other.IsPrerelease) return 0;
        if (!IsPrerelease) return 1;
        if (!other.IsPrerelease) return -1;

        string[] left = Prerelease!.Split('.');
        string[] right = other.Prerelease!.Split('.');
        int count = Math.Min(left.Length, right.Length);
        for (int i = 0; i < count; i++)
        {
            bool leftNum = int.TryParse(left[i], NumberStyles.None, CultureInfo.InvariantCulture, out int lVal);
            bool rightNum = int.TryParse(right[i], NumberStyles.None, CultureInfo.InvariantCulture, out int rVal);
            if (leftNum && rightNum)
            {
                cmp = lVal.CompareTo(rVal);
                if (cmp != 0) return cmp;
            }
            else if (leftNum != rightNum)
            {
                return leftNum ? -1 : 1;
            }
            else
            {
                cmp = string.CompareOrdinal(left[i], right[i]);
                if (cmp != 0) return cmp;
            }
        }

        return left.Length.CompareTo(right.Length);
    }

    public override string ToString() => Normalized;
}

public static class AppVersion
{
    private static readonly Lazy<string> CachedCurrent = new(ResolveCurrentVersion);

    public static string Current => CachedCurrent.Value;

    public static string Display => $"v{Current}";

    public static bool TryParseSemVer(string? raw, out SemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        ReadOnlySpan<char> span = raw.AsSpan().Trim();
        if (span.Length > 0 && (span[0] == 'v' || span[0] == 'V'))
        {
            span = span[1..];
        }

        int plusIdx = span.IndexOf('+');
        if (plusIdx >= 0)
        {
            span = span[..plusIdx];
        }

        if (span.IsEmpty)
        {
            return false;
        }

        string? prerelease = null;
        int dashIdx = span.IndexOf('-');
        if (dashIdx >= 0)
        {
            ReadOnlySpan<char> preSpan = span[(dashIdx + 1)..];
            if (preSpan.IsEmpty || !IsValidPrerelease(preSpan))
            {
                return false;
            }

            prerelease = preSpan.ToString();
            span = span[..dashIdx];
        }

        string[] parts = span.ToString().Split('.');
        if (parts.Length < 2 || parts.Length > 4)
        {
            return false;
        }

        if (!TryParseNonNegativeInt(parts[0], out int major) ||
            !TryParseNonNegativeInt(parts[1], out int minor))
        {
            return false;
        }

        int patch = 0;
        if (parts.Length >= 3 && !TryParseNonNegativeInt(parts[2], out patch))
        {
            return false;
        }

        if (parts.Length == 4)
        {
            if (!TryParseNonNegativeInt(parts[3], out int revision) || revision != 0)
            {
                return false;
            }
        }

        version = new SemVer(major, minor, patch, prerelease);
        return true;
    }

    public static bool IsUpdateAvailable(string currentVersion, string latestVersion)
    {
        if (!TryParseSemVer(currentVersion, out SemVer current) ||
            !TryParseSemVer(latestVersion, out SemVer latest))
        {
            return false;
        }

        return !latest.IsPrerelease && latest.CompareTo(current) > 0;
    }

    internal static string NormalizeRawVersion(string? raw, Version? fallbackAssemblyVersion = null)
    {
        if (TryParseSemVer(raw, out SemVer parsed))
        {
            return parsed.Normalized;
        }

        if (fallbackAssemblyVersion is not null)
        {
            int patch = Math.Max(0, fallbackAssemblyVersion.Build);
            return $"{Math.Max(0, fallbackAssemblyVersion.Major)}.{Math.Max(0, fallbackAssemblyVersion.Minor)}.{patch}";
        }

        return "0.0.0";
    }

    private static string ResolveCurrentVersion()
    {
        Assembly asm = Assembly.GetEntryAssembly() ?? typeof(AppVersion).Assembly;
        string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        Version? fallback = asm.GetName().Version ?? typeof(AppVersion).Assembly.GetName().Version;
        return NormalizeRawVersion(info, fallback);
    }

    private static bool TryParseNonNegativeInt(string token, out int value)
    {
        value = 0;
        if (token.Length == 0 || (token.Length > 1 && token[0] == '0'))
        {
            return false;
        }

        return int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool IsValidPrerelease(ReadOnlySpan<char> pre)
    {
        bool segmentHasChar = false;
        for (int i = 0; i < pre.Length; i++)
        {
            char c = pre[i];
            if (c == '.')
            {
                if (!segmentHasChar) return false;
                segmentHasChar = false;
                continue;
            }

            bool ok = (c >= '0' && c <= '9')
                || (c >= 'A' && c <= 'Z')
                || (c >= 'a' && c <= 'z')
                || c == '-';
            if (!ok) return false;
            segmentHasChar = true;
        }

        return segmentHasChar;
    }
}
