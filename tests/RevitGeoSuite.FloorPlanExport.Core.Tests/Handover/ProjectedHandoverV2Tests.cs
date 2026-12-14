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

/// <summary>
/// Comprehensive synthetic unit tests for Wave 1 PR W1-R2:
/// <list type="bullet">
///   <item>Exact P0-2 golden vector (<c>93496fcaa53a34f6</c> / <c>h:3f29201fc1a2457a</c>).</item>
///   <item>Full synthetic 12-kind projected v2 pair (all 8 shell + all 4 vertical kinds).</item>
///   <item><see cref="ProjectedHandoverTransform"/> with nonzero survey-point XYZ offsets &amp; rotation.</item>
///   <item><see cref="ProjectedHandoverV2Planner"/> repeat-sync idempotency, moved-geometry updates without duplication, hosted-opening cascade, ownership verification, and Wave 1 non-deletion under suppression/incomplete scope.</item>
///   <item>Independent fail-fast corruption tests for every schema, version, duplicate-key, frame, hash, enum, host, faces, assembly, non-finite, and cross-document mismatch invariant.</item>
/// </list>
/// </summary>
public sealed partial class ProjectedHandoverV2Tests : IDisposable
{
    private const string SyntheticStationUuid = "84ec2d28-ada9-4dd7-b9f8-51c39c21d9f4";
    private const string SyntheticModelId = "11111111-2222-3333-4444-555555555555";
    private const uint SyntheticEpsg = 6677;
    private const double BaseE = -12000.0d;
    private const double BaseN = -44300.0d;

    private readonly string _tempRoot;
    private readonly string _bundleDir;

    public ProjectedHandoverV2Tests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "kanizu-w1r2-tests-" + Guid.NewGuid().ToString("N"));
        _bundleDir = Path.Combine(_tempRoot, "revit-bootstrap");
        Directory.CreateDirectory(Path.Combine(_bundleDir, "handover"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    // -------------------------------------------------------------------------
    // 1. Exact P0-2 Contract Golden Vector
    // -------------------------------------------------------------------------

    [Fact]
    public void GoldenVector_OneLevelShell_MatchesExactFacetHashAndHandoverId()
    {
        JObject geom = new() { ["elevation_m"] = 10.8d };
        string geomHash = CanonicalFacetHasher.HashFacet(geom);
        Assert.Equal("93496fcaa53a34f6", geomHash);

        JObject doc = BuildSignedDocument(
            schema: ProjectedHandoverV2Contract.StationShellSchema,
            stationName: "Synthetic Station",
            model: string.Empty,
            seq: 1,
            epsg: 6677,
            complete: true,
            kinds: ProjectedHandoverV2Contract.ShellScopeKinds,
            elements: new[]
            {
                BuildSignedElement(
                    id: "level:1F",
                    kind: "level",
                    level: "1F",
                    syncKey: "level:1F",
                    steward: "revit",
                    geometry: geom),
            },
            suppressed: Array.Empty<string>());

        Assert.Equal("h:3f29201fc1a2457a", doc["handover_id"]!.Value<string>());
        Assert.Null(doc["source"]); // Incoming Rust documents omit `source` and must pass.

        ProjectedHandoverV2Document parsed = ProjectedHandoverV2Parser.ParseJson(
            doc.ToString(Formatting.None),
            ProjectedHandoverV2Contract.StationShellSchema);

        Assert.Equal("h:3f29201fc1a2457a", parsed.HandoverId);
        Assert.Null(parsed.Source);
        Assert.Equal(string.Empty, parsed.Model);
        Assert.Equal(1UL, parsed.Seq);
        Assert.Equal(6677U, parsed.Frame.Epsg);
        Assert.Single(parsed.Levels);
        Assert.Equal("level:1F", parsed.Levels[0].SyncKey);
        Assert.Equal(10.8d, parsed.Levels[0].ElevationMeters, precision: 6);
        Assert.Equal("93496fcaa53a34f6", parsed.Levels[0].Sync.Hashes["geometry"]);
    }

    // -------------------------------------------------------------------------
    // 2. Full Synthetic 12-Kind Pair + Bootstrap Preflight
    // -------------------------------------------------------------------------

    [Fact]
    public void FullTwelveKindPair_ParsesValidatesAndPassesBootstrapPreflight()
    {
        (JObject shellJson, JObject vertJson) = BuildFullTwelveKindPair(
            model: SyntheticModelId,
            seq: 7,
            level1FAdopts: "revit-level-uid-1f");

        ProjectedHandoverV2Document shellDoc = ProjectedHandoverV2Parser.ParseJson(
            shellJson.ToString(Formatting.None),
            ProjectedHandoverV2Contract.StationShellSchema);
        ProjectedHandoverV2Document vertDoc = ProjectedHandoverV2Parser.ParseJson(
            vertJson.ToString(Formatting.None),
            ProjectedHandoverV2Contract.VerticalCirculationSchema);

        // Verify all 8 shell kinds parsed cleanly.
        Assert.Equal(3, shellDoc.Levels.Count);
        Assert.Equal(2, shellDoc.Walls.Count);
        Assert.Equal(2, shellDoc.Slabs.Count);
        Assert.Contains(shellDoc.Slabs, s => s.IsRamp);
        Assert.Equal(2, shellDoc.Openings.Count);
        Assert.Contains(shellDoc.Openings, o => !o.Freestanding && o.HostWallKey == "wall:w1");
        Assert.Contains(shellDoc.Openings, o => o.Freestanding && o.HostWallKey.Length == 0);
        Assert.Single(shellDoc.Gates);
        Assert.Single(shellDoc.Lockers);
        Assert.Single(shellDoc.Tracks);
        Assert.Equal(2, shellDoc.Tactiles.Count);

        // Verify all 4 vertical kinds parsed cleanly (including Y-assembly, escalator + upper_bridge_s_m, moving walkway, shaft + stop_doors, void).
        Assert.Single(vertDoc.Assemblies);
        ProjectedAssemblyElement asm = vertDoc.Assemblies[0];
        Assert.Equal(3, asm.Flights.Count);
        Assert.Single(asm.Landings);
        Assert.Equal(AssemblyEndpointKind.FloorOrdinal, asm.Flights["y-lo"].From.Kind);
        Assert.Equal(AssemblyEndpointKind.LandingLabel, asm.Flights["y-lo"].To.Kind);
        Assert.Equal("my", asm.Flights["y-lo"].To.LandingLabel);
        Assert.Equal(AssemblyEndpointKind.DeltaHeightMeters, asm.Flights["y-hi-b"].To.Kind);
        Assert.Equal(4.5d, asm.Flights["y-hi-b"].To.DeltaHeightMeters!.Value, precision: 6);

        Assert.Equal(2, vertDoc.Escalators.Count);
        ProjectedEscalatorElement esc = vertDoc.Escalators.Single(e => !e.IsMovingWalkway);
        Assert.Equal(1.25d, esc.UpperBridgeSMeters!.Value, precision: 6);
        Assert.Single(vertDoc.Escalators, e => e.IsMovingWalkway);

        Assert.Single(vertDoc.Shafts);
        Assert.Equal(3, vertDoc.Shafts[0].Stops.Count);
        Assert.Equal("south", vertDoc.Shafts[0].StopDoors["1F"]);
        Assert.Single(vertDoc.Voids);

        // Run full bootstrap preflight on the pair.
        LoadedKanizuBootstrap loaded = WriteBundleAndLoadManifest(shellJson, vertJson, modelId: SyntheticModelId);
        KanizuBootstrapHandoverPreflightResult preflight = KanizuBootstrapHandoverPreflight.Validate(
            loaded,
            new KanizuBootstrapSyncOptions { IncludeShellImport = true, IncludeVerticalImport = true });

        Assert.True(preflight.HasShellV2);
        Assert.True(preflight.HasVerticalV2);
        Assert.Null(preflight.ValidatedShellV1);
        Assert.Null(preflight.ValidatedVerticalV1);
        Assert.Equal(shellDoc.HandoverId, preflight.ValidatedShellV2!.HandoverId);
        Assert.Equal(vertDoc.HandoverId, preflight.ValidatedVerticalV2!.HandoverId);
        Assert.Equal("revit-level-uid-1f", preflight.LevelAdoptsByManifestLevelId["lvl-1f"]);
    }

    // -------------------------------------------------------------------------
    // 3. Projected Coordinate Transform (Nonzero Survey Point + Rotation)
    // -------------------------------------------------------------------------

    [Fact]
    public void ProjectedHandoverTransform_NonZeroSurveyPointAndRotation_InvertsBasisExactly()
    {
        // Simulate a Revit ActiveProjectLocation with nonzero SurveyPoint local offset (123.4, -56.7, 10.25) ft,
        // shared survey coordinates (-12000 m, -44300 m, 10.8 m), and True North rotated 17.5 deg CCW.
        double angleRad = 17.5d * Math.PI / 180.0d;
        double cosA = Math.Cos(angleRad);
        double sinA = Math.Sin(angleRad);

        double anchorXFt = 123.4d;
        double anchorYFt = -56.7d;
        double anchorZFt = 10.25d;

        double anchorEwFt = BaseE * ProjectedHandoverTransform.MetersToFeet;
        double anchorNsFt = BaseN * ProjectedHandoverTransform.MetersToFeet;
        double anchorElevFt = 10.8d * ProjectedHandoverTransform.MetersToFeet;

        // Forward Revit GetProjectPosition(local):
        //   dE = dX * cosA - dY * sinA
        //   dN = dX * sinA + dY * cosA
        (double E, double N) ForwardSharedFeet(double lx, double ly)
        {
            double dx = lx - anchorXFt;
            double dy = ly - anchorYFt;
            return (anchorEwFt + (dx * cosA) - (dy * sinA), anchorNsFt + (dx * sinA) + (dy * cosA));
        }

        (double pxE, double pxN) = ForwardSharedFeet(anchorXFt + 1.0d, anchorYFt);
        (double pyE, double pyN) = ForwardSharedFeet(anchorXFt, anchorYFt + 1.0d);

        ProjectedHandoverTransform transform = ProjectedHandoverTransform.FromSampledProjectLocationBasis(
            (int)SyntheticEpsg,
            anchorXFt,
            anchorYFt,
            anchorZFt,
            anchorEwFt,
            anchorNsFt,
            anchorElevFt,
            pxE,
            pxN,
            pyE,
            pyN);

        // Anchor projected point maps back to exact nonzero SurveyPoint local XYZ!
        LocalPoint3DFeet atAnchor = transform.ToLocalPoint3DFromLevelTp(new ProjectedPoint3D(BaseE, BaseN, 0.0d), 10.8d);
        Assert.Equal(anchorXFt, atAnchor.XFeet, precision: 9);
        Assert.Equal(anchorYFt, atAnchor.YFeet, precision: 9);
        Assert.Equal(anchorZFt, atAnchor.ZFeet, precision: 9);

        // Arbitrary projected point (BaseE + 42.35 m, BaseN - 18.75 m, h = 2.25 m) round-trips through forward basis with zero scale/convergence drift!
        double targetE = BaseE + 42.35d;
        double targetN = BaseN - 18.75d;
        double matchedLevelProjElevFt = anchorZFt + (4.5d * ProjectedHandoverTransform.MetersToFeet);
        LocalPoint3DFeet localPt = transform.ToLocalPoint3D(new ProjectedPoint3D(targetE, targetN, 2.25d), matchedLevelProjElevFt);

        (double roundTripEFt, double roundTripNFt) = ForwardSharedFeet(localPt.XFeet, localPt.YFeet);
        Assert.Equal(targetE, roundTripEFt * ProjectedHandoverTransform.FeetToMeters, precision: 9);
        Assert.Equal(targetN, roundTripNFt * ProjectedHandoverTransform.FeetToMeters, precision: 9);
        Assert.Equal(
            matchedLevelProjElevFt + (2.25d / 0.3048d),
            localPt.ZFeet,
            precision: 9);
    }

    // -------------------------------------------------------------------------
    // 4. Planning, Repeat-Sync Idempotency, Moved-Geometry Updates, Non-Deletion
    // -------------------------------------------------------------------------

    [Fact]
    public void Planner_RepeatSyncIdempotency_AndMovedGeometryUpdatesWithoutDuplication()
    {
        (JObject shellJson1, JObject vertJson1) = BuildFullTwelveKindPair(
            model: SyntheticModelId,
            seq: 1,
            level1FAdopts: "revit-level-uid-1f");

        ProjectedHandoverV2Document shell1 = ProjectedHandoverV2Parser.ParseJson(shellJson1.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema);
        ProjectedHandoverV2Document vert1 = ProjectedHandoverV2Parser.ParseJson(vertJson1.ToString(Formatting.None), ProjectedHandoverV2Contract.VerticalCirculationSchema);

        ProjectedHandoverTransform transform = new(new VerticalImportReferenceFrame
        {
            ProjectEpsg = (int)SyntheticEpsg,
            AnchorEastingMeters = BaseE,
            AnchorNorthingMeters = BaseN,
            AnchorElevationMeters = 10.8d,
        });

        List<ProjectedV2TargetLevel> targetLevels = BuildSyntheticTargetLevels(renamed1F: "Renamed Level 1");
        KanizuSyncBindingStorePayload bindings = new();
        Dictionary<string, LiveRevitElementDescriptor> liveDocs = new(StringComparer.Ordinal);

        // Pass 1: Initial sync -> all non-level elements Create, all 3 levels AdoptLevel (including renamed 1F via sync.adopts!).
        ProjectedHandoverV2Plan shellPlan1 = ProjectedHandoverV2Planner.Plan(
            shell1, SyntheticStationUuid, SyntheticModelId, transform, targetLevels, bindings,
            uid => liveDocs.TryGetValue(uid, out LiveRevitElementDescriptor? d) ? d : null);
        ProjectedHandoverV2Plan vertPlan1 = ProjectedHandoverV2Planner.Plan(
            vert1, SyntheticStationUuid, SyntheticModelId, transform, targetLevels, bindings,
            uid => liveDocs.TryGetValue(uid, out LiveRevitElementDescriptor? d) ? d : null);

        Assert.Equal(3, shellPlan1.AdoptLevelCount);
        Assert.Equal(shell1.Elements.Count - 3, shellPlan1.CreateCount);
        Assert.Equal(0, shellPlan1.UpdateCount);
        Assert.Equal(0, shellPlan1.SkipExistingCount);
        Assert.Equal(0, shellPlan1.DeleteCount);
        Assert.Equal("revit-level-uid-1f", shellPlan1.Elements.Single(e => e.SyncKey == "level:1F").TargetLevel.UniqueId);

        Assert.Equal(vert1.Elements.Count, vertPlan1.CreateCount);
        Assert.Equal(0, vertPlan1.UpdateCount);
        Assert.Equal(0, vertPlan1.DeleteCount);

        // Simulate Revit execution: stamp ownership and store bindings in KanizuSyncBindingStorePayload.
        SimulateApply(shellPlan1, bindings, liveDocs, runTag: "r1");
        SimulateApply(vertPlan1, bindings, liveDocs, runTag: "r1");
        int totalBindingsAfterRun1 = bindings.Bindings.Count;
        Assert.Equal(shell1.Elements.Count + vert1.Elements.Count, totalBindingsAfterRun1);

        // Pass 2: Repeat sync with identical documents -> 100% SkipExisting (plus AdoptLevel), ZERO creates, ZERO updates, ZERO duplicates!
        ProjectedHandoverV2Plan shellPlan2 = ProjectedHandoverV2Planner.Plan(
            shell1, SyntheticStationUuid, SyntheticModelId, transform, targetLevels, bindings,
            uid => liveDocs.TryGetValue(uid, out LiveRevitElementDescriptor? d) ? d : null);
        ProjectedHandoverV2Plan vertPlan2 = ProjectedHandoverV2Planner.Plan(
            vert1, SyntheticStationUuid, SyntheticModelId, transform, targetLevels, bindings,
            uid => liveDocs.TryGetValue(uid, out LiveRevitElementDescriptor? d) ? d : null);

        Assert.Equal(0, shellPlan2.CreateCount);
        Assert.Equal(0, shellPlan2.UpdateCount);
        Assert.Equal(shell1.Elements.Count - 3, shellPlan2.SkipExistingCount);
        Assert.Equal(0, vertPlan2.CreateCount);
        Assert.Equal(0, vertPlan2.UpdateCount);
        Assert.Equal(vert1.Elements.Count, vertPlan2.SkipExistingCount);

        // Pass 3: Move wall:w1 by 0.5m AND move assembly:asm-Y flight y-lo by 0.3m with UNCHANGED sync.keys (seq=2)!
        (JObject shellJson3, JObject vertJson3) = BuildFullTwelveKindPair(
            model: SyntheticModelId,
            seq: 2,
            level1FAdopts: "revit-level-uid-1f",
            wall1ShiftEastM: 0.5d,
            assemblyShiftNorthM: 0.3d);

        ProjectedHandoverV2Document shell3 = ProjectedHandoverV2Parser.ParseJson(shellJson3.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema);
        ProjectedHandoverV2Document vert3 = ProjectedHandoverV2Parser.ParseJson(vertJson3.ToString(Formatting.None), ProjectedHandoverV2Contract.VerticalCirculationSchema);

        ProjectedHandoverV2Plan shellPlan3 = ProjectedHandoverV2Planner.Plan(
            shell3, SyntheticStationUuid, SyntheticModelId, transform, targetLevels, bindings,
            uid => liveDocs.TryGetValue(uid, out LiveRevitElementDescriptor? d) ? d : null);
        ProjectedHandoverV2Plan vertPlan3 = ProjectedHandoverV2Planner.Plan(
            vert3, SyntheticStationUuid, SyntheticModelId, transform, targetLevels, bindings,
            uid => liveDocs.TryGetValue(uid, out LiveRevitElementDescriptor? d) ? d : null);

        // Only wall:w1 AND its hosted opening (opening:op1, cascaded because host wall recreated) update; everything else skips!
        Assert.Equal(0, shellPlan3.CreateCount);
        Assert.Equal(2, shellPlan3.UpdateCount);
        PlannedProjectedV2Element movedWall = shellPlan3.Elements.Single(e => e.SyncKey == "wall:w1");
        Assert.Equal(ProjectedV2ElementAction.Update, movedWall.Action);
        Assert.Contains("geometry", movedWall.ChangedFacets);
        Assert.Single(movedWall.PreviousUniqueIdsToDelete);

        PlannedProjectedV2Element movedOpening = shellPlan3.Elements.Single(e => e.SyncKey == "opening:op1");
        Assert.Equal(ProjectedV2ElementAction.Update, movedOpening.Action);
        Assert.Contains("geometry", movedOpening.ChangedFacets);

        PlannedProjectedV2Element unchangedFreestanding = shellPlan3.Elements.Single(e => e.SyncKey == "opening:op-free");
        Assert.Equal(ProjectedV2ElementAction.SkipExisting, unchangedFreestanding.Action);

        // Only assembly:asm-Y updates; escalator, walkway, shaft, void all SkipExisting!
        Assert.Equal(0, vertPlan3.CreateCount);
        Assert.Equal(1, vertPlan3.UpdateCount);
        Assert.Equal(vert3.Elements.Count - 1, vertPlan3.SkipExistingCount);
        Assert.Equal("assembly:asm-Y", vertPlan3.Elements.Single(e => e.Action == ProjectedV2ElementAction.Update).SyncKey);

        // Apply run 3 updates and confirm ZERO duplication in bindings count!
        SimulateApply(shellPlan3, bindings, liveDocs, runTag: "r3");
        SimulateApply(vertPlan3, bindings, liveDocs, runTag: "r3");
        Assert.Equal(totalBindingsAfterRun1, bindings.Bindings.Count);
    }

    [Fact]
    public void Planner_SuppressionAndIncompleteScope_NeverAuthorizeDeletionInWave1()
    {
        (JObject shellJson1, _) = BuildFullTwelveKindPair(model: SyntheticModelId, seq: 1);
        ProjectedHandoverV2Document shell1 = ProjectedHandoverV2Parser.ParseJson(shellJson1.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema);

        ProjectedHandoverTransform transform = new(new VerticalImportReferenceFrame
        {
            ProjectEpsg = (int)SyntheticEpsg,
            AnchorEastingMeters = BaseE,
            AnchorNorthingMeters = BaseN,
            AnchorElevationMeters = 10.8d,
        });
        List<ProjectedV2TargetLevel> targetLevels = BuildSyntheticTargetLevels();
        KanizuSyncBindingStorePayload bindings = new();
        Dictionary<string, LiveRevitElementDescriptor> liveDocs = new(StringComparer.Ordinal);

        ProjectedHandoverV2Plan initial = ProjectedHandoverV2Planner.Plan(
            shell1, SyntheticStationUuid, SyntheticModelId, transform, targetLevels, bindings,
            uid => liveDocs.TryGetValue(uid, out LiveRevitElementDescriptor? d) ? d : null);
        SimulateApply(initial, bindings, liveDocs, runTag: "r1");

        // Now send an incomplete scope (complete=false) omitting wall:w2 AND suppressing locker:lk1!
        JObject partialShellJson = BuildSignedDocument(
            schema: ProjectedHandoverV2Contract.StationShellSchema,
            stationName: "Synthetic Station",
            model: SyntheticModelId,
            seq: 2,
            epsg: SyntheticEpsg,
            complete: false,
            kinds: new[] { "level", "wall" },
            elements: new[]
            {
                BuildSignedElement("level:1F", "level", "1F", "level:1F", "revit", new JObject { ["elevation_m"] = 10.8d }),
                BuildSignedElement(
                    "w1",
                    "wall",
                    "1F",
                    "wall:w1",
                    "kanizu",
                    new JObject
                    {
                        ["pts"] = new JArray(Pt(0, 0, 0), Pt(10, 0, 0)),
                        ["height_m"] = 4.5d,
                        ["thickness_m"] = 0.25d,
                    },
                    type: new JObject { ["wall_class"] = "perimeter", ["wall_type"] = "KNZ_Wall_Perimeter_250" }),
            },
            suppressed: new[] { "locker:lk1" });

        ProjectedHandoverV2Document partialShell = ProjectedHandoverV2Parser.ParseJson(partialShellJson.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema);
        ProjectedHandoverV2Plan plan2 = ProjectedHandoverV2Planner.Plan(
            partialShell, SyntheticStationUuid, SyntheticModelId, transform, targetLevels, bindings,
            uid => liveDocs.TryGetValue(uid, out LiveRevitElementDescriptor? d) ? d : null);

        Assert.Equal(0, plan2.DeleteCount);
        Assert.Contains("locker:lk1", plan2.SuppressedKeysNotDeleted);
        Assert.Contains("wall:w2", plan2.OmittedBoundKeysPreserved);
        Assert.Contains("locker:lk1", plan2.OmittedBoundKeysPreserved);
        Assert.Equal(0, plan2.CreateCount);
        Assert.Equal(0, plan2.UpdateCount);
        Assert.NotNull(bindings.FindBinding(SyntheticStationUuid, SyntheticModelId, "locker:lk1"));
        Assert.NotNull(bindings.FindBinding(SyntheticStationUuid, SyntheticModelId, "wall:w2"));
    }

    [Fact]
    public void Planner_UnownedExistingElement_FailsFastBeforeAnyMutation()
    {
        (JObject shellJson, _) = BuildFullTwelveKindPair(model: SyntheticModelId, seq: 1);
        ProjectedHandoverV2Document shell = ProjectedHandoverV2Parser.ParseJson(shellJson.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema);
        ProjectedHandoverTransform transform = new(new VerticalImportReferenceFrame
        {
            ProjectEpsg = (int)SyntheticEpsg,
            AnchorEastingMeters = BaseE,
            AnchorNorthingMeters = BaseN,
            AnchorElevationMeters = 10.8d,
        });

        KanizuSyncBindingStorePayload bindings = new();
        bindings.UpsertBinding(new KanizuSyncBindingEntry
        {
            StationUuid = SyntheticStationUuid,
            ModelId = SyntheticModelId,
            SyncKey = "wall:w1",
            Schema = ProjectedHandoverV2Contract.StationShellSchema,
            Kind = "wall",
            RevitUniqueId = "user-authored-wall-uid",
            FacetHashes = new Dictionary<string, string>(StringComparer.Ordinal) { ["geometry"] = "0000000000000000" },
        });

        LiveRevitElementDescriptor unstampedUserWall = new(
            "user-authored-wall-uid",
            "Wall",
            "OST_Walls",
            null,
            null,
            null,
            null,
            kanizuOwnerApplicationId: null,
            kanizuOwnerLinkKey: null);

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            ProjectedHandoverV2Planner.Plan(
                shell,
                SyntheticStationUuid,
                SyntheticModelId,
                transform,
                BuildSyntheticTargetLevels(),
                bindings,
                uid => string.Equals(uid, "user-authored-wall-uid", StringComparison.Ordinal) ? unstampedUserWall : null));

        Assert.Equal("BS-SYNC-OWNERSHIP", ex.Code);
    }

    // -------------------------------------------------------------------------
    // 5. Independent Fail-Fast Corruption Tests (Every Contract Invariant)
    // -------------------------------------------------------------------------

    [Fact]
    public void Corruptions_SchemaAndVersion_RejectedFailFast()
    {
        (JObject shell, _) = BuildFullTwelveKindPair(model: SyntheticModelId, seq: 1);

        // Wrong schema name
        JObject badSchema = (JObject)shell.DeepClone();
        badSchema["schema"] = "kanizu.unknown";
        AssertValidationFails(badSchema.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-SCHEMA");

        // Cross-dispatched schema (vertical document fed to shell reader)
        (_, JObject vert) = BuildFullTwelveKindPair(model: SyntheticModelId, seq: 1);
        AssertValidationFails(vert.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-SCHEMA");

        // Wrong integer version
        JObject badVer = (JObject)shell.DeepClone();
        badVer["schema_version"] = 3;
        AssertValidationFails(badVer.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-VERSION");

        // Float version (2.0 instead of integer 2)
        string floatVerJson = shell.ToString(Formatting.None).Replace("\"schema_version\":2", "\"schema_version\":2.0");
        AssertValidationFails(floatVerJson, ProjectedHandoverV2Contract.StationShellSchema, "V2-VERSION");

        // String version ("2")
        JObject strVer = (JObject)shell.DeepClone();
        strVer["schema_version"] = "2";
        AssertValidationFails(strVer.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-VERSION");
    }

    [Fact]
    public void Corruptions_DuplicateJsonKeysAtRootAndNested_RejectedFailFast()
    {
        string dupRoot = "{\"schema\":\"kanizu.station-shell\",\"schema\":\"kanizu.station-shell\",\"schema_version\":2}";
        AssertValidationFails(dupRoot, ProjectedHandoverV2Contract.StationShellSchema, "V2-JSON-INVALID");

        (JObject shell, _) = BuildFullTwelveKindPair(model: SyntheticModelId, seq: 1);
        string raw = shell.ToString(Formatting.None);
        string dupNested = raw.Replace("\"elevation_m\":10.8", "\"elevation_m\":10.8,\"elevation_m\":10.8");
        Assert.NotEqual(raw, dupNested);
        AssertValidationFails(dupNested, ProjectedHandoverV2Contract.StationShellSchema, "V2-JSON-INVALID");
    }

    [Fact]
    public void Corruptions_FrameConstantsAndEpsg_RejectedFailFast()
    {
        (JObject shell, _) = BuildFullTwelveKindPair(model: SyntheticModelId, seq: 1);

        JObject badKind = (JObject)shell.DeepClone();
        badKind["frame"]!["kind"] = "enu";
        AssertValidationFails(badKind.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-FRAME-KIND");

        JObject badEpsg = (JObject)shell.DeepClone();
        badEpsg["frame"]!["epsg"] = 4326; // Geographic WGS84 forbidden
        AssertValidationFails(badEpsg.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-FRAME-EPSG");

        JObject badQuantum = (JObject)shell.DeepClone();
        badQuantum["frame"]!["quantum_m"] = 0.001d;
        AssertValidationFails(badQuantum.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-FRAME-QUANTUM");

        JObject badEqTol = (JObject)shell.DeepClone();
        badEqTol["frame"]!["eq_tol_m"] = 0.002d;
        AssertValidationFails(badEqTol.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-FRAME-EQ-TOL");

        JObject badHeightBasis = (JObject)shell.DeepClone();
        badHeightBasis["frame"]!["height_basis"] = "tp";
        AssertValidationFails(badHeightBasis.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-FRAME-HEIGHT-BASIS");
    }

    [Fact]
    public void Corruptions_FacetHashAndHandoverId_RejectedFailFast()
    {
        (JObject shell, _) = BuildFullTwelveKindPair(model: SyntheticModelId, seq: 1);

        // Tamper facet hash without changing facet
        JObject badFacetHash = (JObject)shell.DeepClone();
        badFacetHash["elements"]![0]!["sync"]!["hashes"]!["geometry"] = "deadbeefdeadbeef";
        AssertValidationFails(badFacetHash.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-HASH-MISMATCH");

        // Tamper geometry value without updating hash
        JObject tamperedGeom = (JObject)shell.DeepClone();
        tamperedGeom["elements"]![0]!["sync"]!["facets"]!["geometry"]!["elevation_m"] = 99.9d;
        AssertValidationFails(tamperedGeom.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-HASH-MISMATCH");

        // Tamper handover_id with valid regex but wrong digest
        JObject badHandoverId = (JObject)shell.DeepClone();
        badHandoverId["handover_id"] = "h:0000000000000000";
        AssertValidationFails(badHandoverId.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-HANDOVER-ID-MISMATCH");

        // Malformed handover_id regex
        JObject malformedId = (JObject)shell.DeepClone();
        malformedId["handover_id"] = "not-a-valid-id";
        AssertValidationFails(malformedId.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-HANDOVER-ID");
    }

    [Fact]
    public void Corruptions_InvalidEnums_RejectedFailFast()
    {
        // 1. Invalid wall_class
        JObject badWall = BuildSignedDocument(
            ProjectedHandoverV2Contract.StationShellSchema, "Synthetic Station", "", 1, SyntheticEpsg, true,
            ProjectedHandoverV2Contract.ShellScopeKinds,
            new[]
            {
                BuildSignedElement("level:1F", "level", "1F", "level:1F", "revit", new JObject { ["elevation_m"] = 10.8d }),
                BuildSignedElement("w1", "wall", "1F", "wall:w1", "kanizu",
                    new JObject { ["pts"] = new JArray(Pt(0, 0, 0), Pt(5, 0, 0)), ["height_m"] = 3.0d, ["thickness_m"] = 0.2d },
                    type: new JObject { ["wall_class"] = "curtain_wall", ["wall_type"] = "T" }),
            });
        AssertValidationFails(badWall.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-ENUM");

        // 2. Invalid door_kind
        JObject badDoor = BuildSignedDocument(
            ProjectedHandoverV2Contract.StationShellSchema, "Synthetic Station", "", 1, SyntheticEpsg, true,
            ProjectedHandoverV2Contract.ShellScopeKinds,
            new[]
            {
                BuildSignedElement("level:1F", "level", "1F", "level:1F", "revit", new JObject { ["elevation_m"] = 10.8d }),
                BuildSignedElement("op1", "opening", "1F", "opening:op1", "kanizu",
                    new JObject { ["pts"] = new JArray { Pt(1, 0, 0) }, ["width_m"] = 1.2d, ["height_m"] = 2.1d },
                    type: new JObject { ["door_kind"] = "revolving_magic", ["family"] = "KNZ_OPEN_DoorSwing" },
                    attrs: new JObject { ["host"] = "", ["freestanding"] = true }),
            });
        AssertValidationFails(badDoor.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-ENUM");

        // 3. Invalid escalator direction
        JObject badDir = BuildSignedDocument(
            ProjectedHandoverV2Contract.VerticalCirculationSchema, "Synthetic Station", "", 1, SyntheticEpsg, true,
            ProjectedHandoverV2Contract.VerticalScopeKinds,
            new[]
            {
                BuildSignedElement("es1", "escalator", "1F", "escalator:es1", "kanizu",
                    new JObject { ["path"] = new JArray(Pt(0, 0, 0), Pt(8, 0, 4.5)), ["width_m"] = 1.2d },
                    type: new JObject { ["family"] = "KNZ_CIRC_Escalator" },
                    attrs: new JObject { ["direction"] = "sideways", ["upper_level"] = "2F" }),
            });
        AssertValidationFails(badDir.ToString(Formatting.None), ProjectedHandoverV2Contract.VerticalCirculationSchema, "V2-ENUM");

        // 4. Invalid void reason
        JObject badVoid = BuildSignedDocument(
            ProjectedHandoverV2Contract.VerticalCirculationSchema, "Synthetic Station", "", 1, SyntheticEpsg, true,
            ProjectedHandoverV2Contract.VerticalScopeKinds,
            new[]
            {
                BuildSignedElement("v1", "void", "2F", "void:v1", "kanizu",
                    new JObject { ["ring"] = RectRing(0, 0, 4, 3, 0) },
                    attrs: new JObject { ["reason"] = "meteor_impact" }),
            });
        AssertValidationFails(badVoid.ToString(Formatting.None), ProjectedHandoverV2Contract.VerticalCirculationSchema, "V2-ENUM");
    }

    [Fact]
    public void Corruptions_DanglingReferences_Duplicates_AndReservedSeparator_RejectedFailFast()
    {
        // 1. Dangling opening.attrs.host
        JObject danglingHost = BuildSignedDocument(
            ProjectedHandoverV2Contract.StationShellSchema, "Synthetic Station", "", 1, SyntheticEpsg, true,
            ProjectedHandoverV2Contract.ShellScopeKinds,
            new[]
            {
                BuildSignedElement("level:1F", "level", "1F", "level:1F", "revit", new JObject { ["elevation_m"] = 10.8d }),
                BuildSignedElement("op1", "opening", "1F", "opening:op1", "kanizu",
                    new JObject { ["pts"] = new JArray { Pt(1, 0, 0) }, ["width_m"] = 1.2d, ["height_m"] = 2.1d },
                    type: new JObject { ["door_kind"] = "swing", ["family"] = "KNZ_OPEN_DoorSwing" },
                    attrs: new JObject { ["host"] = "wall:does-not-exist" }),
            });
        AssertValidationFails(danglingHost.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-OPENING-HOST");

        // 2. Empty opening.attrs.host WITHOUT freestanding:true
        JObject missingFreestanding = BuildSignedDocument(
            ProjectedHandoverV2Contract.StationShellSchema, "Synthetic Station", "", 1, SyntheticEpsg, true,
            ProjectedHandoverV2Contract.ShellScopeKinds,
            new[]
            {
                BuildSignedElement("level:1F", "level", "1F", "level:1F", "revit", new JObject { ["elevation_m"] = 10.8d }),
                BuildSignedElement("op1", "opening", "1F", "opening:op1", "kanizu",
                    new JObject { ["pts"] = new JArray { Pt(1, 0, 0) }, ["width_m"] = 1.2d, ["height_m"] = 2.1d },
                    type: new JObject { ["door_kind"] = "opening", ["family"] = "KNZ_OPEN_Opening" },
                    attrs: new JObject { ["host"] = "" }),
            });
        AssertValidationFails(missingFreestanding.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-OPENING-HOST");

        // 3. Dangling tactile.attrs.faces
        JObject danglingFaces = BuildSignedDocument(
            ProjectedHandoverV2Contract.StationShellSchema, "Synthetic Station", "", 1, SyntheticEpsg, true,
            ProjectedHandoverV2Contract.ShellScopeKinds,
            new[]
            {
                BuildSignedElement("level:1F", "level", "1F", "level:1F", "revit", new JObject { ["elevation_m"] = 10.8d }),
                BuildSignedElement("tc1", "tactile", "1F", "tactile:tc1", "kanizu",
                    new JObject { ["path"] = new JArray(Pt(0, 0, 0), Pt(8, 0, 0)), ["width_m"] = 0.3d },
                    type: new JObject { ["finish"] = "yellow_dots" },
                    attrs: new JObject { ["faces"] = "track:missing" }),
            });
        AssertValidationFails(danglingFaces.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-TACTILE-FACES");

        // 4. Duplicate sync.key
        JObject dupKey = BuildSignedDocument(
            ProjectedHandoverV2Contract.StationShellSchema, "Synthetic Station", "", 1, SyntheticEpsg, true,
            ProjectedHandoverV2Contract.ShellScopeKinds,
            new[]
            {
                BuildSignedElement("level:1F", "level", "1F", "level:1F", "revit", new JObject { ["elevation_m"] = 10.8d }),
                BuildSignedElement("w1", "wall", "1F", "wall:same", "kanizu",
                    new JObject { ["pts"] = new JArray(Pt(0, 0, 0), Pt(5, 0, 0)), ["height_m"] = 3.0d, ["thickness_m"] = 0.2d },
                    type: new JObject { ["wall_class"] = "perimeter", ["wall_type"] = "T" }),
                BuildSignedElement("w2", "wall", "1F", "wall:same", "kanizu",
                    new JObject { ["pts"] = new JArray(Pt(0, 5, 0), Pt(5, 5, 0)), ["height_m"] = 3.0d, ["thickness_m"] = 0.2d },
                    type: new JObject { ["wall_class"] = "perimeter", ["wall_type"] = "T" }),
            });
        AssertValidationFails(dupKey.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-DUPLICATE-KEY");

        // 5. Reserved ::host: separator in sync.key
        JObject reservedSep = BuildSignedDocument(
            ProjectedHandoverV2Contract.StationShellSchema, "Synthetic Station", "", 1, SyntheticEpsg, true,
            ProjectedHandoverV2Contract.ShellScopeKinds,
            new[]
            {
                BuildSignedElement("level:1F", "level", "1F", "level:1F", "revit", new JObject { ["elevation_m"] = 10.8d }),
                BuildSignedElement("w1", "wall", "1F", "wall:w1::host:501", "kanizu",
                    new JObject { ["pts"] = new JArray(Pt(0, 0, 0), Pt(5, 0, 0)), ["height_m"] = 3.0d, ["thickness_m"] = 0.2d },
                    type: new JObject { ["wall_class"] = "perimeter", ["wall_type"] = "T" }),
            });
        AssertValidationFails(reservedSep.ToString(Formatting.None), ProjectedHandoverV2Contract.StationShellSchema, "V2-RESERVED-SEPARATOR");
    }

    [Fact]
    public void Corruptions_AssemblyLabelMismatch_AndUnresolvedLandingRef_RejectedFailFast()
    {
        // 1. Flight label mismatch between geometry.flights and rails
        JObject labelMismatch = BuildSignedDocument(
            ProjectedHandoverV2Contract.VerticalCirculationSchema, "Synthetic Station", "", 1, SyntheticEpsg, true,
            ProjectedHandoverV2Contract.VerticalScopeKinds,
            new[]
            {
                BuildSignedElement(
                    "asm1", "assembly", "1F", "assembly:asm1", "kanizu",
                    geometry: new JObject
                    {
                        ["flights"] = new JObject
                        {
                            ["f1"] = new JObject { ["path"] = new JArray(Pt(0, 0, 0), Pt(4, 0, 2.25)), ["width_m"] = 1.8d, ["tread_m"] = 0.3d, ["riser_m"] = 0.15d },
                        },
                        ["landings"] = new JObject(),
                    },
                    type: new JObject { ["stairs_type"] = "KNZ_Stair_Concrete" },
                    attrs: new JObject
                    {
                        ["flights"] = new JObject { ["f1"] = new JObject { ["from"] = "F:0", ["to"] = "F:1" } },
                        ["landings"] = new JObject(),
                    },
                    rails: new JObject
                    {
                        ["f_wrong"] = new JObject { ["left"] = "on", ["right"] = "on" },
                    }),
            });
        AssertValidationFails(labelMismatch.ToString(Formatting.None), ProjectedHandoverV2Contract.VerticalCirculationSchema, "V2-ASSEMBLY-LABEL-MISMATCH");

        // 2. Unresolved L:<missing> landing reference
        JObject unresolvedLanding = BuildSignedDocument(
            ProjectedHandoverV2Contract.VerticalCirculationSchema, "Synthetic Station", "", 1, SyntheticEpsg, true,
            ProjectedHandoverV2Contract.VerticalScopeKinds,
            new[]
            {
                BuildSignedElement(
                    "asm1", "assembly", "1F", "assembly:asm1", "kanizu",
                    geometry: new JObject
                    {
                        ["flights"] = new JObject
                        {
                            ["f1"] = new JObject { ["path"] = new JArray(Pt(0, 0, 0), Pt(4, 0, 2.25)), ["width_m"] = 1.8d, ["tread_m"] = 0.3d, ["riser_m"] = 0.15d },
                        },
                        ["landings"] = new JObject(),
                    },
                    type: new JObject { ["stairs_type"] = "KNZ_Stair_Concrete" },
                    attrs: new JObject
                    {
                        ["flights"] = new JObject { ["f1"] = new JObject { ["from"] = "F:0", ["to"] = "L:nonexistent" } },
                        ["landings"] = new JObject(),
                    },
                    rails: new JObject
                    {
                        ["f1"] = new JObject { ["left"] = "on", ["right"] = "off" },
                    }),
            });
        AssertValidationFails(unresolvedLanding.ToString(Formatting.None), ProjectedHandoverV2Contract.VerticalCirculationSchema, "V2-ASSEMBLY-LANDING-REF");
    }

    [Fact]
    public void Corruptions_NonFiniteCoordinate_AndInvalidRingDimensions_RejectedFailFast()
    {
        (JObject shell, _) = BuildFullTwelveKindPair(model: SyntheticModelId, seq: 1);

        // Non-finite NaN coordinate injected directly into JSON text
        string nanJson = shell.ToString(Formatting.None).Replace("10.8", "NaN");
        AssertValidationFails(nanJson, ProjectedHandoverV2Contract.StationShellSchema, "V2-NONFINITE");

        // Ring with fewer than 3 distinct vertices
        JObject badRing = BuildSignedDocument(
            ProjectedHandoverV2Contract.VerticalCirculationSchema, "Synthetic Station", "", 1, SyntheticEpsg, true,
            ProjectedHandoverV2Contract.VerticalScopeKinds,
            new[]
            {
                BuildSignedElement("v1", "void", "2F", "void:v1", "kanizu",
                    new JObject { ["ring"] = new JArray(Pt(0, 0, 0), Pt(2, 0, 0), Pt(0, 0, 0)) },
                    attrs: new JObject { ["reason"] = "slab_hole" }),
            });
        AssertValidationFails(badRing.ToString(Formatting.None), ProjectedHandoverV2Contract.VerticalCirculationSchema, "V2-VOID-GEOM");
    }

    [Fact]
    public void Corruptions_CrossDocumentSeqEpsgModelMismatch_RejectedBeforeAnyTransaction()
    {
        KanizuBootstrapSyncOptions enabled = new() { IncludeShellImport = true, IncludeVerticalImport = true };

        // 1. seq mismatch between shell (seq=1) and vertical (seq=2)
        (JObject shell1, _) = BuildFullTwelveKindPair(model: SyntheticModelId, seq: 1);
        (_, JObject vert2) = BuildFullTwelveKindPair(model: SyntheticModelId, seq: 2);
        LoadedKanizuBootstrap seqMismatch = WriteBundleAndLoadManifest(shell1, vert2, modelId: SyntheticModelId);
        KanizuBootstrapPreflightException exSeq = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(seqMismatch, enabled));
        Assert.Equal("BS-HO-SEQ-MISMATCH", exSeq.Code);

        // 2. EPSG mismatch against manifest (manifest 6677 vs handover 6676)
        (JObject shellEpsg, JObject vertEpsg) = BuildFullTwelveKindPair(model: SyntheticModelId, seq: 1, epsg: 6676);
        LoadedKanizuBootstrap epsgMismatch = WriteBundleAndLoadManifest(shellEpsg, vertEpsg, modelId: SyntheticModelId, manifestEpsg: 6677);
        KanizuBootstrapPreflightException exEpsg = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(epsgMismatch, enabled));
        Assert.Equal("BS-HO-EPSG-MISMATCH", exEpsg.Code);

        // 3. Model ID mismatch between shell and vertical
        (JObject shellM1, _) = BuildFullTwelveKindPair(model: SyntheticModelId, seq: 1);
        (_, JObject vertM2) = BuildFullTwelveKindPair(model: "99999999-2222-3333-4444-555555555555", seq: 1);
        LoadedKanizuBootstrap modelMismatch = WriteBundleAndLoadManifest(shellM1, vertM2, modelId: null);
        KanizuBootstrapPreflightException exModel = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(modelMismatch, enabled));
        Assert.Equal("BS-HO-MODEL-MISMATCH", exModel.Code);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static void AssertValidationFails(string json, string expectedSchema, string expectedCode)
    {
        ProjectedHandoverV2ValidationException ex = Assert.Throws<ProjectedHandoverV2ValidationException>(() =>
            ProjectedHandoverV2Parser.ParseJson(json, expectedSchema));
        Assert.Equal(expectedCode, ex.Code);
    }

    private LoadedKanizuBootstrap WriteBundleAndLoadManifest(
        JObject shellJson,
        JObject vertJson,
        string? modelId,
        int manifestEpsg = (int)SyntheticEpsg)
    {
        string handoverDir = Path.Combine(_bundleDir, "handover");
        Directory.CreateDirectory(handoverDir);
        File.WriteAllText(Path.Combine(handoverDir, "station-shell.v2.json"), shellJson.ToString(Formatting.None), Encoding.UTF8);
        File.WriteAllText(Path.Combine(handoverDir, "vertical-circulation.v2.json"), vertJson.ToString(Formatting.None), Encoding.UTF8);

        JObject manifest = new()
        {
            ["schema"] = KanizuBootstrapContract.ExpectedSchema,
            ["schemaVersion"] = KanizuBootstrapContract.SupportedSchemaVersion,
            ["stationId"] = "synthetic",
            ["stationUuid"] = SyntheticStationUuid,
            ["stationName"] = "Synthetic Station",
            ["anchorRevision"] = 1,
            ["crs"] = new JObject
            {
                ["projectEpsg"] = manifestEpsg,
                ["verticalDatumEpsg"] = 6695,
                ["northReference"] = "gridNorth",
                ["combinedScaleFactor"] = 0.9999d,
                ["meridianConvergenceRad"] = 0.0d,
            },
            ["anchor"] = new JObject
            {
                ["latitude"] = 36.0d,
                ["longitude"] = 139.83333333333334d,
                ["eastingM"] = BaseE,
                ["northingM"] = BaseN,
                ["elevationTpM"] = 10.8d,
                ["trueNorthAngleDeg"] = 0.0d,
            },
            ["levels"] = new JArray
            {
                new JObject { ["id"] = "lvl-b1f", ["name"] = "B1F", ["ordinal"] = -1, ["elevationTpM"] = 6.3d, ["handoverLabels"] = new JArray("B1F") },
                new JObject { ["id"] = "lvl-1f", ["name"] = "1F", ["ordinal"] = 0, ["elevationTpM"] = 10.8d, ["handoverLabels"] = new JArray("1F") },
                new JObject { ["id"] = "lvl-2f", ["name"] = "2F", ["ordinal"] = 1, ["elevationTpM"] = 15.3d, ["handoverLabels"] = new JArray("2F") },
            },
            ["handover"] = new JObject
            {
                ["stationShellPath"] = "handover/station-shell.v2.json",
                ["verticalCirculationPath"] = "handover/vertical-circulation.v2.json",
            },
        };
        if (modelId is not null)
        {
            manifest["modelId"] = modelId;
        }

        string manifestPath = Path.Combine(_bundleDir, KanizuBootstrapContract.ManifestFileName);
        string manifestText = manifest.ToString(Formatting.Indented);
        File.WriteAllText(manifestPath, manifestText, Encoding.UTF8);
        return KanizuBootstrapManifestLoader.Load(manifestPath);
    }

    private static (JObject Shell, JObject Vertical) BuildFullTwelveKindPair(
        string model,
        ulong seq,
        uint epsg = SyntheticEpsg,
        string? level1FAdopts = null,
        double wall1ShiftEastM = 0.0d,
        double assemblyShiftNorthM = 0.0d,
        string gateLevel = "1F")
    {
        JObject shell = BuildSignedDocument(
            ProjectedHandoverV2Contract.StationShellSchema,
            "Synthetic Station",
            model,
            seq,
            epsg,
            complete: true,
            ProjectedHandoverV2Contract.ShellScopeKinds,
            new[]
            {
                BuildSignedElement("level:B1F", "level", "B1F", "level:B1F", "revit", new JObject { ["elevation_m"] = 6.3d }),
                BuildSignedElement("level:1F", "level", "1F", "level:1F", "revit", new JObject { ["elevation_m"] = 10.8d }, adopts: level1FAdopts),
                BuildSignedElement("level:2F", "level", "2F", "level:2F", "revit", new JObject { ["elevation_m"] = 15.3d }),
                BuildSignedElement(
                    "w1", "wall", "1F", "wall:w1", "kanizu",
                    new JObject
                    {
                        ["pts"] = new JArray(Pt(0 + wall1ShiftEastM, 0, 0), Pt(10 + wall1ShiftEastM, 0, 0)),
                        ["height_m"] = 4.5d,
                        ["thickness_m"] = 0.25d,
                    },
                    type: new JObject { ["wall_class"] = "perimeter", ["wall_type"] = "KNZ_Wall_Perimeter_250" }),
                BuildSignedElement(
                    "w2", "wall", "1F", "wall:w2", "kanizu",
                    new JObject
                    {
                        ["pts"] = new JArray(Pt(0, 8, 0), Pt(10, 8, 0)),
                        ["height_m"] = 3.2d,
                        ["thickness_m"] = 0.15d,
                    },
                    type: new JObject { ["wall_class"] = "partition", ["wall_type"] = "KNZ_Wall_Partition_150" }),
                BuildSignedElement(
                    "sl1", "slab", "1F", "slab:sl1", "kanizu",
                    new JObject
                    {
                        ["ring"] = RectRing(0, 0, 12, 8, 0),
                        ["thickness_m"] = 0.25d,
                    },
                    type: new JObject { ["floor_type"] = "KNZ_Floor_Concourse" }),
                BuildSignedElement(
                    "sl-ramp", "slab", "1F", "slab:sl-ramp", "kanizu",
                    new JObject
                    {
                        ["ring"] = new JArray(Pt(12, 0, 0.0), Pt(16, 0, 0.4), Pt(16, 3, 0.4), Pt(12, 3, 0.0)),
                        ["thickness_m"] = 0.20d,
                    },
                    type: new JObject { ["floor_type"] = "KNZ_Floor_Ramp" },
                    attrs: new JObject { ["role"] = "ramp" }),
                BuildSignedElement(
                    "op1", "opening", "1F", "opening:op1", "kanizu",
                    new JObject
                    {
                        ["pts"] = new JArray { Pt(5 + wall1ShiftEastM, 0, 0.0) },
                        ["width_m"] = 1.8d,
                        ["height_m"] = 2.4d,
                    },
                    type: new JObject { ["door_kind"] = "auto", ["family"] = "KNZ_OPEN_DoorAuto" },
                    attrs: new JObject { ["host"] = "wall:w1" }),
                BuildSignedElement(
                    "op-free", "opening", "1F", "opening:op-free", "kanizu",
                    new JObject
                    {
                        ["pts"] = new JArray { Pt(6, 4, 0.0) },
                        ["width_m"] = 2.0d,
                        ["height_m"] = 2.4d,
                    },
                    type: new JObject { ["door_kind"] = "opening", ["family"] = "KNZ_OPEN_Opening" },
                    attrs: new JObject { ["host"] = "", ["freestanding"] = true }),
                BuildSignedElement(
                    "gt1", "gate", gateLevel, "gate:gt1", "kanizu",
                    new JObject
                    {
                        ["path"] = new JArray(Pt(2, 2, 0), Pt(6, 2, 0)),
                        ["depth_m"] = 1.4d,
                        ["height_m"] = 1.0d,
                    },
                    type: new JObject { ["family"] = "KNZ_FIX_TicketGateBank", ["lanes"] = 4 },
                    attrs: new JObject { ["ic_pads"] = "both_ends", ["paid_side"] = "north", ["symmetric"] = true }),
                BuildSignedElement(
                    "lk1", "locker", "1F", "locker:lk1", "kanizu",
                    new JObject
                    {
                        ["path"] = new JArray(Pt(1, 7, 0), Pt(4, 7, 0)),
                        ["depth_m"] = 0.6d,
                        ["height_m"] = 1.8d,
                    },
                    type: new JObject { ["family"] = "KNZ_FIX_LockerBank", ["cols"] = 6, ["tier_seams_mm"] = new JArray(450, 900, 1350) },
                    attrs: new JObject { ["classified_by"] = "kanizu", ["source"] = "synthetic" }),
                BuildSignedElement(
                    "tr1", "track", "B1F", "track:tr1", "kanizu",
                    new JObject
                    {
                        ["path"] = new JArray(Pt(-10, -4, -1.1), Pt(10, -4, -1.1), Pt(30, -4, -1.1)),
                        ["gauge_m"] = 1.067d,
                    },
                    type: new JObject { ["family"] = "KNZ_RAIL_Track" }),
                BuildSignedElement(
                    "tc1", "tactile", "B1F", "tactile:tc1", "kanizu",
                    new JObject
                    {
                        ["path"] = new JArray(Pt(-8, -2, 0), Pt(8, -2, 0)),
                        ["width_m"] = 0.30d,
                    },
                    type: new JObject { ["finish"] = "yellow_dots" },
                    attrs: new JObject { ["faces"] = "track:tr1" }),
                BuildSignedElement(
                    "tc2", "tactile", "1F", "tactile:tc2", "kanizu",
                    new JObject
                    {
                        ["path"] = new JArray(Pt(0, 3, 0), Pt(5, 3, 0)),
                        ["width_m"] = 0.30d,
                    },
                    type: new JObject { ["finish"] = "yellow_lines" },
                    attrs: new JObject { ["faces"] = "" }),
            });

        JObject vert = BuildSignedDocument(
            ProjectedHandoverV2Contract.VerticalCirculationSchema,
            "Synthetic Station",
            model,
            seq,
            epsg,
            complete: true,
            ProjectedHandoverV2Contract.VerticalScopeKinds,
            new[]
            {
                BuildSignedElement(
                    "asm-Y", "assembly", "1F", "assembly:asm-Y", "kanizu",
                    geometry: new JObject
                    {
                        ["flights"] = new JObject
                        {
                            ["y-lo"] = new JObject
                            {
                                ["path"] = new JArray(Pt(0, 10 + assemblyShiftNorthM, 0.0), Pt(4.2, 10 + assemblyShiftNorthM, 2.25)),
                                ["width_m"] = 2.0d,
                                ["tread_m"] = 0.30d,
                                ["riser_m"] = 0.15d,
                            },
                            ["y-hi-a"] = new JObject
                            {
                                ["path"] = new JArray(Pt(6.2, 11, 2.25), Pt(10.4, 11, 4.5)),
                                ["width_m"] = 1.8d,
                                ["tread_m"] = 0.30d,
                                ["riser_m"] = 0.15d,
                            },
                            ["y-hi-b"] = new JObject
                            {
                                ["path"] = new JArray(Pt(6.2, 9, 2.25), Pt(10.4, 9, 4.5)),
                                ["width_m"] = 1.6d,
                                ["tread_m"] = 0.30d,
                                ["riser_m"] = 0.15d,
                            },
                        },
                        ["landings"] = new JObject
                        {
                            ["my"] = new JObject { ["ring"] = RectRing(4.2, 8, 6.2, 12, 2.25) },
                        },
                    },
                    type: new JObject { ["stairs_type"] = "KNZ_Stair_Concrete" },
                    attrs: new JObject
                    {
                        ["flights"] = new JObject
                        {
                            ["y-lo"] = new JObject { ["from"] = "F:0", ["to"] = "L:my" },
                            ["y-hi-a"] = new JObject { ["from"] = "L:my", ["to"] = "F:1" },
                            ["y-hi-b"] = new JObject { ["from"] = "L:my", ["to"] = "D:4.5m" },
                        },
                        ["landings"] = new JObject
                        {
                            ["my"] = new JObject { ["branch_floor"] = "" },
                        },
                    },
                    rails: new JObject
                    {
                        ["y-lo"] = new JObject { ["left"] = "on", ["right"] = "on" },
                        ["y-hi-a"] = new JObject { ["left"] = "on", ["right"] = "off" },
                        ["y-hi-b"] = new JObject { ["left"] = "off", ["right"] = "on" },
                    }),
                BuildSignedElement(
                    "es1", "escalator", "1F", "escalator:es1", "kanizu",
                    geometry: new JObject
                    {
                        ["path"] = new JArray(Pt(0, 14, 0.0), Pt(11.25, 14, 4.5)),
                        ["width_m"] = 1.2d,
                    },
                    type: new JObject { ["family"] = "KNZ_CIRC_Escalator" },
                    attrs: new JObject
                    {
                        ["direction"] = "up",
                        ["upper_level"] = "2F",
                        ["upper_bridge_s_m"] = 1.25d,
                    }),
                BuildSignedElement(
                    "mw1", "escalator", "1F", "escalator:mw1", "kanizu",
                    geometry: new JObject
                    {
                        ["path"] = new JArray(Pt(0, 17, 0.0), Pt(15.0, 17, 0.0)),
                        ["width_m"] = 1.4d,
                    },
                    type: new JObject { ["family"] = "KNZ_CIRC_MovingWalkway" },
                    attrs: new JObject
                    {
                        ["direction"] = "bidirectional",
                        ["upper_level"] = "1F",
                    }),
                BuildSignedElement(
                    "ev1", "shaft", "B1F", "shaft:ev1", "kanizu",
                    geometry: new JObject
                    {
                        ["ring"] = RectRing(14, 10, 16.4, 12, 0.0),
                        ["height_m"] = 9.0d,
                    },
                    type: new JObject
                    {
                        ["enclosure"] = "matte_white",
                        ["glass"] = false,
                        ["door"] = "stainless_recessed",
                    },
                    attrs: new JObject
                    {
                        ["stops"] = new JArray("B1F", "1F", "2F"),
                        ["door_facing"] = "south",
                        ["stop_doors"] = new JObject { ["B1F"] = "south", ["1F"] = "south", ["2F"] = "north" },
                    }),
                BuildSignedElement(
                    "vd1", "void", "2F", "void:vd1", "kanizu",
                    geometry: new JObject { ["ring"] = RectRing(14, 10, 16.4, 12, 0.0) },
                    attrs: new JObject { ["reason"] = "elevator_shaft" }),
            });

        return (shell, vert);
    }

    private static JArray Pt(double dx, double dy, double h) => new(BaseE + dx, BaseN + dy, h);

    private static JArray RectRing(double x0, double y0, double x1, double y1, double h) =>
        new(Pt(x0, y0, h), Pt(x1, y0, h), Pt(x1, y1, h), Pt(x0, y1, h));

    private static JObject BuildSignedElement(
        string id,
        string kind,
        string level,
        string syncKey,
        string steward,
        JObject geometry,
        JObject? type = null,
        JObject? attrs = null,
        JObject? rails = null,
        string? adopts = null)
    {
        JObject facets = new() { ["geometry"] = geometry };
        JObject hashes = new() { ["geometry"] = CanonicalFacetHasher.HashFacet(geometry) };

        if (type is not null)
        {
            facets["type"] = type;
            hashes["type"] = CanonicalFacetHasher.HashFacet(type);
        }

        if (attrs is not null)
        {
            facets["attrs"] = attrs;
            hashes["attrs"] = CanonicalFacetHasher.HashFacet(attrs);
        }

        if (rails is not null)
        {
            facets["rails"] = rails;
            hashes["rails"] = CanonicalFacetHasher.HashFacet(rails);
        }

        JObject sync = new()
        {
            ["key"] = syncKey,
            ["steward"] = steward,
        };
        if (adopts is not null)
        {
            sync["adopts"] = adopts;
        }

        sync["facets"] = facets;
        sync["hashes"] = hashes;

        return new JObject
        {
            ["id"] = id,
            ["kind"] = kind,
            ["level"] = level,
            ["sync"] = sync,
        };
    }

    private static JObject BuildSignedDocument(
        string schema,
        string stationName,
        string model,
        ulong seq,
        uint epsg,
        bool complete,
        IReadOnlyList<string> kinds,
        IReadOnlyList<JObject> elements,
        IReadOnlyList<string>? suppressed = null)
    {
        IReadOnlyList<string> sup = suppressed ?? Array.Empty<string>();
        List<CanonicalFacetHasher.HandoverIdElement> idEntries = new(elements.Count);
        foreach (JObject el in elements)
        {
            Dictionary<string, string> hashes = new(StringComparer.Ordinal);
            foreach (JProperty p in ((JObject)el["sync"]!["hashes"]!).Properties())
            {
                hashes[p.Name] = p.Value.Value<string>()!;
            }

            idEntries.Add(new CanonicalFacetHasher.HandoverIdElement(
                el["kind"]!.Value<string>()!,
                el["sync"]!["key"]!.Value<string>()!,
                hashes));
        }

        string handoverId = CanonicalFacetHasher.ComputeHandoverId(schema, model, seq, epsg, idEntries, sup);

        return new JObject
        {
            ["schema"] = schema,
            ["schema_version"] = 2,
            ["station_name"] = stationName,
            ["model"] = model,
            ["handover_id"] = handoverId,
            ["parent_handover_id"] = JValue.CreateNull(),
            ["seq"] = seq,
            ["scope"] = new JObject
            {
                ["complete"] = complete,
                ["kinds"] = new JArray(kinds),
            },
            ["frame"] = new JObject
            {
                ["kind"] = "grid",
                ["epsg"] = epsg,
                ["quantum_m"] = 0.0001d,
                ["eq_tol_m"] = 0.0005d,
                ["height_basis"] = "level",
                ["revit_frame"] = JValue.CreateNull(),
            },
            ["suppressed"] = new JArray(sup),
            ["elements"] = new JArray(elements),
        };
    }

    private static List<ProjectedV2TargetLevel> BuildSyntheticTargetLevels(string renamed1F = "1F") =>
        new()
        {
            new ProjectedV2TargetLevel(101, "revit-level-uid-b1f", "B1F", -4.5d * ProjectedHandoverTransform.MetersToFeet, "lvl-b1f", "B1F", -1, new[] { "B1F" }),
            new ProjectedV2TargetLevel(102, "revit-level-uid-1f", renamed1F, 0.0d, "lvl-1f", "1F", 0, new[] { "1F" }),
            new ProjectedV2TargetLevel(103, "revit-level-uid-2f", "2F", 4.5d * ProjectedHandoverTransform.MetersToFeet, "lvl-2f", "2F", 1, new[] { "2F" }),
        };

    private static void SimulateApply(
        ProjectedHandoverV2Plan plan,
        KanizuSyncBindingStorePayload bindings,
        Dictionary<string, LiveRevitElementDescriptor> liveDocs,
        string runTag)
    {
        string ownerApp = ProjectedHandoverV2Planner.OwnerApplicationIdForSchema(plan.Document.Schema);
        foreach (PlannedProjectedV2Element item in plan.Elements)
        {
            foreach (string oldUid in item.PreviousUniqueIdsToDelete)
            {
                liveDocs.Remove(oldUid);
            }

            if (item.Action == ProjectedV2ElementAction.AdoptLevel)
            {
                bindings.UpsertBinding(new KanizuSyncBindingEntry
                {
                    StationUuid = plan.StationUuid,
                    ModelId = plan.ModelId,
                    SyncKey = item.SyncKey,
                    Schema = plan.Document.Schema,
                    Kind = item.Kind,
                    DiagnosticId = item.Source.Id,
                    RevitUniqueId = item.TargetLevel.UniqueId,
                    LevelUniqueId = item.TargetLevel.UniqueId,
                    FacetHashes = CloneStringDictionary(item.Source.Sync.Hashes),
                    BuildMode = "RevitLevelSteward",
                    LastSeq = plan.Document.Seq,
                });
                continue;
            }

            if (item.Action == ProjectedV2ElementAction.SkipExisting)
            {
                continue;
            }

            string newUid = $"{runTag}:{item.SyncKey}";
            liveDocs[newUid] = new LiveRevitElementDescriptor(
                newUid,
                item.Kind,
                "OST_GenericModel",
                ownerApp,
                item.SyncKey,
                item.Source.Id,
                item.SyncKey,
                ownerApp,
                item.SyncKey);

            // Mirrors the executor: stair runs and landings are separate stamped elements bound as children.
            Dictionary<string, KanizuSyncChildBinding> children = new(StringComparer.Ordinal);
            if (item.Source is ProjectedAssemblyElement asm)
            {
                foreach (string fl in asm.Flights.Keys)
                {
                    children["flight:" + fl] = new KanizuSyncChildBinding { Label = fl, Kind = "flight", RevitUniqueId = $"{newUid}:fl:{fl}" };
                }

                foreach (string ld in asm.Landings.Keys)
                {
                    children["landing:" + ld] = new KanizuSyncChildBinding { Label = ld, Kind = "landing", RevitUniqueId = $"{newUid}:ld:{ld}" };
                }

                foreach (KanizuSyncChildBinding child in children.Values)
                {
                    liveDocs[child.RevitUniqueId] = new LiveRevitElementDescriptor(
                        child.RevitUniqueId,
                        child.Kind == "flight" ? "StairsRun" : "StairsLanding",
                        "OST_Stairs",
                        kanizuOwnerApplicationId: ownerApp,
                        kanizuOwnerLinkKey: item.SyncKey);
                }
            }

            bindings.UpsertBinding(new KanizuSyncBindingEntry
            {
                StationUuid = plan.StationUuid,
                ModelId = plan.ModelId,
                SyncKey = item.SyncKey,
                Schema = plan.Document.Schema,
                Kind = item.Kind,
                DiagnosticId = item.Source.Id,
                RevitUniqueId = newUid,
                LevelUniqueId = item.TargetLevel.UniqueId,
                UpperLevelUniqueId = item.UpperTargetLevelUniqueId ?? string.Empty,
                Children = children,
                FacetHashes = CloneStringDictionary(item.Source.Sync.Hashes),
                BuildMode = "Native",
                LastSeq = plan.Document.Seq,
            });
        }
    }

    private static Dictionary<string, string> CloneStringDictionary(IReadOnlyDictionary<string, string> source)
    {
        Dictionary<string, string> copy = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kvp in source)
        {
            copy[kvp.Key] = kvp.Value;
        }

        return copy;
    }
}
