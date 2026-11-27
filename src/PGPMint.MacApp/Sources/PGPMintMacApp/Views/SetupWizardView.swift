import SwiftUI
import PGPMintMacCore

struct HelpCircleButton: View {
    let text: String
    @State private var isPresented = false

    var body: some View {
        Button {
            isPresented.toggle()
        } label: {
            Text("?")
                .font(.system(size: 11, weight: .semibold))
                .foregroundStyle(.secondary)
                .frame(width: 19, height: 19)
                .overlay(
                    Circle()
                        .strokeBorder(Color.secondary.opacity(0.7), lineWidth: 1)
                )
                .contentShape(Circle())
        }
        .buttonStyle(.plain)
        .help(text)
        .accessibilityLabel(text)
        .popover(isPresented: $isPresented, arrowEdge: .bottom) {
            Text(text)
                .font(.system(size: 12))
                .fixedSize(horizontal: false, vertical: true)
                .frame(maxWidth: 260, alignment: .leading)
                .padding(12)
        }
    }
}

struct SetupWizardView: View {
    @Bindable var model: AppModel

    var body: some View {
        VStack(spacing: 12) {
            HStack(spacing: 8) {
                    StatusDotView(colorName: model.statusIndicatorColorName)
                    Text("PGPMint")
                        .font(.system(size: 14, weight: .semibold))
                    Spacer()
                }

                ErrorBannerView(message: model.errorText)

                SurfaceCard {
                    VStack(spacing: 14) {
                        HStack(spacing: 6) {
                            Text(model.loc.text("SetupTitle"))
                                .font(.system(size: 16, weight: .semibold))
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
                            .font(.system(size: 22, weight: .semibold, design: .monospaced))
                            .tracking(1.2)
                            .frame(maxWidth: .infinity)
                            .padding(.top, 2)

                        VStack(spacing: 8) {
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
                                        .font(.system(size: 15, design: .monospaced))
                                        .multilineTextAlignment(.center)
                                        .onSubmit {
                                            if model.canFinishSetup {
                                                Task { await model.completeSetupAndStart() }
                                            }
                                        }

                                        if model.draftTargetRows.count > 1 {
                                            Button {
                                                model.removeDraftTargetRow(at: index)
                                            } label: {
                                                Image(systemName: "minus.circle")
                                                    .font(.system(size: 13))
                                            }
                                            .buttonStyle(.borderless)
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
                                HelpCircleButton(text: model.loc.text("TargetMatchAnywhereHint"))
                            }

                            if model.hasDraftError && !model.draftErrorText.isEmpty {
                                Text(model.draftErrorText)
                                    .font(.system(size: 12))
                                    .foregroundStyle(.red)
                                    .multilineTextAlignment(.center)
                            }
                        }

                        Divider()

                        VStack(alignment: .leading, spacing: 8) {
                            Text(model.loc.text("SectionGpus"))
                                .font(.system(size: 13, weight: .semibold))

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
                                            Text(gpu.name)
                                                .font(.system(size: 13))
                                                .lineLimit(1)
                                        }
                                        .toggleStyle(.checkbox)
                                        .disabled(model.devices.count <= 1 || model.isBusy)

                                        Spacer()
                                        BackendBadgeView(name: gpu.backendName)
                                    }
                                }
                            }
                        }

                        Divider()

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
                            .frame(width: 176)
                        }

                        Button {
                            Task { await model.completeSetupAndStart() }
                        } label: {
                            Text(model.loc.text("Start"))
                                .font(.system(size: 14, weight: .semibold))
                                .frame(maxWidth: .infinity)
                        }
                        .buttonStyle(.borderedProminent)
                        .controlSize(.large)
                        .disabled(!model.canFinishSetup)
                    }
                }
            }
            .padding(16)
    }
}
