using HomeFocus.Core.Updates;

namespace HomeFocus.Tests;

public class ReleaseInfoTests
{
    private const string Json = """
        {
          "tag_name": "v0.5.0", "html_url": "https://github.com/mejmo/HomeFocus/releases/tag/v0.5.0",
          "draft": false, "prerelease": false,
          "assets": [
            { "name": "HomeFocus-extension-0.5.0.zip", "browser_download_url": "https://github.com/mejmo/HomeFocus/releases/download/v0.5.0/HomeFocus-extension-0.5.0.zip" },
            { "name": "HomeFocus-Setup-0.5.0.exe", "browser_download_url": "https://github.com/mejmo/HomeFocus/releases/download/v0.5.0/HomeFocus-Setup-0.5.0.exe" }
          ]
        }
        """;

    [Fact]
    public void Picks_the_installer_asset()
    {
        var r = ReleaseInfo.Parse(Json)!;
        Assert.Equal(new Version(0, 5, 0), r.Version);
        Assert.Equal("HomeFocus-Setup-0.5.0.exe", r.InstallerName);
        Assert.EndsWith("/HomeFocus-Setup-0.5.0.exe", r.InstallerUrl);
    }

    [Fact]
    public void Rejects_prereleases_and_foreign_hosts()
    {
        Assert.Null(ReleaseInfo.Parse(Json.Replace("\"prerelease\": false", "\"prerelease\": true")));
        Assert.Null(ReleaseInfo.Parse(Json.Replace("https://github.com/mejmo/HomeFocus/releases/download/v0.5.0/HomeFocus-Setup", "https://evil.example/HomeFocus-Setup")));
    }

    [Theory]
    [InlineData("0.4.2+2493762abc", 0, 4, 2)]
    [InlineData("v1.2.3", 1, 2, 3)]
    [InlineData("1.2", 1, 2, 0)]
    public void Parses_versions(string text, int a, int b, int c) =>
        Assert.Equal(new Version(a, b, c), ReleaseInfo.ParseVersion(text));

    [Fact]
    public void Compares_with_running_version()
    {
        var r = ReleaseInfo.Parse(Json)!;
        Assert.True(r.IsNewerThan(new Version(0, 4, 2)));
        Assert.False(r.IsNewerThan(new Version(0, 5, 0, 0)));
        Assert.False(r.IsNewerThan(new Version(0, 6, 0)));
    }
}
