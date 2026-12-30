using SimpleSSH.Updater.Versioning;

namespace SimpleSSH.Updater.UnitTests.Versioning;

/// <summary>
/// Tests for <see cref="ReleaseVersion"/> parsing and comparison.
/// </summary>
public sealed class ReleaseVersionTests
{
    [Theory]
    [InlineData("v1.2.4", "1.2.3", true)]
    [InlineData("1.2.3", "1.2.3", false)]
    [InlineData("v1.2.2", "1.2.3", false)]
    [InlineData("v1.10.0", "1.9.0", true)]
    [InlineData("v1.3.0-beta.1", "1.2.0+abc123", true)]
    [InlineData("v2", "1.9.0", true)]
    [InlineData("v1", "1.0.0", false)]
    [InlineData("garbage", "1.0.0", false)]
    [InlineData("v1.0.1", null, false)]
    [InlineData(null, "1.0.0", false)]
    public void IsNewer_VariousInputs_ReturnsExpected(string? candidate, string? current, bool expected)
    {
        var result = ReleaseVersion.IsNewer(candidate, current);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("V2.0", "2.0")]
    [InlineData("1.2.3", "1.2.3")]
    public void Normalize_TagWithOptionalPrefix_StripsPrefix(string tag, string expected)
    {
        var result = ReleaseVersion.Normalize(tag);

        Assert.Equal(expected, result);
    }
}
