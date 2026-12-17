using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using RevitGeoSuite.Shell.Handlers;
using Xunit;
using Placement = RevitGeoSuite.PlateauImport.PlateauLinkedRvtPlacementVerification;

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
            Assert.False(PlateauContextMutation.ReloadVerified(true, Link(), files, path, key, new PlateauContextLinkKey("uid", identity, revision, "LOD1")));
            var probe = files.ProbeFile;
            files.ProbeFile = _ => ManagedFileProbe.Unreadable;
            Assert.Equal("edited", Assert.Throws<PlateauContextRefusal>(() => Verify(Link(), reload: false)).Message);
            files.ProbeFile = probe;
            Assert.False(PlateauContextMutation.ReloadVerified(true, Link(false), files, path, key, key));
            File.WriteAllBytes(path, new byte[] { 4 });
            Protected(Link(), "edited");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static PlateauContextInventoryEntry Entry(string representation = "linked-rvt", string status = "original") =>
        new("entry", "local", "rvt", "grid:1|shared", status, new[] { 1L }) { Representation = representation, LinkStatus = "unloaded" };

    [Theory]
    [InlineData("copy", "ground", PlateauContextCodes.NotOwned)]
    [InlineData("original", "linked-dxf", PlateauContextCodes.UnsupportedAction)]
    [InlineData("original", "embedded", PlateauContextCodes.UnsupportedAction)]
    [InlineData("original", "ground", PlateauContextCodes.UnsupportedAction)]
    [InlineData("original", "unknown", PlateauContextCodes.UnsupportedAction)]
    [InlineData("original", "linked-rvt", PlateauContextCodes.Protected)]
    public void Unload_checks_ownership_then_capability_then_protection_before_status(string status, string representation, string code)
    {
        var row = Entry(representation, status);
        row.ProtectionReasons = new[] { "pinned" };
        Refuses(code, () => PlateauContextMutation.RequireCandidate(row, "unload"));
    }

    [Theory]
    [InlineData("linked-rvt", "unload", false, "unloaded")]
    [InlineData("linked-rvt", "reload", false, "loaded")]
    [InlineData("linked-dxf", "reload", true, "loaded")]
    [InlineData("linked-rvt", "remove", true, null)]
    public void Only_transactional_actions_are_undoable(string kind, string action, bool undoable, string? status)
    {
        var result = PlateauContextAction.Result("doc", 4, 5, Entry(kind), action);
        Assert.Equal(undoable, result.Undoable);
        Assert.Equal(status, result.LinkStatus);
        Assert.Equal(!undoable, result.Summary.Contains("Cannot be undone."));
    }

    [Fact]
    public void Managed_rvt_revision_covers_streamed_bytes_and_optional_lod()
    {
        using var rvt = new Rvt();
        var files = rvt.Files;
        Assert.Equal(ManagedFileProbe.Directory, files.ProbeFile(files.Directory));
        Assert.Equal(ManagedFileProbe.RegularFile, files.ProbeFile(rvt.Path));
        Assert.Equal(ManagedFileProbe.Missing, files.ProbeFile(rvt.Path + ".missing"));
        Assert.Equal(ManagedFileProbe.Unreadable, files.ProbeFile("\0"));
        Assert.Throws<PlateauLinkedDxfRefusedException>(() => new PlateauLinkedDxfFiles(rvt.Path, readOnly: true));
        Assert.False(Directory.Exists(files.StagingDirectory));
        Assert.True(files.IsManagedRvtRevisionFile(rvt.Path, rvt.Stem, rvt.Key.Revision));
        Assert.False(files.IsManagedRvtRevisionFile(rvt.Path, rvt.Stem, "bad"));
        Assert.Equal(rvt.Key.Revision, files.TryReadRvtRevision(rvt.Path, "LOD2"));
        Assert.Equal(Rvt.Revision(null), files.TryReadRvtRevision(rvt.Path, null));
        Assert.NotEqual(rvt.Key.Revision, files.TryReadRvtRevision(rvt.Path, null));
        foreach (var probe in new[] { ManagedFileProbe.Directory, ManagedFileProbe.ReparsePoint, ManagedFileProbe.Unreadable })
        {
            files.ProbeFile = _ => probe;
            Assert.Null(files.TryReadRvtRevision(rvt.Path, "LOD2"));
            rvt.Protected(rvt.State(), "remove", probe == ManagedFileProbe.Unreadable ? "edited" : "unmanaged-file");
        }
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("reload")]
    [InlineData("unload")]
    public void Rvt_guardrails_fail_closed_before_status_or_file_absence(string action)
    {
        using var rvt = new Rvt();
        rvt.Verify(rvt.State(), action);
        foreach (var state in new[] { null, rvt.State(nested: true), rvt.State(children: true), rvt.State("locally-unloaded"), rvt.State("unknown"), rvt.State(null) })
            Refuses(PlateauContextCodes.UnsupportedAction, () => rvt.Verify(state, action));
        rvt.Protected(rvt.State(others: 1), action, "shared-link");
        rvt.Protected(rvt.State(placement: Placement.MovedOrReanchored), action, "moved-or-reanchored");
        rvt.Protected(rvt.State("unknown", placement: Placement.Unverified), action, "placement-unverified");
        foreach (var state in new[] { rvt.State(modified: true), rvt.State(saveable: true), rvt.State(edits: true) })
            rvt.Protected(state, action, "edited");
        foreach (var state in new[] { rvt.State(external: false), rvt.State(path: Path.Combine(Path.GetTempPath(), Path.GetFileName(rvt.Path))),
            rvt.State(path: rvt.Path.Replace(rvt.Stem, "other")), rvt.State(path: rvt.Path.Replace(rvt.Key.Revision, new string('a', 64))),
            rvt.State(path: Path.ChangeExtension(rvt.Path, ".dxf")) })
            rvt.Protected(state, action, "unmanaged-file");
        File.AppendAllText(rvt.Path, "changed");
        rvt.Protected(rvt.State(), action, "edited");
        File.Delete(rvt.Path);
        rvt.Files.ProbeFile = _ => ManagedFileProbe.Unreadable;
        rvt.Protected(rvt.State(), action, "edited");
    }

    [Fact]
    public void Rvt_remove_alone_accepts_confirmed_absence_and_never_deletes_the_file()
    {
        using var rvt = new Rvt();
        rvt.Verify(rvt.State("unloaded"), "reload");
        Refuses(PlateauContextCodes.Unavailable, () => rvt.Verify(rvt.State(singleDocument: false), "reload"));
        Refuses(PlateauContextCodes.FileMissing, () => rvt.Verify(rvt.State("not-found"), "reload"));
        foreach (string status in new[] { "unloaded", "not-found" })
            Refuses(PlateauContextCodes.UnsupportedAction, () => rvt.Verify(rvt.State(status), "unload"));

        rvt.Verify(rvt.State(), "remove");
        var tx = new FakeTransaction();
        Run(tx, type: 2);
        Assert.True(tx.Committed);
        Assert.Equal(new long[] { 1, 2 }, tx.Calls);
        foreach (var refused in new[] { new FakeTransaction { Shared = true }, new FakeTransaction { TypeDeleted = new long[] { 2, 3 } } })
        {
            Refuses(refused.Shared ? PlateauContextCodes.Protected : PlateauContextCodes.UnexpectedDeletion, () => Run(refused, type: 2));
            Assert.True(refused.RolledBack);
        }
        Assert.True(File.Exists(rvt.Path));
        File.Delete(rvt.Path);
        foreach (string status in new[] { "loaded", "unloaded", "not-found" }) rvt.Verify(rvt.State(status), "remove");
        foreach (string action in new[] { "unload", "reload" })
            Refuses(PlateauContextCodes.FileMissing, () => rvt.Verify(rvt.State(), action));
    }

    [Theory]
    [InlineData("reload", "loaded")]
    [InlineData("unload", "unloaded")]
    public void Rvt_reacquires_the_same_exclusive_original_after_each_irreversible_call(string action, string status)
    {
        using var rvt = new Rvt();
        var ops = new FakeOperations { After = rvt.State(status), IsDocumentModifiable = true };
        Refuses(PlateauContextCodes.Unavailable, () => rvt.Execute(ops, action));
        ops.IsDocumentModifiable = false;
        Refuses(PlateauContextCodes.UnsupportedAction, () => rvt.Execute(ops, "remove"));
        Assert.Throws<OperationCanceledException>(() => rvt.Execute(ops, action, new CancellationToken(true)));
        Assert.Empty(ops.Calls);
        rvt.Execute(ops, action);
        Assert.Equal(new[] { action, "read" }, ops.Calls);
        var key = rvt.Key;
        foreach (var after in new[]
        {
            null, rvt.State("unknown"), rvt.State(status, path: rvt.Path + "x"), rvt.State(status, children: true),
            rvt.State(status, external: false), rvt.State(status, nested: true), rvt.State(status, others: 1),
            rvt.State(status, uid: "changed"), rvt.State(status, typeId: 3), rvt.State(status, claim: PlateauContextClaimKind.Copy),
            rvt.State(status, key: new PlateauContextLinkKey("other", key.Identity, key.Revision, key.Lod)),
            rvt.State(status, key: new PlateauContextLinkKey(key.UniqueId, PlateauContextIdentity.Terrain, key.Revision, key.Lod)),
            rvt.State(status, key: new PlateauContextLinkKey(key.UniqueId, key.Identity, new string('b', 64), key.Lod)),
            rvt.State(status, key: new PlateauContextLinkKey(key.UniqueId, key.Identity, key.Revision, "LOD1")),
        })
        {
            ops.After = after;
            Refuses(PlateauContextCodes.Unavailable, () => rvt.Execute(ops, action));
        }
    }

    [Fact]
    public void Rvt_reload_requires_success_and_rechecks_edits_placement_and_bytes()
    {
        using var rvt = new Rvt();
        var ops = new FakeOperations { After = rvt.State(), ReloadOk = false };
        Refuses(PlateauContextCodes.Unavailable, () => rvt.Execute(ops, "reload"));
        ops.ReloadOk = true;
        foreach (var after in new[] { rvt.State(saveable: true), rvt.State(modified: true), rvt.State(edits: true), rvt.State(placement: Placement.Unverified) })
        {
            ops.After = after;
            Refuses(PlateauContextCodes.Unavailable, () => rvt.Execute(ops, "reload"));
        }
        ops.After = rvt.State();
        ops.OnCall = () => File.AppendAllText(rvt.Path, "changed");
        Refuses(PlateauContextCodes.Unavailable, () => rvt.Execute(ops, "reload"));
    }

    [Theory]
    [InlineData("unload", "unloaded")]
    [InlineData("reload", "loaded")]
    public void Only_accepted_commits_invalidate_even_on_post_commit_failure(string action, string status)
    {
        using var rvt = new Rvt();
        using var cancellation = new CancellationTokenSource();
        var ops = new FakeOperations { After = rvt.State(status) };
        long revision = 7;
        int notes = 0;
        long Apply(bool accept) => PlateauContextAction.ExecuteAndRecord("doc", revision, Entry(), action,
            () => accept, () => revision, () => { revision++; notes++; },
            commit => rvt.Execute(ops, action, cancellation.Token, commit)).NewRevision;
        Assert.Throws<OperationCanceledException>(() => Apply(false));
        Assert.Empty(ops.Calls);
        Assert.Equal(7, revision);
        Assert.Equal(0, notes);
        Assert.Equal(8, Apply(true));
        Assert.Equal(1, notes);
        ops.OnCall = () => revision++;
        Assert.Equal(9, Apply(true));
        Assert.Equal(1, notes);
        ops.OnCall = () => { cancellation.Cancel(); cancellation.Token.ThrowIfCancellationRequested(); };
        Refuses(PlateauContextCodes.Unavailable, () => Apply(true));
        Assert.Equal(10, revision);
        Assert.Equal(2, notes);
    }

    private static void Refuses(string code, Action run) => Assert.Equal(code, Assert.Throws<PlateauContextRefusal>(run).Code);

    private sealed class FakeOperations : IRevitLinkOperations
    {
        public bool IsDocumentModifiable { get; set; }
        public bool ReloadOk = true;
        public Action? OnCall;
        public PlateauLinkedRvtLinkState? After;
        public readonly List<string> Calls = new();
        public void Unload() { Calls.Add("unload"); OnCall?.Invoke(); }
        public bool Reload() { Calls.Add("reload"); OnCall?.Invoke(); return ReloadOk; }
        public PlateauLinkedRvtLinkState? ReadState() { Calls.Add("read"); return After; }
    }

    private sealed class Rvt : IDisposable
    {
        public readonly PlateauLinkedDxfFiles Files;
        public readonly string Path, Stem;
        public readonly PlateauContextLinkKey Key;
        private const string Content = "synthetic link";

        public Rvt()
        {
            string directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            Files = new PlateauLinkedDxfFiles(directory, readOnly: true);
            Key = new PlateauContextLinkKey("uid", new PlateauContextIdentity("local", "rvt", "grid:1|shared"), Revision("LOD2"), "LOD2");
            Assert.True(PlateauContextMutation.TryRvtLink(Key.Identity, out Stem));
            Path = System.IO.Path.Combine(directory, Stem + " " + Key.Revision + ".rvt");
            File.WriteAllText(Path, Content);
        }

        public static string Revision(string? lod) => PlateauContextOwnership.ComputeRevision("plateau-rvt/linked-shared/1",
            "rvt-sha256=" + PlateauContextOwnership.Sha256Hex(Content), lod: lod);

        public PlateauLinkedRvtLinkState State(string? status = "loaded", string? path = null, bool external = true,
            bool nested = false, bool children = false, int others = 0, bool singleDocument = true, bool modified = false,
            bool saveable = false, bool edits = false, Placement placement = Placement.Verified, string uid = "uid", long typeId = 2,
            PlateauContextClaimKind claim = PlateauContextClaimKind.Original, PlateauContextLinkKey? key = null) =>
            new(typeId, uid, new PlateauContextClaim(claim, key ?? Key), status, path ?? Path, external, nested, children,
                singleDocument, modified, saveable, placement, edits, others);

        public void Verify(PlateauLinkedRvtLinkState? state, string action) => PlateauContextMutation.VerifyRvtLink(state, Files, Stem, Key, action);
        public void Protected(PlateauLinkedRvtLinkState state, string action, string reason)
        {
            var error = Assert.Throws<PlateauContextRefusal>(() => Verify(state, action));
            Assert.Equal(PlateauContextCodes.Protected, error.Code);
            Assert.Equal(reason, error.Message);
        }
        public void Execute(FakeOperations ops, string action, CancellationToken ct = default, Func<bool>? commit = null) =>
            PlateauContextMutation.ExecuteRvtNonTransactional(ops, Files, action, 2, Path, Key, ct, commit ?? (() => true));
        public void Dispose() { Files.Dispose(); Directory.Delete(Files.Directory, true); }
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
