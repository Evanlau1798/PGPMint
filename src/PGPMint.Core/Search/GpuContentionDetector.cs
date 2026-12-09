using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace PGPMint.Core.Search;

public sealed record GpuContendingProcess(
    int Pid,
    string ProcessName,
    double EngineUtilPercent,
    ulong VramMiB,
    string EngineKind);

public sealed record GpuContentionReport(
    bool IsContended,
    double OtherProcessGpuUtilPercent,
    IReadOnlyList<GpuContendingProcess> Offenders,
    IReadOnlyList<string> Warnings)
{
    public static GpuContentionReport Clean { get; } = new(false, 0.0, Array.Empty<GpuContendingProcess>(), Array.Empty<string>());

    public string FormatOffenderSummary()
    {
        if (Offenders.Count == 0)
        {
            return OtherProcessGpuUtilPercent > 0.0
                ? $"External GPU load ({OtherProcessGpuUtilPercent:F1}%)"
                : string.Empty;
        }

        return string.Join(", ", Offenders.Select(o =>
            o.EngineUtilPercent >= 0.5
                ? $"{o.ProcessName} ({o.EngineUtilPercent:F1}% {o.EngineKind})"
                : o.VramMiB > 0
                    ? $"{o.ProcessName} ({o.VramMiB} MiB {o.EngineKind})"
                    : $"{o.ProcessName} ({o.EngineKind})"));
    }
}

public sealed class GpuContentionAbortedException : InvalidOperationException
{
    public GpuContentionReport Report { get; }
    public bool OccurredDuringRun { get; }

    public GpuContentionAbortedException(GpuContentionReport report, bool occurredDuringRun)
        : base(BuildMessage(report, occurredDuringRun))
    {
        Report = report;
        OccurredDuringRun = occurredDuringRun;
    }

    private static string BuildMessage(GpuContentionReport report, bool occurredDuringRun)
    {
        string summary = report.FormatOffenderSummary();
        if (string.IsNullOrWhiteSpace(summary))
        {
            summary = "external GPU workload";
        }

        return occurredDuringRun
            ? $"Measurement aborted due to external GPU activity: {summary}. Close GPU applications and retry."
            : $"Cannot start efficiency curve measurement while other GPU applications are active: {summary}.";
    }
}

public interface IGpuContentionDetector : IDisposable
{
    Task<GpuContentionReport> InspectBeforeRunAsync(
        IReadOnlyList<GpuDeviceInfo> targetDevices,
        IReadOnlySet<int>? ignoredPids = null,
        CancellationToken cancellationToken = default);

    GpuContentionReport SampleDuringRun(
        IReadOnlyList<GpuDeviceInfo> targetDevices,
        IReadOnlySet<int>? ignoredPids = null);
}

/// <summary>
/// Cross-platform GPU contention detector identifying third-party 3D/Compute processes
/// before and during efficiency curve measurement:
/// - Windows: PDH GPU Engine per-process counters (NVIDIA/AMD/Intel, filtered by target adapter LUID)
///   + NVML process utilization/running lists + D3DKMT other-process utilization.
/// - Linux: NVML process utilization/running lists + DRM /proc/*/fdinfo engine deltas (AMD/Intel).
/// - macOS: IOAccelerator IORegistry GPU utilization (Device/Renderer/Tiler %).
/// </summary>
public sealed class GpuContentionDetector : IGpuContentionDetector
{
    // Idle GPUs clock down to P8 (~210 MHz), amplifying brief desktop repaints by ~5-9x
    // in % utilization counters. Pre-flight thresholds absorb normal idle desktop/terminal
    // noise while still reliably blocking active 3D/game/render/compute workloads.
    internal const double PreflightProcessUtilThresholdPercent = 6.0;
    internal const double PreflightOtherUtilThresholdPercent = 18.0;
    internal const double PreflightUnattributedPdhFallbackThresholdPercent = 25.0;
    internal const double MidrunProcessUtilThresholdPercent = 5.0;
    internal const double MidrunOtherUtilThresholdPercent = 12.0;
    internal const double BenignCompositorThresholdPercent = 20.0;

    private static readonly HashSet<string> BenignSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle",
        "System",
        "Registry",
        "csrss",
        "dwm",
        "winlogon",
        "fontdrvhost",
        "LogonUI",
        "SearchHost",
        "StartMenuExperienceHost",
        "ShellExperienceHost",
        "TextInputHost",
        "Widgets",
        "WidgetService",
        "ApplicationFrameHost",
        "SystemSettings",
        "LockApp",
        "Xorg",
        "Xwayland",
        "gnome-shell",
        "kwin_wayland",
        "kwin_x11",
        "sway",
        "Hyprland",
        "WindowServer",
        "loginwindow",
        "Dock",
        "ControlCenter"
    };

    private static readonly Regex PdhInstanceRegex = new(
        @"^pid_(?<pid>\d+)_luid_0x(?<hi>[0-9a-fA-F]+)_0x(?<lo>[0-9a-fA-F]+)_.*_engtype_(?<eng>.+)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly NvmlRichProbe _nvml;
    private readonly IGpuTelemetrySensor _sensor;
    private readonly bool _ownsSensor;
    private readonly WindowsPdhGpuEngineSampler? _pdhSampler;
    private readonly LinuxDrmFdInfoSampler? _drmSampler;
    private readonly int _selfPid = Environment.ProcessId;
    private bool _disposed;

    public GpuContentionDetector(IGpuTelemetrySensor? telemetrySensor = null, NvmlRichProbe? nvmlProbe = null)
    {
        _nvml = nvmlProbe ?? new NvmlRichProbe();
        _ownsNvml = nvmlProbe is null;
        if (telemetrySensor is not null)
        {
            _sensor = telemetrySensor;
            _ownsSensor = false;
        }
        else
        {
            _sensor = MultiGpuCoordinator.CreateDefaultTelemetrySensor();
            _ownsSensor = true;
        }

        if (OperatingSystem.IsWindows())
        {
            _pdhSampler = new WindowsPdhGpuEngineSampler();
        }
        else if (OperatingSystem.IsLinux())
        {
            _drmSampler = new LinuxDrmFdInfoSampler();
        }
    }

    private readonly bool _ownsNvml;

    public async Task<GpuContentionReport> InspectBeforeRunAsync(
        IReadOnlyList<GpuDeviceInfo> targetDevices,
        IReadOnlySet<int>? ignoredPids = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetDevices);
        if (_disposed)
        {
            return GpuContentionReport.Clean;
        }

        // Prime delta-based counters (PDH / D3DKMT / NVML ring buffer / Linux DRM fdinfo)
        // so stale pre-click or Enter-key repaint spikes are flushed before sampling.
        _pdhSampler?.Prime();
        _drmSampler?.Prime();
        foreach (GpuDeviceInfo d in targetDevices)
        {
            _sensor.Sample(d);
            int nvIdx = _nvml.MatchDeviceIndex(d);
            if (nvIdx >= 0)
            {
                _nvml.PrimeProcessUtilization(nvIdx);
            }
        }

        await Task.Delay(450, cancellationToken).ConfigureAwait(false);
        GpuContentionReport first = SampleInternal(targetDevices, ignoredPids, isMidrun: false);
        if (!first.IsContended)
        {
            return first;
        }

        // Confirm sustained contention on a second window so one-frame UI/terminal
        // transitions never cause false blocks while real GPU workloads stay caught.
        await Task.Delay(650, cancellationToken).ConfigureAwait(false);
        return SampleInternal(targetDevices, ignoredPids, isMidrun: false);
    }

    public GpuContentionReport SampleDuringRun(
        IReadOnlyList<GpuDeviceInfo> targetDevices,
        IReadOnlySet<int>? ignoredPids = null)
    {
        ArgumentNullException.ThrowIfNull(targetDevices);
        if (_disposed)
        {
            return GpuContentionReport.Clean;
        }

        return SampleInternal(targetDevices, ignoredPids, isMidrun: true);
    }

    internal static bool IsComputeContendingPdhEngine(string engType)
    {
        if (string.IsNullOrWhiteSpace(engType))
        {
            return false;
        }

        string normalized = engType.Trim();
        if (normalized.StartsWith("Video", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("Copy", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("Overlay", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("Security", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("Crypto", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("Optical", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return normalized.Equals("3D", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("3D", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("Compute", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("Cuda", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("Graphics", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("Render", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("High Priority 3D", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("VR", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsIgnoredProcessName(string processName, double engineUtilPercent)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        if (BenignSystemProcesses.Contains(processName))
        {
            // Only flag a system compositor (like dwm or WindowServer) if it is burning heavy GPU cycles
            // (e.g. live translucent animations, animated wallpapers, or macOS Liquid Glass activity).
            return engineUtilPercent < BenignCompositorThresholdPercent;
        }

        return false;
    }

    private GpuContentionReport SampleInternal(
        IReadOnlyList<GpuDeviceInfo> targetDevices,
        IReadOnlySet<int>? ignoredPids,
        bool isMidrun)
    {
        double procThreshold = isMidrun ? MidrunProcessUtilThresholdPercent : PreflightProcessUtilThresholdPercent;
        double otherThreshold = isMidrun ? MidrunOtherUtilThresholdPercent : PreflightOtherUtilThresholdPercent;

        var offendersByPid = new Dictionary<int, GpuContendingProcess>();
        var warnings = new List<string>();
        double maxOtherUtil = 0.0;

        bool IsOwnPid(int pid) => pid <= 0 || pid == _selfPid || (ignoredPids is not null && ignoredPids.Contains(pid));

        HashSet<long> targetLuids = targetDevices
            .Where(d => d.AdapterLuid != 0)
            .Select(d => d.AdapterLuid)
            .ToHashSet();

        // 1. OS Telemetry sensor (D3DKMT OtherProcessGpuUtil on Windows, NVML util on Linux)
        foreach (GpuDeviceInfo dev in targetDevices)
        {
            GpuSensorSample sample = _sensor.Sample(dev);
            if (sample.HasGpuUtil)
            {
                double other = OperatingSystem.IsWindows()
                    ? sample.OtherProcessGpuUtil
                    : (isMidrun ? 0.0 : sample.TotalGpuUtil);
                if (other > maxOtherUtil)
                {
                    maxOtherUtil = other;
                }
            }
        }

        // 2. Windows PDH per-process GPU engine counters (works on NVIDIA, AMD, Intel)
        if (_pdhSampler is not null)
        {
            foreach (var item in _pdhSampler.Sample())
            {
                if (IsOwnPid(item.Pid))
                {
                    continue;
                }

                if (targetLuids.Count > 0 && item.AdapterLuid != 0 && !targetLuids.Contains(item.AdapterLuid))
                {
                    continue;
                }

                if (!IsComputeContendingPdhEngine(item.EngineType))
                {
                    continue;
                }

                string procName = ResolveProcessName(item.Pid);
                if (IsIgnoredProcessName(procName, item.UtilPercent))
                {
                    continue;
                }

                if (item.UtilPercent >= procThreshold)
                {
                    MergeOffender(offendersByPid, item.Pid, procName, item.UtilPercent, 0UL, item.EngineType);
                }
            }
        }

        // 3. NVIDIA NVML per-process utilization + running graphics/compute process list (Windows & Linux)
        foreach (GpuDeviceInfo dev in targetDevices)
        {
            int nvIdx = _nvml.MatchDeviceIndex(dev);
            if (nvIdx < 0)
            {
                continue;
            }

            if (!isMidrun)
            {
                NvmlRichSnapshot? nvSnap = _nvml.Sample(nvIdx);
                if (nvSnap is { } snap && snap.GpuUtilPct > maxOtherUtil)
                {
                    maxOtherUtil = snap.GpuUtilPct;
                }
            }

            foreach (NvmlProcessSample proc in _nvml.QueryRunningProcesses(nvIdx))
            {
                if (IsOwnPid(proc.Pid))
                {
                    continue;
                }

                string procName = ResolveProcessName(proc.Pid);
                ulong vramMiB = proc.UsedVramBytes / (1024UL * 1024UL);
                double smUtil = proc.SmUtilPercent;
                string kind = proc.IsCompute && !proc.IsGraphics ? "Compute" : "3D";

                if (IsIgnoredProcessName(procName, smUtil))
                {
                    continue;
                }

                // Flag active SM utilization, or external compute process holding the GPU,
                // or a heavy 3D process (> 256 MiB VRAM) during pre-flight when GPU idle load is elevated.
                bool activeSm = smUtil >= procThreshold;
                bool activeComputePre = !isMidrun && proc.IsCompute && vramMiB >= 64;
                bool heavy3DWithLoad = !isMidrun && maxOtherUtil >= otherThreshold && vramMiB >= 128;
                if (activeSm || activeComputePre || heavy3DWithLoad)
                {
                    MergeOffender(offendersByPid, proc.Pid, procName, smUtil, vramMiB, kind);
                }
            }
        }

        // 4. Linux DRM /proc/<pid>/fdinfo engine deltas (AMD/Intel GPUs)
        if (_drmSampler is not null)
        {
            foreach (var item in _drmSampler.Sample())
            {
                if (IsOwnPid(item.Pid))
                {
                    continue;
                }

                string procName = ResolveProcessName(item.Pid);
                if (IsIgnoredProcessName(procName, item.UtilPercent))
                {
                    continue;
                }

                if (item.UtilPercent >= procThreshold)
                {
                    MergeOffender(offendersByPid, item.Pid, procName, item.UtilPercent, 0UL, item.EngineType);
                }
            }
        }

        // 5. macOS IOAccelerator IORegistry GPU utilization check
        if (OperatingSystem.IsMacOS())
        {
            if (TrySampleMacOsGpuUtil(out double macDeviceUtil, out double macRendererUtil))
            {
                double peakMacUtil = Math.Max(macDeviceUtil, macRendererUtil);
                if (!isMidrun && peakMacUtil >= otherThreshold)
                {
                    maxOtherUtil = Math.Max(maxOtherUtil, peakMacUtil);
                    warnings.Add($"macOS IOAccelerator reported {peakMacUtil:F1}% GPU utilization at idle (close other GPU windows, browsers, or reduce macOS Liquid Glass/transparency effects).");
                    MergeOffender(offendersByPid, 0, "WindowServer / Active macOS App", peakMacUtil, 0UL, "Metal");
                }
            }
        }

        List<GpuContendingProcess> sorted = offendersByPid.Values
            .OrderByDescending(x => x.EngineUtilPercent)
            .ThenByDescending(x => x.VramMiB)
            .ThenBy(x => x.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // When Windows PDH per-process engine counters are active and reported zero offending
        // 3D/Compute processes, use a higher fallback ceiling for unattributed D3DKMT/NVML
        // total utilization because those aggregates include benign dwm.exe and VideoDecode.
        double effectiveOtherThreshold = !isMidrun && _pdhSampler is { IsAvailable: true } && sorted.Count == 0
            ? PreflightUnattributedPdhFallbackThresholdPercent
            : otherThreshold;

        bool contended = sorted.Count > 0 || maxOtherUtil >= effectiveOtherThreshold;
        return new GpuContentionReport(contended, maxOtherUtil, sorted, warnings);
    }

    private static void MergeOffender(
        Dictionary<int, GpuContendingProcess> map,
        int pid,
        string name,
        double util,
        ulong vramMiB,
        string kind)
    {
        if (map.TryGetValue(pid, out GpuContendingProcess? cur))
        {
            map[pid] = cur with
            {
                EngineUtilPercent = Math.Max(cur.EngineUtilPercent, util),
                VramMiB = Math.Max(cur.VramMiB, vramMiB),
                EngineKind = cur.EngineUtilPercent >= util ? cur.EngineKind : kind
            };
        }
        else
        {
            map[pid] = new GpuContendingProcess(pid, name, util, vramMiB, kind);
        }
    }

    private static string ResolveProcessName(int pid)
    {
        if (pid <= 0)
        {
            return "Unknown";
        }

        if (OperatingSystem.IsLinux())
        {
            try
            {
                string commPath = $"/proc/{pid}/comm";
                if (File.Exists(commPath))
                {
                    string comm = File.ReadAllText(commPath).Trim();
                    if (!string.IsNullOrEmpty(comm))
                    {
                        return comm;
                    }
                }
            }
            catch
            {
                // Fall through to Process.GetProcessById
            }
        }

        try
        {
            using Process proc = Process.GetProcessById(pid);
            return string.IsNullOrWhiteSpace(proc.ProcessName) ? $"PID {pid}" : proc.ProcessName;
        }
        catch
        {
            return $"PID {pid}";
        }
    }

    internal static bool TryParsePdhGpuEngineInstance(string instanceName, out int pid, out long adapterLuid, out string engineType)
    {
        pid = 0;
        adapterLuid = 0;
        engineType = string.Empty;
        if (string.IsNullOrWhiteSpace(instanceName))
        {
            return false;
        }

        Match m = PdhInstanceRegex.Match(instanceName);
        if (!m.Success)
        {
            return false;
        }

        if (!int.TryParse(m.Groups["pid"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out pid))
        {
            return false;
        }

        if (uint.TryParse(m.Groups["hi"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint hi) &&
            uint.TryParse(m.Groups["lo"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint lo))
        {
            adapterLuid = ((long)(int)hi << 32) | lo;
        }

        engineType = m.Groups["eng"].Value;
        return true;
    }

    private static bool TrySampleMacOsGpuUtil(out double deviceUtil, out double rendererUtil)
    {
        deviceUtil = 0.0;
        rendererUtil = 0.0;
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "/usr/sbin/ioreg",
                    Arguments = "-r -d 1 -w 0 -c IOAccelerator",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            if (!proc.Start())
            {
                return false;
            }

            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(1500);
            bool found = false;
            foreach (Match m in Regex.Matches(output, "\"Device Utilization %\"\\s*=\\s*(\\d+)"))
            {
                if (double.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out double v))
                {
                    deviceUtil = Math.Max(deviceUtil, v);
                    found = true;
                }
            }

            foreach (Match m in Regex.Matches(output, "\"Renderer Utilization %\"\\s*=\\s*(\\d+)"))
            {
                if (double.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out double v))
                {
                    rendererUtil = Math.Max(rendererUtil, v);
                    found = true;
                }
            }

            return found;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pdhSampler?.Dispose();
        if (_ownsNvml)
        {
            _nvml.Dispose();
        }

        if (_ownsSensor)
        {
            _sensor.Dispose();
        }
    }

    private readonly record struct EngineUsageSample(int Pid, long AdapterLuid, string EngineType, double UtilPercent);

    private sealed unsafe class WindowsPdhGpuEngineSampler : IDisposable
    {
        private const uint PdhFmtDouble = 0x00000200u;
        private const uint PdhMoreData = 0x800007D2u;
        private const uint PdhCstatusValidData = 0x00000000u;
        private const uint PdhCstatusNewData = 0x00000001u;

        [StructLayout(LayoutKind.Sequential)]
        private struct PdhFmtCounterValueItemW
        {
            public nint SzName;
            public uint CStatus;
            public double DoubleValue;
        }

        private nint _query;
        private nint _counter;
        private bool _primed;
        private bool _available;
        private bool _disposed;

        public bool IsAvailable => _available && !_disposed;

        public WindowsPdhGpuEngineSampler()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            try
            {
                if (PdhOpenQueryW(null, 0, out _query) != 0 || _query == 0)
                {
                    return;
                }

                if (PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", 0, out _counter) != 0 || _counter == 0)
                {
                    PdhCloseQuery(_query);
                    _query = 0;
                    return;
                }

                _available = true;
            }
            catch
            {
                _available = false;
            }
        }

        public void Prime()
        {
            if (!_available || _disposed)
            {
                return;
            }

            try
            {
                if (PdhCollectQueryData(_query) == 0)
                {
                    _primed = true;
                }
            }
            catch
            {
                _available = false;
            }
        }

        public IReadOnlyList<EngineUsageSample> Sample()
        {
            if (!_available || _disposed)
            {
                return Array.Empty<EngineUsageSample>();
            }

            try
            {
                if (PdhCollectQueryData(_query) != 0)
                {
                    return Array.Empty<EngineUsageSample>();
                }

                if (!_primed)
                {
                    _primed = true;
                    return Array.Empty<EngineUsageSample>();
                }

                uint bufSize = 0;
                uint itemCount = 0;
                uint status = PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble, ref bufSize, ref itemCount, 0);
                if (status != PdhMoreData || bufSize == 0 || itemCount == 0 || bufSize > 16 * 1024 * 1024)
                {
                    return Array.Empty<EngineUsageSample>();
                }

                nint mem = Marshal.AllocHGlobal((int)bufSize);
                try
                {
                    status = PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble, ref bufSize, ref itemCount, mem);
                    if (status != 0)
                    {
                        return Array.Empty<EngineUsageSample>();
                    }

                    var results = new List<EngineUsageSample>();
                    PdhFmtCounterValueItemW* items = (PdhFmtCounterValueItemW*)mem;
                    for (uint i = 0; i < itemCount; i++)
                    {
                        uint cs = items[i].CStatus;
                        if (cs != PdhCstatusValidData && cs != PdhCstatusNewData)
                        {
                            continue;
                        }

                        double val = items[i].DoubleValue;
                        if (!double.IsFinite(val) || val < 0.2 || items[i].SzName == 0)
                        {
                            continue;
                        }

                        string? instance = Marshal.PtrToStringUni(items[i].SzName);
                        if (instance is not null &&
                            TryParsePdhGpuEngineInstance(instance, out int pid, out long luid, out string eng))
                        {
                            results.Add(new EngineUsageSample(pid, luid, eng, Math.Clamp(val, 0.0, 100.0)));
                        }
                    }

                    return results;
                }
                finally
                {
                    Marshal.FreeHGlobal(mem);
                }
            }
            catch
            {
                return Array.Empty<EngineUsageSample>();
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_query != 0)
            {
                try { PdhCloseQuery(_query); }
                catch { }
                _query = 0;
            }
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhOpenQueryW(string? szDataSource, nint dwUserData, out nint phQuery);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhAddEnglishCounterW(nint hQuery, string szFullCounterPath, nint dwUserData, out nint phCounter);

        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(nint hQuery);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhGetFormattedCounterArrayW(nint hCounter, uint dwFormat, ref uint lpdwBufferSize, ref uint lpdwItemCount, nint itemBuffer);

        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(nint hQuery);
    }

    private sealed class LinuxDrmFdInfoSampler
    {
        private Dictionary<(int Pid, string Engine), long> _prevNs = new();
        private long _prevStamp;

        public void Prime()
        {
            if (!OperatingSystem.IsLinux())
            {
                return;
            }

            _prevNs = ReadAllEngineNs();
            _prevStamp = Stopwatch.GetTimestamp();
        }

        public IReadOnlyList<EngineUsageSample> Sample()
        {
            if (!OperatingSystem.IsLinux())
            {
                return Array.Empty<EngineUsageSample>();
            }

            long nowStamp = Stopwatch.GetTimestamp();
            Dictionary<(int Pid, string Engine), long> current = ReadAllEngineNs();
            if (_prevStamp == 0)
            {
                _prevNs = current;
                _prevStamp = nowStamp;
                return Array.Empty<EngineUsageSample>();
            }

            double elapsedNs = Stopwatch.GetElapsedTime(_prevStamp, nowStamp).TotalSeconds * 1_000_000_000.0;
            var results = new List<EngineUsageSample>();
            if (elapsedNs > 1_000_000.0)
            {
                foreach (var kv in current)
                {
                    if (_prevNs.TryGetValue(kv.Key, out long prev) && kv.Value > prev)
                    {
                        double pct = Math.Clamp(100.0 * (kv.Value - prev) / elapsedNs, 0.0, 100.0);
                        if (pct >= 0.5)
                        {
                            results.Add(new EngineUsageSample(kv.Key.Pid, 0L, kv.Key.Engine, pct));
                        }
                    }
                }
            }

            _prevNs = current;
            _prevStamp = nowStamp;
            return results;
        }

        private static Dictionary<(int Pid, string Engine), long> ReadAllEngineNs()
        {
            var map = new Dictionary<(int Pid, string Engine), long>();
            try
            {
                foreach (string procDir in Directory.EnumerateDirectories("/proc"))
                {
                    string name = Path.GetFileName(procDir);
                    if (!int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
                    {
                        continue;
                    }

                    string fdInfoDir = Path.Combine(procDir, "fdinfo");
                    if (!Directory.Exists(fdInfoDir))
                    {
                        continue;
                    }

                    IEnumerable<string> files;
                    try { files = Directory.EnumerateFiles(fdInfoDir); }
                    catch { continue; }

                    foreach (string file in files)
                    {
                        string text;
                        try { text = File.ReadAllText(file); }
                        catch { continue; }

                        if (!text.Contains("drm-engine-", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        foreach (string line in text.Split('\n'))
                        {
                            if (!line.StartsWith("drm-engine-", StringComparison.Ordinal))
                            {
                                continue;
                            }

                            int colon = line.IndexOf(':');
                            if (colon <= 11)
                            {
                                continue;
                            }

                            string eng = line[11..colon].Trim();
                            if (!eng.Equals("gfx", StringComparison.OrdinalIgnoreCase) &&
                                !eng.Equals("render", StringComparison.OrdinalIgnoreCase) &&
                                !eng.Equals("compute", StringComparison.OrdinalIgnoreCase) &&
                                !eng.Equals("3d", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            string valPart = line[(colon + 1)..].Trim();
                            int space = valPart.IndexOf(' ');
                            if (space > 0 &&
                                long.TryParse(valPart[..space], NumberStyles.None, CultureInfo.InvariantCulture, out long ns) &&
                                ns > 0)
                            {
                                var key = (pid, eng);
                                map[key] = map.TryGetValue(key, out long existing) ? Math.Max(existing, ns) : ns;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore permission-restricted /proc entries
            }

            return map;
        }
    }
}
