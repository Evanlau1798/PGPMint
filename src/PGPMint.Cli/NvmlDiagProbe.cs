using System.Runtime.InteropServices;
using System.Text;
using PGPMint.Core.Search;

namespace PGPMint.Cli;

internal readonly record struct NvmlDiagSnapshot(
    int Index,
    string Name,
    string BusId,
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

internal sealed unsafe class NvmlDiagProbe : IDisposable
{
    private readonly record struct AdapterEntry(
        int Index,
        nint Handle,
        string Name,
        string BusId,
        uint PciDeviceId,
        double DefaultW,
        double MinW,
        double MaxW);

    private nint _lib;
    private bool _init;
    private readonly List<AdapterEntry> _gpus = new();

    private delegate* unmanaged[Cdecl]<int> _nvmlInit;
    private delegate* unmanaged[Cdecl]<int> _nvmlShutdown;
    private delegate* unmanaged[Cdecl]<uint*, int> _getCount;
    private delegate* unmanaged[Cdecl]<uint, nint*, int> _getHandle;
    private delegate* unmanaged[Cdecl]<nint, byte*, uint, int> _getName;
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

    public int Count => _gpus.Count;

    public NvmlDiagProbe()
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

        byte* nameBuf = stackalloc byte[96];
        for (uint i = 0; i < count; i++)
        {
            nint h = 0;
            if (_getHandle(i, &h) != 0 || h == 0)
            {
                continue;
            }

            string name = "NVIDIA GPU";
            if (_getName != null && _getName(h, nameBuf, 96) == 0)
            {
                int len = 0;
                while (len < 96 && nameBuf[len] != 0)
                {
                    len++;
                }

                name = Encoding.UTF8.GetString(nameBuf, len);
            }

            string busId = string.Empty;
            uint pciDevId = 0;
            if (_getPciInfo != null)
            {
                NvmlPciInfo pci = default;
                if (_getPciInfo(h, &pci) == 0)
                {
                    busId = $"{pci.Domain:X4}:{pci.Bus:X2}:{pci.Device:X2}.0";
                    pciDevId = pci.PciDeviceId;
                }
            }

            uint defMw = 0, minMw = 0, maxMw = 0;
            if (_getDefaultPowerLimit != null) _getDefaultPowerLimit(h, &defMw);
            if (_getPowerConstraints != null) _getPowerConstraints(h, &minMw, &maxMw);
            _gpus.Add(new AdapterEntry((int)i, h, name, busId, pciDevId, defMw / 1000.0, minMw / 1000.0, maxMw / 1000.0));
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

    public int ResolveIndex(GpuDeviceInfo? device)
    {
        if (_gpus.Count == 0)
        {
            return -1;
        }

        if (device is null)
        {
            return 0;
        }

        if (!string.IsNullOrWhiteSpace(device.PciAddress))
        {
            string norm = device.PciAddress.Trim().ToUpperInvariant();
            for (int i = 0; i < _gpus.Count; i++)
            {
                if (_gpus[i].BusId.EndsWith(norm, StringComparison.OrdinalIgnoreCase) ||
                    norm.EndsWith(_gpus[i].BusId, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }

        if (device.VendorId == 0x10DEu && device.VendorDeviceId != 0)
        {
            uint expected = (device.VendorDeviceId << 16) | (device.VendorId & 0xFFFFu);
            for (int i = 0; i < _gpus.Count; i++)
            {
                if (_gpus[i].PciDeviceId == expected)
                {
                    return i;
                }
            }
        }

        for (int i = 0; i < _gpus.Count; i++)
        {
            if (string.Equals(_gpus[i].Name, device.Name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return device.VendorId == 0x10DEu ? 0 : -1;
    }

    public NvmlDiagSnapshot? Sample(int index)
    {
        if (index < 0 || index >= _gpus.Count)
        {
            return null;
        }

        AdapterEntry g = _gpus[index];
        uint mw = 0, limMw = 0, gr = 0, sm = 0, mem = 0, temp = 0, fan = 0, pstate = 99;
        ulong thr = 0;
        NvmlUtil util = default;
        if (_getPowerUsage != null) _getPowerUsage(g.Handle, &mw);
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

        return new NvmlDiagSnapshot(
            g.Index, g.Name, g.BusId,
            mw / 1000.0, limMw / 1000.0, g.DefaultW, g.MinW, g.MaxW,
            util.Gpu, util.Memory, gr, sm, mem, temp, fan, pstate, thr);
    }

    public static string FormatThrottleFlags(ulong mask)
    {
        var flags = new List<string>();
        if ((mask & 0x1UL) != 0) flags.Add("GpuIdle");
        if ((mask & 0x2UL) != 0) flags.Add("AppClocks");
        if ((mask & 0x4UL) != 0) flags.Add("SwPowerCap");
        if ((mask & 0x8UL) != 0) flags.Add("HwSlowdown");
        if ((mask & 0x10UL) != 0) flags.Add("SyncBoost");
        if ((mask & 0x20UL) != 0) flags.Add("SwThermal");
        if ((mask & 0x40UL) != 0) flags.Add("HwThermal");
        if ((mask & 0x80UL) != 0) flags.Add("HwPowerBrake");
        return flags.Count == 0 ? "None" : string.Join("|", flags);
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
        if (_init && _nvmlShutdown != null)
        {
            try { _nvmlShutdown(); } catch { }
        }

        _init = false;
        _gpus.Clear();
        ReleaseLibrary();
    }
}
