using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using PGPMint.Core.Crypto;
using PGPMint.Core.Gpu;
using PGPMint.Core.Search;
using PGPMint.Core.Storage;
using PGPMint.Core.Submission;
using PGPMint.Core.Updates;

namespace PGPMint.Host;

public sealed class HostSession(
    IGpuBackend backend,
    string directory,
    IVaultSecretStore? automaticSecrets = null,
    CoordinatorOptions? coordinatorOptions = null,
    ReleaseUpdateChecker? updateChecker = null) : IAsyncDisposable
{
    private static readonly TimeSpan TelemetryThrottle = TimeSpan.FromMilliseconds(250);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AppStateStore _stateStore = new(directory);
    private VaultSession? _lease;
    private PasswordSeedProtector? _protector;
    private VaultStore? _vault;
    private MultiGpuCoordinator? _coordinator;
    private string _vaultMode = "none";
    private long _lastTelemetryEmitTick;
    private CoordinatorState _lastTelemetryState = CoordinatorState.Idle;
    private CancellationTokenSource? _curveCts;
    private bool _disposed;

    public string DirectoryPath { get; } = Path.GetFullPath(directory);
    public bool SupportsAutomaticUnlock => automaticSecrets is not null;
    public MultiGpuCoordinator? Coordinator => _coordinator;
    public IReadOnlyList<string> GpuDiagnostics => backend is PortableGpuBackend portable ? portable.Diagnostics : [];

    public event Action<HostTelemetryDto>? TelemetryEmitted;
    public event Action<HostMatchDto>? MatchFoundEmitted;
    public event Action<HostMilestoneDto>? MilestoneFoundEmitted;
    public event Action<CurveProgressDto>? CurveProgressEmitted;

    public HostStatusSnapshot GetStatus() => BuildStatusSnapshot();

    public UnlockAutomaticResult UnlockAutomatic()
    {
        if (automaticSecrets is null)
            return new UnlockAutomaticResult(false, BuildStatusSnapshot());

        _gate.Wait();
        try
        {
            if (_coordinator is not null)
                return new UnlockAutomaticResult(true, BuildStatusSnapshot());

            _lease = AcquireLease();
            try
            {
                PasswordSeedProtector? protector = AutomaticVault.TryOpen(_lease, automaticSecrets);
                if (protector is null)
                {
                    _lease.Dispose();
                    _lease = null;
                    return new UnlockAutomaticResult(false, BuildStatusSnapshot());
                }

                CompleteUnlock(protector, "automatic");
                return new UnlockAutomaticResult(true, BuildStatusSnapshot());
            }
            catch
            {
                AbortUnlock();
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public HostStatusSnapshot UnlockPassword(ReadOnlySpan<char> password)
    {
        if (password.IsEmpty || password.IsWhiteSpace())
            throw new ArgumentException("A nonempty password is required.");

        _gate.Wait();
        try
        {
            if (_coordinator is not null)
                throw new InvalidOperationException("The vault is already unlocked.");

            _lease = AcquireLease();
            try
            {
                PasswordSeedProtector protector = PasswordSeedProtector.Open(DirectoryPath, password);
                CompleteUnlock(protector, "password");
                return BuildStatusSnapshot();
            }
            catch
            {
                AbortUnlock();
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<HostStatusSnapshot> LockAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await ReleaseUnlockedResourcesAsync().ConfigureAwait(false);
            return BuildStatusSnapshot();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<HostStatusSnapshot> ApplySettingsAsync(ApplySettingsParams input)
    {
        MultiGpuCoordinator coordinator = RequireCoordinator();
        KeyIdPattern? parsedTarget = null;
        bool targetChanged = false;

        if (input.TargetInput is not null || input.MatchAnywhereInKeyId is not null || input.StructureMode is not null)
        {
            AppPersistedState current = _stateStore.Load();
            parsedTarget = ParseTargetFromParams(input.TargetInput, input.MatchAnywhereInKeyId, input.StructureMode, current.TargetInput);
            targetChanged = !string.Equals(current.TargetInput, parsedTarget.Suffix, StringComparison.OrdinalIgnoreCase);
        }

        bool timestampChanged = false;
        uint? effectiveMin = null;
        uint? effectiveMax = null;
        if (input.ClearTimestampRange == true)
        {
            timestampChanged = coordinator.MinCreationTimestamp is not null || coordinator.MaxCreationTimestamp is not null;
        }
        else if (input.MinCreationTimestamp is not null || input.MaxCreationTimestamp is not null)
        {
            effectiveMin = input.MinCreationTimestamp is { } m1
                ? (m1 > 0u ? m1 : null)
                : coordinator.MinCreationTimestamp;
            effectiveMax = input.MaxCreationTimestamp is { } m2
                ? (m2 > 0u ? m2 : null)
                : coordinator.MaxCreationTimestamp;
            CreationTimestampRange.Validate(effectiveMin, effectiveMax, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            timestampChanged = effectiveMin != coordinator.MinCreationTimestamp || effectiveMax != coordinator.MaxCreationTimestamp;
        }

        if (input.EnableProgressiveLadder is bool enableLadder)
        {
            await coordinator.UpdateEnableProgressiveLadderAsync(enableLadder).ConfigureAwait(false);
        }

        if (parsedTarget is not null && targetChanged)
        {
            await coordinator.UpdateTargetPatternAsync(parsedTarget).ConfigureAwait(false);
        }
        else if (parsedTarget is not null && coordinator.CurrentState is CoordinatorState.Idle or CoordinatorState.Faulted)
        {
            coordinator.SetTargetPattern(parsedTarget);
        }

        if (input.AutoPauseOnHit is bool autoPause)
            coordinator.SetAutoPauseOnHit(autoPause);

        if (input.MaxGpuTemperatureCelsius is int maxTemp)
            coordinator.SetMaxGpuTemperatureCelsius(maxTemp > 0 ? maxTemp : null);

        if (input.ClearTimestampRange == true)
        {
            if (timestampChanged)
                await coordinator.UpdateCreationTimestampRangeAsync(null, null).ConfigureAwait(false);
            else
                coordinator.SetCreationTimestampRange(null, null);
        }
        else if (input.MinCreationTimestamp is not null || input.MaxCreationTimestamp is not null)
        {
            if (timestampChanged)
                await coordinator.UpdateCreationTimestampRangeAsync(effectiveMin, effectiveMax).ConfigureAwait(false);
            else
                coordinator.SetCreationTimestampRange(effectiveMin, effectiveMax);
        }

        _stateStore.Update(s =>
        {
            if (parsedTarget is not null) s.TargetInput = parsedTarget.Suffix;
            if (!string.IsNullOrWhiteSpace(input.Language)) s.Language = input.Language.Trim();
            if (input.AutoPauseOnHit is bool ap) s.AutoPauseOnHit = ap;
            if (input.MinimizeToTrayOnClose is bool tray) s.MinimizeToTrayOnClose = tray;
            if (input.HasCompletedSetup is bool setup) s.HasCompletedSetup = setup;
            if (input.EnableProgressiveLadder is bool ladderFlag) s.EnableProgressiveLadder = ladderFlag;
            if (input.CheckForUpdatesOnStartup is bool checkUpdates) s.CheckForUpdatesOnStartup = checkUpdates;
        });

        return BuildStatusSnapshot();
    }

    public HostStatusSnapshot SetPowerTier(PowerTier tier)
    {
        RequireCoordinator().SetPowerTier(tier);
        return BuildStatusSnapshot();
    }

    public async Task<HostStatusSnapshot> SetDeviceEnabledAsync(string deviceKey, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(deviceKey))
            throw new ArgumentException("A device key is required.");

        await RequireCoordinator().SetDeviceEnabledAsync(deviceKey, enabled).ConfigureAwait(false);
        return BuildStatusSnapshot();
    }

    public async Task<HostStatusSnapshot> StartSearchAsync(string? targetInput, bool? matchAnywhere = null, string? structureMode = null)
    {
        MultiGpuCoordinator coordinator = RequireCoordinator();
        KeyIdPattern pattern = ParseTargetFromParams(targetInput, matchAnywhere, structureMode);
        _stateStore.Update(s =>
        {
            s.TargetInput = pattern.Suffix;
            s.HasCompletedSetup = true;
        });
        await coordinator.StartSearchAsync(pattern).ConfigureAwait(false);
        return BuildStatusSnapshot();
    }

    public HostStatusSnapshot Pause()
    {
        RequireCoordinator().Pause();
        return BuildStatusSnapshot();
    }

    public HostStatusSnapshot Resume()
    {
        RequireCoordinator().Resume();
        return BuildStatusSnapshot();
    }

    public async Task<HostStatusSnapshot> StopAsync()
    {
        if (_coordinator is { } coordinator)
            await coordinator.StopAsync().ConfigureAwait(false);
        return BuildStatusSnapshot();
    }

    public async Task<HostStatusSnapshot> RecalibrateAsync(string? targetInput, bool? matchAnywhere = null, string? structureMode = null)
    {
        MultiGpuCoordinator coordinator = RequireCoordinator();
        KeyIdPattern pattern = ParseTargetFromParams(targetInput, matchAnywhere, structureMode);
        _stateStore.Update(s =>
        {
            s.TargetInput = pattern.Suffix;
            s.HasCompletedSetup = true;
        });
        await coordinator.HotRecalibrateAsync(pattern).ConfigureAwait(false);
        return BuildStatusSnapshot();
    }

    public ExportMatchResult ExportMatch(ExportMatchParams input)
    {
        if (string.IsNullOrWhiteSpace(input.RecordId))
            throw new ArgumentException("A record ID is required.");
        if ((string.IsNullOrWhiteSpace(input.Uid) && string.IsNullOrWhiteSpace(input.Email)) || string.IsNullOrWhiteSpace(input.Passphrase))
            throw new ArgumentException("A UID name or email and a nonempty export passphrase are required.");
        if (string.IsNullOrWhiteSpace(input.PrivatePath) || string.IsNullOrWhiteSpace(input.PublicPath))
            throw new ArgumentException("Private and public output file paths are required.");

        string privateFull = Path.GetFullPath(input.PrivatePath);
        string publicFull = Path.GetFullPath(input.PublicPath);
        if (string.Equals(privateFull, publicFull, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Private and public export paths must be distinct.");

        _gate.Wait();
        try
        {
            VaultStore vault = _vault ?? throw new InvalidOperationException("The vault is locked.");
            MultiGpuCoordinator coordinator = RequireCoordinator();
            MatchedKeyRecord? record = vault.LoadMatches().FirstOrDefault(r => r.Id == input.RecordId);
            MilestoneKeyRecord? milestone = record is null
                ? coordinator.LoadMilestones().FirstOrDefault(m => m.Id == input.RecordId)
                : null;

            if (record is null && milestone is null)
                throw new InvalidOperationException("The requested key record was not found.");

            bool createdPrivate = false;
            bool createdPublic = false;
            try
            {
                using FileStream secretStream = PrivateFileSystem.CreateNew(privateFull);
                createdPrivate = true;
                using FileStream publicStream = PrivateFileSystem.CreateNew(publicFull);
                createdPublic = true;

                byte[] seed = record is not null
                    ? vault.DecryptPrivateSeed(record)
                    : coordinator.DecryptMilestonePrivateSeed(milestone!);
                string publicKeyHex = record?.PublicKeyHex ?? milestone!.PublicKeyHex;
                uint creationTimestamp = record?.CreationTimestamp ?? milestone!.CreationTimestamp;
                try
                {
                    DateTimeOffset? expiresAtUtc = input.ExpiresAtUnix is long expUnix
                        ? DateTimeOffset.FromUnixTimeSeconds(expUnix)
                        : null;
                    OpenPgpExportResult exported = OpenPgpArmorExporter.ExportKeyPair(new OpenPgpExportRequest(
                        PrivateSeed: seed,
                        PublicKey: Convert.FromHexString(publicKeyHex),
                        CreationTimestamp: creationTimestamp,
                        UserName: input.Uid ?? string.Empty,
                        UserEmail: input.Email,
                        Passphrase: input.Passphrase,
                        IncludeEncryptionSubkey: input.IncludeEncryptionSubkey,
                        ExpiresAtUtc: expiresAtUtc));

                    using var pubWriter = new StreamWriter(publicStream, new UTF8Encoding(false), leaveOpen: true);
                    pubWriter.Write(exported.PublicKeyArmor);
                    pubWriter.Flush();
                    publicStream.Flush(flushToDisk: true);

                    using var secWriter = new StreamWriter(secretStream, new UTF8Encoding(false), leaveOpen: true);
                    secWriter.Write(exported.PrivateKeyArmor);
                    secWriter.Flush();
                    secretStream.Flush(flushToDisk: true);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(seed);
                }

                return new ExportMatchResult(privateFull, publicFull);
            }
            catch
            {
                if (createdPrivate) TryDelete(privateFull);
                if (createdPublic) TryDelete(publicFull);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public DeleteMatchResult DeleteMatch(string recordId)
    {
        if (string.IsNullOrWhiteSpace(recordId))
            throw new ArgumentException("A record ID is required.");

        bool deleted = RequireCoordinator().DeleteVaultMatch(recordId);
        return new DeleteMatchResult(deleted, BuildStatusSnapshot());
    }

    public ClearMatchesResult ClearMatches()
    {
        int removed = RequireCoordinator().ClearVaultMatches();
        return new ClearMatchesResult(removed, BuildStatusSnapshot());
    }

    public DeleteMilestoneResult DeleteMilestone(string recordId)
    {
        if (string.IsNullOrWhiteSpace(recordId))
            throw new ArgumentException("A record ID is required.");

        bool deleted = RequireCoordinator().DeleteMilestone(recordId);
        return new DeleteMilestoneResult(deleted, BuildStatusSnapshot());
    }

    public ClearMilestonesResult ClearMilestones()
    {
        int removed = RequireCoordinator().ClearMilestones();
        return new ClearMilestonesResult(removed, BuildStatusSnapshot());
    }

    public async Task<HostUpdateCheckDto> CheckForUpdatesAsync(string? currentVersion = null, CancellationToken cancellationToken = default)
    {
        ReleaseUpdateChecker checker = updateChecker ?? new ReleaseUpdateChecker();
        ReleaseUpdateCheckResult result = await checker.CheckAsync(currentVersion, cancellationToken).ConfigureAwait(false);
        return new HostUpdateCheckDto(
            Status: result.Status.ToString(),
            CurrentVersion: result.CurrentVersion,
            LatestVersion: result.LatestVersion,
            ReleaseUrl: result.ReleaseUrl,
            ErrorMessage: result.ErrorMessage);
    }

    public SyncInspectResultDto InspectSyncBundle(string bundlePath)
    {
        SyncBundleInfo info = SyncBundleService.Inspect(bundlePath);
        return new SyncInspectResultDto(
            info.Version,
            info.CreatedAtUtc,
            info.PatternMask,
            info.TargetInput,
            info.TotalCheckedCandidates,
            info.HasEncryptedKeys,
            info.KeyCount);
    }

    public SyncExportResultDto ExportSyncBundle(ExportSyncBundleParams input)
    {
        ArgumentNullException.ThrowIfNull(input);
        MultiGpuCoordinator coordinator = RequireCoordinator();
        char[] pass = (input.Passphrase ?? string.Empty).ToCharArray();
        try
        {
            SyncExportResult res = coordinator.ExportSyncBundle(input.OutputPath ?? string.Empty, input.IncludeKeys, pass);
            return new SyncExportResultDto(res.FilePath, res.PatternMask, res.TotalCheckedCandidates, res.ExportedKeysCount, res.HasEncryptedKeys);
        }
        finally
        {
            Array.Clear(pass);
        }
    }

    public SyncImportResultDto ImportSyncBundle(ImportSyncBundleParams input)
    {
        ArgumentNullException.ThrowIfNull(input);
        MultiGpuCoordinator coordinator = RequireCoordinator();
        char[] pass = (input.Passphrase ?? string.Empty).ToCharArray();
        try
        {
            SyncImportResult res = coordinator.ImportSyncBundle(input.BundlePath ?? string.Empty, pass);
            return new SyncImportResultDto(
                res.PatternMask,
                res.AddedCandidates,
                res.NewTotalCheckedCandidates,
                res.ImportedKeysCount,
                res.SkippedDuplicateKeysCount,
                res.PatternMismatchSkippedProgress,
                BuildStatusSnapshot());
        }
        finally
        {
            Array.Clear(pass);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            await ReleaseUnlockedResourcesAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private MultiGpuCoordinator RequireCoordinator() =>
        _coordinator ?? throw new InvalidOperationException("The vault is locked.");

    private VaultSession AcquireLease()
    {
        if (string.Equals(DirectoryPath, Path.GetFullPath(AppDataPaths.PasswordVaultDirectory), StringComparison.Ordinal))
            AppDataPaths.PreparePasswordVaultDirectory();
        return new VaultSession(DirectoryPath);
    }

    private void CompleteUnlock(PasswordSeedProtector protector, string mode)
    {
        _protector = protector;
        _vault = new VaultStore(DirectoryPath, protector);
        var coordinator = new MultiGpuCoordinator(backend, _stateStore, _vault, coordinatorOptions);
        coordinator.Initialize();

        AppPersistedState persisted = _stateStore.Load();
        if (KeyIdPattern.TryParse(persisted.TargetInput, out KeyIdPattern? savedPattern, out _) && savedPattern is not null)
            coordinator.SetTargetPattern(savedPattern);

        coordinator.TelemetryUpdated += OnTelemetryUpdated;
        coordinator.MatchFound += OnMatchFound;
        coordinator.MilestoneFound += OnMilestoneFound;
        _coordinator = coordinator;
        _vaultMode = mode;
        _lastTelemetryEmitTick = 0;
        _lastTelemetryState = coordinator.CurrentState;
    }

    private void AbortUnlock()
    {
        if (_coordinator is { } coordinator)
        {
            coordinator.TelemetryUpdated -= OnTelemetryUpdated;
            coordinator.MatchFound -= OnMatchFound;
            coordinator.MilestoneFound -= OnMilestoneFound;
            coordinator.Dispose();
            _coordinator = null;
        }

        _vault = null;
        _protector?.Dispose();
        _protector = null;
        _lease?.Dispose();
        _lease = null;
        _vaultMode = "none";
    }

    private async Task ReleaseUnlockedResourcesAsync()
    {
        if (_coordinator is { } coordinator)
        {
            coordinator.TelemetryUpdated -= OnTelemetryUpdated;
            coordinator.MatchFound -= OnMatchFound;
            coordinator.MilestoneFound -= OnMilestoneFound;
            await coordinator.StopAsync().ConfigureAwait(false);
            coordinator.Dispose();
            _coordinator = null;
        }

        _vault = null;
        _protector?.Dispose();
        _protector = null;
        _lease?.Dispose();
        _lease = null;
        _vaultMode = "none";
    }

    private void OnTelemetryUpdated(object? sender, CoordinatorTelemetry telemetry)
    {
        long now = Stopwatch.GetTimestamp();
        bool stateChanged = telemetry.State != _lastTelemetryState;
        if (!stateChanged && _lastTelemetryEmitTick != 0 && Stopwatch.GetElapsedTime(_lastTelemetryEmitTick) < TelemetryThrottle)
            return;

        _lastTelemetryEmitTick = now;
        _lastTelemetryState = telemetry.State;
        MultiGpuCoordinator? coordinator = _coordinator;
        if (coordinator is null) return;
        TelemetryEmitted?.Invoke(HostSnapshotMapper.MapTelemetry(coordinator, telemetry));
    }

    private void OnMatchFound(object? sender, MatchedKeyRecord record) =>
        MatchFoundEmitted?.Invoke(HostSnapshotMapper.MapMatch(record));

    private void OnMilestoneFound(object? sender, MilestoneKeyRecord record) =>
        MilestoneFoundEmitted?.Invoke(HostSnapshotMapper.MapMilestone(record));

    private KeyIdPattern ParseTargetFromParams(
        string? targetInput,
        bool? matchAnywhere,
        string? structureMode,
        string? fallbackTarget = null)
    {
        bool hasExplicitTarget = !string.IsNullOrWhiteSpace(targetInput);
        string raw = hasExplicitTarget ? targetInput! : (fallbackTarget ?? _stateStore.Load().TargetInput);
        if (matchAnywhere is null && structureMode is null)
        {
            return KeyIdPattern.Parse(raw);
        }

        (string[] entries, bool currentAnywhere, KeyIdStructureMode currentStructure) =
            KeyIdPattern.SplitSerializedInputWithStructure(raw);
        KeyIdStructureMode? explicitStructure = structureMode is not null
            ? ParseTargetStructureMode(structureMode)
            : null;

        bool effectiveAnywhere = (hasExplicitTarget && currentAnywhere)
            ? true
            : (matchAnywhere ?? currentAnywhere);
        KeyIdStructureMode effectiveStructure =
            (hasExplicitTarget && currentStructure != KeyIdStructureMode.None && explicitStructure == KeyIdStructureMode.None)
                ? currentStructure
                : (explicitStructure ?? currentStructure);

        return entries.Length == 1 && string.IsNullOrEmpty(entries[0]) && effectiveStructure == KeyIdStructureMode.None
            ? KeyIdPattern.Parse(raw)
            : KeyIdPattern.Parse(entries, effectiveAnywhere, effectiveStructure);
    }

    private static KeyIdStructureMode ParseTargetStructureMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return KeyIdStructureMode.None;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "none" => KeyIdStructureMode.None,
            "twin" => KeyIdStructureMode.Twin,
            "pal" or "palindrome" => KeyIdStructureMode.Palindrome,
            _ => throw new ArgumentException("Structure mode must be none, twin or palindrome.")
        };
    }

    public async Task<CurveContentionDto> CheckCurveContentionAsync(IReadOnlyList<string>? deviceKeys, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<GpuDeviceInfo> selected = ResolveCurveDevices(deviceKeys);
        using var detector = new GpuContentionDetector();
        GpuContentionReport report = await detector.InspectBeforeRunAsync(selected, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new CurveContentionDto(
            report.IsContended,
            report.OtherProcessGpuUtilPercent,
            report.Offenders.Select(o => new CurveOffenderDto(o.Pid, o.ProcessName, o.EngineUtilPercent, o.VramMiB, o.EngineKind)).ToArray(),
            report.Warnings);
    }

    public void CancelCurveBenchmark()
    {
        try { Volatile.Read(ref _curveCts)?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public async Task<CurveCompletedDto> RunCurveBenchmarkAsync(
        IReadOnlyList<string>? deviceKeys,
        bool uiIsolated,
        CancellationToken serverToken = default)
    {
        MultiGpuCoordinator coordinator = RequireCoordinator();
        IReadOnlyList<GpuDeviceInfo> selected = ResolveCurveDevices(deviceKeys);

        if (coordinator.CurrentState is CoordinatorState.Running or CoordinatorState.Calibrating or CoordinatorState.Paused)
        {
            await coordinator.StopAsync().ConfigureAwait(false);
        }

        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        if (Interlocked.CompareExchange(ref _curveCts, localCts, null) is not null)
        {
            throw new InvalidOperationException("Efficiency curve measurement is already running.");
        }

        try
        {
            string outDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) is { Length: > 0 } docs ? docs : DirectoryPath,
                "PGPMint",
                "Curves");
            Directory.CreateDirectory(outDir);

            using var runner = new EfficiencyCurveRunner(backend);
            var progress = new Progress<CurveBenchmarkProgress>(p =>
            {
                CurveProgressEmitted?.Invoke(new CurveProgressDto(
                    p.Phase.ToString(),
                    p.StepIndex,
                    p.TotalSteps,
                    p.OverallFraction,
                    p.StatusMessage));
            });

            CurveBenchmarkRunResult run = await runner.RunAsync(
                selected,
                new CurveBenchmarkOptions { UiIsolated = uiIsolated },
                outputJsonPath: null,
                progress: progress,
                cancellationToken: localCts.Token).ConfigureAwait(false);

            string savedPath = Path.Combine(outDir, run.Document.BuildDefaultFileName());
            string tmpPath = savedPath + ".tmp";
            await File.WriteAllTextAsync(tmpPath, run.Document.ToJson(), CancellationToken.None).ConfigureAwait(false);
            File.Move(tmpPath, savedPath, overwrite: true);

            CurveDataPoint full = run.Document.Curve.FirstOrDefault(p => p.TargetPct == 100) ?? run.Document.Curve[^1];
            return new CurveCompletedDto(
                Succeeded: true,
                Cancelled: false,
                AbortedByContention: false,
                OffenderSummary: null,
                ErrorMessage: null,
                SavedJsonPath: savedPath,
                GpuModel: run.Document.Gpu.Model,
                GpuCount: run.Document.Gpu.Count,
                FullGhps: full.ActualGhps,
                FullPowerW: full.PowerMedianW,
                FullMhpw: full.Mhpw,
                StabilityMeanGhps: run.Document.Stability60s.MeanGhps,
                StabilityCvPercent: run.Document.Stability60s.CvPercent,
                ContentSha256: run.Document.ContentSha256);
        }
        catch (GpuContentionAbortedException ex)
        {
            return new CurveCompletedDto(
                Succeeded: false,
                Cancelled: false,
                AbortedByContention: true,
                OffenderSummary: ex.Report.FormatOffenderSummary(),
                ErrorMessage: ex.Message,
                SavedJsonPath: null,
                GpuModel: null,
                GpuCount: 0,
                FullGhps: 0,
                FullPowerW: 0,
                FullMhpw: 0,
                StabilityMeanGhps: 0,
                StabilityCvPercent: 0,
                ContentSha256: null);
        }
        catch (OperationCanceledException)
        {
            return new CurveCompletedDto(
                Succeeded: false,
                Cancelled: true,
                AbortedByContention: false,
                OffenderSummary: null,
                ErrorMessage: null,
                SavedJsonPath: null,
                GpuModel: null,
                GpuCount: 0,
                FullGhps: 0,
                FullPowerW: 0,
                FullMhpw: 0,
                StabilityMeanGhps: 0,
                StabilityCvPercent: 0,
                ContentSha256: null);
        }
        finally
        {
            Interlocked.CompareExchange(ref _curveCts, null, localCts);
        }
    }

    public async Task<CurveDeviceAuthDto> StartCurveGitHubAuthAsync(CancellationToken cancellationToken = default)
    {
        using var client = new CurveSubmissionClient();
        DeviceFlowPrompt prompt = await client.StartGitHubDeviceFlowAsync(cancellationToken).ConfigureAwait(false);
        return new CurveDeviceAuthDto(
            prompt.UserCode,
            prompt.VerificationUri,
            prompt.DeviceCode,
            prompt.ExpiresInSeconds,
            prompt.IntervalSeconds);
    }

    public async Task<CurveSubmitResultDto> SubmitCurveBenchmarkAsync(SubmitCurveParams input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (string.IsNullOrWhiteSpace(input.SavedJsonPath) || !File.Exists(input.SavedJsonPath))
        {
            throw new ArgumentException("Saved curve JSON path does not exist.");
        }

        string rawJson = await File.ReadAllTextAsync(input.SavedJsonPath, cancellationToken).ConfigureAwait(false);
        CurveSubmissionDocument doc = CurveSubmissionDocument.FromJson(rawJson)
            ?? throw new InvalidDataException("Invalid curve JSON document.");

        using var client = new CurveSubmissionClient();
        CurveSubmissionResult res;
        if (string.Equals(input.Track, "github", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(input.DeviceCode))
            {
                throw new ArgumentException("DeviceCode is required for GitHub upload.");
            }

            var prompt = new DeviceFlowPrompt(
                UserCode: string.Empty,
                VerificationUri: "https://github.com/login/device",
                DeviceCode: input.DeviceCode,
                ExpiresInSeconds: input.ExpiresInSeconds ?? 900,
                IntervalSeconds: input.IntervalSeconds ?? 5);
            string token = await client.PollGitHubAccessTokenAsync(prompt, cancellationToken).ConfigureAwait(false);
            res = await client.SubmitViaGitHubTokenAsync(doc, token, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            res = await client.SubmitAnonymouslyViaWorkerAsync(doc, cancellationToken).ConfigureAwait(false);
        }

        return new CurveSubmitResultDto(res.PullRequestUrl, res.SubmissionPath, res.SignedCommitSha);
    }

    private IReadOnlyList<GpuDeviceInfo> ResolveCurveDevices(IReadOnlyList<string>? deviceKeys)
    {
        IReadOnlyList<GpuDeviceInfo> available = _coordinator?.Devices ?? backend.EnumerateHardwareGpus();
        if (available.Count == 0)
        {
            throw new InvalidOperationException("No hardware GPU is available.");
        }

        if (deviceKeys is null || deviceKeys.Count == 0)
        {
            return available;
        }

        HashSet<string> wanted = new(deviceKeys, StringComparer.Ordinal);
        GpuDeviceInfo[] filtered = available.Where(d => wanted.Contains(d.DeviceKey)).ToArray();
        if (filtered.Length == 0)
        {
            throw new ArgumentException("No matching GPU devices were found.");
        }

        return filtered;
    }

    private HostStatusSnapshot BuildStatusSnapshot() =>
        HostSnapshotMapper.BuildStatus(
            DirectoryPath,
            _stateStore.Load(),
            SupportsAutomaticUnlock,
            _vaultMode,
            _coordinator,
            _vault,
            GpuDiagnostics,
            coordinatorOptions);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }
}
