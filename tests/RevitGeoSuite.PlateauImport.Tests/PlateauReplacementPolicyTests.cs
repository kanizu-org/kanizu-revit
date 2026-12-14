using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

public sealed class PlateauReplacementPolicyTests
{
    [Fact]
    public void Zero_replacement_supersedes_nothing_and_warns()
    {
        PlateauReplacementLedger ledger = new PlateauReplacementLedger();
        ledger.Plan("A", "A|b1");
        ledger.Plan("A", "A|b2");

        PlateauReplacementDecision decision = PlateauReplacementPolicy.Decide(
            new[]
            {
                Candidate(1, "A", "A|b1", PlateauReplacementMatch.SameFeature),
                Candidate(2, "A", "A|b2", PlateauReplacementMatch.SameFeature),
                Candidate(3, "A", "A|stale", PlateauReplacementMatch.SamePartition)
            },
            ledger);

        Assert.Empty(decision.SupersededElementIds);
        Assert.Equal(3, decision.KeptElementCount);
        string warning = Assert.Single(decision.Warnings);
        Assert.Contains("Kept 3 existing", warning, StringComparison.Ordinal);
        Assert.Contains("0 of 2", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Partial_replacement_supersedes_only_rebuilt_features_and_keeps_the_rest()
    {
        PlateauReplacementLedger ledger = new PlateauReplacementLedger();
        ledger.Plan("A", "A|b1");
        ledger.Plan("A", "A|b2");
        ledger.Built("A", "A|b1");

        PlateauReplacementDecision decision = PlateauReplacementPolicy.Decide(
            new[]
            {
                Candidate(1, "A", "A|b1", PlateauReplacementMatch.SameFeature),
                Candidate(2, "A", "A|b2", PlateauReplacementMatch.SameFeature),
                Candidate(3, "A", "A|stale", PlateauReplacementMatch.SamePartition)
            },
            ledger);

        Assert.Equal(new long[] { 1 }, decision.SupersededElementIds);
        Assert.Equal(2, decision.KeptElementCount);
        Assert.Contains("1 of 2", Assert.Single(decision.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void Complete_replacement_supersedes_rebuilt_and_stale_partition_members()
    {
        PlateauReplacementLedger ledger = new PlateauReplacementLedger();
        ledger.Plan("A", "A|b1");
        ledger.Built("A", "A|b1");

        PlateauReplacementDecision decision = PlateauReplacementPolicy.Decide(
            new[]
            {
                Candidate(1, "A", "A|b1", PlateauReplacementMatch.SameFeature),
                Candidate(3, "A", "A|demolished", PlateauReplacementMatch.SamePartition)
            },
            ledger);

        Assert.Equal(new long[] { 1, 3 }, decision.SupersededElementIds.OrderBy(id => id));
        Assert.Empty(decision.Warnings);
    }

    [Fact]
    public void Incomplete_source_keeps_stale_members_even_when_every_planned_shape_built()
    {
        PlateauReplacementLedger ledger = new PlateauReplacementLedger(sourceIsComplete: false);
        ledger.Plan("A", "A|b1");
        ledger.Built("A", "A|b1");

        PlateauReplacementDecision decision = PlateauReplacementPolicy.Decide(
            new[]
            {
                Candidate(1, "A", "A|b1", PlateauReplacementMatch.SameFeature),
                Candidate(3, "A", "A|missing-from-failed-download", PlateauReplacementMatch.SamePartition)
            },
            ledger);

        Assert.Empty(decision.SupersededElementIds);
        Assert.Equal(2, decision.KeptElementCount);
        Assert.Contains("incomplete", Assert.Single(decision.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void Feature_split_into_parts_is_rebuilt_only_when_every_part_built()
    {
        PlateauReplacementLedger ledger = new PlateauReplacementLedger();
        ledger.Plan("A", "A|b1");
        ledger.Plan("A", "A|b1");
        ledger.Built("A", "A|b1");

        Assert.False(ledger.IsFeatureRebuilt("A|b1"));
        Assert.False(ledger.IsPartitionComplete("A"));

        ledger.Built("A", "A|b1");
        Assert.True(ledger.IsFeatureRebuilt("A|b1"));
        Assert.True(ledger.IsPartitionComplete("A"));
    }

    [Fact]
    public void Unplanned_partition_is_never_complete_and_unmatched_candidates_are_ignored()
    {
        PlateauReplacementLedger ledger = new PlateauReplacementLedger();
        ledger.Plan("A", "A|b1");
        ledger.Built("A", "A|b1");

        PlateauReplacementDecision decision = PlateauReplacementPolicy.Decide(
            new[]
            {
                Candidate(7, "B", "B|x", PlateauReplacementMatch.SamePartition),
                Candidate(8, "A", "A|other", PlateauReplacementMatch.None),
                Candidate(9, "A", string.Empty, PlateauReplacementMatch.SameFeature)
            },
            ledger);

        Assert.False(ledger.IsPartitionComplete("B"));
        Assert.Empty(decision.SupersededElementIds);
    }

    [Fact]
    public void Offline_candidates_classify_by_tile_and_feature_type_partition()
    {
        ContextShapePlan[] plan =
        {
            Shape("53394536", PlateauFeatureType.Building, "b1"),
            Shape("53394536", PlateauFeatureType.Building, "b2")
        };

        PlateauReplacementLedger ledger = PlateauContextImporter.PlanLedger(new ContextImportPlan { Shapes = plan });
        ledger.Built(PlateauContextImporter.PartitionOf(plan[0]), string.Empty);

        IReadOnlyList<PlateauReplacementCandidate> candidates = PlateauContextImporter.ClassifyExisting(
            new[]
            {
                (1L, Metadata("53394536", PlateauFeatureType.Building, "b1")),
                (2L, Metadata("53394536", PlateauFeatureType.Building, "b2")),
                (3L, Metadata("53394536", PlateauFeatureType.Building, "stale")),
                (4L, Metadata("53394536", PlateauFeatureType.Road, "b1")),
                (5L, Metadata("53394537", PlateauFeatureType.Building, "b1"))
            },
            ledger);

        Assert.Equal(new long[] { 1, 2, 3 }, candidates.Select(c => c.ElementId).OrderBy(id => id));

        PlateauReplacementDecision decision = PlateauReplacementPolicy.Decide(candidates, ledger);

        // b2 failed to rebuild. The old tile stays intact, including b1 and the stale shape.
        Assert.Empty(decision.SupersededElementIds);
        Assert.Equal(3, decision.KeptElementCount);
    }

    [Theory]
    [InlineData("bridge::1", "bridge::2")]
    [InlineData("land:part1", "land:part2")]
    public void A_part_number_is_not_proof_of_replacement_when_a_sibling_fails(string first, string second)
    {
        // Generated ordinals can swap when the parts change size. Replacing just part 1
        // could remove the footprint of part 2 while retaining two copies of part 1.
        var plan = new[]
        {
            Shape("A", PlateauFeatureType.Bridge, first),
            Shape("A", PlateauFeatureType.Bridge, second),
            Shape("B", PlateauFeatureType.Building, "other")
        };
        var ledger = PlateauContextImporter.PlanLedger(new ContextImportPlan { Shapes = plan });
        foreach (ContextShapePlan shape in new[] { plan[0], plan[2] })
        {
            ledger.Built(PlateauContextImporter.PartitionOf(shape), string.Empty);
        }

        var candidates = PlateauContextImporter.ClassifyExisting(
            new[]
            {
                (1L, Metadata("A", PlateauFeatureType.Bridge, first)),
                (2L, Metadata("A", PlateauFeatureType.Bridge, second)),
                (3L, Metadata("B", PlateauFeatureType.Building, "other"))
            }, ledger);
        var decision = PlateauReplacementPolicy.Decide(candidates, ledger);
        Assert.Equal(new[] { 3L }, decision.SupersededElementIds);
        Assert.Equal(2, decision.KeptElementCount);
    }

    [Fact]
    public void Offline_complete_tile_replacement_removes_stale_shapes_only_in_that_tile_and_type()
    {
        ContextShapePlan[] plan = { Shape("53394536", PlateauFeatureType.Building, "b1") };
        PlateauReplacementLedger ledger = PlateauContextImporter.PlanLedger(new ContextImportPlan { Shapes = plan });
        ledger.Built(PlateauContextImporter.PartitionOf(plan[0]), string.Empty);

        PlateauReplacementDecision decision = PlateauReplacementPolicy.Decide(
            PlateauContextImporter.ClassifyExisting(
                new[]
                {
                    (1L, Metadata("53394536", PlateauFeatureType.Building, "b1")),
                    (3L, Metadata("53394536", PlateauFeatureType.Building, "stale")),
                    (4L, Metadata("53394536", PlateauFeatureType.Road, "r1"))
                },
                ledger),
            ledger);

        Assert.Equal(new long[] { 1, 3 }, decision.SupersededElementIds.OrderBy(id => id));
    }

    [Fact]
    public void Group_type_is_removed_only_when_unused_and_every_original_member_was_owned()
    {
        Assert.True(PlateauOwnedElementRemover.ShouldDeleteGroupType(allOriginalMembersOwned: true, remainingInstanceCount: 0));
        Assert.False(PlateauOwnedElementRemover.ShouldDeleteGroupType(allOriginalMembersOwned: true, remainingInstanceCount: 1));
        Assert.False(PlateauOwnedElementRemover.ShouldDeleteGroupType(allOriginalMembersOwned: false, remainingInstanceCount: 0));
    }

    private static PlateauReplacementCandidate Candidate(long id, string partition, string featureKey, PlateauReplacementMatch match)
        => new PlateauReplacementCandidate(id, partition, featureKey, match);

    private static ContextShapePlan Shape(string tileId, PlateauFeatureType type, string featureId)
        => new ContextShapePlan { TileId = tileId, FeatureType = type, SourceFeatureId = featureId };

    private static PlateauImportedElementMetadata Metadata(string tileId, PlateauFeatureType type, string featureId)
        => new PlateauImportedElementMetadata { TileId = tileId, FeatureType = type, SourceFeatureId = featureId };
}
