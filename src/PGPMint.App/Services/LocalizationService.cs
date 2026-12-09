using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using PGPMint.Core.Search;

namespace PGPMint.App.Services;

[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
public sealed partial class LanguageOption : ObservableObject
{
    public string Code { get; }

    [ObservableProperty]
    private string _displayName;

    public LanguageOption(string code, string displayName)
    {
        Code = code;
        _displayName = displayName;
    }
}

internal sealed class LocaleJsonSchema
{
    public LocaleMetaSchema? _meta { get; set; }
    public Dictionary<string, string>? strings { get; set; }
}

internal sealed class LocaleMetaSchema
{
    public string? code { get; set; }
    public string? nativeName { get; set; }
}

[JsonSerializable(typeof(LocaleJsonSchema))]
internal sealed partial class LocaleJsonContext : JsonSerializerContext
{
}

public sealed class LocalizationService : ObservableObject
{
    public const string AutoLanguageCode = "auto";
    private const string DefaultFallbackCode = "en-US";

    private sealed class LocaleBundle
    {
        public string Code { get; init; } = string.Empty;
        public string NativeName { get; set; } = string.Empty;
        public Dictionary<string, string> Strings { get; init; } = new(StringComparer.Ordinal);
    }

    private readonly Dictionary<string, LocaleBundle> _bundles = new(StringComparer.OrdinalIgnoreCase);
    private string _activeCode = DefaultFallbackCode;
    private string _settingValue = AutoLanguageCode;

    public string SettingValue => _settingValue;
    public string ActiveLanguageCode => _activeCode;
    public bool IsChinese => _activeCode.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public LocalizationService(string? externalStringsDirectory = null)
    {
        LoadEmbeddedBundles();

        if (!string.IsNullOrWhiteSpace(externalStringsDirectory))
        {
            LoadExternalBundles(externalStringsDirectory);
        }
        else
        {
            string baseStringsDir = Path.Combine(AppContext.BaseDirectory, "Strings");
            LoadExternalBundles(baseStringsDir);

            // In single-file self-extracting builds, AppContext.BaseDirectory points to the extraction cache.
            // Also probe next to the actual executable so users can drop custom Strings/*.json side-by-side.
            string? exeDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (!string.IsNullOrWhiteSpace(exeDir))
            {
                string exeStringsDir = Path.Combine(exeDir, "Strings");
                if (!string.Equals(
                    Path.GetFullPath(exeStringsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    Path.GetFullPath(baseStringsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
                {
                    LoadExternalBundles(exeStringsDir);
                }
            }
        }

        ApplySetting(AutoLanguageCode);
    }

    public IReadOnlyList<LanguageOption> GetLanguageOptions()
    {
        var list = new List<LanguageOption>
        {
            new(AutoLanguageCode, Get("LanguageAuto"))
        };

        foreach (LocaleBundle bundle in _bundles.Values
            .OrderBy(b => LocaleResolver.GetSortRank(b.Code))
            .ThenBy(b => b.Code, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(new LanguageOption(bundle.Code, bundle.NativeName));
        }

        return list;
    }

    public EtaFormatStrings EtaFormats => new(
        LessThanTenthSec: Get("EtaLessThanTenthSec"),
        SecondsFormat: Get("EtaSecondsFormat"),
        MinutesFormat: Get("EtaMinutesFormat"),
        HoursFormat: Get("EtaHoursFormat"),
        DaysFormat: Get("EtaDaysFormat"),
        YearsFormat: Get("EtaYearsFormat"),
        KiloYearsFormat: Get("EtaKiloYearsFormat"),
        OverMillionYears: Get("EtaOverMillionYears"));

    public EtaTooltipStrings EtaTooltips => new(
        MilestoneFormat: Get("EtaTooltipMilestoneFormat"),
        MeanFallbackFormat: Get("EtaTooltipMeanFallbackFormat"),
        MedianFormat: Get("EtaTooltipMedianFormat"),
        MeanFormat: Get("EtaTooltipMeanFormat"),
        P90Format: Get("EtaTooltipP90Format"),
        P99Format: Get("EtaTooltipP99Format"),
        EffectiveRateFormat: Get("EtaTooltipEffectiveRateFormat"),
        MemorylessNote: Get("EtaTooltipMemorylessNote"));

    public void ApplySetting(string? setting)
    {
        string normalized = string.IsNullOrWhiteSpace(setting) ? AutoLanguageCode : setting.Trim();
        if (!string.Equals(normalized, AutoLanguageCode, StringComparison.OrdinalIgnoreCase) &&
            !_bundles.ContainsKey(normalized))
        {
            normalized = AutoLanguageCode;
        }

        bool isAuto = string.Equals(normalized, AutoLanguageCode, StringComparison.OrdinalIgnoreCase);
        _settingValue = isAuto ? AutoLanguageCode : _bundles[normalized].Code;
        _activeCode = isAuto ? ResolveSystemLocale() : _bundles[normalized].Code;

        OnPropertyChanged(string.Empty);
    }

    private string ResolveSystemLocale() =>
        LocaleResolver.ResolveSystemLocale(CultureInfo.CurrentUICulture.Name, _bundles.Keys, DefaultFallbackCode);

    private void LoadEmbeddedBundles()
    {
        Assembly asm = typeof(LocalizationService).Assembly;
        foreach (string resName in asm.GetManifestResourceNames())
        {
            if (!resName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                !resName.Contains(".Strings.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                using Stream? stream = asm.GetManifestResourceStream(resName);
                if (stream is null) continue;
                using var reader = new StreamReader(stream);
                RegisterBundleFromJson(reader.ReadToEnd());
            }
            catch
            {
                // Ignore malformed embedded bundle
            }
        }
    }

    private void LoadExternalBundles(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        try
        {
            foreach (string file in Directory.GetFiles(directory, "*.json"))
            {
                try
                {
                    RegisterBundleFromJson(File.ReadAllText(file));
                }
                catch
                {
                    // Skip malformed external locale file without crashing app
                }
            }
        }
        catch
        {
            // Ignore filesystem enumeration errors
        }
    }

    private void RegisterBundleFromJson(string json)
    {
        LocaleJsonSchema? parsed = JsonSerializer.Deserialize(json, LocaleJsonContext.Default.LocaleJsonSchema);
        if (parsed?._meta is null ||
            string.IsNullOrWhiteSpace(parsed._meta.code) ||
            parsed.strings is null)
        {
            return;
        }

        string code = parsed._meta.code.Trim();
        if (string.Equals(code, AutoLanguageCode, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string nativeName = string.IsNullOrWhiteSpace(parsed._meta.nativeName)
            ? code
            : parsed._meta.nativeName.Trim();

        if (_bundles.TryGetValue(code, out LocaleBundle? existing))
        {
            existing.NativeName = nativeName;
            foreach (KeyValuePair<string, string> kv in parsed.strings)
            {
                if (!string.IsNullOrEmpty(kv.Key) && !string.IsNullOrEmpty(kv.Value))
                {
                    existing.Strings[kv.Key] = kv.Value;
                }
            }
            return;
        }

        var cleanStrings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in parsed.strings)
        {
            if (!string.IsNullOrEmpty(kv.Key) && !string.IsNullOrEmpty(kv.Value))
            {
                cleanStrings[kv.Key] = kv.Value;
            }
        }

        _bundles[code] = new LocaleBundle
        {
            Code = code,
            NativeName = nativeName,
            Strings = cleanStrings
        };
    }

    public string Get(string key)
    {
        if (_bundles.TryGetValue(_activeCode, out LocaleBundle? active) &&
            active.Strings.TryGetValue(key, out string? value) &&
            !string.IsNullOrEmpty(value))
        {
            return value;
        }

        if (_bundles.TryGetValue(DefaultFallbackCode, out LocaleBundle? fallback) &&
            fallback.Strings.TryGetValue(key, out string? fbValue) &&
            !string.IsNullOrEmpty(fbValue))
        {
            return fbValue;
        }

        return key;
    }

    private string SafeFormat(string key, params object[] args)
    {
        string template = Get(key);
        try
        {
            return string.Format(CultureInfo.InvariantCulture, template, args);
        }
        catch (FormatException)
        {
            if (_bundles.TryGetValue(DefaultFallbackCode, out LocaleBundle? fallback) &&
                fallback.Strings.TryGetValue(key, out string? fbTemplate) &&
                !string.IsNullOrEmpty(fbTemplate))
            {
                try
                {
                    return string.Format(CultureInfo.InvariantCulture, fbTemplate, args);
                }
                catch (FormatException)
                {
                    // Fall through to raw template
                }
            }

            return template;
        }
    }

    public string GetKeyIdValidationMessage(KeyIdValidationError error) => error switch
    {
        KeyIdValidationError.InvalidCharacters => Get("ValidationInvalidChars"),
        KeyIdValidationError.TooLong => Get("ValidationTooLong"),
        KeyIdValidationError.TooManyRules => Get("ValidationTooManyRules"),
        _ => string.Empty
    };

    public string FormatHudMeasuring(int remainingSeconds) =>
        SafeFormat("HudMeasuringFormat", Math.Max(0, remainingSeconds));

    public string FormatClearAllConfirm(int count) =>
        SafeFormat("ClearAllConfirmFormat", count);

    public string FormatSingleHashProbability(string detail) =>
        SafeFormat("SingleHashProbabilityFormat", detail);

    public string FormatTraySpeedupMeasured(int percent) =>
        SafeFormat("TraySpeedupMeasuredFormat", Math.Max(1, percent));

    public string FormatPowerTooltip(string wattsText, string efficiencyText) =>
        SafeFormat("PowerTooltipFormat", wattsText, efficiencyText);

    public string FormatGpuLoadTooltip(int percent) =>
        SafeFormat("GpuLoadTooltipFormat", Math.Clamp(percent, 0, 100));

    public string FormatSyncExportSuccess(int exportedKeys) =>
        SafeFormat("SyncExportSuccessFormat", exportedKeys);

    public string FormatSyncImportSuccess(ulong addedCandidates, int importedKeys) =>
        SafeFormat("SyncImportSuccessFormat", FormattingHelpers.FormatCheckedCount(addedCandidates), importedKeys);

    public string GetTierLabel(PowerTier tier) => tier switch
    {
        PowerTier.Eco => TierEco,
        PowerTier.Balanced => TierBalanced,
        PowerTier.Efficiency => TierEfficiency,
        _ => TierMax
    };

    public string TierEco => Get("TierEco");
    public string TierBalanced => Get("TierBalanced");
    public string TierEfficiency => Get("TierEfficiency");
    public string TierMax => Get("TierMax");
    public string TierEcoTooltip => Get("TierEcoTooltip");
    public string TierBalancedTooltip => Get("TierBalancedTooltip");
    public string TierEfficiencyTooltip => Get("TierEfficiencyTooltip");
    public string TierMaxTooltip => Get("TierMaxTooltip");
    public string Recalibrate => Get("Recalibrate");
    public string Recalibrating => Get("Recalibrating");
    public string YieldingBadge => Get("YieldingBadge");
    public string YieldingSuffix => Get("YieldingSuffix");

    public string TraySpeedupGenericHint => Get("TraySpeedupGenericHint");
    public string HighIdlePowerHint => Get("HighIdlePowerHint");
    public string SettingMaxGpuTemp => Get("SettingMaxGpuTemp");
    public string ThermalLimitOff => Get("ThermalLimitOff");
    public string ThermalGuardActiveSuffix => Get("ThermalGuardActiveSuffix");
    public string ThermalThrottleWarningSuffix => Get("ThermalThrottleWarningSuffix");
    public string ProbabilityPrefix => Get("ProbabilityPrefix");
    public string Found => Get("Found");
    public string VaultFullError => Get("VaultFullError");
    public string VaultSaveFailedError => Get("VaultSaveFailedError");
    public string IncompleteSearchResultsError => Get("IncompleteSearchResultsError");
    public string NoResults => Get("NoResults");
    public string SuffixRuleHint => Get("SuffixRuleHint");
    public string TargetPlaceholder => Get("TargetPlaceholder");
    public string TargetAddButton => Get("TargetAddButton");
    public string TargetRemoveTooltip => Get("TargetRemoveTooltip");
    public string TargetMatchAnywhereLabel => Get("TargetMatchAnywhereLabel");
    public string TargetMatchAnywhereHint => Get("TargetMatchAnywhereHint");
    public string SetupTitle => Get("SetupTitle");
    public string Finish => Get("Finish");
    public string Apply => Get("Apply");
    public string Applied => Get("Applied");

    public string Settings => Get("Settings");
    public string SectionLanguage => Get("SectionLanguage");
    public string SectionTarget => Get("SectionTarget");
    public string SectionPreferences => Get("SectionPreferences");
    public string SectionGpus => Get("SectionGpus");
    public string StopToEditHint => Get("StopToEditHint");

    public string Start => Get("Start");
    public string Pause => Get("Pause");
    public string Resume => Get("Resume");
    public string Stop => Get("Stop");
    public string FullSpeed => Get("FullSpeed");
    public string Paused => Get("Paused");
    public string Idle => Get("Idle");
    public string Stopping => Get("Stopping");
    public string Error => Get("Error");

    public string Copy => Get("Copy");
    public string Copied => Get("Copied");
    public string Delete => Get("Delete");
    public string DeleteKeyTooltip => Get("DeleteKeyTooltip");
    public string DeleteConfirmTitle => Get("DeleteConfirmTitle");
    public string ClearAll => Get("ClearAll");
    public string ClearAllConfirmTitle => Get("ClearAllConfirmTitle");
    public string Open => Get("Open");
    public string Quit => Get("Quit");

    public string ExportTitle => Get("ExportTitle");
    public string NamePlaceholder => Get("NamePlaceholder");
    public string EmailPlaceholder => Get("EmailPlaceholder");
    public string PassphrasePlaceholder => Get("PassphrasePlaceholder");
    public string Save => Get("Save");
    public string Cancel => Get("Cancel");

    public string SettingLanguage => Get("SettingLanguage");
    public string SettingAutoPauseOnHit => Get("SettingAutoPauseOnHit");
    public string SettingMinimizeToTray => Get("SettingMinimizeToTray");
    public string SettingShowMiniHud => Get("SettingShowMiniHud");
    public string SettingStartWithWindows => Get("SettingStartWithWindows");
    public string TrayMiniHud => Get("TrayMiniHud");

    public string NoGpuError => Get("NoGpuError");
    public string HitNotificationTitle => Get("HitNotificationTitle");
    public string ExportSuccess => Get("ExportSuccess");

    public string SectionSync => Get("SectionSync");
    public string SyncExportButton => Get("SyncExportButton");
    public string SyncImportButton => Get("SyncImportButton");
    public string SyncBundlePassphrasePrompt => Get("SyncBundlePassphrasePrompt");
    public string SyncIncludeKeysCheck => Get("SyncIncludeKeysCheck");
    public string ExportIncludeEncryptSubkey => Get("ExportIncludeEncryptSubkey");
    public string ExportExpirationLabel => Get("ExportExpirationLabel");
    public string ExportExpirationNever => Get("ExportExpirationNever");
    public string ExportExpiration1Year => Get("ExportExpiration1Year");
    public string ExportExpiration2Years => Get("ExportExpiration2Years");
    public string ExportExpiration5Years => Get("ExportExpiration5Years");
    public string SettingTimestampRange => Get("SettingTimestampRange");
    public string SettingTimestampSincePlaceholder => Get("SettingTimestampSincePlaceholder");
    public string SettingTimestampUntilPlaceholder => Get("SettingTimestampUntilPlaceholder");
    public string SettingTimestampRangeError => Get("SettingTimestampRangeError");

    public string TargetStructureLabel => Get("TargetStructureLabel");
    public string TargetStructureNone => Get("TargetStructureNone");
    public string TargetStructureTwin => Get("TargetStructureTwin");
    public string TargetStructurePalindrome => Get("TargetStructurePalindrome");
    public string TargetStructureHint => Get("TargetStructureHint");
    public string TargetInsertDigitsTooltip => Get("TargetInsertDigitsTooltip");
    public string TargetInsertLettersTooltip => Get("TargetInsertLettersTooltip");
    public string TargetInsertCustomClassTooltip => Get("TargetInsertCustomClassTooltip");
    public string SettingProgressiveLadder => Get("SettingProgressiveLadder");
    public string SettingProgressiveLadderHint => Get("SettingProgressiveLadderHint");
    public string MilestoneSectionTitle => Get("MilestoneSectionTitle");
    public string MilestoneActiveHint => Get("MilestoneActiveHint");
    public string MilestoneExportButton => Get("MilestoneExportButton");
    public string MilestoneDeleteButton => Get("MilestoneDeleteButton");
    public string MilestoneClearButton => Get("MilestoneClearButton");
    public string FormatMilestoneScore(int matched, int target) => SafeFormat("MilestoneScoreFormat", matched, target);

    public string SectionAdvanced => Get("SectionAdvanced");
    public string AdvancedDrawerHint => Get("AdvancedDrawerHint");
    public string TargetAdvancedDrawerTitle => Get("TargetAdvancedDrawerTitle");
    public string TargetAdvancedDrawerHint => Get("TargetAdvancedDrawerHint");
    public string AdvancedCharClassLabel => Get("AdvancedCharClassLabel");
    public string AdvancedCharClassDesc => Get("AdvancedCharClassDesc");
    public string AdvancedTimestampDesc => Get("AdvancedTimestampDesc");
    public string AdvancedThermalLimitDesc => Get("AdvancedThermalLimitDesc");

    public string SettingCheckUpdatesOnStartup => Get("SettingCheckUpdatesOnStartup");
    public string UpdateCheckButton => Get("UpdateCheckButton");
    public string UpdateChecking => Get("UpdateChecking");
    public string UpdateUpToDate => Get("UpdateUpToDate");
    public string UpdateOpenReleaseButton => Get("UpdateOpenReleaseButton");
    public string UpdateCheckFailed => Get("UpdateCheckFailed");
    public string UpdateDismissTooltip => Get("UpdateDismissTooltip");
    public string FormatVersion(string version) => SafeFormat("VersionFormat", version);
    public string FormatUpdateAvailable(string version) => SafeFormat("UpdateAvailableFormat", version);

    public string MeasureCurveButton => Get("MeasureCurveButton");
    public string MeasureCurveTitle => Get("MeasureCurveTitle");
    public string MeasureCurveNotice => Get("MeasureCurveNotice");
    public string MeasureCurveSelectGpuLabel => Get("MeasureCurveSelectGpuLabel");
    public string MeasureCurveStartButton => Get("MeasureCurveStartButton");
    public string MeasureCurveRetryCheckButton => Get("MeasureCurveRetryCheckButton");
    public string MeasureCurveBlockedTitle => Get("MeasureCurveBlockedTitle");
    public string MeasureCurveAbortedTitle => Get("MeasureCurveAbortedTitle");
    public string MeasureCurveCancelButton => Get("MeasureCurveCancelButton");
    public string MeasureCurveCompleteTitle => Get("MeasureCurveCompleteTitle");
    public string MeasureCurveUploadGitHub => Get("MeasureCurveUploadGitHub");
    public string MeasureCurveUploadAnonymous => Get("MeasureCurveUploadAnonymous");
    public string MeasureCurveKeepLocal => Get("MeasureCurveKeepLocal");
    public string MeasureCurveOverlayHint => Get("MeasureCurveOverlayHint");
    public string MeasureCurvePhasePreflight => Get("MeasureCurvePhasePreflight");
    public string MeasureCurvePhaseIdle => Get("MeasureCurvePhaseIdle");
    public string MeasureCurvePhaseSaving => Get("MeasureCurvePhaseSaving");
    public string MeasureCurveCancelling => Get("MeasureCurveCancelling");
    public string FormatMeasureCurveAllGpus(int count) => SafeFormat("MeasureCurveAllGpusOption", count);
    public string FormatMeasureCurveBlockedBody(string offenders) => SafeFormat("MeasureCurveBlockedBody", offenders);
    public string FormatMeasureCurveAbortedBody(string offenders) => SafeFormat("MeasureCurveAbortedBody", offenders);
    public string FormatMeasureCurveRunningTray(int percent) => SafeFormat("MeasureCurveRunningTray", percent);
    public string FormatMeasureCurvePhaseCooldown(int targetTempC, int currentTempC) =>
        SafeFormat("MeasureCurvePhaseCooldownFormat", targetTempC, currentTempC);
    public string FormatMeasureCurvePhaseWarmup(int currentSec, int totalSec) =>
        SafeFormat("MeasureCurvePhaseWarmupFormat", currentSec, totalSec);
    public string FormatMeasureCurvePhaseStability(int currentSec, int totalSec) =>
        SafeFormat("MeasureCurvePhaseStabilityFormat", currentSec, totalSec);
    public string FormatMeasureCurvePhaseSweep(int loadPct, int stepIndex, int totalSteps) =>
        SafeFormat("MeasureCurvePhaseSweepFormat", loadPct, stepIndex, totalSteps);
    public string FormatMeasureCurveSummary(string gpu, double ghps100, double watts100, double mhpw100, double steadyGhps, double cvPct, string localPath) =>
        SafeFormat("MeasureCurveSummaryFormat", gpu, ghps100, watts100, mhpw100, steadyGhps, cvPct, localPath);
    public string FormatMeasureCurveDeviceCode(string url, string code) => SafeFormat("MeasureCurveDeviceCodeFormat", url, code);
    public string FormatMeasureCurveUploaded(string prUrl) => SafeFormat("MeasureCurveUploadedFormat", prUrl);
}
