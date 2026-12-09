using System.Net;
using System.Text;
using System.Text.Json;
using PGPMint.Core.Search;
using PGPMint.Core.Submission;
using Xunit;

namespace PGPMint.Tests;

public sealed class EfficiencyCurveTests
{
    private static readonly GpuDeviceInfo FakeNvidiaGpu = new(
        DeviceKey: "uuid:deadbeef0123456789abcdef01234567",
        AdapterLuid: 0x00000000_00012345L,
        Name: "NVIDIA GeForce RTX 3080",
        VendorId: 0x10DEu,
        VendorDeviceId: 0x2206u,
        SubSysId: 0u,
        Revision: 0u,
        DedicatedVideoMemoryBytes: 10UL * 1024 * 1024 * 1024,
        DriverVersion: "610.88",
        IsDiscrete: true,
        BackendName: "Vulkan",
        KernelVersion: "vulkan-sha1-four-v10")
    {
        DeviceUuid = "GPU-deadbeef-0123-4567-89ab-cdef01234567",
        PciAddress = "0000:01:00.0"
    };

    [Fact]
    public void PdhInstanceParserAndEngineFiltersIdentifyContendingProcessesCorrectly()
    {
        bool parsed = GpuContentionDetector.TryParsePdhGpuEngineInstance(
            "pid_4321_luid_0x00000000_0x00012345_phys_0_eng_0_engtype_3D",
            out int pid,
            out long luid,
            out string eng);

        Assert.True(parsed);
        Assert.Equal(4321, pid);
        Assert.Equal(0x00000000_00012345L, luid);
        Assert.Equal("3D", eng);

        Assert.True(GpuContentionDetector.IsComputeContendingPdhEngine("3D"));
        Assert.True(GpuContentionDetector.IsComputeContendingPdhEngine("Compute_0"));
        Assert.True(GpuContentionDetector.IsComputeContendingPdhEngine("High Priority 3D"));
        Assert.False(GpuContentionDetector.IsComputeContendingPdhEngine("VideoDecode"));
        Assert.False(GpuContentionDetector.IsComputeContendingPdhEngine("VideoEncode"));
        Assert.False(GpuContentionDetector.IsComputeContendingPdhEngine("Copy"));

        Assert.True(GpuContentionDetector.IsIgnoredProcessName("dwm", 1.5));
        Assert.True(GpuContentionDetector.IsIgnoredProcessName("dwm", 12.0));
        Assert.False(GpuContentionDetector.IsIgnoredProcessName("dwm", 24.0));
        Assert.False(GpuContentionDetector.IsIgnoredProcessName("Antigravity", 7.5));
        Assert.False(GpuContentionDetector.IsIgnoredProcessName("chrome", 8.0));
    }

    [Fact]
    public void PowerCapBucketAndSlugNormalizationWorkAcrossVendors()
    {
        Assert.Equal("nvidia-geforce-rtx-5090", CurveSubmissionDocument.BuildGpuSlug("NVIDIA GeForce RTX 5090"));
        Assert.Equal("apple-m3-max", CurveSubmissionDocument.BuildGpuSlug("Apple M3 Max"));
        Assert.Equal("cap-450w", CurveSubmissionDocument.DerivePowerCapBucket(450.0, 575.0));
        Assert.Equal("cap-300w", CurveSubmissionDocument.DerivePowerCapBucket(300.0, 420.0));
        Assert.Equal("stock", CurveSubmissionDocument.DerivePowerCapBucket(348.0, 350.0));
        Assert.Equal("oc-400w", CurveSubmissionDocument.DerivePowerCapBucket(400.0, 350.0));
        Assert.Equal("stock", CurveSubmissionDocument.DerivePowerCapBucket(0.0, 0.0));
    }

    [Fact]
    public async Task RunnerPreflightContentionBlocksBeforeAnyGpuDispatch()
    {
        var fakeBackend = new SyntheticGpuBackend();
        var contendedDetector = new FakeContentionDetector(
            preflight: new GpuContentionReport(
                true,
                18.5,
                [new GpuContendingProcess(9999, "Antigravity", 18.5, 420, "3D")],
                Array.Empty<string>()),
            midrunFactory: _ => GpuContentionReport.Clean);

        using var runner = new EfficiencyCurveRunner(fakeBackend, NullGpuTelemetrySensor.Instance, null, contendedDetector);
        GpuContentionAbortedException ex = await Assert.ThrowsAsync<GpuContentionAbortedException>(() =>
            runner.RunAsync([FakeNvidiaGpu], new CurveBenchmarkOptions { CooldownMaxSeconds = 0 }));

        Assert.False(ex.OccurredDuringRun);
        Assert.Contains("Antigravity", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, fakeBackend.DevicesCreated);
    }

    [Fact]
    public async Task RunnerCleanExecutionProducesSanitizedVerifiableDocumentWithoutPii()
    {
        var fakeBackend = new SyntheticGpuBackend();
        var fakeSensor = new SyntheticPowerSensor();
        var cleanDetector = new FakeContentionDetector(GpuContentionReport.Clean, _ => GpuContentionReport.Clean);

        string tempFile = Path.Combine(Path.GetTempPath(), $"pgpmint-curve-test-{Guid.NewGuid():N}.json");
        try
        {
            var observedPhases = new List<CurveBenchmarkPhase>();
            var progress = new SyncProgress<CurveBenchmarkProgress>(p =>
            {
                if (observedPhases.Count == 0 || observedPhases[^1] != p.Phase)
                {
                    observedPhases.Add(p.Phase);
                }
            });

            using var runner = new EfficiencyCurveRunner(fakeBackend, fakeSensor, null, cleanDetector);
            CurveBenchmarkRunResult res = await runner.RunAsync(
                [FakeNvidiaGpu],
                new CurveBenchmarkOptions
                {
                    CooldownMaxSeconds = 0,
                    SettleSeconds = 0,
                    MeasureSeconds = 0,
                    StabilityWarmupSeconds = 0,
                    StabilitySeconds = 5,
                    UiIsolated = true
                },
                outputJsonPath: tempFile,
                progress: progress);

            Assert.Equal(
                [
                    CurveBenchmarkPhase.Preflight,
                    CurveBenchmarkPhase.IdleBaseline,
                    CurveBenchmarkPhase.Stability60s,
                    CurveBenchmarkPhase.CurveSweep,
                    CurveBenchmarkPhase.Completed
                ],
                observedPhases);

            Assert.True(File.Exists(tempFile));
            string rawJson = await File.ReadAllTextAsync(tempFile);

            // Strict PII & hardware-serial sanitization assertions
            Assert.DoesNotContain("deadbeef", rawJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("0000:01:00.0", rawJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(tempFile, rawJson, StringComparison.OrdinalIgnoreCase);
            if (Environment.MachineName.Length >= 4)
            {
                Assert.DoesNotContain(Environment.MachineName, rawJson, StringComparison.OrdinalIgnoreCase);
            }

            CurveSubmissionDocument? roundTrip = CurveSubmissionDocument.FromJson(rawJson);
            Assert.NotNull(roundTrip);
            Assert.Equal(CurveSubmissionDocument.CurrentSchemaVersion, roundTrip!.SchemaVersion);
            Assert.Equal(21, roundTrip.Curve.Count);
            Assert.Equal(0, roundTrip.Curve[0].TargetPct);
            Assert.Equal(100, roundTrip.Curve[1].TargetPct);
            Assert.True(roundTrip.Curve[1].ActualGhps > 0.0);
            Assert.Equal(5, roundTrip.Curve[^1].TargetPct);
            Assert.True(roundTrip.ContentionAudit.PreflightClean);
            Assert.True(roundTrip.ContentionAudit.MidrunClean);
            Assert.True(roundTrip.HasValidDigest());

            // Tamper detection: changing any value invalidates SHA-256 digest
            CurveSubmissionDocument tampered = roundTrip with
            {
                Stability60s = roundTrip.Stability60s with { MeanGhps = roundTrip.Stability60s.MeanGhps + 5.0 }
            };
            Assert.False(tampered.HasValidDigest());
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public async Task RunnerMidrunContentionAbortsAndDoesNotWriteOutputFile()
    {
        var fakeBackend = new SyntheticGpuBackend();
        var fakeSensor = new SyntheticPowerSensor();
        var midrunContended = new FakeContentionDetector(
            GpuContentionReport.Clean,
            tick => tick >= 1
                ? new GpuContentionReport(true, 22.0, [new GpuContendingProcess(7777, "CyberGame", 22.0, 2048, "3D")], Array.Empty<string>())
                : GpuContentionReport.Clean);

        string tempFile = Path.Combine(Path.GetTempPath(), $"pgpmint-curve-abort-{Guid.NewGuid():N}.json");
        try
        {
            using var runner = new EfficiencyCurveRunner(fakeBackend, fakeSensor, null, midrunContended);
            GpuContentionAbortedException ex = await Assert.ThrowsAsync<GpuContentionAbortedException>(() =>
                runner.RunAsync(
                    [FakeNvidiaGpu],
                    new CurveBenchmarkOptions
                    {
                        CooldownMaxSeconds = 0,
                        SettleSeconds = 0,
                        MeasureSeconds = 0,
                        StabilityWarmupSeconds = 0,
                        StabilitySeconds = 10
                    },
                    outputJsonPath: tempFile));

            Assert.True(ex.OccurredDuringRun);
            Assert.Contains("CyberGame", ex.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(tempFile));
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public async Task SubmissionClientValidatesPayloadAndSupportsWorkerAndGitHubFlows()
    {
        CurveSubmissionDocument validDoc = BuildSampleDocument(sliding: false, clean: true);
        CurveSubmissionDocument slidingDoc = BuildSampleDocument(sliding: true, clean: true);
        CurveSubmissionDocument taintedDoc = BuildSampleDocument(sliding: false, clean: false);

        using var handler = new MockSubmissionHttpHandler();
        using var http = new HttpClient(handler);
        using var client = new CurveSubmissionClient(
            httpClient: http,
            gitHubClientId: "Ov23liTestClientId1234",
            workerSubmitUrl: "https://submit.pgpmint.evanlau1798.com/api/v1/submit");

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitAnonymouslyViaWorkerAsync(slidingDoc));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitAnonymouslyViaWorkerAsync(taintedDoc));

        CurveSubmissionResult workerRes = await client.SubmitAnonymouslyViaWorkerAsync(validDoc);
        Assert.Equal(CurveSubmissionTrack.CloudflareWorkerAnonymous, workerRes.Track);
        Assert.Equal("https://github.com/Evanlau1798/PGPMint/pull/42", workerRes.PullRequestUrl);
        Assert.Equal("abcdef1234567890", workerRes.SignedCommitSha);

        DeviceFlowPrompt prompt = await client.StartGitHubDeviceFlowAsync();
        Assert.Equal("ABCD-1234", prompt.UserCode);

        CurveSubmissionResult ghRes = await client.SubmitViaGitHubTokenAsync(validDoc, "gho_fake_token");
        Assert.Equal(CurveSubmissionTrack.GitHubDeviceFlow, ghRes.Track);
        Assert.Equal("https://github.com/Evanlau1798/PGPMint/pull/99", ghRes.PullRequestUrl);
        Assert.StartsWith("submissions/nvidia-geforce-rtx-3080/", ghRes.SubmissionPath, StringComparison.Ordinal);
    }

    private static CurveSubmissionDocument BuildSampleDocument(bool sliding, bool clean)
    {
        var curve = new List<CurveDataPoint>
        {
            new(0, 0.0, 25.0, 24.0, 26.0, 0.0, 0.0, 210, 405, 40, "P8", "GpuIdle"),
            new(100, 24.16, 348.0, 346.0, 349.5, 69.43, 99.0, 1920, 9501, 72, "P0", "SwPowerCap")
        };

        var draft = new CurveSubmissionDocument(
            SchemaVersion: 1,
            AppVersion: "1.7.0",
            MeasuredAtUtc: "2026-12-09T06:00:00Z",
            Environment: new CurveEnvironmentInfo("Windows", "Windows 11", "x64"),
            Gpu: new CurveGpuMetadata("NVIDIA GeForce RTX 3080", "nvidia-geforce-rtx-3080", "NVIDIA", 1, "Vulkan", "vulkan-sha1-four-v10", "610.88", 10240, 350.0, 350.0, "stock"),
            Workload: new CurveWorkloadInfo(CurveSubmissionDocument.CanonicalPatternMask, sliding, 3, 5, 60),
            ContentionAudit: new CurveContentionAudit(clean, clean, true),
            Curve: curve,
            Stability60s: new CurveStabilitySummary(60, 24.16, 24.18, 23.9, 24.4, 0.72, 348.0, 69.43, 68, 73, 74, 0, 60),
            RecommendedTiers: new CurveRecommendedTiers(
                false,
                new CurveTierSummaryPoint(0.10, 2.4, 55.0, 43.6, "best-eff"),
                new CurveTierSummaryPoint(0.25, 6.0, 109.0, 55.0, "best-eff"),
                new CurveTierSummaryPoint(0.60, 14.5, 298.0, 48.6, "knee"),
                new CurveTierSummaryPoint(1.0, 24.16, 348.0, 69.43, "full-speed")),
            ContentSha256: string.Empty);

        return draft with { ContentSha256 = CurveSubmissionDocument.ComputeContentSha256(draft) };
    }

    private sealed class FakeContentionDetector(
        GpuContentionReport preflight,
        Func<int, GpuContentionReport> midrunFactory) : IGpuContentionDetector
    {
        private int _tick;

        public Task<GpuContentionReport> InspectBeforeRunAsync(
            IReadOnlyList<GpuDeviceInfo> targetDevices,
            IReadOnlySet<int>? ignoredPids = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(preflight);

        public GpuContentionReport SampleDuringRun(
            IReadOnlyList<GpuDeviceInfo> targetDevices,
            IReadOnlySet<int>? ignoredPids = null) =>
            midrunFactory(Interlocked.Increment(ref _tick));

        public void Dispose() { }
    }

    private sealed class SyntheticPowerSensor : IGpuTelemetrySensor
    {
        public bool HasPowerSensor(GpuDeviceInfo device) => true;

        public GpuSensorSample Sample(GpuDeviceInfo device) =>
            new(true, 180.0, 350.0, true, 50.0, 50.0, 0.0)
            {
                HasTemperature = true,
                TemperatureCelsius = 52.0
            };

        public void Dispose() { }
    }

    private sealed class SyntheticGpuBackend : IGpuBackend
    {
        public int DevicesCreated { get; private set; }
        public IReadOnlyList<GpuDeviceInfo> EnumerateHardwareGpus() => [FakeNvidiaGpu];

        public IGpuSearchDevice CreateDevice(GpuDeviceInfo info)
        {
            DevicesCreated++;
            return new SyntheticGpuDevice(info);
        }
    }

    private sealed class SyntheticGpuDevice(GpuDeviceInfo info) : IGpuSearchDevice
    {
        public GpuDeviceInfo Info { get; } = info;
        public int KeysPerBatch => 4;
        public long MaxCandidatesPerBatch => 1L << 24;
        public string KernelVersion => Info.KernelVersion;

        public IReadOnlyList<uint>[] ScanGroup(IReadOnlyList<byte[]> publicKeys, uint startTimestamp, uint timestampCount, KeyIdPattern pattern, int capacity = 1024) =>
            Enumerable.Repeat<IReadOnlyList<uint>>(Array.Empty<uint>(), publicKeys.Count).ToArray();

        public SearchBatchResult ScanBatch(
            IReadOnlyList<byte[]> publicKeys,
            uint startTimestamp,
            uint timestampCount,
            KeyIdPattern pattern,
            int capacity = 1024,
            SearchResultMode resultMode = SearchResultMode.EnumerateAll,
            CancellationToken cancellationToken = default)
        {
            long cands = (long)publicKeys.Count * timestampCount;
            return new SearchBatchResult(
                Enumerable.Repeat<IReadOnlyList<uint>>(Array.Empty<uint>(), publicKeys.Count).ToArray(),
                cands,
                cands)
            {
                HashRangeFullyProcessed = true,
                ResultsComplete = true,
                DispatchWallMilliseconds = 2.0
            };
        }

        public void Dispose() { }
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class MockSubmissionHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.AbsoluteUri;
            string payload;
            if (url.Contains("submit.pgpmint.evanlau1798.com", StringComparison.Ordinal))
            {
                payload = JsonSerializer.Serialize(new
                {
                    ok = true,
                    pullRequestUrl = "https://github.com/Evanlau1798/PGPMint/pull/42",
                    submissionPath = "submissions/nvidia-geforce-rtx-3080/sample.json",
                    signedCommitSha = "abcdef1234567890"
                });
            }
            else if (url.Contains("/login/device/code", StringComparison.Ordinal))
            {
                payload = JsonSerializer.Serialize(new
                {
                    user_code = "ABCD-1234",
                    verification_uri = "https://github.com/login/device",
                    device_code = "dev_code_1",
                    expires_in = 900,
                    interval = 5
                });
            }
            else if (url.EndsWith("/user", StringComparison.Ordinal))
            {
                payload = JsonSerializer.Serialize(new { login = "contributor1" });
            }
            else if (url.Contains("/git/ref/heads/benchmark-data", StringComparison.Ordinal))
            {
                payload = JsonSerializer.Serialize(new { @object = new { sha = "1111111111111111111111111111111111111111" } });
            }
            else if (url.EndsWith("/pulls", StringComparison.Ordinal))
            {
                payload = JsonSerializer.Serialize(new { html_url = "https://github.com/Evanlau1798/PGPMint/pull/99" });
            }
            else
            {
                payload = "{}";
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }
    }
}
