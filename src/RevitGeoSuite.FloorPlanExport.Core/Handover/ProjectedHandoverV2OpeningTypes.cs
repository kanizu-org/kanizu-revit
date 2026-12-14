using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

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
/// The door type a hosted v2 opening uses: an existing type at <see cref="ReuseIndex"/>, or a new type named
/// <see cref="DuplicateName"/> duplicated from the type at <see cref="DuplicateFromIndex"/>. <see cref="Error"/> is
/// set when no type can build the opening without changing a type other elements may share.
/// </summary>
public sealed class OpeningTypeChoice
{
    private OpeningTypeChoice(int? reuseIndex, int? duplicateFromIndex, string? duplicateName, string? error)
    {
        ReuseIndex = reuseIndex;
        DuplicateFromIndex = duplicateFromIndex;
        DuplicateName = duplicateName;
        Error = error;
    }

    public int? ReuseIndex { get; }

    public int? DuplicateFromIndex { get; }

    public string? DuplicateName { get; }

    public string? Error { get; }

    internal static OpeningTypeChoice Reuse(int index) => new(index, null, null, null);

    internal static OpeningTypeChoice Duplicate(int fromIndex, string name) => new(null, fromIndex, name, null);

    internal static OpeningTypeChoice Fail(string error) => new(null, null, null, error);
}

/// <summary>
/// Door type rules for hosted v2 openings. Starter Kit doors declare <c>Width</c> and <c>Height</c> as type
/// parameters, so an instance cannot resize them. The executor places a type whose declared size already matches,
/// or a new <c>KNZ_{W}x{H}</c> type, and never edits an existing type. A type that leaves a dimension undeclared
/// may carry it as an instance parameter; the executor verifies the placed size through <see cref="SizeMatches"/>.
/// </summary>
public static class ProjectedHandoverV2OpeningTypes
{
    public static string VariantTypeName(double widthMeters, double heightMeters) =>
        string.Format(
            CultureInfo.InvariantCulture,
            "KNZ_{0}x{1}",
            (int)Math.Round(widthMeters * 1000.0d, MidpointRounding.AwayFromZero),
            (int)Math.Round(heightMeters * 1000.0d, MidpointRounding.AwayFromZero));

    public static OpeningTypeChoice Choose(
        IReadOnlyList<OpeningTypeDimensions> types,
        double widthMeters,
        double heightMeters)
    {
        if (types.Count == 0)
        {
            return OpeningTypeChoice.Fail("The door family has no types.");
        }

        double widthFeet = widthMeters * ProjectedHandoverTransform.MetersToFeet;
        double heightFeet = heightMeters * ProjectedHandoverTransform.MetersToFeet;
        bool Fits(double? declared, double requested) => !declared.HasValue || Matches(declared.Value, requested);

        // Prefer a type that declares both dimensions at the requested size.
        int exact = IndexOf(types, t => t.WidthFeet.HasValue && t.HeightFeet.HasValue && Fits(t.WidthFeet, widthFeet) && Fits(t.HeightFeet, heightFeet));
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
            return OpeningTypeChoice.Fail(
                $"Door type '{name}' already exists with a different size; Kanizu does not change existing types.");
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
