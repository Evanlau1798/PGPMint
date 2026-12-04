using System.Diagnostics;
using PGPMint.Core.Storage;

namespace PGPMint.Core.Search;

public sealed partial class MultiGpuCoordinator
{
    private void SaveCalibrationRecord(CalibrationRecord record)
    {
        string profileKey = CalibrationValidator.ProfileKey(record.DeviceKey, record.WorkloadIdentity!);
        lock (_lifecycleLock)
        {
            _calibrations[profileKey] = record;
        }

        _stateStore.Update(s => s.Calibrations[profileKey] = record);
    }

    private void InvalidateCalibration(GpuDeviceInfo device, KeyIdPattern pattern)
    {
        string profileKey = CalibrationValidator.ProfileKey(device.DeviceKey, CalibrationValidator.WorkloadIdentity(device, pattern));
        WorkerRuntimeState runtime = GetOrCreateRuntimeState(device.DeviceKey);
        lock (_lifecycleLock)
        {
            _calibrations.Remove(profileKey);
            ResetWorkerRuntime(runtime);
        }

        _stateStore.Update(s => s.Calibrations.Remove(profileKey));
    }

    private void PersistTotalChecked()
    {
        ulong sessionDelta;
        string mask;
        string sessionId;
        lock (_lifecycleLock)
        {
            long delta = Interlocked.Read(ref _sessionChecked);
            if (delta <= 0)
            {
                return;
            }

            sessionDelta = (ulong)delta;
            mask = _persistedPatternMask;
            sessionId = _currentSessionId;
        }

        ulong externalSum = 0;
        _stateStore.Update(s =>
        {
            SyncBundleService.EnsureLegacyLedgerSeeded(s);
            if (!string.IsNullOrEmpty(mask) && !string.Equals(s.LastPatternMask, mask, StringComparison.Ordinal))
            {
                SyncBundleService.RecordProgressHistory(s, s.LastPatternMask, s.ProgressLedger, s.TotalCheckedCandidates);
                s.LastPatternMask = mask;
                s.ProgressLedger.Clear();
                if (s.ProgressHistory.TryGetValue(mask, out Dictionary<string, ulong>? savedHistory) && savedHistory is { Count: > 0 })
                {
                    SyncBundleService.MergeLedgerMax(s.ProgressLedger, savedHistory);
                }
            }
            else if (string.IsNullOrEmpty(s.LastPatternMask) && !string.IsNullOrEmpty(mask))
            {
                s.LastPatternMask = mask;
            }

            ulong existingSession = s.ProgressLedger.GetValueOrDefault(sessionId);
            if (sessionDelta > existingSession)
            {
                s.ProgressLedger[sessionId] = sessionDelta;
            }

            s.TotalCheckedCandidates = Math.Max(s.TotalCheckedCandidates, SyncBundleService.SumLedger(s.ProgressLedger));
            SyncBundleService.RecordProgressHistory(s, s.LastPatternMask, s.ProgressLedger, s.TotalCheckedCandidates);
            externalSum = SyncBundleService.SumLedgerExcluding(s.ProgressLedger, sessionId);
        });

        lock (_lifecycleLock)
        {
            if (string.Equals(_persistedPatternMask, mask, StringComparison.Ordinal) &&
                externalSum > _persistedTotalChecked)
            {
                _persistedTotalChecked = externalSum;
            }
        }
    }

    private void FlushSessionCheckedIntoPersisted()
    {
        ulong sessionDelta;
        string mask;
        string sessionId;
        lock (_lifecycleLock)
        {
            long delta = Interlocked.Exchange(ref _sessionChecked, 0);
            sessionDelta = delta > 0 ? (ulong)delta : 0UL;
            mask = _persistedPatternMask;
            sessionId = _currentSessionId;
        }

        if (sessionDelta == 0 && string.IsNullOrEmpty(mask))
        {
            return;
        }

        Dictionary<string, ulong>? updatedLedger = null;
        ulong finalTotal = 0;
        _stateStore.Update(s =>
        {
            SyncBundleService.EnsureLegacyLedgerSeeded(s);
            if (!string.IsNullOrEmpty(mask) && !string.Equals(s.LastPatternMask, mask, StringComparison.Ordinal))
            {
                SyncBundleService.RecordProgressHistory(s, s.LastPatternMask, s.ProgressLedger, s.TotalCheckedCandidates);
                s.LastPatternMask = mask;
                s.ProgressLedger.Clear();
                if (s.ProgressHistory.TryGetValue(mask, out Dictionary<string, ulong>? savedHistory) && savedHistory is { Count: > 0 })
                {
                    SyncBundleService.MergeLedgerMax(s.ProgressLedger, savedHistory);
                }
            }
            else if (string.IsNullOrEmpty(s.LastPatternMask) && !string.IsNullOrEmpty(mask))
            {
                s.LastPatternMask = mask;
            }

            if (sessionDelta > 0)
            {
                ulong existingSession = s.ProgressLedger.GetValueOrDefault(sessionId);
                if (sessionDelta > existingSession)
                {
                    s.ProgressLedger[sessionId] = sessionDelta;
                }
            }

            finalTotal = Math.Max(s.TotalCheckedCandidates, SyncBundleService.SumLedger(s.ProgressLedger));
            s.TotalCheckedCandidates = finalTotal;
            SyncBundleService.RecordProgressHistory(s, s.LastPatternMask, s.ProgressLedger, finalTotal);
            updatedLedger = new Dictionary<string, ulong>(s.ProgressLedger, StringComparer.Ordinal);
        });

        lock (_lifecycleLock)
        {
            if (updatedLedger is not null && string.Equals(_persistedPatternMask, mask, StringComparison.Ordinal))
            {
                _progressLedger = updatedLedger;
                _persistedTotalChecked = finalTotal;
            }
        }
    }

    public SyncExportResult ExportSyncBundle(string outputPath, bool includeKeys, ReadOnlySpan<char> passphrase)
    {
        PersistTotalChecked();
        return SyncBundleService.Export(_stateStore, _vaultStore, outputPath, includeKeys, passphrase);
    }

    public SyncImportResult ImportSyncBundle(string bundlePath, ReadOnlySpan<char> passphrase)
    {
        SyncImportResult result = SyncBundleService.Import(_stateStore, _vaultStore, bundlePath, passphrase, out List<MatchedKeyRecord> imported);
        AppPersistedState latest = _stateStore.Load();
        int matchCount = _vaultStore.LoadMatches().Count;

        lock (_lifecycleLock)
        {
            if (string.IsNullOrEmpty(_persistedPatternMask) && !string.IsNullOrEmpty(latest.LastPatternMask))
            {
                _persistedPatternMask = latest.LastPatternMask;
            }

            if (string.Equals(_persistedPatternMask, latest.LastPatternMask, StringComparison.Ordinal))
            {
                SyncBundleService.EnsureLegacyLedgerSeeded(latest);
                _progressLedger = new Dictionary<string, ulong>(latest.ProgressLedger, StringComparer.Ordinal);
                bool sessionActive = _state is CoordinatorState.Calibrating or CoordinatorState.Running or CoordinatorState.Paused or CoordinatorState.Stopping;
                _persistedTotalChecked = sessionActive
                    ? SyncBundleService.SumLedgerExcluding(_progressLedger, _currentSessionId)
                    : Math.Max(latest.TotalCheckedCandidates, SyncBundleService.SumLedger(_progressLedger));
            }

            _totalMatchesCount = matchCount;
            _vaultIsFull = matchCount >= VaultStore.MaxStoredMatches;
        }

        foreach (MatchedKeyRecord rec in imported)
        {
            MatchFound?.Invoke(this, rec);
        }

        PublishTelemetry();
        return result;
    }

    private void ReconcileActualDeviceInfo(IGpuSearchDevice device)
    {
        bool changed = false;
        lock (_lifecycleLock)
        {
            var list = _devices.ToList();
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].DeviceKey, device.Info.DeviceKey, StringComparison.Ordinal))
                {
                    if (!string.Equals(list[i].Name, device.Info.Name, StringComparison.Ordinal) ||
                        !string.Equals(list[i].BackendName, device.Info.BackendName, StringComparison.Ordinal) ||
                        !string.Equals(list[i].KernelVersion, device.KernelVersion, StringComparison.Ordinal) ||
                        !string.Equals(list[i].DriverVersion, device.Info.DriverVersion, StringComparison.Ordinal) ||
                        !string.Equals(list[i].BackendDriverVersion, device.Info.BackendDriverVersion, StringComparison.Ordinal) ||
                        list[i].KernelConfiguration != device.Info.KernelConfiguration)
                    {
                        list[i] = list[i] with
                        {
                            Name = device.Info.Name,
                            BackendName = device.Info.BackendName,
                            KernelVersion = device.KernelVersion,
                            DriverVersion = device.Info.DriverVersion,
                            BackendDriverVersion = device.Info.BackendDriverVersion,
                            KernelConfiguration = device.Info.KernelConfiguration
                        };
                        _devices = list;
                        changed = true;
                    }
                    break;
                }
            }
        }

        if (changed)
        {
            PublishTelemetry();
        }
    }

    private string ExpectedKernelFor(GpuDeviceInfo device) =>
        _options.ExpectedKernelVersionOverride ?? device.KernelVersion;

    private CalibrationRecord? GetValidatedCalibrationLocked(GpuDeviceInfo device)
    {
        if (_activePattern is null)
        {
            return null;
        }

        string workload = CalibrationValidator.WorkloadIdentity(device, _activePattern);
        string key = CalibrationValidator.ProfileKey(device.DeviceKey, workload);
        return _calibrations.TryGetValue(key, out CalibrationRecord? record)
            && string.Equals(record.WorkloadIdentity, workload, StringComparison.Ordinal)
            && CalibrationValidator.IsValidForDevice(record, device, ExpectedKernelFor(device), requireFull: true)
            ? record
            : null;
    }

    private CalibrationRecord? GetValidatedDeviceCalibration(GpuDeviceInfo device)
    {
        lock (_lifecycleLock)
        {
            return GetValidatedCalibrationLocked(device);
        }
    }

    private double GetValidatedDeviceBaselineHps(GpuDeviceInfo device)
    {
        lock (_lifecycleLock)
        {
            return CalibrationValidator.GetBaselineHps(GetValidatedCalibrationLocked(device));
        }
    }

    private double GetStoredDevicePeakHps(GpuDeviceInfo device)
    {
        lock (_lifecycleLock)
        {
            return GetValidatedCalibrationLocked(device)?.PeakHashesPerSecond ?? 0.0;
        }
    }

    private WorkerRuntimeState GetOrCreateRuntimeState(string deviceKey)
    {
        lock (_lifecycleLock)
        {
            if (!_workerStates.TryGetValue(deviceKey, out WorkerRuntimeState? rt))
            {
                rt = new WorkerRuntimeState();
                _workerStates[deviceKey] = rt;
            }
            return rt;
        }
    }

    private static void ResetWorkerRuntime(WorkerRuntimeState rt)
    {
        Volatile.Write(ref rt.ActualHps, 0.0);
        Volatile.Write(ref rt.PowerWatts, 0.0);
        Volatile.Write(ref rt.PowerLimitWatts, 0.0);
        Volatile.Write(ref rt.HasPowerSensor, 0);
        Volatile.Write(ref rt.GpuUtilPercent, 0.0);
        Volatile.Write(ref rt.HasGpuUtilSensor, 0);
        Volatile.Write(ref rt.IsOverloadYielding, 0);
        Volatile.Write(ref rt.IsGpuContended, 0);
        Volatile.Write(ref rt.TemperatureCelsius, 0.0);
        Volatile.Write(ref rt.HasTemperatureSensor, 0);
        Volatile.Write(ref rt.IsThermalThrottled, 0);
        Volatile.Write(ref rt.IsThermalGuardActive, 0);
        rt.BatchSizer = null;
    }

    private void ResetTransientRates()
    {
        lock (_lifecycleLock)
        {
            foreach (WorkerRuntimeState rt in _workerStates.Values)
            {
                ResetWorkerRuntime(rt);
            }
        }
    }

    internal void PublishTelemetry(Func<CoordinatorTelemetry>? captureSnapshot = null)
    {
        CoordinatorTelemetry snap;
        lock (_lifecycleLock)
        {
            snap = captureSnapshot?.Invoke() ?? BuildTelemetrySnapshot();
            _latestTelemetry = snap;
        }
        TelemetryUpdated?.Invoke(this, snap);
    }

    private CoordinatorTelemetry BuildTelemetrySnapshot()
    {
        bool paused = IsCurrentlyPaused();
        PowerTier activeTier = SelectedTier;
        double totalActual = 0.0;
        long totalTarget = 0;
        double totalBaseline = 0.0;
        bool allFull = true;
        bool anyEnabled = false;
        int enabledCount = 0;
        int powerSensorCount = 0;
        double totalPowerWatts = 0.0;
        int utilSensorCount = 0;
        double totalUtilPercent = 0.0;
        bool anyYielding = false;
        bool anyContended = false;
        bool anyHighIdleFloor = false;
        bool anyTemp = false;
        double maxTempCelsius = 0.0;
        bool anyThermalThrottled = false;
        bool anyThermalGuard = false;

        bool isFullSpeed = (_state == CoordinatorState.Calibrating) || (activeTier == PowerTier.Max && !paused);
        ulong sessionChecked;
        SearchWorkMetrics sessionWork;
        ulong totalChecked;

        KeyIdPattern? activePattern;
        MilestoneKeyRecord? bestMilestone;
        bool ladderEnabled = _enableProgressiveLadder;
        SearchTimePrediction? timePrediction;

        var deviceSnaps = new List<GpuTelemetrySnapshot>(_devices.Count);
        lock (_lifecycleLock)
        {
            var enabledDevicesHash = new HashCode();
            activePattern = _activePattern;
            bestMilestone = Volatile.Read(ref _activeBestMilestone);
            foreach (GpuDeviceInfo dev in _devices)
            {
                bool enabled = _enabledDevices.TryGetValue(dev.DeviceKey, out bool en) && en;
                if (enabled)
                {
                    enabledDevicesHash.Add(dev.DeviceKey, StringComparer.Ordinal);
                }
                _workerStates.TryGetValue(dev.DeviceKey, out WorkerRuntimeState? rt);
                CalibrationRecord? cal = GetValidatedCalibrationLocked(dev);
                bool fullCal = cal is not null;
                double baseline = CalibrationValidator.GetBaselineHps(cal);
                double actual = rt is not null ? Volatile.Read(ref rt.ActualHps) : 0.0;
                double powerWatts = rt is not null ? Volatile.Read(ref rt.PowerWatts) : 0.0;
                double powerLimitWatts = rt is not null ? Volatile.Read(ref rt.PowerLimitWatts) : 0.0;
                bool hasPower = rt is not null && Volatile.Read(ref rt.HasPowerSensor) != 0 && powerWatts > 0.0;
                double gpuUtil = rt is not null ? Volatile.Read(ref rt.GpuUtilPercent) : 0.0;
                bool hasUtil = rt is not null && Volatile.Read(ref rt.HasGpuUtilSensor) != 0;
                bool isYielding = !paused && activeTier != PowerTier.Max && rt is not null && Volatile.Read(ref rt.IsOverloadYielding) != 0;
                bool isContended = !paused && rt is not null && Volatile.Read(ref rt.IsGpuContended) != 0;
                bool isHighIdleFloor = cal is not null && EfficiencyCurveSelector.HasHighIdlePowerFloor(cal);
                double tempCelsius = rt is not null ? Volatile.Read(ref rt.TemperatureCelsius) : 0.0;
                bool hasTemp = rt is not null && Volatile.Read(ref rt.HasTemperatureSensor) != 0 && tempCelsius > 0.0;
                bool isThermalThrottled = rt is not null && Volatile.Read(ref rt.IsThermalThrottled) != 0;
                bool isThermalGuardActive = !paused && rt is not null && Volatile.Read(ref rt.IsThermalGuardActive) != 0;

                RateDirective dir = enabled && !paused
                    ? RateControl.FromTier(activeTier, baseline, cal?.EfficiencyProfile)
                    : new RateDirective(RateMode.Paused, 0);
                long devTarget = dir.Mode == RateMode.Capped
                    ? dir.TargetHashesPerSecond
                    : (dir.Mode == RateMode.FullSpeed ? (long)Math.Round(baseline) : 0L);

                if (enabled)
                {
                    anyEnabled = true;
                    enabledCount++;
                    totalActual += actual;
                    totalBaseline += baseline;
                    totalTarget += devTarget;
                    if (!fullCal)
                    {
                        allFull = false;
                    }

                    if (hasPower)
                    {
                        powerSensorCount++;
                        totalPowerWatts += powerWatts;
                    }

                    if (hasUtil)
                    {
                        utilSensorCount++;
                        totalUtilPercent += gpuUtil;
                    }

                    if (isYielding)
                    {
                        anyYielding = true;
                    }

                    if (isContended)
                    {
                        anyContended = true;
                    }

                    if (isHighIdleFloor)
                    {
                        anyHighIdleFloor = true;
                    }

                    if (hasTemp)
                    {
                        anyTemp = true;
                        if (tempCelsius > maxTempCelsius)
                        {
                            maxTempCelsius = tempCelsius;
                        }
                    }

                    if (isThermalThrottled)
                    {
                        anyThermalThrottled = true;
                    }

                    if (isThermalGuardActive)
                    {
                        anyThermalGuard = true;
                    }
                }

                deviceSnaps.Add(new GpuTelemetrySnapshot(
                    DeviceKey: dev.DeviceKey,
                    Name: dev.Name,
                    BackendName: dev.BackendName,
                    IsDiscrete: dev.IsDiscrete,
                    IsEnabled: enabled,
                    ActualHps: actual,
                    TargetHps: devTarget,
                    BaselineHps: baseline,
                    IsFullCalibrated: fullCal,
                    Error: rt?.Error)
                {
                    LastBatchWallMilliseconds = rt?.BatchSizer?.LastDispatchWallMilliseconds ?? 0.0,
                    PowerWatts = powerWatts,
                    PowerLimitWatts = powerLimitWatts,
                    HasPowerSensor = hasPower,
                    GpuUtilPercent = gpuUtil,
                    HasGpuUtilSensor = hasUtil,
                    IsOverloadYielding = isYielding,
                    IsGpuContended = isContended,
                    IsHighIdlePowerFloor = isHighIdleFloor,
                    HasTemperatureSensor = hasTemp,
                    TemperatureCelsius = tempCelsius,
                    IsThermalThrottled = isThermalThrottled,
                    IsThermalGuardActive = isThermalGuardActive
                });
            }

            sessionChecked = (ulong)Math.Max(0L, Interlocked.Read(ref _sessionChecked));
            totalChecked = _persistedTotalChecked + sessionChecked;
            sessionWork = _sessionWork;

            double nowSeconds = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
            timePrediction = _timePredictor.Update(
                nowSeconds: nowSeconds,
                state: _state,
                tier: activeTier,
                rateEpoch: Volatile.Read(ref _rateEpoch),
                pattern: activePattern,
                enabledDevicesFingerprint: enabledDevicesHash.ToHashCode(),
                totalActualHps: totalActual,
                totalChecked: totalChecked,
                isOverloadYielding: anyYielding);
        }

        double probability = activePattern?.ComputeCumulativeProbability(totalChecked) ?? 0.0;

        // Compute ETA strictly from live measured speed while active (no speculative estimates).
        TimeSpan? eta = timePrediction?.MeanWait
            ?? (_state is CoordinatorState.Running or CoordinatorState.Calibrating && totalActual > 0.0
                ? activePattern?.EstimateMeanWait(totalActual)
                : null);

        bool allEnabledHavePower = enabledCount > 0 && powerSensorCount == enabledCount && totalPowerWatts > 0.0;
        bool anyEnabledHasUtil = utilSensorCount > 0;
        double aggregateUtil = anyEnabledHasUtil ? Math.Clamp(totalUtilPercent / utilSensorCount, 0.0, 100.0) : 0.0;

        return new CoordinatorTelemetry(
            State: _state,
            CalibrationRemainingSeconds: Volatile.Read(ref _calibrationRemainingSeconds),
            TotalActualHps: totalActual,
            TotalTargetHps: totalTarget,
            IsFullSpeed: isFullSpeed,
            TotalBaselineHps: totalBaseline,
            AllEnabledFullyCalibrated: anyEnabled && allFull,
            SessionChecked: sessionChecked,
            TotalChecked: totalChecked,
            TotalMatchesCount: Volatile.Read(ref _totalMatchesCount),
            CumulativeProbability: probability,
            EstimatedMeanWait: eta,
            ErrorMessage: _errorMessage,
            Devices: deviceSnaps)
        {
            SessionWork = sessionWork,
            VaultIsFull = _vaultIsFull,
            Failure = _searchFailure,
            ActiveTier = activeTier,
            TotalPowerWatts = allEnabledHavePower ? totalPowerWatts : 0.0,
            HasPowerSensor = allEnabledHavePower,
            AggregateGpuUtilPercent = aggregateUtil,
            HasGpuUtilSensor = anyEnabledHasUtil,
            IsOverloadYielding = anyYielding,
            IsGpuContended = anyContended,
            HasHighIdlePowerFloor = anyHighIdleFloor,
            HasTemperatureSensor = anyTemp,
            MaxTemperatureCelsius = anyTemp ? maxTempCelsius : 0.0,
            IsThermalThrottled = anyThermalThrottled,
            IsThermalGuardActive = anyThermalGuard,
            MaxGpuTemperatureLimitCelsius = MaxGpuTemperatureCelsius,
            IsLadderEnabled = ladderEnabled,
            IsLadderActiveForPattern = ladderEnabled && LadderEvaluator.IsEligible(activePattern),
            ActiveBestMilestone = bestMilestone,
            TimePrediction = timePrediction
        };
    }

    private sealed class WorkerRuntimeState
    {
        public double ActualHps;
        public double PowerWatts;
        public double PowerLimitWatts;
        public int HasPowerSensor;
        public double GpuUtilPercent;
        public int HasGpuUtilSensor;
        public int IsOverloadYielding;
        public int IsGpuContended;
        public double TemperatureCelsius;
        public int HasTemperatureSensor;
        public int IsThermalThrottled;
        public int IsThermalGuardActive;
        public volatile AdaptiveBatchSizer? BatchSizer;
        public string? Error;
    }
}
