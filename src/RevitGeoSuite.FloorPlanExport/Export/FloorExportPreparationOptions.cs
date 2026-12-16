using System.Collections.Generic;
using RevitGeoSuite.FloorPlanExport.Core.Geometry;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Core.Schema;
using RevitGeoSuite.FloorPlanExport.Core.Validation;
using RevitGeoSuite.Verticals.Projection;

namespace RevitGeoSuite.FloorPlanExport.Export;

public sealed class FloorExportPreparationOptions
{
    public IReadOnlyDictionary<string, string>? FloorCategoryOverrides { get; set; }

    public IReadOnlyDictionary<string, string>? RoomCategoryOverrides { get; set; }

    public IReadOnlyDictionary<string, string>? FamilyCategoryOverrides { get; set; }

    public IReadOnlyList<string>? AcceptedOpeningFamilies { get; set; }

    public IReadOnlyList<string>? InitialWarnings { get; set; }

    /// <summary>
    /// Geometry repair settings for export preparation.
    /// Unit-level and level-boundary gap/hole controls are configured separately via <see cref="GeometryRepairOptions"/>.
    /// </summary>
    public GeometryRepairOptions? GeometryRepairOptions { get; set; }

    public UnitSource UnitSource { get; set; } = UnitSource.Floors;

    public UnitGeometrySource UnitGeometrySource { get; set; } = UnitGeometrySource.Unset;

    public UnitAttributeSource UnitAttributeSource { get; set; } = UnitAttributeSource.Unset;

    public string RoomCategoryParameterName { get; set; } = "Name";

    public LinkExportOptions LinkExportOptions { get; set; } = new();

    public bool SimplifyStairUnits { get; set; }

    public bool SimplifyEscalatorUnits { get; set; }

    /// <summary>The stair drawing rule's numbers, from the model's <c>gis-model.json</c>. Null uses the standard's.</summary>
    public StairDrawingSettings? StairDrawingSettings { get; set; }

    /// <summary>
    /// The pieces of each floor as the previous export numbered them, in the frame floors are drawn
    /// in. <see cref="FloorPartHistory.None"/> numbers every floor's pieces south to north.
    /// </summary>
    public FloorPartHistory FloorPartHistory { get; set; } = FloorPartHistory.None;

    /// <summary>
    /// Stair 2D plan projection profile. Defaults to <see cref="StairProjectionProfile.ReferenceGdb"/>
    /// (reference GDB overlap and 0.60 m step grid); <see cref="StairProjectionProfile.CutPlane"/>
    /// opts into zero-overlap riser-snapped cuts with architectural break lines.
    /// </summary>
    public StairProjectionProfile StairProjectionProfile { get; set; } = StairProjectionProfile.ReferenceGdb;

    /// <summary>
    /// When true (default), emits stair and escalator/moving-walkway entry/exit mouth segments as
    /// <c>opening</c> features aligned to projected run/comb endpoints without duplicating existing doors.
    /// </summary>
    public bool EmitStairMouthOpenings { get; set; } = true;

    /// <summary>
    /// When true in <see cref="StairProjectionProfile.CutPlane"/> mode, subtracts under-escalator
    /// low-headroom open-soffit regions (&lt; 2.0 m clearance) from lower-floor walkable units.
    /// Ignored in <see cref="StairProjectionProfile.ReferenceGdb"/> mode to preserve default parity.
    /// </summary>
    public bool SubtractEscalatorOpenSoffit { get; set; }

    /// <summary>
    /// When true (default), writes the additive <c>kanizu.vertical-circulation</c> v2 sidecar
    /// (<c>vertical_circulation.v2.json</c>) beside the exported GeoPackage/Shapefile whenever vertical
    /// circulation elements are present.
    /// </summary>
    public bool EmitVerticalCirculationSidecar { get; set; } = true;

    /// <summary>
    /// Optional explicit path to a lightweight <c>escalator-profiles.json</c> fast-path catalog.
    /// When null, auto-discovers <c>escalator-profiles.json</c> beside the station folder or model if present.
    /// </summary>
    public string? EscalatorProfilesPath { get; set; }

    /// <summary>
    /// Include list of unit categories to export. Empty or null exports every category.
    /// Applied to the final unit layer only; openings and level boundaries still see all units.
    /// </summary>
    public IReadOnlyList<string>? UnitCategories { get; set; }

    public SchemaProfile ActiveSchemaProfile { get; set; } = SchemaProfile.CreateCoreProfile();

    public ValidationPolicyProfile ActiveValidationPolicyProfile { get; set; } = ValidationPolicyProfile.CreateRecommendedProfile();

    internal IReadOnlyList<ViewExportContext>? ViewContexts { get; set; }
}
