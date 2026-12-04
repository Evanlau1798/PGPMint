using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using PGPMint.Core.Crypto;
using PGPMint.Core.Search;
using PGPMint.Core.Storage;
using PGPMint.Host;
using Xunit;

namespace PGPMint.Host.Tests;

public sealed class HostProtocolTests
{
    [Fact]
    public async Task AutomaticUnlockAndLifecycleRoundtripEmitsEventsAndProtectsSecrets()
    {
        using var temp = new TempDirectory();
        var secrets = new InMemorySecretStore();
        var backend = new DeterministicHitBackend(matchOnFirstBatch: true);
        var options = new CoordinatorOptions
        {
            FullCalibrationDuration = TimeSpan.FromMilliseconds(200),
            CalibrationWindow = TimeSpan.FromMilliseconds(50),
            TelemetryInterval = TimeSpan.FromMilliseconds(50)
        };

        await using var session = new HostSession(backend, temp.Path, secrets, options);
        await using var harness = new ServerHarness(session);

        JsonDocument status0 = await harness.SendAsync("1", "getStatus");
        Assert.True(status0.RootElement.GetProperty("ok").GetBoolean());
        JsonElement r0 = status0.RootElement.GetProperty("result");
        Assert.False(r0.GetProperty("isUnlocked").GetBoolean());
        Assert.True(r0.GetProperty("supportsAutomaticUnlock").GetBoolean());

        JsonDocument unlock = await harness.SendAsync("2", "unlockAutomatic");
        Assert.True(unlock.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(unlock.RootElement.GetProperty("result").GetProperty("unlocked").GetBoolean());
        Assert.True(unlock.RootElement.GetProperty("result").GetProperty("status").GetProperty("isUnlocked").GetBoolean());

        JsonDocument settings = await harness.SendAsync("3", "applySettings", new
        {
            targetInput = "A",
            language = "zh-Hant",
            autoPauseOnHit = true,
            minimizeToTrayOnClose = true,
            hasCompletedSetup = true
        });
        Assert.True(settings.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("A", settings.RootElement.GetProperty("result").GetProperty("settings").GetProperty("targetInput").GetString());

        JsonDocument start = await harness.SendAsync("4", "startSearch", new { targetInput = "A" });
        Assert.True(start.RootElement.GetProperty("ok").GetBoolean());

        JsonDocument matchEvent = await harness.WaitForEventAsync("matchFound", TimeSpan.FromSeconds(15));
        string rawEvent = matchEvent.RootElement.GetRawText();
        Assert.DoesNotContain("protectedPrivateSeed", rawEvent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("privateSeed", rawEvent, StringComparison.OrdinalIgnoreCase);
        string recordId = matchEvent.RootElement.GetProperty("payload").GetProperty("id").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(recordId));

        JsonDocument stop = await harness.SendAsync("5", "stop");
        Assert.True(stop.RootElement.GetProperty("ok").GetBoolean());

        string privatePath = Path.Combine(temp.Path, "exported.secret.asc");
        string publicPath = Path.Combine(temp.Path, "exported.public.asc");
        JsonDocument exported = await harness.SendAsync("6", "exportMatch", new
        {
            recordId,
            uid = "Test User",
            email = "test@example.com",
            passphrase = "strong-export-passphrase",
            privatePath,
            publicPath
        });
        Assert.True(exported.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("BEGIN PGP PRIVATE KEY BLOCK", File.ReadAllText(privatePath));
        Assert.Contains("BEGIN PGP PUBLIC KEY BLOCK", File.ReadAllText(publicPath));

        // Refuses overwrite on existing export path
        JsonDocument overwriteAttempt = await harness.SendAsync("7", "exportMatch", new
        {
            recordId,
            uid = "Test User",
            email = "test@example.com",
            passphrase = "strong-export-passphrase",
            privatePath,
            publicPath
        });
        Assert.False(overwriteAttempt.RootElement.GetProperty("ok").GetBoolean());

        JsonDocument deleted = await harness.SendAsync("8", "deleteMatch", new { recordId });
        Assert.True(deleted.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(deleted.RootElement.GetProperty("result").GetProperty("deleted").GetBoolean());

        JsonDocument shutdown = await harness.SendAsync("9", "shutdown");
        Assert.True(shutdown.RootElement.GetProperty("ok").GetBoolean());
        await harness.WaitExitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task PasswordUnlockRejectsBadPasswordAndAllowsValidReopen()
    {
        using var temp = new TempDirectory();
        var backend = new DeterministicHitBackend(matchOnFirstBatch: false);
        await using (var session = new HostSession(backend, temp.Path))
        await using (var harness = new ServerHarness(session))
        {
            JsonDocument empty = await harness.SendAsync("1", "unlockPassword", new { password = "   " });
            Assert.False(empty.RootElement.GetProperty("ok").GetBoolean());

            JsonDocument ok = await harness.SendAsync("2", "unlockPassword", new { password = "correct-horse-battery" });
            Assert.True(ok.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("password", ok.RootElement.GetProperty("result").GetProperty("vaultMode").GetString());

            await harness.SendAsync("3", "lock");
            JsonDocument wrong = await harness.SendAsync("4", "unlockPassword", new { password = "wrong-password" });
            Assert.False(wrong.RootElement.GetProperty("ok").GetBoolean());
            await harness.SendAsync("5", "shutdown");
            await harness.WaitExitAsync(TimeSpan.FromSeconds(15));
        }
    }

    [Fact]
    public async Task StdinEofStopsActiveSearchAndReleasesVaultLock()
    {
        using var temp = new TempDirectory();
        var secrets = new InMemorySecretStore();
        var backend = new DeterministicHitBackend(matchOnFirstBatch: false);
        var options = new CoordinatorOptions
        {
            FullCalibrationDuration = TimeSpan.FromSeconds(5),
            TelemetryInterval = TimeSpan.FromMilliseconds(50)
        };

        await using (var session = new HostSession(backend, temp.Path, secrets, options))
        {
            await using var harness = new ServerHarness(session);
            await harness.SendAsync("1", "unlockAutomatic");
            await harness.SendAsync("2", "applySettings", new { targetInput = "DEADBEEF", hasCompletedSetup = true });
            JsonDocument start = await harness.SendAsync("3", "startSearch", new { targetInput = "DEADBEEF" });
            Assert.True(start.RootElement.GetProperty("ok").GetBoolean());

            // Simulate parent app crash by closing stdin without sending shutdown
            harness.CloseInput();
            await harness.WaitExitAsync(TimeSpan.FromSeconds(15));
        }

        // Vault lock must be completely released so a fresh session can immediately open the same directory
        using var reopened = new VaultSession(temp.Path);
        Assert.Equal(Path.GetFullPath(temp.Path), reopened.DirectoryPath);
    }

    [Fact]
    public async Task SyncBundleRpcInspectExportAndImportUpdateStatusAndDetectEncryptedKeys()
    {
        using var temp = new TempDirectory();
        using var peer = new TempDirectory();
        var secrets = new InMemorySecretStore();
        var backend = new DeterministicHitBackend(matchOnFirstBatch: false);
        string localBundle = Path.Combine(temp.Path, "local.pgpmint-sync");
        string peerBundle = Path.Combine(peer.Path, "peer.pgpmint-sync");

        await using var session = new HostSession(backend, temp.Path, secrets);
        await using var harness = new ServerHarness(session);

        await harness.SendAsync("1", "unlockAutomatic");
        await harness.SendAsync("2", "applySettings", new { targetInput = "DEADBEEF", hasCompletedSetup = true });

        JsonDocument exported = await harness.SendAsync("3", "exportSyncBundle", new
        {
            outputPath = localBundle,
            includeKeys = false,
            passphrase = (string?)null
        });
        Assert.True(exported.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(exported.RootElement.GetProperty("result").GetProperty("hasEncryptedKeys").GetBoolean());

        JsonDocument inspectedLocal = await harness.SendAsync("4", "inspectSyncBundle", new { bundlePath = localBundle });
        Assert.True(inspectedLocal.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(0, inspectedLocal.RootElement.GetProperty("result").GetProperty("keyCount").GetInt32());

        // Seed a peer bundle containing both checked-candidate ledger work and an encrypted match
        var peerStateStore = new PGPMint.Core.Storage.AppStateStore(peer.Path);
        peerStateStore.Update(s =>
        {
            s.LastPatternMask = "********DEADBEEF";
            s.TargetInput = "DEADBEEF";
            s.ProgressLedger["peer-session-1"] = 50_000;
            s.TotalCheckedCandidates = 50_000;
        });
        using var peerProtector = PGPMint.Core.Storage.PasswordSeedProtector.Open(peer.Path, "peer-vault".AsSpan());
        var peerVault = new PGPMint.Core.Storage.VaultStore(peer.Path, peerProtector);
        byte[] seed = new byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(seed);
        byte[] pub = PGPMint.Core.Crypto.Ed25519KeyGenerator.DerivePublicKey(seed);
        uint ts = 1_700_000_000u;
        string fp = PGPMint.Core.Crypto.OpenPgpV4Packet.ComputeFingerprint(pub, ts);
        peerVault.SaveMatch(seed, pub, ts, fp, "********DEADBEEF", "Peer GPU", out _);

        PGPMint.Core.Storage.SyncBundleService.Export(peerStateStore, peerVault, peerBundle, includeKeys: true, "bundle-pass".AsSpan());

        JsonDocument inspectedPeer = await harness.SendAsync("5", "inspectSyncBundle", new { bundlePath = peerBundle });
        Assert.True(inspectedPeer.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(inspectedPeer.RootElement.GetProperty("result").GetProperty("hasEncryptedKeys").GetBoolean());
        Assert.Equal(1, inspectedPeer.RootElement.GetProperty("result").GetProperty("keyCount").GetInt32());

        JsonDocument imported = await harness.SendAsync("6", "importSyncBundle", new
        {
            bundlePath = peerBundle,
            passphrase = "bundle-pass"
        });
        Assert.True(imported.RootElement.GetProperty("ok").GetBoolean());
        JsonElement importRes = imported.RootElement.GetProperty("result");
        Assert.Equal(50_000UL, importRes.GetProperty("addedCandidates").GetUInt64());
        Assert.Equal(1, importRes.GetProperty("importedKeysCount").GetInt32());
        Assert.Single(importRes.GetProperty("status").GetProperty("matches").EnumerateArray());

        await harness.SendAsync("7", "shutdown");
        await harness.WaitExitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task ApplySettingsTimestampRangeAndExportSubkeyExpirationRpcWorkEndToEnd()
    {
        using var temp = new TempDirectory();
        var secrets = new InMemorySecretStore();
        var backend = new DeterministicHitBackend(matchOnFirstBatch: true);

        await using var session = new HostSession(backend, temp.Path, secrets);
        await using var harness = new ServerHarness(session);

        await harness.SendAsync("1", "unlockAutomatic");

        // Set timestamp range
        JsonDocument setRange = await harness.SendAsync("2", "applySettings", new
        {
            targetInput = "0",
            hasCompletedSetup = true,
            minCreationTimestamp = 1_600_000_000u,
            maxCreationTimestamp = 1_602_000_000u
        });
        Assert.True(setRange.RootElement.GetProperty("ok").GetBoolean());
        JsonElement settings = setRange.RootElement.GetProperty("result").GetProperty("settings");
        Assert.Equal(1_600_000_000u, settings.GetProperty("minCreationTimestamp").GetUInt32());
        Assert.Equal(1_602_000_000u, settings.GetProperty("maxCreationTimestamp").GetUInt32());

        // Clear timestamp range back to defaults
        JsonDocument clearRange = await harness.SendAsync("3", "applySettings", new { clearTimestampRange = true });
        Assert.True(clearRange.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(clearRange.RootElement.GetProperty("result").GetProperty("settings").TryGetProperty("minCreationTimestamp", out _));

        // Find a match then export with Cv25519 subkey & expiration date
        JsonDocument start = await harness.SendAsync("4", "startSearch", new { targetInput = "0" });
        Assert.True(start.RootElement.GetProperty("ok").GetBoolean());
        JsonDocument hitEvt = await harness.WaitForEventAsync("matchFound", TimeSpan.FromSeconds(15));
        string recordId = hitEvt.RootElement.GetProperty("payload").GetProperty("id").GetString()!;

        string privPath = Path.Combine(temp.Path, "sub.secret.asc");
        string pubPath = Path.Combine(temp.Path, "sub.public.asc");
        long expUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 365L * 86_400L;
        JsonDocument exp = await harness.SendAsync("5", "exportMatch", new
        {
            recordId,
            uid = "RPC Subkey User",
            email = "rpc@example.com",
            passphrase = "rpc-strong-passphrase",
            privatePath = privPath,
            publicPath = pubPath,
            includeEncryptionSubkey = true,
            expiresAtUnix = expUnix
        });
        Assert.True(exp.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(File.Exists(privPath));
        Assert.True(File.Exists(pubPath));

        await harness.SendAsync("6", "shutdown");
        await harness.WaitExitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task ApplySettingsSupportsMultiTargetAndAnywhereInKeyIdSliding()
    {
        using var temp = new TempDirectory();
        var secrets = new InMemorySecretStore();
        var backend = new DeterministicHitBackend(matchOnFirstBatch: false);

        await using var session = new HostSession(backend, temp.Path, secrets);
        await using var harness = new ServerHarness(session);

        await harness.SendAsync("1", "unlockAutomatic");
        JsonDocument setMulti = await harness.SendAsync("2", "applySettings", new
        {
            targetInput = "DEADBEEF,CAFEBABE",
            matchAnywhereInKeyId = true,
            hasCompletedSetup = true
        });
        Assert.True(setMulti.RootElement.GetProperty("ok").GetBoolean());
        JsonElement settings = setMulti.RootElement.GetProperty("result").GetProperty("settings");
        Assert.Equal("~DEADBEEF,CAFEBABE", settings.GetProperty("targetInput").GetString());
        Assert.True(settings.GetProperty("matchAnywhereInKeyId").GetBoolean());
        Assert.Equal(18, settings.GetProperty("effectiveRuleCount").GetInt32());

        JsonDocument disableSlide = await harness.SendAsync("3", "applySettings", new
        {
            matchAnywhereInKeyId = false
        });
        Assert.True(disableSlide.RootElement.GetProperty("ok").GetBoolean());
        JsonElement updated = disableSlide.RootElement.GetProperty("result").GetProperty("settings");
        Assert.Equal("DEADBEEF,CAFEBABE", updated.GetProperty("targetInput").GetString());
        Assert.False(updated.GetProperty("matchAnywhereInKeyId").GetBoolean());
        Assert.Equal(2, updated.GetProperty("effectiveRuleCount").GetInt32());

        await harness.SendAsync("4", "shutdown");
        await harness.WaitExitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task ApplySettingsHotUpdatesTargetAndTimestampRangeByStoppingRunningSearchFirst()
    {
        using var temp = new TempDirectory();
        var secrets = new InMemorySecretStore();
        var backend = new DeterministicHitBackend(matchOnFirstBatch: false);
        var options = new CoordinatorOptions
        {
            FullCalibrationDuration = TimeSpan.FromSeconds(5),
            TelemetryInterval = TimeSpan.FromMilliseconds(50)
        };

        await using var session = new HostSession(backend, temp.Path, secrets, options);
        await using var harness = new ServerHarness(session);

        await harness.SendAsync("1", "unlockAutomatic");
        await harness.SendAsync("2", "applySettings", new { targetInput = "DEADBEEF", hasCompletedSetup = true });
        JsonDocument started = await harness.SendAsync("3", "startSearch", new { targetInput = "DEADBEEF" });
        Assert.True(started.RootElement.GetProperty("ok").GetBoolean());
        string activeState = started.RootElement.GetProperty("result").GetProperty("telemetry").GetProperty("state").GetString()!;
        Assert.True(activeState is "Running" or "Calibrating");

        JsonDocument hotTarget = await harness.SendAsync("4", "applySettings", new
        {
            targetInput = "CAFEBABE,11451419",
            matchAnywhereInKeyId = true
        });
        Assert.True(hotTarget.RootElement.GetProperty("ok").GetBoolean());
        JsonElement hotResult = hotTarget.RootElement.GetProperty("result");
        Assert.Equal("Idle", hotResult.GetProperty("telemetry").GetProperty("state").GetString());
        Assert.Equal("~CAFEBABE,11451419", hotResult.GetProperty("settings").GetProperty("targetInput").GetString());

        JsonDocument restarted = await harness.SendAsync("5", "startSearch", new { targetInput = "~CAFEBABE,11451419" });
        Assert.True(restarted.RootElement.GetProperty("ok").GetBoolean());

        JsonDocument hotRange = await harness.SendAsync("6", "applySettings", new
        {
            minCreationTimestamp = 1_650_000_000u,
            maxCreationTimestamp = 1_660_000_000u
        });
        Assert.True(hotRange.RootElement.GetProperty("ok").GetBoolean());
        JsonElement rangeResult = hotRange.RootElement.GetProperty("result");
        Assert.Equal("Idle", rangeResult.GetProperty("telemetry").GetProperty("state").GetString());
        Assert.Equal(1_650_000_000u, rangeResult.GetProperty("settings").GetProperty("minCreationTimestamp").GetUInt32());

        await harness.SendAsync("7", "shutdown");
        await harness.WaitExitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task MalformedJsonAndUnknownMethodReturnStructuredErrorsWithoutCrashing()
    {
        using var temp = new TempDirectory();
        var backend = new DeterministicHitBackend(matchOnFirstBatch: false);
        await using var session = new HostSession(backend, temp.Path);
        await using var harness = new ServerHarness(session);

        await harness.SendRawAsync("{broken-json");
        JsonDocument parseErr = await harness.ReadNextResponseAsync(TimeSpan.FromSeconds(15));
        Assert.False(parseErr.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("invalid_request", parseErr.RootElement.GetProperty("errorCode").GetString());

        JsonDocument unknown = await harness.SendAsync("42", "noSuchMethod");
        Assert.False(unknown.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("unknown_method", unknown.RootElement.GetProperty("errorCode").GetString());

        JsonDocument stillAlive = await harness.SendAsync("43", "getStatus");
        Assert.True(stillAlive.RootElement.GetProperty("ok").GetBoolean());
        await harness.SendAsync("44", "shutdown");
        await harness.WaitExitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task StructureModeExtendedPredicatesAndMilestonesRoundTripSafely()
    {
        using var temp = new TempDirectory();
        var secrets = new InMemorySecretStore();
        var backend = new DeterministicHitBackend(matchOnFirstBatch: false);

        // Pre-seed two milestones into milestones.vault.json before opening HostSession.
        byte[] seed = Enumerable.Repeat((byte)0x42, 32).ToArray();
        byte[] pub = Ed25519KeyGenerator.DerivePublicKey(seed);
        const uint ts = 1_700_000_077u;
        string fp = OpenPgpV4Packet.ComputeFingerprint(pub, ts);
        string m1Id;
        using (var protector = PasswordSeedProtector.Open(temp.Path, "host-pass".AsSpan()))
        {
            var mStore = new VaultStore(temp.Path, protector).CreateMilestoneStore();
            MilestoneKeyRecord rec1 = mStore.TrySaveBetterMilestone(
                seed, pub, ts, fp, "****AB1234567890", 10, 12, "****AB1234567890", "TestGpu")!;
            m1Id = rec1.Id;
        }

        await using var session = new HostSession(backend, temp.Path, secrets);
        await using var harness = new ServerHarness(session);

        JsonDocument unlocked = await harness.SendAsync("1", "unlockPassword", new { password = "host-pass" });
        Assert.True(unlocked.RootElement.GetProperty("ok").GetBoolean());

        // Apply extended twin + charclass target with Ladder enabled
        JsonDocument extSettings = await harness.SendAsync("2", "applySettings", new
        {
            targetInput = "[0-9]{4}",
            structureMode = "twin",
            enableProgressiveLadder = true,
            hasCompletedSetup = true
        });
        Assert.True(extSettings.RootElement.GetProperty("ok").GetBoolean());
        JsonElement s1 = extSettings.RootElement.GetProperty("result").GetProperty("settings");
        Assert.True(s1.GetProperty("enableProgressiveLadder").GetBoolean());
        Assert.Equal("Twin", s1.GetProperty("structureMode").GetString());
        Assert.True(s1.GetProperty("hasExtendedPredicates").GetBoolean());
        Assert.False(s1.GetProperty("isLadderEligible").GetBoolean());

        // Switch to contiguous 12-hex suffix target -> ladder eligible + activeBestMilestone populated
        JsonDocument ladderSettings = await harness.SendAsync("3", "applySettings", new
        {
            targetInput = "AB1234567890",
            structureMode = "none",
            enableProgressiveLadder = true
        });
        Assert.True(ladderSettings.RootElement.GetProperty("ok").GetBoolean());
        JsonElement r3 = ladderSettings.RootElement.GetProperty("result");
        Assert.True(r3.GetProperty("settings").GetProperty("isLadderEligible").GetBoolean());
        Assert.True(r3.GetProperty("telemetry").GetProperty("isLadderActiveForPattern").GetBoolean());
        Assert.Equal(m1Id, r3.GetProperty("telemetry").GetProperty("activeBestMilestone").GetProperty("id").GetString());
        JsonElement milestones = r3.GetProperty("milestones");
        Assert.Equal(1, milestones.GetArrayLength());
        Assert.DoesNotContain("protectedPrivateSeed", milestones.GetRawText(), StringComparison.OrdinalIgnoreCase);

        // Export milestone via exportMatch
        string privOut = Path.Combine(temp.Path, "milestone.sec.asc");
        string pubOut = Path.Combine(temp.Path, "milestone.pub.asc");
        JsonDocument exported = await harness.SendAsync("4", "exportMatch", new
        {
            recordId = m1Id,
            uid = "Milestone Host",
            email = "mh@example.com",
            passphrase = "export-secret-passphrase",
            privatePath = privOut,
            publicPath = pubOut
        });
        Assert.True(exported.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("BEGIN PGP PRIVATE KEY BLOCK", File.ReadAllText(privOut));

        // Delete milestone and clear milestones
        JsonDocument del = await harness.SendAsync("5", "deleteMilestone", new { recordId = m1Id });
        Assert.True(del.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(del.RootElement.GetProperty("result").GetProperty("deleted").GetBoolean());
        Assert.Equal(0, del.RootElement.GetProperty("result").GetProperty("status").GetProperty("milestones").GetArrayLength());

        JsonDocument clr = await harness.SendAsync("6", "clearMilestones");
        Assert.True(clr.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(0, clr.RootElement.GetProperty("result").GetProperty("removed").GetInt32());

        await harness.SendAsync("7", "shutdown");
        await harness.WaitExitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task CheckForUpdatesAndStartupPreferenceRoundTripSafely()
    {
        using var temp = new TempDirectory();
        var secrets = new InMemorySecretStore();
        var backend = new DeterministicHitBackend(matchOnFirstBatch: false);
        using var httpHandler = new StubHttpHandler(_ =>
        {
            var resp = new HttpResponseMessage(System.Net.HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://github.com/Evanlau1798/PGPMint/releases/tag/v9.9.9");
            return resp;
        });
        var checker = new PGPMint.Core.Updates.ReleaseUpdateChecker(httpHandler);

        await using var session = new HostSession(backend, temp.Path, secrets, updateChecker: checker);
        await using var harness = new ServerHarness(session);

        // checkForUpdates works even before vault unlock
        JsonDocument check = await harness.SendAsync("1", "checkForUpdates", new { currentVersion = "1.4.1" });
        Assert.True(check.RootElement.GetProperty("ok").GetBoolean());
        JsonElement checkRes = check.RootElement.GetProperty("result");
        Assert.Equal("UpdateAvailable", checkRes.GetProperty("status").GetString());
        Assert.Equal("1.4.1", checkRes.GetProperty("currentVersion").GetString());
        Assert.Equal("9.9.9", checkRes.GetProperty("latestVersion").GetString());
        Assert.Equal("https://github.com/Evanlau1798/PGPMint/releases/tag/v9.9.9", checkRes.GetProperty("releaseUrl").GetString());

        JsonDocument unlocked = await harness.SendAsync("2", "unlockPassword", new { password = "host-pass" });
        Assert.True(unlocked.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(unlocked.RootElement.GetProperty("result").GetProperty("settings").GetProperty("checkForUpdatesOnStartup").GetBoolean());

        JsonDocument disabled = await harness.SendAsync("3", "applySettings", new { checkForUpdatesOnStartup = false });
        Assert.True(disabled.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(disabled.RootElement.GetProperty("result").GetProperty("settings").GetProperty("checkForUpdatesOnStartup").GetBoolean());

        await harness.SendAsync("4", "shutdown");
        await harness.WaitExitAsync(TimeSpan.FromSeconds(15));
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class InMemorySecretStore : IVaultSecretStore
    {
        private readonly Dictionary<string, string> _items = new(StringComparer.Ordinal);
        public string Kind => "test-keychain";
        public char[]? Read(string account) => _items.TryGetValue(account, out string? v) ? v.ToCharArray() : null;
        public void Create(string account, ReadOnlySpan<char> secret) => _items[account] = new string(secret);
        public void Delete(string account) => _items.Remove(account);
    }

    private sealed class DeterministicHitBackend(bool matchOnFirstBatch) : IGpuBackend
    {
        private static readonly GpuDeviceInfo FakeGpu = new(
            "vulkan:fake-0", 1, "Fake Test GPU", 0x10DE, 1, 0, 0, 8UL << 30, "1.0", true, "Vulkan", "vulkan-test-v1");

        public IReadOnlyList<GpuDeviceInfo> EnumerateHardwareGpus() => [FakeGpu];
        public IGpuSearchDevice CreateDevice(GpuDeviceInfo deviceInfo) => new FakeDevice(deviceInfo, matchOnFirstBatch);

        private sealed class FakeDevice(GpuDeviceInfo info, bool matchOnFirstBatch) : IGpuSearchDevice
        {
            private bool _matched;
            public GpuDeviceInfo Info => info;
            public int KeysPerBatch => 4;
            public long MaxCandidatesPerBatch => 4096;
            public string KernelVersion => info.KernelVersion;

            public IReadOnlyList<uint>[] ScanGroup(IReadOnlyList<byte[]> publicKeys, uint startTimestamp, uint timestampCount, KeyIdPattern pattern, int capacity = 1024)
            {
                IReadOnlyList<uint>[] hits = Enumerable.Repeat<IReadOnlyList<uint>>(Array.Empty<uint>(), publicKeys.Count).ToArray();
                if (matchOnFirstBatch && !_matched && publicKeys.Count > 0)
                {
                    uint limit = Math.Min(timestampCount, 2048u);
                    for (uint i = 0; i < limit; i++)
                    {
                        uint ts = startTimestamp + i;
                        ulong keyId = OpenPgpV4Packet.ComputeKeyIdUInt64(publicKeys[0], ts);
                        if (pattern.Matches(keyId))
                        {
                            hits[0] = [ts];
                            _matched = true;
                            break;
                        }
                    }
                }
                else
                {
                    Thread.Sleep(15);
                }
                return hits;
            }

            public SearchBatchResult ScanBatch(
                IReadOnlyList<byte[]> publicKeys, uint startTimestamp, uint timestampCount, KeyIdPattern pattern,
                int capacity = 1024, SearchResultMode resultMode = SearchResultMode.EnumerateAll, CancellationToken cancellationToken = default)
            {
                if (cancellationToken.IsCancellationRequested)
                    return new SearchBatchResult(Enumerable.Repeat<IReadOnlyList<uint>>(Array.Empty<uint>(), publicKeys.Count).ToArray(), 0, 0) { WasCancelled = true };
                IReadOnlyList<uint>[] hits = ScanGroup(publicKeys, startTimestamp, timestampCount, pattern, capacity);
                long count = (long)publicKeys.Count * timestampCount;
                return new SearchBatchResult(hits, count, count);
            }

            public void Dispose() { }
        }
    }

    private sealed class ServerHarness : IAsyncDisposable
    {
        private readonly BlockingCollection<string?> _inLines = new();
        private readonly BlockingCollection<string> _outLines = new();
        private readonly Task _serverTask;
        private readonly Queue<JsonDocument> _pendingResponses = new();
        private readonly Queue<JsonDocument> _pendingEvents = new();

        public ServerHarness(HostSession session)
        {
            var reader = new QueueTextReader(_inLines);
            var writer = new QueueTextWriter(_outLines);
            var server = new HostServer(session, reader, writer);
            _serverTask = Task.Run(() => server.RunAsync());
        }

        public Task SendRawAsync(string line)
        {
            _inLines.Add(line);
            return Task.CompletedTask;
        }

        public async Task<JsonDocument> SendAsync(string id, string method, object? payload = null)
        {
            string json = payload is null
                ? JsonSerializer.Serialize(new { id, method })
                : JsonSerializer.Serialize(new { id, method, @params = payload });
            _inLines.Add(json);
            while (true)
            {
                JsonDocument doc = await ReadNextResponseAsync(TimeSpan.FromSeconds(20));
                if (doc.RootElement.TryGetProperty("id", out JsonElement idProp) && idProp.GetString() == id)
                    return doc;
            }
        }

        public Task<JsonDocument> ReadNextResponseAsync(TimeSpan timeout) =>
            Task.Run(() =>
            {
                if (_pendingResponses.Count > 0) return _pendingResponses.Dequeue();
                DateTime deadline = DateTime.UtcNow + timeout;
                while (DateTime.UtcNow < deadline)
                {
                    if (_outLines.TryTake(out string? line, TimeSpan.FromMilliseconds(50)) && line is not null)
                    {
                        var doc = JsonDocument.Parse(line);
                        if (doc.RootElement.GetProperty("type").GetString() == "response") return doc;
                        _pendingEvents.Enqueue(doc);
                    }
                }
                throw new TimeoutException("Timed out waiting for host response.");
            });

        public Task<JsonDocument> WaitForEventAsync(string eventName, TimeSpan timeout) =>
            Task.Run(() =>
            {
                while (_pendingEvents.Count > 0)
                {
                    JsonDocument queued = _pendingEvents.Dequeue();
                    if (queued.RootElement.GetProperty("event").GetString() == eventName) return queued;
                }
                DateTime deadline = DateTime.UtcNow + timeout;
                while (DateTime.UtcNow < deadline)
                {
                    if (_outLines.TryTake(out string? line, TimeSpan.FromMilliseconds(50)) && line is not null)
                    {
                        var doc = JsonDocument.Parse(line);
                        if (doc.RootElement.GetProperty("type").GetString() == "event")
                        {
                            if (doc.RootElement.GetProperty("event").GetString() == eventName) return doc;
                        }
                        else
                        {
                            _pendingResponses.Enqueue(doc);
                        }
                    }
                }
                throw new TimeoutException($"Timed out waiting for event '{eventName}'.");
            });

        public void CloseInput() => _inLines.CompleteAdding();

        public async Task WaitExitAsync(TimeSpan timeout) => await _serverTask.WaitAsync(timeout);

        public async ValueTask DisposeAsync()
        {
            if (!_inLines.IsAddingCompleted) _inLines.CompleteAdding();
            try { await _serverTask.WaitAsync(TimeSpan.FromSeconds(15)); } catch { }
            _inLines.Dispose();
            _outLines.Dispose();
        }
    }

    private sealed class QueueTextReader(BlockingCollection<string?> lines) : TextReader
    {
        public override string? ReadLine() => lines.TryTake(out string? line, Timeout.Infinite) ? line : null;
        public override Task<string?> ReadLineAsync() => Task.Run(ReadLine);
        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            new(Task.Run(() => lines.TryTake(out string? line, Timeout.Infinite, cancellationToken) ? line : null, cancellationToken));
    }

    private sealed class QueueTextWriter(BlockingCollection<string> lines) : TextWriter
    {
        private readonly StringBuilder _buffer = new();
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value)
        {
            if (value == '\n') { lines.Add(_buffer.ToString().TrimEnd('\r')); _buffer.Clear(); }
            else _buffer.Append(value);
        }
        public override void WriteLine(string? value) => lines.Add(value ?? string.Empty);
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PGPMint-HostTest-" + Guid.NewGuid().ToString("N"));
        public TempDirectory() => PrivateFileSystem.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch { } }
    }
}
