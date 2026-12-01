using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace OmnisRouter.LocalProxy;

/// <summary>The latest published release, as far as the tray's update check needs it.</summary>
/// <param name="Version">The release version, from its <c>vX.Y.Z</c> tag.</param>
/// <param name="Tag">The tag as published, e.g. <c>v1.3.1</c>.</param>
/// <param name="PageUrl">The release page on GitHub.</param>
/// <param name="MsiUrl">The Windows MSI download, or null when the release has none.</param>
/// <param name="MsiSha256">The MSI's SHA-256 (lower-case hex) as GitHub reports it, or null if it didn't.</param>
public sealed record ReleaseInfo(Version Version, string Tag, string PageUrl, string? MsiUrl, string? MsiSha256);

/// <summary>
/// The tray's update check: reads the latest GitHub release, decides whether it is newer than the
/// running build, and downloads its MSI with the SHA-256 checked. Only the release metadata is fetched
/// (an anonymous GET to the public GitHub API), nothing about the user or their traffic is sent.
/// Everything here fails open: no network, a rate limit or an odd response means "no update".
/// </summary>
public static class UpdateCheck
{
    /// <summary>The public API URL for the latest release.</summary>
    public const string LatestReleaseApi = "https://api.github.com/repos/Fortitude-Group/OmnisRouter/releases/latest";

    /// <summary>The releases page, for builds that weren't installed by the MSI.</summary>
    public const string ReleasesPage = "https://github.com/Fortitude-Group/OmnisRouter/releases/latest";

    /// <summary>Parse the GitHub "latest release" JSON. Null when it isn't a usable stable release.</summary>
    public static ReleaseInfo? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || Bool(root, "draft") || Bool(root, "prerelease")
                || !root.TryGetProperty("tag_name", out var tagEl) || tagEl.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var tag = tagEl.GetString()!;
            var version = ParseVersion(tag);
            if (version is null)
            {
                return null;
            }

            var page = root.TryGetProperty("html_url", out var pageEl) && pageEl.ValueKind == JsonValueKind.String
                ? pageEl.GetString()!
                : ReleasesPage;

            string? msiUrl = null;
            string? sha = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = Str(asset, "name");
                    var url = Str(asset, "browser_download_url");
                    if (name is null || url is null
                        || !name.EndsWith("-win-x64.msi", StringComparison.OrdinalIgnoreCase)
                        || !url.StartsWith("https://github.com/Fortitude-Group/OmnisRouter/releases/download/", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    msiUrl = url;
                    var digest = Str(asset, "digest");
                    if (digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    {
                        sha = digest["sha256:".Length..].ToLowerInvariant();
                    }

                    break;
                }
            }

            return new ReleaseInfo(version, tag, page, msiUrl, sha);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>"v1.3.1", "1.3.1" or "1.3.1-rc.1+abc" to a three-part version; null if it isn't one.</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var s = text.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
        {
            s = s[1..];
        }

        var cut = s.IndexOfAny(['-', '+']);
        if (cut >= 0)
        {
            s = s[..cut];
        }

        if (!Version.TryParse(s, out var v) || v.Major < 0)
        {
            return null;
        }

        return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
    }

    /// <summary>
    /// A local build that was never stamped with a release version (0.0.0, the csproj baseline). These
    /// don't check automatically, so a dev build never nags; the menu's manual check still works.
    /// </summary>
    public static bool IsDevBuild(string? currentVersion) =>
        ParseVersion(currentVersion) is not { } v || v == new Version(0, 0, 0);

    /// <summary>Whether <paramref name="latest"/> is newer than the running version.</summary>
    public static bool IsNewer(ReleaseInfo? latest, string? currentVersion) =>
        latest is not null && (ParseVersion(currentVersion) is not { } current || latest.Version > current);

    /// <summary>
    /// Whether the running exe is the MSI's per-user install (%LOCALAPPDATA%\Programs\OmnisRouter). Only
    /// then is installing the new MSI an in-place upgrade; a zip or dev build gets the release page.
    /// </summary>
    public static bool IsMsiInstall(string? processPath, string localAppData)
    {
        if (string.IsNullOrWhiteSpace(processPath) || string.IsNullOrWhiteSpace(localAppData))
        {
            return false;
        }

        var installDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(localAppData, "Programs", "OmnisRouter")));
        var exeDir = Path.GetDirectoryName(Path.GetFullPath(processPath));
        return exeDir is not null
            && string.Equals(Path.TrimEndingDirectorySeparator(exeDir), installDir, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Fetch the latest release. Null on any failure (fail-open).</summary>
    public static async Task<ReleaseInfo?> GetLatestAsync(HttpClient http, string userAgentVersion, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
            req.Headers.UserAgent.ParseAdd($"OmnisRouter-Tray/{(IsDevBuild(userAgentVersion) ? "dev" : userAgentVersion)}");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            return Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Download the release's MSI into <paramref name="directory"/> and check it against the SHA-256
    /// GitHub published. Throws <see cref="InvalidOperationException"/> when there's no MSI, no hash to
    /// check against, or the hash doesn't match (the partial file is deleted). Returns the MSI's path.
    /// </summary>
    public static async Task<string> DownloadMsiAsync(HttpClient http, ReleaseInfo release, string directory, CancellationToken ct = default)
    {
        if (release.MsiUrl is null)
        {
            throw new InvalidOperationException($"OmnisRouter {release.Tag} has no Windows installer attached.");
        }

        if (release.MsiSha256 is null)
        {
            throw new InvalidOperationException($"GitHub didn't publish a checksum for the {release.Tag} installer, so it can't be verified.");
        }

        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"OmnisRouter-{release.Version.ToString(3)}-win-x64.msi");

        using (var resp = await http.GetAsync(release.MsiUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            resp.EnsureSuccessStatusCode();
            await using var file = File.Create(path);
            await resp.Content.CopyToAsync(file, ct).ConfigureAwait(false);
        }

        string actual;
        await using (var read = File.OpenRead(path))
        {
            actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(read, ct).ConfigureAwait(false));
        }

        if (!string.Equals(actual, release.MsiSha256, StringComparison.Ordinal))
        {
            File.Delete(path);
            throw new InvalidOperationException(
                string.Create(CultureInfo.InvariantCulture, $"The downloaded {release.Tag} installer didn't match its published checksum, so it was deleted and not run."));
        }

        return path;
    }

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
}
