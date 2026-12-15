using SimpleSSH.Updater.Services;

namespace SimpleSSH.Updater.UnitTests.Services;

/// <summary>
/// Tests for <see cref="NullAppUpdateService"/>.
/// </summary>
public sealed class NullAppUpdateServiceTests
{
    [Fact]
    public async Task CheckForUpdateAsync_Always_ReturnsNull()
    {
        var service = new NullAppUpdateService();

        var result = await service.CheckForUpdateAsync(CancellationToken.None);

        Assert.Null(result);

        Assert.Equal(UpdateMode.NotifyOnly, service.Mode);
    }

    [Fact]
    public async Task ApplyAndRestartAsync_Always_ThrowsNotSupported()
    {
        var service = new NullAppUpdateService();

        await Assert.ThrowsAsync<NotSupportedException>(() => service.ApplyAndRestartAsync(CancellationToken.None));
    }
}
