using System.Net;
using System.Security.Cryptography;
using OmnisRouter.LocalProxy;

namespace OmnisRouter.LocalProxy.Tests;

public class UpdateCheckTests
{
    private const string MsiUrl = "https://github.com/Fortitude-Group/OmnisRouter/releases/download/v1.4.0/OmnisRouter-1.4.0-win-x64.msi";

    private static string ReleaseJson(
        string tag = "v1.4.0",
        bool prerelease = false,
        bool draft = false,
        string msiName = "OmnisRouter-1.4.0-win-x64.msi",
        string msiUrl = MsiUrl,
        string? digest = "sha256:ABCDEF") =>
        $$"""
        {
          "tag_name": "{{tag}}",
          "html_url": "https://github.com/Fortitude-Group/OmnisRouter/releases/tag/{{tag}}",
          "draft": {{(draft ? "true" : "false")}},
          "prerelease": {{(prerelease ? "true" : "false")}},
          "assets": [
            { "name": "omnisrouter-{{tag}}-win-x64.zip", "browser_download_url": "https://github.com/Fortitude-Group/OmnisRouter/releases/download/{{tag}}/z.zip", "digest": "sha256:00" },
            { "name": "{{msiName}}", "browser_download_url": "{{msiUrl}}"{{(digest is null ? "" : $", \"digest\": \"{digest}\"")}} }
          ]
        }
        """;

    [Fact]
    public void Parses_the_version_page_msi_and_its_checksum()
    {
        var r = UpdateCheck.Parse(ReleaseJson())!;

        Assert.Equal(new Version(1, 4, 0), r.Version);
        Assert.Equal("v1.4.0", r.Tag);
        Assert.Equal("https://github.com/Fortitude-Group/OmnisRouter/releases/tag/v1.4.0", r.PageUrl);
        Assert.Equal(MsiUrl, r.MsiUrl);
        Assert.Equal("abcdef", r.MsiSha256);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Ignores_prereleases_and_drafts(bool prerelease, bool draft)
    {
        Assert.Null(UpdateCheck.Parse(ReleaseJson(prerelease: prerelease, draft: draft)));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{ "tag_name": "latest" }""")]
    public void Garbage_is_no_update(string json)
    {
        Assert.Null(UpdateCheck.Parse(json));
    }

    [Fact]
    public void An_msi_hosted_anywhere_else_is_ignored()
    {
        var r = UpdateCheck.Parse(ReleaseJson(msiUrl: "https://evil.example/OmnisRouter-1.4.0-win-x64.msi"))!;
        Assert.Null(r.MsiUrl);
    }

    [Fact]
    public void A_release_without_a_digest_has_no_checksum()
    {
        Assert.Null(UpdateCheck.Parse(ReleaseJson(digest: null))!.MsiSha256);
    }

    [Theory]
    [InlineData("v1.3.1", 1, 3, 1)]
    [InlineData("1.3.1", 1, 3, 1)]
    [InlineData("1.4", 1, 4, 0)]
    [InlineData("1.4.0-rc.1+abc", 1, 4, 0)]
    public void Parses_versions(string text, int major, int minor, int build)
    {
        Assert.Equal(new Version(major, minor, build), UpdateCheck.ParseVersion(text));
    }

    [Theory]
    [InlineData("1.3.1", true)]
    [InlineData("1.4.0", false)]
    [InlineData("1.5.0", false)]
    [InlineData("1.3.9", true)]
    [InlineData("0.3.8", true)]
    [InlineData("", true)]
    public void Newer_than_the_running_version(string current, bool expected)
    {
        var latest = UpdateCheck.Parse(ReleaseJson())!;
        Assert.Equal(expected, UpdateCheck.IsNewer(latest, current));
    }

    [Fact]
    public void No_release_is_never_newer()
    {
        Assert.False(UpdateCheck.IsNewer(null, "1.0.0"));
    }

    [Theory]
    [InlineData("0.0.0", true)]
    [InlineData("", true)]
    [InlineData(null, true)]
    [InlineData("1.3.1", false)]
    public void Unstamped_local_builds_are_dev_builds(string? version, bool expected)
    {
        Assert.Equal(expected, UpdateCheck.IsDevBuild(version));
    }

    [Theory]
    [InlineData(@"C:\Users\a\AppData\Local\Programs\OmnisRouter\OmnisRouter.Tray.exe", true)]
    [InlineData(@"C:\Users\a\AppData\Local\Programs\omnisrouter\OmnisRouter.Tray.exe", true)]
    [InlineData(@"C:\src\OmnisRouter\bin\Debug\OmnisRouter.Tray.exe", false)]
    [InlineData(@"C:\Users\a\AppData\Local\Programs\OmnisRouter\sub\OmnisRouter.Tray.exe", false)]
    [InlineData("", false)]
    public void Knows_when_it_was_installed_by_the_msi(string exe, bool expected)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;   // Windows paths; the tray only runs there
        }

        Assert.Equal(expected, UpdateCheck.IsMsiInstall(exe, @"C:\Users\a\AppData\Local"));
    }

    [Fact]
    public async Task Downloads_an_msi_that_matches_its_checksum()
    {
        var bytes = "fake msi"u8.ToArray();
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var release = new ReleaseInfo(new Version(1, 4, 0), "v1.4.0", "p", MsiUrl, sha);
        var dir = TempDir();

        var path = await UpdateCheck.DownloadMsiAsync(new HttpClient(new Serve(bytes)), release, dir);

        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.EndsWith("OmnisRouter-1.4.0-win-x64.msi", path, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deletes_and_refuses_an_msi_that_does_not_match()
    {
        var release = new ReleaseInfo(new Version(1, 4, 0), "v1.4.0", "p", MsiUrl, new string('0', 64));
        var dir = TempDir();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => UpdateCheck.DownloadMsiAsync(new HttpClient(new Serve("tampered"u8.ToArray())), release, dir));
        Assert.Empty(Directory.GetFiles(dir));
    }

    [Fact]
    public async Task Refuses_to_download_without_a_checksum()
    {
        var release = new ReleaseInfo(new Version(1, 4, 0), "v1.4.0", "p", MsiUrl, null);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => UpdateCheck.DownloadMsiAsync(new HttpClient(new Serve([1])), release, TempDir()));
    }

    [Fact]
    public async Task A_failed_check_is_no_update()
    {
        var http = new HttpClient(new Serve([], HttpStatusCode.Forbidden));
        Assert.Null(await UpdateCheck.GetLatestAsync(http, "1.3.1"));
    }

    [Fact]
    public async Task Check_reads_the_latest_release()
    {
        var http = new HttpClient(new Serve(System.Text.Encoding.UTF8.GetBytes(ReleaseJson())));
        var r = await UpdateCheck.GetLatestAsync(http, "1.3.1");
        Assert.Equal(new Version(1, 4, 0), r!.Version);
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "omnisrouter-update-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private sealed class Serve(byte[] body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(body) });
    }
}
