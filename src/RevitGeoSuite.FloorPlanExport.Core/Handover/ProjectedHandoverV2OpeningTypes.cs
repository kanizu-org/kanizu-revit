using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;

namespace RevitGeoSuite.FloorPlanExport.Core.Handover;

/// <summary>Width and height a door type declares as type parameters, in feet; null when the type does not declare one.</summary>
public readonly struct OpeningTypeDimensions
{
    public OpeningTypeDimensions(string name, double? widthFeet, double? heightFeet)
    {
        Name = name ?? string.Empty;
        WidthFeet = widthFeet;
        HeightFeet = heightFeet;
    }

    public string Name { get; }

    public double? WidthFeet { get; }

    public double? HeightFeet { get; }
}

/// <summary>
/// The size a door family's body is built at whatever its type parameters say, in feet. A dimension is null when
/// the size is unknown, so no requested size matches it.
/// </summary>
public readonly struct FixedOpeningBody
{
    public FixedOpeningBody(double? widthFeet, double? heightFeet)
    {
        WidthFeet = widthFeet;
        HeightFeet = heightFeet;
    }

    public double? WidthFeet { get; }

    public double? HeightFeet { get; }
}

/// <summary>
/// How a hosted v2 opening is built: as a family instance of the existing type at <see cref="ReuseIndex"/>, of a new
/// type named <see cref="DuplicateName"/> duplicated from the type at <see cref="DuplicateFromIndex"/>, or, when
/// <see cref="CutReason"/> is set, as a plain wall cut because no type of the family builds the requested size.
/// </summary>
public sealed class OpeningTypeChoice
{
    private OpeningTypeChoice(int? reuseIndex, int? duplicateFromIndex, string? duplicateName, string? cutReason)
    {
        ReuseIndex = reuseIndex;
        DuplicateFromIndex = duplicateFromIndex;
        DuplicateName = duplicateName;
        CutReason = cutReason;
    }

    public int? ReuseIndex { get; }

    public int? DuplicateFromIndex { get; }

    public string? DuplicateName { get; }

    public string? CutReason { get; }

    internal static OpeningTypeChoice Reuse(int index) => new(index, null, null, null);

    internal static OpeningTypeChoice Duplicate(int fromIndex, string name) => new(null, fromIndex, name, null);

    internal static OpeningTypeChoice Cut(string reason) => new(null, null, null, reason);
}

/// <summary>
/// Door type rules for hosted v2 openings. Starter Kit door families build their jambs, leaves and frames at the
/// kit's default size, whatever their <c>Width</c> and <c>Height</c> say, so only a kit type at that size is a
/// genuine match; any other size is cut. Other families are treated as parametric: the executor places a type whose
/// declared size already matches, or a new <c>KNZ_{W}x{H}</c> type, never edits an existing type, and verifies the
/// placed size through <see cref="SizeMatches"/>.
/// </summary>
public static class ProjectedHandoverV2OpeningTypes
{
    private const string StarterKitOpeningPrefix = "KNZ_OPEN_";

    private static readonly Lazy<IReadOnlyList<FamilyGeometrySpec>> StarterKitDoorFamilies = new(() =>
        StarterKitSpecLoader.LoadEmbedded().Spec?.Families
            .Where(f => string.Equals(f.SeedKind, FamilyGeometrySpec.SeedWallHostedDoor, StringComparison.Ordinal))
            .ToList()
        ?? new List<FamilyGeometrySpec>());

    public static string VariantTypeName(double widthMeters, double heightMeters) =>
        string.Format(
            CultureInfo.InvariantCulture,
            "KNZ_{0}x{1}",
            (int)Math.Round(widthMeters * 1000.0d, MidpointRounding.AwayFromZero),
            (int)Math.Round(heightMeters * 1000.0d, MidpointRounding.AwayFromZero));

    /// <summary>
    /// The fixed body of a Starter Kit door family, or null for a family outside the kit. A <c>KNZ_OPEN_*</c>
    /// family the embedded kit does not describe has a body of unknown size.
    /// </summary>
    public static FixedOpeningBody? StarterKitBody(string? familyName)
    {
        if (string.IsNullOrWhiteSpace(familyName))
        {
            return null;
        }

        FamilyGeometrySpec? spec = StarterKitDoorFamilies.Value.FirstOrDefault(f =>
            string.Equals(f.FamilyName, familyName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(f.Id, familyName, StringComparison.OrdinalIgnoreCase));
        if (spec is not null)
        {
            return new FixedOpeningBody(
                spec.DefaultDimensionsMm.WidthMm / 1000.0d * ProjectedHandoverTransform.MetersToFeet,
                spec.DefaultDimensionsMm.HeightMm / 1000.0d * ProjectedHandoverTransform.MetersToFeet);
        }

        return familyName!.StartsWith(StarterKitOpeningPrefix, StringComparison.OrdinalIgnoreCase)
            ? new FixedOpeningBody(null, null)
            : null;
    }

    public static OpeningTypeChoice Choose(
        IReadOnlyList<OpeningTypeDimensions> types,
        double widthMeters,
        double heightMeters,
        FixedOpeningBody? fixedBody)
    {
        if (types.Count == 0)
        {
            return OpeningTypeChoice.Cut("the door family has no types");
        }

        double widthFeet = widthMeters * ProjectedHandoverTransform.MetersToFeet;
        double heightFeet = heightMeters * ProjectedHandoverTransform.MetersToFeet;
        bool Declares(OpeningTypeDimensions t) =>
            t.WidthFeet.HasValue && t.HeightFeet.HasValue && Matches(t.WidthFeet.Value, widthFeet) && Matches(t.HeightFeet.Value, heightFeet);

        if (fixedBody is FixedOpeningBody body)
        {
            if (!body.WidthFeet.HasValue || !body.HeightFeet.HasValue ||
                !Matches(body.WidthFeet.Value, widthFeet) || !Matches(body.HeightFeet.Value, heightFeet))
            {
                return OpeningTypeChoice.Cut(string.Format(
                    CultureInfo.InvariantCulture,
                    "the Starter Kit family builds a fixed {0} x {1} m door body, not the requested {2:0.###} x {3:0.###} m",
                    FormatMeters(body.WidthFeet),
                    FormatMeters(body.HeightFeet),
                    widthMeters,
                    heightMeters));
            }

            int kitType = IndexOf(types, Declares);
            return kitType >= 0
                ? OpeningTypeChoice.Reuse(kitType)
                : OpeningTypeChoice.Cut("no type of the Starter Kit family declares its own body size");
        }

        bool Fits(double? declared, double requested) => !declared.HasValue || Matches(declared.Value, requested);

        // Prefer a type that declares both dimensions at the requested size.
        int exact = IndexOf(types, Declares);
        if (exact >= 0)
        {
            return OpeningTypeChoice.Reuse(exact);
        }

        int open = IndexOf(types, t => Fits(t.WidthFeet, widthFeet) && Fits(t.HeightFeet, heightFeet));
        if (open >= 0)
        {
            return OpeningTypeChoice.Reuse(open);
        }

        string name = VariantTypeName(widthMeters, heightMeters);
        if (types.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return OpeningTypeChoice.Cut(
                $"door type '{name}' already exists with a different size and Kanizu does not change existing types");
        }

        return OpeningTypeChoice.Duplicate(0, name);
    }

    /// <summary>True when the placed opening reports the requested width and height.</summary>
    public static bool SizeMatches(double? widthFeet, double? heightFeet, double widthMeters, double heightMeters) =>
        widthFeet.HasValue && heightFeet.HasValue &&
        Matches(widthFeet.Value, widthMeters * ProjectedHandoverTransform.MetersToFeet) &&
        Matches(heightFeet.Value, heightMeters * ProjectedHandoverTransform.MetersToFeet);

    private static bool Matches(double actualFeet, double requestedFeet) =>
        Math.Abs(actualFeet - requestedFeet) <= ProjectedHandoverV2Placement.TypeDimensionToleranceFeet;

    private static string FormatMeters(double? feet) =>
        feet.HasValue
            ? (feet.Value / ProjectedHandoverTransform.MetersToFeet).ToString("0.###", CultureInfo.InvariantCulture)
            : "unknown";

    private static int IndexOf(IReadOnlyList<OpeningTypeDimensions> types, Func<OpeningTypeDimensions, bool> predicate)
    {
        for (int i = 0; i < types.Count; i++)
        {
            if (predicate(types[i]))
            {
                return i;
            }
        }

        return -1;
    }
}
