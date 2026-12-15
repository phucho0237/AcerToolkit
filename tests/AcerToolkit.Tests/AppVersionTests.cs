using AcerToolkit.Lib.Updates;

namespace AcerToolkit.Tests;

public sealed class AppVersionTests
{
    [Theory]
    [InlineData("1.0.1", 1, 0, 1, "")]
    [InlineData("v1.1.0-beta.2", 1, 1, 0, "beta.2")]
    [InlineData(" V2.10.3 ", 2, 10, 3, "")]
    [InlineData("1.2.3+build.5", 1, 2, 3, "")]
    [InlineData("1.2.3-rc.1+build.5", 1, 2, 3, "rc.1")]
    public void Parses_tags(string text, int major, int minor, int patch, string prerelease) =>
        Assert.Equal(new AppVersion(major, minor, patch, prerelease), AppVersion.Parse(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("1.-1.0")]
    [InlineData("one.two.three")]
    public void Refuses_what_isnt_a_version(string? text) => Assert.Null(AppVersion.Parse(text));

    [Fact]
    public void Orders_as_semantic_versioning_does()
    {
        string[] ascending =
        [
            "0.9.9", "1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2", "1.0.0-beta.11",
            "1.0.0-rc.1", "1.0.0", "1.0.1", "1.1.0-beta.1", "1.1.0", "1.10.0", "2.0.0",
        ];
        var versions = ascending.Select(v => AppVersion.Parse(v)!).ToList();
        for (var i = 1; i < versions.Count; i++)
        {
            Assert.True(versions[i] > versions[i - 1], $"{versions[i]} > {versions[i - 1]}");
            Assert.True(versions[i - 1] < versions[i], $"{versions[i - 1]} < {versions[i]}");
        }
    }

    [Fact]
    public void A_tag_and_its_number_are_the_same_version()
    {
        Assert.Equal(0, AppVersion.Parse("v1.1.0")!.CompareTo(AppVersion.Parse("1.1.0")));
        Assert.Equal(1, AppVersion.Parse("1.0.0")!.CompareTo(null));
    }

    [Theory]
    [InlineData("v1.1.0-beta.1", "1.1.0-beta.1")]
    [InlineData("1.2.0", "1.2.0")]
    public void Prints_without_the_v(string tag, string printed) => Assert.Equal(printed, AppVersion.Parse(tag)!.ToString());
}
