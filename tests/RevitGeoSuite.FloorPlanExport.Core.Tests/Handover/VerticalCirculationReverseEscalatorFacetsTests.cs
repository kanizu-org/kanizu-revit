using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.GeoPackage;
using RevitGeoSuite.FloorPlanExport.Core.Geometry;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Export;
using RevitGeoSuite.Verticals.Attributes;
using RevitGeoSuite.Verticals.Escalators;
using RevitGeoSuite.Verticals.Geometry;
using RevitGeoSuite.Verticals.Handover;
using RevitGeoSuite.Verticals.Mesh;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Handover;

public sealed class VerticalCirculationReverseEscalatorFacetsTests
{
    private const string SharedSyntheticModelId = "5a3c9e10-0000-4000-8000-00000000e5c1";

    private static readonly MethodInfo BuildHandoverEscalatorInputMethod =
        typeof(FloorExportDataPreparer).GetMethod(
            "BuildHandoverEscalatorInput",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("BuildHandoverEscalatorInput method was not found.");

    private static readonly MethodInfo EnsureUniqueUnitKeysMethod =
        typeof(FloorExportDataPreparer).GetMethod(
            "EnsureUniqueUnitKeys",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("EnsureUniqueUnitKeys method was not found.");

    [Fact]
    public void BuildHandoverEscalatorInput_MapsCustomRevitFamilyPreservesSourceAndResolvesLevelRelativeElevation()
    {
        // Host level 1F is at 3.20 m; escalator starts on a 0.25 m raised plinth (3.45 m) and arrives at 2F (7.70 m).
        EscalatorEnvelopeSpec spec = new(
            elementKey: "esc-uid-01",
            center: new VerticalPoint2D(-12025.0d, -44349.5d),
            longitudinalAxis: new VerticalPoint2D(1d, 0d),
            lengthMeters: 10.0d,
            widthMeters: 1.2d,
            baseElevationMeters: 3.45d,
            topElevationMeters: 7.70d,
            kind: MovingCirculationKind.Escalator,
            direction: null,
            sourceKind: EscalatorSolverSourceKind.MeshEnvelope);

        // No knownLevels snap so raw baseZ = 3.45 m is retained while FloorExportDataPreparer matches level 1F (3.20 m) within 0.50 m.
        EscalatorEnvelopeResult envelope = EscalatorEnvelopeSolver.SolveFromEnvelopeSpec(spec, knownLevels: null);
        ExportPolygon feature = CreateEscalatorFeature(
            groupKey: "station|esc-01|0",
            sourceLabel: "Mitsubishi_Escalator_S1200",
            direction: "上り",
            upperBridgeMeters: 1.25d);

        var levelRefs = new List<(string LevelId, string Name, double ElevationMeters)>
        {
            ("L:101", "1F", 3.20d),
            ("L:102", "2F", 7.70d),
        };

        var fromRevit = CreateEscalatorFeature("station|esc-01|0", "KNZ_CIRC_Escalator", "up", null);
        var withBridge = InvokeBuildHandoverEscalatorInput(fromRevit, envelope, null, levelRefs, upperBridgeFeet: 4d);
        Assert.Equal(1.2192d, withBridge!.UpperBridgeMeters);
        Assert.Equal(1.2192d, withBridge.WithGroupKey("other").UpperBridgeMeters);
        Assert.False(fromRevit.Attributes.ContainsKey("upper_bridge_s_m"));

        VerticalHandoverEscalatorInput? input = InvokeBuildHandoverEscalatorInput(feature, envelope, null, levelRefs);
        Assert.NotNull(input);
        Assert.Equal("station|esc-01|0", input!.GroupKey);
        Assert.Equal("1F", input.BaseLevelLabel);
        Assert.Equal("2F", input.UpperLevelLabel);
        Assert.Equal(3.20d, input.BaseLevelElevationMeters!.Value, 6);
        Assert.Equal(VerticalHandoverEscalatorInput.DefaultEscalatorFamily, input.FamilyName);
        Assert.Equal("Mitsubishi_Escalator_S1200", input.SourceFamilyName);
        Assert.Equal("上り", input.DirectionOverride);
        Assert.Equal(1.25d, input.UpperBridgeMeters!.Value, 6);

        VerticalHandoverV2Document doc = VerticalCirculationHandoverV2Exporter.Build(
            new VerticalHandoverV2Options
            {
                Epsg = 6677,
                StationName = "SyntheticStation",
                Model = SharedSyntheticModelId,
                Seq = 1,
                Complete = false,
            },
            escalators: new[] { input });

        VerticalHandoverV2Element el = Assert.Single(doc.Elements);
        JArray path = (JArray)el.Sync.Facets.Geometry["path"]!;
        Assert.Equal(0.25d, path[0]![2]!.Value<double>(), 6);
        Assert.Equal(4.50d, path[1]![2]!.Value<double>(), 6);
        Assert.Equal("KNZ_CIRC_Escalator", el.Sync.Facets.Type!["family"]!.Value<string>());
        Assert.Equal("up", el.Sync.Facets.Attrs!["direction"]!.Value<string>());
        Assert.Equal("2F", el.Sync.Facets.Attrs!["upper_level"]!.Value<string>());
        Assert.Equal(1.25d, el.Sync.Facets.Attrs!["upper_bridge_s_m"]!.Value<double>(), 6);
        Assert.Equal("Mitsubishi_Escalator_S1200", el.Supplementary!["source_family"]!.Value<string>());
        Assert.Equal(3.20d, el.Supplementary!["base_level_elevation_m"]!.Value<double>(), 6);
    }

    [Fact]
    public void BuildHandoverEscalatorInput_FlatMovingWalkwayAndUnresolvedTopLevel_EmitEmptyUpperLevel()
    {
        EscalatorEnvelopeResult flatWalkway = EscalatorEnvelopeSolver.SolveFromEnvelopeSpec(
            new EscalatorEnvelopeSpec(
                elementKey: "mw-uid-01",
                center: new VerticalPoint2D(-12010.0d, -44340.0d),
                longitudinalAxis: new VerticalPoint2D(0d, 1d),
                lengthMeters: 15.0d,
                widthMeters: 1.4d,
                baseElevationMeters: 3.20d,
                topElevationMeters: 3.20d,
                kind: MovingCirculationKind.MovingWalkway,
                direction: "bidirectional",
                sourceKind: EscalatorSolverSourceKind.StarterKitFootprint),
            new[] { new KnownLevelElevation("L:101", 3.20d) });

        ExportPolygon mwFeature = CreateEscalatorFeature(
            groupKey: "station|mw-01|0",
            sourceLabel: "Otis_AutoWalk_1400",
            direction: null,
            upperBridgeMeters: null);

        var levelRefs = new List<(string LevelId, string Name, double ElevationMeters)>
        {
            ("L:101", "1F", 3.20d),
        };

        VerticalHandoverEscalatorInput? mwInput = InvokeBuildHandoverEscalatorInput(mwFeature, flatWalkway, null, levelRefs);
        Assert.NotNull(mwInput);
        Assert.Equal("1F", mwInput!.BaseLevelLabel);
        Assert.Equal(string.Empty, mwInput.UpperLevelLabel);
        Assert.Equal(VerticalHandoverEscalatorInput.DefaultMovingWalkwayFamily, mwInput.FamilyName);
        Assert.Equal("Otis_AutoWalk_1400", mwInput.SourceFamilyName);

        // Escalator whose upper landing does not snap to any known level must emit "" rather than "esc-top-...".
        EscalatorEnvelopeResult unresolvedTop = EscalatorEnvelopeSolver.SolveFromEnvelopeSpec(
            new EscalatorEnvelopeSpec(
                elementKey: "esc-orphan-01",
                center: new VerticalPoint2D(-12020.0d, -44340.0d),
                longitudinalAxis: new VerticalPoint2D(1d, 0d),
                lengthMeters: 8.0d,
                widthMeters: 1.2d,
                baseElevationMeters: 3.20d,
                topElevationMeters: 6.10d,
                kind: MovingCirculationKind.Escalator,
                direction: "up",
                sourceKind: EscalatorSolverSourceKind.MeshEnvelope),
            new[] { new KnownLevelElevation("L:101", 3.20d) });

        Assert.Equal(EscalatorLevelSnapStatus.Unresolved, unresolvedTop.TopSnapStatus);
        ExportPolygon orphanFeature = CreateEscalatorFeature("station|esc-orphan|0", "Custom_Esc", null, null);
        VerticalHandoverEscalatorInput? orphanInput = InvokeBuildHandoverEscalatorInput(orphanFeature, unresolvedTop, null, levelRefs);
        Assert.NotNull(orphanInput);
        Assert.Equal("1F", orphanInput!.BaseLevelLabel);
        Assert.Equal(string.Empty, orphanInput.UpperLevelLabel);
    }

    [Fact]
    public void EnsureUniqueUnitKeys_RekeyingEscalatorInput_PreservesAllSupplementalAndThresholdProperties()
    {
        EscalatorEnvelopeResult env = EscalatorEnvelopeSolver.SolveFromEnvelopeSpec(
            new EscalatorEnvelopeSpec(
                elementKey: "esc-dup",
                center: new VerticalPoint2D(10d, 10d),
                longitudinalAxis: new VerticalPoint2D(1d, 0d),
                lengthMeters: 10d,
                widthMeters: 1.2d,
                baseElevationMeters: 3.40d,
                topElevationMeters: 7.70d,
                kind: MovingCirculationKind.Escalator,
                direction: null,
                sourceKind: EscalatorSolverSourceKind.StarterKitFootprint),
            knownLevels: null);

        ExportLayer layer = new(
            "unit",
            GpkgGeometryType.MultiPolygon,
            new[]
            {
                new AttributeDefinition(RevitKey.AttributeName, ExportAttributeType.Text),
                new AttributeDefinition("id", ExportAttributeType.Text),
                new AttributeDefinition("category", ExportAttributeType.Text),
                new AttributeDefinition(VerticalCirculationAttributes.GroupField, ExportAttributeType.Text),
            });
        layer.AddFeature(CreateEscalatorFeature("dup-key", "Mitsubishi_S1200", "up", 1.25d, vcGroup: "dup-key"));
        layer.AddFeature(CreateEscalatorFeature("dup-key", "Mitsubishi_S1200", "up", 1.25d, vcGroup: "dup-key"));

        var stairs = new Dictionary<string, VerticalHandoverStairInput>(StringComparer.Ordinal);
        var escalators = new Dictionary<string, VerticalHandoverEscalatorInput>(StringComparer.Ordinal)
        {
            ["dup-key"] = new VerticalHandoverEscalatorInput(
                groupKey: "dup-key",
                envelope: env,
                baseLevelLabel: "1F",
                upperLevelLabel: "2F",
                familyName: "Mitsubishi_S1200",
                adoptsKey: null,
                baseLevelElevationMeters: 3.20d,
                upperBridgeMeters: 1.25d,
                sourceFamilyName: "Mitsubishi_S1200",
                directionOverride: "上り"),
        };

        EnsureUniqueUnitKeysMethod.Invoke(null, new object?[] { layer, stairs, escalators });

        VerticalHandoverEscalatorInput preserved = Assert.Single(escalators.Values);
        Assert.Equal(3.20d, preserved.BaseLevelElevationMeters!.Value, 6);
        Assert.Equal(1.25d, preserved.UpperBridgeMeters!.Value, 6);
        Assert.Equal("Mitsubishi_S1200", preserved.SourceFamilyName);
        Assert.Equal("上り", preserved.DirectionOverride);
        Assert.Equal(VerticalHandoverEscalatorInput.DefaultEscalatorFamily, preserved.FamilyName);
    }

    [Fact]
    public void ExportedReverseHandover_RetainsRevitApplyGuardAndMatchesProjectedHandoverV2ParserContract()
    {
        EscalatorEnvelopeResult escBridge = EscalatorEnvelopeSolver.SolveFromEnvelopeSpec(
            new EscalatorEnvelopeSpec(
                elementKey: "es-bridge",
                center: new VerticalPoint2D(-12025.0d, -44349.5d),
                longitudinalAxis: new VerticalPoint2D(1d, 0d),
                lengthMeters: 11.25d,
                widthMeters: 1.2d,
                baseElevationMeters: 3.20d,
                topElevationMeters: 7.70d,
                kind: MovingCirculationKind.Escalator,
                direction: "up",
                sourceKind: EscalatorSolverSourceKind.StarterKitFootprint),
            new[]
            {
                new KnownLevelElevation("1F", 3.20d),
                new KnownLevelElevation("2F", 7.70d),
            });

        EscalatorEnvelopeResult mwFlat = EscalatorEnvelopeSolver.SolveFromEnvelopeSpec(
            new EscalatorEnvelopeSpec(
                elementKey: "mw-flat",
                center: new VerticalPoint2D(-12010.0d, -44340.0d),
                longitudinalAxis: new VerticalPoint2D(1d, 0d),
                lengthMeters: 15.0d,
                widthMeters: 1.4d,
                baseElevationMeters: 3.20d,
                topElevationMeters: 3.20d,
                kind: MovingCirculationKind.MovingWalkway,
                direction: "bidirectional",
                sourceKind: EscalatorSolverSourceKind.StarterKitFootprint),
            new[] { new KnownLevelElevation("1F", 3.20d) });

        VerticalHandoverV2Document doc = VerticalCirculationHandoverV2Exporter.Build(
            new VerticalHandoverV2Options
            {
                Epsg = 6677,
                StationName = "SyntheticStation",
                Model = SharedSyntheticModelId,
                Seq = 1,
                Complete = false,
            },
            escalators: new[]
            {
                new VerticalHandoverEscalatorInput(
                    "es-bridge",
                    escBridge,
                    "1F",
                    "2F",
                    familyName: "Mitsubishi_ESC_1200",
                    baseLevelElevationMeters: 3.20d,
                    upperBridgeMeters: 1.25d),
                new VerticalHandoverEscalatorInput(
                    "mw-flat",
                    mwFlat,
                    "1F",
                    "1F",
                    familyName: "Otis_Walk_1400",
                    baseLevelElevationMeters: 3.20d,
                    upperBridgeMeters: 0.02d),
            });

        string reverseJson = VerticalCirculationHandoverV2Exporter.Serialize(doc);

        // 1. Revit's guard MUST still reject applying its own reverse handover (steward = "revit" on non-level).
        ProjectedHandoverV2ValidationException guardEx = Assert.Throws<ProjectedHandoverV2ValidationException>(() =>
            ProjectedHandoverV2Parser.ParseJson(reverseJson, ProjectedHandoverV2Contract.VerticalCirculationSchema));
        Assert.Equal("V2-SYNC-STEWARD", guardEx.Code);

        // 2. Swapping ONLY steward to "kanizu" in a test clone verifies 1:1 facet schema, hash, and handover_id parity
        //    with ProjectedHandoverV2Parser while keeping `supplementary` intact on the element object.
        JObject forwardClone = JObject.Parse(reverseJson);
        foreach (JObject el in forwardClone["elements"]!.OfType<JObject>())
        {
            el["sync"]!["steward"] = ProjectedHandoverV2Contract.StewardKanizu;
        }

        ProjectedHandoverV2Document parsed = ProjectedHandoverV2Parser.ParseObject(
            forwardClone,
            ProjectedHandoverV2Contract.VerticalCirculationSchema);

        Assert.Equal(doc.HandoverId, parsed.HandoverId);
        Assert.False(parsed.Scope.Complete);
        Assert.Equal(new[] { "escalator" }, parsed.Scope.Kinds);
        Assert.Equal(2, parsed.Escalators.Count);

        ProjectedEscalatorElement parsedEsc = parsed.Escalators.Single(e => e.Id == "es-bridge");
        Assert.Equal("KNZ_CIRC_Escalator", parsedEsc.Family);
        Assert.False(parsedEsc.IsMovingWalkway);
        Assert.Equal("up", parsedEsc.Direction);
        Assert.Equal("2F", parsedEsc.UpperLevel);
        Assert.Equal(1.2d, parsedEsc.WidthMeters, 6);
        Assert.Equal(0.0d, parsedEsc.Start.HeightAboveLevelMeters, 6);
        Assert.Equal(4.5d, parsedEsc.End.HeightAboveLevelMeters, 6);
        Assert.Equal(1.25d, parsedEsc.UpperBridgeSMeters!.Value, 6);

        ProjectedEscalatorElement parsedMw = parsed.Escalators.Single(e => e.Id == "mw-flat");
        Assert.Equal("KNZ_CIRC_MovingWalkway", parsedMw.Family);
        Assert.True(parsedMw.IsMovingWalkway);
        Assert.Equal("bidirectional", parsedMw.Direction);
        Assert.Equal(string.Empty, parsedMw.UpperLevel);
        Assert.Equal(1.4d, parsedMw.WidthMeters, 6);
        Assert.Equal(0.0d, parsedMw.Start.HeightAboveLevelMeters, 6);
        Assert.Equal(0.0d, parsedMw.End.HeightAboveLevelMeters, 6);
        Assert.Null(parsedMw.UpperBridgeSMeters);
    }

    private static VerticalHandoverEscalatorInput? InvokeBuildHandoverEscalatorInput(
        ExportPolygon feature,
        EscalatorEnvelopeResult envelope,
        VerticalCirculationExportAttributes? exportAttributes,
        IReadOnlyList<(string LevelId, string Name, double ElevationMeters)> referenceLevels,
        double? upperBridgeFeet = null)
    {
        return (VerticalHandoverEscalatorInput?)BuildHandoverEscalatorInputMethod.Invoke(
            null,
            new object?[] { feature, envelope, exportAttributes, referenceLevels, upperBridgeFeet });
    }

    private static ExportPolygon CreateEscalatorFeature(
        string groupKey,
        string sourceLabel,
        string? direction,
        double? upperBridgeMeters,
        string? vcGroup = null)
    {
        Dictionary<string, object?> attrs = new(StringComparer.Ordinal)
        {
            [RevitKey.AttributeName] = groupKey,
            ["id"] = groupKey,
            ["category"] = VerticalCirculation.EscalatorCategory,
            ["source_label"] = sourceLabel,
        };
        if (direction != null)
        {
            attrs[VerticalCirculation.DirectionAttributeName] = direction;
        }

        if (upperBridgeMeters.HasValue)
        {
            attrs["upper_bridge_s_m"] = upperBridgeMeters.Value;
        }

        if (vcGroup != null)
        {
            attrs[VerticalCirculationAttributes.GroupField] = vcGroup;
        }

        Polygon2D poly = new(new[]
        {
            new Point2D(0d, 0d),
            new Point2D(10d, 0d),
            new Point2D(10d, 1.2d),
            new Point2D(0d, 1.2d),
            new Point2D(0d, 0d),
        });
        return new ExportPolygon(new[] { poly }, attrs);
    }
}
