using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using RevitGeoSuite.Core.Updates;
using Xunit;

namespace RevitGeoSuite.Core.Tests.Updates;

public sealed class UpdateCheckTests : IDisposable
{
    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "kanizu-update-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_scratch))
        {
            Directory.Delete(_scratch, recursive: true);
        }
    }

    [Theory]
    [InlineData("0.1.5", 0, 1, 5)]
    [InlineData("v0.1.57", 0, 1, 57)]
    [InlineData("v12.0.3", 12, 0, 3)]
    public void Versions_read_with_or_without_the_tag_prefix(string text, int major, int minor, int build)
    {
        Assert.Equal(new ReleaseVersion(major, minor, build), ReleaseVersion.Parse(text));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0.1")]
    [InlineData("0.1.5.0")]
    [InlineData("0.1.x")]
    [InlineData("0.1.-5")]
    [InlineData("0.1.5-beta")]
    [InlineData("V0.1.5")]
    public void Anything_else_is_no_version(string? text)
    {
        Assert.Null(ReleaseVersion.Parse(text));
    }

    [Fact]
    public void Versions_compare_by_number_not_text()
    {
        Assert.True(ReleaseVersion.Parse("0.1.10") > ReleaseVersion.Parse("0.1.9"));
        Assert.True(ReleaseVersion.Parse("0.2.0") > ReleaseVersion.Parse("0.1.99"));
        Assert.True(ReleaseVersion.Parse("1.0.0") > ReleaseVersion.Parse("0.9.9"));
        Assert.True(ReleaseVersion.Parse("0.1.5") == ReleaseVersion.Parse("v0.1.5"));
    }

    internal static string ReleaseJson(string tag, params string[] assets) =>
        JsonConvert.SerializeObject(new
        {
            tag_name = tag,
            name = "Kanizu Revit " + tag,
            draft = false,
            assets = assets.Select(name => new
            {
                name,
                browser_download_url = $"https://github.com/kanizu-org/kanizu-revit/releases/download/{tag}/{name}",
            }),
        });

    private static string FullRelease(string tag)
    {
        string v = tag.TrimStart('v');
        return ReleaseJson(
            tag,
            $"KanizuRevit-Setup-2024-{v}.exe",
            $"KanizuRevit-Setup-2024-{v}.exe.minisig",
            $"KanizuRevit-Setup-2027-{v}.exe",
            $"KanizuRevit-Setup-2027-{v}.exe.minisig");
    }

    [Theory]
    [InlineData("2024")]
    [InlineData("2027")]
    public void The_release_offers_the_installer_for_the_running_revit_year(string year)
    {
        LatestRelease release = LatestRelease.Parse(FullRelease("v0.1.6"), year);

        Assert.Equal(new ReleaseVersion(0, 1, 6), release.Version);
        Assert.Equal($"KanizuRevit-Setup-{year}-0.1.6.exe", release.Offer!.InstallerName);
        Assert.EndsWith($"/v0.1.6/KanizuRevit-Setup-{year}-0.1.6.exe", release.Offer.InstallerUrl.AbsoluteUri);
        Assert.EndsWith($"/v0.1.6/KanizuRevit-Setup-{year}-0.1.6.exe.minisig", release.Offer.SignatureUrl.AbsoluteUri);
    }

    [Fact]
    public void A_year_without_an_installer_or_without_its_signature_gets_no_offer()
    {
        Assert.Null(LatestRelease.Parse(FullRelease("v0.1.6"), "2025.5").Offer);
        Assert.Null(LatestRelease.Parse(ReleaseJson("v0.1.6", "KanizuRevit-Setup-2024-0.1.6.exe"), "2024").Offer);
        Assert.Null(LatestRelease.Parse(ReleaseJson("v0.1.6", "KanizuRevit-Setup-2024-0.1.5.exe", "KanizuRevit-Setup-2024-0.1.5.exe.minisig"), "2024").Offer);
    }

    [Fact]
    public void A_non_https_asset_url_is_ignored()
    {
        string json = FullRelease("v0.1.6").Replace("https://", "http://");
        Assert.Null(LatestRelease.Parse(json, "2024").Offer);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"tag_name\":\"nightly\"}")]
    public void A_body_that_is_not_a_versioned_release_is_malformed(string json)
    {
        Assert.Throws<FormatException>(() => LatestRelease.Parse(json, "2024"));
    }

    [Theory]
    [InlineData("0.1.6", null, UpdateStatus.UpToDate)]
    [InlineData("0.1.7", null, UpdateStatus.UpToDate)]
    [InlineData("0.1.5", null, UpdateStatus.Available)]
    [InlineData("0.1.5", "0.1.6", UpdateStatus.Skipped)]
    [InlineData("0.1.5", "0.1.4", UpdateStatus.Available)]
    public void The_status_compares_with_the_running_and_skipped_versions(string current, string? skipped, UpdateStatus expected)
    {
        LatestRelease release = LatestRelease.Parse(FullRelease("v0.1.6"), "2024");
        Assert.Equal(expected, release.StatusFor(ReleaseVersion.Parse(current)!.Value, ReleaseVersion.Parse(skipped)));
    }

    [Fact]
    public void A_newer_release_without_this_years_installer_says_so()
    {
        LatestRelease release = LatestRelease.Parse(FullRelease("v0.1.6"), "2026");
        Assert.Equal(UpdateStatus.NoInstallerForYear, release.StatusFor(new ReleaseVersion(0, 1, 5), null));
    }

    [Fact]
    public void Skip_is_remembered_per_version()
    {
        var store = new UpdateSettingsStore(Path.Combine(_scratch, "settings", "update-settings.json"));
        Assert.Null(store.LoadSkipped());

        store.SaveSkipped(new ReleaseVersion(0, 1, 6));
        Assert.Equal(new ReleaseVersion(0, 1, 6), new UpdateSettingsStore(Path.Combine(_scratch, "settings", "update-settings.json")).LoadSkipped());

        store.SaveSkipped(new ReleaseVersion(0, 1, 7));
        Assert.Equal(new ReleaseVersion(0, 1, 7), store.LoadSkipped());
    }

    [Fact]
    public void An_unreadable_settings_file_skips_nothing()
    {
        string path = Path.Combine(_scratch, "update-settings.json");
        Directory.CreateDirectory(_scratch);
        File.WriteAllText(path, "{ not json");
        Assert.Null(new UpdateSettingsStore(path).LoadSkipped());
    }

    private static UpdateOffer Offer() =>
        new(
            MinisignTests.Version,
            MinisignTests.InstallerName,
            new Uri("https://example.test/" + MinisignTests.InstallerName),
            new Uri("https://example.test/" + MinisignTests.InstallerName + ".minisig"));

    private static Func<Uri, Stream, CancellationToken, Task> Serve(byte[] installer, string signatureFile) =>
        (uri, destination, _) =>
        {
            byte[] body = uri.AbsolutePath.EndsWith(".minisig", StringComparison.Ordinal)
                ? File.ReadAllBytes(MinisignTests.TestData(signatureFile))
                : installer;
            return destination.WriteAsync(body, 0, body.Length);
        };

    [Fact]
    public async Task A_signed_download_is_kept_and_found_again_after_a_restart()
    {
        var folder = new UpdateFolder(_scratch);
        byte[] payload = File.ReadAllBytes(MinisignTests.TestData("payload.bin"));

        VerifiedInstaller installer = await folder.DownloadAsync(Offer(), MinisignTests.TestKey(), Serve(payload, "payload.bin.minisig"), CancellationToken.None);

        Assert.Equal(Path.Combine(_scratch, MinisignTests.InstallerName), installer.Path);
        Assert.Equal(64, installer.Sha256.Length);
        Assert.Equal(installer.Sha256, new UpdateFolder(_scratch).FindPending(new ReleaseVersion(0, 1, 4), "2024", MinisignTests.TestKey())?.Sha256);
    }

    [Fact]
    public async Task A_tampered_download_is_deleted_and_refused()
    {
        var folder = new UpdateFolder(_scratch);
        byte[] payload = File.ReadAllBytes(MinisignTests.TestData("payload.bin"));
        payload[3] ^= 0xFF;

        var error = await Assert.ThrowsAsync<UpdateVerificationException>(
            () => folder.DownloadAsync(Offer(), MinisignTests.TestKey(), Serve(payload, "payload.bin.minisig"), CancellationToken.None));

        Assert.Equal(SignatureCheck.BadSignature, error.Check);
        Assert.Empty(Directory.GetFiles(_scratch));
    }

    [Fact]
    public async Task A_download_signed_with_another_key_is_deleted_and_refused()
    {
        var folder = new UpdateFolder(_scratch);
        byte[] payload = File.ReadAllBytes(MinisignTests.TestData("payload.bin"));

        var error = await Assert.ThrowsAsync<UpdateVerificationException>(
            () => folder.DownloadAsync(Offer(), MinisignTests.TestKey(), Serve(payload, "other-key.minisig"), CancellationToken.None));

        Assert.Equal(SignatureCheck.WrongKey, error.Check);
        Assert.Empty(Directory.GetFiles(_scratch));
    }

    [Fact]
    public async Task A_pending_installer_that_is_not_newer_or_was_changed_is_deleted()
    {
        byte[] payload = File.ReadAllBytes(MinisignTests.TestData("payload.bin"));
        await new UpdateFolder(_scratch).DownloadAsync(Offer(), MinisignTests.TestKey(), Serve(payload, "payload.bin.minisig"), CancellationToken.None);

        Assert.Null(new UpdateFolder(_scratch).FindPending(new ReleaseVersion(0, 1, 5), "2024", MinisignTests.TestKey()));
        Assert.Empty(Directory.GetFiles(_scratch));

        await new UpdateFolder(_scratch).DownloadAsync(Offer(), MinisignTests.TestKey(), Serve(payload, "payload.bin.minisig"), CancellationToken.None);
        File.AppendAllText(Path.Combine(_scratch, MinisignTests.InstallerName), "x");
        Assert.Null(new UpdateFolder(_scratch).FindPending(new ReleaseVersion(0, 1, 4), "2024", MinisignTests.TestKey()));
        Assert.Empty(Directory.GetFiles(_scratch));
    }

    [Fact]
    public void The_exit_script_waits_for_revit_checks_the_hash_and_quotes_the_path()
    {
        var installer = new VerifiedInstaller(@"C:\Users\O'Brien\AppData\Local\KanizuRevit\updates\KanizuRevit-Setup-2024-0.1.6.exe", new ReleaseVersion(0, 1, 6), new string('A', 64));

        string script = InstallOnExitScript.Build(4242, installer);

        Assert.Contains("Wait-Process -Id 4242", script);
        Assert.Contains(@"$path = 'C:\Users\O''Brien\AppData\Local\KanizuRevit\updates\KanizuRevit-Setup-2024-0.1.6.exe'", script);
        Assert.Contains($"if ($hash -ne '{new string('A', 64)}') {{ exit 1 }}", script);
        Assert.True(script.IndexOf("ComputeHash", StringComparison.Ordinal) < script.IndexOf("Start-Process", StringComparison.Ordinal));
    }
}
