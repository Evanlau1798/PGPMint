using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PGPMint.App.Services;
using PGPMint.App.ViewModels;
using PGPMint.Core.Search;
using PGPMint.Core.Storage;
using PGPMint.Core.Submission;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace PGPMint.App;

public sealed partial class SettingsWindow : Window
{
    private const uint WmSetIcon = 0x0080;
    private const int SwRestore = 9;
    private const int LogicalDefaultWidth = 520;
    private const int LogicalDefaultHeight = 560;
    private const int LogicalMinWidth = 380;
    private const int LogicalMinHeight = 420;
    private const double TwoColumnBreakpointDip = 460.0;

    private readonly IntPtr _hwnd;
    private readonly TrayIconService _trayIcon;
    private readonly WindowMinSizeHelper _minSizeHelper;
    private readonly Action? _hideAllWindowsForBenchmark;
    private readonly Action? _restoreWindowsAfterBenchmark;
    private bool _isClosed;
    private bool _syncingLangCombo;
    private bool _syncingMaxTempCombo;
    private bool _syncingStructureCombo;
    private bool _centeredOnce;
    private bool _initialHeightLocked;
    private Expander? _pendingBringIntoView;
    private int _lastDesiredLogicalHeight;
    private int _currentPrefColumns;

    public MainViewModel ViewModel { get; }

    public SettingsWindow(
        MainViewModel viewModel,
        TrayIconService trayIcon,
        Action? hideAllWindowsForBenchmark = null,
        Action? restoreWindowsAfterBenchmark = null)
    {
        ViewModel = viewModel;
        _trayIcon = trayIcon;
        _hideAllWindowsForBenchmark = hideAllWindowsForBenchmark;
        _restoreWindowsAfterBenchmark = restoreWindowsAfterBenchmark;

        InitializeComponent();

        _hwnd = WindowNative.GetWindowHandle(this);
        _minSizeHelper = new WindowMinSizeHelper(_hwnd, LogicalMinWidth, LogicalMinHeight);
        ConfigureWindowChrome();

        LanguageComboBox.ItemsSource = ViewModel.LanguageOptions;
        LanguageComboBox.Loaded += (_, _) => SyncLanguageCombo();
        MaxGpuTempComboBox.ItemsSource = ViewModel.MaxGpuTempOptions;
        MaxGpuTempComboBox.Loaded += (_, _) => SyncMaxGpuTempCombo();
        StructureModeComboBox.ItemsSource = ViewModel.StructureModeOptions;
        StructureModeComboBox.Loaded += (_, _) => SyncStructureModeCombo();

        ViewModel.SyncDraftFromActive();
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        Closed += OnSettingsWindowClosed;
        double clientWidthDip = AppWindow.ClientSize.Width / WindowMinSizeHelper.GetDpiScale(_hwnd);
        ApplyResponsivePreferencesLayout(clientWidthDip);
        UpdateVisualStates();

        // Fit the first visible frame using the same content and width as the settings layout.
        Bindings.Initialize();
        SettingsContentPanel.Measure(new Windows.Foundation.Size(clientWidthDip, double.PositiveInfinity));
        ResizeToContent(SettingsContentPanel.DesiredSize.Height);
    }

    private void OnSettingsWindowClosed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        _minSizeHelper.Dispose();
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        Bindings.StopTracking();
    }

    private void ConfigureWindowChrome()
    {
        try
        {
            SystemBackdrop = new MicaBackdrop();
        }
        catch
        {
            // Fallback on Windows 10
        }

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragArea);

        if (_trayIcon.AppIconHandle != IntPtr.Zero)
        {
            SendMessageW(_hwnd, WmSetIcon, IntPtr.Zero, _trayIcon.AppIconHandle);
            SendMessageW(_hwnd, WmSetIcon, (IntPtr)1, _trayIcon.AppIconHandle);
        }

        WindowMinSizeHelper.CenterAndResizeOnScreen(
            AppWindow,
            _hwnd,
            LogicalDefaultWidth,
            LogicalDefaultHeight);
    }

    private void OnSettingsContentSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_pendingBringIntoView is { } target)
        {
            _pendingBringIntoView = null;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!_isClosed && target.IsExpanded)
                {
                    target.StartBringIntoView(new BringIntoViewOptions
                    {
                        AnimationDesired = true,
                        VerticalAlignmentRatio = 0.9
                    });
                }
            });
        }

        if (_initialHeightLocked || TargetAdvancedExpander.IsExpanded || AdvancedSettingsExpander.IsExpanded)
        {
            return;
        }

        ResizeToContent(e.NewSize.Height);
        _initialHeightLocked = true;
    }

    private void OnDrawerExpanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        _initialHeightLocked = true;
        _pendingBringIntoView = sender;
    }

    private void ResizeToContent(double contentHeight)
    {
        if (_isClosed || contentHeight <= 0)
        {
            return;
        }

        // Title bar (38 DIP) + 2 DIP slack to absorb DPI scaling rounding so collapsed content never overflows into a 1px scroll.
        int desiredClientLogicalHeight = (int)Math.Ceiling(contentHeight) + 40;
        if (_centeredOnce
            && desiredClientLogicalHeight <= _lastDesiredLogicalHeight
            && (_lastDesiredLogicalHeight - desiredClientLogicalHeight) <= 4)
        {
            return;
        }

        bool centerNow = !_centeredOnce;
        _centeredOnce = true;
        _lastDesiredLogicalHeight = desiredClientLogicalHeight;

        WindowMinSizeHelper.ResizeClientHeightClampedToWorkArea(
            AppWindow,
            _hwnd,
            desiredClientLogicalHeight,
            LogicalMinHeight,
            centerOnMonitor: centerNow);
    }

    private void OnRootLayoutSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyResponsivePreferencesLayout(e.NewSize.Width);
    }

    private void ApplyResponsivePreferencesLayout(double widthDip)
    {
        int cols = widthDip >= TwoColumnBreakpointDip ? 2 : 1;
        if (cols == _currentPrefColumns)
        {
            return;
        }

        _currentPrefColumns = cols;
        PreferencesGrid.ColumnDefinitions.Clear();
        PreferencesGrid.RowDefinitions.Clear();

        for (int c = 0; c < cols; c++)
        {
            PreferencesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        ToggleSwitch[] switches = [PrefAutoPause, PrefMinimizeToTray, PrefShowMiniHud, PrefStartWithWindows];
        int rows = (switches.Length + cols - 1) / cols;
        for (int r = 0; r < rows; r++)
        {
            PreferencesGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        for (int i = 0; i < switches.Length; i++)
        {
            Grid.SetRow(switches[i], i / cols);
            Grid.SetColumn(switches[i], i % cols);
        }
    }

    public void FocusWindow()
    {
        AppWindow.Show();
        ShowWindow(_hwnd, SwRestore);
        SetForegroundWindow(_hwnd);
        Activate();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.HasDraftError)
            or nameof(MainViewModel.HasTimestampRangeError)
            or nameof(MainViewModel.CanEditTarget)
            or nameof(MainViewModel.SelectedLanguageCode)
            or nameof(MainViewModel.SelectedMaxGpuTempLimitValue)
            or nameof(MainViewModel.DraftStructureMode)
            or nameof(MainViewModel.IsUpdateAvailable)
            or nameof(MainViewModel.IsCheckingForUpdates)
            or nameof(MainViewModel.UpdateStatusText)
            or "")
        {
            UpdateVisualStates();
        }
    }

    private void UpdateVisualStates()
    {
        SettingsValidationErrorText.Visibility = ViewModel.HasDraftError ? Visibility.Visible : Visibility.Collapsed;
        TimestampRangeErrorText.Visibility = ViewModel.HasTimestampRangeError ? Visibility.Visible : Visibility.Collapsed;
        bool hasStatus = !string.IsNullOrWhiteSpace(ViewModel.UpdateStatusText) || ViewModel.IsUpdateAvailable;
        UpdateStatusRow.Visibility = hasStatus ? Visibility.Visible : Visibility.Collapsed;
        OpenUpdateReleaseButton.Visibility = ViewModel.IsUpdateAvailable ? Visibility.Visible : Visibility.Collapsed;
        if (ViewModel.IsUpdateAvailable)
        {
            UpdateStatusText.Foreground = new SolidColorBrush(Color.FromArgb(255, 16, 185, 129));
        }
        else
        {
            UpdateStatusText.ClearValue(TextBlock.ForegroundProperty);
        }

        ApplyFrameValidationVisual(SettingsInputFrame, ViewModel.HasDraftError);
        SyncLanguageCombo();
        SyncMaxGpuTempCombo();
        SyncStructureModeCombo();

        if (!string.Equals(RootLayout.Language, ViewModel.Loc.ActiveLanguageCode, StringComparison.OrdinalIgnoreCase))
        {
            RootLayout.Language = ViewModel.Loc.ActiveLanguageCode;
        }

        Title = $"PGPMint - {ViewModel.Loc.Settings}";
    }

    private void SyncStructureModeCombo()
    {
        _syncingStructureCombo = true;
        try
        {
            StructureModeComboBox.SelectedValue = ViewModel.DraftStructureMode.ToString();
            if (StructureModeComboBox.SelectedIndex < 0 && ViewModel.StructureModeOptions.Count > 0)
            {
                int idx = Math.Clamp((int)ViewModel.DraftStructureMode, 0, ViewModel.StructureModeOptions.Count - 1);
                StructureModeComboBox.SelectedIndex = idx;
            }
        }
        finally
        {
            _syncingStructureCombo = false;
        }
    }

    private void OnStructureModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingStructureCombo)
        {
            return;
        }

        if (StructureModeComboBox.SelectedItem is StructureModeOption opt)
        {
            ViewModel.SetDraftStructureMode(opt.Mode);
        }
    }

    private void OnInsertCharClassClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string token)
        {
            ViewModel.InsertDraftTargetToken(token);
        }
    }

    private void OnIncrementTokenRepeatClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is TargetTokenViewModel token)
        {
            token.IncrementRepeat();
        }
    }

    private void OnDecrementTokenRepeatClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is TargetTokenViewModel token)
        {
            token.DecrementRepeat();
        }
    }

    private void OnRemoveTokenClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is TargetTokenViewModel token)
        {
            ViewModel.RemoveDraftTargetToken(token);
        }
    }

    private void SyncLanguageCombo()
    {
        _syncingLangCombo = true;
        try
        {
            LanguageComboBox.SelectedValue = ViewModel.SelectedLanguageCode;
        }
        finally
        {
            _syncingLangCombo = false;
        }
    }

    private void OnLanguageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingLangCombo)
        {
            return;
        }

        if (LanguageComboBox.SelectedValue is string code && !string.IsNullOrWhiteSpace(code))
        {
            ViewModel.SetLanguage(code);
        }
    }

    private void SyncMaxGpuTempCombo()
    {
        _syncingMaxTempCombo = true;
        try
        {
            MaxGpuTempComboBox.SelectedValue = ViewModel.SelectedMaxGpuTempLimitValue;
        }
        finally
        {
            _syncingMaxTempCombo = false;
        }
    }

    private void OnMaxGpuTempSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingMaxTempCombo)
        {
            return;
        }

        if (MaxGpuTempComboBox.SelectedValue is int limitValue)
        {
            ViewModel.SetMaxGpuTempLimit(limitValue);
        }
    }

    private static void ApplyFrameValidationVisual(Border frame, bool hasError)
    {
        if (hasError)
        {
            frame.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 239, 68, 68));
            frame.Background = new SolidColorBrush(Color.FromArgb(28, 239, 68, 68));
        }
        else
        {
            frame.BorderBrush = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
            frame.Background = null;
        }
    }

    private void OnAddDraftTargetRowClick(object sender, RoutedEventArgs e)
    {
        ViewModel.AddDraftTargetRow();
    }

    private void OnRemoveDraftTargetRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is DraftTargetRowViewModel row)
        {
            ViewModel.RemoveDraftTargetRow(row);
        }
    }

    private void OnTargetTextBoxLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox textBox)
        {
            CenteredTextBoxHelper.Attach(textBox);
        }
    }

    private void OnTargetTextBoxUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox textBox)
        {
            CenteredTextBoxHelper.Detach(textBox);
        }
    }

    private async void OnApplyTargetClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await ViewModel.ApplyDraftTargetFromSettingsAsync();
            if (!_isClosed)
            {
                UpdateVisualStates();
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                ViewModel.ReportError(ex.Message);
            }
        }
    }

    private async void OnApplyTimestampRangeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await ViewModel.ApplyCreationTimestampRangeAsync();
            if (!_isClosed)
            {
                UpdateVisualStates();
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                ViewModel.ReportError(ex.Message);
            }
        }
    }

    private async void OnRecalibrateClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await ViewModel.RecalibrateAsync();
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                ViewModel.ReportError(ex.Message);
            }
        }
    }

    private async void OnMeasureCurveClick(object sender, RoutedEventArgs e)
    {
        try
        {
            IReadOnlyList<GpuDeviceInfo> allGpus = ViewModel.AvailableGpuDevices;
            if (allGpus.Count == 0)
            {
                return;
            }

            IReadOnlyList<GpuDeviceInfo>? selectedGpus = await PromptCurveSetupAsync(allGpus);
            if (selectedGpus is null || selectedGpus.Count == 0)
            {
                return;
            }

            await ViewModel.StopSearchIfActiveForCurveAsync();

            // Hide all WinUI 3 windows and show the pure-CPU progress overlay BEFORE pre-flight
            // contention detection so Mica/dialog fade-out animations never trigger a false dwm.exe
            // block while giving immediate visual confirmation that measurement has started.
            while (true)
            {
                AppWindow.Hide();
                _hideAllWindowsForBenchmark?.Invoke();
                CancellationToken preflightToken = ViewModel.BeginCurvePreFlightOverlay(selectedGpus, _hwnd);

                GpuContentionReport preflight;
                try
                {
                    await Task.Delay(700, preflightToken);
                    preflight = await ViewModel.CheckCurveContentionAsync(selectedGpus, preflightToken);
                }
                catch (OperationCanceledException)
                {
                    ViewModel.EndCurveOverlay();
                    if (!_isClosed)
                    {
                        AppWindow.Show();
                        FocusWindow();
                    }

                    _restoreWindowsAfterBenchmark?.Invoke();
                    return;
                }
                catch
                {
                    ViewModel.EndCurveOverlay();
                    if (!_isClosed)
                    {
                        AppWindow.Show();
                        FocusWindow();
                    }

                    _restoreWindowsAfterBenchmark?.Invoke();
                    throw;
                }

                if (!preflight.IsContended)
                {
                    break;
                }

                ViewModel.EndCurveOverlay();
                if (!_isClosed)
                {
                    AppWindow.Show();
                    FocusWindow();
                }

                _restoreWindowsAfterBenchmark?.Invoke();
                if (_isClosed)
                {
                    return;
                }

                string offenderLines = preflight.Offenders.Count > 0
                    ? string.Join("\n", preflight.Offenders.Select(o => $"- {o.ProcessName} ({o.EngineUtilPercent:F1}% {o.EngineKind})"))
                    : preflight.FormatOffenderSummary();

                var blockedDlg = new ContentDialog
                {
                    XamlRoot = Content.XamlRoot,
                    Title = ViewModel.Loc.MeasureCurveBlockedTitle,
                    Content = new TextBlock
                    {
                        Text = ViewModel.Loc.FormatMeasureCurveBlockedBody(offenderLines),
                        TextWrapping = TextWrapping.Wrap
                    },
                    PrimaryButtonText = ViewModel.Loc.MeasureCurveRetryCheckButton,
                    CloseButtonText = ViewModel.Loc.Cancel,
                    DefaultButton = ContentDialogButton.Primary
                };

                if (await blockedDlg.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }
            }

            CurveBenchmarkRunResult? runResult = null;
            GpuContentionAbortedException? contentionAbort = null;
            Exception? unexpectedError = null;
            bool cancelled = false;

            try
            {
                runResult = await ViewModel.RunCurveMeasurementAsync(selectedGpus, _ => { }, _hwnd);
            }
            catch (GpuContentionAbortedException ex)
            {
                contentionAbort = ex;
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            catch (Exception ex)
            {
                unexpectedError = ex;
            }
            finally
            {
                ViewModel.EndCurveOverlay();
                if (!_isClosed)
                {
                    AppWindow.Show();
                    FocusWindow();
                }

                _restoreWindowsAfterBenchmark?.Invoke();
            }

            if (_isClosed || cancelled)
            {
                return;
            }

            if (contentionAbort is not null)
            {
                string offenders = contentionAbort.Report.FormatOffenderSummary();
                var abortDlg = new ContentDialog
                {
                    XamlRoot = Content.XamlRoot,
                    Title = ViewModel.Loc.MeasureCurveAbortedTitle,
                    Content = new TextBlock
                    {
                        Text = ViewModel.Loc.FormatMeasureCurveAbortedBody(string.IsNullOrWhiteSpace(offenders) ? contentionAbort.Message : offenders),
                        TextWrapping = TextWrapping.Wrap
                    },
                    CloseButtonText = ViewModel.Loc.Cancel
                };
                await abortDlg.ShowAsync();
                return;
            }

            if (unexpectedError is not null)
            {
                ViewModel.ReportError(unexpectedError.Message);
                return;
            }

            if (runResult is not null)
            {
                await ShowCurveResultAndUploadPromptAsync(runResult);
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                ViewModel.ReportError(ex.Message);
            }
        }
    }

    private async Task<IReadOnlyList<GpuDeviceInfo>?> PromptCurveSetupAsync(IReadOnlyList<GpuDeviceInfo> allGpus)
    {
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = ViewModel.Loc.MeasureCurveNotice,
            TextWrapping = TextWrapping.Wrap
        });

        ComboBox? gpuCombo = null;
        if (allGpus.Count > 1)
        {
            panel.Children.Add(new TextBlock
            {
                Text = ViewModel.Loc.MeasureCurveSelectGpuLabel,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });

            gpuCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (GpuDeviceInfo dev in allGpus)
            {
                gpuCombo.Items.Add($"{dev.Name} ({dev.BackendName})");
            }

            gpuCombo.Items.Add(ViewModel.Loc.FormatMeasureCurveAllGpus(allGpus.Count));
            gpuCombo.SelectedIndex = 0;
            panel.Children.Add(gpuCombo);
        }

        var confirmDlg = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = ViewModel.Loc.MeasureCurveTitle,
            Content = panel,
            PrimaryButtonText = ViewModel.Loc.MeasureCurveStartButton,
            CloseButtonText = ViewModel.Loc.Cancel,
            DefaultButton = ContentDialogButton.Primary
        };

        if (await confirmDlg.ShowAsync() != ContentDialogResult.Primary)
        {
            return null;
        }

        return allGpus.Count == 1
            ? allGpus
            : (gpuCombo!.SelectedIndex >= allGpus.Count ? allGpus : [allGpus[gpuCombo.SelectedIndex]]);
    }

    private async Task ShowCurveResultAndUploadPromptAsync(CurveBenchmarkRunResult result)
    {
        CurveSubmissionDocument doc = result.Document;
        CurveDataPoint full = doc.Curve.FirstOrDefault(p => p.TargetPct == 100) ?? doc.Curve[^1];
        string gpuLabel = doc.Gpu.Count > 1 ? $"{doc.Gpu.Model} x{doc.Gpu.Count}" : doc.Gpu.Model;
        string summary = ViewModel.Loc.FormatMeasureCurveSummary(
            gpuLabel,
            full.ActualGhps,
            full.PowerMedianW,
            full.Mhpw,
            doc.Stability60s.MeanGhps,
            doc.Stability60s.CvPercent,
            result.SavedJsonPath ?? doc.BuildDefaultFileName());

        int selectedTrack = 0; // 0 = keep local, 1 = GitHub PR, 2 = anonymous worker
        ContentDialog? dlg = null;

        var bodyPanel = new StackPanel { Spacing = 14 };
        bodyPanel.Children.Add(new TextBlock
        {
            Text = summary,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });

        var actionsPanel = new StackPanel { Spacing = 8 };

        var ghBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(12, 8, 12, 8),
            Content = new TextBlock
            {
                Text = ViewModel.Loc.MeasureCurveUploadGitHub,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center
            }
        };
        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out object? accentStyleObj)
            && accentStyleObj is Style accentStyle)
        {
            ghBtn.Style = accentStyle;
        }

        var anonBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(12, 8, 12, 8),
            Content = new TextBlock
            {
                Text = ViewModel.Loc.MeasureCurveUploadAnonymous,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center
            }
        };

        ghBtn.Click += (_, _) =>
        {
            selectedTrack = 1;
            ghBtn.IsEnabled = false;
            anonBtn.IsEnabled = false;
            dlg?.Hide();
        };
        anonBtn.Click += (_, _) =>
        {
            selectedTrack = 2;
            ghBtn.IsEnabled = false;
            anonBtn.IsEnabled = false;
            dlg?.Hide();
        };

        actionsPanel.Children.Add(ghBtn);
        actionsPanel.Children.Add(anonBtn);
        bodyPanel.Children.Add(actionsPanel);

        dlg = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = ViewModel.Loc.MeasureCurveCompleteTitle,
            Content = bodyPanel,
            CloseButtonText = ViewModel.Loc.MeasureCurveKeepLocal,
            DefaultButton = ContentDialogButton.None
        };
        dlg.Opened += (_, _) => ghBtn.Focus(FocusState.Programmatic);

        await dlg.ShowAsync();
        if (selectedTrack == 0)
        {
            return;
        }

        try
        {
            using var client = new CurveSubmissionClient();
            CurveSubmissionResult uploadRes;

            if (selectedTrack == 1)
            {
                DeviceFlowPrompt prompt = await client.StartGitHubDeviceFlowAsync();
                MainViewModel.OpenExternalGitHubUrl(prompt.VerificationUri);

                using var authCts = new CancellationTokenSource();
                Task<string> tokenTask = client.PollGitHubAccessTokenAsync(prompt, authCts.Token);

                var waitDlg = new ContentDialog
                {
                    XamlRoot = Content.XamlRoot,
                    Title = ViewModel.Loc.MeasureCurveUploadGitHub,
                    Content = new TextBlock
                    {
                        Text = ViewModel.Loc.FormatMeasureCurveDeviceCode(prompt.VerificationUri, prompt.UserCode),
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    },
                    CloseButtonText = ViewModel.Loc.Cancel
                };

                _ = tokenTask.ContinueWith(_ => DispatcherQueue.TryEnqueue(() =>
                {
                    try { waitDlg.Hide(); }
                    catch { }
                }), TaskScheduler.Default);

                await waitDlg.ShowAsync();
                if (!tokenTask.IsCompletedSuccessfully)
                {
                    authCts.Cancel();
                    if (tokenTask.IsFaulted && tokenTask.Exception?.InnerException is { } err)
                    {
                        throw err;
                    }

                    return;
                }

                uploadRes = await client.SubmitViaGitHubTokenAsync(doc, await tokenTask);
            }
            else
            {
                uploadRes = await client.SubmitAnonymouslyViaWorkerAsync(doc);
            }

            MainViewModel.OpenExternalGitHubUrl(uploadRes.PullRequestUrl);
            var okDlg = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = ViewModel.Loc.MeasureCurveCompleteTitle,
                Content = new TextBlock
                {
                    Text = ViewModel.Loc.FormatMeasureCurveUploaded(uploadRes.PullRequestUrl),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                },
                CloseButtonText = ViewModel.Loc.Finish
            };
            await okDlg.ShowAsync();
        }
        catch (Exception ex)
        {
            ViewModel.ReportError(ex.Message);
        }
    }

    private async void OnGpuToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.Tag is not string deviceKey)
        {
            return;
        }

        try
        {
            bool actualState = await ViewModel.ToggleGpuAsync(deviceKey, cb.IsChecked == true);
            if (!_isClosed)
            {
                cb.IsChecked = actualState;
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                ViewModel.ReportError(ex.Message);
            }
        }
    }

    private async void OnExportSyncClick(object sender, RoutedEventArgs e)
    {
        try
        {
            bool hasMatches = ViewModel.HasMatches;
            bool includeKeys = false;
            string passphrase = string.Empty;

            if (hasMatches)
            {
                var includeCheck = new CheckBox
                {
                    Content = ViewModel.Loc.SyncIncludeKeysCheck,
                    IsChecked = true
                };
                var pwBox = new PasswordBox
                {
                    PlaceholderText = ViewModel.Loc.SyncBundlePassphrasePrompt
                };
                includeCheck.Checked += (_, _) => pwBox.IsEnabled = true;
                includeCheck.Unchecked += (_, _) => pwBox.IsEnabled = false;

                var body = new StackPanel { Spacing = 10 };
                body.Children.Add(includeCheck);
                body.Children.Add(pwBox);

                var dlg = new ContentDialog
                {
                    XamlRoot = Content.XamlRoot,
                    Title = ViewModel.Loc.SyncExportButton,
                    Content = body,
                    PrimaryButtonText = ViewModel.Loc.Save,
                    CloseButtonText = ViewModel.Loc.Cancel,
                    DefaultButton = ContentDialogButton.Primary
                };
                if (await dlg.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }

                includeKeys = includeCheck.IsChecked == true;
                passphrase = pwBox.Password;
                pwBox.Password = string.Empty;
                if (includeKeys && string.IsNullOrEmpty(passphrase))
                {
                    ViewModel.ReportError(ViewModel.Loc.SyncBundlePassphrasePrompt);
                    return;
                }
            }

            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = "pgpmint-sync"
            };
            picker.FileTypeChoices.Add("PGPMint Sync Bundle", [".pgpmint-sync"]);
            InitializeWithWindow.Initialize(picker, _hwnd);
            Windows.Storage.StorageFile? file = await picker.PickSaveFileAsync();
            if (file is null)
            {
                return;
            }

            ViewModel.ExportSyncBundle(file.Path, includeKeys, passphrase);
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                ViewModel.ReportError(ex.Message);
            }
        }
    }

    private async void OnImportSyncClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary
            };
            picker.FileTypeFilter.Add(".pgpmint-sync");
            InitializeWithWindow.Initialize(picker, _hwnd);
            Windows.Storage.StorageFile? file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            SyncBundleInfo info = SyncBundleService.Inspect(file.Path);
            string passphrase = string.Empty;
            if (info.HasEncryptedKeys && info.KeyCount > 0)
            {
                var pwBox = new PasswordBox
                {
                    PlaceholderText = ViewModel.Loc.SyncBundlePassphrasePrompt
                };
                var dlg = new ContentDialog
                {
                    XamlRoot = Content.XamlRoot,
                    Title = ViewModel.Loc.SyncImportButton,
                    Content = pwBox,
                    PrimaryButtonText = ViewModel.Loc.Apply,
                    CloseButtonText = ViewModel.Loc.Cancel,
                    DefaultButton = ContentDialogButton.Primary
                };
                if (await dlg.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }

                passphrase = pwBox.Password;
                pwBox.Password = string.Empty;
                if (string.IsNullOrEmpty(passphrase))
                {
                    return;
                }
            }

            ViewModel.ImportSyncBundle(file.Path, passphrase);
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                ViewModel.ReportError(ex.Message);
            }
        }
    }

    private async void OnCheckForUpdatesClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await ViewModel.CheckForUpdatesAsync(isManual: true);
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                ViewModel.ReportError(ex.Message);
            }
        }
    }

    private void OnOpenUpdateReleaseClick(object sender, RoutedEventArgs e)
    {
        ViewModel.OpenUpdateReleasePage();
    }

    private void OnOpenGitHubClick(object sender, RoutedEventArgs e)
    {
        ViewModel.OpenGitHubRepository();
    }

    private void OnOpenAuthorXClick(object sender, RoutedEventArgs e)
    {
        ViewModel.OpenAuthorXProfile();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
