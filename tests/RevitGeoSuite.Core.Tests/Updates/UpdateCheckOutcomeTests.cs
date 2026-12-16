using RevitGeoSuite.Core.Updates;
using Xunit;

namespace RevitGeoSuite.Core.Tests.Updates;

public sealed class UpdateCheckOutcomeTests
{
    private static readonly ReleaseVersion Current = new(0, 1, 60);

    private static LatestRelease Release(string tag, bool withInstaller = true)
    {
        string v = tag.TrimStart('v');
        return LatestRelease.Parse(
            withInstaller
                ? UpdateCheckTests.ReleaseJson(tag, $"KanizuRevit-Setup-2024-{v}.exe", $"KanizuRevit-Setup-2024-{v}.exe.minisig")
                : UpdateCheckTests.ReleaseJson(tag),
            "2024");
    }

    private static VerifiedInstaller Downloaded(string version) =>
        new(@"C:\Synthetic\KanizuRevit-Setup-2024-" + version + ".exe", ReleaseVersion.Parse(version)!.Value, "00");

    [Fact]
    public void A_newer_release_with_an_installer_is_offered()
    {
        UpdateCheckOutcome outcome = UpdateCheckOutcome.Decide(Current, Release("v0.1.61"), pending: null, skipped: null);

        Assert.Equal(UpdateCheckKind.Available, outcome.Kind);
        Assert.Equal(new ReleaseVersion(0, 1, 61), outcome.Latest);
        Assert.Equal("KanizuRevit-Setup-2024-0.1.61.exe", outcome.Offer!.InstallerName);
        Assert.Null(outcome.Ready);
    }

    [Theory]
    [InlineData("v0.1.60")]
    [InlineData("v0.1.59")]
    public void The_running_version_or_an_older_release_is_up_to_date(string tag)
    {
        UpdateCheckOutcome outcome = UpdateCheckOutcome.Decide(Current, Release(tag), pending: null, skipped: null);

        Assert.Equal(UpdateCheckKind.UpToDate, outcome.Kind);
        Assert.Equal(Current, outcome.Current);
        Assert.Null(outcome.Offer);
    }

    [Fact]
    public void A_newer_release_without_this_years_installer_is_not_offered()
    {
        UpdateCheckOutcome outcome = UpdateCheckOutcome.Decide(Current, Release("v0.1.61", withInstaller: false), pending: null, skipped: null);

        Assert.Equal(UpdateCheckKind.NoInstallerForYear, outcome.Kind);
        Assert.Equal(new ReleaseVersion(0, 1, 61), outcome.Latest);
        Assert.Null(outcome.Offer);
    }

    [Fact]
    public void No_release_read_is_a_failed_check()
    {
        UpdateCheckOutcome outcome = UpdateCheckOutcome.Decide(Current, latest: null, pending: null, skipped: null);

        Assert.Equal(UpdateCheckKind.Failed, outcome.Kind);
        Assert.Null(outcome.Latest);
    }

    [Fact]
    public void Only_a_check_that_passes_the_skipped_version_skips_it()
    {
        LatestRelease release = Release("v0.1.61");

        Assert.Equal(UpdateCheckKind.Skipped, UpdateCheckOutcome.Decide(Current, release, null, new ReleaseVersion(0, 1, 61)).Kind);
        Assert.Equal(UpdateCheckKind.Available, UpdateCheckOutcome.Decide(Current, release, null, skipped: null).Kind);
    }

    [Fact]
    public void A_downloaded_installer_is_ready_even_offline_unless_a_newer_release_appeared()
    {
        VerifiedInstaller pending = Downloaded("0.1.61");

        UpdateCheckOutcome offline = UpdateCheckOutcome.Decide(Current, latest: null, pending, skipped: null);
        Assert.Equal(UpdateCheckKind.Ready, offline.Kind);
        Assert.Same(pending, offline.Ready);
        Assert.Equal(new ReleaseVersion(0, 1, 61), offline.Latest);

        Assert.Equal(UpdateCheckKind.Ready, UpdateCheckOutcome.Decide(Current, Release("v0.1.61"), pending, null).Kind);
        Assert.Equal(UpdateCheckKind.Available, UpdateCheckOutcome.Decide(Current, Release("v0.1.62"), pending, null).Kind);
        Assert.Equal(UpdateCheckKind.Skipped, UpdateCheckOutcome.Decide(Current, null, pending, new ReleaseVersion(0, 1, 61)).Kind);
    }
}
