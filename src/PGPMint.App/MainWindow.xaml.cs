using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PGPMint.App.Services;
using PGPMint.App.ViewModels;
using PGPMint.Core.Crypto;
using PGPMint.Core.Search;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace PGPMint.App;

public sealed partial class MainWindow : Window
{
    private const uint WmSetIcon = 0x0080;
    private const int SwRestore = 9;
    private const int LogicalDefaultWidth = 460;
    private const int LogicalBaseDashboardHeight = 456;
    private const int LogicalMinWidth = 380;
    private const int LogicalMinHeight = 436;
    private const int MilestoneCardExtraHeight = 92;
    private const int UpdateBannerExtraHeight = 52;
    private const int MaxAutoStretchMatches = 5;

    private readonly TrayIconService _trayIcon;
    private readonly Func<Task> _quitCallback;
    private readonly Action _openSettingsCallback;
    private readonly IntPtr _hwnd;
    private readonly WindowMinSizeHelper _minSizeHelper;
    private bool _allowClose;
    private bool _isDialogOpen;
    private bool _isStartingSetup;
    private bool _syncingLangCombo;
    private bool? _lastSizedSetupMode;
    private bool _lastSizedMilestoneVisible;
    private bool _lastSizedUpdateBannerVisible;
    private int _lastSizedVisibleMatchRows = -1;
    private double _lastSetupDesiredClientHeight;

    public MainViewModel ViewModel { get; }

    public MainWindow(
        MainViewModel viewModel,
        TrayIconService trayIcon,
        Func<Task> quitCallback,
        Action openSettingsCallback)
    {
        ViewModel = viewModel;
        _trayIcon = trayIcon;
        _quitCallback = quitCallback;
        _openSettingsCallback = openSettingsCallback;

        InitializeComponent();

        _hwnd = WindowNative.GetWindowHandle(this);
        _minSizeHelper = new WindowMinSizeHelper(_hwnd, LogicalMinWidth, LogicalMinHeight);
        ConfigureWindowChrome();

        SetupLanguageComboBox.ItemsSource = ViewModel.LanguageOptions;
        SetupLanguageComboBox.Loaded += (_, _) => SyncSetupLanguageCombo();
        SetupStructureModeComboBox.ItemsSource = ViewModel.StructureModeOptions;
        SetupStructureModeComboBox.Loaded += (_, _) => SyncSetupStructureModeCombo();

        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        UpdateVisualStates();
    }

    private void ConfigureWindowChrome()
    {
        try
        {
            SystemBackdrop = new MicaBackdrop();
        }
        catch
        {
            // Graceful fallback on Windows 10 systems without Mica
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
            LogicalBaseDashboardHeight);
        AppWindow.Closing += OnAppWindowClosing;
        Closed += (_, _) => _minSizeHelper.Dispose();
    }

    public void HideToTray()
    {
        AppWindow.Hide();
        ViewModel.SetMainWindowInTray(true);
    }

    public void ShowAndActivate()
    {
        ViewModel.SetMainWindowInTray(false);
        AppWindow.Show();
        ShowWindow(_hwnd, SwRestore);
        SetForegroundWindow(_hwnd);
        Activate();
    }

    public void ForceClose()
    {
        _allowClose = true;
        Close();
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose)
        {
            return;
        }

        if (ViewModel.MinimizeToTrayOnClose && !ViewModel.ShowSetupWizard)
        {
            args.Cancel = true;
            HideToTray();
        }
        else
        {
            args.Cancel = true;
            _ = _quitCallback();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsInitialized)
            or nameof(MainViewModel.State)
            or nameof(MainViewModel.ShowSetupWizard)
            or nameof(MainViewModel.DisplayTier)
            or nameof(MainViewModel.IsTierSelectorEnabled)
            or nameof(MainViewModel.HasDraftError)
            or nameof(MainViewModel.HasError)
            or nameof(MainViewModel.HasMatches)
            or nameof(MainViewModel.MatchesCount)
            or nameof(MainViewModel.ShowTraySpeedupHint)
            or nameof(MainViewModel.SelectedLanguageCode)
            or nameof(MainViewModel.DraftStructureMode)
            or nameof(MainViewModel.IsLadderActiveForPattern)
            or nameof(MainViewModel.HasActiveBestMilestone)
            or nameof(MainViewModel.IsUpdateBannerVisible)
            or "")
        {
            UpdateVisualStates();
        }
    }

    private void UpdateVisualStates()
    {
        StatusDot.Fill = ViewModel.State switch
        {
            CoordinatorState.Running => new SolidColorBrush(Color.FromArgb(255, 16, 185, 129)),
            CoordinatorState.Calibrating => new SolidColorBrush(Color.FromArgb(255, 245, 158, 11)),
            CoordinatorState.Faulted => new SolidColorBrush(Color.FromArgb(255, 239, 68, 68)),
            _ => new SolidColorBrush(Color.FromArgb(255, 128, 128, 128))
        };

        SetupWizardPanel.Visibility = ViewModel.ShowSetupWizard ? Visibility.Visible : Visibility.Collapsed;
        DashboardPanel.Visibility = ViewModel.ShowDashboard ? Visibility.Visible : Visibility.Collapsed;
        SettingsButton.Visibility = ViewModel.ShowDashboard ? Visibility.Visible : Visibility.Collapsed;
        TraySpeedupHintTextBlock.Visibility = ViewModel.ShowTraySpeedupHint ? Visibility.Visible : Visibility.Collapsed;

        SetupValidationErrorText.Visibility = ViewModel.HasDraftError ? Visibility.Visible : Visibility.Collapsed;
        ApplyFrameValidationVisual(SetupInputFrame, ViewModel.HasDraftError);

        SyncSetupLanguageCombo();
        SyncSetupStructureModeCombo();

        if (Content is FrameworkElement rootElement
            && !string.Equals(rootElement.Language, ViewModel.Loc.ActiveLanguageCode, StringComparison.OrdinalIgnoreCase))
        {
            rootElement.Language = ViewModel.Loc.ActiveLanguageCode;
        }

        bool showMilestoneCard = ViewModel.HasActiveBestMilestone || ViewModel.IsLadderActiveForPattern;
        MilestoneCard.Visibility = showMilestoneCard ? Visibility.Visible : Visibility.Collapsed;
        MilestoneDetailsRow.Visibility = ViewModel.HasActiveBestMilestone ? Visibility.Visible : Visibility.Collapsed;
        MilestoneWaitingHintText.Visibility = showMilestoneCard && !ViewModel.HasActiveBestMilestone
            ? Visibility.Visible
            : Visibility.Collapsed;

        UpdateBanner.Visibility = ViewModel.IsUpdateBannerVisible ? Visibility.Visible : Visibility.Collapsed;
        ErrorBanner.Visibility = ViewModel.HasError ? Visibility.Visible : Visibility.Collapsed;
        NoMatchesEmptyPanel.Visibility = ViewModel.HasMatches ? Visibility.Collapsed : Visibility.Visible;
        MatchesContentGrid.Visibility = ViewModel.HasMatches ? Visibility.Visible : Visibility.Collapsed;

        UpdateTierButtonStyles();
        AdjustWindowHeightForMatchesAndMode();
    }

    private void UpdateTierButtonStyles()
    {
        Style accent = (Style)Application.Current.Resources["AccentButtonStyle"];
        Style ghost = (Style)Application.Current.Resources["TierGhostButtonStyle"];
        PowerTier active = ViewModel.DisplayTier;

        ApplyTierButtonStyle(TierEcoButton, active == PowerTier.Eco, accent, ghost);
        ApplyTierButtonStyle(TierBalancedButton, active == PowerTier.Balanced, accent, ghost);
        ApplyTierButtonStyle(TierEfficiencyButton, active == PowerTier.Efficiency, accent, ghost);
        ApplyTierButtonStyle(TierMaxButton, active == PowerTier.Max, accent, ghost);
    }

    private static void ApplyTierButtonStyle(Button button, bool isActive, Style accent, Style ghost)
    {
        button.Style = isActive ? accent : ghost;
        button.Padding = new Thickness(4, 0, 4, 0);
        button.CornerRadius = new CornerRadius(4);
        button.FontSize = 13;
        button.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
    }

    private void OnSetupContentSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!ViewModel.IsInitialized || !ViewModel.ShowSetupWizard || e.NewSize.Height <= 0)
        {
            return;
        }

        ResizeSetupWindowToContent(e.NewSize.Height);
    }

    private void OnErrorBannerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ViewModel.IsInitialized && ViewModel.ShowSetupWizard && SetupContentPanel.ActualHeight > 0)
        {
            ResizeSetupWindowToContent(SetupContentPanel.ActualHeight);
        }
    }

    private void ResizeSetupWindowToContent(double setupContentHeight)
    {
        double updateExtra = UpdateBanner.Visibility == Visibility.Visible && UpdateBanner.ActualHeight > 0
            ? UpdateBanner.ActualHeight + 10.0
            : 0.0;
        double errorExtra = ErrorBanner.Visibility == Visibility.Visible && ErrorBanner.ActualHeight > 0
            ? ErrorBanner.ActualHeight + 12.0
            : 0.0;

        // Title bar (38) + Main Viewport top padding (6) + Setup card height + bottom padding (16)
        // keeps left, right, and bottom outer margins equal (16 DIP) matching the card's internal padding.
        double desiredClientHeight = 38.0 + 6.0 + 16.0 + updateExtra + errorExtra + setupContentHeight;
        if (_lastSizedSetupMode == true && Math.Abs(desiredClientHeight - _lastSetupDesiredClientHeight) <= 1.0)
        {
            return;
        }

        bool initialCenter = _lastSizedSetupMode is null;
        _lastSizedSetupMode = true;
        _lastSizedVisibleMatchRows = 0;
        _lastSetupDesiredClientHeight = desiredClientHeight;

        WindowMinSizeHelper.ResizeClientHeightClampedToWorkArea(
            AppWindow,
            _hwnd,
            desiredClientHeight,
            LogicalMinHeight,
            centerOnMonitor: initialCenter);
    }

    private void AdjustWindowHeightForMatchesAndMode()
    {
        if (!ViewModel.IsInitialized)
        {
            return;
        }

        bool isSetup = ViewModel.ShowSetupWizard;
        if (isSetup)
        {
            if (SetupContentPanel.ActualHeight > 0)
            {
                ResizeSetupWindowToContent(SetupContentPanel.ActualHeight);
            }
            return;
        }

        int visibleRows = Math.Clamp(ViewModel.MatchesCount, 0, MaxAutoStretchMatches);
        bool milestoneVisible = MilestoneCard.Visibility == Visibility.Visible;
        bool updateBannerVisible = UpdateBanner.Visibility == Visibility.Visible;
        if (_lastSizedSetupMode == false
            && _lastSizedVisibleMatchRows == visibleRows
            && _lastSizedMilestoneVisible == milestoneVisible
            && _lastSizedUpdateBannerVisible == updateBannerVisible)
        {
            return;
        }

        bool initialCenter = _lastSizedSetupMode is null;
        _lastSizedSetupMode = false;
        _lastSizedVisibleMatchRows = visibleRows;
        _lastSizedMilestoneVisible = milestoneVisible;
        _lastSizedUpdateBannerVisible = updateBannerVisible;

        int baseHeight = LogicalBaseDashboardHeight
            + (milestoneVisible ? MilestoneCardExtraHeight : 0)
            + (updateBannerVisible ? UpdateBannerExtraHeight : 0);
        int targetLogicalHeight = visibleRows == 0
            ? baseHeight
            : baseHeight + 24 + (visibleRows * 38);

        WindowMinSizeHelper.ResizeHeightClampedToWorkArea(
            AppWindow,
            _hwnd,
            targetLogicalHeight,
            LogicalMinHeight,
            centerOnMonitor: initialCenter);
    }

    private void SyncSetupLanguageCombo()
    {
        _syncingLangCombo = true;
        try
        {
            SetupLanguageComboBox.SelectedValue = ViewModel.SelectedLanguageCode;
        }
        finally
        {
            _syncingLangCombo = false;
        }
    }

    private void OnSetupLanguageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingLangCombo)
        {
            return;
        }

        if (SetupLanguageComboBox.SelectedValue is string code && !string.IsNullOrWhiteSpace(code))
        {
            ViewModel.SetLanguage(code);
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

    private bool _syncingSetupStructureCombo;

    private void SyncSetupStructureModeCombo()
    {
        _syncingSetupStructureCombo = true;
        try
        {
            SetupStructureModeComboBox.SelectedValue = ViewModel.DraftStructureMode.ToString();
            if (SetupStructureModeComboBox.SelectedIndex < 0 && ViewModel.StructureModeOptions.Count > 0)
            {
                int idx = Math.Clamp((int)ViewModel.DraftStructureMode, 0, ViewModel.StructureModeOptions.Count - 1);
                SetupStructureModeComboBox.SelectedIndex = idx;
            }
        }
        finally
        {
            _syncingSetupStructureCombo = false;
        }
    }

    private void OnSetupStructureModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSetupStructureCombo)
        {
            return;
        }

        if (SetupStructureModeComboBox.SelectedItem is StructureModeOption opt)
        {
            ViewModel.SetDraftStructureMode(opt.Mode);
        }
    }

    private void OnInsertTokenClick(object sender, RoutedEventArgs e)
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

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        _openSettingsCallback();
    }

    private async void OnSetupFinishClick(object sender, RoutedEventArgs e)
    {
        if (_isStartingSetup)
        {
            return;
        }

        _isStartingSetup = true;
        try
        {
            await ViewModel.CompleteSetupAndStartAsync();
            UpdateVisualStates();
        }
        catch (Exception ex)
        {
            ViewModel.ReportError(ex.Message);
        }
        finally
        {
            _isStartingSetup = false;
        }
    }

    private void OnTierButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag)
        {
            return;
        }

        if (Enum.TryParse<PowerTier>(tag, ignoreCase: false, out PowerTier tier))
        {
            ViewModel.SelectPowerTier(tier);
            UpdateTierButtonStyles();
        }
    }

    private async void OnPrimaryActionClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await ViewModel.PrimaryActionAsync();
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
            cb.IsChecked = actualState;
        }
        catch (Exception ex)
        {
            ViewModel.ReportError(ex.Message);
        }
    }

    private void OnCopyFingerprintClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button btn && btn.Tag is string fingerprint)
            {
                var pkg = new DataPackage();
                pkg.SetText(fingerprint);
                Clipboard.SetContent(pkg);
                ViewModel.FlashNotice(ViewModel.Loc.Copied);
            }
        }
        catch (Exception ex)
        {
            ViewModel.ReportError(ex.Message);
        }
    }

    private async void OnClearAllMatchesClick(object sender, RoutedEventArgs e)
    {
        if (_isDialogOpen || ViewModel.MatchesCount == 0)
        {
            return;
        }

        _isDialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = ViewModel.Loc.ClearAllConfirmTitle,
                Content = new TextBlock
                {
                    Text = ViewModel.Loc.FormatClearAllConfirm(ViewModel.MatchesCount),
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = ViewModel.Loc.ClearAll,
                CloseButtonText = ViewModel.Loc.Cancel,
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Content.XamlRoot
            };

            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                ViewModel.ClearAllMatches();
            }
        }
        catch (Exception ex)
        {
            ViewModel.ReportError(ex.Message);
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private async void OnDeleteMatchClick(object sender, RoutedEventArgs e)
    {
        if (_isDialogOpen || sender is not Button btn || btn.Tag is not MatchedKeyRecord record)
        {
            return;
        }

        _isDialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = ViewModel.Loc.DeleteConfirmTitle,
                Content = new TextBlock
                {
                    Text = FormattingHelpers.FormatKeyIdSpaced(record.KeyId),
                    FontFamily = (FontFamily)Application.Current.Resources["MonoFont"],
                    FontSize = 15,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                },
                PrimaryButtonText = ViewModel.Loc.Delete,
                CloseButtonText = ViewModel.Loc.Cancel,
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Content.XamlRoot
            };

            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                ViewModel.DeleteMatch(record.Id);
            }
        }
        catch (Exception ex)
        {
            ViewModel.ReportError(ex.Message);
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private async void OnExportMatchClick(object sender, RoutedEventArgs e)
    {
        if (_isDialogOpen || sender is not Button btn || btn.Tag is not MatchedKeyRecord record)
        {
            return;
        }

        await ExportKeyWithDialogAsync(
            record.KeyId,
            (userName, userEmail, passphrase, includeEncryptSubkey, expiresAtUtc) =>
                ViewModel.ExportMatchKey(record, userName, userEmail, passphrase, includeEncryptSubkey, expiresAtUtc));
    }

    private async void OnExportMilestoneClick(object sender, RoutedEventArgs e)
    {
        if (_isDialogOpen || ViewModel.ActiveBestMilestone is not { Record: { } record })
        {
            return;
        }

        await ExportKeyWithDialogAsync(
            record.KeyId,
            (userName, userEmail, passphrase, includeEncryptSubkey, expiresAtUtc) =>
                ViewModel.ExportMilestoneKey(record, userName, userEmail, passphrase, includeEncryptSubkey, expiresAtUtc));
    }

    private void OnDeleteMilestoneClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ActiveBestMilestone is { Record: { } record })
        {
            ViewModel.DeleteMilestone(record.Id);
        }
    }

    private async Task ExportKeyWithDialogAsync(
        string keyId,
        Func<string, string?, string?, bool, DateTimeOffset?, OpenPgpExportResult> exportAction)
    {
        _isDialogOpen = true;
        try
        {
            var nameBox = new TextBox { PlaceholderText = ViewModel.Loc.NamePlaceholder };
            var emailBox = new TextBox { PlaceholderText = ViewModel.Loc.EmailPlaceholder };
            var passBox = new PasswordBox { PlaceholderText = ViewModel.Loc.PassphrasePlaceholder };
            var encryptSubkeyCheck = new CheckBox
            {
                Content = ViewModel.Loc.ExportIncludeEncryptSubkey,
                IsChecked = true
            };
            var expirationCombo = new ComboBox
            {
                Header = ViewModel.Loc.ExportExpirationLabel,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            expirationCombo.Items.Add(new ComboBoxItem { Content = ViewModel.Loc.ExportExpirationNever, Tag = 0 });
            expirationCombo.Items.Add(new ComboBoxItem { Content = ViewModel.Loc.ExportExpiration1Year, Tag = 365 });
            expirationCombo.Items.Add(new ComboBoxItem { Content = ViewModel.Loc.ExportExpiration2Years, Tag = 730 });
            expirationCombo.Items.Add(new ComboBoxItem { Content = ViewModel.Loc.ExportExpiration5Years, Tag = 1825 });
            expirationCombo.SelectedIndex = 0;

            var keyIdLabel = new TextBlock
            {
                Text = FormattingHelpers.FormatKeyIdSpaced(keyId),
                FontFamily = (FontFamily)Application.Current.Resources["MonoFont"],
                FontSize = 15,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
            panel.Children.Add(keyIdLabel);
            panel.Children.Add(nameBox);
            panel.Children.Add(emailBox);
            panel.Children.Add(passBox);
            panel.Children.Add(encryptSubkeyCheck);
            panel.Children.Add(expirationCombo);

            var dialog = new ContentDialog
            {
                Title = ViewModel.Loc.ExportTitle,
                Content = panel,
                PrimaryButtonText = ViewModel.Loc.Save,
                CloseButtonText = ViewModel.Loc.Cancel,
                DefaultButton = ContentDialogButton.Primary,
                IsPrimaryButtonEnabled = false,
                XamlRoot = Content.XamlRoot
            };

            void ValidateInputs() =>
                dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(nameBox.Text) || !string.IsNullOrWhiteSpace(emailBox.Text);

            nameBox.TextChanged += (_, _) => ValidateInputs();
            emailBox.TextChanged += (_, _) => ValidateInputs();

            ContentDialogResult result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary)
            {
                return;
            }

            string userName = nameBox.Text;
            string userEmail = emailBox.Text;
            string? passphrase = string.IsNullOrEmpty(passBox.Password) ? null : passBox.Password;
            bool includeEncryptSubkey = encryptSubkeyCheck.IsChecked == true;
            int expirationDays = (expirationCombo.SelectedItem as ComboBoxItem)?.Tag is int d ? d : 0;
            DateTimeOffset? expiresAtUtc = expirationDays > 0 ? DateTimeOffset.UtcNow.AddDays(expirationDays) : null;

            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"{keyId}.secret"
            };
            picker.FileTypeChoices.Add("OpenPGP ASCII Armor", new List<string> { ".asc" });
            InitializeWithWindow.Initialize(picker, _hwnd);

            StorageFile? secretFile = await picker.PickSaveFileAsync();
            if (secretFile is null)
            {
                return;
            }

            OpenPgpExportResult exported = await Task.Run(() =>
                exportAction(userName, userEmail, passphrase, includeEncryptSubkey, expiresAtUtc));

            await FileIO.WriteTextAsync(secretFile, exported.PrivateKeyArmor);

            string pubPath = DerivePublicKeyPath(secretFile.Path);
            await File.WriteAllTextAsync(pubPath, exported.PublicKeyArmor);

            ViewModel.FlashNotice(ViewModel.Loc.ExportSuccess);
        }
        catch (Exception ex)
        {
            ViewModel.ReportError(ex.Message);
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private static string DerivePublicKeyPath(string secretPath)
    {
        if (secretPath.EndsWith(".secret.asc", StringComparison.OrdinalIgnoreCase))
        {
            return secretPath[..^".secret.asc".Length] + ".public.asc";
        }

        if (secretPath.EndsWith(".public.asc", StringComparison.OrdinalIgnoreCase))
        {
            return secretPath[..^".public.asc".Length] + ".pub.asc";
        }

        string dir = Path.GetDirectoryName(secretPath) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(secretPath);
        return Path.Combine(dir, $"{stem}.public.asc");
    }

    private void OnOpenUpdateReleaseClick(object sender, RoutedEventArgs e)
    {
        ViewModel.OpenUpdateReleasePage();
    }

    private void OnDismissUpdateBannerClick(object sender, RoutedEventArgs e)
    {
        ViewModel.DismissUpdateBanner();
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
