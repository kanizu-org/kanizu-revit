using System;
using System.Collections.Generic;
using System.Linq;
using RevitGeoSuite.Core.Plateau.Tiles3D;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.PlateauImport.Online;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>Synthetic ownership cases for deleting superseded import geometry. No Revit document is involved.</summary>
public sealed class PlateauOwnedElementRemoverTests
{
    private const string Owner = PlateauContextImporter.ApplicationId;
    private const string TypeUid = "type-0001";
    private const string OriginalUid = "group-0001";
    private const string LegacyKey = "533935|Building";
    private const string LegacyName = "PLATEAU 533935 Buildings";

    private static readonly Func<string, string, bool> IsLegacyName = PlateauContextImporter.IsLegacyGroupName;

    [Theory]
    [InlineData(false, null, null, "uid-1", "Foreign")]
    [InlineData(true, null, null, "uid-1", "Legacy")]
    [InlineData(true, Owner, "plateau-element|uid-1", "uid-1", "Original")]
    [InlineData(true, Owner, "plateau-element|uid-1", "uid-2", "Copy")]
    [InlineData(true, "KanizuRevit.Shell", "plateau-element|uid-1", "uid-1", "Foreign")]
    public void Element_origin_comes_from_the_stamp_and_the_elements_own_unique_id(
        bool ownedApplicationId, string? stampOwner, string? stampKey, string uniqueId, string expected)
    {
        Assert.Equal(
            (PlateauElementOrigin)Enum.Parse(typeof(PlateauElementOrigin), expected),
            PlateauOwnedElementRemover.ClassifyElement(ownedApplicationId, stampOwner, stampKey, uniqueId, PlateauContextImporter.IsOwnedApplicationId));
    }

    [Fact]
    public void Importer_created_group_is_deleted_with_its_unused_type()
    {
        PlateauGroupFacts group = StampedGroup(10, OriginalUid, Member(1, PlateauElementOrigin.Original), Member(2, PlateauElementOrigin.Original));

        PlateauRemovalPlan plan = Plan(group);

        Assert.Equal(new[] { 10L }, plan.GroupIdsToDelete);
        Assert.Equal(new[] { 100L }, plan.GroupTypeIdsToDeleteIfUnused);
        Assert.Empty(plan.ElementIdsToDelete);
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public void User_copy_of_an_imported_group_survives_while_the_original_is_replaced()
    {
        // Both snapshots select every matching DirectShape, so the copy's members are superseded too.
        PlateauGroupFacts original = StampedGroup(10, OriginalUid, Member(1, PlateauElementOrigin.Original), Member(2, PlateauElementOrigin.Original), typeInstanceCount: 2);
        PlateauGroupFacts copy = StampedGroup(20, "group-0002", Member(3, PlateauElementOrigin.Copy), Member(4, PlateauElementOrigin.Copy), typeInstanceCount: 2);

        PlateauRemovalPlan plan = Plan(original, copy);

        Assert.Equal(new[] { 10L }, plan.GroupIdsToDelete);
        Assert.DoesNotContain(20L, plan.GroupIdsToDissolve);
        Assert.Empty(plan.ElementIdsToDelete);
        Assert.Empty(plan.GroupTypeIdsToDeleteIfUnused);
        Assert.Contains(plan.Warnings, warning => warning.Contains("copy of an imported group"));
    }

    [Fact]
    public void User_copy_alone_keeps_its_group_members_and_type()
    {
        // Even if the user deleted the original instance, the copy's UniqueId is not the recorded one.
        PlateauGroupFacts copy = StampedGroup(20, "group-0002", Member(3, PlateauElementOrigin.Original), Member(4, PlateauElementOrigin.Original));

        PlateauRemovalPlan plan = Plan(copy);

        AssertNothingDeleted(plan);
    }

    [Fact]
    public void User_group_of_imported_shapes_is_kept()
    {
        PlateauGroupFacts userGroup = Group(30, typeStampKey: null, "Group 1", Member(1, PlateauElementOrigin.Original), Member(2, PlateauElementOrigin.Original));

        PlateauRemovalPlan plan = Plan(userGroup);

        AssertNothingDeleted(plan);
        Assert.Contains(plan.Warnings, warning => warning.Contains("not created by the import"));
    }

    [Fact]
    public void User_group_of_legacy_shapes_is_kept_even_with_a_single_instance()
    {
        PlateauGroupFacts userGroup = Group(30, typeStampKey: null, "My buildings", LegacyMember(1), LegacyMember(2));

        AssertNothingDeleted(Plan(userGroup));
    }

    [Fact]
    public void Duplicated_importer_group_type_is_a_user_type()
    {
        // Duplicating a type copies its stamp, but the stamp names the source type's UniqueId.
        PlateauGroupFacts duplicated = Group(
            40,
            PlateauOwnedElementRemover.GroupStampKey(TypeUid, OriginalUid),
            "PLATEAU 533935 Buildings 2",
            Member(1, PlateauElementOrigin.Original),
            Member(2, PlateauElementOrigin.Original),
            instanceUid: OriginalUid,
            typeUid: "type-0002");

        AssertNothingDeleted(Plan(duplicated));
    }

    [Fact]
    public void Edited_importer_group_with_a_user_element_is_dissolved_and_its_type_kept()
    {
        PlateauGroupFacts edited = StampedGroup(10, OriginalUid, Member(1, PlateauElementOrigin.Original), Member(2, PlateauElementOrigin.Foreign, superseded: false));

        PlateauRemovalPlan plan = Plan(edited);

        Assert.Equal(new[] { 10L }, plan.GroupIdsToDissolve);
        Assert.Equal(new[] { 1L }, plan.ElementIdsToDelete);
        Assert.Empty(plan.GroupIdsToDelete);
        Assert.Empty(plan.GroupTypeIdsToDeleteIfUnused);
    }

    [Fact]
    public void Edited_importer_group_holding_a_copied_shape_keeps_the_copy()
    {
        PlateauGroupFacts edited = StampedGroup(10, OriginalUid, Member(1, PlateauElementOrigin.Original), Member(2, PlateauElementOrigin.Copy));

        PlateauRemovalPlan plan = Plan(edited);

        Assert.Equal(new[] { 10L }, plan.GroupIdsToDissolve);
        Assert.Equal(new[] { 1L }, plan.ElementIdsToDelete);
        Assert.Empty(plan.GroupTypeIdsToDeleteIfUnused);
    }

    [Fact]
    public void Mixed_importer_group_keeps_unmatched_import_members_and_may_drop_the_unused_type()
    {
        PlateauGroupFacts mixed = StampedGroup(10, OriginalUid, Member(1, PlateauElementOrigin.Original), Member(2, PlateauElementOrigin.Original, superseded: false));

        PlateauRemovalPlan plan = Plan(mixed);

        Assert.Equal(new[] { 10L }, plan.GroupIdsToDissolve);
        Assert.Equal(new[] { 1L }, plan.ElementIdsToDelete);
        Assert.Equal(new[] { 100L }, plan.GroupTypeIdsToDeleteIfUnused);
        Assert.Contains(plan.Warnings, warning => warning.Contains("Dissolved group"));
    }

    [Fact]
    public void Nested_importer_group_is_left_to_its_outer_user_group()
    {
        PlateauGroupFacts nested = StampedGroup(10, OriginalUid, Member(1, PlateauElementOrigin.Original), isNested: true);

        AssertNothingDeleted(Plan(nested));
    }

    [Fact]
    public void A_copy_added_during_group_edit_does_not_make_the_original_or_the_copy_disposable()
    {
        PlateauGroupFacts legacy = Group(50, null, LegacyName, LegacyMember(1, hasTwin: true), LegacyMember(2, hasTwin: true));
        PlateauRemovalPlan plan = Plan(legacy);
        AssertNothingDeleted(plan);
        Assert.NotEmpty(plan.Warnings);
    }

    [Fact]
    public void A_loose_copy_and_its_legacy_group_stay_protected_across_refreshes()
    {
        PlateauGroupFacts legacy = Group(50, null, LegacyName, LegacyMember(1, hasTwin: true));
        var loose = new[] { LegacyMember(2, hasTwin: true) };
        AssertNothingDeleted(PlateauOwnedElementRemover.Plan(loose, new[] { legacy }, IsLegacyName));

        // The replacement made on the first run is now an ordinary, replaceable original.
        var current = StampedGroup(51, OriginalUid, Member(10, PlateauElementOrigin.Original));
        PlateauRemovalPlan next = PlateauOwnedElementRemover.Plan(loose, new[] { legacy, current }, IsLegacyName);
        Assert.Equal(new[] { 51L }, next.GroupIdsToDelete);
        Assert.Empty(next.ElementIdsToDelete);
        Assert.Empty(next.GroupIdsToDissolve);
    }

    [Fact]
    public void A_foreign_stamp_on_a_type_is_not_evidence_of_an_older_import()
    {
        string? stamp = PlateauOwnedElementRemover.ClassifyTypeStamp("Other", "user", owner => owner == Owner);
        AssertNothingDeleted(Plan(Group(50, stamp, LegacyName, LegacyMember(1))));
    }

    [Fact]
    public void Duplicates_include_an_older_replacement_regardless_of_id_order()
    {
        string[] first = { "shared", "singleton", "shared" };
        Assert.Equal(new[] { "shared" }, PlateauOwnedElementRemover.DuplicateMetadata(first));
        Assert.Equal(new[] { "shared" }, PlateauOwnedElementRemover.DuplicateMetadata(first.Reverse()));
    }

    [Fact]
    public void Legacy_importer_group_is_still_refreshed()
    {
        PlateauGroupFacts legacy = Group(50, typeStampKey: null, LegacyName + " (2)", LegacyMember(1), LegacyMember(2), LegacyMember(3));

        PlateauRemovalPlan plan = Plan(legacy);

        Assert.Equal(new[] { 50L }, plan.GroupIdsToDelete);
        Assert.Equal(new[] { 100L }, plan.GroupTypeIdsToDeleteIfUnused);
    }

    [Fact]
    public void Legacy_importer_group_edited_with_a_user_element_is_dissolved()
    {
        PlateauGroupFacts legacy = Group(50, typeStampKey: null, LegacyName, LegacyMember(1), Member(2, PlateauElementOrigin.Foreign, superseded: false));

        PlateauRemovalPlan plan = Plan(legacy);

        Assert.Equal(new[] { 50L }, plan.GroupIdsToDissolve);
        Assert.Equal(new[] { 1L }, plan.ElementIdsToDelete);
        Assert.Empty(plan.GroupTypeIdsToDeleteIfUnused);
    }

    [Fact]
    public void Copied_legacy_group_is_ambiguous_and_kept()
    {
        PlateauGroupFacts first = Group(50, typeStampKey: null, LegacyName, LegacyMember(1), typeInstanceCount: 2);
        PlateauGroupFacts second = Group(60, typeStampKey: null, LegacyName, LegacyMember(2), typeInstanceCount: 2, instanceUid: "group-0002");

        PlateauRemovalPlan plan = Plan(first, second);

        AssertNothingDeleted(plan);
        Assert.Equal(2, plan.Warnings.Count(warning => warning.Contains("cannot be told apart")));
    }

    [Fact]
    public void Legacy_group_spanning_two_import_keys_is_a_user_group()
    {
        PlateauGroupFacts spanning = Group(50, typeStampKey: null, LegacyName, LegacyMember(1), LegacyMember(2, key: "533936|Building"));

        AssertNothingDeleted(Plan(spanning));
    }

    [Fact]
    public void Loose_elements_are_deleted_only_when_provably_original()
    {
        PlateauMemberFacts[] loose =
        {
            Member(1, PlateauElementOrigin.Original),
            Member(2, PlateauElementOrigin.Copy),
            LegacyMember(3),
            LegacyMember(4, hasTwin: true),
            Member(5, PlateauElementOrigin.Foreign),
            Member(6, PlateauElementOrigin.Original, superseded: false)
        };

        PlateauRemovalPlan plan = PlateauOwnedElementRemover.Plan(loose, Array.Empty<PlateauGroupFacts>(), IsLegacyName);

        Assert.Equal(new[] { 1L, 3L }, plan.ElementIdsToDelete);
        Assert.Contains(plan.Warnings, warning => warning.Contains("Kept 2 copied element(s)"));
        Assert.Contains(plan.Warnings, warning => warning.Contains("Kept 1 older imported element(s)"));
    }

    [Theory]
    [InlineData("PLATEAU 533935 Buildings", "533935|Building", true)]
    [InlineData("PLATEAU 533935 Buildings (3)", "533935|Building", true)]
    [InlineData("PLATEAU 533935 Buildings Study", "533935|Building", false)]
    [InlineData("PLATEAU 533935 Buildings (1)", "533935|Building", false)]
    [InlineData("PLATEAU 533935 Buildings (001)", "533935|Building", false)]
    [InlineData("PLATEAU 533935 Buildings a34def", "533935|Building", true)]
    [InlineData("PLATEAU 533935 Roads", "533935|Building", false)]
    [InlineData("PLATEAU 5339351 Buildings", "533935|Building", false)]
    [InlineData("Group 1", "533935|Building", false)]
    [InlineData("PLATEAU 533935 Buildings", "garbage", false)]
    public void Offline_legacy_group_names_match_only_the_generated_name_for_the_key(string name, string key, bool expected)
    {
        Assert.Equal(expected, PlateauContextImporter.IsLegacyGroupName(name, key));
    }

    [Theory]
    [InlineData("PLATEAU Online 13101 bldg LOD2 53394600 (Lod2Untextured)", true)]
    [InlineData("PLATEAU Online 13101 bldg LOD2 53394600 Part 3 (Lod2Untextured) (2)", true)]
    [InlineData("PLATEAU Online 13101 bldg LOD2 53394601 (Lod2Untextured)", false)]
    [InlineData("PLATEAU Online 13101 bldg LOD2 53394600 Part 0 (Lod2Untextured)", false)]
    [InlineData("PLATEAU Online 13101 bldg LOD2 53394600 (Lod2Textured)", false)]
    [InlineData("PLATEAU Online Study", false)]
    [InlineData("Group 7", false)]
    public void Legacy_online_group_must_match_the_import_and_grid(string name, bool expected)
    {
        string? key = PlateauTilesImporter.LegacyGroupKeyOf(Stored("13101", "bldg", "2", "53394600"));
        Assert.NotNull(key);
        Assert.Equal(expected, PlateauTilesImporter.IsLegacyGroupName(name, key!));
    }

    [Fact]
    public void Online_legacy_group_key_distinguishes_grid_and_dataset()
    {
        string a = Stored("13101", "bldg", "2", "53394600");
        string b = Stored("13101", "bldg", "2", "53394601");
        string c = Stored("13101", "bldg", "1", "53394600");

        Assert.NotEqual(PlateauTilesImporter.LegacyGroupKeyOf(a), PlateauTilesImporter.LegacyGroupKeyOf(b));
        Assert.NotEqual(PlateauTilesImporter.LegacyGroupKeyOf(a), PlateauTilesImporter.LegacyGroupKeyOf(c));
        Assert.Null(PlateauTilesImporter.LegacyGroupKeyOf("not json"));
        Assert.False(PlateauTilesImporter.IsLegacyGroupName("PLATEAU Online 13101 bldg LOD2 53394600 (Lod2Untextured)", "k"));
        Assert.False(PlateauTilesImporter.IsLegacyGroupName("Group 7", "k"));
    }

    private static PlateauRemovalPlan Plan(params PlateauGroupFacts[] groups)
        => PlateauOwnedElementRemover.Plan(Array.Empty<PlateauMemberFacts>(), groups, IsLegacyName);

    private static void AssertNothingDeleted(PlateauRemovalPlan plan)
    {
        Assert.Empty(plan.GroupIdsToDelete);
        Assert.Empty(plan.GroupIdsToDissolve);
        Assert.Empty(plan.ElementIdsToDelete);
        Assert.Empty(plan.GroupTypeIdsToDeleteIfUnused);
    }

    private static PlateauMemberFacts Member(long id, PlateauElementOrigin origin, bool superseded = true)
        => new PlateauMemberFacts(id, origin, superseded);

    private static PlateauMemberFacts LegacyMember(long id, string key = LegacyKey, bool hasTwin = false)
        => new PlateauMemberFacts(id, PlateauElementOrigin.Legacy, superseded: true, key, hasTwin);

    private static PlateauGroupFacts StampedGroup(
        long groupId,
        string instanceUid,
        PlateauMemberFacts first,
        PlateauMemberFacts? second = null,
        int typeInstanceCount = 1,
        bool isNested = false)
        => Group(
            groupId,
            PlateauOwnedElementRemover.GroupStampKey(TypeUid, OriginalUid),
            LegacyName,
            first,
            second,
            typeInstanceCount: typeInstanceCount,
            instanceUid: instanceUid,
            isNested: isNested);

    private static PlateauGroupFacts Group(
        long groupId,
        string? typeStampKey,
        string typeName,
        PlateauMemberFacts first,
        PlateauMemberFacts? second = null,
        PlateauMemberFacts? third = null,
        int typeInstanceCount = 1,
        string instanceUid = OriginalUid,
        string typeUid = TypeUid,
        bool isNested = false)
    {
        List<PlateauMemberFacts> members = new[] { first, second, third }.Where(member => member is not null).Select(member => member!).ToList();
        return new PlateauGroupFacts(groupId, 100, typeName, instanceUid, typeUid, typeStampKey, typeInstanceCount, isNested, members);
    }

    private static string Stored(string area, string dataset, string lod, string gridId)
    {
        PlateauTilesetFeature feature = new PlateauTilesetFeature(
            "bldg_" + gridId,
            new Dictionary<string, object?> { ["feature_type"] = "bldg:Building" },
            new List<PlateauTilesetTriangle>(),
            gridId);
        PlateauTilesetModel model = new PlateauTilesetModel("https://example.test/tileset.json", dataset, lod, false, area, new[] { feature });
        return PlateauTilesImporter.SerializeMetadata(model, feature, PlateauOnlineGeometryMode.Lod2Untextured);
    }
}
