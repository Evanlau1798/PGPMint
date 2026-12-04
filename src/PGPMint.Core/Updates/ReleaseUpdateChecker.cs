using System.Net;
using System.Net.Http.Headers;

namespace PGPMint.Core.Updates;

public enum ReleaseUpdateStatus
{
    UpToDate,
    UpdateAvailable,
    Failed
}

public sealed record ReleaseUpdateCheckResult(
    ReleaseUpdateStatus Status,
    string CurrentVersion,
    string? LatestVersion,
    string? ReleaseUrl,
    string? ErrorMessage);

public sealed class ReleaseUpdateChecker
{
    public const string RepositoryOwner = "Evanlau1798";
    public const string RepositoryName = "PGPMint";
    public const string RepositoryUrl = $"https://github.com/{RepositoryOwner}/{RepositoryName}";
    public const string AuthorXUrl = "https://x.com/EvanLau1798";
    public const string LatestReleasePageUrl = $"https://github.com/{RepositoryOwner}/{RepositoryName}/releases/latest";
    public const string ReleaseTagUrlPrefix = $"https://github.com/{RepositoryOwner}/{RepositoryName}/releases/tag/";
    private const string AllowedReleaseUrlPrefix = $"https://github.com/{RepositoryOwner}/{RepositoryName}/releases/";
    private const string TagPathPrefix = $"/{RepositoryOwner}/{RepositoryName}/releases/tag/";

    private static readonly Lazy<HttpClient> SharedClient = new(() => CreateHttpClient(
        new HttpClientHandler { AllowAutoRedirect = false },
        disposeHandler: true,
        TimeSpan.FromSeconds(8)));

    private readonly HttpClient? _customClient;
    private readonly Uri _latestReleaseEndpoint;

    public ReleaseUpdateChecker(
        HttpMessageHandler? messageHandler = null,
        Uri? latestReleaseEndpoint = null,
        TimeSpan? timeout = null)
    {
        _latestReleaseEndpoint = latestReleaseEndpoint ?? new Uri(LatestReleasePageUrl);
        if (messageHandler is not null || timeout.HasValue)
        {
            HttpMessageHandler handler = messageHandler ?? new HttpClientHandler { AllowAutoRedirect = false };
            _customClient = CreateHttpClient(handler, disposeHandler: messageHandler is null, timeout ?? TimeSpan.FromSeconds(8));
        }
    }

    public static bool IsSafeReleaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort
            && string.IsNullOrEmpty(uri.UserInfo)
            && uri.AbsoluteUri.StartsWith(AllowedReleaseUrlPrefix, StringComparison.Ordinal);
    }

    public async Task<ReleaseUpdateCheckResult> CheckAsync(
        string? currentVersion = null,
        CancellationToken cancellationToken = default)
    {
        string candidate = string.IsNullOrWhiteSpace(currentVersion) ? AppVersion.Current : currentVersion.Trim();
        if (!AppVersion.TryParseSemVer(candidate, out SemVer currentSemVer))
        {
            return new ReleaseUpdateCheckResult(
                ReleaseUpdateStatus.Failed,
                candidate,
                null,
                null,
                "Invalid current application version.");
        }

        string normalizedCurrent = currentSemVer.Normalized;

        HttpClient client = _customClient ?? SharedClient.Value;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _latestReleaseEndpoint);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("PGPMint", normalizedCurrent));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));

            using HttpResponseMessage response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            string? tag = null;
            if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
            {
                tag = ExtractTagFromUri(location);
            }
            else if (response.StatusCode == HttpStatusCode.OK && response.RequestMessage?.RequestUri is { } finalUri)
            {
                tag = ExtractTagFromUri(finalUri);
            }
            else
            {
                return new ReleaseUpdateCheckResult(
                    ReleaseUpdateStatus.Failed,
                    normalizedCurrent,
                    null,
                    null,
                    $"Unexpected HTTP {(int)response.StatusCode} from GitHub Releases.");
            }

            if (string.IsNullOrWhiteSpace(tag) || !AppVersion.TryParseSemVer(tag, out SemVer latestSemVer))
            {
                return new ReleaseUpdateCheckResult(
                    ReleaseUpdateStatus.Failed,
                    normalizedCurrent,
                    null,
                    null,
                    "Could not resolve latest release version tag.");
            }

            string releaseUrl = $"{ReleaseTagUrlPrefix}v{latestSemVer.Normalized}";
            bool hasUpdate = !latestSemVer.IsPrerelease && latestSemVer.CompareTo(currentSemVer) > 0;
            return new ReleaseUpdateCheckResult(
                hasUpdate ? ReleaseUpdateStatus.UpdateAvailable : ReleaseUpdateStatus.UpToDate,
                normalizedCurrent,
                latestSemVer.Normalized,
                releaseUrl,
                null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or UriFormatException)
        {
            return new ReleaseUpdateCheckResult(
                ReleaseUpdateStatus.Failed,
                normalizedCurrent,
                null,
                null,
                ex.Message);
        }
    }

    internal static string? ExtractTagFromUri(Uri candidate)
    {
        Uri resolved = candidate.IsAbsoluteUri
            ? candidate
            : new Uri(new Uri("https://github.com"), candidate);

        if (!resolved.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !resolved.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string path = resolved.AbsolutePath;
        if (!path.StartsWith(TagPathPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string remainder = path[TagPathPrefix.Length..].TrimEnd('/');
        if (string.IsNullOrEmpty(remainder) || remainder.Contains('/'))
        {
            return null;
        }

        return Uri.UnescapeDataString(remainder);
    }

    private static bool IsRedirect(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static HttpClient CreateHttpClient(HttpMessageHandler handler, bool disposeHandler, TimeSpan timeout)
    {
        return new HttpClient(handler, disposeHandler)
        {
            Timeout = timeout
        };
    }
}
