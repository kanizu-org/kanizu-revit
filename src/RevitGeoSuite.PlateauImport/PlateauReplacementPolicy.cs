using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RevitGeoSuite.PlateauImport;

/// <summary>How an existing imported element relates to the geometry an import is about to create.</summary>
internal enum PlateauReplacementMatch
{
    /// <summary>Outside the import's scope; never touched.</summary>
    None,

    /// <summary>The import carries the same source feature; superseded once that feature rebuilt.</summary>
    SameFeature,

    /// <summary>Another feature in a replaced partition; superseded only by a complete partition replacement.</summary>
    SamePartition
}

internal sealed class PlateauReplacementCandidate
{
    public PlateauReplacementCandidate(long elementId, string partition, string featureKey, PlateauReplacementMatch match)
    {
        ElementId = elementId;
        Partition = partition ?? string.Empty;
        FeatureKey = featureKey ?? string.Empty;
        Match = match;
    }

    public long ElementId { get; }

    public string Partition { get; }

    public string FeatureKey { get; }

    public PlateauReplacementMatch Match { get; }
}

/// <summary>
/// Records what an import planned and what it actually created, per partition and per source feature,
/// so old geometry is only superseded by replacement geometry that exists.
/// </summary>
internal sealed class PlateauReplacementLedger
{
    private readonly Dictionary<string, (int Planned, int Built)> partitions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Planned, int Built)> features = new(StringComparer.Ordinal);

    /// <param name="sourceIsComplete">False when the source itself is known to be partial (for example a
    /// download skipped tiles), so no partition can prove that a missing feature was really removed.</param>
    public PlateauReplacementLedger(bool sourceIsComplete = true)
    {
        SourceIsComplete = sourceIsComplete;
    }

    public bool SourceIsComplete { get; }

    public void Plan(string partition, string featureKey) => Count(partition, featureKey, planned: 1, built: 0);

    public void Built(string partition, string featureKey) => Count(partition, featureKey, planned: 0, built: 1);

    public bool IsPartitionPlanned(string partition) => partitions.ContainsKey(partition ?? string.Empty);

    /// <summary>Every planned shape of the feature was created.</summary>
    public bool IsFeatureRebuilt(string featureKey)
        => SourceIsComplete && featureKey.Length > 0 && features.TryGetValue(featureKey, out var counts) && counts.Built >= counts.Planned;

    /// <summary>The source is complete and every planned shape of the partition was created.</summary>
    public bool IsPartitionComplete(string partition)
        => SourceIsComplete
            && partitions.TryGetValue(partition ?? string.Empty, out var counts)
            && counts.Planned > 0
            && counts.Built >= counts.Planned;

    internal (int Planned, int Built) PartitionCounts(string partition)
        => partitions.TryGetValue(partition ?? string.Empty, out var counts) ? counts : (0, 0);

    private void Count(string partition, string featureKey, int planned, int built)
    {
        partition ??= string.Empty;
        partitions.TryGetValue(partition, out var partitionCounts);
        partitions[partition] = (partitionCounts.Planned + planned, partitionCounts.Built + built);

        if (!string.IsNullOrEmpty(featureKey))
        {
            features.TryGetValue(featureKey, out var featureCounts);
            features[featureKey] = (featureCounts.Planned + planned, featureCounts.Built + built);
        }
    }
}

internal sealed class PlateauReplacementDecision
{
    public PlateauReplacementDecision(IReadOnlyList<long> supersededElementIds, int keptElementCount, IReadOnlyList<string> warnings)
    {
        SupersededElementIds = supersededElementIds;
        KeptElementCount = keptElementCount;
        Warnings = warnings;
    }

    public IReadOnlyList<long> SupersededElementIds { get; }

    /// <summary>In-scope elements kept because their replacement did not fully materialize.</summary>
    public int KeptElementCount { get; }

    public IReadOnlyList<string> Warnings { get; }
}

/// <summary>
/// Stage → validate → swap: old geometry is superseded only after its replacement was created.
/// A rebuilt feature supersedes its own old copy; a partition's other old members are removed only
/// when the whole partition was rebuilt from a complete source. Everything else is kept.
/// </summary>
internal static class PlateauReplacementPolicy
{
    public static PlateauReplacementDecision Decide(
        IEnumerable<PlateauReplacementCandidate> existing,
        PlateauReplacementLedger ledger)
    {
        if (existing is null) throw new ArgumentNullException(nameof(existing));
        if (ledger is null) throw new ArgumentNullException(nameof(ledger));

        List<long> superseded = new List<long>();
        SortedDictionary<string, int> keptByPartition = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (PlateauReplacementCandidate candidate in existing)
        {
            bool supersede;
            switch (candidate.Match)
            {
                case PlateauReplacementMatch.SameFeature:
                    supersede = ledger.IsFeatureRebuilt(candidate.FeatureKey);
                    break;
                case PlateauReplacementMatch.SamePartition:
                    supersede = ledger.IsPartitionComplete(candidate.Partition);
                    break;
                default:
                    continue;
            }

            if (supersede)
            {
                superseded.Add(candidate.ElementId);
            }
            else
            {
                keptByPartition.TryGetValue(candidate.Partition, out int kept);
                keptByPartition[candidate.Partition] = kept + 1;
            }
        }

        List<string> warnings = keptByPartition
            .Select(entry => BuildKeptWarning(entry.Key, entry.Value, ledger))
            .ToList();
        return new PlateauReplacementDecision(superseded, keptByPartition.Values.Sum(), warnings);
    }

    private static string BuildKeptWarning(string partition, int kept, PlateauReplacementLedger ledger)
    {
        (int planned, int built) = ledger.PartitionCounts(partition);
        string scope = partition.Length == 0 ? "the import scope" : $"'{partition}'";
        string reason = !ledger.SourceIsComplete
            ? "the source was incomplete"
            : planned == 0
                ? "their replacements were not created"
                : string.Format(CultureInfo.InvariantCulture, "{0} of {1} replacement shape(s) were created", built, planned);
        return string.Format(
            CultureInfo.InvariantCulture,
            "Kept {0} existing element(s) in {1} because {2}. Re-import to replace them.",
            kept,
            scope,
            reason);
    }
}
