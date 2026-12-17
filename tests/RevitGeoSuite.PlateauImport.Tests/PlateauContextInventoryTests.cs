using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>
/// Synthetic host-independent tests for <c>plateau.context.inspect</c> and <c>plateau.context.select</c>:
/// ownership classification, grouping, duplicate originals, unreadable stamps, path redaction, legacy counts,
/// opaque entry IDs, stale/invalid refusals, bounded work, and fake selection sink verification.
/// </summary>
public sealed class PlateauContextInventoryTests
{
    private const string RevA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string RevB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static string ValidStampKey(string uniqueId, string contextId, string layer, string partition, string revision = RevA)
        => new PlateauContextLinkKey(uniqueId, new PlateauContextIdentity(contextId, layer, partition), revision).ToJson();

    private static PlateauContextInventoryElementFacts Stamped(
        long id,
        string uniqueId,
        string stampKey,
        string? owner = PlateauContextOwnership.OwnerApplicationId,
        bool isLegacy = false)
        => new(id, uniqueId, owner, stampKey, isLegacy);

    private static PlateauContextInventoryElementFacts Legacy(long id, string uniqueId, string? owner = null, string? key = null)
        => new(id, uniqueId, owner, key, isLegacyPlateauElement: true);

    private static PlateauContextInventoryElementFacts Unrelated(long id, string uniqueId, string? owner = null, string? key = null)
        => new(id, uniqueId, owner, key, isLegacyPlateauElement: false);

    [Theory]
    [InlineData("embedded", "local", "road", "53394611/200m/-1_2", "embedded")]
    [InlineData("embedded", "online", "road", "53394611/200m/-1_2", "unknown")]
    [InlineData("embedded", "local", "road", "private.rvt/200m/0_1", "unknown")]
    [InlineData("ground", "terrain", "ground", "project", "ground")]
    [InlineData("ground", "terrain", "ground", "other", "unknown")]
    [InlineData("embedded", "terrain", "ground", "project", "unknown")]
    [InlineData("linked-dxf", "local", "dxf", "grid:53394611|view:private-id", "linked-dxf")]
    [InlineData("linked-dxf", "online", "dxf", "grid:53394611-13101|shared", "linked-dxf")]
    [InlineData("linked-dxf", "local", "dxf", "grid:53394611|view:", "unknown")]
    public void Class_and_raw_identity_must_agree(string kind, string context, string layer, string partition, string expected)
    {
        var fact = Stamped(1, "uid", ValidStampKey("uid", context, layer, partition));
        fact.Kind = kind;
        fact.LinkStatus = "private.dxf";
        var row = Assert.Single(PlateauContextInventoryReader.Build("doc", 1, new[] { fact }).Entries);
        Assert.Equal(expected, row.Representation);
        Assert.Null(row.Lod);
        Assert.Equal(expected == "linked-dxf" ? "unknown" : null, row.LinkStatus);
        Assert.DoesNotContain("private", row.Partition);
        Assert.Equal(expected == "unknown" ? new[] { "select" } : new[] { "select", "refresh", "remove" }, row.SupportedActions);
    }

    [Theory]
    [InlineData("local", "rvt", "grid:53394611|shared", "PLATEAU local 53394611 site")]
    [InlineData("online", "building", "grid:53394611-13101|shared", "PLATEAU online building 53394611-13101 site")]
    [InlineData("terrain", "ground", "project", null)]
    [InlineData("local", "dxf", "grid:x|shared", null)]
    [InlineData("local", "rvt", "grid:x|view:v", null)]
    [InlineData("local", "rvt", "grid: x|shared", null)]
    [InlineData("local", "rvt", "grid:x|y|shared", null)]
    [InlineData("local", "rvt", "grid:x.rvt|shared", null)]
    public void Rvt_requires_a_shared_grid_and_known_source(string context, string layer, string partition, string? expected)
    {
        var identity = new PlateauContextIdentity(context, layer, partition);
        Assert.Equal(expected != null, PlateauContextMutation.TryRvtLink(identity, out string stem));
        Assert.Equal(expected ?? "", stem);
        Assert.Equal(expected == null ? "unknown" : "linked-rvt", PlateauContextMutation.Representation(identity, "linked-rvt"));
    }

    [Theory]
    [InlineData("loaded", "select,reload,unload,remove")]
    [InlineData("unloaded", "select,reload,remove")]
    [InlineData("not-found", "select,remove")]
    [InlineData("locally-unloaded", "select")]
    [InlineData("unknown", "select")]
    [InlineData(null, "select")]
    public void Only_eligible_original_rvt_instances_offer_link_actions(string? status, string actions)
    {
        var fact = Stamped(1, "uid", ValidStampKey("uid", "local", "rvt", "grid:1|shared"));
        fact.Kind = "linked-rvt";
        fact.LinkStatus = status;
        PlateauContextInventoryEntry Row() => Assert.Single(PlateauContextInventoryReader.Build("doc", 1, new[] { fact }).Entries);
        Assert.Equal(status ?? "unknown", Row().LinkStatus);
        Assert.Equal(actions.Split(','), Row().SupportedActions);
        fact.ManagedLinkHostIneligible = true;
        Assert.Equal(new[] { "select" }, Row().SupportedActions);
        fact.ManagedLinkHostIneligible = false;
        fact.Pinned = fact.InGroup = fact.SharedLink = true;
        Assert.Equal(new[] { "pinned", "in-group", "shared-link" }, Row().ProtectionReasons);
        Assert.Equal(new[] { "select" }, Row().SupportedActions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_unanimous_readable_stamps_surface_lod(bool copy)
    {
        var identity = new PlateauContextIdentity("local", "rvt", "grid:LOD2|shared");
        PlateauContextInventoryElementFacts Member(int id, string? lod, bool broken = false)
        {
            var json = new PlateauContextLinkKey(copy ? "source" : "uid" + id, identity, RevA, lod).ToJson();
            if (broken) json = json.Replace("\"version\":1", "\"version\":99999999999999999999999999999999");
            var fact = Stamped(id, "uid" + id, json);
            fact.Kind = "linked-rvt";
            fact.LinkStatus = "loaded";
            return fact;
        }
        PlateauContextInventoryEntry Row(params PlateauContextInventoryElementFacts[] facts)
            => Assert.Single(PlateauContextInventoryReader.Build("doc", 1, facts).Entries);
        var first = Member(1, "LOD2");
        Assert.Equal("LOD2", Row(first).Lod);
        Assert.Null(Row(Member(1, null)).Lod);
        var same = Row(first, Member(2, "LOD2"));
        Assert.Equal(copy ? "copy" : "ambiguous", same.Status);
        Assert.Equal("LOD2", same.Lod);
        Assert.Equal(new[] { "select" }, same.SupportedActions);
        Assert.Null(Row(first, Member(2, null)).Lod);
        Assert.Null(Row(first, Member(2, "LOD3")).Lod);
        var bad = Row(Member(1, "LOD2", broken: true));
        Assert.Equal("unreadable", bad.Status);
        Assert.Null(bad.Lod);
        Assert.Equal(new[] { "select" }, bad.SupportedActions);
    }

    [Theory]
    [InlineData("loaded", true)]
    [InlineData("unloaded", true)]
    [InlineData("not-found", false)]
    [InlineData("unknown", false)]
    public void Only_exclusive_unprotected_original_links_can_reload(string status, bool reload)
    {
        var stamp = ValidStampKey("uid", "local", "dxf", "grid:53394611|shared");
        var fact = Stamped(1, "uid", stamp);
        fact.Kind = "linked-dxf";
        fact.LinkStatus = status;
        PlateauContextInventoryEntry Row() => Assert.Single(PlateauContextInventoryReader.Build("doc", 1, new[] { fact }).Entries);
        Assert.DoesNotContain("unload", Row().SupportedActions);
        Assert.Equal(reload, Row().SupportedActions.Contains("reload"));
        Assert.Equal(status != "not-found", Row().SupportedActions.Contains("refresh"));
        Assert.Contains("remove", Row().SupportedActions);
        fact.Pinned = fact.InGroup = fact.SharedLink = true;
        Assert.Equal(new[] { "pinned", "in-group", "shared-link" }, Row().ProtectionReasons);
        Assert.Equal(new[] { "select" }, Row().SupportedActions);
        fact = Stamped(2, "copy", stamp);
        fact.Kind = "linked-dxf";
        fact.LinkStatus = status;
        Assert.Equal(new[] { "select" }, Row().SupportedActions);
    }

    [Theory]
    [InlineData("53394611", -4, 7)]
    [InlineData("533946", 0, -1)]
    public void Inventory_identifies_lightweight_cells_without_revealing_paths(string tile, int x, int y)
    {
        string partition = PlateauClayGrid.Partition(tile, (x, y));
        var facts = new[]
        {
            Stamped(10, "uid-10", ValidStampKey("uid-10", "local", "road", partition)),
            Stamped(20, "uid-20", ValidStampKey("uid-20", "local", "road",
                PlateauClayGrid.Partition("private.rvt", (x, y)))),
        };

        var result = PlateauContextInventoryReader.Build("doc-a", 1, facts);
        Assert.Equal(partition, Assert.Single(result.Entries, e => e.ElementIds.Contains(10)).Partition);
        Assert.Empty(Assert.Single(result.Entries, e => e.ElementIds.Contains(20)).Partition);
    }

    [Fact]
    public void A_partial_selection_cannot_be_reported_as_a_success()
    {
        var host = new FakeInventoryHost("doc-a", revision: 5)
        {
            Facts = new[]
            {
                Stamped(10, "uid-10", ValidStampKey("template", "local", "road", "part1")),
                Stamped(11, "uid-11", ValidStampKey("template", "local", "road", "part1")),
            },
            SelectOverride = _ => 1,
        };

        var result = PlateauContextInventorySelectionService.Inspect(host.Document, "doc-a", 5, host);
        var group = Assert.Single(result.Entries);
        Assert.Equal(2, group.Count);
        var failed = Assert.Throws<RpcFailureException>(() =>
            PlateauContextInventorySelectionService.Select(host.Document, "doc-a", 5, group.EntryId, host));
        Assert.Equal(PlateauContextInventoryCodes.Unavailable, failed.Code);
    }

    [Fact]
    public void Groups_originals_copies_duplicate_originals_and_unreadable_distinctly()
    {
        var facts = new[]
        {
            // Single original terrain
            Stamped(10, "uid-10", ValidStampKey("uid-10", "terrain", "ground", "project")),
            // Two copies of terrain
            Stamped(11, "uid-11", ValidStampKey("uid-10", "terrain", "ground", "project")),
            Stamped(12, "uid-12", ValidStampKey("uid-10", "terrain", "ground", "project")),
            // Duplicate originals for same linked DXF identity -> ambiguous
            Stamped(20, "uid-20", ValidStampKey("uid-20", "local", "dxf", "grid:53394611|shared")),
            Stamped(21, "uid-21", ValidStampKey("uid-21", "local", "dxf", "grid:53394611|shared")),
            // Copy of the same linked DXF stays distinct from ambiguous originals
            Stamped(22, "uid-22", ValidStampKey("uid-20", "local", "dxf", "grid:53394611|shared")),
            // Unreadable malformed stamp
            Stamped(30, "uid-30", "{broken"),
            // Unreadable empty stamp
            Stamped(31, "uid-31", ""),
            // Unreadable future version stamp with safe unrecognized layer
            Stamped(32, "uid-32", "{\"version\":2,\"uniqueId\":\"uid-32\",\"contextId\":\"online\",\"layer\":\"waterBody\",\"partition\":\"grid:53394611|shared\",\"revision\":\"" + RevA + "\"}"),
            // Legacy elements (no current context stamp)
            Legacy(40, "uid-40"),
            Legacy(41, "uid-41", "RevitGeoSuite.PlateauImport", "plateau-element|uid-41"),
            // Unrelated elements (ignored)
            Unrelated(50, "uid-50"),
            Unrelated(51, "uid-51", "Kanizu.HandoverV2.Shell", "shell-1"),
        };

        PlateauContextInventoryResult result = PlateauContextInventoryReader.Build("doc-1", 4, facts);

        Assert.Equal(2, result.LegacyCount);
        Assert.Equal(6, result.Entries.Count);

        PlateauContextInventoryEntry dxfAmbiguous = Assert.Single(result.Entries, e => e.ContextId == "local" && e.Layer == "dxf" && e.Status == "ambiguous");
        Assert.Equal("grid:53394611|shared", dxfAmbiguous.Partition);
        Assert.Equal(2, dxfAmbiguous.Count);
        Assert.Equal(new long[] { 20, 21 }, dxfAmbiguous.ElementIds);

        PlateauContextInventoryEntry dxfCopy = Assert.Single(result.Entries, e => e.ContextId == "local" && e.Layer == "dxf" && e.Status == "copy");
        Assert.Equal(1, dxfCopy.Count);
        Assert.Equal(new long[] { 22 }, dxfCopy.ElementIds);

        PlateauContextInventoryEntry futureUnreadable = Assert.Single(result.Entries, e => e.ContextId == "online" && e.Layer == "waterBody");
        Assert.Equal("unreadable", futureUnreadable.Status);
        Assert.Equal("grid:53394611|shared", futureUnreadable.Partition);
        Assert.Equal(1, futureUnreadable.Count);
        Assert.Equal(new long[] { 32 }, futureUnreadable.ElementIds);

        PlateauContextInventoryEntry terrainOriginal = Assert.Single(result.Entries, e => e.ContextId == "terrain" && e.Layer == "ground" && e.Status == "original");
        Assert.Equal("project", terrainOriginal.Partition);
        Assert.Equal(1, terrainOriginal.Count);
        Assert.Equal(new long[] { 10 }, terrainOriginal.ElementIds);

        PlateauContextInventoryEntry terrainCopy = Assert.Single(result.Entries, e => e.ContextId == "terrain" && e.Layer == "ground" && e.Status == "copy");
        Assert.Equal(2, terrainCopy.Count);
        Assert.Equal(new long[] { 11, 12 }, terrainCopy.ElementIds);

        PlateauContextInventoryEntry unknownUnreadable = Assert.Single(result.Entries, e => e.ContextId == "" && e.Layer == "" && e.Partition == "");
        Assert.Equal("unreadable", unknownUnreadable.Status);
        Assert.Equal(2, unknownUnreadable.Count);
        Assert.Equal(new long[] { 30, 31 }, unknownUnreadable.ElementIds);
    }

    [Fact]
    public void Ordering_and_opaque_entry_ids_are_deterministic_and_bound_to_context_and_members()
    {
        var a = Stamped(10, "uid-10", ValidStampKey("uid-10", "terrain", "ground", "project"));
        var b = Stamped(11, "uid-11", ValidStampKey("uid-10", "terrain", "ground", "project"));
        var c = Stamped(12, "uid-12", ValidStampKey("uid-10", "terrain", "ground", "project"));

        PlateauContextInventoryResult forward = PlateauContextInventoryReader.Build("doc-1", 7, new[] { a, b, c });
        PlateauContextInventoryResult reversed = PlateauContextInventoryReader.Build("doc-1", 7, new[] { c, b, a });

        Assert.Equal(forward.Entries.Select(e => e.EntryId), reversed.Entries.Select(e => e.EntryId));
        Assert.Equal(forward.Entries.Select(e => e.Status), reversed.Entries.Select(e => e.Status));

        // Bound to documentId
        PlateauContextInventoryResult otherDoc = PlateauContextInventoryReader.Build("doc-2", 7, new[] { a, b, c });
        Assert.NotEqual(forward.Entries[0].EntryId, otherDoc.Entries[0].EntryId);

        // Bound to revision
        PlateauContextInventoryResult otherRev = PlateauContextInventoryReader.Build("doc-1", 8, new[] { a, b, c });
        Assert.NotEqual(forward.Entries[0].EntryId, otherRev.Entries[0].EntryId);

        // Bound to sorted member identities
        var d = Stamped(13, "uid-13", ValidStampKey("uid-10", "terrain", "ground", "project"));
        PlateauContextInventoryResult changedCopyMembers = PlateauContextInventoryReader.Build("doc-1", 7, new[] { a, b, d });
        Assert.Equal(forward.Entries[0].EntryId, changedCopyMembers.Entries[0].EntryId);
        Assert.NotEqual(forward.Entries[1].EntryId, changedCopyMembers.Entries[1].EntryId);

        // Opaque: does not expose raw UniqueIds, element IDs, or documentId
        foreach (PlateauContextInventoryEntry entry in forward.Entries)
        {
            Assert.StartsWith("pce1:", entry.EntryId, StringComparison.Ordinal);
            Assert.DoesNotContain("uid-10", entry.EntryId, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("uid-11", entry.EntryId, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("doc-1", entry.EntryId, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Redacts_local_file_paths_filenames_and_raw_unique_ids_from_display_fields()
    {
        const string viewUniqueId = "12345678-1234-1234-1234-123456789abc-00001234";
        const string otherViewUniqueId = "abcdefab-1234-1234-1234-123456789abc-00009999";

        var facts = new[]
        {
            // View-specific linked DXF carries view UniqueId in partition -> must hash view token, never leak raw UID
            Stamped(100, "uid-100", ValidStampKey("uid-100", "local", "dxf", "grid:53394611|view:" + viewUniqueId)),
            Stamped(101, "uid-101", ValidStampKey("uid-101", "local", "dxf", "grid:53394611|view:" + otherViewUniqueId)),
            // Tampered / user-controlled paths and filenames in valid v1 stamp
            Stamped(102, "uid-102", ValidStampKey("uid-102", @"C:\Users\alice\secret\plateau.gml", "building", @"/home/alice/model.rvt")),
            // UNC path and filename in unreadable stamp
            Stamped(103, "uid-103", "{\"version\":2,\"uniqueId\":\"uid-103\",\"contextId\":\"\\\\\\\\server\\\\share\\\\data\",\"layer\":\"PLATEAU 533945.dxf\",\"partition\":\"12345678-1234-1234-1234-123456789abc-00001234\"}"),
        };

        PlateauContextInventoryResult result = PlateauContextInventoryReader.Build("doc-1", 1, facts);

        // Two view-specific links stay distinct without leaking either view UniqueId
        PlateauContextInventoryEntry[] viewEntries = result.Entries.Where(e => e.ContextId == "local" && e.Layer == "dxf").ToArray();
        Assert.Equal(2, viewEntries.Length);
        Assert.NotEqual(viewEntries[0].Partition, viewEntries[1].Partition);
        foreach (PlateauContextInventoryEntry entry in viewEntries)
        {
            Assert.StartsWith("grid:53394611|view:", entry.Partition, StringComparison.Ordinal);
            Assert.DoesNotContain(viewUniqueId, entry.Partition, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(otherViewUniqueId, entry.Partition, StringComparison.OrdinalIgnoreCase);
        }

        // Paths and filenames are redacted to empty string
        PlateauContextInventoryEntry buildingEntry = Assert.Single(result.Entries, e => e.Layer == "building");
        Assert.Equal("", buildingEntry.ContextId);
        Assert.Equal("", buildingEntry.Partition);
        Assert.Equal("original", buildingEntry.Status);

        PlateauContextInventoryEntry unreadableEntry = Assert.Single(result.Entries, e => e.Status == "unreadable");
        Assert.Equal("", unreadableEntry.ContextId);
        Assert.Equal("", unreadableEntry.Layer);
        Assert.Equal("", unreadableEntry.Partition);

        // No leaked path or UID anywhere in the response
        foreach (PlateauContextInventoryEntry entry in result.Entries)
        {
            string combined = entry.EntryId + "|" + entry.ContextId + "|" + entry.Layer + "|" + entry.Partition;
            Assert.DoesNotContain("alice", combined, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("server", combined, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(".gml", combined, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(".rvt", combined, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(".dxf", combined, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(viewUniqueId, combined, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Legacy_classifier_recognizes_older_plateau_elements_and_excludes_unrelated_or_current_stamped_ones()
    {
        // Legacy DirectShapes (local & online, RevitGeoSuite & KanizuRevit, unstamped or old per-feature stamp)
        Assert.True(PlateauContextLegacyClassifier.IsLegacyDirectShape("RevitGeoSuite.PlateauImport", null, null));
        Assert.True(PlateauContextLegacyClassifier.IsLegacyDirectShape("KanizuRevit.PlateauImport", "RevitGeoSuite.PlateauImport", "plateau-element|u1"));
        Assert.True(PlateauContextLegacyClassifier.IsLegacyDirectShape("RevitGeoSuite.PlateauImport.Online", null, null));
        Assert.True(PlateauContextLegacyClassifier.IsLegacyDirectShape("KanizuRevit.PlateauImport.Online", "KanizuRevit.PlateauImport.Online", "plateau-element|u2"));

        // Excluded DirectShapes: unrelated appId, current context stamp, or foreign ownership stamp
        Assert.False(PlateauContextLegacyClassifier.IsLegacyDirectShape(null, null, null));
        Assert.False(PlateauContextLegacyClassifier.IsLegacyDirectShape("SomeOtherAddin", null, null));
        Assert.False(PlateauContextLegacyClassifier.IsLegacyDirectShape("RevitGeoSuite.PlateauImport", PlateauContextOwnership.OwnerApplicationId, "{}"));
        Assert.False(PlateauContextLegacyClassifier.IsLegacyDirectShape("RevitGeoSuite.PlateauImport", "Kanizu.HandoverV2.Shell", "shell-1"));

        // Legacy ground surfaces
        Assert.True(PlateauContextLegacyClassifier.IsLegacyGround("RevitGeoSuite.PlateauGround", hasOwnershipStamp: false));
        Assert.True(PlateauContextLegacyClassifier.IsLegacyGround("KanizuRevit.PlateauGround", hasOwnershipStamp: false));
        Assert.False(PlateauContextLegacyClassifier.IsLegacyGround("RevitGeoSuite.PlateauGround", hasOwnershipStamp: true));
        Assert.False(PlateauContextLegacyClassifier.IsLegacyGround("User terrain", hasOwnershipStamp: false));
        Assert.False(PlateauContextLegacyClassifier.IsLegacyGround(null, hasOwnershipStamp: false));

        // Legacy embedded DXF basemaps
        Assert.True(PlateauContextLegacyClassifier.IsLegacyEmbeddedDxf(isLinked: false, "PLATEAU 533945.dxf", hasOwnershipStamp: false));
        Assert.True(PlateauContextLegacyClassifier.IsLegacyEmbeddedDxf(isLinked: false, "PLATEAU Online Basemap.dxf", hasOwnershipStamp: false));
        Assert.False(PlateauContextLegacyClassifier.IsLegacyEmbeddedDxf(isLinked: true, "PLATEAU 533945.dxf", hasOwnershipStamp: false));
        Assert.False(PlateauContextLegacyClassifier.IsLegacyEmbeddedDxf(isLinked: false, "PLATEAU 533945.dxf", hasOwnershipStamp: true));
        Assert.False(PlateauContextLegacyClassifier.IsLegacyEmbeddedDxf(isLinked: false, "SurveyPlan.dwg", hasOwnershipStamp: false));
        Assert.False(PlateauContextLegacyClassifier.IsLegacyEmbeddedDxf(isLinked: false, "OSM Buildings Basemap.dxf", hasOwnershipStamp: false));

        // Element with BOTH current context stamp and legacy flag is counted only in entries, never legacyCount
        var both = Stamped(77, "uid-77", ValidStampKey("uid-77", "terrain", "ground", "project"), isLegacy: true);
        PlateauContextInventoryResult result = PlateauContextInventoryReader.Build("doc-1", 1, new[] { both });
        Assert.Single(result.Entries);
        Assert.Equal(0, result.LegacyCount);
    }

    [Fact]
    public void Inspect_and_select_succeed_for_matching_document_and_revision_without_georeference()
    {
        var host = new FakeInventoryHost("doc-a", revision: 5)
        {
            Facts = new[]
            {
                Stamped(10, "uid-10", ValidStampKey("uid-10", "terrain", "ground", "project")),
                Stamped(11, "uid-11", ValidStampKey("uid-10", "terrain", "ground", "project")),
                Stamped(12, "uid-12", ValidStampKey("uid-10", "terrain", "ground", "project")),
                Legacy(99, "uid-99"),
            },
        };

        PlateauContextInspectResponse inspected = PlateauContextInventorySelectionService.Inspect(host.Document, "doc-a", 5, host);

        Assert.Equal("doc-a", inspected.DocumentId);
        Assert.Equal(5, inspected.Revision);
        Assert.Equal(1, inspected.LegacyCount);
        Assert.Equal(2, inspected.Entries.Length);
        Assert.Empty(host.SelectionCalls);

        PlateauContextEntry copyEntry = Assert.Single(inspected.Entries, e => e.Status == "copy");
        PlateauContextSelectResponse selected = PlateauContextInventorySelectionService.Select(host.Document, "doc-a", 5, copyEntry.EntryId, host);

        Assert.Equal("doc-a", selected.DocumentId);
        Assert.Equal(5, selected.Revision);
        Assert.Equal(2, selected.SelectedCount);
        Assert.Single(host.SelectionCalls);
        Assert.Equal(new long[] { 11, 12 }, host.SelectionCalls[0]);

        // Selecting the original selects ONLY the original, never its copies
        PlateauContextEntry originalEntry = Assert.Single(inspected.Entries, e => e.Status == "original");
        PlateauContextSelectResponse selectedOriginal = PlateauContextInventorySelectionService.Select(host.Document, "doc-a", 5, originalEntry.EntryId, host);
        Assert.Equal(1, selectedOriginal.SelectedCount);
        Assert.Equal(new long[] { 10 }, host.SelectionCalls[1]);
    }

    [Fact]
    public void Selects_all_members_of_ambiguous_and_unreadable_entries_and_handles_empty_documents()
    {
        var emptyHost = new FakeInventoryHost("doc-empty", revision: 1);
        PlateauContextInspectResponse empty = PlateauContextInventorySelectionService.Inspect(emptyHost.Document, "doc-empty", 1, emptyHost);
        Assert.Equal("doc-empty", empty.DocumentId);
        Assert.Equal(1, empty.Revision);
        Assert.Empty(empty.Entries);
        Assert.Equal(0, empty.LegacyCount);
        Assert.Empty(emptyHost.SelectionCalls);

        var host = new FakeInventoryHost("doc-a", revision: 2)
        {
            Facts = new[]
            {
                // Duplicate element id 20 is deduplicated and not mistaken for a duplicate original
                Stamped(20, "uid-20", ValidStampKey("uid-20", "terrain", "ground", "project")),
                Stamped(20, "uid-20", ValidStampKey("uid-20", "terrain", "ground", "project")),
                // Two distinct elements claiming original for the same DXF identity -> ambiguous
                Stamped(30, "uid-30", ValidStampKey("uid-30", "local", "dxf", "grid:53394611|shared")),
                Stamped(31, "uid-31", ValidStampKey("uid-31", "local", "dxf", "grid:53394611|shared")),
                // Two unreadable malformed elements
                Stamped(40, "uid-40", "not-json"),
                Stamped(41, "uid-41", "{broken"),
                // Unrecognized safe contextId on valid v1 stamp surfaced as plain text
                Stamped(50, "uid-50", ValidStampKey("uid-50", "kiban-custom", "building", "grid:53394611")),
            },
        };

        PlateauContextInspectResponse inspected = PlateauContextInventorySelectionService.Inspect(host.Document, "doc-a", 2, host);
        Assert.Equal(4, inspected.Entries.Length);
        Assert.Single(inspected.Entries, e => e.ContextId == "terrain" && e.Status == "original" && e.Count == 1);
        Assert.Single(inspected.Entries, e => e.ContextId == "kiban-custom" && e.Status == "original" && e.Count == 1);

        PlateauContextEntry ambiguous = Assert.Single(inspected.Entries, e => e.Status == "ambiguous");
        PlateauContextSelectResponse selAmbiguous = PlateauContextInventorySelectionService.Select(host.Document, "doc-a", 2, ambiguous.EntryId, host);
        Assert.Equal(2, selAmbiguous.SelectedCount);
        Assert.Equal(new long[] { 30, 31 }, host.SelectionCalls[0]);

        PlateauContextEntry unreadable = Assert.Single(inspected.Entries, e => e.Status == "unreadable");
        PlateauContextSelectResponse selUnreadable = PlateauContextInventorySelectionService.Select(host.Document, "doc-a", 2, unreadable.EntryId, host);
        Assert.Equal(2, selUnreadable.SelectedCount);
        Assert.Equal(new long[] { 40, 41 }, host.SelectionCalls[1]);
    }

    [Fact]
    public void Closed_document_during_identify_refuses_with_no_project_and_zero_selection_callbacks()
    {
        var host = new FakeInventoryHost("doc-a", revision: 1)
        {
            IdentifyFailure = new InvalidOperationException(@"Document closed at C:\Users\alice\model.rvt"),
        };

        var inspectEx = Assert.Throws<RpcFailureException>(() =>
            PlateauContextInventorySelectionService.Inspect(host.Document, "doc-a", 1, host));
        Assert.Equal(PlateauContextInventoryCodes.NoProject, inspectEx.Code);
        Assert.DoesNotContain("alice", inspectEx.Message, StringComparison.OrdinalIgnoreCase);

        var selectEx = Assert.Throws<RpcFailureException>(() =>
            PlateauContextInventorySelectionService.Select(host.Document, "doc-a", 1, "pce1:abc", host));
        Assert.Equal(PlateauContextInventoryCodes.NoProject, selectEx.Code);
        Assert.Empty(host.SelectionCalls);
    }

    [Fact]
    public void Entry_id_changes_when_identity_or_status_changes()
    {
        var original = PlateauContextInventoryReader.Build("doc-1", 1, new[]
        {
            Stamped(10, "uid-10", ValidStampKey("uid-10", "local", "dxf", "grid:1|shared")),
        });
        var differentContext = PlateauContextInventoryReader.Build("doc-1", 1, new[]
        {
            Stamped(10, "uid-10", ValidStampKey("uid-10", "online", "dxf", "grid:1|shared")),
        });
        var differentLayer = PlateauContextInventoryReader.Build("doc-1", 1, new[]
        {
            Stamped(10, "uid-10", ValidStampKey("uid-10", "local", "building", "grid:1|shared")),
        });
        var differentPartition = PlateauContextInventoryReader.Build("doc-1", 1, new[]
        {
            Stamped(10, "uid-10", ValidStampKey("uid-10", "local", "dxf", "grid:2|shared")),
        });
        var copySameMember = PlateauContextInventoryReader.Build("doc-1", 1, new[]
        {
            Stamped(10, "uid-10", ValidStampKey("uid-other", "local", "dxf", "grid:1|shared")),
        });

        string baseId = original.Entries[0].EntryId;
        Assert.NotEqual(baseId, differentContext.Entries[0].EntryId);
        Assert.NotEqual(baseId, differentLayer.Entries[0].EntryId);
        Assert.NotEqual(baseId, differentPartition.Entries[0].EntryId);
        Assert.NotEqual(baseId, copySameMember.Entries[0].EntryId);
    }

    [Fact]
    public void Stale_or_invalid_requests_produce_zero_selection_callbacks()
    {
        var host = new FakeInventoryHost("doc-a", revision: 5)
        {
            Facts = new[]
            {
                Stamped(10, "uid-10", ValidStampKey("uid-10", "terrain", "ground", "project")),
            },
        };

        PlateauContextInspectResponse inspected = PlateauContextInventorySelectionService.Inspect(host.Document, "doc-a", 5, host);
        string validEntryId = inspected.Entries[0].EntryId;

        // 1. Revision advanced (e.g. undo/edit) -> PLATEAU_CONTEXT_STALE, zero selection callbacks
        host.Revision = 6;
        var staleRev = Assert.Throws<RpcFailureException>(() =>
            PlateauContextInventorySelectionService.Select(host.Document, "doc-a", 5, validEntryId, host));
        Assert.Equal(PlateauContextInventoryCodes.Stale, staleRev.Code);
        Assert.Empty(host.SelectionCalls);

        // 2. Document switched -> PLATEAU_CONTEXT_STALE, zero selection callbacks
        host.Revision = 5;
        host.LiveDocumentId = "doc-b";
        var staleDoc = Assert.Throws<RpcFailureException>(() =>
            PlateauContextInventorySelectionService.Select(host.Document, "doc-a", 5, validEntryId, host));
        Assert.Equal(PlateauContextInventoryCodes.Stale, staleDoc.Code);
        Assert.Empty(host.SelectionCalls);

        // 3. No active project / family document -> PLATEAU_CONTEXT_NO_PROJECT, zero selection callbacks
        var noProject = Assert.Throws<RpcFailureException>(() =>
            PlateauContextInventorySelectionService.Select<object>(null, "doc-a", 5, validEntryId, host));
        Assert.Equal(PlateauContextInventoryCodes.NoProject, noProject.Code);
        Assert.Empty(host.SelectionCalls);

        // 4. Raw element ID or unknown entry ID at matching revision -> PLATEAU_CONTEXT_STALE, zero selection callbacks
        host.LiveDocumentId = "doc-a";
        foreach (string badEntryId in new[] { "", "   ", "10", "pce1:0000000000000000000000000000000000000000000000000000000000000000" })
        {
            var badEntry = Assert.Throws<RpcFailureException>(() =>
                PlateauContextInventorySelectionService.Select(host.Document, "doc-a", 5, badEntryId, host));
            Assert.Equal(PlateauContextInventoryCodes.Stale, badEntry.Code);
        }

        Assert.Empty(host.SelectionCalls);
    }

    [Fact]
    public void Failed_selection_or_host_read_failure_returns_unavailable_without_leaking_paths()
    {
        var host = new FakeInventoryHost("doc-a", revision: 3)
        {
            Facts = new[]
            {
                Stamped(10, "uid-10", ValidStampKey("uid-10", "terrain", "ground", "project")),
            },
        };

        string entryId = PlateauContextInventorySelectionService.Inspect(host.Document, "doc-a", 3, host).Entries[0].EntryId;

        // Selection sink selects 0 elements -> failed selection is never a success
        host.SelectOverride = _ => 0;
        var zeroSelected = Assert.Throws<RpcFailureException>(() =>
            PlateauContextInventorySelectionService.Select(host.Document, "doc-a", 3, entryId, host));
        Assert.Equal(PlateauContextInventoryCodes.Unavailable, zeroSelected.Code);

        // Selection sink throws with a local file path -> PLATEAU_CONTEXT_UNAVAILABLE, no path leaked
        host.SelectOverride = _ => throw new InvalidOperationException(@"Cannot select in C:\Users\alice\secret.rvt");
        var selectFailed = Assert.Throws<RpcFailureException>(() =>
            PlateauContextInventorySelectionService.Select(host.Document, "doc-a", 3, entryId, host));
        Assert.Equal(PlateauContextInventoryCodes.Unavailable, selectFailed.Code);
        Assert.DoesNotContain("alice", selectFailed.Message, StringComparison.OrdinalIgnoreCase);

        // ReadFacts throws with a local file path -> PLATEAU_CONTEXT_UNAVAILABLE, zero selection callbacks
        host.SelectionCalls.Clear();
        host.ReadFailure = new InvalidOperationException(@"Storage failed for C:\Users\alice\secret.rvt");
        var readFailed = Assert.Throws<RpcFailureException>(() =>
            PlateauContextInventorySelectionService.Inspect(host.Document, "doc-a", 3, host));
        Assert.Equal(PlateauContextInventoryCodes.Unavailable, readFailed.Code);
        Assert.DoesNotContain("alice", readFailed.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(host.SelectionCalls);
    }

    [Fact]
    public void Bounded_work_refuses_excessive_elements_or_entries_cleanly()
    {
        var host = new FakeInventoryHost("doc-a", revision: 1)
        {
            Facts = Enumerable.Range(1, 5)
                .Select(i => Stamped(i, "uid-" + i, ValidStampKey("uid-" + i, "local", "dxf", "grid:" + i + "|shared")))
                .ToArray(),
        };

        var tooManyElements = Assert.Throws<RpcFailureException>(() =>
            PlateauContextInventorySelectionService.Inspect(host.Document, "doc-a", 1, host, maxElements: 3, maxEntries: 100));
        Assert.Equal(PlateauContextInventoryCodes.Unavailable, tooManyElements.Code);

        var tooManyEntries = Assert.Throws<RpcFailureException>(() =>
            PlateauContextInventorySelectionService.Inspect(host.Document, "doc-a", 1, host, maxElements: 100, maxEntries: 2));
        Assert.Equal(PlateauContextInventoryCodes.Unavailable, tooManyEntries.Code);

        // Huge unreadable stamp key is bounded and never crashes
        string hugeKey = new string('x', PlateauContextInventoryReader.MaxStampKeyLength + 500);
        PlateauContextInventoryResult boundedStamp = PlateauContextInventoryReader.Build(
            "doc-a",
            1,
            new[] { Stamped(1, "uid-1", hugeKey) });
        PlateauContextInventoryEntry entry = Assert.Single(boundedStamp.Entries);
        Assert.Equal("unreadable", entry.Status);
        Assert.Equal("", entry.ContextId);
        Assert.Equal("", entry.Layer);
        Assert.Equal("", entry.Partition);
    }

    [Fact]
    public async Task Handlers_refuse_invalid_payloads_before_queuing_revit_work()
    {
        var inspectHandler = new PlateauContextInspectHandler();
        var selectHandler = new PlateauContextSelectHandler();

        Assert.Equal("plateau.context.inspect", inspectHandler.Method);
        Assert.Equal("plateau.context.select", selectHandler.Method);

        foreach (JObject? badInspect in new JObject?[]
        {
            null,
            new JObject(),
            new JObject { ["documentId"] = "   ", ["revision"] = 1 },
            new JObject { ["documentId"] = 123, ["revision"] = 1 },
            new JObject { ["documentId"] = "doc-a", ["revision"] = "1" },
            new JObject { ["documentId"] = "doc-a", ["revision"] = 1.5 },
            new JObject { ["documentId"] = "doc-a", ["revision"] = -1 },
        })
        {
            var ex = await Assert.ThrowsAsync<RpcFailureException>(() => inspectHandler.HandleAsync(badInspect));
            Assert.Equal(PlateauContextInventoryCodes.Stale, ex.Code);
        }

        foreach (JObject? badSelect in new JObject?[]
        {
            null,
            new JObject { ["documentId"] = "doc-a", ["revision"] = 1 },
            new JObject { ["documentId"] = "doc-a", ["revision"] = 1, ["entryId"] = "   " },
            new JObject { ["documentId"] = "doc-a", ["revision"] = 1, ["entryId"] = 42 },
            new JObject { ["documentId"] = "", ["revision"] = 1, ["entryId"] = "pce1:abc" },
            new JObject { ["documentId"] = "doc-a", ["revision"] = -2, ["entryId"] = "pce1:abc" },
            new JObject { ["documentId"] = "doc-a", ["revision"] = 1, ["elementIds"] = new JArray(10, 20) },
            JObject.Parse("{\"documentId\":\"doc-a\",\"revision\":999999999999999999999999,\"entryId\":\"pce1:abc\"}"),
        })
        {
            var ex = await Assert.ThrowsAsync<RpcFailureException>(() => selectHandler.HandleAsync(badSelect));
            Assert.Equal(PlateauContextInventoryCodes.Stale, ex.Code);
        }
    }

    [Fact]
    public async Task WebRpcBridge_propagates_exact_refusal_code_for_both_handlers()
    {
        var bridge = new WebRpcBridge();
        bridge.RegisterHandler(new PlateauContextInspectHandler());
        bridge.RegisterHandler(new PlateauContextSelectHandler());

        string inspectWire = await bridge.DispatchRequestAsync(JsonConvert.SerializeObject(new RpcEnvelope
        {
            Kind = "req",
            Id = "req-1",
            Method = "plateau.context.inspect",
            Payload = new JObject { ["documentId"] = "", ["revision"] = 0 },
        }));
        RpcEnvelope? inspectEnv = JsonConvert.DeserializeObject<RpcEnvelope>(inspectWire);
        Assert.NotNull(inspectEnv?.Error);
        Assert.Equal(PlateauContextInventoryCodes.Stale, inspectEnv!.Error!.Code);

        string selectWire = await bridge.DispatchRequestAsync(JsonConvert.SerializeObject(new RpcEnvelope
        {
            Kind = "req",
            Id = "req-2",
            Method = "plateau.context.select",
            Payload = new JObject { ["documentId"] = "doc-a", ["revision"] = 1, ["elementIds"] = new JArray(10) },
        }));
        RpcEnvelope? selectEnv = JsonConvert.DeserializeObject<RpcEnvelope>(selectWire);
        Assert.NotNull(selectEnv?.Error);
        Assert.Equal(PlateauContextInventoryCodes.Stale, selectEnv!.Error!.Code);
    }

    [Fact]
    public void Wire_contract_dtos_match_shared_plateau_manage_schema()
    {
        JsonSerializerSettings wireSettings = new()
        {
            ContractResolver = new DefaultContractResolver
            {
                NamingStrategy = new CamelCaseNamingStrategy
                {
                    ProcessDictionaryKeys = false,
                    OverrideSpecifiedNames = true,
                },
            },
        };

        JObject inspectReq = JObject.Parse(JsonConvert.SerializeObject(new PlateauContextInspectRequest
        {
            DocumentId = "doc-a",
            Revision = 3,
        }, wireSettings));
        Assert.Equal(new[] { "documentId", "revision" }, inspectReq.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

        JObject inspectRes = JObject.Parse(JsonConvert.SerializeObject(new PlateauContextInspectResponse
        {
            DocumentId = "doc-a",
            Revision = 3,
            LegacyCount = 2,
            Entries = new[]
            {
                new PlateauContextEntry
                {
                    EntryId = "pce1:abc",
                    ContextId = "terrain",
                    Layer = "ground",
                    Partition = "project",
                    Count = 1,
                    Status = "original",
                },
            },
        }, wireSettings));
        Assert.Equal(new[] { "documentId", "entries", "legacyCount", "revision" }, inspectRes.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        JObject entryObj = (JObject)((JArray)inspectRes["entries"]!)[0];
        Assert.Equal(new[] { "contextId", "count", "entryId", "isProtected", "layer", "linkStatus", "lod", "partition",
            "protectionReasons", "representation", "status", "supportedActions" },
            entryObj.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

        JObject selectReq = JObject.Parse(JsonConvert.SerializeObject(new PlateauContextSelectRequest
        {
            DocumentId = "doc-a",
            Revision = 3,
            EntryId = "pce1:abc",
        }, wireSettings));
        Assert.Equal(new[] { "documentId", "entryId", "revision" }, selectReq.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

        JObject selectRes = JObject.Parse(JsonConvert.SerializeObject(new PlateauContextSelectResponse
        {
            DocumentId = "doc-a",
            Revision = 3,
            SelectedCount = 1,
        }, wireSettings));
        Assert.Equal(new[] { "documentId", "revision", "selectedCount" }, selectRes.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
    }

    private sealed class FakeInventoryHost : IPlateauContextInventoryHost<object>
    {
        public FakeInventoryHost(string liveDocumentId, long revision)
        {
            LiveDocumentId = liveDocumentId;
            Revision = revision;
        }

        public object Document { get; } = new();

        public string LiveDocumentId { get; set; }

        public long Revision { get; set; }

        public IReadOnlyList<PlateauContextInventoryElementFacts> Facts { get; set; } = Array.Empty<PlateauContextInventoryElementFacts>();

        public Exception? IdentifyFailure { get; set; }

        public Exception? ReadFailure { get; set; }

        public Func<IReadOnlyList<long>, int>? SelectOverride { get; set; }

        public List<long[]> SelectionCalls { get; } = new();

        public string Identify(object context)
        {
            Assert.Same(Document, context);
            if (IdentifyFailure is not null) throw IdentifyFailure;
            return LiveDocumentId;
        }

        public (string? ActiveDocumentId, long Revision) Observe(string? documentId)
            => (documentId, Revision);

        public IReadOnlyList<PlateauContextInventoryElementFacts> ReadFacts(object context, int maxElements)
        {
            Assert.Same(Document, context);
            if (ReadFailure is not null) throw ReadFailure;
            if (Facts.Count > maxElements) throw new PlateauContextInventoryBoundExceededException("Element bound exceeded.");
            return Facts;
        }

        public int SelectElements(object context, IReadOnlyList<long> elementIds)
        {
            Assert.Same(Document, context);
            long[] copy = elementIds.ToArray();
            SelectionCalls.Add(copy);
            return SelectOverride is not null ? SelectOverride(copy) : copy.Length;
        }
    }
}
