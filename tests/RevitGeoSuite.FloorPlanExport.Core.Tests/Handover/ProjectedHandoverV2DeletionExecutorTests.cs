using System;
using System.Collections.Generic;
using System.Linq;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using Xunit;
using static RevitGeoSuite.FloorPlanExport.Core.Handover.HandoverV2TransactionStatus;
using static RevitGeoSuite.FloorPlanExport.Core.Handover.ProjectedHandoverV2DeletionExecutor;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Handover;

public sealed partial class ProjectedHandoverV2Tests
{
    private sealed class DeletionSession : IHandoverV2DeletionSession
    {
        public readonly List<string> Events = new();
        public readonly HashSet<string> Missing = new();
        public string Fault = "";
        public HandoverV2TransactionStatus CommitResult = Committed;
        public HandoverV2TransactionStatus Status = Started;
        public Action? BeforeCommit;

        public HandoverV2TransactionStatus Start(string transactionName)
        {
            Events.Add("start");
            return Fault == "start" ? Error : Started;
        }

        public HandoverV2TransactionStatus GetStatus() => Status;
        public HandoverV2TransactionStatus Commit()
        {
            BeforeCommit?.Invoke();
            Events.Add("commit");
            return CommitResult;
        }
        public HandoverV2TransactionStatus RollBack()
        {
            Events.Add("rollback");
            return RolledBack;
        }
        public bool ElementExists(string uniqueId) => !Missing.Contains(uniqueId);
        public void VerifyPreDeleteSafety(string ownerAppId, string syncKey, string uniqueId, string? expectedDigest, bool requireUneditedCheck)
        {
            Events.Add("verify:" + uniqueId);
            Assert.Equal(uniqueId != "host", requireUneditedCheck);
            Assert.Equal(requireUneditedCheck ? CleanDigest : null, expectedDigest);
            if (Fault == "verify" && uniqueId == "second") throw new InvalidOperationException("changed");
        }

        public HandoverV2DeleteCallResult DeleteElement(string ownerAppId, string syncKey, string uniqueId, ISet<string> allowedDeletionUniqueIds)
        {
            Events.Add("delete:" + uniqueId);
            Assert.Contains(uniqueId, allowedDeletionUniqueIds);
            if (Fault is "cascade" or "missing") Missing.Add("second");
            return new HandoverV2DeleteCallResult(
                Fault == "cascade" ? new[] { "second" } : Array.Empty<string>(),
                Fault == "unknown" ? new[] { "99" } : Array.Empty<string>(),
                Fault == "protected" ? new[] { "user-tag" } : Array.Empty<string>(),
                Fault == "survivor");
        }
    }

    [Fact]
    public void SingleGlobalTransaction_VerifiesEveryUidBeforeDeleting_OrdersCutsBeforeHosts()
    {
        var f = new OmissionFixture();
        var session = new DeletionSession();
        ExecuteGlobalDeletionTransaction(session, f.Plans(), f.Store);
        Assert.Empty(session.Events);
        f.DeliverHost("slab");
        f.Bind("wall", "wall");
        f.Bind("opening", "door");
        f.Bind("void", "dependent", "second");
        session.BeforeCommit = () => Assert.Equal(4, f.Store.Bindings.Count);
        var result = ExecuteGlobalDeletionTransaction(session, f.Plans(), f.Store);
        Assert.Equal(new[] { "start", "verify:door", "verify:dependent", "verify:second", "verify:wall", "verify:host",
            "delete:door", "delete:dependent", "delete:second", "delete:wall", "delete:host", "commit" }, session.Events);
        Assert.Equal("slab", Assert.Single(f.Store.Bindings).Kind);
        Assert.Equal(2, result.ShellDeletedBindings);
        Assert.Equal(2, result.ShellDeletedElements);
        Assert.Equal(1, result.VerticalDeletedBindings);
        Assert.Equal(2, result.VerticalDeletedElements);
    }

    [Fact]
    public void EarlierReturnedChildIdIsTheOnlyAcceptableDisappearance()
    {
        var f = new OmissionFixture();
        f.Bind("assembly", "stairs", "second");
        var session = new DeletionSession { Fault = "cascade" };
        var result = ExecuteGlobalDeletionTransaction(session, f.Plans(), f.Store);
        Assert.DoesNotContain("delete:second", session.Events);
        Assert.Equal(2, result.VerticalDeletedElements);
        Assert.Empty(f.Store.Bindings);
    }

    [Theory]
    [InlineData("start", null)]
    [InlineData("verify", null)]
    [InlineData("survivor", null)]
    [InlineData("missing", "BS-SYNC-DELETE-MISSING")]
    [InlineData("unknown", "BS-SYNC-CASCADE-UNEXPECTED")]
    [InlineData("protected", "BS-SYNC-CASCADE-SCOPE")]
    public void DeletionFailuresAbortBeforeBookkeeping(string fault, string? code)
    {
        var f = new OmissionFixture();
        f.Bind("void", "first", "second");
        var before = f.Store.Clone();
        var session = new DeletionSession { Fault = fault };
        var error = Record.Exception(() => ExecuteGlobalDeletionTransaction(session, f.Plans(), f.Store));
        if (code is null) Assert.IsType<InvalidOperationException>(error);
        else Assert.Equal(code, Assert.IsType<KanizuBootstrapPreflightException>(error).Code);
        Assert.Equal(fault == "start" ? 0 : 1, session.Events.Count(e => e == "rollback"));
        if (fault is "verify" or "start") Assert.DoesNotContain(session.Events, e => e.StartsWith("delete:"));
        Assert.DoesNotContain("commit", session.Events);
        Assert.True(before.ContentEquals(f.Store, out _));
    }

    [Theory]
    [InlineData(Pending, Started, 0)]
    [InlineData(Pending, Pending, 0)]
    [InlineData(Error, Pending, 0)]
    [InlineData(Error, Started, 1)]
    [InlineData(RolledBack, RolledBack, 0)]
    [InlineData(Error, Error, 0)]
    public void FailedCommit_RollsBackOnlyStartedNeverPending(HandoverV2TransactionStatus result, HandoverV2TransactionStatus current, int rollbacks)
    {
        var f = new OmissionFixture();
        f.Bind("wall", "wall");
        var session = new DeletionSession { CommitResult = result, Status = current };
        var ex = Assert.Throws<KanizuBootstrapPreflightException>(() => ExecuteGlobalDeletionTransaction(session, f.Plans(), f.Store));
        Assert.Equal("BS-SYNC-DELETE-COMMIT", ex.Code);
        Assert.Equal(rollbacks, session.Events.Count(e => e == "rollback"));
        Assert.Single(f.Store.Bindings);
    }

    [Fact]
    public void ValidateApplyOutcome_RequiresEveryDeletedUidToBeAbsent()
    {
        var outcomes = new[] { ("void:test", "void", "Delete", "Deleted", "", (string?)null) };
        var ids = new Dictionary<string, IReadOnlyList<string>> { ["void:test"] = new[] { "first", "second" } };
        void Validate(Func<string, bool> exists) => KanizuBootstrapHandoverPreflight.ValidateApplyOutcome("vertical", 0, outcomes, exists, null, ids);
        Validate(_ => false);
        Assert.Equal("BS-HO-APPLY", Assert.Throws<KanizuBootstrapPreflightException>(() => Validate(uid => uid == "second")).Code);
        ids.Clear();
        Assert.Throws<KanizuBootstrapPreflightException>(() => Validate(_ => false));
    }
}
