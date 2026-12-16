using System;
using System.Collections.Generic;
using RevitGeoSuite.FloorPlanExport.Core.Models;

namespace RevitGeoSuite.FloorPlanExport.Core.GisTools;

/// <summary>
/// Numbers the pieces of each floor across the views of one export. Two overlapping views of one
/// level both show the same pieces, and the previous export kept each view's copies under their
/// own part numbers. A view takes only the numbers earlier views of this export left, so its
/// copies keep their own numbers and never take another piece's.
/// </summary>
public sealed class FloorPartNumbering
{
    private readonly FloorPartHistory _history;
    private readonly Dictionary<string, HashSet<int>> _claimed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int[]> _currentView = new(StringComparer.Ordinal);

    internal FloorPartNumbering(FloorPartHistory history)
    {
        _history = history;
    }

    /// <summary>
    /// Starts numbering the next view. Within one view a floor is numbered once, however often its
    /// pieces are asked for.
    /// </summary>
    public void BeginView() => _currentView.Clear();

    /// <summary>
    /// The part number of each of <paramref name="pieces"/>, the pieces of one floor on one level
    /// that the current view shows.
    /// </summary>
    public IReadOnlyList<int> Number(string? levelId, string? modelKey, string? uniqueId, IReadOnlyList<Polygon2D> pieces)
    {
        if (pieces is null)
        {
            throw new ArgumentNullException(nameof(pieces));
        }

        string? floor = FloorPartHistory.FloorKey(levelId, modelKey, uniqueId);
        if (floor is null)
        {
            return _history.Number(null, pieces, Array.Empty<int>());
        }

        if (_currentView.TryGetValue(floor, out int[]? parts) && parts.Length == pieces.Count)
        {
            return parts;
        }

        if (!_claimed.TryGetValue(floor, out HashSet<int>? claimed))
        {
            claimed = new HashSet<int>();
            _claimed.Add(floor, claimed);
        }

        parts = _history.Number(floor, pieces, claimed);
        claimed.UnionWith(parts);
        _currentView[floor] = parts;
        return parts;
    }
}
