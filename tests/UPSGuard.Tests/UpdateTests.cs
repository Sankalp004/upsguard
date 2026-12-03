using System.Net;
using System.Text;
using UPSGuard.Core.Updates;

namespace UPSGuard.Tests;

public class UpdateTests
{
    private const string NewerRelease = """
    {
      "tag_name": "v1.4.0",
      "name": "UPSGuard 1.4.0",
      "html_url": "https://github.com/Sankalp004/upsguard/releases/tag/v1.4.0",
      "body": "New update checker and outage history.",
      "published_at": "2026-12-10T09:30:00Z",
      "draft": false,
      "prerelease": false,
      "assets": [
        { "name": "UPSGuard-Setup-1.4.0.exe" },
        { "name": "UPSGuard-1.4.0-win-x64.zip" }
      ]
    }
    """;

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }

    private static UpdateChecker Checker(HttpStatusCode status, string body) =>
        new(new HttpClient(new StubHandler(status, body)), "Sankalp004/upsguard");

    [Theory]
    [InlineData("1.4.0", "1.3.0")]
    [InlineData("v1.4.0", "1.3.9")]
    [InlineData("1.10.0", "1.9.9")]
    [InlineData("1.3.0", "1.3.0-beta")]
    public void Newer_versions_are_detected(string candidate, string current) =>
        Assert.True(VersionCompare.IsNewer(candidate, current));

    [Theory]
    [InlineData("1.3.0", "v1.3.0")]
    [InlineData("1.3", "1.3.0")]
    [InlineData("1.3.0-beta", "1.3.0")]
    [InlineData("1.2.9", "1.3.0")]
    public void Equal_or_older_versions_are_not_newer(string candidate, string current) =>
        Assert.False(VersionCompare.IsNewer(candidate, current));

    [Fact]
    public void Release_payload_is_parsed()
    {
        var release = UpdateChecker.ParseRelease(NewerRelease);

        Assert.NotNull(release);
        Assert.Equal("v1.4.0", release!.Tag);
        Assert.Equal("1.4.0", release.Version);
        Assert.Equal("UPSGuard 1.4.0", release.Name);
        Assert.Contains("UPSGuard-Setup-1.4.0.exe", release.Assets);
        Assert.NotNull(release.PublishedAt);
    }

    [Fact]
    public async Task Check_reports_an_available_release()
    {
        var result = await Checker(HttpStatusCode.OK, NewerRelease).CheckAsync("1.3.0");

        Assert.Equal(UpdateState.Available, result.State);
        Assert.True(result.IsUpdateAvailable);
        Assert.Equal("1.4.0", result.LatestVersion);
        Assert.Contains("1.4.0", result.StatusLine);
        Assert.NotNull(result.Release!.Url);
    }

    [Fact]
    public async Task Check_reports_that_the_installed_build_is_current()
    {
        var older = NewerRelease.Replace("v1.4.0", "v1.2.3");
        var result = await Checker(HttpStatusCode.OK, older).CheckAsync("1.3.0");

        Assert.Equal(UpdateState.UpToDate, result.State);
        Assert.False(result.IsUpdateAvailable);
    }

    [Fact]
    public async Task A_missing_release_is_not_an_error()
    {
        var result = await Checker(HttpStatusCode.NotFound, "{}").CheckAsync("1.3.0");

        Assert.Equal(UpdateState.UpToDate, result.State);
        Assert.False(result.IsUpdateAvailable);
    }

    [Fact]
    public async Task Rate_limiting_is_reported_clearly()
    {
        var result = await Checker(HttpStatusCode.Forbidden, "{}").CheckAsync("1.3.0");

        Assert.Equal(UpdateState.Failed, result.State);
        Assert.Contains("rate", result.StatusLine, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Draft_or_prerelease_payloads_are_ignored()
    {
        Assert.Null(UpdateChecker.ParseRelease(
            NewerRelease.Replace("\"draft\": false", "\"draft\": true")));
        Assert.Null(UpdateChecker.ParseRelease(
            NewerRelease.Replace("\"prerelease\": false", "\"prerelease\": true")));
    }

    [Fact]
    public void Cache_round_trips()
    {
        var path = Path.Combine(Path.GetTempPath(), $"upsguard-update-{Guid.NewGuid():N}.json");
        try
        {
            var result = new UpdateResult
            {
                State = UpdateState.Available,
                CurrentVersion = "1.3.0",
                Message = "newer",
                Release = UpdateChecker.ParseRelease(NewerRelease),
            };
            UpdateChecker.WriteCache(path, result);
            var loaded = UpdateChecker.ReadCache(path);

            Assert.NotNull(loaded);
            Assert.Equal(UpdateState.Available, loaded!.State);
            Assert.Equal("1.4.0", loaded.LatestVersion);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
