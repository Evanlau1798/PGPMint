using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using PGPMint.Core;
using PGPMint.Core.Crypto;
using PGPMint.Core.Gpu;
using PGPMint.Core.Search;
using PGPMint.Core.Storage;

namespace PGPMint.Cli;

internal readonly record struct DiagConfigSnapshot(
    string SourcePath,
    bool LoadedFromDisk,
    KeyIdPattern Pattern,
    bool EnableLadder,
    int? MaxGpuTemperatureCelsius,
    uint? MinCreationTimestamp,
    uint? MaxCreationTimestamp);

internal static class DiagCommand
{
    private const string DefaultPattern = "1145141919810114";

    internal static DiagConfigSnapshot ResolveConfig(CommandLine options, string? desktopDirectoryOverride = null)
    {
        bool useDesktop = options.Has("use-desktop-config");
        string desktopDir = desktopDirectoryOverride ?? ResolveDefaultDesktopDirectory();
        string statePath = Path.Combine(desktopDir, "state.json");

        AppPersistedState? desktopState = null;
        bool loadedDesktop = false;
        if (useDesktop && File.Exists(statePath))
        {
            desktopState = new AppStateStore(desktopDir).Load();
            loadedDesktop = true;
        }

        KeyIdPattern pattern;
        if (options.Has("pattern"))
        {
            pattern = options.ParsePattern();
        }
        else if (desktopState is not null)
        {
            string raw = !string.IsNullOrWhiteSpace(desktopState.TargetInput)
                ? desktopState.TargetInput
                : desktopState.LastPatternMask;
            if (!string.IsNullOrWhiteSpace(raw) &&
                KeyIdPattern.TryParse(raw, out KeyIdPattern? parsed, out _) &&
                parsed is not null)
            {
                pattern = parsed;
            }
            else
            {
                pattern = options.ParsePattern(DefaultPattern);
            }
        }
        else
        {
            pattern = options.ParsePattern(DefaultPattern);
        }

        bool enableLadder = options.Has("ladder") || (desktopState?.EnableProgressiveLadder ?? false);
        int? maxTemp = desktopState?.MaxGpuTemperatureCelsius;
        uint? minTs = desktopState?.MinCreationTimestamp;
        uint? maxTs = desktopState?.MaxCreationTimestamp;

        return new DiagConfigSnapshot(
            SourcePath: useDesktop ? statePath : "(cli-flags)",
            LoadedFromDisk: loadedDesktop,
            Pattern: pattern,
            EnableLadder: enableLadder,
            MaxGpuTemperatureCelsius: maxTemp,
            MinCreationTimestamp: minTs,
            MaxCreationTimestamp: maxTs);
    }

    internal static string ResolveDefaultDesktopDirectory() =>
        OperatingSystem.IsWindows()
            ? AppDataPaths.WindowsDpapiDirectory
            : AppDataPaths.PasswordVaultDirectory;

    internal static async Task<int> RunAsync(IGpuBackend backend, IReadOnlyList<GpuDeviceInfo> devices, CommandLine options)
    {
        DiagConfigSnapshot cfg = ResolveConfig(options);
        KeyIdPattern pattern = cfg.Pattern;
        int workgroupSize = options.Number("workgroup", 128);
        string requestedBackend = options.Get("backend") ?? "auto";
        bool noCooldown = options.Has("no-cooldown");
        int cooldownSec = options.Number("cooldown-seconds", 30);
        int cooldownTempC = options.Number("cooldown-temp", 55);
        int calibrationSec = options.Number("calibration-seconds", 30);
        int runSec = options.Number("run-seconds", 60);
        int abSec = options.Number("ab-seconds", 7);
        bool skipAb = options.Has("skip-ab");

        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string outDir = Path.GetFullPath(options.Get("out-dir") ?? Path.Combine(Environment.CurrentDirectory, $"pgpmint-diag-{stamp}"));
        string tempRoot = Path.Combine(Path.GetTempPath(), $"PGPMint-diag-{stamp}-{Guid.NewGuid().ToString("N")[..6]}");
        string dataDir = Path.Combine(tempRoot, "data");
        string abCacheDir = Path.Combine(tempRoot, "ab-cache");

        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(abCacheDir);

        using var cancelled = new CancellationTokenSource();
        void RequestCancel()
        {
            try { cancelled.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        ConsoleCancelEventHandler cancelHandler = (_, e) => { e.Cancel = true; RequestCancel(); };
        Console.CancelKeyPress += cancelHandler;
        PosixSignalRegistration? sigTerm = null;
        try
        {
            sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; RequestCancel(); });
        }
        catch (PlatformNotSupportedException)
        {
        }

        using var logWriter = new StreamWriter(Path.Combine(outDir, "console.log"), false, new UTF8Encoding(false)) { AutoFlush = true };
        var summary = new StringBuilder();

        void Log(string msg)
        {
            Console.WriteLine(msg);
            logWriter.WriteLine(msg);
        }

        void Sum(string msg)
        {
            Log(msg);
            summary.AppendLine(msg);
        }

        try
        {
            CancellationToken ct = cancelled.Token;
            Sum($"=== PGPMint GPU Startup Peak & Throughput Diagnostic ({stamp}) ===");
            Sum($"PGPMint: {AppVersion.Display} | OS: {Environment.OSVersion} | RID: {RuntimeInformation.RuntimeIdentifier} | .NET: {Environment.Version}");
            Sum($"Config: source={cfg.SourcePath} (loaded={cfg.LoadedFromDisk}) | pattern={pattern.CanonicalMask} (rules={pattern.Rules.Count}) | ladder={cfg.EnableLadder} | maxTemp={cfg.MaxGpuTemperatureCelsius?.ToString(CultureInfo.InvariantCulture) ?? "none"}");
            Sum($"Parameters: backend={requestedBackend} | workgroup={workgroupSize} | cooldown={(noCooldown ? "off" : $"{cooldownSec}s/<={cooldownTempC}C")} | cal={calibrationSec}s | run={runSec}s | ab={(skipAb ? "skip" : $"{abSec}s/block")}");
            Sum($"Output directory: {outDir}");

            ReportWatchedProcesses(Sum);

            (backend as IWorkloadGpuBackend)?.SetWorkload(pattern);
            GpuDeviceInfo primaryGpu = devices.FirstOrDefault(d => d.IsDiscrete) ?? devices[0];

            // Pre-open selected GPU once BEFORE cooldown so backend probe & driver shader cache are populated
            Log("\n--- Pre-Init: Backend Selection & Shader Cache Warmup ---");
            using (IGpuSearchDevice preDevice = backend.CreateDevice(primaryGpu))
            {
                primaryGpu = preDevice.Info;
                Sum($"Selected GPU: {primaryGpu.Name} | Key={primaryGpu.DeviceKey} | Backend={primaryGpu.BackendName} | Driver={primaryGpu.DriverVersion} | Kernel={preDevice.KernelVersion} | MaxCand={preDevice.MaxCandidatesPerBatch:N0}");
            }

            IReadOnlyList<GpuDeviceInfo> singleSelection = [primaryGpu];
            var selectedBackend = new SelectedBackend(backend, singleSelection);

            using var nvml = new NvmlDiagProbe();
            int nvmlIdx = nvml.ResolveIndex(primaryGpu);
            NvmlDiagSnapshot? initSnap = nvml.Sample(nvmlIdx);
            if (initSnap is { } ig)
            {
                Sum($"NVML GPU {ig.Index}: {ig.Name} ({ig.BusId}) | Enforced={ig.PowerLimitWatts:F1}W (Default={ig.DefaultLimitWatts:F1}W, Range={ig.MinLimitWatts:F1}-{ig.MaxLimitWatts:F1}W)");
                Sum($"Initial NVML: {ig.PowerWatts:F2}W | Temp={ig.TempC}C | Fan={ig.FanPct}% | Clk={ig.GrClockMhz}/{ig.MemClockMhz}MHz | P{ig.PState} | Util={ig.GpuUtilPct:F0}% | Thr={NvmlDiagProbe.FormatThrottleFlags(ig.ThrottleMask)}");
            }
            else
            {
                Sum("NVML: unavailable on this GPU/platform (hardware clock/throttle columns will be 0).");
            }

            // =========================================================================
            // PHASE 0: Cooldown & Idle Baseline + Sensor Latency Micro-Benchmark
            // =========================================================================
            Log($"\n=== PHASE 0: Cooldown & Idle Baseline (target <= {cooldownTempC}C, max {cooldownSec}s) ===");
            using IGpuTelemetrySensor probeSensor = MultiGpuCoordinator.CreateDefaultTelemetrySensor();
            _ = probeSensor.Sample(primaryGpu);
            await Task.Delay(150, ct);

            var idleSw = Stopwatch.StartNew();
            if (!noCooldown)
            {
                while (!ct.IsCancellationRequested)
                {
                    NvmlDiagSnapshot? s = nvml.Sample(nvmlIdx);
                    GpuSensorSample sens = probeSensor.Sample(primaryGpu);
                    double sec = idleSw.Elapsed.TotalSeconds;
                    if (s is { } g)
                    {
                        Log($"  [IDLE t={sec,4:F1}s] Temp={g.TempC}C | Power={g.PowerWatts,5:F1}W | Clk={g.GrClockMhz,4}/{g.MemClockMhz,4}MHz | P{g.PState} | NvmlUtil={g.GpuUtilPct,2:F0}% | SensorTot={sens.TotalGpuUtil,4:F1}% | SensorOther={sens.OtherProcessGpuUtil,4:F1}%");
                        if (sec >= 3.0 && g.TempC <= (uint)cooldownTempC && g.PowerWatts <= 65.0)
                        {
                            break;
                        }
                    }
                    else if (sens.HasTemperature)
                    {
                        Log($"  [IDLE t={sec,4:F1}s] Temp={sens.TemperatureCelsius:F0}C | Power={sens.PowerWatts,5:F1}W | SensorOther={sens.OtherProcessGpuUtil,4:F1}%");
                        if (sec >= 3.0 && sens.TemperatureCelsius <= cooldownTempC)
                        {
                            break;
                        }
                    }
                    else if (sec >= 3.0)
                    {
                        break;
                    }

                    if (sec >= cooldownSec)
                    {
                        break;
                    }

                    await Task.Delay(1000, ct);
                }
            }

            NvmlDiagSnapshot? coldStartSnap = nvml.Sample(nvmlIdx);
            var sensorIdleLatMs = new List<double>(20);
            var idleOtherUtil = new List<double>(20);
            for (int i = 0; i < 20; i++)
            {
                ct.ThrowIfCancellationRequested();
                long t0 = Stopwatch.GetTimestamp();
                GpuSensorSample ss = probeSensor.Sample(primaryGpu);
                sensorIdleLatMs.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                if (ss.HasGpuUtil) idleOtherUtil.Add(ss.OtherProcessGpuUtil);
                await Task.Delay(100, ct);
            }
            sensorIdleLatMs.Sort();
            double idleOtherMed = idleOtherUtil.Count > 0 ? ComputeMedian(idleOtherUtil) : 0.0;
            Sum($"\n[Phase 0 Baseline] StartTemp={coldStartSnap?.TempC ?? 0}C | IdlePower={coldStartSnap?.PowerWatts ?? 0:F2}W | IdleClk={coldStartSnap?.GrClockMhz ?? 0}/{coldStartSnap?.MemClockMhz ?? 0}MHz | P{coldStartSnap?.PState ?? 99} | OtherGpuUtil={idleOtherMed:F1}%");
            Sum($"[Phase 0 Sensor.Sample() Latency (Idle, 20 calls)] min={sensorIdleLatMs[0]:F3}ms | median={ComputeMedian(sensorIdleLatMs):F3}ms | p95={ComputePercentile(sensorIdleLatMs, 0.95):F3}ms | max={sensorIdleLatMs[^1]:F3}ms");

            // Disposable vault/state store (same pattern as BenchmarkCommand; never touches user vault)
            char[] ephemeralPass = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToCharArray();
            PasswordSeedProtector protector;
            try { protector = PasswordSeedProtector.Open(dataDir, ephemeralPass); }
            finally { Array.Clear(ephemeralPass); }

            using (protector)
            {
                var stateStore = new AppStateStore(dataDir);
                var vaultStore = new VaultStore(dataDir, protector);

                // =========================================================================
                // PHASE 1: Cold-Start Reproduction (Calibration -> Max Search)
                // =========================================================================
                Log($"\n=== PHASE 1: Cold-Start Reproduction ({calibrationSec}s Calibration -> {runSec}s PowerTier.Max) ===");
                long phase1OriginTs = Stopwatch.GetTimestamp();
                MultiGpuCoordinator? activeCoord = null;
                string ReadPhase1State() => activeCoord?.CurrentState.ToString() ?? "Starting";

                object latestNvmlLock = new();
                NvmlDiagSnapshot? latestNvml = coldStartSnap;
                NvmlDiagSnapshot? ReadLatestNvml() { lock (latestNvmlLock) return latestNvml; }

                var batchRecords = new ConcurrentQueue<BatchRecord>();
                var sensorRecords = new ConcurrentQueue<SensorCallRecord>();
                var timelineRecords = new ConcurrentQueue<TimelineRecord>();

                var instBackend = new InstrumentingBackend(
                    selectedBackend,
                    () => Stopwatch.GetElapsedTime(phase1OriginTs).TotalSeconds,
                    ReadPhase1State,
                    ReadLatestNvml,
                    rec => batchRecords.Enqueue(rec));

                using IGpuTelemetrySensor realSensor1 = MultiGpuCoordinator.CreateDefaultTelemetrySensor();
                var timingSensor1 = new TimingTelemetrySensor(
                    realSensor1,
                    () => Stopwatch.GetElapsedTime(phase1OriginTs).TotalSeconds,
                    ReadPhase1State,
                    rec => sensorRecords.Enqueue(rec));

                double phase1RunStartSec;
                using (var coordinator = new MultiGpuCoordinator(
                    instBackend,
                    stateStore,
                    vaultStore,
                    new CoordinatorOptions
                    {
                        FullCalibrationDuration = TimeSpan.FromSeconds(calibrationSec),
                        CalibrationWindow = TimeSpan.FromSeconds(1),
                        TelemetryInterval = TimeSpan.FromMilliseconds(250),
                        SensorPollInterval = TimeSpan.FromMilliseconds(250)
                    },
                    timingSensor1))
                {
                    activeCoord = coordinator;
                    coordinator.Initialize();
                    coordinator.SetAutoPauseOnHit(false);
                    coordinator.SetEnableProgressiveLadder(cfg.EnableLadder);
                    coordinator.SetMaxGpuTemperatureCelsius(cfg.MaxGpuTemperatureCelsius);
                    coordinator.SetCreationTimestampRange(cfg.MinCreationTimestamp, cfg.MaxCreationTimestamp);
                    coordinator.SetPowerTier(PowerTier.Max);

                    using var bgCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    Task bgSampler = Task.Run(async () =>
                    {
                        while (!bgCts.IsCancellationRequested)
                        {
                            double tSec = Stopwatch.GetElapsedTime(phase1OriginTs).TotalSeconds;
                            CoordinatorTelemetry tel = coordinator.LatestTelemetry;
                            string st = coordinator.CurrentState.ToString();
                            NvmlDiagSnapshot? g = nvml.Sample(nvmlIdx);
                            lock (latestNvmlLock) latestNvml = g;
                            GpuSensorSample lastS = timingSensor1.LatestSample;
                            timelineRecords.Enqueue(new TimelineRecord(
                                tSec, "Phase1", st, tel.TotalActualHps / 1e9,
                                g?.PowerWatts ?? lastS.PowerWatts,
                                g?.GrClockMhz ?? 0, g?.SmClockMhz ?? 0, g?.MemClockMhz ?? 0,
                                g?.TempC ?? (uint)Math.Max(0, Math.Round(lastS.TemperatureCelsius)),
                                g?.FanPct ?? 0, g?.PState ?? 99, g?.ThrottleMask ?? 0,
                                g?.GpuUtilPct ?? 0, g?.MemUtilPct ?? 0,
                                lastS.TotalGpuUtil, lastS.SelfGpuUtil, lastS.OtherProcessGpuUtil));
                            try { await Task.Delay(100, bgCts.Token); } catch (OperationCanceledException) { break; }
                        }
                    }, CancellationToken.None);

                    try
                    {
                        phase1OriginTs = Stopwatch.GetTimestamp();
                        await coordinator.StartSearchAsync(pattern);

                        DateTime calDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(calibrationSec + 30);
                        DateTime lastConsolePrint = DateTime.MinValue;
                        while (DateTime.UtcNow < calDeadline && coordinator.CurrentState != CoordinatorState.Running && !ct.IsCancellationRequested)
                        {
                            await Task.Delay(100, ct);
                            if (coordinator.CurrentState == CoordinatorState.Faulted)
                            {
                                throw new InvalidOperationException(coordinator.LatestTelemetry.ErrorMessage ?? "Coordinator faulted during calibration.");
                            }

                            if ((DateTime.UtcNow - lastConsolePrint).TotalSeconds >= 1.0)
                            {
                                CoordinatorTelemetry tel = coordinator.LatestTelemetry;
                                NvmlDiagSnapshot? g = ReadLatestNvml();
                                double tSec = Stopwatch.GetElapsedTime(phase1OriginTs).TotalSeconds;
                                Log($"  [P1 {tSec,5:F1}s {tel.State,-11}] ui={tel.TotalActualHps / 1e9,6:F3} GH/s | clk={g?.GrClockMhz ?? 0,4}/{g?.MemClockMhz ?? 0,4}MHz | {g?.PowerWatts ?? tel.TotalPowerWatts,5:F1}W | {g?.TempC ?? (uint)Math.Round(tel.MaxTemperatureCelsius),2}C | P{g?.PState ?? 99} | {NvmlDiagProbe.FormatThrottleFlags(g?.ThrottleMask ?? 0)}");
                                lastConsolePrint = DateTime.UtcNow;
                            }
                        }

                        ct.ThrowIfCancellationRequested();
                        if (coordinator.CurrentState != CoordinatorState.Running)
                        {
                            throw new InvalidOperationException(coordinator.LatestTelemetry.ErrorMessage ?? $"Calibration did not enter Running state (state={coordinator.CurrentState}).");
                        }

                        phase1RunStartSec = Stopwatch.GetElapsedTime(phase1OriginTs).TotalSeconds;
                        Log($"  >>> Calibration finished at t={phase1RunStartSec:F2}s; entering {runSec}s PowerTier.Max search <<<");

                        long runEndTs = Stopwatch.GetTimestamp() + (long)(runSec * Stopwatch.Frequency);
                        while (Stopwatch.GetTimestamp() < runEndTs && !ct.IsCancellationRequested)
                        {
                            await Task.Delay(100, ct);
                            if (coordinator.CurrentState != CoordinatorState.Running)
                            {
                                throw new InvalidOperationException(coordinator.LatestTelemetry.ErrorMessage ?? $"Search stopped unexpectedly (state={coordinator.CurrentState}).");
                            }

                            if ((DateTime.UtcNow - lastConsolePrint).TotalSeconds >= 2.0)
                            {
                                CoordinatorTelemetry tel = coordinator.LatestTelemetry;
                                NvmlDiagSnapshot? g = ReadLatestNvml();
                                double tSec = Stopwatch.GetElapsedTime(phase1OriginTs).TotalSeconds;
                                double runElapsed = tSec - phase1RunStartSec;
                                Log($"  [P1 {tSec,5:F1}s Run+{runElapsed,4:F1}s] ui={tel.TotalActualHps / 1e9,6:F3} GH/s | clk={g?.GrClockMhz ?? 0,4}/{g?.MemClockMhz ?? 0,4}MHz | {g?.PowerWatts ?? tel.TotalPowerWatts,5:F1}W | {g?.TempC ?? (uint)Math.Round(tel.MaxTemperatureCelsius),2}C | P{g?.PState ?? 99} | {NvmlDiagProbe.FormatThrottleFlags(g?.ThrottleMask ?? 0)}");
                                lastConsolePrint = DateTime.UtcNow;
                            }
                        }
                    }
                    finally
                    {
                        bgCts.Cancel();
                        try { await bgSampler; } catch { }
                        await coordinator.StopAsync();
                        activeCoord = null;
                    }
                }

                BatchRecord[] batches = batchRecords.ToArray();
                SensorCallRecord[] sensors = sensorRecords.ToArray();
                TimelineRecord[] timeline = timelineRecords.ToArray();

                await WritePhase1CsvsAsync(outDir, batches, sensors, timeline);
                AnalyzePhase1(batches, sensors, timeline, calibrationSec, phase1RunStartSec, stateStore.Load(), Sum);

                if (!skipAb && !ct.IsCancellationRequested)
                {
                    // =========================================================================
                    // PHASE 2: Controlled ABBA - Sync 250ms Sensor vs Zero-Stall Background Sensor
                    // =========================================================================
                    await RunPhase2SensorAbAsync(selectedBackend, primaryGpu, stateStore, vaultStore, cfg, abSec, nvml, nvmlIdx, outDir, Log, Sum, ct);

                    // =========================================================================
                    // PHASE 3: Raw Device Batch-Duration Sweep (8ms / 15ms / 30ms / MAX)
                    // =========================================================================
                    await RunPhase3BatchSweepAsync(backend, primaryGpu, pattern, abSec, nvml, nvmlIdx, outDir, Log, Sum, ct);

                    // =========================================================================
                    // PHASE 4: Sustained Clean ABBA - NVIDIA IMAD ON vs IMAD OFF
                    // =========================================================================
                    await RunPhase4ImadAbAsync(primaryGpu, requestedBackend, workgroupSize, pattern, abSec, abCacheDir, nvml, nvmlIdx, outDir, Log, Sum, ct);
                }
            }

            Sum("\n=== DIAGNOSTIC COMPLETED SUCCESSFULLY ===");
            Sum($"Results saved to: {outDir}");
            await File.WriteAllTextAsync(Path.Combine(outDir, "summary.txt"), summary.ToString(), new UTF8Encoding(false));
            return 0;
        }
        catch (OperationCanceledException)
        {
            Sum("\nDiagnostic cancelled by user.");
            try { await File.WriteAllTextAsync(Path.Combine(outDir, "summary.txt"), summary.ToString(), new UTF8Encoding(false)); } catch { }
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            sigTerm?.Dispose();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task RunPhase2SensorAbAsync(
        SelectedBackend selectedBackend,
        GpuDeviceInfo primaryGpu,
        AppStateStore stateStore,
        VaultStore vaultStore,
        DiagConfigSnapshot cfg,
        int measureSec,
        NvmlDiagProbe nvml,
        int nvmlIdx,
        string outDir,
        Action<string> log,
        Action<string> sum,
        CancellationToken ct)
    {
        log($"\n=== PHASE 2: Controlled ABBA - Sync 250ms Sensor vs Background Decoupled Sensor ({measureSec}s/block) ===");
        var p2Csv = new StringBuilder();
        p2Csv.AppendLine("block,mode,elapsed_s,candidates,wall_ghps,pure_dispatch_ghps,gap_pct,sensor_calls_per_s,sensor_ms_per_s,gr_clock_mhz,power_w,temp_c,mhpw,throttle_flags");

        string[] p2Order = ["Sync250ms", "BgDecoupled", "BgDecoupled", "Sync250ms"];
        var syncRates = new List<double>();
        var bgRates = new List<double>();
        var syncPure = new List<double>();
        var bgPure = new List<double>();
        var syncGap = new List<double>();
        var bgGap = new List<double>();

        for (int blk = 0; blk < p2Order.Length; blk++)
        {
            ct.ThrowIfCancellationRequested();
            string mode = p2Order[blk];
            bool useBg = mode == "BgDecoupled";
            var blkBatches = new ConcurrentQueue<BatchRecord>();
            var blkSensors = new ConcurrentQueue<SensorCallRecord>();
            long blkStartTs = Stopwatch.GetTimestamp();

            var blkInstBackend = new InstrumentingBackend(
                selectedBackend,
                () => Stopwatch.GetElapsedTime(blkStartTs).TotalSeconds,
                () => mode,
                () => null,
                r => blkBatches.Enqueue(r));

            using IGpuTelemetrySensor underlyingSensor = MultiGpuCoordinator.CreateDefaultTelemetrySensor();
            BackgroundCachedTelemetrySensor? bgSensorObj = null;
            IGpuTelemetrySensor chosenSensor;
            if (useBg)
            {
                bgSensorObj = new BackgroundCachedTelemetrySensor(underlyingSensor, primaryGpu, TimeSpan.FromMilliseconds(250));
                chosenSensor = new TimingTelemetrySensor(bgSensorObj, () => Stopwatch.GetElapsedTime(blkStartTs).TotalSeconds, () => mode, r => blkSensors.Enqueue(r));
            }
            else
            {
                chosenSensor = new TimingTelemetrySensor(underlyingSensor, () => Stopwatch.GetElapsedTime(blkStartTs).TotalSeconds, () => mode, r => blkSensors.Enqueue(r));
            }

            try
            {
                using var coord = new MultiGpuCoordinator(
                    blkInstBackend,
                    stateStore,
                    vaultStore,
                    new CoordinatorOptions
                    {
                        FullCalibrationDuration = TimeSpan.FromSeconds(30),
                        CalibrationWindow = TimeSpan.FromSeconds(1),
                        TelemetryInterval = TimeSpan.FromMilliseconds(250),
                        SensorPollInterval = TimeSpan.FromMilliseconds(250)
                    },
                    chosenSensor);

                coord.Initialize();
                coord.SetAutoPauseOnHit(false);
                coord.SetEnableProgressiveLadder(cfg.EnableLadder);
                coord.SetMaxGpuTemperatureCelsius(cfg.MaxGpuTemperatureCelsius);
                coord.SetCreationTimestampRange(cfg.MinCreationTimestamp, cfg.MaxCreationTimestamp);
                coord.SetPowerTier(PowerTier.Max);

                await coord.StartSearchAsync(cfg.Pattern);
                try
                {
                    await Task.Delay(2000, ct);
                    double winStartSec = Stopwatch.GetElapsedTime(blkStartTs).TotalSeconds;
                    var nvmlSamples = new List<NvmlDiagSnapshot>(measureSec * 12);
                    long mStart = Stopwatch.GetTimestamp();
                    while (Stopwatch.GetElapsedTime(mStart).TotalSeconds < measureSec && !ct.IsCancellationRequested)
                    {
                        if (nvml.Sample(nvmlIdx) is { } g) nvmlSamples.Add(g);
                        await Task.Delay(100, ct);
                    }
                    double winEndSec = Stopwatch.GetElapsedTime(blkStartTs).TotalSeconds;

                    BatchRecord[] winBatches = blkBatches.Where(b => b.TSec >= winStartSec && b.TSec <= winEndSec).ToArray();
                    SensorCallRecord[] winSensors = blkSensors.Where(s => s.TSec >= winStartSec && s.TSec <= winEndSec).ToArray();
                    double spanSec = winBatches.Length >= 2
                        ? (winBatches[^1].EndSec - winBatches[0].StartSec)
                        : Math.Max(0.001, winEndSec - winStartSec);
                    long winCands = winBatches.Sum(b => b.Candidates);
                    double dispMs = winBatches.Sum(b => b.DispatchWallMs);
                    double gapMs = winBatches.Skip(1).Sum(b => Math.Max(0.0, b.GapBeforeMs));
                    double wallGhps = spanSec > 0 ? winCands / spanSec / 1e9 : 0;
                    double pureGhps = dispMs > 0 ? winCands / (dispMs / 1000.0) / 1e9 : 0;
                    double gapPct = (dispMs + gapMs) > 0 ? 100.0 * gapMs / (dispMs + gapMs) : 0;
                    double sensorCallsPerS = spanSec > 0 ? winSensors.Length / spanSec : 0;
                    double sensorMsPerS = spanSec > 0 ? winSensors.Sum(s => s.DurationMs) / spanSec : 0;

                    double medClk = nvmlSamples.Count > 0 ? ComputeMedian(nvmlSamples.Select(x => (double)x.GrClockMhz)) : 0;
                    double medW = nvmlSamples.Count > 0 ? ComputeMedian(nvmlSamples.Select(x => x.PowerWatts)) : 0;
                    double medT = nvmlSamples.Count > 0 ? ComputeMedian(nvmlSamples.Select(x => (double)x.TempC)) : 0;
                    double mhpw = medW > 0 ? wallGhps * 1000.0 / medW : 0;
                    string thr = SummarizeThrottle(nvmlSamples);

                    p2Csv.AppendLine($"{blk + 1},{mode},{spanSec:F4},{winCands},{wallGhps:F6},{pureGhps:F6},{gapPct:F3},{sensorCallsPerS:F2},{sensorMsPerS:F3},{medClk:F0},{medW:F3},{medT:F0},{mhpw:F3},{thr}");
                    log($"  [P2 blk={blk + 1} {mode,-11}] wall={wallGhps,6:F3} GH/s | pure={pureGhps,6:F3} GH/s | gap={gapPct,4:F2}% | sensor={sensorCallsPerS,4:F1}/s ({sensorMsPerS,5:F2}ms/s) | clk={medClk,4:F0}MHz | {medW,5:F1}W | {medT,2:F0}C");

                    if (useBg) { bgRates.Add(wallGhps); bgPure.Add(pureGhps); bgGap.Add(gapPct); }
                    else { syncRates.Add(wallGhps); syncPure.Add(pureGhps); syncGap.Add(gapPct); }
                }
                finally
                {
                    await coord.StopAsync();
                }
            }
            finally
            {
                bgSensorObj?.Dispose();
            }
        }

        await File.WriteAllTextAsync(Path.Combine(outDir, "phase2_sensor_ab.csv"), p2Csv.ToString(), new UTF8Encoding(false), ct);

        double syncMean = syncRates.Average();
        double bgMean = bgRates.Average();
        double diffGhps = bgMean - syncMean;
        double diffPct = syncMean > 0 ? (bgMean / syncMean - 1.0) * 100.0 : 0.0;
        sum("\n[Phase 2 Summary: Sync250ms vs BgDecoupled (ABBA)]");
        sum($"  Sync250ms  : wall={syncMean:F3} GH/s (pure={syncPure.Average():F3}, gap={syncGap.Average():F2}%)");
        sum($"  BgDecoupled: wall={bgMean:F3} GH/s (pure={bgPure.Average():F3}, gap={bgGap.Average():F2}%)");
        sum($"  Delta      : {diffGhps:+0.000;-0.000} GH/s ({diffPct:+0.00;-0.00}%)");
    }

    private static async Task RunPhase3BatchSweepAsync(
        IGpuBackend backend,
        GpuDeviceInfo primaryGpu,
        KeyIdPattern pattern,
        int measureSec,
        NvmlDiagProbe nvml,
        int nvmlIdx,
        string outDir,
        Action<string> log,
        Action<string> sum,
        CancellationToken ct)
    {
        log($"\n=== PHASE 3: Raw Device Batch-Duration Sweep (8ms / 15ms / 30ms / MAX; {measureSec}s each) ===");
        var p3Csv = new StringBuilder();
        p3Csv.AppendLine("label,target_ms,stamps,cands_per_batch,batches,median_batch_ms,outer_overhead_ms,wall_ghps,pure_dispatch_ghps,gr_clock_mhz,mem_clock_mhz,power_w,temp_c,mhpw,ghps_per_ghz,throttle_flags");

        byte[][] pubKeys = Generate4PublicKeys();
        using IDisposable qos = WindowsComputeQoS.AcquireProcessScope();
        using IGpuSearchDevice dev = backend.CreateDevice(primaryGpu);

        uint maxStamps = (uint)(dev.MaxCandidatesPerBatch / Math.Max(1, dev.KeysPerBatch));
        uint probeStamps = Math.Min(67_108_864u, maxStamps);
        dev.ScanBatch(pubKeys, 1_700_000_000u, probeStamps, pattern, 1, SearchResultMode.FindOne, ct);
        long pt0 = Stopwatch.GetTimestamp();
        dev.ScanBatch(pubKeys, 1_700_000_000u, probeStamps, pattern, 1, SearchResultMode.FindOne, ct);
        double probeMs = Math.Max(0.5, Stopwatch.GetElapsedTime(pt0).TotalMilliseconds);
        double stampsPerMs = probeStamps / probeMs;

        (string Label, double TargetMs, uint Stamps)[] sweepPoints =
        [
            ("8ms", 8.0, ClampStamps(stampsPerMs * 8.0, maxStamps)),
            ("15ms", 15.0, ClampStamps(stampsPerMs * 15.0, maxStamps)),
            ("30ms_default", 30.0, ClampStamps(stampsPerMs * 30.0, maxStamps)),
            ("max_batch", maxStamps / stampsPerMs, maxStamps)
        ];

        sum($"\n[Phase 3 Summary: Raw {dev.Info.BackendName} Batch Sweep ({pattern.CanonicalMask})]");
        foreach (var sp in sweepPoints)
        {
            ct.ThrowIfCancellationRequested();
            BlockResult res = await RunSustainedDeviceBlockAsync(dev, pubKeys, pattern, sp.Stamps, warmupSec: 1.0, measureSec, nvml, nvmlIdx, ct);
            double ghpsPerGhz = res.MedGrClk > 0 ? res.WallGhps / (res.MedGrClk / 1000.0) : 0;
            p3Csv.AppendLine($"{sp.Label},{sp.TargetMs:F1},{sp.Stamps},{(long)sp.Stamps * dev.KeysPerBatch},{res.Batches},{res.MedBatchMs:F3},{res.OverheadMsPerBatch:F3},{res.WallGhps:F6},{res.PureDispatchGhps:F6},{res.MedGrClk:F0},{res.MedMemClk:F0},{res.MedWatts:F3},{res.MedTempC:F0},{res.MhPerWatt:F3},{ghpsPerGhz:F3},{res.Throttle}");
            sum($"  {sp.Label,-13} (batch={res.MedBatchMs,5:F1}ms, ovh={res.OverheadMsPerBatch,4:F2}ms): wall={res.WallGhps,6:F3} GH/s | pure={res.PureDispatchGhps,6:F3} | clk={res.MedGrClk,4:F0}MHz ({ghpsPerGhz:F2} GH/s/GHz) | {res.MedWatts,5:F1}W ({res.MhPerWatt:F2} MH/W) | {res.MedTempC,2:F0}C | {res.Throttle}");
        }

        await File.WriteAllTextAsync(Path.Combine(outDir, "phase3_batch_sweep.csv"), p3Csv.ToString(), new UTF8Encoding(false), ct);
    }

    private static async Task RunPhase4ImadAbAsync(
        GpuDeviceInfo primaryGpu,
        string requestedBackend,
        int workgroupSize,
        KeyIdPattern pattern,
        int measureSec,
        string abCacheDir,
        NvmlDiagProbe nvml,
        int nvmlIdx,
        string outDir,
        Action<string> log,
        Action<string> sum,
        CancellationToken ct)
    {
        if (primaryGpu.VendorId != 0x10DEu)
        {
            sum($"\n[Phase 4 Summary: IMAD A/B skipped - primary GPU vendor 0x{primaryGpu.VendorId:X4} is not NVIDIA]");
            return;
        }

        log($"\n=== PHASE 4: Sustained Clean ABBA - NVIDIA IMAD ON vs IMAD OFF ({measureSec}s/block) ===");
        IGpuSearchDevice? devOn = null;
        IGpuSearchDevice? devOff = null;
        string abBackendLabel = primaryGpu.BackendName;

        try
        {
            bool preferOpenCl = string.Equals(requestedBackend, "opencl", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(primaryGpu.BackendName, "OpenCL", StringComparison.OrdinalIgnoreCase);
            if (!preferOpenCl)
            {
                IReadOnlyList<VulkanAdapterDescriptor> vkAdapters = VulkanEnumerator.TryEnumerateGpuAdapters();
                VulkanAdapterDescriptor? matched = MatchVulkanAdapter(primaryGpu, vkAdapters);
                if (matched is not null)
                {
                    abBackendLabel = "Vulkan";
                    GpuDeviceInfo info = matched.ToDeviceInfo(workgroupSize);
                    devOn = new VulkanDevice(matched, info, Path.Combine(abCacheDir, "vk-imad-on"), workgroupSize, enableNvidiaImadOffload: true);
                    devOff = new VulkanDevice(matched, info, Path.Combine(abCacheDir, "vk-imad-off"), workgroupSize, enableNvidiaImadOffload: false);
                }
            }

            if (devOn is null || devOff is null)
            {
                IReadOnlyList<OpenClAdapterDescriptor> clAdapters = OpenClEnumerator.TryEnumerateGpuAdapters();
                OpenClAdapterDescriptor? matchedCl = MatchOpenClAdapter(primaryGpu, clAdapters);
                if (matchedCl is not null)
                {
                    abBackendLabel = "OpenCL";
                    GpuDeviceInfo info = matchedCl.ToDeviceInfo(workgroupSize);
                    devOn = new OpenClDevice(matchedCl.DeviceId, info, matchedCl.SupportsFillBuffer, Path.Combine(abCacheDir, "cl-imad-on"), matchedCl.MaxParameterSize, workgroupSize, enableNvidiaImadOffload: true);
                    devOff = new OpenClDevice(matchedCl.DeviceId, info, matchedCl.SupportsFillBuffer, Path.Combine(abCacheDir, "cl-imad-off"), matchedCl.MaxParameterSize, workgroupSize, enableNvidiaImadOffload: false);
                }
            }

            if (devOn is null || devOff is null)
            {
                sum("\n[Phase 4 Summary: IMAD A/B skipped - no matching NVIDIA Vulkan/OpenCL adapter]");
                return;
            }

            byte[][] pubKeys = Generate4PublicKeys();
            const uint verifyTs = 1_700_000_000u;
            string kid = OpenPgpV4Packet.ComputeKeyIdUInt64(pubKeys[2], verifyTs + 129u).ToString("X16");
            KeyIdPattern oraclePat = KeyIdPattern.Parse("~" + kid.Substring(1, 13));
            bool okOn = devOn.ScanBatch(pubKeys, verifyTs, 512u, oraclePat, 1, SearchResultMode.FindOne, ct).Hits[2].Contains(verifyTs + 129u);
            bool okOff = devOff.ScanBatch(pubKeys, verifyTs, 512u, oraclePat, 1, SearchResultMode.FindOne, ct).Hits[2].Contains(verifyTs + 129u);
            if (!okOn || !okOff)
            {
                throw new InvalidOperationException($"Phase 4 CPU oracle verification failed (imadOn={okOn}, imadOff={okOff}).");
            }

            log($"  Phase 4 ({abBackendLabel}) CPU oracle check: PASS");

            uint maxS = (uint)(Math.Min(devOn.MaxCandidatesPerBatch, devOff.MaxCandidatesPerBatch) / 4);
            uint probeS = Math.Min(67_108_864u, maxS);
            devOn.ScanBatch(pubKeys, 1_700_000_000u, probeS, pattern, 1, SearchResultMode.FindOne, ct);
            long pt0 = Stopwatch.GetTimestamp();
            devOn.ScanBatch(pubKeys, 1_700_000_000u, probeS, pattern, 1, SearchResultMode.FindOne, ct);
            double probeMs = Math.Max(0.5, Stopwatch.GetElapsedTime(pt0).TotalMilliseconds);
            uint imadStamps = ClampStamps((probeS / probeMs) * 30.0, maxS);

            var p4Csv = new StringBuilder();
            p4Csv.AppendLine("block,backend,mode,stamps,batches,median_batch_ms,wall_ghps,pure_dispatch_ghps,gr_clock_mhz,mem_clock_mhz,power_w,temp_c,mhpw,ghps_per_ghz,throttle_flags");

            (string Mode, IGpuSearchDevice Dev)[] p4Blocks =
            [
                ("IMAD_ON", devOn),
                ("IMAD_OFF", devOff),
                ("IMAD_OFF", devOff),
                ("IMAD_ON", devOn)
            ];

            var onRates = new List<double>();
            var offRates = new List<double>();
            var onClks = new List<double>();
            var offClks = new List<double>();
            var onGpg = new List<double>();
            var offGpg = new List<double>();
            var onW = new List<double>();
            var offW = new List<double>();

            using IDisposable qos = WindowsComputeQoS.AcquireProcessScope();
            for (int blk = 0; blk < p4Blocks.Length; blk++)
            {
                ct.ThrowIfCancellationRequested();
                var (mode, dev) = p4Blocks[blk];
                BlockResult res = await RunSustainedDeviceBlockAsync(dev, pubKeys, pattern, imadStamps, warmupSec: 1.0, measureSec, nvml, nvmlIdx, ct);
                double gpg = res.MedGrClk > 0 ? res.WallGhps / (res.MedGrClk / 1000.0) : 0;
                p4Csv.AppendLine($"{blk + 1},{abBackendLabel},{mode},{imadStamps},{res.Batches},{res.MedBatchMs:F3},{res.WallGhps:F6},{res.PureDispatchGhps:F6},{res.MedGrClk:F0},{res.MedMemClk:F0},{res.MedWatts:F3},{res.MedTempC:F0},{res.MhPerWatt:F3},{gpg:F3},{res.Throttle}");
                log($"  [P4 blk={blk + 1} {mode,-8}] wall={res.WallGhps,6:F3} GH/s | clk={res.MedGrClk,4:F0}MHz ({gpg:F2} GH/s/GHz) | {res.MedWatts,5:F1}W ({res.MhPerWatt:F2} MH/W) | {res.MedTempC,2:F0}C | {res.Throttle}");
                if (mode == "IMAD_ON") { onRates.Add(res.WallGhps); onClks.Add(res.MedGrClk); onGpg.Add(gpg); onW.Add(res.MedWatts); }
                else { offRates.Add(res.WallGhps); offClks.Add(res.MedGrClk); offGpg.Add(gpg); offW.Add(res.MedWatts); }
            }

            await File.WriteAllTextAsync(Path.Combine(outDir, "phase4_imad_ab.csv"), p4Csv.ToString(), new UTF8Encoding(false), ct);

            double onMean = onRates.Average(), offMean = offRates.Average();
            double diffGhps = onMean - offMean;
            double diffPct = offMean > 0 ? (onMean / offMean - 1.0) * 100.0 : 0.0;
            double ipcPct = offGpg.Average() > 0 ? (onGpg.Average() / offGpg.Average() - 1.0) * 100.0 : 0.0;
            double clkDiff = onClks.Average() - offClks.Average();

            sum($"\n[Phase 4 Summary: {abBackendLabel} IMAD ON vs OFF (Sustained ABBA, {pattern.CanonicalMask})]");
            sum($"  IMAD_ON : wall={onMean:F3} GH/s | clk={onClks.Average():F0} MHz | IPC={onGpg.Average():F2} GH/s/GHz | power={onW.Average():F1} W");
            sum($"  IMAD_OFF: wall={offMean:F3} GH/s | clk={offClks.Average():F0} MHz | IPC={offGpg.Average():F2} GH/s/GHz | power={offW.Average():F1} W");
            sum($"  Delta   : {diffGhps:+0.000;-0.000} GH/s ({diffPct:+0.00;-0.00}%) | IPC={ipcPct:+0.00;-0.00}% | Clock={clkDiff:+0;-0} MHz");
        }
        finally
        {
            devOn?.Dispose();
            devOff?.Dispose();
        }
    }

    private static VulkanAdapterDescriptor? MatchVulkanAdapter(GpuDeviceInfo target, IReadOnlyList<VulkanAdapterDescriptor> adapters)
    {
        if (adapters.Count == 0) return null;
        return adapters.FirstOrDefault(a => target.AdapterLuid != 0 && a.Luid == target.AdapterLuid)
            ?? adapters.FirstOrDefault(a => !string.IsNullOrWhiteSpace(target.DeviceUuid) && string.Equals(a.DeviceUuid, target.DeviceUuid, StringComparison.OrdinalIgnoreCase))
            ?? adapters.FirstOrDefault(a => a.VendorId == target.VendorId && string.Equals(a.Name, target.Name, StringComparison.OrdinalIgnoreCase))
            ?? adapters.FirstOrDefault(a => a.VendorId == 0x10DEu && a.IsDiscrete)
            ?? adapters.FirstOrDefault(a => a.VendorId == 0x10DEu);
    }

    private static OpenClAdapterDescriptor? MatchOpenClAdapter(GpuDeviceInfo target, IReadOnlyList<OpenClAdapterDescriptor> adapters)
    {
        if (adapters.Count == 0) return null;
        return adapters.FirstOrDefault(a => target.AdapterLuid != 0 && a.Luid == target.AdapterLuid)
            ?? adapters.FirstOrDefault(a => a.VendorId == target.VendorId && string.Equals(a.Name, target.Name, StringComparison.OrdinalIgnoreCase))
            ?? adapters.FirstOrDefault(a => a.VendorId == 0x10DEu && a.IsDiscrete)
            ?? adapters.FirstOrDefault(a => a.VendorId == 0x10DEu);
    }

    private static void AnalyzePhase1(
        BatchRecord[] batches,
        SensorCallRecord[] sensors,
        TimelineRecord[] timeline,
        int calibrationSec,
        double runStartSec,
        AppPersistedState postState,
        Action<string> sum)
    {
        double stage1EndSec = Math.Max(1.0, calibrationSec * 0.17 + 0.4);
        BatchRecord[] calStage1Batches = batches.Where(b => b.State == "Calibrating" && b.TSec <= stage1EndSec && b.DispatchWallMs >= 10.0).ToArray();
        BatchRecord[] runEarlyBatches = batches.Where(b => b.State == "Running" && b.TSec >= runStartSec + 0.5 && b.TSec <= runStartSec + 10.5 && b.DispatchWallMs >= 10.0).ToArray();
        BatchRecord[] runSteadyBatches = batches.Where(b => b.State == "Running" && b.TSec > runStartSec + 10.5 && b.DispatchWallMs >= 10.0).ToArray();

        SensorCallRecord[] calSensors = sensors.Where(s => s.State == "Calibrating" && s.TSec <= stage1EndSec).ToArray();
        SensorCallRecord[] runEarlySensors = sensors.Where(s => s.State == "Running" && s.TSec >= runStartSec + 0.5 && s.TSec <= runStartSec + 10.5).ToArray();
        SensorCallRecord[] runSteadySensors = sensors.Where(s => s.State == "Running" && s.TSec > runStartSec + 10.5).ToArray();

        CalibrationRecord? calRec = postState.Calibrations.Values.FirstOrDefault();

        sum("\n[Phase 1 Summary: Cold-Start Calibration -> PowerTier.Max]");
        if (calRec is not null)
        {
            sum($"  Coordinator CalibrationRecord: Peak={calRec.PeakHashesPerSecond / 1e9:F4} GH/s | Median={calRec.MedianHashesPerSecond / 1e9:F4} GH/s | FullLoadW={calRec.EfficiencyProfile?.FullLoadWatts ?? 0:F2} W");
        }

        double maxCalUi = timeline.Where(t => t.State == "Calibrating").Select(t => t.UiGhps).DefaultIfEmpty(0).Max();
        double maxRunUi = timeline.Where(t => t.State == "Running").Select(t => t.UiGhps).DefaultIfEmpty(0).Max();
        sum($"  UI Telemetry Peak: Calibrating={maxCalUi:F3} GH/s | Running(Max)={maxRunUi:F3} GH/s | Diff={(maxCalUi - maxRunUi):+0.000;-0.000} GH/s");

        PrintSegment($"Cal Stage1 (0-{stage1EndSec:F1}s)", calStage1Batches, calSensors, sum);
        PrintSegment("Run Early  (0.5-10.5s)", runEarlyBatches, runEarlySensors, sum);
        PrintSegment("Run Steady (10.5s+)", runSteadyBatches, runSteadySensors, sum);

        double[] runSensorLat = sensors.Where(s => s.State == "Running").Select(s => s.DurationMs).OrderBy(x => x).ToArray();
        if (runSensorLat.Length > 0)
        {
            sum($"  Running Sensor.Sample() latency ({runSensorLat.Length} calls): min={runSensorLat[0]:F3}ms | med={ComputeMedian(runSensorLat):F3}ms | p95={ComputePercentile(runSensorLat, 0.95):F3}ms | max={runSensorLat[^1]:F3}ms");
        }
    }

    private static void PrintSegment(string label, BatchRecord[] segBatches, SensorCallRecord[] segSensors, Action<string> sum)
    {
        if (segBatches.Length == 0)
        {
            sum($"  {label,-22}: (no full-size batches)");
            return;
        }

        double spanSec = Math.Max(0.001, segBatches[^1].EndSec - segBatches[0].StartSec);
        long cands = segBatches.Sum(b => b.Candidates);
        double dispMs = segBatches.Sum(b => b.DispatchWallMs);
        double gapMs = segBatches.Skip(1).Sum(b => Math.Max(0.0, b.GapBeforeMs));
        double wallGhps = cands / spanSec / 1e9;
        double pureGhps = dispMs > 0 ? cands / (dispMs / 1000.0) / 1e9 : 0;
        double peakBatchPure = segBatches.Max(b => b.PureGhps);
        double gapPct = (dispMs + gapMs) > 0 ? 100.0 * gapMs / (dispMs + gapMs) : 0;
        double medClk = ComputeMedian(segBatches.Select(b => (double)b.GrClockMhz));
        double maxClk = segBatches.Max(b => (double)b.GrClockMhz);
        double medW = ComputeMedian(segBatches.Select(b => b.PowerW));
        double medTemp = ComputeMedian(segBatches.Select(b => (double)b.TempC));
        double minTemp = segBatches.Min(b => (double)b.TempC);
        double maxTemp = segBatches.Max(b => (double)b.TempC);
        double gpg = medClk > 0 ? pureGhps / (medClk / 1000.0) : 0;
        double sCallsPerS = segSensors.Length / spanSec;
        double sMsPerS = segSensors.Sum(s => s.DurationMs) / spanSec;

        sum($"  {label,-22}: wall={wallGhps,6:F3} | pure={pureGhps,6:F3} (maxB={peakBatchPure:F3}) GH/s | gap={gapPct,4:F2}% | clk={medClk,4:F0} (max {maxClk:F0}) MHz | IPC={gpg:F2} GH/s/GHz | {medW,5:F1}W | {minTemp:F0}-{maxTemp:F0}C (med {medTemp:F0}C) | sensor={sCallsPerS:F1}/s ({sMsPerS:F2}ms/s)");
    }

    private static async Task WritePhase1CsvsAsync(
        string outDir,
        BatchRecord[] batches,
        SensorCallRecord[] sensors,
        TimelineRecord[] timeline)
    {
        var bSb = new StringBuilder();
        bSb.AppendLine("t_sec,start_sec,end_sec,state,batch_idx,candidates,stamps,dispatch_wall_ms,outer_wall_ms,gap_before_ms,pure_ghps,effective_ghps,gr_clock_mhz,sm_clock_mhz,mem_clock_mhz,power_w,temp_c,pstate,throttle_flags");
        foreach (BatchRecord b in batches)
        {
            bSb.AppendLine($"{b.TSec:F4},{b.StartSec:F4},{b.EndSec:F4},{b.State},{b.BatchIdx},{b.Candidates},{b.Stamps},{b.DispatchWallMs:F4},{b.OuterWallMs:F4},{b.GapBeforeMs:F4},{b.PureGhps:F4},{b.EffectiveGhps:F4},{b.GrClockMhz},{b.SmClockMhz},{b.MemClockMhz},{b.PowerW:F2},{b.TempC},P{b.PState},{NvmlDiagProbe.FormatThrottleFlags(b.ThrottleMask)}");
        }
        await File.WriteAllTextAsync(Path.Combine(outDir, "phase1_batches.csv"), bSb.ToString(), new UTF8Encoding(false));

        var sSb = new StringBuilder();
        sSb.AppendLine("t_sec,state,duration_ms,power_w,temp_c,d3d_total_util,d3d_self_util,d3d_other_util,is_power_capped,is_thermal_throttled");
        foreach (SensorCallRecord s in sensors)
        {
            sSb.AppendLine($"{s.TSec:F4},{s.State},{s.DurationMs:F4},{s.PowerW:F2},{s.TempC:F1},{s.D3dTotalUtil:F2},{s.D3dSelfUtil:F2},{s.D3dOtherUtil:F2},{s.IsPowerCapped},{s.IsThermalThrottled}");
        }
        await File.WriteAllTextAsync(Path.Combine(outDir, "phase1_sensor_calls.csv"), sSb.ToString(), new UTF8Encoding(false));

        var tSb = new StringBuilder();
        tSb.AppendLine("t_sec,phase,state,ui_ghps,power_w,gr_clock_mhz,sm_clock_mhz,mem_clock_mhz,temp_c,fan_pct,pstate,throttle_flags,nvml_gpu_util,nvml_mem_util,d3d_total_util,d3d_self_util,d3d_other_util");
        foreach (TimelineRecord t in timeline)
        {
            tSb.AppendLine($"{t.TSec:F3},{t.Phase},{t.State},{t.UiGhps:F4},{t.PowerW:F2},{t.GrClockMhz},{t.SmClockMhz},{t.MemClockMhz},{t.TempC},{t.FanPct},P{t.PState},{NvmlDiagProbe.FormatThrottleFlags(t.ThrottleMask)},{t.NvmlGpuUtil:F0},{t.NvmlMemUtil:F0},{t.D3dTotalUtil:F2},{t.D3dSelfUtil:F2},{t.D3dOtherUtil:F2}");
        }
        await File.WriteAllTextAsync(Path.Combine(outDir, "nvml_timeline.csv"), tSb.ToString(), new UTF8Encoding(false));

        int maxSec = (int)Math.Ceiling(Math.Max(
            batches.Length > 0 ? batches[^1].EndSec : 0,
            timeline.Length > 0 ? timeline[^1].TSec : 0));
        var rSb = new StringBuilder();
        rSb.AppendLine("sec,state,batches,candidates,interval_ghps,ui_ghps,pure_dispatch_ghps,gap_ms_total,gap_pct,sensor_calls,sensor_ms_total,gr_clock_mhz,mem_clock_mhz,power_w,temp_c,pstate,throttle_flags,nvml_gpu_util,d3d_other_util");
        for (int sec = 0; sec < maxSec; sec++)
        {
            BatchRecord[] sb = batches.Where(b => b.EndSec >= sec && b.EndSec < sec + 1).ToArray();
            SensorCallRecord[] ss = sensors.Where(s => s.TSec >= sec && s.TSec < sec + 1).ToArray();
            TimelineRecord[] st = timeline.Where(t => t.TSec >= sec && t.TSec < sec + 1).ToArray();
            if (sb.Length == 0 && st.Length == 0) continue;

            string stateName = sb.Length > 0 ? sb[^1].State : (st.Length > 0 ? st[^1].State : "Unknown");
            long cands = sb.Sum(b => b.Candidates);
            double dispMs = sb.Sum(b => b.DispatchWallMs);
            double gapMs = sb.Where(b => b.GapBeforeMs < 200.0).Sum(b => Math.Max(0.0, b.GapBeforeMs));
            double spanSec = sb.Length > 0 ? Math.Max(0.001, (dispMs + gapMs) / 1000.0) : 1.0;
            double intGhps = sb.Length > 0 ? cands / spanSec / 1e9 : 0;
            double pureGhps = dispMs > 0 ? cands / (dispMs / 1000.0) / 1e9 : 0;
            double uiGhps = st.Length > 0 ? st[^1].UiGhps : 0;
            double gapPct = (dispMs + gapMs) > 0 ? 100.0 * gapMs / (dispMs + gapMs) : 0;
            double sMs = ss.Sum(s => s.DurationMs);
            double clk = st.Length > 0 ? ComputeMedian(st.Select(x => (double)x.GrClockMhz)) : (sb.Length > 0 ? ComputeMedian(sb.Select(x => (double)x.GrClockMhz)) : 0);
            double mclk = st.Length > 0 ? ComputeMedian(st.Select(x => (double)x.MemClockMhz)) : 0;
            double pw = st.Length > 0 ? ComputeMedian(st.Select(x => x.PowerW)) : 0;
            double tc = st.Length > 0 ? ComputeMedian(st.Select(x => (double)x.TempC)) : 0;
            uint ps = st.Length > 0 ? st[^1].PState : 99;
            ulong thrMask = st.Aggregate(0UL, (a, x) => a | x.ThrottleMask);
            double nUtil = st.Length > 0 ? ComputeMedian(st.Select(x => x.NvmlGpuUtil)) : 0;
            double dOther = ss.Length > 0 ? ComputeMedian(ss.Select(x => x.D3dOtherUtil)) : (st.Length > 0 ? ComputeMedian(st.Select(x => x.D3dOtherUtil)) : 0);

            rSb.AppendLine($"{sec + 1},{stateName},{sb.Length},{cands},{intGhps:F4},{uiGhps:F4},{pureGhps:F4},{gapMs:F2},{gapPct:F2},{ss.Length},{sMs:F2},{clk:F0},{mclk:F0},{pw:F2},{tc:F0},P{ps},{NvmlDiagProbe.FormatThrottleFlags(thrMask)},{nUtil:F0},{dOther:F2}");
        }
        await File.WriteAllTextAsync(Path.Combine(outDir, "phase1_1s.csv"), rSb.ToString(), new UTF8Encoding(false));
    }

    private readonly record struct BlockResult(
        int Batches, double MedBatchMs, double OverheadMsPerBatch,
        double WallGhps, double PureDispatchGhps,
        double MedGrClk, double MedMemClk, double MedWatts, double MedTempC, double MhPerWatt, string Throttle);

    private static async Task<BlockResult> RunSustainedDeviceBlockAsync(
        IGpuSearchDevice dev,
        byte[][] pubKeys,
        KeyIdPattern pattern,
        uint stamps,
        double warmupSec,
        double measureSec,
        NvmlDiagProbe nvml,
        int nvmlIdx,
        CancellationToken ct)
    {
        uint cursor = 1_000_000_000u;
        var nvmlSamples = new List<NvmlDiagSnapshot>(96);
        var batchWallMs = new List<double>(512);
        var dispatchWallMs = new List<double>(512);
        long measuredCands = 0;
        double measuredElapsedSec = 0;

        using var sampleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? samplerTask = null;

        await WindowsComputeQoS.RunDedicatedWorker(() =>
        {
            long wStart = Stopwatch.GetTimestamp();
            while (!ct.IsCancellationRequested && Stopwatch.GetElapsedTime(wStart).TotalSeconds < warmupSec)
            {
                dev.ScanBatch(pubKeys, cursor, stamps, pattern, 1, SearchResultMode.FindOne, ct);
                cursor += stamps;
                if (cursor > 3_500_000_000u) cursor = 1_000_000_000u;
            }

            samplerTask = Task.Run(async () =>
            {
                while (!sampleCts.IsCancellationRequested)
                {
                    if (nvml.Sample(nvmlIdx) is { } g) lock (nvmlSamples) { nvmlSamples.Add(g); }
                    try { await Task.Delay(100, sampleCts.Token); } catch (OperationCanceledException) { break; }
                }
            }, CancellationToken.None);

            long mStart = Stopwatch.GetTimestamp();
            while (!ct.IsCancellationRequested && Stopwatch.GetElapsedTime(mStart).TotalSeconds < measureSec)
            {
                long b0 = Stopwatch.GetTimestamp();
                SearchBatchResult res = dev.ScanBatch(pubKeys, cursor, stamps, pattern, 1, SearchResultMode.FindOne, ct);
                double outerMs = Stopwatch.GetElapsedTime(b0).TotalMilliseconds;
                if (res.WasCancelled) break;
                batchWallMs.Add(outerMs);
                dispatchWallMs.Add(res.DispatchWallMilliseconds ?? outerMs);
                measuredCands += res.UniqueCandidatesCompleted;
                cursor += stamps;
                if (cursor > 3_500_000_000u) cursor = 1_000_000_000u;
            }
            measuredElapsedSec = Stopwatch.GetElapsedTime(mStart).TotalSeconds;
        }, "PGPMint-DiagWorker", aboveNormalPriority: true);

        sampleCts.Cancel();
        if (samplerTask is not null) { try { await samplerTask; } catch { } }
        ct.ThrowIfCancellationRequested();

        double wallGhps = measuredElapsedSec > 0 ? measuredCands / measuredElapsedSec / 1e9 : 0;
        double sumDispSec = dispatchWallMs.Sum() / 1000.0;
        double pureGhps = sumDispSec > 0 ? measuredCands / sumDispSec / 1e9 : 0;
        double medBatchMs = batchWallMs.Count > 0 ? ComputeMedian(batchWallMs) : 0;
        double ovhMs = batchWallMs.Count > 0 ? Math.Max(0.0, (measuredElapsedSec * 1000.0 - dispatchWallMs.Sum()) / batchWallMs.Count) : 0;

        List<NvmlDiagSnapshot> snapCopy;
        lock (nvmlSamples) { snapCopy = [.. nvmlSamples]; }
        double medGr = snapCopy.Count > 0 ? ComputeMedian(snapCopy.Select(x => (double)x.GrClockMhz)) : 0;
        double medMem = snapCopy.Count > 0 ? ComputeMedian(snapCopy.Select(x => (double)x.MemClockMhz)) : 0;
        double medW = snapCopy.Count > 0 ? ComputeMedian(snapCopy.Select(x => x.PowerWatts)) : 0;
        double medT = snapCopy.Count > 0 ? ComputeMedian(snapCopy.Select(x => (double)x.TempC)) : 0;
        double mhpw = medW > 0 ? wallGhps * 1000.0 / medW : 0;

        return new BlockResult(batchWallMs.Count, medBatchMs, ovhMs, wallGhps, pureGhps, medGr, medMem, medW, medT, mhpw, SummarizeThrottle(snapCopy));
    }

    private static void ReportWatchedProcesses(Action<string> log)
    {
        string[] watch = ["Antigravity", "PGPMint", "PGPMint.Desktop", "qemu-system-x86_64", "obs64", "chrome", "msedge", "firefox", "Code"];
        var found = new List<string>();
        foreach (string name in watch)
        {
            try
            {
                Process[] procs = Process.GetProcessesByName(name);
                if (procs.Length > 0) found.Add($"{name}({procs.Length})");
                foreach (Process p in procs) p.Dispose();
            }
            catch
            {
            }
        }
        log($"Watched desktop/GPU processes running: {(found.Count == 0 ? "None (clean)" : string.Join(", ", found))}");
    }

    private static uint ClampStamps(double desired, uint maxStamps)
    {
        long v = (long)Math.Round(desired);
        v = Math.Max(4096L, (v / 4096L) * 4096L);
        return (uint)Math.Clamp(v, 4096L, maxStamps);
    }

    private static byte[][] Generate4PublicKeys()
    {
        var arr = new byte[4][];
        for (int i = 0; i < 4; i++)
        {
            Ed25519KeyPair kp = Ed25519KeyGenerator.Generate();
            arr[i] = (byte[])kp.PublicKey.Clone();
            CryptographicOperations.ZeroMemory(kp.PrivateSeed);
        }
        return arr;
    }

    private static string SummarizeThrottle(List<NvmlDiagSnapshot> samples)
    {
        if (samples.Count == 0) return "None";
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (NvmlDiagSnapshot s in samples)
        {
            if (s.ThrottleMask == 0) continue;
            foreach (string f in NvmlDiagProbe.FormatThrottleFlags(s.ThrottleMask).Split('|'))
            {
                if (f == "None") continue;
                counts[f] = counts.GetValueOrDefault(f) + 1;
            }
        }
        return counts.Count == 0
            ? "None"
            : string.Join("+", counts.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}({kv.Value}/{samples.Count})"));
    }

    internal static double ComputeMedian(IEnumerable<double> src)
    {
        double[] arr = src.Where(double.IsFinite).OrderBy(x => x).ToArray();
        if (arr.Length == 0) return 0;
        int m = arr.Length / 2;
        return arr.Length % 2 == 1 ? arr[m] : 0.5 * (arr[m - 1] + arr[m]);
    }

    internal static double ComputePercentile(IReadOnlyList<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        int idx = (int)Math.Clamp(Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1);
        return sorted[idx];
    }

    private readonly record struct BatchRecord(
        double TSec, double StartSec, double EndSec, string State, int BatchIdx,
        long Candidates, uint Stamps, double DispatchWallMs, double OuterWallMs, double GapBeforeMs,
        double PureGhps, double EffectiveGhps,
        uint GrClockMhz, uint SmClockMhz, uint MemClockMhz, double PowerW, uint TempC, uint PState, ulong ThrottleMask);

    private readonly record struct SensorCallRecord(
        double TSec, string State, double DurationMs,
        double PowerW, double TempC, double D3dTotalUtil, double D3dSelfUtil, double D3dOtherUtil,
        bool IsPowerCapped, bool IsThermalThrottled);

    private readonly record struct TimelineRecord(
        double TSec, string Phase, string State, double UiGhps,
        double PowerW, uint GrClockMhz, uint SmClockMhz, uint MemClockMhz, uint TempC, uint FanPct, uint PState, ulong ThrottleMask,
        double NvmlGpuUtil, double NvmlMemUtil, double D3dTotalUtil, double D3dSelfUtil, double D3dOtherUtil);

    private sealed class InstrumentingBackend(
        IGpuBackend inner,
        Func<double> clockSec,
        Func<string> getState,
        Func<NvmlDiagSnapshot?> readCachedNvml,
        Action<BatchRecord> onBatch) : IGpuBackend, IWorkloadGpuBackend
    {
        public void SetWorkload(KeyIdPattern pattern) => (inner as IWorkloadGpuBackend)?.SetWorkload(pattern);
        public IReadOnlyList<GpuDeviceInfo> EnumerateHardwareGpus() => inner.EnumerateHardwareGpus();
        public IGpuSearchDevice CreateDevice(GpuDeviceInfo deviceInfo) =>
            new BatchTimingDevice(inner.CreateDevice(deviceInfo), clockSec, getState, readCachedNvml, onBatch);
    }

    private sealed class BatchTimingDevice(
        IGpuSearchDevice inner,
        Func<double> clockSec,
        Func<string> getState,
        Func<NvmlDiagSnapshot?> readCachedNvml,
        Action<BatchRecord> onBatch) : IGpuSearchDevice
    {
        private int _batchIdx;
        private double _lastEndSec = double.NaN;
        private string? _lastState;

        public GpuDeviceInfo Info => inner.Info;
        public int KeysPerBatch => inner.KeysPerBatch;
        public long MaxCandidatesPerBatch => inner.MaxCandidatesPerBatch;
        public string KernelVersion => inner.KernelVersion;

        public IReadOnlyList<uint>[] ScanGroup(IReadOnlyList<byte[]> publicKeys, uint startTimestamp, uint timestampCount, KeyIdPattern pattern, int capacity = 1024) =>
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
            string st = getState();
            double startSec = clockSec();
            double gapMs = (!double.IsNaN(_lastEndSec) && string.Equals(_lastState, st, StringComparison.Ordinal))
                ? Math.Max(0.0, (startSec - _lastEndSec) * 1000.0)
                : 0.0;

            long t0 = Stopwatch.GetTimestamp();
            SearchBatchResult res = inner.ScanBatch(publicKeys, startTimestamp, timestampCount, pattern, capacity, resultMode, cancellationToken);
            double outerMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            double endSec = clockSec();
            double dispMs = res.DispatchWallMilliseconds ?? outerMs;

            int idx = Interlocked.Increment(ref _batchIdx);
            double pureGhps = dispMs > 0 ? res.UniqueCandidatesCompleted / (dispMs / 1000.0) / 1e9 : 0;
            double effMs = dispMs + gapMs;
            double effGhps = effMs > 0 ? res.UniqueCandidatesCompleted / (effMs / 1000.0) / 1e9 : 0;

            NvmlDiagSnapshot? g = readCachedNvml();
            onBatch(new BatchRecord(
                endSec, startSec, endSec, st, idx,
                res.UniqueCandidatesCompleted, timestampCount, dispMs, outerMs, gapMs,
                pureGhps, effGhps,
                g?.GrClockMhz ?? 0, g?.SmClockMhz ?? 0, g?.MemClockMhz ?? 0,
                g?.PowerWatts ?? 0, g?.TempC ?? 0, g?.PState ?? 99, g?.ThrottleMask ?? 0));

            _lastEndSec = endSec;
            _lastState = st;
            return res;
        }

        public void Dispose() => inner.Dispose();
    }

    private sealed class TimingTelemetrySensor(
        IGpuTelemetrySensor inner,
        Func<double> clockSec,
        Func<string> getState,
        Action<SensorCallRecord> onSample) : IGpuTelemetrySensor
    {
        private readonly object _latestLock = new();
        private GpuSensorSample _latest;

        public GpuSensorSample LatestSample { get { lock (_latestLock) return _latest; } }
        public bool HasPowerSensor(GpuDeviceInfo device) => inner.HasPowerSensor(device);

        public GpuSensorSample Sample(GpuDeviceInfo device)
        {
            double tSec = clockSec();
            long t0 = Stopwatch.GetTimestamp();
            GpuSensorSample s = inner.Sample(device);
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            lock (_latestLock) _latest = s;
            onSample(new SensorCallRecord(
                tSec, getState(), ms,
                s.PowerWatts, s.TemperatureCelsius,
                s.TotalGpuUtil, s.SelfGpuUtil, s.OtherProcessGpuUtil,
                s.IsPowerCapped, s.IsThermalThrottled));
            return s;
        }

        public void Dispose() { }
    }

    private sealed class BackgroundCachedTelemetrySensor : IGpuTelemetrySensor
    {
        private readonly IGpuTelemetrySensor _inner;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly object _gate = new();
        private GpuSensorSample _cached;

        public BackgroundCachedTelemetrySensor(IGpuTelemetrySensor inner, GpuDeviceInfo device, TimeSpan interval)
        {
            _inner = inner;
            _cached = inner.Sample(device);
            _loop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    try { await Task.Delay(interval, _cts.Token); } catch (OperationCanceledException) { break; }
                    try
                    {
                        GpuSensorSample next = _inner.Sample(device);
                        lock (_gate) _cached = next;
                    }
                    catch
                    {
                    }
                }
            }, CancellationToken.None);
        }

        public bool HasPowerSensor(GpuDeviceInfo device) => _inner.HasPowerSensor(device);

        public GpuSensorSample Sample(GpuDeviceInfo device)
        {
            lock (_gate) return _cached;
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _loop.Wait(1000); } catch { }
            _cts.Dispose();
        }
    }
}
