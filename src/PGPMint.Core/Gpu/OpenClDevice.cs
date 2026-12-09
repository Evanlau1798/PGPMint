using System.Diagnostics;
using System.Runtime.InteropServices;
using PGPMint.Core.Crypto;
using PGPMint.Core.Search;

namespace PGPMint.Core.Gpu;

public sealed unsafe class OpenClDevice : IGpuSearchDevice
{
    public const int FourKeyCount = 4;
    internal const int DefaultWorkgroupSize = 128;
    internal const int ScheduleParamUints = FourKeyCount * Sha1ScheduleHelper.ScheduleRounds + 4;
    internal const int ScheduleParamBytes = ScheduleParamUints * sizeof(uint);

    private readonly nint _deviceId;
    private readonly bool _supportsFillBuffer;
    private readonly bool _useByValueSchedule;
    private readonly bool _enableNvidiaImadOffload;
    private readonly string _effectiveCacheDirectory;
    private readonly nint _context;
    private readonly nint _queue;
    private readonly nint _program;
    private readonly nint _kernel;
    private readonly nint _singleKernel;
    private readonly nint _blockBuffer;
    private readonly nint _ruleBuffer;

    private string? _cachedJitMultiMask;
    private nint _jitMultiProgram;
    private nint _jitMultiKernel;

    private readonly nuint _groupSize;
    private readonly ulong _candidatesPerGroup;

    private nint _resultsBuffer;
    private uint[]? _resultsHost;
    private GCHandle _resultsHostPin;
    private int _allocatedCapacity;
    private bool _counterMayBeDirty = true;

    private nint _lastActiveKernel;
    private bool _hasLastScalarArgs;
    private uint _lastFirstArg;
    private uint _lastCountArg;
    private uint _lastLowMaskArg;
    private uint _lastLowTargetArg;
    private uint _lastHighMaskArg;
    private uint _lastHighTargetArg;
    private uint _lastCapacityArg;
    private uint _lastModeArg;

    private readonly byte[][] _cachedKeys = new byte[FourKeyCount][];
    private readonly uint[] _scheduleParamHost = new uint[ScheduleParamUints];
    private readonly uint[] _ruleTableHost = new uint[PatternPlan.RuleTableUints];
    private string? _cachedRuleMask;
    private bool _hasCachedKeys;
    private double _emaMsPerTimestamp;
    private bool _timerPeriodAcquired;
    private bool _disposed;

    public GpuDeviceInfo Info { get; }
    public int KeysPerBatch => FourKeyCount;
    public long MaxCandidatesPerBatch { get; }
    public string KernelVersion => OpenClKernelSource.KernelVersion;

    internal bool LoadedProgramBinary { get; }

    internal static GpuKernelConfiguration ConfigurationFor(nuint maxWorkgroupSize, bool useByValueSchedule = true, int workgroupSize = 128) =>
        new(FourKeyCount, (int)Math.Clamp(maxWorkgroupSize, 1, (nuint)workgroupSize), 1,
            useByValueSchedule ? "cmem0-v4" : "constptr-v4");

    internal OpenClDevice(
        nint deviceId,
        GpuDeviceInfo info,
        bool supportsFillBuffer,
        string programCacheDirectory,
        nuint maxParameterSize = ScheduleParamBytes,
        int workgroupSize = 128,
        bool? enableNvidiaImadOffload = null)
    {
        GpuDeviceIdentity.ValidateWorkgroup(workgroupSize);
        _deviceId = deviceId;
        _supportsFillBuffer = supportsFillBuffer;
        _useByValueSchedule = maxParameterSize >= ScheduleParamBytes;
        _enableNvidiaImadOffload = enableNvidiaImadOffload ?? ShouldUseNvidiaImadOffload(deviceId, info);

        Array.Copy(Sha1ScheduleHelper.PhaseConstants, 0, _scheduleParamHost, FourKeyCount * Sha1ScheduleHelper.ScheduleRounds, 4);

        ulong batchMemoryBytes = info.DedicatedVideoMemoryBytes;
        if (batchMemoryBytes < 6UL * 1024UL * 1024UL * 1024UL)
        {
            ulong queriedGlobal = 0;
            if (OpenClNative.clGetDeviceInfo(deviceId, OpenClNative.ClDeviceGlobalMemSize, (nuint)sizeof(ulong), &queriedGlobal, null) == OpenClNative.ClSuccess)
            {
                batchMemoryBytes = Math.Max(batchMemoryBytes, queriedGlobal);
            }
        }

        // Keep a coarse device ceiling above the adaptive batch limit (supports high-RAM unified-memory GPUs like GB10).
        MaxCandidatesPerBatch = batchMemoryBytes >= 6UL * 1024UL * 1024UL * 1024UL
            ? (1L << 30)
            : batchMemoryBytes >= 4UL * 1024UL * 1024UL * 1024UL
                ? (1L << 29)
                : (1L << 27);

        int err = 0;
        nint dev = deviceId;
        _context = OpenClNative.clCreateContext(null, 1, &dev, 0, 0, &err);
        if (err != OpenClNative.ClSuccess || _context == 0)
        {
            throw new InvalidOperationException($"clCreateContext failed ({err}) for '{info.Name}'.");
        }

        try
        {
            _queue = OpenClNative.clCreateCommandQueue(_context, deviceId, 0, &err);
            if (err != OpenClNative.ClSuccess || _queue == 0)
            {
                throw new InvalidOperationException($"clCreateCommandQueue failed ({err}).");
            }

            GpuDeviceInfo normalizedInfo = info with
            {
                BackendName = "OpenCL",
                KernelVersion = OpenClKernelSource.KernelVersion
            };

            _effectiveCacheDirectory = workgroupSize == DefaultWorkgroupSize
                ? programCacheDirectory
                : Path.Combine(programCacheDirectory, $"wg{workgroupSize}");

            (_program, _kernel, _singleKernel, LoadedProgramBinary) = OpenClProgramCache.Create(
                _context, deviceId, normalizedInfo,
                _effectiveCacheDirectory,
                _useByValueSchedule,
                _enableNvidiaImadOffload);

            nuint kernelMaxGroup = DefaultWorkgroupSize;
            nuint singleMaxGroup = DefaultWorkgroupSize;
            OpenClNative.clGetKernelWorkGroupInfo(_kernel, deviceId, OpenClNative.ClKernelWorkGroupSize, (nuint)sizeof(nuint), &kernelMaxGroup, null);
            OpenClNative.clGetKernelWorkGroupInfo(_singleKernel, deviceId, OpenClNative.ClKernelWorkGroupSize, (nuint)sizeof(nuint), &singleMaxGroup, null);
            GpuKernelConfiguration configuration = ConfigurationFor(Math.Min(kernelMaxGroup, singleMaxGroup), _useByValueSchedule, workgroupSize);
            _groupSize = (nuint)configuration.WorkgroupSize;
            Info = normalizedInfo with { KernelConfiguration = configuration };
            _candidatesPerGroup = (ulong)_groupSize * (info.IsDiscrete ? 32UL : 8UL);

            if (!_useByValueSchedule)
            {
                _blockBuffer = OpenClNative.clCreateBuffer(_context, OpenClNative.ClMemReadOnly, (nuint)ScheduleParamBytes, null, &err);
                if (err != OpenClNative.ClSuccess || _blockBuffer == 0)
                {
                    throw new InvalidOperationException($"clCreateBuffer(block) failed ({err}).");
                }

                nint blockArg = _blockBuffer;
                CheckCl(OpenClNative.clSetKernelArg(_kernel, 0, (nuint)sizeof(nint), &blockArg), "clSetKernelArg(0)");
                CheckCl(OpenClNative.clSetKernelArg(_singleKernel, 0, (nuint)sizeof(nint), &blockArg), "clSetKernelArg(single,0)");
            }

            _ruleBuffer = OpenClNative.clCreateBuffer(_context, OpenClNative.ClMemReadOnly, (nuint)(PatternPlan.RuleTableUints * sizeof(uint)), null, &err);
            if (err != OpenClNative.ClSuccess || _ruleBuffer == 0)
            {
                throw new InvalidOperationException($"clCreateBuffer(rules) failed ({err}).");
            }

            nint ruleArg = _ruleBuffer;
            CheckCl(OpenClNative.clSetKernelArg(_kernel, 10, (nuint)sizeof(nint), &ruleArg), "clSetKernelArg(10)");

            if (OperatingSystem.IsWindows())
            {
                try
                {
                    if (OpenClNative.timeBeginPeriod(1u) == 0u)
                    {
                        _timerPeriodAcquired = true;
                    }
                }
                catch
                {
                    // Optional Windows 1ms timer resolution; fall back gracefully if unavailable.
                }
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public IReadOnlyList<uint>[] ScanGroup(
        IReadOnlyList<byte[]> publicKeys,
        uint startTimestamp,
        uint timestampCount,
        KeyIdPattern pattern,
        int capacity = 1024) =>
        ScanBatch(publicKeys, startTimestamp, timestampCount, pattern, capacity).Hits;

    public SearchBatchResult ScanBatch(
        IReadOnlyList<byte[]> publicKeys,
        uint startTimestamp,
        uint timestampCount,
        KeyIdPattern pattern,
        int capacity = 1024,
        SearchResultMode resultMode = SearchResultMode.EnumerateAll,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(publicKeys);
        ArgumentNullException.ThrowIfNull(pattern);

        if (publicKeys.Count != FourKeyCount)
        {
            throw new ArgumentException($"Expected exactly {FourKeyCount} public keys.", nameof(publicKeys));
        }

        if (timestampCount == 0 || (ulong)startTimestamp + timestampCount > (1UL << 32))
        {
            throw new ArgumentOutOfRangeException(nameof(timestampCount), "Timestamp range exceeds uint32 bounds.");
        }

        if ((long)timestampCount * FourKeyCount > MaxCandidatesPerBatch)
        {
            throw new ArgumentOutOfRangeException(nameof(timestampCount), "Batch exceeds device MaxCandidatesPerBatch.");
        }

        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be positive.");
        }

        int resultCapacity = resultMode switch
        {
            SearchResultMode.FindOne => 1,
            SearchResultMode.EnumerateAll => capacity,
            _ => throw new ArgumentOutOfRangeException(nameof(resultMode))
        };

        if (cancellationToken.IsCancellationRequested)
        {
            return SearchBatchResult.CancelledBeforeDispatch(FourKeyCount);
        }

        PatternPlan plan = PatternPlan.From(pattern);
        if (plan.IsMultiRule || plan.HasExtendedPredicates)
        {
            EnsureJitMultiKernel(pattern.CanonicalMask, plan);
            if (_jitMultiKernel == 0)
            {
                UploadRuleTableIfNeeded(pattern.CanonicalMask, plan);
            }
        }
        UploadKeySchedulesIfNeeded(publicKeys);
        EnsureResultsBuffer(resultCapacity);
        int distinctKeys = GpuSearchBatch.CountDistinctKeys(publicKeys);
        return GpuSearchBatch.Run(FourKeyCount, distinctKeys, startTimestamp, timestampCount, resultCapacity, resultMode, cancellationToken,
            (first, count) => Dispatch(first, count, plan, resultCapacity, resultMode));
    }

    private uint[] Dispatch(
        uint startTimestamp,
        uint timestampCount,
        PatternPlan plan,
        int capacity,
        SearchResultMode resultMode)
    {
        int strideUints = capacity + 1;
        int totalUints = FourKeyCount * strideUints;
        nuint totalBytes = (nuint)(totalUints * sizeof(uint));

        if (_counterMayBeDirty)
        {
            bool filled = false;
            if (_supportsFillBuffer)
            {
                uint zero = 0;
                int status = OpenClNative.clEnqueueFillBuffer(_queue, _resultsBuffer, &zero, sizeof(uint), 0, totalBytes, 0, null, null);
                if (status == OpenClNative.ClDeviceNotAvailable)
                {
                    CheckCl(status, "clEnqueueFillBuffer");
                }
                filled = status == OpenClNative.ClSuccess;
            }

            if (!filled)
            {
                Array.Clear(_resultsHost!, 0, totalUints);
                uint* hostPtr = (uint*)_resultsHostPin.AddrOfPinnedObject();
                CheckCl(OpenClNative.clEnqueueWriteBuffer(_queue, _resultsBuffer, 1, 0, totalBytes, hostPtr, 0, null, null), "clEnqueueWriteBuffer(clear)");
            }
        }

        _counterMayBeDirty = true;

        uint firstArg = startTimestamp;
        uint countArg = timestampCount;
        uint lowMaskArg = plan.LowMask;
        uint lowTargetArg = plan.LowTarget;
        uint highMaskArg = plan.HighMask;
        uint highTargetArg = plan.HighTarget;
        uint capArg = (uint)capacity;
        uint modeArg = (uint)resultMode;

        nint activeKernel = (plan.IsMultiRule || plan.HasExtendedPredicates)
            ? (_jitMultiKernel != 0 ? _jitMultiKernel : _kernel)
            : _singleKernel;

        if (!_hasLastScalarArgs || activeKernel != _lastActiveKernel)
        {
            nint resultsArg = _resultsBuffer;
            CheckCl(OpenClNative.clSetKernelArg(activeKernel, 1, (nuint)sizeof(nint), &resultsArg), "clSetKernelArg(1)");
            CheckCl(OpenClNative.clSetKernelArg(activeKernel, 2, sizeof(uint), &firstArg), "clSetKernelArg(2)");
            CheckCl(OpenClNative.clSetKernelArg(activeKernel, 3, sizeof(uint), &countArg), "clSetKernelArg(3)");
            CheckCl(OpenClNative.clSetKernelArg(activeKernel, 4, sizeof(uint), &lowMaskArg), "clSetKernelArg(4)");
            CheckCl(OpenClNative.clSetKernelArg(activeKernel, 5, sizeof(uint), &lowTargetArg), "clSetKernelArg(5)");
            CheckCl(OpenClNative.clSetKernelArg(activeKernel, 6, sizeof(uint), &highMaskArg), "clSetKernelArg(6)");
            CheckCl(OpenClNative.clSetKernelArg(activeKernel, 7, sizeof(uint), &highTargetArg), "clSetKernelArg(7)");
            CheckCl(OpenClNative.clSetKernelArg(activeKernel, 8, sizeof(uint), &capArg), "clSetKernelArg(8)");
            CheckCl(OpenClNative.clSetKernelArg(activeKernel, 9, sizeof(uint), &modeArg), "clSetKernelArg(9)");
            _hasLastScalarArgs = true;
            _lastActiveKernel = activeKernel;
            _lastFirstArg = firstArg;
            _lastCountArg = countArg;
            _lastLowMaskArg = lowMaskArg;
            _lastLowTargetArg = lowTargetArg;
            _lastHighMaskArg = highMaskArg;
            _lastHighTargetArg = highTargetArg;
            _lastCapacityArg = capArg;
            _lastModeArg = modeArg;
        }
        else
        {
            if (firstArg != _lastFirstArg) { CheckCl(OpenClNative.clSetKernelArg(activeKernel, 2, sizeof(uint), &firstArg), "clSetKernelArg(2)"); _lastFirstArg = firstArg; }
            if (countArg != _lastCountArg) { CheckCl(OpenClNative.clSetKernelArg(activeKernel, 3, sizeof(uint), &countArg), "clSetKernelArg(3)"); _lastCountArg = countArg; }
            if (lowMaskArg != _lastLowMaskArg) { CheckCl(OpenClNative.clSetKernelArg(activeKernel, 4, sizeof(uint), &lowMaskArg), "clSetKernelArg(4)"); _lastLowMaskArg = lowMaskArg; }
            if (lowTargetArg != _lastLowTargetArg) { CheckCl(OpenClNative.clSetKernelArg(activeKernel, 5, sizeof(uint), &lowTargetArg), "clSetKernelArg(5)"); _lastLowTargetArg = lowTargetArg; }
            if (highMaskArg != _lastHighMaskArg) { CheckCl(OpenClNative.clSetKernelArg(activeKernel, 6, sizeof(uint), &highMaskArg), "clSetKernelArg(6)"); _lastHighMaskArg = highMaskArg; }
            if (highTargetArg != _lastHighTargetArg) { CheckCl(OpenClNative.clSetKernelArg(activeKernel, 7, sizeof(uint), &highTargetArg), "clSetKernelArg(7)"); _lastHighTargetArg = highTargetArg; }
            if (capArg != _lastCapacityArg) { CheckCl(OpenClNative.clSetKernelArg(activeKernel, 8, sizeof(uint), &capArg), "clSetKernelArg(8)"); _lastCapacityArg = capArg; }
            if (modeArg != _lastModeArg) { CheckCl(OpenClNative.clSetKernelArg(activeKernel, 9, sizeof(uint), &modeArg), "clSetKernelArg(9)"); _lastModeArg = modeArg; }
        }

        ulong groups = Math.Max(1UL, ((ulong)timestampCount + _candidatesPerGroup - 1UL) / _candidatesPerGroup);
        nuint globalSize = (nuint)(groups * _groupSize);
        nuint localSize = _groupSize;

        long dispatchStart = Stopwatch.GetTimestamp();
        nint kernelEvent = 0;
        CheckCl(OpenClNative.clEnqueueNDRangeKernel(_queue, activeKernel, 1, null, &globalSize, &localSize, 0, null, &kernelEvent), "clEnqueueNDRangeKernel");

        uint[] readback = _resultsHost!;
        uint* readPtr = (uint*)_resultsHostPin.AddrOfPinnedObject();
        bool overslept = false;
        try
        {
            overslept = WaitForKernelEventLowCpu(kernelEvent, dispatchStart, timestampCount);
            CheckCl(OpenClNative.clEnqueueReadBuffer(_queue, _resultsBuffer, 1, 0, totalBytes, readPtr, 0, null, null), "clEnqueueReadBuffer");
        }
        finally
        {
            if (kernelEvent != 0)
            {
                OpenClNative.clReleaseEvent(kernelEvent);
            }
        }

        if (timestampCount >= 65_536u)
        {
            double elapsedMs = Stopwatch.GetElapsedTime(dispatchStart).TotalMilliseconds;
            if (double.IsFinite(elapsedMs) && elapsedMs > 0.0)
            {
                if (overslept)
                {
                    _emaMsPerTimestamp = _emaMsPerTimestamp > 0.0
                        ? Math.Min(_emaMsPerTimestamp * 0.65, (elapsedMs / timestampCount) * 0.65)
                        : 0.0;
                }
                else if (elapsedMs >= 4.0)
                {
                    double msPerStamp = elapsedMs / timestampCount;
                    _emaMsPerTimestamp = _emaMsPerTimestamp <= 0.0
                        ? msPerStamp
                        : (_emaMsPerTimestamp * 0.8 + msPerStamp * 0.2);
                }
            }
        }

        _counterMayBeDirty = GpuSearchBatch.HasHits(readback, strideUints, FourKeyCount);
        return readback;
    }

    private bool WaitForKernelEventLowCpu(nint kernelEvent, long dispatchStart, uint timestampCount)
    {
        if (kernelEvent == 0)
        {
            return false;
        }

        double predictedMs = _emaMsPerTimestamp > 0.0 ? _emaMsPerTimestamp * timestampCount : 0.0;
        bool shouldWaitLowCpu = predictedMs >= 4.0 || (_emaMsPerTimestamp <= 0.0 && timestampCount >= 4_194_304u);
        if (!shouldWaitLowCpu)
        {
            return false;
        }

        if (OpenClNative.clFlush(_queue) != OpenClNative.ClSuccess)
        {
            return false;
        }

        int status = 3;
        if (OpenClNative.clGetEventInfo(kernelEvent, OpenClNative.ClEventCommandExecutionStatus, sizeof(int), &status, null) != OpenClNative.ClSuccess ||
            status <= OpenClNative.ClComplete)
        {
            return false;
        }

        if (predictedMs >= 5.0)
        {
            int preSleepMs = (int)Math.Clamp(predictedMs * 0.72, 1.0, 16.0);
            Thread.Sleep(preSleepMs);
            if (OpenClNative.clGetEventInfo(kernelEvent, OpenClNative.ClEventCommandExecutionStatus, sizeof(int), &status, null) != OpenClNative.ClSuccess)
            {
                return false;
            }
            if (status <= OpenClNative.ClComplete)
            {
                return true;
            }
        }

        while (true)
        {
            if (OpenClNative.clGetEventInfo(kernelEvent, OpenClNative.ClEventCommandExecutionStatus, sizeof(int), &status, null) != OpenClNative.ClSuccess ||
                status <= OpenClNative.ClComplete)
            {
                return false;
            }

            double elapsedMs = Stopwatch.GetElapsedTime(dispatchStart).TotalMilliseconds;
            if (predictedMs >= 5.0 && elapsedMs >= predictedMs - 1.5 && elapsedMs <= predictedMs + 0.8)
            {
                Thread.Yield();
            }
            else
            {
                Thread.Sleep(1);
            }
        }
    }

    private void UploadKeySchedulesIfNeeded(IReadOnlyList<byte[]> publicKeys)
    {
        bool unchanged = _hasCachedKeys;
        if (unchanged)
        {
            for (int lane = 0; lane < FourKeyCount; lane++)
            {
                if (!publicKeys[lane].AsSpan().SequenceEqual(_cachedKeys[lane]))
                {
                    unchanged = false;
                    break;
                }
            }
        }

        if (unchanged)
        {
            return;
        }

        for (int lane = 0; lane < FourKeyCount; lane++)
        {
            if (publicKeys[lane].Length != Ed25519KeyGenerator.KeyByteLength)
            {
                throw new ArgumentException("Each Ed25519 public key must be 32 bytes.", nameof(publicKeys));
            }
        }

        _hasCachedKeys = false;
        for (int lane = 0; lane < FourKeyCount; lane++)
        {
            uint[] sched = Sha1ScheduleHelper.GetOrComputeFixedSchedule(publicKeys[lane]);
            for (int t = 0; t < Sha1ScheduleHelper.ScheduleRounds; t++)
            {
                _scheduleParamHost[t * FourKeyCount + lane] = sched[t];
            }
        }

        fixed (uint* ptr = _scheduleParamHost)
        {
            if (_useByValueSchedule)
            {
                CheckCl(OpenClNative.clSetKernelArg(_kernel, 0, (nuint)ScheduleParamBytes, ptr), "clSetKernelArg(0)");
                CheckCl(OpenClNative.clSetKernelArg(_singleKernel, 0, (nuint)ScheduleParamBytes, ptr), "clSetKernelArg(single,0)");
                if (_jitMultiKernel != 0)
                {
                    CheckCl(OpenClNative.clSetKernelArg(_jitMultiKernel, 0, (nuint)ScheduleParamBytes, ptr), "clSetKernelArg(jit,0)");
                }
            }
            else
            {
                CheckCl(OpenClNative.clEnqueueWriteBuffer(_queue, _blockBuffer, 1, 0, (nuint)ScheduleParamBytes, ptr, 0, null, null), "clEnqueueWriteBuffer(blocks)");
            }
        }

        for (int lane = 0; lane < FourKeyCount; lane++)
        {
            _cachedKeys[lane] = (byte[])publicKeys[lane].Clone();
        }

        _hasCachedKeys = true;
    }

    private void EnsureJitMultiKernel(string canonicalMask, PatternPlan plan)
    {
        if (string.Equals(_cachedJitMultiMask, canonicalMask, StringComparison.Ordinal))
        {
            return;
        }

        if (_jitMultiKernel != 0) { OpenClNative.clReleaseKernel(_jitMultiKernel); _jitMultiKernel = 0; }
        if (_jitMultiProgram != 0) { OpenClNative.clReleaseProgram(_jitMultiProgram); _jitMultiProgram = 0; }
        _lastActiveKernel = 0;
        _cachedJitMultiMask = null;

        (nint jitProg, nint jitKern) = OpenClProgramCache.TryCreateSpecializedMultiKernel(
            _context, _deviceId, Info, _effectiveCacheDirectory, plan, _useByValueSchedule, _enableNvidiaImadOffload);

        if (jitKern != 0)
        {
            nuint jitMaxGroup = 0;
            int wgErr = OpenClNative.clGetKernelWorkGroupInfo(
                jitKern, _deviceId, OpenClNative.ClKernelWorkGroupSize, (nuint)sizeof(nuint), &jitMaxGroup, null);
            if (wgErr != OpenClNative.ClSuccess || jitMaxGroup < _groupSize)
            {
                OpenClNative.clReleaseKernel(jitKern);
                if (jitProg != 0) OpenClNative.clReleaseProgram(jitProg);
                if (wgErr == OpenClNative.ClDeviceNotAvailable)
                {
                    CheckCl(wgErr, "clGetKernelWorkGroupInfo(jit)");
                }
                _cachedJitMultiMask = canonicalMask;
                return;
            }

            int argErr = OpenClNative.ClSuccess;
            if (!_useByValueSchedule)
            {
                nint blockArg = _blockBuffer;
                argErr = OpenClNative.clSetKernelArg(jitKern, 0, (nuint)sizeof(nint), &blockArg);
            }
            else if (_hasCachedKeys)
            {
                fixed (uint* ptr = _scheduleParamHost)
                {
                    argErr = OpenClNative.clSetKernelArg(jitKern, 0, (nuint)ScheduleParamBytes, ptr);
                }
            }

            if (argErr != OpenClNative.ClSuccess)
            {
                OpenClNative.clReleaseKernel(jitKern);
                if (jitProg != 0) OpenClNative.clReleaseProgram(jitProg);
                if (argErr == OpenClNative.ClDeviceNotAvailable)
                {
                    CheckCl(argErr, "clSetKernelArg(jit,0)");
                }
                _cachedJitMultiMask = canonicalMask;
                return;
            }

            _jitMultiProgram = jitProg;
            _jitMultiKernel = jitKern;
        }

        _cachedJitMultiMask = canonicalMask;
    }

    private void UploadRuleTableIfNeeded(string canonicalMask, PatternPlan plan)
    {
        if (string.Equals(_cachedRuleMask, canonicalMask, StringComparison.Ordinal))
        {
            return;
        }

        plan.WriteRuleTable(_ruleTableHost);
        fixed (uint* ptr = _ruleTableHost)
        {
            CheckCl(
                OpenClNative.clEnqueueWriteBuffer(_queue, _ruleBuffer, 1, 0, (nuint)(PatternPlan.RuleTableUints * sizeof(uint)), ptr, 0, null, null),
                "clEnqueueWriteBuffer(rules)");
        }

        _cachedRuleMask = canonicalMask;
    }

    private void EnsureResultsBuffer(int capacity)
    {
        if (_resultsBuffer != 0 && _allocatedCapacity == capacity)
        {
            return;
        }

        ReleaseResultsResources();

        int totalUints = FourKeyCount * (capacity + 1);
        nuint bytes = (nuint)(totalUints * sizeof(uint));
        int err = 0;
        _resultsBuffer = OpenClNative.clCreateBuffer(_context, OpenClNative.ClMemReadWrite | OpenClNative.ClMemAllocHostPtr, bytes, null, &err);
        if (err != OpenClNative.ClSuccess || _resultsBuffer == 0)
        {
            _resultsBuffer = OpenClNative.clCreateBuffer(_context, OpenClNative.ClMemReadWrite, bytes, null, &err);
        }

        CheckCl(err, "clCreateBuffer(results)");
        if (_resultsBuffer == 0)
        {
            throw new InvalidOperationException($"clCreateBuffer(results) failed ({err}).");
        }

        _resultsHost = new uint[totalUints];
        _resultsHostPin = GCHandle.Alloc(_resultsHost, GCHandleType.Pinned);
        _allocatedCapacity = capacity;
        _counterMayBeDirty = true;
        _hasLastScalarArgs = false;
    }

    private void ReleaseResultsResources()
    {
        if (_resultsBuffer != 0)
        {
            OpenClNative.clReleaseMemObject(_resultsBuffer);
            _resultsBuffer = 0;
        }

        if (_resultsHostPin.IsAllocated)
        {
            _resultsHostPin.Free();
        }

        _resultsHost = null;
        _allocatedCapacity = 0;
        _hasLastScalarArgs = false;
    }

    private static bool ShouldUseNvidiaImadOffload(nint deviceId, GpuDeviceInfo info)
    {
        if (info.VendorId != 0x10DEu)
        {
            return false;
        }

        // Ampere (sm_8x) and Ada (sm_89) route IMAD to the FMA pipe separately from the 64-wide INT32 ALU pipe.
        // Blackwell (sm_120) has 128-wide native INT32 ALU and regresses ~3-4% under IMAD offload (verified on RTX 5090).
        uint major = 0;
        if (OpenClNative.clGetDeviceInfo(deviceId, OpenClNative.ClDeviceComputeCapabilityMajorNv, sizeof(uint), &major, null) == OpenClNative.ClSuccess &&
            major > 0u)
        {
            return major == 8u;
        }

        return VulkanDevice.ShouldUseNvidiaImadOffload(info);
    }

    private static void CheckCl(int err, string operation)
    {
        if (err == OpenClNative.ClDeviceNotAvailable)
        {
            throw new GpuDeviceLostException($"OpenCL {operation} failed because the GPU is unavailable ({err}).");
        }

        if (err != OpenClNative.ClSuccess)
        {
            throw new InvalidOperationException($"OpenCL {operation} failed with error code {err}.");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReleaseResultsResources();
        if (_ruleBuffer != 0) { OpenClNative.clReleaseMemObject(_ruleBuffer); }
        if (_blockBuffer != 0) { OpenClNative.clReleaseMemObject(_blockBuffer); }
        if (_jitMultiKernel != 0) { OpenClNative.clReleaseKernel(_jitMultiKernel); }
        if (_jitMultiProgram != 0) { OpenClNative.clReleaseProgram(_jitMultiProgram); }
        if (_singleKernel != 0) { OpenClNative.clReleaseKernel(_singleKernel); }
        if (_kernel != 0) { OpenClNative.clReleaseKernel(_kernel); }
        if (_program != 0) { OpenClNative.clReleaseProgram(_program); }
        if (_queue != 0) { OpenClNative.clReleaseCommandQueue(_queue); }
        if (_context != 0) { OpenClNative.clReleaseContext(_context); }
        if (_timerPeriodAcquired)
        {
            _timerPeriodAcquired = false;
            try
            {
                OpenClNative.timeEndPeriod(1u);
            }
            catch
            {
                // Ignore cleanup failure on shutdown.
            }
        }
    }
}
