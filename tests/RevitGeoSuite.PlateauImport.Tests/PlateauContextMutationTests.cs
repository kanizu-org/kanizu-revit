using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

public sealed class PlateauContextMutationTests
{
    [Theory]
    [InlineData("copy", "linked-dxf", PlateauContextCodes.NotOwned)]
    [InlineData("original", "unknown", PlateauContextCodes.UnsupportedAction)]
    [InlineData("original", "ground", PlateauContextCodes.UnsupportedAction)]
    [InlineData("original", "linked-dxf", PlateauContextCodes.Protected)]
    public void Ownership_then_capability_then_protection_before_action_list(string status, string representation, string code)
    {
        var row = new PlateauContextInventoryEntry("entry", "local", "dxf", "grid:1|shared", status, new[] { 1L })
        {
            Representation = representation, ProtectionReasons = new[] { "pinned" },
        };
        Assert.Equal(new[] { "select" }, row.SupportedActions);
        Assert.Equal(code, Assert.Throws<PlateauContextRefusal>(() => PlateauContextMutation.RequireCandidate(row, "reload")).Code);
        Assert.Equal(19, PlateauContextAction.Result("doc", 4, 19, row, "reload").NewRevision);
    }

    [Theory]
    [InlineData("edited")]
    [InlineData("painted")]
    [InlineData("has-dependents")]
    [InlineData("has-subdivisions")]
    [InlineData("has-inserts")]
    [InlineData("has-excavations")]
    public void Deep_protections_refuse_with_a_closed_reason(string reason)
    {
        var failure = Assert.Throws<PlateauContextRefusal>(() => PlateauContextMutation.RequireUnprotected(new[] { reason }));
        Assert.Equal(PlateauContextCodes.Protected, failure.Code);
        Assert.Equal(reason, failure.Message);
    }

    [Fact]
    public void Ground_allows_only_precaptured_intrinsics_and_requires_the_target()
    {
        foreach (var deleted in new[] { new long[] { 2 }, new long[] { 1, 2, 99 } })
        {
            var tx = new FakeTransaction { Deleted = deleted };
            Assert.Equal(PlateauContextCodes.UnexpectedDeletion, Assert.Throws<PlateauContextRefusal>(() => Run(tx)).Code);
            Assert.True(tx.RolledBack);
            Assert.False(tx.Committed);
        }
        var ground = new FakeTransaction { Deleted = new long[] { 1, 2 } };
        Run(ground);
        Assert.True(ground.Committed);
    }

    [Fact]
    public void Dxf_validates_both_deletions_and_never_deletes_a_shared_type()
    {
        foreach (var deleted in new[] { Array.Empty<long>(), new long[] { 2, 99 } })
        {
            var tx = new FakeTransaction { TypeDeleted = deleted };
            Assert.Equal(PlateauContextCodes.UnexpectedDeletion, Assert.Throws<PlateauContextRefusal>(() => Run(tx, type: 2)).Code);
            Assert.True(tx.RolledBack);
        }
        var shared = new FakeTransaction { Shared = true };
        Assert.Equal(PlateauContextCodes.Protected, Assert.Throws<PlateauContextRefusal>(() => Run(shared, type: 2)).Code);
        Assert.Equal(new long[] { 1 }, shared.Calls);
        var link = new FakeTransaction();
        Run(link, type: 2);
        Assert.Equal(new long[] { 1, 2 }, link.Calls);
        Assert.True(link.Committed);
        var cascade = new FakeTransaction { Deleted = new long[] { 1, 2 }, Survives = false };
        Run(cascade, type: 2);
        Assert.Single(cascade.Calls);
    }

    [Fact]
    public void Refuses_failed_start_reload_pending_commit_and_unconfirmed_rollback()
    {
        foreach (var tx in new[] { new FakeTransaction { CanStart = false }, new FakeTransaction { ReloadOk = false },
            new FakeTransaction { Pending = true }, new FakeTransaction { RollbackOk = false, ReloadOk = false } })
        {
            var failure = Assert.Throws<PlateauContextRefusal>(() => Run(tx, reload: true));
            Assert.Equal(PlateauContextCodes.Unavailable, failure.Code);
            Assert.False(tx.Committed);
            Assert.Empty(tx.Calls);
            if (!tx.RollbackOk) Assert.Contains("could not roll back", failure.Message);
        }
        var cancelled = new FakeTransaction();
        Assert.Throws<OperationCanceledException>(() => Run(cancelled, commit: false));
        Assert.True(cancelled.RolledBack);
    }

    [Fact]
    public void Explicit_reload_requires_unchanged_managed_bytes_placement_and_verified_loaded_state()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var files = new PlateauLinkedDxfFiles(directory, readOnly: true);
        Assert.False(Directory.Exists(directory));
        var identity = new PlateauContextIdentity("online", "dxf", "grid:53394611-13101|shared");
        Assert.True(PlateauContextMutation.TryLink(identity, out _, out string stem));
        byte[] bytes = { 1, 2, 3 };
        string revision = PlateauLinkedDxfPartition.RevisionOf(bytes);
        var key = new PlateauContextLinkKey("uid", identity, revision);
        string path = Path.Combine(directory, stem + " " + revision + ".dxf");
        PlateauLinkedDxfLinkState Link(bool loaded = true, string? otherPath = null, bool placed = true, int others = 0)
            => new(true, loaded, otherPath ?? path, placed, others);
        void Verify(PlateauLinkedDxfLinkState state, bool reload = true, bool notFound = false)
            => PlateauContextMutation.VerifyLink(state, files, stem, revision, reload, notFound);
        void Protected(PlateauLinkedDxfLinkState state, string reason)
            => Assert.Equal(reason, Assert.Throws<PlateauContextRefusal>(() => Verify(state)).Message);
        Verify(Link(false), reload: false, notFound: true);
        Assert.Equal(PlateauContextCodes.FileMissing, Assert.Throws<PlateauContextRefusal>(() => Verify(Link())).Code);
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllBytes(path, bytes);
            Verify(Link());
            Verify(Link(false));
            Assert.Equal(PlateauContextCodes.FileMissing, Assert.Throws<PlateauContextRefusal>(() => Verify(Link(), notFound: true)).Code);
            Protected(Link(placed: false), "moved-or-reanchored");
            Protected(Link(others: 1), "shared-link");
            Protected(Link(otherPath: path + ".dxf"), "unmanaged-file");
            Assert.True(PlateauContextMutation.ReloadVerified(true, Link(), files, path, key, key));
            Assert.False(PlateauContextMutation.ReloadVerified(false, Link(), files, path, key, key));
            Assert.False(PlateauContextMutation.ReloadVerified(true, Link(false), files, path, key, key));
            File.WriteAllBytes(path, new byte[] { 4 });
            Protected(Link(), "edited");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void Run(FakeTransaction tx, long? type = null, bool reload = false, bool commit = true)
        => PlateauContextMutation.Execute(tx, reload, 1, new long[] { 1, 2 }, type, CancellationToken.None, () => commit);

    private sealed class FakeTransaction : IContextTransaction
    {
        public bool CanStart = true, RollbackOk = true, ReloadOk = true, Survives = true, Pending, Shared;
        public long[] Deleted = { 1 }, TypeDeleted = { 2 };
        public readonly List<long> Calls = new();
        public bool Committed, RolledBack;
        public bool IsStarted { get; private set; }
        public bool Start() => IsStarted = CanStart;
        public bool Commit() { IsStarted = false; return Committed = !Pending; }
        public bool RollBack() { IsStarted = false; return RolledBack = RollbackOk; }
        public long[] Delete(long id) { Calls.Add(id); return id == 1 ? Deleted : TypeDeleted; }
        public bool TypeExists(long id) => Survives;
        public bool TypeInUse(long id) => Shared;
        public bool Reload() => ReloadOk;
    }
}
