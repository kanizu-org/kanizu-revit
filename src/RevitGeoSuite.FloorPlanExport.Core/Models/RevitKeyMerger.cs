using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitGeoSuite.FloorPlanExport.Core.Models;

/// <summary>
/// Joins the same layer from several views into one, keeping <see cref="RevitKey"/> unique per
/// floor. When two views of one floor both show an element, the copy from the later view gets the
/// next free part number, and the renames are returned so that the detail lines of that view can
/// point their <c>parent_key</c> at their own copy of the stair. A renamed copy never takes a key
/// that a feature of any view carries, so it cannot take over that feature's GDB values.
/// </summary>
public sealed class RevitKeyMerger
{
    private readonly HashSet<string> _taken = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reserved = new(StringComparer.Ordinal);

    /// <summary>A merger that knows only the features appended so far.</summary>
    public RevitKeyMerger()
    {
    }

    /// <summary>
    /// A merger for <paramref name="sources"/>, the layers of every view it will append, whose
    /// keys a renamed copy must leave free.
    /// </summary>
    public RevitKeyMerger(IEnumerable<ExportLayer> sources)
    {
        if (sources is null)
        {
            throw new ArgumentNullException(nameof(sources));
        }

        foreach (IExportFeature feature in sources.SelectMany(source => source.Features))
        {
            string? key = RevitKey.ReadKey(feature);
            if (key != null)
            {
                _reserved.Add(RevitKey.Scoped(RevitKey.ReadScope(feature), key));
            }
        }
    }

    /// <summary>
    /// Adds the features of <paramref name="source"/> to <paramref name="target"/>. A
    /// <c>parent_key</c> named in <paramref name="parentRenames"/> (the renames of the parent
    /// layer from the same view) is rewritten to match. Returns this layer's renames, keyed by
    /// floor and old key.
    /// </summary>
    public IReadOnlyDictionary<string, string> Append(
        ExportLayer target,
        ExportLayer source,
        IReadOnlyDictionary<string, string>? parentRenames = null)
    {
        if (target is null)
        {
            throw new ArgumentNullException(nameof(target));
        }

        if (source is null)
        {
            throw new ArgumentNullException(nameof(source));
        }

        Dictionary<string, string> renames = new(StringComparer.Ordinal);
        foreach (IExportFeature original in source.Features)
        {
            IExportFeature feature = original;
            string scope = RevitKey.ReadScope(feature);

            if (parentRenames != null &&
                parentRenames.Count > 0 &&
                feature.Attributes.TryGetValue(RevitKey.ParentAttributeName, out object? parentValue) &&
                parentValue is string parentKey &&
                parentKey.Length > 0 &&
                parentRenames.TryGetValue(RevitKey.Scoped(scope, parentKey), out string? renamedParent))
            {
                feature = RevitKey.WithAttribute(feature, RevitKey.ParentAttributeName, renamedParent);
            }

            string? key = RevitKey.ReadKey(feature);
            if (key != null && !_taken.Add(RevitKey.Scoped(scope, key)))
            {
                _reserved.UnionWith(_taken);
                string next = RevitKey.NextFreeKey(key, scope, _reserved);
                _taken.Add(RevitKey.Scoped(scope, next));
                _reserved.Add(RevitKey.Scoped(scope, next));
                renames[RevitKey.Scoped(scope, key)] = next;
                feature = RevitKey.WithAttribute(feature, RevitKey.AttributeName, next);
            }

            target.AddFeature(feature);
        }

        return renames;
    }
}
