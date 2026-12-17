using System;
using System.Collections.Generic;
using System.Linq;
using RevitGeoSuite.PlateauImport;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

public sealed class PlateauContextOwnershipTests
{
    private static readonly string RevA = new('a', 64);
    private static readonly string RevB = new('b', 64);

    [Fact]
    public void Link_key_is_canonical_camel_case_json()
    {
        var key = new PlateauContextLinkKey("uid-1", PlateauContextIdentity.Terrain, RevA);

        Assert.Equal(
            "{\"version\":1,\"uniqueId\":\"uid-1\",\"contextId\":\"terrain\",\"layer\":\"ground\",\"partition\":\"project\",\"revision\":\"" + RevA + "\"}",
            key.ToJson());
        Assert.Equal("KanizuRevit.PlateauContext.v1", PlateauContextOwnership.OwnerApplicationId);
    }

    [Fact]
    public void Link_key_round_trips()
    {
        var key = new PlateauContextLinkKey("uid-1", new PlateauContextIdentity("ctx", "landUse", "grid=5339"), RevB);

        Assert.True(PlateauContextLinkKey.TryParse(key.ToJson(), out PlateauContextLinkKey? parsed));
        Assert.Equal("uid-1", parsed!.UniqueId);
        Assert.Equal(new PlateauContextIdentity("ctx", "landUse", "grid=5339"), parsed.Identity);
        Assert.Equal(RevB, parsed.Revision);
    }

    [Fact]
    public void Only_canonical_optional_lods_round_trip_as_the_last_property()
    {
        Assert.True(PlateauContextOwnership.IsKnownLayer("rvt"));
        var identity = new PlateauContextIdentity("local", "rvt", "grid:1|shared");
        var legacy = new PlateauContextLinkKey("uid", identity, RevA, null).ToJson();
        Assert.True(PlateauContextLinkKey.TryParse(legacy, out var old));
        Assert.Null(old!.Lod);
        foreach (var lod in new[] { "LOD0", "LOD1", "LOD2", "LOD3", "LOD4" })
        {
            string json = new PlateauContextLinkKey("uid", identity, RevA, lod).ToJson();
            Assert.Equal(legacy.Replace("}", ",\"lod\":\"" + lod + "\"}"), json);
            Assert.True(PlateauContextLinkKey.TryParse(json, out var parsed));
            Assert.Equal(lod, parsed!.Lod);
        }
        foreach (string invalid in new[] { "", "2", "lod2", "LOD5", "C:/a.rvt" })
        {
            Assert.Throws<ArgumentException>(() => new PlateauContextLinkKey("uid", identity, RevA, invalid));
            Assert.False(PlateauContextLinkKey.TryParse(legacy.Replace("}", ",\"lod\":\"" + invalid + "\"}"), out _));
        }
    }

    public static IEnumerable<object?[]> InvalidKeys()
    {
        string rev = new('a', 64);
        string Body(string version = "1", string uid = "\"u\"", string layer = "\"ground\"", string revision = "") =>
            "{\"version\":" + version + ",\"uniqueId\":" + uid + ",\"contextId\":\"terrain\",\"layer\":" + layer + ",\"partition\":\"project\",\"revision\":\"" + (revision.Length == 0 ? rev : revision) + "\"}";
        yield return new object?[] { null };
        yield return new object?[] { "" };
        yield return new object?[] { "not json" };
        yield return new object?[] { "[]" };
        yield return new object?[] { Body(version: "2") };
        yield return new object?[] { Body(version: "99999999999999999999999999999999") };
        yield return new object?[] { Body(version: "-99999999999999999999999999999999") };
        foreach (string value in new[] { "null", "2", "\"LOD2\",\"lod\":\"LOD2\"", "\"LOD2\",\"path\":\"x\"" })
            yield return new object?[] { Body().Replace("}", ",\"lod\":" + value + "}") };
        yield return new object?[] { Body(version: "1.0") };
        yield return new object?[] { Body(version: "\"1\"") };
        yield return new object?[] { Body(uid: "\"\"") };
        yield return new object?[] { Body(uid: "\" u\"") };
        yield return new object?[] { Body(uid: "7") };
        yield return new object?[] { Body(layer: "\"Ground\"") };
        yield return new object?[] { Body(layer: "\"terrain\"") };
        yield return new object?[] { Body(revision: new string('A', 64)) };
        yield return new object?[] { Body(revision: new string('a', 63)) };
        yield return new object?[] { Body().Replace("\"uniqueId\"", "\"UniqueId\"") };
        yield return new object?[] { Body().Replace("}", ",\"path\":\"C:/data\"}") };
        yield return new object?[] { Body().Replace("{\"version\":1,", "{\"version\":1,\"version\":1,") };
        yield return new object?[] { Body() + "{}" };
    }

    [Theory]
    [MemberData(nameof(InvalidKeys))]
    public void Link_key_parse_rejects_anything_but_the_exact_shape(string? json)
    {
        Assert.False(PlateauContextLinkKey.TryParse(json, out _));
    }

    [Fact]
    public void Revision_is_lower_case_sha256_and_year_and_lod_change_it_only_when_given()
    {
        string plain = PlateauContextOwnership.ComputeRevision("v1", "plan");

        Assert.True(PlateauContextOwnership.IsRevision(plain));
        Assert.Equal(plain, PlateauContextOwnership.ComputeRevision("v1", "plan", null, null));
        Assert.NotEqual(plain, PlateauContextOwnership.ComputeRevision("v1", "plan", 2023));
        Assert.NotEqual(plain, PlateauContextOwnership.ComputeRevision("v1", "plan", lod: "2"));
        Assert.NotEqual(plain, PlateauContextOwnership.ComputeRevision("v2", "plan"));
        Assert.NotEqual(plain, PlateauContextOwnership.ComputeRevision("v1", "plan2"));
    }

    [Fact]
    public void Classify_separates_originals_copies_foreign_and_unreadable_stamps()
    {
        string key = new PlateauContextLinkKey("uid-1", PlateauContextIdentity.Terrain, RevA).ToJson();
        string owner = PlateauContextOwnership.OwnerApplicationId;

        Assert.Equal(PlateauContextClaimKind.Original, PlateauContextOwnership.Classify(owner, key, "uid-1").Kind);
        Assert.Equal(PlateauContextClaimKind.Copy, PlateauContextOwnership.Classify(owner, key, "uid-2").Kind);
        Assert.Equal(PlateauContextClaimKind.Unowned, PlateauContextOwnership.Classify(null, null, "uid-1").Kind);
        Assert.Equal(PlateauContextClaimKind.Unowned, PlateauContextOwnership.Classify("RevitGeoSuite.PlateauImport", key, "uid-1").Kind);
        Assert.Equal(PlateauContextClaimKind.Unreadable, PlateauContextOwnership.Classify(owner, "plateau-element|uid-1", "uid-1").Kind);
        Assert.Equal(PlateauContextClaimKind.Unreadable, PlateauContextOwnership.Classify(owner, key.Replace("\"version\":1", "\"version\":2"), "uid-1").Kind);
    }

    [Fact]
    public void Decide_creates_when_nothing_owned_exists_and_ignores_foreign_stamps()
    {
        var foreign = Facts(1, "uid-1", RevA, owner: "SomeoneElse");
        var otherPartition = new PlateauContextElementFacts(2, "uid-2", PlateauContextOwnership.OwnerApplicationId,
            new PlateauContextLinkKey("uid-2", new PlateauContextIdentity("terrain", "ground", "other"), RevA).ToJson());

        PlateauContextRefreshDecision decision = Decide(RevA, foreign, otherPartition);

        Assert.Equal(PlateauContextRefreshAction.Create, decision.Action);
        Assert.Empty(decision.Notices);
    }

    [Fact]
    public void Decide_reuses_an_unedited_original_with_the_same_revision_even_when_pinned()
    {
        PlateauContextRefreshDecision decision = Decide(RevA, Facts(5, "uid-5", RevA, "it is pinned"));

        Assert.Equal(PlateauContextRefreshAction.Reuse, decision.Action);
        Assert.Equal(5, decision.ExistingElementId);
    }

    [Fact]
    public void Decide_replaces_an_unedited_unprotected_original_when_the_revision_changes()
    {
        PlateauContextRefreshDecision decision = Decide(RevB, Facts(5, "uid-5", RevA));

        Assert.Equal(PlateauContextRefreshAction.Replace, decision.Action);
        Assert.Equal(5, decision.ExistingElementId);
    }

    [Theory]
    [InlineData("it is pinned")]
    [InlineData("it is in a group")]
    [InlineData("2 other elements depend on it")]
    public void Decide_refuses_to_retire_a_protected_original(string protection)
    {
        PlateauContextRefreshDecision decision = Decide(RevB, Facts(5, "uid-5", RevA, protection));

        Assert.Equal(PlateauContextRefreshAction.Refuse, decision.Action);
        Assert.Contains(protection, decision.Refusal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Decide_refuses_an_edited_original_for_identical_and_changed_plans(bool samePlan)
    {
        PlateauContextRefreshDecision decision = PlateauContextOwnership.Decide(
            PlateauContextIdentity.Terrain,
            samePlan ? RevA : RevB,
            new[] { Facts(5, "uid-5", RevA) },
            (_, _) => false);

        Assert.Equal(PlateauContextRefreshAction.Refuse, decision.Action);
        Assert.Contains("changed after the import", decision.Refusal);
    }

    [Fact]
    public void Decide_keeps_copies_and_still_refreshes_the_original()
    {
        string originalKey = new PlateauContextLinkKey("uid-5", PlateauContextIdentity.Terrain, RevA).ToJson();
        var copy = new PlateauContextElementFacts(9, "uid-9", PlateauContextOwnership.OwnerApplicationId, originalKey);

        PlateauContextRefreshDecision decision = Decide(RevB, Facts(5, "uid-5", RevA), copy);

        Assert.Equal(PlateauContextRefreshAction.Replace, decision.Action);
        Assert.Equal(5, decision.ExistingElementId);
        Assert.Contains(decision.Notices, n => n.Contains("copied") && n.Contains("9"));
    }

    [Fact]
    public void Decide_refuses_conflicting_claims()
    {
        PlateauContextRefreshDecision decision = Decide(RevB, Facts(5, "uid-5", RevA), Facts(6, "uid-6", RevA));

        Assert.Equal(PlateauContextRefreshAction.Refuse, decision.Action);
        Assert.Contains("5, 6", decision.Refusal);
    }

    [Fact]
    public void Decide_reports_unreadable_stamps_and_never_counts_them_as_owned()
    {
        var unreadable = new PlateauContextElementFacts(7, "uid-7", PlateauContextOwnership.OwnerApplicationId, "{\"version\":2}");

        PlateauContextRefreshDecision decision = Decide(RevA, unreadable);

        Assert.Equal(PlateauContextRefreshAction.Create, decision.Action);
        Assert.Contains(decision.Notices, n => n.Contains("unreadable") && n.Contains("7"));
    }

    [Fact]
    public void Unexpected_deletions_lists_everything_outside_the_allowed_set()
    {
        Assert.Empty(PlateauContextOwnership.UnexpectedDeletions(new long[] { 1, 2, 3 }, new long[] { 1, 3 }));
        Assert.Equal(new long[] { 4, 9 }, PlateauContextOwnership.UnexpectedDeletions(new long[] { 1 }, new long[] { 9, 1, 4, 4 }));
    }

    private static PlateauContextRefreshDecision Decide(string revision, params PlateauContextElementFacts[] facts)
        => PlateauContextOwnership.Decide(PlateauContextIdentity.Terrain, revision, facts, (_, _) => true);

    private static PlateauContextElementFacts Facts(long id, string uniqueId, string revision, string? protection = null, string? owner = null)
        => new(
            id,
            uniqueId,
            owner ?? PlateauContextOwnership.OwnerApplicationId,
            new PlateauContextLinkKey(uniqueId, PlateauContextIdentity.Terrain, revision).ToJson(),
            protection is null ? Array.Empty<string>() : new[] { protection });
}
