using System.Net;
using SimpleSSH.Updater.Services;

namespace SimpleSSH.Updater.UnitTests.Services;

/// <summary>
/// Tests for <see cref="GitHubReleaseUpdateService"/> against a stubbed HTTP handler.
/// </summary>
public sealed class GitHubReleaseUpdateServiceTests
{
    private const string ReleaseJson = """{"tag_name":"v1.2.0","html_url":"https://github.com/ScottRFrost/SimpleSSH/releases/tag/v1.2.0"}""";

    [Fact]
    public async Task CheckForUpdateAsync_NewerRelease_ReturnsUpdate()
    {
        var service = CreateService("1.1.0", _ => Json(ReleaseJson));

        var update = await service.CheckForUpdateAsync(CancellationToken.None);

        Assert.NotNull(update);

        Assert.Equal("1.2.0", update.Version);

        Assert.Equal("https://github.com/ScottRFrost/SimpleSSH/releases/tag/v1.2.0", update.ReleaseUrl);
    }

    [Fact]
    public async Task CheckForUpdateAsync_SameVersion_ReturnsNull()
    {
        var service = CreateService("1.2.0", _ => Json(ReleaseJson));

        var update = await service.CheckForUpdateAsync(CancellationToken.None);

        Assert.Null(update);
    }

    [Fact]
    public async Task CheckForUpdateAsync_HttpError_ReturnsNull()
    {
        var service = CreateService("1.1.0", _ => new HttpResponseMessage(HttpStatusCode.Forbidden));

        var update = await service.CheckForUpdateAsync(CancellationToken.None);

        Assert.Null(update);
    }

    [Fact]
    public async Task CheckForUpdateAsync_MalformedJson_ReturnsNull()
    {
        var service = CreateService("1.1.0", _ => Json("not json"));

        var update = await service.CheckForUpdateAsync(CancellationToken.None);

        Assert.Null(update);
    }

    [Fact]
    public async Task CheckForUpdateAsync_HandlerThrows_ReturnsNull()
    {
        var service = CreateService("1.1.0", _ => throw new HttpRequestException("offline"));

        var update = await service.CheckForUpdateAsync(CancellationToken.None);

        Assert.Null(update);
    }

    [Fact]
    public async Task CheckForUpdateAsync_CancelledToken_Throws()
    {
        var service = CreateService("1.1.0", _ => Json(ReleaseJson));

        using var cts = new CancellationTokenSource();

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CheckForUpdateAsync(cts.Token));
    }

    [Fact]
    public async Task ApplyAndRestartAsync_Always_ThrowsNotSupported()
    {
        var service = CreateService("1.1.0", _ => Json(ReleaseJson));

        await Assert.ThrowsAsync<NotSupportedException>(() => service.ApplyAndRestartAsync(CancellationToken.None));
    }

    [Fact]
    public void Mode_Always_IsNotifyOnly()
    {
        var service = CreateService("1.1.0", _ => Json(ReleaseJson));

        Assert.Equal(UpdateMode.NotifyOnly, service.Mode);
    }

    private static GitHubReleaseUpdateService CreateService(string currentVersion, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var client = new HttpClient(new StubHandler(respond));

        return new GitHubReleaseUpdateService(
            client,
            UpdaterOptions.Default,
            currentVersion,
            NullLogger<GitHubReleaseUpdateService>.Instance);
    }

    private static HttpResponseMessage Json(string body)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body),
        };
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return Task.FromResult(respond(request));
        }
    }
}
