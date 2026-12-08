using System.Text.Json;
using System.Text.Json.Serialization;
using PGPMint.Core.Search;
using PGPMint.Core.Storage;

namespace PGPMint.Host;

public sealed record HostRequest(string? Id, string Method, JsonElement? Params = null);

public sealed record HostResponse(
    string Type,
    string? Id,
    bool Ok,
    object? Result = null,
    string? ErrorCode = null,
    string? Error = null);

public sealed record HostEvent(string Type, string Event, object Payload);

public sealed record HostSettingsDto(
    bool HasCompletedSetup,
    string TargetInput,
    string Language,
    bool AutoPauseOnHit,
    bool MinimizeToTrayOnClose,
    string PowerTier)
{
    public int? MaxGpuTemperatureCelsius { get; init; }
    public uint? MinCreationTimestamp { get; init; }
    public uint? MaxCreationTimestamp { get; init; }
    public bool MatchAnywhereInKeyId { get; init; }
    public string? FormattedTargetPreview { get; init; }
    public int EffectiveRuleCount { get; init; } = 1;
    public bool EnableProgressiveLadder { get; init; }
    public string StructureMode { get; init; } = "None";
    public bool HasExtendedPredicates { get; init; }
    public bool IsLadderEligible { get; init; }
    public bool CheckForUpdatesOnStartup { get; init; } = true;
}

public sealed record HostDeviceDto(
    string DeviceKey,
    string Name,
    string BackendName,
    string DriverVersion,
    bool IsDiscrete,
    bool IsEnabled,
    double ActualHps,
    long TargetHps,
    double BaselineHps,
    bool IsFullCalibrated,
    string? Error)
{
    public double PowerWatts { get; init; }
    public bool HasPowerSensor { get; init; }
    public double TemperatureCelsius { get; init; }
    public bool HasTemperatureSensor { get; init; }
    public bool IsThermalThrottled { get; init; }
    public bool IsThermalGuardActive { get; init; }
}

public sealed record HostTelemetryDto(
    string State,
    double CalibrationRemainingSeconds,
    double FullCalibrationDurationSeconds,
    double TotalActualHps,
    long TotalTargetHps,
    bool IsFullSpeed,
    double TotalBaselineHps,
    bool AllEnabledFullyCalibrated,
    ulong SessionChecked,
    ulong TotalChecked,
    int TotalMatchesCount,
    double CumulativeProbability,
    double? EstimatedMeanWaitSeconds,
    string? ErrorMessage,
    bool VaultIsFull,
    string Failure,
    string ActiveTier,
    double TotalPowerWatts,
    bool HasPowerSensor,
    double AggregateGpuUtilPercent,
    bool HasGpuUtilSensor,
    bool IsOverloadYielding,
    bool IsGpuContended,
    long VerifiedHits,
    long SavedKeys,
    IReadOnlyList<HostDeviceDto> Devices)
{
    public bool HasTemperatureSensor { get; init; }
    public double MaxTemperatureCelsius { get; init; }
    public bool IsThermalThrottled { get; init; }
    public bool IsThermalGuardActive { get; init; }
    public int? MaxGpuTemperatureLimitCelsius { get; init; }
    public bool IsLadderEnabled { get; init; }
    public bool IsLadderActiveForPattern { get; init; }
    public HostMilestoneDto? ActiveBestMilestone { get; init; }
    public HostTimePredictionDto? TimePrediction { get; init; }
}

public sealed record HostTimePredictionDto(
    double EffectiveHps,
    double? NextMilestoneProbability,
    double? RemainingToMilestoneSeconds,
    double? DisplayWaitSeconds,
    double? MedianWaitSeconds,
    double? MeanWaitSeconds,
    double? P90WaitSeconds,
    double? P99WaitSeconds);

public sealed record HostMatchDto(
    string Id,
    string Fingerprint,
    string KeyId,
    string FormattedKeyId,
    uint CreationTimestamp,
    string MatchedPattern,
    string DeviceName,
    DateTimeOffset FoundAtUtc,
    string PublicKeyHex);

public sealed record HostMilestoneDto(
    string Id,
    string TargetPatternMask,
    int MatchedHexLength,
    int TargetHexLength,
    string Fingerprint,
    string KeyId,
    string FormattedKeyId,
    uint CreationTimestamp,
    string MatchedRuleMask,
    string DeviceName,
    DateTimeOffset FoundAtUtc,
    string PublicKeyHex);

public sealed record HostStatusSnapshot(
    int ProtocolVersion,
    string AppVersion,
    string DataDirectory,
    bool IsUnlocked,
    bool SupportsAutomaticUnlock,
    bool HasAutomaticMetadata,
    bool HasLegacyVault,
    string VaultMode,
    HostSettingsDto Settings,
    IReadOnlyList<HostDeviceDto> Devices,
    IReadOnlyList<string> GpuDiagnostics,
    HostTelemetryDto? Telemetry,
    IReadOnlyList<HostMatchDto> Matches,
    bool NeedsFullCalibration,
    double FullCalibrationDurationSeconds)
{
    public IReadOnlyList<HostMilestoneDto> Milestones { get; init; } = [];
}

public sealed record UnlockAutomaticResult(bool Unlocked, HostStatusSnapshot Status);

public sealed record DeleteMatchResult(bool Deleted, HostStatusSnapshot Status);

public sealed record ClearMatchesResult(int Removed, HostStatusSnapshot Status);

public sealed record DeleteMilestoneResult(bool Deleted, HostStatusSnapshot Status);

public sealed record ClearMilestonesResult(int Removed, HostStatusSnapshot Status);

public sealed record CheckForUpdatesParams(string? CurrentVersion = null);

public sealed record HostUpdateCheckDto(
    string Status,
    string CurrentVersion,
    string? LatestVersion,
    string? ReleaseUrl,
    string? ErrorMessage);

public sealed record ExportMatchResult(string PrivatePath, string PublicPath);

public sealed record UnlockPasswordParams(string? Password);

public sealed record ApplySettingsParams(
    string? TargetInput = null,
    string? Language = null,
    bool? AutoPauseOnHit = null,
    bool? MinimizeToTrayOnClose = null,
    bool? HasCompletedSetup = null,
    int? MaxGpuTemperatureCelsius = null,
    uint? MinCreationTimestamp = null,
    uint? MaxCreationTimestamp = null,
    bool? ClearTimestampRange = null,
    bool? MatchAnywhereInKeyId = null,
    bool? EnableProgressiveLadder = null,
    string? StructureMode = null,
    bool? CheckForUpdatesOnStartup = null);

public sealed record SetPowerTierParams(string? Tier);

public sealed record SetDeviceEnabledParams(string? DeviceKey, bool Enabled);

public sealed record TargetParams(string? TargetInput = null, bool? MatchAnywhereInKeyId = null, string? StructureMode = null);

public sealed record RecordIdParams(string? RecordId);

public sealed record ExportMatchParams(
    string? RecordId,
    string? Uid,
    string? Email,
    string? Passphrase,
    string? PrivatePath,
    string? PublicPath,
    bool IncludeEncryptionSubkey = true,
    long? ExpiresAtUnix = null);

public sealed record InspectSyncBundleParams(string? BundlePath);

public sealed record ExportSyncBundleParams(
    string? OutputPath,
    bool IncludeKeys = true,
    string? Passphrase = null);

public sealed record ImportSyncBundleParams(
    string? BundlePath,
    string? Passphrase = null);

public sealed record SyncInspectResultDto(
    int Version,
    DateTimeOffset CreatedAtUtc,
    string PatternMask,
    string TargetInput,
    ulong TotalCheckedCandidates,
    bool HasEncryptedKeys,
    int KeyCount);

public sealed record SyncExportResultDto(
    string FilePath,
    string PatternMask,
    ulong TotalCheckedCandidates,
    int ExportedKeysCount,
    bool HasEncryptedKeys);

public sealed record SyncImportResultDto(
    string PatternMask,
    ulong AddedCandidates,
    ulong NewTotalCheckedCandidates,
    int ImportedKeysCount,
    int SkippedDuplicateKeysCount,
    bool PatternMismatchSkippedProgress,
    HostStatusSnapshot Status);

public sealed record CurveTargetParams(IReadOnlyList<string>? DeviceKeys = null, bool UiIsolated = true);

public sealed record CurveOffenderDto(int Pid, string ProcessName, double EngineUtilPercent, ulong VramMiB, string EngineKind);

public sealed record CurveContentionDto(
    bool IsContended,
    double OtherGpuUtilPercent,
    IReadOnlyList<CurveOffenderDto> Offenders,
    IReadOnlyList<string> Warnings);

public sealed record CurveProgressDto(
    string Phase,
    int StepIndex,
    int TotalSteps,
    double OverallFraction,
    string StatusMessage);

public sealed record CurveCompletedDto(
    bool Succeeded,
    bool Cancelled,
    bool AbortedByContention,
    string? OffenderSummary,
    string? ErrorMessage,
    string? SavedJsonPath,
    string? GpuModel,
    int GpuCount,
    double FullGhps,
    double FullPowerW,
    double FullMhpw,
    double StabilityMeanGhps,
    double StabilityCvPercent,
    string? ContentSha256);

public sealed record CurveDeviceAuthDto(
    string UserCode,
    string VerificationUri,
    string DeviceCode,
    int ExpiresInSeconds,
    int IntervalSeconds);

public sealed record SubmitCurveParams(
    string? SavedJsonPath,
    string? Track,
    string? DeviceCode = null,
    int? ExpiresInSeconds = null,
    int? IntervalSeconds = null);

public sealed record CurveSubmitResultDto(
    string PullRequestUrl,
    string SubmissionPath,
    string? SignedCommitSha = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(HostRequest))]
[JsonSerializable(typeof(HostResponse))]
[JsonSerializable(typeof(HostEvent))]
[JsonSerializable(typeof(HostStatusSnapshot))]
[JsonSerializable(typeof(UnlockAutomaticResult))]
[JsonSerializable(typeof(DeleteMatchResult))]
[JsonSerializable(typeof(ClearMatchesResult))]
[JsonSerializable(typeof(DeleteMilestoneResult))]
[JsonSerializable(typeof(ClearMilestonesResult))]
[JsonSerializable(typeof(CheckForUpdatesParams))]
[JsonSerializable(typeof(HostUpdateCheckDto))]
[JsonSerializable(typeof(ExportMatchResult))]
[JsonSerializable(typeof(HostTelemetryDto))]
[JsonSerializable(typeof(HostMatchDto))]
[JsonSerializable(typeof(HostMilestoneDto))]
[JsonSerializable(typeof(UnlockPasswordParams))]
[JsonSerializable(typeof(ApplySettingsParams))]
[JsonSerializable(typeof(SetPowerTierParams))]
[JsonSerializable(typeof(SetDeviceEnabledParams))]
[JsonSerializable(typeof(TargetParams))]
[JsonSerializable(typeof(RecordIdParams))]
[JsonSerializable(typeof(ExportMatchParams))]
[JsonSerializable(typeof(InspectSyncBundleParams))]
[JsonSerializable(typeof(ExportSyncBundleParams))]
[JsonSerializable(typeof(ImportSyncBundleParams))]
[JsonSerializable(typeof(SyncInspectResultDto))]
[JsonSerializable(typeof(SyncExportResultDto))]
[JsonSerializable(typeof(SyncImportResultDto))]
[JsonSerializable(typeof(CurveTargetParams))]
[JsonSerializable(typeof(CurveOffenderDto))]
[JsonSerializable(typeof(CurveContentionDto))]
[JsonSerializable(typeof(CurveProgressDto))]
[JsonSerializable(typeof(CurveCompletedDto))]
[JsonSerializable(typeof(CurveDeviceAuthDto))]
[JsonSerializable(typeof(SubmitCurveParams))]
[JsonSerializable(typeof(CurveSubmitResultDto))]
public sealed partial class HostJsonContext : JsonSerializerContext;
