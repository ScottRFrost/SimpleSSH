using SimpleSSH.Updater.Factories;

namespace SimpleSSH.Updater.UnitTests.Factories;

/// <summary>
/// Tests for <see cref="AppUpdaterFactory"/> service selection.
/// </summary>
public sealed class AppUpdaterFactoryTests
{
    [Fact]
    public void Create_AppNotInstalled_ReturnsNotifyOnlyService()
    {
        var service = AppUpdaterFactory.Create(UpdaterOptions.Default, NullLoggerFactory.Instance);

        Assert.Equal(UpdateMode.NotifyOnly, service.Mode);
    }
}
