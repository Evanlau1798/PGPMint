using PGPMint.Cli;
using Xunit;

namespace PGPMint.Cli.Tests;

public sealed class CommandLineTests
{
    [Theory]
    [InlineData("search --password secret")]
    [InlineData("search --seconds -1")]
    [InlineData("benchmark --mode unexpected")]
    [InlineData("verify --workgroup 63")]
    [InlineData("devices --backend unknown")]
    [InlineData("devices --json --json")]
    [InlineData("devices --pattern ABC")]
    public void InvalidOrSecretArgumentsAreRejected(string args) =>
        Assert.Throws<ArgumentException>(() => CommandLine.Parse(args.Split(' ')));

    [Fact]
    public void SearchAcceptsStdinPasswordWithoutPuttingSecretInArguments()
    {
        var options = CommandLine.Parse(["search", "--pattern", "BEEF", "--password-stdin", "--seconds", "3"]);
        Assert.Equal("search", options.Command);
        Assert.Equal("BEEF", options.Get("pattern"));
        Assert.True(options.Has("password-stdin"));
    }

    [Fact]
    public void DefaultPasswordVaultNeverSharesTheWindowsDpapiDirectory()
    {
        string expectedName = OperatingSystem.IsWindows() ? "PGPMint-Portable" : "PGPMint";
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), expectedName),
            Program.DataDirectory(CommandLine.Parse(["search", "--pattern", "A"])));
    }

    [Theory]
    [InlineData("search --pattern BEEF --tier unknown")]
    [InlineData("search --pattern BEEF --max-temp 64")]
    [InlineData("search --pattern BEEF --max-temp 91")]
    [InlineData("search --pattern BEEF --status-interval 0")]
    [InlineData("search --pattern BEEF --on-hit-exec ./does-not-exist.exe")]
    [InlineData("curve --settle-seconds 0")]
    [InlineData("curve --measure-seconds 0")]
    public void InvalidPhase1CliOptionsAreRejected(string args) =>
        Assert.Throws<ArgumentException>(() => CommandLine.Parse(args.Split(' ')));

    [Fact]
    public void SearchAndCurveAcceptPhase1Options()
    {
        var search = CommandLine.Parse([
            "search", "--pattern", "CAFE", "--tier", "Efficiency", "--max-temp", "80",
            "--keep-running", "--status-interval", "10", "--json"
        ]);
        Assert.Equal(PGPMint.Core.Search.PowerTier.Efficiency, CommandLine.ParseTier(search.Get("tier")));
        Assert.Equal(80, search.Number("max-temp", 0));
        Assert.True(search.Has("keep-running"));
        Assert.True(search.Has("json"));
        Assert.Equal(10, search.Number("status-interval", 5));

        var curve = CommandLine.Parse([
            "curve", "--pattern", "DEAD", "--settle-seconds", "2", "--measure-seconds", "4",
            "--out-csv", "out.csv", "--out-json", "out.json"
        ]);
        Assert.Equal("curve", curve.Command);
        Assert.Equal(2, curve.Number("settle-seconds", 3));
        Assert.Equal(4, curve.Number("measure-seconds", 5));
        Assert.Equal("out.csv", curve.Get("out-csv"));
        Assert.Equal("out.json", curve.Get("out-json"));
    }

    [Fact]
    public async Task HitHookRunnerExecutesCleanlyWithPublicMetadataEnvVarsAndZeroSecrets()
    {
        DateTimeOffset foundAt = DateTimeOffset.UtcNow;
        var match = new PGPMint.Core.Search.MatchedKeyRecord(
            Id: "id1",
            Fingerprint: "0123456789ABCDEF0123456789ABCDEFDEADBEEF",
            KeyId: "01234567DEADBEEF",
            CreationTimestamp: 1_700_000_000u,
            MatchedPattern: "***DEADBEEF",
            DeviceName: "Test GPU",
            FoundAtUtc: foundAt,
            PublicKeyHex: "00",
            ProtectedPrivateSeedBase64: "SECRET_SEED_DO_NOT_LEAK");

        System.Diagnostics.ProcessStartInfo psi = HitHookRunner.CreateStartInfo("git", match);
        Assert.False(psi.UseShellExecute);
        Assert.Equal(match.KeyId, psi.Environment["PGPMINT_KEY_ID"]);
        Assert.Equal(match.Fingerprint, psi.Environment["PGPMINT_FINGERPRINT"]);
        Assert.Equal(match.MatchedPattern, psi.Environment["PGPMINT_MASK"]);
        Assert.Equal(match.DeviceName, psi.Environment["PGPMINT_DEVICE"]);
        Assert.Equal(foundAt.ToString("O"), psi.Environment["PGPMINT_FOUND_AT_UTC"]);
        Assert.DoesNotContain(psi.Environment.Values, v => v is not null && v.Contains("SECRET_SEED_DO_NOT_LEAK", StringComparison.Ordinal));

        using var err = new StringWriter();
        int rc = await HitHookRunner.InvokeAsync("git", match, timeout: TimeSpan.FromSeconds(10), errorOutput: err);
        Assert.Equal(1, rc); // bare `git` prints usage and exits 1 across Windows/Linux/macOS
        Assert.Contains("Hook exited with code 1", err.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sync")]
    [InlineData("sync --export a --import b")]
    [InlineData("sync --export a --windows-dpapi --data-dir ./dir")]
    public void InvalidSyncArgumentsAreRejected(string args) =>
        Assert.Throws<ArgumentException>(() => CommandLine.Parse(args.Split(' ')));

    [Fact]
    public void SyncOptionsAndProgressRoundTripWorkEndToEnd()
    {
        var exp = CommandLine.Parse(["sync", "--export", "bundle.pgpmint-sync", "--progress-only", "--data-dir", "./a"]);
        Assert.Equal("sync", exp.Command);
        Assert.True(exp.Has("progress-only"));
        Assert.Equal("./a", exp.Get("data-dir"));

        var imp = CommandLine.Parse(["sync", "--import", "bundle.pgpmint-sync", "--windows-dpapi", "--password-stdin"]);
        Assert.True(imp.Has("windows-dpapi"));
        Assert.True(imp.Has("password-stdin"));

        string root = Path.Combine(Path.GetTempPath(), "PGPMint-CliSync-" + Guid.NewGuid().ToString("N"));
        string dirA = Path.Combine(root, "a");
        string dirB = Path.Combine(root, "b");
        string bundlePath = Path.Combine(root, "state.pgpmint-sync");
        try
        {
            var storeA = new PGPMint.Core.Storage.AppStateStore(dirA);
            storeA.Update(s =>
            {
                s.LastPatternMask = "****CAFE";
                s.TargetInput = "CAFE";
                s.ProgressLedger["session-1"] = 123_456;
                s.TotalCheckedCandidates = 123_456;
            });

            int rcExport = SyncCommand.Run(CommandLine.Parse(["sync", "--export", bundlePath, "--progress-only", "--data-dir", dirA]));
            Assert.Equal(0, rcExport);
            Assert.True(File.Exists(bundlePath));

            int rcImport = SyncCommand.Run(CommandLine.Parse(["sync", "--import", bundlePath, "--data-dir", dirB]));
            Assert.Equal(0, rcImport);

            var stateB = new PGPMint.Core.Storage.AppStateStore(dirB).Load();
            Assert.Equal(123_456UL, stateB.TotalCheckedCandidates);
            Assert.Equal("****CAFE", stateB.LastPatternMask);

            int rcReimport = SyncCommand.Run(CommandLine.Parse(["sync", "--import", bundlePath, "--data-dir", dirB]));
            Assert.Equal(0, rcReimport);
            Assert.Equal(123_456UL, new PGPMint.Core.Storage.AppStateStore(dirB).Load().TotalCheckedCandidates);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Phase3SearchTimestampRangeAndExportOptionsParseAndValidate()
    {
        var search = CommandLine.Parse([
            "search", "--pattern", "DEAD*BEEF", "--since", "2020-01-01", "--until", "2020-02-01"
        ]);
        Assert.Equal("2020-01-01", search.Get("since"));
        Assert.Equal("2020-02-01", search.Get("until"));

        var export = CommandLine.Parse([
            "export", "--key", "0123456789ABCDEF", "--name", "Alice", "--output", "./out",
            "--no-encrypt-subkey", "--expires", "365d"
        ]);
        Assert.True(export.Has("no-encrypt-subkey"));
        Assert.Equal("365d", export.Get("expires"));

        // Invalid range (< 7 days) & invalid expiration must be rejected
        Assert.Throws<ArgumentException>(() =>
            CommandLine.Parse(["search", "--pattern", "CAFE", "--since", "2020-01-01", "--until", "2020-01-03"]));
        Assert.Throws<ArgumentException>(() =>
            CommandLine.Parse(["export", "--key", "0123456789ABCDEF", "--name", "Alice", "--output", "./out", "--expires", "1999-01-01"]));
    }

    [Fact]
    public void SearchSupportsRepeatedPatternFlagsCommaSeparatedAndAnywhereSliding()
    {
        var repeated = CommandLine.Parse([
            "search", "--pattern", "DEADBEEF", "--pattern", "CAFEBABE", "--anywhere"
        ]);
        Assert.True(repeated.Has("anywhere"));
        var parsed = repeated.ParsePattern();
        Assert.True(parsed.MatchAnywhereInKeyId);
        Assert.Equal(18, parsed.EffectiveRuleCount); // 9 + 9 sliding positions in 16-hex Key ID
        Assert.Equal("~DEADBEEF,CAFEBABE", parsed.Suffix);

        var comma = CommandLine.Parse(["benchmark", "--pattern", "1145141919810", "--anywhere"]);
        var parsedComma = comma.ParsePattern();
        Assert.Equal(4, parsedComma.EffectiveRuleCount);
        Assert.True(parsedComma.MatchAnywhereInKeyId);
    }

    [Fact]
    public void StructureAndLadderOptionsParseValidateAndMilestoneExportWorks()
    {
        var twinSearch = CommandLine.Parse([
            "search", "--pattern", "[0-9]{8}", "--structure", "twin", "--ladder"
        ]);
        Assert.True(twinSearch.Has("ladder"));
        Assert.Equal(PGPMint.Core.Search.KeyIdStructureMode.Twin, CommandLine.ParseStructureMode(twinSearch.Get("structure")));
        PGPMint.Core.Search.KeyIdPattern parsedTwin = twinSearch.ParsePattern();
        Assert.Equal(PGPMint.Core.Search.KeyIdStructureMode.Twin, parsedTwin.PrimaryStructureMode);
        Assert.True(parsedTwin.HasExtendedPredicates);

        var palBench = CommandLine.Parse(["benchmark", "--pattern", "CAFEBABE", "--structure", "palindrome"]);
        Assert.Equal(PGPMint.Core.Search.KeyIdStructureMode.Palindrome, palBench.ParsePattern().PrimaryStructureMode);

        Assert.Throws<ArgumentException>(() =>
            CommandLine.Parse(["search", "--pattern", "CAFE", "--structure", "invalid-mode"]));

        // Verify ExportCommand can decrypt & export from milestones.vault.json when hits.vault.json has no matching record
        string root = Path.Combine(Path.GetTempPath(), "PGPMint-CliMilestoneExp-" + Guid.NewGuid().ToString("N"));
        string vaultDir = Path.Combine(root, "vault");
        string outDir = Path.Combine(root, "export");
        try
        {
            PGPMint.Core.Storage.PrivateFileSystem.CreateDirectory(vaultDir);
            byte[] seed = Enumerable.Repeat((byte)0x33, 32).ToArray();
            byte[] pub = PGPMint.Core.Crypto.Ed25519KeyGenerator.DerivePublicKey(seed);
            const uint ts = 1_700_000_050u;
            string fp = PGPMint.Core.Crypto.OpenPgpV4Packet.ComputeFingerprint(pub, ts);
            string keyId = fp[^16..];

            using (var protector = PGPMint.Core.Storage.PasswordSeedProtector.Open(vaultDir, "clipass".AsSpan()))
            {
                var vault = new PGPMint.Core.Storage.VaultStore(vaultDir, protector);
                var mStore = vault.CreateMilestoneStore();
                mStore.TrySaveBetterMilestone(seed, pub, ts, fp, "****DEADBEEFCAFE", 10, 12, "****DEADBEEFCAFE", "FakeGPU");
            }

            using (var inputReader = new StringReader("clipass\nexport-pass\n"))
            {
                int rc = ExportCommand.Run(CommandLine.Parse([
                    "export", "--key", keyId, "--name", "Milestone Cli", "--email", "m@example.com",
                    "--output", outDir, "--data-dir", vaultDir, "--password-stdin"
                ]), inputReader);
                Assert.Equal(0, rc);
            }

            Assert.True(File.Exists(Path.Combine(outDir, keyId + ".secret.asc")));
            Assert.True(File.Exists(Path.Combine(outDir, keyId + ".public.asc")));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MilestoneJsonEventUsesStandardEventPropertyName()
    {
        var evt = new CliMilestoneEvent(
            Event: "milestone",
            Id: "m-1",
            KeyId: "0011223344556677",
            Fingerprint: "0000000000000000000000000011223344556677",
            MatchedHexLength: 10,
            TargetHexLength: 12,
            TargetPatternMask: "****DEADBEEFCAFE",
            MatchedRuleMask: "****DEADBEEFCAFE",
            CreationTimestamp: 1_700_000_000u,
            DeviceName: "FakeGPU",
            FoundAtUtc: "2026-11-28T00:00:00Z");

        string json = System.Text.Json.JsonSerializer.Serialize(evt, CliJsonContext.Default.CliMilestoneEvent);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal("milestone", doc.RootElement.GetProperty("event").GetString());
        Assert.False(doc.RootElement.TryGetProperty("type", out _));
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("-v")]
    [InlineData("version")]
    public void VersionFlagsParseCleanly(string flag)
    {
        var parsed = CommandLine.Parse([flag]);
        Assert.Equal("version", parsed.Command);
        Assert.Empty(parsed.Options);
        Assert.True(PGPMint.Core.AppVersion.TryParseSemVer(PGPMint.Core.AppVersion.Current, out _));
    }

    [Theory]
    [InlineData("diag --cooldown-seconds 0")]
    [InlineData("diag --cooldown-temp 24")]
    [InlineData("diag --cooldown-temp 96")]
    [InlineData("diag --calibration-seconds 0")]
    [InlineData("diag --run-seconds 0")]
    [InlineData("diag --ab-seconds 0")]
    [InlineData("diag --password secret")]
    public void InvalidDiagOptionsAreRejected(string args) =>
        Assert.Throws<ArgumentException>(() => CommandLine.Parse(args.Split(' ')));

    [Fact]
    public void DiagOptionsParseAndResolveDesktopConfigReadOnly()
    {
        var parsed = CommandLine.Parse([
            "diag", "--use-desktop-config", "--cooldown-seconds", "20", "--cooldown-temp", "52",
            "--calibration-seconds", "15", "--run-seconds", "45", "--ab-seconds", "5",
            "--skip-ab", "--out-dir", "./diag-out"
        ]);
        Assert.Equal("diag", parsed.Command);
        Assert.True(parsed.Has("use-desktop-config"));
        Assert.True(parsed.Has("skip-ab"));
        Assert.Equal(20, parsed.Number("cooldown-seconds", 30));
        Assert.Equal(52, parsed.Number("cooldown-temp", 55));
        Assert.Equal(15, parsed.Number("calibration-seconds", 30));
        Assert.Equal(45, parsed.Number("run-seconds", 60));
        Assert.Equal(5, parsed.Number("ab-seconds", 7));
        Assert.Equal("./diag-out", parsed.Get("out-dir"));

        string root = Path.Combine(Path.GetTempPath(), "PGPMint-CliDiagCfg-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PGPMint.Core.Storage.AppStateStore(root);
            store.Update(s =>
            {
                s.TargetInput = "~1145141919810";
                s.EnableProgressiveLadder = true;
                s.MaxGpuTemperatureCelsius = 82;
            });
            DateTime beforeWrite = File.GetLastWriteTimeUtc(store.StateFilePath);

            DiagConfigSnapshot cfg = DiagCommand.ResolveConfig(parsed, root);
            Assert.True(cfg.LoadedFromDisk);
            Assert.True(cfg.Pattern.MatchAnywhereInKeyId);
            Assert.Equal(4, cfg.Pattern.EffectiveRuleCount);
            Assert.True(cfg.EnableLadder);
            Assert.Equal(82, cfg.MaxGpuTemperatureCelsius);
            Assert.Equal(beforeWrite, File.GetLastWriteTimeUtc(store.StateFilePath));

            var overridden = CommandLine.Parse(["diag", "--use-desktop-config", "--pattern", "DEADBEEF"]);
            DiagConfigSnapshot cfgOverride = DiagCommand.ResolveConfig(overridden, root);
            Assert.False(cfgOverride.Pattern.MatchAnywhereInKeyId);
            Assert.Equal("********DEADBEEF", cfgOverride.Pattern.CanonicalMask);
            Assert.Equal(82, cfgOverride.MaxGpuTemperatureCelsius);

            Assert.Equal("None", NvmlDiagProbe.FormatThrottleFlags(0UL));
            Assert.Equal("SwPowerCap|SwThermal", NvmlDiagProbe.FormatThrottleFlags(0x4UL | 0x20UL));
            Assert.Equal(3.0, DiagCommand.ComputeMedian([5.0, 1.0, 3.0]));
            Assert.Equal(95.0, DiagCommand.ComputePercentile(Enumerable.Range(1, 100).Select(x => (double)x).ToArray(), 0.95));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("curve --upload invalid")]
    [InlineData("curve --upload github --no-upload")]
    [InlineData("curve --stability-seconds 0")]
    public void InvalidSimplifiedCurveOptionsAreRejected(string args) =>
        Assert.Throws<ArgumentException>(() => CommandLine.Parse(args.Split(' ')));

    [Fact]
    public void SimplifiedCurveOptionsAndMultiGpuSelectorWork()
    {
        var bare = CommandLine.Parse(["curve"]);
        Assert.Equal("curve", bare.Command);
        Assert.False(bare.Has("no-upload"));

        var custom = CommandLine.Parse(["curve", "--device", "all", "--out", "r.json", "--upload", "anonymous", "--stability-seconds", "30"]);
        Assert.Equal("all", custom.Get("device"));
        Assert.Equal("r.json", custom.Get("out"));
        Assert.Equal("anonymous", custom.Get("upload"));
        Assert.Equal(30, custom.Number("stability-seconds", 60));

        var gpu1 = new PGPMint.Core.Search.GpuDeviceInfo("gpu-1", 1, "RTX 3090 #1", 0x10DE, 0x2204, 0, 0, 24UL << 30, "595", true, "Vulkan");
        var gpu2 = new PGPMint.Core.Search.GpuDeviceInfo("gpu-2", 2, "RTX 3090 #2", 0x10DE, 0x2204, 0, 0, 24UL << 30, "595", true, "Vulkan");

        // Single GPU auto-selects without prompting
        var single = CurveCommand.SelectTargetDevices([gpu1], null, isInteractive: false, new StringReader(""), new StringWriter());
        Assert.Single(single);
        Assert.Equal("gpu-1", single[0].DeviceKey);

        // Multi-GPU non-interactive without --device fails
        Assert.Throws<ArgumentException>(() =>
            CurveCommand.SelectTargetDevices([gpu1, gpu2], null, isInteractive: false, new StringReader(""), new StringWriter()));

        // Multi-GPU interactive choice 2 selects gpu2
        var pick2 = CurveCommand.SelectTargetDevices([gpu1, gpu2], null, isInteractive: true, new StringReader("2\n"), new StringWriter());
        Assert.Single(pick2);
        Assert.Equal("gpu-2", pick2[0].DeviceKey);

        // Multi-GPU interactive choice A selects all
        var pickAll = CurveCommand.SelectTargetDevices([gpu1, gpu2], null, isInteractive: true, new StringReader("A\n"), new StringWriter());
        Assert.Equal(2, pickAll.Count);

        // Explicit --device all works non-interactively
        var explicitAll = CurveCommand.SelectTargetDevices([gpu1, gpu2], "all", isInteractive: false, new StringReader(""), new StringWriter());
        Assert.Equal(2, explicitAll.Count);
    }
}
