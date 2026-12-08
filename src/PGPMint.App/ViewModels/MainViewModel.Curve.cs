using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using PGPMint.Core.Search;
using PGPMint.Core.Submission;

namespace PGPMint.App.ViewModels;

public sealed partial class MainViewModel
{
    private CancellationTokenSource? _curveCts;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMeasureCurve))]
    private bool _isMeasuringCurve;

    public bool CanMeasureCurve => CanRecalibrate && !IsMeasuringCurve && _coordinator.Devices.Count > 0;

    public IReadOnlyList<GpuDeviceInfo> AvailableGpuDevices => _coordinator.Devices;

    public async Task<GpuContentionReport> CheckCurveContentionAsync(
        IReadOnlyList<GpuDeviceInfo> devices,
        CancellationToken cancellationToken = default)
    {
        using var detector = new GpuContentionDetector();
        return await detector.InspectBeforeRunAsync(devices, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public void CancelCurveMeasurement()
    {
        try { _curveCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public async Task<CurveBenchmarkRunResult> RunCurveMeasurementAsync(
        IReadOnlyList<GpuDeviceInfo> selectedDevices,
        Action<CurveBenchmarkProgress> onProgress)
    {
        if (IsMeasuringCurve)
        {
            throw new InvalidOperationException("Efficiency curve measurement is already running.");
        }

        if (_coordinator.CurrentState is CoordinatorState.Running or CoordinatorState.Calibrating or CoordinatorState.Paused)
        {
            await _coordinator.StopAsync();
        }

        IsMeasuringCurve = true;
        _powerKeepAlive.SetActive(true);
        _miniHud.SetSetupActive(true);
        using var cts = new CancellationTokenSource();
        _curveCts = cts;

        try
        {
            string outDir = ResolveDefaultCurveOutputDirectory();
            Directory.CreateDirectory(outDir);

            using var runner = new EfficiencyCurveRunner(_coordinator.Backend);
            var progress = new Progress<CurveBenchmarkProgress>(p =>
            {
                int pct = (int)Math.Round(p.OverallFraction * 100.0);
                _trayIcon.SetCurveMeasurementOverlay(
                    active: true,
                    statusLine: Loc.FormatMeasureCurveRunningTray(pct),
                    cancelLabel: Loc.MeasureCurveCancelButton);
                onProgress(p);
            });

            _trayIcon.SetCurveMeasurementOverlay(
                active: true,
                statusLine: Loc.FormatMeasureCurveRunningTray(0),
                cancelLabel: Loc.MeasureCurveCancelButton);

            CurveBenchmarkRunResult runResult = await runner.RunAsync(
                selectedDevices,
                new CurveBenchmarkOptions { UiIsolated = true },
                outputJsonPath: null,
                progress: progress,
                cancellationToken: cts.Token);

            string savedPath = Path.Combine(outDir, runResult.Document.BuildDefaultFileName());
            string tmpPath = savedPath + ".tmp";
            await File.WriteAllTextAsync(tmpPath, runResult.Document.ToJson(), CancellationToken.None);
            File.Move(tmpPath, savedPath, overwrite: true);

            return runResult with { SavedJsonPath = savedPath };
        }
        finally
        {
            _curveCts = null;
            IsMeasuringCurve = false;
            _trayIcon.SetCurveMeasurementOverlay(active: false, statusLine: null);
            _miniHud.SetSetupActive(ShowSetupWizard);
            _powerKeepAlive.SetActive(false);
            ApplyTelemetry(_coordinator.LatestTelemetry);
        }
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
