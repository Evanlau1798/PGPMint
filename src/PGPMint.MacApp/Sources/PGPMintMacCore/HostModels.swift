import Foundation

public struct HostSettingsDto: Codable, Equatable, Sendable {
    public let hasCompletedSetup: Bool
    public let targetInput: String
    public let language: String
    public let autoPauseOnHit: Bool
    public let minimizeToTrayOnClose: Bool
    public let powerTier: String
    public let minCreationTimestamp: UInt32?
    public let maxCreationTimestamp: UInt32?
    public let matchAnywhereInKeyId: Bool?
    public let formattedTargetPreview: String?
    public let effectiveRuleCount: Int?
    public let enableProgressiveLadder: Bool?
    public let structureMode: String?
    public let hasExtendedPredicates: Bool?
    public let isLadderEligible: Bool?
    public let checkForUpdatesOnStartup: Bool?

    public init(
        hasCompletedSetup: Bool = false,
        targetInput: String = "",
        language: String = "auto",
        autoPauseOnHit: Bool = true,
        minimizeToTrayOnClose: Bool = true,
        powerTier: String = "Max",
        minCreationTimestamp: UInt32? = nil,
        maxCreationTimestamp: UInt32? = nil,
        matchAnywhereInKeyId: Bool? = nil,
        formattedTargetPreview: String? = nil,
        effectiveRuleCount: Int? = nil,
        enableProgressiveLadder: Bool? = nil,
        structureMode: String? = nil,
        hasExtendedPredicates: Bool? = nil,
        isLadderEligible: Bool? = nil,
        checkForUpdatesOnStartup: Bool? = true
    ) {
        self.hasCompletedSetup = hasCompletedSetup
        self.targetInput = targetInput
        self.language = language
        self.autoPauseOnHit = autoPauseOnHit
        self.minimizeToTrayOnClose = minimizeToTrayOnClose
        self.powerTier = powerTier
        self.minCreationTimestamp = minCreationTimestamp
        self.maxCreationTimestamp = maxCreationTimestamp
        self.matchAnywhereInKeyId = matchAnywhereInKeyId
        self.formattedTargetPreview = formattedTargetPreview
        self.effectiveRuleCount = effectiveRuleCount
        self.enableProgressiveLadder = enableProgressiveLadder
        self.structureMode = structureMode
        self.hasExtendedPredicates = hasExtendedPredicates
        self.isLadderEligible = isLadderEligible
        self.checkForUpdatesOnStartup = checkForUpdatesOnStartup
    }
}

public struct HostDeviceDto: Codable, Equatable, Identifiable, Sendable {
    public var id: String { deviceKey }
    public let deviceKey: String
    public let name: String
    public let backendName: String
    public let driverVersion: String
    public let isDiscrete: Bool
    public let isEnabled: Bool
    public let actualHps: Double
    public let targetHps: Int64
    public let baselineHps: Double
    public let isFullCalibrated: Bool
    public let error: String?

    public init(
        deviceKey: String,
        name: String,
        backendName: String,
        driverVersion: String = "",
        isDiscrete: Bool = true,
        isEnabled: Bool = true,
        actualHps: Double = 0,
        targetHps: Int64 = 0,
        baselineHps: Double = 0,
        isFullCalibrated: Bool = false,
        error: String? = nil
    ) {
        self.deviceKey = deviceKey
        self.name = name
        self.backendName = backendName
        self.driverVersion = driverVersion
        self.isDiscrete = isDiscrete
        self.isEnabled = isEnabled
        self.actualHps = actualHps
        self.targetHps = targetHps
        self.baselineHps = baselineHps
        self.isFullCalibrated = isFullCalibrated
        self.error = error
    }
}

public struct HostTimePredictionDto: Codable, Equatable, Sendable {
    public let effectiveHps: Double
    public let nextMilestoneProbability: Double?
    public let remainingToMilestoneSeconds: Double?
    public let displayWaitSeconds: Double?
    public let medianWaitSeconds: Double?
    public let meanWaitSeconds: Double?
    public let p90WaitSeconds: Double?
    public let p99WaitSeconds: Double?

    public init(
        effectiveHps: Double,
        nextMilestoneProbability: Double? = nil,
        remainingToMilestoneSeconds: Double? = nil,
        displayWaitSeconds: Double? = nil,
        medianWaitSeconds: Double? = nil,
        meanWaitSeconds: Double? = nil,
        p90WaitSeconds: Double? = nil,
        p99WaitSeconds: Double? = nil
    ) {
        self.effectiveHps = effectiveHps
        self.nextMilestoneProbability = nextMilestoneProbability
        self.remainingToMilestoneSeconds = remainingToMilestoneSeconds
        self.displayWaitSeconds = displayWaitSeconds
        self.medianWaitSeconds = medianWaitSeconds
        self.meanWaitSeconds = meanWaitSeconds
        self.p90WaitSeconds = p90WaitSeconds
        self.p99WaitSeconds = p99WaitSeconds
    }
}

public struct HostTelemetryDto: Codable, Equatable, Sendable {
    public let state: String
    public let calibrationRemainingSeconds: Double
    public let fullCalibrationDurationSeconds: Double
    public let totalActualHps: Double
    public let totalTargetHps: Int64
    public let isFullSpeed: Bool
    public let totalBaselineHps: Double
    public let allEnabledFullyCalibrated: Bool
    public let sessionChecked: UInt64
    public let totalChecked: UInt64
    public let totalMatchesCount: Int
    public let cumulativeProbability: Double
    public let estimatedMeanWaitSeconds: Double?
    public let errorMessage: String?
    public let vaultIsFull: Bool
    public let failure: String
    public let activeTier: String
    public let totalPowerWatts: Double
    public let hasPowerSensor: Bool
    public let aggregateGpuUtilPercent: Double
    public let hasGpuUtilSensor: Bool
    public let isOverloadYielding: Bool
    public let isGpuContended: Bool
    public let verifiedHits: Int64
    public let savedKeys: Int64
    public let devices: [HostDeviceDto]
    public let isLadderEnabled: Bool?
    public let isLadderActiveForPattern: Bool?
    public let activeBestMilestone: HostMilestoneDto?
    public let timePrediction: HostTimePredictionDto?

    public init(
        state: String = "Idle",
        calibrationRemainingSeconds: Double = 0,
        fullCalibrationDurationSeconds: Double = 30,
        totalActualHps: Double = 0,
        totalTargetHps: Int64 = 0,
        isFullSpeed: Bool = false,
        totalBaselineHps: Double = 0,
        allEnabledFullyCalibrated: Bool = false,
        sessionChecked: UInt64 = 0,
        totalChecked: UInt64 = 0,
        totalMatchesCount: Int = 0,
        cumulativeProbability: Double = 0,
        estimatedMeanWaitSeconds: Double? = nil,
        errorMessage: String? = nil,
        vaultIsFull: Bool = false,
        failure: String = "None",
        activeTier: String = "Max",
        totalPowerWatts: Double = 0,
        hasPowerSensor: Bool = false,
        aggregateGpuUtilPercent: Double = 0,
        hasGpuUtilSensor: Bool = false,
        isOverloadYielding: Bool = false,
        isGpuContended: Bool = false,
        verifiedHits: Int64 = 0,
        savedKeys: Int64 = 0,
        devices: [HostDeviceDto] = [],
        isLadderEnabled: Bool? = nil,
        isLadderActiveForPattern: Bool? = nil,
        activeBestMilestone: HostMilestoneDto? = nil,
        timePrediction: HostTimePredictionDto? = nil
    ) {
        self.state = state
        self.calibrationRemainingSeconds = calibrationRemainingSeconds
        self.fullCalibrationDurationSeconds = fullCalibrationDurationSeconds
        self.totalActualHps = totalActualHps
        self.totalTargetHps = totalTargetHps
        self.isFullSpeed = isFullSpeed
        self.totalBaselineHps = totalBaselineHps
        self.allEnabledFullyCalibrated = allEnabledFullyCalibrated
        self.sessionChecked = sessionChecked
        self.totalChecked = totalChecked
        self.totalMatchesCount = totalMatchesCount
        self.cumulativeProbability = cumulativeProbability
        self.estimatedMeanWaitSeconds = estimatedMeanWaitSeconds
        self.errorMessage = errorMessage
        self.vaultIsFull = vaultIsFull
        self.failure = failure
        self.activeTier = activeTier
        self.totalPowerWatts = totalPowerWatts
        self.hasPowerSensor = hasPowerSensor
        self.aggregateGpuUtilPercent = aggregateGpuUtilPercent
        self.hasGpuUtilSensor = hasGpuUtilSensor
        self.isOverloadYielding = isOverloadYielding
        self.isGpuContended = isGpuContended
        self.verifiedHits = verifiedHits
        self.savedKeys = savedKeys
        self.devices = devices
        self.isLadderEnabled = isLadderEnabled
        self.isLadderActiveForPattern = isLadderActiveForPattern
        self.activeBestMilestone = activeBestMilestone
        self.timePrediction = timePrediction
    }
}

public struct HostMatchDto: Codable, Equatable, Identifiable, Sendable {
    public let id: String
    public let fingerprint: String
    public let keyId: String
    public let formattedKeyId: String
    public let creationTimestamp: UInt32
    public let matchedPattern: String
    public let deviceName: String
    public let foundAtUtc: String
    public let publicKeyHex: String

    public init(
        id: String,
        fingerprint: String,
        keyId: String,
        formattedKeyId: String,
        creationTimestamp: UInt32,
        matchedPattern: String,
        deviceName: String,
        foundAtUtc: String,
        publicKeyHex: String
    ) {
        self.id = id
        self.fingerprint = fingerprint
        self.keyId = keyId
        self.formattedKeyId = formattedKeyId
        self.creationTimestamp = creationTimestamp
        self.matchedPattern = matchedPattern
        self.deviceName = deviceName
        self.foundAtUtc = foundAtUtc
        self.publicKeyHex = publicKeyHex
    }
}

public struct HostMilestoneDto: Codable, Equatable, Identifiable, Sendable {
    public let id: String
    public let targetPatternMask: String
    public let matchedHexLength: Int
    public let targetHexLength: Int
    public let fingerprint: String
    public let keyId: String
    public let formattedKeyId: String
    public let creationTimestamp: UInt32
    public let matchedRuleMask: String
    public let deviceName: String
    public let foundAtUtc: String
    public let publicKeyHex: String

    public init(
        id: String,
        targetPatternMask: String,
        matchedHexLength: Int,
        targetHexLength: Int,
        fingerprint: String,
        keyId: String,
        formattedKeyId: String,
        creationTimestamp: UInt32,
        matchedRuleMask: String,
        deviceName: String,
        foundAtUtc: String,
        publicKeyHex: String
    ) {
        self.id = id
        self.targetPatternMask = targetPatternMask
        self.matchedHexLength = matchedHexLength
        self.targetHexLength = targetHexLength
        self.fingerprint = fingerprint
        self.keyId = keyId
        self.formattedKeyId = formattedKeyId
        self.creationTimestamp = creationTimestamp
        self.matchedRuleMask = matchedRuleMask
        self.deviceName = deviceName
        self.foundAtUtc = foundAtUtc
        self.publicKeyHex = publicKeyHex
    }
}

public struct HostStatusSnapshot: Codable, Equatable, Sendable {
    public let protocolVersion: Int
    public let appVersion: String
    public let dataDirectory: String
    public let isUnlocked: Bool
    public let supportsAutomaticUnlock: Bool
    public let hasAutomaticMetadata: Bool
    public let hasLegacyVault: Bool
    public let vaultMode: String
    public let settings: HostSettingsDto
    public let devices: [HostDeviceDto]
    public let gpuDiagnostics: [String]
    public let telemetry: HostTelemetryDto?
    public let matches: [HostMatchDto]
    public let milestones: [HostMilestoneDto]?
    public let needsFullCalibration: Bool
    public let fullCalibrationDurationSeconds: Double

    public init(
        protocolVersion: Int = 1,
        appVersion: String = "1.7.0",
        dataDirectory: String = "",
        isUnlocked: Bool = false,
        supportsAutomaticUnlock: Bool = true,
        hasAutomaticMetadata: Bool = false,
        hasLegacyVault: Bool = false,
        vaultMode: String = "none",
        settings: HostSettingsDto = HostSettingsDto(),
        devices: [HostDeviceDto] = [],
        gpuDiagnostics: [String] = [],
        telemetry: HostTelemetryDto? = nil,
        matches: [HostMatchDto] = [],
        milestones: [HostMilestoneDto]? = nil,
        needsFullCalibration: Bool = false,
        fullCalibrationDurationSeconds: Double = 30
    ) {
        self.protocolVersion = protocolVersion
        self.appVersion = appVersion
        self.dataDirectory = dataDirectory
        self.isUnlocked = isUnlocked
        self.supportsAutomaticUnlock = supportsAutomaticUnlock
        self.hasAutomaticMetadata = hasAutomaticMetadata
        self.hasLegacyVault = hasLegacyVault
        self.vaultMode = vaultMode
        self.settings = settings
        self.devices = devices
        self.gpuDiagnostics = gpuDiagnostics
        self.telemetry = telemetry
        self.matches = matches
        self.milestones = milestones
        self.needsFullCalibration = needsFullCalibration
        self.fullCalibrationDurationSeconds = fullCalibrationDurationSeconds
    }
}

public struct UnlockAutomaticResult: Codable, Equatable, Sendable {
    public let unlocked: Bool
    public let status: HostStatusSnapshot

    public init(unlocked: Bool, status: HostStatusSnapshot) {
        self.unlocked = unlocked
        self.status = status
    }
}

public struct DeleteMatchResult: Codable, Equatable, Sendable {
    public let deleted: Bool
    public let status: HostStatusSnapshot

    public init(deleted: Bool, status: HostStatusSnapshot) {
        self.deleted = deleted
        self.status = status
    }
}

public struct ClearMatchesResult: Codable, Equatable, Sendable {
    public let removed: Int
    public let status: HostStatusSnapshot

    public init(removed: Int, status: HostStatusSnapshot) {
        self.removed = removed
        self.status = status
    }
}

public struct DeleteMilestoneResult: Codable, Equatable, Sendable {
    public let deleted: Bool
    public let status: HostStatusSnapshot

    public init(deleted: Bool, status: HostStatusSnapshot) {
        self.deleted = deleted
        self.status = status
    }
}

public struct ClearMilestonesResult: Codable, Equatable, Sendable {
    public let removed: Int
    public let status: HostStatusSnapshot

    public init(removed: Int, status: HostStatusSnapshot) {
        self.removed = removed
        self.status = status
    }
}

public struct HostUpdateCheckDto: Codable, Equatable, Sendable {
    public let status: String
    public let currentVersion: String
    public let latestVersion: String?
    public let releaseUrl: String?
    public let errorMessage: String?

    public init(
        status: String,
        currentVersion: String,
        latestVersion: String? = nil,
        releaseUrl: String? = nil,
        errorMessage: String? = nil
    ) {
        self.status = status
        self.currentVersion = currentVersion
        self.latestVersion = latestVersion
        self.releaseUrl = releaseUrl
        self.errorMessage = errorMessage
    }
}

public struct ExportMatchResult: Codable, Equatable, Sendable {
    public let privatePath: String
    public let publicPath: String

    public init(privatePath: String, publicPath: String) {
        self.privatePath = privatePath
        self.publicPath = publicPath
    }
}

public struct SyncInspectResultDto: Codable, Equatable, Sendable {
    public let version: Int
    public let createdAtUtc: String
    public let patternMask: String
    public let targetInput: String
    public let totalCheckedCandidates: UInt64
    public let hasEncryptedKeys: Bool
    public let keyCount: Int

    public init(
        version: Int,
        createdAtUtc: String,
        patternMask: String,
        targetInput: String,
        totalCheckedCandidates: UInt64,
        hasEncryptedKeys: Bool,
        keyCount: Int
    ) {
        self.version = version
        self.createdAtUtc = createdAtUtc
        self.patternMask = patternMask
        self.targetInput = targetInput
        self.totalCheckedCandidates = totalCheckedCandidates
        self.hasEncryptedKeys = hasEncryptedKeys
        self.keyCount = keyCount
    }
}

public struct SyncExportResultDto: Codable, Equatable, Sendable {
    public let filePath: String
    public let patternMask: String
    public let totalCheckedCandidates: UInt64
    public let exportedKeysCount: Int
    public let hasEncryptedKeys: Bool

    public init(
        filePath: String,
        patternMask: String,
        totalCheckedCandidates: UInt64,
        exportedKeysCount: Int,
        hasEncryptedKeys: Bool
    ) {
        self.filePath = filePath
        self.patternMask = patternMask
        self.totalCheckedCandidates = totalCheckedCandidates
        self.exportedKeysCount = exportedKeysCount
        self.hasEncryptedKeys = hasEncryptedKeys
    }
}

public struct SyncImportResultDto: Codable, Equatable, Sendable {
    public let patternMask: String
    public let addedCandidates: UInt64
    public let newTotalCheckedCandidates: UInt64
    public let importedKeysCount: Int
    public let skippedDuplicateKeysCount: Int
    public let patternMismatchSkippedProgress: Bool
    public let status: HostStatusSnapshot

    public init(
        patternMask: String,
        addedCandidates: UInt64,
        newTotalCheckedCandidates: UInt64,
        importedKeysCount: Int,
        skippedDuplicateKeysCount: Int,
        patternMismatchSkippedProgress: Bool,
        status: HostStatusSnapshot
    ) {
        self.patternMask = patternMask
        self.addedCandidates = addedCandidates
        self.newTotalCheckedCandidates = newTotalCheckedCandidates
        self.importedKeysCount = importedKeysCount
        self.skippedDuplicateKeysCount = skippedDuplicateKeysCount
        self.patternMismatchSkippedProgress = patternMismatchSkippedProgress
        self.status = status
    }
}

public struct HostError: Error, Equatable, Sendable {
    public let code: String
    public let message: String

    public init(code: String, message: String) {
        self.code = code
        self.message = message
    }
}

public struct CurveOffenderDto: Codable, Equatable, Sendable {
    public let pid: Int
    public let processName: String
    public let engineUtilPercent: Double
    public let vramMiB: UInt64
    public let engineKind: String
}

public struct CurveContentionDto: Codable, Equatable, Sendable {
    public let isContended: Bool
    public let otherGpuUtilPercent: Double
    public let offenders: [CurveOffenderDto]
    public let warnings: [String]
}

public struct CurveProgressDto: Codable, Equatable, Sendable {
    public let phase: String
    public let stepIndex: Int
    public let totalSteps: Int
    public let overallFraction: Double
    public let statusMessage: String
}

public struct CurveCompletedDto: Codable, Equatable, Sendable {
    public let succeeded: Bool
    public let cancelled: Bool
    public let abortedByContention: Bool
    public let offenderSummary: String?
    public let errorMessage: String?
    public let savedJsonPath: String?
    public let gpuModel: String?
    public let gpuCount: Int
    public let fullGhps: Double
    public let fullPowerW: Double
    public let fullMhpw: Double
    public let stabilityMeanGhps: Double
    public let stabilityCvPercent: Double
    public let contentSha256: String?
}

public struct CurveDeviceAuthDto: Codable, Equatable, Sendable {
    public let userCode: String
    public let verificationUri: String
    public let deviceCode: String
    public let expiresInSeconds: Int
    public let intervalSeconds: Int
}

public struct CurveSubmitResultDto: Codable, Equatable, Sendable {
    public let pullRequestUrl: String
    public let submissionPath: String
    public let signedCommitSha: String?
}

public enum HostEventMessage: Sendable {
    case telemetry(HostTelemetryDto)
    case matchFound(HostMatchDto)
    case milestoneFound(HostMilestoneDto)
    case curveProgress(CurveProgressDto)
    case terminated(Int32, String)
}
