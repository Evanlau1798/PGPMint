using System.Diagnostics;
using System.Globalization;
using System.Text;
using PGPMint.Core.Search;
using PGPMint.Core.Submission;

namespace PGPMint.Cli;

internal static class CurveCommand
{
    internal static async Task<int> RunAsync(IGpuBackend backend, IReadOnlyList<GpuDeviceInfo> infos, CommandLine options)
    {
        IReadOnlyList<GpuDeviceInfo> selected = SelectTargetDevices(
            infos,
            explicitDeviceOption: options.Get("device"),
            isInteractive: !Console.IsInputRedirected,
            input: Console.In,
            output: Console.Out);

        KeyIdPattern pattern = options.ParsePattern(CurveSubmissionDocument.CanonicalPatternMask);
        bool isStandardWorkload = !pattern.MatchAnywhereInKeyId &&
            string.Equals(pattern.CanonicalMask, CurveSubmissionDocument.CanonicalPatternMask, StringComparison.Ordinal);

        int settleSec = options.Number("settle-seconds", 3);
        int measureSec = options.Number("measure-seconds", 5);
        int warmupSec = options.Number("warmup-seconds", 5);
        int stabilitySec = options.Number("stability-seconds", 60);
        int cooldownSec = options.Has("no-cooldown") ? 0 : options.Number("cooldown-seconds", 30);
        int cooldownTempC = options.Number("cooldown-temp", 55);
        string? explicitOut = options.Get("out") ?? options.Get("out-json");
        string? outCsv = options.Get("out-csv");

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            string gpuSummary = selected.Count == 1
                ? $"{selected[0].Name} ({selected[0].BackendName})"
                : $"{selected.Count} GPUs combined ({selected[0].Name}, {selected[0].BackendName})";

            Console.WriteLine($"PGPMint Efficiency Curve Benchmark");
            Console.WriteLine($"  Target GPU : {gpuSummary}");
            Console.WriteLine($"  Workload   : {pattern.CanonicalMask} (sliding={pattern.MatchAnywhereInKeyId})");
            Console.WriteLine($"  Phases     : Pre-flight contention check + Cooldown -> 0% idle -> {warmupSec}s warmup + {stabilitySec}s full-load stability (100% baseline) -> 95%..5% curve sweep");
            Console.WriteLine($"  Notice     : Estimated duration ~4 minutes. Do not interact with the PC or run other GPU apps during measurement.");
            Console.WriteLine();

            var runOptions = new CurveBenchmarkOptions
            {
                Pattern = pattern,
                CooldownMaxSeconds = cooldownSec,
                CooldownTargetTempC = cooldownTempC,
                SettleSeconds = settleSec,
                MeasureSeconds = measureSec,
                StabilityWarmupSeconds = warmupSec,
                StabilitySeconds = stabilitySec,
                UiIsolated = true
            };

            string? lastLoggedStatus = null;
            var progress = new Progress<CurveBenchmarkProgress>(p =>
            {
                if (string.Equals(lastLoggedStatus, p.StatusMessage, StringComparison.Ordinal))
                {
                    return;
                }

                lastLoggedStatus = p.StatusMessage;
                int pct = (int)Math.Round(p.OverallFraction * 100.0);
                Console.WriteLine($"  [{pct,3}%] {p.StatusMessage}");
            });

            using var runner = new EfficiencyCurveRunner(backend);
            CurveBenchmarkRunResult result = await runner.RunAsync(
                selected,
                runOptions,
                outputJsonPath: null,
                progress: progress,
                cancellationToken: cts.Token);

            // Always save sanitized minimal JSON locally by default
            string jsonPath = Path.GetFullPath(
                string.IsNullOrWhiteSpace(explicitOut)
                    ? Path.Combine(Environment.CurrentDirectory, result.Document.BuildDefaultFileName())
                    : explicitOut);
            string? jsonDir = Path.GetDirectoryName(jsonPath);
            if (!string.IsNullOrEmpty(jsonDir))
            {
                Directory.CreateDirectory(jsonDir);
            }

            string tmpPath = jsonPath + ".tmp";
            await File.WriteAllTextAsync(tmpPath, result.Document.ToJson(), CancellationToken.None);
            File.Move(tmpPath, jsonPath, overwrite: true);

            if (!string.IsNullOrWhiteSpace(outCsv))
            {
                await WriteCsvAsync(Path.GetFullPath(outCsv), result.Document.Curve);
                Console.WriteLine($"  Saved CSV  : {Path.GetFullPath(outCsv)}");
            }

            PrintSummary(result.Document, jsonPath);

            // Optional upload flow
            if (!options.Has("no-upload"))
            {
                if (!isStandardWorkload)
                {
                    Console.WriteLine("Upload skipped: custom --pattern/--anywhere was used; only canonical single non-sliding curves are accepted.");
                }
                else
                {
                    await HandleUploadAsync(result.Document, options, cts.Token);
                }
            }

            return 0;
        }
        catch (GpuContentionAbortedException ex)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine($"BLOCKED / ABORTED: {ex.Message}");
            if (ex.Report.Offenders.Count > 0)
            {
                Console.Error.WriteLine("Detected GPU-using processes:");
                foreach (GpuContendingProcess p in ex.Report.Offenders)
                {
                    Console.Error.WriteLine($"  - {p.ProcessName} (PID {p.Pid}, {p.EngineKind}, {p.EngineUtilPercent:F1}% util, {p.VramMiB} MiB VRAM)");
                }
            }

            return 2;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Measurement cancelled by user.");
            return 130;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    internal static IReadOnlyList<GpuDeviceInfo> SelectTargetDevices(
        IReadOnlyList<GpuDeviceInfo> available,
        string? explicitDeviceOption,
        bool isInteractive,
        TextReader input,
        TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(available);
        if (available.Count == 0)
        {
            throw new InvalidOperationException("No hardware compute GPU detected.");
        }

        if (available.Count == 1)
        {
            return available;
        }

        if (!string.IsNullOrWhiteSpace(explicitDeviceOption))
        {
            if (string.Equals(explicitDeviceOption, "all", StringComparison.OrdinalIgnoreCase))
            {
                return available;
            }

            GpuDeviceInfo[] matched = available
                .Where(d => string.Equals(d.DeviceKey, explicitDeviceOption, StringComparison.Ordinal))
                .ToArray();
            if (matched.Length == 0)
            {
                throw new InvalidOperationException($"No GPU matched --device {explicitDeviceOption}.");
            }

            return matched;
        }

        if (!isInteractive)
        {
            throw new ArgumentException("Multiple GPUs detected in non-interactive mode. Specify --device <DEVICE_KEY> or --device all.");
        }

        output.WriteLine("Multiple GPUs detected. Select which GPU to measure:");
        for (int i = 0; i < available.Count; i++)
        {
            GpuDeviceInfo d = available[i];
            output.WriteLine($"  [{i + 1}] {d.Name} ({d.BackendName}, driver {d.DriverVersion})");
        }

        output.WriteLine($"  [A] All GPUs combined ({available.Count} GPUs)");
        while (true)
        {
            output.Write($"Select [1-{available.Count}, A]: ");
            string? line = input.ReadLine();
            if (line is null)
            {
                throw new OperationCanceledException();
            }

            string trimmed = line.Trim();
            if (string.Equals(trimmed, "a", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase))
            {
                return available;
            }

            if (int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out int choice) &&
                choice >= 1 && choice <= available.Count)
            {
                return [available[choice - 1]];
            }

            output.WriteLine($"Invalid selection '{trimmed}'. Enter a number 1-{available.Count} or A.");
        }
    }

    private static void PrintSummary(CurveSubmissionDocument doc, string jsonPath)
    {
        CurveDataPoint full = doc.Curve.FirstOrDefault(p => p.TargetPct == 100) ?? doc.Curve[^1];
        Console.WriteLine();
        Console.WriteLine("=== Efficiency Curve Summary ===");
        Console.WriteLine($"  GPU          : {doc.Gpu.Model} (x{doc.Gpu.Count}, {doc.Gpu.Backend}, {doc.Gpu.PowerCapBucket})");
        Console.WriteLine($"  100% Settled : {full.ActualGhps:F3} GH/s @ {full.PowerMedianW:F2} W ({full.Mhpw:F2} MH/W)");
        Console.WriteLine($"  60s Steady   : {doc.Stability60s.MeanGhps:F3} GH/s mean (median {doc.Stability60s.MedianGhps:F3} GH/s, CV {doc.Stability60s.CvPercent:F2}%), thermal throttles {doc.Stability60s.ThermalThrottleSamples}/{doc.Stability60s.DurationSeconds}");
        Console.WriteLine($"  Eco          : {doc.RecommendedTiers.Eco.RateFraction:P0} -> {doc.RecommendedTiers.Eco.Ghps:F3} GH/s @ {doc.RecommendedTiers.Eco.Watts:F1} W ({doc.RecommendedTiers.Eco.Mhpw:F1} MH/W)");
        Console.WriteLine($"  Balanced     : {doc.RecommendedTiers.Balanced.RateFraction:P0} -> {doc.RecommendedTiers.Balanced.Ghps:F3} GH/s @ {doc.RecommendedTiers.Balanced.Watts:F1} W ({doc.RecommendedTiers.Balanced.Mhpw:F1} MH/W)");
        Console.WriteLine($"  Efficiency   : {doc.RecommendedTiers.Efficiency.RateFraction:P0} -> {doc.RecommendedTiers.Efficiency.Ghps:F3} GH/s @ {doc.RecommendedTiers.Efficiency.Watts:F1} W ({doc.RecommendedTiers.Efficiency.Mhpw:F1} MH/W)");
        Console.WriteLine($"  Max          : 100% -> {doc.RecommendedTiers.Max.Ghps:F3} GH/s @ {doc.RecommendedTiers.Max.Watts:F1} W ({doc.RecommendedTiers.Max.Mhpw:F1} MH/W)");
        Console.WriteLine($"  Saved JSON   : {jsonPath}");
        Console.WriteLine($"  Content Hash : {doc.ContentSha256}");
        Console.WriteLine();
    }

    private static async Task HandleUploadAsync(CurveSubmissionDocument doc, CommandLine options, CancellationToken ct)
    {
        string? explicitMode = options.Get("upload");
        CurveSubmissionTrack? chosen = explicitMode?.ToLowerInvariant() switch
        {
            "github" => CurveSubmissionTrack.GitHubDeviceFlow,
            "anonymous" => CurveSubmissionTrack.CloudflareWorkerAnonymous,
            _ => null
        };

        if (chosen is null)
        {
            if (Console.IsInputRedirected)
            {
                return;
            }

            Console.WriteLine("Upload sanitized curve to PGPMint official benchmark database?");
            Console.WriteLine("  [1] Sign in with GitHub (auto-opens PR under your GitHub account)");
            Console.WriteLine("  [2] One-click anonymous submit (signed PR via PGPMint relay, no GitHub account required)");
            Console.WriteLine("  [N] Keep local file only (default)");
            Console.Write("Choice [1/2/N]: ");
            string? answer = Console.ReadLine()?.Trim();
            if (answer == "1") chosen = CurveSubmissionTrack.GitHubDeviceFlow;
            else if (answer == "2") chosen = CurveSubmissionTrack.CloudflareWorkerAnonymous;
            else return;
        }

        using var client = new CurveSubmissionClient();
        CurveSubmissionResult uploadResult;
        if (chosen == CurveSubmissionTrack.GitHubDeviceFlow)
        {
            DeviceFlowPrompt prompt = await client.StartGitHubDeviceFlowAsync(ct);
            Console.WriteLine();
            Console.WriteLine($"Open this URL in your browser: {prompt.VerificationUri}");
            Console.WriteLine($"Enter one-time code         : {prompt.UserCode}");
            TryOpenBrowser(prompt.VerificationUri);
            Console.WriteLine("Waiting for GitHub authorization...");
            string token = await client.PollGitHubAccessTokenAsync(prompt, ct);
            Console.WriteLine("Authorized. Creating fork and submitting Pull Request...");
            uploadResult = await client.SubmitViaGitHubTokenAsync(doc, token, ct);
        }
        else
        {
            Console.WriteLine($"Submitting sanitized curve via {client.WorkerSubmitEndpoint}...");
            uploadResult = await client.SubmitAnonymouslyViaWorkerAsync(doc, ct);
        }

        Console.WriteLine($"Submitted! Pull Request: {uploadResult.PullRequestUrl}");
        if (!string.IsNullOrWhiteSpace(uploadResult.SignedCommitSha))
        {
            Console.WriteLine($"Signed Commit SHA      : {uploadResult.SignedCommitSha}");
        }
    }

    private static void TryOpenBrowser(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });
        }
        catch
        {
            // Ignore headless or restricted shell environments
        }
    }

    private static async Task WriteCsvAsync(string path, IReadOnlyList<CurveDataPoint> rows)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var sb = new StringBuilder("target_pct,actual_ghps,power_median_w,power_min_w,power_max_w,mhpw,gpu_util_pct,gr_clock_mhz,mem_clock_mhz,temp_c,pstate,throttle_flags\n");
        foreach (CurveDataPoint r in rows)
        {
            sb.AppendLine(FormattableString.Invariant(
                $"{r.TargetPct},{r.ActualGhps:F3},{r.PowerMedianW:F2},{r.PowerMinW:F2},{r.PowerMaxW:F2},{r.Mhpw:F2},{r.GpuUtilPct:F1},{r.GrClockMhz},{r.MemClockMhz},{r.TempC},{r.PState},{r.ThrottleFlags}"));
        }

        await File.WriteAllTextAsync(path, sb.ToString());
    }
}
