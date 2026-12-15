using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json;

namespace RevitGeoSuite.PlateauImport;

public sealed class PlateauContextImporter
{
    // Keep writing the legacy RevitGeoSuite marker so mixed-version teams sharing .rvt models
    // recognize imported elements without duplicating them; recognize KanizuRevit.* on read too.
    internal const string ApplicationId = "RevitGeoSuite.PlateauImport";
    internal const string KanizuApplicationId = "KanizuRevit.PlateauImport";

    internal static bool IsOwnedApplicationId(string? applicationId)
    {
        return string.Equals(applicationId, ApplicationId, StringComparison.Ordinal)
            || string.Equals(applicationId, KanizuApplicationId, StringComparison.Ordinal);
    }

    internal static readonly PlateauImportOwnership Ownership = new PlateauImportOwnership(
        ApplicationId,
        IsOwnedApplicationId,
        json => TryReadMetadata(json, out PlateauImportedElementMetadata? metadata) ? BuildScopeKey(metadata!.TileId, metadata.FeatureType) : null,
        IsLegacyGroupName);

    /// <summary>Older imports named each (tile, feature type) group by <see cref="BuildPreferredGroupName"/>, made unique.</summary>
    internal static bool IsLegacyGroupName(string groupName, string scopeKey)
    {
        int separator = scopeKey.LastIndexOf('|');
        if (separator <= 0
            || !Enum.TryParse(scopeKey.Substring(separator + 1), ignoreCase: false, out PlateauFeatureType featureType))
        {
            return false;
        }

        string preferred = BuildPreferredGroupName(scopeKey.Substring(0, separator), featureType);
        return PlateauOwnedElementRemover.MatchesGeneratedName(groupName, preferred);
    }
    private readonly PlateauFootprintSanitizer footprintSanitizer;

    public PlateauContextImporter(PlateauFootprintSanitizer? footprintSanitizer = null)
    {
        this.footprintSanitizer = footprintSanitizer ?? new PlateauFootprintSanitizer();
    }

    /// <summary>
    /// Snapshots this importer's existing elements. Take it before creating replacements so new
    /// geometry is never mistaken for old.
    /// </summary>
    internal static IReadOnlyList<(long ElementId, PlateauImportedElementMetadata Metadata)> ReadExistingImports(Document document)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));
        List<(long, PlateauImportedElementMetadata)> existing = new List<(long, PlateauImportedElementMetadata)>();
        foreach (DirectShape directShape in new FilteredElementCollector(document).OfClass(typeof(DirectShape)).Cast<DirectShape>())
        {
            if (IsOwnedApplicationId(directShape.ApplicationId)
                && TryReadMetadata(directShape.ApplicationDataId, out PlateauImportedElementMetadata? metadata))
            {
                existing.Add((directShape.Id.Value, metadata!));
            }
        }

        return existing;
    }

    internal static string PartitionOf(ContextShapePlan shape) => BuildScopeKey(shape.TileId, shape.FeatureType);

    internal static PlateauReplacementLedger PlanLedger(ContextImportPlan plan)
    {
        PlateauReplacementLedger ledger = new PlateauReplacementLedger(!plan.IncompleteScan);
        foreach (ContextShapePlan shape in plan.Shapes)
        {
            ledger.Plan(PartitionOf(shape), string.Empty);
        }

        // A feature lost during planning still counts toward the expected coverage of its partition.
        foreach (var skipped in plan.SkippedFeatures)
        {
            ledger.Plan(BuildScopeKey(skipped.TileId, skipped.Type), string.Empty);
        }

        return ledger;
    }

    /// <summary>Existing elements in a planned (tile, feature type) partition are replacement candidates.</summary>
    internal static IReadOnlyList<PlateauReplacementCandidate> ClassifyExisting(
        IEnumerable<(long ElementId, PlateauImportedElementMetadata Metadata)> existing,
        PlateauReplacementLedger ledger)
    {
        List<PlateauReplacementCandidate> candidates = new List<PlateauReplacementCandidate>();
        foreach ((long elementId, PlateauImportedElementMetadata metadata) in existing)
        {
            string partition = BuildScopeKey(metadata.TileId, metadata.FeatureType);
            if (!ledger.IsPartitionPlanned(partition))
            {
                continue;
            }

            // Clipping and bridge construction can renumber parts between imports. Only an
            // entire tile and feature type can safely supersede the previous parts.
            candidates.Add(new PlateauReplacementCandidate(elementId, partition, string.Empty, PlateauReplacementMatch.SamePartition));
        }

        return candidates;
    }

    /// <summary>
    /// Deletes the snapshotted elements whose replacement now exists, keeping the rest. Must run inside
    /// an active transaction after every replacement batch committed.
    /// </summary>
    internal static PlateauReplacementDecision SupersedeReplacedImports(
        Document document,
        IEnumerable<(long ElementId, PlateauImportedElementMetadata Metadata)> existingSnapshot,
        PlateauReplacementLedger ledger,
        ICollection<string> warnings)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));
        PlateauReplacementDecision decision = PlateauReplacementPolicy.Decide(ClassifyExisting(existingSnapshot, ledger), ledger);
        PlateauOwnedElementRemover.Remove(
            document,
            decision.SupersededElementIds,
            Ownership,
            warnings);
        foreach (string warning in decision.Warnings)
        {
            warnings.Add(warning);
        }

        return decision;
    }

    /// <summary>
    /// Returns the model's existing group-type names so a batched import can keep newly created
    /// group names unique across separate per-tile transactions. The returned set is mutated by
    /// <see cref="ImportShapeBatch"/> as it assigns names.
    /// </summary>
    internal ISet<string> GetImportGroupNames(Document document)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));
        return GetExistingGroupNames(document);
    }

    /// <summary>
    /// Creates DirectShapes for one batch of shapes (typically a single tile) and groups them per
    /// tile/feature type, inside the caller's already-open transaction, and records each created shape
    /// in <paramref name="ledger"/>. It never deletes prior imports or throws when the batch is empty —
    /// the caller supersedes old geometry once every batch committed. Committing each
    /// batch in its own transaction lets Revit release transient regeneration memory between tiles,
    /// which is what keeps large imports from exhausting Revit's native heap and crashing.
    /// </summary>
    internal (int Imported, int Groups) ImportShapeBatch(
        Document document,
        IReadOnlyCollection<ContextShapePlan> batchShapes,
        ICollection<string> warnings,
        ISet<string> existingGroupNames,
        PlateauImportMaterialFactory materialFactory,
        PlateauReplacementLedger ledger)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));
        if (batchShapes is null) throw new ArgumentNullException(nameof(batchShapes));
        if (ledger is null) throw new ArgumentNullException(nameof(ledger));
        if (warnings is null) throw new ArgumentNullException(nameof(warnings));
        if (existingGroupNames is null) throw new ArgumentNullException(nameof(existingGroupNames));

        double minSegmentLengthFeet = Math.Max(document.Application.ShortCurveTolerance, 1e-6d);
        Dictionary<string, List<ElementId>> groupedElements = new Dictionary<string, List<ElementId>>(StringComparer.Ordinal);
        int importedCount = 0;
        int unstampedCount = 0;
        foreach (ContextShapePlan shapePlan in batchShapes)
        {
            ElementId materialId = materialFactory.GetMaterialId(document, shapePlan.FeatureType);
            if (!TryBuildGeometryObjects(shapePlan, warnings, minSegmentLengthFeet, materialId, out IList<GeometryObject>? geometryObjects) || geometryObjects is null)
            {
                continue;
            }

            DirectShape? directShape = null;
            try
            {
                ElementId categoryId = ResolveCategoryId(document, shapePlan.FeatureType, warnings);
                directShape = DirectShape.CreateElement(document, categoryId);
                directShape.ApplicationId = ApplicationId;
                directShape.ApplicationDataId = JsonConvert.SerializeObject(new PlateauImportedElementMetadata
                {
                    SourceFeatureId = shapePlan.SourceFeatureId,
                    TileId = shapePlan.TileId,
                    FeatureType = shapePlan.FeatureType
                });
                directShape.Name = shapePlan.DisplayName;
                directShape.SetShape(geometryObjects);
                if (!PlateauOwnedElementRemover.TryStampElement(directShape, ApplicationId))
                {
                    unstampedCount++;
                }

                string scopeKey = BuildScopeKey(shapePlan.TileId, shapePlan.FeatureType);
                if (!groupedElements.TryGetValue(scopeKey, out List<ElementId>? elementIds))
                {
                    elementIds = new List<ElementId>();
                    groupedElements[scopeKey] = elementIds;
                }

                elementIds.Add(directShape.Id);
                ledger.Built(PartitionOf(shapePlan), string.Empty);
                importedCount++;
            }
            catch (Exception ex)
            {
                // SetShape can fail after CreateElement has already inserted a blank shape.
                if (directShape is { IsValidObject: true })
                {
                    document.Delete(directShape.Id);
                }

                warnings.Add($"Skipped {BuildFeatureLabel(shapePlan)} because Revit could not create the context shape: {ex.Message}");
            }
        }

        int createdGroupCount = 0;
        foreach (KeyValuePair<string, List<ElementId>> entry in groupedElements.Where(entry => entry.Value.Count > 0))
        {
            string[] parts = entry.Key.Split('|');
            PlateauFeatureType featureType = (PlateauFeatureType)Enum.Parse(typeof(PlateauFeatureType), parts[1], ignoreCase: false);

            try
            {
                Group group = document.Create.NewGroup(entry.Value);
                string groupName = BuildUniqueGroupName(existingGroupNames, BuildPreferredGroupName(parts[0], featureType));
                group.GroupType.Name = groupName;
                existingGroupNames.Add(groupName);
                createdGroupCount++;
                if (!PlateauOwnedElementRemover.TryStampGroup(group, ApplicationId))
                {
                    unstampedCount++;
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"Imported {entry.Value.Count} {featureType.GetPluralDisplayName().ToLowerInvariant()} for tile {parts[0]}, but grouping failed: {ex.Message}");
            }
        }

        if (unstampedCount > 0)
        {
            warnings.Add(PlateauOwnedElementRemover.BuildUnstampedWarning(unstampedCount));
        }

        return (importedCount, createdGroupCount);
    }

    private static bool TryReadMetadata(string? json, out PlateauImportedElementMetadata? metadata)
    {
        metadata = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            metadata = JsonConvert.DeserializeObject<PlateauImportedElementMetadata>(json!);
            return metadata is not null && !string.IsNullOrWhiteSpace(metadata.TileId);
        }
        catch
        {
            return false;
        }
    }

    internal static string PreferredCategoryNameOf(PlateauFeatureType featureType) => featureType switch
    {
        PlateauFeatureType.Building => "OST_GenericModel",
        PlateauFeatureType.Bridge => "OST_Roads",
        PlateauFeatureType.Road => "OST_Roads",
        PlateauFeatureType.Sidewalk => "OST_Roads",
        PlateauFeatureType.Vegetation => "OST_Planting",
        PlateauFeatureType.Relief => "OST_Topography",
        PlateauFeatureType.LandUse => "OST_GenericModel",
        PlateauFeatureType.Railway => "OST_GenericModel",
        PlateauFeatureType.WaterBody => "OST_GenericModel",
        PlateauFeatureType.Square => "OST_GenericModel",
        PlateauFeatureType.CityFurniture => "OST_GenericModel",
        _ => throw new ArgumentOutOfRangeException(nameof(featureType), featureType, "Unsupported PLATEAU feature type.")
    };

    internal static BuiltInCategory PreferredCategoryOf(PlateauFeatureType featureType) => PreferredCategoryNameOf(featureType) switch
    {
        "OST_Roads" => BuiltInCategory.OST_Roads,
        "OST_Planting" => BuiltInCategory.OST_Planting,
        "OST_Topography" => BuiltInCategory.OST_Topography,
        _ => BuiltInCategory.OST_GenericModel
    };

    internal static ElementId ResolveCategoryId(Document document, PlateauFeatureType featureType, ICollection<string> warnings)
    {
        BuiltInCategory preferredCategory = PreferredCategoryOf(featureType);

        ElementId preferredId = new ElementId(preferredCategory);
        if (DirectShape.IsValidCategoryId(preferredId, document))
        {
            return preferredId;
        }

        warnings.Add($"{featureType.GetPluralDisplayName()} could not be created in Revit category '{preferredCategory}'. Falling back to Generic Models for this import batch.");
        return new ElementId(BuiltInCategory.OST_GenericModel);
    }

    private static string BuildPreferredGroupName(string tileId, PlateauFeatureType featureType)
    {
        return $"PLATEAU {tileId} {featureType.GetPluralDisplayName()}";
    }

    private static HashSet<string> GetExistingGroupNames(Document document)
    {
        return new HashSet<string>(
            new FilteredElementCollector(document)
                .OfClass(typeof(GroupType))
                .Cast<GroupType>()
                .Select(groupType => groupType.Name),
            StringComparer.OrdinalIgnoreCase);
    }

    private static string BuildUniqueGroupName(ISet<string> existingNames, string preferredName)
    {
        if (!existingNames.Contains(preferredName))
        {
            return preferredName;
        }

        for (int index = 2; index < 1000; index++)
        {
            string candidate = string.Format(CultureInfo.InvariantCulture, "{0} ({1})", preferredName, index);
            if (!existingNames.Contains(candidate))
            {
                return candidate;
            }
        }

        return preferredName + " " + Guid.NewGuid().ToString("N").Substring(0, 6);
    }

    private static string BuildScopeKey(string tileId, PlateauFeatureType featureType)
    {
        return $"{tileId}|{featureType}";
    }

    private bool TryBuildGeometryObjects(
        ContextShapePlan shapePlan,
        ICollection<string> warnings,
        double minSegmentLengthFeet,
        ElementId materialId,
        out IList<GeometryObject>? geometryObjects)
    {
        geometryObjects = null;
        try
        {
            geometryObjects = shapePlan.GeometryMode == PlateauGeometryImportMode.DetailedDirectShape
                ? BuildDetailedGeometry(shapePlan, warnings, minSegmentLengthFeet, materialId)
                : BuildLightweightGeometry(shapePlan, warnings, minSegmentLengthFeet, materialId);
            return geometryObjects is not null && geometryObjects.Count > 0;
        }
        catch (Exception ex)
        {
            warnings.Add($"Skipped {BuildFeatureLabel(shapePlan)} because Revit could not build a valid shape: {ex.Message}");
            return false;
        }
    }

    private IList<GeometryObject>? BuildLightweightGeometry(ContextShapePlan shapePlan, ICollection<string> warnings, double minSegmentLengthFeet, ElementId materialId)
    {
        if (!PlateauExtrusionProfileBuilder.TryBuildProfile(
                shapePlan,
                footprintSanitizer,
                minSegmentLengthFeet,
                warnings,
                BuildFeatureLabel(shapePlan),
                out PlateauExtrusionProfile? profile)
            || profile is null)
        {
            warnings.Add($"Skipped {BuildFeatureLabel(shapePlan)} because its footprint collapsed below Revit's short-curve tolerance.");
            return null;
        }

        Solid solid = BuildSolid(profile, shapePlan.BaseElevationFeet, shapePlan.HeightFeet, materialId);
        return new GeometryObject[] { solid };
    }

    private static IList<GeometryObject>? BuildDetailedGeometry(ContextShapePlan shapePlan, ICollection<string> warnings, double minSegmentLengthFeet, ElementId materialId)
    {
        // Revit drops or heals faces with edges below its short-curve tolerance, which can close a narrow hole or lose a
        // sliver. For the opt-in themes refuse the shape instead, so its partition stays incomplete and keeps earlier shapes.
        if (shapePlan.FeatureType.IsExtendedLocalTheme() && HasFacesBelowTolerance(shapePlan, minSegmentLengthFeet))
        {
            warnings.Add($"Skipped {BuildFeatureLabel(shapePlan)} because some of its detailed faces are smaller than Revit's short-curve tolerance.");
            return null;
        }

        List<TessellatedFace> faces = new List<TessellatedFace>();
        foreach (ContextShapeTriangle triangle in shapePlan.Triangles)
        {
            if (IsDegenerate(triangle))
            {
                continue;
            }

            faces.Add(new TessellatedFace(
                new List<XYZ>
                {
                    new XYZ(triangle.A.XFeet, triangle.A.YFeet, triangle.A.ZFeet),
                    new XYZ(triangle.B.XFeet, triangle.B.YFeet, triangle.B.ZFeet),
                    new XYZ(triangle.C.XFeet, triangle.C.YFeet, triangle.C.ZFeet)
                },
                materialId));
        }

        if (faces.Count == 0)
        {
            warnings.Add($"Skipped {BuildFeatureLabel(shapePlan)} because its detailed geometry did not contain any non-degenerate triangles.");
            return null;
        }

        TessellatedShapeBuilder builder = new TessellatedShapeBuilder();
        builder.OpenConnectedFaceSet(false);
        foreach (TessellatedFace face in faces)
        {
            builder.AddFace(face);
        }

        builder.CloseConnectedFaceSet();
        builder.Target = TessellatedShapeBuilderTarget.AnyGeometry;
        builder.Fallback = TessellatedShapeBuilderFallback.Mesh;
        builder.Build();
        return builder.GetBuildResult().GetGeometricalObjects();
    }

    /// <summary>Whether any triangle has an edge shorter than <paramref name="minSegmentLengthFeet"/> or no area.</summary>
    internal static bool HasFacesBelowTolerance(ContextShapePlan shapePlan, double minSegmentLengthFeet)
    {
        foreach (ContextShapeTriangle triangle in shapePlan.Triangles)
        {
            if (Distance(triangle.A, triangle.B) < minSegmentLengthFeet
                || Distance(triangle.B, triangle.C) < minSegmentLengthFeet
                || Distance(triangle.C, triangle.A) < minSegmentLengthFeet
                || IsDegenerate(triangle))
            {
                return true;
            }
        }

        return false;
    }

    private static double Distance(ContextShapePoint3D a, ContextShapePoint3D b)
    {
        double dx = b.XFeet - a.XFeet;
        double dy = b.YFeet - a.YFeet;
        double dz = b.ZFeet - a.ZFeet;
        return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
    }

    private static double CrossLength(ContextShapeTriangle triangle)
    {
        double abx = triangle.B.XFeet - triangle.A.XFeet, aby = triangle.B.YFeet - triangle.A.YFeet, abz = triangle.B.ZFeet - triangle.A.ZFeet;
        double acx = triangle.C.XFeet - triangle.A.XFeet, acy = triangle.C.YFeet - triangle.A.YFeet, acz = triangle.C.ZFeet - triangle.A.ZFeet;
        double x = (aby * acz) - (abz * acy);
        double y = (abz * acx) - (abx * acz);
        double z = (abx * acy) - (aby * acx);
        return Math.Sqrt((x * x) + (y * y) + (z * z));
    }

    private static bool IsDegenerate(ContextShapeTriangle triangle) => CrossLength(triangle) <= 1e-8d;

    private static string BuildFeatureLabel(ContextShapePlan shapePlan)
    {
        string displayName = string.IsNullOrWhiteSpace(shapePlan.DisplayName) ? shapePlan.SourceFeatureId : shapePlan.DisplayName;
        string sourceFileName = string.IsNullOrWhiteSpace(shapePlan.SourceFilePath)
            ? "unknown file"
            : Path.GetFileName(shapePlan.SourceFilePath);
        return $"'{displayName}' in tile {shapePlan.TileId} ({sourceFileName})";
    }

    internal static Solid BuildSolid(
        PlateauExtrusionProfile profile,
        double baseElevationFeet,
        double heightFeet,
        ElementId materialId)
    {
        CurveLoop outerLoop = BuildCurveLoop(profile.OuterRingFeet, baseElevationFeet);
        List<CurveLoop> loops = new List<CurveLoop>(1 + profile.InteriorRingsFeet.Count) { outerLoop };
        foreach (IReadOnlyList<(double XFeet, double YFeet)> interiorRing in profile.InteriorRingsFeet)
        {
            loops.Add(BuildCurveLoop(interiorRing, baseElevationFeet));
        }

        SolidOptions solidOptions = new SolidOptions(materialId, ElementId.InvalidElementId);
        // If Revit rejects a valid courtyard, the caller preserves the previous partition.
        // Retrying with only the exterior would fill the courtyard.
        return GeometryCreationUtilities.CreateExtrusionGeometry(loops, XYZ.BasisZ, heightFeet, solidOptions);
    }

    private static CurveLoop BuildCurveLoop(
        IReadOnlyList<(double XFeet, double YFeet)> ringPointsFeet,
        double baseElevationFeet)
    {
        if (ringPointsFeet.Count < 3)
        {
            throw new InvalidOperationException("An imported footprint loop must contain at least three points.");
        }

        CurveLoop loop = new CurveLoop();
        for (int index = 0; index < ringPointsFeet.Count; index++)
        {
            (double XFeet, double YFeet) startPoint = ringPointsFeet[index];
            (double XFeet, double YFeet) endPoint = ringPointsFeet[(index + 1) % ringPointsFeet.Count];
            XYZ start = new XYZ(startPoint.XFeet, startPoint.YFeet, baseElevationFeet);
            XYZ end = new XYZ(endPoint.XFeet, endPoint.YFeet, baseElevationFeet);
            loop.Append(Line.CreateBound(start, end));
        }

        return loop;
    }
}
