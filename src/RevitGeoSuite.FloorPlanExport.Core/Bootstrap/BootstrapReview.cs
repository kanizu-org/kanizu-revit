using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Newtonsoft.Json;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.ShellImport;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>Why a bootstrap review can no longer be applied. Each maps to one stable wire code.</summary>
public enum BootstrapReviewFailure
{
    /// <summary>The project changed after the review (an edit, undo, redo, Save As, or an edited option).</summary>
    StaleReview,

    /// <summary>A different document is active, the reviewed one closed, or there is no project.</summary>
    DocumentChanged,

    /// <summary>The manifest, a referenced input, a linked file or an output destination changed on disk.</summary>
    SourceChanged,

    /// <summary>The plan was used, superseded, or dropped when the window closed, or it never existed.</summary>
    PlanExpired,
}

/// <summary>Stable machine-readable codes the web client branches on. Never rename.</summary>
public static class BootstrapReviewCodes
{
    public const string StaleReview = "BOOTSTRAP_REVIEW_STALE";
    public const string DocumentChanged = "BOOTSTRAP_DOCUMENT_CHANGED";
    public const string SourceChanged = "BOOTSTRAP_SOURCE_CHANGED";
    public const string PlanExpired = "BOOTSTRAP_PLAN_EXPIRED";

    public static string For(BootstrapReviewFailure failure) => failure switch
    {
        BootstrapReviewFailure.StaleReview => StaleReview,
        BootstrapReviewFailure.DocumentChanged => DocumentChanged,
        BootstrapReviewFailure.SourceChanged => SourceChanged,
        _ => PlanExpired,
    };
}

/// <summary>
/// A refused bootstrap inspect or run. <see cref="Exception.Message"/> is the English fallback text for
/// clients that do not know <see cref="Code"/>; the host replaces it with the UI language's text.
/// </summary>
public sealed class BootstrapReviewRefusedException : InvalidOperationException
{
    public BootstrapReviewRefusedException(BootstrapReviewFailure failure, string? detail = null)
        : base(FallbackText(failure) + (string.IsNullOrWhiteSpace(detail) ? string.Empty : " (" + detail + ")"))
    {
        Failure = failure;
        Detail = detail;
    }

    public BootstrapReviewFailure Failure { get; }

    public string Code => BootstrapReviewCodes.For(Failure);

    public string? Detail { get; }

    public static string FallbackText(BootstrapReviewFailure failure) => failure switch
    {
        BootstrapReviewFailure.StaleReview =>
            "The project changed after this sync was reviewed. Review it again before applying.",
        BootstrapReviewFailure.DocumentChanged =>
            "A different Revit project is active than the one this sync was reviewed for. Review it again for the current project.",
        BootstrapReviewFailure.SourceChanged =>
            "The Kanizu bootstrap files changed after this sync was reviewed. Review it again before applying.",
        _ =>
            "This sync review has expired or was already used. Review it again before applying.",
    };
}

/// <summary>The project state a client reviewed: the live document token and the revision it saw.</summary>
public sealed class BootstrapReviewBinding
{
    public BootstrapReviewBinding(string documentId, long revision)
    {
        DocumentId = documentId ?? string.Empty;
        Revision = revision;
    }

    public string DocumentId { get; }

    public long Revision { get; }
}

/// <summary>One input or output file as it stood when the sync was reviewed.</summary>
public sealed class BootstrapInputStamp
{
    public BootstrapInputStamp(string role, string path, bool exists, long length, string sha256)
    {
        Role = role;
        Path = path;
        Exists = exists;
        Length = length;
        Sha256 = sha256;
    }

    public string Role { get; }

    public string Path { get; }

    public bool Exists { get; }

    public long Length { get; }

    public string Sha256 { get; }

    public bool SameContentAs(BootstrapInputStamp other) =>
        Exists == other.Exists && Length == other.Length && string.Equals(Sha256, other.Sha256, StringComparison.Ordinal);
}

/// <summary>
/// Content fingerprints of everything a bootstrap sync reads or overwrites: the manifest, every referenced
/// GeoJSON and handover file, legacy link sidecars, the DXFs it links or migrates from, and every output path.
/// Content is hashed, so a same-length replacement is caught as well as a size or presence change.
/// </summary>
public static class BootstrapInputFingerprint
{
    public const string RoleManifest = "manifest";
    public const string RoleSource = "source";
    public const string RoleSidecar = "sidecar";
    public const string RoleOutput = "output";
    // Hash-checked, but never held open while Revit reads the native template.
    public const string RoleTemplate = "template";
    public const string RoleLegacy = "legacy";

    /// <summary>The names matching a pattern in a folder, for sidecars the migrator finds by scanning.</summary>
    public const string RoleListing = "listing";

    private static readonly StringComparer PathComparer =
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>The manifest, its referenced files and the legacy link sidecars beside the handover files.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> SourcesOf(LoadedKanizuBootstrap loaded)
    {
        if (loaded is null)
        {
            throw new ArgumentNullException(nameof(loaded));
        }

        List<KeyValuePair<string, string>> files = new();
        Add(files, RoleManifest, loaded.Paths.ManifestPath);
        Add(files, RoleSource, loaded.Paths.SiteMapGeoJson?.FullPath);
        foreach (ResolvedBootstrapFile level in loaded.Paths.LevelGdb2dGeoJsonsByLevelId.Values)
        {
            Add(files, RoleSource, level.FullPath);
        }

        AddHandover(files, loaded.Paths.StationShell?.FullPath, ShellImportLinkFile.PathFor, ShellImportLinkFile.Suffix);
        AddHandover(files, loaded.Paths.VerticalCirculation?.FullPath, VerticalImportLinkFile.PathFor, VerticalImportLinkFile.Suffix);
        return Distinct(files);
    }

    /// <summary>Every DXF the plan writes, links or migrates from, and the legacy files it reports for cleanup.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> DestinationsOf(KanizuBootstrapSyncPlan plan)
    {
        if (plan is null)
        {
            throw new ArgumentNullException(nameof(plan));
        }

        List<KeyValuePair<string, string>> files = new();
        Add(files, RoleOutput, plan.SiteMapDxfPlan.OutputDxfPath);
        Add(files, RoleLegacy, plan.SiteMapDxfPlan.LegacySourcePath);
        foreach (var floor in plan.FloorGdbDxfPlans)
        {
            Add(files, RoleOutput, floor.OutputDxfPath);
            Add(files, RoleLegacy, floor.LegacySourcePath);
        }

        foreach (string legacy in plan.LegacyFilesForCleanup)
        {
            Add(files, RoleLegacy, legacy);
        }

        return Distinct(files);
    }

    public static IReadOnlyList<BootstrapInputStamp> Capture(IEnumerable<KeyValuePair<string, string>> files)
    {
        return files.Select(file => Stamp(file.Key, file.Value)).ToArray();
    }

    /// <summary>The first file whose content, size or presence differs, or null when all match.</summary>
    public static string? FirstDifference(IReadOnlyList<BootstrapInputStamp> reviewed, IReadOnlyList<BootstrapInputStamp> current)
    {
        Dictionary<string, BootstrapInputStamp> byPath = new(PathComparer);
        foreach (BootstrapInputStamp stamp in current)
        {
            byPath[stamp.Path] = stamp;
        }

        foreach (BootstrapInputStamp before in reviewed)
        {
            if (!byPath.TryGetValue(before.Path, out BootstrapInputStamp? now) || !before.SameContentAs(now))
            {
                return before.Role + ": " + System.IO.Path.GetFileName(before.Path);
            }
        }

        return null;
    }

    public static BootstrapInputStamp Stamp(string role, string path)
    {
        if (role == RoleListing)
        {
            return StampListing(path);
        }

        FileInfo info = new(path);
        if (!info.Exists)
        {
            return new BootstrapInputStamp(role, path, exists: false, length: 0, sha256: string.Empty);
        }

        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using SHA256 sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(stream);
        return new BootstrapInputStamp(role, path, exists: true, stream.Length, Hex(hash));
    }

    private static BootstrapInputStamp StampListing(string pattern)
    {
        string directory = System.IO.Path.GetDirectoryName(pattern) ?? string.Empty;
        string[]? names = Directory.Exists(directory)
            ? Directory.GetFiles(directory, System.IO.Path.GetFileName(pattern), SearchOption.TopDirectoryOnly)
                .Select(file => System.IO.Path.GetFileName(file) ?? string.Empty)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray()
            : null;
        return ListingStamp(pattern, names);
    }

    /// <summary>The stamp of a folder listing: the sorted file names, or absent when the folder is missing.</summary>
    internal static BootstrapInputStamp ListingStamp(string pattern, string[]? sortedNames)
    {
        if (sortedNames is null)
        {
            return new BootstrapInputStamp(RoleListing, pattern, exists: false, length: 0, sha256: string.Empty);
        }

        return new BootstrapInputStamp(
            RoleListing,
            pattern,
            exists: true,
            sortedNames.Length,
            Sha256Hex(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", sortedNames))));
    }

    internal static string Sha256Hex(byte[] bytes)
    {
        using SHA256 sha = SHA256.Create();
        return Hex(sha.ComputeHash(bytes));
    }

    private static string Hex(byte[] hash) => BitConverter.ToString(hash).Replace("-", string.Empty);

    private static void AddHandover(List<KeyValuePair<string, string>> files, string? handoverPath, Func<string, string> sidecarFor, string suffix)
    {
        if (string.IsNullOrWhiteSpace(handoverPath))
        {
            return;
        }

        Add(files, RoleSource, handoverPath);
        Add(files, RoleSidecar, sidecarFor(handoverPath!));
        string? directory = System.IO.Path.GetDirectoryName(handoverPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        Add(files, RoleListing, System.IO.Path.Combine(directory!, "*" + suffix));
        if (Directory.Exists(directory))
        {
            foreach (string sidecar in Directory.GetFiles(directory!, "*" + suffix, SearchOption.TopDirectoryOnly))
            {
                Add(files, RoleSidecar, sidecar);
            }
        }
    }

    private static void Add(List<KeyValuePair<string, string>> files, string role, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            files.Add(new KeyValuePair<string, string>(role, FullPath(role, path!.Trim())));
        }
    }

    /// <summary>
    /// The full form of an input path. A listing ends in a wildcard pattern, which .NET Framework's
    /// <c>GetFullPath</c> refuses as an illegal path, so only its folder is made full.
    /// </summary>
    internal static string FullPath(string role, string path) =>
        role == RoleListing
            ? System.IO.Path.Combine(System.IO.Path.GetFullPath(System.IO.Path.GetDirectoryName(path)!), System.IO.Path.GetFileName(path))
            : System.IO.Path.GetFullPath(path);

    private static IReadOnlyList<KeyValuePair<string, string>> Distinct(List<KeyValuePair<string, string>> files)
    {
        HashSet<string> seen = new(PathComparer);
        return files.Where(file => seen.Add(file.Value)).ToArray();
    }
}

/// <summary>
/// An inspected sync the user reviewed, kept in the host: the binding, the loaded manifest, a private copy of
/// the options and the fingerprints of every file. A run executes exactly this record, never the request.
/// </summary>
public sealed class ReviewedBootstrapPlan
{
    private readonly KanizuBootstrapSyncOptions options;

    internal ReviewedBootstrapPlan(
        string planId,
        BootstrapReviewBinding binding,
        LoadedKanizuBootstrap loaded,
        KanizuBootstrapSyncOptions options,
        IReadOnlyList<BootstrapInputStamp> inputs,
        string? v2PlanFingerprint)
    {
        V2PlanFingerprint = v2PlanFingerprint;
        PlanId = planId;
        Binding = binding;
        Loaded = loaded;
        OptionsFingerprint = BootstrapReviewOptions.Fingerprint(options);
        this.options = BootstrapReviewOptions.Copy(options);
        Inputs = inputs;
    }

    public string PlanId { get; }

    public BootstrapReviewBinding Binding { get; }

    public LoadedKanizuBootstrap Loaded { get; }

    public string OptionsFingerprint { get; }

    public string? V2PlanFingerprint { get; }

    public IReadOnlyList<BootstrapInputStamp> Inputs { get; }

    /// <summary>A fresh copy of the reviewed options, so a caller cannot alter the record.</summary>
    public KanizuBootstrapSyncOptions CopyOptions() => BootstrapReviewOptions.Copy(options);
}

/// <summary>Canonical form of the options that change what a sync does, so drift is detected exactly.</summary>
public static class BootstrapReviewOptions
{
    public static string Fingerprint(KanizuBootstrapSyncOptions options) =>
        JsonConvert.SerializeObject(options ?? throw new ArgumentNullException(nameof(options)), Formatting.None);

    public static KanizuBootstrapSyncOptions Copy(KanizuBootstrapSyncOptions options) =>
        JsonConvert.DeserializeObject<KanizuBootstrapSyncOptions>(Fingerprint(options))
        ?? throw new InvalidOperationException("Could not copy the reviewed sync options.");
}

/// <summary>
/// The in-memory project observer's state: which document is active, a revision that advances on every event
/// that can change what a review saw, and the one pending reviewed plan. Revit events call it on the API
/// thread; handlers read it from anywhere. A plan is usable only while the same document stays active at the
/// same revision, and only once. Each inspection reserves a generation when it is received; only the newest
/// inspection can issue a plan, and closing the window retires inspections in flight. A document change or
/// close advances the revision, which already refuses an inspection in flight.
/// </summary>
public sealed class ProjectReviewLedger
{
    private const int RetiredPlanMemory = 16;

    private readonly object gate = new();
    private readonly Func<string> newPlanId;
    private readonly Dictionary<string, BootstrapReviewFailure> retired = new(StringComparer.Ordinal);
    private readonly Queue<string> retiredOrder = new();
    private ReviewedBootstrapPlan? pending;
    private string? activeDocumentId;
    private long revision;
    private long inspection;

    public ProjectReviewLedger()
        : this(() => Guid.NewGuid().ToString("N"))
    {
    }

    public ProjectReviewLedger(Func<string> newPlanId)
    {
        this.newPlanId = newPlanId ?? throw new ArgumentNullException(nameof(newPlanId));
    }

    public long Revision
    {
        get { lock (gate) { return revision; } }
    }

    public string? ActiveDocumentId
    {
        get { lock (gate) { return activeDocumentId; } }
    }

    /// <summary>The live active document, or null for none. Moving between views of one document changes nothing.</summary>
    public void Observe(string? documentId)
    {
        string? normalized = string.IsNullOrWhiteSpace(documentId) ? null : documentId;
        lock (gate)
        {
            if (string.Equals(activeDocumentId, normalized, StringComparison.Ordinal))
            {
                return;
            }

            activeDocumentId = normalized;
            AdvanceLocked(BootstrapReviewFailure.DocumentChanged);
        }
    }

    /// <summary>Any edit, undo or redo in any open document. Called before any element filtering.</summary>
    public void NoteModelChanged() => Advance(BootstrapReviewFailure.StaleReview);

    /// <summary>Save As keeps the document token but can change what the project points at.</summary>
    public void NoteSavedAs() => Advance(BootstrapReviewFailure.StaleReview);

    /// <summary>A document closed. The active one is unknown until Revit reports it again.</summary>
    public void NoteDocumentClosed()
    {
        lock (gate)
        {
            activeDocumentId = null;
            AdvanceLocked(BootstrapReviewFailure.DocumentChanged);
        }
    }

    /// <summary>The window closed or the application shuts down: no review survives it, including one still in flight.</summary>
    public void ExpirePlans()
    {
        lock (gate)
        {
            inspection++;
            RetireLocked(BootstrapReviewFailure.PlanExpired);
        }
    }

    /// <summary>
    /// Reserves the next inspection when its request is received, before any queued work. The pending plan and
    /// every older inspection still in flight are retired, even if this inspection later fails.
    /// </summary>
    public long BeginInspection()
    {
        lock (gate)
        {
            inspection++;
            RetireLocked(BootstrapReviewFailure.PlanExpired);
            return inspection;
        }
    }

    /// <summary>Refuses unless <paramref name="binding"/> names the live document at the current revision.</summary>
    public void EnsureCurrent(BootstrapReviewBinding binding, string liveDocumentId)
    {
        lock (gate)
        {
            EnsureCurrentLocked(binding, liveDocumentId);
        }
    }

    /// <summary>
    /// Records a reviewed plan for the bound project and returns its one-use id. Refuses when the project moved
    /// on since <paramref name="binding"/> was checked, or when <paramref name="inspectionId"/> (from
    /// <see cref="BeginInspection"/>) is no longer the newest inspection; a late completion never retires a newer plan.
    /// </summary>
    public ReviewedBootstrapPlan Issue(
        long inspectionId,
        BootstrapReviewBinding binding,
        LoadedKanizuBootstrap loaded,
        KanizuBootstrapSyncOptions options,
        IReadOnlyList<BootstrapInputStamp> inputs,
        string? v2PlanFingerprint = null)
    {
        lock (gate)
        {
            EnsureCurrentLocked(binding, activeDocumentId ?? string.Empty);
            if (inspectionId != inspection)
            {
                throw new BootstrapReviewRefusedException(BootstrapReviewFailure.PlanExpired, "superseded");
            }

            RetireLocked(BootstrapReviewFailure.PlanExpired);
            pending = new ReviewedBootstrapPlan(newPlanId(), binding, loaded, options, inputs, v2PlanFingerprint);
            return pending;
        }
    }

    /// <summary>
    /// Consumes the pending plan <paramref name="planId"/> for the live document. <paramref name="verify"/> runs
    /// inside the same lock, immediately before the caller mutates, and throws to refuse. Whatever the outcome,
    /// the plan cannot be taken twice.
    /// </summary>
    public ReviewedBootstrapPlan Take(string? planId, string liveDocumentId, Action<ReviewedBootstrapPlan>? verify = null)
    {
        lock (gate)
        {
            if (string.IsNullOrWhiteSpace(planId))
            {
                throw new BootstrapReviewRefusedException(BootstrapReviewFailure.PlanExpired, "no plan id");
            }

            if (pending is null || !string.Equals(pending.PlanId, planId, StringComparison.Ordinal))
            {
                BootstrapReviewFailure reason = retired.TryGetValue(planId!, out BootstrapReviewFailure why)
                    ? why
                    : BootstrapReviewFailure.PlanExpired;
                throw new BootstrapReviewRefusedException(reason);
            }

            ReviewedBootstrapPlan plan = pending;
            try
            {
                EnsureCurrentLocked(plan.Binding, liveDocumentId);
                verify?.Invoke(plan);
            }
            catch (BootstrapReviewRefusedException refused)
            {
                RetireLocked(refused.Failure);
                throw;
            }
            catch
            {
                RetireLocked(BootstrapReviewFailure.PlanExpired);
                throw;
            }

            RetireLocked(BootstrapReviewFailure.PlanExpired);
            return plan;
        }
    }

    private void Advance(BootstrapReviewFailure reason)
    {
        lock (gate)
        {
            AdvanceLocked(reason);
        }
    }

    private void AdvanceLocked(BootstrapReviewFailure reason)
    {
        revision++;
        RetireLocked(reason);
    }

    private void EnsureCurrentLocked(BootstrapReviewBinding binding, string liveDocumentId)
    {
        if (binding is null || string.IsNullOrWhiteSpace(binding.DocumentId))
        {
            throw new BootstrapReviewRefusedException(BootstrapReviewFailure.StaleReview, "no reviewed project");
        }

        if (string.IsNullOrWhiteSpace(liveDocumentId) ||
            !string.Equals(binding.DocumentId, liveDocumentId, StringComparison.Ordinal) ||
            !string.Equals(activeDocumentId, liveDocumentId, StringComparison.Ordinal))
        {
            throw new BootstrapReviewRefusedException(BootstrapReviewFailure.DocumentChanged);
        }

        if (binding.Revision != revision)
        {
            throw new BootstrapReviewRefusedException(BootstrapReviewFailure.StaleReview);
        }
    }

    private void RetireLocked(BootstrapReviewFailure reason)
    {
        if (pending is null)
        {
            return;
        }

        string id = pending.PlanId;
        pending = null;
        if (!retired.ContainsKey(id))
        {
            retiredOrder.Enqueue(id);
        }

        retired[id] = reason;
        while (retiredOrder.Count > RetiredPlanMemory)
        {
            retired.Remove(retiredOrder.Dequeue());
        }
    }
}

/// <summary>The Revit side of a reviewed bootstrap sync, so the flow runs against stand-in documents in tests.</summary>
public interface IBootstrapReviewHost<TDocument, TResult>
    where TDocument : class
{
    /// <summary>Runs <paramref name="work"/> on the API thread with the active project document, or null when there is none.</summary>
    Task<T> OnApiThreadAsync<T>(Func<TDocument?, T> work);

    /// <summary>The live document token (<c>DocumentIdentity</c>), never a title, path or stored model id.</summary>
    string Identify(TDocument document);

    /// <summary>Read-only plan of syncing <paramref name="loaded"/> into <paramref name="document"/>.</summary>
    KanizuBootstrapSyncPlan Plan(TDocument document, LoadedKanizuBootstrap loaded, KanizuBootstrapSyncOptions options);

    /// <summary>The mutation. Called only after every review check passed, with the reviewed inputs.</summary>
    TResult Execute(TDocument document, LoadedKanizuBootstrap loaded, KanizuBootstrapSyncOptions options, string? expectedReviewedV2PlanFingerprint);
}

/// <summary>A reviewed plan and the plan summary the user saw.</summary>
public sealed class BootstrapReviewIssued
{
    public BootstrapReviewIssued(ReviewedBootstrapPlan? reviewed, BootstrapReviewBinding binding, KanizuBootstrapSyncPlan plan)
    {
        Binding = binding;
        Reviewed = reviewed;
        Plan = plan;
    }

    public ReviewedBootstrapPlan? Reviewed { get; }
    public BootstrapReviewBinding Binding { get; }
    public bool CanApply => Reviewed is not null;
    public string PlanId => Reviewed?.PlanId ?? string.Empty;

    public KanizuBootstrapSyncPlan Plan { get; }
}

/// <summary>
/// Inspect-then-run for bootstrap sync into the open project. Inspect is read-only and binds a one-use plan to
/// the reviewed document and revision; run re-checks both, and every file, in Revit context immediately before
/// mutating, then executes the reviewed record. Every refusal happens before the first mutation.
/// </summary>
public sealed class BootstrapReviewFlow<TDocument, TResult>
    where TDocument : class
{
    private readonly ProjectReviewLedger ledger;
    private readonly IBootstrapReviewHost<TDocument, TResult> host;

    public BootstrapReviewFlow(ProjectReviewLedger ledger, IBootstrapReviewHost<TDocument, TResult> host)
    {
        this.ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        this.host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public async Task<BootstrapReviewIssued> InspectAsync(
        string manifestPath,
        KanizuBootstrapSyncOptions options,
        BootstrapReviewBinding binding)
    {
        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }

        // Reserved on receipt, before any check or queued work: a newer inspection always wins.
        long inspection = ledger.BeginInspection();

        if (binding is null || string.IsNullOrWhiteSpace(binding.DocumentId))
        {
            throw new BootstrapReviewRefusedException(BootstrapReviewFailure.StaleReview, "no reviewed project");
        }

        if (string.IsNullOrWhiteSpace(manifestPath))
        {
            throw new ArgumentException("A path to kanizu-bootstrap.json is required.", nameof(manifestPath));
        }

        KanizuBootstrapSyncOptions reviewedOptions = BootstrapReviewOptions.Copy(options);
        reviewedOptions.Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument;

        // File reads stay off the API thread; Revit reads stay on it. The plan is computed from the pinned bytes,
        // so the stamps describe exactly what the user reviewed.
        using BootstrapInputSnapshot inputs = new();
        string fullManifestPath = Path.GetFullPath(manifestPath.Trim());
        inputs.Pin(BootstrapInputFingerprint.RoleManifest, fullManifestPath);
        LoadedKanizuBootstrap loaded;
        using (inputs.Activate())
        {
            inputs.PinAll(BootstrapInputFingerprint.SourcesOf(KanizuBootstrapManifestLoader.Load(fullManifestPath)));

            // Loaded again with every source pinned, so its file presence matches the pinned bytes.
            loaded = KanizuBootstrapManifestLoader.Load(fullManifestPath);
        }

        // The destination the user reviews is absolute; a later change of working directory cannot move it.
        reviewedOptions.DxfOutputDirectory = KanizuBootstrapSyncPlanner.ResolveDxfOutputDirectory(
            loaded.Paths.BootstrapDirectory,
            reviewedOptions.DxfOutputDirectory);

        KanizuBootstrapSyncPlan plan = await host.OnApiThreadAsync(candidate =>
        {
            TDocument document = ObserveActive(candidate);
            string live = host.Identify(document);
            ledger.EnsureCurrent(binding, live);
            using (inputs.Activate())
            {
                return host.Plan(document, loaded, BootstrapReviewOptions.Copy(reviewedOptions));
            }
        }).ConfigureAwait(false);

        IReadOnlyList<BootstrapInputStamp> reviewed = inputs.Stamps
            .Concat(BootstrapInputFingerprint.Capture(BootstrapInputFingerprint.DestinationsOf(plan)))
            .ToArray();

        if (plan.RequiresPlannedDeletionsToApply)
            return new BootstrapReviewIssued(null, binding, plan);

        string? fingerprint = plan.V2HandoverPlans.Count == 0 ? null : ProjectedHandoverV2Planner.ComputePlanFingerprint(plan.V2HandoverPlans);
        return new BootstrapReviewIssued(ledger.Issue(inspection, binding, loaded, reviewedOptions, reviewed, fingerprint), binding, plan);
    }

    /// <summary>
    /// Applies the reviewed plan <paramref name="planId"/>. <paramref name="echoedOptions"/> are the options an
    /// older client resends with the run; when present they must equal the reviewed ones.
    /// </summary>
    public Task<TResult> RunAsync(string? planId, string? echoedManifestPath = null, KanizuBootstrapSyncOptions? echoedOptions = null)
    {
        if (string.IsNullOrWhiteSpace(planId))
        {
            throw new BootstrapReviewRefusedException(BootstrapReviewFailure.PlanExpired, "no plan id");
        }

        return host.OnApiThreadAsync(candidate =>
        {
            TDocument document = ObserveActive(candidate);
            string live = host.Identify(document);
            BootstrapInputSnapshot? inputs = null;
            try
            {
                ReviewedBootstrapPlan plan = ledger.Take(planId, live, reviewed =>
                {
                    VerifyEcho(reviewed, echoedManifestPath, echoedOptions);

                    // Compare again immediately before mutating, and hold what was compared: the sync reads only
                    // these bytes, and on Windows nothing can replace the files until it finishes.
                    inputs = BootstrapInputSnapshot.PinReviewed(reviewed.Inputs);
                });

                using (inputs!.Activate())
                {
                    return host.Execute(document, plan.Loaded, plan.CopyOptions(), plan.V2PlanFingerprint);
                }
            }
            finally
            {
                inputs?.Dispose();
            }
        });
    }

    private static void VerifyEcho(ReviewedBootstrapPlan reviewed, string? echoedManifestPath, KanizuBootstrapSyncOptions? echoedOptions)
    {
        if (echoedOptions is not null)
        {
            KanizuBootstrapSyncOptions echoed = BootstrapReviewOptions.Copy(echoedOptions);
            echoed.Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument;
            try
            {
                echoed.DxfOutputDirectory = KanizuBootstrapSyncPlanner.ResolveDxfOutputDirectory(
                    reviewed.Loaded.Paths.BootstrapDirectory,
                    echoed.DxfOutputDirectory);
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException || ex is IOException || ex is NotSupportedException)
            {
                throw new BootstrapReviewRefusedException(BootstrapReviewFailure.StaleReview, "options changed");
            }

            if (!string.Equals(BootstrapReviewOptions.Fingerprint(echoed), reviewed.OptionsFingerprint, StringComparison.Ordinal))
            {
                throw new BootstrapReviewRefusedException(BootstrapReviewFailure.StaleReview, "options changed");
            }
        }

        if (!string.IsNullOrWhiteSpace(echoedManifestPath) &&
            !string.Equals(
                Path.GetFullPath(echoedManifestPath!.Trim()),
                reviewed.Loaded.Paths.ManifestPath,
                RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new BootstrapReviewRefusedException(BootstrapReviewFailure.SourceChanged, "manifest");
        }
    }

    /// <summary>Tells the ledger which document is live; with no project, clears it and refuses.</summary>
    private TDocument ObserveActive(TDocument? candidate)
    {
        ledger.Observe(candidate is null ? null : host.Identify(candidate));
        return candidate ?? throw new BootstrapReviewRefusedException(BootstrapReviewFailure.DocumentChanged, "no active project");
    }
}
