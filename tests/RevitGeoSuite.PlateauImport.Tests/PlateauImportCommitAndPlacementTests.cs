using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

public sealed class PlateauImportCommitAndPlacementTests
{
    [Fact]
    public void Commit_refusal_rolls_back_clay_after_recording_state()
    {
        var host = new FakeClayHost();
        var cells = ClayFixtures.Cells(ClayFixtures.Shape("one", PlateauFeatureType.Building, ClayFixtures.Rect(1, 1, 10, 10)));
        Assert.Throws<OperationCanceledException>(() => PlateauClayCellRefresh.Run(host, cells, new List<string>(),
            tryCommit: () => { Assert.NotEmpty(host.Model); return false; }));
        Assert.Empty(host.Model);
        Assert.Equal(0, host.Count("assimilate"));
    }

    [Fact]
    public void Detailed_and_online_groups_test_commit_once_after_all_inner_transactions()
    {
        var log = new List<string>();
        Assert.Throws<OperationCanceledException>(() => PlateauImportCommit.InGroup(
            () => { log.Add("stage"); return 1; }, () => log.Add("assimilate"), () => log.Add("rollback"),
            CancellationToken.None, () => { log.Add("gate"); return false; }));
        Assert.Equal(new[] { "stage", "gate", "rollback" }, log);
    }

    [Fact]
    public async Task Placement_refusals_retain_their_code_through_both_ground_stage_wrappers()
    {
        var error = new RpcFailureException(PlateauContextCodes.Stale, "changed");
        Assert.Same(error, Assert.Throws<RpcFailureException>(() => PlateauGroundImportHandler.RunStage<int>("write", () => throw error)));
        Assert.Same(error, await Assert.ThrowsAsync<RpcFailureException>(() =>
            PlateauGroundImportHandler.RunStageAsync("load", () => Task.FromException<int>(error))));
    }
}
