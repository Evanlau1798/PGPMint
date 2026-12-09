using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using PGPMint.App.Services;
using PGPMint.Core.Search;
using PGPMint.Core.Submission;

namespace PGPMint.App.ViewModels;

public sealed partial class MainViewModel
{
    private CancellationTokenSource? _curveCts;
    private int _curveRunId;
    private string _curveGpuLabel = string.Empty;
    private double _lastCurveFraction;
    private double? _lastCurveGhps;
    private double? _lastCurvePowerW;
    private double? _lastCurveTempC;
    private bool _curveCancelling;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMeasureCurve))]
    private bool _isMeasuringCurve;

    public bool CanMeasureCurve => CanRecalibrate && !IsMeasuringCurve && _coordinator.Devices.Count > 0;

    public IReadOnlyList<GpuDeviceInfo> AvailableGpuDevices => _coordinator.Devices;

    public async Task StopSearchIfActiveForCurveAsync()
    {
        if (_coordinator.CurrentState is CoordinatorState.Running or CoordinatorState.Calibrating or CoordinatorState.Paused)
        {
            await _coordinator.StopAsync();
        }
    }

    public CancellationToken BeginCurvePreFlightOverlay(
        IReadOnlyList<GpuDeviceInfo> selectedDevices,
        IntPtr anchorWindowHwnd)
    {
        _curveRunId++;
        _curveCts?.Dispose();
        _curveCts = new CancellationTokenSource();
        _curveCancelling = false;
        _lastCurveFraction = 0.0;
        _lastCurveGhps = null;
        _lastCurvePowerW = null;
        _lastCurveTempC = null;
        _curveGpuLabel = BuildCurveGpuLabel(selectedDevices);

        IsMeasuringCurve = true;
        _powerKeepAlive.SetActive(true);
        _miniHud.SetSetupActive(true);

        _trayIcon.SetCurveMeasurementOverlay(
            active: true,
            statusLine: Loc.FormatMeasureCurveRunningTray(0),
            cancelLabel: Loc.MeasureCurveCancelButton);

        _curveOverlay.Show(
            BuildCurveOverlayState(Loc.MeasureCurvePhasePreflight, 0.0, isWarningAccent: true),
            anchorWindowHwnd);

        return _curveCts.Token;
    }

    public void EndCurveOverlay()
    {
        if (!IsMeasuringCurve && _curveCts is null && !_curveCancelling)
        {
            return;
        }

        _curveRunId++;
        _curveOverlay.Hide();
        _trayIcon.SetCurveMeasurementOverlay(active: false, statusLine: null);

        CancellationTokenSource? cts = _curveCts;
        _curveCts = null;
        cts?.Dispose();

        _curveCancelling = false;
        IsMeasuringCurve = false;
        _miniHud.SetSetupActive(ShowSetupWizard);
        _powerKeepAlive.SetActive(false);
        ApplyTelemetry(_coordinator.LatestTelemetry);
    }

    public async Task<GpuContentionReport> CheckCurveContentionAsync(
        IReadOnlyList<GpuDeviceInfo> devices,
        CancellationToken cancellationToken = default)
    {
        using var detector = new GpuContentionDetector();
        return await detector.InspectBeforeRunAsync(devices, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public void CancelCurveMeasurement()
    {
        if (_curveCancelling)
        {
            return;
        }

        _curveCancelling = true;
        _dispatcher.TryEnqueue(() =>
        {
            _curveOverlay.Update(BuildCurveOverlayState(
                Loc.MeasureCurveCancelling,
                _lastCurveFraction,
                isWarningAccent: true));
        });

        try { _curveCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public async Task<CurveBenchmarkRunResult> RunCurveMeasurementAsync(
        IReadOnlyList<GpuDeviceInfo> selectedDevices,
        Action<CurveBenchmarkProgress> onProgress,
        IntPtr anchorWindowHwnd = default)
    {
        await StopSearchIfActiveForCurveAsync();

        if (_curveCts is null)
        {
            BeginCurvePreFlightOverlay(selectedDevices, anchorWindowHwnd);
        }

        CancellationToken token = _curveCts!.Token;
        int runId = _curveRunId;

        try
        {
            string outDir = ResolveDefaultCurveOutputDirectory();
            Directory.CreateDirectory(outDir);

            using var runner = new EfficiencyCurveRunner(_coordinator.Backend);
            var progress = new Progress<CurveBenchmarkProgress>(p =>
            {
                void ApplyProgress()
                {
                    if (runId != _curveRunId || !IsMeasuringCurve || _curveCancelling)
                    {
                        return;
                    }

                    _lastCurveFraction = Math.Clamp(p.OverallFraction, 0.0, 1.0);
                    int pct = (int)Math.Round(_lastCurveFraction * 100.0);

                    if (p.Phase is CurveBenchmarkPhase.Preflight or CurveBenchmarkPhase.Cooldown or CurveBenchmarkPhase.IdleBaseline || p.IsWarmup)
                    {
                        _lastCurveGhps = null;
                    }

                    if (p.LatestGhps.HasValue && p.LatestGhps.Value > 0.0)
                    {
                        _lastCurveGhps = p.LatestGhps;
                    }

                    if (p.LatestPowerW.HasValue && p.LatestPowerW.Value > 0.0)
                    {
                        _lastCurvePowerW = p.LatestPowerW;
                    }

                    if (p.LatestTempC.HasValue && p.LatestTempC.Value > 0.0)
                    {
                        _lastCurveTempC = p.LatestTempC;
                    }

                    string phaseText = FormatCurvePhaseText(p);
                    bool warningAccent = p.Phase is CurveBenchmarkPhase.Preflight or CurveBenchmarkPhase.Cooldown || p.IsWarmup;

                    _trayIcon.SetCurveMeasurementOverlay(
                        active: true,
                        statusLine: Loc.FormatMeasureCurveRunningTray(pct),
                        cancelLabel: Loc.MeasureCurveCancelButton);

                    _curveOverlay.Update(BuildCurveOverlayState(phaseText, _lastCurveFraction, warningAccent));
                    onProgress(p);
                }

                if (_dispatcher.HasThreadAccess)
                {
                    ApplyProgress();
                }
                else
                {
                    _dispatcher.TryEnqueue(ApplyProgress);
                }
            });

            CurveBenchmarkRunResult runResult = await runner.RunAsync(
                selectedDevices,
                new CurveBenchmarkOptions { UiIsolated = true },
                outputJsonPath: null,
                progress: progress,
                cancellationToken: token);

            string savedPath = Path.Combine(outDir, runResult.Document.BuildDefaultFileName());
            string tmpPath = savedPath + ".tmp";
            await File.WriteAllTextAsync(tmpPath, runResult.Document.ToJson(), CancellationToken.None);
            File.Move(tmpPath, savedPath, overwrite: true);

            return runResult with { SavedJsonPath = savedPath };
        }
        finally
        {
            EndCurveOverlay();
        }
    }

    private string BuildCurveGpuLabel(IReadOnlyList<GpuDeviceInfo> selectedDevices)
    {
        if (selectedDevices.Count == 0)
        {
            return string.Empty;
        }

        if (selectedDevices.Count == 1)
        {
            return selectedDevices[0].Name;
        }

        string firstName = selectedDevices[0].Name;
        bool allSameModel = selectedDevices.All(d => string.Equals(d.Name, firstName, StringComparison.OrdinalIgnoreCase));
        return allSameModel
            ? $"{firstName} x{selectedDevices.Count}"
            : Loc.FormatMeasureCurveAllGpus(selectedDevices.Count);
    }

    private string FormatCurvePhaseText(CurveBenchmarkProgress p) => p.Phase switch
    {
        CurveBenchmarkPhase.Preflight => Loc.MeasureCurvePhasePreflight,
        CurveBenchmarkPhase.Cooldown => Loc.FormatMeasureCurvePhaseCooldown(
            p.PhaseTotal ?? 55,
            p.PhaseCurrent ?? (int)Math.Round(p.LatestTempC ?? 60.0, MidpointRounding.AwayFromZero)),
        CurveBenchmarkPhase.IdleBaseline => Loc.MeasureCurvePhaseIdle,
        CurveBenchmarkPhase.Stability60s when p.IsWarmup => Loc.FormatMeasureCurvePhaseWarmup(
            p.PhaseCurrent ?? 0,
            p.PhaseTotal ?? 5),
        CurveBenchmarkPhase.Stability60s => Loc.FormatMeasureCurvePhaseStability(
            p.PhaseCurrent ?? 0,
            p.PhaseTotal ?? 60),
        CurveBenchmarkPhase.CurveSweep => Loc.FormatMeasureCurvePhaseSweep(
            p.TargetLoadPercent ?? 0,
            p.PhaseCurrent ?? 0,
            p.PhaseTotal ?? 19),
        CurveBenchmarkPhase.Completed => Loc.MeasureCurvePhaseSaving,
        _ => p.StatusMessage
    };

    private string BuildCurveTelemetryText()
    {
        var parts = new List<string>(3);
        if (_lastCurveGhps is { } ghps and > 0.0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{ghps:F2} GH/s"));
        }

        if (_lastCurvePowerW is { } watts and > 0.0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{watts:F1} W"));
        }

        if (_lastCurveTempC is { } temp and > 0.0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{temp:F0}\u00B0C"));
        }

        return string.Join(" \u00B7 ", parts);
    }

    private CurveProgressOverlayState BuildCurveOverlayState(string phaseText, double fraction, bool isWarningAccent)
    {
        int pct = (int)Math.Round(Math.Clamp(fraction, 0.0, 1.0) * 100.0);
        return new CurveProgressOverlayState(
            TitleText: Loc.MeasureCurveTitle,
            PercentText: $"{pct}%",
            PhaseText: phaseText,
            GpuText: _curveGpuLabel,
            TelemetryText: BuildCurveTelemetryText(),
            HintText: Loc.MeasureCurveOverlayHint,
            CancelText: Loc.Cancel,
            ProgressFraction: Math.Clamp(fraction, 0.0, 1.0),
            IsWarningAccent: isWarningAccent,
            IsCancelling: _curveCancelling);
    }

    public static string ResolveDefaultCurveOutputDirectory()
    {
        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrWhiteSpace(docs))
        {
            return Path.Combine(docs, "PGPMint", "Curves");
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PGPMint", "Curves");
    }

    public static void OpenExternalGitHubUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            uri.Scheme != Uri.UriSchemeHttps)
        {
            return;
        }

        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell errors
        }
    }
}
