using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Storage;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Handover;

/// <summary>Regression tests for the three round-2 review failures on PR #133.</summary>
public sealed partial class ProjectedHandoverV2Tests
{
    // -------------------------------------------------------------------------
    // Failure 1: a key minted for another kind replaced an omitted element
    // -------------------------------------------------------------------------

    [Fact]
    public void R3_GateWithWallKey_InGateOnlyScope_FailsPreflightAndDeletesNothing()
    {
        (KanizuSyncBindingStorePayload bindings, Dictionary<string, LiveRevitElementDescriptor> live) = ApplyInitialFullPair();
        (_, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 2);
        JObject shell = BuildSignedDocument(
            ProjectedHandoverV2Contract.StationShellSchema, "Synthetic Station",
            SyntheticModelId, 2, SyntheticEpsg, complete: false,
            new[] { "gate" }, new[] { GateElement("wall:w2") });
        LoadedKanizuBootstrap loaded = WriteBundleAndLoadManifest(shell, vert, modelId: SyntheticModelId);

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(loaded, new KanizuBootstrapSyncOptions { IncludeShellImport = true }));
        Assert.Contains("wall:w2", ex.Message);
        Assert.Contains("gate:<id>", ex.Message);
        Assert.True(live.ContainsKey("r1:wall:w2"));
        Assert.NotNull(bindings.FindBinding(SyntheticStationUuid, SyntheticModelId, "wall:w2"));
    }

    [Theory]
    [InlineData("w2")]
    [InlineData("gate:")]
    [InlineData("Gate:gt1")]
    public void R3_ElementKeyWithoutItsOwnKindPrefix_Rejected(string key)
    {
        JObject doc = ShellDoc(LevelElement("1F", 10.8d), GateElement(key));
        AssertValidationFails(doc.ToString(Newtonsoft.Json.Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-SYNC-KEY");
    }

    [Theory]
    [InlineData("assembly:a1", false)]
    [InlineData("w2", false)]
    [InlineData("railing:r1", true)]
    [InlineData("wall:w9", true)]
    public void R3_ShellSuppressedKeysMustCarryAShellKind(string suppressedKey, bool accepted)
    {
        JObject doc = BuildSignedDocument(
            ProjectedHandoverV2Contract.StationShellSchema, "Synthetic Station", SyntheticModelId, 1, SyntheticEpsg,
            complete: false, new[] { "level" }, new[] { LevelElement("1F", 10.8d) }, suppressed: new[] { suppressedKey });
        string json = doc.ToString(Newtonsoft.Json.Formatting.None);
        if (accepted)
        {
            Assert.Equal(new[] { suppressedKey }, ProjectedHandoverV2Parser.ParseJson(json, ProjectedHandoverV2Contract.StationShellSchema).Suppressed);
        }
        else
        {
            AssertValidationFails(json, ProjectedHandoverV2Contract.StationShellSchema, "V2-SUPPRESSED");
        }
    }

    [Fact]
    public void R3_VerticalSuppressedShellKind_Rejected()
    {
        (_, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        vert["suppressed"] = new JArray("wall:w1");
        AssertValidationFails(Resign(vert).ToString(Newtonsoft.Json.Formatting.None), ProjectedHandoverV2Contract.VerticalCirculationSchema, "V2-SUPPRESSED");
    }

    [Fact]
    public void R3_OldMappingRecordedForAnotherKind_RefusesReplacement()
    {
        (KanizuSyncBindingStorePayload bindings, Dictionary<string, LiveRevitElementDescriptor> live) = ApplyInitialFullPair();
        KanizuSyncBindingEntry gate = bindings.FindBinding(SyntheticStationUuid, SyntheticModelId, "gate:gt1")!;
        gate.Kind = "wall";
        gate.FacetHashes["geometry"] = "stale";

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            PlanShell(ParseShell(GateOnlyShell()), bindings, live));
        Assert.Equal("BS-SYNC-KIND-MISMATCH", ex.Code);
        Assert.True(live.ContainsKey("r1:gate:gt1"));
    }

    [Fact]
    public void R3_OldMappingWithoutKindOrSchema_StillPlansByKeyPrefix()
    {
        (KanizuSyncBindingStorePayload bindings, Dictionary<string, LiveRevitElementDescriptor> live) = ApplyInitialFullPair();
        KanizuSyncBindingEntry gate = bindings.FindBinding(SyntheticStationUuid, SyntheticModelId, "gate:gt1")!;
        gate.Kind = string.Empty;
        gate.Schema = string.Empty;

        PlannedProjectedV2Element planned = PlanShell(ParseShell(GateOnlyShell()), bindings, live).Elements.Single();
        Assert.Equal(ProjectedV2ElementAction.SkipExisting, planned.Action);
    }

    [Fact]
    public void R3_UniqueIdAlsoClaimedByAnOmittedBinding_IsNotDeleted()
    {
        (KanizuSyncBindingStorePayload bindings, Dictionary<string, LiveRevitElementDescriptor> live) = ApplyInitialFullPair();
        // A stale wall mapping also lists the gate's element; the gate-only sync below changes the gate.
        bindings.FindBinding(SyntheticStationUuid, SyntheticModelId, "wall:w2")!.AdditionalUniqueIds.Add("r1:gate:gt1");
        bindings.FindBinding(SyntheticStationUuid, SyntheticModelId, "gate:gt1")!.FacetHashes["geometry"] = "stale";

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            PlanShell(ParseShell(GateOnlyShell()), bindings, live));
        Assert.Equal("BS-SYNC-CROSS-BINDING", ex.Code);
        Assert.Contains("wall:w2", ex.Message);
    }

    [Theory]
    [InlineData(false, false, "wall:w2")]
    [InlineData(true, false, "wall:w2")]
    [InlineData(false, true, "wall:w2")]
    [InlineData(false, true, "void:vd1")]
    public void ReplacingHostCannotDeleteDependentClaimedByAnotherBinding(bool otherStation, bool otherModel, string claimedBy)
    {
        var (bindings, live) = ApplyInitialFullPair();
        GiveDependents("r1:wall:w1", live, "r1:void:vd1");
        var (shell, vertical) = BuildFullTwelveKindPair(
            SyntheticModelId, 2, level1FAdopts: "revit-level-uid-1f", wall1ShiftEastM: 0.5d);
        var partial = BuildSignedDocument(
            ProjectedHandoverV2Contract.StationShellSchema, "Synthetic Station",
            SyntheticModelId, 2, SyntheticEpsg, complete: false,
            new[] { "wall" }, new[] { Element(shell, "wall:w1") });
        var claim = bindings.Clone().FindBinding(SyntheticStationUuid, SyntheticModelId, claimedBy)!;
        if (otherStation)
        {
            claim.StationUuid = "0ca10ad0-552e-43eb-8241-102fc7c06a56";
        }
        if (otherModel)
        {
            claim.ModelId = "42990109-2dd1-4b70-9497-b70e7fdb37f3";
        }
        if (claimedBy != "void:vd1")
        {
            claim.AdditionalUniqueIds.Add("r1:void:vd1");
        }
        bindings.UpsertBinding(claim);

        // The void is unchanged until Revit's host deletion makes it a replacement.
        var ex = Assert.Throws<KanizuBootstrapPreflightException>(() => ProjectedHandoverV2Planner.PlanAll(
            new[] { (ParseShell(partial), true), (ParseVertical(vertical), true) },
            SyntheticStationUuid, SyntheticModelId, SyntheticTransform(),
            BuildSyntheticTargetLevels(), bindings, Resolver(live)));
        Assert.Equal("BS-SYNC-CROSS-BINDING", ex.Code);
        Assert.Contains("r1:void:vd1", ex.Message);
        Assert.Contains(claimedBy, ex.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReplacingGateChecksOtherModelsOnlyForSharedIds(bool shared)
    {
        var (bindings, live) = ApplyInitialFullPair();
        var gate = bindings.FindBinding(SyntheticStationUuid, SyntheticModelId, "gate:gt1")!;
        gate.FacetHashes["geometry"] = "stale";
        var other = bindings.Clone().FindBinding(SyntheticStationUuid, SyntheticModelId, "gate:gt1")!;
        other.ModelId = "42990109-2dd1-4b70-9497-b70e7fdb37f3";
        if (!shared)
        {
            other.RevitUniqueId = "unrelated-gate";
        }
        bindings.UpsertBinding(other);

        if (shared)
        {
            var ex = Assert.Throws<KanizuBootstrapPreflightException>(() => PlanShell(ParseShell(GateOnlyShell()), bindings, live));
            Assert.Equal("BS-SYNC-CROSS-BINDING", ex.Code);
            Assert.Contains("r1:gate:gt1", ex.Message);
        }
        else
        {
            Assert.Equal(1, PlanShell(ParseShell(GateOnlyShell()), bindings, live).UpdateCount);
        }
    }

    // -------------------------------------------------------------------------
    // Failure 2: an assembly endpoint naming one floor resolved to another
    // -------------------------------------------------------------------------

    [Fact]
    public void R3_EndpointNamingFloorBelow_AtUpperFloorHeight_FailsPreflight()
    {
        (JObject shell, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 2);
        RemoveDeckBranch(vert);
        Element(vert, "assembly:asm-Y")["sync"]!["facets"]!["attrs"]!["flights"]!["y-hi-a"]!["to"] = "F:-1";
        LoadedKanizuBootstrap loaded = WriteBundleAndLoadManifest(shell, Resign(vert), modelId: SyntheticModelId);

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(loaded, new KanizuBootstrapSyncOptions { IncludeShellImport = true, IncludeVerticalImport = true }));
        Assert.Contains("F:-1", ex.Message);
        Assert.Contains("floor 1 at 15.3 m is nearer", ex.Message);
    }

    [Fact]
    public void R3_EndpointNamingFloorBelow_FailsPlanningWithoutPreflight()
    {
        (_, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 2);
        RemoveDeckBranch(vert);
        Element(vert, "assembly:asm-Y")["sync"]!["facets"]!["attrs"]!["flights"]!["y-hi-a"]!["to"] = "F:-1";

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            ProjectedHandoverV2Planner.Plan(ParseVertical(Resign(vert)), SyntheticStationUuid, SyntheticModelId,
                SyntheticTransform(), BuildSyntheticTargetLevels(), null, _ => null));
        Assert.Equal("BS-HO-ASSEMBLY-LEVEL-UNRESOLVED", ex.Code);
        Assert.Contains("F:-1", ex.Message);
    }

    [Fact]
    public void R3_UpperFloorEndpointAtWrongHeight_FailsPreflight()
    {
        (JObject shell, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 2);
        RemoveDeckBranch(vert);
        JObject facets = (JObject)Element(vert, "assembly:asm-Y")["sync"]!["facets"]!;
        facets["geometry"]!["flights"]!["y-hi-a"]!["path"] = new JArray(Pt(6.2, 11, 2.25), Pt(10.4, 11, 3.6));
        LoadedKanizuBootstrap loaded = WriteBundleAndLoadManifest(shell, Resign(vert), modelId: SyntheticModelId);

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(loaded, new KanizuBootstrapSyncOptions { IncludeShellImport = true, IncludeVerticalImport = true }));
        Assert.Contains("'F:1' sits 3.6 m above the base level", ex.Message);
    }

    [Fact]
    public void R3_FloorAndDeckEndpointsAtTheirHeights_ResolveTopLevelByOrdinal()
    {
        (JObject shell, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 2);
        LoadedKanizuBootstrap loaded = WriteBundleAndLoadManifest(shell, vert, modelId: SyntheticModelId);
        KanizuBootstrapHandoverPreflightResult result = KanizuBootstrapHandoverPreflight.Validate(
            loaded, new KanizuBootstrapSyncOptions { IncludeShellImport = true, IncludeVerticalImport = true });

        ProjectedHandoverV2Plan plan = ProjectedHandoverV2Planner.Plan(result.ValidatedVerticalV2!, SyntheticStationUuid,
            SyntheticModelId, SyntheticTransform(), BuildSyntheticTargetLevels(), null, _ => null);
        Assert.Equal("revit-level-uid-2f", plan.Elements.Single(e => e.Kind == "assembly").UpperTargetLevelUniqueId);
    }

    [Theory]
    [InlineData(0.45)]
    [InlineData(1.2)]
    public void R3_SameFloorStep_F0AtBothEnds_PassesAndHasNoUpperLevel(double riseM)
    {
        (JObject shell, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 2);
        Element(vert, "assembly:asm-Y")["sync"]!["facets"] = new JObject
        {
            ["geometry"] = new JObject
            {
                ["flights"] = new JObject
                {
                    ["step"] = new JObject
                    {
                        ["path"] = new JArray(Pt(0, 10, 0.0), Pt(3, 10, riseM)),
                        ["width_m"] = 2.0d,
                        ["tread_m"] = 0.30d,
                        ["riser_m"] = 0.15d,
                    },
                },
                ["landings"] = new JObject(),
            },
            ["type"] = new JObject { ["stairs_type"] = "KNZ_Stair_Concrete" },
            ["attrs"] = new JObject
            {
                ["flights"] = new JObject { ["step"] = new JObject { ["from"] = "F:0", ["to"] = "F:0" } },
                ["landings"] = new JObject(),
            },
            ["rails"] = new JObject { ["step"] = new JObject { ["left"] = "on", ["right"] = "on" } },
        };
        LoadedKanizuBootstrap loaded = WriteBundleAndLoadManifest(shell, Resign(vert), modelId: SyntheticModelId);
        KanizuBootstrapHandoverPreflightResult result = KanizuBootstrapHandoverPreflight.Validate(
            loaded, new KanizuBootstrapSyncOptions { IncludeShellImport = true, IncludeVerticalImport = true });

        ProjectedHandoverV2Plan plan = ProjectedHandoverV2Planner.Plan(result.ValidatedVerticalV2!, SyntheticStationUuid,
            SyntheticModelId, SyntheticTransform(), BuildSyntheticTargetLevels(), null, _ => null);
        Assert.Null(plan.Elements.Single(e => e.Kind == "assembly").UpperTargetLevelUniqueId);
    }

    [Fact]
    public void R3_DeckOnlyTop_KeepsDeckHeightLevelMatch()
    {
        (_, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 2);
        JObject facets = (JObject)Element(vert, "assembly:asm-Y")["sync"]!["facets"]!;
        foreach (string name in new[] { "geometry", "attrs" })
        {
            ((JObject)facets[name]!["flights"]!).Remove("y-hi-a");
        }

        ((JObject)facets["rails"]!).Remove("y-hi-a");

        ProjectedHandoverV2Plan plan = ProjectedHandoverV2Planner.Plan(ParseVertical(Resign(vert)), SyntheticStationUuid,
            SyntheticModelId, SyntheticTransform(), BuildSyntheticTargetLevels(), null, _ => null);
        Assert.Equal("revit-level-uid-2f", plan.Elements.Single(e => e.Kind == "assembly").UpperTargetLevelUniqueId);
    }

    // -------------------------------------------------------------------------
    // Failure 3: an approved reanchor skipped every bound element
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(0d)]
    [InlineData(10d)]
    public void R3_SameModelSameEpsgReanchor_UpdatesBoundElements_UnchangedFrameSkips(double eastShiftM)
    {
        (KanizuSyncBindingStorePayload bindings, Dictionary<string, LiveRevitElementDescriptor> live) = ApplyInitialFullPair();
        (KanizuBootstrapSyncPlan sync, KanizuBootstrapHandoverPreflightResult result, KanizuBootstrapExistingDocumentState state) =
            PlanAdoptedSync(eastShiftM);

        Assert.Equal(
            eastShiftM == 0 ? BootstrapCoordinateAction.SkipUnchangedAdoptedFrame : BootstrapCoordinateAction.UpdateSharedCoordinates,
            sync.CoordinatePlan.Action);
        IReadOnlyList<ProjectedHandoverV2Plan> plans = KanizuBootstrapHandoverPreflight.PlanV2Handovers(
            sync, result, SyntheticStationUuid, SyntheticModelId, state.ExistingLevels, bindings, Resolver(live));

        ProjectedHandoverV2Plan shellPlan = plans.Single(p => p.Document.IsStationShell);
        ProjectedPoint3D gatePoint = shellPlan.Document.Gates.Single().Start;
        double localDxM = (shellPlan.Transform.ToLocalPoint3D(gatePoint, 0).XFeet
            - SyntheticTransform().ToLocalPoint3D(gatePoint, 0).XFeet) * ProjectedHandoverTransform.FeetToMeters;
        Assert.Equal(-eastShiftM, localDxM, 7);

        foreach (PlannedProjectedV2Element element in plans.SelectMany(p => p.Elements).Where(e => e.Kind != "level"))
        {
            if (eastShiftM == 0)
            {
                Assert.Equal(ProjectedV2ElementAction.SkipExisting, element.Action);
            }
            else
            {
                Assert.Equal(ProjectedV2ElementAction.Update, element.Action);
                Assert.Contains("frame", element.ChangedFacets);
            }
        }
    }

    [Fact]
    public void R3_ElementOmittedDuringReanchor_IsRebuiltWhenRedelivered()
    {
        (KanizuSyncBindingStorePayload bindings, Dictionary<string, LiveRevitElementDescriptor> live) = ApplyInitialFullPair();
        HandoverFrameRevision reanchor = new(FrameAt(BaseE + 10), FrameAt(BaseE));

        // Reanchor sync delivers only the gate: the coordinator records the old frame on every unrecorded
        // binding before the adopted anchor moves, and the executor records the new frame on what it builds.
        Assert.Equal(bindings.Bindings.Count, reanchor.StampUnrecordedBindings(bindings));
        ProjectedHandoverV2Plan gateOnly = ProjectedHandoverV2Planner.Plan(ParseShell(GateOnlyShell()), SyntheticStationUuid,
            SyntheticModelId, SyntheticTransform(), BuildSyntheticTargetLevels(), bindings, Resolver(live), frame: reanchor);
        Assert.Equal(ProjectedV2ElementAction.Update, gateOnly.Elements.Single().Action);
        Assert.Equal(reanchor.Current, gateOnly.FrameRevision);
        ApplyRecordingFrame(gateOnly, bindings, live, "r2");

        // Next sync: the document already sits in the new frame.
        HandoverFrameRevision settled = new(reanchor.Current, reanchor.Current);
        (JObject shell, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 3, level1FAdopts: "revit-level-uid-1f");
        IReadOnlyList<ProjectedHandoverV2Plan> plans = ProjectedHandoverV2Planner.PlanAll(
            new[] { (ParseShell(shell), true), (ParseVertical(vert), true) },
            SyntheticStationUuid, SyntheticModelId, SyntheticTransform(), BuildSyntheticTargetLevels(), bindings, Resolver(live), settled);

        foreach (PlannedProjectedV2Element element in plans.SelectMany(p => p.Elements).Where(e => e.Kind != "level"))
        {
            ProjectedV2ElementAction expected = element.SyncKey == "gate:gt1" ? ProjectedV2ElementAction.SkipExisting : ProjectedV2ElementAction.Update;
            Assert.True(expected == element.Action, $"{element.SyncKey}: {element.Action}");
        }
    }

    [Fact]
    public void R3_UnchangedFrame_LeavesLegacyBindingsAndElementsAlone()
    {
        (KanizuSyncBindingStorePayload bindings, Dictionary<string, LiveRevitElementDescriptor> live) = ApplyInitialFullPair();
        string before = KanizuSyncBindingStorePayload.Serialize(bindings);
        HandoverFrameRevision unchanged = new(FrameAt(BaseE), FrameAt(BaseE));

        Assert.Equal(0, unchanged.StampUnrecordedBindings(bindings));
        Assert.Equal(before, KanizuSyncBindingStorePayload.Serialize(bindings));
        Assert.DoesNotContain("frameRevision", before);
        ProjectedHandoverV2Plan plan = ProjectedHandoverV2Planner.Plan(ParseShell(GateOnlyShell()), SyntheticStationUuid,
            SyntheticModelId, SyntheticTransform(), BuildSyntheticTargetLevels(), bindings, Resolver(live), frame: unchanged);
        Assert.Equal(ProjectedV2ElementAction.SkipExisting, plan.Elements.Single().Action);
    }

    [Fact]
    public void R3_UnknownPreviousFrame_RebuildsUnrecordedBindings()
    {
        (KanizuSyncBindingStorePayload bindings, Dictionary<string, LiveRevitElementDescriptor> live) = ApplyInitialFullPair();
        HandoverFrameRevision firstAdoption = new(FrameAt(BaseE), previous: null);

        Assert.Equal(bindings.Bindings.Count, firstAdoption.StampUnrecordedBindings(bindings));
        Assert.All(bindings.Bindings, b => Assert.Equal(HandoverFrameRevision.UnknownRevision, b.FrameRevision));
        ProjectedHandoverV2Plan plan = ProjectedHandoverV2Planner.Plan(ParseShell(GateOnlyShell()), SyntheticStationUuid,
            SyntheticModelId, SyntheticTransform(), BuildSyntheticTargetLevels(), bindings, Resolver(live), frame: firstAdoption);
        Assert.Equal(ProjectedV2ElementAction.Update, plan.Elements.Single().Action);
    }

    [Fact]
    public void R3_FrameRevision_FollowsTheAnchorTheSyncLeavesTheDocumentIn()
    {
        AdoptedBootstrapAnchorSnapshot adopted = Round3AdoptedState().AdoptedAnchor!;
        BootstrapCoordinateSetupPlan skip = new()
        {
            Action = BootstrapCoordinateAction.SkipUnchangedAdoptedFrame,
            ProjectEpsg = (int)SyntheticEpsg,
            EastingMeters = BaseE + 0.0004,
            NorthingMeters = BaseN,
        };
        HandoverFrameRevision kept = HandoverFrameRevision.For(skip, adopted);
        Assert.Equal(HandoverFrameRevision.Of(adopted), kept.Current);
        Assert.False(kept.ChangesFrame);

        BootstrapCoordinateSetupPlan update = new()
        {
            Action = BootstrapCoordinateAction.UpdateSharedCoordinates,
            ProjectEpsg = adopted.ProjectEpsg,
            VerticalDatumEpsg = adopted.VerticalDatumEpsg,
            NorthReference = adopted.NorthReference,
            CombinedScaleFactor = adopted.CombinedScaleFactor,
            MeridianConvergenceRad = adopted.MeridianConvergenceRad,
            EastingMeters = adopted.EastingMeters + 10,
            NorthingMeters = adopted.NorthingMeters,
            ElevationTpMeters = adopted.ElevationTpMeters,
        };
        HandoverFrameRevision moved = HandoverFrameRevision.For(update, adopted);
        Assert.True(moved.ChangesFrame);
        Assert.Equal(HandoverFrameRevision.Of(adopted), moved.Previous);

        // The anchor bootstrap persists after this sync reproduces the revision the next sync starts from.
        update.EastingMeters = adopted.EastingMeters;
        Assert.Equal(HandoverFrameRevision.Of(adopted), HandoverFrameRevision.For(update, null).Current);
    }

    [Fact]
    public void R3_FrameRevision_RoundTripsThroughStorageAndLegacyPayloadsLoad()
    {
        KanizuSyncBindingStorePayload store = new();
        store.UpsertBinding(new KanizuSyncBindingEntry { StationUuid = "s", ModelId = "m", SyncKey = "gate:a", FrameRevision = "epsg=6677;e=1" });
        store.UpsertBinding(new KanizuSyncBindingEntry { StationUuid = "s", ModelId = "m", SyncKey = "gate:b" });

        KanizuSyncBindingStorePayload read = KanizuSyncBindingStorePayload.Deserialize(KanizuSyncBindingStorePayload.Serialize(store))!;
        Assert.Equal("epsg=6677;e=1", read.FindBinding("s", "m", "gate:a")!.FrameRevision);
        Assert.Equal(string.Empty, read.FindBinding("s", "m", "gate:b")!.FrameRevision);
        Assert.True(read.ContentEquals(store, out _));

        KanizuSyncBindingStorePayload changed = read.Clone();
        changed.FindBinding("s", "m", "gate:b")!.FrameRevision = "unknown";
        Assert.False(changed.ContentEquals(store, out _));

        KanizuSyncBindingStorePayload legacy = KanizuSyncBindingStorePayload.Deserialize(
            "{\"schemaVersion\":1,\"streams\":[],\"bindings\":[{\"stationUuid\":\"s\",\"modelId\":\"m\",\"syncKey\":\"gate:c\",\"revitUniqueId\":\"u\"}]}")!;
        Assert.Equal(string.Empty, legacy.Bindings.Single().FrameRevision);
    }

    private static JObject GateOnlyShell() => BuildSignedDocument(
        ProjectedHandoverV2Contract.StationShellSchema, "Synthetic Station",
        SyntheticModelId, 2, SyntheticEpsg, complete: false,
        new[] { "gate" }, new[] { GateElement("gate:gt1") });

    /// <summary>Leaves one upward flight from the landing, so <c>y-hi-a</c> alone names the top level.</summary>
    private static void RemoveDeckBranch(JObject vert)
    {
        JToken facets = Element(vert, "assembly:asm-Y")["sync"]!["facets"]!;
        foreach (string name in new[] { "geometry", "attrs" })
        {
            ((JObject)facets[name]!["flights"]!).Remove("y-hi-b");
        }

        ((JObject)facets["rails"]!).Remove("y-hi-b");
    }

    private static string FrameAt(double eastingM)
    {
        AdoptedBootstrapAnchorSnapshot anchor = Round3AdoptedState().AdoptedAnchor!;
        anchor.EastingMeters = eastingM;
        return HandoverFrameRevision.Of(anchor);
    }

    /// <summary>Mirrors the executor: every built element's binding records the plan's frame.</summary>
    private static void ApplyRecordingFrame(
        ProjectedHandoverV2Plan plan,
        KanizuSyncBindingStorePayload bindings,
        Dictionary<string, LiveRevitElementDescriptor> live,
        string runTag)
    {
        SimulateApply(plan, bindings, live, runTag);
        foreach (PlannedProjectedV2Element element in plan.Elements.Where(e => e.Action != ProjectedV2ElementAction.SkipExisting))
        {
            bindings.FindBinding(plan.StationUuid, plan.ModelId, element.SyncKey)!.FrameRevision = plan.FrameRevision ?? string.Empty;
        }
    }

    /// <summary>Plans a sync into a document adopted at <c>(BaseE, BaseN)</c> from a manifest moved east by <paramref name="eastShiftM"/>.</summary>
    private (KanizuBootstrapSyncPlan Sync, KanizuBootstrapHandoverPreflightResult Result, KanizuBootstrapExistingDocumentState State) PlanAdoptedSync(double eastShiftM)
    {
        (JObject shell, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 2, level1FAdopts: "revit-level-uid-1f");
        WriteBundleAndLoadManifest(shell, vert, modelId: SyntheticModelId);
        string manifestPath = Path.Combine(_bundleDir, KanizuBootstrapContract.ManifestFileName);
        JObject manifest = JObject.Parse(File.ReadAllText(manifestPath));
        manifest["anchorRevision"] = eastShiftM == 0 ? 1 : 2;
        manifest["anchor"]!["eastingM"] = BaseE + eastShiftM;
        File.WriteAllText(manifestPath, manifest.ToString());
        LoadedKanizuBootstrap loaded = KanizuBootstrapManifestLoader.Load(manifestPath);
        KanizuBootstrapSyncOptions options = new()
        {
            Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument,
            IncludeShellImport = true,
            IncludeVerticalImport = true,
            IncludeSiteMapDxf = false,
            IncludeFloorGdbDxfs = false,
            IncludeContextBuildings3D = false,
            AllowReanchor = eastShiftM != 0,
        };
        KanizuBootstrapHandoverPreflightResult result = KanizuBootstrapHandoverPreflight.Validate(loaded, options);
        KanizuBootstrapHandoverPreflight.ValidateHandoverModelsAgainstTarget(result, SyntheticModelId, false);
        KanizuBootstrapExistingDocumentState state = Round3AdoptedState();
        state.LevelAdoptsByManifestLevelId = result.LevelAdoptsByManifestLevelId;
        KanizuBootstrapSyncPlan sync = KanizuBootstrapSyncPlanner.Plan(loaded, options, state, siteMapGeoJsonContentOverride: "{}");
        Assert.All(sync.Levels, l => Assert.Equal(BootstrapLevelAction.ReuseExistingLevel, l.Action));
        return (sync, result, state);
    }

    private static KanizuBootstrapExistingDocumentState Round3AdoptedState()
    {
        static SampledSharedCoordinateTransformSnapshot Sample() => new()
        {
            ActiveProjectLocationName = "Internal",
            ActiveProjectLocationUniqueId = "loc-uid-1",
            SiteLatitudeDeg = 36.0,
            SiteLongitudeDeg = 139.83333333333334,
            SurveyPointEastWestMeters = BaseE,
            SurveyPointNorthSouthMeters = BaseN,
            SurveyPointElevationMeters = 10.8,
        };

        return new KanizuBootstrapExistingDocumentState
        {
            IsPopulatedDocument = true,
            IsGeoreferenced = true,
            ExistingStationUuid = SyntheticStationUuid,
            ExistingStationId = "synthetic",
            ExistingStationName = "Synthetic Station",
            ExistingModelId = SyntheticModelId,
            ExistingProjectEpsg = (int)SyntheticEpsg,
            ExistingVerticalDatumEpsg = 6695,
            ExistingNorthReference = NorthReference.GridNorth,
            AdoptedAnchor = new AdoptedBootstrapAnchorSnapshot
            {
                ProjectEpsg = (int)SyntheticEpsg,
                VerticalDatumEpsg = 6695,
                NorthReference = NorthReference.GridNorth,
                CombinedScaleFactor = 0.9999,
                MeridianConvergenceRad = 0,
                AnchorRevision = 1,
                Latitude = 36.0,
                Longitude = 139.83333333333334,
                EastingMeters = BaseE,
                NorthingMeters = BaseN,
                ElevationTpMeters = 10.8,
            },
            PersistedTransform = Sample(),
            LiveTransform = Sample(),
            ExistingLevels = BuildSyntheticTargetLevels().Select(l => new ExistingBootstrapLevelSnapshot
            {
                ElementId = l.ElementId,
                UniqueId = l.UniqueId,
                InternalElevationMeters = l.ProjectElevationMeters,
                Name = l.Name,
                GisLevelId = l.GisLevelId,
                GisShortName = l.GisShortName,
                GisOrdinal = l.GisOrdinal,
            }).ToList(),
        };
    }
}
