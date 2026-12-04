import SwiftUI
import AppKit
import UniformTypeIdentifiers
import PGPMintMacCore

private enum SyncSheetMode: Identifiable {
    case exportOptions(outputPath: String)
    case importPassphrase(bundlePath: String)

    var id: String {
        switch self {
        case .exportOptions(let p): return "export:\(p)"
        case .importPassphrase(let p): return "import:\(p)"
        }
    }
}

struct SettingsView: View {
    @Bindable var model: AppModel
    @State private var syncSheetMode: SyncSheetMode?
    @State private var syncIncludeKeys = true
    @State private var syncPassphrase = ""

    var body: some View {
        ScrollView {
            VStack(spacing: 12) {
                SurfaceCard {
                    HStack {
                        Text(model.loc.text("SectionLanguage"))
                            .font(.system(size: 13, weight: .semibold))
                        Spacer()
                        Picker(model.loc.text("SectionLanguage"), selection: Binding(
                            get: { model.selectedLanguageCode },
                            set: { code in Task { await model.setLanguage(code) } }
                        )) {
                            ForEach(model.loc.languageOptions) { opt in
                                Text(opt.displayName).tag(opt.code)
                            }
                        }
                        .labelsHidden()
                        .fixedSize()
                    }
                }

                if model.isUnlocked {
                    SurfaceCard {
                        VStack(spacing: 10) {
                            HStack(spacing: 6) {
                                Text(model.loc.text("SectionTarget"))
                                    .font(.system(size: 13, weight: .semibold))
                                HelpCircleButton(text: model.loc.text("SuffixRuleHint"))
                                Spacer()
                                Button {
                                    model.addDraftTargetRow()
                                } label: {
                                    Image(systemName: "plus")
                                        .font(.system(size: 12.5, weight: .semibold))
                                }
                                .buttonStyle(.borderless)
                                .disabled(!model.canAddDraftTargetRow)
                                .help(model.loc.text("TargetAddButton"))
                                .accessibilityLabel(model.loc.text("TargetAddButton"))
                            }

                            Text(model.draftFormattedPreview)
                                .font(.system(size: 20, weight: .semibold, design: .monospaced))
                                .tracking(1.1)

                            VStack(spacing: 6) {
                                ForEach(Array(model.draftTargetRows.indices), id: \.self) { index in
                                    HStack(spacing: 6) {
                                        TextField(
                                            model.loc.text("TargetPlaceholder"),
                                            text: Binding(
                                                get: { index < model.draftTargetRows.count ? model.draftTargetRows[index] : "" },
                                                set: { model.updateDraftTargetRow(at: index, text: $0) }
                                            )
                                        )
                                        .textFieldStyle(.roundedBorder)
                                        .font(.system(size: 14, design: .monospaced))
                                        .multilineTextAlignment(.center)
                                        .disabled(!model.canEditTarget)

                                        if model.draftTargetRows.count > 1 {
                                            Button {
                                                model.removeDraftTargetRow(at: index)
                                            } label: {
                                                Image(systemName: "minus.circle")
                                                    .font(.system(size: 13))
                                            }
                                            .buttonStyle(.borderless)
                                            .disabled(!model.canEditTarget)
                                            .help(model.loc.text("TargetRemoveTooltip"))
                                        }
                                    }
                                }
                            }
                            .padding(2)
                            .overlay(
                                RoundedRectangle(cornerRadius: 6)
                                    .strokeBorder(model.hasDraftError ? Color.red : Color.clear, lineWidth: 1.5)
                            )

                            HStack(spacing: 6) {
                                Toggle(isOn: $model.draftMatchAnywhereInKeyId) {
                                    Text(model.loc.text("TargetMatchAnywhereLabel"))
                                        .font(.system(size: 12.5))
                                }
                                .toggleStyle(.switch)
                                .controlSize(.small)
                                .disabled(!model.canEditTarget)

                                HelpCircleButton(text: model.loc.text("TargetMatchAnywhereHint"))

                                Spacer()

                                Button(model.loc.text("Apply")) {
                                    Task { await model.applyDraftTarget() }
                                }
                                .buttonStyle(.borderedProminent)
                                .disabled(!model.canApplyDraftTarget)
                            }

                            if model.hasDraftError && !model.draftErrorText.isEmpty {
                                Text(model.draftErrorText)
                                    .font(.system(size: 12))
                                    .foregroundStyle(.red)
                            }

                            Divider()

                            HStack(spacing: 6) {
                                Text(model.loc.text("SettingTimestampRange"))
                                    .font(.system(size: 12.5, weight: .semibold))
                                HelpCircleButton(text: model.loc.text("SettingTimestampRangeError"))
                                Spacer()
                            }

                            HStack(spacing: 8) {
                                TextField(model.loc.text("SettingTimestampSincePlaceholder"), text: $model.draftMinCreationDate)
                                    .textFieldStyle(.roundedBorder)
                                    .font(.system(size: 12, design: .monospaced))
                                    .disabled(!model.canEditTarget)
                                TextField(model.loc.text("SettingTimestampUntilPlaceholder"), text: $model.draftMaxCreationDate)
                                    .textFieldStyle(.roundedBorder)
                                    .font(.system(size: 12, design: .monospaced))
                                    .disabled(!model.canEditTarget)
                                Button(model.loc.text("Apply")) {
                                    Task { _ = await model.applyCreationTimestampRange() }
                                }
                                .buttonStyle(.bordered)
                                .disabled(!model.canEditTarget)
                            }
                        }
                    }

                    SurfaceCard {
                        VStack(alignment: .leading, spacing: 10) {
                            Text(model.loc.text("SectionPreferences"))
                                .font(.system(size: 13, weight: .semibold))

                            Toggle(model.loc.text("SettingAutoPauseOnHit"), isOn: Binding(
                                get: { model.autoPauseOnHit },
                                set: { enabled in Task { await model.setAutoPauseOnHit(enabled) } }
                            ))

                            Toggle(model.loc.text("SettingMinimizeToTray"), isOn: Binding(
                                get: { model.minimizeToTrayOnClose },
                                set: { enabled in Task { await model.setMinimizeToTray(enabled) } }
                            ))
                        }
                    }

                    SurfaceCard {
                        VStack(alignment: .leading, spacing: 10) {
                            HStack {
                                Text(model.loc.text("SectionGpus"))
                                    .font(.system(size: 13, weight: .semibold))
                                Spacer()
                                Button(model.loc.text("Recalibrate")) {
                                    Task { await model.recalibrate() }
                                }
                                .buttonStyle(.bordered)
                                .controlSize(.small)
                                .disabled(!model.canRecalibrate)
                            }

                            if model.devices.isEmpty {
                                Text(model.loc.text("NoGpuError"))
                                    .font(.system(size: 12.5))
                                    .foregroundStyle(.red)
                            } else {
                                ForEach(model.devices) { gpu in
                                    HStack(spacing: 8) {
                                        Toggle(isOn: Binding(
                                            get: { gpu.isEnabled },
                                            set: { enabled in Task { await model.setDeviceEnabled(gpu.deviceKey, enabled: enabled) } }
                                        )) {
                                            VStack(alignment: .leading, spacing: 2) {
                                                Text(gpu.name)
                                                    .font(.system(size: 13))
                                                    .lineLimit(1)
                                                if model.isSearching && gpu.isEnabled && gpu.actualHps > 0 {
                                                    Text(Formatting.formatHashRateCompact(gpu.actualHps))
                                                        .font(.system(size: 11, design: .monospaced))
                                                        .foregroundStyle(.secondary)
                                                } else if let err = gpu.error, !err.isEmpty {
                                                    Text(err)
                                                        .font(.system(size: 11))
                                                        .foregroundStyle(.red)
                                                }
                                            }
                                        }
                                        .toggleStyle(.checkbox)
                                        .disabled(model.devices.count <= 1 || !model.canEditTarget)

                                        Spacer()
                                        BackendBadgeView(name: gpu.backendName)
                                    }
                                }
                            }

                            if model.devices.isEmpty && !model.gpuDiagnostics.isEmpty {
                                Text(model.gpuDiagnostics.joined(separator: "\n"))
                                    .font(.system(size: 11, design: .monospaced))
                                    .foregroundStyle(.secondary)
                                    .textSelection(.enabled)
                            }
                        }
                    }

                    SurfaceCard {
                        VStack(alignment: .leading, spacing: 10) {
                            Text(model.loc.text("SectionSync"))
                                .font(.system(size: 13, weight: .semibold))

                            HStack(spacing: 10) {
                                Button(model.loc.text("SyncExportButton")) {
                                    startExportSync()
                                }
                                .buttonStyle(.bordered)
                                .disabled(model.isBusy)

                                Button(model.loc.text("SyncImportButton")) {
                                    startImportSync()
                                }
                                .buttonStyle(.bordered)
                                .disabled(model.isBusy)
                            }
                        }
                    }

                    SurfaceCard {
                        VStack(alignment: .leading, spacing: 8) {
                            Text(model.loc.text("DataDirectory"))
                                .font(.system(size: 13, weight: .semibold))
                            Text(model.dataDirectory)
                                .font(.system(size: 11.5, design: .monospaced))
                                .foregroundStyle(.secondary)
                                .textSelection(.enabled)
                            Button(model.loc.text("Lock")) {
                                Task { await model.lockVault() }
                            }
                            .buttonStyle(.bordered)
                            .disabled(model.isBusy)
                        }
                    }
                }

                SurfaceCard {
                    VStack(alignment: .leading, spacing: 10) {
                        HStack(spacing: 8) {
                            Toggle(model.loc.text("SettingCheckUpdatesOnStartup"), isOn: Binding(
                                get: { model.checkForUpdatesOnStartup },
                                set: { enabled in Task { await model.setCheckForUpdatesOnStartup(enabled) } }
                            ))
                            .disabled(!model.isUnlocked)

                            Spacer()

                            Button(model.loc.text("UpdateCheckButton")) {
                                Task { await model.checkForUpdates(manual: true) }
                            }
                            .buttonStyle(.bordered)
                            .controlSize(.small)
                            .disabled(model.isCheckingForUpdates)
                        }

                        if !model.updateStatusText.isEmpty || model.isUpdateAvailable {
                            HStack(spacing: 8) {
                                Text(model.updateStatusText)
                                    .font(.system(size: 12))
                                    .foregroundStyle(model.isUpdateAvailable ? Color.green : Color.secondary)
                                Spacer()
                                if model.isUpdateAvailable {
                                    Button(model.loc.text("UpdateOpenReleaseButton")) {
                                        openApprovedUrl(model.updateReleaseUrl ?? AppModel.latestReleaseUrlString)
                                    }
                                    .buttonStyle(.borderedProminent)
                                    .controlSize(.small)
                                }
                            }
                        }

                        Divider()

                        HStack(spacing: 8) {
                            Text(model.formattedAppVersion)
                                .font(.system(size: 11.5, design: .monospaced))
                                .foregroundStyle(.secondary)
                            Spacer()
                            Button {
                                openApprovedUrl(AppModel.repositoryUrlString)
                            } label: {
                                GitHubLogoView()
                                    .frame(width: 14, height: 14)
                                    .foregroundStyle(.secondary)
                            }
                            .buttonStyle(.borderless)
                            .help("GitHub")
                            .accessibilityLabel("GitHub")

                            Button {
                                openApprovedUrl(AppModel.authorXUrlString)
                            } label: {
                                XLogoView()
                                    .frame(width: 13, height: 13)
                                    .foregroundStyle(.secondary)
                            }
                            .buttonStyle(.borderless)
                            .help("X (@EvanLau1798)")
                            .accessibilityLabel("X (@EvanLau1798)")
                        }
                    }
                }
            }
            .padding(16)
        }
        .sheet(item: $syncSheetMode) { mode in
            SyncPassphraseSheetView(
                model: model,
                mode: mode,
                includeKeys: $syncIncludeKeys,
                passphrase: $syncPassphrase
            )
        }
    }

    private func openApprovedUrl(_ raw: String) {
        guard AppModel.isSafeExternalUrl(raw), let url = URL(string: raw) else { return }
        NSWorkspace.shared.open(url)
    }

    private func startExportSync() {
        let panel = NSSavePanel()
        panel.title = model.loc.text("SyncExportButton")
        panel.nameFieldStringValue = "pgpmint-sync.pgpmint-sync"
        panel.allowedContentTypes = [UTType(filenameExtension: "pgpmint-sync") ?? .data]
        panel.allowsOtherFileTypes = true
        panel.canCreateDirectories = true
        guard panel.runModal() == .OK, let url = panel.url, url.isFileURL else {
            return
        }

        if model.matches.isEmpty {
            Task {
                _ = await model.exportSyncBundle(outputPath: url.path, includeKeys: false, passphrase: nil)
            }
        } else {
            syncIncludeKeys = true
            syncPassphrase = ""
            syncSheetMode = .exportOptions(outputPath: url.path)
        }
    }

    private func startImportSync() {
        let panel = NSOpenPanel()
        panel.title = model.loc.text("SyncImportButton")
        panel.allowsMultipleSelection = false
        panel.canChooseDirectories = false
        panel.allowedContentTypes = [UTType(filenameExtension: "pgpmint-sync") ?? .data, .data]
        guard panel.runModal() == .OK, let url = panel.url, url.isFileURL else {
            return
        }

        Task {
            guard let info = await model.inspectSyncBundle(bundlePath: url.path) else {
                return
            }
            if info.hasEncryptedKeys && info.keyCount > 0 {
                syncPassphrase = ""
                syncSheetMode = .importPassphrase(bundlePath: url.path)
            } else {
                _ = await model.importSyncBundle(bundlePath: url.path, passphrase: nil)
            }
        }
    }
}

private struct SyncPassphraseSheetView: View {
    @Bindable var model: AppModel
    let mode: SyncSheetMode
    @Binding var includeKeys: Bool
    @Binding var passphrase: String
    @Environment(\.dismiss) private var dismiss

    private var requiresPassphrase: Bool {
        switch mode {
        case .exportOptions: return includeKeys
        case .importPassphrase: return true
        }
    }

    private var canSubmit: Bool {
        !model.isBusy && (!requiresPassphrase || !passphrase.isEmpty)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            switch mode {
            case .exportOptions:
                Text(model.loc.text("SyncExportButton"))
                    .font(.system(size: 15, weight: .semibold))
                Toggle(model.loc.text("SyncIncludeKeysCheck"), isOn: $includeKeys)
                    .toggleStyle(.checkbox)
                SecureField(model.loc.text("SyncBundlePassphrasePrompt"), text: $passphrase)
                    .textFieldStyle(.roundedBorder)
                    .disabled(!includeKeys)
            case .importPassphrase:
                Text(model.loc.text("SyncImportButton"))
                    .font(.system(size: 15, weight: .semibold))
                SecureField(model.loc.text("SyncBundlePassphrasePrompt"), text: $passphrase)
                    .textFieldStyle(.roundedBorder)
            }

            HStack {
                Spacer()
                Button(model.loc.text("Cancel")) {
                    passphrase = ""
                    dismiss()
                }
                .keyboardShortcut(.cancelAction)

                Button(model.loc.text("Apply")) {
                    let captured = passphrase
                    passphrase = ""
                    dismiss()
                    Task {
                        switch mode {
                        case .exportOptions(let path):
                            _ = await model.exportSyncBundle(
                                outputPath: path,
                                includeKeys: includeKeys,
                                passphrase: includeKeys ? captured : nil
                            )
                        case .importPassphrase(let path):
                            _ = await model.importSyncBundle(bundlePath: path, passphrase: captured)
                        }
                    }
                }
                .buttonStyle(.borderedProminent)
                .keyboardShortcut(.defaultAction)
                .disabled(!canSubmit)
            }
        }
        .padding(20)
        .frame(width: 360)
    }
}

private struct GitHubLogoView: View {
    var body: some View {
        Canvas { context, size in
            let sx = size.width / 16.0
            let sy = size.height / 16.0
            var p = Path()
            p.move(to: CGPoint(x: 8 * sx, y: 0))
            p.addCurve(to: CGPoint(x: 0, y: 8 * sy), control1: CGPoint(x: 3.58 * sx, y: 0), control2: CGPoint(x: 0, y: 3.58 * sy))
            p.addCurve(to: CGPoint(x: 5.47 * sx, y: 15.59 * sy), control1: CGPoint(x: 0, y: 11.54 * sy), control2: CGPoint(x: 2.29 * sx, y: 14.53 * sy))
            p.addCurve(to: CGPoint(x: 6.02 * sx, y: 15.21 * sy), control1: CGPoint(x: 5.87 * sx, y: 15.66 * sy), control2: CGPoint(x: 6.02 * sx, y: 15.42 * sy))
            p.addCurve(to: CGPoint(x: 6.01 * sx, y: 13.72 * sy), control1: CGPoint(x: 6.02 * sx, y: 15.02 * sy), control2: CGPoint(x: 6.01 * sx, y: 14.39 * sy))
            p.addCurve(to: CGPoint(x: 3.32 * sx, y: 12.78 * sy), control1: CGPoint(x: 4.0 * sx, y: 14.09 * sy), control2: CGPoint(x: 3.48 * sx, y: 13.23 * sy))
            p.addCurve(to: CGPoint(x: 2.5 * sx, y: 11.65 * sy), control1: CGPoint(x: 3.23 * sx, y: 12.55 * sy), control2: CGPoint(x: 2.84 * sx, y: 11.84 * sy))
            p.addCurve(to: CGPoint(x: 2.49 * sx, y: 11.12 * sy), control1: CGPoint(x: 2.22 * sx, y: 11.5 * sy), control2: CGPoint(x: 1.82 * sx, y: 11.13 * sy))
            p.addCurve(to: CGPoint(x: 3.72 * sx, y: 11.94 * sy), control1: CGPoint(x: 3.12 * sx, y: 11.11 * sy), control2: CGPoint(x: 3.57 * sx, y: 11.7 * sy))
            p.addCurve(to: CGPoint(x: 6.05 * sx, y: 12.6 * sy), control1: CGPoint(x: 4.44 * sx, y: 13.15 * sy), control2: CGPoint(x: 5.59 * sx, y: 12.81 * sy))
            p.addCurve(to: CGPoint(x: 6.56 * sx, y: 11.53 * sy), control1: CGPoint(x: 6.12 * sx, y: 12.08 * sy), control2: CGPoint(x: 6.33 * sx, y: 11.73 * sy))
            p.addCurve(to: CGPoint(x: 2.92 * sx, y: 7.58 * sy), control1: CGPoint(x: 4.78 * sx, y: 11.33 * sy), control2: CGPoint(x: 2.92 * sx, y: 10.64 * sy))
            p.addCurve(to: CGPoint(x: 3.74 * sx, y: 5.43 * sy), control1: CGPoint(x: 2.92 * sx, y: 6.71 * sy), control2: CGPoint(x: 3.23 * sx, y: 5.99 * sy))
            p.addCurve(to: CGPoint(x: 3.82 * sx, y: 3.31 * sy), control1: CGPoint(x: 3.66 * sx, y: 5.23 * sy), control2: CGPoint(x: 3.38 * sx, y: 4.41 * sy))
            p.addCurve(to: CGPoint(x: 6.02 * sx, y: 4.13 * sy), control1: CGPoint(x: 3.82 * sx, y: 3.31 * sy), control2: CGPoint(x: 4.49 * sx, y: 3.1 * sy))
            p.addCurve(to: CGPoint(x: 8.02 * sx, y: 3.86 * sy), control1: CGPoint(x: 6.66 * sx, y: 3.95 * sy), control2: CGPoint(x: 7.34 * sx, y: 3.86 * sy))
            p.addCurve(to: CGPoint(x: 10.02 * sx, y: 4.13 * sy), control1: CGPoint(x: 8.7 * sx, y: 3.86 * sy), control2: CGPoint(x: 9.38 * sx, y: 3.95 * sy))
            p.addCurve(to: CGPoint(x: 12.22 * sx, y: 3.31 * sy), control1: CGPoint(x: 11.55 * sx, y: 3.09 * sy), control2: CGPoint(x: 12.22 * sx, y: 3.31 * sy))
            p.addCurve(to: CGPoint(x: 12.3 * sx, y: 5.43 * sy), control1: CGPoint(x: 12.66 * sx, y: 4.41 * sy), control2: CGPoint(x: 12.38 * sx, y: 5.23 * sy))
            p.addCurve(to: CGPoint(x: 13.12 * sx, y: 7.58 * sy), control1: CGPoint(x: 12.81 * sx, y: 5.99 * sy), control2: CGPoint(x: 13.12 * sx, y: 6.7 * sy))
            p.addCurve(to: CGPoint(x: 9.47 * sx, y: 11.53 * sy), control1: CGPoint(x: 13.12 * sx, y: 10.65 * sy), control2: CGPoint(x: 11.25 * sx, y: 11.33 * sy))
            p.addCurve(to: CGPoint(x: 10.01 * sx, y: 13.01 * sy), control1: CGPoint(x: 9.76 * sx, y: 11.78 * sy), control2: CGPoint(x: 10.01 * sx, y: 12.26 * sy))
            p.addCurve(to: CGPoint(x: 10.0 * sx, y: 15.21 * sy), control1: CGPoint(x: 10.01 * sx, y: 14.08 * sy), control2: CGPoint(x: 10.0 * sx, y: 14.94 * sy))
            p.addCurve(to: CGPoint(x: 10.55 * sx, y: 15.59 * sy), control1: CGPoint(x: 10.0 * sx, y: 15.42 * sy), control2: CGPoint(x: 10.15 * sx, y: 15.67 * sy))
            p.addCurve(to: CGPoint(x: 16.0 * sx, y: 8 * sy), control1: CGPoint(x: 13.71 * sx, y: 14.53 * sy), control2: CGPoint(x: 16.0 * sx, y: 11.54 * sy))
            p.addCurve(to: CGPoint(x: 8 * sx, y: 0), control1: CGPoint(x: 16.0 * sx, y: 3.58 * sy), control2: CGPoint(x: 12.42 * sx, y: 0))
            p.closeSubpath()
            context.fill(p, with: .foreground)
        }
    }
}

private struct XLogoView: View {
    var body: some View {
        Canvas { context, size in
            let sx = size.width / 24.0
            let sy = size.height / 24.0
            var p = Path()
            p.move(to: CGPoint(x: 18.244 * sx, y: 2.25 * sy))
            p.addLine(to: CGPoint(x: 21.552 * sx, y: 2.25 * sy))
            p.addLine(to: CGPoint(x: 14.325 * sx, y: 10.51 * sy))
            p.addLine(to: CGPoint(x: 22.827 * sx, y: 21.75 * sy))
            p.addLine(to: CGPoint(x: 16.17 * sx, y: 21.75 * sy))
            p.addLine(to: CGPoint(x: 10.956 * sx, y: 14.933 * sy))
            p.addLine(to: CGPoint(x: 4.99 * sx, y: 21.75 * sy))
            p.addLine(to: CGPoint(x: 1.68 * sx, y: 21.75 * sy))
            p.addLine(to: CGPoint(x: 9.41 * sx, y: 12.915 * sy))
            p.addLine(to: CGPoint(x: 1.254 * sx, y: 2.25 * sy))
            p.addLine(to: CGPoint(x: 8.08 * sx, y: 2.25 * sy))
            p.addLine(to: CGPoint(x: 12.793 * sx, y: 8.481 * sy))
            p.closeSubpath()

            p.move(to: CGPoint(x: 17.083 * sx, y: 19.77 * sy))
            p.addLine(to: CGPoint(x: 18.916 * sx, y: 19.77 * sy))
            p.addLine(to: CGPoint(x: 7.084 * sx, y: 4.126 * sy))
            p.addLine(to: CGPoint(x: 5.117 * sx, y: 4.126 * sy))
            p.closeSubpath()

            context.fill(p, with: .foreground, style: FillStyle(eoFill: true))
        }
    }
}
