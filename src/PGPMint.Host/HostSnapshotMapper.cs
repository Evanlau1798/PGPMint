using PGPMint.Core;
using PGPMint.Core.Search;
using PGPMint.Core.Storage;

namespace PGPMint.Host;

internal static class HostSnapshotMapper
{
    public const int ProtocolVersionNumber = 1;

    public static HostStatusSnapshot BuildStatus(
        string directoryPath,
        AppPersistedState state,
        bool supportsAutomaticUnlock,
        string vaultMode,
        MultiGpuCoordinator? coordinator,
        VaultStore? vault,
        IReadOnlyList<string> gpuDiagnostics,
        CoordinatorOptions? coordinatorOptions)
    {
        bool hasAutomatic = AutomaticVault.IsAutomatic(directoryPath);
        bool hasLegacy = File.Exists(Path.Combine(directoryPath, "vault.key.json")) ||
                         File.Exists(Path.Combine(directoryPath, "hits.vault.json"));

        HostTelemetryDto? telemetryDto = null;
        IReadOnlyList<HostDeviceDto> devices = [];
        IReadOnlyList<HostMatchDto> matches = [];
        IReadOnlyList<HostMilestoneDto> milestones = [];
        bool needsCal = false;
        double fullCalSeconds = coordinatorOptions?.FullCalibrationDuration.TotalSeconds ?? 30.0;

        if (coordinator is not null)
        {
            CoordinatorTelemetry latest = coordinator.LatestTelemetry;
            telemetryDto = MapTelemetry(coordinator, latest);
            devices = telemetryDto.Devices;
            needsCal = coordinator.NeedsFullCalibration();
            fullCalSeconds = coordinator.FullCalibrationDurationSeconds;
            if (vault is not null)
            {
                try { matches = vault.LoadMatches().Select(MapMatch).ToArray(); }
                catch { matches = []; }
            }

            try { milestones = coordinator.LoadMilestones().Select(MapMilestone).ToArray(); }
            catch { milestones = []; }
        }

        string appVersion = AppVersion.Current;
        PowerTier effectiveTier = coordinator?.SelectedTier ?? state.PowerTier ?? PowerTier.Max;
        string targetRaw = state.TargetInput ?? string.Empty;
        KeyIdPattern.TryParse(targetRaw, out KeyIdPattern? parsedPattern, out _);
        var settingsDto = new HostSettingsDto(
            HasCompletedSetup: state.HasCompletedSetup,
            TargetInput: targetRaw,
            Language: string.IsNullOrWhiteSpace(state.Language) ? "auto" : state.Language,
            AutoPauseOnHit: coordinator?.AutoPauseOnHit ?? state.AutoPauseOnHit,
            MinimizeToTrayOnClose: state.MinimizeToTrayOnClose,
            PowerTier: effectiveTier.ToString())
        {
            MaxGpuTemperatureCelsius = coordinator?.MaxGpuTemperatureCelsius ?? state.MaxGpuTemperatureCelsius,
            MinCreationTimestamp = coordinator?.MinCreationTimestamp ?? state.MinCreationTimestamp,
            MaxCreationTimestamp = coordinator?.MaxCreationTimestamp ?? state.MaxCreationTimestamp,
            MatchAnywhereInKeyId = parsedPattern?.MatchAnywhereInKeyId ?? false,
            FormattedTargetPreview = parsedPattern?.FormattedDisplay,
            EffectiveRuleCount = parsedPattern?.EffectiveRuleCount ?? 1,
            EnableProgressiveLadder = coordinator?.EnableProgressiveLadder ?? state.EnableProgressiveLadder,
            StructureMode = (parsedPattern?.PrimaryStructureMode ?? KeyIdStructureMode.None).ToString(),
            HasExtendedPredicates = parsedPattern?.HasExtendedPredicates ?? false,
            IsLadderEligible = LadderEvaluator.IsEligible(parsedPattern),
            CheckForUpdatesOnStartup = state.CheckForUpdatesOnStartup
        };

        return new HostStatusSnapshot(
            ProtocolVersion: ProtocolVersionNumber,
            AppVersion: appVersion,
            DataDirectory: directoryPath,
            IsUnlocked: coordinator is not null,
            SupportsAutomaticUnlock: supportsAutomaticUnlock,
            HasAutomaticMetadata: hasAutomatic,
            HasLegacyVault: hasLegacy,
            VaultMode: vaultMode,
            Settings: settingsDto,
            Devices: devices,
            GpuDiagnostics: gpuDiagnostics,
            Telemetry: telemetryDto,
            Matches: matches,
            NeedsFullCalibration: needsCal,
            FullCalibrationDurationSeconds: fullCalSeconds)
        {
            Milestones = milestones
        };
    }

    public static HostTelemetryDto MapTelemetry(MultiGpuCoordinator coordinator, CoordinatorTelemetry t)
    {
        var driverLookup = coordinator.Devices.ToDictionary(d => d.DeviceKey, d => d.DriverVersion, StringComparer.Ordinal);
        HostDeviceDto[] devices = t.Devices.Select(d => new HostDeviceDto(
            DeviceKey: d.DeviceKey,
            Name: d.Name,
            BackendName: d.BackendName,
            DriverVersion: driverLookup.GetValueOrDefault(d.DeviceKey, string.Empty),
            IsDiscrete: d.IsDiscrete,
            IsEnabled: d.IsEnabled,
            ActualHps: d.ActualHps,
            TargetHps: d.TargetHps,
            BaselineHps: d.BaselineHps,
            IsFullCalibrated: d.IsFullCalibrated,
            Error: d.Error)
        {
            PowerWatts = d.PowerWatts,
            HasPowerSensor = d.HasPowerSensor,
            TemperatureCelsius = d.TemperatureCelsius,
            HasTemperatureSensor = d.HasTemperatureSensor,
            IsThermalThrottled = d.IsThermalThrottled,
            IsThermalGuardActive = d.IsThermalGuardActive
        }).ToArray();

        double? etaSeconds = ToSafeWaitSeconds(t.EstimatedMeanWait);
        HostTimePredictionDto? predictionDto = t.TimePrediction is { } pred
            ? new HostTimePredictionDto(
                EffectiveHps: pred.EffectiveHps,
                NextMilestoneProbability: pred.NextMilestoneProbability,
                RemainingToMilestoneSeconds: ToSafeWaitSeconds(pred.RemainingToMilestone),
                DisplayWaitSeconds: ToSafeWaitSeconds(pred.DisplayWait),
                MedianWaitSeconds: ToSafeWaitSeconds(pred.MedianWait),
                MeanWaitSeconds: ToSafeWaitSeconds(pred.MeanWait),
                P90WaitSeconds: ToSafeWaitSeconds(pred.P90Wait),
                P99WaitSeconds: ToSafeWaitSeconds(pred.P99Wait))
            : null;

        return new HostTelemetryDto(
            State: t.State.ToString(),
            CalibrationRemainingSeconds: t.CalibrationRemainingSeconds,
            FullCalibrationDurationSeconds: coordinator.FullCalibrationDurationSeconds,
            TotalActualHps: t.TotalActualHps,
            TotalTargetHps: t.TotalTargetHps,
            IsFullSpeed: t.IsFullSpeed,
            TotalBaselineHps: t.TotalBaselineHps,
            AllEnabledFullyCalibrated: t.AllEnabledFullyCalibrated,
            SessionChecked: t.SessionChecked,
            TotalChecked: t.TotalChecked,
            TotalMatchesCount: t.TotalMatchesCount,
            CumulativeProbability: t.CumulativeProbability,
            EstimatedMeanWaitSeconds: etaSeconds,
            ErrorMessage: t.ErrorMessage,
            VaultIsFull: t.VaultIsFull,
            Failure: t.Failure.ToString(),
            ActiveTier: t.ActiveTier.ToString(),
            TotalPowerWatts: t.TotalPowerWatts,
            HasPowerSensor: t.HasPowerSensor,
            AggregateGpuUtilPercent: t.AggregateGpuUtilPercent,
            HasGpuUtilSensor: t.HasGpuUtilSensor,
            IsOverloadYielding: t.IsOverloadYielding,
            IsGpuContended: t.IsGpuContended,
            VerifiedHits: t.SessionWork.VerifiedHits,
            SavedKeys: t.SessionWork.SavedKeys,
            Devices: devices)
        {
            HasTemperatureSensor = t.HasTemperatureSensor,
            MaxTemperatureCelsius = t.MaxTemperatureCelsius,
            IsThermalThrottled = t.IsThermalThrottled,
            IsThermalGuardActive = t.IsThermalGuardActive,
            MaxGpuTemperatureLimitCelsius = t.MaxGpuTemperatureLimitCelsius,
            IsLadderEnabled = t.IsLadderEnabled,
            IsLadderActiveForPattern = t.IsLadderActiveForPattern,
            ActiveBestMilestone = t.ActiveBestMilestone is { } best ? MapMilestone(best) : null,
            TimePrediction = predictionDto
        };
    }

    private static double? ToSafeWaitSeconds(TimeSpan? wait) =>
        wait is { } value
            ? (value == TimeSpan.MaxValue ? 365.25 * 86400.0 * 1_000_000.0 : value.TotalSeconds)
            : null;

    public static HostMatchDto MapMatch(MatchedKeyRecord record) => new(
        Id: record.Id,
        Fingerprint: record.Fingerprint,
        KeyId: record.KeyId,
        FormattedKeyId: FormattingHelpers.FormatKeyIdSpaced(record.KeyId),
        CreationTimestamp: record.CreationTimestamp,
        MatchedPattern: record.MatchedPattern,
        DeviceName: record.DeviceName,
        FoundAtUtc: record.FoundAtUtc,
        PublicKeyHex: record.PublicKeyHex);

    public static HostMilestoneDto MapMilestone(MilestoneKeyRecord record) => new(
        Id: record.Id,
        TargetPatternMask: record.TargetPatternMask,
        MatchedHexLength: record.MatchedHexLength,
        TargetHexLength: record.TargetHexLength,
        Fingerprint: record.Fingerprint,
        KeyId: record.KeyId,
        FormattedKeyId: FormattingHelpers.FormatKeyIdSpaced(record.KeyId),
        CreationTimestamp: record.CreationTimestamp,
        MatchedRuleMask: record.MatchedRuleMask,
        DeviceName: record.DeviceName,
        FoundAtUtc: record.FoundAtUtc,
        PublicKeyHex: record.PublicKeyHex);
}
