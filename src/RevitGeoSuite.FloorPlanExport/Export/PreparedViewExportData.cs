using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using RevitGeoSuite.FloorPlanExport.Core.Geometry;
using RevitGeoSuite.FloorPlanExport.Core.Models;

namespace RevitGeoSuite.FloorPlanExport.Export;

public sealed class PreparedViewExportData
{
    public PreparedViewExportData(
        ViewPlan view,
        Level level,
        string levelId,
        int levelOrdinal,
        ExportLayer? unitLayer,
        ExportLayer? detailLayer,
        ExportLayer? openingLayer,
        ExportLayer? levelLayer,
        ExportLayer? fixtureLayer,
        GeometryRepairResult geometryRepair,
        IReadOnlyList<string> warnings)
    {
        View = view ?? throw new ArgumentNullException(nameof(view));
        Level = level ?? throw new ArgumentNullException(nameof(level));
        ViewId = view.Id.Value;
        ViewName = view.Name ?? string.Empty;
        LevelElementId = level.Id.Value;
        LevelName = level.Name ?? string.Empty;
        LevelId = levelId ?? throw new ArgumentNullException(nameof(levelId));
        LevelOrdinal = levelOrdinal;
        UnitLayer = unitLayer;
        DetailLayer = detailLayer;
        OpeningLayer = openingLayer;
        LevelLayer = levelLayer;
        FixtureLayer = fixtureLayer;
        GeometryRepair = geometryRepair ?? throw new ArgumentNullException(nameof(geometryRepair));
        Warnings = warnings ?? throw new ArgumentNullException(nameof(warnings));
    }

    public ViewPlan View { get; }

    public Level Level { get; }

    /// <summary>Detached view element id snapshotted on the Revit UI thread for safe off-thread export steps.</summary>
    public long ViewId { get; }

    /// <summary>Detached view name snapshotted on the Revit UI thread for safe off-thread export steps.</summary>
    public string ViewName { get; }

    /// <summary>Detached level element id snapshotted on the Revit UI thread for safe off-thread export steps.</summary>
    public long LevelElementId { get; }

    /// <summary>Detached level name snapshotted on the Revit UI thread for safe off-thread export steps.</summary>
    public string LevelName { get; }

    public string LevelId { get; }

    public int LevelOrdinal { get; }

    public ExportLayer? UnitLayer { get; }

    public ExportLayer? DetailLayer { get; }

    public ExportLayer? OpeningLayer { get; }

    public ExportLayer? LevelLayer { get; }

    public ExportLayer? FixtureLayer { get; }

    public GeometryRepairResult GeometryRepair { get; }

    public IReadOnlyList<string> Warnings { get; }
}
