using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PGPMint.Core;
using PGPMint.Core.Search;
using PGPMint.Core.Storage;
using PGPMint.Core.Updates;

namespace PGPMint.Desktop;

public sealed partial class SettingsWindow : Window
{
    private sealed record MaxGpuTempOption(int LimitValue, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    private sealed record StructureModeOption(KeyIdStructureMode Mode, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    private readonly DesktopSession _session;
    private readonly LocalizationService _strings;
    private readonly MainWindow _ownerWindow;
    private readonly Dictionary<string, (CheckBox Enabled, TextBlock Rate)> _gpuRows = [];
    private readonly List<(Grid Row, TextBox Box, Button RemoveBtn)> _extraTargetRows = [];
    private bool _syncing;
    private bool _applyingSettings;

    [Obsolete("Designer only", true)]
    public SettingsWindow() : this(null!, null!, null!) { }

    public SettingsWindow(MainWindow ownerWindow, DesktopSession session, LocalizationService strings)
    {
        _ownerWindow = ownerWindow;
        _session = session;
        _strings = strings;
        InitializeComponent();
        if (ownerWindow is null || session is null || strings is null) return;
        Icon = AppIcon.Load();
        GitHubIcon.Data = Icons.GitHub;
        AuthorXIcon.Data = Icons.XLogo;
        ToolTip.SetTip(GitHubLinkButton, "GitHub");
        AutomationProperties.SetName(GitHubLinkButton, "GitHub");
        ToolTip.SetTip(AuthorXLinkButton, "X (@EvanLau1798)");
        AutomationProperties.SetName(AuthorXLinkButton, "X (@EvanLau1798)");
        LanguageCombo.SelectionChanged += OnLanguageSelectionChanged;
        MaxGpuTempCombo.SelectionChanged += OnMaxGpuTempSelectionChanged;
        StructureModeCombo.SelectionChanged += OnStructureModeSelectionChanged;
        TargetInputBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && !_syncing && _session.Coordinator is not null)
                ValidateDraft(IsEditableNow());
        };
        _session.UpdateStateChanged += OnSessionUpdateStateChanged;
        Closed += (_, _) => _session.UpdateStateChanged -= OnSessionUpdateStateChanged;
        ApplyLocalizationAndState();
    }

    internal void ApplyLocalizationAndState()
    {
        _syncing = true;
        try
        {
            Title = $"PGPMint - {_strings["Settings"]}";
            LanguageHeading.Text = _strings["SectionLanguage"];
            TargetHeading.Text = _strings["SectionTarget"];
            ToolTip.SetTip(TargetRuleHelpButton, _strings["SuffixRuleHint"]);
            AutomationProperties.SetName(TargetRuleHelpButton, _strings["SuffixRuleHint"]);
            TargetRuleHelpFlyoutText.Text = _strings["SuffixRuleHint"];
            ApplyTargetButton.Content = _strings["Apply"];
            ToolTip.SetTip(AddTargetButton, _strings["TargetAddButton"]);
            AutomationProperties.SetName(AddTargetButton, _strings["TargetAddButton"]);
            TargetInputBox.PlaceholderText = _strings["TargetPlaceholder"];
            AutomationProperties.SetName(TargetInputBox, _strings["SectionTarget"]);
            ToolTip.SetTip(TargetRow0RemoveButton, _strings["TargetRemoveTooltip"]);
            AutomationProperties.SetName(TargetRow0RemoveButton, _strings["TargetRemoveTooltip"]);
            MatchAnywhereLabel.Text = _strings["TargetMatchAnywhereLabel"];
            ToolTip.SetTip(MatchAnywhereHelpButton, _strings["TargetMatchAnywhereHint"]);
            AutomationProperties.SetName(MatchAnywhereHelpButton, _strings["TargetMatchAnywhereHint"]);
            MatchAnywhereHelpFlyoutText.Text = _strings["TargetMatchAnywhereHint"];
            AutomationProperties.SetName(MatchAnywhereToggle, _strings["TargetMatchAnywhereLabel"]);
            ToolTip.SetTip(InsertDigitsButton, _strings["TargetInsertDigitsTooltip"]);
            ToolTip.SetTip(InsertLettersButton, _strings["TargetInsertLettersTooltip"]);
            ToolTip.SetTip(InsertCustomClassButton, _strings["TargetInsertCustomClassTooltip"]);

            TargetAdvancedHeading.Text = _strings["TargetAdvancedDrawerTitle"];
            TargetAdvancedHintText.Text = _strings["TargetAdvancedDrawerHint"];
            AdvancedHeading.Text = _strings["SectionAdvanced"];
            AdvancedDrawerHintText.Text = _strings["AdvancedDrawerHint"];

            AdvancedCharClassHeading.Text = _strings["AdvancedCharClassLabel"];
            ToolTip.SetTip(CharClassHelpButton, _strings["AdvancedCharClassDesc"]);
            AutomationProperties.SetName(CharClassHelpButton, _strings["AdvancedCharClassDesc"]);
            CharClassHelpFlyoutText.Text = _strings["AdvancedCharClassDesc"];

            StructureModeLabel.Text = _strings["TargetStructureLabel"];
            ToolTip.SetTip(StructureHelpButton, _strings["TargetStructureHint"]);
            AutomationProperties.SetName(StructureHelpButton, _strings["TargetStructureHint"]);
            StructureHelpFlyoutText.Text = _strings["TargetStructureHint"];
            StructureModeOption[] structureOptions =
            [
                new(KeyIdStructureMode.None, _strings["TargetStructureNone"]),
                new(KeyIdStructureMode.Twin, _strings["TargetStructureTwin"]),
                new(KeyIdStructureMode.Palindrome, _strings["TargetStructurePalindrome"])
            ];
            StructureModeCombo.ItemsSource = structureOptions;
            AutomationProperties.SetName(StructureModeCombo, _strings["TargetStructureLabel"]);
            TimestampRangeHeading.Text = _strings["SettingTimestampRange"];
            ToolTip.SetTip(TimestampRangeHelpButton, _strings["AdvancedTimestampDesc"]);
            AutomationProperties.SetName(TimestampRangeHelpButton, _strings["AdvancedTimestampDesc"]);
            TimestampRangeHelpFlyoutText.Text = _strings["AdvancedTimestampDesc"];
            TimestampSinceBox.PlaceholderText = _strings["SettingTimestampSincePlaceholder"];
            TimestampUntilBox.PlaceholderText = _strings["SettingTimestampUntilPlaceholder"];
            ApplyTimestampRangeButton.Content = _strings["Apply"];
            TimestampRangeErrorText.IsVisible = false;

            PreferencesHeading.Text = _strings["SectionPreferences"];
            AutoPauseCheckBox.Content = _strings["SettingAutoPauseOnHit"];
            KeepInTrayCheckBox.Content = _strings["SettingMinimizeToTray"];
            ProgressiveLadderCheckBox.Content = _strings["SettingProgressiveLadder"];
            ToolTip.SetTip(ProgressiveLadderHelpButton, _strings["SettingProgressiveLadderHint"]);
            AutomationProperties.SetName(ProgressiveLadderHelpButton, _strings["SettingProgressiveLadderHint"]);
            ProgressiveLadderHelpFlyoutText.Text = _strings["SettingProgressiveLadderHint"];
            MaxGpuTempLabel.Text = _strings["SettingMaxGpuTemp"];
            ToolTip.SetTip(MaxGpuTempHelpButton, _strings["AdvancedThermalLimitDesc"]);
            AutomationProperties.SetName(MaxGpuTempHelpButton, _strings["AdvancedThermalLimitDesc"]);
            MaxGpuTempHelpFlyoutText.Text = _strings["AdvancedThermalLimitDesc"];
            NoTrayHintText.Text = _strings["NoTrayHint"];

            AppPersistedState state = _session.StateStore.Load();
            MaxGpuTempOption[] tempOptions =
            [
                new(0, _strings["ThermalLimitOff"]),
                new(70, FormattingHelpers.FormatTemperatureCelsius(70)),
                new(75, FormattingHelpers.FormatTemperatureCelsius(75)),
                new(80, FormattingHelpers.FormatTemperatureCelsius(80)),
                new(85, FormattingHelpers.FormatTemperatureCelsius(85)),
                new(90, FormattingHelpers.FormatTemperatureCelsius(90))
            ];
            int currentLimit = _session.Coordinator?.MaxGpuTemperatureCelsius ?? state.MaxGpuTemperatureCelsius ?? 0;
            MaxGpuTempCombo.ItemsSource = tempOptions;
            MaxGpuTempCombo.SelectedItem = tempOptions.FirstOrDefault(o => o.LimitValue == currentLimit) ?? tempOptions[0];
            AutomationProperties.SetName(MaxGpuTempCombo, _strings["SettingMaxGpuTemp"]);

            GpusHeading.Text = _strings["SectionGpus"];
            RecalibrateButton.Content = _strings["Recalibrate"];
            NoGpuText.Text = _strings["NoGpuError"];

            DataDirHeading.Text = _strings["DataDirectory"];
            DataDirValueText.Text = _session.DirectoryPath;
            ExportSyncButton.Content = _strings["SyncExportButton"];
            ImportSyncButton.Content = _strings["SyncImportButton"];
            LockVaultButton.Content = _strings["Lock"];
            QuitAppButton.Content = _strings["Quit"];

            CheckUpdatesOnStartupCheckBox.Content = _strings["SettingCheckUpdatesOnStartup"];
            CheckUpdatesButton.Content = _strings["UpdateCheckButton"];
            OpenUpdateReleaseButton.Content = _strings["UpdateOpenReleaseButton"];
            AppVersionText.Text = string.Format(CultureInfo.InvariantCulture, _strings["VersionFormat"], AppVersion.Current);

            IReadOnlyList<LanguageOption> options = _strings.LanguageOptions;
            LanguageCombo.ItemsSource = options;
            LanguageCombo.SelectedItem = options.FirstOrDefault(o => string.Equals(o.Code, _strings.Language, StringComparison.OrdinalIgnoreCase))
                ?? options.FirstOrDefault();
            AutomationProperties.SetName(LanguageCombo, _strings["SettingLanguage"]);

            LoadTargetRows(state.TargetInput);
            TimestampSinceBox.Text = CreationTimestampRange.FormatUtcDate(_session.Coordinator?.MinCreationTimestamp ?? state.MinCreationTimestamp);
            TimestampUntilBox.Text = CreationTimestampRange.FormatUtcDate(_session.Coordinator?.MaxCreationTimestamp ?? state.MaxCreationTimestamp);
            AutoPauseCheckBox.IsChecked = state.AutoPauseOnHit;
            KeepInTrayCheckBox.IsChecked = state.MinimizeToTrayOnClose;
            ProgressiveLadderCheckBox.IsChecked = _session.Coordinator?.EnableProgressiveLadder ?? state.EnableProgressiveLadder;
            CheckUpdatesOnStartupCheckBox.IsChecked = state.CheckForUpdatesOnStartup;

            RebuildGpuRows();
            RefreshDynamicState();
            RefreshUpdateControls();
        }
        finally
        {
            _syncing = false;
        }
    }

    private bool IsEditableNow() =>
        !_applyingSettings && _session.Coordinator is { } c && c.CurrentState != CoordinatorState.Stopping;

    internal void RefreshDynamicState()
    {
        if (_session.Coordinator is not { } coordinator)
        {
            Close();
            return;
        }

        CoordinatorTelemetry t = coordinator.LatestTelemetry;
        bool editable = !_applyingSettings && t.State != CoordinatorState.Stopping;
        bool multiGpu = coordinator.Devices.Count > 1;

        LanguageCombo.IsEnabled = editable;
        MaxGpuTempCombo.IsEnabled = editable;
        ExportSyncButton.IsEnabled = editable;
        ImportSyncButton.IsEnabled = editable;
        TargetInputBox.IsEnabled = editable;
        TargetRow0RemoveButton.IsEnabled = editable;
        MatchAnywhereToggle.IsEnabled = editable;
        StructureModeCombo.IsEnabled = editable;
        InsertDigitsButton.IsEnabled = editable;
        InsertLettersButton.IsEnabled = editable;
        InsertCustomClassButton.IsEnabled = editable;
        ProgressiveLadderCheckBox.IsEnabled = editable;
        foreach (var extra in _extraTargetRows)
        {
            extra.Box.IsEnabled = editable;
            extra.RemoveBtn.IsEnabled = editable;
        }
        SyncTargetRowControls(editable);
        TimestampSinceBox.IsEnabled = editable;
        TimestampUntilBox.IsEnabled = editable;
        ApplyTimestampRangeButton.IsEnabled = editable;
        ValidateDraft(editable);

        AppPersistedState state = _session.StateStore.Load();
        bool hasValidTarget = KeyIdPattern.TryParse(state.TargetInput, out _, out _);
        RecalibrateButton.IsEnabled = editable && coordinator.GetEnabledDevices().Count > 0 && hasValidTarget;

        foreach (GpuTelemetrySnapshot dev in t.Devices)
        {
            if (!_gpuRows.TryGetValue(dev.DeviceKey, out var row)) continue;
            _syncing = true;
            row.Enabled.IsChecked = dev.IsEnabled;
            row.Enabled.IsEnabled = multiGpu && editable;
            _syncing = false;
            string summary = (t.State is CoordinatorState.Running or CoordinatorState.Calibrating && dev.IsEnabled)
                ? FormattingHelpers.FormatDeviceStatusSummary(dev, _strings["ThermalGuardActiveSuffix"], _strings["ThermalThrottleWarningSuffix"])
                : (dev.Error ?? string.Empty);
            row.Rate.Text = string.IsNullOrEmpty(summary) && dev.BaselineHps > 0
                ? $"0.00 GH/s / {FormattingHelpers.FormatHashRateCompact(dev.BaselineHps)}"
                : summary;
            row.Rate.IsVisible = !string.IsNullOrEmpty(row.Rate.Text);
        }
    }

    private void RebuildGpuRows()
    {
        _gpuRows.Clear();
        GpusListPanel.Children.Clear();
        if (_session.Coordinator is not { } coordinator) return;

        NoGpuText.IsVisible = coordinator.Devices.Count == 0;
        GpuDiagnosticsText.Text = string.Join('\n', _session.GpuDiagnostics);
        GpuDiagnosticsText.IsVisible = _session.GpuDiagnostics.Count > 0;

        bool multiGpu = coordinator.Devices.Count > 1;
        foreach (GpuDeviceInfo gpu in coordinator.Devices)
        {
            var grid = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto"), ColumnSpacing = 8 };
            var stack = new StackPanel { Spacing = 2 };
            var check = new CheckBox
            {
                Content = gpu.Name,
                IsChecked = coordinator.IsDeviceEnabled(gpu.DeviceKey),
                IsEnabled = multiGpu
            };
            check.IsCheckedChanged += async (_, _) =>
            {
                if (_syncing || _applyingSettings || _session.Coordinator is null) return;
                _applyingSettings = true;
                RefreshDynamicState();
                try
                {
                    await _session.Coordinator.SetDeviceEnabledAsync(gpu.DeviceKey, check.IsChecked == true);
                    _ownerWindow.Refresh();
                }
                catch { ShowError(_strings["OperationFailed"]); }
                finally
                {
                    _applyingSettings = false;
                    RefreshDynamicState();
                }
            };
            var rate = new TextBlock
            {
                FontSize = 11,
                IsVisible = false,
                Margin = new Thickness(28, 0, 0, 0)
            };
            rate.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("TextSecondaryBrush"));
            stack.Children.Add(check);
            stack.Children.Add(rate);
            Grid.SetColumn(stack, 0);

            var badge = new Border { Classes = { "pill" }, VerticalAlignment = VerticalAlignment.Center };
            var badgeText = new TextBlock { Text = gpu.BackendName, FontSize = 11 };
            badgeText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("TextSecondaryBrush"));
            badge.Child = badgeText;
            Grid.SetColumn(badge, 1);

            grid.Children.Add(stack);
            grid.Children.Add(badge);
            GpusListPanel.Children.Add(grid);
            _gpuRows[gpu.DeviceKey] = (check, rate);
        }
    }

    private void LoadTargetRows(string? serialized)
    {
        bool wasSyncing = _syncing;
        _syncing = true;
        try
        {
            var (entries, matchAnywhere, structureMode) = KeyIdPattern.SplitSerializedInputWithStructure(serialized);
            TargetInputBox.Text = entries.Length > 0 ? entries[0] : string.Empty;
            _extraTargetRows.Clear();
            ExtraTargetRowsPanel.Children.Clear();
            for (int i = 1; i < entries.Length && i < KeyIdPattern.MaxInputEntries; i++)
            {
                AddExtraTargetRowCore(entries[i]);
            }

            MatchAnywhereToggle.IsChecked = matchAnywhere;
            if (StructureModeCombo.ItemsSource is IEnumerable<StructureModeOption> structureOptions)
            {
                StructureModeCombo.SelectedItem = structureOptions.FirstOrDefault(o => o.Mode == structureMode)
                    ?? structureOptions.FirstOrDefault();
            }
        }
        finally
        {
            _syncing = wasSyncing;
        }
    }

    private KeyIdStructureMode SelectedStructureMode() =>
        StructureModeCombo.SelectedItem is StructureModeOption opt ? opt.Mode : KeyIdStructureMode.None;

    private void OnStructureModeSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_syncing && _session.Coordinator is not null)
            ValidateDraft(IsEditableNow());
    }

    private void OnInsertTokenClick(object? sender, RoutedEventArgs e)
    {
        if (!IsEditableNow() || sender is not Button btn || btn.Tag is not string token) return;
        TextBox targetBox = _extraTargetRows.Count > 0 ? _extraTargetRows[^1].Box : TargetInputBox;
        targetBox.Text = (targetBox.Text ?? string.Empty) + token;
        ValidateDraft(IsEditableNow());
    }

    private async void OnProgressiveLadderChanged(object? sender, RoutedEventArgs e)
    {
        if (_syncing || _applyingSettings || _session.Coordinator is not { } coordinator) return;
        bool enabled = ProgressiveLadderCheckBox.IsChecked == true;
        _applyingSettings = true;
        RefreshDynamicState();
        try
        {
            ClearError();
            await coordinator.UpdateEnableProgressiveLadderAsync(enabled);
            _ownerWindow.Refresh();
        }
        catch { ShowError(_strings["OperationFailed"]); }
        finally
        {
            _applyingSettings = false;
            RefreshDynamicState();
        }
    }

    private void AddExtraTargetRowCore(string initialText)
    {
        var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto"), ColumnSpacing = 6 };
        var box = new TextBox
        {
            Text = initialText,
            PlaceholderText = _strings["TargetPlaceholder"],
            FontSize = 14.5,
            MaxLength = 64,
            TextAlignment = TextAlignment.Center
        };
        if (this.TryFindResource("MonoFont", out object? monoFont) && monoFont is FontFamily ff)
        {
            box.FontFamily = ff;
        }
        AutomationProperties.SetName(box, _strings["SectionTarget"]);
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && !_syncing && _session.Coordinator is not null)
                ValidateDraft(IsEditableNow());
        };
        Grid.SetColumn(box, 0);

        var removeBtn = new Button
        {
            Classes = { "icon-ghost" },
            Content = "-",
            FontSize = 14
        };
        if (monoFont is FontFamily ffBtn) removeBtn.FontFamily = ffBtn;
        ToolTip.SetTip(removeBtn, _strings["TargetRemoveTooltip"]);
        AutomationProperties.SetName(removeBtn, _strings["TargetRemoveTooltip"]);
        Grid.SetColumn(removeBtn, 1);

        var entry = (row, box, removeBtn);
        removeBtn.Click += (_, _) =>
        {
            if (!IsEditableNow()) return;
            if (_extraTargetRows.Remove(entry))
            {
                ExtraTargetRowsPanel.Children.Remove(row);
                bool editable = IsEditableNow();
                SyncTargetRowControls(editable);
                ValidateDraft(editable);
            }
        };

        row.Children.Add(box);
        row.Children.Add(removeBtn);
        _extraTargetRows.Add(entry);
        ExtraTargetRowsPanel.Children.Add(row);
    }

    private void OnAddTargetRowClick(object? sender, RoutedEventArgs e)
    {
        bool editable = IsEditableNow();
        if (!editable || 1 + _extraTargetRows.Count >= KeyIdPattern.MaxInputEntries) return;
        AddExtraTargetRowCore(string.Empty);
        SyncTargetRowControls(editable);
        ValidateDraft(editable);
    }

    private void OnRemoveTargetRow0Click(object? sender, RoutedEventArgs e)
    {
        if (!IsEditableNow() || _extraTargetRows.Count == 0) return;
        var firstExtra = _extraTargetRows[0];
        _syncing = true;
        TargetInputBox.Text = firstExtra.Box.Text;
        _syncing = false;
        _extraTargetRows.RemoveAt(0);
        ExtraTargetRowsPanel.Children.Remove(firstExtra.Row);
        bool editable = IsEditableNow();
        SyncTargetRowControls(editable);
        ValidateDraft(editable);
    }

    private void OnMatchAnywhereChanged(object? sender, RoutedEventArgs e)
    {
        if (!_syncing && _session.Coordinator is not null)
            ValidateDraft(IsEditableNow());
    }

    private void SyncTargetRowControls(bool editable)
    {
        TargetRow0RemoveButton.IsVisible = _extraTargetRows.Count > 0;
        AddTargetButton.IsEnabled = editable && (1 + _extraTargetRows.Count) < KeyIdPattern.MaxInputEntries;
    }

    private string[] CollectTargetInputs()
    {
        string[] inputs = new string[1 + _extraTargetRows.Count];
        inputs[0] = TargetInputBox.Text ?? string.Empty;
        for (int i = 0; i < _extraTargetRows.Count; i++)
        {
            inputs[i + 1] = _extraTargetRows[i].Box.Text ?? string.Empty;
        }

        return inputs;
    }

    private void ValidateDraft(bool editable)
    {
        DraftValidation v = DesktopDisplayMapper.ValidateDraft(
            CollectTargetInputs(),
            MatchAnywhereToggle.IsChecked == true,
            _strings,
            SelectedStructureMode());
        DraftPreviewText.Text = v.FormattedPreview;
        TargetValidationText.Text = v.ErrorText;
        TargetValidationText.IsVisible = v.HasError;
        SyncTargetRowControls(editable);
        string active = _session.StateStore.Load().TargetInput ?? string.Empty;
        ApplyTargetButton.IsEnabled = editable && v.IsValid && v.Pattern is not null &&
            !string.Equals(v.Pattern.Suffix, active, StringComparison.OrdinalIgnoreCase);
    }

    private async void OnApplyTargetClick(object? sender, RoutedEventArgs e)
    {
        if (_applyingSettings || _session.Coordinator is not { } coordinator) return;
        KeyIdPattern parsed;
        try
        {
            ClearError();
            parsed = KeyIdPattern.Parse(CollectTargetInputs(), MatchAnywhereToggle.IsChecked == true, SelectedStructureMode());
        }
        catch
        {
            ShowError(_strings["OperationFailed"]);
            return;
        }

        _applyingSettings = true;
        RefreshDynamicState();
        try
        {
            await coordinator.UpdateTargetPatternAsync(parsed);
            _session.StateStore.Update(s =>
            {
                s.TargetInput = parsed.Suffix;
                s.HasCompletedSetup = true;
            });
            LoadTargetRows(parsed.Suffix);
            _ownerWindow.OnSettingsChangedFromDialog(flashApplied: true);
        }
        catch { ShowError(_strings["OperationFailed"]); }
        finally
        {
            _applyingSettings = false;
            RefreshDynamicState();
        }
    }

    private async void OnApplyTimestampRangeClick(object? sender, RoutedEventArgs e)
    {
        if (_applyingSettings || _session.Coordinator is not { } coordinator) return;
        if (!CreationTimestampRange.TryParseInput(TimestampSinceBox.Text, out uint? minTs) ||
            !CreationTimestampRange.TryParseInput(TimestampUntilBox.Text, out uint? maxTs) ||
            !CreationTimestampRange.TryValidate(minTs, maxTs, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), out _))
        {
            TimestampRangeErrorText.Text = _strings["SettingTimestampRangeError"];
            TimestampRangeErrorText.IsVisible = true;
            return;
        }

        _applyingSettings = true;
        RefreshDynamicState();
        try
        {
            ClearError();
            await coordinator.UpdateCreationTimestampRangeAsync(minTs, maxTs);
            TimestampSinceBox.Text = CreationTimestampRange.FormatUtcDate(minTs);
            TimestampUntilBox.Text = CreationTimestampRange.FormatUtcDate(maxTs);
            TimestampRangeErrorText.IsVisible = false;
            _ownerWindow.OnSettingsChangedFromDialog(flashApplied: true);
        }
        catch { ShowError(_strings["OperationFailed"]); }
        finally
        {
            _applyingSettings = false;
            RefreshDynamicState();
        }
    }

    private void OnLanguageSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing || LanguageCombo.SelectedItem is not LanguageOption option) return;
        try
        {
            ClearError();
            _ownerWindow.ApplyLanguageSelection(option.Code);
            ApplyLocalizationAndState();
        }
        catch { ShowError(_strings["OperationFailed"]); }
    }

    private void OnMaxGpuTempSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _session.Coordinator is null || MaxGpuTempCombo.SelectedItem is not MaxGpuTempOption option) return;
        try
        {
            ClearError();
            _session.Coordinator.SetMaxGpuTemperatureCelsius(option.LimitValue > 0 ? option.LimitValue : null);
            _ownerWindow.Refresh();
        }
        catch { ShowError(_strings["OperationFailed"]); }
    }

    private void OnPreferencesChanged(object? sender, RoutedEventArgs e)
    {
        if (_syncing || _session.Coordinator is null) return;
        try
        {
            ClearError();
            bool autoPause = AutoPauseCheckBox.IsChecked == true;
            bool keepInTray = KeepInTrayCheckBox.IsChecked == true;
            _session.Coordinator.SetAutoPauseOnHit(autoPause);
            _session.StateStore.Update(s =>
            {
                s.AutoPauseOnHit = autoPause;
                s.MinimizeToTrayOnClose = keepInTray;
            });
            _ownerWindow.Refresh();
        }
        catch { ShowError(_strings["OperationFailed"]); }
    }

    private async void OnRecalibrateClick(object? sender, RoutedEventArgs e)
    {
        if (_applyingSettings) return;
        _applyingSettings = true;
        RefreshDynamicState();
        try
        {
            ClearError();
            await _ownerWindow.RecalibrateFromSettingsAsync();
        }
        catch { ShowError(_strings["OperationFailed"]); }
        finally
        {
            _applyingSettings = false;
            RefreshDynamicState();
        }
    }

    private async void OnLockClick(object? sender, RoutedEventArgs e)
    {
        Close();
        await _ownerWindow.LockVaultFromSettingsAsync();
    }

    private async void OnQuitClick(object? sender, RoutedEventArgs e)
    {
        Close();
        await _ownerWindow.QuitAsync();
    }

    private async void OnExportSyncClick(object? sender, RoutedEventArgs e)
    {
        if (_session.Coordinator is not { } coordinator) return;
        try
        {
            ClearError();
            bool includeKeys = false;
            char[] passphrase = [];
            if (_session.Matches().Count > 0)
            {
                var (confirmed, inc, pw) = await PromptSyncBundleAsync(export: true);
                if (!confirmed) return;
                includeKeys = inc;
                passphrase = pw;
            }

            try
            {
                var file = await StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
                {
                    Title = _strings["SyncExportButton"],
                    SuggestedFileName = "pgpmint-sync.pgpmint-sync",
                    DefaultExtension = "pgpmint-sync"
                });
                if (file is null) return;
                string path = file.Path.LocalPath;
                await Task.Run(() => coordinator.ExportSyncBundle(path, includeKeys, passphrase));
            }
            finally
            {
                Array.Clear(passphrase);
            }
        }
        catch { ShowError(_strings["OperationFailed"]); }
    }

    private async void OnImportSyncClick(object? sender, RoutedEventArgs e)
    {
        if (_session.Coordinator is not { } coordinator) return;
        try
        {
            ClearError();
            var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
            {
                Title = _strings["SyncImportButton"],
                AllowMultiple = false
            });
            if (files.Count == 0) return;
            string path = files[0].Path.LocalPath;
            SyncBundleInfo info = SyncBundleService.Inspect(path);
            char[] passphrase = [];
            if (info.HasEncryptedKeys && info.KeyCount > 0)
            {
                var (confirmed, _, pw) = await PromptSyncBundleAsync(export: false);
                if (!confirmed) return;
                passphrase = pw;
            }

            try
            {
                await Task.Run(() => coordinator.ImportSyncBundle(path, passphrase));
                _ownerWindow.Refresh();
                RefreshDynamicState();
            }
            finally
            {
                Array.Clear(passphrase);
            }
        }
        catch { ShowError(_strings["OperationFailed"]); }
    }

    private async Task<(bool Confirmed, bool IncludeKeys, char[] Passphrase)> PromptSyncBundleAsync(bool export)
    {
        var pwInput = new TextBox { PasswordChar = '●', PlaceholderText = _strings["SyncBundlePassphrasePrompt"] };
        var includeCheck = new CheckBox { Content = _strings["SyncIncludeKeysCheck"], IsChecked = true, IsVisible = export };
        includeCheck.IsCheckedChanged += (_, _) => pwInput.IsEnabled = includeCheck.IsChecked == true;

        var dialog = new Window
        {
            Title = _strings[export ? "SyncExportButton" : "SyncImportButton"],
            Width = 380,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        dialog.Bind(BackgroundProperty, this.GetResourceObservable("AppWindowBg"));

        var okBtn = new Button { Content = _strings[export ? "Save" : "Apply"], Classes = { "accent" }, IsDefault = true };
        var cancelBtn = new Button { Content = _strings["Cancel"], IsCancel = true };
        bool ok = false;
        okBtn.Click += (_, _) =>
        {
            if ((!export || includeCheck.IsChecked == true) && string.IsNullOrEmpty(pwInput.Text)) return;
            ok = true;
            dialog.Close();
        };
        cancelBtn.Click += (_, _) => dialog.Close();

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 10,
            Children =
            {
                includeCheck,
                pwInput,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { cancelBtn, okBtn }
                }
            }
        };

        await dialog.ShowDialog(this);
        char[] pw = ok && (!export || includeCheck.IsChecked == true) ? (pwInput.Text ?? string.Empty).ToCharArray() : [];
        pwInput.Text = string.Empty;
        return (ok, export && includeCheck.IsChecked == true, pw);
    }

    private void OnSessionUpdateStateChanged() => Dispatcher.UIThread.Post(RefreshUpdateControls);

    private void RefreshUpdateControls()
    {
        CheckUpdatesButton.IsEnabled = !_session.IsCheckingForUpdates;
        if (_session.IsCheckingForUpdates)
        {
            UpdateStatusRow.IsVisible = true;
            UpdateStatusText.Text = _strings["UpdateChecking"];
            UpdateStatusText.ClearValue(TextBlock.ForegroundProperty);
            OpenUpdateReleaseButton.IsVisible = false;
            return;
        }

        ReleaseUpdateCheckResult? result = _session.LastUpdateResult;
        if (result is { Status: ReleaseUpdateStatus.UpdateAvailable } &&
            !string.IsNullOrWhiteSpace(result.LatestVersion) &&
            ReleaseUpdateChecker.IsSafeReleaseUrl(result.ReleaseUrl))
        {
            UpdateStatusRow.IsVisible = true;
            UpdateStatusText.Text = string.Format(CultureInfo.InvariantCulture, _strings["UpdateAvailableFormat"], result.LatestVersion);
            UpdateStatusText.Foreground = new SolidColorBrush(Color.FromRgb(16, 185, 129));
            OpenUpdateReleaseButton.IsVisible = true;
            return;
        }

        OpenUpdateReleaseButton.IsVisible = false;
        UpdateStatusText.ClearValue(TextBlock.ForegroundProperty);
        if (result is { Status: ReleaseUpdateStatus.UpToDate } && _session.LastUpdateCheckWasManual)
        {
            UpdateStatusRow.IsVisible = true;
            UpdateStatusText.Text = _strings["UpdateUpToDate"];
        }
        else if (result is { Status: ReleaseUpdateStatus.Failed } && _session.LastUpdateCheckWasManual)
        {
            UpdateStatusRow.IsVisible = true;
            UpdateStatusText.Text = _strings["UpdateCheckFailed"];
        }
        else
        {
            UpdateStatusRow.IsVisible = false;
            UpdateStatusText.Text = string.Empty;
        }
    }

    private void OnCheckUpdatesOnStartupChanged(object? sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        try
        {
            bool enabled = CheckUpdatesOnStartupCheckBox.IsChecked == true;
            _session.StateStore.Update(s => s.CheckForUpdatesOnStartup = enabled);
            ClearError();
        }
        catch { ShowError(_strings["OperationFailed"]); }
    }

    private async void OnCheckForUpdatesClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await _session.CheckForUpdatesAsync(isManual: true);
        }
        catch { ShowError(_strings["OperationFailed"]); }
    }

    private void OnOpenUpdateReleaseClick(object? sender, RoutedEventArgs e)
    {
        string url = ReleaseUpdateChecker.IsSafeReleaseUrl(_session.LastUpdateResult?.ReleaseUrl)
            ? _session.LastUpdateResult!.ReleaseUrl!
            : ReleaseUpdateChecker.LatestReleasePageUrl;
        DesktopSession.OpenApprovedExternalUrl(url);
    }

    private void OnOpenGitHubClick(object? sender, RoutedEventArgs e)
    {
        DesktopSession.OpenApprovedExternalUrl(ReleaseUpdateChecker.RepositoryUrl);
    }

    private void OnOpenAuthorXClick(object? sender, RoutedEventArgs e)
    {
        DesktopSession.OpenApprovedExternalUrl(ReleaseUpdateChecker.AuthorXUrl);
    }

    private void ShowError(string message)
    {
        SettingsErrorText.Text = message;
        SettingsErrorText.IsVisible = true;
    }

    private void ClearError()
    {
        SettingsErrorText.Text = string.Empty;
        SettingsErrorText.IsVisible = false;
    }
}
