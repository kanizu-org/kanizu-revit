using System;
using System.IO;
using System.Runtime.CompilerServices;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Handover;

public sealed partial class ProjectedHandoverV2Tests
{
    [Fact]
    public void Executor_DeletionDoesNotReadInvalidatedHost()
    {
        string delete = BootstrapMethod("KanizuHandoverV2Executor", "void DeleteOwnedElement(");
        int call = delete.IndexOf("doc.Delete(", StringComparison.Ordinal);
        Assert.True(call > 0);
        Assert.Contains("= elem.Id;", delete.Substring(0, call));
        Assert.DoesNotContain("elem.", delete.Substring(call));
    }

    [Fact]
    public void Executor_HostedUserTagBlocksWallReplacement()
    {
        var (bindings, live) = ApplyInitialFullPair();
        GiveDependents("r1:wall:w1", live, "user-wall-tag");
        var (moved, _) = BuildFullTwelveKindPair(SyntheticModelId, 2, level1FAdopts: "revit-level-uid-1f", wall1ShiftEastM: 0.5d);
        var ex = Assert.Throws<KanizuBootstrapPreflightException>(() => PlanShell(ParseShell(moved), bindings, live));
        Assert.Equal("BS-SYNC-CASCADE-UNOWNED", ex.Code);
        Assert.Contains("user-wall-tag", ex.Message);

        const string coordinator = "KanizuBootstrapSyncCoordinator";
        string policy = BootstrapMethod(coordinator, "bool RequiresDeletionApproval(");
        Assert.Contains("IndependentTag", policy);
        Assert.Contains("CategoryType.Annotation", policy);
        Assert.Contains("RequiresDeletionApproval(dep)", BootstrapMethod(coordinator, "DescribeLiveElement(Element elem, bool"));
        string delete = BootstrapMethod("KanizuHandoverV2Executor", "void DeleteOwnedElement(");
        Assert.Contains("RequiresDeletionApproval(dep)", delete);
        Assert.Contains("!allowedDeletionUniqueIds.Contains(info.UniqueId)", delete);
    }

    [Fact]
    public void Executor_WallResizes150mmTemplateAndVerifies250mmBeforeStamping()
    {
        const double mm = ProjectedHandoverTransform.MetersToFeet / 1000.0d;
        double[] template = { 150 * mm };
        var resized = ProjectedHandoverV2BuildRules.ResizeLayersToThickness(template, -1, 250 * mm, mm);
        Assert.Equal(250 * mm, Assert.Single(resized), precision: 9);
        Assert.Equal(150 * mm, Assert.Single(template));
        Assert.False(ProjectedHandoverV2BuildRules.MatchesThickness(template[0], 250 * mm));
        Assert.True(ProjectedHandoverV2BuildRules.MatchesThickness(resized[0], 250 * mm));
        Assert.True(ProjectedHandoverV2BuildRules.MatchesThickness(249.5 * mm, 250 * mm));
        Assert.False(ProjectedHandoverV2BuildRules.MatchesThickness(248.5 * mm, 250 * mm));

        string wall = BootstrapMethod("KanizuHandoverV2Executor", "Error) BuildWall(");
        int create = wall.IndexOf("Wall.Create(", StringComparison.Ordinal);
        int stamp = wall.IndexOf("StampSyncMetadata(", StringComparison.Ordinal);
        Assert.True(create > 0 && stamp > create);
        Assert.Contains("ResolveTypeWithThickness(", wall.Substring(0, create));
        string validation = wall.Substring(create, stamp - create);
        Assert.Contains("createdWall.Width", validation);
        Assert.Contains("!ProjectedHandoverV2BuildRules.MatchesThickness(", validation);
        Assert.Contains("sub.RollBack()", validation);
    }

    // Revit's native Element lifetime and category APIs cannot run in xUnit. Guard the adapter
    // call sites as well as exercising the planner and layer math above.
    private static string BootstrapMethod(string type, string signature, [CallerFilePath] string source = "")
    {
        string path = Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "..", "src", "RevitGeoSuite.Shell", "Bootstrap", type + ".cs");
        string text = File.ReadAllText(path);
        int start = text.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing {type}.{signature}");
        int end = text.IndexOf("\n    }", start, StringComparison.Ordinal);
        return text.Substring(start, end - start);
    }
}
