using PGPMint.App.Services;
using PGPMint.Core.Search;

namespace PGPMint.App.ViewModels;

public sealed partial class MainViewModel
{
    private bool _suppressDraftRowEvents;

    public void SyncDraftFromActive()
    {
        LoadDraftRowsFromSerialized(ActiveTargetSuffix);
    }

    public void AddDraftTargetRow()
    {
        if (!CanEditTarget || DraftTargetRows.Count >= KeyIdPattern.MaxInputEntries)
        {
            return;
        }

        DraftTargetRows.Add(new DraftTargetRowViewModel(string.Empty, true, CanEditTarget, Loc, OnDraftRowTextChanged));
        SyncDraftRowStates();
        ValidateDraftTarget();
    }

    public void RemoveDraftTargetRow(DraftTargetRowViewModel row)
    {
        if (!CanEditTarget || DraftTargetRows.Count <= 1)
        {
            return;
        }

        if (DraftTargetRows.Remove(row))
        {
            SyncDraftRowStates();
            ValidateDraftTarget();
        }
    }

    public async Task<bool> ApplyDraftTargetFromSettingsAsync()
    {
        if (!TryParseDraft(out KeyIdPattern? parsed, out _) || parsed is null)
        {
            ValidateDraftTarget();
            return false;
        }

        if (!await _settingsOpGate.WaitAsync(0))
        {
            return false;
        }

        IsApplyingSettings = true;
        UpdateActionPermissions(_coordinator.LatestTelemetry);
        ValidateDraftTarget();
        try
        {
            await _coordinator.UpdateTargetPatternAsync(parsed);

            _activePatternObj = parsed;
            ActiveTargetSuffix = parsed.Suffix;
            ActiveFormattedPreview = parsed.FormattedDisplay;
            ActiveTargetTooltip = parsed.FullSummaryDisplay;
            LoadDraftRowsFromSerialized(parsed.Suffix);

            _stateStore.Update(s => s.TargetInput = parsed.Suffix);
            FlashNotice(Loc.Applied);
            return true;
        }
        catch (Exception ex)
        {
            ReportError(ex.Message);
            return false;
        }
        finally
        {
            IsApplyingSettings = false;
            ApplyTelemetry(_coordinator.LatestTelemetry);
            _settingsOpGate.Release();
        }
    }

    partial void OnDraftTargetInputChanged(string value)
    {
        if (!_suppressDraftRowEvents)
        {
            LoadDraftRowsFromSerialized(value);
        }
    }

    public void InsertDraftTargetToken(string token)
    {
        if (!CanEditTarget || string.IsNullOrEmpty(token))
        {
            return;
        }

        if (DraftTargetRows.Count == 0)
        {
            DraftTargetRows.Add(new DraftTargetRowViewModel(token, false, CanEditTarget, Loc, OnDraftRowTextChanged));
            SyncDraftRowStates();
            ValidateDraftTarget();
            return;
        }

        DraftTargetRowViewModel row = DraftTargetRows[^1];
        row.InsertCharClassToken(token);
    }

    public void RemoveDraftTargetToken(TargetTokenViewModel token)
    {
        if (!CanEditTarget)
        {
            return;
        }

        foreach (DraftTargetRowViewModel row in DraftTargetRows)
        {
            if (row.Tokens.Contains(token))
            {
                row.RemoveToken(token);
                return;
            }
        }
    }

    public void SetDraftStructureMode(KeyIdStructureMode mode)
    {
        if (!CanEditTarget)
        {
            return;
        }

        DraftStructureMode = mode;
    }

    partial void OnDraftStructureModeChanged(KeyIdStructureMode value)
    {
        if (!_suppressDraftRowEvents)
        {
            ValidateDraftTarget();
        }
    }

    partial void OnEnableProgressiveLadderChanged(bool value)
    {
        if (_suppressLadderCallback || !IsInitialized)
        {
            return;
        }

        _ = ApplyEnableProgressiveLadderAsync(value);
    }

    private async Task ApplyEnableProgressiveLadderAsync(bool enabled)
    {
        try
        {
            await _coordinator.UpdateEnableProgressiveLadderAsync(enabled);
            ApplyTelemetry(_coordinator.LatestTelemetry);
        }
        catch (Exception ex)
        {
            ReportError(ex.Message);
        }
    }

    partial void OnDraftMatchAnywhereInKeyIdChanged(bool value)
    {
        if (!_suppressDraftRowEvents)
        {
            ValidateDraftTarget();
        }
    }

    partial void OnCanEditTargetChanged(bool value)
    {
        SyncDraftRowStates();
        ValidateDraftTarget();
    }

    private void OnDraftRowTextChanged()
    {
        if (!_suppressDraftRowEvents)
        {
            ValidateDraftTarget();
        }
    }

    private void LoadDraftRowsFromSerialized(string? raw)
    {
        _suppressDraftRowEvents = true;
        try
        {
            var (entries, matchAnywhere, structureMode) = KeyIdPattern.SplitSerializedInputWithStructure(raw);
            DraftMatchAnywhereInKeyId = matchAnywhere;
            DraftStructureMode = structureMode;

            DraftTargetRows.Clear();
            bool canRemove = entries.Length > 1;
            foreach (string entry in entries)
            {
                DraftTargetRows.Add(new DraftTargetRowViewModel(entry, canRemove, CanEditTarget, Loc, OnDraftRowTextChanged));
            }

            if (DraftTargetRows.Count == 0)
            {
                DraftTargetRows.Add(new DraftTargetRowViewModel(string.Empty, false, CanEditTarget, Loc, OnDraftRowTextChanged));
            }

            DraftTargetInput = KeyIdPattern.SerializeInputs(entries, matchAnywhere, structureMode);
            SyncDraftRowStates();
        }
        finally
        {
            _suppressDraftRowEvents = false;
        }

        ValidateDraftTarget();
    }

    private void SyncDraftRowStates()
    {
        bool canRemove = DraftTargetRows.Count > 1;
        foreach (DraftTargetRowViewModel row in DraftTargetRows)
        {
            row.CanRemove = canRemove;
            row.IsEditable = CanEditTarget;
        }

        CanAddDraftTargetRow = CanEditTarget && DraftTargetRows.Count < KeyIdPattern.MaxInputEntries;
    }

    private bool TryParseDraft(out KeyIdPattern? parsed, out KeyIdValidationError error)
    {
        string[] entries = new string[DraftTargetRows.Count];
        for (int i = 0; i < DraftTargetRows.Count; i++)
        {
            entries[i] = DraftTargetRows[i].Text;
        }

        return KeyIdPattern.TryParse(entries, DraftMatchAnywhereInKeyId, DraftStructureMode, out parsed, out error);
    }

    private void ValidateDraftTarget()
    {
        string[] entries = new string[DraftTargetRows.Count];
        for (int i = 0; i < DraftTargetRows.Count; i++)
        {
            entries[i] = DraftTargetRows[i].Text;
        }

        _suppressDraftRowEvents = true;
        DraftTargetInput = KeyIdPattern.SerializeInputs(entries, DraftMatchAnywhereInKeyId, DraftStructureMode);
        _suppressDraftRowEvents = false;

        bool ok = KeyIdPattern.TryParse(entries, DraftMatchAnywhereInKeyId, DraftStructureMode, out KeyIdPattern? parsed, out KeyIdValidationError error);
        if (ok && parsed is not null)
        {
            IsDraftValid = true;
            HasDraftError = false;
            DraftErrorText = string.Empty;
            DraftFormattedPreview = parsed.FormattedDisplay;
        }
        else
        {
            IsDraftValid = false;
            HasDraftError = error is KeyIdValidationError.InvalidCharacters
                or KeyIdValidationError.TooLong
                or KeyIdValidationError.TooManyRules;
            DraftErrorText = HasDraftError ? Loc.GetKeyIdValidationMessage(error) : string.Empty;
            DraftFormattedPreview = "**** **** **** ****";
        }

        CanAddDraftTargetRow = CanEditTarget && DraftTargetRows.Count < KeyIdPattern.MaxInputEntries;
        CanApplyDraftTarget = CanEditTarget && IsDraftValid &&
            !string.Equals(parsed?.Suffix, ActiveTargetSuffix, StringComparison.OrdinalIgnoreCase);
    }

    public void SelectPowerTier(PowerTier tier)
    {
        if (_coordinator.CurrentState is CoordinatorState.Calibrating or CoordinatorState.Stopping ||
            !_coordinator.LatestTelemetry.AllEnabledFullyCalibrated)
        {
            return;
        }

        _coordinator.SetPowerTier(tier);
        SelectedTier = _coordinator.SelectedTier;
        DisplayTier = SelectedTier;
    }

    public async Task RecalibrateAsync()
    {
        if (!CanRecalibrate || !KeyIdPattern.TryParse(ActiveTargetSuffix, out KeyIdPattern? pattern, out _) || pattern is null)
        {
            return;
        }

        if (!await _settingsOpGate.WaitAsync(0))
        {
            return;
        }

        IsApplyingSettings = true;
        UpdateActionPermissions(_coordinator.LatestTelemetry);
        try
        {
            _fgFullSpeedEmaHps = 0.0;
            _trayFullSpeedEmaHps = 0.0;
            _persistedTrayFullSpeedHps = 0.0;

            FlashNotice(Loc.Recalibrating);
            await _coordinator.HotRecalibrateAsync(pattern);
        }
        catch (Exception ex)
        {
            ReportError(ex.Message);
        }
        finally
        {
            IsApplyingSettings = false;
            ApplyTelemetry(_coordinator.LatestTelemetry);
            _settingsOpGate.Release();
        }
    }

    public async Task PrimaryActionAsync()
    {
        if (!HasHardwareGpu || ShowSetupWizard || IsApplyingSettings)
        {
            return;
        }

        if (!await _settingsOpGate.WaitAsync(0))
        {
            return;
        }

        try
        {
            switch (_coordinator.CurrentState)
            {
                case CoordinatorState.Idle:
                case CoordinatorState.Faulted:
                    if (!KeyIdPattern.TryParse(ActiveTargetSuffix, out KeyIdPattern? pattern, out _))
                    {
                        return;
                    }

                    _activePatternObj = pattern;
                    HasError = false;
                    ErrorText = string.Empty;
                    await _coordinator.StartSearchAsync(pattern!);
                    break;

                case CoordinatorState.Calibrating:
                case CoordinatorState.Running:
                case CoordinatorState.Paused:
                    await _coordinator.StopAsync();
                    break;
            }
        }
        finally
        {
            _settingsOpGate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _coordinator.StopAsync();
    }

    public async Task<bool> ToggleGpuAsync(string deviceKey, bool isEnabled)
    {
        if (_suppressGpuToggleCallback)
        {
            return _coordinator.IsDeviceEnabled(deviceKey);
        }

        if (!await _settingsOpGate.WaitAsync(0))
        {
            return _coordinator.IsDeviceEnabled(deviceKey);
        }

        IsApplyingSettings = true;
        UpdateActionPermissions(_coordinator.LatestTelemetry);
        try
        {
            _fgFullSpeedEmaHps = 0.0;
            _trayFullSpeedEmaHps = 0.0;
            _persistedTrayFullSpeedHps = 0.0;

            await _coordinator.SetDeviceEnabledAsync(deviceKey, isEnabled);
            SyncGpuToggleStates();
            return _coordinator.IsDeviceEnabled(deviceKey);
        }
        finally
        {
            IsApplyingSettings = false;
            ApplyTelemetry(_coordinator.LatestTelemetry);
            _settingsOpGate.Release();
        }
    }

    partial void OnAutoPauseOnHitChanged(bool value)
    {
        if (IsInitialized)
        {
            _coordinator.SetAutoPauseOnHit(value);
        }
    }

    partial void OnMinimizeToTrayOnCloseChanged(bool value)
    {
        if (IsInitialized)
        {
            _stateStore.Update(s => s.MinimizeToTrayOnClose = value);
            UpdateShowTraySpeedupHint(_coordinator.LatestTelemetry);
        }
    }

    partial void OnShowMiniHudInTrayChanged(bool value)
    {
        if (IsInitialized)
        {
            _miniHud.SetEnabledByUser(value);
            _stateStore.Update(s => s.ShowMiniHudInTray = value);
            CoordinatorTelemetry latest = _coordinator.LatestTelemetry;
            UpdateTrayState(
                latest,
                ProgressPercent,
                latest.State != CoordinatorState.Calibrating && HasMatchForActivePattern());
        }
    }

    public void ToggleMiniHudInTray()
    {
        ShowMiniHudInTray = !ShowMiniHudInTray;
    }

    public void SetMainWindowInTray(bool inTray)
    {
        _mainWindowInTray = inTray;
        _miniHud.SetMainWindowInTray(inTray);
        if (!inTray && IsInitialized)
        {
            ApplyTelemetry(_coordinator.LatestTelemetry, forceTrayHintTextUpdate: true);
        }
        else
        {
            SyncSmoothProgressTimer();
        }
    }

    public void SaveMiniHudPosition(int x, int y)
    {
        _stateStore.Update(s =>
        {
            s.MiniHudX = x;
            s.MiniHudY = y;
        });
    }

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (IsInitialized)
        {
            StartupRegistryService.SetEnabled(value);
            _stateStore.Update(s => s.StartWithWindows = value);
        }
    }

    public void SetMaxGpuTempLimit(int limitValue)
    {
        int? normalized = ThermalGuardController.NormalizeLimit(limitValue);
        int targetValue = normalized ?? 0;
        if (SelectedMaxGpuTempLimitValue == targetValue && _coordinator.MaxGpuTemperatureCelsius == normalized)
        {
            return;
        }

        SelectedMaxGpuTempLimitValue = targetValue;
        _coordinator.SetMaxGpuTemperatureCelsius(normalized);
    }

    public async Task<bool> ApplyCreationTimestampRangeAsync()
    {
        if (!CreationTimestampRange.TryParseInput(DraftMinCreationDate, out uint? minTs) ||
            !CreationTimestampRange.TryParseInput(DraftMaxCreationDate, out uint? maxTs) ||
            !CreationTimestampRange.TryValidate(minTs, maxTs, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), out _))
        {
            HasTimestampRangeError = true;
            TimestampRangeErrorText = Loc.SettingTimestampRangeError;
            return false;
        }

        if (!await _settingsOpGate.WaitAsync(0))
        {
            return false;
        }

        IsApplyingSettings = true;
        UpdateActionPermissions(_coordinator.LatestTelemetry);
        try
        {
            await _coordinator.UpdateCreationTimestampRangeAsync(minTs, maxTs);
            DraftMinCreationDate = CreationTimestampRange.FormatUtcDate(minTs);
            DraftMaxCreationDate = CreationTimestampRange.FormatUtcDate(maxTs);
            HasTimestampRangeError = false;
            TimestampRangeErrorText = string.Empty;
            FlashNotice(Loc.Applied);
            return true;
        }
        catch (Exception ex)
        {
            ReportError(ex.Message);
            return false;
        }
        finally
        {
            IsApplyingSettings = false;
            ApplyTelemetry(_coordinator.LatestTelemetry);
            _settingsOpGate.Release();
        }
    }
}
