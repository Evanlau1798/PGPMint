import Foundation
import Testing
@testable import PGPMintMacCore

@Suite("PGPMintMacCore")
struct PGPMintMacCoreTests {
    @Test
    func formattingParityMatchesCoreHelpers() {
        #expect(Formatting.formatHashRateValue(0) == "0.00")
        #expect(Formatting.formatHashRateUnit(0) == "GH/s")
        #expect(Formatting.formatHashRateValue(2_242_700_000) == "2.24")
        #expect(Formatting.formatHashRateUnit(2_242_700_000) == "GH/s")
        #expect(Formatting.formatHashRateCompact(5_400_000) == "5.4 MH/s")
        #expect(Formatting.formatCheckedCount(9_999) == "9,999 H")
        #expect(Formatting.formatCheckedCount(10_000) == "1.00 \u{00D7} 10^4 H")
        #expect(Formatting.formatProbability(0.12345) == "12.35%")
        #expect(Formatting.formatEta(seconds: nil, isChinese: false) == "\u{2014}")
        #expect(Formatting.formatEta(seconds: 42.3, isChinese: false) == "~42.3s")
        #expect(Formatting.formatEta(seconds: 42.3, isChinese: true) == "~42.3 \u{79D2}")
        #expect(Formatting.formatEtaCompact(seconds: nil) == "\u{2014}")
        #expect(Formatting.formatEtaCompact(seconds: 0.4) == "<1s")
        #expect(Formatting.formatEtaCompact(seconds: 42.3) == "~42s")
        #expect(Formatting.formatEtaCompact(seconds: 59.6) == "~1m00s")
        #expect(Formatting.formatEtaCompact(seconds: 487.2) == "~8m07s")
        #expect(Formatting.formatEtaCompact(seconds: 3599.6) == "~1h00m")
        #expect(Formatting.formatEtaCompact(seconds: 7804.0) == "~2h10m")
        #expect(Formatting.formatEtaCompact(seconds: 86_399.0) == "~1d00h")
        #expect(Formatting.formatEtaCompact(seconds: 34.7 * 3600.0) == "~1d11h")
        #expect(Formatting.formatEtaCompact(seconds: 765.5 * 86_400.0) == "~2y35d")
        #expect(Formatting.formatEtaCompact(seconds: 2_000_000 * 365.25 * 86_400.0) == ">1My")
        let samplePred = HostTimePredictionDto(
            effectiveHps: 25_000_000_000,
            nextMilestoneProbability: 0.50,
            remainingToMilestoneSeconds: 7804,
            displayWaitSeconds: 7804,
            medianWaitSeconds: 10_500,
            meanWaitSeconds: 15_120,
            p90WaitSeconds: 34_860,
            p99WaitSeconds: 69_720
        )
        let sampleTip = Formatting.buildEtaTooltip(samplePred, strings: .english)
        #expect(sampleTip != nil)
        #expect(sampleTip?.contains("50%") == true)
        #expect(sampleTip?.contains("~2h10m") == true)
        #expect(sampleTip?.contains("25.00 GH/s") == true)
        #expect(Formatting.formatKeyIdSpaced("0123456789ABCDEF") == "0123 4567 89AB CDEF")

        #expect(
            Formatting.validateKeyIdSuffix("dead beef")
                == .valid(suffix: "DEADBEEF", canonicalMask: "********DEADBEEF", formattedDisplay: "**** **** DEAD BEEF", fixedHexLength: 8)
        )
        #expect(
            Formatting.validateKeyIdSuffix("CAFE*123")
                == .valid(suffix: "CAFE*123", canonicalMask: "********CAFE*123", formattedDisplay: "**** **** CAFE *123", fixedHexLength: 7)
        )
        #expect(
            Formatting.validateKeyIdSuffix("DEAD************")
                == .valid(suffix: "DEAD************", canonicalMask: "DEAD************", formattedDisplay: "DEAD **** **** ****", fixedHexLength: 4)
        )
        #expect(Formatting.validateKeyIdSuffix("****") == .invalidCharacters)
        #expect(Formatting.validateKeyIdSuffix("XYZ") == .invalidCharacters)
        #expect(Formatting.validateKeyIdSuffix("0123456789ABCDEF0") == .tooLong)

        if case .valid(let sliding) = Formatting.validateTargetPatterns(["1145141919810"], matchAnywhere: true) {
            #expect(sliding.serializedInput == "~1145141919810")
            #expect(sliding.effectiveRuleCount == 4)
            #expect(sliding.matchAnywhereInKeyId)
            #expect(sliding.matchesKeyIdHex("1145141919810ABC"))
            #expect(sliding.matchesKeyIdHex("ABC1145141919810"))
            #expect(!sliding.matchesKeyIdHex("0000000000000000"))
        } else {
            Issue.record("Expected valid sliding pattern")
        }

        if case .valid(let multi) = Formatting.validateTargetPatterns(["DEADBEEF", "CAFEBABE"], matchAnywhere: false) {
            #expect(multi.serializedInput == "DEADBEEF,CAFEBABE")
            #expect(multi.effectiveRuleCount == 2)
            #expect(multi.matchesKeyIdHex("00000000DEADBEEF"))
            #expect(multi.matchesKeyIdHex("11111111CAFEBABE"))
        } else {
            Issue.record("Expected valid multi-target pattern")
        }

        #expect(Formatting.validateTargetPatterns(["AA", "BB", "CC", "DD", "EE"], matchAnywhere: true) == .tooManyRules)
        let split = Formatting.splitSerializedInput("~DEADBEEF,CAFEBABE")
        #expect(split.matchAnywhere)
        #expect(split.entries == ["DEADBEEF", "CAFEBABE"])
    }

    @Test
    @MainActor
    func localizationLoadsAllBuiltInLocalesAndDisambiguatesSystemLanguage() {
        let loc = LocalizationStore()
        #expect(loc.languageOptions.count == 11)
        #expect(loc.languageOptions.map(\.code) == [
            "auto", "en-US", "zh-Hant", "zh-Hans", "ja-JP", "ko-KR", "de-DE", "fr-FR", "es-ES", "pt-BR", "ru-RU"
        ])

        loc.applySetting("en-US")
        #expect(loc.text("Start") == "Start")
        #expect(loc.text("SystemVaultHint").contains("login keychain"))
        #expect(Formatting.formatEta(seconds: 5_400, formats: loc.etaFormats) == "~1.5h")

        loc.applySetting("zh-Hant")
        #expect(loc.text("Start") == "\u{958B}\u{59CB}")
        #expect(loc.isChinese)

        loc.applySetting("zh-Hans")
        #expect(loc.text("Start") == "\u{5F00}\u{59CB}")
        #expect(loc.isChinese)
        #expect(Formatting.formatEta(seconds: 5_400, formats: loc.etaFormats) == "~1.5 \u{5C0F}\u{65F6}")

        loc.applySetting("ja-JP")
        #expect(loc.text("Start") == "\u{958B}\u{59CB}")
        #expect(loc.text("SystemVaultFailed").contains("macOS"))
        #expect(Formatting.formatEta(seconds: 42.3, formats: loc.etaFormats) == "~42.3\u{79D2}")

        loc.applySetting("ko-KR")
        #expect(loc.text("Start") == "\u{C2DC}\u{C791}")
        #expect(Formatting.formatEta(seconds: 42.3, formats: loc.etaFormats) == "~42.3\u{CD08}")

        loc.applySetting("de-DE")
        #expect(loc.text("Settings") == "Einstellungen")
        #expect(Formatting.formatEta(seconds: 5_400, formats: loc.etaFormats) == "~1.5 Std.")

        loc.applySetting("fr-FR")
        #expect(loc.text("Settings") == "Param\u{00E8}tres")

        loc.applySetting("es-ES")
        #expect(loc.text("Settings") == "Configuraci\u{00F3}n")

        loc.applySetting("pt-BR")
        #expect(loc.text("Settings") == "Configura\u{00E7}\u{00F5}es")

        loc.applySetting("ru-RU")
        #expect(loc.text("Settings") == "\u{041D}\u{0430}\u{0441}\u{0442}\u{0440}\u{043E}\u{0439}\u{043A}\u{0438}")
        #expect(Formatting.formatEta(seconds: 2_000_000 * 365.25 * 86_400, formats: loc.etaFormats) == ">1 \u{043C}\u{043B}\u{043D} \u{043B}.")

        #expect(LocalizationStore.detectSystemLanguage(preferredLanguages: ["zh-TW"]) == "zh-Hant")
        #expect(LocalizationStore.detectSystemLanguage(preferredLanguages: ["zh-HK"]) == "zh-Hant")
        #expect(LocalizationStore.detectSystemLanguage(preferredLanguages: ["zh-Hant-TW"]) == "zh-Hant")
        #expect(LocalizationStore.detectSystemLanguage(preferredLanguages: ["zh-CN"]) == "zh-Hans")
        #expect(LocalizationStore.detectSystemLanguage(preferredLanguages: ["zh-Hans-CN"]) == "zh-Hans")
        #expect(LocalizationStore.detectSystemLanguage(preferredLanguages: ["ja-JP"]) == "ja-JP")
        #expect(LocalizationStore.detectSystemLanguage(preferredLanguages: ["ko"]) == "ko-KR")
        #expect(LocalizationStore.detectSystemLanguage(preferredLanguages: ["de-AT"]) == "de-DE")
        #expect(LocalizationStore.detectSystemLanguage(preferredLanguages: ["fr-CA"]) == "fr-FR")
        #expect(LocalizationStore.detectSystemLanguage(preferredLanguages: ["es-MX"]) == "es-ES")
        #expect(LocalizationStore.detectSystemLanguage(preferredLanguages: ["pt-PT"]) == "pt-BR")
        #expect(LocalizationStore.detectSystemLanguage(preferredLanguages: ["ru"]) == "ru-RU")
        #expect(LocalizationStore.detectSystemLanguage(preferredLanguages: ["sv-SE"]) == "en-US")
    }

    @Test
    @MainActor
    func appModelHonestPowerBadgeAndMenuBarOneHzThrottle() async {
        let mock = MockHostTransport()
        let power = NullPowerActivityManager()
        let loc = LocalizationStore()
        loc.applySetting("en-US")
        let model = AppModel(transport: mock, loc: loc, powerManager: power)

        await model.bootstrap()
        #expect(model.isUnlocked)
        #expect(model.showSetupWizard)

        model.draftTargetInput = "CAFE"
        #expect(model.canFinishSetup)
        await model.completeSetupAndStart()
        #expect(!model.showSetupWizard)

        let t0 = Date(timeIntervalSince1970: 1000)
        let runningNoSensor = HostTelemetryDto(
            state: "Running",
            totalActualHps: 2_240_000_000,
            totalBaselineHps: 2_250_000_000,
            allEnabledFullyCalibrated: true,
            activeTier: "Max",
            totalPowerWatts: 0,
            hasPowerSensor: false
        )
        model.updateMenuBarTitle(runningNoSensor, now: t0)
        #expect(model.menuBarTitle == "2.24 GH/s")

        let runningFaster = HostTelemetryDto(
            state: "Running",
            totalActualHps: 2_500_000_000,
            totalBaselineHps: 2_250_000_000,
            allEnabledFullyCalibrated: true,
            activeTier: "Max",
            totalPowerWatts: 0,
            hasPowerSensor: false
        )
        model.updateMenuBarTitle(runningFaster, now: t0.addingTimeInterval(0.3))
        #expect(model.menuBarTitle == "2.24 GH/s")

        model.updateMenuBarTitle(runningFaster, now: t0.addingTimeInterval(1.1))
        #expect(model.menuBarTitle == "2.50 GH/s")

        model.telemetry = runningFaster
        #expect(model.efficiencyBadgeText == "Max")
        #expect(model.efficiencyBadgeTooltip == nil)
        #expect(!model.efficiencyBadgeText.contains("W"))
    }

    @Test
    func processHostTransportReadsShortPipeResponseWithoutBlocking() async throws {
        // Regression test: interactive stdout pipes must return immediately on short (< 16 KB) lines without waiting for EOF.
        let script = """
        while IFS= read -r line; do
          case "$line" in
            *shutdown*) exit 0 ;;
            *) printf '{"type":"response","id":"1","ok":true,"result":{"privatePath":"/tmp/a","publicPath":"/tmp/b"}}\\n' ;;
          esac
        done
        """
        let transport = ProcessHostTransport(
            executableOverride: URL(fileURLWithPath: "/bin/sh"),
            extraArguments: ["-c", script]
        )
        try await transport.start()
        let result = try await transport.sendNoParams(method: "ping", as: ExportMatchResult.self)
        #expect(result.privatePath == "/tmp/a")
        #expect(result.publicPath == "/tmp/b")
        await transport.shutdown()
    }

    @Test
    @MainActor
    func updateCheckBannerAndExternalUrlSafetyWorkInAppModel() async {
        let transport = MockHostTransport()
        let model = AppModel(transport: transport)
        await model.bootstrap()

        #expect(model.formattedAppVersion == "PGPMint v1.4.1")
        #expect(AppModel.isSafeExternalUrl(AppModel.repositoryUrlString))
        #expect(AppModel.isSafeExternalUrl(AppModel.authorXUrlString))
        #expect(AppModel.isSafeExternalUrl("https://github.com/Evanlau1798/PGPMint/releases/tag/v1.5.0"))
        #expect(!AppModel.isSafeExternalUrl("https://github.com/Evanlau1798/PGPMint/releases/../../other/repo"))
        #expect(!AppModel.isSafeExternalUrl("https://evil.example/PGPMint/releases/tag/v1.5.0"))

        await model.checkForUpdates(manual: true)
        #expect(model.isUpdateAvailable)
        #expect(model.isUpdateBannerVisible)
        #expect(model.latestAvailableVersion == "1.5.0")
        #expect(model.updateReleaseUrl == "https://github.com/Evanlau1798/PGPMint/releases/tag/v1.5.0")

        model.dismissUpdateBanner()
        #expect(!model.isUpdateBannerVisible)
    }
}

private final class MockHostTransport: HostTransport, @unchecked Sendable {
    let events: AsyncStream<HostEventMessage>
    private let continuation: AsyncStream<HostEventMessage>.Continuation
    private var unlocked = false
    private var settings = HostSettingsDto()
    private var state = "Idle"

    init() {
        var cont: AsyncStream<HostEventMessage>.Continuation!
        self.events = AsyncStream { cont = $0 }
        self.continuation = cont
    }

    func start() async throws {}
    func shutdown() async { continuation.finish() }

    func sendNoParams<R: Decodable>(method: String, as type: R.Type) async throws -> R {
        try await send(method: method, params: Optional<Int>.none, as: type)
    }

    func send<P: Encodable, R: Decodable>(method: String, params: P?, as type: R.Type) async throws -> R {
        switch method {
        case "getStatus":
            return try recast(makeStatus(), to: type)
        case "unlockAutomatic":
            unlocked = true
            return try recast(UnlockAutomaticResult(unlocked: true, status: makeStatus()), to: type)
        case "applySettings":
            settings = HostSettingsDto(hasCompletedSetup: true, targetInput: "CAFE", language: "en-US", autoPauseOnHit: true, minimizeToTrayOnClose: true, powerTier: "Max")
            return try recast(makeStatus(), to: type)
        case "startSearch":
            state = "Running"
            return try recast(makeStatus(), to: type)
        case "stop":
            state = "Idle"
            return try recast(makeStatus(), to: type)
        case "checkForUpdates":
            let dto = HostUpdateCheckDto(
                status: "UpdateAvailable",
                currentVersion: "1.4.1",
                latestVersion: "1.5.0",
                releaseUrl: "https://github.com/Evanlau1798/PGPMint/releases/tag/v1.5.0",
                errorMessage: nil
            )
            return try recast(dto, to: type)
        default:
            return try recast(makeStatus(), to: type)
        }
    }

    private func makeStatus() -> HostStatusSnapshot {
        let gpu = HostDeviceDto(deviceKey: "vulkan:m3", name: "Apple M3", backendName: "Vulkan")
        return HostStatusSnapshot(
            appVersion: "1.4.1",
            dataDirectory: "/tmp/pgpmint-test",
            isUnlocked: unlocked,
            supportsAutomaticUnlock: true,
            vaultMode: unlocked ? "automatic" : "none",
            settings: settings,
            devices: unlocked ? [gpu] : [],
            telemetry: unlocked ? HostTelemetryDto(state: state, devices: [gpu]) : nil
        )
    }

    private func recast<T: Encodable, R: Decodable>(_ value: T, to type: R.Type) throws -> R {
        let data = try JSONEncoder().encode(value)
        return try JSONDecoder().decode(type, from: data)
    }
}
