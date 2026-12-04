using System.Net;
using PGPMint.Core;
using PGPMint.Core.Storage;
using PGPMint.Core.Updates;
using Xunit;

namespace PGPMint.Tests;

public sealed class ReleaseUpdateCheckerTests
{
    [Theory]
    [InlineData("1.4.1", "v1.5.0", true)]
    [InlineData("1.4.1", "v1.4.2", true)]
    [InlineData("1.4.1", "v2.0.0", true)]
    [InlineData("1.4.1", "v1.4.1", false)]
    [InlineData("1.5.0", "v1.4.1", false)]
    [InlineData("1.4.1-rc.1", "v1.4.1", true)]
    [InlineData("1.4.1", "v1.5.0-rc.1", false)]
    [InlineData("1.4.1+abc123", "v1.4.2", true)]
    [InlineData("1.4.1.0", "v1.4.1", false)]
    public void IsUpdateAvailableComparesSemVerCorrectly(string current, string latest, bool expected)
    {
        Assert.Equal(expected, AppVersion.IsUpdateAvailable(current, latest));
    }

    [Theory]
    [InlineData("https://github.com/Evanlau1798/PGPMint/releases/tag/v1.5.0", true)]
    [InlineData("https://github.com/Evanlau1798/PGPMint/releases/latest", true)]
    [InlineData("https://github.com/OtherUser/PGPMint/releases/tag/v1.5.0", false)]
    [InlineData("http://github.com/Evanlau1798/PGPMint/releases/tag/v1.5.0", false)]
    [InlineData("https://evil.example/Evanlau1798/PGPMint/releases/tag/v1.5.0", false)]
    [InlineData("file:///C:/Windows/System32/cmd.exe", false)]
    [InlineData("", false)]
    public void IsSafeReleaseUrlStrictlyPinsToRepositoryReleases(string url, bool expected)
    {
        Assert.Equal(expected, ReleaseUpdateChecker.IsSafeReleaseUrl(url));
    }

    [Fact]
    public async Task CheckAsyncReturnsUpdateAvailableOnNewerRedirectTag()
    {
        using var handler = new StubHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://github.com/Evanlau1798/PGPMint/releases/tag/v1.5.0");
            return resp;
        });

        var checker = new ReleaseUpdateChecker(handler);
        ReleaseUpdateCheckResult result = await checker.CheckAsync("1.4.1");

        Assert.Equal(ReleaseUpdateStatus.UpdateAvailable, result.Status);
        Assert.Equal("1.4.1", result.CurrentVersion);
        Assert.Equal("1.5.0", result.LatestVersion);
        Assert.Equal("https://github.com/Evanlau1798/PGPMint/releases/tag/v1.5.0", result.ReleaseUrl);
        Assert.Null(result.ErrorMessage);
    }

    [Fact]
    public async Task CheckAsyncReturnsUpToDateWhenLatestMatchesOrIsOlder()
    {
        using var handler = new StubHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("/Evanlau1798/PGPMint/releases/tag/v1.4.1", UriKind.Relative);
            return resp;
        });

        var checker = new ReleaseUpdateChecker(handler);
        ReleaseUpdateCheckResult result = await checker.CheckAsync("1.4.1");

        Assert.Equal(ReleaseUpdateStatus.UpToDate, result.Status);
        Assert.Equal("1.4.1", result.LatestVersion);
        Assert.Equal("https://github.com/Evanlau1798/PGPMint/releases/tag/v1.4.1", result.ReleaseUrl);
    }

    [Fact]
    public async Task CheckAsyncResolvesTagWhenProxyFollowedRedirectToOk()
    {
        using var handler = new StubHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://github.com/Evanlau1798/PGPMint/releases/tag/v1.6.0")
            };
            return resp;
        });

        var checker = new ReleaseUpdateChecker(handler);
        ReleaseUpdateCheckResult result = await checker.CheckAsync("1.4.1");

        Assert.Equal(ReleaseUpdateStatus.UpdateAvailable, result.Status);
        Assert.Equal("1.6.0", result.LatestVersion);
    }

    [Fact]
    public async Task CheckAsyncRejectsForeignRedirectHost()
    {
        using var handler = new StubHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://evil.example/Evanlau1798/PGPMint/releases/tag/v9.9.9");
            return resp;
        });

        var checker = new ReleaseUpdateChecker(handler);
        ReleaseUpdateCheckResult result = await checker.CheckAsync("1.4.1");

        Assert.Equal(ReleaseUpdateStatus.Failed, result.Status);
        Assert.Null(result.ReleaseUrl);
    }

    [Fact]
    public async Task CheckAsyncCatchesNetworkErrorsWithoutThrowing()
    {
        using var handler = new StubHandler(_ => throw new HttpRequestException("Offline"));

        var checker = new ReleaseUpdateChecker(handler);
        ReleaseUpdateCheckResult result = await checker.CheckAsync("1.4.1");

        Assert.Equal(ReleaseUpdateStatus.Failed, result.Status);
        Assert.Contains("Offline", result.ErrorMessage);
    }

    [Fact]
    public async Task CheckAsyncFailsImmediatelyOnInvalidCurrentVersion()
    {
        bool invoked = false;
        using var handler = new StubHandler(_ =>
        {
            invoked = true;
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://github.com/Evanlau1798/PGPMint/releases/tag/v1.5.0");
            return resp;
        });

        var checker = new ReleaseUpdateChecker(handler);
        ReleaseUpdateCheckResult result = await checker.CheckAsync("not-a-version");

        Assert.Equal(ReleaseUpdateStatus.Failed, result.Status);
        Assert.False(invoked);
    }

    [Fact]
    public void LegacyStateJsonDefaultsCheckForUpdatesOnStartupToTrue()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "pgpmint-update-state-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "state.json"), """{"HasCompletedSetup":true,"TargetInput":"CAFE"}""");
            var store = new AppStateStore(tempDir);
            AppPersistedState loaded = store.Load();
            Assert.True(loaded.CheckForUpdatesOnStartup);

            store.Update(s => s.CheckForUpdatesOnStartup = false);
            Assert.False(store.Load().CheckForUpdatesOnStartup);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
