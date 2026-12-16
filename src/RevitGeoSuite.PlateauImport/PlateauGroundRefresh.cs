using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;

namespace RevitGeoSuite.PlateauImport;

/// <summary>A ground import the user can see and act on, such as degenerate input or an edited ground. Nothing was changed.</summary>
public sealed class PlateauGroundRefusedException : InvalidOperationException
{
    public PlateauGroundRefusedException(string message)
        : base(message)
    {
    }
}

/// <summary>Axis-aligned extent in internal feet. Only the top (<see cref="MaxZ"/>) is compared for heights.</summary>
internal readonly struct PlateauGroundBounds
{
    public PlateauGroundBounds(double minX, double minY, double maxX, double maxY, double maxZ)
    {
        MinX = minX;
        MinY = minY;
        MaxX = maxX;
        MaxY = maxY;
        MaxZ = maxZ;
    }

    public double MinX { get; }

    public double MinY { get; }

    public double MaxX { get; }

    public double MaxY { get; }

    public double MaxZ { get; }

    public override string ToString()
        => string.Format(CultureInfo.InvariantCulture, "x {0:0.###}..{1:0.###}, y {2:0.###}..{3:0.###}, top z {4:0.###} ft", MinX, MaxX, MinY, MaxY, MaxZ);
}

/// <summary>A level the toposolid can be associated with. <see cref="ProjectElevation"/> is relative to the internal origin.</summary>
internal readonly struct PlateauGroundLevel
{
    public PlateauGroundLevel(long id, double projectElevation)
    {
        Id = id;
        ProjectElevation = projectElevation;
    }

    public long Id { get; }

    public double ProjectElevation { get; }
}

/// <summary>The type and level a new toposolid is created with.</summary>
internal readonly struct PlateauGroundTarget
{
    public PlateauGroundTarget(long typeId, PlateauGroundLevel level)
    {
        TypeId = typeId;
        Level = level;
    }

    public long TypeId { get; }

    public PlateauGroundLevel Level { get; }
}

/// <summary>
/// A project or shared instance parameter of a toposolid. The import never writes one, so a value a new
/// toposolid wouldn't get is the user's. <see cref="Value"/> is null when the parameter has no value.
/// </summary>
internal sealed class PlateauGroundParameter
{
    public PlateauGroundParameter(string key, string name, string? value)
        : this(key, name, value, readable: true)
    {
    }

    private PlateauGroundParameter(string key, string name, string? value, bool readable)
    {
        Key = key ?? throw new ArgumentNullException(nameof(key));
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Value = string.IsNullOrEmpty(value) ? null : value;
        Readable = readable;
    }

    /// <summary>Identifies the parameter across elements: the shared parameter GUID or the project parameter id.</summary>
    public string Key { get; }

    public string Name { get; }

    public string? Value { get; }

    /// <summary>False when Revit couldn't report the value. Such a parameter is treated as holding the user's value.</summary>
    public bool Readable { get; }

    public static PlateauGroundParameter Unreadable(string key, string name) => new PlateauGroundParameter(key, name, null, readable: false);
}

/// <summary>What Revit reports about an existing toposolid's shape and instance settings, all read back after regeneration.</summary>
internal sealed class PlateauGroundShape
{
    public PlateauGroundShape(
        IReadOnlyList<ContextShapePoint3D> vertices,
        PlateauGroundBounds geometryBounds,
        double levelProjectElevation,
        long typeId,
        long levelId,
        double heightOffsetFeet,
        string? comments,
        string? mark,
        IReadOnlyList<PlateauGroundParameter>? parameters = null)
    {
        Vertices = vertices ?? throw new ArgumentNullException(nameof(vertices));
        GeometryBounds = geometryBounds;
        LevelProjectElevation = levelProjectElevation;
        TypeId = typeId;
        LevelId = levelId;
        HeightOffsetFeet = heightOffsetFeet;
        Comments = comments;
        Mark = mark;
        Parameters = parameters ?? Array.Empty<PlateauGroundParameter>();
    }

    /// <summary>Slab shape vertices. Their Z frame is not assumed; see <see cref="PlateauGroundRefresh.RealizedRevisions"/>.</summary>
    public IReadOnlyList<ContextShapePoint3D> Vertices { get; }

    /// <summary>Model-frame geometry extent.</summary>
    public PlateauGroundBounds GeometryBounds { get; }

    public double LevelProjectElevation { get; }

    public long TypeId { get; }

    public long LevelId { get; }

    /// <summary>The instance's height offset from its level. The import never sets it.</summary>
    public double HeightOffsetFeet { get; }

    /// <summary>The import never writes Comments or Mark, so any value is the user's.</summary>
    public string? Comments { get; }

    public string? Mark { get; }

    /// <summary>Project and shared instance parameters, compared with a new toposolid's before a replacement.</summary>
    public IReadOnlyList<PlateauGroundParameter> Parameters { get; }
}

internal enum PlateauGroundHeightCheck
{
    /// <summary>Plan and model agree.</summary>
    Match,

    /// <summary>Revit placed the points relative to the level: the top is off by exactly the level elevation.</summary>
    LevelRelative,

    /// <summary>Anything else. The staged toposolid must be discarded.</summary>
    Mismatch
}

internal enum PlateauGroundOutcome
{
    Created,
    Replaced,
    Unchanged
}

internal sealed class PlateauGroundRefreshResult
{
    public PlateauGroundRefreshResult(PlateauGroundOutcome outcome, long elementId)
    {
        Outcome = outcome;
        ElementId = elementId;
    }

    public PlateauGroundOutcome Outcome { get; }

    public long ElementId { get; }
}

/// <summary>
/// Validated ground points in internal feet, unchanged from the DEM sampler. For ground the effective plan is
/// the sampled point set plus the toposolid type and level: spacing, source and geoid only matter through the
/// points. That keeps the revision verifiable from the toposolid itself (<see cref="RevisionFor"/>).
/// </summary>
internal sealed class PlateauGroundPlan
{
    /// <summary>Version 2 adds the type and level to the revision. A version 1 ground can't prove them, so it counts as edited.</summary>
    public const string ProcessingVersion = "plateau-ground/toposolid/2";

    /// <summary>Revit's modelling limit is about 20 miles from the internal origin.</summary>
    internal const double MaxDistanceFromOriginFeet = 105600d;

    /// <summary>Points closer than this in plan view count as the same position.</summary>
    internal const double PlanQuantumFeet = 0.001d;

    private PlateauGroundPlan(IReadOnlyList<ContextShapePoint3D> points, PlateauGroundBounds bounds, double minZ)
    {
        Points = points;
        Bounds = bounds;
        MinZ = minZ;
    }

    public IReadOnlyList<ContextShapePoint3D> Points { get; }

    public PlateauGroundBounds Bounds { get; }

    public double MinZ { get; }

    /// <summary>
    /// Rejects unusable input before anything touches the model. <paramref name="sourceGaps"/> lists what the
    /// DEM source failed to deliver; an incomplete source never creates or replaces ground.
    /// </summary>
    public static PlateauGroundPlan Create(IReadOnlyList<ContextShapePoint3D> points, IReadOnlyCollection<string> sourceGaps)
    {
        if (points is null) throw new ArgumentNullException(nameof(points));
        if (sourceGaps is null) throw new ArgumentNullException(nameof(sourceGaps));
        if (sourceGaps.Count > 0)
        {
            throw new PlateauGroundRefusedException(
                "The terrain data is incomplete, so no ground was created or replaced and the model is unchanged. " + string.Join(" ", sourceGaps));
        }

        if (points.Count < 3)
        {
            throw new PlateauGroundRefusedException("At least three ground points are required to build a toposolid.");
        }

        if (points.Any(p => !IsFinite(p.XFeet) || !IsFinite(p.YFeet) || !IsFinite(p.ZFeet)))
        {
            throw new PlateauGroundRefusedException("Some ground points have no valid coordinates, so no toposolid was created. Check the DEM source and the georeference.");
        }

        if (points.Any(p => Math.Abs(p.XFeet) > MaxDistanceFromOriginFeet || Math.Abs(p.YFeet) > MaxDistanceFromOriginFeet || Math.Abs(p.ZFeet) > MaxDistanceFromOriginFeet))
        {
            throw new PlateauGroundRefusedException("The ground lies more than 20 miles from the model's internal origin, which Revit can't model accurately. Check the project base point and georeference.");
        }

        HashSet<(long, long)> plan = new HashSet<(long, long)>();
        foreach (ContextShapePoint3D p in points)
        {
            if (!plan.Add((Quantize(p.XFeet), Quantize(p.YFeet))))
            {
                throw new PlateauGroundRefusedException("Two ground points share the same plan position, so no toposolid was created.");
            }
        }

        if (!SpansArea(points))
        {
            throw new PlateauGroundRefusedException("The ground points lie on a single line, so they don't describe a surface. Try a larger area or a finer grid.");
        }

        PlateauGroundBounds bounds = new PlateauGroundBounds(
            points.Min(p => p.XFeet),
            points.Min(p => p.YFeet),
            points.Max(p => p.XFeet),
            points.Max(p => p.YFeet),
            points.Max(p => p.ZFeet));
        return new PlateauGroundPlan(points, bounds, points.Min(p => p.ZFeet));
    }

    /// <summary>The revision of a toposolid built from these points with this type and level.</summary>
    public string RevisionFor(long typeId, long levelId) => RevisionOf(Points, typeId, levelId);

    /// <summary>Order-independent: sorted quantized coordinates, so a Revit readback in any order hashes the same.</summary>
    internal static string RevisionOf(IEnumerable<ContextShapePoint3D> points, long typeId, long levelId)
    {
        List<(long X, long Y, long Z)> cells = points
            .Select(p => (Quantize(p.XFeet), Quantize(p.YFeet), Quantize(p.ZFeet)))
            .OrderBy(c => c.Item1).ThenBy(c => c.Item2).ThenBy(c => c.Item3)
            .ToList();
        StringBuilder text = new StringBuilder(cells.Count * 24);
        text.Append("type=").Append(typeId.ToString(CultureInfo.InvariantCulture)).Append('\n');
        text.Append("level=").Append(levelId.ToString(CultureInfo.InvariantCulture)).Append('\n');
        text.Append("units=ft/1000\npoints=").Append(cells.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach ((long x, long y, long z) in cells)
        {
            text.Append(x.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(y.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(z.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        return PlateauContextOwnership.ComputeRevision(ProcessingVersion, text.ToString());
    }

    private static long Quantize(double feet) => (long)Math.Round(feet / PlanQuantumFeet, MidpointRounding.AwayFromZero);

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    // True when some point lies clearly off the line through the two points farthest apart from the first.
    private static bool SpansArea(IReadOnlyList<ContextShapePoint3D> points)
    {
        const double minOffsetFeet = 0.1d;
        ContextShapePoint3D a = points[0];
        ContextShapePoint3D b = points.OrderByDescending(p => Square(p.XFeet - a.XFeet) + Square(p.YFeet - a.YFeet)).First();
        double length = Math.Sqrt(Square(b.XFeet - a.XFeet) + Square(b.YFeet - a.YFeet));
        if (length < minOffsetFeet)
        {
            return false;
        }

        return points.Any(p => Math.Abs(((b.XFeet - a.XFeet) * (p.YFeet - a.YFeet)) - ((b.YFeet - a.YFeet) * (p.XFeet - a.XFeet))) / length > minOffsetFeet);
    }

    private static double Square(double value) => value * value;
}

/// <summary>
/// The Revit side of a ground refresh. Every id is an ElementId value. The Revit adapter lives in
/// <see cref="PlateauTopographyImporter"/>; tests drive <see cref="PlateauGroundRefresh"/> with a fake.
/// </summary>
internal interface IPlateauGroundHost
{
    /// <summary>Every toposolid that carries a PLATEAU context stamp, with what protects it.</summary>
    IReadOnlyList<PlateauContextElementFacts> ReadStampedToposolids();

    /// <summary>Unstamped surfaces that only carry an older comment marker.</summary>
    int CountCommentMarkedSurfaces();

    IReadOnlyList<PlateauGroundLevel> ReadLevels();

    IReadOnlyList<long> ReadToposolidTypeIds();

    /// <summary>The document's default toposolid type, or null when Revit names none.</summary>
    long? ReadDefaultToposolidTypeId();

    /// <summary>The type and level of an existing toposolid.</summary>
    (long TypeId, long LevelId) ReadTypeAndLevel(long elementId);

    /// <summary>Null when the shape can't be read; such an element counts as edited.</summary>
    PlateauGroundShape? ReadShape(long elementId);

    /// <summary>The element and the parts Revit removes with it (sketch and the like). Read before any change.</summary>
    IReadOnlyCollection<long> ReadIntrinsicIds(long elementId);

    IReadOnlyList<string> ReadProtections(long elementId);

    void BeginTransaction();

    /// <summary>False when Revit rolled the transaction back instead of committing it.</summary>
    bool CommitTransaction();

    void RollBackTransaction();

    void BeginStage();

    void CommitStage();

    void RollBackStage();

    long CreateToposolid(IReadOnlyList<ContextShapePoint3D> points, long typeId, long levelId);

    /// <summary>Model-frame geometry extent after regeneration.</summary>
    PlateauGroundBounds ReadGeometryBounds(long elementId);

    string ReadUniqueId(long elementId);

    /// <summary>Writes the stamp. Throws when it can't be written.</summary>
    void Stamp(long elementId, string ownerApplicationId, string linkKey);

    (string? Owner, string? Key) ReadStamp(long elementId);

    /// <summary>Deletes the element and returns every id Revit removed.</summary>
    IReadOnlyCollection<long> Delete(long elementId);
}

/// <summary>
/// Refreshes the single PLATEAU ground toposolid. Unusable input, a missing type or level, an edited or
/// protected ground and conflicting claims are refused before anything changes. A replacement is staged,
/// checked against the plan in the model frame and stamped before the previous ground is retired, and every
/// failure rolls back the whole transaction.
/// </summary>
internal static class PlateauGroundRefresh
{
    /// <summary>How far the readback may differ from the plan, in feet (about 9 mm).</summary>
    internal const double ToleranceFeet = 0.03d;

    /// <summary>How far a height offset may be from zero before it counts as the user's.</summary>
    internal const double OffsetEpsilonFeet = 1e-6d;

    public static PlateauGroundRefreshResult Run(IPlateauGroundHost host, PlateauGroundPlan plan, ICollection<string> warnings, CancellationToken cancellationToken, Func<bool>? tryCommit = null)
    {
        if (host is null) throw new ArgumentNullException(nameof(host));
        if (plan is null) throw new ArgumentNullException(nameof(plan));
        if (warnings is null) throw new ArgumentNullException(nameof(warnings));

        PlateauContextIdentity identity = PlateauContextIdentity.Terrain;
        IReadOnlyList<PlateauContextElementFacts> stamped = host.ReadStampedToposolids();
        long? original = PlateauContextOwnership.SingleOriginal(identity, stamped);
        PlateauGroundShape? originalShape = original.HasValue ? host.ReadShape(original.Value) : null;
        // Settings the import never writes are the user's. They keep an identical ground but block a replacement.
        IReadOnlyList<string> edits = originalShape is null ? Array.Empty<string>() : UserEdits(originalShape);
        if (edits.Count > 0)
        {
            stamped = stamped
                .Select(f => f.ElementId == original!.Value
                    ? new PlateauContextElementFacts(f.ElementId, f.UniqueId, f.StampOwner, f.StampKey, f.Protections.Concat(edits).ToArray())
                    : f)
                .ToList();
        }

        // The revision covers the type and level, so the target is chosen first. An intact original passes on its own.
        PlateauGroundTarget target = ChooseTarget(host, original, plan.MinZ);
        string revision = plan.RevisionFor(target.TypeId, target.Level.Id);
        PlateauContextRefreshDecision decision = PlateauContextOwnership.Decide(
            identity,
            revision,
            stamped,
            (facts, key) => IsUnedited(originalShape, key.Revision));
        foreach (string notice in decision.Notices)
        {
            warnings.Add(notice);
        }

        int marked = host.CountCommentMarkedSurfaces();
        if (marked > 0)
        {
            warnings.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Kept {0} older PLATEAU ground surface(s) that are marked only by a comment. A comment can't prove the import created them, so delete them yourself if they're no longer needed.",
                marked));
        }

        switch (decision.Action)
        {
            case PlateauContextRefreshAction.Refuse:
                throw new PlateauGroundRefusedException(decision.Refusal!);
            case PlateauContextRefreshAction.Reuse:
                return new PlateauGroundRefreshResult(PlateauGroundOutcome.Unchanged, decision.ExistingElementId!.Value);
        }

        long? previous = decision.Action == PlateauContextRefreshAction.Replace ? decision.ExistingElementId : null;
        IReadOnlyCollection<long>? retirable = previous.HasValue ? host.ReadIntrinsicIds(previous.Value) : null;

        // From here a cancelled job rolls the transaction back, so the model stays untouched.
        cancellationToken.ThrowIfCancellationRequested();

        long created;
        host.BeginTransaction();
        try
        {
            created = Stage(host, plan, target);
            ConfirmStamp(host, created, identity, revision);

            PlateauGroundShape? createdShape = host.ReadShape(created);
            if (previous.HasValue)
            {
                // Only a new toposolid shows which parameter values are defaults; any other value is the user's and would be lost.
                IReadOnlyList<string> kept = ParametersANewToposolidLacks(originalShape!, createdShape);
                if (kept.Count > 0)
                {
                    throw new PlateauGroundRefusedException(string.Format(
                        CultureInfo.InvariantCulture,
                        "The previous ground (element {0}) holds values a new toposolid wouldn't keep ({1}), so it was kept unchanged. To refresh it, delete it yourself and import again.",
                        previous.Value,
                        string.Join("; ", kept)));
                }
            }

            bool verified = IsUnedited(createdShape, revision);
            IReadOnlyList<string> createdEdits = createdShape is null ? Array.Empty<string>() : UserEdits(createdShape);
            IReadOnlyList<string> protections = host.ReadProtections(created);
            if (previous.HasValue && (!verified || createdEdits.Count > 0 || protections.Count > 0))
            {
                // Retiring the old ground for one a later import can't prove unedited would lose the only refreshable ground.
                List<string> reasons = new List<string>();
                if (!verified) reasons.Add("its points or type and level don't read back as planned");
                reasons.AddRange(createdEdits);
                reasons.AddRange(protections);
                throw new PlateauGroundRefusedException(
                    "Revit did not create the new toposolid exactly as planned (" + string.Join("; ", reasons)
                    + "), so it was discarded and the previous ground was kept unchanged.");
            }

            if (!verified || createdEdits.Count > 0)
            {
                warnings.Add("Revit adjusted the new toposolid's points or settings, so a later import can't prove it is unedited and will ask you to delete it first.");
            }

            if (protections.Count > 0)
            {
                warnings.Add("Revit reports that the new toposolid " + string.Join("; ", protections) + ", so a later import will ask you to delete it first.");
            }

            // Revit calls can outlast a cancel request, so check again right before each irreversible step.
            cancellationToken.ThrowIfCancellationRequested();
            if (previous.HasValue)
            {
                IReadOnlyCollection<long> deleted = host.Delete(previous.Value);
                IReadOnlyList<long> unexpected = PlateauContextOwnership.UnexpectedDeletions(retirable!, deleted);
                if (unexpected.Count > 0)
                {
                    throw new PlateauGroundRefusedException(string.Format(
                        CultureInfo.InvariantCulture,
                        "Removing the previous ground (element {0}) would also delete element(s) {1}, so nothing was changed.",
                        previous.Value,
                        PlateauContextOwnership.FormatIds(unexpected)));
                }

                if (!deleted.Contains(previous.Value))
                {
                    throw new InvalidOperationException("Revit did not delete the previous ground, so nothing was changed.");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (tryCommit?.Invoke() == false) throw new OperationCanceledException(cancellationToken);
            if (!host.CommitTransaction())
            {
                throw new InvalidOperationException("Revit rolled back the ground import, so nothing was changed.");
            }
        }
        catch
        {
            host.RollBackTransaction();
            throw;
        }

        return new PlateauGroundRefreshResult(previous.HasValue ? PlateauGroundOutcome.Replaced : PlateauGroundOutcome.Created, created);
    }

    /// <summary>Picks the type and level. A replacement keeps the previous ground's type and level when they still exist.</summary>
    internal static PlateauGroundTarget ChooseTarget(IPlateauGroundHost host, long? previous, double minGroundZ)
    {
        IReadOnlyList<PlateauGroundLevel> levels = host.ReadLevels();
        IReadOnlyList<long> types = host.ReadToposolidTypeIds();
        long? inheritedType = null;
        long? inheritedLevel = null;
        if (previous.HasValue)
        {
            (long typeId, long levelId) = host.ReadTypeAndLevel(previous.Value);
            inheritedType = typeId;
            inheritedLevel = levelId;
        }

        long? type = inheritedType.HasValue && types.Contains(inheritedType.Value)
            ? inheritedType
            : ChooseType(host.ReadDefaultToposolidTypeId(), types);
        if (!type.HasValue)
        {
            throw new PlateauGroundRefusedException(types.Count == 0
                ? "This model has no toposolid type. Add one (Architecture > Toposolid) and import again."
                : "This model has several toposolid types and no default. Place a toposolid with the type you want so Revit remembers it, then import again.");
        }

        PlateauGroundLevel? level = inheritedLevel.HasValue && levels.Any(l => l.Id == inheritedLevel.Value)
            ? levels.First(l => l.Id == inheritedLevel.Value)
            : ChooseLevel(levels, minGroundZ);
        if (!level.HasValue)
        {
            throw new PlateauGroundRefusedException("This model has no levels, and a toposolid needs one. Add a level and import again.");
        }

        return new PlateauGroundTarget(type.Value, level.Value);
    }

    /// <summary>The default type when Revit names one, else the only type. Never an arbitrary pick among several.</summary>
    internal static long? ChooseType(long? defaultTypeId, IReadOnlyCollection<long> typeIds)
    {
        if (defaultTypeId.HasValue && typeIds.Contains(defaultTypeId.Value))
        {
            return defaultTypeId;
        }

        return typeIds.Count == 1 ? typeIds.First() : null;
    }

    /// <summary>
    /// A level at the internal origin when there is one, since the point frame can't differ there. Otherwise
    /// the highest level at or below the lowest ground point, else the lowest level. Ties go to the lowest id.
    /// </summary>
    internal static PlateauGroundLevel? ChooseLevel(IReadOnlyList<PlateauGroundLevel> levels, double minGroundZ)
    {
        if (levels.Count == 0)
        {
            return null;
        }

        IEnumerable<PlateauGroundLevel> ordered = levels.OrderBy(l => l.Id);
        PlateauGroundLevel[] atOrigin = ordered.Where(l => Math.Abs(l.ProjectElevation) <= 1e-9).ToArray();
        if (atOrigin.Length > 0)
        {
            return atOrigin[0];
        }

        PlateauGroundLevel[] below = ordered.Where(l => l.ProjectElevation <= minGroundZ).ToArray();
        return below.Length > 0
            ? below.OrderByDescending(l => l.ProjectElevation).First()
            : ordered.OrderBy(l => l.ProjectElevation).First();
    }

    /// <summary>
    /// Compares the staged toposolid's model-frame extent with the plan. The API documents no Z frame for
    /// <c>Toposolid.Create</c> points, so a top that is off by exactly the level elevation is reported as
    /// <see cref="PlateauGroundHeightCheck.LevelRelative"/>, and any other difference is a mismatch.
    /// </summary>
    internal static PlateauGroundHeightCheck CheckHeights(PlateauGroundBounds plan, PlateauGroundBounds model, double levelProjectElevation)
    {
        bool planMatches = Near(plan.MinX, model.MinX) && Near(plan.MinY, model.MinY) && Near(plan.MaxX, model.MaxX) && Near(plan.MaxY, model.MaxY);
        if (!planMatches)
        {
            return PlateauGroundHeightCheck.Mismatch;
        }

        if (Near(plan.MaxZ, model.MaxZ))
        {
            return PlateauGroundHeightCheck.Match;
        }

        return Math.Abs(levelProjectElevation) > ToleranceFeet && Near(model.MaxZ - plan.MaxZ, levelProjectElevation)
            ? PlateauGroundHeightCheck.LevelRelative
            : PlateauGroundHeightCheck.Mismatch;
    }

    /// <summary>
    /// The revisions the toposolid's current vertices hash to, for each Z frame consistent with its model-frame
    /// top: absolute, or relative to its level. Empty when no frame fits, so the element counts as edited.
    /// </summary>
    internal static IReadOnlyList<string> RealizedRevisions(PlateauGroundShape shape)
    {
        if (shape.Vertices.Count == 0)
        {
            return Array.Empty<string>();
        }

        double vertexTop = shape.Vertices.Max(v => v.ZFeet);
        double offset = shape.GeometryBounds.MaxZ - vertexTop;
        List<string> revisions = new List<string>();
        foreach (double frame in new[] { 0d, shape.LevelProjectElevation }.Distinct())
        {
            if (Near(offset, frame))
            {
                revisions.Add(PlateauGroundPlan.RevisionOf(shape.Vertices.Select(v => new ContextShapePoint3D(v.XFeet, v.YFeet, v.ZFeet + frame)), shape.TypeId, shape.LevelId));
            }
        }

        return revisions;
    }

    /// <summary>True when the points, type and level still hash to <paramref name="revision"/>. See <see cref="UserEdits"/> for settings.</summary>
    internal static bool IsUnedited(PlateauGroundShape? shape, string revision)
        => shape is not null && RealizedRevisions(shape).Contains(revision, StringComparer.Ordinal);

    /// <summary>Instance settings the import never writes, so a value there is the user's. Each blocks a replacement.</summary>
    internal static IReadOnlyList<string> UserEdits(PlateauGroundShape shape)
    {
        List<string> edits = new List<string>();
        if (!string.IsNullOrEmpty(shape.Comments)) edits.Add("its Comments were changed");
        if (!string.IsNullOrEmpty(shape.Mark)) edits.Add("its Mark was set");
        if (Math.Abs(shape.HeightOffsetFeet) > OffsetEpsilonFeet) edits.Add("its height offset from the level was changed");
        return edits;
    }

    /// <summary>
    /// The previous ground's project and shared parameter values that <paramref name="candidate"/>, a new toposolid
    /// of the same type and level, doesn't carry. A value that can't be read counts as the user's.
    /// </summary>
    internal static IReadOnlyList<string> ParametersANewToposolidLacks(PlateauGroundShape previous, PlateauGroundShape? candidate)
    {
        Dictionary<string, PlateauGroundParameter> fresh = new Dictionary<string, PlateauGroundParameter>(StringComparer.Ordinal);
        foreach (PlateauGroundParameter parameter in candidate?.Parameters ?? Array.Empty<PlateauGroundParameter>())
        {
            fresh[parameter.Key] = parameter;
        }

        List<string> kept = new List<string>();
        foreach (PlateauGroundParameter parameter in previous.Parameters)
        {
            if (!parameter.Readable)
            {
                kept.Add("its " + parameter.Name + " parameter can't be read");
                continue;
            }

            // A parameter the new toposolid lacks or can't report only proves an empty value.
            string? newValue = fresh.TryGetValue(parameter.Key, out PlateauGroundParameter? match) && match.Readable ? match.Value : null;
            if (!string.Equals(parameter.Value, newValue, StringComparison.Ordinal))
            {
                kept.Add("its " + parameter.Name + " parameter was " + (parameter.Value is null ? "cleared" : "set"));
            }
        }

        return kept;
    }

    private static long Stage(IPlateauGroundHost host, PlateauGroundPlan plan, PlateauGroundTarget target)
    {
        double levelElevation = target.Level.ProjectElevation;
        PlateauGroundHeightCheck check = StageOnce(host, plan.Points, plan.Bounds, target, levelElevation, out long id, out PlateauGroundBounds observed);
        if (check == PlateauGroundHeightCheck.Match)
        {
            return id;
        }

        if (check == PlateauGroundHeightCheck.LevelRelative)
        {
            ContextShapePoint3D[] shifted = plan.Points.Select(p => new ContextShapePoint3D(p.XFeet, p.YFeet, p.ZFeet - levelElevation)).ToArray();
            check = StageOnce(host, shifted, plan.Bounds, target, levelElevation, out id, out observed);
            if (check == PlateauGroundHeightCheck.Match)
            {
                return id;
            }
        }

        throw new PlateauGroundRefusedException(string.Format(
            CultureInfo.InvariantCulture,
            "Revit placed the toposolid at {0} instead of {1}, so nothing was changed.",
            observed,
            plan.Bounds));
    }

    // Creates one candidate in a sub-transaction and keeps it only when it matches the plan exactly.
    private static PlateauGroundHeightCheck StageOnce(
        IPlateauGroundHost host,
        IReadOnlyList<ContextShapePoint3D> points,
        PlateauGroundBounds plan,
        PlateauGroundTarget target,
        double levelElevation,
        out long id,
        out PlateauGroundBounds observed)
    {
        host.BeginStage();
        try
        {
            id = host.CreateToposolid(points, target.TypeId, target.Level.Id);
            observed = host.ReadGeometryBounds(id);
            PlateauGroundHeightCheck check = CheckHeights(plan, observed, levelElevation);
            if (check == PlateauGroundHeightCheck.Match)
            {
                host.CommitStage();
            }
            else
            {
                host.RollBackStage();
            }

            return check;
        }
        catch
        {
            host.RollBackStage();
            throw;
        }
    }

    private static void ConfirmStamp(IPlateauGroundHost host, long elementId, PlateauContextIdentity identity, string revision)
    {
        string uniqueId = host.ReadUniqueId(elementId);
        PlateauContextLinkKey key = new PlateauContextLinkKey(uniqueId, identity, revision);
        host.Stamp(elementId, PlateauContextOwnership.OwnerApplicationId, key.ToJson());
        (string? owner, string? readKey) = host.ReadStamp(elementId);
        PlateauContextClaim claim = PlateauContextOwnership.Classify(owner, readKey, uniqueId);
        if (claim.Kind != PlateauContextClaimKind.Original
            || !claim.Key!.Identity.Equals(identity)
            || !string.Equals(claim.Key.Revision, revision, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The new toposolid's ownership stamp could not be confirmed, so nothing was changed.");
        }
    }

    private static bool Near(double a, double b) => Math.Abs(a - b) <= ToleranceFeet;
}
