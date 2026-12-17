using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using RevitGeoSuite.Core.Storage;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

namespace RevitGeoSuite.FloorPlanExport.Core.Handover;

public enum HandoverV2TransactionStatus { Started, Committed, RolledBack, Pending, Error }

public sealed class HandoverV2DeletionTarget
{
    public HandoverV2DeletionTarget(string schema, string ownerAppId, string stationUuid, string modelId, string syncKey,
        string kind, IReadOnlyList<string> uniqueIds, bool isPlannedOmission, IReadOnlyDictionary<string, string>? expectedDigestsByUniqueId)
    {
        Schema = schema;
        OwnerAppId = ownerAppId;
        StationUuid = stationUuid;
        ModelId = modelId;
        SyncKey = syncKey;
        Kind = kind;
        UniqueIds = Array.AsReadOnly(uniqueIds.ToArray());
        IsPlannedOmission = isPlannedOmission;
        ExpectedDigestsByUniqueId = expectedDigestsByUniqueId is null ? null : new ReadOnlyDictionary<string, string>(
            expectedDigestsByUniqueId.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));
    }

    public string Schema { get; }
    public string OwnerAppId { get; }
    public string StationUuid { get; }
    public string ModelId { get; }
    public string SyncKey { get; }
    public string Kind { get; }
    public IReadOnlyList<string> UniqueIds { get; }
    public bool IsPlannedOmission { get; }
    public IReadOnlyDictionary<string, string>? ExpectedDigestsByUniqueId { get; }
}

public sealed class HandoverV2DeleteCallResult
{
    public HandoverV2DeleteCallResult(IReadOnlyCollection<string> deletedDependentUniqueIds, IReadOnlyCollection<string> unexpectedElementIds,
        IReadOnlyCollection<string> unauthorizedDependentUniqueIds, bool stillExistsAfterDelete)
    {
        DeletedDependentUniqueIds = Array.AsReadOnly(deletedDependentUniqueIds.ToArray());
        UnexpectedElementIds = Array.AsReadOnly(unexpectedElementIds.ToArray());
        UnauthorizedDependentUniqueIds = Array.AsReadOnly(unauthorizedDependentUniqueIds.ToArray());
        StillExistsAfterDelete = stillExistsAfterDelete;
    }

    public IReadOnlyCollection<string> DeletedDependentUniqueIds { get; }
    public IReadOnlyCollection<string> UnexpectedElementIds { get; }
    public IReadOnlyCollection<string> UnauthorizedDependentUniqueIds { get; }
    public bool StillExistsAfterDelete { get; }
}

public interface IHandoverV2DeletionSession
{
    HandoverV2TransactionStatus Start(string transactionName);
    HandoverV2TransactionStatus GetStatus();
    HandoverV2TransactionStatus Commit();
    HandoverV2TransactionStatus RollBack();
    void VerifyPreDeleteSafety(string ownerAppId, string syncKey, string uniqueId, string? expectedDigest, bool requireUneditedCheck);
    bool ElementExists(string uniqueId);
    HandoverV2DeleteCallResult DeleteElement(string ownerAppId, string syncKey, string uniqueId, ISet<string> allowedDeletionUniqueIds);
}

public sealed class GlobalV2DeletionResult
{
    public GlobalV2DeletionResult(IEnumerable<HandoverV2DeletionTarget> omissions)
    {
        Deleted = Array.AsReadOnly(omissions.ToArray());
    }

    public IReadOnlyList<HandoverV2DeletionTarget> Deleted { get; }
    public int ShellDeletedBindings => Deleted.Count(d => d.Schema == ProjectedHandoverV2Contract.StationShellSchema);
    public int VerticalDeletedBindings => Deleted.Count - ShellDeletedBindings;
    public int ShellDeletedElements => Deleted.Where(d => d.Schema == ProjectedHandoverV2Contract.StationShellSchema).Sum(d => d.UniqueIds.Count);
    public int VerticalDeletedElements => Deleted.Sum(d => d.UniqueIds.Count) - ShellDeletedElements;
}

public static class ProjectedHandoverV2DeletionExecutor
{
    private static int DeleteOrder(string kind) => kind switch
    {
        "opening" => 0, "void" => 1, "gate" => 2, "locker" => 3, "tactile" => 4, "track" => 5,
        "wall" => 6, "slab" => 7, "assembly" => 8, "escalator" => 9, "shaft" => 10, _ => 20,
    };

    private static IEnumerable<HandoverV2DeletionTarget> Targets(ProjectedHandoverV2Plan plan, KanizuSyncBindingStorePayload bindings)
    {
        if (plan.RequiresPlannedDeletionsToApply)
            throw new KanizuBootstrapPreflightException("BS-SYNC-CASCADE-SCOPE", "A blocked deletion preview cannot be executed.");
        string schema = plan.Document.Schema;
        string owner = ProjectedHandoverV2Planner.OwnerApplicationIdForSchema(schema);
        foreach (var update in plan.Elements.Where(e => e.Action == ProjectedV2ElementAction.Update && e.PreviousUniqueIdsToDelete.Count > 0))
            yield return new HandoverV2DeletionTarget(schema, owner, plan.StationUuid, plan.ModelId, update.SyncKey, update.Kind,
                update.PreviousUniqueIdsToDelete, false, null);
        foreach (var omission in plan.PlannedDeletions)
        {
            var binding = bindings.FindBinding(plan.StationUuid, plan.ModelId, omission.SyncKey);
            yield return new HandoverV2DeletionTarget(schema, owner, plan.StationUuid, plan.ModelId, omission.SyncKey, omission.Kind,
                omission.RevitUniqueIdsToDelete, true, binding?.AppliedElementHashes);
        }
    }

    public static GlobalV2DeletionResult ExecuteGlobalDeletionTransaction(IHandoverV2DeletionSession session,
        IReadOnlyList<ProjectedHandoverV2Plan> plans, KanizuSyncBindingStorePayload workingBindings)
    {
        var targets = plans.SelectMany(p => Targets(p, workingBindings)).OrderBy(t => DeleteOrder(t.Kind))
            .ThenBy(t => t.Schema, StringComparer.Ordinal).ThenBy(t => t.SyncKey, StringComparer.Ordinal).ToArray();
        if (targets.Length == 0) return new GlobalV2DeletionResult(targets);

        var allowed = new HashSet<string>(targets.SelectMany(t => t.UniqueIds), StringComparer.Ordinal);
        var removed = new HashSet<string>(StringComparer.Ordinal);
        if (session.Start("Kanizu v2: Remove replaced and omitted elements") != HandoverV2TransactionStatus.Started)
            throw new InvalidOperationException("Could not start the v2 deletion transaction.");

        var status = HandoverV2TransactionStatus.Started;
        try
        {
            // Verify the entire set before a single cut can alter a later host's geometry.
            foreach (var target in targets)
            foreach (string uid in target.UniqueIds)
            {
                string? digest = null;
                target.ExpectedDigestsByUniqueId?.TryGetValue(uid, out digest);
                session.VerifyPreDeleteSafety(target.OwnerAppId, target.SyncKey, uid, digest, target.IsPlannedOmission);
            }

            foreach (var target in targets)
            foreach (string uid in target.UniqueIds)
            {
                if (!session.ElementExists(uid))
                {
                    if (removed.Contains(uid)) continue;
                    throw new KanizuBootstrapPreflightException("BS-SYNC-DELETE-MISSING",
                        $"v2 deletion target '{target.SyncKey}' (UniqueId '{uid}') disappeared unexpectedly before deletion.");
                }

                var result = session.DeleteElement(target.OwnerAppId, target.SyncKey, uid, allowed);
                if (result.UnexpectedElementIds.Count > 0)
                    throw new KanizuBootstrapPreflightException("BS-SYNC-CASCADE-UNEXPECTED",
                        $"Deleting '{target.SyncKey}' removed unexpected IDs: {string.Join(", ", result.UnexpectedElementIds)}.");
                if (result.UnauthorizedDependentUniqueIds.Count > 0)
                    throw new KanizuBootstrapPreflightException("BS-SYNC-CASCADE-SCOPE",
                        $"Deleting '{target.SyncKey}' removed protected dependents: {string.Join(", ", result.UnauthorizedDependentUniqueIds)}.");
                if (result.StillExistsAfterDelete)
                    throw new InvalidOperationException($"Revit element '{uid}' survived deletion.");
                removed.Add(uid);
                removed.UnionWith(result.DeletedDependentUniqueIds);
            }

            status = session.Commit();
            if (status != HandoverV2TransactionStatus.Committed)
                throw new KanizuBootstrapPreflightException("BS-SYNC-DELETE-COMMIT",
                    $"Revit did not commit v2 deletion transaction (status: {status}). No further sync mutations were executed.");
        }
        catch
        {
            if (status != HandoverV2TransactionStatus.Pending && session.GetStatus() == HandoverV2TransactionStatus.Started)
                session.RollBack();
            throw;
        }

        var committed = new GlobalV2DeletionResult(targets.Where(t => t.IsPlannedOmission));
        foreach (var target in committed.Deleted)
            workingBindings.RemoveBinding(target.StationUuid, target.ModelId, target.SyncKey);
        return committed;
    }
}
