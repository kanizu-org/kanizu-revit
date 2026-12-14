using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RevitGeoSuite.Core.Text;

namespace RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

/// <summary>A Revit level exposed to the pure-C# vertical circulation planner.</summary>
public sealed class VerticalImportTargetLevel
{
    public VerticalImportTargetLevel(
        long elementId,
        string uniqueId,
        string name,
        double elevationMeters,
        string? gisLevelId = null,
        string? shortName = null,
        int? ordinal = null,
        double? elevationFeet = null)
    {
        ElementId = elementId;
        UniqueId = uniqueId ?? string.Empty;
        Name = name ?? string.Empty;
        ElevationMeters = elevationMeters;
        GisLevelId = string.IsNullOrWhiteSpace(gisLevelId) ? null : gisLevelId!.Trim();
        ShortName = string.IsNullOrWhiteSpace(shortName) ? null : shortName!.Trim();
        Ordinal = ordinal;
        ElevationFeet = elevationFeet ?? (elevationMeters * VerticalImportReferenceFrame.MetersToFeet);
    }

    public long ElementId { get; }

    public string UniqueId { get; }

    public string Name { get; }

    public string? ShortName { get; }

    public string? GisLevelId { get; }

    public int? Ordinal { get; }

    public double ElevationMeters { get; }

    public double ElevationFeet { get; }

    /// <summary>Preferred label for <c>gis_levels_served</c>: <see cref="ShortName"/> when set, else <see cref="Name"/>.</summary>
    public string LevelsServedToken => !string.IsNullOrWhiteSpace(ShortName) ? ShortName! : Name;
}

public enum VerticalLevelMatchKind
{
    Unmatched = 0,
    UserOverride = 1,
    GisLevelId = 2,
    NormalizedName = 3,
    Ordinal = 4,
    Elevation = 5,
}

/// <summary>Resolution of one Kanizu level to a Revit target level.</summary>
public sealed class VerticalImportLevelMatch
{
    public VerticalImportLevelMatch(
        VerticalCirculationLevel kanizuLevel,
        VerticalImportTargetLevel? targetLevel,
        VerticalLevelMatchKind matchKind,
        double elevationDeltaMeters)
    {
        KanizuLevel = kanizuLevel ?? throw new ArgumentNullException(nameof(kanizuLevel));
        TargetLevel = targetLevel;
        MatchKind = matchKind;
        ElevationDeltaMeters = elevationDeltaMeters;
    }

    public VerticalCirculationLevel KanizuLevel { get; }

    public VerticalImportTargetLevel? TargetLevel { get; }

    public VerticalLevelMatchKind MatchKind { get; }

    public double ElevationDeltaMeters { get; }

    public bool IsMatched => TargetLevel != null && MatchKind != VerticalLevelMatchKind.Unmatched;
}

/// <summary>
/// Matches Kanizu <c>levels[]</c> to Revit target levels deterministically by:
/// 1. explicit user override, 2. <c>level_id</c> shared parameter, 3. normalized <see cref="LevelKey.Build"/>
/// name / short_name, 4. unique <c>ordinal</c>, 5. closest elevation within tolerance.
/// </summary>
public static class VerticalImportLevelMatcher
{
    public const double DefaultElevationToleranceMeters = 0.35d;

    public static IReadOnlyList<VerticalImportLevelMatch> MatchLevels(
        IReadOnlyList<VerticalCirculationLevel> kanizuLevels,
        IReadOnlyList<VerticalImportTargetLevel> targetLevels,
        IReadOnlyDictionary<string, long>? userOverridesByKanizuLevelId = null,
        double elevationToleranceMeters = DefaultElevationToleranceMeters)
    {
        if (kanizuLevels is null)
        {
            throw new ArgumentNullException(nameof(kanizuLevels));
        }

        if (targetLevels is null)
        {
            throw new ArgumentNullException(nameof(targetLevels));
        }

        Dictionary<long, VerticalImportTargetLevel> targetByElementId = new();
        foreach (VerticalImportTargetLevel target in targetLevels)
        {
            if (!targetByElementId.ContainsKey(target.ElementId))
            {
                targetByElementId[target.ElementId] = target;
            }
        }

        // First pass: exact non-elevation matches (override, gis_level_id, normalized name, ordinal).
        VerticalImportTargetLevel?[] matched = new VerticalImportTargetLevel?[kanizuLevels.Count];
        VerticalLevelMatchKind[] kinds = new VerticalLevelMatchKind[kanizuLevels.Count];
        HashSet<long> claimedTargetIds = new();

        for (int i = 0; i < kanizuLevels.Count; i++)
        {
            VerticalCirculationLevel kl = kanizuLevels[i];
            if (userOverridesByKanizuLevelId != null &&
                userOverridesByKanizuLevelId.TryGetValue(kl.LevelId, out long overrideId) &&
                targetByElementId.TryGetValue(overrideId, out VerticalImportTargetLevel? overrideTarget))
            {
                matched[i] = overrideTarget;
                kinds[i] = VerticalLevelMatchKind.UserOverride;
                claimedTargetIds.Add(overrideTarget.ElementId);
            }
        }

        // Pass 1a: exact GIS level_id matches (must run before name/ordinal across all levels).
        Dictionary<int, VerticalImportTargetLevel> gisIdCandidates = new();
        Dictionary<long, int> gisIdTargetCounts = new();
        for (int i = 0; i < kanizuLevels.Count; i++)
        {
            if (matched[i] != null)
            {
                continue;
            }

            VerticalImportTargetLevel? byGisId = FindByGisLevelId(kanizuLevels[i], targetLevels, claimedTargetIds);
            if (byGisId != null)
            {
                gisIdCandidates[i] = byGisId;
                gisIdTargetCounts[byGisId.ElementId] = gisIdTargetCounts.TryGetValue(byGisId.ElementId, out int c) ? c + 1 : 1;
            }
        }

        foreach (KeyValuePair<int, VerticalImportTargetLevel> candidate in gisIdCandidates)
        {
            if (gisIdTargetCounts[candidate.Value.ElementId] == 1)
            {
                matched[candidate.Key] = candidate.Value;
                kinds[candidate.Key] = VerticalLevelMatchKind.GisLevelId;
                claimedTargetIds.Add(candidate.Value.ElementId);
            }
        }

        // Pass 1b: unique case-insensitive normalized name / short_name matches.
        // Both 1-to-many (multiple targets) and many-to-1 (multiple unmatched Kanizu levels hitting one target)
        // are treated as ambiguous so collisions never silently pick a floor.
        Dictionary<int, VerticalImportTargetLevel> nameCandidates = new();
        Dictionary<long, int> nameTargetCounts = new();
        for (int i = 0; i < kanizuLevels.Count; i++)
        {
            if (matched[i] != null)
            {
                continue;
            }

            VerticalImportTargetLevel? byName = FindByNormalizedName(kanizuLevels[i], targetLevels, claimedTargetIds);
            if (byName != null)
            {
                nameCandidates[i] = byName;
                nameTargetCounts[byName.ElementId] = nameTargetCounts.TryGetValue(byName.ElementId, out int c) ? c + 1 : 1;
            }
        }

        foreach (KeyValuePair<int, VerticalImportTargetLevel> candidate in nameCandidates)
        {
            if (nameTargetCounts[candidate.Value.ElementId] == 1)
            {
                matched[candidate.Key] = candidate.Value;
                kinds[candidate.Key] = VerticalLevelMatchKind.NormalizedName;
                claimedTargetIds.Add(candidate.Value.ElementId);
            }
        }

        // Pass 1c: unique ordinal matches.
        Dictionary<int, VerticalImportTargetLevel> ordinalCandidates = new();
        Dictionary<long, int> ordinalTargetCounts = new();
        for (int i = 0; i < kanizuLevels.Count; i++)
        {
            if (matched[i] != null)
            {
                continue;
            }

            VerticalImportTargetLevel? byOrdinal = FindByUniqueOrdinal(kanizuLevels[i], targetLevels, claimedTargetIds);
            if (byOrdinal != null)
            {
                ordinalCandidates[i] = byOrdinal;
                ordinalTargetCounts[byOrdinal.ElementId] = ordinalTargetCounts.TryGetValue(byOrdinal.ElementId, out int c) ? c + 1 : 1;
            }
        }

        foreach (KeyValuePair<int, VerticalImportTargetLevel> candidate in ordinalCandidates)
        {
            if (ordinalTargetCounts[candidate.Value.ElementId] == 1)
            {
                matched[candidate.Key] = candidate.Value;
                kinds[candidate.Key] = VerticalLevelMatchKind.Ordinal;
                claimedTargetIds.Add(candidate.Value.ElementId);
            }
        }

        // Calibrate Z offset between Kanizu local z_m and Revit elevation from already-matched levels.
        double zOffsetMeters = EstimateZOffsetMeters(kanizuLevels, matched);

        // Second pass: elevation fallback within tolerance for remaining unmatched levels.
        for (int i = 0; i < kanizuLevels.Count; i++)
        {
            if (matched[i] != null)
            {
                continue;
            }

            VerticalCirculationLevel kl = kanizuLevels[i];
            double expectedRevitElev = kl.ZMeters + zOffsetMeters;
            VerticalImportTargetLevel? best = null;
            double bestDelta = double.PositiveInfinity;

            foreach (VerticalImportTargetLevel candidate in targetLevels)
            {
                if (claimedTargetIds.Contains(candidate.ElementId))
                {
                    continue;
                }

                double deltaLocal = Math.Abs(candidate.ElevationMeters - expectedRevitElev);
                double deltaTp = Math.Abs(candidate.ElevationMeters - kl.TpMeters);
                double delta = Math.Min(deltaLocal, deltaTp);
                if (delta <= elevationToleranceMeters && delta < bestDelta)
                {
                    bestDelta = delta;
                    best = candidate;
                }
            }

            if (best != null)
            {
                matched[i] = best;
                kinds[i] = VerticalLevelMatchKind.Elevation;
                claimedTargetIds.Add(best.ElementId);
            }
        }

        List<VerticalImportLevelMatch> results = new(kanizuLevels.Count);
        for (int i = 0; i < kanizuLevels.Count; i++)
        {
            VerticalCirculationLevel kl = kanizuLevels[i];
            VerticalImportTargetLevel? target = matched[i];
            double delta = 0.0d;
            if (target != null)
            {
                double deltaLocal = target.ElevationMeters - (kl.ZMeters + zOffsetMeters);
                double deltaTp = target.ElevationMeters - kl.TpMeters;
                delta = Math.Abs(deltaLocal) <= Math.Abs(deltaTp) ? deltaLocal : deltaTp;
            }

            results.Add(new VerticalImportLevelMatch(kl, target, kinds[i], delta));
        }

        return Array.AsReadOnly(results.ToArray());
    }

    private static VerticalImportTargetLevel? FindByGisLevelId(
        VerticalCirculationLevel kl,
        IReadOnlyList<VerticalImportTargetLevel> targets,
        HashSet<long> claimed)
    {
        string stripped = StripBuildingPrefix(kl.LevelId);
        List<VerticalImportTargetLevel> exact = targets
            .Where(t => !claimed.Contains(t.ElementId) &&
                        !string.IsNullOrWhiteSpace(t.GisLevelId) &&
                        string.Equals(t.GisLevelId, kl.LevelId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (exact.Count == 1)
        {
            return exact[0];
        }

        if (exact.Count > 1)
        {
            return null;
        }

        if (!string.Equals(stripped, kl.LevelId, StringComparison.OrdinalIgnoreCase))
        {
            List<VerticalImportTargetLevel> strippedMatches = targets
                .Where(t => !claimed.Contains(t.ElementId) &&
                            !string.IsNullOrWhiteSpace(t.GisLevelId) &&
                            string.Equals(t.GisLevelId, stripped, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (strippedMatches.Count == 1)
            {
                return strippedMatches[0];
            }
        }

        return null;
    }

    private static VerticalImportTargetLevel? FindByNormalizedName(
        VerticalCirculationLevel kl,
        IReadOnlyList<VerticalImportTargetLevel> targets,
        HashSet<long> claimed)
    {
        string kanizuKey = LevelKey.Build(kl.Name);
        string strippedId = StripBuildingPrefix(kl.LevelId);
        string idKey = LevelKey.Build(strippedId);

        List<VerticalImportTargetLevel> matches = new();
        foreach (VerticalImportTargetLevel target in targets)
        {
            if (claimed.Contains(target.ElementId))
            {
                continue;
            }

            string targetNameKey = LevelKey.Build(target.Name);
            string targetShortKey = string.IsNullOrWhiteSpace(target.ShortName)
                ? string.Empty
                : LevelKey.Build(target.ShortName);

            bool nameHit =
                (!string.Equals(kanizuKey, LevelKey.Unassigned, StringComparison.Ordinal) &&
                 (string.Equals(targetNameKey, kanizuKey, StringComparison.Ordinal) ||
                  string.Equals(targetShortKey, kanizuKey, StringComparison.Ordinal))) ||
                (!string.Equals(idKey, LevelKey.Unassigned, StringComparison.Ordinal) &&
                 (string.Equals(targetNameKey, idKey, StringComparison.Ordinal) ||
                  string.Equals(targetShortKey, idKey, StringComparison.Ordinal)));

            if (nameHit)
            {
                matches.Add(target);
            }
        }

        return matches.Count == 1 ? matches[0] : null;
    }

    private static VerticalImportTargetLevel? FindByUniqueOrdinal(
        VerticalCirculationLevel kl,
        IReadOnlyList<VerticalImportTargetLevel> targets,
        HashSet<long> claimed)
    {
        List<VerticalImportTargetLevel> matches = targets
            .Where(t => !claimed.Contains(t.ElementId) && t.Ordinal.HasValue && t.Ordinal.Value == kl.Ordinal)
            .ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static double EstimateZOffsetMeters(
        IReadOnlyList<VerticalCirculationLevel> kanizuLevels,
        VerticalImportTargetLevel?[] matched)
    {
        List<double> diffs = new();
        for (int i = 0; i < kanizuLevels.Count; i++)
        {
            if (matched[i] != null)
            {
                diffs.Add(matched[i]!.ElevationMeters - kanizuLevels[i].ZMeters);
            }
        }

        if (diffs.Count == 0)
        {
            return 0.0d;
        }

        diffs.Sort();
        return diffs[diffs.Count / 2];
    }

    internal static string StripBuildingPrefix(string levelId)
    {
        int colonIdx = levelId.LastIndexOf(':');
        string candidate = colonIdx >= 0 && colonIdx + 1 < levelId.Length
            ? levelId.Substring(colonIdx + 1)
            : levelId;
        int ordIdx = candidate.IndexOf("_ord", StringComparison.OrdinalIgnoreCase);
        if (ordIdx > 0 && int.TryParse(candidate.Substring(ordIdx + 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            candidate = candidate.Substring(0, ordIdx);
        }

        return candidate;
    }
}
