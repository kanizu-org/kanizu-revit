using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using RevitGeoSuite.PlateauImport;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>
/// Drives the ground refresh against a transactional fake of the Revit document. The fake keeps a committed
/// model and snapshots it on every (sub-)transaction, so a failed import can be checked for leaving it intact.
/// </summary>
public sealed class PlateauGroundRefreshTests
{
    [Fact]
    public void First_import_creates_one_stamped_toposolid()
    {
        var host = new FakeHost();
        var warnings = new List<string>();

        PlateauGroundRefreshResult result = Run(host, Grid(), warnings);

        Assert.Equal(PlateauGroundOutcome.Created, result.Outcome);
        FakeTopo topo = Assert.Single(host.Model.Values);
        Assert.Equal(PlateauContextOwnership.OwnerApplicationId, topo.Owner);
        Assert.True(PlateauContextLinkKey.TryParse(topo.Key, out PlateauContextLinkKey? key));
        Assert.Equal(topo.UniqueId, key!.UniqueId);
        Assert.Equal(PlateauContextIdentity.Terrain, key.Identity);
        Assert.Equal(PlateauGroundPlan.Create(Grid(), NoGaps).RevisionFor(FakeHost.DefaultType, FakeHost.GroundLevel), key.Revision);
        Assert.Equal(FakeHost.DefaultType, topo.TypeId);
        Assert.Equal(FakeHost.GroundLevel, topo.LevelId);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Identical_repeat_keeps_the_toposolid_without_touching_the_model()
    {
        var host = new FakeHost();
        long first = Run(host, Grid()).ElementId;
        host.Log.Clear();

        PlateauGroundRefreshResult again = Run(host, Grid());

        Assert.Equal(PlateauGroundOutcome.Unchanged, again.Outcome);
        Assert.Equal(first, again.ElementId);
        Assert.Single(host.Model);
        Assert.DoesNotContain(host.Log, op => op.StartsWith("begin", StringComparison.Ordinal) || op.StartsWith("delete", StringComparison.Ordinal));
    }

    [Fact]
    public void Identical_repeat_in_shuffled_order_is_still_identical()
    {
        var host = new FakeHost();
        Run(host, Grid());

        Assert.Equal(PlateauGroundOutcome.Unchanged, Run(host, Grid().Reverse().ToArray()).Outcome);
    }

    [Fact]
    public void Changed_repeat_stages_and_stamps_the_new_ground_before_retiring_the_old()
    {
        var host = new FakeHost();
        long first = Run(host, Grid()).ElementId;
        host.Log.Clear();

        PlateauGroundRefreshResult result = Run(host, Grid(lift: 1.5));

        Assert.Equal(PlateauGroundOutcome.Replaced, result.Outcome);
        FakeTopo topo = Assert.Single(host.Model.Values);
        Assert.Equal(result.ElementId, topo.Id);
        Assert.NotEqual(first, topo.Id);
        int stamped = host.Log.IndexOf("stamp " + topo.Id);
        int deleted = host.Log.IndexOf("delete " + first);
        Assert.True(stamped >= 0 && deleted > stamped, string.Join(" | ", host.Log));
        Assert.Equal("commit", host.Log.Last());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Edited_ground_is_kept_for_identical_and_changed_repeats(bool samePlan)
    {
        var host = new FakeHost();
        long first = Run(host, Grid()).ElementId;
        host.Model[first].Vertices[4] = new ContextShapePoint3D(host.Model[first].Vertices[4].XFeet, host.Model[first].Vertices[4].YFeet, 99);
        Dictionary<long, FakeTopo> before = host.Snapshot();

        var refused = Assert.Throws<PlateauGroundRefusedException>(() => Run(host, samePlan ? Grid() : Grid(lift: 2)));

        Assert.Contains("changed after the import", refused.Message);
        host.AssertModelEquals(before);
    }

    [Theory]
    [InlineData("it is pinned")]
    [InlineData("it is in a group")]
    [InlineData("1 subdivision belong to it")]
    [InlineData("3 other elements depend on it")]
    public void Protected_ground_is_kept_on_a_changed_repeat(string protection)
    {
        var host = new FakeHost();
        long first = Run(host, Grid()).ElementId;
        host.Model[first].Protections.Add(protection);
        Dictionary<long, FakeTopo> before = host.Snapshot();

        var refused = Assert.Throws<PlateauGroundRefusedException>(() => Run(host, Grid(lift: 2)));

        Assert.Contains(protection, refused.Message);
        host.AssertModelEquals(before);
        Assert.Equal(PlateauGroundOutcome.Unchanged, Run(host, Grid()).Outcome);
    }

    [Fact]
    public void Copied_ground_is_kept_while_the_original_is_refreshed()
    {
        var host = new FakeHost();
        long first = Run(host, Grid()).ElementId;
        long copy = host.CopyElement(first);
        var warnings = new List<string>();

        PlateauGroundRefreshResult result = Run(host, Grid(lift: 1), warnings);

        Assert.Equal(PlateauGroundOutcome.Replaced, result.Outcome);
        Assert.False(host.Model.ContainsKey(first));
        Assert.True(host.Model.ContainsKey(copy));
        Assert.Contains(warnings, w => w.Contains("copied") && w.Contains(copy.ToString()));
    }

    [Fact]
    public void A_lone_copy_is_never_adopted()
    {
        var host = new FakeHost();
        long first = Run(host, Grid()).ElementId;
        long copy = host.CopyElement(first);
        host.Model.Remove(first);

        PlateauGroundRefreshResult result = Run(host, Grid());

        Assert.Equal(PlateauGroundOutcome.Created, result.Outcome);
        Assert.True(host.Model.ContainsKey(copy));
        Assert.Equal(2, host.Model.Count);
    }

    [Fact]
    public void Conflicting_claims_change_nothing()
    {
        var host = new FakeHost();
        long first = Run(host, Grid()).ElementId;
        FakeTopo twin = host.Model[first].Clone();
        twin.Id = 900;
        twin.UniqueId = "uid-900";
        twin.Key = new PlateauContextLinkKey("uid-900", PlateauContextIdentity.Terrain, PlateauGroundPlan.Create(Grid(), NoGaps).RevisionFor(FakeHost.DefaultType, FakeHost.GroundLevel)).ToJson();
        host.Model[900] = twin;
        Dictionary<long, FakeTopo> before = host.Snapshot();

        Assert.Throws<PlateauGroundRefusedException>(() => Run(host, Grid(lift: 1)));

        host.AssertModelEquals(before);
    }

    [Fact]
    public void Comment_marked_surfaces_are_kept_and_reported()
    {
        var host = new FakeHost { CommentMarked = 2 };
        var warnings = new List<string>();

        Assert.Equal(PlateauGroundOutcome.Created, Run(host, Grid(), warnings).Outcome);

        Assert.Contains(warnings, w => w.Contains("2 older PLATEAU ground surface(s)"));
        Assert.DoesNotContain(host.Log, op => op.StartsWith("delete", StringComparison.Ordinal));
    }

    [Fact]
    public void Stamp_failure_rolls_back_and_leaves_the_previous_ground()
    {
        var host = new FakeHost();
        Run(host, Grid());
        Dictionary<long, FakeTopo> before = host.Snapshot();
        host.FailStamp = true;

        Assert.Throws<InvalidOperationException>(() => Run(host, Grid(lift: 1)));

        host.AssertModelEquals(before);
        Assert.Equal("rollback", host.Log.Last());
    }

    [Fact]
    public void Stamp_that_reads_back_differently_rolls_back()
    {
        var host = new FakeHost { CorruptStampReadback = true };

        var failure = Assert.Throws<InvalidOperationException>(() => Run(host, Grid()));

        Assert.Contains("stamp could not be confirmed", failure.Message);
        Assert.Empty(host.Model);
    }

    [Fact]
    public void Create_failure_rolls_back_everything()
    {
        var host = new FakeHost();
        Run(host, Grid());
        Dictionary<long, FakeTopo> before = host.Snapshot();
        host.FailCreate = true;

        Assert.Throws<InvalidOperationException>(() => Run(host, Grid(lift: 1)));

        host.AssertModelEquals(before);
    }

    [Fact]
    public void Deleting_more_than_the_previous_ground_rolls_back()
    {
        var host = new FakeHost();
        Run(host, Grid());
        Dictionary<long, FakeTopo> before = host.Snapshot();
        host.ExtraDeleted = new long[] { 4242 };

        var refused = Assert.Throws<PlateauGroundRefusedException>(() => Run(host, Grid(lift: 1)));

        Assert.Contains("4242", refused.Message);
        host.AssertModelEquals(before);
    }

    [Fact]
    public void Revit_rolling_back_the_commit_is_reported_as_a_failure()
    {
        var host = new FakeHost();
        Run(host, Grid());
        Dictionary<long, FakeTopo> before = host.Snapshot();
        host.FailCommit = true;

        var failure = Assert.Throws<InvalidOperationException>(() => Run(host, Grid(lift: 1)));

        Assert.Contains("rolled back", failure.Message);
        host.AssertModelEquals(before);
    }

    [Fact]
    public void Level_relative_point_frame_is_detected_corrected_and_verified()
    {
        var host = new FakeHost { Levels = new() { new PlateauGroundLevel(FakeHost.GroundLevel, 12.5) }, LevelRelativeCreate = true };

        PlateauGroundRefreshResult result = Run(host, Grid());

        FakeTopo topo = host.Model[result.ElementId];
        Assert.Equal(Grid().Max(p => p.ZFeet), topo.ModelTop, 9);
        Assert.Equal(1, host.Log.Count(op => op == "stage-rollback"));
        Assert.Equal(PlateauGroundOutcome.Unchanged, Run(host, Grid()).Outcome);
    }

    [Fact]
    public void Absolute_point_frame_on_a_raised_level_needs_no_correction()
    {
        var host = new FakeHost { Levels = new() { new PlateauGroundLevel(FakeHost.GroundLevel, 12.5) } };

        PlateauGroundRefreshResult result = Run(host, Grid());

        Assert.Equal(Grid().Max(p => p.ZFeet), host.Model[result.ElementId].ModelTop, 9);
        Assert.DoesNotContain("stage-rollback", host.Log);
        Assert.Equal(PlateauGroundOutcome.Unchanged, Run(host, Grid()).Outcome);
    }

    [Fact]
    public void Unexplained_height_offset_changes_nothing()
    {
        var host = new FakeHost();
        Run(host, Grid());
        Dictionary<long, FakeTopo> before = host.Snapshot();
        host.CreateZError = 3.0;

        var refused = Assert.Throws<PlateauGroundRefusedException>(() => Run(host, Grid(lift: 1)));

        Assert.Contains("instead of", refused.Message);
        host.AssertModelEquals(before);
    }

    [Fact]
    public void Adjusted_points_are_imported_with_a_truthful_warning()
    {
        var host = new FakeHost { DropOneVertexOnCreate = true };
        var warnings = new List<string>();

        Assert.Equal(PlateauGroundOutcome.Created, Run(host, Grid(), warnings).Outcome);

        Assert.Contains(warnings, w => w.Contains("can't prove it is unedited"));
    }

    [Theory]
    [InlineData("dropped-vertex")]
    [InlineData("unreadable-shape")]
    [InlineData("protected")]
    [InlineData("height-offset")]
    public void Unverifiable_replacement_is_rolled_back_and_the_previous_ground_kept(string fault)
    {
        var host = new FakeHost();
        long first = Run(host, Grid()).ElementId;
        var before = host.Snapshot();
        switch (fault)
        {
            case "dropped-vertex": host.DropOneVertexOnCreate = true; break;
            case "unreadable-shape": host.UnreadableShapeOnCreate = true; break;
            case "protected": host.ProtectionsOnCreate = new List<string> { "1 other element depend on it" }; break;
            case "height-offset": host.HeightOffsetOnCreate = 0.5; break;
        }

        var refused = Assert.Throws<PlateauGroundRefusedException>(() => Run(host, Grid(lift: 1)));

        Assert.Contains("previous ground", refused.Message);
        Assert.DoesNotContain(host.Log, op => op.StartsWith("delete", StringComparison.Ordinal));
        Assert.Contains("rollback", host.Log);
        host.AssertModelEquals(before);
        Assert.Equal(first, Assert.Single(host.Model.Keys));
    }

    [Theory]
    [InlineData("comments")]
    [InlineData("mark")]
    [InlineData("height-offset")]
    [InlineData("type")]
    [InlineData("level")]
    public void Ground_with_changed_metadata_or_instance_settings_is_kept_on_a_changed_repeat(string edit)
    {
        var host = new FakeHost();
        long first = Run(host, Grid()).ElementId;
        FakeTopo topo = host.Model[first];
        switch (edit)
        {
            case "comments": topo.Comments = "survey 2026-11"; break;
            case "mark": topo.Mark = "G-1"; break;
            case "height-offset": topo.HeightOffset = 0.25; break;
            case "type": topo.TypeId = FakeHost.OtherType; break;
            case "level": topo.LevelId = FakeHost.UpperLevel; break;
        }

        var before = host.Snapshot();
        int logged = host.Log.Count;

        var refused = Assert.Throws<PlateauGroundRefusedException>(() => Run(host, Grid(lift: 2)));

        Assert.Contains("element " + first, refused.Message);
        string expected = edit switch
        {
            "comments" => "Comments",
            "mark" => "Mark",
            "height-offset" => "height offset",
            _ => "changed after the import"
        };
        Assert.Contains(expected, refused.Message);
        Assert.Equal(logged, host.Log.Count);
        host.AssertModelEquals(before);
    }

    [Fact]
    public void Intact_ground_is_refreshed_with_its_own_type_and_level_after_the_defaults_change()
    {
        var host = new FakeHost();
        long first = Run(host, Grid()).ElementId;
        host.DefaultTypeId = FakeHost.OtherType;
        host.Levels.Insert(0, new PlateauGroundLevel(5, 0));

        Assert.Equal(PlateauGroundOutcome.Unchanged, Run(host, Grid()).Outcome);
        PlateauGroundRefreshResult result = Run(host, Grid(lift: 1));

        Assert.Equal(PlateauGroundOutcome.Replaced, result.Outcome);
        Assert.False(host.Model.ContainsKey(first));
        Assert.Equal(FakeHost.DefaultType, host.Model[result.ElementId].TypeId);
        Assert.Equal(FakeHost.GroundLevel, host.Model[result.ElementId].LevelId);
        Assert.Equal(PlateauGroundOutcome.Unchanged, Run(host, Grid(lift: 1)).Outcome);
    }

    [Fact]
    public void Incomplete_source_never_replaces_the_ground()
    {
        var host = new FakeHost();
        Run(host, Grid());
        var before = host.Snapshot();
        int logged = host.Log.Count;

        var refused = Assert.Throws<PlateauGroundRefusedException>(
            () => Run(host, Grid(lift: 1), gaps: new[] { "1 of 4 terrain tiles could not be downloaded. Check the connection, then import again." }));

        Assert.Contains("incomplete", refused.Message);
        Assert.Contains("1 of 4 terrain tiles could not be downloaded", refused.Message);
        Assert.Equal(logged, host.Log.Count);
        host.AssertModelEquals(before);
    }

    [Fact]
    public void Cancellation_before_the_write_changes_nothing()
    {
        var host = new FakeHost();
        Run(host, Grid());
        var before = host.Snapshot();
        int logged = host.Log.Count;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => Run(host, Grid(lift: 1), cancellationToken: cancelled.Token));

        Assert.Equal(logged, host.Log.Count);
        host.AssertModelEquals(before);
    }

    [Fact]
    public void Missing_revit_structure_is_refused_before_any_change()
    {
        Assert.Contains("no toposolid type", Refuse(new FakeHost { TypeIds = new(), DefaultTypeId = null }));
        Assert.Contains("several toposolid types", Refuse(new FakeHost { DefaultTypeId = null }));
        Assert.Contains("no levels", Refuse(new FakeHost { Levels = new() }));

        static string Refuse(FakeHost host)
        {
            var refused = Assert.Throws<PlateauGroundRefusedException>(() => Run(host, Grid()));
            Assert.DoesNotContain(host.Log, op => op.StartsWith("begin", StringComparison.Ordinal));
            return refused.Message;
        }
    }

    [Fact]
    public void Type_choice_uses_the_default_or_the_only_type()
    {
        Assert.Equal(7, PlateauGroundRefresh.ChooseType(7, new long[] { 3, 7 }));
        Assert.Equal(3, PlateauGroundRefresh.ChooseType(null, new long[] { 3 }));
        Assert.Equal(3, PlateauGroundRefresh.ChooseType(99, new long[] { 3 }));
        Assert.Null(PlateauGroundRefresh.ChooseType(99, new long[] { 3, 7 }));
        Assert.Null(PlateauGroundRefresh.ChooseType(null, Array.Empty<long>()));
    }

    [Fact]
    public void Level_choice_prefers_the_origin_then_the_highest_level_below_the_ground()
    {
        var origin = new PlateauGroundLevel(5, 0);
        var low = new PlateauGroundLevel(1, -20);
        var mid = new PlateauGroundLevel(2, 10);
        var high = new PlateauGroundLevel(3, 40);

        Assert.Equal(5, PlateauGroundRefresh.ChooseLevel(new[] { high, origin, low }, 30)!.Value.Id);
        Assert.Equal(2, PlateauGroundRefresh.ChooseLevel(new[] { high, mid, low }, 30)!.Value.Id);
        Assert.Equal(1, PlateauGroundRefresh.ChooseLevel(new[] { high, mid, low }, -50)!.Value.Id);
        Assert.Null(PlateauGroundRefresh.ChooseLevel(Array.Empty<PlateauGroundLevel>(), 0));
    }

    public static IEnumerable<object[]> InvalidSources()
    {
        yield return new object[] { new[] { P(0, 0, 0), P(10, 0, 0) }, "At least three" };
        yield return new object[] { new[] { P(0, 0, 0), P(10, 0, double.NaN), P(0, 10, 0) }, "no valid coordinates" };
        yield return new object[] { new[] { P(0, 0, 0), P(10, 0, double.PositiveInfinity), P(0, 10, 0) }, "no valid coordinates" };
        yield return new object[] { new[] { P(0, 0, 0), P(10, 0, 1), P(0, 0, 2) }, "same plan position" };
        yield return new object[] { new[] { P(0, 0, 0), P(10, 0, 1), P(20, 0, 2), P(30, 0, 3) }, "single line" };
        yield return new object[] { new[] { P(0, 0, 0), P(0, 0.00001, 0), P(0.00001, 0, 0) }, "same plan position" };
        yield return new object[] { new[] { P(200000, 0, 0), P(200010, 0, 0), P(200000, 10, 0) }, "20 miles" };
    }

    [Theory]
    [MemberData(nameof(InvalidSources))]
    public void Invalid_sources_are_refused_before_the_model_is_read(ContextShapePoint3D[] points, string reason)
    {
        var refused = Assert.Throws<PlateauGroundRefusedException>(() => PlateauGroundPlan.Create(points, NoGaps));

        Assert.Contains(reason, refused.Message);
    }

    [Fact]
    public void Height_check_accepts_only_the_plan_or_an_exact_level_offset()
    {
        var plan = new PlateauGroundBounds(0, 0, 100, 100, 50);

        Assert.Equal(PlateauGroundHeightCheck.Match, PlateauGroundRefresh.CheckHeights(plan, new PlateauGroundBounds(0, 0, 100, 100, 50.01), 0));
        Assert.Equal(PlateauGroundHeightCheck.LevelRelative, PlateauGroundRefresh.CheckHeights(plan, new PlateauGroundBounds(0, 0, 100, 100, 62.5), 12.5));
        Assert.Equal(PlateauGroundHeightCheck.Mismatch, PlateauGroundRefresh.CheckHeights(plan, new PlateauGroundBounds(0, 0, 100, 100, 62.5), 0));
        Assert.Equal(PlateauGroundHeightCheck.Mismatch, PlateauGroundRefresh.CheckHeights(plan, new PlateauGroundBounds(0, 0, 100, 100, 55), 12.5));
        Assert.Equal(PlateauGroundHeightCheck.Mismatch, PlateauGroundRefresh.CheckHeights(plan, new PlateauGroundBounds(1, 0, 100, 100, 50), 0));
    }

    [Theory]
    [InlineData("shared-set", "Survey ID")]
    [InlineData("project-changed", "Phase Note")]
    [InlineData("project-cleared", "Phase Note")]
    [InlineData("unreadable", "Survey ID")]
    [InlineData("not-on-new-toposolid", "Retired Code")]
    public void Ground_with_a_user_parameter_value_is_kept_on_a_changed_repeat(string edit, string name)
    {
        PlateauGroundParameter edited = edit switch
        {
            "shared-set" => new PlateauGroundParameter(SurveyIdKey, "Survey ID", "SV-2026-114"),
            "project-changed" => new PlateauGroundParameter(PhaseNoteKey, "Phase Note", "fill to 3.2 m"),
            "project-cleared" => new PlateauGroundParameter(PhaseNoteKey, "Phase Note", null),
            "unreadable" => PlateauGroundParameter.Unreadable(SurveyIdKey, "Survey ID"),
            _ => new PlateauGroundParameter("project:77", "Retired Code", "R-9")
        };
        var host = new FakeHost { ParametersOnCreate = Defaults() };
        long first = Run(host, Grid()).ElementId;
        host.Model[first].Parameters = Defaults().Where(p => p.Key != edited.Key).Append(edited).ToList();
        var before = host.Snapshot();

        var refused = Assert.Throws<PlateauGroundRefusedException>(() => Run(host, Grid(lift: 2)));

        Assert.Contains(name, refused.Message);
        Assert.Contains("previous ground", refused.Message);
        Assert.DoesNotContain(host.Log, op => op.StartsWith("delete", StringComparison.Ordinal));
        Assert.Equal("rollback", host.Log.Last());
        host.AssertModelEquals(before);
        Assert.Equal(PlateauGroundOutcome.Unchanged, Run(host, Grid()).Outcome);
    }

    [Fact]
    public void Ground_whose_parameters_match_what_a_new_toposolid_gets_is_replaced()
    {
        var host = new FakeHost { ParametersOnCreate = Defaults() };
        long first = Run(host, Grid()).ElementId;
        host.Log.Clear();

        PlateauGroundRefreshResult result = Run(host, Grid(lift: 2));

        Assert.Equal(PlateauGroundOutcome.Replaced, result.Outcome);
        Assert.False(host.Model.ContainsKey(first));
        Assert.Equal("commit", host.Log.Last());
        Assert.Equal(PlateauGroundOutcome.Unchanged, Run(host, Grid(lift: 2)).Outcome);
    }

    [Fact]
    public void Empty_parameter_on_the_previous_ground_does_not_block_a_replacement()
    {
        var host = new FakeHost();
        long first = Run(host, Grid()).ElementId;
        host.Model[first].Parameters = new List<PlateauGroundParameter> { new(SurveyIdKey, "Survey ID", string.Empty) };

        Assert.Equal(PlateauGroundOutcome.Replaced, Run(host, Grid(lift: 2)).Outcome);
    }

    [Fact]
    public void Commit_refusal_rolls_back_staged_ground()
    {
        var host = new FakeHost();
        var before = host.Snapshot();
        Assert.Throws<OperationCanceledException>(() => PlateauGroundRefresh.Run(host,
            PlateauGroundPlan.Create(Grid(), NoGaps), new List<string>(), CancellationToken.None, () => false));
        Assert.DoesNotContain("commit", host.Log);
        Assert.Equal("rollback", host.Log.Last());
        host.AssertModelEquals(before);
    }

    public static IEnumerable<object[]> LateCancellationPoints()
    {
        foreach (string point in new[] { "create", "protections" })
        {
            yield return new object[] { point, true };
            yield return new object[] { point, false };
        }

        yield return new object[] { "delete", true };
    }

    [Theory]
    [MemberData(nameof(LateCancellationPoints))]
    public void Cancellation_during_the_write_rolls_back_everything(string point, bool replacing)
    {
        var host = new FakeHost();
        if (replacing) Run(host, Grid());
        var before = host.Snapshot();
        host.Log.Clear();
        using var cancel = new CancellationTokenSource();
        host.OnCall = call => { if (call == point) cancel.Cancel(); };

        Assert.ThrowsAny<OperationCanceledException>(() => Run(host, Grid(lift: 1), cancellationToken: cancel.Token));

        Assert.True(host.Log.Contains("create " + (replacing ? 101 : 100)), string.Join(" | ", host.Log));
        Assert.DoesNotContain("commit", host.Log);
        if (point != "delete") Assert.DoesNotContain(host.Log, op => op.StartsWith("delete", StringComparison.Ordinal));
        Assert.Equal("rollback", host.Log.Last());
        host.AssertModelEquals(before);
    }

    private const string SurveyIdKey = "shared:5f1d0c8e-0000-4000-8000-00000000a11d";

    private const string PhaseNoteKey = "project:4711";

    // What Revit gives a new toposolid: Survey ID unset, Phase Note with a project default.
    private static List<PlateauGroundParameter> Defaults() => new()
    {
        new PlateauGroundParameter(SurveyIdKey, "Survey ID", null),
        new PlateauGroundParameter(PhaseNoteKey, "Phase Note", "existing")
    };

    private static readonly string[] NoGaps = Array.Empty<string>();

    private static PlateauGroundRefreshResult Run(
        FakeHost host,
        IReadOnlyList<ContextShapePoint3D> points,
        List<string>? warnings = null,
        IReadOnlyCollection<string>? gaps = null,
        CancellationToken cancellationToken = default)
        => PlateauGroundRefresh.Run(host, PlateauGroundPlan.Create(points, gaps ?? NoGaps), warnings ?? new List<string>(), cancellationToken);

    private static ContextShapePoint3D P(double x, double y, double z) => new(x, y, z);

    // A 4 x 4 grid of DEM samples, 32.8 ft apart, with some relief.
    private static ContextShapePoint3D[] Grid(double lift = 0)
    {
        var points = new List<ContextShapePoint3D>();
        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                points.Add(P(100 + (i * 32.8), -50 + (j * 32.8), 15 + i - (0.5 * j) + lift));
            }
        }

        return points.ToArray();
    }

    internal sealed class FakeTopo
    {
        public long Id { get; set; }

        public string UniqueId { get; set; } = string.Empty;

        public string? Owner { get; set; }

        public string? Key { get; set; }

        public long TypeId { get; set; }

        public long LevelId { get; set; }

        public double LevelElevation { get; set; }

        /// <summary>Vertices as Revit stores them (absolute, or relative to the level when created that way).</summary>
        public ContextShapePoint3D[] Vertices { get; set; } = Array.Empty<ContextShapePoint3D>();

        public double ModelOffset { get; set; }

        public double ModelTop => Vertices.Max(v => v.ZFeet) + ModelOffset;

        public List<string> Protections { get; set; } = new();

        public double HeightOffset { get; set; }

        public string? Comments { get; set; }

        public string? Mark { get; set; }

        public bool ShapeUnreadable { get; set; }

        public List<PlateauGroundParameter> Parameters { get; set; } = new();

        public FakeTopo Clone() => new()
        {
            Id = Id,
            UniqueId = UniqueId,
            Owner = Owner,
            Key = Key,
            TypeId = TypeId,
            LevelId = LevelId,
            LevelElevation = LevelElevation,
            Vertices = (ContextShapePoint3D[])Vertices.Clone(),
            ModelOffset = ModelOffset,
            Protections = new List<string>(Protections),
            HeightOffset = HeightOffset,
            Comments = Comments,
            Mark = Mark,
            ShapeUnreadable = ShapeUnreadable,
            Parameters = new List<PlateauGroundParameter>(Parameters)
        };

        public string Describe() => string.Join(";", Id, UniqueId, Owner, Key, TypeId, LevelId, ModelOffset, string.Join(",", Protections), HeightOffset, Comments, Mark, ShapeUnreadable,
            string.Join(",", Vertices.Select(v => $"{v.XFeet}/{v.YFeet}/{v.ZFeet}")),
            string.Join(",", Parameters.Select(p => $"{p.Key}={p.Value}/{p.Readable}")));
    }

    internal sealed class FakeHost : IPlateauGroundHost
    {
        public const long DefaultType = 11;
        public const long OtherType = 12;
        public const long GroundLevel = 21;
        public const long UpperLevel = 22;

        private readonly Stack<Dictionary<long, FakeTopo>> saved = new();
        private long nextId = 100;

        public Dictionary<long, FakeTopo> Model { get; private set; } = new();

        public List<string> Log { get; } = new();

        public List<PlateauGroundLevel> Levels { get; set; } = new() { new PlateauGroundLevel(GroundLevel, 0), new PlateauGroundLevel(UpperLevel, 10) };

        public List<long> TypeIds { get; set; } = new() { DefaultType, OtherType };

        public long? DefaultTypeId { get; set; } = DefaultType;

        public int CommentMarked { get; set; }

        public bool FailStamp { get; set; }

        public bool CorruptStampReadback { get; set; }

        public bool FailCreate { get; set; }

        public bool FailCommit { get; set; }

        public bool LevelRelativeCreate { get; set; }

        public bool DropOneVertexOnCreate { get; set; }

        public bool UnreadableShapeOnCreate { get; set; }

        public List<string> ProtectionsOnCreate { get; set; } = new();

        public double HeightOffsetOnCreate { get; set; }

        public double CreateZError { get; set; }

        public IReadOnlyList<long> ExtraDeleted { get; set; } = Array.Empty<long>();

        /// <summary>The project and shared parameters a new toposolid gets.</summary>
        public List<PlateauGroundParameter> ParametersOnCreate { get; set; } = new();

        /// <summary>Called inside a host call ("create", "protections", "delete"), e.g. to cancel the job while Revit works.</summary>
        public Action<string>? OnCall { get; set; }

        public Dictionary<long, FakeTopo> Snapshot() => Model.ToDictionary(e => e.Key, e => e.Value.Clone());

        public void AssertModelEquals(Dictionary<long, FakeTopo> expected)
        {
            Assert.Empty(saved);
            Assert.Equal(
                expected.OrderBy(e => e.Key).Select(e => e.Value.Describe()),
                Model.OrderBy(e => e.Key).Select(e => e.Value.Describe()));
        }

        public long CopyElement(long id)
        {
            FakeTopo copy = Model[id].Clone();
            copy.Id = nextId++;
            copy.UniqueId = "uid-" + copy.Id;
            Model[copy.Id] = copy;
            return copy.Id;
        }

        public IReadOnlyList<PlateauContextElementFacts> ReadStampedToposolids()
            => Model.Values.Where(t => t.Owner is not null)
                .Select(t => new PlateauContextElementFacts(t.Id, t.UniqueId, t.Owner, t.Key, t.Protections.ToArray()))
                .ToList();

        public int CountCommentMarkedSurfaces() => CommentMarked;

        public IReadOnlyList<PlateauGroundLevel> ReadLevels() => Levels;

        public IReadOnlyList<long> ReadToposolidTypeIds() => TypeIds;

        public long? ReadDefaultToposolidTypeId() => DefaultTypeId;

        public (long TypeId, long LevelId) ReadTypeAndLevel(long elementId) => (Model[elementId].TypeId, Model[elementId].LevelId);

        public PlateauGroundShape? ReadShape(long elementId)
            => Model.TryGetValue(elementId, out FakeTopo? t) && !t.ShapeUnreadable
                ? new PlateauGroundShape(t.Vertices, Bounds(t), t.LevelElevation, t.TypeId, t.LevelId, t.HeightOffset, t.Comments, t.Mark, t.Parameters.ToArray())
                : null;

        public IReadOnlyCollection<long> ReadIntrinsicIds(long elementId) => new[] { elementId, elementId + 100000 };

        public IReadOnlyList<string> ReadProtections(long elementId)
        {
            OnCall?.Invoke("protections");
            return Model[elementId].Protections;
        }

        public void BeginTransaction() => Push("begin");

        public bool CommitTransaction()
        {
            if (FailCommit)
            {
                Pop(restore: true);
                Log.Add("commit-rolled-back");
                return false;
            }

            Pop(restore: false);
            Log.Add("commit");
            return true;
        }

        public void RollBackTransaction()
        {
            if (saved.Count > 0) Pop(restore: true);
            Log.Add("rollback");
        }

        public void BeginStage() => Push("stage");

        public void CommitStage()
        {
            Pop(restore: false);
            Log.Add("stage-commit");
        }

        public void RollBackStage()
        {
            Pop(restore: true);
            Log.Add("stage-rollback");
        }

        public long CreateToposolid(IReadOnlyList<ContextShapePoint3D> points, long typeId, long levelId)
        {
            Assert.NotEmpty(saved);
            if (FailCreate) throw new InvalidOperationException("Toposolid.Create failed");
            double levelElevation = Levels.Single(l => l.Id == levelId).ProjectElevation;
            long id = nextId++;
            ContextShapePoint3D[] vertices = points.ToArray();
            if (DropOneVertexOnCreate) vertices = vertices.Where((_, k) => k != 5).ToArray(); // an interior sample
            Model[id] = new FakeTopo
            {
                Id = id,
                UniqueId = "uid-" + id,
                TypeId = typeId,
                LevelId = levelId,
                LevelElevation = levelElevation,
                Vertices = vertices,
                ModelOffset = (LevelRelativeCreate ? levelElevation : 0) + CreateZError,
                ShapeUnreadable = UnreadableShapeOnCreate,
                Protections = new List<string>(ProtectionsOnCreate),
                HeightOffset = HeightOffsetOnCreate,
                Parameters = new List<PlateauGroundParameter>(ParametersOnCreate)
            };
            Log.Add("create " + id);
            OnCall?.Invoke("create");
            return id;
        }

        public PlateauGroundBounds ReadGeometryBounds(long elementId) => Bounds(Model[elementId]);

        public string ReadUniqueId(long elementId) => Model[elementId].UniqueId;

        public void Stamp(long elementId, string ownerApplicationId, string linkKey)
        {
            Assert.NotEmpty(saved);
            if (FailStamp) throw new InvalidOperationException("stamp failed");
            Model[elementId].Owner = ownerApplicationId;
            Model[elementId].Key = linkKey;
            Log.Add("stamp " + elementId);
        }

        public (string? Owner, string? Key) ReadStamp(long elementId)
            => CorruptStampReadback ? (Model[elementId].Owner, "{}") : (Model[elementId].Owner, Model[elementId].Key);

        public IReadOnlyCollection<long> Delete(long elementId)
        {
            Assert.NotEmpty(saved);
            Model.Remove(elementId);
            Log.Add("delete " + elementId);
            OnCall?.Invoke("delete");
            return new[] { elementId, elementId + 100000 }.Concat(ExtraDeleted).ToArray();
        }

        private static PlateauGroundBounds Bounds(FakeTopo t)
            => new(t.Vertices.Min(v => v.XFeet), t.Vertices.Min(v => v.YFeet), t.Vertices.Max(v => v.XFeet), t.Vertices.Max(v => v.YFeet), t.ModelTop);

        private void Push(string op)
        {
            saved.Push(Snapshot());
            Log.Add(op);
        }

        private void Pop(bool restore)
        {
            Dictionary<long, FakeTopo> snapshot = saved.Pop();
            if (restore) Model = snapshot;
        }
    }
}
