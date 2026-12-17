using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Storage;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.ShellImport;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>
/// Exception thrown when Kanizu Bootstrap Sync preflight validation or a safety guard rejects execution
/// before any Revit document mutation begins.
/// </summary>
public sealed class KanizuBootstrapPreflightException : InvalidOperationException
{
    public KanizuBootstrapPreflightException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code ?? string.Empty;
    }

    public string Code { get; }
}

/// <summary>
/// Validated, pre-parsed handover payload cache produced during fail-fast preflight before
/// <c>CreateNewProjectDocument</c>, shared-coordinate placement, DXF staging, or any Revit transaction.
/// </summary>
public sealed class KanizuBootstrapHandoverPreflightResult
{
    public StationShellDocument? ValidatedShellV1 { get; set; }

    public VerticalCirculationDocument? ValidatedVerticalV1 { get; set; }

    public ProjectedHandoverV2Document? ValidatedShellV2 { get; set; }

    public ProjectedHandoverV2Document? ValidatedVerticalV2 { get; set; }

    public string? ShellPath { get; set; }

    public string? VerticalPath { get; set; }

    /// <summary>
    /// Map of manifest <c>levels[].id</c> -&gt; Revit <c>Level.UniqueId</c> extracted from v2
    /// <c>level</c> elements' <c>sync.adopts</c> during fail-fast preflight.
    /// </summary>
    public Dictionary<string, string> LevelAdoptsByManifestLevelId { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool HasShellV2 => ValidatedShellV2 is not null;

    public bool HasVerticalV2 => ValidatedVerticalV2 is not null;
}

/// <summary>
/// Pure-C# fail-fast preflight validator for declared Kanizu bootstrap handovers (P0-2 foundation)
/// and strict apply-result verification (rejecting failed elements and unrequested skips).
/// </summary>
public static class KanizuBootstrapHandoverPreflight
{
    public const string ExpectedShellSchema = "kanizu.station-shell";
    public const string ExpectedVerticalSchema = "kanizu.vertical-circulation";

    /// <summary>
    /// Validates all enabled, declared handovers before any Revit document creation, DXF write, or transaction.
    /// <list type="bullet">
    ///   <item>Disabled handovers (<c>IncludeShellImport == false</c> / <c>IncludeVerticalImport == false</c>) are explicitly skipped.</item>
    ///   <item>Omitted optional handover paths (<c>null</c> / absent in manifest) mean no handover.</item>
    ///   <item>Any declared, enabled handover path that is blank, missing, unreadable, malformed, contains duplicate JSON properties, has the wrong schema, or has an unsupported version (e.g. v2 before v2 readers are wired) fails fast.</item>
    /// </list>
    /// </summary>
    public static KanizuBootstrapHandoverPreflightResult Validate(
        LoadedKanizuBootstrap loaded,
        KanizuBootstrapSyncOptions options)
    {
        if (loaded is null)
        {
            throw new ArgumentNullException(nameof(loaded));
        }

        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }

        KanizuBootstrapHandoverPreflightResult result = new();

        if (options.IncludeShellImport && loaded.Paths.StationShell is not null)
        {
            ValidateShellHandover(loaded.Paths.StationShell, loaded.Manifest, result);
            result.ShellPath = loaded.Paths.StationShell.FullPath;
        }

        if (options.IncludeVerticalImport && loaded.Paths.VerticalCirculation is not null)
        {
            ValidateVerticalHandover(loaded.Paths.VerticalCirculation, loaded.Manifest, result);
            result.VerticalPath = loaded.Paths.VerticalCirculation.FullPath;
        }

        ValidateCrossDocumentConsistency(result, loaded.Manifest);
        return result;
    }

    /// <summary>
    /// The v2 handovers this bootstrap run will apply, in execution order (shell, then vertical), each with
    /// its step's update policy.
    /// </summary>
    public static IReadOnlyList<(ProjectedHandoverV2Document Document, bool UpdateExistingOnChange)> CollectV2Documents(
        KanizuBootstrapSyncPlan plan,
        KanizuBootstrapHandoverPreflightResult result)
    {
        List<(ProjectedHandoverV2Document, bool)> documents = new(2);
        if (result.ValidatedShellV2 is not null && IsExecuted(plan.ShellImportPlan))
        {
            documents.Add((result.ValidatedShellV2, plan.ShellImportPlan.UpdateExistingOnChange));
        }

        if (result.ValidatedVerticalV2 is not null && IsExecuted(plan.VerticalImportPlan))
        {
            documents.Add((result.ValidatedVerticalV2, plan.VerticalImportPlan.UpdateExistingOnChange));
        }

        return documents;

        static bool IsExecuted(BootstrapHandoverStepPlan step) =>
            step.Action == BootstrapHandoverAction.ExecuteImport && !string.IsNullOrWhiteSpace(step.FilePath);
    }

    /// <summary>
    /// Plans every v2 handover of this run against the levels and transform bootstrap will establish, the
    /// document's stored bindings, and its live elements. Runs before <c>CreateNewProjectDocument</c>, DXF
    /// staging, placement, or any transaction, so ownership failures, cascade-scope failures, and level
    /// resolution failures leave the document and the bootstrap folder untouched.
    /// </summary>
    public static IReadOnlyList<ProjectedHandoverV2Plan> PlanV2Handovers(
        KanizuBootstrapSyncPlan plan,
        KanizuBootstrapHandoverPreflightResult result,
        string? stationUuid,
        string? modelId,
        IReadOnlyList<ExistingBootstrapLevelSnapshot> existingLevels,
        KanizuSyncBindingStorePayload? existingBindings,
        Func<string, LiveRevitElementDescriptor?> resolveLiveElementByUniqueId,
        bool allowPlannedDeletions = false,
        bool hasEstablishedStreamIdentity = true,
        bool allowBlockedDeletionPreview = false)
    {
        if (plan is null)
        {
            throw new ArgumentNullException(nameof(plan));
        }

        if (result is null)
        {
            throw new ArgumentNullException(nameof(result));
        }

        IReadOnlyList<(ProjectedHandoverV2Document Document, bool UpdateExistingOnChange)> documents = CollectV2Documents(plan, result);
        if (documents.Count == 0)
        {
            return Array.Empty<ProjectedHandoverV2Plan>();
        }

        return ProjectedHandoverV2Planner.PlanAll(
            documents,
            stationUuid,
            modelId,
            ProjectedHandoverV2Planner.PredictTransform(plan.CoordinatePlan),
            ProjectedHandoverV2Planner.PredictTargetLevels(plan.Levels, existingLevels),
            existingBindings,
            resolveLiveElementByUniqueId,
            plan.HandoverFrame, allowPlannedDeletions, hasEstablishedStreamIdentity, allowBlockedDeletionPreview);
    }

    /// <summary>
    /// Rejects a v2 handover that names a model (<c>document.model</c>) the target Revit document is not.
    /// Runs before <c>CreateNewProjectDocument</c> and before any staging or transaction, and applies even
    /// when the manifest omits <c>modelId</c>. An unbound handover (empty <c>model</c>) is accepted.
    /// </summary>
    /// <param name="targetModelId">The target document's <c>GeoProjectInfo.ModelId</c>; ignored when <paramref name="createsNewProject"/>.</param>
    /// <param name="createsNewProject">True when the sync creates a fresh project, which can never carry an existing model identity.</param>
    public static void ValidateHandoverModelsAgainstTarget(
        KanizuBootstrapHandoverPreflightResult result,
        string? targetModelId,
        bool createsNewProject)
    {
        if (result is null)
        {
            throw new ArgumentNullException(nameof(result));
        }

        string target = (targetModelId ?? string.Empty).Trim();
        foreach ((ProjectedHandoverV2Document? doc, string? path) in new[]
        {
            (result.ValidatedShellV2, result.ShellPath),
            (result.ValidatedVerticalV2, result.VerticalPath),
        })
        {
            string handoverModel = (doc?.Model ?? string.Empty).Trim();
            if (doc is null || handoverModel.Length == 0)
            {
                continue;
            }

            if (createsNewProject)
            {
                throw new KanizuBootstrapPreflightException(
                    "BS-HO-MODEL-MISMATCH",
                    $"Handover '{path}' ({doc.Schema}) is bound to model '{handoverModel}' and cannot be applied to a newly created project. Export an unbound handover or sync into that model.");
            }

            if (!string.Equals(handoverModel, target, StringComparison.OrdinalIgnoreCase))
            {
                throw new KanizuBootstrapPreflightException(
                    "BS-HO-MODEL-MISMATCH",
                    $"Handover '{path}' ({doc.Schema}) is bound to model '{handoverModel}', but the target document ModelId is '{(target.Length == 0 ? "(none)" : target)}'.");
            }
        }
    }

    /// <summary>
    /// Validates an individual handover apply response against the P0-2 fail-fast contract:
    /// rejects <paramref name="failedCount"/> &gt; 0, any item with <c>Status == "Failed"</c>, and
    /// any item with <c>Status == "Skipped"</c> whose <c>Action</c> is not <c>"SkipExisting"</c>.
    /// </summary>
    public static void ValidateApplyOutcome(
        string handoverKind,
        int failedCount,
        IEnumerable<(string Id, string Kind, string Action, string Status, string Message)>? items)
    {
        ValidateApplyOutcome(
            handoverKind,
            failedCount,
            items?.Select(i => (i.Id, i.Kind, i.Action, i.Status, i.Message, (string?)null)),
            elementExistsByUniqueId: null);
    }

    /// <summary>
    /// Validates an individual handover apply response against the P0-2 fail-fast contract AND
    /// verifies live Revit element existence for every <c>SkipExisting</c>, <c>Created</c>, and <c>Updated</c>
    /// item when <paramref name="elementExistsByUniqueId"/> is supplied, so deleted or never-created elements
    /// are never silently accepted.
    /// </summary>
    public static void ValidateApplyOutcome(
        string handoverKind,
        int failedCount,
        IEnumerable<(string Id, string Kind, string Action, string Status, string Message, string? UniqueId)>? items,
        Func<string, bool>? elementExistsByUniqueId)
    {
        ValidateApplyOutcome(
            handoverKind,
            failedCount,
            items,
            elementExistsByUniqueId,
            linkedUniqueIdsByItemId: null);
    }

    /// <summary>
    /// Validates an individual handover apply response against the P0-2 fail-fast contract AND
    /// verifies live Revit element existence for EVERY linked Revit UID of every <c>SkipExisting</c>,
    /// <c>Created</c>, and <c>Updated</c> item (including multi-host void <c>::host:</c> openings via
    /// <paramref name="linkedUniqueIdsByItemId"/>), so a missing or partially replaced secondary opening
    /// always fails the sync (F11).
    /// </summary>
    public static void ValidateApplyOutcome(
        string handoverKind,
        int failedCount,
        IEnumerable<(string Id, string Kind, string Action, string Status, string Message, string? UniqueId)>? items,
        Func<string, bool>? elementExistsByUniqueId,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? linkedUniqueIdsByItemId,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? deletedUniqueIdsByItemId = null)
    {
        List<string> errors = new();

        if (failedCount > 0)
        {
            errors.Add($"reported {failedCount} failed element(s)");
        }

        if (items is not null)
        {
            foreach ((string id, string kind, string action, string status, string msg, string? uniqueId) in items)
            {
                if (string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"{kind} '{id}' failed: {msg}");
                }
                else if (string.Equals(status, "Deleted", StringComparison.OrdinalIgnoreCase))
                {
                    if (elementExistsByUniqueId is null || deletedUniqueIdsByItemId is null
                        || !deletedUniqueIdsByItemId.TryGetValue(id, out var deleted) || deleted.Count == 0
                        || deleted.Any(uid => string.IsNullOrWhiteSpace(uid) || elementExistsByUniqueId(uid)))
                        errors.Add($"{kind} '{id}' could not be verified as fully deleted");
                }
                else if (string.Equals(status, "Skipped", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.Equals(action, "SkipExisting", StringComparison.OrdinalIgnoreCase))
                    {
                        errors.Add($"{kind} '{id}' was unexpectedly skipped (action='{action}', detail='{msg}')");
                    }
                    else if (elementExistsByUniqueId is not null)
                    {
                        VerifyLinkedElementsExist(kind, id, "SkipExisting", uniqueId, linkedUniqueIdsByItemId, elementExistsByUniqueId, errors);
                    }
                }
                else if ((string.Equals(status, "Created", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(status, "Updated", StringComparison.OrdinalIgnoreCase))
                         && elementExistsByUniqueId is not null)
                {
                    // F11: A Created/Updated item (including every ::host: opening of a multi-host void) must exist now.
                    VerifyLinkedElementsExist(kind, id, status, uniqueId, linkedUniqueIdsByItemId, elementExistsByUniqueId, errors);
                }
            }
        }

        if (errors.Count > 0)
        {
            string summary = string.Join("; ", errors.Take(5));
            if (errors.Count > 5)
            {
                summary += $" (+{errors.Count - 5} more)";
            }

            throw new KanizuBootstrapPreflightException(
                "BS-HO-APPLY",
                $"Handover '{handoverKind}' apply failed strict verification: {summary}.");
        }
    }

    private static void VerifyLinkedElementsExist(
        string kind,
        string id,
        string reportedAs,
        string? uniqueId,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? linkedUniqueIdsByItemId,
        Func<string, bool> elementExistsByUniqueId,
        List<string> errors)
    {
        List<string> uidsToVerify = new();
        if (!string.IsNullOrWhiteSpace(uniqueId))
        {
            uidsToVerify.Add(uniqueId!.Trim());
        }

        if (linkedUniqueIdsByItemId is not null
            && linkedUniqueIdsByItemId.TryGetValue(id, out IReadOnlyList<string>? extraUids)
            && extraUids is not null)
        {
            foreach (string extraUid in extraUids)
            {
                string trimmed = (extraUid ?? string.Empty).Trim();
                if (trimmed.Length == 0)
                {
                    errors.Add($"{kind} '{id}' reported {reportedAs} but a linked Revit element has a blank UniqueId");
                }
                else if (!uidsToVerify.Contains(trimmed, StringComparer.Ordinal))
                {
                    uidsToVerify.Add(trimmed);
                }
            }
        }

        if (uidsToVerify.Count == 0)
        {
            errors.Add($"{kind} '{id}' reported {reportedAs} but linked Revit element '(none)' does not exist in the document");
            return;
        }

        foreach (string uid in uidsToVerify)
        {
            if (!elementExistsByUniqueId(uid))
            {
                errors.Add($"{kind} '{id}' reported {reportedAs} but linked Revit element '{uid}' does not exist in the document");
            }
        }
    }

    private static void ValidateShellHandover(
        ResolvedBootstrapFile file,
        KanizuBootstrapManifest manifest,
        KanizuBootstrapHandoverPreflightResult result)
    {
        (string json, JObject root) = ReadAndParseStrictJson(file, "handover.stationShellPath", ExpectedShellSchema);
        bool requiresV2 = RequiresVersion2ByFilename(file);
        int version = ValidateEnvelopeHeader(root, file.FullPath, ExpectedShellSchema, requiresV2);

        if (version == ProjectedHandoverV2Contract.SupportedSchemaVersion)
        {
            ProjectedHandoverV2Document v2Doc;
            try
            {
                v2Doc = ProjectedHandoverV2Parser.ParseObject(root, ExpectedShellSchema, file.FullPath);
            }
            catch (ProjectedHandoverV2ValidationException ex)
            {
                throw new KanizuBootstrapPreflightException(
                    MapV2ValidationCode(ex.Code, "BS-HO-SHELL-V2-INVALID"),
                    $"Declared projected v2 station shell handover '{file.FullPath}' failed validation: {ex.Message}",
                    ex);
            }

            ValidateV2HandoverAgainstManifest(v2Doc, root, manifest, file.FullPath, "station-shell", result);
            result.ValidatedShellV2 = v2Doc;
            return;
        }

        StationShellDocument doc;
        try
        {
            doc = StationShellParser.ParseJson(json, file.FullPath);
        }
        catch (Exception ex) when (ex is InvalidDataException || ex is JsonException || ex is ArgumentException)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-SHELL-INVALID",
                $"Declared station shell handover '{file.FullPath}' failed validation: {ex.Message}",
                ex);
        }

        ValidateShellSemantics(doc, root, manifest, file.FullPath);
        result.ValidatedShellV1 = doc;
    }

    private static void ValidateVerticalHandover(
        ResolvedBootstrapFile file,
        KanizuBootstrapManifest manifest,
        KanizuBootstrapHandoverPreflightResult result)
    {
        (string json, JObject root) = ReadAndParseStrictJson(file, "handover.verticalCirculationPath", ExpectedVerticalSchema);
        bool requiresV2 = RequiresVersion2ByFilename(file);
        int version = ValidateEnvelopeHeader(root, file.FullPath, ExpectedVerticalSchema, requiresV2);

        if (version == ProjectedHandoverV2Contract.SupportedSchemaVersion)
        {
            ProjectedHandoverV2Document v2Doc;
            try
            {
                v2Doc = ProjectedHandoverV2Parser.ParseObject(root, ExpectedVerticalSchema, file.FullPath);
            }
            catch (ProjectedHandoverV2ValidationException ex)
            {
                throw new KanizuBootstrapPreflightException(
                    MapV2ValidationCode(ex.Code, "BS-HO-VERTICAL-V2-INVALID"),
                    $"Declared projected v2 vertical circulation handover '{file.FullPath}' failed validation: {ex.Message}",
                    ex);
            }

            ValidateV2HandoverAgainstManifest(v2Doc, root, manifest, file.FullPath, "vertical-circulation", result);
            result.ValidatedVerticalV2 = v2Doc;
            return;
        }

        VerticalCirculationDocument doc;
        try
        {
            doc = VerticalCirculationParser.ParseJson(json, file.FullPath);
        }
        catch (Exception ex) when (ex is InvalidDataException || ex is JsonException || ex is ArgumentException)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-VERTICAL-INVALID",
                $"Declared vertical circulation handover '{file.FullPath}' failed validation: {ex.Message}",
                ex);
        }

        ValidateVerticalSemantics(doc, root, manifest, file.FullPath);
        result.ValidatedVerticalV1 = doc;
    }

    private static bool RequiresVersion2ByFilename(ResolvedBootstrapFile file)
    {
        string candidate = !string.IsNullOrWhiteSpace(file.RelativePath) ? file.RelativePath : file.FullPath;
        return candidate.EndsWith(".v2.json", StringComparison.OrdinalIgnoreCase);
    }

    private static string MapV2ValidationCode(string parserCode, string fallback) =>
        string.IsNullOrWhiteSpace(parserCode) ? fallback : "BS-HO-" + parserCode;

    private static void ValidateV2HandoverAgainstManifest(
        ProjectedHandoverV2Document doc,
        JObject root,
        KanizuBootstrapManifest manifest,
        string filePath,
        string handoverKind,
        KanizuBootstrapHandoverPreflightResult result)
    {
        ValidateStationIdentity(root, doc.StationName, manifest, filePath, handoverKind);

        int manifestEpsg = manifest.Crs?.ProjectEpsg ?? 0;
        if (manifestEpsg > 0 && doc.Frame.Epsg != (uint)manifestEpsg)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-EPSG-MISMATCH",
                $"Handover '{filePath}' ({handoverKind}) uses projected EPSG:{doc.Frame.Epsg}, which does not match manifest crs.projectEpsg EPSG:{manifestEpsg}.");
        }

        if (manifest.ModelId is not null)
        {
            string expectedModel = manifest.ModelId.Trim();
            string actualModel = doc.Model.Trim();
            if (!string.Equals(actualModel, expectedModel, StringComparison.OrdinalIgnoreCase))
            {
                throw new KanizuBootstrapPreflightException(
                    "BS-HO-MODEL-MISMATCH",
                    $"Handover '{filePath}' ({handoverKind}) declares model '{actualModel}', which does not match manifest modelId '{expectedModel}'.");
            }
        }

        List<string> errors = new();

        // Validate every v2 level element against manifest levels and collect sync.adopts.
        foreach (ProjectedLevelElement levelEl in doc.Levels)
        {
            KanizuBootstrapLevel? manifestLevel = ResolveManifestLevelForV2Label(levelEl.Level, manifest, errors, $"level '{levelEl.SyncKey}'");
            if (manifestLevel is null)
            {
                continue;
            }

            if (Math.Abs(levelEl.ElevationMeters - manifestLevel.ElevationTpM) > 0.01d)
            {
                errors.Add(
                    $"Level '{levelEl.Level}' ({levelEl.SyncKey}) elevation_m ({levelEl.ElevationMeters:F4} m) differs from manifest level '{manifestLevel.Name}' elevationTpM ({manifestLevel.ElevationTpM:F4} m).");
            }

            if (!string.IsNullOrWhiteSpace(levelEl.Sync.Adopts))
            {
                string manifestLevelId = manifestLevel.Id.Trim();
                string adoptUid = levelEl.Sync.Adopts!.Trim();
                if (result.LevelAdoptsByManifestLevelId.TryGetValue(manifestLevelId, out string? existingAdopt)
                    && !string.Equals(existingAdopt, adoptUid, StringComparison.Ordinal))
                {
                    errors.Add(
                        $"Conflicting sync.adopts values ('{existingAdopt}' vs '{adoptUid}') resolved to manifest level '{manifestLevelId}'.");
                }
                else
                {
                    result.LevelAdoptsByManifestLevelId[manifestLevelId] = adoptUid;
                }
            }
        }

        // Validate every element's level reference (and upper_level / stops / stop_doors / branch_floor) against manifest levels.
        foreach (ProjectedHandoverElement el in doc.Elements)
        {
            if (el is ProjectedLevelElement)
            {
                continue;
            }

            KanizuBootstrapLevel? elementLevel = ResolveManifestLevelForV2Label(el.Level, manifest, errors, $"{el.Kind} '{el.SyncKey}'");

            if (el is ProjectedEscalatorElement esc && !string.IsNullOrWhiteSpace(esc.UpperLevel))
            {
                ResolveManifestLevelForV2Label(esc.UpperLevel, manifest, errors, $"escalator '{esc.SyncKey}' upper_level");
            }
            else if (el is ProjectedShaftElement shaft)
            {
                foreach (string stop in shaft.Stops)
                {
                    ResolveManifestLevelForV2Label(stop, manifest, errors, $"shaft '{shaft.SyncKey}' stop");
                }

                foreach (string stopDoorLevel in shaft.StopDoors.Keys)
                {
                    ResolveManifestLevelForV2Label(stopDoorLevel, manifest, errors, $"shaft '{shaft.SyncKey}' stop_doors");
                }
            }
            else if (el is ProjectedAssemblyElement asm)
            {
                // F:<ordinal> endpoints must name one manifest level and agree with the flight heights above
                // the assembly's level; an unresolved base level is already reported above.
                if (elementLevel is not null)
                {
                    errors.AddRange(ProjectedHandoverV2BuildRules.CheckFloorEndpoints(
                        asm,
                        elementLevel.ElevationTpM,
                        manifest.Levels.Select(l => (l.Ordinal, l.ElevationTpM)).ToList()));
                }

                foreach (ProjectedAssemblyLanding landing in asm.Landings.Values)
                {
                    if (!string.IsNullOrWhiteSpace(landing.BranchFloor))
                    {
                        ResolveManifestLevelForV2Label(
                            landing.BranchFloor,
                            manifest,
                            errors,
                            $"assembly '{asm.SyncKey}' landing '{landing.Label}' branch_floor");
                    }
                }
            }
        }

        if (errors.Count > 0)
        {
            throw new KanizuBootstrapPreflightException(
                doc.IsStationShell ? "BS-HO-SHELL-SEMANTIC" : "BS-HO-VERTICAL-SEMANTIC",
                $"Projected v2 handover '{filePath}' ({handoverKind}) failed manifest preflight validation: {FormatErrorList(errors)}");
        }
    }

    private static KanizuBootstrapLevel? ResolveManifestLevelForV2Label(
        string label,
        KanizuBootstrapManifest manifest,
        List<string> errors,
        string ownerDesc)
    {
        string trimmed = (label ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            errors.Add($"{ownerDesc} has an empty level label.");
            return null;
        }

        // Priority 1: explicit manifest levels[].handoverLabels
        List<KanizuBootstrapLevel> byHandoverLabel = manifest.Levels
            .Where(l => l.HandoverLabels is not null
                && l.HandoverLabels.Any(hl => string.Equals((hl ?? string.Empty).Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (byHandoverLabel.Count == 1)
        {
            return byHandoverLabel[0];
        }

        if (byHandoverLabel.Count > 1)
        {
            errors.Add($"{ownerDesc} level '{trimmed}' ambiguously matches {byHandoverLabel.Count} manifest levels by handoverLabels.");
            return null;
        }

        // Priority 2: exact manifest levels[].id (or "level:<label>")
        string prefixed = trimmed.StartsWith("level:", StringComparison.OrdinalIgnoreCase) ? trimmed : "level:" + trimmed;
        List<KanizuBootstrapLevel> byId = manifest.Levels
            .Where(l => string.Equals(l.Id.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(l.Id.Trim(), prefixed, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (byId.Count == 1)
        {
            return byId[0];
        }

        if (byId.Count > 1)
        {
            errors.Add($"{ownerDesc} level '{trimmed}' ambiguously matches {byId.Count} manifest levels by id.");
            return null;
        }

        // Priority 3: exact manifest levels[].name
        List<KanizuBootstrapLevel> byName = manifest.Levels
            .Where(l => string.Equals(l.Name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (byName.Count == 1)
        {
            return byName[0];
        }

        if (byName.Count > 1)
        {
            errors.Add($"{ownerDesc} level '{trimmed}' ambiguously matches {byName.Count} manifest levels by name.");
            return null;
        }

        errors.Add($"{ownerDesc} references handover level '{trimmed}', which does not resolve to any level in kanizu-bootstrap.json.");
        return null;
    }

    private static void ValidateCrossDocumentConsistency(
        KanizuBootstrapHandoverPreflightResult result,
        KanizuBootstrapManifest manifest)
    {
        bool hasAnyV1 = result.ValidatedShellV1 is not null || result.ValidatedVerticalV1 is not null;
        bool hasAnyV2 = result.ValidatedShellV2 is not null || result.ValidatedVerticalV2 is not null;
        if (hasAnyV1 && hasAnyV2)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-VERSION-MIXED",
                "Cannot mix schema_version 1 and schema_version 2 handover files in the same bootstrap sync.");
        }

        if (result.ValidatedShellV2 is null || result.ValidatedVerticalV2 is null)
        {
            return;
        }

        ProjectedHandoverV2Document shell = result.ValidatedShellV2;
        ProjectedHandoverV2Document vert = result.ValidatedVerticalV2;

        if (!string.Equals(shell.StationName.Trim(), vert.StationName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-STATION-MISMATCH",
                $"Shell v2 station_name '{shell.StationName}' does not match vertical v2 station_name '{vert.StationName}'.");
        }

        if (!string.Equals(shell.Model.Trim(), vert.Model.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-MODEL-MISMATCH",
                $"Shell v2 model '{shell.Model}' does not match vertical v2 model '{vert.Model}'.");
        }

        if (shell.Seq != vert.Seq)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-SEQ-MISMATCH",
                $"Shell v2 seq ({shell.Seq}) does not match vertical v2 seq ({vert.Seq}).");
        }

        if (shell.Frame.Epsg != vert.Frame.Epsg
            || !string.Equals(shell.Frame.Kind, vert.Frame.Kind, StringComparison.Ordinal)
            || !string.Equals(shell.Frame.HeightBasis, vert.Frame.HeightBasis, StringComparison.Ordinal)
            || Math.Abs(shell.Frame.QuantumMeters - vert.Frame.QuantumMeters) > 1e-12d
            || Math.Abs(shell.Frame.EqTolMeters - vert.Frame.EqTolMeters) > 1e-12d
            || !RevitFramesMatch(shell.Frame.RevitFrame, vert.Frame.RevitFrame))
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-FRAME-MISMATCH",
                $"Shell v2 frame (EPSG:{shell.Frame.Epsg}, kind='{shell.Frame.Kind}') does not match vertical v2 frame (EPSG:{vert.Frame.Epsg}, kind='{vert.Frame.Kind}').");
        }

        // Verify no duplicate sync.key collides across the shell + vertical pair.
        foreach (ProjectedHandoverElement vertEl in vert.Elements)
        {
            if (shell.ElementsBySyncKey.ContainsKey(vertEl.SyncKey))
            {
                throw new KanizuBootstrapPreflightException(
                    "BS-HO-DUPLICATE-KEY",
                    $"Duplicate sync.key '{vertEl.SyncKey}' appears in both station-shell v2 and vertical-circulation v2.");
            }
        }
    }

    private static bool RevitFramesMatch(ProjectedHandoverRevitFrame? a, ProjectedHandoverRevitFrame? b)
    {
        if (a is null && b is null)
        {
            return true;
        }

        if (a is null || b is null)
        {
            return false;
        }

        return a.Epsg == b.Epsg
            && Math.Abs(a.EastWestFeet - b.EastWestFeet) <= 1e-9d
            && Math.Abs(a.NorthSouthFeet - b.NorthSouthFeet) <= 1e-9d
            && Math.Abs(a.ElevationFeet - b.ElevationFeet) <= 1e-9d
            && Math.Abs(a.AngleRadians - b.AngleRadians) <= 1e-9d
            && string.Equals(a.Location, b.Location, StringComparison.Ordinal);
    }

    private static void ValidateStationIdentity(
        JObject root,
        string parsedStationName,
        KanizuBootstrapManifest manifest,
        string filePath,
        string handoverKind)
    {
        string? handoverStationUuid = root["station_uuid"]?.Type == JTokenType.String
            ? root["station_uuid"]!.Value<string>()?.Trim()
            : null;
        if (!string.IsNullOrWhiteSpace(handoverStationUuid)
            && !string.IsNullOrWhiteSpace(manifest.StationUuid)
            && !string.Equals(handoverStationUuid, manifest.StationUuid!.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-STATION-MISMATCH",
                $"Handover '{filePath}' ({handoverKind}) declares station_uuid '{handoverStationUuid}', which does not match manifest stationUuid '{manifest.StationUuid}'.");
        }

        string? handoverStationId = root["station_id"]?.Type == JTokenType.String
            ? root["station_id"]!.Value<string>()?.Trim()
            : null;
        if (!string.IsNullOrWhiteSpace(handoverStationId)
            && !string.Equals(handoverStationId, manifest.StationId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-STATION-MISMATCH",
                $"Handover '{filePath}' ({handoverKind}) declares station_id '{handoverStationId}', which does not match manifest stationId '{manifest.StationId}'.");
        }

        string trimmedName = (parsedStationName ?? string.Empty).Trim();
        if (trimmedName.Length == 0)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-STATION-MISMATCH",
                $"Handover '{filePath}' ({handoverKind}) is missing station_name and cannot be verified against manifest station '{manifest.StationName}' ({manifest.StationId}).");
        }

        bool matchesManifest =
            string.Equals(trimmedName, manifest.StationName.Trim(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmedName, manifest.StationId.Trim(), StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(manifest.StationNameJa)
                && string.Equals(trimmedName, manifest.StationNameJa!.Trim(), StringComparison.OrdinalIgnoreCase));

        if (!matchesManifest)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-STATION-MISMATCH",
                $"Handover '{filePath}' ({handoverKind}) station_name '{trimmedName}' does not match manifest station '{manifest.StationName}' (id='{manifest.StationId}').");
        }
    }

    private static void ValidateShellSemantics(
        StationShellDocument shell,
        JObject root,
        KanizuBootstrapManifest manifest,
        string filePath)
    {
        ValidateStationIdentity(root, shell.StationName, manifest, filePath, "station-shell");

        List<string> errors = new();
        ValidateOrigin(shell.OriginWgs84, shell.OriginTpMeters, errors);

        ResolveHandoverLevelsAgainstManifest(
            shell.Levels,
            manifest,
            out HashSet<string> handoverLevelIds,
            out Dictionary<string, long> manifestLevelByHandoverId,
            errors);

        // F10: Enforce canonical ID uniqueness across ALL shell element kinds (walls, openings, ticket_gates).
        Dictionary<string, string> allCanonicalIds = new(StringComparer.Ordinal);
        Dictionary<string, StationShellWall> wallsById = new(StringComparer.Ordinal);
        foreach (StationShellWall wall in shell.Walls)
        {
            if (allCanonicalIds.TryGetValue(wall.Id, out string? existingKind))
            {
                errors.Add($"Duplicate canonical id '{wall.Id}' across shell elements ('{existingKind}' and 'wall').");
            }
            else
            {
                allCanonicalIds[wall.Id] = "wall";
            }

            wallsById[wall.Id] = wall;
            ValidateLevelRef(wall.LevelId, $"wall '{wall.Id}'", handoverLevelIds, manifestLevelByHandoverId, errors);

            if (!IsFiniteVec2(wall.StartXy) || !IsFiniteVec2(wall.EndXy)
                || !IsFinite(wall.LengthMeters) || !IsFinite(wall.ThicknessMeters)
                || !IsFinite(wall.HeightMeters) || !IsFinite(wall.Z0Meters) || !IsFinite(wall.Z1Meters))
            {
                errors.Add($"Wall '{wall.Id}' contains non-finite geometry.");
            }
            else
            {
                double geomLen = (wall.EndXy - wall.StartXy).Length;
                if (geomLen < 0.05d)
                {
                    errors.Add($"Wall '{wall.Id}' has degenerate geometry length ({geomLen:F4} m < 0.05 m).");
                }

                if (wall.ThicknessMeters <= 0.0d || wall.HeightMeters <= 0.0d)
                {
                    errors.Add($"Wall '{wall.Id}' must have positive thickness_m and height_m.");
                }
            }
        }

        foreach (StationShellOpening opening in shell.Openings)
        {
            if (allCanonicalIds.TryGetValue(opening.Id, out string? existingKind))
            {
                errors.Add($"Duplicate canonical id '{opening.Id}' across shell elements ('{existingKind}' and 'opening').");
            }
            else
            {
                allCanonicalIds[opening.Id] = "opening";
            }

            ValidateLevelRef(opening.LevelId, $"opening '{opening.Id}'", handoverLevelIds, manifestLevelByHandoverId, errors);

            if (string.IsNullOrWhiteSpace(opening.HostWallId))
            {
                errors.Add($"Opening '{opening.Id}' is missing required host_wall_id.");
            }
            else if (!wallsById.TryGetValue(opening.HostWallId!, out StationShellWall? hostWall))
            {
                errors.Add($"Opening '{opening.Id}' references missing host_wall_id '{opening.HostWallId}'.");
            }
            else if (manifestLevelByHandoverId.TryGetValue(opening.LevelId, out long openManifestLvl)
                && manifestLevelByHandoverId.TryGetValue(hostWall.LevelId, out long hostManifestLvl)
                && openManifestLvl != hostManifestLvl)
            {
                errors.Add(
                    $"Opening '{opening.Id}' (level '{opening.LevelId}') references host wall '{hostWall.Id}' on a different level ('{hostWall.LevelId}').");
            }

            if (!IsFiniteVec2(opening.CenterXy) || !IsFiniteVec2(opening.StartXy) || !IsFiniteVec2(opening.EndXy)
                || !IsFinite(opening.WidthMeters) || !IsFinite(opening.HeightMeters) || !IsFinite(opening.SillHeightMeters)
                || (opening.HostWallOffsetMeters.HasValue && !IsFinite(opening.HostWallOffsetMeters.Value)))
            {
                errors.Add($"Opening '{opening.Id}' contains non-finite geometry.");
            }
            else
            {
                double effectiveWidth = opening.WidthMeters > 0.0d
                    ? opening.WidthMeters
                    : (opening.EndXy - opening.StartXy).Length;
                if (effectiveWidth <= 0.0d || opening.HeightMeters <= 0.0d || opening.SillHeightMeters < 0.0d)
                {
                    errors.Add($"Opening '{opening.Id}' must have positive width and height and non-negative sill_height_m.");
                }
            }
        }

        foreach (StationShellTicketGate gate in shell.TicketGates)
        {
            if (allCanonicalIds.TryGetValue(gate.Id, out string? existingKind))
            {
                errors.Add($"Duplicate canonical id '{gate.Id}' across shell elements ('{existingKind}' and 'ticket_gate').");
            }
            else
            {
                allCanonicalIds[gate.Id] = "ticket_gate";
            }

            ValidateLevelRef(gate.LevelId, $"ticket_gate '{gate.Id}'", handoverLevelIds, manifestLevelByHandoverId, errors);

            if (!IsFiniteObb(gate.Obb)
                || !IsFinite(gate.WidthMeters) || gate.WidthMeters <= 0.0d
                || !IsFinite(gate.DepthMeters) || gate.DepthMeters <= 0.0d
                || !IsFinite(gate.HeightMeters) || gate.HeightMeters <= 0.0d
                || gate.LaneCount < 1)
            {
                errors.Add($"Ticket gate '{gate.Id}' contains invalid or non-finite geometry.");
            }
        }

        if (errors.Count > 0)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-SHELL-SEMANTIC",
                $"Station shell handover '{filePath}' failed semantic preflight validation: {FormatErrorList(errors)}");
        }
    }

    private static void ValidateVerticalSemantics(
        VerticalCirculationDocument vert,
        JObject root,
        KanizuBootstrapManifest manifest,
        string filePath)
    {
        ValidateStationIdentity(root, vert.StationName, manifest, filePath, "vertical-circulation");

        List<string> errors = new();
        ValidateOrigin(vert.OriginWgs84, vert.OriginTpMeters, errors);

        ResolveHandoverLevelsAgainstManifest(
            vert.Levels,
            manifest,
            out HashSet<string> handoverLevelIds,
            out Dictionary<string, long> manifestLevelByHandoverId,
            errors);

        // F10: Enforce canonical ID uniqueness across ALL vertical element kinds (flights, shafts, voided_openings).
        Dictionary<string, string> allCanonicalIds = new(StringComparer.Ordinal);
        HashSet<string> flightIds = new(StringComparer.Ordinal);
        foreach (VerticalCirculationFlight flight in vert.Flights)
        {
            if (!flightIds.Add(flight.Id))
            {
                errors.Add($"Duplicate flight id '{flight.Id}'.");
            }
            else if (allCanonicalIds.TryGetValue(flight.Id, out string? existingKind))
            {
                errors.Add($"Duplicate canonical id '{flight.Id}' across vertical elements ('{existingKind}' and 'flight').");
            }
            else
            {
                allCanonicalIds[flight.Id] = "flight";
            }

            ValidateLevelRef(flight.LowerLevelId, $"flight '{flight.Id}' lower_level_id", handoverLevelIds, manifestLevelByHandoverId, errors);
            if (!string.IsNullOrWhiteSpace(flight.UpperLevelId))
            {
                ValidateLevelRef(flight.UpperLevelId!, $"flight '{flight.Id}' upper_level_id", handoverLevelIds, manifestLevelByHandoverId, errors);
            }

            if (!IsFinite(flight.Z0Meters) || !IsFinite(flight.Z1Meters)
                || !IsFiniteObb(flight.Obb)
                || !AreAllFinite(flight.OutlineRingXy) || !AreAllFinite(flight.OutlineRingWgs84)
                || !IsFinite(flight.UpperBridgeSMeters))
            {
                errors.Add($"Flight '{flight.Id}' contains invalid or non-finite geometry.");
            }

            if (flight.LSpec is not null
                && (!IsFiniteVec2(flight.LSpec.CornerCenter)
                    || !IsFiniteVec2(flight.LSpec.U1) || !IsFiniteVec2(flight.LSpec.U2)
                    || !IsFinite(flight.LSpec.Len1Meters) || flight.LSpec.Len1Meters <= 0.0d
                    || !IsFinite(flight.LSpec.W1Meters) || flight.LSpec.W1Meters <= 0.0d
                    || !IsFinite(flight.LSpec.Len2Meters) || flight.LSpec.Len2Meters <= 0.0d
                    || !IsFinite(flight.LSpec.W2Meters) || flight.LSpec.W2Meters <= 0.0d))
            {
                errors.Add($"Flight '{flight.Id}' has invalid or non-finite l_spec geometry.");
            }

            if (flight.USpec is not null
                && (!IsFiniteObb(flight.USpec.Obb)
                    || !IsFinite(flight.USpec.SLandingStartMeters)
                    || !IsFinite(flight.USpec.TSlotLoMeters)
                    || !IsFinite(flight.USpec.TSlotHiMeters)))
            {
                errors.Add($"Flight '{flight.Id}' has invalid or non-finite u_spec geometry.");
            }
        }

        HashSet<string> shaftIds = new(StringComparer.Ordinal);
        foreach (VerticalCirculationShaft shaft in vert.Shafts)
        {
            if (!shaftIds.Add(shaft.Id))
            {
                errors.Add($"Duplicate shaft id '{shaft.Id}'.");
            }
            else if (allCanonicalIds.TryGetValue(shaft.Id, out string? existingKind))
            {
                errors.Add($"Duplicate canonical id '{shaft.Id}' across vertical elements ('{existingKind}' and 'shaft').");
            }
            else
            {
                allCanonicalIds[shaft.Id] = "shaft";
            }

            if (shaft.StopLevelIds.Count == 0)
            {
                errors.Add($"Shaft '{shaft.Id}' must declare at least one stop_level_ids entry.");
            }
            else
            {
                foreach (string stopLevelId in shaft.StopLevelIds)
                {
                    ValidateLevelRef(stopLevelId, $"shaft '{shaft.Id}' stop_level_id", handoverLevelIds, manifestLevelByHandoverId, errors);
                }
            }

            foreach (VerticalCirculationStopDoor stopDoor in shaft.StopDoors)
            {
                ValidateLevelRef(stopDoor.LevelId, $"shaft '{shaft.Id}' stop_door", handoverLevelIds, manifestLevelByHandoverId, errors);
                if (!IsFiniteVec2(stopDoor.DoorFacingXy))
                {
                    errors.Add($"Shaft '{shaft.Id}' stop_door on '{stopDoor.LevelId}' has non-finite door_facing_xy.");
                }
            }

            if (!IsFinite(shaft.MinZMeters) || !IsFinite(shaft.MaxZMeters)
                || !IsFiniteObb(shaft.Obb)
                || !AreAllFinite(shaft.OutlineRingXy) || !AreAllFinite(shaft.OutlineRingWgs84)
                || (shaft.DoorFacingXy.HasValue && !IsFiniteVec2(shaft.DoorFacingXy.Value)))
            {
                errors.Add($"Shaft '{shaft.Id}' contains invalid or non-finite geometry.");
            }
        }

        HashSet<string> voidIds = new(StringComparer.Ordinal);
        foreach (VerticalCirculationVoid voidOpening in vert.VoidedOpenings)
        {
            if (!voidIds.Add(voidOpening.Id))
            {
                errors.Add($"Duplicate voided_opening id '{voidOpening.Id}'.");
            }
            else if (allCanonicalIds.TryGetValue(voidOpening.Id, out string? existingKind))
            {
                errors.Add($"Duplicate canonical id '{voidOpening.Id}' across vertical elements ('{existingKind}' and 'voided_opening').");
            }
            else
            {
                allCanonicalIds[voidOpening.Id] = "voided_opening";
            }

            ValidateLevelRef(voidOpening.LevelId, $"voided_opening '{voidOpening.Id}'", handoverLevelIds, manifestLevelByHandoverId, errors);

            if (!string.IsNullOrWhiteSpace(voidOpening.SourceFlightId) && !flightIds.Contains(voidOpening.SourceFlightId!))
            {
                errors.Add($"Voided opening '{voidOpening.Id}' references missing source_flight_id '{voidOpening.SourceFlightId}'.");
            }

            if (!string.IsNullOrWhiteSpace(voidOpening.SourceShaftId) && !shaftIds.Contains(voidOpening.SourceShaftId!))
            {
                errors.Add($"Voided opening '{voidOpening.Id}' references missing source_shaft_id '{voidOpening.SourceShaftId}'.");
            }

            bool hasValidRing = (voidOpening.RingXy.Count >= 3 && AreAllFinite(voidOpening.RingXy))
                || (voidOpening.RingWgs84.Count >= 3 && AreAllFinite(voidOpening.RingWgs84));
            if (!hasValidRing || !IsFinite(voidOpening.AreaSquareMeters) || voidOpening.AreaSquareMeters < 0.0d)
            {
                errors.Add($"Voided opening '{voidOpening.Id}' has missing, degenerate, or non-finite boundary ring geometry.");
            }
        }

        if (errors.Count > 0)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-VERTICAL-SEMANTIC",
                $"Vertical circulation handover '{filePath}' failed semantic preflight validation: {FormatErrorList(errors)}");
        }
    }

    private static void ResolveHandoverLevelsAgainstManifest(
        IReadOnlyList<VerticalCirculationLevel> handoverLevels,
        KanizuBootstrapManifest manifest,
        out HashSet<string> handoverLevelIds,
        out Dictionary<string, long> manifestLevelByHandoverId,
        List<string> errors)
    {
        handoverLevelIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        manifestLevelByHandoverId = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        foreach (VerticalCirculationLevel kl in handoverLevels)
        {
            string trimmed = (kl.LevelId ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                errors.Add("Handover levels[] contains an empty level_id.");
                continue;
            }

            if (!handoverLevelIds.Add(trimmed))
            {
                errors.Add($"Duplicate handover level_id '{trimmed}' in levels[].");
            }

            if (!IsFinite(kl.ZMeters) || !IsFinite(kl.TpMeters))
            {
                errors.Add($"Handover level '{trimmed}' has non-finite elevation.");
            }
        }

        double anchorTp = manifest.Anchor?.ElevationTpM ?? 0.0d;
        List<VerticalImportTargetLevel> manifestTargets = new(manifest.Levels.Count);
        Dictionary<string, long> labelOverrides = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < manifest.Levels.Count; i++)
        {
            KanizuBootstrapLevel ml = manifest.Levels[i];
            long syntheticId = i + 1;
            manifestTargets.Add(new VerticalImportTargetLevel(
                elementId: syntheticId,
                uniqueId: ml.Id.Trim(),
                name: ml.Name.Trim(),
                elevationMeters: ml.ElevationTpM - anchorTp,
                gisLevelId: ml.Id.Trim(),
                shortName: ml.Name.Trim(),
                ordinal: ml.Ordinal));

            if (ml.HandoverLabels is not null)
            {
                foreach (string label in ml.HandoverLabels)
                {
                    if (!string.IsNullOrWhiteSpace(label))
                    {
                        labelOverrides[label.Trim()] = syntheticId;
                    }
                }
            }
        }

        Dictionary<string, long> exactOverrides = new(StringComparer.Ordinal);
        foreach (VerticalCirculationLevel kl in handoverLevels)
        {
            if (labelOverrides.TryGetValue(kl.LevelId.Trim(), out long byLabel))
            {
                exactOverrides[kl.LevelId] = byLabel;
            }
            else if (!string.IsNullOrWhiteSpace(kl.Name) && labelOverrides.TryGetValue(kl.Name.Trim(), out long byNameLabel))
            {
                exactOverrides[kl.LevelId] = byNameLabel;
            }
        }

        IReadOnlyList<VerticalImportLevelMatch> matches = VerticalImportLevelMatcher.MatchLevels(
            handoverLevels,
            manifestTargets,
            exactOverrides.Count > 0 ? exactOverrides : null);

        foreach (VerticalImportLevelMatch match in matches)
        {
            if (match.IsMatched && match.TargetLevel is not null)
            {
                manifestLevelByHandoverId[match.KanizuLevel.LevelId.Trim()] = match.TargetLevel.ElementId;
            }
        }
    }

    private static void ValidateLevelRef(
        string levelId,
        string ownerDescription,
        HashSet<string> handoverLevelIds,
        Dictionary<string, long> manifestLevelByHandoverId,
        List<string> errors)
    {
        string trimmed = (levelId ?? string.Empty).Trim();
        if (trimmed.Length == 0 || !handoverLevelIds.Contains(trimmed))
        {
            errors.Add($"{ownerDescription} references unknown handover level_id '{levelId}'.");
            return;
        }

        if (!manifestLevelByHandoverId.ContainsKey(trimmed))
        {
            errors.Add($"{ownerDescription} references handover level '{levelId}', which does not resolve to any level in kanizu-bootstrap.json.");
        }
    }

    private static void ValidateOrigin(VerticalCirculationOrigin origin, double originTpMeters, List<string> errors)
    {
        if (!IsFinite(origin.Lon) || origin.Lon < -180.0d || origin.Lon > 180.0d)
        {
            errors.Add($"origin_wgs84.lon ({origin.Lon}) must be finite in [-180, 180].");
        }

        if (!IsFinite(origin.Lat) || origin.Lat < -90.0d || origin.Lat > 90.0d)
        {
            errors.Add($"origin_wgs84.lat ({origin.Lat}) must be finite in [-90, 90].");
        }

        if (!IsFinite(origin.HeightMeters) || !IsFinite(originTpMeters))
        {
            errors.Add("origin_wgs84.height_m and origin_tp_m must be finite numbers.");
        }
    }

    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

    private static bool IsFiniteVec2(Vec2D v) => IsFinite(v.X) && IsFinite(v.Y);

    private static bool IsFiniteObb(VerticalCirculationObb obb) =>
        obb is not null
        && IsFiniteVec2(obb.CenterXy)
        && IsFiniteVec2(obb.UAxis)
        && IsFiniteVec2(obb.VAxis)
        && obb.UAxis.Length >= 1e-6d
        && obb.VAxis.Length >= 1e-6d
        && IsFinite(obb.HalfLenMeters) && obb.HalfLenMeters > 0.0d
        && IsFinite(obb.HalfWidthMeters) && obb.HalfWidthMeters > 0.0d;

    private static bool AreAllFinite(IReadOnlyList<Vec2D> ring)
    {
        for (int i = 0; i < ring.Count; i++)
        {
            if (!IsFiniteVec2(ring[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static string FormatErrorList(List<string> errors)
    {
        string summary = string.Join("; ", errors.Take(5));
        if (errors.Count > 5)
        {
            summary += $" (+{errors.Count - 5} more)";
        }

        return summary + ".";
    }

    private static (string Json, JObject Root) ReadAndParseStrictJson(
        ResolvedBootstrapFile file,
        string fieldName,
        string expectedSchema)
    {
        if (file.IsBlank || string.IsNullOrWhiteSpace(file.FullPath))
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-BLANK",
                $"Declared enabled handover '{fieldName}' ({expectedSchema}) has a blank path.");
        }

        if (!file.Exists || !BootstrapInputSnapshot.FileExists(file.FullPath))
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-MISSING",
                $"Declared enabled handover '{fieldName}' ('{file.RelativePath}') was not found at '{file.FullPath}'.");
        }

        string json;
        try
        {
            json = BootstrapInputSnapshot.ReadAllText(file.FullPath);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-UNREADABLE",
                $"Declared enabled handover '{fieldName}' at '{file.FullPath}' could not be read: {ex.Message}",
                ex);
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-EMPTY",
                $"Declared enabled handover '{fieldName}' at '{file.FullPath}' is empty.");
        }

        try
        {
            JObject root = KanizuStrictJson.ParseObject(json);
            return (json, root);
        }
        catch (JsonException ex)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-JSON",
                $"Declared enabled handover '{fieldName}' at '{file.FullPath}' contains invalid JSON or duplicate properties: {ex.Message}",
                ex);
        }
    }

    private static int ValidateEnvelopeHeader(JObject root, string path, string expectedSchema, bool requiresVersion2)
    {
        JToken? schemaToken = root["schema"];
        if (schemaToken is null || schemaToken.Type != JTokenType.String || string.IsNullOrWhiteSpace(schemaToken.Value<string>()))
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-SCHEMA",
                $"Handover '{path}' is missing required string field 'schema' (expected '{expectedSchema}').");
        }

        string actualSchema = schemaToken.Value<string>()!.Trim();
        if (!string.Equals(actualSchema, expectedSchema, StringComparison.Ordinal))
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-SCHEMA",
                $"Handover '{path}' has unexpected schema '{actualSchema}' (expected '{expectedSchema}').");
        }

        JToken? versionToken = root["schema_version"];
        if (versionToken is null || versionToken.Type != JTokenType.Integer)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-VERSION",
                requiresVersion2
                    ? $"Handover '{path}' is missing integer field 'schema_version' (required: 2)."
                    : $"Handover '{path}' is missing integer field 'schema_version' (supported: 1 or 2).");
        }

        int version = versionToken.Value<int>();
        if (requiresVersion2 && version != ProjectedHandoverV2Contract.SupportedSchemaVersion)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-VERSION",
                $"Declared .v2.json handover '{path}' ({expectedSchema}) has schema_version {version}; .v2.json files require integer schema_version 2.");
        }

        if (version != 1 && version != ProjectedHandoverV2Contract.SupportedSchemaVersion)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-VERSION",
                $"Handover '{path}' ({expectedSchema}) has unsupported schema_version {version} (supported: 1 or 2).");
        }

        return version;
    }
}
