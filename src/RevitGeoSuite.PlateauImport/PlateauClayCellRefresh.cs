using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitGeoSuite.PlateauImport;

/// <summary>What Revit reports about an existing DirectShape, read back after regeneration.</summary>
internal sealed class PlateauClayShapeFacts
{
    public PlateauClayShapeFacts(
        string? applicationId,
        string? applicationDataId,
        int solids,
        PlateauClayBounds bounds,
        double volume,
        IReadOnlyList<IReadOnlyList<PlateauClayTriangle>>? surfaces,
        string? comments = null,
        string? mark = null,
        IReadOnlyList<PlateauGroundParameter>? parameters = null,
        IReadOnlyList<IReadOnlyList<PlateauClayFace>>? faces = null)
    {
        ApplicationId = applicationId;
        ApplicationDataId = applicationDataId;
        Solids = solids;
        Bounds = bounds;
        Volume = volume;
        Surfaces = surfaces;
        Comments = comments;
        Mark = mark;
        Parameters = parameters ?? Array.Empty<PlateauGroundParameter>();
        Faces = faces;
    }

    public string? ApplicationId { get; }

    public string? ApplicationDataId { get; }

    public int Solids { get; }

    public PlateauClayBounds Bounds { get; }

    public double Volume { get; }

    /// <summary>
    /// The closed, outward-wound surface of each solid as Revit triangulates it. Null when a face can't be read
    /// as planar triangles; such a shape can't be proven unedited.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<PlateauClayTriangle>>? Surfaces { get; }

    /// <summary>
    /// Each solid's faces with their boundary loops, as Revit reads them back; <see cref="PlateauClayDigest"/>
    /// identifies the shape from them. Null when they can't be read; such a shape can't be proven unedited.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<PlateauClayFace>>? Faces { get; }

    /// <summary>The import never writes Comments or Mark, so any value is the user's.</summary>
    public string? Comments { get; }

    public string? Mark { get; }

    /// <summary>Project and shared instance parameters, compared with a new cell's before a cell is retired.</summary>
    public IReadOnlyList<PlateauGroundParameter> Parameters { get; }
}

/// <summary>
/// The Revit side of a clay cell refresh. Every id is an ElementId value. The Revit adapter is
/// <see cref="PlateauClayCellImporter"/>; tests drive <see cref="PlateauClayCellRefresh"/> with a fake.
/// </summary>
internal interface IPlateauClayCellHost
{
    /// <summary>Every DirectShape that carries a PLATEAU context stamp, with what protects it.</summary>
    IReadOnlyList<PlateauContextElementFacts> ReadStampedShapes();

    /// <summary>Null when the element is no DirectShape any more or its geometry can't be read.</summary>
    PlateauClayShapeFacts? ReadShape(long elementId);

    /// <summary>The model extent of everything the element shows, of any geometry kind; null when Revit reports none.</summary>
    PlateauClayBounds? ReadExtent(long elementId);

    /// <summary>Tiles and feature kinds that hold per-feature imports of the earlier lifecycle.</summary>
    IReadOnlyCollection<(string TileId, PlateauFeatureType Type)> ReadPerFeatureScopes();

    void BeginGroup();

    /// <summary>False when Revit rolled the group back instead.</summary>
    bool AssimilateGroup();

    /// <summary>True when the group is rolled back, or was never started.</summary>
    bool RollBackGroup();

    void BeginTransaction(string name);

    /// <summary>False when Revit rolled the transaction back instead of committing it.</summary>
    bool CommitTransaction();

    /// <summary>True when the transaction is rolled back, or was never started.</summary>
    bool RollBackTransaction();

    /// <summary>
    /// Creates one DirectShape with one extrusion per member, the layer's material and category, and
    /// <paramref name="manifestJson"/> as its member identity. Throws when any member can't be built.
    /// </summary>
    long CreateShape(PlateauClayCell cell, string manifestJson);

    /// <summary>Replaces the member identity of a shape this run created. Throws when it can't be written.</summary>
    void WriteManifest(long elementId, string manifestJson);

    string ReadUniqueId(long elementId);

    /// <summary>Writes the stamp. Throws when it can't be written.</summary>
    void Stamp(long elementId, string ownerApplicationId, string linkKey);

    (string? Owner, string? Key) ReadStamp(long elementId);

    /// <summary>What would stop a later import from retiring the element: pins, groups, paint, dependents.</summary>
    IReadOnlyList<string> ReadProtections(long elementId);

    /// <summary>Deletes the element and returns every id Revit removed.</summary>
    IReadOnlyCollection<long> Delete(long elementId);

    /// <summary>
    /// Imports these scopes with the per-feature lifecycle, inside the open group. Throws when nothing could be
    /// imported; returns the number of elements created.
    /// </summary>
    (int Imported, PlateauReplacementLedger Ledger) ImportPerFeature(IReadOnlyList<PlateauClayScope> scopes, ICollection<string> warnings);

    /// <summary>Records the import state inside the open group. Throws when it can't.</summary>
    void RecordState(PlateauClayRunResult result);
}

internal enum PlateauClayScopeOutcome
{
    /// <summary>Every cell already matched and was left untouched.</summary>
    Unchanged,

    /// <summary>Cells were created, replaced or removed.</summary>
    Refreshed,

    /// <summary>Kept on purpose: incomplete, edited, protected, ambiguous or mixed. The user was told why.</summary>
    Kept,

    /// <summary>Revit failed while building; the scope was rolled back and earlier cells are untouched.</summary>
    Failed,

    /// <summary>Handed to the per-feature lifecycle.</summary>
    PerFeature,

    /// <summary>At least one per-feature replacement failed or was rolled back.</summary>
    PerFeatureIncomplete,

    /// <summary>Nothing could be built from the source, and the model held no cells there. The user was told why.</summary>
    Empty
}

internal sealed class PlateauClayScopeResult
{
    public PlateauClayScopeResult(PlateauClayScope scope, PlateauClayScopeOutcome outcome, int created, int replaced, int retired, int reused)
    {
        Scope = scope;
        Outcome = outcome;
        Created = created;
        Replaced = replaced;
        Retired = retired;
        Reused = reused;
    }

    public PlateauClayScope Scope { get; }

    public PlateauClayScopeOutcome Outcome { get; }

    public int Created { get; }

    public int Replaced { get; }

    public int Retired { get; }

    public int Reused { get; }
}

internal sealed class PlateauClayRunResult
{
    public PlateauClayRunResult(IReadOnlyList<PlateauClayScopeResult> scopes, int perFeatureImported, bool changed)
    {
        Scopes = scopes;
        PerFeatureImported = perFeatureImported;
        Changed = changed;
    }

    public IReadOnlyList<PlateauClayScopeResult> Scopes { get; }

    public int PerFeatureImported { get; }

    /// <summary>False when the model was not touched and no undo step was added.</summary>
    public bool Changed { get; }

    public int Created => Scopes.Sum(s => s.Created);

    public int Replaced => Scopes.Sum(s => s.Replaced);

    public int Retired => Scopes.Sum(s => s.Retired);

    public int Reused => Scopes.Sum(s => s.Reused);

    /// <summary>
    /// Tiles whose every planned layer now stands as the complete source describes it: refreshed, already up to
    /// date or handed to the per-feature lifecycle, from a complete scope. A tile with a kept, failed, empty or
    /// incomplete layer, such as one with a collapsed or skipped feature, is not among them.
    /// </summary>
    public IReadOnlyList<string> ImportedTileIds => Scopes
        .GroupBy(s => s.Scope.TileId, StringComparer.Ordinal)
        .Where(tile => tile.All(s => s.Scope.IsComplete
            && (s.Outcome == PlateauClayScopeOutcome.Refreshed
                || s.Outcome == PlateauClayScopeOutcome.Unchanged
                || s.Outcome == PlateauClayScopeOutcome.PerFeature)))
        .Select(tile => tile.Key)
        .OrderBy(id => id, StringComparer.Ordinal)
        .ToList();
}

/// <summary>
/// Refreshes lightweight PLATEAU context as clay cells. Per tile and feature kind (a scope) it either changes
/// every cell or none: a complete, unchanged scope is left alone; a changed one stages each new cell, checks its
/// stamp and its geometry, and only then retires the earlier owned cells it replaces. Incomplete, edited,
/// protected, ambiguous and mixed scopes keep what the model has. Scopes that still hold per-feature imports
/// keep the per-feature lifecycle. A run that changes nothing adds no undo step.
/// </summary>
internal static class PlateauClayCellRefresh
{
    /// <summary>How far a cell's extent may differ from its manifest, in feet (about 3 mm).</summary>
    internal const double BoundsToleranceFeet = 0.01d;

    /// <summary>Relative volume tolerance between the manifest and Revit's solids.</summary>
    internal const double VolumeTolerance = 1e-4d;

    /// <summary>How far each fingerprint moment may differ from the manifest, relative to the cell's volume.</summary>
    internal const double MomentTolerance = 1e-7d;

    public static PlateauClayRunResult Run(IPlateauClayCellHost host, PlateauClayCellPlan plan, ICollection<string> warnings, CancellationToken ct = default, Func<bool>? tryCommit = null)
    {
        if (host is null) throw new ArgumentNullException(nameof(host));
        if (plan is null) throw new ArgumentNullException(nameof(plan));
        if (warnings is null) throw new ArgumentNullException(nameof(warnings));

        foreach (string warning in plan.Warnings)
        {
            warnings.Add(warning);
        }

        Owned owned = Owned.Read(host, warnings);
        HashSet<(string, PlateauFeatureType)> perFeature = new HashSet<(string, PlateauFeatureType)>(host.ReadPerFeatureScopes());

        List<PlateauClayScopeResult> results = new List<PlateauClayScopeResult>();
        List<PlateauClayScope> perFeatureScopes = new List<PlateauClayScope>();
        List<ScopeWork> work = new List<ScopeWork>();
        foreach (PlateauClayScope scope in plan.Scopes)
        {
            IReadOnlyList<long> unsupported = owned.Unknown.Blocking(scope.TileId, scope.FeatureType, scope.SourceShapes);
            if (unsupported.Count > 0)
            {
                warnings.Add($"Kept the {scope.Label} unchanged: element(s) {PlateauContextOwnership.FormatIds(unsupported)} carry a PLATEAU ownership stamp this version can't read and name this layer or may overlap it, so new cells could stack on top of them. Delete them, or import with the version that made them.");
                results.Add(Kept(scope));
                continue;
            }

            IReadOnlyList<PlateauContextElementFacts> existing = owned.In(scope);

            // A layer whose every feature was skipped has nothing to hand over; it is kept or reported empty below.
            if ((perFeature.Contains((scope.TileId, scope.FeatureType)) || scope.PerFeatureOnly) && scope.SourceShapes.Count > 0)
            {
                if (existing.Count > 0)
                {
                    warnings.Add($"Kept the {scope.Label}: the model holds both clay cells and separately imported features there, so neither was changed. Delete one of them and import again.");
                    results.Add(Kept(scope));
                }
                else
                {
                    perFeatureScopes.Add(scope);
                }

                continue;
            }

            ScopeWork? planned = PlanScope(host, scope, existing, owned, warnings);
            if (planned is null)
            {
                results.Add(Kept(scope));
            }
            else if (planned.IsUnchanged && planned.Reused == 0)
            {
                results.Add(new PlateauClayScopeResult(scope, PlateauClayScopeOutcome.Empty, 0, 0, 0, 0));
            }
            else if (planned.IsUnchanged)
            {
                results.Add(new PlateauClayScopeResult(scope, PlateauClayScopeOutcome.Unchanged, 0, 0, 0, planned.Reused));
            }
            else
            {
                work.Add(planned);
            }
        }

        if (work.Count == 0 && perFeatureScopes.Count == 0)
        {
            // Up to date only where cells already match; a run that only kept or built nothing did not import.
            if (!results.Any(r => r.Outcome == PlateauClayScopeOutcome.Unchanged))
            {
                throw new InvalidOperationException("Nothing was imported, and the model was not modified. " + string.Join(" ", warnings));
            }

            return new PlateauClayRunResult(results, 0, changed: false);
        }

        host.BeginGroup();
        try
        {
            foreach (ScopeWork scope in work)
            {
                ct.ThrowIfCancellationRequested();
                results.Add(Apply(host, scope, warnings, ct));
            }

            int perFeatureImported = 0;
            if (perFeatureScopes.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var imported = host.ImportPerFeature(perFeatureScopes, warnings);
                perFeatureImported = imported.Imported;
                foreach (PlateauClayScope scope in perFeatureScopes)
                {
                    bool complete = scope.IsComplete && scope.SourceShapes.Count > 0
                        && imported.Ledger.IsPartitionComplete(PlateauContextImporter.PartitionOf(scope.SourceShapes[0]));
                    var outcome = complete ? PlateauClayScopeOutcome.PerFeature : PlateauClayScopeOutcome.PerFeatureIncomplete;
                    results.Add(new PlateauClayScopeResult(scope, outcome, 0, 0, 0, 0));
                }
            }

            if (perFeatureImported == 0 && !results.Any(r => r.Outcome == PlateauClayScopeOutcome.Refreshed))
            {
                throw new InvalidOperationException("No PLATEAU context could be refreshed safely, so the earlier geometry was kept. " + string.Join(" ", warnings));
            }

            ct.ThrowIfCancellationRequested();
            PlateauClayRunResult result = new PlateauClayRunResult(results, perFeatureImported, changed: true);
            host.RecordState(result);

            // Recording the state takes time on a large model; a cancel that arrived meanwhile still rolls back.
            ct.ThrowIfCancellationRequested();
            if (tryCommit?.Invoke() == false) throw new OperationCanceledException(ct);
            if (!host.AssimilateGroup())
            {
                throw new InvalidOperationException("Revit rolled back the PLATEAU import, so nothing was changed.");
            }

            return result;
        }
        catch
        {
            if (!host.RollBackGroup())
            {
                warnings.Add("Revit could not roll back the PLATEAU import. Check the model and use Undo if needed.");
            }

            throw;
        }
    }

    /// <summary>
    /// The plan without the scopes that hold clay cells, for an import that uses the per-feature lifecycle.
    /// Those scopes keep their cells and get a warning, so per-feature shapes never stack on top of them. The same
    /// holds for scopes that an element with an unreadable stamp names or may overlap, as in a lightweight import.
    /// </summary>
    public static ContextImportPlan WithoutCellScopes(
        ContextImportPlan plan,
        IEnumerable<PlateauContextElementFacts> stamped,
        Func<long, PlateauClayBounds?> readExtent,
        ICollection<string> warnings)
    {
        if (plan is null) throw new ArgumentNullException(nameof(plan));
        if (stamped is null) throw new ArgumentNullException(nameof(stamped));
        if (readExtent is null) throw new ArgumentNullException(nameof(readExtent));
        if (warnings is null) throw new ArgumentNullException(nameof(warnings));

        List<PlateauContextElementFacts> facts = stamped.ToList();
        HashSet<(string, PlateauFeatureType)> cellScopes = new HashSet<(string, PlateauFeatureType)>();
        foreach (PlateauContextElementFacts element in facts)
        {
            PlateauContextClaim claim = PlateauContextOwnership.Classify(element.StampOwner, element.StampKey, element.UniqueId);
            if (claim.Kind == PlateauContextClaimKind.Original
                && TryCellScopeOf(claim.Key!.Identity.ContextId, claim.Key.Identity.Layer, claim.Key.Identity.Partition, out (string, PlateauFeatureType) scope))
            {
                cellScopes.Add(scope);
            }
        }

        PlateauClayUnknownStamps unknown = PlateauClayUnknownStamps.Read(facts, readExtent);
        List<(string TileId, PlateauFeatureType Type)> requested = plan.Shapes
            .Select(s => (s.TileId, s.FeatureType))
            .Concat(plan.SkippedFeatures)
            .Distinct()
            .OrderBy(s => s.Item1, StringComparer.Ordinal).ThenBy(s => s.Item2)
            .ToList();
        List<(string TileId, PlateauFeatureType Type)> blocked = new List<(string, PlateauFeatureType)>();
        foreach ((string tileId, PlateauFeatureType type) in requested)
        {
            IReadOnlyList<long> unsupported = unknown.Blocking(tileId, type, plan.Shapes.Where(s => s.TileId == tileId && s.FeatureType == type).ToList());
            if (unsupported.Count > 0)
            {
                warnings.Add($"Imported nothing for the {type.GetPluralDisplayName().ToLowerInvariant()} in tile {tileId}: element(s) {PlateauContextOwnership.FormatIds(unsupported)} carry a PLATEAU ownership stamp this version can't read and name this layer or may overlap it, so new geometry could stack on top of them. Delete them, or import with the version that made them.");
                blocked.Add((tileId, type));
            }
            else if (cellScopes.Contains((tileId, type)))
            {
                warnings.Add($"Kept the clay cells of {type.GetPluralDisplayName().ToLowerInvariant()} in tile {tileId} and imported nothing there, so the two kinds of geometry don't overlap. Delete the clay cells to import these features separately, or import them as lightweight context.");
                blocked.Add((tileId, type));
            }
        }

        if (blocked.Count == 0)
        {
            return plan;
        }

        HashSet<(string, PlateauFeatureType)> blockedSet = new HashSet<(string, PlateauFeatureType)>(blocked);
        return new ContextImportPlan
        {
            SourceFolderPath = plan.SourceFolderPath,
            ReferenceContext = plan.ReferenceContext,
            GeometryImportMode = plan.GeometryImportMode,
            SourceModels = plan.SourceModels,
            SelectedFeatureTypes = plan.SelectedFeatureTypes,
            SelectedTileIds = plan.SelectedTileIds,
            Shapes = plan.Shapes.Where(s => !blockedSet.Contains((s.TileId, s.FeatureType))).ToList(),
            WarningMessages = plan.WarningMessages,
            IncompleteScan = plan.IncompleteScan,
            SkippedFeatures = plan.SkippedFeatures.Where(s => !blockedSet.Contains((s.TileId, s.Type))).ToList(),
            SourceFeatureCount = plan.SourceFeatureCount,
            PreparedSurfaceCount = plan.PreparedSurfaceCount,
            PreparedTriangleCount = plan.PreparedTriangleCount
        };
    }

    /// <summary>
    /// True only when the shape still is exactly what the import created: our application id, a current manifest
    /// for <paramref name="revision"/>, Revit's solids matching the plan (<see cref="MatchesPlan"/>), and the
    /// <see cref="PlateauClayDigest"/> of every solid's faces equal to the one recorded from the readback at
    /// creation. Settings the import never writes are checked by <see cref="UserEdits"/>.
    /// </summary>
    internal static bool IsUnedited(PlateauClayShapeFacts? shape, string revision)
    {
        if (shape is null
            || !string.Equals(shape.ApplicationId, PlateauContextOwnership.OwnerApplicationId, StringComparison.Ordinal)
            || !PlateauClayManifest.TryParse(shape.ApplicationDataId, out PlateauClayManifest? manifest)
            || !string.Equals(manifest!.Revision, revision, StringComparison.Ordinal))
        {
            return false;
        }

        return MatchesPlan(shape, manifest)
            && string.Equals(PlateauClayDigest.Of(shape.Faces), manifest.Digest, StringComparison.Ordinal);
    }

    /// <summary>
    /// Revit's solid count, extent, volume and fingerprint of its triangulated solids agree with what the plan
    /// gave for the cell. Sums like these can't prove identity; the digest does that.
    /// </summary>
    internal static bool MatchesPlan(PlateauClayShapeFacts shape, PlateauClayManifest manifest)
    {
        return shape.Solids == manifest.Solids
            && shape.Faces is not null
            && shape.Faces.Count == manifest.Solids
            && shape.Surfaces is not null
            && shape.Surfaces.Count == manifest.Solids
            && shape.Bounds.IsNear(manifest.Bounds, BoundsToleranceFeet)
            && Math.Abs(shape.Volume - manifest.Volume) <= Math.Max(1e-6d, Math.Abs(manifest.Volume) * VolumeTolerance)
            && PlateauClayFingerprint.Matches(
                manifest.Moments,
                PlateauClayFingerprint.Of(shape.Surfaces, (manifest.Bounds.MinX, manifest.Bounds.MinY, manifest.Bounds.MinZ)),
                manifest.Volume,
                MomentTolerance);
    }

    /// <summary>Instance settings the import never writes, so a value there is the user's. Each blocks retiring the cell.</summary>
    internal static IReadOnlyList<string> UserEdits(PlateauClayShapeFacts? shape)
    {
        List<string> edits = new List<string>();
        if (!string.IsNullOrEmpty(shape?.Comments)) edits.Add("its Comments were changed");
        if (!string.IsNullOrEmpty(shape?.Mark)) edits.Add("its Mark was set");
        return edits;
    }

    /// <summary>
    /// The previous cell's project and shared parameter values that <paramref name="candidate"/>, a new cell of
    /// the same layer, doesn't carry. With no candidate every value is the user's. Unreadable values count too.
    /// </summary>
    internal static IReadOnlyList<string> ParametersANewCellLacks(PlateauClayShapeFacts previous, PlateauClayShapeFacts? candidate)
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

            string? newValue = fresh.TryGetValue(parameter.Key, out PlateauGroundParameter? match) && match.Readable ? match.Value : null;
            if (!string.Equals(parameter.Value, newValue, StringComparison.Ordinal))
            {
                kept.Add("its " + parameter.Name + " parameter was " + (parameter.Value is null ? "cleared" : "set"));
            }
        }

        return kept;
    }

    /// <summary>The tile and feature kind of a clay cell identity; false for any other identity.</summary>
    internal static bool TryCellScopeOf(string? contextId, string? layer, string? partition, out (string TileId, PlateauFeatureType Type) scope)
    {
        scope = default;
        if (!string.Equals(contextId, PlateauClayGrid.ContextId, StringComparison.Ordinal)
            || !PlateauClayGrid.TryFeatureTypeOf(layer, out PlateauFeatureType type)
            || !PlateauClayGrid.TryParsePartition(partition, out string tileId, out _))
        {
            return false;
        }

        scope = (tileId, type);
        return true;
    }

    /// <summary>
    /// The clay scope an unreadable or unsupported stamp still names, read leniently: any JSON object whose
    /// <c>contextId</c>, <c>layer</c> and <c>partition</c> name a clay cell. Such an element is never refreshed,
    /// but no new cell may stack on it.
    /// </summary>
    internal static bool TryCellScopeOfUnsupported(string? stampKey, out (string TileId, PlateauFeatureType Type) scope)
    {
        scope = default;
        if (string.IsNullOrWhiteSpace(stampKey))
        {
            return false;
        }

        try
        {
            return JToken.Parse(stampKey!) is JObject obj
                && TryCellScopeOf(Text(obj, "contextId"), Text(obj, "layer"), Text(obj, "partition"), out scope);
        }
        catch (JsonException)
        {
            return false;
        }

        static string? Text(JObject obj, string name) => obj.Property(name, StringComparison.Ordinal)?.Value is JValue { Type: JTokenType.String } value ? (string?)value : null;
    }

    // Decides one scope without touching the model. Null means keep it as it is.
    private static ScopeWork? PlanScope(
        IPlateauClayCellHost host,
        PlateauClayScope scope,
        IReadOnlyList<PlateauContextElementFacts> existing,
        Owned owned,
        ICollection<string> warnings)
    {
        if (!scope.IsComplete && existing.Count > 0)
        {
            warnings.Add($"Kept the earlier clay cells of the {scope.Label} because {string.Join("; ", scope.IncompleteReasons)}. Re-import when the source is complete to refresh them.");
            return null;
        }

        if (!scope.IsComplete && scope.Cells.Count == 0)
        {
            warnings.Add($"Imported nothing for the {scope.Label} because {string.Join("; ", scope.IncompleteReasons)}.");
            return new ScopeWork(scope);
        }

        if (!scope.IsComplete)
        {
            warnings.Add($"Imported the {scope.Label} although {string.Join("; ", scope.IncompleteReasons)}. A later import refreshes these cells only from a complete source.");
        }

        ScopeWork work = new ScopeWork(scope);
        List<string> refusals = new List<string>();
        HashSet<long> claimed = new HashSet<long>();
        foreach (PlateauClayCell cell in scope.Cells)
        {
            // Settings the import never writes are the user's: they keep an identical cell but block a replacement.
            PlateauContextRefreshDecision decision = PlateauContextOwnership.Decide(
                cell.Identity,
                cell.Revision,
                owned.ForIdentity(cell.Identity).Select(f => WithUserEdits(host, owned, f)).ToList(),
                (facts, key) => IsUnedited(host.ReadShape(facts.ElementId), key.Revision));
            foreach (string notice in decision.Notices)
            {
                warnings.Add(notice);
            }

            if (decision.ExistingElementId.HasValue)
            {
                claimed.Add(decision.ExistingElementId.Value);
            }

            switch (decision.Action)
            {
                case PlateauContextRefreshAction.Refuse:
                    refusals.Add(decision.Refusal!);
                    break;
                case PlateauContextRefreshAction.Reuse:
                    work.Reused++;
                    break;
                case PlateauContextRefreshAction.Create:
                    work.Build.Add((cell, null));
                    break;
                case PlateauContextRefreshAction.Replace:
                    work.Build.Add((cell, decision.ExistingElementId!.Value));
                    break;
            }
        }

        // Earlier cells with no planned counterpart: retired only when provably unedited and unprotected.
        foreach (PlateauContextElementFacts facts in existing.Where(f => !claimed.Contains(f.ElementId)))
        {
            PlateauContextLinkKey key = owned.KeyOf(facts.ElementId);
            if (owned.ForIdentity(key.Identity).Count(f => owned.IsOriginal(f.ElementId)) > 1)
            {
                refusals.Add(string.Format(CultureInfo.InvariantCulture, "elements {0} all claim to be the imported {1}", PlateauContextOwnership.FormatIds(owned.ForIdentity(key.Identity).Where(f => owned.IsOriginal(f.ElementId)).Select(f => f.ElementId)), key.Identity));
                continue;
            }

            PlateauClayShapeFacts? shape = host.ReadShape(facts.ElementId);
            List<string> reasons = new List<string>(facts.Protections.Concat(UserEdits(shape)));
            if (!IsUnedited(shape, key.Revision))
            {
                reasons.Insert(0, "it was changed after the import, or the change can't be ruled out");
            }

            if (reasons.Count > 0)
            {
                refusals.Add(string.Format(CultureInfo.InvariantCulture, "the imported {0} (element {1}) is no longer needed, but {2}", key.Identity, facts.ElementId, string.Join("; ", reasons)));
                continue;
            }

            work.Retire.Add(facts.ElementId);
        }

        if (refusals.Count > 0)
        {
            List<string> earlier = existing
                .Where(f => PlateauClayManifest.UnsupportedVersionOf(host.ReadShape(f.ElementId)?.ApplicationDataId) is long version && version < PlateauClayManifest.CurrentVersion)
                .Select(f => f.ElementId.ToString(CultureInfo.InvariantCulture))
                .ToList();
            if (earlier.Count > 0)
            {
                refusals.Add($"Element(s) {string.Join(", ", earlier)} were made by an earlier version that recorded too little to prove them unedited; delete them to refresh this layer.");
            }

            warnings.Add($"Kept every clay cell of the {scope.Label} unchanged: {string.Join(" ", refusals.Distinct())}");
            return null;
        }

        return work;
    }

    // Builds, verifies and swaps one scope in one transaction. Failures roll the scope back.
    private static PlateauClayScopeResult Apply(IPlateauClayCellHost host, ScopeWork work, ICollection<string> warnings, CancellationToken ct)
    {
        PlateauClayScope scope = work.Scope;
        host.BeginTransaction("Refresh PLATEAU " + scope.TileId + " " + scope.Layer);
        try
        {
            List<long> retiring = new List<long>(work.Retire);
            PlateauClayShapeFacts? candidate = null;
            foreach ((PlateauClayCell cell, long? previous) in work.Build.OrderBy(b => b.Cell.Identity.Partition, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                // The plan's manifest has no digest yet, so the shape can't count as unedited until it is recorded below.
                long created = host.CreateShape(cell, cell.Manifest.ToJson());
                ConfirmStamp(host, created, cell);
                PlateauClayShapeFacts? built = host.ReadShape(created);
                string? digest = built is null ? null : PlateauClayDigest.Of(built.Faces);
                if (built is null || digest is null || !MatchesPlan(built, cell.Manifest))
                {
                    throw new InvalidOperationException($"Revit built cell {cell.Identity.Partition} differently from the plan");
                }

                // Record the exact readback, then read it again: a later import compares its own readback with this.
                host.WriteManifest(created, cell.Manifest.WithDigest(digest).ToJson());
                PlateauClayShapeFacts? createdShape = host.ReadShape(created);
                if (!IsUnedited(createdShape, cell.Revision))
                {
                    throw new InvalidOperationException($"Revit did not read cell {cell.Identity.Partition} back the same way twice, so it could not be refreshed later");
                }

                // A cell a later import couldn't prove unedited or retire would be the only one left there.
                IReadOnlyList<string> guards = UserEdits(createdShape).Concat(host.ReadProtections(created)).ToList();
                if (guards.Count > 0)
                {
                    throw new InvalidOperationException($"the new cell {cell.Identity.Partition} could not be refreshed later because {string.Join("; ", guards)}");
                }

                candidate ??= createdShape;
                if (previous.HasValue)
                {
                    retiring.Add(previous.Value);
                }
            }

            // Only a new cell shows which parameter values are defaults; any other value is the user's and would be lost.
            foreach (long old in retiring)
            {
                PlateauClayShapeFacts? previousShape = host.ReadShape(old);
                IReadOnlyList<string> lost = previousShape is null
                    ? new[] { "it can't be read" }
                    : UserEdits(previousShape).Concat(ParametersANewCellLacks(previousShape, candidate)).ToList();
                if (lost.Count > 0)
                {
                    throw new InvalidOperationException($"the earlier cell (element {old}) holds values a new cell wouldn't keep ({string.Join("; ", lost)})");
                }
            }

            foreach (long old in retiring)
            {
                IReadOnlyCollection<long> deleted = host.Delete(old);
                IReadOnlyList<long> unexpected = PlateauContextOwnership.UnexpectedDeletions(new[] { old }, deleted);
                if (unexpected.Count > 0)
                {
                    throw new InvalidOperationException($"removing the earlier cell (element {old}) would also delete element(s) {PlateauContextOwnership.FormatIds(unexpected)}");
                }

                if (!deleted.Contains(old))
                {
                    throw new InvalidOperationException($"Revit did not delete the earlier cell (element {old})");
                }
            }

            if (!host.CommitTransaction())
            {
                throw new InvalidOperationException("Revit rolled the change back");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!host.RollBackTransaction())
            {
                throw new InvalidOperationException($"Revit could not roll back the {scope.Label}: {ex.Message}", ex);
            }

            warnings.Add($"Kept the earlier geometry of the {scope.Label} because {ex.Message}.");
            return new PlateauClayScopeResult(scope, PlateauClayScopeOutcome.Failed, 0, 0, 0, 0);
        }
        catch
        {
            host.RollBackTransaction();
            throw;
        }

        int replaced = work.Build.Count(b => b.Previous.HasValue);
        return new PlateauClayScopeResult(scope, PlateauClayScopeOutcome.Refreshed, work.Build.Count - replaced, replaced, work.Retire.Count, work.Reused);
    }

    private static void ConfirmStamp(IPlateauClayCellHost host, long elementId, PlateauClayCell cell)
    {
        string uniqueId = host.ReadUniqueId(elementId);
        PlateauContextLinkKey key = new PlateauContextLinkKey(uniqueId, cell.Identity, cell.Revision);
        host.Stamp(elementId, PlateauContextOwnership.OwnerApplicationId, key.ToJson());
        (string? owner, string? readKey) = host.ReadStamp(elementId);
        PlateauContextClaim claim = PlateauContextOwnership.Classify(owner, readKey, uniqueId);
        if (claim.Kind != PlateauContextClaimKind.Original
            || !claim.Key!.Identity.Equals(cell.Identity)
            || !string.Equals(claim.Key.Revision, cell.Revision, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"the ownership stamp of cell {cell.Identity.Partition} could not be confirmed");
        }
    }

    private static PlateauClayScopeResult Kept(PlateauClayScope scope) => new(scope, PlateauClayScopeOutcome.Kept, 0, 0, 0, 0);

    private static PlateauContextElementFacts WithUserEdits(IPlateauClayCellHost host, Owned owned, PlateauContextElementFacts facts)
    {
        if (!owned.IsOriginal(facts.ElementId))
        {
            return facts;
        }

        IReadOnlyList<string> edits = UserEdits(host.ReadShape(facts.ElementId));
        return edits.Count == 0
            ? facts
            : new PlateauContextElementFacts(facts.ElementId, facts.UniqueId, facts.StampOwner, facts.StampKey, facts.Protections.Concat(edits).ToArray());
    }

    private sealed class ScopeWork
    {
        public ScopeWork(PlateauClayScope scope)
        {
            Scope = scope;
        }

        public PlateauClayScope Scope { get; }

        public List<(PlateauClayCell Cell, long? Previous)> Build { get; } = new();

        public List<long> Retire { get; } = new();

        public int Reused { get; set; }

        public bool IsUnchanged => Build.Count == 0 && Retire.Count == 0;
    }

    // The stamped DirectShapes, read once and classified.
    private sealed class Owned
    {
        private readonly List<(PlateauContextElementFacts Facts, PlateauContextClaim Claim)> claims;

        private Owned(List<(PlateauContextElementFacts, PlateauContextClaim)> claims, PlateauClayUnknownStamps unknown)
        {
            this.claims = claims;
            Unknown = unknown;
        }

        /// <summary>Elements with an unreadable stamp, and what they may stand on.</summary>
        public PlateauClayUnknownStamps Unknown { get; }

        public static Owned Read(IPlateauClayCellHost host, ICollection<string> warnings)
        {
            List<PlateauContextElementFacts> stamped = host.ReadStampedShapes().ToList();
            List<(PlateauContextElementFacts, PlateauContextClaim)> claims = new();
            foreach (PlateauContextElementFacts facts in stamped)
            {
                PlateauContextClaim claim = PlateauContextOwnership.Classify(facts.StampOwner, facts.StampKey, facts.UniqueId);
                if (claim.Kind != PlateauContextClaimKind.Unowned && claim.Kind != PlateauContextClaimKind.Unreadable)
                {
                    claims.Add((facts, claim));
                }
            }

            PlateauClayUnknownStamps unknown = PlateauClayUnknownStamps.Read(stamped, host.ReadExtent);
            if (unknown.ElementIds.Count > 0)
            {
                warnings.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "Kept {0} element(s) ({1}) whose PLATEAU ownership stamp is unreadable or from an unsupported version.",
                    unknown.ElementIds.Count,
                    PlateauContextOwnership.FormatIds(unknown.ElementIds)));
            }

            return new Owned(claims, unknown);
        }

        /// <summary>Originals of the scope, any cell.</summary>
        public IReadOnlyList<PlateauContextElementFacts> In(PlateauClayScope scope)
            => claims.Where(c => c.Claim.Kind == PlateauContextClaimKind.Original && scope.Contains(c.Claim.Key!.Identity)).Select(c => c.Facts).ToList();

        /// <summary>Originals and copies that claim this identity.</summary>
        public IReadOnlyList<PlateauContextElementFacts> ForIdentity(PlateauContextIdentity identity)
            => claims.Where(c => c.Claim.Key!.Identity.Equals(identity)).Select(c => c.Facts).ToList();

        public bool IsOriginal(long elementId) => claims.Any(c => c.Facts.ElementId == elementId && c.Claim.Kind == PlateauContextClaimKind.Original);

        public PlateauContextLinkKey KeyOf(long elementId) => claims.First(c => c.Facts.ElementId == elementId).Claim.Key!;
    }
}

/// <summary>
/// Elements that carry our owner id but a stamp this version can't read: an unsupported version, a malformed or
/// over-long key. Nothing refreshes them, and no new geometry may stack on them. Where they stand is taken only
/// from what they still prove: a clay scope their key names, and the extent of their own geometry. One whose
/// geometry can't be read could stand anywhere, so it blocks every scope of its layer (or of every layer).
/// </summary>
internal sealed class PlateauClayUnknownStamps
{
    private readonly List<Entry> entries;

    private PlateauClayUnknownStamps(List<Entry> entries)
    {
        this.entries = entries;
    }

    public IReadOnlyList<long> ElementIds => entries.Select(e => e.ElementId).ToList();

    public static PlateauClayUnknownStamps Read(IEnumerable<PlateauContextElementFacts> stamped, Func<long, PlateauClayBounds?> readExtent)
    {
        List<Entry> entries = new List<Entry>();
        foreach (PlateauContextElementFacts facts in stamped)
        {
            if (PlateauContextOwnership.Classify(facts.StampOwner, facts.StampKey, facts.UniqueId).Kind != PlateauContextClaimKind.Unreadable)
            {
                continue;
            }

            (string TileId, PlateauFeatureType Type)? scope = PlateauClayCellRefresh.TryCellScopeOfUnsupported(facts.StampKey, out (string, PlateauFeatureType) named) ? named : null;
            PlateauFeatureType? layer = scope?.Type ?? LayerOf(facts.StampKey);
            PlateauClayBounds? extent = readExtent(facts.ElementId);
            entries.Add(new Entry(facts.ElementId, scope, layer, extent));
        }

        return new PlateauClayUnknownStamps(entries);
    }

    /// <summary>
    /// The elements that keep a tile layer from being imported: those that name it, those of its layer (or of no
    /// known layer) whose extent meets the plan extent of any of its <paramref name="shapes"/>, and those of its
    /// layer (or of no known layer) whose geometry can't be read.
    /// </summary>
    public IReadOnlyList<long> Blocking(string tileId, PlateauFeatureType type, IEnumerable<ContextShapePlan> shapes)
    {
        if (entries.Count == 0)
        {
            return Array.Empty<long>();
        }

        var footprints = shapes.Select(PlanBounds).ToList();
        return entries
            .Where(e => (e.Scope.HasValue && e.Scope.Value.TileId == tileId && e.Scope.Value.Type == type)
                || ((!e.Layer.HasValue || e.Layer.Value == type)
                    && (!e.Extent.HasValue || footprints.Any(f => !f.HasValue || Meets(e.Extent.Value, f.Value)))))
            .Select(e => e.ElementId)
            .ToList();
    }

    // Detailed geometry supplies triangles only. Accumulate the projected bounds in one
    // pass without allocating a second mesh. An absent or invalid extent cannot prove separation.
    private static (double MinX, double MinY, double MaxX, double MaxY)? PlanBounds(ContextShapePlan shape)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        void Include(double x, double y)
        {
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }

        foreach (var point in shape.FootprintPointsFeet)
        {
            Include(point.XFeet, point.YFeet);
        }

        foreach (ContextShapeTriangle triangle in shape.Triangles)
        {
            Include(triangle.A.XFeet, triangle.A.YFeet);
            Include(triangle.B.XFeet, triangle.B.YFeet);
            Include(triangle.C.XFeet, triangle.C.YFeet);
        }

        return minX >= double.MinValue && minY >= double.MinValue && maxX <= double.MaxValue && maxY <= double.MaxValue
            && minX <= maxX && minY <= maxY ? (minX, minY, maxX, maxY) : null;
    }

    // Closed intervals: touching counts, so a footprint on the edge of the element's extent is never missed.
    private static bool Meets(PlateauClayBounds extent, (double MinX, double MinY, double MaxX, double MaxY) footprint)
        => footprint.MinX <= extent.MaxX + PlateauClayCellRefresh.BoundsToleranceFeet
            && extent.MinX <= footprint.MaxX + PlateauClayCellRefresh.BoundsToleranceFeet
            && footprint.MinY <= extent.MaxY + PlateauClayCellRefresh.BoundsToleranceFeet
            && extent.MinY <= footprint.MaxY + PlateauClayCellRefresh.BoundsToleranceFeet;

    private static PlateauFeatureType? LayerOf(string? stampKey)
    {
        if (string.IsNullOrWhiteSpace(stampKey))
        {
            return null;
        }

        try
        {
            return JToken.Parse(stampKey!) is JObject obj
                && obj.Property("layer", StringComparison.Ordinal)?.Value is JValue { Type: JTokenType.String } value
                && PlateauClayGrid.TryFeatureTypeOf((string?)value, out PlateauFeatureType type)
                    ? type
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class Entry
    {
        public Entry(long elementId, (string TileId, PlateauFeatureType Type)? scope, PlateauFeatureType? layer, PlateauClayBounds? extent)
        {
            ElementId = elementId;
            Scope = scope;
            Layer = layer;
            Extent = extent;
        }

        public long ElementId { get; }

        public (string TileId, PlateauFeatureType Type)? Scope { get; }

        public PlateauFeatureType? Layer { get; }

        public PlateauClayBounds? Extent { get; }
    }
}
