using SimpleSSH.Updater.Versioning;

namespace SimpleSSH.Updater.UnitTests.Versioning;

/// <summary>
/// Tests for <see cref="AppVersion"/>.
/// </summary>
public sealed class AppVersionTests
{
    [Fact]
    public void Current_Always_ReturnsParseableVersion()
    {
        var result = AppVersion.Current();

        Assert.NotNull(result);

        Assert.True(Version.TryParse(result.Split('-')[0], out _));
    }
}
