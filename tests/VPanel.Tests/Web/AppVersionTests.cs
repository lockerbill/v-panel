using VPanel.Web;

namespace VPanel.Tests.Web;

public class AppVersionTests
{
    private const string Sha = "89cfcfb2ae7de12bfa77582a0f1bc20e96915668";

    [Theory]
    [InlineData("0.0.3+" + Sha, "0.0.3", Sha, "v0.0.3 · 89cfcfb")]
    [InlineData("0.0.3-dev.2+" + Sha, "0.0.3-dev.2", Sha, "v0.0.3-dev.2 · 89cfcfb")]
    [InlineData("0.0.3", "0.0.3", null, "v0.0.3")]
    [InlineData("0.0.3+", "0.0.3", null, "v0.0.3")]
    [InlineData("0.0.3+abc", "0.0.3", "abc", "v0.0.3 · abc")]
    [InlineData(null, "0.0.0-dev", null, "v0.0.0-dev")]
    public void Parses_informational_version(string? text, string version, string? commit, string display)
    {
        var v = AppVersion.Parse(text);
        Assert.Equal(version, v.Version);
        Assert.Equal(commit, v.Commit);
        Assert.Equal(display, v.Display);
    }

    [Fact]
    public void Links_to_the_commit_only_when_it_is_known()
    {
        Assert.Equal($"https://github.com/lockerbill/v-panel/commit/{Sha}", AppVersion.Parse($"0.0.3+{Sha}").CommitUrl);
        Assert.Null(AppVersion.Parse("0.0.3").CommitUrl);
    }

    [Theory]
    [InlineData("0.0.3+" + Sha)]
    [InlineData("0.0.3")]
    public void Informational_round_trips(string text) => Assert.Equal(text, AppVersion.Parse(text).Informational);
}
