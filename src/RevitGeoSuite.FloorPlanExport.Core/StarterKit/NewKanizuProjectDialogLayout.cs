using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitGeoSuite.FloorPlanExport.Core.StarterKit;

/// <summary>
/// Pure-C# window dimension calculation for <c>NewKanizuProjectDialog</c> and
/// <c>NewKanizuProjectResultDialog</c>. Fits the full default form without scrolling on a standard
/// 1080p desktop at 100% DPI while clamping <see cref="MaxHeight"/> and <see cref="Height"/> to
/// a safe ratio of the active work area across 125%-150% Windows DPI scaling and smaller displays.
/// </summary>
public sealed class NewKanizuProjectDialogMetrics
{
    public const double PreferredWidth = 660;
    public const double PreferredHeight = 820;
    public const double PreferredMinWidth = 560;
    public const double PreferredMinHeight = 480;
    public const double MaxWorkAreaHeightRatio = 0.9;
    public const double MaxWorkAreaWidthRatio = 0.95;

    public const double PreferredResultWidth = 640;
    public const double PreferredResultHeight = 540;
    public const double PreferredResultHeightWithWarnings = 640;
    public const double PreferredResultMinWidth = 520;
    public const double PreferredResultMinHeight = 380;
    public const double MaxResultWorkAreaHeightRatio = 0.85;

    public NewKanizuProjectDialogMetrics(
        double width,
        double height,
        double minWidth,
        double minHeight,
        double maxWidth,
        double maxHeight)
    {
        Width = width;
        Height = height;
        MinWidth = minWidth;
        MinHeight = minHeight;
        MaxWidth = maxWidth;
        MaxHeight = maxHeight;
    }

    public double Width { get; }

    public double Height { get; }

    public double MinWidth { get; }

    public double MinHeight { get; }

    public double MaxWidth { get; }

    public double MaxHeight { get; }

    /// <summary>
    /// Computes clamped WPF DIP dimensions for the New Kanizu Project input dialog from
    /// <c>SystemParameters.WorkArea</c> dimensions.
    /// Guarantees <c>MinHeight &lt;= Height &lt;= MaxHeight</c> and <c>MinWidth &lt;= Width &lt;= MaxWidth</c>.
    /// </summary>
    public static NewKanizuProjectDialogMetrics ComputeForWorkArea(double workAreaWidth, double workAreaHeight) =>
        ComputeClamped(
            workAreaWidth,
            workAreaHeight,
            PreferredWidth,
            PreferredHeight,
            PreferredMinWidth,
            PreferredMinHeight,
            MaxWorkAreaWidthRatio,
            MaxWorkAreaHeightRatio);

    /// <summary>
    /// Computes clamped WPF DIP dimensions for the New Kanizu Project completion result dialog,
    /// clamping <see cref="MaxHeight"/> to <c>workAreaHeight * 0.85</c>.
    /// </summary>
    public static NewKanizuProjectDialogMetrics ComputeResultDialogForWorkArea(
        double workAreaWidth,
        double workAreaHeight,
        bool hasWarnings = false) =>
        ComputeClamped(
            workAreaWidth,
            workAreaHeight,
            PreferredResultWidth,
            hasWarnings ? PreferredResultHeightWithWarnings : PreferredResultHeight,
            PreferredResultMinWidth,
            PreferredResultMinHeight,
            MaxWorkAreaWidthRatio,
            MaxResultWorkAreaHeightRatio);

    private static NewKanizuProjectDialogMetrics ComputeClamped(
        double workAreaWidth,
        double workAreaHeight,
        double preferredWidth,
        double preferredHeight,
        double preferredMinWidth,
        double preferredMinHeight,
        double maxWidthRatio,
        double maxHeightRatio)
    {
        bool hasValidHeight = !double.IsNaN(workAreaHeight) && !double.IsInfinity(workAreaHeight) && workAreaHeight > 0;
        bool hasValidWidth = !double.IsNaN(workAreaWidth) && !double.IsInfinity(workAreaWidth) && workAreaWidth > 0;

        double maxHeight = hasValidHeight
            ? Math.Floor(workAreaHeight * maxHeightRatio)
            : preferredHeight;
        if (maxHeight <= 0)
        {
            maxHeight = preferredHeight;
        }

        double minHeight = Math.Min(preferredMinHeight, maxHeight);
        double height = Math.Max(minHeight, Math.Min(preferredHeight, maxHeight));

        double maxWidth = hasValidWidth
            ? Math.Floor(workAreaWidth * maxWidthRatio)
            : double.PositiveInfinity;
        if (maxWidth <= 0)
        {
            maxWidth = double.PositiveInfinity;
        }

        double minWidth = double.IsPositiveInfinity(maxWidth)
            ? preferredMinWidth
            : Math.Min(preferredMinWidth, maxWidth);
        double width = double.IsPositiveInfinity(maxWidth)
            ? preferredWidth
            : Math.Max(minWidth, Math.Min(preferredWidth, maxWidth));

        return new NewKanizuProjectDialogMetrics(
            width: width,
            height: height,
            minWidth: minWidth,
            minHeight: minHeight,
            maxWidth: maxWidth,
            maxHeight: maxHeight);
    }
}

/// <summary>Pure-C# level row rendered inside <c>NewKanizuProjectResultDialog</c>.</summary>
public sealed class NewKanizuProjectResultLevelSummary
{
    public NewKanizuProjectResultLevelSummary(
        string levelName,
        int ordinal,
        double elevationMeters,
        string levelId)
    {
        LevelName = levelName ?? string.Empty;
        Ordinal = ordinal;
        ElevationMeters = elevationMeters;
        LevelId = levelId ?? string.Empty;
    }

    public string LevelName { get; }

    public int Ordinal { get; }

    public double ElevationMeters { get; }

    public string LevelId { get; }
}

/// <summary>Pure-C# completion summary model rendered by <c>NewKanizuProjectResultDialog</c>.</summary>
public sealed class NewKanizuProjectResultSummary
{
    public NewKanizuProjectResultSummary(
        string modelId,
        string modelRole,
        string kitVersion,
        int gisStandardVersion,
        bool postInitReady,
        IReadOnlyList<NewKanizuProjectResultLevelSummary> levels,
        IReadOnlyList<string> createdWorksets,
        IReadOnlyList<string> createdViews,
        IReadOnlyList<string> warnings,
        string? templateSeedSummary = null)
    {
        ModelId = modelId ?? string.Empty;
        ModelRole = string.IsNullOrWhiteSpace(modelRole) ? "authoring" : modelRole;
        KitVersion = kitVersion ?? string.Empty;
        GisStandardVersion = gisStandardVersion;
        PostInitReady = postInitReady;
        Levels = Array.AsReadOnly((levels ?? Array.Empty<NewKanizuProjectResultLevelSummary>()).ToArray());
        CreatedWorksets = Array.AsReadOnly((createdWorksets ?? Array.Empty<string>()).ToArray());
        CreatedViews = Array.AsReadOnly((createdViews ?? Array.Empty<string>()).ToArray());
        Warnings = Array.AsReadOnly((warnings ?? Array.Empty<string>()).ToArray());
        TemplateSeedSummary = string.IsNullOrWhiteSpace(templateSeedSummary) ? null : templateSeedSummary!.Trim();
    }

    public string ModelId { get; }

    public string ModelRole { get; }

    public string KitVersion { get; }

    public int GisStandardVersion { get; }

    public bool PostInitReady { get; }

    public IReadOnlyList<NewKanizuProjectResultLevelSummary> Levels { get; }

    public IReadOnlyList<string> CreatedWorksets { get; }

    public IReadOnlyList<string> CreatedViews { get; }

    public IReadOnlyList<string> Warnings { get; }

    public string? TemplateSeedSummary { get; }
}
