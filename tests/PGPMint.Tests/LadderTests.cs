using System.Security.Cryptography;
using PGPMint.Core.Crypto;
using PGPMint.Core.Search;
using PGPMint.Core.Storage;
using Xunit;

namespace PGPMint.Tests;

public sealed class LadderTests : IDisposable
{
    private readonly string _tempDir;
    private readonly PasswordSeedProtector _protector;

    public LadderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "pgpmint-ladder-tests-" + Guid.NewGuid().ToString("N"));
        PrivateFileSystem.CreateDirectory(_tempDir);
        _protector = PasswordSeedProtector.Open(_tempDir, "test-passphrase-123".AsSpan());
    }

    public void Dispose()
    {
        _protector.Dispose();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void LadderEvaluatorEnforcesCtzContiguousSuffixScoringAndEligibilityBoundaries()
    {
        // Eligible contiguous >=10 hex suffixes
        Assert.True(LadderEvaluator.IsEligible(KeyIdPattern.Parse("DEADBEEFCAFEBABE")));
        Assert.True(LadderEvaluator.IsEligible(KeyIdPattern.Parse("12CAFEBABE")));
        Assert.True(LadderEvaluator.IsEligible(KeyIdPattern.Parse("AA1122334455,BBCC1122334455")));

        // Ineligible patterns
        Assert.False(LadderEvaluator.IsEligible(KeyIdPattern.Parse("1CAFEBABE")));          // 9 hex < 10
        Assert.False(LadderEvaluator.IsEligible(KeyIdPattern.Parse("DEADBEEF********")));   // prefix (MaskLow == 0)
        Assert.False(LadderEvaluator.IsEligible(KeyIdPattern.Parse("A*34567890")));         // wildcard hole in H3
        Assert.False(LadderEvaluator.IsEligible(KeyIdPattern.Parse("~12CAFEBABE")));        // sliding
        Assert.False(LadderEvaluator.IsEligible(KeyIdPattern.Parse("[0-9]{10}")));          // extended predicate
        Assert.False(LadderEvaluator.IsEligible(KeyIdPattern.Parse("twin:CAFEBABE")));      // symmetry predicate

        // Verify ctz counterexample:
        // Target = DEADBEEFCAFEBABE (16 hex)
        KeyIdPattern target16 = KeyIdPattern.Parse("DEADBEEFCAFEBABE");
        Assert.Equal(8, LadderEvaluator.EvaluateContiguousSuffixScore(0xDE123456_CAFEBABEul, target16, out _, out int len1));
        Assert.Equal(16, len1);
        Assert.Equal(12, LadderEvaluator.EvaluateContiguousSuffixScore(0x1234BEEF_CAFEBABEul, target16, out _, out _));
        Assert.Equal(15, LadderEvaluator.EvaluateContiguousSuffixScore(0x0EADBEEF_CAFEBABEul, target16, out _, out _));
        Assert.Equal(16, LadderEvaluator.EvaluateContiguousSuffixScore(0xDEADBEEF_CAFEBABEul, target16, out _, out _));

        // Non-matching H4 gives 0
        Assert.Equal(0, LadderEvaluator.EvaluateContiguousSuffixScore(0xDEADBEEF_CAFEBAB0ul, target16, out _, out _));

        // Prefilter strips H3 and deduplicates H4
        KeyIdPattern pre = LadderEvaluator.BuildPrefilterPattern(KeyIdPattern.Parse("AA1122334455,BBCC1122334455"));
        Assert.Equal(1, pre.EffectiveRuleCount);
        Assert.Equal(0xFFFFFFFFu, pre.MaskLow);
        Assert.Equal(0x22334455u, pre.TargetLow);
        Assert.Equal(0u, pre.MaskHigh);
    }

    [Fact]
    public void MilestoneVaultEnforcesBestSoFarSameSeedDedupAndOpenPgpExport()
    {
        var milestoneStore = new MilestoneVaultStore(_tempDir, _protector);
        byte[] seed1 = Enumerable.Repeat((byte)0x11, 32).ToArray();
        byte[] pub1 = Ed25519KeyGenerator.DerivePublicKey(seed1);
        uint ts1 = 1_700_000_001u;
        string fp1 = OpenPgpV4Packet.ComputeFingerprint(pub1, ts1);
        const string targetMask = "****DEADBEEFCAFE";

        // Save initial 9-hex milestone
        MilestoneKeyRecord? m9 = milestoneStore.TrySaveBetterMilestone(
            seed1, pub1, ts1, fp1, targetMask, 9, 12, targetMask, "TestGPU");
        Assert.NotNull(m9);
        Assert.Single(milestoneStore.LoadMilestones());

        // Equal or lower score must be rejected without modifying store
        Assert.Null(milestoneStore.TrySaveBetterMilestone(
            seed1, pub1, ts1 + 1, OpenPgpV4Packet.ComputeFingerprint(pub1, ts1 + 1),
            targetMask, 9, 12, targetMask, "TestGPU"));
        Assert.Single(milestoneStore.LoadMilestones());

        // Strictly better 11-hex milestone replaces old best-so-far
        MilestoneKeyRecord? m11 = milestoneStore.TrySaveBetterMilestone(
            seed1, pub1, ts1 + 2, OpenPgpV4Packet.ComputeFingerprint(pub1, ts1 + 2),
            targetMask, 11, 12, targetMask, "TestGPU");
        Assert.NotNull(m11);
        IReadOnlyList<MilestoneKeyRecord> all = milestoneStore.LoadMilestones();
        Assert.Single(all);
        Assert.Equal(11, all[0].MatchedHexLength);

        // Verify milestone seed decrypts and exports valid OpenPGP keypair
        byte[] decrypted = milestoneStore.DecryptPrivateSeed(all[0]);
        try
        {
            Assert.Equal(seed1, decrypted);
            OpenPgpExportResult exported = OpenPgpArmorExporter.ExportKeyPair(new OpenPgpExportRequest(
                PrivateSeed: decrypted,
                PublicKey: Convert.FromHexString(all[0].PublicKeyHex),
                CreationTimestamp: all[0].CreationTimestamp,
                UserName: "Milestone User",
                UserEmail: "milestone@example.com",
                Passphrase: "export-pass"));
            Assert.Equal(all[0].Fingerprint, exported.Fingerprint);
            Assert.Contains("BEGIN PGP PRIVATE KEY BLOCK", exported.PrivateKeyArmor, StringComparison.Ordinal);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decrypted);
        }

        // Remove by public key (simulating final hit cleanup)
        Assert.Equal(1, milestoneStore.RemoveByPublicKeyHex(Convert.ToHexString(pub1)));
        Assert.Empty(milestoneStore.LoadMilestones());
    }

    [Fact]
    public async Task CoordinatorDispatchesH4PrefilterInEnumerateAllModeWhenLadderEnabled()
    {
        var stateStore = new AppStateStore(_tempDir);
        var vaultStore = new VaultStore(_tempDir, _protector);
        var gpuInfo = new GpuDeviceInfo("fake-gpu-0", 0, "FakeRTX", 0x10DE, 1, 0, 0, 8UL << 30, "1.0", true, "OpenCL", "fake-v1");
        var seenModes = new List<SearchResultMode>();
        var seenPatterns = new List<string>();
        var firstBatchSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var fakeBackend = new FakeLadderGpuBackend(gpuInfo, (pubKeys, first, count, pat, mode) =>
        {
            lock (seenModes)
            {
                seenModes.Add(mode);
                seenPatterns.Add(pat.CanonicalMask);
                if (seenModes.Count >= 1)
                {
                    firstBatchSeen.TrySetResult();
                }
            }
            var hits = new IReadOnlyList<uint>[4] { [], [], [], [] };
            return new SearchBatchResult(hits, (long)count * 4, (long)count * 4);
        });

        CoordinatorTelemetry? latestTelemetry = null;
        using var coord = new MultiGpuCoordinator(fakeBackend, stateStore, vaultStore,
            new CoordinatorOptions { FullCalibrationDuration = TimeSpan.FromMilliseconds(30) });
        coord.TelemetryUpdated += (_, t) => latestTelemetry = t;
        coord.Initialize();
        coord.SetEnableProgressiveLadder(true);
        coord.SetAutoPauseOnHit(true);
        Assert.True(coord.EnableProgressiveLadder);

        var pattern = KeyIdPattern.Parse("AB1234567890", matchAnywhere: false);
        Assert.True(LadderEvaluator.IsEligible(pattern));

        await coord.StartSearchAsync(pattern);
        await firstBatchSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        CoordinatorTelemetry telemetry = latestTelemetry ?? coord.LatestTelemetry;
        await coord.StopAsync();

        Assert.True(telemetry.IsLadderEnabled);
        Assert.True(telemetry.IsLadderActiveForPattern);
        Assert.NotEmpty(seenModes);
        Assert.All(seenModes, m => Assert.Equal(SearchResultMode.EnumerateAll, m));
        Assert.All(seenPatterns, p => Assert.Equal("********34567890", p));
    }

    [Fact]
    public void HandleLadderPrehitsProcessesFullBatchPreservesBestMilestoneAndAutoPausesOnlyOnFinalHit()
    {
        var stateStore = new AppStateStore(_tempDir);
        var vaultStore = new VaultStore(_tempDir, _protector);
        using var coord = new MultiGpuCoordinator(
            new FakeLadderGpuBackend(new GpuDeviceInfo("fake-0", 0, "Fake", 1, 1, 0, 0, 8UL << 30, "1", true, "OpenCL", "v1"), null),
            stateStore,
            vaultStore);
        coord.Initialize();
        coord.SetEnableProgressiveLadder(true);
        coord.SetAutoPauseOnHit(true);

        var milestoneEvents = new List<MilestoneKeyRecord>();
        var matchEvents = new List<MatchedKeyRecord>();
        coord.MilestoneFound += (_, m) => milestoneEvents.Add(m);
        coord.MatchFound += (_, m) => matchEvents.Add(m);

        // Create 4 real Ed25519 keypairs with deterministic timestamps
        Ed25519KeyPair[] keys = Enumerable.Range(0, 4).Select(_ => Ed25519KeyGenerator.Generate()).ToArray();
        const uint ts0 = 1_700_000_010u; // will be 10-hex milestone (on a 12-hex multi-rule target)
        const uint ts1 = 1_700_000_020u; // will be 11-hex milestone (same batch, later timestamp!)
        const uint ts2 = 1_700_000_030u; // will be final 12-hex match (lane 2, AFTER lane 0 & 1!)

        string hex0 = OpenPgpV4Packet.ComputeKeyIdUInt64(keys[0].PublicKey, ts0).ToString("X16");
        string hex1 = OpenPgpV4Packet.ComputeKeyIdUInt64(keys[1].PublicKey, ts1).ToString("X16");
        string hex2 = OpenPgpV4Packet.ComputeKeyIdUInt64(keys[2].PublicKey, ts2).ToString("X16");

        // Build 3-rule 12-hex target:
        //   Rule 0: differ at pos 5 (keeps pos 6..15 = 10 contiguous trailing hex of key0!)
        //   Rule 1: differ at pos 4 (keeps pos 5..15 = 11 contiguous trailing hex of key1!)
        //   Rule 2: exact 12-hex suffix of key2 (full 12-hex match!)
        char FlipHex(char c) => c == 'F' ? 'E' : 'F';
        string rule0 = $"{hex0[4]}{FlipHex(hex0[5])}{hex0[6..]}";
        string rule1 = $"{FlipHex(hex1[4])}{hex1[5..]}";
        string rule2 = hex2[4..];

        KeyIdPattern targetPattern = KeyIdPattern.Parse($"{rule0},{rule1},{rule2}");
        Assert.True(LadderEvaluator.IsEligible(targetPattern));
        coord.SetTargetPattern(targetPattern);

        var devInfo = new GpuDeviceInfo("fake-0", 0, "FakeGPU", 1, 1, 0, 0, 8UL << 30, "1.0", true, "OpenCL", "v1");

        // Phase A: Batch with only milestones (ts0=10 hex, ts1=11 hex). Must NOT retire or trigger AutoPause, must store single best 11-hex milestone!
        IReadOnlyList<uint>[] milestoneBatch = [[ts0], [ts1], [], []];
        bool retiredA = coord.InvokeHandleLadderPrehitsForTest(devInfo, keys, milestoneBatch, targetPattern);
        Assert.False(retiredA);
        Assert.Empty(matchEvents);
        Assert.Empty(vaultStore.LoadMatches());
        Assert.Single(milestoneEvents);
        Assert.Equal(11, milestoneEvents[0].MatchedHexLength);
        Assert.Equal(11, coord.LoadMilestones().Single().MatchedHexLength);
        Assert.Equal(hex1, coord.LoadMilestones().Single().KeyId);

        // Phase B: Batch with BOTH another 10-hex candidate on lane 0 AND final 12-hex match on lane 2 using SAME keys[1] vs keys[2]
        // First also test same-seed cleanup: if keys[1] @ ts_final achieves final match, its prior 11-hex milestone must be deleted!
        string ruleWinLane1 = hex1[4..];
        KeyIdPattern targetWin1 = KeyIdPattern.Parse($"{rule0},{ruleWinLane1}");
        coord.SetTargetPattern(targetWin1);
        IReadOnlyList<uint>[] finalBatch = [[ts0], [ts1], [], []];
        bool retiredB = coord.InvokeHandleLadderPrehitsForTest(devInfo, keys, finalBatch, targetWin1);
        Assert.True(retiredB);
        Assert.Single(matchEvents);
        Assert.Single(vaultStore.LoadMatches());
        Assert.Equal(hex1, matchEvents[0].KeyId);
        // Same-seed milestone for keys[1] must have been automatically removed upon real final hit!
        Assert.DoesNotContain(coord.LoadMilestones(), m => string.Equals(m.PublicKeyHex, Convert.ToHexString(keys[1].PublicKey), StringComparison.OrdinalIgnoreCase));
    }

    private sealed class FakeLadderGpuBackend(
        GpuDeviceInfo info,
        Func<IReadOnlyList<byte[]>, uint, uint, KeyIdPattern, SearchResultMode, SearchBatchResult>? onScan) : IGpuBackend
    {
        public IReadOnlyList<GpuDeviceInfo> EnumerateHardwareGpus() => [info];
        public IGpuSearchDevice CreateDevice(GpuDeviceInfo deviceInfo) => new FakeDevice(deviceInfo, onScan);

        private sealed class FakeDevice(
            GpuDeviceInfo info,
            Func<IReadOnlyList<byte[]>, uint, uint, KeyIdPattern, SearchResultMode, SearchBatchResult>? onScan) : IGpuSearchDevice
        {
            public GpuDeviceInfo Info => info;
            public int KeysPerBatch => 4;
            public long MaxCandidatesPerBatch => 1L << 24;
            public string KernelVersion => info.KernelVersion;

            public IReadOnlyList<uint>[] ScanGroup(IReadOnlyList<byte[]> publicKeys, uint startTimestamp, uint timestampCount, KeyIdPattern pattern, int capacity = 1024) =>
                ScanBatch(publicKeys, startTimestamp, timestampCount, pattern, capacity).Hits;

            public SearchBatchResult ScanBatch(IReadOnlyList<byte[]> publicKeys, uint startTimestamp, uint timestampCount, KeyIdPattern pattern, int capacity = 1024, SearchResultMode resultMode = SearchResultMode.EnumerateAll, CancellationToken cancellationToken = default) =>
                onScan is not null
                    ? onScan(publicKeys, startTimestamp, timestampCount, pattern, resultMode)
                    : new SearchBatchResult(SearchBatchResult.EmptyHits(4), (long)timestampCount * 4, (long)timestampCount * 4);

            public void Dispose() { }
        }
    }
}
