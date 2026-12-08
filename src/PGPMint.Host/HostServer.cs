using System.Security.Cryptography;
using System.Text.Json;
using PGPMint.Core.Search;
using PGPMint.Core.Storage;

namespace PGPMint.Host;

public sealed class HostServer(HostSession session, TextReader input, TextWriter output)
{
    private readonly object _writeLock = new();
    private CancellationTokenSource? _shutdownCts;
    private bool _shutdownRequested;

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _shutdownCts = linkedCts;
        session.TelemetryEmitted += OnTelemetry;
        session.MatchFoundEmitted += OnMatchFound;
        session.MilestoneFoundEmitted += OnMilestoneFound;
        session.CurveProgressEmitted += OnCurveProgress;
        try
        {
            while (!cancellationToken.IsCancellationRequested && !_shutdownRequested)
            {
                string? line;
                try
                {
                    line = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (line is null)
                {
                    // Parent stdin closed (EOF): immediately stop search and release vault.
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                await HandleLineAsync(line, linkedCts.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            try { linkedCts.Cancel(); } catch { }
            _shutdownCts = null;
            session.TelemetryEmitted -= OnTelemetry;
            session.MatchFoundEmitted -= OnMatchFound;
            session.MilestoneFoundEmitted -= OnMilestoneFound;
            session.CurveProgressEmitted -= OnCurveProgress;
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task HandleLineAsync(string line, CancellationToken serverToken)
    {
        HostRequest? request;
        try
        {
            request = JsonSerializer.Deserialize(line, HostJsonContext.Default.HostRequest);
            if (request is null || string.IsNullOrWhiteSpace(request.Method))
            {
                WriteResponse(new HostResponse("response", request?.Id, false, ErrorCode: "invalid_request", Error: "Missing method name."));
                return;
            }
        }
        catch (JsonException ex)
        {
            WriteResponse(new HostResponse("response", null, false, ErrorCode: "invalid_request", Error: ex.Message));
            return;
        }

        // Dispatch long-running operations off the sequential stdin loop so cancellation or interactive RPC never stalls.
        if (string.Equals(request.Method, "checkForUpdates", StringComparison.Ordinal))
        {
            _ = HandleCheckForUpdatesAsync(request, serverToken);
            return;
        }

        if (string.Equals(request.Method, "startCurveBenchmark", StringComparison.Ordinal))
        {
            _ = HandleStartCurveBenchmarkAsync(request, serverToken);
            return;
        }

        if (string.Equals(request.Method, "submitCurveBenchmark", StringComparison.Ordinal))
        {
            _ = HandleSubmitCurveBenchmarkAsync(request, serverToken);
            return;
        }

        try
        {
            object? result = await DispatchAsync(request).ConfigureAwait(false);
            WriteResponse(new HostResponse("response", request.Id, true, Result: result));
        }
        catch (UnknownMethodException ex)
        {
            WriteResponse(new HostResponse("response", request.Id, false, ErrorCode: "unknown_method", Error: ex.Message));
        }
        catch (Exception ex)
        {
            string code = ClassifyError(ex, request.Method);
            WriteResponse(new HostResponse("response", request.Id, false, ErrorCode: code, Error: ex.Message));
        }
    }

    private async Task HandleCheckForUpdatesAsync(HostRequest request, CancellationToken serverToken)
    {
        try
        {
            CheckForUpdatesParams? p = request.Params.HasValue && request.Params.Value.ValueKind != JsonValueKind.Null
                ? DeserializeParams(request.Params, HostJsonContext.Default.CheckForUpdatesParams)
                : null;
            HostUpdateCheckDto result = await session.CheckForUpdatesAsync(p?.CurrentVersion, serverToken).ConfigureAwait(false);
            WriteResponse(new HostResponse("response", request.Id, true, Result: result));
        }
        catch (OperationCanceledException) when (serverToken.IsCancellationRequested)
        {
            // Host is shutting down; suppress response to avoid writing to closed stdout.
        }
        catch (Exception ex)
        {
            string code = ClassifyError(ex, request.Method);
            WriteResponse(new HostResponse("response", request.Id, false, ErrorCode: code, Error: ex.Message));
        }
    }

    private async Task<object?> DispatchAsync(HostRequest request)
    {
        switch (request.Method)
        {
            case "getStatus":
                return session.GetStatus();

            case "unlockAutomatic":
                return session.UnlockAutomatic();

            case "unlockPassword":
            {
                UnlockPasswordParams p = DeserializeParams(request.Params, HostJsonContext.Default.UnlockPasswordParams);
                char[] chars = (p.Password ?? string.Empty).ToCharArray();
                try { return session.UnlockPassword(chars); }
                finally { Array.Clear(chars); }
            }

            case "lock":
                return await session.LockAsync().ConfigureAwait(false);

            case "applySettings":
            {
                ApplySettingsParams p = DeserializeParams(request.Params, HostJsonContext.Default.ApplySettingsParams);
                return await session.ApplySettingsAsync(p).ConfigureAwait(false);
            }

            case "setPowerTier":
            {
                SetPowerTierParams p = DeserializeParams(request.Params, HostJsonContext.Default.SetPowerTierParams);
                if (!Enum.TryParse<PowerTier>(p.Tier, ignoreCase: true, out PowerTier tier) || !Enum.IsDefined(tier))
                    throw new ArgumentException("Invalid power tier.");
                return session.SetPowerTier(tier);
            }

            case "setDeviceEnabled":
            {
                SetDeviceEnabledParams p = DeserializeParams(request.Params, HostJsonContext.Default.SetDeviceEnabledParams);
                return await session.SetDeviceEnabledAsync(p.DeviceKey ?? string.Empty, p.Enabled).ConfigureAwait(false);
            }

            case "startSearch":
            {
                TargetParams? p = request.Params.HasValue
                    ? DeserializeParams(request.Params, HostJsonContext.Default.TargetParams)
                    : null;
                return await session.StartSearchAsync(p?.TargetInput, p?.MatchAnywhereInKeyId, p?.StructureMode).ConfigureAwait(false);
            }

            case "pause":
                return session.Pause();

            case "resume":
                return session.Resume();

            case "stop":
                return await session.StopAsync().ConfigureAwait(false);

            case "recalibrate":
            {
                TargetParams? p = request.Params.HasValue
                    ? DeserializeParams(request.Params, HostJsonContext.Default.TargetParams)
                    : null;
                return await session.RecalibrateAsync(p?.TargetInput, p?.MatchAnywhereInKeyId, p?.StructureMode).ConfigureAwait(false);
            }

            case "exportMatch":
            {
                ExportMatchParams p = DeserializeParams(request.Params, HostJsonContext.Default.ExportMatchParams);
                return session.ExportMatch(p);
            }

            case "deleteMatch":
            {
                RecordIdParams p = DeserializeParams(request.Params, HostJsonContext.Default.RecordIdParams);
                return session.DeleteMatch(p.RecordId ?? string.Empty);
            }

            case "clearMatches":
                return session.ClearMatches();

            case "deleteMilestone":
            {
                RecordIdParams p = DeserializeParams(request.Params, HostJsonContext.Default.RecordIdParams);
                return session.DeleteMilestone(p.RecordId ?? string.Empty);
            }

            case "clearMilestones":
                return session.ClearMilestones();

            case "inspectSyncBundle":
            {
                InspectSyncBundleParams p = DeserializeParams(request.Params, HostJsonContext.Default.InspectSyncBundleParams);
                return session.InspectSyncBundle(p.BundlePath ?? string.Empty);
            }

            case "exportSyncBundle":
            {
                ExportSyncBundleParams p = DeserializeParams(request.Params, HostJsonContext.Default.ExportSyncBundleParams);
                return session.ExportSyncBundle(p);
            }

            case "importSyncBundle":
            {
                ImportSyncBundleParams p = DeserializeParams(request.Params, HostJsonContext.Default.ImportSyncBundleParams);
                return session.ImportSyncBundle(p);
            }

            case "checkCurveContention":
            {
                CurveTargetParams? p = request.Params.HasValue && request.Params.Value.ValueKind != JsonValueKind.Null
                    ? DeserializeParams(request.Params, HostJsonContext.Default.CurveTargetParams)
                    : null;
                return await session.CheckCurveContentionAsync(p?.DeviceKeys).ConfigureAwait(false);
            }

            case "cancelCurveBenchmark":
                session.CancelCurveBenchmark();
                return session.GetStatus();

            case "startCurveGitHubAuth":
                return await session.StartCurveGitHubAuthAsync().ConfigureAwait(false);

            case "shutdown":
            {
                _shutdownRequested = true;
                try { _shutdownCts?.Cancel(); } catch { }
                await session.StopAsync().ConfigureAwait(false);
                return session.GetStatus();
            }

            default:
                throw new UnknownMethodException($"Unknown host method '{request.Method}'.");
        }
    }

    private static T DeserializeParams<T>(JsonElement? element, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        if (!element.HasValue || element.Value.ValueKind == JsonValueKind.Null)
            throw new ArgumentException("Missing request parameters.");
        return element.Value.Deserialize(typeInfo)
            ?? throw new ArgumentException("Invalid request parameters.");
    }

    private string ClassifyError(Exception ex, string method)
    {
        if (method == "unlockAutomatic" && session.Coordinator is null && session.SupportsAutomaticUnlock &&
            (AutomaticVault.IsAutomatic(session.DirectoryPath) || !File.Exists(Path.Combine(session.DirectoryPath, "vault.key.json"))))
        {
            return "system_vault_failed";
        }

        return ex switch
        {
            ArgumentException => "invalid_argument",
            CryptographicException => "invalid_password",
            DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException => "backend_error",
            InvalidDataException => "invalid_data",
            NotSupportedException => "not_supported",
            IOException => "io_error",
            InvalidOperationException => "invalid_state",
            _ => "internal_error"
        };
    }

    private void OnTelemetry(HostTelemetryDto telemetry) =>
        WriteEvent(new HostEvent("event", "telemetry", telemetry));

    private void OnMatchFound(HostMatchDto match) =>
        WriteEvent(new HostEvent("event", "matchFound", match));

    private void OnMilestoneFound(HostMilestoneDto milestone) =>
        WriteEvent(new HostEvent("event", "milestoneFound", milestone));

    private void OnCurveProgress(CurveProgressDto progress) =>
        WriteEvent(new HostEvent("event", "curveProgress", progress));

    private async Task HandleStartCurveBenchmarkAsync(HostRequest request, CancellationToken serverToken)
    {
        try
        {
            CurveTargetParams? p = request.Params.HasValue && request.Params.Value.ValueKind != JsonValueKind.Null
                ? DeserializeParams(request.Params, HostJsonContext.Default.CurveTargetParams)
                : null;
            CurveCompletedDto result = await session.RunCurveBenchmarkAsync(p?.DeviceKeys, p?.UiIsolated ?? true, serverToken).ConfigureAwait(false);
            WriteResponse(new HostResponse("response", request.Id, true, Result: result));
        }
        catch (OperationCanceledException) when (serverToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            string code = ClassifyError(ex, request.Method);
            WriteResponse(new HostResponse("response", request.Id, false, ErrorCode: code, Error: ex.Message));
        }
    }

    private async Task HandleSubmitCurveBenchmarkAsync(HostRequest request, CancellationToken serverToken)
    {
        try
        {
            SubmitCurveParams p = DeserializeParams(request.Params, HostJsonContext.Default.SubmitCurveParams);
            CurveSubmitResultDto result = await session.SubmitCurveBenchmarkAsync(p, serverToken).ConfigureAwait(false);
            WriteResponse(new HostResponse("response", request.Id, true, Result: result));
        }
        catch (OperationCanceledException) when (serverToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            string code = ClassifyError(ex, request.Method);
            WriteResponse(new HostResponse("response", request.Id, false, ErrorCode: code, Error: ex.Message));
        }
    }

    private void WriteResponse(HostResponse response)
    {
        try
        {
            string json = JsonSerializer.Serialize(response, HostJsonContext.Default.HostResponse);
            WriteLine(json);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Parent disconnected stdout during background response delivery.
        }
    }

    private void WriteEvent(HostEvent evt)
    {
        try
        {
            string json = JsonSerializer.Serialize(evt, HostJsonContext.Default.HostEvent);
            WriteLine(json);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Parent disconnected stdout before stdin EOF completed shutdown.
        }
    }

    private void WriteLine(string json)
    {
        lock (_writeLock)
        {
            output.WriteLine(json);
            output.Flush();
        }
    }

    private sealed class UnknownMethodException(string message) : Exception(message);
}
