using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PGPMint.Core.Search;

namespace PGPMint.Core.Submission;

public enum CurveSubmissionTrack
{
    GitHubDeviceFlow = 0,
    CloudflareWorkerAnonymous = 1
}

public sealed record DeviceFlowPrompt(
    string UserCode,
    string VerificationUri,
    string DeviceCode,
    int ExpiresInSeconds,
    int IntervalSeconds);

public sealed record CurveSubmissionResult(
    CurveSubmissionTrack Track,
    string PullRequestUrl,
    string SubmissionPath,
    string? SignedCommitSha = null);

/// <summary>
/// Dual-track zero-Git-knowledge benchmark uploader shared by CLI and all Desktop GUIs:
/// - Track A: GitHub OAuth Device Flow (public client_id only, zero secrets in client) ->
///   automatically forks Evanlau1798/PGPMint, commits the sanitized JSON under benchmark-data/submissions/,
///   and opens a Pull Request attributed to the contributor's GitHub account.
/// - Track B: Cloudflare Worker anonymous relay -> rate-limited server validates schema & digest,
///   signs the Git commit with the dedicated project PGP key, and opens the PR on benchmark-data.
/// </summary>
public sealed class CurveSubmissionClient : IDisposable
{
    public const string DefaultUpstreamOwner = "Evanlau1798";
    public const string DefaultUpstreamRepo = "PGPMint";
    public const string DefaultTargetBranch = "benchmark-data";
    public const string DefaultWorkerSubmitUrl = "https://submit.pgpmint.evanlau1798.com/api/v1/submit";
    public const string DefaultGitHubOAuthClientId = "Ov23li8lQcdo8Oddn3Kr";

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _upstreamOwner;
    private readonly string _upstreamRepo;
    private readonly string _targetBranch;
    private readonly string _gitHubClientId;
    private readonly string _workerSubmitUrl;

    public CurveSubmissionClient(
        HttpClient? httpClient = null,
        string? gitHubClientId = null,
        string? workerSubmitUrl = null,
        string upstreamOwner = DefaultUpstreamOwner,
        string upstreamRepo = DefaultUpstreamRepo,
        string targetBranch = DefaultTargetBranch)
    {
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd($"PGPMint/{AppVersion.Current}");
            _ownsHttp = true;
        }

        _upstreamOwner = upstreamOwner;
        _upstreamRepo = upstreamRepo;
        _targetBranch = targetBranch;
        _gitHubClientId = ResolveSetting(gitHubClientId, "PGPMINT_GITHUB_CLIENT_ID", DefaultGitHubOAuthClientId);
        _workerSubmitUrl = ResolveSetting(workerSubmitUrl, "PGPMINT_SUBMIT_URL", DefaultWorkerSubmitUrl);
    }

    public bool IsGitHubDeviceFlowConfigured =>
        !string.IsNullOrWhiteSpace(_gitHubClientId) &&
        !_gitHubClientId.Contains("Placeholder", StringComparison.OrdinalIgnoreCase);

    public string WorkerSubmitEndpoint => _workerSubmitUrl;

    public async Task<DeviceFlowPrompt> StartGitHubDeviceFlowAsync(CancellationToken cancellationToken = default)
    {
        if (!IsGitHubDeviceFlowConfigured)
        {
            throw new InvalidOperationException("GitHub Device Flow client ID is not configured yet. Set PGPMINT_GITHUB_CLIENT_ID or use the anonymous one-click upload track.");
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/device/code");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = _gitHubClientId,
            ["scope"] = "public_repo"
        });

        using HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub device authorization start failed ({(int)resp.StatusCode}).");
        }

        using JsonDocument doc = JsonDocument.Parse(body);
        JsonElement root = doc.RootElement;
        return new DeviceFlowPrompt(
            UserCode: root.GetProperty("user_code").GetString() ?? throw new InvalidDataException("Missing user_code."),
            VerificationUri: root.GetProperty("verification_uri").GetString() ?? "https://github.com/login/device",
            DeviceCode: root.GetProperty("device_code").GetString() ?? throw new InvalidDataException("Missing device_code."),
            ExpiresInSeconds: root.TryGetProperty("expires_in", out JsonElement exp) ? exp.GetInt32() : 900,
            IntervalSeconds: root.TryGetProperty("interval", out JsonElement iv) ? Math.Max(5, iv.GetInt32()) : 5);
    }

    public async Task<string> PollGitHubAccessTokenAsync(DeviceFlowPrompt prompt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(prompt.ExpiresInSeconds);
        int intervalSec = Math.Max(5, prompt.IntervalSeconds);

        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(intervalSec), cancellationToken).ConfigureAwait(false);

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/oauth/access_token");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = _gitHubClientId,
                ["device_code"] = prompt.DeviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
            });

            using HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("access_token", out JsonElement tok) && !string.IsNullOrWhiteSpace(tok.GetString()))
            {
                return tok.GetString()!;
            }

            string err = root.TryGetProperty("error", out JsonElement e) ? (e.GetString() ?? string.Empty) : string.Empty;
            if (err == "authorization_pending")
            {
                continue;
            }

            if (err == "slow_down")
            {
                intervalSec += 5;
                continue;
            }

            if (err == "access_denied")
            {
                throw new OperationCanceledException("GitHub authorization was declined by the user.");
            }

            if (err == "expired_token")
            {
                throw new InvalidOperationException("GitHub device authorization code expired. Please retry.");
            }

            throw new InvalidOperationException($"GitHub authorization error: {(string.IsNullOrEmpty(err) ? "unknown" : err)}.");
        }

        throw new InvalidOperationException("GitHub device authorization timed out.");
    }

    public async Task<CurveSubmissionResult> SubmitViaGitHubTokenAsync(
        CurveSubmissionDocument document,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ValidateDocumentBeforeUpload(document);

        // 1. Identify authenticated contributor
        using JsonDocument userDoc = await SendGitHubJsonAsync(HttpMethod.Get, "/user", accessToken, null, cancellationToken).ConfigureAwait(false);
        string login = userDoc.RootElement.GetProperty("login").GetString()
            ?? throw new InvalidDataException("Unable to read GitHub login.");

        // 2. Read base SHA from upstream benchmark-data branch
        using JsonDocument baseRefDoc = await SendGitHubJsonAsync(
            HttpMethod.Get,
            $"/repos/{_upstreamOwner}/{_upstreamRepo}/git/ref/heads/{_targetBranch}",
            accessToken,
            null,
            cancellationToken).ConfigureAwait(false);
        string baseSha = baseRefDoc.RootElement.GetProperty("object").GetProperty("sha").GetString()
            ?? throw new InvalidDataException($"Upstream branch '{_targetBranch}' SHA missing.");

        string targetOwner = login;
        if (!string.Equals(login, _upstreamOwner, StringComparison.OrdinalIgnoreCase))
        {
            // 3. Ensure fork exists and sync benchmark-data branch
            using HttpResponseMessage forkResp = await SendGitHubRawAsync(
                HttpMethod.Post,
                $"/repos/{_upstreamOwner}/{_upstreamRepo}/forks",
                accessToken,
                JsonSerializer.Serialize(new GitHubForkRequest(false), GitHubApiJsonContext.Default.GitHubForkRequest),
                cancellationToken).ConfigureAwait(false);
            if (!forkResp.IsSuccessStatusCode && (int)forkResp.StatusCode != 202)
            {
                throw new InvalidOperationException($"Failed to create or access GitHub fork ({(int)forkResp.StatusCode}).");
            }

            // Wait briefly for fork readiness & sync upstream benchmark-data
            for (int attempt = 0; attempt < 6; attempt++)
            {
                using HttpResponseMessage syncResp = await SendGitHubRawAsync(
                    HttpMethod.Post,
                    $"/repos/{targetOwner}/{_upstreamRepo}/merge-upstream",
                    accessToken,
                    JsonSerializer.Serialize(new GitHubMergeUpstreamRequest(_targetBranch), GitHubApiJsonContext.Default.GitHubMergeUpstreamRequest),
                    cancellationToken).ConfigureAwait(false);
                if (syncResp.IsSuccessStatusCode || (int)syncResp.StatusCode == 409)
                {
                    break;
                }

                await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
            }
        }

        // 4. Create clean branch off baseSha
        string shortId = document.ContentSha256[..8];
        string branchName = $"curve/{document.Gpu.Slug}-{shortId}";
        await SendGitHubJsonAsync(
            HttpMethod.Post,
            $"/repos/{targetOwner}/{_upstreamRepo}/git/refs",
            accessToken,
            JsonSerializer.Serialize(new GitHubCreateRefRequest($"refs/heads/{branchName}", baseSha), GitHubApiJsonContext.Default.GitHubCreateRefRequest),
            cancellationToken).ConfigureAwait(false);

        // 5. Commit sanitized JSON file into submissions/
        string repoPath = document.BuildSubmissionRepoPath();
        string jsonText = document.ToJson();
        string contentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(jsonText));
        await SendGitHubJsonAsync(
            HttpMethod.Put,
            $"/repos/{targetOwner}/{_upstreamRepo}/contents/{repoPath}",
            accessToken,
            JsonSerializer.Serialize(
                new GitHubPutContentRequest(
                    $"Add efficiency curve: {document.Gpu.Model} ({document.Gpu.Backend}, {document.Gpu.PowerCapBucket})",
                    contentBase64,
                    branchName),
                GitHubApiJsonContext.Default.GitHubPutContentRequest),
            cancellationToken).ConfigureAwait(false);

        // 6. Open Pull Request against upstream benchmark-data
        string prTitle = BuildPullRequestTitle(document);
        string prBody = BuildPullRequestBody(document, repoPath);
        string headRef = string.Equals(targetOwner, _upstreamOwner, StringComparison.OrdinalIgnoreCase)
            ? branchName
            : $"{targetOwner}:{branchName}";

        using JsonDocument prDoc = await SendGitHubJsonAsync(
            HttpMethod.Post,
            $"/repos/{_upstreamOwner}/{_upstreamRepo}/pulls",
            accessToken,
            JsonSerializer.Serialize(
                new GitHubCreatePullRequest(prTitle, headRef, _targetBranch, prBody),
                GitHubApiJsonContext.Default.GitHubCreatePullRequest),
            cancellationToken).ConfigureAwait(false);

        string prUrl = prDoc.RootElement.GetProperty("html_url").GetString()
            ?? throw new InvalidDataException("GitHub did not return a Pull Request URL.");

        return new CurveSubmissionResult(CurveSubmissionTrack.GitHubDeviceFlow, prUrl, repoPath);
    }

    public async Task<CurveSubmissionResult> SubmitAnonymouslyViaWorkerAsync(
        CurveSubmissionDocument document,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ValidateDocumentBeforeUpload(document);

        if (!Uri.TryCreate(_workerSubmitUrl, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback))
        {
            throw new InvalidOperationException("Invalid submission endpoint URL (HTTPS is required).");
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, uri);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Content = new StringContent(document.ToJson(), Encoding.UTF8, "application/json");

        using HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            string errDetail = TryExtractErrorMessage(body);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(errDetail)
                ? $"Anonymous submission failed (HTTP {(int)resp.StatusCode})."
                : $"Anonymous submission failed: {errDetail}");
        }

        using JsonDocument doc = JsonDocument.Parse(body);
        JsonElement root = doc.RootElement;
        string prUrl = root.GetProperty("pullRequestUrl").GetString()
            ?? throw new InvalidDataException("Submission relay did not return pullRequestUrl.");
        string subPath = root.TryGetProperty("submissionPath", out JsonElement p) ? (p.GetString() ?? document.BuildSubmissionRepoPath()) : document.BuildSubmissionRepoPath();
        string? sha = root.TryGetProperty("signedCommitSha", out JsonElement s) ? s.GetString() : null;

        return new CurveSubmissionResult(CurveSubmissionTrack.CloudflareWorkerAnonymous, prUrl, subPath, sha);
    }

    internal static void ValidateDocumentBeforeUpload(CurveSubmissionDocument document)
    {
        if (!document.ContentionAudit.PreflightClean || !document.ContentionAudit.MidrunClean)
        {
            throw new InvalidOperationException("Contaminated benchmark measurements cannot be uploaded.");
        }

        if (document.Workload.Sliding || !string.Equals(document.Workload.PatternMask, CurveSubmissionDocument.CanonicalPatternMask, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Only standardized single non-sliding target efficiency curves can be uploaded.");
        }

        if (!document.HasValidDigest())
        {
            throw new InvalidOperationException("Benchmark payload digest verification failed.");
        }
    }

    public static string BuildPullRequestTitle(CurveSubmissionDocument doc)
    {
        string countStr = doc.Gpu.Count > 1 ? $" x{doc.Gpu.Count}" : string.Empty;
        return $"[Curve] {doc.Gpu.Model}{countStr} ({doc.Gpu.Backend}, {doc.Gpu.PowerCapBucket})";
    }

    public static string BuildPullRequestBody(CurveSubmissionDocument doc, string repoPath)
    {
        CurveDataPoint? full = doc.Curve.FirstOrDefault(p => p.TargetPct == 100);
        string fullGhps = full is not null ? full.ActualGhps.ToString("F3", CultureInfo.InvariantCulture) : "-";
        string fullW = full is not null ? full.PowerMedianW.ToString("F2", CultureInfo.InvariantCulture) : "-";
        string fullEff = full is not null ? full.Mhpw.ToString("F2", CultureInfo.InvariantCulture) : "-";

        return $"""
            Automated sanitized efficiency curve submission from PGPMint `{doc.AppVersion}`.

            | Metric | Value |
            |---|---|
            | GPU | `{doc.Gpu.Model}` (x{doc.Gpu.Count}) |
            | Backend / Kernel | `{doc.Gpu.Backend}` / `{doc.Gpu.KernelVersion}` |
            | OS / Arch | `{doc.Environment.OsVersion}` (`{doc.Environment.Arch}`) |
            | Power Limit | `{doc.Gpu.PowerLimitEnforcedW:F1} W` (`{doc.Gpu.PowerCapBucket}`) |
            | Settled 100% | `{fullGhps} GH/s` @ `{fullW} W` (`{fullEff} MH/W`) |
            | 60s Stability | `{doc.Stability60s.MeanGhps:F3} GH/s` (`CV {doc.Stability60s.CvPercent:F2}%`, thermal throttles `{doc.Stability60s.ThermalThrottleSamples}/{doc.Stability60s.DurationSeconds}`) |
            | Contention Audit | preflight=`{doc.ContentionAudit.PreflightClean}`, midrun=`{doc.ContentionAudit.MidrunClean}`, uiIsolated=`{doc.ContentionAudit.UiIsolated}` |
            | File | `{repoPath}` |
            | Content SHA-256 | `{doc.ContentSha256}` |
            """;
    }

    private async Task<HttpResponseMessage> SendGitHubRawAsync(
        HttpMethod method,
        string path,
        string accessToken,
        string? jsonBody,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, $"https://api.github.com{path}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (jsonBody is not null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return await _http.SendAsync(req, ct).ConfigureAwait(false);
    }

    private async Task<JsonDocument> SendGitHubJsonAsync(
        HttpMethod method,
        string path,
        string accessToken,
        string? jsonBody,
        CancellationToken ct)
    {
        using HttpResponseMessage resp = await SendGitHubRawAsync(method, path, accessToken, jsonBody, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string msg = TryExtractErrorMessage(body);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg)
                ? $"GitHub API {method} {path} failed ({(int)resp.StatusCode})."
                : $"GitHub API error ({(int)resp.StatusCode}): {msg}");
        }

        return JsonDocument.Parse(body);
    }

    private static string TryExtractErrorMessage(string body)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out JsonElement err) && err.ValueKind == JsonValueKind.String)
            {
                return err.GetString() ?? string.Empty;
            }

            if (doc.RootElement.TryGetProperty("message", out JsonElement msg) && msg.ValueKind == JsonValueKind.String)
            {
                return msg.GetString() ?? string.Empty;
            }
        }
        catch
        {
            // Ignore non-JSON error body
        }

        return string.Empty;
    }

    private static string ResolveSetting(string? explicitValue, string envVar, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(explicitValue)) return explicitValue.Trim();
        string? fromEnv = Environment.GetEnvironmentVariable(envVar);
        return !string.IsNullOrWhiteSpace(fromEnv) ? fromEnv.Trim() : fallback;
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}

internal sealed record GitHubForkRequest(
    [property: JsonPropertyName("default_branch_only")] bool DefaultBranchOnly);

internal sealed record GitHubMergeUpstreamRequest(
    [property: JsonPropertyName("branch")] string Branch);

internal sealed record GitHubCreateRefRequest(
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("sha")] string Sha);

internal sealed record GitHubPutContentRequest(
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("branch")] string Branch);

internal sealed record GitHubCreatePullRequest(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("head")] string Head,
    [property: JsonPropertyName("base")] string Base,
    [property: JsonPropertyName("body")] string Body);

[JsonSerializable(typeof(GitHubForkRequest))]
[JsonSerializable(typeof(GitHubMergeUpstreamRequest))]
[JsonSerializable(typeof(GitHubCreateRefRequest))]
[JsonSerializable(typeof(GitHubPutContentRequest))]
[JsonSerializable(typeof(GitHubCreatePullRequest))]
internal sealed partial class GitHubApiJsonContext : JsonSerializerContext
{
}
