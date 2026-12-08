using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PGPMint.Core.Search;
using PGPMint.Core.Storage;
using PGPMint.Core.Updates;

namespace PGPMint.Desktop;

public sealed partial class MainWindow : Window
{
    private sealed record SetupStructureOption(KeyIdStructureMode Mode, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    private readonly DesktopSession _session;
    private readonly LocalizationService _strings;
    private readonly SemaphoreSlim _actions = new(1, 1);
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Dictionary<string, CheckBox> _setupGpuChecks = [];
    private readonly List<(Grid Row, TextBox Box, Button RemoveBtn)> _setupExtraTargetRows = [];
    private PlatformServices? _platform;
    private SettingsWindow? _settingsWindow;
    private DispatcherTimer? _noticeTimer;
    private bool _syncing, _busy, _ticking, _quitting, _allowClose, _closePending, _automaticUnlockAttempted, _startupUpdateChecked, _isMeasuringCurve;
    private long _lastRefresh;
    private string _renderedMatchKey = string.Empty, _errorText = string.Empty;

    public event Action? LanguageChanged;
    internal int RenderCount { get; private set; }
    internal TimeSpan RefreshInterval => _timer.Interval;
    internal bool ReadyToShutdown => _allowClose;

    [Obsolete("Designer only", true)]
    public MainWindow() : this(null!, null!) { }

    public MainWindow(DesktopSession session, LocalizationService strings)
    {
        _session = session;
        _strings = strings;
        InitializeComponent();
        if (session is null || strings is null) return;
        Icon = AppIcon.Load();
        SettingsIcon.Data = Icons.Settings;

        _syncing = true;
        SyncLanguageCombos();
        _syncing = false;
        UnlockLanguageCombo.SelectionChanged += OnLanguageComboChanged;
        SetupLanguageCombo.SelectionChanged += OnLanguageComboChanged;
        SetupTargetBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && !_syncing) ValidateSetupDraft();
        };
        SetupStructureModeCombo.SelectionChanged += (_, _) =>
        {
            if (!_syncing) ValidateSetupDraft();
        };

        ApplyTierTooltips();
        SyncStaticTexts();
        SyncViewVisibility();
        RenderUpdateBanner();

        _session.UpdateStateChanged += OnSessionUpdateStateChanged;
        _timer.Tick += async (_, _) => await TickAsync();
        Opened += OnWindowOpened;
        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            _timer.Stop();
            _session.UpdateStateChanged -= OnSessionUpdateStateChanged;
        };
    }

    internal void AttachPlatform(PlatformServices platform)
    {
        _platform = platform;
        _platform.SyncMenuState();
    }

    private string L(string key) => _strings[key];

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        _timer.Start();
        if (!_automaticUnlockAttempted && _session.SupportsAutomaticUnlock)
        {
            _automaticUnlockAttempted = true;
            await RunAsync(async () => await TryAutomaticUnlockAsync());
        }
        else ForceRefresh();

        if (!_startupUpdateChecked && _session.EnableStartupUpdateCheck && _session.StateStore.Load().CheckForUpdatesOnStartup)
        {
            _startupUpdateChecked = true;
            _ = _session.CheckForUpdatesAsync(isManual: false);
        }
    }

    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_quitting || _closePending) return;
        _closePending = true;
        try
        {
            if (_session.Coordinator is { } coordinator)
            {
                bool keepInTray = _session.StateStore.Load().MinimizeToTrayOnClose;
                if (keepInTray && _platform is not null && await _platform.CanHideAsync())
                {
                    Hide();
                    return;
                }
                bool active = coordinator.CurrentState is CoordinatorState.Running or CoordinatorState.Calibrating or CoordinatorState.Paused;
                if (!active || await ConfirmAsync(this, L("StopExit"), L("NoTray"), _strings))
                    await QuitAsync();
            }
            else await QuitAsync();
        }
        catch { SetError(L("OperationFailed")); ShowWindow(); }
        finally { _closePending = false; }
    }

    private void SyncViewVisibility()
    {
        bool unlocked = _session.Coordinator is not null;
        AppPersistedState? state = unlocked ? _session.StateStore.Load() : null;
        bool setupDone = state is not null && (state.HasCompletedSetup || KeyIdPattern.TryParse(state.TargetInput, out _, out _));

        UnlockPanel.IsVisible = !unlocked;
        UnlockLanguageCombo.IsVisible = !unlocked;
        SetupWizardPanel.IsVisible = unlocked && !setupDone;
        DashboardPanel.IsVisible = unlocked && setupDone;
        SettingsButton.IsVisible = unlocked && setupDone;

        if (SetupWizardPanel.IsVisible)
        {
            LoadSetupTargetRows(state!.TargetInput);
            SyncLanguageCombos();
            RebuildSetupGpus();
            ValidateSetupDraft();
        }
        else if (!unlocked)
        {
            SyncLanguageCombos();
        }
    }

    private void SyncLanguageCombos()
    {
        bool wasSyncing = _syncing;
        _syncing = true;
        try
        {
            IReadOnlyList<LanguageOption> options = _strings.LanguageOptions;
            LanguageOption? selected = options.FirstOrDefault(o => string.Equals(o.Code, _strings.Language, StringComparison.OrdinalIgnoreCase))
                ?? options.FirstOrDefault();
            UnlockLanguageCombo.ItemsSource = options;
            UnlockLanguageCombo.SelectedItem = selected;
            SetupLanguageCombo.ItemsSource = options;
            SetupLanguageCombo.SelectedItem = selected;
        }
        finally
        {
            _syncing = wasSyncing;
        }
    }

    private void SyncStaticTexts()
    {
        SyncLanguageCombos();
        AutomationProperties.SetName(UnlockLanguageCombo, L("SettingLanguage"));
        AutomationProperties.SetName(SetupLanguageCombo, L("SettingLanguage"));
        ToolTip.SetTip(SettingsButton, L("Settings"));
        AutomationProperties.SetName(SettingsButton, L("Settings"));

        UnlockTitleText.Text = L("Unlock");
        UnlockHintText.Text = L(_session.SupportsAutomaticUnlock ? "SystemVaultHint" : "VaultHint");
        UnlockActionButton.Content = L("Unlock");
        UnlockDataDirText.Text = $"{L("DataDirectory")}: {_session.DirectoryPath}";

        SetupTitleText.Text = L("SetupTitle");
        ToolTip.SetTip(SetupRuleHelpButton, L("SuffixRuleHint"));
        AutomationProperties.SetName(SetupRuleHelpButton, L("SuffixRuleHint"));
        SetupRuleHelpFlyoutText.Text = L("SuffixRuleHint");
        SetupTargetBox.PlaceholderText = L("TargetPlaceholder");
        AutomationProperties.SetName(SetupTargetBox, L("SectionTarget"));
        ToolTip.SetTip(SetupTargetRow0RemoveButton, L("TargetRemoveTooltip"));
        AutomationProperties.SetName(SetupTargetRow0RemoveButton, L("TargetRemoveTooltip"));
        ToolTip.SetTip(SetupAddTargetButton, L("TargetAddButton"));
        AutomationProperties.SetName(SetupAddTargetButton, L("TargetAddButton"));
        SetupMatchAnywhereLabel.Text = L("TargetMatchAnywhereLabel");
        ToolTip.SetTip(SetupMatchAnywhereHelpButton, L("TargetMatchAnywhereHint"));
        AutomationProperties.SetName(SetupMatchAnywhereHelpButton, L("TargetMatchAnywhereHint"));
        SetupMatchAnywhereHelpFlyoutText.Text = L("TargetMatchAnywhereHint");
        AutomationProperties.SetName(SetupMatchAnywhereToggle, L("TargetMatchAnywhereLabel"));
        ToolTip.SetTip(SetupInsertDigitsButton, L("TargetInsertDigitsTooltip"));
        ToolTip.SetTip(SetupInsertLettersButton, L("TargetInsertLettersTooltip"));
        ToolTip.SetTip(SetupInsertCustomClassButton, L("TargetInsertCustomClassTooltip"));
        ToolTip.SetTip(SetupStructureHelpButton, L("TargetStructureHint"));
        AutomationProperties.SetName(SetupStructureHelpButton, L("TargetStructureHint"));
        SetupStructureHelpFlyoutText.Text = L("TargetStructureHint");
        KeyIdStructureMode currentSetupMode = SelectedSetupStructureMode();
        SetupStructureOption[] setupStructOptions =
        [
            new(KeyIdStructureMode.None, L("TargetStructureNone")),
            new(KeyIdStructureMode.Twin, L("TargetStructureTwin")),
            new(KeyIdStructureMode.Palindrome, L("TargetStructurePalindrome"))
        ];
        bool prevSync = _syncing;
        _syncing = true;
        SetupStructureModeCombo.ItemsSource = setupStructOptions;
        SetupStructureModeCombo.SelectedItem = setupStructOptions.FirstOrDefault(o => o.Mode == currentSetupMode)
            ?? setupStructOptions[0];
        _syncing = prevSync;
        AutomationProperties.SetName(SetupStructureModeCombo, L("TargetStructureLabel"));
        MilestoneTitleText.Text = L("MilestoneSectionTitle");
        MilestoneWaitingHintText.Text = L("MilestoneActiveHint");
        MilestoneExportButton.Content = L("MilestoneExportButton");
        MilestoneDeleteButton.Content = new PathIcon { Data = Icons.Delete, Width = 12, Height = 12 };
        ToolTip.SetTip(MilestoneDeleteButton, L("MilestoneDeleteButton"));
        AutomationProperties.SetName(MilestoneDeleteButton, L("MilestoneDeleteButton"));
        foreach (var extra in _setupExtraTargetRows)
        {
            extra.Box.PlaceholderText = L("TargetPlaceholder");
            AutomationProperties.SetName(extra.Box, L("SectionTarget"));
            ToolTip.SetTip(extra.RemoveBtn, L("TargetRemoveTooltip"));
            AutomationProperties.SetName(extra.RemoveBtn, L("TargetRemoveTooltip"));
        }
        SetupGpusHeading.Text = L("SectionGpus");
        SetupNoGpuText.Text = L("NoGpuError");
        SetupLanguageLabel.Text = L("SectionLanguage");
        SetupStartButton.Content = L("Finish");

        TierEcoButton.Content = L("TierEco");
        TierBalancedButton.Content = L("TierBalanced");
        TierEfficiencyButton.Content = L("TierEfficiency");
        TierMaxButton.Content = L("TierMax");
        NoMatchesText.Text = L("NoResults");
        ClearAllButton.Content = L("ClearAll");
        TrayHintText.Text = L("TraySpeedupGenericHint");
        UpdateOpenReleaseButton.Content = L("UpdateOpenReleaseButton");
        ToolTip.SetTip(UpdateDismissButton, L("UpdateDismissTooltip"));
        AutomationProperties.SetName(UpdateDismissButton, L("UpdateDismissTooltip"));
        RenderUpdateBanner();
    }

    private void OnSessionUpdateStateChanged() => Dispatcher.UIThread.Post(RenderUpdateBanner);

    private void RenderUpdateBanner()
    {
        ReleaseUpdateCheckResult? result = _session.LastUpdateResult;
        bool visible = result is { Status: ReleaseUpdateStatus.UpdateAvailable }
            && !string.IsNullOrWhiteSpace(result.LatestVersion)
            && ReleaseUpdateChecker.IsSafeReleaseUrl(result.ReleaseUrl)
            && !_session.IsUpdateBannerDismissed;
        UpdateBanner.IsVisible = visible;
        if (visible)
        {
            UpdateBannerText.Text = string.Format(CultureInfo.InvariantCulture, L("UpdateAvailableFormat"), result!.LatestVersion);
        }
    }

    private void OnOpenUpdateReleaseClick(object? sender, RoutedEventArgs e)
    {
        string url = ReleaseUpdateChecker.IsSafeReleaseUrl(_session.LastUpdateResult?.ReleaseUrl)
            ? _session.LastUpdateResult!.ReleaseUrl!
            : ReleaseUpdateChecker.LatestReleasePageUrl;
        DesktopSession.OpenApprovedExternalUrl(url);
    }

    private void OnDismissUpdateBannerClick(object? sender, RoutedEventArgs e)
    {
        _session.DismissUpdateBanner();
    }

    private void ApplyTierTooltips()
    {
        SetTierTip(TierEcoWrap, TierEcoButton, "TierEcoTooltip");
        SetTierTip(TierBalancedWrap, TierBalancedButton, "TierBalancedTooltip");
        SetTierTip(TierEfficiencyWrap, TierEfficiencyButton, "TierEfficiencyTooltip");
        SetTierTip(TierMaxWrap, TierMaxButton, "TierMaxTooltip");
    }

    private void SetTierTip(Border wrap, Button btn, string key) { string tip = L(key); ToolTip.SetTip(wrap, tip); ToolTip.SetTip(btn, tip); }

    private void RebuildSetupGpus()
    {
        _setupGpuChecks.Clear();
        SetupGpusList.Children.Clear();
        if (_session.Coordinator is not { } coordinator) return;
        SetupNoGpuText.IsVisible = coordinator.Devices.Count == 0;
        bool multi = coordinator.Devices.Count > 1;
        foreach (GpuDeviceInfo gpu in coordinator.Devices)
        {
            var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto"), ColumnSpacing = 8 };
            var check = new CheckBox { Content = gpu.Name, IsChecked = coordinator.IsDeviceEnabled(gpu.DeviceKey), IsEnabled = multi };
            check.IsCheckedChanged += async (_, _) =>
            {
                if (_syncing || _session.Coordinator is null) return;
                try { await _session.Coordinator.SetDeviceEnabledAsync(gpu.DeviceKey, check.IsChecked == true); }
                catch { SetError(L("OperationFailed")); }
            };
            Grid.SetColumn(check, 0);
            var pill = new Border { Classes = { "pill" }, VerticalAlignment = VerticalAlignment.Center };
            var label = new TextBlock { Text = gpu.BackendName, FontSize = 11 };
            label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("TextSecondaryBrush"));
            pill.Child = label;
            Grid.SetColumn(pill, 1);
            row.Children.Add(check);
            row.Children.Add(pill);
            SetupGpusList.Children.Add(row);
            _setupGpuChecks[gpu.DeviceKey] = check;
        }
    }

    private void LoadSetupTargetRows(string? serialized)
    {
        bool wasSyncing = _syncing;
        _syncing = true;
        try
        {
            var (entries, matchAnywhere, structureMode) = KeyIdPattern.SplitSerializedInputWithStructure(serialized);
            SetupTargetBox.Text = entries.Length > 0 ? entries[0] : string.Empty;
            _setupExtraTargetRows.Clear();
            SetupExtraTargetRowsPanel.Children.Clear();
            for (int i = 1; i < entries.Length && i < KeyIdPattern.MaxInputEntries; i++)
            {
                AddSetupExtraTargetRowCore(entries[i]);
            }

            SetupMatchAnywhereToggle.IsChecked = matchAnywhere;
            if (SetupStructureModeCombo.ItemsSource is IEnumerable<SetupStructureOption> opts)
            {
                SetupStructureModeCombo.SelectedItem = opts.FirstOrDefault(o => o.Mode == structureMode)
                    ?? opts.FirstOrDefault();
            }
            SyncSetupTargetRowControls();
        }
        finally
        {
            _syncing = wasSyncing;
        }
    }

    private void AddSetupExtraTargetRowCore(string initialText)
    {
        var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto"), ColumnSpacing = 6 };
        var box = new TextBox
        {
            Text = initialText,
            PlaceholderText = L("TargetPlaceholder"),
            FontSize = 14.5,
            MaxLength = 64,
            TextAlignment = TextAlignment.Center
        };
        if (this.TryFindResource("MonoFont", out object? monoFont) && monoFont is FontFamily ff)
        {
            box.FontFamily = ff;
        }
        AutomationProperties.SetName(box, L("SectionTarget"));
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && !_syncing) ValidateSetupDraft();
        };
        Grid.SetColumn(box, 0);

        var removeBtn = new Button
        {
            Classes = { "icon-ghost" },
            Content = "-",
            FontSize = 14
        };
        if (monoFont is FontFamily ffBtn) removeBtn.FontFamily = ffBtn;
        ToolTip.SetTip(removeBtn, L("TargetRemoveTooltip"));
        AutomationProperties.SetName(removeBtn, L("TargetRemoveTooltip"));
        Grid.SetColumn(removeBtn, 1);

        var entry = (row, box, removeBtn);
        removeBtn.Click += (_, _) =>
        {
            if (_setupExtraTargetRows.Remove(entry))
            {
                SetupExtraTargetRowsPanel.Children.Remove(row);
                SyncSetupTargetRowControls();
                ValidateSetupDraft();
            }
        };

        row.Children.Add(box);
        row.Children.Add(removeBtn);
        _setupExtraTargetRows.Add(entry);
        SetupExtraTargetRowsPanel.Children.Add(row);
    }

    private void OnSetupAddTargetClick(object? sender, RoutedEventArgs e)
    {
        if (1 + _setupExtraTargetRows.Count >= KeyIdPattern.MaxInputEntries) return;
        AddSetupExtraTargetRowCore(string.Empty);
        SyncSetupTargetRowControls();
        ValidateSetupDraft();
    }

    private void OnSetupRemoveRow0Click(object? sender, RoutedEventArgs e)
    {
        if (_setupExtraTargetRows.Count == 0) return;
        var firstExtra = _setupExtraTargetRows[0];
        _syncing = true;
        SetupTargetBox.Text = firstExtra.Box.Text;
        _syncing = false;
        _setupExtraTargetRows.RemoveAt(0);
        SetupExtraTargetRowsPanel.Children.Remove(firstExtra.Row);
        SyncSetupTargetRowControls();
        ValidateSetupDraft();
    }

    private void OnSetupMatchAnywhereChanged(object? sender, RoutedEventArgs e)
    {
        if (!_syncing) ValidateSetupDraft();
    }

    private void SyncSetupTargetRowControls()
    {
        SetupTargetRow0RemoveButton.IsVisible = _setupExtraTargetRows.Count > 0;
        SetupAddTargetButton.IsEnabled = !_busy && (1 + _setupExtraTargetRows.Count) < KeyIdPattern.MaxInputEntries;
    }

    private string[] CollectSetupTargetInputs()
    {
        string[] inputs = new string[1 + _setupExtraTargetRows.Count];
        inputs[0] = SetupTargetBox.Text ?? string.Empty;
        for (int i = 0; i < _setupExtraTargetRows.Count; i++)
        {
            inputs[i + 1] = _setupExtraTargetRows[i].Box.Text ?? string.Empty;
        }

        return inputs;
    }

    private KeyIdStructureMode SelectedSetupStructureMode() =>
        SetupStructureModeCombo.SelectedItem is SetupStructureOption opt ? opt.Mode : KeyIdStructureMode.None;

    private void OnSetupInsertTokenClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string token) return;
        TextBox targetBox = _setupExtraTargetRows.Count > 0 ? _setupExtraTargetRows[^1].Box : SetupTargetBox;
        targetBox.Text = (targetBox.Text ?? string.Empty) + token;
        ValidateSetupDraft();
    }

    private void ValidateSetupDraft()
    {
        DraftValidation v = DesktopDisplayMapper.ValidateDraft(
            CollectSetupTargetInputs(),
            SetupMatchAnywhereToggle.IsChecked == true,
            _strings,
            SelectedSetupStructureMode());
        SetupPreviewText.Text = v.FormattedPreview;
        SetupValidationText.Text = v.ErrorText;
        SetupValidationText.IsVisible = v.HasError;
        SyncSetupTargetRowControls();
        SetupStartButton.IsEnabled = !_busy && v.IsValid;
    }

    internal void Refresh()
    {
        if (!IsVisible || WindowState == WindowState.Minimized) return;
        if (_lastRefresh != 0 && Stopwatch.GetElapsedTime(_lastRefresh) < _timer.Interval) return;
        _lastRefresh = Stopwatch.GetTimestamp();
        RenderCount++;
        RenderCurrentState();
    }

    private void ForceRefresh() { _lastRefresh = 0; Refresh(); }

    private void RenderCurrentState()
    {
        ErrorBannerText.Text = _errorText;
        ErrorBanner.IsVisible = !string.IsNullOrEmpty(_errorText);
        if (_session.Coordinator is not { } coordinator)
        {
            StatusDot.Fill = Brush.Parse("#808080");
            return;
        }

        CoordinatorTelemetry t = coordinator.LatestTelemetry;
        StatusDot.Fill = Brush.Parse(t.State switch
        {
            CoordinatorState.Running or CoordinatorState.Calibrating => "#16A34A",
            CoordinatorState.Faulted => "#DC2626",
            CoordinatorState.Stopping or CoordinatorState.Paused => "#D97706",
            _ => "#808080"
        });

        AppPersistedState state = _session.StateStore.Load();
        KeyIdPattern.TryParse(state.TargetInput, out KeyIdPattern? activePattern, out _);
        IReadOnlyList<MatchedKeyRecord> matches = _session.Matches();
        TelemetryDisplay d = DesktopDisplayMapper.BuildDisplay(coordinator, t, activePattern, matches, _strings, _busy);

        ActivePreviewText.Text = activePattern?.FormattedDisplay ?? "**** **** **** ****";
        ToolTip.SetTip(ActivePreviewText, activePattern?.FullSummaryDisplay);
        RateNumberText.Text = d.RateNumber;
        RateUnitText.Text = d.RateUnit;
        EfficiencyBadgeText.Text = d.BadgeText;
        ToolTip.SetTip(EfficiencyBadgeBorder, d.BadgeTooltip);

        UpdateTierButton(TierEcoButton, PowerTier.Eco, d.DisplayTier, d.TierSelectorEnabled);
        UpdateTierButton(TierBalancedButton, PowerTier.Balanced, d.DisplayTier, d.TierSelectorEnabled);
        UpdateTierButton(TierEfficiencyButton, PowerTier.Efficiency, d.DisplayTier, d.TierSelectorEnabled);
        UpdateTierButton(TierMaxButton, PowerTier.Max, d.DisplayTier, d.TierSelectorEnabled);

        PrimaryActionButton.Content = d.PrimaryButtonText;
        PrimaryActionButton.IsEnabled = d.CanPrimaryAction;
        SearchProgressBar.Value = d.ProgressPercent;
        ProbabilityText.Text = d.ProbabilityText;
        ToolTip.SetTip(ProbabilityText, string.IsNullOrEmpty(d.SingleHashTooltip) ? null : d.SingleHashTooltip);
        CheckedCountText.Text = d.CheckedText;
        ToolTip.SetTip(CheckedCountText, $"{d.CheckedExactTooltip} \u00B7 {L("Verified")}: {t.SessionWork.VerifiedHits:N0}");
        EtaText.Text = d.EtaText;
        ToolTip.SetTip(EtaText, d.EtaTooltip);

        if (d.ErrorText is not null) { ErrorBannerText.Text = d.ErrorText; ErrorBanner.IsVisible = true; }
        var (hintVisible, hintText) = DesktopDisplayMapper.ComputeEmptyResultsHint(t, matches.Count > 0, state.MinimizeToTrayOnClose, _strings);
        TrayHintText.Text = hintText;
        TrayHintText.IsVisible = hintVisible;
        RenderMilestone(t);
        RenderMatches(matches);
        _settingsWindow?.RefreshDynamicState();
    }

    private static void UpdateTierButton(Button button, PowerTier tier, PowerTier activeTier, bool enabled)
    {
        bool selected = tier == activeTier;
        button.Classes.Set("tier-active", selected);
        button.Classes.Set("tier-ghost", !selected);
        button.IsEnabled = enabled;
    }

    private void SetError(string? message)
    {
        _errorText = message ?? string.Empty;
        ErrorBannerText.Text = _errorText;
        ErrorBanner.IsVisible = !string.IsNullOrEmpty(_errorText);
    }

    private void FlashNotice(string text)
    {
        TransientNoticeText.Text = text;
        TransientNoticeText.IsVisible = true;
        _noticeTimer?.Stop();
        _noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _noticeTimer.Tick += (_, _) =>
        {
            _noticeTimer.Stop();
            TransientNoticeText.IsVisible = false;
            TransientNoticeText.Text = string.Empty;
            ForceRefresh();
        };
        _noticeTimer.Start();
    }

    private async Task TickAsync()
    {
        if (_ticking || _quitting) return;
        _ticking = true;
        try
        {
            if (_platform is not null)
            {
                bool active = _isMeasuringCurve || _session.Coordinator?.CurrentState is CoordinatorState.Running or CoordinatorState.Calibrating;
                await _platform.SetSearchingAsync(active);
                if (_quitting) return;
                if (!_isMeasuringCurve && !IsVisible && !await _platform.CanStayHiddenAsync()) ShowWindow();
                _platform.SyncMenuState();
            }
            if (!_busy) Refresh();
        }
        catch { if (IsVisible) SetError(L("OperationFailed")); }
        finally { _ticking = false; }
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_quitting || !await _actions.WaitAsync(0)) return;
        _busy = true;
        ForceRefresh();
        try { SetError(null); await action(); }
        catch (ArgumentException) { SetError(L("ExportRequired") + " / " + L("SuffixRuleHint")); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        { SetError(L("BackendError")); }
        catch (Exception) when (_session.Coordinator is null && _session.SupportsAutomaticUnlock
            && (AutomaticVault.IsAutomatic(_session.DirectoryPath) || !File.Exists(Path.Combine(_session.DirectoryPath, "vault.key.json"))))
        { SetError(L("SystemVaultFailed")); }
        catch (Exception) { SetError(L(_session.Coordinator is null ? "UnlockFailed" : "OperationFailed")); }
        finally { _busy = false; _actions.Release(); ForceRefresh(); }
    }

    internal async Task BeginCurveWindowIsolationAsync(string statusLine, Action onCancel)
    {
        _isMeasuringCurve = true;
        if (_platform is not null)
        {
            await _platform.SetSearchingAsync(true);
            _platform.SetCurveMeasurementOverlay(true, statusLine, onCancel);
        }

        Hide();
    }

    internal void UpdateCurveTrayProgress(string statusLine, Action onCancel)
    {
        _platform?.SetCurveMeasurementOverlay(true, statusLine, onCancel);
    }

    internal async Task EndCurveWindowIsolationAsync()
    {
        _isMeasuringCurve = false;
        if (_platform is not null)
        {
            _platform.SetCurveMeasurementOverlay(false, null, null);
            await _platform.SetSearchingAsync(false);
        }

        ShowWindow();
    }

    public void ShowWindow() { Show(); WindowState = WindowState.Normal; Activate(); ForceRefresh(); }

    public async Task QuitAsync()
    {
        if (_quitting) return;
        _quitting = true;
        _noticeTimer?.Stop();
        _settingsWindow?.Close();
        foreach (Window owned in OwnedWindows.ToArray()) owned.Close();
        await _actions.WaitAsync();
        try
        {
            await _session.DisposeAsync();
            if (_platform is not null) await _platform.DisposeAsync();
            _timer.Stop();
            _allowClose = true;
            Close();
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime) lifetime.Shutdown();
        }
        catch { _quitting = false; SetError(L("OperationFailed")); ShowWindow(); }
        finally { _actions.Release(); }
    }
}
