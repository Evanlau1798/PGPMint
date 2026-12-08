import Foundation
import Observation

@MainActor
public protocol PowerActivityManaging: AnyObject {
    var sleepProtected: Bool { get }
    func setActive(_ active: Bool)
}

@MainActor
public final class NullPowerActivityManager: PowerActivityManaging {
    public private(set) var sleepProtected: Bool = false
    public private(set) var isActive: Bool = false
    public init() {}
    public func setActive(_ active: Bool) {
        isActive = active
        sleepProtected = active
    }
}

@MainActor
@Observable
public final class AppModel {
    public static let repositoryUrlString = "https://github.com/Evanlau1798/PGPMint"
    public static let authorXUrlString = "https://x.com/EvanLau1798"
    public static let latestReleaseUrlString = "https://github.com/Evanlau1798/PGPMint/releases/latest"
    private static let allowedReleasePrefix = "https://github.com/Evanlau1798/PGPMint/releases/"

    public let loc: LocalizationStore
    internal let transport: HostTransport
    internal let powerManager: PowerActivityManaging
    internal var eventTask: Task<Void, Never>?
    internal var noticeTask: Task<Void, Never>?
    internal var updateCheckTask: Task<Void, Never>?
    internal var started = false
    internal var startupUpdateChecked = false
    internal var lastUpdateResult: HostUpdateCheckDto?
    internal var lastUpdateWasManual = false
    private var lastMenuBarUpdate: Date = .distantPast
    private var lastMenuBarState: String = "Idle"

    public var isInitialized = false
    public var isBusy = false
    public var isUnlocked = false
    public var supportsAutomaticUnlock = true
    public var hasAutomaticMetadata = false
    public var hasLegacyVault = false
    public var vaultMode = "none"
    public var dataDirectory = ""
    public var showSetupWizard = false
    public var attemptingAutoUnlock = false

    public var activeTargetSuffix = ""
    public var activeFormattedPreview = "**** **** **** ****"
    public var activeTargetTooltip = ""
    public var activeFixedHexLength = 0
    public var activeParsedPattern: ParsedTargetPattern?

    internal var suppressDraftSync = false
    public var draftTargetRows: [String] = [""]
    public var draftMatchAnywhereInKeyId = false {
        didSet {
            if !suppressDraftSync { validateDraftTarget() }
        }
    }
    public var draftTargetInput = "" {
        didSet {
            if !suppressDraftSync { loadDraftRows(from: draftTargetInput) }
        }
    }
    public var draftFormattedPreview = "**** **** **** ****"
    public var isDraftValid = false
    public var hasDraftError = false
    public var draftErrorText = ""

    public var autoPauseOnHit = true
    public var minimizeToTrayOnClose = true
    public var checkForUpdatesOnStartup = true
    public var selectedLanguageCode = LocalizationStore.autoCode
    public var draftMinCreationDate = ""
    public var draftMaxCreationDate = ""

    public var appVersion = "1.8.0"
    public var isCheckingForUpdates = false
    public var isUpdateAvailable = false
    public var isUpdateBannerVisible = false
    public var latestAvailableVersion: String?
    public var updateReleaseUrl: String?
    public var updateStatusText = ""

    public var devices: [HostDeviceDto] = []
    public var gpuDiagnostics: [String] = []
    public var matches: [HostMatchDto] = []
    public var milestones: [HostMilestoneDto] = []
    public var enableProgressiveLadder = false
    public var telemetry = HostTelemetryDto()
    public var needsFullCalibration = false

    public var errorText = ""
    public var transientNotice = ""
    public var sleepProtected = false
    public var menuBarTitle = ""
    public var isMeasuringCurve = false
    public var curveProgressPercent = 0

    public var onMenuBarStateChanged: (() -> Void)?
    public var onMatchNotification: ((String) -> Void)?
    public var onCurveWindowIsolationChanged: ((Bool) -> Void)?

    public init(
        transport: HostTransport? = nil,
        loc: LocalizationStore? = nil,
        powerManager: PowerActivityManaging? = nil
    ) {
        self.transport = transport ?? ProcessHostTransport()
        self.loc = loc ?? LocalizationStore()
        self.powerManager = powerManager ?? NullPowerActivityManager()
    }

    public var hasHardwareGpu: Bool { !devices.isEmpty }
    public var hasEnabledGpu: Bool { devices.contains(where: { $0.isEnabled }) }
    public var canFinishSetup: Bool { hasHardwareGpu && isDraftValid && !isBusy }
    public var canEditTarget: Bool { !isBusy && telemetry.state != "Stopping" }
    public var isSearching: Bool { telemetry.state == "Running" || telemetry.state == "Calibrating" }
    public var isPaused: Bool { telemetry.state == "Paused" }
    public var isStopping: Bool { telemetry.state == "Stopping" }
    public var shouldHideToMenuBarOnClose: Bool { isUnlocked && minimizeToTrayOnClose }

    public var formattedAppVersion: String {
        loc.format("VersionFormat", appVersion)
    }

    public var updateBannerText: String {
        guard let latest = latestAvailableVersion, !latest.isEmpty else { return "" }
        return loc.format("UpdateAvailableFormat", latest)
    }

    public static func isSafeExternalUrl(_ urlString: String?) -> Bool {
        guard let raw = urlString, !raw.isEmpty, let url = URL(string: raw),
              url.scheme?.lowercased() == "https",
              url.port == nil,
              url.user == nil,
              url.password == nil,
              let host = url.host?.lowercased() else {
            return false
        }
        let normalized = url.standardized.absoluteString
        if normalized == repositoryUrlString && host == "github.com" { return true }
        if normalized == authorXUrlString && host == "x.com" { return true }
        if host == "github.com" && (normalized == "https://github.com/login/device" || normalized.hasPrefix("https://github.com/Evanlau1798/PGPMint/pull/")) {
            return true
        }
        return host == "github.com" && normalized.hasPrefix(allowedReleasePrefix)
    }

    public var hasMeasuredBaseline: Bool {
        telemetry.allEnabledFullyCalibrated && telemetry.totalBaselineHps > 0
    }

    public var displayTier: String {
        (telemetry.state == "Calibrating" || !hasMeasuredBaseline) ? "Max" : telemetry.activeTier
    }

    public var isTierSelectorEnabled: Bool {
        hasHardwareGpu && !isBusy && telemetry.state != "Calibrating" && telemetry.state != "Stopping" && hasMeasuredBaseline
    }

    public var canAddDraftTargetRow: Bool {
        canEditTarget && draftTargetRows.count < Formatting.maxInputEntries
    }

    public var canApplyDraftTarget: Bool {
        guard canEditTarget && !isBusy && isDraftValid else { return false }
        if case .valid(let parsed) = Formatting.validateTargetPatterns(draftTargetRows, matchAnywhere: draftMatchAnywhereInKeyId) {
            return parsed.serializedInput.caseInsensitiveCompare(activeTargetSuffix) != .orderedSame
        }
        return false
    }

    public var canRecalibrate: Bool {
        hasHardwareGpu && hasEnabledGpu && canEditTarget && !isBusy && !isMeasuringCurve && !activeTargetSuffix.isEmpty
    }

    public var canMeasureCurve: Bool {
        hasHardwareGpu && canEditTarget && !isBusy && !isMeasuringCurve
    }

    public var activeTargetFound: Bool {
        guard telemetry.state != "Calibrating" && telemetry.state != "Faulted" else { return false }
        guard let pattern = activeParsedPattern else { return false }
        return matches.contains { m in
            m.matchedPattern.caseInsensitiveCompare(pattern.canonicalMask) == .orderedSame
                || pattern.matchesKeyIdHex(m.keyId)
        }
    }

    public var actualRateNumber: String { Formatting.formatHashRateValue(telemetry.totalActualHps) }
    public var actualRateUnit: String { Formatting.formatHashRateUnit(telemetry.totalActualHps) }

    public var progressPercent: Double {
        if telemetry.state == "Calibrating" {
            let total = max(1.0, telemetry.fullCalibrationDurationSeconds)
            return min(max((1.0 - telemetry.calibrationRemainingSeconds / total) * 100.0, 0.0), 100.0)
        }
        if activeTargetFound { return 100.0 }
        return min(max(telemetry.cumulativeProbability * 100.0, 0.0), 100.0)
    }

    public var probabilityText: String {
        activeTargetFound
            ? loc.text("Found")
            : Formatting.formatLabeledProbability(telemetry.cumulativeProbability, prefix: loc.text("ProbabilityPrefix"))
    }

    public var singleHashProbabilityTooltip: String {
        if let pattern = activeParsedPattern {
            return loc.format("SingleHashProbabilityFormat", Formatting.formatSingleHashProbabilityDetail(pattern))
        }
        guard activeFixedHexLength > 0 else { return "" }
        return loc.format("SingleHashProbabilityFormat", Formatting.formatSingleHashProbabilityDetail(activeFixedHexLength))
    }

    public var checkedCountText: String { Formatting.formatCheckedCount(telemetry.totalChecked) }
    public var checkedCountTooltip: String { Formatting.formatCheckedCountExact(telemetry.totalChecked) }

    public var liveEtaText: String {
        guard !activeTargetFound else { return "\u{2014}" }
        let waitSeconds = telemetry.timePrediction?.displayWaitSeconds ?? telemetry.estimatedMeanWaitSeconds
        return Formatting.formatEtaCompact(seconds: waitSeconds)
    }

    public var liveEtaTooltip: String? {
        guard !activeTargetFound else { return nil }
        return Formatting.buildEtaTooltip(telemetry.timePrediction, strings: loc.etaTooltips)
    }

    public var efficiencyBadgeText: String {
        if telemetry.state == "Stopping" { return loc.text("Stopping") }
        if isSearching {
            if telemetry.state == "Running" && telemetry.isOverloadYielding && telemetry.totalActualHps <= 0 {
                return loc.text("YieldingBadge")
            }
            if telemetry.hasPowerSensor && telemetry.totalPowerWatts > 0 {
                let hpw = telemetry.totalActualHps > 0 ? telemetry.totalActualHps / telemetry.totalPowerWatts : 0
                return Formatting.formatEfficiencyPerWatt(hpw)
            }
            if telemetry.hasGpuUtilSensor {
                let pct = Int(min(max(telemetry.aggregateGpuUtilPercent.rounded(), 0), 100))
                return "\(pct)%"
            }
            return loc.tierLabel(displayTier)
        }
        switch telemetry.state {
        case "Paused": return loc.text("Paused")
        case "Faulted": return loc.text("Error")
        default: return loc.text("Idle")
        }
    }

    public var efficiencyBadgeTooltip: String? {
        guard isSearching else { return nil }
        if telemetry.hasPowerSensor && telemetry.totalPowerWatts > 0 {
            let watts = Formatting.formatWatts(telemetry.totalPowerWatts)
            let hpw = telemetry.totalActualHps > 0 ? telemetry.totalActualHps / telemetry.totalPowerWatts : 0
            let eff = Formatting.formatEfficiencyPerWatt(hpw)
            return loc.format("PowerTooltipFormat", watts, eff)
        }
        if telemetry.hasGpuUtilSensor {
            let pct = Int(min(max(telemetry.aggregateGpuUtilPercent.rounded(), 0), 100))
            return loc.format("GpuLoadTooltipFormat", "\(pct)")
        }
        return nil
    }

    public var primaryButtonText: String {
        switch telemetry.state {
        case "Running", "Paused": return loc.text("Stop")
        case "Calibrating":
            let remain = Int(ceil(max(0, telemetry.calibrationRemainingSeconds)))
            return "\(loc.text("Stop")) \u{00B7} \(loc.format("HudMeasuringFormat", "\(remain)"))"
        case "Stopping": return loc.text("Stopping")
        default: return loc.text("Start")
        }
    }

    public var canPrimaryAction: Bool {
        if isBusy || isStopping { return false }
        if isSearching || isPaused { return true }
        return hasHardwareGpu && hasEnabledGpu && !activeTargetSuffix.isEmpty
    }

    public var statusIndicatorColorName: String {
        switch telemetry.state {
        case "Running": return "green"
        case "Calibrating": return "orange"
        case "Paused": return "yellow"
        case "Faulted": return "red"
        default: return "gray"
        }
    }

    public func addDraftTargetRow() {
        guard canAddDraftTargetRow else { return }
        draftTargetRows.append("")
        validateDraftTarget()
    }

    public func removeDraftTargetRow(at index: Int) {
        guard canEditTarget && draftTargetRows.count > 1 && draftTargetRows.indices.contains(index) else { return }
        draftTargetRows.remove(at: index)
        validateDraftTarget()
    }

    public func updateDraftTargetRow(at index: Int, text: String) {
        guard draftTargetRows.indices.contains(index) else { return }
        if draftTargetRows[index] != text {
            draftTargetRows[index] = text
            validateDraftTarget()
        }
    }

    internal func loadDraftRows(from raw: String, matchAnywhereOverride: Bool? = nil) {
        suppressDraftSync = true
        let split = Formatting.splitSerializedInput(raw)
        draftTargetRows = split.entries.isEmpty ? [""] : split.entries
        draftMatchAnywhereInKeyId = matchAnywhereOverride ?? split.matchAnywhere
        draftTargetInput = Formatting.serializeTargetInputs(draftTargetRows, matchAnywhere: draftMatchAnywhereInKeyId)
        suppressDraftSync = false
        validateDraftTarget()
    }

    public func validateDraftTarget() {
        suppressDraftSync = true
        draftTargetInput = Formatting.serializeTargetInputs(draftTargetRows, matchAnywhere: draftMatchAnywhereInKeyId)
        suppressDraftSync = false

        switch Formatting.validateTargetPatterns(draftTargetRows, matchAnywhere: draftMatchAnywhereInKeyId) {
        case .valid(let parsed):
            draftFormattedPreview = parsed.formattedDisplay
            isDraftValid = true
            hasDraftError = false
            draftErrorText = ""
        case .empty:
            draftFormattedPreview = "**** **** **** ****"
            isDraftValid = false
            hasDraftError = false
            draftErrorText = ""
        case .invalidCharacters:
            draftFormattedPreview = "**** **** **** ****"
            isDraftValid = false
            hasDraftError = true
            draftErrorText = loc.text("ValidationInvalidChars")
        case .tooLong:
            draftFormattedPreview = "**** **** **** ****"
            isDraftValid = false
            hasDraftError = true
            draftErrorText = loc.text("ValidationTooLong")
        case .tooManyRules:
            draftFormattedPreview = "**** **** **** ****"
            isDraftValid = false
            hasDraftError = true
            draftErrorText = loc.text("ValidationTooManyRules")
        }
    }

    public func updateMenuBarTitle(_ t: HostTelemetryDto, now: Date) {
        let stateChanged = t.state != lastMenuBarState
        let active = t.state == "Running" || t.state == "Calibrating"
        let delta = now.timeIntervalSince(lastMenuBarUpdate)
        if active && !stateChanged && delta >= 0 && delta < 1.0 {
            return
        }
        lastMenuBarState = t.state
        lastMenuBarUpdate = now

        let newTitle: String
        switch t.state {
        case "Running":
            if t.isOverloadYielding && t.totalActualHps <= 0 {
                newTitle = loc.text("YieldingBadge")
            } else {
                newTitle = Formatting.formatHashRateCompact(t.totalActualHps)
            }
        case "Calibrating":
            let remain = Int(ceil(max(0, t.calibrationRemainingSeconds)))
            newTitle = t.totalActualHps > 0
                ? "\(Formatting.formatHashRateCompact(t.totalActualHps)) (\(remain)s)"
                : "\(remain)s"
        default:
            newTitle = ""
        }

        if newTitle != menuBarTitle || stateChanged {
            menuBarTitle = newTitle
            onMenuBarStateChanged?()
        }
    }
}
