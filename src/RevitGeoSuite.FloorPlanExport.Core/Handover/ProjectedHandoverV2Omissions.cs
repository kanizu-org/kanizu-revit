using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using RevitGeoSuite.Core.Storage;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using static RevitGeoSuite.FloorPlanExport.Core.Handover.ProjectedV2PreservationReasons;

namespace RevitGeoSuite.FloorPlanExport.Core.Handover;

public static class ProjectedV2PreservationReasons
{
    public const string IncompleteScope = "incomplete-scope";
    public const string UnverifiedStreamIdentity = "unverified-stream-identity";
    public const string AmbiguousStreamIdentity = "ambiguous-stream-identity";
    public const string MissingStreamBaseline = "missing-stream-baseline";
    public const string NonMonotonicSeq = "non-monotonic-seq";
    public const string Suppressed = "suppressed";
    public const string RevitStewardedLevel = "revit-stewarded-level";
    public const string AmbiguousBindingIdentity = "ambiguous-binding-identity";
    public const string BindingKindMismatch = "binding-kind-mismatch";
    public const string OutOfScopeKind = "out-of-scope-kind";
    public const string AlreadyMissing = "already-missing";
    public const string PartialCompositeMissing = "partial-composite-missing";
    public const string OwnershipMismatch = "ownership-mismatch";
    public const string WorksharedDocument = "workshared-document";
    public const string Pinned = "pinned";
    public const string InGroup = "in-group";
    public const string InDesignOption = "in-design-option";
    public const string UnverifiedEditState = "unverified-edit-state";
    public const string UserModified = "user-modified";
    public const string HasActiveDependent = "has-active-dependent";
    public const string HasProtectedDependent = "has-protected-dependent";
}

public sealed class PlannedProjectedV2Deletion
{
    public PlannedProjectedV2Deletion(string syncKey, string schema, string kind, string diagnosticId,
        string levelUniqueId, IReadOnlyList<string> revitUniqueIdsToDelete, ulong lastSeq)
    {
        SyncKey = syncKey;
        Schema = schema;
        Kind = kind;
        DiagnosticId = diagnosticId;
        LevelUniqueId = levelUniqueId;
        RevitUniqueIdsToDelete = Array.AsReadOnly(revitUniqueIdsToDelete.ToArray());
        LastSeq = lastSeq;
    }

    public string SyncKey { get; }
    public string Schema { get; }
    public string Kind { get; }
    public string DiagnosticId { get; }
    public string LevelUniqueId { get; }
    public IReadOnlyList<string> RevitUniqueIdsToDelete { get; }
    public ulong LastSeq { get; }
    public int PhysicalElementCount => RevitUniqueIdsToDelete.Count;
}

public sealed class PreservedOmittedV2Element
{
    public PreservedOmittedV2Element(string syncKey, string schema, string kind, string diagnosticId,
        string levelUniqueId, IReadOnlyList<string> liveRevitUniqueIds, string reasonCode, string reasonDetail)
    {
        SyncKey = syncKey;
        Schema = schema;
        Kind = kind;
        DiagnosticId = diagnosticId;
        LevelUniqueId = levelUniqueId;
        LiveRevitUniqueIds = Array.AsReadOnly(liveRevitUniqueIds.ToArray());
        ReasonCode = reasonCode;
        ReasonDetail = reasonDetail;
    }

    public string SyncKey { get; }
    public string Schema { get; }
    public string Kind { get; }
    public string DiagnosticId { get; }
    public string LevelUniqueId { get; }
    public IReadOnlyList<string> LiveRevitUniqueIds { get; }
    public string ReasonCode { get; }
    public string ReasonDetail { get; }
}

public sealed class BlockedUpdateCascadeDependency
{
    public BlockedUpdateCascadeDependency(string hostSyncKey, string hostKind, string dependentSyncKey,
        string dependentKind, string dependentUniqueId)
    {
        HostSyncKey = hostSyncKey;
        HostKind = hostKind;
        DependentSyncKey = dependentSyncKey;
        DependentKind = dependentKind;
        DependentUniqueId = dependentUniqueId;
    }

    public string HostSyncKey { get; }
    public string HostKind { get; }
    public string DependentSyncKey { get; }
    public string DependentKind { get; }
    public string DependentUniqueId { get; }
}

public static partial class ProjectedHandoverV2Planner
{
    private static string? StreamGate(ProjectedHandoverV2Plan plan, KanizuSyncBindingStorePayload bindings, bool established)
    {
        if (!established || plan.StationUuid.Length == 0 || plan.ModelId.Length == 0) return UnverifiedStreamIdentity;
        if (!plan.Document.Scope.Complete) return IncompleteScope;
        var stream = bindings.FindUniqueStreamState(plan.StationUuid, plan.ModelId, plan.Document.Schema, out bool ambiguous);
        if (ambiguous) return AmbiguousStreamIdentity;
        if (stream is null) return MissingStreamBaseline;
        return plan.Document.Seq <= stream.LastSeq ? NonMonotonicSeq : null;
    }

    private static void EvaluateOmissions(ProjectedHandoverV2Plan plan, KanizuSyncBindingStorePayload bindings,
        bool established, Func<string, LiveRevitElementDescriptor?> resolve,
        Dictionary<string, KanizuSyncBindingEntry> outsideClaims, Dictionary<string, HashSet<string>> ownerKeysByUid,
        HashSet<string> ambiguousKeys, List<PlannedProjectedV2Deletion> eligible, List<PreservedOmittedV2Element> kept)
    {
        var doc = plan.Document;
        string? streamReason = StreamGate(plan, bindings, established);
        var incoming = new HashSet<string>(plan.Elements.Select(e => e.SyncKey), StringComparer.Ordinal);
        var suppressed = new HashSet<string>(doc.Suppressed, StringComparer.Ordinal);
        var groups = bindings.GetBindingsForScope(plan.StationUuid, plan.ModelId, doc.Schema)
            .GroupBy(b => (b.SyncKey ?? string.Empty).Trim(), StringComparer.Ordinal)
            .Where(g => !incoming.Contains(g.Key)).OrderBy(g => g.Key, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var prior = group.First();
            string key = group.Key;
            string prefix = ProjectedHandoverV2Contract.KeyKind(key) ?? string.Empty;
            string kind = string.IsNullOrWhiteSpace(prior.Kind) ? prefix : prior.Kind.Trim();
            // Even a protected item reports its actual live physical count in the review.
            var bound = group.SelectMany(b => b.GetAllBoundUniqueIds()).Distinct(StringComparer.Ordinal).ToArray();
            var liveIds = bound.Where(uid => resolve(uid) is not null).ToArray();
            string detail = key;
            string? BindingGate()
            {
                if (ambiguousKeys.Contains(key)) return AmbiguousBindingIdentity;
                if (suppressed.Contains(key)) return Suppressed;
                if (kind.Length == 0 || (prefix.Length > 0 && kind != prefix)
                    || !(ProjectedHandoverV2Contract.ShellScopeKinds.Contains(kind) || ProjectedHandoverV2Contract.VerticalScopeKinds.Contains(kind)))
                    return BindingKindMismatch;
                if (kind == "level" || prior.BuildMode == "RevitLevelSteward") return RevitStewardedLevel;
                if (!doc.Scope.Kinds.Contains(kind, StringComparer.Ordinal)) return OutOfScopeKind;
                if (doc.Seq <= prior.LastSeq) return NonMonotonicSeq;
                if (liveIds.Length == 0) return AlreadyMissing;
                if (liveIds.Length != bound.Length) return PartialCompositeMissing;
                foreach (string uid in liveIds)
                {
                    detail = $"{key} ({uid})";
                    var live = resolve(uid)!;
                    if (!IsOwnedByKanizuSync(live, OwnerApplicationIdForSchema(doc.Schema), key, out _)
                        || outsideClaims.ContainsKey(uid) || ownerKeysByUid[uid].Any(other => other != key)) return OwnershipMismatch;
                    if (live.IsWorksharedBlocked) return WorksharedDocument;
                    if (live.IsPinned) return Pinned;
                    if (live.IsInGroup) return InGroup;
                    if (live.IsInDesignOption) return InDesignOption;
                    if (prior.AppliedElementHashes is null || !prior.AppliedElementHashes.TryGetValue(uid, out string? digest)
                        || !ProjectedHandoverV2ElementDigest.IsCurrentVersion(digest)
                        || !ProjectedHandoverV2ElementDigest.IsCurrentVersion(live.LiveElementDigest)) return UnverifiedEditState;
                    if (digest != live.LiveElementDigest) return UserModified;
                }

                return null;
            }

            string? reason = streamReason ?? BindingGate();
            if (reason is null)
                eligible.Add(new PlannedProjectedV2Deletion(key, doc.Schema, kind, prior.DiagnosticId, prior.LevelUniqueId, liveIds, prior.LastSeq));
            else
                kept.Add(new PreservedOmittedV2Element(key, doc.Schema, kind, prior.DiagnosticId, prior.LevelUniqueId,
                    liveIds, reason, $"{detail}: {reason}"));
        }
    }

    // Remove whole bindings in rounds: preserving a vertical void can in turn protect its shell slab.
    private static void PruneDependentHosts(List<PlannedProjectedV2Deletion> eligible, List<PreservedOmittedV2Element> kept,
        Func<string, LiveRevitElementDescriptor?> resolve, Dictionary<string, HashSet<string>> owners, Func<string, bool> delivered)
    {
        int removed;
        do
        {
            var deleting = new HashSet<string>(eligible.SelectMany(e => e.RevitUniqueIdsToDelete), StringComparer.Ordinal);
            removed = eligible.RemoveAll(item =>
            {
                string? dep = item.RevitUniqueIdsToDelete.SelectMany(uid => resolve(uid)!.DependentUniqueIds)
                    .FirstOrDefault(uid => !deleting.Contains(uid));
                if (dep is null) return false;
                string reason = owners.TryGetValue(dep, out var keys) && keys.Any(delivered) ? HasActiveDependent : HasProtectedDependent;
                kept.Add(new PreservedOmittedV2Element(item.SyncKey, item.Schema, item.Kind, item.DiagnosticId,
                    item.LevelUniqueId, item.RevitUniqueIdsToDelete, reason, $"{item.SyncKey}: {reason} ({dep})"));
                return true;
            });
        } while (removed > 0);
    }

    public static string ComputePlanFingerprint(IReadOnlyList<ProjectedHandoverV2Plan> plans)
    {
        var text = new StringBuilder();
        static string Escape(string value) => value.Replace("%", "%25").Replace("|", "%7C").Replace(",", "%2C").Replace("\n", "%0A");
        static string Ids(IEnumerable<string> ids) => string.Join(",", ids.OrderBy(x => x, StringComparer.Ordinal).Select(Escape));
        foreach (var plan in plans.OrderBy(p => p.Document.Schema, StringComparer.Ordinal))
        {
            text.Append($"{Escape(plan.Document.Schema)}|{Escape(plan.StationUuid)}|{Escape(plan.ModelId)}|{plan.Document.Seq.ToString(CultureInfo.InvariantCulture)}|{plan.AllowPlannedDeletions}|{plan.RequiresPlannedDeletionsToApply}\n");
            foreach (var e in plan.Elements.OrderBy(e => e.SyncKey, StringComparer.Ordinal))
                text.Append($"E|{Escape(e.SyncKey)}|{e.Action}|{Ids(e.PreviousUniqueIdsToDelete)}\n");
            foreach (var g in plan.EligibleDeletions.OrderBy(e => e.SyncKey, StringComparer.Ordinal))
                text.Append($"G|{Escape(g.SyncKey)}|{Ids(g.RevitUniqueIdsToDelete)}\n");
            foreach (var d in plan.PlannedDeletions.OrderBy(e => e.SyncKey, StringComparer.Ordinal))
                text.Append($"D|{Escape(d.SyncKey)}|{Ids(d.RevitUniqueIdsToDelete)}\n");
            foreach (var p in plan.PreservedOmittedElements.OrderBy(e => e.SyncKey, StringComparer.Ordinal))
                text.Append($"P|{Escape(p.SyncKey)}|{p.ReasonCode}|{Ids(p.LiveRevitUniqueIds)}\n");
            foreach (var b in plan.BlockedByDisabledPlannedDeletions.OrderBy(b => b.HostSyncKey, StringComparer.Ordinal)
                .ThenBy(b => b.DependentSyncKey, StringComparer.Ordinal).ThenBy(b => b.DependentUniqueId, StringComparer.Ordinal))
                text.Append($"B|{Escape(b.HostSyncKey)}|{Escape(b.DependentSyncKey)}|{Escape(b.DependentUniqueId)}\n");
        }
        return ProjectedHandoverV2ElementDigest.Sha256(text.ToString());
    }

    public static void EnsureMatchesReviewedFingerprint(string expectedFingerprint, IReadOnlyList<ProjectedHandoverV2Plan> actualPlans)
    {
        if (ComputePlanFingerprint(actualPlans) != expectedFingerprint)
            throw new KanizuBootstrapPreflightException("BS-HO-PLAN-DRIFT", "The v2 plan changed since review. Review the bundle again.");
    }
}
