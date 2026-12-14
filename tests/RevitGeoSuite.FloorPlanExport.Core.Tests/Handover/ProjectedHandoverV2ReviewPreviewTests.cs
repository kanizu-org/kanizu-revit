using System.Linq;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Handover;

/// <summary>The RPC review previews level actions with the same handover preflight the coordinator executes.</summary>
public sealed partial class ProjectedHandoverV2Tests
{
    [Fact]
    public void Review_preview_plans_a_v2_adopted_level_exactly_as_execution_does()
    {
        (JObject shellJson, JObject vertJson) = BuildFullTwelveKindPair(
            model: SyntheticModelId,
            seq: 7,
            level1FAdopts: "revit-level-uid-1f");
        LoadedKanizuBootstrap loaded = WriteBundleAndLoadManifest(shellJson, vertJson, modelId: SyntheticModelId);
        KanizuBootstrapSyncOptions options = new()
        {
            Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument,
            IncludeContextBuildings3D = false,
        };

        KanizuBootstrapSyncPlan preview = KanizuBootstrapSyncPlanner.PreviewSyncIntoOpenDocument(loaded, options, DriftedAdoptedLevelDocument());

        KanizuBootstrapExistingDocumentState executed = DriftedAdoptedLevelDocument();
        KanizuBootstrapSyncPlan execution = KanizuBootstrapSyncPlanner.PlanAgainstDocument(
            loaded,
            options,
            executed,
            KanizuBootstrapHandoverPreflight.Validate(loaded, options));

        BootstrapLevelSyncItem previewed = preview.Levels.Single(l => l.LevelId == "lvl-1f");
        BootstrapLevelSyncItem applied = execution.Levels.Single(l => l.LevelId == "lvl-1f");
        Assert.Equal("sync.adopts", previewed.MatchMethod);
        Assert.Equal(501, previewed.MatchedLevelElementId);
        Assert.Equal(applied.Action, previewed.Action);
        Assert.Equal(applied.MatchMethod, previewed.MatchMethod);
        Assert.Equal(applied.MatchedLevelElementId, previewed.MatchedLevelElementId);
        Assert.Equal(
            execution.Levels.Select(l => (l.LevelId, l.Action, l.MatchMethod, l.MatchedLevelElementId)),
            preview.Levels.Select(l => (l.LevelId, l.Action, l.MatchMethod, l.MatchedLevelElementId)));
    }

    /// <summary>A model whose 1F level the handover adopts by UniqueId, renamed and 0.25 m from its manifest elevation.</summary>
    private static KanizuBootstrapExistingDocumentState DriftedAdoptedLevelDocument()
    {
        KanizuBootstrapExistingDocumentState state = new()
        {
            ExistingModelId = SyntheticModelId,
            ExistingStationUuid = SyntheticStationUuid,
        };
        state.ExistingLevels.Add(new ExistingBootstrapLevelSnapshot
        {
            ElementId = 501,
            UniqueId = "revit-level-uid-1f",
            Name = "Ground Renamed",
            InternalElevationMeters = 0.25d,
        });
        return state;
    }
}
