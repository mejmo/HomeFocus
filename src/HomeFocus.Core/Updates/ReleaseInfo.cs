using System.Text.Json;

namespace HomeFocus.Core.Updates;

/// <summary>A published release: its version, page and installer download.</summary>
public sealed record ReleaseInfo(Version Version, string PageUrl, string InstallerUrl, string InstallerName)
{
    /// <summary>The repository whose releases are checked.</summary>
    public const string Repo = "mejmo/HomeFocus";

    public static readonly Uri LatestApi = new($"https://api.github.com/repos/{Repo}/releases/latest");

    /// <summary>Reads GitHub's "latest release" JSON; null when it has no usable installer or version.</summary>
    public static ReleaseInfo? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("draft", out var d) && d.GetBoolean()) return null;
        if (root.TryGetProperty("prerelease", out var p) && p.GetBoolean()) return null;
        if (ParseVersion(root.GetProperty("tag_name").GetString()) is not { } version) return null;
        var page = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? "" : "";
        if (!IsGitHubUrl(page)) page = $"https://github.com/{Repo}/releases/latest";

        foreach (var a in root.GetProperty("assets").EnumerateArray())
        {
            var name = a.GetProperty("name").GetString() ?? "";
            var url = a.GetProperty("browser_download_url").GetString() ?? "";
            if (name.StartsWith("HomeFocus-Setup-", StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && name.IndexOfAny(['/', '\\']) < 0
                && IsGitHubUrl(url))
                return new ReleaseInfo(version, page, url, name);
        }
        return null;
    }

    /// <summary>"v1.2.3" or "1.2.3+commit" → 1.2.3; null when it doesn't look like a version.</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim().TrimStart('v', 'V');
        var cut = t.IndexOfAny(['+', '-']);
        if (cut >= 0) t = t[..cut];
        if (!Version.TryParse(t, out var v)) return null;
        return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
    }

    public bool IsNewerThan(Version current) =>
        Version > new Version(current.Major, current.Minor, Math.Max(current.Build, 0));

    private static bool IsGitHubUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.Host == "github.com";
}
