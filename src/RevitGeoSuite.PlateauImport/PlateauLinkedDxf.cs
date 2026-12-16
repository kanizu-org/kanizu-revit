using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using RevitGeoSuite.Core.Plateau.Tiles3D;

namespace RevitGeoSuite.PlateauImport;

/// <summary>A linked linework import the user can act on, such as an unsaved project. Nothing was changed.</summary>
public sealed class PlateauLinkedDxfRefusedException : InvalidOperationException
{
    public PlateauLinkedDxfRefusedException(string message)
        : base(message)
    {
    }
}

/// <summary>Where the linework came from. Local folders and the online service keep separate links.</summary>
public enum PlateauLinkedDxfSource
{
    Local,
    Online
}

/// <summary>
/// Maps model-frame metres (Revit internal coordinates) to the file frame of a linked DXF: the project's
/// shared coordinates in metres. A DXF written in this frame and linked with shared placement lands on the
/// same model positions as the model-frame linework.
/// </summary>
public readonly struct PlateauLinkedDxfFrame : IEquatable<PlateauLinkedDxfFrame>
{
    private const double PositionToleranceMetres = 0.001d;
    private const double DirectionTolerance = 1e-9d;

    /// <param name="m11">East component of the internal X axis.</param>
    /// <param name="m12">East component of the internal Y axis.</param>
    /// <param name="m21">North component of the internal X axis.</param>
    /// <param name="m22">North component of the internal Y axis.</param>
    /// <param name="originEastMetres">Shared east of the internal origin.</param>
    /// <param name="originNorthMetres">Shared north of the internal origin.</param>
    /// <param name="originElevationMetres">Shared elevation of the internal origin.</param>
    public PlateauLinkedDxfFrame(double m11, double m12, double m21, double m22, double originEastMetres, double originNorthMetres, double originElevationMetres)
    {
        double[] values = { m11, m12, m21, m22, originEastMetres, originNorthMetres, originElevationMetres };
        if (values.Any(v => double.IsNaN(v) || double.IsInfinity(v)))
        {
            throw new PlateauLinkedDxfRefusedException("The project's shared coordinates could not be read, so no linework was linked. Check the georeference.");
        }

        // A plan rotation: unit axes at right angles, without mirroring.
        if (Math.Abs((m11 * m11) + (m21 * m21) - 1d) > 1e-6d
            || Math.Abs((m12 * m12) + (m22 * m22) - 1d) > 1e-6d
            || Math.Abs((m11 * m12) + (m21 * m22)) > 1e-6d
            || ((m11 * m22) - (m12 * m21)) < 0d)
        {
            throw new PlateauLinkedDxfRefusedException("The project's shared coordinates are tilted or mirrored, so linework can't be linked by shared coordinates. Check the georeference.");
        }

        M11 = m11;
        M12 = m12;
        M21 = m21;
        M22 = m22;
        OriginEastMetres = originEastMetres;
        OriginNorthMetres = originNorthMetres;
        OriginElevationMetres = originElevationMetres;
    }

    public static PlateauLinkedDxfFrame Identity => new(1d, 0d, 0d, 1d, 0d, 0d, 0d);

    public double M11 { get; }

    public double M12 { get; }

    public double M21 { get; }

    public double M22 { get; }

    public double OriginEastMetres { get; }

    public double OriginNorthMetres { get; }

    public double OriginElevationMetres { get; }

    public (double X, double Y) Map(double xMetres, double yMetres)
        => ((M11 * xMetres) + (M12 * yMetres) + OriginEastMetres, (M21 * xMetres) + (M22 * yMetres) + OriginNorthMetres);

    public Vector3d Map(Vector3d pointMetres)
    {
        (double x, double y) = Map(pointMetres.X, pointMetres.Y);
        return new Vector3d(x, y, pointMetres.Z + OriginElevationMetres);
    }

    /// <summary>Maps a point in the shared file frame (metres) back to Revit internal metres.</summary>
    public Vector3d Unmap(Vector3d sharedPointMetres)
    {
        double dx = sharedPointMetres.X - OriginEastMetres;
        double dy = sharedPointMetres.Y - OriginNorthMetres;
        double x = (M11 * dx) + (M21 * dy);
        double y = (M12 * dx) + (M22 * dy);
        return new Vector3d(x, y, sharedPointMetres.Z - OriginElevationMetres);
    }

    /// <summary>Where the file origin lands in the model, in internal metres.</summary>
    public (double X, double Y) FileOriginInModel()
    {
        // The inverse of a rotation is its transpose.
        double x = -((M11 * OriginEastMetres) + (M21 * OriginNorthMetres));
        double y = -((M12 * OriginEastMetres) + (M22 * OriginNorthMetres));
        return (x, y);
    }

    /// <summary>
    /// Verifies that a linked CAD instance's full 3D placement transform matches the expected shared-to-internal
    /// rigid transform: checks actual X/Y/Z translation, un-normalized X/Y/Z basis axes (catching rotation, tilt,
    /// uniform/non-uniform scale, and shear), and positive unit determinant (rejecting mirroring/reflection).
    /// </summary>
    internal static bool PlacementTransformMatches(
        Vector3d placedOrigin,
        Vector3d placedBasisX,
        Vector3d placedBasisY,
        Vector3d placedBasisZ,
        Vector3d expectedOrigin,
        Vector3d expectedBasisX,
        Vector3d expectedBasisY,
        Vector3d expectedBasisZ,
        double positionTolerance = 0.01d,
        double directionTolerance = 1e-6d)
    {
        if (!IsFinite(placedOrigin) || !IsFinite(placedBasisX) || !IsFinite(placedBasisY) || !IsFinite(placedBasisZ)
            || !IsFinite(expectedOrigin) || !IsFinite(expectedBasisX) || !IsFinite(expectedBasisY) || !IsFinite(expectedBasisZ))
        {
            return false;
        }

        if (!IsRightHandedOrthonormal(expectedBasisX, expectedBasisY, expectedBasisZ, directionTolerance)
            || !IsRightHandedOrthonormal(placedBasisX, placedBasisY, placedBasisZ, directionTolerance))
        {
            return false;
        }

        return Math.Abs(placedOrigin.X - expectedOrigin.X) <= positionTolerance
            && Math.Abs(placedOrigin.Y - expectedOrigin.Y) <= positionTolerance
            && Math.Abs(placedOrigin.Z - expectedOrigin.Z) <= positionTolerance
            && VectorMatches(placedBasisX, expectedBasisX, directionTolerance)
            && VectorMatches(placedBasisY, expectedBasisY, directionTolerance)
            && VectorMatches(placedBasisZ, expectedBasisZ, directionTolerance);
    }

    /// <summary>Same 3D shared placement within a millimetre.</summary>
    public bool Equals(PlateauLinkedDxfFrame other)
        => Math.Abs(M11 - other.M11) <= DirectionTolerance
            && Math.Abs(M12 - other.M12) <= DirectionTolerance
            && Math.Abs(M21 - other.M21) <= DirectionTolerance
            && Math.Abs(M22 - other.M22) <= DirectionTolerance
            && Math.Abs(OriginEastMetres - other.OriginEastMetres) <= PositionToleranceMetres
            && Math.Abs(OriginNorthMetres - other.OriginNorthMetres) <= PositionToleranceMetres
            && Math.Abs(OriginElevationMetres - other.OriginElevationMetres) <= PositionToleranceMetres;

    public override bool Equals(object? obj) => obj is PlateauLinkedDxfFrame other && Equals(other);

    public override int GetHashCode() => 0;

    private static bool IsFinite(Vector3d v)
        => !double.IsNaN(v.X) && !double.IsInfinity(v.X)
            && !double.IsNaN(v.Y) && !double.IsInfinity(v.Y)
            && !double.IsNaN(v.Z) && !double.IsInfinity(v.Z);

    private static bool VectorMatches(Vector3d a, Vector3d b, double tolerance)
        => Math.Abs(a.X - b.X) <= tolerance
            && Math.Abs(a.Y - b.Y) <= tolerance
            && Math.Abs(a.Z - b.Z) <= tolerance;

    private static bool IsRightHandedOrthonormal(Vector3d bx, Vector3d by, Vector3d bz, double tolerance)
    {
        double lenTol = Math.Max(tolerance * 2d, 1e-6d);
        if (Math.Abs(Dot(bx, bx) - 1d) > lenTol
            || Math.Abs(Dot(by, by) - 1d) > lenTol
            || Math.Abs(Dot(bz, bz) - 1d) > lenTol)
        {
            return false;
        }

        if (Math.Abs(Dot(bx, by)) > lenTol
            || Math.Abs(Dot(bx, bz)) > lenTol
            || Math.Abs(Dot(by, bz)) > lenTol)
        {
            return false;
        }

        Vector3d cross = new Vector3d(
            (bx.Y * by.Z) - (bx.Z * by.Y),
            (bx.Z * by.X) - (bx.X * by.Z),
            (bx.X * by.Y) - (bx.Y * by.X));
        double determinant = Dot(cross, bz);
        return Math.Abs(determinant - 1d) <= Math.Max(lenTol * 4d, 1e-5d);
    }

    private static double Dot(Vector3d a, Vector3d b) => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z);
}

/// <summary>How a link is placed. Part of its partition, so each placement keeps its own link.</summary>
internal readonly struct PlateauLinkedDxfPlacement : IEquatable<PlateauLinkedDxfPlacement>
{
    private PlateauLinkedDxfPlacement(string? viewUniqueId)
    {
        ViewUniqueId = viewUniqueId;
    }

    /// <summary>A model link placed by shared coordinates, seen in every view.</summary>
    public static PlateauLinkedDxfPlacement SiteShared => new(null);

    /// <summary>A link placed by shared coordinates and shown only in the requested view.</summary>
    public static PlateauLinkedDxfPlacement ViewSpecific(string viewUniqueId)
    {
        if (string.IsNullOrWhiteSpace(viewUniqueId) || !string.Equals(viewUniqueId, viewUniqueId.Trim(), StringComparison.Ordinal) || viewUniqueId.IndexOf('|') >= 0)
        {
            throw new ArgumentException("A view UniqueId is required.", nameof(viewUniqueId));
        }

        return new PlateauLinkedDxfPlacement(viewUniqueId);
    }

    public string? ViewUniqueId { get; }

    public bool IsViewSpecific => ViewUniqueId is not null;

    public string Token => IsViewSpecific ? "view:" + ViewUniqueId : "shared";

    public bool Equals(PlateauLinkedDxfPlacement other) => string.Equals(ViewUniqueId, other.ViewUniqueId, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is PlateauLinkedDxfPlacement other && Equals(other);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Token);

    public override string ToString() => Token;
}

/// <summary>Identities, revisions and file names of linked linework partitions.</summary>
internal static class PlateauLinkedDxfPartition
{
    public const string ProcessingVersion = "plateau-dxf/linked-shared/1";

    public const string Layer = "dxf";

    public static string ContextId(PlateauLinkedDxfSource source) => source == PlateauLinkedDxfSource.Online ? "online" : "local";

    /// <summary>One link per source, grid and placement. Paths, titles and station data stay out of it.</summary>
    public static PlateauContextIdentity Identity(PlateauLinkedDxfSource source, string gridId, PlateauLinkedDxfPlacement placement)
    {
        if (string.IsNullOrWhiteSpace(gridId) || !string.Equals(gridId, gridId.Trim(), StringComparison.Ordinal) || gridId.IndexOf('|') >= 0)
        {
            throw new ArgumentException("A grid id is required.", nameof(gridId));
        }

        return new PlateauContextIdentity(ContextId(source), Layer, "grid:" + gridId + "|" + placement.Token);
    }

    /// <summary>The revision of a written file: its exact bytes, which already hold the plan, geometry and frame.</summary>
    public static string RevisionOf(byte[] dxfBytes) => RevisionOf(dxfBytes, 0);

    internal static string RevisionOf(byte[] dxfBytes, int offset)
    {
        if (dxfBytes is null) throw new ArgumentNullException(nameof(dxfBytes));
        using SHA256 sha = SHA256.Create();
        StringBuilder hex = new StringBuilder(64);
        foreach (byte b in sha.ComputeHash(dxfBytes, offset, dxfBytes.Length - offset))
        {
            hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        }

        return PlateauContextOwnership.ComputeRevision(ProcessingVersion, "dxf-sha256=" + hex);
    }

    /// <summary>
    /// The readable start of a grid's file names; each revision file adds its revision (see
    /// <see cref="PlateauLinkedDxfFiles.Promote"/>). The stamp never holds a path: the expected name follows from
    /// the stamped identity and revision.
    /// </summary>
    public static string FileStem(PlateauLinkedDxfSource source, string gridId, PlateauLinkedDxfPlacement placement)
    {
        string where = placement.IsViewSpecific
            ? "view " + PlateauContextOwnership.Sha256Hex(placement.ViewUniqueId!).Substring(0, 8)
            : "site";
        string stem = "PLATEAU " + ContextId(source) + " " + gridId + " " + where;
        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            stem = stem.Replace(invalid, '_');
        }

        return stem;
    }
}

/// <summary>
/// Chooses the folder that keeps a project's linked linework: next to a saved, local, non-workshared
/// project file, never in a temporary or cache folder. Everything else is refused with what to do.
/// </summary>
internal static class PlateauLinkedDxfDestination
{
    public const string FolderSuffix = "_PLATEAU";

    private static readonly string[] EvictableSegments = { "Temp", "CollaborationCache", "PacCache", "INetCache", "Temporary Internet Files" };

    public static string Resolve(string? projectPath, bool isModelInCloud, bool isWorkshared, string tempRoot)
    {
        if (isModelInCloud)
        {
            throw new PlateauLinkedDxfRefusedException(
                "This project is stored in the cloud, so there is no project folder to keep linked PLATEAU linework in. Linked 2D linework needs a project saved on this computer or a network drive.");
        }

        if (isWorkshared)
        {
            throw new PlateauLinkedDxfRefusedException(
                "Linked PLATEAU 2D linework is not available for workshared projects yet, because every team member would need the linked files. Use it in a non-workshared copy of the project.");
        }

        if (string.IsNullOrWhiteSpace(projectPath))
        {
            throw new PlateauLinkedDxfRefusedException(
                "Save the project first. Linked PLATEAU 2D linework is kept in a folder next to the project file.");
        }

        string full;
        try
        {
            full = Path.GetFullPath(projectPath!);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is System.Security.SecurityException)
        {
            throw new PlateauLinkedDxfRefusedException("The project path '" + projectPath + "' can't be used for linked PLATEAU linework. Save the project to a project folder first.");
        }

        string? directory = Path.GetDirectoryName(full);
        string name = Path.GetFileNameWithoutExtension(full);
        if (string.IsNullOrEmpty(directory) || string.IsNullOrWhiteSpace(name))
        {
            throw new PlateauLinkedDxfRefusedException("The project path '" + projectPath + "' has no folder for linked PLATEAU linework. Save the project to a project folder first.");
        }

        if (IsEvictable(directory!, tempRoot))
        {
            throw new PlateauLinkedDxfRefusedException(
                "The project is open from a temporary or cache folder (" + directory + "), where linked files can be removed without notice. Save the project to a project folder first.");
        }

        return Path.Combine(directory!, name + FolderSuffix);
    }

    internal static bool IsEvictable(string directory, string tempRoot)
    {
        string full = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.IsNullOrWhiteSpace(tempRoot))
        {
            string temp = Path.GetFullPath(tempRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(full, temp, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(temp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string[] segments = full.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(segment => EvictableSegments.Any(evictable => string.Equals(segment, evictable, StringComparison.OrdinalIgnoreCase)));
    }
}

/// <summary>A DXF written into the staging folder, not linked yet.</summary>
public sealed class PlateauLinkedDxfStagedFile
{
    internal PlateauLinkedDxfStagedFile(string path, string revision)
    {
        Path = path;
        Revision = revision;
    }

    public string Path { get; }

    public string Revision { get; }
}

/// <summary>One grid's linework, ready to be linked.</summary>
public sealed class PlateauLinkedDxfGrid
{
    /// <param name="isComplete">False when the grid's source was partial, for example a failed download. An
    /// incomplete grid may create a link but never replaces an earlier one.</param>
    public PlateauLinkedDxfGrid(string gridId, PlateauLinkedDxfStagedFile file, bool isComplete, int featureCount)
    {
        GridId = gridId ?? throw new ArgumentNullException(nameof(gridId));
        File = file ?? throw new ArgumentNullException(nameof(file));
        IsComplete = isComplete;
        FeatureCount = featureCount;
    }

    public string GridId { get; }

    public PlateauLinkedDxfStagedFile File { get; }

    public bool IsComplete { get; }

    public int FeatureCount { get; }
}

/// <summary>What the Revit side reports about one existing linked CAD instance.</summary>
internal sealed class PlateauLinkedDxfLinkState
{
    public PlateauLinkedDxfLinkState(bool isLinked, bool isLoaded, string? linkPath, bool placementMatches, int otherInstancesOfType)
    {
        IsLinked = isLinked;
        IsLoaded = isLoaded;
        LinkPath = linkPath;
        PlacementMatches = placementMatches;
        OtherInstancesOfType = otherInstancesOfType;
    }

    /// <summary>False for a CAD import embedded in the model.</summary>
    public bool IsLinked { get; }

    /// <summary>The linked file is loaded, so the model shows it.</summary>
    public bool IsLoaded { get; }

    public string? LinkPath { get; }

    /// <summary>Placed by the expected shared coordinates and, for a view-specific link, owned by the expected view.</summary>
    public bool PlacementMatches { get; }

    /// <summary>Other instances that show the same linked file, such as copies.</summary>
    public int OtherInstancesOfType { get; }
}

/// <summary>The Revit side of a linked linework refresh. Every id is an ElementId value.</summary>
internal interface IPlateauLinkedDxfHost
{
    /// <summary>The file frame of the document now.</summary>
    PlateauLinkedDxfFrame ReadFrame();

    /// <summary>
    /// The managed folder of the document now, after checking again that it may keep linked linework. Throws
    /// <see cref="PlateauLinkedDxfRefusedException"/> when it may not.
    /// </summary>
    string ResolveDirectory();

    /// <summary>Every CAD instance that carries a PLATEAU context stamp, with what protects it.</summary>
    IReadOnlyList<PlateauContextElementFacts> ReadStampedLinks();

    /// <summary>Unstamped CAD imports an earlier version embedded as a PLATEAU basemap.</summary>
    int CountLegacyBasemapImports();

    /// <summary>Null when the element is no CAD instance any more.</summary>
    PlateauLinkedDxfLinkState? ReadLinkState(long elementId, PlateauLinkedDxfPlacement expected);

    /// <summary>True when any CAD link in the model refers to <paramref name="path"/>, loaded or not.</summary>
    bool IsPathLinked(string path);

    /// <summary>True when the view exists and can hold a view-specific CAD link.</summary>
    bool CanHostViewLink(string viewUniqueId);

    void BeginGroup();

    /// <summary>False when Revit rolled the group back instead.</summary>
    bool AssimilateGroup();

    /// <summary>True when the group is rolled back, or was never started; false when Revit could not roll it back.</summary>
    bool RollBackGroup();

    void BeginTransaction();

    /// <summary>False when Revit rolled the transaction back instead of committing it.</summary>
    bool CommitTransaction();

    /// <summary>True when the transaction is rolled back, or was never started; false when Revit could not roll it back.</summary>
    bool RollBackTransaction();

    /// <summary>Links the file by shared coordinates, in the requested view for a view-specific placement.</summary>
    long CreateLink(string path, PlateauLinkedDxfPlacement placement);

    /// <summary>
    /// Loads <paramref name="path"/> into the link's existing link type, keeping the link type, the instance,
    /// their ids and view overrides. Throws on failure.
    /// </summary>
    void Reload(long elementId, string path);

    string ReadUniqueId(long elementId);

    /// <summary>Writes the stamp. Throws when it can't be written.</summary>
    void Stamp(long elementId, string ownerApplicationId, string linkKey);

    (string? Owner, string? Key) ReadStamp(long elementId);
}

internal enum PlateauLinkedDxfOutcome
{
    Created,
    Replaced,
    Unchanged,

    /// <summary>The earlier link was kept on purpose and the user was told why.</summary>
    Kept,

    /// <summary>The grid failed and was rolled back; any earlier link is untouched.</summary>
    Failed
}

internal sealed class PlateauLinkedDxfPartitionResult
{
    public PlateauLinkedDxfPartitionResult(string gridId, PlateauLinkedDxfOutcome outcome, long? elementId, string? path, int featureCount)
    {
        GridId = gridId;
        Outcome = outcome;
        ElementId = elementId;
        Path = path;
        FeatureCount = featureCount;
    }

    public string GridId { get; }

    public PlateauLinkedDxfOutcome Outcome { get; }

    public long? ElementId { get; }

    public string? Path { get; }

    public int FeatureCount { get; }
}

/// <summary>The outcome of one linked linework refresh.</summary>
public sealed class PlateauLinkedDxfSummary
{
    internal PlateauLinkedDxfSummary(string directory, IReadOnlyList<PlateauLinkedDxfPartitionResult> partitions, IReadOnlyList<string> warnings)
    {
        Directory = directory;
        Partitions = partitions;
        Warnings = warnings;
    }

    /// <summary>The folder that keeps the linked files.</summary>
    public string Directory { get; }

    internal IReadOnlyList<PlateauLinkedDxfPartitionResult> Partitions { get; }

    public IReadOnlyList<string> Warnings { get; }

    public int Created => Count(PlateauLinkedDxfOutcome.Created);

    public int Replaced => Count(PlateauLinkedDxfOutcome.Replaced);

    public int Unchanged => Count(PlateauLinkedDxfOutcome.Unchanged);

    public int Kept => Count(PlateauLinkedDxfOutcome.Kept);

    public int Failed => Count(PlateauLinkedDxfOutcome.Failed);

    /// <summary>Grids whose current linework is now linked: new, refreshed or already up to date.</summary>
    public int LinkedGrids => Created + Replaced + Unchanged;

    public int LinkedFeatures => Partitions
        .Where(p => p.Outcome == PlateauLinkedDxfOutcome.Created || p.Outcome == PlateauLinkedDxfOutcome.Replaced || p.Outcome == PlateauLinkedDxfOutcome.Unchanged)
        .Sum(p => p.FeatureCount);

    public string Describe()
        => string.Format(
            CultureInfo.InvariantCulture,
            "PLATEAU 2D linework is linked for {0} grid(s), with the files kept in {1}: {2} new, {3} refreshed, {4} already up to date, {5} kept unchanged, {6} failed.",
            LinkedGrids,
            Directory,
            Created,
            Replaced,
            Unchanged,
            Kept,
            Failed);

    private int Count(PlateauLinkedDxfOutcome outcome) => Partitions.Count(p => p.Outcome == outcome);
}

/// <summary>
/// Creates or refreshes persistent linked DXF linework, one link per source, grid and placement. Every revision
/// is a new file in the managed folder, and files already there are never overwritten, moved or deleted, so a
/// refresh the model does not keep (an undo, or closing without saving) still finds its earlier file. An unedited
/// link of a changed grid keeps its link type and instance and loads the new file, so view settings survive.
/// Copies, edited, moved, grouped or shared links, foreign links and user files are never changed. The
/// document's folder and frame are checked again right before and after every change. Each grid runs in its own
/// transaction; a failed grid is rolled back and its new file removed. A grid Revit cannot roll back stops the
/// whole run, so the group is never kept with a change nobody verified. Cancellation or a failure of the whole
/// group rolls back every grid and removes every new file, except files a change Revit could not roll back may
/// still link. Whatever could not be rolled back or removed is reported, and nothing is called rolled back or
/// unchanged unless it is.
/// </summary>
internal static class PlateauLinkedDxfRefresh
{
    public static PlateauLinkedDxfSummary Run(
        IPlateauLinkedDxfHost host,
        PlateauLinkedDxfFiles files,
        PlateauLinkedDxfSource source,
        PlateauLinkedDxfPlacement placement,
        PlateauLinkedDxfFrame writtenFrame,
        IReadOnlyList<PlateauLinkedDxfGrid> grids,
        CancellationToken ct,
        Func<bool>? tryCommit = null)
    {
        if (host is null) throw new ArgumentNullException(nameof(host));
        if (files is null) throw new ArgumentNullException(nameof(files));
        if (grids is null) throw new ArgumentNullException(nameof(grids));

        // A cancellation that arrived while the job waited for the Revit thread stops here, before any write.
        ct.ThrowIfCancellationRequested();

        List<string> warnings = new List<string>();
        List<(PlateauLinkedDxfGrid Grid, PlateauContextIdentity Identity)> plans = grids
            .Select(grid => (grid, PlateauLinkedDxfPartition.Identity(source, grid.GridId, placement)))
            .ToList();
        if (plans.Select(p => p.Item2).Distinct().Count() != plans.Count)
        {
            throw new ArgumentException("Each grid may be linked only once per import.", nameof(grids));
        }

        EnsureDocument(host, files, writtenFrame);
        if (placement.IsViewSpecific && !host.CanHostViewLink(placement.ViewUniqueId!))
        {
            throw new PlateauLinkedDxfRefusedException("The requested view no longer exists or can't show a view-specific CAD link, so nothing was linked.");
        }

        IReadOnlyList<PlateauContextElementFacts> stamped = host.ReadStampedLinks();
        ReportUnreadable(stamped, warnings);
        int legacy = host.CountLegacyBasemapImports();
        if (legacy > 0)
        {
            warnings.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Kept {0} earlier embedded PLATEAU 2D basemap import(s). They carry no ownership stamp, so delete them yourself if the linked linework replaces them.",
                legacy));
        }

        GridRun run = new GridRun(host, files, placement, writtenFrame, warnings, ct);
        List<PlateauLinkedDxfPartitionResult> results = new List<PlateauLinkedDxfPartitionResult>(plans.Count);
        host.BeginGroup();
        try
        {
            foreach ((PlateauLinkedDxfGrid grid, PlateauContextIdentity identity) in plans)
            {
                ct.ThrowIfCancellationRequested();
                results.Add(run.One(grid, identity, PlateauLinkedDxfPartition.FileStem(source, grid.GridId, placement), stamped));
            }

            ct.ThrowIfCancellationRequested();
            if (results.Count > 0 && results.All(r => r.Outcome == PlateauLinkedDxfOutcome.Failed))
            {
                throw new AbandonedException("None of the PLATEAU grids could be linked", string.Join(" ", warnings));
            }

            if (tryCommit?.Invoke() == false) throw new OperationCanceledException(ct);
            if (!host.AssimilateGroup())
            {
                throw new AbandonedException("Revit rolled back the linked PLATEAU linework", null);
            }
        }
        catch (Exception ex)
        {
            Exception? reported = Abandon(host, files, run.Problems, ex, ct.IsCancellationRequested);
            if (reported is null)
            {
                throw;
            }

            throw reported;
        }

        files.Commit();
        warnings.AddRange(run.Problems);
        warnings.AddRange(files.Problems);
        return new PlateauLinkedDxfSummary(files.Directory, results, warnings);
    }

    /// <summary>
    /// Rolls back the group and every new file. Returns the exception to report instead of <paramref name="ex"/>,
    /// or null to rethrow it because everything was put back. A cancelled run is always reported as cancelled.
    /// </summary>
    private static Exception? Abandon(IPlateauLinkedDxfHost host, PlateauLinkedDxfFiles files, List<string> problems, Exception ex, bool cancellationRequested)
    {
        bool modelRolledBack;
        string? why = null;
        try
        {
            modelRolledBack = host.RollBackGroup();
        }
        catch (Exception rollbackError)
        {
            modelRolledBack = false;
            why = rollbackError.Message.TrimEnd('.');
        }

        if (modelRolledBack)
        {
            files.RollBack();
        }
        else
        {
            // The model may still link the new files, so they stay.
            files.Commit();
            problems.Add("Revit could not roll back the linked PLATEAU linework" + (why is null ? string.Empty : " (" + why + ")")
                + ", so the model may still link files from this import. They were kept in " + files.Directory + ".");
        }

        problems.AddRange(files.Problems);
        bool cancelled = ex is OperationCanceledException || cancellationRequested;
        if (cancelled)
        {
            if (problems.Count > 0)
            {
                return new InvalidOperationException("The import was cancelled, but not everything could be put back: " + string.Join(" ", problems), ex);
            }

            return ex is OperationCanceledException ? null : new OperationCanceledException("The import was cancelled, so nothing was changed.", ex);
        }

        if (ex is AbandonedException abandoned)
        {
            return new InvalidOperationException(
                abandoned.Reason
                + (problems.Count == 0 ? ", so nothing was changed." : ", and not everything could be put back: " + string.Join(" ", problems))
                + (string.IsNullOrEmpty(abandoned.Detail) ? string.Empty : " " + abandoned.Detail));
        }

        if (problems.Count == 0)
        {
            return null;
        }

        return new InvalidOperationException(ex.Message.TrimEnd('.') + ", but not everything could be put back: " + string.Join(" ", problems), ex);
    }

    /// <summary>
    /// Checks that the document still keeps its linked linework in the folder this run writes to, may still
    /// keep it there, and still has the frame the files were written in.
    /// </summary>
    private static void EnsureDocument(IPlateauLinkedDxfHost host, PlateauLinkedDxfFiles files, PlateauLinkedDxfFrame writtenFrame)
    {
        string resolved = host.ResolveDirectory();
        if (!files.IsDirectory(resolved))
        {
            throw new PlateauLinkedDxfRefusedException(
                "The project's folder for linked PLATEAU linework is now " + resolved + ", not " + files.Directory
                + " that this import was prepared for, for example because the project was saved under another name. The import stopped; import again.");
        }

        if (!host.ReadFrame().Equals(writtenFrame))
        {
            throw new PlateauLinkedDxfRefusedException("The project's shared coordinates changed since the linework was prepared, so the import stopped. Import again.");
        }
    }

    private static void ReportUnreadable(IReadOnlyList<PlateauContextElementFacts> stamped, ICollection<string> warnings)
    {
        List<long> unreadable = stamped
            .Where(facts => PlateauContextOwnership.Classify(facts.StampOwner, facts.StampKey, facts.UniqueId).Kind == PlateauContextClaimKind.Unreadable)
            .Select(facts => facts.ElementId)
            .ToList();
        if (unreadable.Count > 0)
        {
            warnings.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Kept {0} CAD link(s) ({1}) whose PLATEAU ownership stamp is unreadable or from an unsupported version.",
                unreadable.Count,
                PlateauContextOwnership.FormatIds(unreadable)));
        }
    }

    /// <summary>A run that stops on purpose; the message says whether everything was put back.</summary>
    private sealed class AbandonedException : Exception
    {
        public AbandonedException(string reason, string? detail)
            : base(reason)
        {
            Reason = reason;
            Detail = detail;
        }

        public string Reason { get; }

        public string? Detail { get; }
    }

    /// <summary>The grids of one run and what could not be put back.</summary>
    private sealed class GridRun
    {
        private readonly IPlateauLinkedDxfHost host;
        private readonly PlateauLinkedDxfFiles files;
        private readonly PlateauLinkedDxfPlacement placement;
        private readonly PlateauLinkedDxfFrame frame;
        private readonly ICollection<string> warnings;
        private readonly CancellationToken ct;

        public GridRun(IPlateauLinkedDxfHost host, PlateauLinkedDxfFiles files, PlateauLinkedDxfPlacement placement, PlateauLinkedDxfFrame frame, ICollection<string> warnings, CancellationToken ct)
        {
            this.host = host;
            this.files = files;
            this.placement = placement;
            this.frame = frame;
            this.warnings = warnings;
            this.ct = ct;
        }

        /// <summary>Grid changes Revit could not roll back during a run that stopped.</summary>
        public List<string> Problems { get; } = new List<string>();

        public PlateauLinkedDxfPartitionResult One(PlateauLinkedDxfGrid grid, PlateauContextIdentity identity, string stem, IReadOnlyList<PlateauContextElementFacts> stamped)
        {
            string label = "Grid " + grid.GridId + ": ";
            List<string> editReasons = new List<string>();
            string? drawingRevision = null;
            PlateauContextRefreshDecision decision = PlateauContextOwnership.Decide(
                identity,
                grid.File.Revision,
                stamped.Where(facts => ClaimsIdentity(facts, identity)),
                (facts, key) => IsUnedited(facts, key, stem, editReasons, out drawingRevision));
            foreach (string notice in decision.Notices)
            {
                warnings.Add(label + notice);
            }

            switch (decision.Action)
            {
                // A prior refresh may have added a comment to avoid a reserved filename.
                // Only compare the payload after verifying the stamped file and the live link.
                case PlateauContextRefreshAction.Replace when drawingRevision == grid.File.Revision:
                case PlateauContextRefreshAction.Reuse:
                    files.Discard(grid.File);
                    return new PlateauLinkedDxfPartitionResult(grid.GridId, PlateauLinkedDxfOutcome.Unchanged, decision.ExistingElementId, null, grid.FeatureCount);

                case PlateauContextRefreshAction.Refuse:
                    files.Discard(grid.File);
                    warnings.Add(label + decision.Refusal + (editReasons.Count > 0 ? " Found: " + string.Join("; ", editReasons) + "." : string.Empty));
                    return new PlateauLinkedDxfPartitionResult(grid.GridId, PlateauLinkedDxfOutcome.Kept, decision.ExistingElementId, null, grid.FeatureCount);

                case PlateauContextRefreshAction.Replace when !grid.IsComplete:
                    files.Discard(grid.File);
                    warnings.Add(label + "kept the earlier linked linework because this grid's source data was incomplete this time. Import again when the data is complete.");
                    return new PlateauLinkedDxfPartitionResult(grid.GridId, PlateauLinkedDxfOutcome.Kept, decision.ExistingElementId, null, grid.FeatureCount);

                case PlateauContextRefreshAction.Replace:
                    return Change(grid, identity, stem, label, decision.ExistingElementId!.Value);

                default:
                    return Change(grid, identity, stem, label, null);
            }
        }

        /// <summary>
        /// Writes the grid's new revision file and links it: into the existing link's type when
        /// <paramref name="existing"/> is set, else as a new link.
        /// </summary>
        private PlateauLinkedDxfPartitionResult Change(PlateauLinkedDxfGrid grid, PlateauContextIdentity identity, string stem, string label, long? existing)
        {
            ct.ThrowIfCancellationRequested();
            EnsureDocument(host, files, frame);
            string? path = null;
            host.BeginTransaction();
            try
            {
                var file = files.ForRefresh(grid.File, stem);
                path = files.Promote(file, stem, host.IsPathLinked);
                long id;
                if (existing.HasValue)
                {
                    id = existing.Value;
                    host.Reload(id, path);
                }
                else
                {
                    id = host.CreateLink(path, placement);
                }

                ConfirmLink(id, path, file.Revision);
                ConfirmStamp(id, identity, file.Revision);
                if (!host.CommitTransaction())
                {
                    throw new InvalidOperationException(existing.HasValue ? "Revit rolled back the reload" : "Revit rolled back the new link");
                }

                return new PlateauLinkedDxfPartitionResult(grid.GridId, existing.HasValue ? PlateauLinkedDxfOutcome.Replaced : PlateauLinkedDxfOutcome.Created, id, path, grid.FeatureCount);
            }
            catch (Exception ex)
            {
                if (!RollBackGrid(grid, path))
                {
                    // The model may hold a change nobody verified, so the whole group must go, never be kept.
                    Problems.Add(label + (existing.HasValue ? "the refresh" : "the new link") + " failed (" + ex.Message.TrimEnd('.')
                        + ") and Revit could not roll back this change, so check this grid's link"
                        + (path is null ? "." : "; its new file " + path + " was kept, because the model may still link it."));
                    if (ex is OperationCanceledException || ex is PlateauLinkedDxfRefusedException)
                    {
                        throw;
                    }

                    throw new AbandonedException("Revit could not roll back a failed PLATEAU grid, so the import stopped", null);
                }

                if (ex is OperationCanceledException || ex is PlateauLinkedDxfRefusedException)
                {
                    throw;
                }

                warnings.Add(existing.HasValue
                    ? label + "kept the earlier linked linework and its file, because the refresh failed: " + ex.Message.TrimEnd('.') + "."
                    : label + "nothing was linked, because " + ex.Message.TrimEnd('.') + ".");
                return new PlateauLinkedDxfPartitionResult(grid.GridId, PlateauLinkedDxfOutcome.Failed, existing, null, grid.FeatureCount);
            }
        }

        /// <summary>Rolls back the grid's transaction and removes its new file, or keeps the file when Revit could not.</summary>
        private bool RollBackGrid(PlateauLinkedDxfGrid grid, string? path)
        {
            bool rolledBack;
            try
            {
                rolledBack = host.RollBackTransaction();
            }
            catch (Exception)
            {
                rolledBack = false;
            }

            if (path is null)
            {
                files.Discard(grid.File);
            }
            else if (rolledBack)
            {
                files.Undo(path);
            }
            else
            {
                files.Keep(path);
            }

            return rolledBack;
        }

        /// <summary>The link now shows exactly the new file, loaded, where the import places it, in this document.</summary>
        private void ConfirmLink(long id, string path, string revision)
        {
            PlateauLinkedDxfLinkState? state = host.ReadLinkState(id, placement);
            if (state is null || !state.IsLinked)
            {
                throw new InvalidOperationException("Revit did not keep a linked CAD instance");
            }

            if (!files.SamePath(state.LinkPath, path))
            {
                throw new InvalidOperationException("Revit linked " + (state.LinkPath ?? "no file") + " instead of " + path);
            }

            if (!state.IsLoaded)
            {
                throw new InvalidOperationException("Revit did not load " + path);
            }

            if (!state.PlacementMatches)
            {
                throw new InvalidOperationException("Revit did not place the link by the project's shared coordinates" + (placement.IsViewSpecific ? " in the requested view" : string.Empty));
            }

            if (state.OtherInstancesOfType > 0)
            {
                throw new InvalidOperationException("Revit attached the link to the link type of another CAD instance");
            }

            if (!string.Equals(files.TryReadRevision(path), revision, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("the file " + path + " changed while it was linked");
            }

            EnsureDocument(host, files, frame);
        }

        private void ConfirmStamp(long elementId, PlateauContextIdentity identity, string revision)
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
                throw new InvalidOperationException("the link's ownership stamp could not be confirmed");
            }
        }

        /// <summary>
        /// Unedited means: still a loaded linked CAD instance of the file the import wrote for the stamped revision
        /// of this grid and placement, in the managed folder, still holding exactly those bytes, and placed where
        /// the import placed it. Any other file, even with the same bytes, is the user's, and an unloaded link, or
        /// one whose status can't be read, is not current.
        /// </summary>
        private bool IsUnedited(PlateauContextElementFacts facts, PlateauContextLinkKey key, string stem, ICollection<string> reasons, out string? drawingRevision)
        {
            drawingRevision = null;
            PlateauLinkedDxfLinkState? state = host.ReadLinkState(facts.ElementId, placement);
            if (state is null || !state.IsLinked)
            {
                reasons.Add("it is no longer a linked DXF");
                return false;
            }

            if (!state.IsLoaded)
            {
                reasons.Add("it is unloaded, or Revit can't tell whether it is loaded");
                return false;
            }

            if (state.LinkPath is null || !files.IsManagedFile(state.LinkPath))
            {
                reasons.Add("it links a file outside " + files.Directory + (state.LinkPath is null ? string.Empty : " (" + state.LinkPath + ")"));
                return false;
            }

            if (!files.IsRevisionFile(state.LinkPath, stem, key.Revision))
            {
                reasons.Add("it links " + state.LinkPath + ", which is not the file the import wrote for this grid");
                return false;
            }

            if (!state.PlacementMatches)
            {
                reasons.Add("it was moved, or the project's shared coordinates changed since it was linked");
                return false;
            }

            string? revision = files.TryReadRevision(state.LinkPath, out drawingRevision);
            if (revision is null)
            {
                reasons.Add("its linked file " + state.LinkPath + " is missing or unreadable");
                return false;
            }

            if (!string.Equals(revision, key.Revision, StringComparison.Ordinal))
            {
                reasons.Add("its linked file " + state.LinkPath + " was changed outside the import");
                return false;
            }

            return true;
        }

        private static bool ClaimsIdentity(PlateauContextElementFacts facts, PlateauContextIdentity identity)
        {
            PlateauContextClaim claim = PlateauContextOwnership.Classify(facts.StampOwner, facts.StampKey, facts.UniqueId);
            return claim.Key is not null && claim.Key.Identity.Equals(identity);
        }
    }
}
