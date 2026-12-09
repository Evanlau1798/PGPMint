using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using PGPMint.Core.Crypto;

namespace PGPMint.Core.Search;

public enum CurveBenchmarkPhase
{
    Preflight = 0,
    Cooldown = 1,
    IdleBaseline = 2,
    CurveSweep = 3,
    Stability60s = 4,
    Completed = 5
}

public sealed record CurveBenchmarkProgress(
    CurveBenchmarkPhase Phase,
    int StepIndex,
    int TotalSteps,
    double OverallFraction,
    string StatusMessage,
    double? LatestGhps = null,
    double? LatestPowerW = null,
    double? LatestTempC = null,
    int? TargetLoadPercent = null,
    int? PhaseCurrent = null,
    int? PhaseTotal = null,
    bool IsWarmup = false);

public sealed record CurveBenchmarkOptions
{
    public KeyIdPattern Pattern { get; init; } = KeyIdPattern.Parse(CurveSubmissionDocument.CanonicalPatternMask, matchAnywhere: false);
    public int CooldownMaxSeconds { get; init; } = 30;
    public double CooldownTargetTempC { get; init; } = 55.0;
    public int SettleSeconds { get; init; } = 3;
    public int MeasureSeconds { get; init; } = 5;
    public int StabilityWarmupSeconds { get; init; } = 5;
    public int StabilitySeconds { get; init; } = 60;
    public bool UiIsolated { get; init; } = true;
    public IReadOnlySet<int>? IgnoredContentionPids { get; init; }
}

public sealed record CurveBenchmarkRunResult(
    CurveSubmissionDocument Document,
    EfficiencyProfile Profile,
    string? SavedJsonPath);

/// <summary>
/// Standardized full-phase GPU efficiency curve benchmark shared by PGPMint CLI and all Desktop GUIs:
/// Phase 0: Pre-flight GPU contention check + thermal cooldown.
/// Phase 1: 0% idle baseline (3s settle + 5s measure).
/// Phase 2: 5s full-load warmup + 60s sustained FullSpeed stability (mean, median, CV%, thermal/power-cap tracking),
///          capturing the settled final 10s at 10 Hz as the canonical 100% baseline curve point.
/// Phase 3: 19-point descending curve sweep from 95% down to 5% (5% steps, 3s settle + 5s measure, single non-sliding target)
///          anchored to the thermally settled 100% full-load baseline.
/// Continuously monitors external GPU 3D/Compute contention off the worker thread and aborts immediately on interference.
/// </summary>
public sealed class EfficiencyCurveRunner : IDisposable
{
    private const int TotalProgressSteps = 22; // 0: cooldown, 1: idle, 2: warmup + 60s stability (100%), 3..21: 95%..5%, 22: completed
    private const int ConsecutiveContentionTicksToAbort = 2;

    private readonly IGpuBackend _backend;
    private readonly IGpuTelemetrySensor _sensor;
    private readonly bool _ownsSensor;
    private readonly NvmlRichProbe _nvml;
    private readonly bool _ownsNvml;
    private readonly IGpuContentionDetector _contention;
    private readonly bool _ownsContention;

    public EfficiencyCurveRunner(
        IGpuBackend backend,
        IGpuTelemetrySensor? sensor = null,
        NvmlRichProbe? nvml = null,
        IGpuContentionDetector? contentionDetector = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _nvml = nvml ?? new NvmlRichProbe();
        _ownsNvml = nvml is null;

        if (sensor is not null)
        {
            _sensor = sensor;
            _ownsSensor = false;
        }
        else
        {
            _sensor = MultiGpuCoordinator.CreateDefaultTelemetrySensor();
            _ownsSensor = true;
        }

        if (contentionDetector is not null)
        {
            _contention = contentionDetector;
            _ownsContention = false;
        }
        else
        {
            _contention = new GpuContentionDetector(_sensor, _nvml);
            _ownsContention = true;
        }
    }

    public Task<GpuContentionReport> CheckPreflightContentionAsync(
        IReadOnlyList<GpuDeviceInfo> devices,
        IReadOnlySet<int>? ignoredPids = null,
        CancellationToken cancellationToken = default) =>
        _contention.InspectBeforeRunAsync(devices, ignoredPids, cancellationToken);

    public async Task<CurveBenchmarkRunResult> RunAsync(
        IReadOnlyList<GpuDeviceInfo> targetDevices,
        CurveBenchmarkOptions? options = null,
        string? outputJsonPath = null,
        IProgress<CurveBenchmarkProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetDevices);
        if (targetDevices.Count == 0)
        {
            throw new InvalidOperationException("At least one GPU device is required.");
        }

        options ??= new CurveBenchmarkOptions();

        // Phase 0a: Strict pre-flight GPU contention check
        progress?.Report(new CurveBenchmarkProgress(
            CurveBenchmarkPhase.Preflight, 0, TotalProgressSteps, 0.01,
            "Checking for active GPU applications..."));
        GpuContentionReport preflight = await _contention
            .InspectBeforeRunAsync(targetDevices, options.IgnoredContentionPids, cancellationToken)
            .ConfigureAwait(false);
        if (preflight.IsContended)
        {
            throw new GpuContentionAbortedException(preflight, occurredDuringRun: false);
        }

        // Resolve NVML indices once before running
        int[] nvmlIndices = targetDevices.Select(d => _nvml.MatchDeviceIndex(d)).ToArray();

        // Phase 0b: Cooldown to clean thermal baseline
        if (options.CooldownMaxSeconds > 0)
        {
            await RunCooldownAsync(targetDevices, nvmlIndices, options, progress, cancellationToken).ConfigureAwait(false);
        }

        (_backend as IWorkloadGpuBackend)?.SetWorkload(options.Pattern);

        var openDevices = new List<IGpuSearchDevice>(targetDevices.Count);
        var workers = new List<WorkerState>(targetDevices.Count);
        using IDisposable qosScope = WindowsComputeQoS.AcquireProcessScope();
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        GpuContentionReport? abortReport = null;

        try
        {
            foreach (GpuDeviceInfo info in targetDevices)
            {
                IGpuSearchDevice dev = _backend.CreateDevice(info);
                openDevices.Add(dev);
                workers.Add(new WorkerState(dev, options.Pattern, runCts.Token));
            }

            // Start off-worker background contention monitor (1 Hz; requires 2 consecutive contended ticks to abort)
            Task guardTask = Task.Run(async () =>
            {
                int streak = 0;
                try
                {
                    while (!runCts.Token.IsCancellationRequested)
                    {
                        await Task.Delay(1000, runCts.Token).ConfigureAwait(false);
                        GpuContentionReport report = _contention.SampleDuringRun(targetDevices, options.IgnoredContentionPids);
                        if (report.IsContended)
                        {
                            streak++;
                            if (streak >= ConsecutiveContentionTicksToAbort)
                            {
                                Interlocked.CompareExchange(ref abortReport, report, null);
                                try { runCts.Cancel(); }
                                catch (ObjectDisposedException) { }
                                break;
                            }
                        }
                        else
                        {
                            streak = 0;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Normal completion or external cancellation
                }
            }, CancellationToken.None);

            try
            {
                void ThrowIfContended()
                {
                    if (Volatile.Read(ref abortReport) is { } r)
                    {
                        throw new GpuContentionAbortedException(r, occurredDuringRun: true);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                }

                // Phase 1: 0% Idle baseline
                progress?.Report(new CurveBenchmarkProgress(
                    CurveBenchmarkPhase.IdleBaseline, 1, TotalProgressSteps, 0.05,
                    "Measuring 0% idle baseline...",
                    TargetLoadPercent: 0));
                await Task.Delay(TimeSpan.FromSeconds(options.SettleSeconds), runCts.Token).ConfigureAwait(false);
                List<AggregatedTick> idleTicks = await CollectTelemetryWindowAsync(
                    targetDevices, nvmlIndices, TimeSpan.FromSeconds(options.MeasureSeconds), runCts.Token).ConfigureAwait(false);
                ThrowIfContended();

                var curvePoints = new List<CurveDataPoint>(21)
                {
                    BuildCurvePoint(0, 0.0, idleTicks)
                };

                // Phase 2: Full-load warmup + 60s Sustained FullSpeed Stability (thermal soak + settled 100% baseline)
                ThrowIfContended();
                progress?.Report(new CurveBenchmarkProgress(
                    CurveBenchmarkPhase.Stability60s, 2, TotalProgressSteps, 0.08,
                    options.StabilityWarmupSeconds > 0
                        ? $"Warming up GPU ({options.StabilityWarmupSeconds}s) before {options.StabilitySeconds}s stability..."
                        : $"Measuring {options.StabilitySeconds}s sustained full-load stability...",
                    TargetLoadPercent: 100,
                    PhaseCurrent: 0,
                    PhaseTotal: options.StabilityWarmupSeconds > 0 ? options.StabilityWarmupSeconds : options.StabilitySeconds,
                    IsWarmup: options.StabilityWarmupSeconds > 0));

                (CurveStabilitySummary stability, CurveDataPoint fullPoint, double fullSpeedBaselineHps) =
                    await RunStabilityPhaseAsync(
                        workers,
                        targetDevices,
                        nvmlIndices,
                        options,
                        progress,
                        runCts.Token).ConfigureAwait(false);
                ThrowIfContended();

                curvePoints.Add(fullPoint);
                double fullLoadWatts = fullPoint.PowerMedianW;
                double fullLoadUtil = fullPoint.GpuUtilPct;

                progress?.Report(new CurveBenchmarkProgress(
                    CurveBenchmarkPhase.Stability60s,
                    2,
                    TotalProgressSteps,
                    0.36,
                    $"Load 100% (settled): {fullPoint.ActualGhps:F3} GH/s @ {fullPoint.PowerMedianW:F1} W ({fullPoint.Mhpw:F1} MH/W)",
                    fullPoint.ActualGhps,
                    fullPoint.PowerMedianW,
                    fullPoint.TempC,
                    TargetLoadPercent: 100,
                    PhaseCurrent: options.StabilitySeconds,
                    PhaseTotal: options.StabilitySeconds,
                    IsWarmup: false));

                // Phase 3: Descending curve sweep from 95% down to 5% in 5% increments (anchored to thermally settled 100%)
                var tierSamples = new List<EfficiencyCurveSample>(19);

                int stepOrdinal = 0;
                for (int pct = 95; pct >= 5; pct -= 5)
                {
                    ThrowIfContended();
                    stepOrdinal++;
                    double frac = pct / 100.0;

                    progress?.Report(new CurveBenchmarkProgress(
                        CurveBenchmarkPhase.CurveSweep,
                        2 + stepOrdinal,
                        TotalProgressSteps,
                        0.36 + ((stepOrdinal - 1) / 19.0) * 0.62,
                        $"Measuring load step {pct}% ({stepOrdinal}/19)...",
                        TargetLoadPercent: pct,
                        PhaseCurrent: stepOrdinal,
                        PhaseTotal: 19));

                    long stepTargetTotalHps = fullSpeedBaselineHps > 0.0
                        ? Math.Max(1L, (long)Math.Round(fullSpeedBaselineHps * frac, MidpointRounding.AwayFromZero))
                        : RateControl.FullSpeedSentinel;

                    long[] perDevCands = new long[workers.Count];
                    Task[] tasks = new Task[workers.Count];
                    for (int i = 0; i < workers.Count; i++)
                    {
                        int idx = i;
                        long perWorkerTarget = stepTargetTotalHps != RateControl.FullSpeedSentinel
                            ? Math.Max(1L, (long)Math.Round(stepTargetTotalHps / (double)workers.Count, MidpointRounding.AwayFromZero))
                            : RateControl.FullSpeedSentinel;
                        RateDirective dir = perWorkerTarget != RateControl.FullSpeedSentinel
                            ? new RateDirective(RateMode.Capped, perWorkerTarget)
                            : new RateDirective(RateMode.FullSpeed, RateControl.FullSpeedSentinel);

                        tasks[idx] = Task.Run(() =>
                        {
                            RunWorkerStep(
                                workers[idx],
                                options.Pattern,
                                dir,
                                options.SettleSeconds,
                                options.MeasureSeconds,
                                runCts.Token,
                                out long measured);
                            perDevCands[idx] = measured;
                        }, CancellationToken.None);
                    }

                    await Task.Delay(TimeSpan.FromSeconds(options.SettleSeconds), runCts.Token).ConfigureAwait(false);
                    long measureWallStart = Stopwatch.GetTimestamp();
                    List<AggregatedTick> ticks = await CollectTelemetryWindowAsync(
                        targetDevices, nvmlIndices, TimeSpan.FromSeconds(options.MeasureSeconds), runCts.Token).ConfigureAwait(false);

                    await Task.WhenAll(tasks).ConfigureAwait(false);
                    ThrowIfContended();

                    double elapsedMeasureSec = Math.Max(0.001, Stopwatch.GetElapsedTime(measureWallStart).TotalSeconds);
                    double actualHps = perDevCands.Sum() / elapsedMeasureSec;
                    CurveDataPoint pt = BuildCurvePoint(pct, actualHps / 1e9, ticks);
                    curvePoints.Add(pt);

                    if (frac <= EfficiencyCurveSelector.RampStartFraction + 0.031)
                    {
                        tierSamples.Add(new EfficiencyCurveSample(frac, actualHps, pt.PowerMedianW, pt.GpuUtilPct));
                    }

                    progress?.Report(new CurveBenchmarkProgress(
                        CurveBenchmarkPhase.CurveSweep,
                        2 + stepOrdinal,
                        TotalProgressSteps,
                        0.36 + (stepOrdinal / 19.0) * 0.62,
                        $"Load {pct}%: {pt.ActualGhps:F3} GH/s @ {pt.PowerMedianW:F1} W ({pt.Mhpw:F1} MH/W)",
                        pt.ActualGhps,
                        pt.PowerMedianW,
                        pt.TempC,
                        TargetLoadPercent: pct,
                        PhaseCurrent: stepOrdinal,
                        PhaseTotal: 19));
                }

                // Stop guard cleanly before building output
                try { runCts.Cancel(); } catch { }
                try { await guardTask.ConfigureAwait(false); } catch { }

                // Check one last time if contention aborted at the very end
                if (Volatile.Read(ref abortReport) is { } lateAbort)
                {
                    throw new GpuContentionAbortedException(lateAbort, occurredDuringRun: true);
                }

                EfficiencyProfile profile = EfficiencyCurveSelector.Select(
                    fullSpeedBaselineHps,
                    fullLoadWatts,
                    fullLoadUtil,
                    tierSamples);

                CurveSubmissionDocument document = BuildSanitizedDocument(
                    openDevices,
                    nvmlIndices,
                    options,
                    curvePoints,
                    stability,
                    profile);

                string? savedPath = null;
                if (!string.IsNullOrWhiteSpace(outputJsonPath))
                {
                    savedPath = Path.GetFullPath(outputJsonPath);
                    string? parent = Path.GetDirectoryName(savedPath);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    string tmpPath = savedPath + ".tmp";
                    await File.WriteAllTextAsync(tmpPath, document.ToJson(), CancellationToken.None).ConfigureAwait(false);
                    File.Move(tmpPath, savedPath, overwrite: true);
                }

                progress?.Report(new CurveBenchmarkProgress(
                    CurveBenchmarkPhase.Completed, TotalProgressSteps, TotalProgressSteps, 1.0,
                    $"Completed: {stability.MeanGhps:F3} GH/s steady (CV {stability.CvPercent:F2}%), {stability.MeanMhpw:F1} MH/W",
                    stability.MeanGhps,
                    stability.MeanPowerW,
                    stability.TempEndC));

                return new CurveBenchmarkRunResult(document, profile, savedPath);
            }
            catch (OperationCanceledException) when (Volatile.Read(ref abortReport) is { } r)
            {
                throw new GpuContentionAbortedException(r, occurredDuringRun: true);
            }
            finally
            {
                try { runCts.Cancel(); } catch { }
                try { await guardTask.ConfigureAwait(false); } catch { }
            }
        }
        finally
        {
            foreach (WorkerState w in workers)
            {
                w.Dispose();
            }

            foreach (IGpuSearchDevice d in openDevices)
            {
                d.Dispose();
            }
        }
    }

    private async Task RunCooldownAsync(
        IReadOnlyList<GpuDeviceInfo> targetDevices,
        int[] nvmlIndices,
        CurveBenchmarkOptions options,
        IProgress<CurveBenchmarkProgress>? progress,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < options.CooldownMaxSeconds)
        {
            ct.ThrowIfCancellationRequested();
            AggregatedTick tick = SampleOnce(targetDevices, nvmlIndices);
            if (tick.TempC is null || tick.TempC.Value <= options.CooldownTargetTempC)
            {
                break;
            }

            progress?.Report(new CurveBenchmarkProgress(
                CurveBenchmarkPhase.Cooldown, 0, TotalProgressSteps, 0.03,
                $"Cooling GPU to <= {options.CooldownTargetTempC:F0} C (current {tick.TempC.Value:F0} C)...",
                LatestPowerW: tick.PowerWatts,
                LatestTempC: tick.TempC,
                PhaseCurrent: (int)Math.Round(tick.TempC.Value, MidpointRounding.AwayFromZero),
                PhaseTotal: (int)Math.Round(options.CooldownTargetTempC, MidpointRounding.AwayFromZero)));

            await Task.Delay(1000, ct).ConfigureAwait(false);
            GpuContentionReport check = _contention.SampleDuringRun(targetDevices, options.IgnoredContentionPids);
            if (check.IsContended)
            {
                throw new GpuContentionAbortedException(check, occurredDuringRun: false);
            }
        }
    }

    private async Task<(CurveStabilitySummary Summary, CurveDataPoint SettledFullPoint, double SettledFullHps)> RunStabilityPhaseAsync(
        IReadOnlyList<WorkerState> workers,
        IReadOnlyList<GpuDeviceInfo> targetDevices,
        int[] nvmlIndices,
        CurveBenchmarkOptions options,
        IProgress<CurveBenchmarkProgress>? progress,
        CancellationToken ct)
    {
        int warmupSec = Math.Max(0, options.StabilityWarmupSeconds);
        int durationSec = Math.Max(5, options.StabilitySeconds);
        int tailWindowSec = Math.Min(10, durationSec);
        long[] liveCounters = new long[workers.Count];
        using var phaseCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        Task[] tasks = new Task[workers.Count];
        for (int i = 0; i < workers.Count; i++)
        {
            int idx = i;
            tasks[idx] = Task.Run(() =>
            {
                RunFullSpeedContinuous(workers[idx], options.Pattern, liveCounters, idx, phaseCts.Token);
            }, CancellationToken.None);
        }

        var secGhps = new List<double>(durationSec);
        var secPower = new List<double>(durationSec);
        var secTemps = new List<double>(durationSec);
        var tail10HzTicks = new List<AggregatedTick>(tailWindowSec * 12);
        int thermalThrottleSamples = 0;
        int powerCapSamples = 0;
        long tailStartCands = 0;
        long tailStartStamp = 0;
        long tailEndCands = 0;
        long tailEndStamp = 0;
        bool tailStarted = false;

        try
        {
            // Warmup lets AdaptiveBatchSizer and GPU P-state/clocks converge before stability CV% starts.
            if (warmupSec > 0)
            {
                for (int w = 1; w <= warmupSec; w++)
                {
                    await Task.Delay(1000, phaseCts.Token).ConfigureAwait(false);
                    AggregatedTick wTick = SampleOnce(targetDevices, nvmlIndices);
                    progress?.Report(new CurveBenchmarkProgress(
                        CurveBenchmarkPhase.Stability60s,
                        2,
                        TotalProgressSteps,
                        0.08 + (w / (double)warmupSec) * 0.02,
                        $"Warming up 100% ({w}/{warmupSec}s) @ {wTick.PowerWatts:F1} W",
                        LatestPowerW: wTick.PowerWatts,
                        LatestTempC: wTick.TempC,
                        TargetLoadPercent: 100,
                        PhaseCurrent: w,
                        PhaseTotal: warmupSec,
                        IsWarmup: true));
                }
            }
            else
            {
                await Task.Delay(200, phaseCts.Token).ConfigureAwait(false);
            }

            long prevTotal = SumInterlocked(liveCounters);
            long prevStamp = Stopwatch.GetTimestamp();

            for (int sec = 1; sec <= durationSec; sec++)
            {
                bool inTail = sec > durationSec - tailWindowSec;
                if (inTail && !tailStarted)
                {
                    tailStarted = true;
                    tailStartCands = prevTotal;
                    tailStartStamp = prevStamp;
                }

                AggregatedTick tick;
                if (inTail)
                {
                    var secondSubTicks = new List<AggregatedTick>(10);
                    for (int sub = 0; sub < 10; sub++)
                    {
                        await Task.Delay(100, phaseCts.Token).ConfigureAwait(false);
                        AggregatedTick subTick = SampleOnce(targetDevices, nvmlIndices);
                        tail10HzTicks.Add(subTick);
                        secondSubTicks.Add(subTick);
                    }

                    tick = SummarizeSecondTicks(secondSubTicks);
                }
                else
                {
                    await Task.Delay(1000, phaseCts.Token).ConfigureAwait(false);
                    tick = SampleOnce(targetDevices, nvmlIndices);
                }

                long nowStamp = Stopwatch.GetTimestamp();
                long curTotal = SumInterlocked(liveCounters);
                double dt = Math.Max(0.001, Stopwatch.GetElapsedTime(prevStamp, nowStamp).TotalSeconds);
                double ghps = Math.Max(0.0, (curTotal - prevTotal) / dt / 1e9);
                prevTotal = curTotal;
                prevStamp = nowStamp;

                secGhps.Add(ghps);
                if (tick.PowerWatts > 0.0) secPower.Add(tick.PowerWatts);
                if (tick.TempC is { } tc) secTemps.Add(tc);
                if (tick.IsThermalThrottled) thermalThrottleSamples++;
                if (tick.IsPowerCapped) powerCapSamples++;

                progress?.Report(new CurveBenchmarkProgress(
                    CurveBenchmarkPhase.Stability60s,
                    2,
                    TotalProgressSteps,
                    0.10 + (sec / (double)durationSec) * 0.26,
                    $"{durationSec}s stability ({sec}/{durationSec}s): {ghps:F3} GH/s @ {tick.PowerWatts:F1} W",
                    ghps,
                    tick.PowerWatts,
                    tick.TempC,
                    TargetLoadPercent: 100,
                    PhaseCurrent: sec,
                    PhaseTotal: durationSec,
                    IsWarmup: false));
            }

            tailEndCands = prevTotal;
            tailEndStamp = prevStamp;
        }
        finally
        {
            try { phaseCts.Cancel(); } catch { }
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        double meanGhps = secGhps.Count > 0 ? secGhps.Average() : 0.0;
        double medianGhps = Median(secGhps);
        double minGhps = secGhps.Count > 0 ? secGhps.Min() : 0.0;
        double maxGhps = secGhps.Count > 0 ? secGhps.Max() : 0.0;
        double stdDev = StdDev(secGhps, meanGhps);
        double cvPercent = meanGhps > 0.0 ? (stdDev / meanGhps) * 100.0 : 0.0;
        double meanPowerW = secPower.Count > 0 ? secPower.Average() : 0.0;
        double meanMhpw = meanPowerW > 0.0 ? (meanGhps * 1000.0) / meanPowerW : 0.0;

        int? tempStart = secTemps.Count > 0 ? (int)Math.Round(secTemps[0], MidpointRounding.AwayFromZero) : null;
        int? tempEnd = secTemps.Count > 0 ? (int)Math.Round(secTemps[^1], MidpointRounding.AwayFromZero) : null;
        int? tempMax = secTemps.Count > 0 ? (int)Math.Round(secTemps.Max(), MidpointRounding.AwayFromZero) : null;

        double tailElapsedSec = tailStarted
            ? Math.Max(0.001, Stopwatch.GetElapsedTime(tailStartStamp, tailEndStamp).TotalSeconds)
            : 1.0;
        double settledFullHps = tailStarted
            ? Math.Max(0.0, (tailEndCands - tailStartCands) / tailElapsedSec)
            : meanGhps * 1e9;
        CurveDataPoint settledFullPoint = BuildCurvePoint(100, settledFullHps / 1e9, tail10HzTicks);

        var summary = new CurveStabilitySummary(
            DurationSeconds: durationSec,
            MeanGhps: Math.Round(meanGhps, 3),
            MedianGhps: Math.Round(medianGhps, 3),
            MinGhps: Math.Round(minGhps, 3),
            MaxGhps: Math.Round(maxGhps, 3),
            CvPercent: Math.Round(cvPercent, 2),
            MeanPowerW: Math.Round(meanPowerW, 2),
            MeanMhpw: Math.Round(meanMhpw, 2),
            TempStartC: tempStart,
            TempEndC: tempEnd,
            TempMaxC: tempMax,
            ThermalThrottleSamples: thermalThrottleSamples,
            PowerCapSamples: powerCapSamples);

        return (summary, settledFullPoint, settledFullHps);
    }

    private static AggregatedTick SummarizeSecondTicks(IReadOnlyList<AggregatedTick> ticks)
    {
        if (ticks.Count == 0)
        {
            return default;
        }

        List<double> watts = ticks.Where(t => t.PowerWatts > 0.0).Select(t => t.PowerWatts).ToList();
        List<double> utils = ticks.Select(t => t.GpuUtilPct).ToList();
        List<double> grClocks = ticks.Where(t => t.GrClockMhz.HasValue).Select(t => t.GrClockMhz!.Value).ToList();
        List<double> memClocks = ticks.Where(t => t.MemClockMhz.HasValue).Select(t => t.MemClockMhz!.Value).ToList();
        List<double> temps = ticks.Where(t => t.TempC.HasValue).Select(t => t.TempC!.Value).ToList();

        uint? pstate = ticks
            .Where(t => t.PState.HasValue)
            .GroupBy(t => t.PState!.Value)
            .OrderByDescending(g => g.Count())
            .Select(g => (uint?)g.Key)
            .FirstOrDefault();

        ulong throttleMask = ticks
            .GroupBy(t => t.ThrottleMask)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault();

        return new AggregatedTick(
            PowerWatts: Median(watts),
            GpuUtilPct: Median(utils),
            GrClockMhz: grClocks.Count > 0 ? Median(grClocks) : null,
            MemClockMhz: memClocks.Count > 0 ? Median(memClocks) : null,
            TempC: temps.Count > 0 ? temps.Max() : null,
            PState: pstate,
            ThrottleMask: throttleMask,
            IsThermalThrottled: ticks.Any(t => t.IsThermalThrottled),
            IsPowerCapped: ticks.Count(t => t.IsPowerCapped) * 2 >= ticks.Count);
    }

    private CurveSubmissionDocument BuildSanitizedDocument(
        IReadOnlyList<IGpuSearchDevice> openDevices,
        int[] nvmlIndices,
        CurveBenchmarkOptions options,
        IReadOnlyList<CurveDataPoint> curvePoints,
        CurveStabilitySummary stability,
        EfficiencyProfile profile)
    {
        GpuDeviceInfo primary = openDevices[0].Info;
        string normalizedModel = CurveSubmissionDocument.NormalizeGpuModelName(primary.Name);
        string slug = CurveSubmissionDocument.BuildGpuSlug(normalizedModel);
        string vendor = CurveSubmissionDocument.InferVendorName(primary.VendorId, normalizedModel);

        long totalVramMiB = 0;
        foreach (IGpuSearchDevice d in openDevices)
        {
            totalVramMiB += (long)(d.Info.DedicatedVideoMemoryBytes / (1024UL * 1024UL));
        }

        double totalEnforcedW = 0.0;
        double totalDefaultW = 0.0;
        for (int i = 0; i < nvmlIndices.Length; i++)
        {
            if (nvmlIndices[i] >= 0 && _nvml.Sample(nvmlIndices[i]) is { } snap)
            {
                totalEnforcedW += snap.PowerLimitWatts;
                totalDefaultW += snap.DefaultLimitWatts;
            }
            else
            {
                GpuSensorSample s = _sensor.Sample(openDevices[i].Info);
                if (s.PowerLimitWatts > 0.0)
                {
                    totalEnforcedW += s.PowerLimitWatts;
                }
            }
        }

        string powerCapBucket = CurveSubmissionDocument.DerivePowerCapBucket(totalEnforcedW, totalDefaultW);
        var gpuMeta = new CurveGpuMetadata(
            Model: normalizedModel,
            Slug: slug,
            Vendor: vendor,
            Count: openDevices.Count,
            Backend: primary.BackendName,
            KernelVersion: openDevices[0].KernelVersion,
            DriverVersion: primary.DriverVersion,
            VramMiB: totalVramMiB,
            PowerLimitEnforcedW: Math.Round(totalEnforcedW, 1),
            PowerLimitDefaultW: Math.Round(totalDefaultW, 1),
            PowerCapBucket: powerCapBucket);

        CurveDataPoint fullPoint = curvePoints.FirstOrDefault(p => p.TargetPct == 100) ?? curvePoints[^1];
        var tiers = new CurveRecommendedTiers(
            IsHighIdlePowerFloor: profile.IsHighIdlePowerFloor,
            Eco: ToTierPoint(profile.Eco),
            Balanced: ToTierPoint(profile.Balanced),
            Efficiency: ToTierPoint(profile.Efficiency),
            Max: new CurveTierSummaryPoint(
                1.0,
                Math.Round(fullPoint.ActualGhps, 3),
                Math.Round(fullPoint.PowerMedianW, 2),
                Math.Round(fullPoint.Mhpw, 2),
                "full-speed"));

        // Round UTC timestamp to minute granularity for extra privacy sanitization
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        string sanitizedTime = new DateTimeOffset(nowUtc.Year, nowUtc.Month, nowUtc.Day, nowUtc.Hour, nowUtc.Minute, 0, TimeSpan.Zero)
            .ToString("yyyy-MM-ddTHH:mm:00Z", CultureInfo.InvariantCulture);

        var draft = new CurveSubmissionDocument(
            SchemaVersion: CurveSubmissionDocument.CurrentSchemaVersion,
            AppVersion: Core.AppVersion.Current,
            MeasuredAtUtc: sanitizedTime,
            Environment: CurveSubmissionDocument.CaptureSanitizedEnvironment(),
            Gpu: gpuMeta,
            Workload: new CurveWorkloadInfo(
                PatternMask: options.Pattern.CanonicalMask,
                Sliding: options.Pattern.MatchAnywhereInKeyId,
                SettleSeconds: options.SettleSeconds,
                MeasureSeconds: options.MeasureSeconds,
                StabilitySeconds: options.StabilitySeconds),
            ContentionAudit: new CurveContentionAudit(
                PreflightClean: true,
                MidrunClean: true,
                UiIsolated: options.UiIsolated),
            Curve: curvePoints,
            Stability60s: stability,
            RecommendedTiers: tiers,
            ContentSha256: string.Empty);

        return draft with { ContentSha256 = CurveSubmissionDocument.ComputeContentSha256(draft) };
    }

    private static CurveTierSummaryPoint ToTierPoint(TierOperatingPoint pt)
    {
        double ghps = pt.MeasuredHps / 1e9;
        double mhpw = pt.EstimatedWatts > 0.0 ? (ghps * 1000.0) / pt.EstimatedWatts : 0.0;
        return new CurveTierSummaryPoint(
            Math.Round(pt.RateFraction, 3),
            Math.Round(ghps, 3),
            Math.Round(pt.EstimatedWatts, 2),
            Math.Round(mhpw, 2),
            pt.SelectionMode);
    }

    private async Task<List<AggregatedTick>> CollectTelemetryWindowAsync(
        IReadOnlyList<GpuDeviceInfo> devices,
        int[] nvmlIndices,
        TimeSpan duration,
        CancellationToken ct)
    {
        var list = new List<AggregatedTick>(64);
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < duration)
        {
            ct.ThrowIfCancellationRequested();
            list.Add(SampleOnce(devices, nvmlIndices));
            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        return list;
    }

    private AggregatedTick SampleOnce(IReadOnlyList<GpuDeviceInfo> devices, int[] nvmlIndices)
    {
        double totalWatts = 0.0;
        double utilSum = 0.0;
        int utilCount = 0;
        double grClockSum = 0.0;
        int grClockCount = 0;
        double memClockSum = 0.0;
        int memClockCount = 0;
        double maxTemp = 0.0;
        bool hasTemp = false;
        uint minPState = 99;
        ulong unionThrottle = 0;
        bool thermalThrottled = false;
        bool powerCapped = false;

        for (int i = 0; i < devices.Count; i++)
        {
            NvmlRichSnapshot? nv = nvmlIndices[i] >= 0 ? _nvml.Sample(nvmlIndices[i]) : null;
            GpuSensorSample s = _sensor.Sample(devices[i]);

            if (nv is { } snap)
            {
                if (snap.PowerWatts > 0.0) totalWatts += snap.PowerWatts;
                else if (s.HasPowerWatts) totalWatts += s.PowerWatts;

                utilSum += snap.GpuUtilPct;
                utilCount++;
                if (snap.GrClockMhz > 0) { grClockSum += snap.GrClockMhz; grClockCount++; }
                if (snap.MemClockMhz > 0) { memClockSum += snap.MemClockMhz; memClockCount++; }
                if (snap.TempC > 0) { hasTemp = true; maxTemp = Math.Max(maxTemp, snap.TempC); }
                if (snap.PState < minPState) minPState = snap.PState;
                unionThrottle |= snap.ThrottleMask;
                if ((snap.ThrottleMask & (0x20UL | 0x40UL)) != 0) thermalThrottled = true;
                if ((snap.ThrottleMask & 0x4UL) != 0) powerCapped = true;
            }
            else
            {
                if (s.HasPowerWatts) totalWatts += s.PowerWatts;
                if (s.HasGpuUtil) { utilSum += s.TotalGpuUtil; utilCount++; }
                if (s.HasTemperature) { hasTemp = true; maxTemp = Math.Max(maxTemp, s.TemperatureCelsius); }
                if (s.IsThermalThrottled) thermalThrottled = true;
                if (s.IsPowerCapped) powerCapped = true;
            }
        }

        return new AggregatedTick(
            PowerWatts: totalWatts,
            GpuUtilPct: utilCount > 0 ? utilSum / utilCount : 0.0,
            GrClockMhz: grClockCount > 0 ? grClockSum / grClockCount : null,
            MemClockMhz: memClockCount > 0 ? memClockSum / memClockCount : null,
            TempC: hasTemp ? maxTemp : null,
            PState: minPState <= 15 ? minPState : null,
            ThrottleMask: unionThrottle,
            IsThermalThrottled: thermalThrottled,
            IsPowerCapped: powerCapped);
    }

    private static CurveDataPoint BuildCurvePoint(int targetPct, double actualGhps, IReadOnlyList<AggregatedTick> ticks)
    {
        List<double> watts = ticks.Where(t => t.PowerWatts > 0.0).Select(t => t.PowerWatts).ToList();
        List<double> utils = ticks.Select(t => t.GpuUtilPct).ToList();
        List<double> grClocks = ticks.Where(t => t.GrClockMhz.HasValue).Select(t => t.GrClockMhz!.Value).ToList();
        List<double> memClocks = ticks.Where(t => t.MemClockMhz.HasValue).Select(t => t.MemClockMhz!.Value).ToList();
        List<double> temps = ticks.Where(t => t.TempC.HasValue).Select(t => t.TempC!.Value).ToList();

        double powerMed = Median(watts);
        double powerMin = watts.Count > 0 ? watts.Min() : 0.0;
        double powerMax = watts.Count > 0 ? watts.Max() : 0.0;
        double mhpw = powerMed > 0.0 ? (actualGhps * 1000.0) / powerMed : 0.0;
        double utilMed = Median(utils);

        int? grMed = grClocks.Count > 0 ? (int)Math.Round(Median(grClocks), MidpointRounding.AwayFromZero) : null;
        int? memMed = memClocks.Count > 0 ? (int)Math.Round(Median(memClocks), MidpointRounding.AwayFromZero) : null;
        int? tempMed = temps.Count > 0 ? (int)Math.Round(Median(temps), MidpointRounding.AwayFromZero) : null;

        string? pstate = ticks
            .Where(t => t.PState.HasValue)
            .GroupBy(t => t.PState!.Value)
            .OrderByDescending(g => g.Count())
            .Select(g => $"P{g.Key}")
            .FirstOrDefault();

        ulong modeMask = ticks
            .GroupBy(t => t.ThrottleMask)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault();
        string? throttle = grMed.HasValue || pstate is not null
            ? NvmlRichProbe.FormatThrottleFlags(modeMask)
            : null;

        return new CurveDataPoint(
            TargetPct: targetPct,
            ActualGhps: Math.Round(actualGhps, 3),
            PowerMedianW: Math.Round(powerMed, 2),
            PowerMinW: Math.Round(powerMin, 2),
            PowerMaxW: Math.Round(powerMax, 2),
            Mhpw: Math.Round(mhpw, 2),
            GpuUtilPct: Math.Round(utilMed, 1),
            GrClockMhz: grMed,
            MemClockMhz: memMed,
            TempC: tempMed,
            PState: pstate,
            ThrottleFlags: throttle);
    }

    private static void RunWorkerStep(
        WorkerState w,
        KeyIdPattern pattern,
        RateDirective directive,
        int settleSec,
        int measureSec,
        CancellationToken ct,
        out long measuredCandidates)
    {
        measuredCandidates = 0;
        long startTs = Stopwatch.GetTimestamp();
        double totalWindowSec = settleSec + measureSec;
        double readyTimeSec = startTs / (double)Stopwatch.Frequency;
        bool inMeasure = false;

        while (!ct.IsCancellationRequested)
        {
            double elapsed = Stopwatch.GetElapsedTime(startTs).TotalSeconds;
            if (!inMeasure && elapsed >= settleSec)
            {
                inMeasure = true;
                measuredCandidates = 0;
            }

            if (elapsed >= totalWindowSec)
            {
                break;
            }

            double nowSec = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
            if (directive.Mode == RateMode.Capped && nowSec < readyTimeSec)
            {
                int sleepMs = (int)Math.Clamp((readyTimeSec - nowSec) * 1000.0, 1.0, 20.0);
                Thread.Sleep(sleepMs);
                continue;
            }

            if (w.Cursor >= w.End)
            {
                w.RotateKeys(ct);
            }

            uint stamps = RateControl.ComputeBatchTimestamps(w.Sizer.NextCandidateLimit, w.Device.KeysPerBatch, directive, w.End - w.Cursor);
            long before = Stopwatch.GetTimestamp();
            SearchBatchResult res = w.Device.ScanBatch(w.PubKeys, w.Cursor, stamps, pattern, capacity: 1, resultMode: SearchResultMode.FindOne);
            double wallMs = res.DispatchWallMilliseconds ?? Stopwatch.GetElapsedTime(before).TotalMilliseconds;
            if (!res.HashRangeFullyProcessed || !res.ResultsComplete)
            {
                throw new InvalidOperationException($"GPU returned incomplete batch on {w.Device.Info.Name}.");
            }

            uint completedStamps = (uint)Math.Clamp(res.UniqueCandidatesCompleted / Math.Max(1, w.Device.KeysPerBatch), 0, stamps);
            w.Sizer.Observe(Math.Max(1u, completedStamps), wallMs);

            long cands = res.UniqueCandidatesCompleted;
            if (inMeasure)
            {
                measuredCandidates += cands;
            }

            AdvanceOrRotate(w, stamps, pattern, res, ct);

            if (directive.Mode == RateMode.Capped)
            {
                double afterSec = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                readyTimeSec = Math.Max(afterSec, readyTimeSec + (cands / (double)directive.TargetHashesPerSecond));
            }
        }
    }

    private static void RunFullSpeedContinuous(
        WorkerState w,
        KeyIdPattern pattern,
        long[] counters,
        int index,
        CancellationToken ct)
    {
        var fullDirective = new RateDirective(RateMode.FullSpeed, RateControl.FullSpeedSentinel);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (w.Cursor >= w.End)
                {
                    w.RotateKeys(ct);
                }

                uint stamps = RateControl.ComputeBatchTimestamps(w.Sizer.NextCandidateLimit, w.Device.KeysPerBatch, fullDirective, w.End - w.Cursor);
                long before = Stopwatch.GetTimestamp();
                SearchBatchResult res = w.Device.ScanBatch(w.PubKeys, w.Cursor, stamps, pattern, capacity: 1, resultMode: SearchResultMode.FindOne);
                double wallMs = res.DispatchWallMilliseconds ?? Stopwatch.GetElapsedTime(before).TotalMilliseconds;
                if (!res.HashRangeFullyProcessed || !res.ResultsComplete)
                {
                    throw new InvalidOperationException($"GPU returned incomplete batch on {w.Device.Info.Name}.");
                }

                uint completedStamps = (uint)Math.Clamp(res.UniqueCandidatesCompleted / Math.Max(1, w.Device.KeysPerBatch), 0, stamps);
                w.Sizer.Observe(Math.Max(1u, completedStamps), wallMs);
                Interlocked.Add(ref counters[index], res.UniqueCandidatesCompleted);

                AdvanceOrRotate(w, stamps, pattern, res, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal phase completion or cancellation
        }
    }

    private static void AdvanceOrRotate(WorkerState w, uint stamps, KeyIdPattern pattern, SearchBatchResult res, CancellationToken ct)
    {
        for (int lane = 0; lane < w.Keys.Length && lane < res.Hits.Length; lane++)
        {
            if (res.Hits[lane].Count == 0)
            {
                continue;
            }

            uint ts = res.Hits[lane][0];
            ulong kid = OpenPgpV4Packet.ComputeKeyIdUInt64(w.Keys[lane].PublicKey, ts);
            if (!pattern.Matches(kid))
            {
                throw new InvalidOperationException("GPU hit verification failed CPU SHA-1 oracle.");
            }

            if (ct.IsCancellationRequested)
            {
                w.Cursor = w.End;
                return;
            }

            w.RotateKeys(ct);
            return;
        }

        ulong next = (ulong)w.Cursor + stamps;
        if (next >= w.End)
        {
            if (ct.IsCancellationRequested)
            {
                w.Cursor = w.End;
            }
            else
            {
                w.RotateKeys(ct);
            }
        }
        else w.Cursor = (uint)next;
    }

    private static long SumInterlocked(long[] arr)
    {
        long sum = 0;
        for (int i = 0; i < arr.Length; i++)
        {
            sum += Interlocked.Read(ref arr[i]);
        }

        return sum;
    }

    private static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return 0.0;
        double[] copy = values.ToArray();
        Array.Sort(copy);
        int mid = copy.Length / 2;
        return copy.Length % 2 == 1 ? copy[mid] : 0.5 * (copy[mid - 1] + copy[mid]);
    }

    private static double StdDev(IReadOnlyList<double> values, double mean)
    {
        if (values.Count <= 1) return 0.0;
        double sumSq = 0.0;
        foreach (double v in values)
        {
            double d = v - mean;
            sumSq += d * d;
        }

        return Math.Sqrt(sumSq / values.Count);
    }

    public void Dispose()
    {
        if (_ownsContention) _contention.Dispose();
        if (_ownsNvml) _nvml.Dispose();
        if (_ownsSensor) _sensor.Dispose();
    }

    private readonly record struct AggregatedTick(
        double PowerWatts,
        double GpuUtilPct,
        double? GrClockMhz,
        double? MemClockMhz,
        double? TempC,
        uint? PState,
        ulong ThrottleMask,
        bool IsThermalThrottled,
        bool IsPowerCapped);

    private sealed class WorkerState : IDisposable
    {
        private readonly KeySchedulePool _keyPool;
        public IGpuSearchDevice Device { get; }
        public AdaptiveBatchSizer Sizer { get; }
        public Ed25519KeyPair[] Keys { get; private set; } = Array.Empty<Ed25519KeyPair>();
        public byte[][] PubKeys { get; private set; } = Array.Empty<byte[]>();
        public uint Cursor { get; set; }
        public uint End { get; private set; }

        public WorkerState(IGpuSearchDevice device, KeyIdPattern pattern, CancellationToken ct)
        {
            Device = device;
            Sizer = AdaptiveBatchSizer.ForPattern(device.MaxCandidatesPerBatch, device.KeysPerBatch, pattern.HitProbabilityPerCandidate);
            _keyPool = new KeySchedulePool(Math.Max(1, device.KeysPerBatch));
            RotateKeys(ct);
        }

        public void RotateKeys(CancellationToken ct)
        {
            PreparedKeyGroup next = _keyPool.TakeNext(ct);
            KeySchedulePool.ZeroKeys(Keys);
            Keys = next.Keys;
            PubKeys = next.PublicKeys;

            CreationTimestampRange.ResolveBounds(
                minInclusive: null,
                maxInclusive: null,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                out uint startInclusive,
                out uint endExclusive);
            Cursor = startInclusive;
            End = endExclusive;
        }

        public void Dispose()
        {
            KeySchedulePool.ZeroKeys(Keys);
            Keys = Array.Empty<Ed25519KeyPair>();
            _keyPool.Dispose();
        }
    }
}
