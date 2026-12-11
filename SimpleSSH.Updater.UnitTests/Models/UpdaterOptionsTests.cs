namespace SimpleSSH.Updater.UnitTests.Models;

/// <summary>
/// Tests for <see cref="UpdaterOptions"/> URL construction.
/// </summary>
public sealed class UpdaterOptionsTests
{
    [Fact]
    public void Urls_DefaultOptions_PointAtTheRepository()
    {
        var options = UpdaterOptions.Default;

        Assert.Equal("https://github.com/ScottRFrost/SimpleSSH", options.RepositoryUrl);

        Assert.Equal("https://api.github.com/repos/ScottRFrost/SimpleSSH/releases/latest", options.LatestReleaseApiUrl);

        Assert.Equal("https://github.com/ScottRFrost/SimpleSSH/releases/tag/v1.2.0", options.GetReleasePageUrl("1.2.0"));
    }
}
