using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Storage;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;
using RevitGeoSuite.Verticals.Handover;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Handover;

/// <summary>Regression tests for the eight round-1 audit blockers on PR #133 (one probe per test).</summary>
public sealed partial class ProjectedHandoverV2Tests
{
    private const string IsoLikeId = "2024-05-01T12:00:00Z";

    // -------------------------------------------------------------------------
    // Blocker 1: suppression conflicts and incomplete-scope deletion cascades
    // -------------------------------------------------------------------------

    [Fact]
    public void R2_SuppressedKeyAlsoDeliveredAsElement_Rejected()
    {
        JObject doc = BuildSignedDocument(
            ProjectedHandoverV2Contract.StationShellSchema,
            "Synthetic Station",
            SyntheticModelId,
            1,
            SyntheticEpsg,
            complete: false,
            new[] { "level", "wall" },
            new[] { LevelElement("1F", 10.8d), WallElement("wall:w1", Pt(0, 0, 0), Pt(10, 0, 0)) },
            suppressed: new[] { "wall:w1" });

        AssertValidationFails(doc.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-SUPPRESSED-CONFLICT");
    }

    [Fact]
    public void R2_WallReplacementInIncompleteScope_WouldDeleteOmittedHostedOpening_Rejected()
    {
        (KanizuSyncBindingStorePayload bindings, Dictionary<string, LiveRevitElementDescriptor> live) = ApplyInitialFullPair();
        GiveDependents("r1:wall:w1", live, "r1:opening:op1");

        // The partial scope moves wall:w1 but does not deliver opening:op1, which Revit would delete with the wall.
        ProjectedHandoverV2Document partial = ParseShell(BuildSignedDocument(
            ProjectedHandoverV2Contract.StationShellSchema,
            "Synthetic Station",
            SyntheticModelId,
            2,
            SyntheticEpsg,
            complete: false,
            new[] { "level", "wall" },
            new[] { LevelElement("1F", 10.8d), WallElement("wall:w1", Pt(0.5, 0, 0), Pt(10.5, 0, 0)) }));

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() => PlanShell(partial, bindings, live));
        Assert.Equal("BS-SYNC-CASCADE-SCOPE", ex.Code);
        Assert.Contains("opening:op1", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void R2_WallReplacementWithSuppressedHostedOpening_Rejected()
    {
        (KanizuSyncBindingStorePayload bindings, Dictionary<string, LiveRevitElementDescriptor> live) = ApplyInitialFullPair();
        GiveDependents("r1:wall:w1", live, "r1:opening:op1");

        ProjectedHandoverV2Document partial = ParseShell(BuildSignedDocument(
            ProjectedHandoverV2Contract.StationShellSchema,
            "Synthetic Station",
            SyntheticModelId,
            2,
            SyntheticEpsg,
            complete: false,
            new[] { "level", "wall" },
            new[] { LevelElement("1F", 10.8d), WallElement("wall:w1", Pt(0.5, 0, 0), Pt(10.5, 0, 0)) },
            suppressed: new[] { "opening:op1" }));

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() => PlanShell(partial, bindings, live));
        Assert.Equal("BS-SYNC-CASCADE-SCOPE", ex.Code);
    }

    [Fact]
    public void R2_WallReplacementThatWouldDeleteUnboundUserElement_Rejected()
    {
        (KanizuSyncBindingStorePayload bindings, Dictionary<string, LiveRevitElementDescriptor> live) = ApplyInitialFullPair();
        GiveDependents("r1:wall:w1", live, "user-placed-door");

        (JObject shellMoved, _) = BuildFullTwelveKindPair(SyntheticModelId, 2, level1FAdopts: "revit-level-uid-1f", wall1ShiftEastM: 0.5d);
        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() => PlanShell(ParseShell(shellMoved), bindings, live));
        Assert.Equal("BS-SYNC-CASCADE-UNOWNED", ex.Code);
    }

    [Fact]
    public void R2_CascadeIntoOtherDocument_ReplacesDeliveredDependentAndFailsWhenItIsNotDelivered()
    {
        (KanizuSyncBindingStorePayload bindings, Dictionary<string, LiveRevitElementDescriptor> live) = ApplyInitialFullPair();
        GiveDependents("r1:wall:w1", live, "r1:void:vd1");
        (JObject shellMoved, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 2, level1FAdopts: "revit-level-uid-1f", wall1ShiftEastM: 0.5d);

        // Both documents delivered: the otherwise unchanged void is rebuilt with its host.
        IReadOnlyList<ProjectedHandoverV2Plan> plans = ProjectedHandoverV2Planner.PlanAll(
            new[] { (ParseShell(shellMoved), true), (ParseVertical(vert), true) },
            SyntheticStationUuid,
            SyntheticModelId,
            SyntheticTransform(),
            BuildSyntheticTargetLevels(),
            bindings,
            Resolver(live));
        PlannedProjectedV2Element voidPlan = plans[1].Elements.Single(e => e.SyncKey == "void:vd1");
        Assert.Equal(ProjectedV2ElementAction.Update, voidPlan.Action);
        Assert.Contains("host", voidPlan.ChangedFacets);
        Assert.Equal(new[] { "r1:void:vd1" }, voidPlan.PreviousUniqueIdsToDelete);

        // Shell alone: the void's owner is not in this sync.
        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() => PlanShell(ParseShell(shellMoved), bindings, live));
        Assert.Equal("BS-SYNC-CASCADE-SCOPE", ex.Code);
    }

    // -------------------------------------------------------------------------
    // Blocker 2: level-only change
    // -------------------------------------------------------------------------

    [Fact]
    public void R2_GateMovedFrom1FTo2FWithUnchangedHashes_PlansUpdate()
    {
        (KanizuSyncBindingStorePayload bindings, Dictionary<string, LiveRevitElementDescriptor> live) = ApplyInitialFullPair();
        (JObject moved, _) = BuildFullTwelveKindPair(SyntheticModelId, 2, level1FAdopts: "revit-level-uid-1f", gateLevel: "2F");
        ProjectedHandoverV2Document shell = ParseShell(moved);

        KanizuSyncBindingEntry before = bindings.FindBinding(SyntheticStationUuid, SyntheticModelId, "gate:gt1")!;
        Assert.True(before.FacetHashesMatch(shell.Gates.Single().Sync.Hashes));

        ProjectedHandoverV2Plan plan = PlanShell(shell, bindings, live);
        PlannedProjectedV2Element gate = plan.Elements.Single(e => e.SyncKey == "gate:gt1");
        Assert.Equal(ProjectedV2ElementAction.Update, gate.Action);
        Assert.Equal(new[] { "level" }, gate.ChangedFacets);
        Assert.Equal("revit-level-uid-2f", gate.TargetLevel.UniqueId);
        Assert.Equal(1, plan.UpdateCount);
    }

    // -------------------------------------------------------------------------
    // Blocker 3: whitespace and control characters in keys and labels
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("gate:gt1 ")]
    [InlineData(" gate:gt1")]
    [InlineData("gate:\u0007gt1")]
    public void R2_SyncKeyWithWhitespaceOrControlCharacter_Rejected(string key)
    {
        JObject doc = ShellDoc(LevelElement("1F", 10.8d), GateElement(key));
        AssertValidationFails(doc.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-SYNC-KEY");
    }

    [Fact]
    public void R2_KeysThatDifferOnlyByTrailingSpace_NeverCollapse()
    {
        JObject doc = ShellDoc(LevelElement("1F", 10.8d), GateElement("gate:gt1"), GateElement("gate:gt1 ", id: "gt1-dup"));
        AssertValidationFails(doc.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-SYNC-KEY");
    }

    [Fact]
    public void R2_LevelLabelWithTrailingSpace_Rejected()
    {
        JObject doc = ShellDoc(LevelElement("1F", 10.8d), GateElement("gate:gt1", level: "1F "));
        AssertValidationFails(doc.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-ELEMENT-LEVEL");
    }

    [Fact]
    public void R2_LevelLabelsThatDifferOnlyByCase_Rejected()
    {
        JObject doc = ShellDoc(LevelElement("1F", 10.8d), LevelElement("1f", 10.8d));
        AssertValidationFails(doc.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-LEVEL-DUPLICATE");
    }

    [Fact]
    public void R2_AssemblyChildLabelWithTrailingSpace_Rejected()
    {
        (_, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        JObject asm = Element(vert, "assembly:asm-Y");
        foreach (string facet in new[] { "geometry", "attrs" })
        {
            JObject flights = (JObject)asm["sync"]!["facets"]![facet]!["flights"]!;
            flights.Property("y-lo")!.Replace(new JProperty("y-lo ", flights["y-lo"]!));
        }

        JObject rails = (JObject)asm["sync"]!["facets"]!["rails"]!;
        rails.Property("y-lo")!.Replace(new JProperty("y-lo ", rails["y-lo"]!));
        AssertValidationFails(Resign(vert).ToString(Formatting.None), ProjectedHandoverV2Contract.VerticalCirculationSchema, "V2-ASSEMBLY-LABEL");
    }

    // -------------------------------------------------------------------------
    // Blocker 4: assembly endpoints
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("D:999m")]
    [InlineData("D:0m")]
    [InlineData("D:-4.5m")]
    [InlineData("D:NaNm")]
    [InlineData("D:4.6m")]
    [InlineData("F:+1")]
    [InlineData("F:1.0")]
    [InlineData("L:nowhere")]
    public void R2_InvalidAssemblyEndpoint_RejectedByParser(string endpoint)
    {
        (_, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        Element(vert, "assembly:asm-Y")["sync"]!["facets"]!["attrs"]!["flights"]!["y-hi-b"]!["to"] = endpoint;

        ProjectedHandoverV2ValidationException ex = Assert.Throws<ProjectedHandoverV2ValidationException>(() =>
            ProjectedHandoverV2Parser.ParseJson(Resign(vert).ToString(Formatting.None), ProjectedHandoverV2Contract.VerticalCirculationSchema));
        Assert.StartsWith("V2-ASSEMBLY-", ex.Code, StringComparison.Ordinal);
    }

    [Fact]
    public void R2_DeckEndpointMatchingFlightEndHeight_Accepted()
    {
        (_, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        Element(vert, "assembly:asm-Y")["sync"]!["facets"]!["attrs"]!["flights"]!["y-hi-b"]!["to"] = "D:4.50m";

        ProjectedHandoverV2Document doc = ProjectedHandoverV2Parser.ParseJson(Resign(vert).ToString(Formatting.None), ProjectedHandoverV2Contract.VerticalCirculationSchema);
        Assert.Equal(4.5d, doc.Assemblies.Single().Flights["y-hi-b"].To.DeltaHeightMeters!.Value, precision: 6);
    }

    [Fact]
    public void R2_FloorEndpointOrdinalMissingFromManifest_RejectedByPreflight()
    {
        (JObject shell, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        Element(vert, "assembly:asm-Y")["sync"]!["facets"]!["attrs"]!["flights"]!["y-hi-a"]!["to"] = "F:999";
        LoadedKanizuBootstrap loaded = WriteBundleAndLoadManifest(shell, Resign(vert), modelId: SyntheticModelId);

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(loaded, new KanizuBootstrapSyncOptions { IncludeShellImport = true, IncludeVerticalImport = true }));
        Assert.Equal("BS-HO-VERTICAL-SEMANTIC", ex.Code);
        Assert.Contains("F:999", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void R2_AssemblyTopFloorWithoutUniqueRevitLevel_FailsInsteadOfGuessing()
    {
        (_, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        List<ProjectedV2TargetLevel> levels = BuildSyntheticTargetLevels();
        levels[2] = new ProjectedV2TargetLevel(103, "revit-level-uid-2f", "2F", 4.5d * ProjectedHandoverTransform.MetersToFeet, "lvl-2f", "2F", gisOrdinal: null, new[] { "2F" });

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            ProjectedHandoverV2Planner.Plan(ParseVertical(vert), SyntheticStationUuid, SyntheticModelId, SyntheticTransform(), levels, null, _ => null));
        Assert.Equal("BS-HO-ASSEMBLY-LEVEL-UNRESOLVED", ex.Code);
    }

    // -------------------------------------------------------------------------
    // Blocker 5: geometry
    // -------------------------------------------------------------------------

    [Fact]
    public void R2_VerticalOnlyOrZeroLengthWall_Rejected()
    {
        AssertValidationFails(ShellDoc(LevelElement("1F", 10.8d), WallElement("wall:v", Pt(0, 0, 0), Pt(0, 0, 3))).ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-WALL-GEOM");
        AssertValidationFails(ShellDoc(LevelElement("1F", 10.8d), WallElement("wall:z", Pt(0, 0, 0), Pt(0, 0, 0))).ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-WALL-GEOM");
        AssertValidationFails(ShellDoc(LevelElement("1F", 10.8d), WallElement("wall:s", Pt(0, 0, 0), Pt(0.004, 0, 0))).ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-WALL-GEOM");
    }

    [Fact]
    public void R2_SelfIntersectingSlabRing_Rejected()
    {
        JObject bowtie = SlabElement("slab:bow", new JArray(Pt(0, 0, 0), Pt(4, 4, 0), Pt(4, 0, 0), Pt(0, 4, 0)));
        AssertValidationFails(ShellDoc(LevelElement("1F", 10.8d), bowtie).ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-SLAB-GEOM");
    }

    [Fact]
    public void R2_VerticalOnlyOrTooShortTrackSegment_Rejected()
    {
        JObject vertical = TrackElement("track:v", new JArray(Pt(0, 0, -1.1), Pt(10, 0, -1.1), Pt(10, 0, 0)));
        AssertValidationFails(ShellDoc(LevelElement("1F", 10.8d), vertical).ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-TRACK-GEOM");

        JObject shortSegment = TrackElement("track:s", new JArray(Pt(0, 0, -1.1), Pt(10, 0, -1.1), Pt(10.002, 0, -1.1)));
        AssertValidationFails(ShellDoc(LevelElement("1F", 10.8d), shortSegment).ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-TRACK-GEOM");
    }

    [Fact]
    public void R2_RailPaths_FollowEachFlightsLeftAndRightSwitches()
    {
        ProjectedAssemblyFlight leftOnly = Flight("a", railLeftOn: true, railRightOn: false);
        AssemblyRailPath left = Assert.Single(ProjectedHandoverV2BuildRules.RailPaths(leftOnly, 0, 0, 10, 0, 2));
        Assert.Equal(AssemblyRailSide.Left, left.Side);
        Assert.Equal("rail:a:left", left.ChildKey);
        Assert.Equal(1.0d, left.StartYFeet, precision: 9);
        Assert.Equal(1.0d, left.EndYFeet, precision: 9);

        IReadOnlyList<AssemblyRailPath> both = ProjectedHandoverV2BuildRules.RailPaths(Flight("b", true, true), 0, 0, 0, 10, 2);
        Assert.Equal(new[] { AssemblyRailSide.Left, AssemblyRailSide.Right }, both.Select(p => p.Side));
        Assert.Equal(-1.0d, both[0].StartXFeet, precision: 9); // walking +Y, left is -X
        Assert.Equal(1.0d, both[1].StartXFeet, precision: 9);

        Assert.Empty(ProjectedHandoverV2BuildRules.RailPaths(Flight("c", false, false), 0, 0, 10, 0, 2));
    }

    [Fact]
    public void R2_SlabLayers_ResizeToRequestedThickness()
    {
        IReadOnlyList<double> grown = ProjectedHandoverV2BuildRules.ResizeLayersToThickness(new[] { 0.05d, 0.6d, 0.05d }, 1, 1.0d, 0.01d);
        Assert.Equal(new[] { 0.05d, 0.9d, 0.05d }, grown.Select(w => Math.Round(w, 9)));

        IReadOnlyList<double> shrunk = ProjectedHandoverV2BuildRules.ResizeLayersToThickness(new[] { 0.05d, 0.6d, 0.05d }, 1, 0.08d, 0.001d);
        Assert.Equal(0.08d, shrunk.Sum(), precision: 9);
        Assert.All(shrunk, w => Assert.True(w >= 0.001d));

        Assert.Throws<InvalidOperationException>(() =>
            ProjectedHandoverV2BuildRules.ResizeLayersToThickness(new[] { 0.05d, 0.6d, 0.05d }, 1, 0.02d, 0.01d));
    }

    // -------------------------------------------------------------------------
    // Blocker 6: children and storage verification
    // -------------------------------------------------------------------------

    [Fact]
    public void R2_MissingStairRun_PlansUpdateNotSkip()
    {
        (KanizuSyncBindingStorePayload bindings, Dictionary<string, LiveRevitElementDescriptor> live) = ApplyInitialFullPair();
        Assert.True(live.Remove("r1:assembly:asm-Y:fl:y-lo"));
        (_, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 2, level1FAdopts: "revit-level-uid-1f");

        ProjectedHandoverV2Plan plan = ProjectedHandoverV2Planner.Plan(
            ParseVertical(vert), SyntheticStationUuid, SyntheticModelId, SyntheticTransform(), BuildSyntheticTargetLevels(), bindings, Resolver(live));
        PlannedProjectedV2Element asm = plan.Elements.Single(e => e.SyncKey == "assembly:asm-Y");
        Assert.Equal(ProjectedV2ElementAction.Update, asm.Action);
        Assert.Equal(new[] { "missing-part" }, asm.ChangedFacets);
        Assert.Contains("r1:assembly:asm-Y", asm.PreviousUniqueIdsToDelete);
        Assert.Contains("r1:assembly:asm-Y:ld:my", asm.PreviousUniqueIdsToDelete);
        Assert.DoesNotContain("r1:assembly:asm-Y:fl:y-lo", asm.PreviousUniqueIdsToDelete);
    }

    [Fact]
    public void R2_StairLandingOwnedBySomethingElse_FailsOwnershipCheck()
    {
        (KanizuSyncBindingStorePayload bindings, Dictionary<string, LiveRevitElementDescriptor> live) = ApplyInitialFullPair();
        live["r1:assembly:asm-Y:ld:my"] = new LiveRevitElementDescriptor(
            "r1:assembly:asm-Y:ld:my",
            "StairsLanding",
            "OST_Stairs",
            kanizuOwnerApplicationId: ProjectedHandoverV2Planner.VerticalOwnerApplicationId,
            kanizuOwnerLinkKey: "assembly:other");
        (_, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 2, level1FAdopts: "revit-level-uid-1f");

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            ProjectedHandoverV2Planner.Plan(ParseVertical(vert), SyntheticStationUuid, SyntheticModelId, SyntheticTransform(), BuildSyntheticTargetLevels(), bindings, Resolver(live)));
        Assert.Equal("BS-SYNC-OWNERSHIP", ex.Code);
    }

    [Fact]
    public void R2_StoredBindings_ComparedByContentNotCount()
    {
        (KanizuSyncBindingStorePayload bindings, _) = ApplyInitialFullPair();
        bindings.UpsertStreamState(new KanizuSyncStreamState
        {
            StationUuid = SyntheticStationUuid,
            ModelId = SyntheticModelId,
            Schema = ProjectedHandoverV2Contract.StationShellSchema,
            LastHandoverId = "h:0123456789abcdef",
            LastSeq = ulong.MaxValue,
            LastSyncedAtUtc = IsoLikeId,
        });

        KanizuSyncBindingStorePayload roundTripped = KanizuSyncBindingStorePayload.Deserialize(KanizuSyncBindingStorePayload.Serialize(bindings))!;
        Assert.True(roundTripped.ContentEquals(bindings, out string noDifference), noDifference);

        // Binding order does not matter.
        roundTripped.Bindings.Reverse();
        Assert.True(roundTripped.ContentEquals(bindings, out _));

        // Same counts, different child UniqueId: detected.
        KanizuSyncBindingStorePayload tampered = bindings.Clone();
        tampered.FindBinding(SyntheticStationUuid, SyntheticModelId, "assembly:asm-Y")!.Children["flight:y-lo"].RevitUniqueId = "someone-else";
        Assert.Equal(bindings.Bindings.Count, tampered.Bindings.Count);
        Assert.False(tampered.ContentEquals(bindings, out string difference));
        Assert.Contains("someone-else", difference, StringComparison.Ordinal);

        // Same counts, different level identity: detected.
        KanizuSyncBindingStorePayload moved = bindings.Clone();
        moved.FindBinding(SyntheticStationUuid, SyntheticModelId, "gate:gt1")!.LevelUniqueId = "revit-level-uid-2f";
        Assert.False(moved.ContentEquals(bindings, out _));
    }

    // -------------------------------------------------------------------------
    // Blocker 7: model binding and preflight ordering
    // -------------------------------------------------------------------------

    [Fact]
    public void R2_BoundHandoverWithoutManifestModelId_CheckedAgainstTargetDocument()
    {
        (JObject shell, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        LoadedKanizuBootstrap loaded = WriteBundleAndLoadManifest(shell, vert, modelId: null);
        KanizuBootstrapHandoverPreflightResult result = KanizuBootstrapHandoverPreflight.Validate(
            loaded, new KanizuBootstrapSyncOptions { IncludeShellImport = true, IncludeVerticalImport = true });

        KanizuBootstrapHandoverPreflight.ValidateHandoverModelsAgainstTarget(result, SyntheticModelId, createsNewProject: false);
        KanizuBootstrapHandoverPreflight.ValidateHandoverModelsAgainstTarget(result, SyntheticModelId.ToUpperInvariant(), createsNewProject: false);

        foreach ((string? target, bool createsNew) in new (string?, bool)[]
        {
            ("99999999-2222-3333-4444-555555555555", false),
            (null, false),
            (string.Empty, false),
            (SyntheticModelId, true),
        })
        {
            KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
                KanizuBootstrapHandoverPreflight.ValidateHandoverModelsAgainstTarget(result, target, createsNew));
            Assert.Equal("BS-HO-MODEL-MISMATCH", ex.Code);
        }
    }

    [Fact]
    public void R2_UnboundHandover_AcceptedForAnyTarget()
    {
        (JObject shell, JObject vert) = BuildFullTwelveKindPair(string.Empty, 1);
        LoadedKanizuBootstrap loaded = WriteBundleAndLoadManifest(shell, vert, modelId: null);
        KanizuBootstrapHandoverPreflightResult result = KanizuBootstrapHandoverPreflight.Validate(
            loaded, new KanizuBootstrapSyncOptions { IncludeShellImport = true, IncludeVerticalImport = true });

        KanizuBootstrapHandoverPreflight.ValidateHandoverModelsAgainstTarget(result, null, createsNewProject: true);
        KanizuBootstrapHandoverPreflight.ValidateHandoverModelsAgainstTarget(result, SyntheticModelId, createsNewProject: false);
    }

    [Fact]
    public void R2_PreflightPlanning_RunsOwnershipChecksOnPureInputs()
    {
        (JObject shell, JObject vert) = BuildFullTwelveKindPair(string.Empty, 1);
        (LoadedKanizuBootstrap loaded, KanizuBootstrapSyncPlan syncPlan, KanizuBootstrapHandoverPreflightResult result) = PlanNewProjectBundle(shell, vert);

        // Clean run: every element is planned against predicted (pending) levels before Revit is touched.
        IReadOnlyList<ProjectedHandoverV2Plan> plans = KanizuBootstrapHandoverPreflight.PlanV2Handovers(
            syncPlan, result, loaded.Manifest.StationUuid, null, Array.Empty<ExistingBootstrapLevelSnapshot>(), null, _ => null);
        Assert.Equal(2, plans.Count);
        Assert.Equal(
            ProjectedHandoverV2Planner.PendingLevelUniqueIdPrefix + "lvl-1f",
            plans[0].Elements.Single(e => e.SyncKey == "gate:gt1").TargetLevel.UniqueId);
        Assert.Equal(
            ProjectedHandoverV2Planner.PendingLevelUniqueIdPrefix + "lvl-2f",
            plans[1].Elements.Single(e => e.SyncKey == "assembly:asm-Y").UpperTargetLevelUniqueId);

        // A bound element without a matching Kanizu stamp fails in preflight.
        KanizuSyncBindingStorePayload bindings = new();
        bindings.UpsertBinding(new KanizuSyncBindingEntry
        {
            StationUuid = SyntheticStationUuid,
            ModelId = string.Empty,
            SyncKey = "wall:w1",
            Schema = ProjectedHandoverV2Contract.StationShellSchema,
            Kind = "wall",
            RevitUniqueId = "user-wall",
        });
        LiveRevitElementDescriptor userWall = new("user-wall", "Wall", "OST_Walls");
        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.PlanV2Handovers(
                syncPlan, result, loaded.Manifest.StationUuid, null, Array.Empty<ExistingBootstrapLevelSnapshot>(), bindings,
                uid => uid == "user-wall" ? userWall : null));
        Assert.Equal("BS-SYNC-OWNERSHIP", ex.Code);
    }

    [Fact]
    public void R2_PlanDriftBetweenPreflightAndLiveDocument_Rejected()
    {
        (KanizuSyncBindingStorePayload bindings, Dictionary<string, LiveRevitElementDescriptor> live) = ApplyInitialFullPair();
        (_, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 2, level1FAdopts: "revit-level-uid-1f");
        ProjectedHandoverV2Plan preflight = ProjectedHandoverV2Planner.Plan(
            ParseVertical(vert), SyntheticStationUuid, SyntheticModelId, SyntheticTransform(), BuildSyntheticTargetLevels(), bindings, Resolver(live));
        ProjectedHandoverV2Planner.EnsureNoPlanDrift(new[] { preflight }, new[] { preflight });

        live.Remove("r1:shaft:ev1");
        ProjectedHandoverV2Plan livePlan = ProjectedHandoverV2Planner.Plan(
            ParseVertical(vert), SyntheticStationUuid, SyntheticModelId, SyntheticTransform(), BuildSyntheticTargetLevels(), bindings, Resolver(live));
        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            ProjectedHandoverV2Planner.EnsureNoPlanDrift(new[] { preflight }, new[] { livePlan }));
        Assert.Equal("BS-HO-PLAN-DRIFT", ex.Code);
    }

    // -------------------------------------------------------------------------
    // Blocker 8: strict wire validation
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("gate:gt1", "type", "family", "KNZ_FIX_OtherGate")]
    [InlineData("gate:gt1", "attrs", "ic_pads", "entry_only")]
    [InlineData("locker:lk1", "type", "family", "KNZ_FIX_OtherLocker")]
    public void R2_ShellFixedValueChanged_Rejected(string key, string facet, string field, string value)
    {
        (JObject shell, _) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        Element(shell, key)["sync"]!["facets"]![facet]![field] = value;
        AssertValidationFails(Resign(shell).ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-FIXED-VALUE");
    }

    [Fact]
    public void R2_GateNotSymmetric_Rejected()
    {
        (JObject shell, _) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        Element(shell, "gate:gt1")["sync"]!["facets"]!["attrs"]!["symmetric"] = false;
        AssertValidationFails(Resign(shell).ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-FIXED-VALUE");
    }

    [Theory]
    [InlineData("shaft:ev1", "enclosure", "glass_curtain")]
    [InlineData("shaft:ev1", "door", "painted")]
    [InlineData("assembly:asm-Y", "stairs_type", "KNZ_Stair_Steel")]
    public void R2_VerticalFixedValueChanged_Rejected(string key, string field, string value)
    {
        (_, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        Element(vert, key)["sync"]!["facets"]!["type"]![field] = value;
        AssertValidationFails(Resign(vert).ToString(Formatting.None), ProjectedHandoverV2Contract.VerticalCirculationSchema, "V2-FIXED-VALUE");
    }

    [Fact]
    public void R2_GlassShaft_Rejected()
    {
        (_, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        Element(vert, "shaft:ev1")["sync"]!["facets"]!["type"]!["glass"] = true;
        AssertValidationFails(Resign(vert).ToString(Formatting.None), ProjectedHandoverV2Contract.VerticalCirculationSchema, "V2-FIXED-VALUE");
    }

    [Fact]
    public void R2_RevitStewardOnlyValidForLevels()
    {
        (JObject shell, _) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        Element(shell, "wall:w1")["sync"]!["steward"] = "revit";
        AssertValidationFails(Resign(shell).ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-SYNC-STEWARD");

        (JObject shell2, _) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        Element(shell2, "level:1F")["sync"]!["steward"] = "kanizu";
        AssertValidationFails(Resign(shell2).ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-SYNC-STEWARD");
    }

    [Fact]
    public void R2_SeqAtUInt64Max_Accepted_AndAboveIt_Rejected()
    {
        (JObject shell, _) = BuildFullTwelveKindPair(SyntheticModelId, ulong.MaxValue);
        string json = shell.ToString(Formatting.None);
        Assert.Contains("\"seq\":18446744073709551615", json, StringComparison.Ordinal);

        ProjectedHandoverV2Document doc = ProjectedHandoverV2Parser.ParseJson(json, ProjectedHandoverV2Contract.StationShellSchema);
        Assert.Equal(ulong.MaxValue, doc.Seq);

        string overflow = json.Replace("\"seq\":18446744073709551615", "\"seq\":18446744073709551616");
        AssertValidationFails(overflow, ProjectedHandoverV2Contract.StationShellSchema, "V2-SEQ");
    }

    [Fact]
    public void R2_IsoLookingIds_StayVerbatimThroughParserPreflightAndStorage()
    {
        (JObject shell, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        Element(shell, "gate:gt1")["id"] = IsoLikeId;
        string shellJson = shell.ToString(Formatting.None);
        Assert.Contains(IsoLikeId, shellJson, StringComparison.Ordinal);

        ProjectedHandoverV2Document parsed = ProjectedHandoverV2Parser.ParseJson(shellJson, ProjectedHandoverV2Contract.StationShellSchema);
        Assert.Equal(IsoLikeId, parsed.Gates.Single().Id);

        LoadedKanizuBootstrap loaded = WriteBundleAndLoadManifest(shell, vert, modelId: SyntheticModelId);
        KanizuBootstrapHandoverPreflightResult result = KanizuBootstrapHandoverPreflight.Validate(
            loaded, new KanizuBootstrapSyncOptions { IncludeShellImport = true, IncludeVerticalImport = true });
        Assert.Equal(IsoLikeId, result.ValidatedShellV2!.Gates.Single().Id);

        KanizuSyncBindingStorePayload store = new();
        store.UpsertBinding(new KanizuSyncBindingEntry
        {
            StationUuid = SyntheticStationUuid,
            ModelId = SyntheticModelId,
            SyncKey = "gate:gt1",
            Schema = ProjectedHandoverV2Contract.StationShellSchema,
            Kind = "gate",
            DiagnosticId = IsoLikeId,
            RevitUniqueId = "uid-gate",
        });
        KanizuSyncBindingStorePayload restored = KanizuSyncBindingStorePayload.Deserialize(KanizuSyncBindingStorePayload.Serialize(store))!;
        Assert.Equal(IsoLikeId, restored.Bindings.Single().DiagnosticId);
    }

    [Fact]
    public void R2_IsoLookingManifestStationId_StaysVerbatim()
    {
        (JObject shell, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        LoadedKanizuBootstrap loaded = WriteBundleAndLoadManifest(shell, vert, modelId: SyntheticModelId);
        string manifestPath = Path.Combine(_bundleDir, KanizuBootstrapContract.ManifestFileName);
        JObject manifest = JObject.Parse(File.ReadAllText(manifestPath), new JsonLoadSettings());
        manifest["stationId"] = IsoLikeId;
        File.WriteAllText(manifestPath, manifest.ToString(Formatting.Indented), Encoding.UTF8);

        Assert.Equal(IsoLikeId, KanizuBootstrapManifestLoader.Load(manifestPath).Manifest.StationId);
        Assert.NotNull(loaded);
    }

    // -------------------------------------------------------------------------
    // Round-2 helpers
    // -------------------------------------------------------------------------

    private static ProjectedHandoverTransform SyntheticTransform() => new(new VerticalImportReferenceFrame
    {
        ProjectEpsg = (int)SyntheticEpsg,
        AnchorEastingMeters = BaseE,
        AnchorNorthingMeters = BaseN,
        AnchorElevationMeters = 10.8d,
    });

    private static Func<string, LiveRevitElementDescriptor?> Resolver(Dictionary<string, LiveRevitElementDescriptor> live) =>
        uid => live.TryGetValue(uid, out LiveRevitElementDescriptor? d) ? d : null;

    private static ProjectedHandoverV2Document ParseShell(JObject json) =>
        ProjectedHandoverV2Parser.ParseJson(json.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema);

    private static ProjectedHandoverV2Document ParseVertical(JObject json) =>
        ProjectedHandoverV2Parser.ParseJson(json.ToString(Formatting.None), ProjectedHandoverV2Contract.VerticalCirculationSchema);

    private static ProjectedHandoverV2Plan PlanShell(
        ProjectedHandoverV2Document shell,
        KanizuSyncBindingStorePayload bindings,
        Dictionary<string, LiveRevitElementDescriptor> live) =>
        ProjectedHandoverV2Planner.Plan(shell, SyntheticStationUuid, SyntheticModelId, SyntheticTransform(), BuildSyntheticTargetLevels(), bindings, Resolver(live));

    /// <summary>Plans and simulates the first sync of the full 12-kind pair.</summary>
    private static (KanizuSyncBindingStorePayload Bindings, Dictionary<string, LiveRevitElementDescriptor> Live) ApplyInitialFullPair()
    {
        (JObject shell, JObject vert) = BuildFullTwelveKindPair(SyntheticModelId, 1, level1FAdopts: "revit-level-uid-1f");
        KanizuSyncBindingStorePayload bindings = new();
        Dictionary<string, LiveRevitElementDescriptor> live = new(StringComparer.Ordinal);
        IReadOnlyList<ProjectedHandoverV2Plan> plans = ProjectedHandoverV2Planner.PlanAll(
            new[] { (ParseShell(shell), true), (ParseVertical(vert), true) },
            SyntheticStationUuid,
            SyntheticModelId,
            SyntheticTransform(),
            BuildSyntheticTargetLevels(),
            bindings,
            Resolver(live));
        foreach (ProjectedHandoverV2Plan plan in plans)
        {
            SimulateApply(plan, bindings, live, runTag: "r1");
        }

        return (bindings, live);
    }

    /// <summary>Records that Revit would delete <paramref name="dependentUids"/> together with <paramref name="hostUid"/>.</summary>
    private static void GiveDependents(string hostUid, Dictionary<string, LiveRevitElementDescriptor> live, params string[] dependentUids)
    {
        LiveRevitElementDescriptor host = live[hostUid];
        live[hostUid] = new LiveRevitElementDescriptor(
            host.UniqueId,
            host.ElementClass,
            host.CategoryName,
            host.DirectShapeApplicationId,
            host.DirectShapeApplicationDataId,
            host.GisId,
            host.GisRevitKey,
            host.KanizuOwnerApplicationId,
            host.KanizuOwnerLinkKey,
            dependentUids);
    }

    private (LoadedKanizuBootstrap Loaded, KanizuBootstrapSyncPlan Plan, KanizuBootstrapHandoverPreflightResult Result) PlanNewProjectBundle(
        JObject shell,
        JObject vert)
    {
        string templatesDir = Path.Combine(_tempRoot, "Templates");
        Directory.CreateDirectory(Path.Combine(templatesDir, "US Metric"));
        File.WriteAllText(Path.Combine(templatesDir, "US Metric", "DefaultMetric.rte"), "rte", Encoding.ASCII);

        LoadedKanizuBootstrap loaded = WriteBundleAndLoadManifest(shell, vert, modelId: null);
        KanizuBootstrapSyncOptions options = new()
        {
            Mode = KanizuBootstrapSyncMode.CreateNewProject,
            ProjectTemplatesDirectory = templatesDir,
            IncludeShellImport = true,
            IncludeVerticalImport = true,
        };
        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(loaded, options, existingDocument: null, siteMapGeoJsonContentOverride: "{}");
        return (loaded, plan, KanizuBootstrapHandoverPreflight.Validate(loaded, options));
    }

    private static JObject Element(JObject doc, string syncKey) =>
        ((JArray)doc["elements"]!).Cast<JObject>().Single(e => e["sync"]!["key"]!.Value<string>() == syncKey);

    /// <summary>Recomputes every facet hash and the handover id after a test mutates a signed document.</summary>
    private static JObject Resign(JObject doc)
    {
        List<CanonicalFacetHasher.HandoverIdElement> entries = new();
        foreach (JObject el in ((JArray)doc["elements"]!).Cast<JObject>())
        {
            JObject hashes = new();
            Dictionary<string, string> hashMap = new(StringComparer.Ordinal);
            foreach (JProperty facet in ((JObject)el["sync"]!["facets"]!).Properties())
            {
                string hash = CanonicalFacetHasher.HashFacet((JObject)facet.Value);
                hashes[facet.Name] = hash;
                hashMap[facet.Name] = hash;
            }

            el["sync"]!["hashes"] = hashes;
            entries.Add(new CanonicalFacetHasher.HandoverIdElement(el["kind"]!.Value<string>()!, el["sync"]!["key"]!.Value<string>()!, hashMap));
        }

        doc["handover_id"] = CanonicalFacetHasher.ComputeHandoverId(
            doc["schema"]!.Value<string>()!,
            doc["model"]!.Value<string>()!,
            doc["seq"]!.Value<ulong>(),
            doc["frame"]!["epsg"]!.Value<uint>(),
            entries,
            ((JArray)doc["suppressed"]!).Select(t => t.Value<string>()!).ToList());
        return doc;
    }

    private static JObject ShellDoc(params JObject[] elements) => BuildSignedDocument(
        ProjectedHandoverV2Contract.StationShellSchema,
        "Synthetic Station",
        SyntheticModelId,
        1,
        SyntheticEpsg,
        complete: false,
        ProjectedHandoverV2Contract.ShellScopeKinds,
        elements);

    private static JObject LevelElement(string label, double elevationM) =>
        BuildSignedElement("level:" + label, "level", label, "level:" + label, "revit", new JObject { ["elevation_m"] = elevationM });

    private static JObject WallElement(string key, JArray p0, JArray p1) => BuildSignedElement(
        key.Substring(key.IndexOf(':') + 1),
        "wall",
        "1F",
        key,
        "kanizu",
        new JObject { ["pts"] = new JArray(p0, p1), ["height_m"] = 4.5d, ["thickness_m"] = 0.25d },
        type: new JObject { ["wall_class"] = "perimeter", ["wall_type"] = "KNZ_Wall_Perimeter_250" });

    private static JObject GateElement(string key, string level = "1F", string id = "gt1") => BuildSignedElement(
        id,
        "gate",
        level,
        key,
        "kanizu",
        new JObject { ["path"] = new JArray(Pt(2, 2, 0), Pt(6, 2, 0)), ["depth_m"] = 1.4d, ["height_m"] = 1.0d },
        type: new JObject { ["family"] = ProjectedHandoverV2Contract.GateFamilyName, ["lanes"] = 4 },
        attrs: new JObject { ["ic_pads"] = ProjectedHandoverV2Contract.GateIcPads, ["paid_side"] = "north", ["symmetric"] = true });

    private static JObject SlabElement(string key, JArray ring) => BuildSignedElement(
        key.Substring(key.IndexOf(':') + 1),
        "slab",
        "1F",
        key,
        "kanizu",
        new JObject { ["ring"] = ring, ["thickness_m"] = 0.25d },
        type: new JObject { ["floor_type"] = "KNZ_Floor_Concourse" });

    private static JObject TrackElement(string key, JArray path) => BuildSignedElement(
        key.Substring(key.IndexOf(':') + 1),
        "track",
        "1F",
        key,
        "kanizu",
        new JObject { ["path"] = path, ["gauge_m"] = 1.067d },
        type: new JObject { ["family"] = "KNZ_RAIL_Track" });

    private static ProjectedAssemblyFlight Flight(string label, bool railLeftOn, bool railRightOn) => new(
        label,
        new ProjectedPoint3D(0, 0, 0),
        new ProjectedPoint3D(10, 0, 3),
        2.0d,
        0.3d,
        0.15d,
        new AssemblyFlightEndpoint("F:0", AssemblyEndpointKind.FloorOrdinal, floorOrdinal: 0),
        new AssemblyFlightEndpoint("F:1", AssemblyEndpointKind.FloorOrdinal, floorOrdinal: 1),
        railLeftOn,
        railRightOn);
}
