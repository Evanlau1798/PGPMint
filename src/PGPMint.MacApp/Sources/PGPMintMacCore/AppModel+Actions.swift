import Foundation

private struct UnlockPasswordPayload: Encodable { let password: String }
private struct ApplySettingsPayload: Encodable {
    let targetInput: String?
    let language: String?
    let autoPauseOnHit: Bool?
    let minimizeToTrayOnClose: Bool?
    let hasCompletedSetup: Bool?
    let minCreationTimestamp: UInt32?
    let maxCreationTimestamp: UInt32?
    let clearTimestampRange: Bool?
    let matchAnywhereInKeyId: Bool?
    let checkForUpdatesOnStartup: Bool?

    init(
        targetInput: String? = nil,
        language: String? = nil,
        autoPauseOnHit: Bool? = nil,
        minimizeToTrayOnClose: Bool? = nil,
        hasCompletedSetup: Bool? = nil,
        minCreationTimestamp: UInt32? = nil,
        maxCreationTimestamp: UInt32? = nil,
        clearTimestampRange: Bool? = nil,
        matchAnywhereInKeyId: Bool? = nil,
        checkForUpdatesOnStartup: Bool? = nil
    ) {
        self.targetInput = targetInput
        self.language = language
        self.autoPauseOnHit = autoPauseOnHit
        self.minimizeToTrayOnClose = minimizeToTrayOnClose
        self.hasCompletedSetup = hasCompletedSetup
        self.minCreationTimestamp = minCreationTimestamp
        self.maxCreationTimestamp = maxCreationTimestamp
        self.clearTimestampRange = clearTimestampRange
        self.matchAnywhereInKeyId = matchAnywhereInKeyId
        self.checkForUpdatesOnStartup = checkForUpdatesOnStartup
    }
}
private struct CheckForUpdatesPayload: Encodable {
    let currentVersion: String?
}
private struct SetPowerTierPayload: Encodable { let tier: String }
private struct SetDeviceEnabledPayload: Encodable { let deviceKey: String; let enabled: Bool }
private struct TargetPayload: Encodable {
    let targetInput: String?
    let matchAnywhereInKeyId: Bool?
    init(targetInput: String? = nil, matchAnywhereInKeyId: Bool? = nil) {
        self.targetInput = targetInput
        self.matchAnywhereInKeyId = matchAnywhereInKeyId
    }
}
private struct RecordIdPayload: Encodable { let recordId: String }
private struct ExportMatchPayload: Encodable {
    let recordId: String
    let uid: String
    let email: String
    let passphrase: String
    let privatePath: String
    let publicPath: String
    let includeEncryptionSubkey: Bool
    let expiresAtUnix: Int64?
}
private struct InspectSyncBundlePayload: Encodable { let bundlePath: String }
private struct ExportSyncBundlePayload: Encodable {
    let outputPath: String
    let includeKeys: Bool
    let passphrase: String?
}
private struct ImportSyncBundlePayload: Encodable {
    let bundlePath: String
    let passphrase: String?
}
private struct CurveTargetPayload: Encodable {
    let deviceKeys: [String]?
    let uiIsolated: Bool
}
private struct SubmitCurvePayload: Encodable {
    let savedJsonPath: String
    let track: String
    let deviceCode: String?
    let expiresInSeconds: Int?
    let intervalSeconds: Int?
}

extension AppModel {
    public func bootstrap() async {
        guard !started else { return }
        started = true
        do {
            try await transport.start()
            startEventLoop()
            let snapshot = try await transport.sendNoParams(method: "getStatus", as: HostStatusSnapshot.self)
            applyStatus(snapshot)
            isInitialized = true
            if !snapshot.isUnlocked && snapshot.supportsAutomaticUnlock {
                await attemptAutomaticUnlock()
            }
            if !startupUpdateChecked && checkForUpdatesOnStartup {
                startupUpdateChecked = true
                _ = beginUpdateCheckTask(manual: false)
            }
        } catch {
            isInitialized = true
            handleError(error)
        }
    }

    public func attemptAutomaticUnlock() async {
        guard !isBusy else { return }
        isBusy = true
        attemptingAutoUnlock = true
        errorText = ""
        defer {
            isBusy = false
            attemptingAutoUnlock = false
        }
        do {
            let result = try await transport.sendNoParams(method: "unlockAutomatic", as: UnlockAutomaticResult.self)
            applyStatus(result.status)
        } catch {
            handleError(error)
        }
    }

    public func unlockWithPassword(_ password: String) async -> Bool {
        guard !isBusy else { return false }
        isBusy = true
        errorText = ""
        defer { isBusy = false }
        do {
            let status = try await transport.send(
                method: "unlockPassword",
                params: UnlockPasswordPayload(password: password),
                as: HostStatusSnapshot.self
            )
            applyStatus(status)
            return true
        } catch {
            handleError(error)
            return false
        }
    }

    public func lockVault() async {
        await runAction {
            let status = try await self.transport.sendNoParams(method: "lock", as: HostStatusSnapshot.self)
            self.applyStatus(status)
        }
    }

    public func setLanguage(_ code: String) async {
        loc.applySetting(code)
        selectedLanguageCode = loc.settingValue
        validateDraftTarget()
        refreshUpdateStatusText()
        onMenuBarStateChanged?()
        guard isUnlocked else { return }
        await runAction {
            let status = try await self.transport.send(
                method: "applySettings",
                params: ApplySettingsPayload(
                    targetInput: nil,
                    language: self.loc.settingValue,
                    autoPauseOnHit: nil,
                    minimizeToTrayOnClose: nil,
                    hasCompletedSetup: nil
                ),
                as: HostStatusSnapshot.self
            )
            self.applyStatus(status)
        }
    }

    public func completeSetupAndStart() async {
        guard canFinishSetup else { return }
        let target = Formatting.serializeTargetInputs(draftTargetRows, matchAnywhere: draftMatchAnywhereInKeyId)
        let matchAnywhere = draftMatchAnywhereInKeyId
        await runAction {
            let saved = try await self.transport.send(
                method: "applySettings",
                params: ApplySettingsPayload(
                    targetInput: target,
                    language: self.loc.settingValue,
                    autoPauseOnHit: self.autoPauseOnHit,
                    minimizeToTrayOnClose: self.minimizeToTrayOnClose,
                    hasCompletedSetup: true,
                    matchAnywhereInKeyId: matchAnywhere
                ),
                as: HostStatusSnapshot.self
            )
            self.applyStatus(saved)
            let started = try await self.transport.send(
                method: "startSearch",
                params: TargetPayload(targetInput: saved.settings.targetInput, matchAnywhereInKeyId: saved.settings.matchAnywhereInKeyId),
                as: HostStatusSnapshot.self
            )
            self.applyStatus(started)
        }
    }

    public func applyDraftTarget() async {
        guard canApplyDraftTarget else { return }
        let target = Formatting.serializeTargetInputs(draftTargetRows, matchAnywhere: draftMatchAnywhereInKeyId)
        let matchAnywhere = draftMatchAnywhereInKeyId
        await runAction {
            let status = try await self.transport.send(
                method: "applySettings",
                params: ApplySettingsPayload(
                    targetInput: target,
                    language: nil,
                    autoPauseOnHit: nil,
                    minimizeToTrayOnClose: nil,
                    hasCompletedSetup: true,
                    matchAnywhereInKeyId: matchAnywhere
                ),
                as: HostStatusSnapshot.self
            )
            self.applyStatus(status)
            self.flashNotice(self.loc.text("Applied"))
        }
    }

    public func setAutoPauseOnHit(_ enabled: Bool) async {
        autoPauseOnHit = enabled
        guard isUnlocked else { return }
        await runAction {
            let status = try await self.transport.send(
                method: "applySettings",
                params: ApplySettingsPayload(targetInput: nil, language: nil, autoPauseOnHit: enabled, minimizeToTrayOnClose: nil, hasCompletedSetup: nil),
                as: HostStatusSnapshot.self
            )
            self.applyStatus(status)
        }
    }

    public func setMinimizeToTray(_ enabled: Bool) async {
        minimizeToTrayOnClose = enabled
        guard isUnlocked else { return }
        await runAction {
            let status = try await self.transport.send(
                method: "applySettings",
                params: ApplySettingsPayload(targetInput: nil, language: nil, autoPauseOnHit: nil, minimizeToTrayOnClose: enabled, hasCompletedSetup: nil),
                as: HostStatusSnapshot.self
            )
            self.applyStatus(status)
        }
    }

    public func setPowerTier(_ tier: String) async {
        guard isTierSelectorEnabled && tier != displayTier else { return }
        await runAction {
            let status = try await self.transport.send(
                method: "setPowerTier",
                params: SetPowerTierPayload(tier: tier),
                as: HostStatusSnapshot.self
            )
            self.applyStatus(status)
        }
    }

    public func setDeviceEnabled(_ deviceKey: String, enabled: Bool) async {
        await runAction {
            let status = try await self.transport.send(
                method: "setDeviceEnabled",
                params: SetDeviceEnabledPayload(deviceKey: deviceKey, enabled: enabled),
                as: HostStatusSnapshot.self
            )
            self.applyStatus(status)
        }
    }

    public func primaryAction() async {
        if isSearching || isPaused {
            await stopSearch()
        } else {
            await startSearch()
        }
    }

    public func startSearch() async {
        await runAction {
            let status = try await self.transport.send(
                method: "startSearch",
                params: TargetPayload(targetInput: self.activeTargetSuffix),
                as: HostStatusSnapshot.self
            )
            self.applyStatus(status)
        }
    }

    public func pauseSearch() async {
        await runAction {
            let status = try await self.transport.sendNoParams(method: "pause", as: HostStatusSnapshot.self)
            self.applyStatus(status)
        }
    }

    public func resumeSearch() async {
        await runAction {
            let status = try await self.transport.sendNoParams(method: "resume", as: HostStatusSnapshot.self)
            self.applyStatus(status)
        }
    }

    public func stopSearch() async {
        await runAction {
            let status = try await self.transport.sendNoParams(method: "stop", as: HostStatusSnapshot.self)
            self.applyStatus(status)
        }
    }

    public func recalibrate() async {
        guard canRecalibrate else { return }
        await runAction {
            let status = try await self.transport.send(
                method: "recalibrate",
                params: TargetPayload(targetInput: self.activeTargetSuffix),
                as: HostStatusSnapshot.self
            )
            self.applyStatus(status)
            self.flashNotice(self.loc.text("Recalibrating"))
        }
    }

    public func exportMatch(
        recordId: String,
        uid: String,
        email: String,
        passphrase: String,
        privatePath: String,
        publicPath: String,
        includeEncryptionSubkey: Bool = true,
        expiresAtUnix: Int64? = nil
    ) async -> Bool {
        guard !isBusy else { return false }
        isBusy = true
        errorText = ""
        defer { isBusy = false }
        do {
            _ = try await transport.send(
                method: "exportMatch",
                params: ExportMatchPayload(
                    recordId: recordId,
                    uid: uid,
                    email: email,
                    passphrase: passphrase,
                    privatePath: privatePath,
                    publicPath: publicPath,
                    includeEncryptionSubkey: includeEncryptionSubkey,
                    expiresAtUnix: expiresAtUnix
                ),
                as: ExportMatchResult.self
            )
            flashNotice(loc.text("ExportSuccess"))
            return true
        } catch {
            handleError(error)
            return false
        }
    }

    public func applyCreationTimestampRange() async -> Bool {
        let minResult = Self.parseTimestampInput(draftMinCreationDate)
        let maxResult = Self.parseTimestampInput(draftMaxCreationDate)
        guard case .ok(let minTs) = minResult, case .ok(let maxTs) = maxResult else {
            errorText = loc.text("SettingTimestampRangeError")
            return false
        }

        let nowUnix = Int64(Date().timeIntervalSince1970)
        let upperLimit = UInt64(max(2, nowUnix + 1))
        let endExcl: UInt64 = maxTs.map { min(UInt64($0) + 1, upperLimit) } ?? upperLimit
        let startIncl: UInt64 = minTs.map { UInt64($0) } ?? (endExcl > 946_684_800 ? 946_684_800 : 1)
        if let maxTs, Int64(maxTs) > nowUnix || endExcl <= startIncl || (endExcl - startIncl) < 7 * 86_400 {
            errorText = loc.text("SettingTimestampRangeError")
            return false
        }

        var succeeded = false
        await runAction {
            let status = try await self.transport.send(
                method: "applySettings",
                params: ApplySettingsPayload(
                    minCreationTimestamp: minTs ?? 0,
                    maxCreationTimestamp: maxTs ?? 0,
                    clearTimestampRange: (minTs == nil && maxTs == nil) ? true : nil
                ),
                as: HostStatusSnapshot.self
            )
            self.applyStatus(status)
            self.flashNotice(self.loc.text("Applied"))
            succeeded = true
        }
        return succeeded
    }

    private enum TimestampParseResult {
        case ok(UInt32?)
        case invalid
    }

    private static func parseTimestampInput(_ raw: String) -> TimestampParseResult {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.isEmpty { return .ok(nil) }
        if let val = UInt32(trimmed), val >= 86_400 {
            return .ok(val)
        }
        let formatter = utcDateFormatter()
        if let date = formatter.date(from: trimmed) {
            let unix = Int64(date.timeIntervalSince1970)
            if unix >= 86_400 && unix <= Int64(UInt32.max) {
                return .ok(UInt32(unix))
            }
        }
        return .invalid
    }

    private static func formatUtcDate(_ unix: UInt32?) -> String {
        guard let unix, unix >= 86_400 else { return "" }
        return utcDateFormatter().string(from: Date(timeIntervalSince1970: TimeInterval(unix)))
    }

    private static func utcDateFormatter() -> DateFormatter {
        let f = DateFormatter()
        f.dateFormat = "yyyy-MM-dd"
        f.locale = Locale(identifier: "en_US_POSIX")
        f.timeZone = TimeZone(secondsFromGMT: 0)
        return f
    }

    public func deleteMatch(_ recordId: String) async {
        await runAction {
            let result = try await self.transport.send(
                method: "deleteMatch",
                params: RecordIdPayload(recordId: recordId),
                as: DeleteMatchResult.self
            )
            self.applyStatus(result.status)
        }
    }

    public func clearAllMatches() async {
        await runAction {
            let result = try await self.transport.sendNoParams(method: "clearMatches", as: ClearMatchesResult.self)
            self.applyStatus(result.status)
        }
    }

    public func inspectSyncBundle(bundlePath: String) async -> SyncInspectResultDto? {
        guard !isBusy else { return nil }
        isBusy = true
        errorText = ""
        defer { isBusy = false }
        do {
            return try await transport.send(
                method: "inspectSyncBundle",
                params: InspectSyncBundlePayload(bundlePath: bundlePath),
                as: SyncInspectResultDto.self
            )
        } catch {
            handleError(error)
            return nil
        }
    }

    public func exportSyncBundle(outputPath: String, includeKeys: Bool, passphrase: String?) async -> Bool {
        guard !isBusy else { return false }
        isBusy = true
        errorText = ""
        defer { isBusy = false }
        do {
            let result = try await transport.send(
                method: "exportSyncBundle",
                params: ExportSyncBundlePayload(
                    outputPath: outputPath,
                    includeKeys: includeKeys,
                    passphrase: passphrase
                ),
                as: SyncExportResultDto.self
            )
            flashNotice(loc.format("SyncExportSuccessFormat", String(result.exportedKeysCount)))
            return true
        } catch {
            handleError(error)
            return false
        }
    }

    public func importSyncBundle(bundlePath: String, passphrase: String?) async -> Bool {
        guard !isBusy else { return false }
        isBusy = true
        errorText = ""
        defer { isBusy = false }
        do {
            let result = try await transport.send(
                method: "importSyncBundle",
                params: ImportSyncBundlePayload(
                    bundlePath: bundlePath,
                    passphrase: passphrase
                ),
                as: SyncImportResultDto.self
            )
            applyStatus(result.status)
            let addedText = NumberFormatter.localizedString(
                from: NSNumber(value: result.addedCandidates),
                number: .decimal
            )
            flashNotice(loc.format("SyncImportSuccessFormat", addedText, String(result.importedKeysCount)))
            return true
        } catch {
            handleError(error)
            return false
        }
    }

    public func setCheckForUpdatesOnStartup(_ enabled: Bool) async {
        checkForUpdatesOnStartup = enabled
        guard isUnlocked else { return }
        await runAction {
            let status = try await self.transport.send(
                method: "applySettings",
                params: ApplySettingsPayload(checkForUpdatesOnStartup: enabled),
                as: HostStatusSnapshot.self
            )
            self.applyStatus(status)
        }
    }

    public func checkForUpdates(manual: Bool) async {
        let task = beginUpdateCheckTask(manual: manual)
        await task.value
    }

    @discardableResult
    internal func beginUpdateCheckTask(manual: Bool) -> Task<Void, Never> {
        if let existing = updateCheckTask {
            if manual {
                lastUpdateWasManual = true
                updateStatusText = loc.text("UpdateChecking")
            }
            return existing
        }

        let task = Task { [weak self] in
            guard let self else { return }
            self.isCheckingForUpdates = true
            self.lastUpdateWasManual = manual
            if manual {
                self.updateStatusText = self.loc.text("UpdateChecking")
            }
            defer {
                self.isCheckingForUpdates = false
                self.updateCheckTask = nil
            }
            do {
                let result = try await self.transport.send(
                    method: "checkForUpdates",
                    params: CheckForUpdatesPayload(currentVersion: self.appVersion),
                    as: HostUpdateCheckDto.self
                )
                guard !Task.isCancelled else { return }
                self.lastUpdateResult = result
                self.applyUpdateCheckResult(result, manual: self.lastUpdateWasManual)
            } catch {
                guard !Task.isCancelled else { return }
                self.lastUpdateResult = HostUpdateCheckDto(
                    status: "Failed",
                    currentVersion: self.appVersion,
                    latestVersion: nil,
                    releaseUrl: nil,
                    errorMessage: error.localizedDescription
                )
                self.isUpdateAvailable = false
                self.latestAvailableVersion = nil
                self.updateReleaseUrl = nil
                self.isUpdateBannerVisible = false
                self.updateStatusText = self.lastUpdateWasManual ? self.loc.text("UpdateCheckFailed") : ""
            }
        }
        updateCheckTask = task
        return task
    }

    public func dismissUpdateBanner() {
        isUpdateBannerVisible = false
    }

    internal func applyUpdateCheckResult(_ result: HostUpdateCheckDto, manual: Bool) {
        if result.status == "UpdateAvailable",
           let latest = result.latestVersion, !latest.isEmpty,
           Self.isSafeExternalUrl(result.releaseUrl) {
            isUpdateAvailable = true
            latestAvailableVersion = latest
            updateReleaseUrl = result.releaseUrl
            updateStatusText = loc.format("UpdateAvailableFormat", latest)
            isUpdateBannerVisible = true
            return
        }

        isUpdateAvailable = false
        latestAvailableVersion = nil
        updateReleaseUrl = nil
        isUpdateBannerVisible = false
        if result.status == "UpToDate" {
            updateStatusText = manual ? loc.text("UpdateUpToDate") : ""
        } else {
            updateStatusText = manual ? loc.text("UpdateCheckFailed") : ""
        }
    }

    internal func refreshUpdateStatusText() {
        if isCheckingForUpdates {
            updateStatusText = loc.text("UpdateChecking")
        } else if let last = lastUpdateResult {
            let wasBannerVisible = isUpdateBannerVisible
            applyUpdateCheckResult(last, manual: lastUpdateWasManual)
            if !wasBannerVisible && isUpdateAvailable {
                isUpdateBannerVisible = false
            }
        }
    }

    public func flashNotice(_ message: String) {
        transientNotice = message
        noticeTask?.cancel()
        noticeTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 2_600_000_000)
            guard !Task.isCancelled else { return }
            if self?.transientNotice == message {
                self?.transientNotice = ""
            }
        }
    }

    public func prepareForQuit() async {
        eventTask?.cancel()
        updateCheckTask?.cancel()
        powerManager.setActive(false)
        sleepProtected = powerManager.sleepProtected
        await transport.shutdown()
    }

    private func runAction(_ body: @escaping () async throws -> Void) async {
        guard !isBusy else { return }
        isBusy = true
        errorText = ""
        defer { isBusy = false }
        do {
            try await body()
        } catch {
            handleError(error)
        }
    }

    private func startEventLoop() {
        eventTask?.cancel()
        eventTask = Task { [weak self] in
            guard let self else { return }
            for await event in self.transport.events {
                if Task.isCancelled { break }
                switch event {
                case .telemetry(let snap):
                    self.applyTelemetry(snap)
                case .matchFound(let match):
                    if !self.matches.contains(where: { $0.id == match.id }) {
                        self.matches.insert(match, at: 0)
                    }
                    self.onMatchNotification?(match.formattedKeyId)
                    self.onMenuBarStateChanged?()
                case .milestoneFound(let milestone):
                    self.milestones.removeAll { $0.id == milestone.id }
                    self.milestones.insert(milestone, at: 0)
                case .curveProgress(let prog):
                    let pct = Int((prog.overallFraction * 100.0).rounded())
                    if abs(pct - self.curveProgressPercent) >= 5 || pct == 0 || pct == 100 {
                        self.curveProgressPercent = pct
                        if self.isMeasuringCurve {
                            self.menuBarTitle = "\(pct)%"
                            self.onMenuBarStateChanged?()
                        }
                    }
                case .terminated(let code, _):
                    self.powerManager.setActive(false)
                    self.sleepProtected = self.powerManager.sleepProtected
                    self.errorText = "\(self.loc.text("OperationFailed")) (host exit \(code))"
                    self.onMenuBarStateChanged?()
                }
            }
        }
    }

    internal func applyStatus(_ status: HostStatusSnapshot) {
        if !status.appVersion.isEmpty {
            appVersion = status.appVersion
        } else if let bundleVersion = Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String,
                  !bundleVersion.isEmpty {
            appVersion = bundleVersion
        }
        dataDirectory = status.dataDirectory
        isUnlocked = status.isUnlocked
        supportsAutomaticUnlock = status.supportsAutomaticUnlock
        hasAutomaticMetadata = status.hasAutomaticMetadata
        hasLegacyVault = status.hasLegacyVault
        vaultMode = status.vaultMode
        devices = status.devices
        gpuDiagnostics = status.gpuDiagnostics
        matches = status.matches
        milestones = status.milestones ?? []
        enableProgressiveLadder = status.settings.enableProgressiveLadder ?? false
        needsFullCalibration = status.needsFullCalibration

        loc.applySetting(status.settings.language)
        selectedLanguageCode = loc.settingValue
        autoPauseOnHit = status.settings.autoPauseOnHit
        minimizeToTrayOnClose = status.settings.minimizeToTrayOnClose
        checkForUpdatesOnStartup = status.settings.checkForUpdatesOnStartup ?? true
        draftMinCreationDate = Self.formatUtcDate(status.settings.minCreationTimestamp)
        draftMaxCreationDate = Self.formatUtcDate(status.settings.maxCreationTimestamp)

        if case .valid(let parsed) = Formatting.validateTargetPatterns(
            [status.settings.targetInput],
            matchAnywhere: status.settings.matchAnywhereInKeyId ?? false
        ) {
            let previousSuffix = activeTargetSuffix
            activeParsedPattern = parsed
            activeTargetSuffix = parsed.serializedInput
            activeFormattedPreview = status.settings.formattedTargetPreview ?? parsed.formattedDisplay
            activeTargetTooltip = parsed.fullSummaryDisplay
            activeFixedHexLength = parsed.fixedHexLength
            if draftTargetInput.isEmpty || (!showSetupWizard && parsed.serializedInput != previousSuffix) {
                loadDraftRows(from: parsed.serializedInput, matchAnywhereOverride: parsed.matchAnywhereInKeyId)
            }
            showSetupWizard = status.isUnlocked && !status.settings.hasCompletedSetup
        } else {
            activeParsedPattern = nil
            activeTargetSuffix = ""
            activeFormattedPreview = "**** **** **** ****"
            activeTargetTooltip = ""
            activeFixedHexLength = 0
            showSetupWizard = status.isUnlocked
        }
        validateDraftTarget()

        if let t = status.telemetry {
            applyTelemetry(t)
        } else {
            applyTelemetry(HostTelemetryDto())
        }

        if status.isUnlocked && devices.isEmpty {
            errorText = loc.text("NoGpuError")
        }
    }

    internal func applyTelemetry(_ t: HostTelemetryDto) {
        telemetry = t
        if !t.devices.isEmpty {
            devices = t.devices
        }

        let activeCompute = t.state == "Running" || t.state == "Calibrating"
        powerManager.setActive(activeCompute)
        sleepProtected = powerManager.sleepProtected

        if t.vaultIsFull {
            errorText = loc.text("VaultFullError")
        } else if let msg = t.errorMessage, !msg.isEmpty {
            switch t.failure {
            case "SaveFailed": errorText = loc.text("VaultSaveFailedError")
            case "IncompleteResults": errorText = loc.text("IncompleteSearchResultsError")
            default: errorText = msg
            }
        } else if activeCompute && hasHardwareGpu && t.state != "Faulted" {
            errorText = ""
        }

        updateMenuBarTitle(t, now: Date())
    }

    public func checkCurveContention(deviceKeys: [String]?) async throws -> CurveContentionDto {
        try await transport.send(
            method: "checkCurveContention",
            params: CurveTargetPayload(deviceKeys: deviceKeys, uiIsolated: true),
            as: CurveContentionDto.self
        )
    }

    public func runCurveBenchmark(deviceKeys: [String]?) async throws -> CurveCompletedDto {
        guard !isMeasuringCurve else {
            throw HostError(code: "invalid_state", message: "Curve benchmark is already running.")
        }
        isMeasuringCurve = true
        curveProgressPercent = 0
        menuBarTitle = "0%"
        powerManager.setActive(true)
        sleepProtected = powerManager.sleepProtected
        onCurveWindowIsolationChanged?(true)
        onMenuBarStateChanged?()
        defer {
            isMeasuringCurve = false
            curveProgressPercent = 0
            menuBarTitle = ""
            powerManager.setActive(isSearching)
            sleepProtected = powerManager.sleepProtected
            onCurveWindowIsolationChanged?(false)
            onMenuBarStateChanged?()
        }
        return try await transport.send(
            method: "startCurveBenchmark",
            params: CurveTargetPayload(deviceKeys: deviceKeys, uiIsolated: true),
            as: CurveCompletedDto.self
        )
    }

    public func cancelCurveBenchmark() async {
        _ = try? await transport.sendNoParams(method: "cancelCurveBenchmark", as: HostStatusSnapshot.self)
    }

    public func startCurveGitHubAuth() async throws -> CurveDeviceAuthDto {
        try await transport.sendNoParams(method: "startCurveGitHubAuth", as: CurveDeviceAuthDto.self)
    }

    public func submitCurveBenchmark(
        savedJsonPath: String,
        track: String,
        auth: CurveDeviceAuthDto? = nil
    ) async throws -> CurveSubmitResultDto {
        try await transport.send(
            method: "submitCurveBenchmark",
            params: SubmitCurvePayload(
                savedJsonPath: savedJsonPath,
                track: track,
                deviceCode: auth?.deviceCode,
                expiresInSeconds: auth?.expiresInSeconds,
                intervalSeconds: auth?.intervalSeconds
            ),
            as: CurveSubmitResultDto.self
        )
    }

    internal func handleError(_ error: Error) {
        guard let hostErr = error as? HostError else {
            errorText = error.localizedDescription
            return
        }
        switch hostErr.code {
        case "system_vault_failed":
            errorText = loc.text("SystemVaultFailed")
        case "invalid_password":
            errorText = loc.text("UnlockFailed")
        case "backend_error":
            errorText = loc.text("BackendError")
        case "invalid_argument":
            errorText = hostErr.message
        default:
            errorText = hostErr.message.isEmpty ? loc.text("OperationFailed") : hostErr.message
        }
    }
}
