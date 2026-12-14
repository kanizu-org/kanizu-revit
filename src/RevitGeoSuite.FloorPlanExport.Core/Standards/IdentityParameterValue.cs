using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitGeoSuite.FloorPlanExport.Core.Standards;

public enum IdentityValueSource
{
    /// <summary>The parameter bound with the standard GUID holds the id.</summary>
    Standard,

    /// <summary>Another parameter of the same name holds it, such as a definition the model kept from an older version.</summary>
    Legacy,

    /// <summary>The element has the parameter, but no id yet.</summary>
    Empty,

    /// <summary>The element has no string parameter of that name.</summary>
    Missing,

    /// <summary>Several parameters of that name could be the id, and none is the standard one with a value.</summary>
    Ambiguous,
}

/// <summary>Where a new id may be written when the element has none.</summary>
public enum IdentityWriteTarget
{
    None,
    Standard,
    Legacy,
}

/// <summary>
/// The id an identity parameter (<c>id</c>, <c>level_id</c>) holds. Revit can bind several
/// parameters of one name to an element, and a by-name read takes any of them, so the parameter bound
/// with the standard GUID is read first. Another parameter of that name is taken only when no other
/// one disagrees, and an id that exists is never replaced by a new one.
/// </summary>
public sealed class IdentityParameterValue
{
    private IdentityParameterValue(string? value, IdentityValueSource source, IdentityWriteTarget writeTarget, string? problem, string? rewriteProblem = null)
    {
        Value = value;
        Source = source;
        WriteTarget = writeTarget;
        Problem = problem;
        RewriteProblem = rewriteProblem;
    }

    /// <summary>The trimmed id, or null when there is none or it is ambiguous.</summary>
    public string? Value { get; }

    public IdentityValueSource Source { get; }

    public IdentityWriteTarget WriteTarget { get; }

    /// <summary>Why no id can be read, for <see cref="IdentityValueSource.Ambiguous"/> and <see cref="IdentityValueSource.Missing"/>.</summary>
    public string? Problem { get; }

    /// <summary>
    /// Why a new id must not be written over the one held, or null when it may. Several parameters of
    /// the name that hold the same id read as that id, but a new id written into one of them would
    /// leave them disagreeing, and the element's id could no longer be read.
    /// </summary>
    public string? RewriteProblem { get; }

    /// <param name="parameterName">The parameter's name, for messages.</param>
    /// <param name="hasStandard">The element has the parameter bound with the standard GUID as a string.</param>
    /// <param name="standardValue">That parameter's value.</param>
    /// <param name="sameNameValues">The values of the element's other string parameters of the same name.</param>
    public static IdentityParameterValue Choose(
        string parameterName,
        bool hasStandard,
        string? standardValue,
        IReadOnlyCollection<string?> sameNameValues)
    {
        if (hasStandard && !string.IsNullOrWhiteSpace(standardValue))
        {
            return new IdentityParameterValue(standardValue!.Trim(), IdentityValueSource.Standard, IdentityWriteTarget.None, null);
        }

        sameNameValues ??= Array.Empty<string?>();
        List<string> held = sameNameValues
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (held.Count == 1)
        {
            int holders = sameNameValues.Count(value => !string.IsNullOrWhiteSpace(value));
            string? rewriteProblem = holders > 1
                ? $"{holders} parameters named '{parameterName}' hold this id, and none is the Kanizu standard parameter, so a new id written into one would leave them disagreeing"
                : null;
            return new IdentityParameterValue(held[0], IdentityValueSource.Legacy, IdentityWriteTarget.None, null, rewriteProblem);
        }

        if (held.Count > 1)
        {
            return new IdentityParameterValue(
                null,
                IdentityValueSource.Ambiguous,
                IdentityWriteTarget.None,
                $"{sameNameValues.Count} parameters named '{parameterName}' hold different ids ({string.Join(", ", held)}), and none is the Kanizu standard parameter");
        }

        if (hasStandard)
        {
            return new IdentityParameterValue(null, IdentityValueSource.Empty, IdentityWriteTarget.Standard, null);
        }

        return sameNameValues.Count switch
        {
            0 => new IdentityParameterValue(null, IdentityValueSource.Missing, IdentityWriteTarget.None, $"there is no {parameterName} parameter"),
            1 => new IdentityParameterValue(null, IdentityValueSource.Empty, IdentityWriteTarget.Legacy, null),
            _ => new IdentityParameterValue(
                null,
                IdentityValueSource.Ambiguous,
                IdentityWriteTarget.None,
                $"{sameNameValues.Count} parameters named '{parameterName}' are empty, and none is the Kanizu standard parameter, so it is not known which to write"),
        };
    }
}

/// <summary>
/// A package Kanizu takes as authoritative names each floor by the level's saved <c>level_id</c>. An
/// id made up for one export changes when the file moves and would read as a new floor in Kanizu, so
/// such a Send is refused before anything is written.
/// </summary>
public static class LevelIdentity
{
    /// <summary>What stops this level's id from being saved, or null when it is saved.</summary>
    public static string? Problem(string levelName, long elementId, IdentityParameterValue value)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        string level = $"Level '{levelName}' (element {elementId})";
        return value.Source switch
        {
            IdentityValueSource.Standard or IdentityValueSource.Legacy => null,
            IdentityValueSource.Missing =>
                $"{level} has no level_id parameter. Bind the Kanizu GIS parameters (Prepare Template) and send again.",
            IdentityValueSource.Ambiguous =>
                $"{level}: {value.Problem}. Remove the parameter that is not Kanizu's, or clear the wrong id, and send again.",
            _ =>
                $"{level} has an empty level_id that could not be saved. Make sure the parameter is editable and the level is not borrowed by another user, then send again.",
        };
    }

    /// <exception cref="InvalidOperationException">At least one problem is given.</exception>
    public static void ThrowIfAny(IEnumerable<string?> problems)
    {
        List<string> found = (problems ?? Array.Empty<string?>()).Where(problem => !string.IsNullOrEmpty(problem)).Select(problem => problem!).ToList();
        if (found.Count > 0)
        {
            throw new InvalidOperationException(
                "Send needs every exported level to keep a saved level_id, so Kanizu knows its floors on every Send. " +
                string.Join(" ", found));
        }
    }
}
