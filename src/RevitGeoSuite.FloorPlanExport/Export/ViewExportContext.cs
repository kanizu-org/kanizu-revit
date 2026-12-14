using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using RevitGeoSuite.FloorPlanExport.Core.Models;

namespace RevitGeoSuite.FloorPlanExport.Export;

public sealed class ViewExportContext
{
    private readonly View3D? _explicitGeometryView;
    private readonly Func<View3D?>? _verticalFallbackGeometryViewFactory;

    public ViewExportContext(
        ViewPlan view,
        Level level,
        IReadOnlyList<Floor> floors,
        IReadOnlyList<Opening> hostOpenings,
        IReadOnlyList<Room> rooms,
        IReadOnlyList<Stairs> stairs,
        IReadOnlyList<FamilyInstance> familyUnits,
        IReadOnlyList<FamilyInstance> openings,
        IReadOnlyList<FamilyInstance> unsupportedOpenings,
        IReadOnlyList<CurveElement> detailCurves,
        IReadOnlyList<LinkedViewSourceContext>? linkedSources = null,
        View3D? geometryView = null,
        IReadOnlyList<FamilyInstance>? columns = null,
        IReadOnlyList<Element>? nonParametricStairs = null,
        Func<View3D?>? verticalFallbackGeometryViewFactory = null,
        IReadOnlyList<Opening>? wallCuts = null,
        IReadOnlyList<ExcludedRoomDiagnostic>? excludedRooms = null)
    {
        View = view ?? throw new ArgumentNullException(nameof(view));
        Level = level ?? throw new ArgumentNullException(nameof(level));
        Floors = floors ?? throw new ArgumentNullException(nameof(floors));
        HostOpenings = hostOpenings ?? throw new ArgumentNullException(nameof(hostOpenings));
        Rooms = rooms ?? throw new ArgumentNullException(nameof(rooms));
        Stairs = stairs ?? throw new ArgumentNullException(nameof(stairs));
        FamilyUnits = familyUnits ?? throw new ArgumentNullException(nameof(familyUnits));
        Openings = openings ?? throw new ArgumentNullException(nameof(openings));
        UnsupportedOpenings = unsupportedOpenings ?? throw new ArgumentNullException(nameof(unsupportedOpenings));
        DetailCurves = detailCurves ?? throw new ArgumentNullException(nameof(detailCurves));
        LinkedSources = linkedSources ?? Array.Empty<LinkedViewSourceContext>();
        _explicitGeometryView = geometryView;
        _verticalFallbackGeometryViewFactory = verticalFallbackGeometryViewFactory;
        Columns = columns ?? Array.Empty<FamilyInstance>();
        NonParametricStairs = nonParametricStairs ?? Array.Empty<Element>();
        WallCuts = wallCuts ?? Array.Empty<Opening>();
        ExcludedRooms = excludedRooms ?? Array.Empty<ExcludedRoomDiagnostic>();
    }

    public ViewPlan View { get; }

    /// <summary>
    /// The materialized 3D section-box view when explicit 3D section-box export mode is active,
    /// or <c>null</c> in standard 2D/parametric mode. Never mutates mid-view.
    /// </summary>
    public View3D? GeometryView => _explicitGeometryView;

    /// <summary>True when a 3D geometry view is available directly or via a lazy vertical fallback factory.</summary>
    public bool HasVerticalFallbackGeometryViewProvider =>
        _explicitGeometryView != null || _verticalFallbackGeometryViewFactory != null;

    /// <summary>
    /// Returns the explicit 3D geometry view if active, or lazily materializes a fallback-only
    /// temporary 3D view when a non-parametric stair/escalator fallback requires it.
    /// </summary>
    public View3D? GetOrCreateVerticalFallbackGeometryView()
    {
        return _explicitGeometryView ?? _verticalFallbackGeometryViewFactory?.Invoke();
    }

    public View EffectiveGeometryView => (View?)GeometryView ?? View;

    public Level Level { get; }

    public IReadOnlyList<Floor> Floors { get; }

    public IReadOnlyList<Opening> HostOpenings { get; }

    public IReadOnlyList<Room> Rooms { get; }

    /// <summary>Diagnostics for host rooms on <see cref="Level"/> excluded by view/clip/area filters (filters are preserved).</summary>
    public IReadOnlyList<ExcludedRoomDiagnostic> ExcludedRooms { get; }

    public IReadOnlyList<Stairs> Stairs { get; }

    public IReadOnlyList<FamilyInstance> FamilyUnits { get; }

    public IReadOnlyList<FamilyInstance> Openings { get; }

    public IReadOnlyList<FamilyInstance> UnsupportedOpenings { get; }

    /// <summary>Wall cuts a v2 handover sync built in place of hosted doors; the export keeps them as openings.</summary>
    public IReadOnlyList<Opening> WallCuts { get; }

    public IReadOnlyList<CurveElement> DetailCurves { get; }

    public IReadOnlyList<LinkedViewSourceContext> LinkedSources { get; }

    public IReadOnlyList<FamilyInstance> Columns { get; }

    public IReadOnlyList<Element> NonParametricStairs { get; }
}
