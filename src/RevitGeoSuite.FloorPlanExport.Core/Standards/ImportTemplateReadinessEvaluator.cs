using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;

namespace RevitGeoSuite.FloorPlanExport.Core.Standards;

/// <summary>Overall pre-flight template readiness status for GIS/GDB import into the active model.</summary>
public enum ImportTemplateReadinessStatus
{
    Ready,
    NeedsAttention,
    NotPrepared,
}

/// <summary>One missing or attention-needed template prerequisite surfaced before GIS/GDB import.</summary>
public sealed class ImportTemplateReadinessItem
{
    public ImportTemplateReadinessItem(
        string id,
        string label,
        string detail,
        ReadinessCheckStatus severity,
        bool fixableByPrepare)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Label = label ?? throw new ArgumentNullException(nameof(label));
        Detail = detail ?? string.Empty;
        Severity = severity;
        FixableByPrepare = fixableByPrepare;
    }

    public string Id { get; }

    public string Label { get; }

    public string Detail { get; }

    public ReadinessCheckStatus Severity { get; }

    public bool FixableByPrepare { get; }
}

/// <summary>Compact pre-flight summary derived from <see cref="ProjectReadinessReport"/> and <see cref="ReadinessCheckSnapshot"/>.</summary>
public sealed class ImportTemplateReadinessSummary
{
    public ImportTemplateReadinessSummary(
        string documentKey,
        string documentTitle,
        ImportTemplateReadinessStatus status,
        bool canPrepareTemplate,
        bool isReadOnly,
        bool hasGisAreaScheme,
        bool missingGisAreaScheme,
        int prepareStepCount,
        IReadOnlyList<ImportTemplateReadinessItem> missingItems)
    {
        DocumentKey = documentKey ?? string.Empty;
        DocumentTitle = documentTitle ?? string.Empty;
        Status = status;
        CanPrepareTemplate = canPrepareTemplate;
        IsReadOnly = isReadOnly;
        HasGisAreaScheme = hasGisAreaScheme;
        MissingGisAreaScheme = missingGisAreaScheme;
        PrepareStepCount = Math.Max(0, prepareStepCount);
        MissingItems = missingItems ?? Array.Empty<ImportTemplateReadinessItem>();
    }

    public string DocumentKey { get; }

    public string DocumentTitle { get; }

    public ImportTemplateReadinessStatus Status { get; }

    public bool IsReady => Status == ImportTemplateReadinessStatus.Ready;

    public bool CanPrepareTemplate { get; }

    public bool IsReadOnly { get; }

    public bool HasGisAreaScheme { get; }

    public bool MissingGisAreaScheme { get; }

    public int PrepareStepCount { get; }

    public IReadOnlyList<ImportTemplateReadinessItem> MissingItems { get; }

    public static string StatusToken(ImportTemplateReadinessStatus status) => status switch
    {
        ImportTemplateReadinessStatus.Ready => "ready",
        ImportTemplateReadinessStatus.NeedsAttention => "needs_attention",
        _ => "not_prepared",
    };
}

/// <summary>
/// Derives the compact pre-flight template readiness summary used by the Import route directly from
/// <see cref="ProjectReadinessEvaluator"/>'s evaluated <see cref="ProjectReadinessReport"/> so
/// readiness rules stay in one place.
/// </summary>
public static class ImportTemplateReadinessEvaluator
{
    public const string ItemStandardVersion = "standard-version";
    public const string ItemSharedParameters = "shared-parameters";
    public const string ItemGisMaterials = "gis-materials";
    public const string ItemStandardFloorTypes = "standard-floor-types";
    public const string ItemExportViewTemplate = "view-template-export-plan";
    public const string ItemQaSchedules = "qa-schedules";
    public const string ItemModelId = "model-id";
    public const string ItemGisAreaScheme = "gis-area-scheme";

    private static readonly string[] QaScheduleItemIds = TemplateStandardDefinitions.QaSchedules
        .Select(schedule => schedule.Id)
        .ToArray();

    public static ImportTemplateReadinessSummary Summarize(
        ReadinessCheckSnapshot snapshot,
        ProjectReadinessReport report,
        string documentKey,
        bool isReadOnly = false)
    {
        if (snapshot is null)
        {
            throw new ArgumentNullException(nameof(snapshot));
        }

        if (report is null)
        {
            throw new ArgumentNullException(nameof(report));
        }

        Dictionary<string, ReadinessCheckItem> byId = report.Groups
            .SelectMany(group => group.Items)
            .GroupBy(item => item.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        List<ImportTemplateReadinessItem> missingItems = new();
        bool hasCoreTemplateFailure = false;

        void AddFromReport(string reportItemId, string summaryId, string label, bool coreTemplateItem)
        {
            if (!byId.TryGetValue(reportItemId, out ReadinessCheckItem? item))
            {
                return;
            }

            if (item.Status != ReadinessCheckStatus.Fail && item.Status != ReadinessCheckStatus.Warn)
            {
                return;
            }

            bool fixable = item.Action == ReadinessActionKind.PrepareTemplate
                || item.Action == ReadinessActionKind.SetupModel;
            ReadinessCheckStatus severity = coreTemplateItem ? item.Status : ReadinessCheckStatus.Warn;

            if (coreTemplateItem && item.Status == ReadinessCheckStatus.Fail)
            {
                hasCoreTemplateFailure = true;
            }

            missingItems.Add(new ImportTemplateReadinessItem(
                summaryId,
                label,
                item.Detail,
                severity,
                fixable));
        }

        AddFromReport("standard-version", ItemStandardVersion, "Kanizu GIS standard version", coreTemplateItem: true);
        AddFromReport("shared-parameters", ItemSharedParameters, "Shared parameters", coreTemplateItem: true);
        AddFromReport("gis-materials", ItemGisMaterials, "GIS materials", coreTemplateItem: true);
        AddFromReport("standard-floor-types", ItemStandardFloorTypes, "Standard floor types", coreTemplateItem: true);
        AddFromReport("view-template-export-plan", ItemExportViewTemplate, "GIS Export view template", coreTemplateItem: true);

        List<ReadinessCheckItem> pendingSchedules = QaScheduleItemIds
            .Select(id => byId.TryGetValue(id, out ReadinessCheckItem? item) ? item : null)
            .Where(item => item is not null && (item.Status == ReadinessCheckStatus.Fail || item.Status == ReadinessCheckStatus.Warn))
            .Select(item => item!)
            .ToList();

        if (pendingSchedules.Count > 0)
        {
            bool anyFail = pendingSchedules.Any(item => item.Status == ReadinessCheckStatus.Fail);
            if (anyFail)
            {
                hasCoreTemplateFailure = true;
            }

            bool anyFixable = pendingSchedules.Any(item => item.Action == ReadinessActionKind.PrepareTemplate);
            string names = string.Join(", ", pendingSchedules.Select(item => item.Title));
            string detail = string.Format(
                CultureInfo.InvariantCulture,
                "{0} QA schedule(s) missing or incomplete ({1}).",
                pendingSchedules.Count,
                names);

            missingItems.Add(new ImportTemplateReadinessItem(
                ItemQaSchedules,
                "Kanizu QA schedules",
                detail,
                anyFail ? ReadinessCheckStatus.Fail : ReadinessCheckStatus.Warn,
                anyFixable));
        }

        AddFromReport("model-ids", ItemModelId, "Model ID", coreTemplateItem: false);

        bool missingGisAreaScheme = snapshot.HasGisAreaScheme == false;
        bool hasGisAreaScheme = snapshot.HasGisAreaScheme != false;
        if (missingGisAreaScheme)
        {
            missingItems.Add(new ImportTemplateReadinessItem(
                ItemGisAreaScheme,
                $"AreaScheme '{TemplateAreaColorSchemePlan.DefaultAreaSchemeName}'",
                $"AreaScheme '{TemplateAreaColorSchemePlan.DefaultAreaSchemeName}' is missing. Prepare Template cannot create an AreaScheme in-place; start from a Kanizu Starter Kit (.rte) if you need GIS Area plans.",
                ReadinessCheckStatus.Warn,
                fixableByPrepare: false));
        }

        ImportTemplateReadinessStatus status = hasCoreTemplateFailure
            ? ImportTemplateReadinessStatus.NotPrepared
            : missingItems.Count > 0
                ? ImportTemplateReadinessStatus.NeedsAttention
                : ImportTemplateReadinessStatus.Ready;

        bool canPrepareTemplate = !isReadOnly && report.CanPrepareTemplate && missingItems.Any(item => item.FixableByPrepare);
        int prepareStepCount = canPrepareTemplate
            ? (report.CanSetupModel ? 1 : 0) + TemplateStandardPlanner.Describe(report.TemplatePlan).Count
            : 0;

        return new ImportTemplateReadinessSummary(
            documentKey: documentKey,
            documentTitle: snapshot.DocumentTitle,
            status: status,
            canPrepareTemplate: canPrepareTemplate,
            isReadOnly: isReadOnly,
            hasGisAreaScheme: hasGisAreaScheme,
            missingGisAreaScheme: missingGisAreaScheme,
            prepareStepCount: prepareStepCount,
            missingItems: missingItems);
    }
}
