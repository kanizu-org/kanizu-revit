using System;
using System.Collections.Generic;
using System.Linq;
using RevitGeoSuite.Core.Storage;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using Xunit;
using static RevitGeoSuite.FloorPlanExport.Core.Handover.ProjectedHandoverV2Contract;
using static RevitGeoSuite.FloorPlanExport.Core.Handover.ProjectedHandoverV2Planner;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Handover;

public sealed partial class ProjectedHandoverV2Tests
{
    private const string CleanDigest = "v1:0123456789abcdef";

    internal sealed class OmissionFixture
    {
        internal readonly KanizuSyncBindingStorePayload Store = new();
        internal readonly Dictionary<string, LiveRevitElementDescriptor> Live = new();
        internal string Station = "station";
        internal string Model = "model";
        internal bool Complete = true;
        internal bool Established = true;
        internal ulong Seq = 2;
        internal string[] Suppressed = Array.Empty<string>();
        internal IReadOnlyList<string> Kinds = ShellScopeKinds;
        internal readonly List<ProjectedHandoverElement> Incoming = new();

        internal OmissionFixture()
        {
            foreach (string schema in new[] { StationShellSchema, VerticalCirculationSchema })
                Store.Streams.Add(new KanizuSyncStreamState { StationUuid = Station, ModelId = Model, Schema = schema, LastSeq = 1 });
        }

        internal KanizuSyncBindingEntry Bind(string kind, params string[] uids)
        {
            string schema = VerticalScopeKinds.Contains(kind) ? VerticalCirculationSchema : StationShellSchema;
            var entry = new KanizuSyncBindingEntry
            {
                Kind = kind, SyncKey = kind + ":test", Schema = schema, StationUuid = Station, ModelId = Model,
                RevitUniqueId = uids[0], AdditionalUniqueIds = uids.Skip(1).ToList(), LastSeq = 1,
            };
            Store.Bindings.Add(entry);
            foreach (string uid in uids)
            {
                entry.AppliedElementHashes.Add(uid, CleanDigest);
                SetLive(entry, uid);
            }
            return entry;
        }

        internal void SetLive(KanizuSyncBindingEntry entry, string uid, string? protection = null, params string[] deps) =>
            Live[uid] = new LiveRevitElementDescriptor(uid, entry.Kind, kanizuOwnerApplicationId: OwnerApplicationIdForSchema(entry.Schema),
                kanizuOwnerLinkKey: protection == "ownership-mismatch" ? "other" : entry.SyncKey,
                dependentUniqueIds: deps, isPinned: protection == "pinned", isInGroup: protection == "in-group",
                isInDesignOption: protection == "in-design-option", isWorksharedBlocked: protection == "workshared-document",
                liveElementDigest: protection switch
                {
                    "user-modified" => "v1:0123456789abcdee", "unverified-edit-state" => null,
                    "old" => "v0:0123456789abcdef", _ => CleanDigest,
                });

        internal ProjectedHandoverV2Document Document(string schema) => new(schema, 2, null, "Synthetic", Model, "current", null, Seq,
            new ProjectedHandoverScope(Complete, schema == StationShellSchema ? Kinds : VerticalScopeKinds),
            new ProjectedHandoverFrame("projected", SyntheticEpsg, 0.001, 0.001, "level", null), Suppressed,
            schema == StationShellSchema ? Incoming : Array.Empty<ProjectedHandoverElement>());

        internal IReadOnlyList<ProjectedHandoverV2Plan> Plans(bool enabled = true, bool preview = false) => PlanAll(
            new[] { (Document(StationShellSchema), true), (Document(VerticalCirculationSchema), true) }, Station, Model,
            SyntheticTransform(), BuildSyntheticTargetLevels(), Store, Resolver(Live), allowPlannedDeletions: enabled,
            hasEstablishedStreamIdentity: Established, allowBlockedDeletionPreview: preview);

        internal void DeliverHost(string kind)
        {
            var host = Bind(kind, "host");
            var (shell, _) = BuildFullTwelveKindPair(SyntheticModelId, 2);
            var item = ParseShell(shell).Elements.First(e => e.Kind == kind);
            Incoming.Add(item);
            host.SyncKey = item.SyncKey;
            SetLive(host, "host", null, "dependent");
        }
    }

    [Theory]
    [InlineData("incomplete-scope")]
    [InlineData("blank-station", "unverified-stream-identity")]
    [InlineData("blank-model", "unverified-stream-identity")]
    [InlineData("adoption", "unverified-stream-identity")]
    [InlineData("ambiguous-stream-identity")]
    [InlineData("missing-stream-baseline")]
    [InlineData("older", "non-monotonic-seq")]
    [InlineData("equal", "non-monotonic-seq")]
    [InlineData("binding-seq", "non-monotonic-seq")]
    [InlineData("ambiguous-binding-identity")]
    [InlineData("duplicate-other-schema", "ambiguous-binding-identity")]
    [InlineData("binding-kind-mismatch")]
    [InlineData("unknown", "binding-kind-mismatch")]
    [InlineData("out-of-scope-kind")]
    [InlineData("suppressed")]
    [InlineData("revit-stewarded-level")]
    [InlineData("steward", "revit-stewarded-level")]
    [InlineData("already-missing")]
    [InlineData("ownership-mismatch")]
    [InlineData("outside", "ownership-mismatch")]
    [InlineData("other-key", "ownership-mismatch")]
    [InlineData("workshared-document")]
    [InlineData("pinned")]
    [InlineData("in-group")]
    [InlineData("in-design-option")]
    [InlineData("legacy", "unverified-edit-state")]
    [InlineData("old", "unverified-edit-state")]
    [InlineData("old-baseline", "unverified-edit-state")]
    [InlineData("unverified-edit-state")]
    [InlineData("user-modified")]
    public void OmissionGates_PreserveWithExplicitReason(string scenario, string? reason = null)
    {
        var f = new OmissionFixture();
        if (scenario == "blank-station") f.Station = " ";
        if (scenario == "blank-model") f.Model = "";
        var prior = f.Bind(scenario == "revit-stewarded-level" ? "level" : "wall", "primary");
        switch (scenario)
        {
            case "incomplete-scope": f.Complete = false; f.Store.Streams.Clear(); break;
            case "adoption": f.Established = false; break;
            case "ambiguous-stream-identity": f.Store.Streams.Add(f.Store.Streams[0]); break;
            case "missing-stream-baseline": f.Store.Streams.Clear(); break;
            case "older": f.Seq = 0; break;
            case "equal": f.Seq = 1; break;
            case "binding-seq": prior.LastSeq = 2; break;
            case "ambiguous-binding-identity": f.Store.Bindings.Add(prior); break;
            case "duplicate-other-schema": f.Bind("void", "another").SyncKey = prior.SyncKey; break;
            case "binding-kind-mismatch": prior.Kind = "gate"; break;
            case "unknown": prior.Kind = ""; prior.SyncKey = "unknown"; break;
            case "out-of-scope-kind": f.Kinds = new[] { "level" }; break;
            case "suppressed": f.Suppressed = new[] { prior.SyncKey }; break;
            case "steward": prior.BuildMode = "RevitLevelSteward"; break;
            case "already-missing": f.Live.Clear(); break;
            case "outside": case "other-key":
                var other = f.Bind("void", "other");
                other.AdditionalUniqueIds.Add("primary");
                if (scenario == "outside") other.ModelId = "elsewhere";
                break;
            case "legacy": prior.AppliedElementHashes.Clear(); break;
            case "old-baseline": prior.AppliedElementHashes["primary"] = "v0:0123456789abcdef"; break;
            default: f.SetLive(prior, "primary", scenario); break;
        }
        var plan = f.Plans()[0];
        Assert.Equal(0, plan.EligibleDeleteCount);
        Assert.Equal(0, plan.DeleteCount);
        Assert.Equal(prior.SyncKey, Assert.Single(plan.OmittedBoundKeysPreserved));
        var kept = Assert.Single(plan.PreservedOmittedElements);
        Assert.Equal(reason ?? scenario, kept.ReasonCode);
        Assert.NotEmpty(kept.ReasonDetail);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OpenDocumentPreview_ClonesBindingsAndNeverTreatsAdoptionAsEstablished(bool established)
    {
        var (shell, vertical) = BuildFullTwelveKindPair(SyntheticModelId, 7, level1FAdopts: "revit-level-uid-1f");
        var loaded = WriteBundleAndLoadManifest(shell, vertical, modelId: SyntheticModelId);
        var state = DriftedAdoptedLevelDocument();
        if (!established) state.ExistingStationUuid = null;
        var f = new OmissionFixture { Station = SyntheticStationUuid, Model = SyntheticModelId };
        foreach (var stream in f.Store.Streams)
        {
            stream.StationUuid = f.Station;
            stream.ModelId = f.Model;
        }
        f.Bind("gate", "old-gate");
        var before = f.Store.Clone();
        var options = new KanizuBootstrapSyncOptions
        {
            Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument, IncludeContextBuildings3D = false,
            AllowProjectAdoption = true, AllowPlannedDeletions = true,
        };
        var preview = KanizuBootstrapSyncPlanner.PreviewSyncIntoOpenDocument(loaded, options, state, f.Store, Resolver(f.Live));
        Assert.True(before.ContentEquals(f.Store, out _));
        Assert.Equal(2, preview.V2HandoverPlans.Count);
        var shellPlan = preview.V2HandoverPlans.Single(p => p.Document.IsStationShell);
        Assert.Equal(established ? 1 : 0, shellPlan.DeleteCount);
        if (!established) Assert.Equal("unverified-stream-identity", Assert.Single(shellPlan.PreservedOmittedElements).ReasonCode);
    }

    [Fact]
    public void PartialCompositeMissing_AndEditedChild_PreserveWholeComposite()
    {
        var f = new OmissionFixture();
        var stair = f.Bind("assembly", "stairs");
        stair.Children.Add("run", new KanizuSyncChildBinding { RevitUniqueId = "child" });
        Assert.Equal("partial-composite-missing", Assert.Single(f.Plans()[1].PreservedOmittedElements).ReasonCode);
        stair.AppliedElementHashes["child"] = CleanDigest;
        f.SetLive(stair, "child", "user-modified");
        Assert.Equal("user-modified", Assert.Single(f.Plans()[1].PreservedOmittedElements).ReasonCode);
        f.SetLive(stair, "child");
        f.SetLive(stair, "stairs", null, "child");
        Assert.Equal(2, f.Plans()[1].DeleteElementCount);
    }

    [Fact]
    public void DependentProtectionAndCrossDocumentFixedPoint()
    {
        var f = new OmissionFixture();
        var slab = f.Bind("slab", "floor");
        var cut = f.Bind("void", "first", "second");
        f.SetLive(slab, "floor", null, "first");
        var off = f.Plans(enabled: false);
        Assert.Equal(2, off.Sum(p => p.EligibleDeleteCount));
        Assert.Equal(3, off.Sum(p => p.EligibleDeleteElementCount));
        Assert.All(off, p => { Assert.Empty(p.PlannedDeletions); Assert.Single(p.OmittedBoundKeysPreserved); });
        Assert.Equal(3, f.Plans().Sum(p => p.DeleteElementCount));
        f.SetLive(cut, "second", "pinned");
        var blocked = f.Plans();
        Assert.Equal("pinned", Assert.Single(blocked[1].PreservedOmittedElements).ReasonCode);
        Assert.Equal("has-protected-dependent", Assert.Single(blocked[0].PreservedOmittedElements).ReasonCode);
        foreach (string dep in new[] { "dimension", "tag", "railing", "insert", "unknown" })
        {
            f.SetLive(cut, "second", null, dep);
            Assert.All(f.Plans(), p => Assert.Equal("has-protected-dependent", Assert.Single(p.PreservedOmittedElements).ReasonCode));
        }
    }

    [Fact]
    public void DeliveredOpeningProtectsOmittedHost_EvenWhenSkippedWithoutLegacyHashBackfill()
    {
        var f = new OmissionFixture();
        var wall = f.Bind("wall", "host");
        f.SetLive(wall, "host", null, "door");
        var entry = f.Bind("opening", "door");
        var (shell, _) = BuildFullTwelveKindPair(SyntheticModelId, 2);
        var opening = ParseShell(shell).Elements.First(e => e.Kind == "opening");
        f.Incoming.Add(opening);
        entry.SyncKey = opening.SyncKey;
        entry.LevelUniqueId = "revit-level-uid-1f";
        entry.FacetHashes = opening.Sync.Hashes.ToDictionary(k => k.Key, k => k.Value);
        entry.AppliedElementHashes.Clear();
        f.SetLive(entry, "door");
        var plan = f.Plans()[0];
        Assert.Equal(1, plan.SkipExistingCount);
        Assert.Equal("has-active-dependent", Assert.Single(plan.PreservedOmittedElements).ReasonCode);
        Assert.Empty(entry.AppliedElementHashes);
        f.Incoming.Clear();
        Assert.Contains(f.Plans()[0].PreservedOmittedElements, p => p.ReasonCode == "unverified-edit-state");
    }

    [Theory]
    [InlineData("wall", "opening")]
    [InlineData("slab", "void")]
    public void OffInspectionOptInDeadlockResolved(string host, string dependent)
    {
        var f = new OmissionFixture();
        f.DeliverHost(host);
        var entry = f.Bind(dependent, "dependent");
        var preview = f.Plans(false, true);
        Assert.True(preview[0].RequiresPlannedDeletionsToApply);
        Assert.Equal(entry.SyncKey, Assert.Single(preview[0].BlockedByDisabledPlannedDeletions).DependentSyncKey);
        Assert.Single(preview.SelectMany(p => p.EligibleDeletions));
        Assert.Equal("BS-SYNC-CASCADE-SCOPE", Assert.Throws<KanizuBootstrapPreflightException>(() => f.Plans(false)).Code);
        Assert.Single(f.Plans().SelectMany(p => p.PlannedDeletions));
        Assert.All(f.Plans(), p => Assert.False(p.RequiresPlannedDeletionsToApply));
        foreach (string reason in new[] { "pinned", "user-modified", "workshared-document", "suppressed", "out-of-scope-kind" })
        {
            f.SetLive(entry, "dependent", reason);
            f.Suppressed = reason == "suppressed" ? new[] { entry.SyncKey } : Array.Empty<string>();
            if (reason == "out-of-scope-kind") { if (dependent == "void") continue; f.Kinds = new[] { "wall" }; }
            foreach (bool enabled in new[] { false, true })
                Assert.Equal("BS-SYNC-CASCADE-SCOPE", Assert.Throws<KanizuBootstrapPreflightException>(() => f.Plans(enabled, true)).Code);
        }
    }

    [Fact]
    public void PlanFingerprint_AndEnsureNoPlanDrift_DetectStreamOptInAndPreservationDrift()
    {
        var f = new OmissionFixture();
        var entry = f.Bind("gate", "item");
        var expected = f.Plans();
        string fingerprint = ComputePlanFingerprint(expected);
        Assert.Matches("^[0-9a-f]{64}$", fingerprint);
        EnsureMatchesReviewedFingerprint(fingerprint, expected.Reverse().ToArray());
        void Reject(IReadOnlyList<ProjectedHandoverV2Plan> actual)
        {
            Assert.Equal("BS-HO-PLAN-DRIFT", Assert.Throws<KanizuBootstrapPreflightException>(() => EnsureNoPlanDrift(expected, actual)).Code);
            Assert.Equal("BS-HO-PLAN-DRIFT", Assert.Throws<KanizuBootstrapPreflightException>(() => EnsureMatchesReviewedFingerprint(fingerprint, actual)).Code);
        }
        Reject(f.Plans(false));
        f.Seq++;
        Reject(f.Plans());
        f.Seq--;
        f.SetLive(entry, "item", "pinned");
        Reject(f.Plans());
        expected = f.Plans();
        fingerprint = ComputePlanFingerprint(expected);
        f.SetLive(entry, "item", "user-modified");
        Reject(f.Plans());
        f.Live.Clear();
        Reject(f.Plans());
    }

    [Fact]
    public void StreamHighWaterAndHashesRoundTripWithoutChangingLegacyPayloads()
    {
        var f = new OmissionFixture();
        var prior = f.Bind("gate", "item");
        var clone = f.Store.Clone();
        Assert.True(clone.ContentEquals(f.Store, out _));
        prior.AppliedElementHashes.Clear();
        Assert.False(clone.ContentEquals(f.Store, out _));
        Assert.DoesNotContain("appliedElementHashes", KanizuSyncBindingStorePayload.Serialize(f.Store));
        f.Store.Streams[0].LastHandoverId = "new";
        f.Store.UpsertStreamState(new KanizuSyncStreamState { StationUuid = " STATION ", ModelId = " MODEL ", Schema = StationShellSchema, LastHandoverId = "old" });
        var stream = f.Store.FindUniqueStreamState("station", "model", StationShellSchema, out bool ambiguous);
        Assert.False(ambiguous);
        Assert.Equal(1UL, stream!.LastSeq);
        Assert.Equal("new", stream.LastHandoverId);
        Assert.False(f.Store.RemoveBinding("elsewhere", "model", prior.SyncKey));
        Assert.True(f.Store.RemoveBinding("Station", "model", prior.SyncKey));
    }

    [Theory]
    [InlineData("Wall")]
    [InlineData("Floor")]
    [InlineData("Opening")]
    [InlineData("FamilyInstance")]
    [InlineData("Stairs")]
    [InlineData("StairsRun")]
    [InlineData("StairsLanding")]
    [InlineData("Railing")]
    [InlineData("DirectShape")]
    public void Digest_IsVersionedDeterministicAndSensitiveBeyondBoundingBox(string kind)
    {
        string? Hash(string token, string? curve, string mark) => ProjectedHandoverV2ElementDigest.Compute(
            new ProjectedV2ElementSnapshot(token, "category", new[] { "type", mark }, new[] { "same-bounds", curve }));
        var clean = Hash(kind, "midpoint:12", "mark");
        Assert.True(ProjectedHandoverV2ElementDigest.IsCurrentVersion(clean));
        Assert.Equal(clean, Hash(kind, "midpoint:12", "mark"));
        Assert.NotEqual(clean, Hash(kind, "midpoint:13", "mark"));
        Assert.NotEqual(clean, Hash(kind, "midpoint:12", "renamed"));
        Assert.Null(Hash(kind, null, "mark"));
        Assert.Null(Hash("Unsupported", "midpoint:12", "mark"));
    }
}
