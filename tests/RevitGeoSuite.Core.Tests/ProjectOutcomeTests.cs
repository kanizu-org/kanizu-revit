using RevitGeoSuite.SharedUI.Web.Contracts;
using Xunit;

namespace RevitGeoSuite.Core.Tests;

public sealed class ProjectOutcomeTests
{
    private readonly ProjectOutcome failed = new()
    {
        Kind = "bootstrapSync",
        Outcome = "failed",
        FinishedAtUtc = "2026-03-01T01:00:00Z",
        Detail = "Missing input",
    };

    [Fact]
    public void A_later_native_sync_supersedes_the_cached_window_failure()
    {
        const string finished = "2026-03-01T01:00:01Z";
        ProjectOutcome? latest = ProjectOutcome.WithLastSync(failed, finished);
        Assert.NotNull(latest);
        Assert.Equal("succeeded", latest!.Outcome);
        Assert.Equal(finished, latest.FinishedAtUtc);
        Assert.Null(latest.Detail);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid")]
    [InlineData("2026-03-01T00:59:59Z")]
    [InlineData("2026-03-01T01:00:00Z")]
    public void Keep_the_more_detailed_result_when_a_newer_sync_is_unproven(string? persisted)
    {
        Assert.Same(failed, ProjectOutcome.WithLastSync(failed, persisted));
    }

    [Fact]
    public void Initial_snapshot_reads_persisted_success_only_when_known()
    {
        Assert.Null(ProjectOutcome.WithLastSync(null, null));
        Assert.Null(ProjectOutcome.WithLastSync(null, "invalid"));
        Assert.Equal("succeeded", ProjectOutcome.WithLastSync(null, "2026-03-01T01:00:00Z")?.Outcome);
    }

    [Theory]
    [InlineData("2026-03-01T10:00:01+09:00", true)]
    [InlineData("2026-03-01T01:00:00Z", false)]
    [InlineData("2026-03-01T00:59:59Z", false)]
    [InlineData("invalid", false)]
    public void Only_a_later_job_replaces_the_detailed_sync_outcome(string completedAt, bool wins)
    {
        var job = new HostJobSummaryPayload
        {
            JobType = "floorplan",
            CompletedAtUtc = completedAt,
            Outcome = "cancelled",
            WarningCount = 3,
            Message = "Some files were written",
        };
        var result = ProjectOutcome.WithLatestJob(failed, job);
        if (!wins)
        {
            Assert.Same(failed, result);
            return;
        }
        Assert.Equal(job.JobType, result!.Kind);
        Assert.Equal(job.CompletedAtUtc, result.FinishedAtUtc);
        Assert.Equal(job.Outcome, result.Outcome);
        Assert.Equal(job.WarningCount, result.WarningCount);
        Assert.Equal(job.Message, result.Detail);
    }

    [Fact]
    public void A_job_can_be_the_only_outcome_on_reopen()
    {
        var job = new HostJobSummaryPayload { CompletedAtUtc = "2026-03-01T01:00:00Z", Outcome = "succeeded" };
        Assert.Equal("succeeded", ProjectOutcome.WithLatestJob(null, job)?.Outcome);
        Assert.Same(failed, ProjectOutcome.WithLatestJob(failed, null));
        Assert.Null(ProjectOutcome.WithLatestJob(null, null));
    }
}
