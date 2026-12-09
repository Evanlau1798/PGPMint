using System.Runtime.InteropServices;
using System.Text;

namespace PGPMint.Core.Search;

public readonly record struct NvmlRichSnapshot(
    int Index,
    string Name,
    double PowerWatts,
    double PowerLimitWatts,
    double DefaultLimitWatts,
    double MinLimitWatts,
    double MaxLimitWatts,
    double GpuUtilPct,
    double MemUtilPct,
    uint GrClockMhz,
    uint SmClockMhz,
    uint MemClockMhz,
    uint TempC,
    uint FanPct,
    uint PState,
    ulong ThrottleMask);

public readonly record struct NvmlProcessSample(
    int Pid,
    ulong UsedVramBytes,
    double SmUtilPercent,
    double MemUtilPercent,
    bool IsGraphics,
    bool IsCompute);

/// <summary>
/// Cross-platform zero-dependency NVML reader (Windows nvml.dll, Linux libnvidia-ml.so.1)
/// providing power limits, clocks, temperature, P-state, throttle flags, and running GPU processes.
/// Gracefully becomes a no-op on macOS and non-NVIDIA systems.
/// </summary>
public sealed unsafe class NvmlRichProbe : IDisposable
{
    private const uint NvidiaVendorId = 0x10DEu;
    private const int NvmlErrorInsufficientSize = 7;

    private readonly record struct AdapterEntry(
        int Index,
        nint Handle,
        string Name,
        uint Domain,
        uint Bus,
        uint Device,
        uint PciDeviceId,
        string? NormalizedUuid,
        double DefaultW,
        double MinW,
        double MaxW);

    private readonly object _gate = new();
    private nint _lib;
    private bool _init;
    private bool _disposed;
    private readonly List<AdapterEntry> _gpus = new();
    private readonly Dictionary<int, ulong> _lastProcUtilTimestampUs = new();

    private delegate* unmanaged[Cdecl]<int> _nvmlInit;
    private delegate* unmanaged[Cdecl]<int> _nvmlShutdown;
    private delegate* unmanaged[Cdecl]<uint*, int> _getCount;
    private delegate* unmanaged[Cdecl]<uint, nint*, int> _getHandle;
    private delegate* unmanaged[Cdecl]<nint, byte*, uint, int> _getName;
    private delegate* unmanaged[Cdecl]<nint, byte*, uint, int> _getUuid;
    private delegate* unmanaged[Cdecl]<nint, NvmlPciInfo*, int> _getPciInfo;
    private delegate* unmanaged[Cdecl]<nint, uint*, int> _getPowerUsage;
    private delegate* unmanaged[Cdecl]<nint, uint*, int> _getEnforcedPowerLimit;
    private delegate* unmanaged[Cdecl]<nint, uint*, int> _getDefaultPowerLimit;
    private delegate* unmanaged[Cdecl]<nint, uint*, uint*, int> _getPowerConstraints;
    private delegate* unmanaged[Cdecl]<nint, NvmlUtil*, int> _getUtil;
    private delegate* unmanaged[Cdecl]<nint, uint, uint*, int> _getClock;
    private delegate* unmanaged[Cdecl]<nint, uint, uint*, int> _getTemp;
    private delegate* unmanaged[Cdecl]<nint, uint*, int> _getFanSpeed;
    private delegate* unmanaged[Cdecl]<nint, uint*, int> _getPState;
    private delegate* unmanaged[Cdecl]<nint, ulong*, int> _getThrottle;
    private delegate* unmanaged[Cdecl]<nint, uint*, NvmlProcessInfoV2*, int> _getGraphicsProcs;
    private delegate* unmanaged[Cdecl]<nint, uint*, NvmlProcessInfoV2*, int> _getComputeProcs;
    private delegate* unmanaged[Cdecl]<nint, NvmlProcessUtilSample*, uint*, ulong, int> _getProcUtil;

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlPciInfo
    {
        public fixed byte BusIdLegacy[16];
        public uint Domain;
        public uint Bus;
        public uint Device;
        public uint PciDeviceId;
        public uint PciSubSystemId;
        public fixed byte BusId[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtil
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlProcessInfoV2
    {
        public uint Pid;
        public ulong UsedGpuMemory;
        public uint GpuInstanceId;
        public uint ComputeInstanceId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlProcessUtilSample
    {
        public uint Pid;
        public ulong TimeStamp;
        public uint SmUtil;
        public uint MemUtil;
        public uint EncUtil;
        public uint DecUtil;
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _gpus.Count;
            }
        }
    }

    public NvmlRichProbe()
    {
        if (OperatingSystem.IsMacOS())
        {
            return;
        }

        string[] candidates = OperatingSystem.IsWindows()
            ? [
                Path.Combine(Environment.SystemDirectory, "nvml.dll"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvml.dll"),
                "nvml.dll"
              ]
            : [
                "libnvidia-ml.so.1",
                "/usr/lib/x86_64-linux-gnu/libnvidia-ml.so.1",
                "/usr/lib/aarch64-linux-gnu/libnvidia-ml.so.1",
                "/lib/x86_64-linux-gnu/libnvidia-ml.so.1",
                "/usr/lib64/libnvidia-ml.so.1"
              ];

        foreach (string candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, out _lib))
            {
                break;
            }
        }

        if (_lib == 0)
        {
            return;
        }

        _nvmlInit = (delegate* unmanaged[Cdecl]<int>)TryExport("nvmlInit_v2", "nvmlInit");
        _nvmlShutdown = (delegate* unmanaged[Cdecl]<int>)TryExport("nvmlShutdown");
        _getCount = (delegate* unmanaged[Cdecl]<uint*, int>)TryExport("nvmlDeviceGetCount_v2", "nvmlDeviceGetCount");
        _getHandle = (delegate* unmanaged[Cdecl]<uint, nint*, int>)TryExport("nvmlDeviceGetHandleByIndex_v2", "nvmlDeviceGetHandleByIndex");
        _getName = (delegate* unmanaged[Cdecl]<nint, byte*, uint, int>)TryExport("nvmlDeviceGetName");
        _getUuid = (delegate* unmanaged[Cdecl]<nint, byte*, uint, int>)TryExport("nvmlDeviceGetUUID");
        _getPciInfo = (delegate* unmanaged[Cdecl]<nint, NvmlPciInfo*, int>)TryExport("nvmlDeviceGetPciInfo_v3", "nvmlDeviceGetPciInfo_v2", "nvmlDeviceGetPciInfo");
        _getPowerUsage = (delegate* unmanaged[Cdecl]<nint, uint*, int>)TryExport("nvmlDeviceGetPowerUsage");
        _getEnforcedPowerLimit = (delegate* unmanaged[Cdecl]<nint, uint*, int>)TryExport("nvmlDeviceGetEnforcedPowerLimit", "nvmlDeviceGetPowerManagementLimit");
        _getDefaultPowerLimit = (delegate* unmanaged[Cdecl]<nint, uint*, int>)TryExport("nvmlDeviceGetPowerManagementDefaultLimit");
        _getPowerConstraints = (delegate* unmanaged[Cdecl]<nint, uint*, uint*, int>)TryExport("nvmlDeviceGetPowerManagementLimitConstraints");
        _getUtil = (delegate* unmanaged[Cdecl]<nint, NvmlUtil*, int>)TryExport("nvmlDeviceGetUtilizationRates");
        _getClock = (delegate* unmanaged[Cdecl]<nint, uint, uint*, int>)TryExport("nvmlDeviceGetClockInfo");
        _getTemp = (delegate* unmanaged[Cdecl]<nint, uint, uint*, int>)TryExport("nvmlDeviceGetTemperature");
        _getFanSpeed = (delegate* unmanaged[Cdecl]<nint, uint*, int>)TryExport("nvmlDeviceGetFanSpeed");
        _getPState = (delegate* unmanaged[Cdecl]<nint, uint*, int>)TryExport("nvmlDeviceGetPerformanceState");
        _getThrottle = (delegate* unmanaged[Cdecl]<nint, ulong*, int>)TryExport("nvmlDeviceGetCurrentClocksEventReasons", "nvmlDeviceGetCurrentClocksThrottleReasons");
        _getGraphicsProcs = (delegate* unmanaged[Cdecl]<nint, uint*, NvmlProcessInfoV2*, int>)TryExport("nvmlDeviceGetGraphicsRunningProcesses_v3", "nvmlDeviceGetGraphicsRunningProcesses_v2");
        _getComputeProcs = (delegate* unmanaged[Cdecl]<nint, uint*, NvmlProcessInfoV2*, int>)TryExport("nvmlDeviceGetComputeRunningProcesses_v3", "nvmlDeviceGetComputeRunningProcesses_v2");
        _getProcUtil = (delegate* unmanaged[Cdecl]<nint, NvmlProcessUtilSample*, uint*, ulong, int>)TryExport("nvmlDeviceGetProcessUtilization");

        if (_nvmlInit == null || _getCount == null || _getHandle == null || _nvmlInit() != 0)
        {
            ReleaseLibrary();
            return;
        }

        _init = true;
        uint count = 0;
        if (_getCount(&count) != 0 || count == 0 || count > 64)
        {
            return;
        }

        byte* strBuf = stackalloc byte[96];
        for (uint i = 0; i < count; i++)
        {
            nint h = 0;
            if (_getHandle(i, &h) != 0 || h == 0)
            {
                continue;
            }

            string name = "NVIDIA GPU";
            if (_getName != null && _getName(h, strBuf, 96) == 0)
            {
                name = ReadCString(strBuf, 96);
            }

            string? normalizedUuid = null;
            if (_getUuid != null && _getUuid(h, strBuf, 96) == 0)
            {
                normalizedUuid = NormalizeUuid(ReadCString(strBuf, 96));
            }

            uint domain = 0, bus = 0, device = 0, pciDevId = 0;
            if (_getPciInfo != null)
            {
                NvmlPciInfo pci = default;
                if (_getPciInfo(h, &pci) == 0)
                {
                    domain = pci.Domain;
                    bus = pci.Bus;
                    device = pci.Device;
                    pciDevId = pci.PciDeviceId;
                }
            }

            uint defMw = 0, minMw = 0, maxMw = 0;
            if (_getDefaultPowerLimit != null) _getDefaultPowerLimit(h, &defMw);
            if (_getPowerConstraints != null) _getPowerConstraints(h, &minMw, &maxMw);
            _gpus.Add(new AdapterEntry(
                (int)i, h, name, domain, bus, device, pciDevId, normalizedUuid,
                defMw / 1000.0, minMw / 1000.0, maxMw / 1000.0));
        }
    }

    public int MatchDeviceIndex(GpuDeviceInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        lock (_gate)
        {
            if (!_init || _disposed || _gpus.Count == 0 || info.VendorId != NvidiaVendorId)
            {
                return -1;
            }

            string? targetUuid = NormalizeUuid(info.DeviceUuid);
            if (targetUuid is not null)
            {
                foreach (AdapterEntry g in _gpus)
                {
                    if (string.Equals(g.NormalizedUuid, targetUuid, StringComparison.Ordinal))
                    {
                        return g.Index;
                    }
                }
            }

            if (TryParsePci(info.PciAddress, out uint d, out uint b, out uint dev))
            {
                foreach (AdapterEntry g in _gpus)
                {
                    if (g.Domain == d && g.Bus == b && g.Device == dev)
                    {
                        return g.Index;
                    }
                }
            }

            foreach (AdapterEntry g in _gpus)
            {
                uint nvDev = (g.PciDeviceId >> 16) & 0xFFFFu;
                if (nvDev != 0 && nvDev == info.VendorDeviceId)
                {
                    return g.Index;
                }
            }

            return _gpus.Count == 1 ? _gpus[0].Index : -1;
        }
    }

    public NvmlRichSnapshot? Sample(int index)
    {
        lock (_gate)
        {
            if (!_init || _disposed || index < 0 || index >= _gpus.Count)
            {
                return null;
            }

            AdapterEntry g = _gpus[index];
            uint pMw = 0, limMw = 0, gr = 0, sm = 0, mem = 0, temp = 0, fan = 0, pstate = 99;
            ulong thr = 0;
            NvmlUtil util = default;

            if (_getPowerUsage != null) _getPowerUsage(g.Handle, &pMw);
            if (_getEnforcedPowerLimit != null) _getEnforcedPowerLimit(g.Handle, &limMw);
            if (_getUtil != null) _getUtil(g.Handle, &util);
            if (_getClock != null)
            {
                _getClock(g.Handle, 0, &gr);
                _getClock(g.Handle, 1, &sm);
                _getClock(g.Handle, 2, &mem);
            }

            if (_getTemp != null) _getTemp(g.Handle, 0, &temp);
            if (_getFanSpeed != null) _getFanSpeed(g.Handle, &fan);
            if (_getPState != null) _getPState(g.Handle, &pstate);
            if (_getThrottle != null) _getThrottle(g.Handle, &thr);

            return new NvmlRichSnapshot(
                g.Index,
                g.Name,
                pMw / 1000.0,
                limMw / 1000.0,
                g.DefaultW,
                g.MinW,
                g.MaxW,
                Math.Clamp(util.Gpu, 0u, 100u),
                Math.Clamp(util.Memory, 0u, 100u),
                gr,
                sm,
                mem,
                temp,
                fan,
                pstate,
                thr);
        }
    }

    /// <summary>
    /// Advances the per-device NVML process utilization cursor to the latest timestamp so
    /// stale historical spikes from before a check are not re-reported as live contention.
    /// </summary>
    public void PrimeProcessUtilization(int index)
    {
        lock (_gate)
        {
            if (!_init || _disposed || index < 0 || index >= _gpus.Count || _getProcUtil == null)
            {
                return;
            }

            nint handle = _gpus[index].Handle;
            ulong since = _lastProcUtilTimestampUs.TryGetValue(index, out ulong cached) ? cached : 0UL;
            uint count = 0;
            int rc = _getProcUtil(handle, null, &count, since);
            if ((rc != 0 && rc != NvmlErrorInsufficientSize) || count == 0)
            {
                return;
            }

            uint cap = Math.Min(count + 16u, 512u);
            var samples = new NvmlProcessUtilSample[cap];
            fixed (NvmlProcessUtilSample* p = samples)
            {
                uint actual = cap;
                if (_getProcUtil(handle, p, &actual, since) == 0)
                {
                    int n = (int)Math.Min(actual, cap);
                    ulong maxTs = since;
                    for (int i = 0; i < n; i++)
                    {
                        if (samples[i].TimeStamp > maxTs)
                        {
                            maxTs = samples[i].TimeStamp;
                        }
                    }

                    if (maxTs > 0)
                    {
                        _lastProcUtilTimestampUs[index] = maxTs + 1UL;
                    }
                }
            }
        }
    }

    public IReadOnlyList<NvmlProcessSample> QueryRunningProcesses(int index, ulong lastSeenTimestampUs = 0)
    {
        lock (_gate)
        {
            if (!_init || _disposed || index < 0 || index >= _gpus.Count)
            {
                return Array.Empty<NvmlProcessSample>();
            }

            nint handle = _gpus[index].Handle;
            var byPid = new Dictionary<int, (ulong Vram, bool Gfx, bool Cmp, double Sm, double Mem)>();

            ReadProcessList(handle, _getGraphicsProcs, isGraphics: true, byPid);
            ReadProcessList(handle, _getComputeProcs, isGraphics: false, byPid);

            if (_getProcUtil != null)
            {
                ulong effectiveSince = lastSeenTimestampUs != 0
                    ? lastSeenTimestampUs
                    : (_lastProcUtilTimestampUs.TryGetValue(index, out ulong cached) ? cached : 0UL);
                uint count = 0;
                int rc = _getProcUtil(handle, null, &count, effectiveSince);
                if ((rc == 0 || rc == NvmlErrorInsufficientSize) && count > 0)
                {
                    uint cap = Math.Min(count + 16u, 512u);
                    var samples = new NvmlProcessUtilSample[cap];
                    fixed (NvmlProcessUtilSample* p = samples)
                    {
                        uint actual = cap;
                        if (_getProcUtil(handle, p, &actual, effectiveSince) == 0)
                        {
                            int n = (int)Math.Min(actual, cap);
                            ulong maxTs = effectiveSince;
                            for (int i = 0; i < n; i++)
                            {
                                if (samples[i].TimeStamp > maxTs)
                                {
                                    maxTs = samples[i].TimeStamp;
                                }

                                int pid = unchecked((int)samples[i].Pid);
                                if (pid <= 0)
                                {
                                    continue;
                                }

                                double sm = samples[i].SmUtil <= 100 ? samples[i].SmUtil : 0.0;
                                double mem = samples[i].MemUtil <= 100 ? samples[i].MemUtil : 0.0;
                                if (byPid.TryGetValue(pid, out var cur))
                                {
                                    byPid[pid] = (cur.Vram, cur.Gfx, cur.Cmp, Math.Max(cur.Sm, sm), Math.Max(cur.Mem, mem));
                                }
                                else if (sm > 0.0 || mem > 0.0)
                                {
                                    byPid[pid] = (0UL, false, true, sm, mem);
                                }
                            }

                            if (maxTs > 0)
                            {
                                _lastProcUtilTimestampUs[index] = maxTs + 1UL;
                            }
                        }
                    }
                }
            }

            if (byPid.Count == 0)
            {
                return Array.Empty<NvmlProcessSample>();
            }

            var list = new List<NvmlProcessSample>(byPid.Count);
            foreach (var kv in byPid)
            {
                list.Add(new NvmlProcessSample(
                    kv.Key,
                    kv.Value.Vram,
                    kv.Value.Sm,
                    kv.Value.Mem,
                    kv.Value.Gfx,
                    kv.Value.Cmp));
            }

            return list;
        }
    }

    public static string FormatThrottleFlags(ulong mask)
    {
        if (mask == 0) return "None";
        var parts = new List<string>(4);
        if ((mask & 0x1UL) != 0) parts.Add("GpuIdle");
        if ((mask & 0x2UL) != 0) parts.Add("AppClocks");
        if ((mask & 0x4UL) != 0) parts.Add("SwPowerCap");
        if ((mask & 0x8UL) != 0) parts.Add("HwSlowdown");
        if ((mask & 0x20UL) != 0) parts.Add("SwThermal");
        if ((mask & 0x40UL) != 0) parts.Add("HwThermal");
        if ((mask & 0x80UL) != 0) parts.Add("HwPowerBrake");
        if ((mask & 0x100UL) != 0) parts.Add("DisplayClock");
        return parts.Count == 0 ? $"0x{mask:X}" : string.Join('+', parts);
    }

    private static void ReadProcessList(
        nint handle,
        delegate* unmanaged[Cdecl]<nint, uint*, NvmlProcessInfoV2*, int> fn,
        bool isGraphics,
        Dictionary<int, (ulong Vram, bool Gfx, bool Cmp, double Sm, double Mem)> acc)
    {
        if (fn == null)
        {
            return;
        }

        uint count = 0;
        int rc = fn(handle, &count, null);
        if ((rc != 0 && rc != NvmlErrorInsufficientSize) || count == 0)
        {
            return;
        }

        uint cap = Math.Min(count + 8u, 256u);
        var items = new NvmlProcessInfoV2[cap];
        fixed (NvmlProcessInfoV2* ptr = items)
        {
            uint actual = cap;
            if (fn(handle, &actual, ptr) != 0)
            {
                return;
            }

            int n = (int)Math.Min(actual, cap);
            for (int i = 0; i < n; i++)
            {
                int pid = unchecked((int)items[i].Pid);
                if (pid <= 0)
                {
                    continue;
                }

                // NVML_VALUE_NOT_AVAILABLE = ulong.MaxValue
                ulong vram = items[i].UsedGpuMemory == ulong.MaxValue ? 0UL : items[i].UsedGpuMemory;
                if (acc.TryGetValue(pid, out var cur))
                {
                    acc[pid] = (
                        Math.Max(cur.Vram, vram),
                        cur.Gfx || isGraphics,
                        cur.Cmp || !isGraphics,
                        cur.Sm,
                        cur.Mem);
                }
                else
                {
                    acc[pid] = (vram, isGraphics, !isGraphics, 0.0, 0.0);
                }
            }
        }
    }

    private nint TryExport(params string[] names)
    {
        foreach (string name in names)
        {
            if (NativeLibrary.TryGetExport(_lib, name, out nint ptr))
            {
                return ptr;
            }
        }

        return 0;
    }

    private static string ReadCString(byte* buf, int maxLen)
    {
        int len = 0;
        while (len < maxLen && buf[len] != 0)
        {
            len++;
        }

        return Encoding.UTF8.GetString(buf, len);
    }

    private static string? NormalizeUuid(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var sb = new StringBuilder(32);
        foreach (char c in raw)
        {
            if (Uri.IsHexDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.Length >= 32 ? sb.ToString()[^32..] : null;
    }

    private static bool TryParsePci(string? pci, out uint domain, out uint bus, out uint device)
    {
        domain = bus = device = 0;
        if (string.IsNullOrWhiteSpace(pci))
        {
            return false;
        }

        string[] parts = pci.Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
        {
            return false;
        }

        string devPart = parts[2].Split('.')[0];
        return uint.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out domain) &&
               uint.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out bus) &&
               uint.TryParse(devPart, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out device);
    }

    private void ReleaseLibrary()
    {
        if (_lib != 0)
        {
            NativeLibrary.Free(_lib);
            _lib = 0;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_init && _nvmlShutdown != null)
            {
                try { _nvmlShutdown(); }
                catch { }
            }

            _init = false;
            _gpus.Clear();
            ReleaseLibrary();
        }
    }
}
