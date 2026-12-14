using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitGeoSuite.FloorPlanExport.Core;
using RevitGeoSuite.FloorPlanExport.Core.Geometry;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.Verticals.Scope;

namespace RevitGeoSuite.FloorPlanExport.Export;

public sealed class Temp3DViewScope : IDisposable
{
    public const double DefaultAboveFloorMeters = 1.2;
    public const double DefaultBelowFloorMeters = 0.0;
    private const double LargeXyHalfExtentFeet = 32_808.0;
    private const double MinUsefulXyExtentFeet = 3.28; // 1 m
    private const double SectionBoxXyMarginFeet = 16.4; // 5 m

    public readonly struct SectionBoxDiagnostic
    {
        public SectionBoxDiagnostic(
            ElementId planViewId,
            string planViewName,
            string source,
            double minXFeet,
            double minYFeet,
            double maxXFeet,
            double maxYFeet,
            double zMinFeet,
            double zMaxFeet,
            double levelElevationFeet,
            double levelProjectElevationFeet,
            double? floorTopZFeet,
            double rotationDegrees,
            string zSource)
        {
            PlanViewId = planViewId;
            PlanViewName = planViewName;
            Source = source;
            MinXFeet = minXFeet;
            MinYFeet = minYFeet;
            MaxXFeet = maxXFeet;
            MaxYFeet = maxYFeet;
            ZMinFeet = zMinFeet;
            ZMaxFeet = zMaxFeet;
            LevelElevationFeet = levelElevationFeet;
            LevelProjectElevationFeet = levelProjectElevationFeet;
            FloorTopZFeet = floorTopZFeet;
            RotationDegrees = rotationDegrees;
            ZSource = zSource;
        }

        public ElementId PlanViewId { get; }
        public string PlanViewName { get; }
        public string Source { get; }
        public double MinXFeet { get; }
        public double MinYFeet { get; }
        public double MaxXFeet { get; }
        public double MaxYFeet { get; }
        public double ZMinFeet { get; }
        public double ZMaxFeet { get; }
        public double LevelElevationFeet { get; }
        public double LevelProjectElevationFeet { get; }
        public double? FloorTopZFeet { get; }
        public double RotationDegrees { get; }
        public string ZSource { get; }
    }

    /// <summary>
    /// The document-wide section-box fallback candidates, computed once and shared by
    /// every scope that targets the same document.
    /// </summary>
    /// <remarks>
    /// Computing these walks large portions of the model - <see cref="TryComputeModelXyBounds"/>
    /// visits every view-independent element - so a caller that creates one scope per view
    /// must reuse a single instance, or it pays a full document scan per view.
    /// </remarks>
    public sealed class ProjectBounds
    {
        internal ProjectBounds(
            BoundingBoxXYZ? scopeBoxUnion,
            BoundingBoxXYZ? buildingBounds,
            BoundingBoxXYZ? modelBounds)
        {
            ScopeBoxUnion = scopeBoxUnion;
            BuildingBounds = buildingBounds;
            ModelBounds = modelBounds;
        }

        internal BoundingBoxXYZ? ScopeBoxUnion { get; }

        internal BoundingBoxXYZ? BuildingBounds { get; }

        internal BoundingBoxXYZ? ModelBounds { get; }

        public static ProjectBounds Compute(Document document)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }

            return new ProjectBounds(
                TryComputeScopeBoxUnion(document),
                TryComputeBuildingCategoryBounds(document),
                TryComputeModelXyBounds(document));
        }
    }

    private readonly Document _document;
    private readonly Dictionary<long, ViewPlan> _planViewsById = new();
    private readonly List<SectionBoxDiagnostic> _diagnostics = new();
    private readonly List<string> _warnings = new();
    private readonly HashSet<string> _warningSet = new(StringComparer.Ordinal);
    private readonly HashSet<long> _failedPlanViewIds = new();
    private readonly LazyViewScope<long, View3D> _scope;
    private readonly double _aboveFloorFeet;
    private readonly double _belowFloorFeet;
    private readonly Func<ProjectBounds>? _projectBoundsFactory;
    private ProjectBounds? _cachedProjectBounds;
    private ElementId? _cachedViewFamilyTypeId;
    private bool _viewFamilyTypeLookedUp;

    public Temp3DViewScope(
        Document document,
        IReadOnlyList<ViewPlan> planViews,
        double aboveFloorMeters = DefaultAboveFloorMeters,
        double belowFloorMeters = DefaultBelowFloorMeters,
        bool keepViewsForInspection = false,
        ProjectBounds? projectBounds = null,
        Func<ProjectBounds>? projectBoundsFactory = null)
    {
        _document = document ?? throw new ArgumentNullException(nameof(document));
        if (planViews == null)
        {
            throw new ArgumentNullException(nameof(planViews));
        }

        if (aboveFloorMeters <= 0d || double.IsNaN(aboveFloorMeters) || double.IsInfinity(aboveFloorMeters))
        {
            aboveFloorMeters = DefaultAboveFloorMeters;
        }

        if (double.IsNaN(belowFloorMeters) || double.IsInfinity(belowFloorMeters))
        {
            belowFloorMeters = DefaultBelowFloorMeters;
        }

        _aboveFloorFeet = UnitUtils.ConvertToInternalUnits(aboveFloorMeters, UnitTypeId.Meters);
        _belowFloorFeet = UnitUtils.ConvertToInternalUnits(belowFloorMeters, UnitTypeId.Meters);
        _cachedProjectBounds = projectBounds;
        _projectBoundsFactory = projectBoundsFactory;

        List<long> registeredIds = new(planViews.Count);
        foreach (ViewPlan? planView in planViews)
        {
            if (planView == null || planView.GenLevel == null)
            {
                continue;
            }

            long id = planView.Id.Value;
            if (!_planViewsById.ContainsKey(id))
            {
                _planViewsById[id] = planView;
                registeredIds.Add(id);
            }
        }

        _scope = new LazyViewScope<long, View3D>(
            registeredIds,
            CreateSingleViewLazily,
            DisposeCreatedViews,
            keepViewsOnDispose: keepViewsForInspection,
            createBatchViews: CreateBatchViewsLazily);
    }

    public int CreatedViewCount => _scope.CreatedViewCount;

    public bool HasCreatedViews => _scope.HasCreatedViews;

    public IReadOnlyList<SectionBoxDiagnostic> Diagnostics => _diagnostics;

    public IReadOnlyList<string> Warnings => _warnings;

    /// <summary>
    /// Non-materializing lookup: returns the cached temporary 3D view for <paramref name="planView"/>
    /// if one was already created, or <c>null</c> without creating a view or starting a transaction.
    /// </summary>
    public View3D? TryGetCreatedView(ViewPlan? planView)
    {
        if (planView == null)
        {
            return null;
        }

        return _scope.TryGetCreatedView(planView.Id.Value);
    }

    /// <summary>
    /// Lazily creates (and caches) a section-boxed temporary 3D view for <paramref name="planView"/>
    /// on first request. Never triggers view creation or document regeneration until explicitly called.
    /// </summary>
    public View3D? GetOrCreateView(ViewPlan? planView)
    {
        if (planView == null || planView.GenLevel == null)
        {
            return null;
        }

        long id = planView.Id.Value;
        if (!_planViewsById.ContainsKey(id))
        {
            _planViewsById[id] = planView;
        }

        return _scope.GetOrCreateView(id);
    }

    /// <summary>
    /// Lazily materializes any registered plan views whose temporary 3D views have not yet been created
    /// in a single transaction. No-op when all views are already created or none were registered.
    /// </summary>
    public void EnsureCreated()
    {
        _scope.EnsureCreated();
    }

    /// <summary>
    /// Returns the section-boxed temporary 3D view for <paramref name="planView"/>, creating it lazily if needed.
    /// </summary>
    public View3D? GetGeometryView(ViewPlan planView)
    {
        return GetOrCreateView(planView);
    }

    public void Dispose()
    {
        _scope.Dispose();
    }

    private ElementId? ResolveViewFamilyTypeId()
    {
        if (!_viewFamilyTypeLookedUp)
        {
            _viewFamilyTypeLookedUp = true;
            _cachedViewFamilyTypeId = TryFindThreeDimensionalViewFamilyType();
        }

        return _cachedViewFamilyTypeId;
    }

    private ProjectBounds ResolveProjectBounds()
    {
        return _cachedProjectBounds ??= (_projectBoundsFactory != null
            ? _projectBoundsFactory()
            : ProjectBounds.Compute(_document));
    }

    private View3D? CreateSingleViewLazily(long planViewId)
    {
        if (_failedPlanViewIds.Contains(planViewId) ||
            !_planViewsById.TryGetValue(planViewId, out ViewPlan? planView) ||
            planView.GenLevel == null)
        {
            return null;
        }

        if (!CanStartViewTransaction(out string? skipReason))
        {
            RecordWarningOnce(skipReason!);
            return null;
        }

        ElementId? viewFamilyTypeId = ResolveViewFamilyTypeId();
        if (viewFamilyTypeId == null)
        {
            _failedPlanViewIds.Add(planViewId);
            return null;
        }

        int diagnosticStart = _diagnostics.Count;
        Transaction? transaction = null;
        try
        {
            ProjectBounds bounds = ResolveProjectBounds();
            transaction = new Transaction(_document, "RevitGeoSuite FloorPlanExport - create temp 3D export view");
            TransactionFailures failures = TransactionFailures.Attach(transaction);
            transaction.Start();

            View3D? view3D = TryCreateBoxedView(
                planView,
                planView.GenLevel,
                viewFamilyTypeId,
                _aboveFloorFeet,
                _belowFloorFeet,
                bounds.ScopeBoxUnion,
                bounds.BuildingBounds,
                bounds.ModelBounds);

            if (view3D == null)
            {
                RollbackIfOpen(transaction);
                TrimDiagnosticsTo(diagnosticStart);
                _failedPlanViewIds.Add(planViewId);
                return null;
            }

            failures.Commit(transaction);
            return view3D;
        }
        catch (Exception ex)
        {
            RollbackIfOpen(transaction);
            TrimDiagnosticsTo(diagnosticStart);
            _failedPlanViewIds.Add(planViewId);
            RecordWarningOnce(
                $"Temporary 3D view creation failed for view '{planView.Name}' ({ex.GetType().Name}: {ex.Message}); falling back to 2D/model-space extraction.");
            return null;
        }
        finally
        {
            transaction?.Dispose();
        }
    }

    private IReadOnlyDictionary<long, View3D> CreateBatchViewsLazily(IReadOnlyList<long> planViewIds)
    {
        Dictionary<long, View3D> created = new();
        if (planViewIds.Count == 0)
        {
            return created;
        }

        if (!CanStartViewTransaction(out string? skipReason))
        {
            RecordWarningOnce(skipReason!);
            return created;
        }

        ElementId? viewFamilyTypeId = ResolveViewFamilyTypeId();
        if (viewFamilyTypeId == null)
        {
            return created;
        }

        int diagnosticStart = _diagnostics.Count;
        Transaction? transaction = null;
        try
        {
            ProjectBounds bounds = ResolveProjectBounds();
            transaction = new Transaction(_document, "RevitGeoSuite FloorPlanExport - create temp 3D export views");
            TransactionFailures failures = TransactionFailures.Attach(transaction);
            transaction.Start();

            for (int i = 0; i < planViewIds.Count; i++)
            {
                long id = planViewIds[i];
                if (_failedPlanViewIds.Contains(id) ||
                    !_planViewsById.TryGetValue(id, out ViewPlan? planView) ||
                    planView.GenLevel == null)
                {
                    continue;
                }

                View3D? view3D = TryCreateBoxedView(
                    planView,
                    planView.GenLevel,
                    viewFamilyTypeId,
                    _aboveFloorFeet,
                    _belowFloorFeet,
                    bounds.ScopeBoxUnion,
                    bounds.BuildingBounds,
                    bounds.ModelBounds);
                if (view3D != null)
                {
                    created[id] = view3D;
                }
                else
                {
                    _failedPlanViewIds.Add(id);
                }
            }

            if (created.Count == 0)
            {
                RollbackIfOpen(transaction);
                TrimDiagnosticsTo(diagnosticStart);
                return created;
            }

            failures.Commit(transaction);
            return created;
        }
        catch (Exception ex)
        {
            RollbackIfOpen(transaction);
            created.Clear();
            TrimDiagnosticsTo(diagnosticStart);
            for (int i = 0; i < planViewIds.Count; i++)
            {
                _failedPlanViewIds.Add(planViewIds[i]);
            }

            RecordWarningOnce(
                $"Batch temporary 3D view creation failed ({ex.GetType().Name}: {ex.Message}); falling back to 2D/model-space extraction.");
            return created;
        }
        finally
        {
            transaction?.Dispose();
        }
    }

    private void DisposeCreatedViews(IReadOnlyCollection<View3D> views)
    {
        if (!views.Any(view => view != null && view.IsValidObject))
        {
            return;
        }

        if (_document.IsReadOnly)
        {
            throw new InvalidOperationException("Cannot remove temporary export views from a read-only model.");
        }

        if (_document.IsModifiable)
        {
            DeleteViewsDirectly(views);
            return;
        }

        using Transaction transaction = new Transaction(_document, "RevitGeoSuite FloorPlanExport - delete temp 3D export views");
        TransactionFailures failures = TransactionFailures.Attach(transaction);
        try
        {
            if (transaction.Start() != TransactionStatus.Started)
            {
                throw new InvalidOperationException("Could not start temporary export view cleanup.");
            }

            DeleteViewsDirectly(views);
            failures.Commit(transaction);
        }
        catch
        {
            RollbackIfOpen(transaction);
            throw;
        }
    }

    private void DeleteViewsDirectly(IReadOnlyCollection<View3D> views)
    {
        foreach (View3D view in views)
        {
            if (view != null && view.IsValidObject)
            {
                var id = view.Id;
                if (!_document.Delete(id).Contains(id))
                {
                    throw new InvalidOperationException("Revit did not remove a temporary export view.");
                }
            }
        }
    }

    private bool CanStartViewTransaction(out string? skipReason)
    {
        if (_document.IsReadOnly)
        {
            skipReason = "Skipped temporary 3D view creation because the Revit document is read-only; falling back to 2D/model-space extraction.";
            return false;
        }

        if (_document.IsModifiable)
        {
            skipReason = "Skipped temporary 3D view creation because a Revit transaction is already active; falling back to 2D/model-space extraction.";
            return false;
        }

        skipReason = null;
        return true;
    }

    private static void RollbackIfOpen(Transaction? transaction)
    {
        try
        {
            if (transaction != null && transaction.HasStarted() && !transaction.HasEnded())
            {
                transaction.RollBack();
            }
        }
        catch
        {
        }
    }

    private void RecordWarningOnce(string warning)
    {
        if (!string.IsNullOrWhiteSpace(warning) && _warningSet.Add(warning))
        {
            _warnings.Add(warning);
        }
    }

    private void TrimDiagnosticsTo(int targetCount)
    {
        if (_diagnostics.Count > targetCount)
        {
            _diagnostics.RemoveRange(targetCount, _diagnostics.Count - targetCount);
        }
    }

    private View3D? TryCreateBoxedView(
        ViewPlan planView,
        Level level,
        ElementId viewFamilyTypeId,
        double aboveFloorFeet,
        double belowFloorFeet,
        BoundingBoxXYZ? scopeBoxUnion,
        BoundingBoxXYZ? buildingBounds,
        BoundingBoxXYZ? modelBounds)
    {
        View3D view3D;
        try
        {
            view3D = View3D.CreateIsometric(_document, viewFamilyTypeId);
        }
        catch (Exception)
        {
            return null;
        }

        try
        {
            view3D.Name = $"__RGE_TEMP_3D_{planView.Id.Value}_{Guid.NewGuid():N}";
        }
        catch (Exception)
        {
        }

        try
        {
            if (view3D.ViewTemplateId != ElementId.InvalidElementId)
            {
                view3D.ViewTemplateId = ElementId.InvalidElementId;
            }
        }
        catch (Exception)
        {
        }

        double? floorTopZ = TryGetLevelFloorTopZ(_document, level);
        double zReference = floorTopZ ?? level.ProjectElevation;
        string zSource = floorTopZ.HasValue ? "floor_top" : "level_elevation";

        BoundingBoxXYZ sectionBox = BuildSectionBox(planView, zReference, aboveFloorFeet, belowFloorFeet, scopeBoxUnion, buildingBounds, modelBounds, out string source);
        view3D.SetSectionBox(sectionBox);
        view3D.IsSectionBoxActive = true;

        _diagnostics.Add(new SectionBoxDiagnostic(
            planView.Id,
            planView.Name ?? string.Empty,
            source,
            sectionBox.Min.X,
            sectionBox.Min.Y,
            sectionBox.Max.X,
            sectionBox.Max.Y,
            sectionBox.Min.Z,
            sectionBox.Max.Z,
            level.Elevation,
            level.ProjectElevation,
            floorTopZ,
            GetSectionBoxRotationDegrees(sectionBox),
            zSource));

        try
        {
            view3D.DetailLevel = ViewDetailLevel.Fine;
        }
        catch (Exception)
        {
        }

        try
        {
            view3D.DisplayStyle = DisplayStyle.ShadingWithEdges;
        }
        catch (Exception)
        {
        }

        return view3D;
    }

    private static BoundingBoxXYZ BuildSectionBox(
        ViewPlan planView,
        double zReferenceFeet,
        double aboveFloorFeet,
        double belowFloorFeet,
        BoundingBoxXYZ? scopeBoxUnion,
        BoundingBoxXYZ? buildingBounds,
        BoundingBoxXYZ? modelBounds,
        out string source)
    {
        double zMin = zReferenceFeet + belowFloorFeet;
        double zMax = zReferenceFeet + aboveFloorFeet;

        Element? scopeBox = TryGetScopeBoxElement(planView);
        if (scopeBox != null)
        {
            BoundingBoxXYZ? explicitBox = TryBuildScopeBoxGeometrySectionBox(scopeBox, zMin, zMax);
            if (explicitBox != null)
            {
                source = "scope_box_geometry";
                return explicitBox;
            }

            BoundingBoxXYZ? scopeBoxBbox = TryGetElementBounds(scopeBox);
            if (scopeBoxBbox != null)
            {
                BoundingBoxXYZ? boundsBox = TryBuildExplicitScopeBoxSectionBox(scopeBoxBbox, zMin, zMax);
                if (boundsBox != null)
                {
                    source = "scope_box_bounds";
                    return boundsBox;
                }
            }
        }

        double minX, minY, maxX, maxY;

        if (HasUsefulXyExtent(scopeBoxUnion))
        {
            minX = scopeBoxUnion!.Min.X - SectionBoxXyMarginFeet;
            minY = scopeBoxUnion.Min.Y - SectionBoxXyMarginFeet;
            maxX = scopeBoxUnion.Max.X + SectionBoxXyMarginFeet;
            maxY = scopeBoxUnion.Max.Y + SectionBoxXyMarginFeet;
            source = "scope_box_union";
        }
        else if (HasUsefulXyExtent(buildingBounds))
        {
            minX = buildingBounds!.Min.X - SectionBoxXyMarginFeet;
            minY = buildingBounds.Min.Y - SectionBoxXyMarginFeet;
            maxX = buildingBounds.Max.X + SectionBoxXyMarginFeet;
            maxY = buildingBounds.Max.Y + SectionBoxXyMarginFeet;
            source = "building_categories";
        }
        else if (HasUsefulXyExtent(modelBounds))
        {
            minX = modelBounds!.Min.X - SectionBoxXyMarginFeet;
            minY = modelBounds.Min.Y - SectionBoxXyMarginFeet;
            maxX = modelBounds.Max.X + SectionBoxXyMarginFeet;
            maxY = modelBounds.Max.Y + SectionBoxXyMarginFeet;
            source = "model_bounds";
        }
        else
        {
            minX = -LargeXyHalfExtentFeet;
            minY = -LargeXyHalfExtentFeet;
            maxX = LargeXyHalfExtentFeet;
            maxY = LargeXyHalfExtentFeet;
            source = "fallback_huge";
        }

        BoundingBoxXYZ box = new()
        {
            Min = new XYZ(minX, minY, zMin),
            Max = new XYZ(maxX, maxY, zMax),
        };
        return box;
    }

    private static BoundingBoxXYZ? TryBuildScopeBoxGeometrySectionBox(
        Element scopeBox,
        double zMin,
        double zMax)
    {
        IReadOnlyList<ScopeBoxEdge3D> edges = TryGetScopeBoxGeometryEdges(scopeBox);
        if (!ScopeBoxFootprintBuilder.TryBuild(edges, MinUsefulXyExtentFeet, out ScopeBoxFootprint footprint))
        {
            return null;
        }

        Transform transform = Transform.Identity;
        transform.BasisX = new XYZ(footprint.XBasis.X, footprint.XBasis.Y, 0d);
        transform.BasisY = new XYZ(footprint.YBasis.X, footprint.YBasis.Y, 0d);
        transform.BasisZ = XYZ.BasisZ;
        transform.Origin = new XYZ(footprint.Origin.X, footprint.Origin.Y, 0d);

        return new BoundingBoxXYZ
        {
            Transform = transform,
            Min = new XYZ(footprint.MinX, footprint.MinY, zMin),
            Max = new XYZ(footprint.MaxX, footprint.MaxY, zMax),
        };
    }

    internal static IReadOnlyList<ScopeBoxEdge3D> TryGetScopeBoxGeometryEdges(Element scopeBox)
    {
        Options options = new()
        {
            ComputeReferences = false,
            IncludeNonVisibleObjects = true,
            DetailLevel = ViewDetailLevel.Fine,
        };

        GeometryElement? geometry;
        try
        {
            geometry = scopeBox.get_Geometry(options);
        }
        catch (Exception)
        {
            return Array.Empty<ScopeBoxEdge3D>();
        }

        if (geometry == null)
        {
            return Array.Empty<ScopeBoxEdge3D>();
        }

        List<ScopeBoxEdge3D> edges = new();
        CollectScopeBoxGeometryEdges(geometry, edges);
        return edges;
    }

    private static void CollectScopeBoxGeometryEdges(GeometryElement geometry, List<ScopeBoxEdge3D> edges)
    {
        foreach (GeometryObject geometryObject in geometry)
        {
            switch (geometryObject)
            {
                case Curve curve:
                    TryAddScopeBoxCurveEdge(curve, edges);
                    break;
                case GeometryInstance instance:
                    GeometryElement? instanceGeometry;
                    try
                    {
                        instanceGeometry = instance.GetInstanceGeometry();
                    }
                    catch (Exception)
                    {
                        instanceGeometry = null;
                    }

                    if (instanceGeometry != null)
                    {
                        CollectScopeBoxGeometryEdges(instanceGeometry, edges);
                    }
                    break;
            }
        }
    }

    private static void TryAddScopeBoxCurveEdge(Curve curve, List<ScopeBoxEdge3D> edges)
    {
        XYZ start;
        XYZ end;
        try
        {
            start = curve.GetEndPoint(0);
            end = curve.GetEndPoint(1);
        }
        catch (Exception)
        {
            return;
        }

        if (start.DistanceTo(end) < 1e-9d)
        {
            return;
        }

        edges.Add(new ScopeBoxEdge3D(
            start.X,
            start.Y,
            start.Z,
            end.X,
            end.Y,
            end.Z));
    }

    private static BoundingBoxXYZ? TryBuildExplicitScopeBoxSectionBox(
        BoundingBoxXYZ scopeBoxBbox,
        double zMin,
        double zMax)
    {
        Transform t = scopeBoxBbox.Transform ?? Transform.Identity;
        double minX = scopeBoxBbox.Min.X;
        double minY = scopeBoxBbox.Min.Y;
        double minZ = scopeBoxBbox.Min.Z;
        double maxX = scopeBoxBbox.Max.X;
        double maxY = scopeBoxBbox.Max.Y;
        double maxZ = scopeBoxBbox.Max.Z;

        // Get all 8 corners in world space.
        XYZ c000 = t.OfPoint(new XYZ(minX, minY, minZ));
        XYZ c100 = t.OfPoint(new XYZ(maxX, minY, minZ));
        XYZ c110 = t.OfPoint(new XYZ(maxX, maxY, minZ));
        XYZ c010 = t.OfPoint(new XYZ(minX, maxY, minZ));
        XYZ c001 = t.OfPoint(new XYZ(minX, minY, maxZ));
        XYZ c101 = t.OfPoint(new XYZ(maxX, minY, maxZ));
        XYZ c111 = t.OfPoint(new XYZ(maxX, maxY, maxZ));
        XYZ c011 = t.OfPoint(new XYZ(minX, maxY, maxZ));

        XYZ[] corners = { c000, c100, c110, c010, c001, c101, c111, c011 };

        // Compute centroid of all corners.
        double cx = 0d, cy = 0d, cz = 0d;
        foreach (XYZ corner in corners)
        {
            cx += corner.X;
            cy += corner.Y;
            cz += corner.Z;
        }

        XYZ origin = new(cx / 8.0, cy / 8.0, cz / 8.0);

        // Reconstruct orthonormal basis from bottom-face edges.
        XYZ edge0 = c100 - c000;
        XYZ edge1 = c010 - c000;

        double len0 = edge0.GetLength();
        double len1 = edge1.GetLength();
        if (len0 < 1e-6 || len1 < 1e-6)
        {
            return null;
        }

        XYZ basisX = edge0 / len0;
        XYZ basisZ = basisX.CrossProduct(edge1);
        double lenZ = basisZ.GetLength();
        if (lenZ < 1e-12)
        {
            return null;
        }

        basisZ /= lenZ;
        XYZ basisY = basisZ.CrossProduct(basisX);

        // Project all corners onto the new basis to find local extents.
        double localMinX = double.MaxValue;
        double localMinY = double.MaxValue;
        double localMinZ = double.MaxValue;
        double localMaxX = double.MinValue;
        double localMaxY = double.MinValue;
        double localMaxZ = double.MinValue;

        foreach (XYZ corner in corners)
        {
            XYZ diff = corner - origin;
            double lx = diff.DotProduct(basisX);
            double ly = diff.DotProduct(basisY);
            double lz = diff.DotProduct(basisZ);
            if (lx < localMinX) localMinX = lx;
            if (ly < localMinY) localMinY = ly;
            if (lz < localMinZ) localMinZ = lz;
            if (lx > localMaxX) localMaxX = lx;
            if (ly > localMaxY) localMaxY = ly;
            if (lz > localMaxZ) localMaxZ = lz;
        }

        double halfX = Math.Max(Math.Abs(localMinX), Math.Abs(localMaxX));
        double halfY = Math.Max(Math.Abs(localMinY), Math.Abs(localMaxY));
        double halfZ = Math.Max(Math.Abs(localMinZ), Math.Abs(localMaxZ));

        if (halfX < MinUsefulXyExtentFeet * 0.5 || halfY < MinUsefulXyExtentFeet * 0.5)
        {
            return null;
        }

        Transform explicitTransform = Transform.Identity;
        explicitTransform.BasisX = basisX;
        explicitTransform.BasisY = basisY;
        explicitTransform.BasisZ = basisZ;
        explicitTransform.Origin = origin;

        return new BoundingBoxXYZ
        {
            Transform = explicitTransform,
            Min = new XYZ(-halfX, -halfY, zMin - origin.Z),
            Max = new XYZ(halfX, halfY, zMax - origin.Z),
        };
    }

    internal static Element? TryGetScopeBoxElement(ViewPlan planView)
    {
        Parameter? scopeBoxParam;
        try
        {
            scopeBoxParam = planView.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP);
        }
        catch (Exception)
        {
            return null;
        }

        if (scopeBoxParam == null)
        {
            return null;
        }

        ElementId scopeBoxId;
        try
        {
            scopeBoxId = scopeBoxParam.AsElementId();
        }
        catch (Exception)
        {
            return null;
        }

        if (scopeBoxId == null || scopeBoxId == ElementId.InvalidElementId)
        {
            return null;
        }

        Element? scopeBox;
        try
        {
            scopeBox = planView.Document?.GetElement(scopeBoxId);
        }
        catch (Exception)
        {
            return null;
        }

        if (scopeBox == null)
        {
            return null;
        }

        return scopeBox;
    }

    private static BoundingBoxXYZ? TryGetElementBounds(Element element)
    {
        BoundingBoxXYZ? bbox;
        try
        {
            bbox = element.get_BoundingBox(null);
        }
        catch (Exception)
        {
            return null;
        }

        return bbox;
    }

    private static double GetSectionBoxRotationDegrees(BoundingBoxXYZ sectionBox)
    {
        Transform transform = sectionBox.Transform ?? Transform.Identity;
        XYZ basisX = transform.BasisX;
        double xyLength = Math.Sqrt((basisX.X * basisX.X) + (basisX.Y * basisX.Y));
        if (xyLength < 1e-9d)
        {
            return 0d;
        }

        return Math.Atan2(basisX.Y / xyLength, basisX.X / xyLength) * 180d / Math.PI;
    }

    private static double? TryGetLevelFloorTopZ(Document document, Level level)
    {
        if (level == null)
        {
            return null;
        }

        FilteredElementCollector collector;
        try
        {
            collector = new FilteredElementCollector(document)
                .OfCategory(BuiltInCategory.OST_Floors)
                .WhereElementIsNotElementType();
        }
        catch (Exception)
        {
            return null;
        }

        List<FloorTopElevationSample> samples = new();

        foreach (Element floor in collector)
        {
            if (floor.LevelId != level.Id)
            {
                continue;
            }

            BoundingBoxXYZ? bbox;
            try
            {
                bbox = floor.get_BoundingBox(null);
            }
            catch (Exception)
            {
                continue;
            }

            if (bbox == null)
            {
                continue;
            }

            Transform t = bbox.Transform ?? Transform.Identity;
            double topLocal = bbox.Max.Z;
            XYZ worldTop = t.OfPoint(new XYZ(bbox.Min.X, bbox.Min.Y, topLocal));
            // For an axis-aligned floor with identity transform this is just bbox.Max.Z;
            // for any rotated transform, the highest world-Z corner is what we want.
            double worldZ = worldTop.Z;
            double minX = worldTop.X;
            double maxX = worldTop.X;
            double minY = worldTop.Y;
            double maxY = worldTop.Y;
            for (int i = 1; i < 8; i++)
            {
                XYZ corner = t.OfPoint(new XYZ(
                    (i & 1) != 0 ? bbox.Max.X : bbox.Min.X,
                    (i & 2) != 0 ? bbox.Max.Y : bbox.Min.Y,
                    (i & 4) != 0 ? bbox.Max.Z : bbox.Min.Z));
                if (corner.Z > worldZ) worldZ = corner.Z;
                if (corner.X < minX) minX = corner.X;
                if (corner.X > maxX) maxX = corner.X;
                if (corner.Y < minY) minY = corner.Y;
                if (corner.Y > maxY) maxY = corner.Y;
            }

            double areaWeight = 0d;
            try
            {
                Parameter? areaParam = floor.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED);
                if (areaParam != null && areaParam.StorageType == StorageType.Double)
                {
                    areaWeight = areaParam.AsDouble();
                }
            }
            catch (Exception)
            {
            }

            if (areaWeight <= 0d)
            {
                areaWeight = Math.Max(0d, (maxX - minX) * (maxY - minY));
            }

            samples.Add(new FloorTopElevationSample(worldZ, areaWeight));
        }

        return VerticalOcclusionPolicy.ResolveReferenceFloorTopZ(samples, level.ProjectElevation);
    }

    private static bool HasUsefulXyExtent(BoundingBoxXYZ? bbox)
    {
        if (bbox == null) return false;
        return (bbox.Max.X - bbox.Min.X) >= MinUsefulXyExtentFeet &&
               (bbox.Max.Y - bbox.Min.Y) >= MinUsefulXyExtentFeet;
    }

    private static BoundingBoxXYZ? TryComputeScopeBoxUnion(Document document)
    {
        FilteredElementCollector collector;
        try
        {
            collector = new FilteredElementCollector(document)
                .OfCategory(BuiltInCategory.OST_VolumeOfInterest)
                .WhereElementIsNotElementType();
        }
        catch (Exception)
        {
            return null;
        }

        return ComputeUnionWorldBounds(collector);
    }

    private static BoundingBoxXYZ? TryComputeBuildingCategoryBounds(Document document)
    {
        var categories = new List<BuiltInCategory>
        {
            BuiltInCategory.OST_Walls,
            BuiltInCategory.OST_Floors,
            BuiltInCategory.OST_Roofs,
            BuiltInCategory.OST_Stairs,
            BuiltInCategory.OST_StructuralFraming,
            BuiltInCategory.OST_StructuralColumns,
            BuiltInCategory.OST_Columns,
        };

        FilteredElementCollector collector;
        try
        {
            collector = new FilteredElementCollector(document)
                .WhereElementIsNotElementType()
                .WherePasses(new ElementMulticategoryFilter(categories));
        }
        catch (Exception)
        {
            return null;
        }

        return ComputeUnionWorldBounds(collector);
    }

    private static BoundingBoxXYZ? ComputeUnionWorldBounds(IEnumerable<Element> elements)
    {
        double minX = double.MaxValue;
        double minY = double.MaxValue;
        double minZ = double.MaxValue;
        double maxX = double.MinValue;
        double maxY = double.MinValue;
        double maxZ = double.MinValue;
        bool found = false;

        foreach (Element element in elements)
        {
            BoundingBoxXYZ? bbox;
            try
            {
                bbox = element.get_BoundingBox(null);
            }
            catch (Exception)
            {
                continue;
            }

            if (bbox == null)
            {
                continue;
            }

            Transform t = bbox.Transform ?? Transform.Identity;
            XYZ[] corners =
            {
                t.OfPoint(new XYZ(bbox.Min.X, bbox.Min.Y, bbox.Min.Z)),
                t.OfPoint(new XYZ(bbox.Max.X, bbox.Min.Y, bbox.Min.Z)),
                t.OfPoint(new XYZ(bbox.Max.X, bbox.Max.Y, bbox.Min.Z)),
                t.OfPoint(new XYZ(bbox.Min.X, bbox.Max.Y, bbox.Min.Z)),
                t.OfPoint(new XYZ(bbox.Min.X, bbox.Min.Y, bbox.Max.Z)),
                t.OfPoint(new XYZ(bbox.Max.X, bbox.Min.Y, bbox.Max.Z)),
                t.OfPoint(new XYZ(bbox.Max.X, bbox.Max.Y, bbox.Max.Z)),
                t.OfPoint(new XYZ(bbox.Min.X, bbox.Max.Y, bbox.Max.Z)),
            };

            foreach (XYZ corner in corners)
            {
                if (corner.X < minX) minX = corner.X;
                if (corner.Y < minY) minY = corner.Y;
                if (corner.Z < minZ) minZ = corner.Z;
                if (corner.X > maxX) maxX = corner.X;
                if (corner.Y > maxY) maxY = corner.Y;
                if (corner.Z > maxZ) maxZ = corner.Z;
            }
            found = true;
        }

        if (!found || maxX <= minX || maxY <= minY)
        {
            return null;
        }

        return new BoundingBoxXYZ
        {
            Min = new XYZ(minX, minY, minZ),
            Max = new XYZ(maxX, maxY, maxZ),
        };
    }

    private static BoundingBoxXYZ? TryComputeModelXyBounds(Document document)
    {
        double minX = double.MaxValue;
        double minY = double.MaxValue;
        double minZ = double.MaxValue;
        double maxX = double.MinValue;
        double maxY = double.MinValue;
        double maxZ = double.MinValue;
        bool found = false;

        FilteredElementCollector collector;
        try
        {
            collector = new FilteredElementCollector(document)
                .WhereElementIsNotElementType()
                .WhereElementIsViewIndependent();
        }
        catch (Exception)
        {
            return null;
        }

        foreach (Element element in collector)
        {
            BoundingBoxXYZ? bbox;
            try
            {
                bbox = element.get_BoundingBox(null);
            }
            catch (Exception)
            {
                continue;
            }

            if (bbox == null)
            {
                continue;
            }

            if (bbox.Min.X < minX) minX = bbox.Min.X;
            if (bbox.Min.Y < minY) minY = bbox.Min.Y;
            if (bbox.Min.Z < minZ) minZ = bbox.Min.Z;
            if (bbox.Max.X > maxX) maxX = bbox.Max.X;
            if (bbox.Max.Y > maxY) maxY = bbox.Max.Y;
            if (bbox.Max.Z > maxZ) maxZ = bbox.Max.Z;
            found = true;
        }

        if (!found || maxX <= minX || maxY <= minY)
        {
            return null;
        }

        return new BoundingBoxXYZ
        {
            Min = new XYZ(minX, minY, minZ),
            Max = new XYZ(maxX, maxY, maxZ),
        };
    }

    private ElementId? TryFindThreeDimensionalViewFamilyType()
    {
        ViewFamilyType? viewFamilyType = new FilteredElementCollector(_document)
            .OfClass(typeof(ViewFamilyType))
            .Cast<ViewFamilyType>()
            .FirstOrDefault(vft => vft.ViewFamily == ViewFamily.ThreeDimensional);

        return viewFamilyType?.Id;
    }
}
