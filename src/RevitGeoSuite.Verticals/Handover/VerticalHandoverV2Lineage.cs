using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitGeoSuite.Verticals.Handover;

/// <summary>
/// The outbound sequence of Revit's <c>kanizu.vertical-circulation</c> v2 documents for one model at one
/// destination: <c>seq</c> grows by one per changed handover and <c>parent_handover_id</c> names the
/// previous one. An unchanged export reuses the previous document byte for byte, so content-based
/// deduplication of the package still sees no change.
/// </summary>
public static class VerticalHandoverV2Lineage
{
    /// <summary>
    /// Why <paramref name="document"/> cannot stand as a Revit handover, or null when it can: schema,
    /// source, seq, frame, scope, unique and ordered keys, every facet hash and the handover id are
    /// recomputed and checked.
    /// </summary>
    public static string? Verify(VerticalHandoverV2Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        if (!string.Equals(document.Schema, VerticalCirculationHandoverV2Exporter.SchemaName, StringComparison.Ordinal)
            || document.SchemaVersion != VerticalCirculationHandoverV2Exporter.SchemaVersionNumber)
        {
            return $"schema is '{document.Schema}' v{document.SchemaVersion}, not '{VerticalCirculationHandoverV2Exporter.SchemaName}' v{VerticalCirculationHandoverV2Exporter.SchemaVersionNumber}";
        }

        if (!string.Equals(document.Source, VerticalCirculationHandoverV2Exporter.SourceRevit, StringComparison.Ordinal))
        {
            return $"source is '{document.Source}', not '{VerticalCirculationHandoverV2Exporter.SourceRevit}'";
        }

        if (document.Seq == 0)
        {
            return "seq is 0";
        }

        if (document.Frame is null || !string.Equals(document.Frame.Kind, "grid", StringComparison.Ordinal) || document.Frame.Epsg == 0)
        {
            return "frame is not a projected grid with an EPSG code";
        }

        List<VerticalHandoverV2Element> elements = document.Elements ?? new List<VerticalHandoverV2Element>();
        List<string> suppressed = document.Suppressed ?? new List<string>();
        for (int i = 1; i < suppressed.Count; i++)
        {
            if (string.CompareOrdinal(suppressed[i - 1], suppressed[i]) >= 0)
            {
                return "suppressed keys are not sorted and distinct";
            }
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        var suppressedKeys = new HashSet<string>(suppressed, StringComparer.Ordinal);
        for (int i = 0; i < elements.Count; i++)
        {
            VerticalHandoverV2Element? element = elements[i];
            if (element?.Sync?.Facets?.Geometry is null || string.IsNullOrEmpty(element.Kind))
            {
                return $"element {i} has no kind, sync or geometry";
            }

            string key = element.Sync.Key ?? string.Empty;
            if (!key.StartsWith(element.Kind + ":", StringComparison.Ordinal))
            {
                return $"element key '{key}' does not belong to kind '{element.Kind}'";
            }

            if (!keys.Add(key))
            {
                return $"key '{key}' appears more than once";
            }

            if (suppressedKeys.Contains(key))
            {
                return $"key '{key}' is both present and suppressed";
            }

            if (i > 0 && CompareElements(elements[i - 1], element) >= 0)
            {
                return $"element '{key}' is out of canonical order";
            }

            string? facetProblem = VerifyFacetHashes(element.Sync);
            if (facetProblem != null)
            {
                return $"element '{key}': {facetProblem}";
            }
        }

        List<string> observedKinds = elements.Select(e => e.Kind).Distinct(StringComparer.Ordinal).ToList();
        List<string> kinds = document.Scope?.Kinds ?? new List<string>();
        for (int i = 1; i < kinds.Count; i++)
        {
            if (string.CompareOrdinal(kinds[i - 1], kinds[i]) >= 0)
            {
                return "scope.kinds are not sorted and distinct";
            }
        }

        if (observedKinds.Any(kind => !kinds.Contains(kind, StringComparer.Ordinal)))
        {
            return "scope.kinds leave out a kind the document contains";
        }

        string expectedId = CanonicalFacetHasher.ComputeHandoverId(
            document.Schema,
            document.Model ?? string.Empty,
            document.Seq,
            document.Frame.Epsg,
            elements,
            suppressed);
        return string.Equals(expectedId, document.HandoverId, StringComparison.Ordinal)
            ? null
            : $"handover_id is '{document.HandoverId}' but its content hashes to '{expectedId}'";
    }

    /// <summary>
    /// The document to publish after <paramref name="predecessor"/>, the last handover this model
    /// published at the destination, or the first one when there is none. Returns
    /// <paramref name="predecessor"/> itself when <paramref name="draft"/> says the same thing.
    /// </summary>
    /// <exception cref="InvalidDataException">The predecessor is of another model, or its seq cannot grow.</exception>
    public static VerticalHandoverV2Document Sequence(VerticalHandoverV2Document draft, VerticalHandoverV2Document? predecessor)
    {
        if (draft is null)
        {
            throw new ArgumentNullException(nameof(draft));
        }

        if (predecessor is null)
        {
            return WithLineage(draft, 1, parentHandoverId: null);
        }

        if (!string.Equals(draft.Model, predecessor.Model, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"the previous handover is of model '{predecessor.Model}', not '{draft.Model}'");
        }

        VerticalHandoverV2Document unchanged = WithLineage(draft, predecessor.Seq, predecessor.ParentHandoverId);
        if (string.Equals(
            VerticalCirculationHandoverV2Exporter.Serialize(unchanged),
            VerticalCirculationHandoverV2Exporter.Serialize(predecessor),
            StringComparison.Ordinal))
        {
            return predecessor;
        }

        if (predecessor.Seq == ulong.MaxValue)
        {
            throw new InvalidDataException("the previous handover's seq cannot be increased");
        }

        return WithLineage(draft, predecessor.Seq + 1, predecessor.HandoverId);
    }

    /// <summary>
    /// Rewrites the verified document at <paramref name="documentPath"/> so it follows the verified
    /// document at <paramref name="predecessorPath"/>, or starts a sequence when that is null.
    /// </summary>
    /// <exception cref="InvalidDataException">Either document cannot be verified or they cannot be chained.</exception>
    public static void Resequence(string documentPath, string? predecessorPath)
    {
        VerticalHandoverV2Document draft = ReadVerified(documentPath, out string raw);
        VerticalHandoverV2Document? predecessor = predecessorPath is null ? null : ReadVerified(predecessorPath, out _);
        string json = VerticalCirculationHandoverV2Exporter.Serialize(Sequence(draft, predecessor));
        if (!string.Equals(json, raw, StringComparison.Ordinal))
        {
            VerticalCirculationHandoverV2Exporter.WriteTextAtomically(documentPath, json);
        }
    }

    /// <summary>The verified document at <paramref name="path"/> and its exact text.</summary>
    /// <exception cref="InvalidDataException">The file cannot be read as a verified Revit handover.</exception>
    public static VerticalHandoverV2Document ReadVerified(string path, out string text)
    {
        try
        {
            text = File.ReadAllText(path);
            VerticalHandoverV2Document document = VerticalCirculationHandoverV2Exporter.Deserialize(text);
            string? problem = Verify(document);
            if (problem != null)
            {
                throw new InvalidDataException($"'{path}' cannot be verified: {problem}");
            }

            return document;
        }
        catch (Exception ex) when (ex is JsonException || ex is ArgumentException || ex is InvalidCastException || ex is OverflowException)
        {
            throw new InvalidDataException($"'{path}' is not a readable vertical-circulation v2 document: {ex.Message}", ex);
        }
    }

    private static VerticalHandoverV2Document WithLineage(VerticalHandoverV2Document draft, ulong seq, string? parentHandoverId)
    {
        return new VerticalHandoverV2Document
        {
            Schema = draft.Schema,
            SchemaVersion = draft.SchemaVersion,
            Source = draft.Source,
            StationName = draft.StationName,
            Model = draft.Model,
            HandoverId = CanonicalFacetHasher.ComputeHandoverId(draft.Schema, draft.Model, seq, draft.Frame.Epsg, draft.Elements, draft.Suppressed),
            ParentHandoverId = parentHandoverId,
            Seq = seq,
            Scope = draft.Scope,
            Frame = draft.Frame,
            Suppressed = draft.Suppressed,
            Elements = draft.Elements,
        };
    }

    private static int CompareElements(VerticalHandoverV2Element a, VerticalHandoverV2Element b)
    {
        int cmp = CanonicalFacetHasher.CompareUtf8Ordinal(a.Kind, b.Kind);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = CanonicalFacetHasher.CompareUtf8Ordinal(a.Sync.Key, b.Sync.Key);
        return cmp != 0 ? cmp : CanonicalFacetHasher.CompareUtf8Ordinal(a.Id, b.Id);
    }

    private static string? VerifyFacetHashes(VerticalHandoverV2Sync sync)
    {
        var expected = new SortedDictionary<string, string>(StringComparer.Ordinal);
        try
        {
            expected["geometry"] = CanonicalFacetHasher.HashFacet(sync.Facets.Geometry);
            AddHash(expected, "type", sync.Facets.Type);
            AddHash(expected, "attrs", sync.Facets.Attrs);
            AddHash(expected, "rails", sync.Facets.Rails);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is NotSupportedException)
        {
            return $"a facet cannot be hashed ({ex.Message})";
        }

        IDictionary<string, string> actual = sync.Hashes ?? new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (actual.Count != expected.Count)
        {
            return $"hashes name {string.Join(",", actual.Keys)} but the facets are {string.Join(",", expected.Keys)}";
        }

        foreach (KeyValuePair<string, string> pair in expected)
        {
            if (!actual.TryGetValue(pair.Key, out string? value) || !string.Equals(value, pair.Value, StringComparison.Ordinal))
            {
                return $"the {pair.Key} hash does not match its facet";
            }
        }

        return null;
    }

    private static void AddHash(IDictionary<string, string> hashes, string name, JObject? facet)
    {
        if (facet != null)
        {
            hashes[name] = CanonicalFacetHasher.HashFacet(facet);
        }
    }
}


/// <summary>
/// The exact standalone <c>vertical_circulation.v2.json</c> published for one export, captured while
/// holding the destination's publication lock so downstream packaging copies the same bytes instead of
/// rereading the public output file after the lock is released.
/// </summary>
public sealed class VerticalHandoverV2PublishedSidecar
{
    public VerticalHandoverV2PublishedSidecar(string path, string json, VerticalHandoverV2Document document)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Sidecar path is required.", nameof(path));
        }

        Path = path;
        Json = json ?? throw new ArgumentNullException(nameof(json));
        Document = document ?? throw new ArgumentNullException(nameof(document));
    }

    /// <summary>Full path of the published public sidecar file.</summary>
    public string Path { get; }

    /// <summary>Exact UTF-8 JSON text published under the destination's lock.</summary>
    public string Json { get; }

    /// <summary>Verified published document (with its committed seq, parent and handover id).</summary>
    public VerticalHandoverV2Document Document { get; }
}

/// <summary>
/// A prepared standalone <c>vertical_circulation.v2.json</c> publication or withdrawal waiting for its
/// export to commit. Preparing it touches neither the public file nor the destination's lineage store, so
/// an export that cancels or fails before commit leaves both untouched.
/// </summary>
public sealed class VerticalHandoverV2StandalonePlan
{
    internal VerticalHandoverV2StandalonePlan(string sidecarPath, VerticalHandoverV2Document? draft)
    {
        if (string.IsNullOrWhiteSpace(sidecarPath))
        {
            throw new ArgumentException("Sidecar path is required.", nameof(sidecarPath));
        }

        SidecarPath = sidecarPath;
        Draft = draft;
    }

    /// <summary>Target public path for <c>vertical_circulation.v2.json</c>.</summary>
    public string SidecarPath { get; }

    /// <summary>
    /// Partial-scope seq-1 draft to sequence and publish at commit, or null when the committed export carries
    /// no vertical-circulation review data and should withdraw any owned stale sidecar at commit.
    /// </summary>
    public VerticalHandoverV2Document? Draft { get; }

    /// <summary>A plan for a committed export that carries no vertical-circulation review data.</summary>
    public static VerticalHandoverV2StandalonePlan Empty(string sidecarPath) => new(sidecarPath, draft: null);
}

/// <summary>
/// Writes <c>vertical_circulation.v2.json</c> beside a floor-plan export. The file states partial scope
/// (the kinds it holds) and continues the sequence this folder last published for the same model, which
/// the folder's <see cref="VerticalHandoverV2LineageStore"/> keeps across failed, skipped and other
/// models' exports. A file there is replaced or removed only when this folder's lineage shows it
/// published that file; anything else is left untouched, and the export then carries no review data.
/// </summary>
public static class VerticalHandoverV2SidecarWriter
{
    /// <summary>How long withdrawing a sidecar after a failed or cancelled export waits for another writer.</summary>
    private static readonly TimeSpan WithdrawWait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Writes the first-of-sequence draft a package publisher chains to its destination's lineage, into a
    /// staging folder this export owns. Nothing is read from or recorded in the folder.
    /// </summary>
    /// <returns>The path written, or null when there is nothing to publish.</returns>
    public static string? WriteDraft(
        string sidecarPath,
        VerticalHandoverV2Options options,
        ICollection<string> warnings,
        IReadOnlyList<VerticalHandoverStairInput>? stairs = null,
        IReadOnlyList<VerticalHandoverEscalatorInput>? escalators = null,
        IReadOnlyList<VerticalHandoverShaftInput>? shafts = null)
    {
        VerticalHandoverV2Document? draft = BuildDraft(sidecarPath, options, warnings, stairs, escalators, shafts);
        if (draft is null)
        {
            return null;
        }

        try
        {
            VerticalCirculationHandoverV2Exporter.WriteTextAtomically(
                sidecarPath,
                VerticalCirculationHandoverV2Exporter.Serialize(VerticalHandoverV2Lineage.Sequence(draft, predecessor: null)));
            return sidecarPath;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            warnings.Add($"Did not write {Path.GetFileName(sidecarPath)}: {ex.Message}. This export carries no vertical-circulation review data.");
            return null;
        }
    }

    /// <summary>
    /// Builds a standalone handover plan in memory without touching the destination folder, lock or lineage
    /// store. Call <see cref="PublishStandalone(VerticalHandoverV2StandalonePlan, ICollection{string}, CancellationToken)"/>
    /// only once the enclosing export commits.
    /// </summary>
    public static VerticalHandoverV2StandalonePlan PrepareStandalone(
        string sidecarPath,
        VerticalHandoverV2Options options,
        ICollection<string> warnings,
        IReadOnlyList<VerticalHandoverStairInput>? stairs = null,
        IReadOnlyList<VerticalHandoverEscalatorInput>? escalators = null,
        IReadOnlyList<VerticalHandoverShaftInput>? shafts = null)
    {
        if (string.IsNullOrWhiteSpace(sidecarPath))
        {
            throw new ArgumentException("Sidecar path is required.", nameof(sidecarPath));
        }

        VerticalHandoverV2Document? draft = BuildDraft(sidecarPath, options, warnings, stairs, escalators, shafts);
        return new VerticalHandoverV2StandalonePlan(sidecarPath, draft);
    }

    /// <summary>
    /// Publishes or withdraws <paramref name="plan"/> under the destination folder's lock, returning the exact
    /// JSON text published while the lock was held (or null when nothing is published). Cancellation before
    /// publication throws <see cref="OperationCanceledException"/> without clearing or mutating anything this
    /// attempt did not publish.
    /// </summary>
    public static VerticalHandoverV2PublishedSidecar? PublishStandalone(
        VerticalHandoverV2StandalonePlan plan,
        ICollection<string> warnings,
        CancellationToken cancellationToken = default)
    {
        if (plan is null)
        {
            throw new ArgumentNullException(nameof(plan));
        }

        if (warnings is null)
        {
            throw new ArgumentNullException(nameof(warnings));
        }

        cancellationToken.ThrowIfCancellationRequested();

        string sidecarPath = plan.SidecarPath;
        VerticalHandoverV2Document? draft = plan.Draft;
        if (draft is null && !File.Exists(sidecarPath))
        {
            return null;
        }

        string fileName = Path.GetFileName(sidecarPath);
        VerticalHandoverV2LineageStore store = StoreOf(sidecarPath);
        IDisposable held;
        try
        {
            held = store.Lock(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Never reacquire the lock to clear a sidecar this cancelled attempt did not publish;
            // doing so would delete another writer's or an earlier export's committed handover.
            throw;
        }
        catch (IOException ex)
        {
            warnings.Add($"Did not write {fileName}: {ex.Message} Any {fileName} already in the folder was left as it was and is not part of this export.");
            return null;
        }

        using (held)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                Claim claim = ClaimPublished(store, sidecarPath);
                if (draft is null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    WithdrawClaimed(sidecarPath, claim, warnings);
                    return null;
                }

                VerticalHandoverV2Record record = store.Read(draft.Model);
                if (record.State == VerticalHandoverV2RecordState.Invalid)
                {
                    warnings.Add($"Did not write {fileName}: {record.Reason}.");
                    cancellationToken.ThrowIfCancellationRequested();
                    WithdrawClaimed(sidecarPath, claim, warnings);
                    return null;
                }

                if (claim.State == ClaimState.Foreign)
                {
                    warnings.Add(ForeignWarning(sidecarPath, claim.Reason!, written: false));
                    return null;
                }

                VerticalHandoverV2Document sequenced = VerticalHandoverV2Lineage.Sequence(draft, record.Document);
                string json = VerticalCirculationHandoverV2Exporter.Serialize(sequenced);
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.Equals(json, claim.Text, StringComparison.Ordinal))
                {
                    VerticalCirculationHandoverV2Exporter.WriteTextAtomically(sidecarPath, json);
                }

                // Published first, recorded second: a crash in between leaves a file that extends the record by
                // exactly one, which the next export recognises as its own (see ClaimPublished).
                store.Write(json);
                return new VerticalHandoverV2PublishedSidecar(sidecarPath, json, sequenced);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
            {
                warnings.Add($"Did not write {fileName}: {ex.Message}. This export carries no vertical-circulation review data.");
                WithdrawClaimed(sidecarPath, SafeClaim(store, sidecarPath), warnings);
                return null;
            }
        }
    }

    /// <returns>The path written (or left unchanged because nothing changed), or null when nothing is published.</returns>
    public static string? WriteStandalone(
        string sidecarPath,
        VerticalHandoverV2Options options,
        ICollection<string> warnings,
        IReadOnlyList<VerticalHandoverStairInput>? stairs = null,
        IReadOnlyList<VerticalHandoverEscalatorInput>? escalators = null,
        IReadOnlyList<VerticalHandoverShaftInput>? shafts = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        VerticalHandoverV2StandalonePlan plan = PrepareStandalone(sidecarPath, options, warnings, stairs, escalators, shafts);
        return PublishStandalone(plan, warnings, cancellationToken)?.Path;
    }

    /// <summary>
    /// Takes <c>vertical_circulation.v2.json</c> out of a folder whose export failed, was cancelled or
    /// published no review data, when this folder's lineage shows it published that file. The lineage
    /// itself is kept, so the next export continues the sequence. Anything else is left untouched with a
    /// warning. Never throws for I/O problems.
    /// </summary>
    public static void Withdraw(string sidecarPath, ICollection<string> warnings)
    {
        if (!File.Exists(sidecarPath))
        {
            return;
        }

        VerticalHandoverV2LineageStore store = StoreOf(sidecarPath);
        try
        {
            using (store.Lock(CancellationToken.None, WithdrawWait))
            {
                WithdrawClaimed(sidecarPath, SafeClaim(store, sidecarPath), warnings);
            }
        }
        catch (IOException ex)
        {
            warnings.Add(
                $"Could not check whether '{sidecarPath}' belongs to this export ({ex.Message}); it was left untouched and is not part of this export.");
        }
    }

    private enum ClaimState
    {
        Absent,
        Owned,
        Foreign,
    }

    private sealed class Claim
    {
        public Claim(ClaimState state, string? text = null, string? reason = null)
        {
            State = state;
            Text = text;
            Reason = reason;
        }

        public ClaimState State { get; }

        public string? Text { get; }

        public string? Reason { get; }
    }

    private static VerticalHandoverV2LineageStore StoreOf(string sidecarPath) =>
        VerticalHandoverV2LineageStore.At(Path.GetDirectoryName(Path.GetFullPath(sidecarPath))!);

    /// <summary>
    /// Whether this folder published the file at <paramref name="sidecarPath"/>: it is the last handover the
    /// store recorded for its model, or it extends that record by exactly one (a publication interrupted
    /// before it was recorded), or it is a verified handover of a model the store has no record of (written
    /// before the store existed). The last two are recorded, so their lineage survives the file. The caller
    /// holds the store's lock.
    /// </summary>
    private static Claim ClaimPublished(VerticalHandoverV2LineageStore store, string sidecarPath)
    {
        if (!File.Exists(sidecarPath))
        {
            return new Claim(ClaimState.Absent);
        }

        VerticalHandoverV2Document published;
        string text;
        try
        {
            published = VerticalHandoverV2Lineage.ReadVerified(sidecarPath, out text);
        }
        catch (InvalidDataException ex)
        {
            return new Claim(ClaimState.Foreign, reason: ex.Message);
        }

        VerticalHandoverV2Record record = store.Read(published.Model);
        switch (record.State)
        {
            case VerticalHandoverV2RecordState.None:
                store.Write(text);
                return new Claim(ClaimState.Owned, text);
            case VerticalHandoverV2RecordState.Invalid:
                return new Claim(ClaimState.Foreign, reason: record.Reason);
        }

        VerticalHandoverV2Document last = record.Document!;
        if (string.Equals(record.Text, text, StringComparison.Ordinal))
        {
            return new Claim(ClaimState.Owned, text);
        }

        if (last.Seq < ulong.MaxValue && published.Seq == last.Seq + 1
            && string.Equals(published.ParentHandoverId, last.HandoverId, StringComparison.Ordinal))
        {
            store.Write(text);
            return new Claim(ClaimState.Owned, text);
        }

        return new Claim(
            ClaimState.Foreign,
            reason: $"it is seq {published.Seq} ('{published.HandoverId}') of model '{published.Model}', but the last handover this folder published " +
                    $"for that model is seq {last.Seq} ('{last.HandoverId}')");
    }

    private static Claim SafeClaim(VerticalHandoverV2LineageStore store, string sidecarPath)
    {
        try
        {
            return ClaimPublished(store, sidecarPath);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
        {
            return new Claim(ClaimState.Foreign, reason: ex.Message);
        }
    }

    private static void WithdrawClaimed(string sidecarPath, Claim claim, ICollection<string> warnings)
    {
        switch (claim.State)
        {
            case ClaimState.Owned:
                try
                {
                    File.Delete(sidecarPath);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    warnings.Add($"Could not remove the earlier {Path.GetFileName(sidecarPath)} at '{sidecarPath}': {ex.Message}. Delete it before sharing this folder.");
                }

                break;
            case ClaimState.Foreign:
                warnings.Add(ForeignWarning(sidecarPath, claim.Reason!, written: true));
                break;
        }
    }

    private static string ForeignWarning(string sidecarPath, string reason, bool written) =>
        $"'{sidecarPath}' was not written by this folder's exports ({reason}). It was left untouched and is not part of this export" +
        (written ? "." : "; this export carries no vertical-circulation review data. Move or delete that file, then export again.");

    /// <summary>The partial-scope draft (seq 1) of this export, or null with a warning when there is none to publish.</summary>
    private static VerticalHandoverV2Document? BuildDraft(
        string sidecarPath,
        VerticalHandoverV2Options options,
        ICollection<string> warnings,
        IReadOnlyList<VerticalHandoverStairInput>? stairs,
        IReadOnlyList<VerticalHandoverEscalatorInput>? escalators,
        IReadOnlyList<VerticalHandoverShaftInput>? shafts)
    {
        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }

        if (warnings is null)
        {
            throw new ArgumentNullException(nameof(warnings));
        }

        string fileName = Path.GetFileName(sidecarPath);
        string model = options.Model?.Trim() ?? string.Empty;
        if (model.Length == 0)
        {
            warnings.Add(
                $"Did not write {fileName}: the model has no model id, so Kanizu could not tell which model the vertical circulation belongs to. " +
                "Georeference the model and save it to give it a model id, then export again.");
            return null;
        }

        try
        {
            VerticalHandoverV2Document draft = VerticalCirculationHandoverV2Exporter.Build(
                new VerticalHandoverV2Options
                {
                    Epsg = options.Epsg,
                    StationName = options.StationName,
                    Model = model,
                    Seq = 1,
                    Complete = false,
                    RevitFrame = options.RevitFrame,
                    SuppressedKeys = options.SuppressedKeys,
                    CoordinateDecimals = options.CoordinateDecimals,
                    PointTransform = options.PointTransform,
                },
                stairs,
                escalators,
                shafts);
            return draft.Elements.Count == 0 ? null : draft;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add($"Did not write {fileName}: {ex.Message}. This export carries no vertical-circulation review data.");
            return null;
        }
    }
}
