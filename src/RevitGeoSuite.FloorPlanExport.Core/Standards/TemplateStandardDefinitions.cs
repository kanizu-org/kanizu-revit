using System;
using System.Collections.Generic;
using System.Linq;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;

namespace RevitGeoSuite.FloorPlanExport.Core.Standards;

/// <summary>
/// One schedule filter rule: a rule a standard Kanizu QA schedule requires, or a rule read from a Revit
/// schedule. A rule read from Revit names its shared parameter by GUID; a rule on any other field
/// (such as the built-in Level) is <see cref="IsSharedParameter"/> false and never matches a required rule.
/// </summary>
public sealed class QaScheduleFilterRule
{
    public QaScheduleFilterRule(string parameter, string @operator, string value = "", Guid? sharedParameterGuid = null)
        : this(parameter, @operator, value, sharedParameterGuid, isSharedParameter: true)
    {
    }

    private QaScheduleFilterRule(string parameter, string @operator, string value, Guid? sharedParameterGuid, bool isSharedParameter)
    {
        Parameter = parameter ?? throw new ArgumentNullException(nameof(parameter));
        Operator = @operator ?? throw new ArgumentNullException(nameof(@operator));
        Value = value ?? string.Empty;
        SharedParameterGuid = sharedParameterGuid;
        IsSharedParameter = isSharedParameter;
    }

    /// <summary>A rule read from a Revit schedule field that is not a shared parameter, such as Level.</summary>
    public static QaScheduleFilterRule NonShared(string fieldName, string @operator, string value = "") =>
        new(fieldName, @operator, value, sharedParameterGuid: null, isSharedParameter: false);

    public string Parameter { get; }

    public string Operator { get; }

    public string Value { get; }

    /// <summary>The GUID of the shared parameter the rule filters on, when it was read from Revit.</summary>
    public Guid? SharedParameterGuid { get; }

    public bool IsSharedParameter { get; }

    public string CanonicalKey => $"{Parameter}|{Operator}|{Value}";

    public string DisplayLabel =>
        string.IsNullOrEmpty(Value) ? $"{Parameter} {Operator}" : $"{Parameter} {Operator} '{Value}'";

    /// <summary>
    /// True when <paramref name="actual"/> applies this required rule: the same operator and value on the
    /// standard shared parameter. GUIDs decide when both are known; names decide for callers without GUIDs.
    /// Values compare exactly: a value that differs only in case or spaces is reported, not assumed equivalent.
    /// </summary>
    public bool Matches(QaScheduleFilterRule? actual)
    {
        if (actual is null || !actual.IsSharedParameter || !IsSharedParameter)
        {
            return false;
        }

        Guid? expectedGuid = SharedParameterGuid
            ?? (GisSharedParameters.TryGet(Parameter.Trim(), out GisParameterDefinition standard) ? standard.Guid : (Guid?)null);
        bool sameParameter = expectedGuid.HasValue && actual.SharedParameterGuid.HasValue
            ? expectedGuid.Value == actual.SharedParameterGuid.Value
            : string.Equals(Parameter.Trim(), actual.Parameter.Trim(), StringComparison.OrdinalIgnoreCase);
        return sameParameter
            && string.Equals(Operator.Trim(), actual.Operator.Trim(), StringComparison.Ordinal)
            && string.Equals(Value, actual.Value, StringComparison.Ordinal);
    }
}

/// <summary>Definition of one standard Kanizu GIS QA schedule created by Prepare Template.</summary>
public sealed class QaScheduleDefinition
{
    public QaScheduleDefinition(
        string id,
        string name,
        string categoryName,
        IReadOnlyList<string> requiredFields,
        IReadOnlyList<string>? extraFields = null,
        IReadOnlyList<QaScheduleFilterRule>? requiredFilters = null,
        bool emptyMeansPass = false)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Name = name ?? throw new ArgumentNullException(nameof(name));
        CategoryName = categoryName ?? throw new ArgumentNullException(nameof(categoryName));
        RequiredFields = requiredFields ?? throw new ArgumentNullException(nameof(requiredFields));
        ExtraFields = extraFields ?? Array.Empty<string>();
        RequiredFilters = requiredFilters ?? Array.Empty<QaScheduleFilterRule>();
        EmptyMeansPass = emptyMeansPass;
    }

    public string Id { get; }

    public string Name { get; }

    /// <summary>Revit BuiltInCategory name (such as OST_Floors), or empty for a multi-category schedule.</summary>
    public string CategoryName { get; }

    /// <summary>Shared parameter fields required for QA completeness.</summary>
    public IReadOnlyList<string> RequiredFields { get; }

    /// <summary>Additional helpful shared parameter fields added when creating the schedule.</summary>
    public IReadOnlyList<string> ExtraFields { get; }

    /// <summary>Shared-parameter schedule filter rules (all ANDed) required to match the Starter Kit schedule contract.</summary>
    public IReadOnlyList<QaScheduleFilterRule> RequiredFilters { get; }

    /// <summary>
    /// True for empty-means-pass exception schedules. Their filter set must match <see cref="RequiredFilters"/>
    /// exactly: any other filter could hide failing elements and turn an empty schedule into a false pass.
    /// </summary>
    public bool EmptyMeansPass { get; }

    public IEnumerable<string> AllSharedParameterFields => RequiredFields.Concat(ExtraFields);
}

/// <summary>One shared-parameter field read from an existing Revit schedule, including its GUID.</summary>
public sealed class QaScheduleFieldInfo
{
    public QaScheduleFieldInfo(string name, Guid? sharedParameterGuid)
    {
        Name = name ?? string.Empty;
        SharedParameterGuid = sharedParameterGuid;
    }

    public string Name { get; }

    public Guid? SharedParameterGuid { get; }
}

/// <summary>
/// Why an existing schedule with a standard QA schedule's name can never serve as that schedule.
/// Prepare Template never edits such a schedule; the operator renames it.
/// </summary>
public enum QaScheduleTypeConflict
{
    None,

    /// <summary>A key schedule lists key values, not model elements, and Revit does not let it be filtered.</summary>
    KeySchedule,

    /// <summary>A schedule that Revit does not let be filtered, such as a revision schedule.</summary>
    FiltersUnsupported,
}

/// <summary>Current state of one QA schedule read from a Revit document.</summary>
public sealed class QaScheduleInfo
{
    public QaScheduleInfo(
        long elementId,
        string name,
        IEnumerable<string>? fieldNames = null,
        string categoryName = "",
        IEnumerable<QaScheduleFieldInfo>? fields = null,
        IEnumerable<QaScheduleFilterRule>? filters = null,
        bool isKeySchedule = false,
        bool canFilter = true)
    {
        ElementId = elementId;
        IsKeySchedule = isKeySchedule;
        CanFilter = canFilter;
        Name = name ?? string.Empty;
        FieldNames = (fieldNames ?? Array.Empty<string>()).ToList();
        CategoryName = categoryName ?? string.Empty;
        Fields = (fields ?? Array.Empty<QaScheduleFieldInfo>()).ToList();
        HasInspectedFilters = filters != null;
        Filters = (filters ?? Array.Empty<QaScheduleFilterRule>()).ToList();
    }

    public long ElementId { get; }

    public string Name { get; }

    /// <summary>Revit BuiltInCategory name (such as OST_Floors), or empty for a multi-category schedule.</summary>
    public string CategoryName { get; }

    public IReadOnlyList<string> FieldNames { get; }

    /// <summary>Shared-parameter fields with their Revit SharedParameterElement GUIDs for strict validation.</summary>
    public IReadOnlyList<QaScheduleFieldInfo> Fields { get; }

    /// <summary>True when schedule filters were inspected (false for legacy callers that did not supply filters).</summary>
    public bool HasInspectedFilters { get; }

    /// <summary>Every filter read from the Revit schedule, including filters on fields that are not shared parameters.</summary>
    public IReadOnlyList<QaScheduleFilterRule> Filters { get; }

    /// <summary>True for a Revit key schedule (<c>ScheduleDefinition.IsKeySchedule</c>).</summary>
    public bool IsKeySchedule { get; }

    /// <summary>False when Revit does not let the schedule be filtered (<c>ScheduleDefinition.CanFilter()</c>).</summary>
    public bool CanFilter { get; }

    /// <summary>Why this schedule can never be a standard QA schedule, or <see cref="QaScheduleTypeConflict.None"/>.</summary>
    public QaScheduleTypeConflict TypeConflict =>
        IsKeySchedule ? QaScheduleTypeConflict.KeySchedule
        : !CanFilter ? QaScheduleTypeConflict.FiltersUnsupported
        : QaScheduleTypeConflict.None;
}

/// <summary>One QA schedule action planned by <see cref="TemplateStandardPlanner"/>.</summary>
public sealed class QaSchedulePlanStep
{
    public QaSchedulePlanStep(
        QaScheduleDefinition definition,
        bool createSchedule,
        IReadOnlyList<string> missingFields,
        long? existingScheduleId = null,
        bool categoryMismatch = false,
        string actualCategoryName = "",
        IReadOnlyList<QaScheduleFilterRule>? missingFilters = null,
        IReadOnlyList<QaScheduleFilterRule>? unexpectedFilters = null,
        QaScheduleTypeConflict typeConflict = QaScheduleTypeConflict.None)
    {
        Definition = definition ?? throw new ArgumentNullException(nameof(definition));
        TypeConflict = typeConflict;
        CreateSchedule = createSchedule;
        MissingFields = missingFields ?? throw new ArgumentNullException(nameof(missingFields));
        ExistingScheduleId = existingScheduleId;
        CategoryMismatch = categoryMismatch;
        ActualCategoryName = actualCategoryName ?? string.Empty;
        MissingFilters = missingFilters ?? Array.Empty<QaScheduleFilterRule>();
        UnexpectedFilters = unexpectedFilters ?? Array.Empty<QaScheduleFilterRule>();
    }

    public QaScheduleDefinition Definition { get; }

    public bool CreateSchedule { get; }

    public IReadOnlyList<string> MissingFields { get; }

    /// <summary>Required filters the schedule lacks.</summary>
    public IReadOnlyList<QaScheduleFilterRule> MissingFilters { get; }

    /// <summary>
    /// Filters on an exception schedule that the standard does not declare. Prepare Template never removes
    /// them, because they may be the operator's; the operator resolves the conflict.
    /// </summary>
    public IReadOnlyList<QaScheduleFilterRule> UnexpectedFilters { get; }

    public bool HasFilterConflict => UnexpectedFilters.Count > 0;

    /// <summary>
    /// Set when the existing schedule is a key schedule or cannot be filtered. Such a schedule can never
    /// become the standard one, so Prepare Template leaves it untouched and the operator renames it.
    /// </summary>
    public QaScheduleTypeConflict TypeConflict { get; }

    public bool HasTypeConflict => TypeConflict != QaScheduleTypeConflict.None;

    /// <summary>
    /// The filters Prepare Template adds. It only adds: existing filters stay, and a schedule with a filter
    /// conflict keeps its filters unchanged.
    /// </summary>
    public IReadOnlyList<QaScheduleFilterRule> FiltersToAdd =>
        CategoryMismatch || HasTypeConflict || HasFilterConflict ? Array.Empty<QaScheduleFilterRule>() : MissingFilters;

    public long? ExistingScheduleId { get; }

    public bool CategoryMismatch { get; }

    public string ActualCategoryName { get; }

    public bool IsActionable => !CategoryMismatch && !HasTypeConflict && (CreateSchedule || MissingFields.Count > 0 || FiltersToAdd.Count > 0);
}

/// <summary>What Prepare Template creates or repairs beyond Set up model.</summary>
public sealed class TemplatePreparationPlan
{
    public TemplatePreparationPlan(
        IReadOnlyList<QaSchedulePlanStep> schedules,
        bool createExportPlanTemplate,
        bool repairExportPlanTemplate,
        IReadOnlyList<string>? exportPlanTemplateIssues = null)
    {
        Schedules = schedules ?? throw new ArgumentNullException(nameof(schedules));
        CreateExportPlanTemplate = createExportPlanTemplate;
        RepairExportPlanTemplate = repairExportPlanTemplate;
        ExportPlanTemplateIssues = exportPlanTemplateIssues ?? Array.Empty<string>();
    }

    public IReadOnlyList<QaSchedulePlanStep> Schedules { get; }

    public bool CreateExportPlanTemplate { get; }

    public bool RepairExportPlanTemplate { get; }

    public IReadOnlyList<string> ExportPlanTemplateIssues { get; }

    public bool HasActionableSteps =>
        Schedules.Any(step => step.IsActionable) || CreateExportPlanTemplate || RepairExportPlanTemplate;

    public bool IsEmpty => Schedules.Count == 0 && !CreateExportPlanTemplate && !RepairExportPlanTemplate;
}

/// <summary>
/// Single source of truth for the standard QA schedules and export view template created by
/// Prepare Template and validated by the readiness checker.
/// </summary>
public static class TemplateStandardDefinitions
{
    /// <summary>
    /// The canonical Kanizu GIS Export view template name, matching
    /// <see cref="RevitGeoSuite.FloorPlanExport.Core.GisTools.ExportViewPlanner.TemplateName"/>.
    /// Prepare Template and Set up model create or repair exactly this one.
    /// </summary>
    public const string ExportPlanViewTemplateName = ExportViewPlanner.TemplateName;

    /// <summary>
    /// A Phase 4B name an older draft file may still carry. Readiness recognises it as an alias so an
    /// existing draft is not flagged for a double create, but Prepare Template and Set up model never
    /// write this name.
    /// </summary>
    public const string LegacyExportPlanViewTemplateName = "Kanizu GIS Export Plan";

    public const string FloorsScheduleName = "Kanizu GIS - Floors";
    public const string CirculationScheduleName = "Kanizu GIS - Circulation";
    public const string DoorsScheduleName = "Kanizu GIS - Doors";
    public const string ColumnsScheduleName = "Kanizu GIS - Columns";
    public const string StructuralColumnsScheduleName = "Kanizu GIS - Structural Columns";
    public const string FloorsMissingCategoryScheduleName = "✗ Floors missing category";
    public const string DoorsUnmappedScheduleName = "✗ Doors unmapped";
    public const string EscalatorsMissingDirectionScheduleName = "✗ Escalators missing direction";
    public const string MovingWalkwaysMissingDirectionScheduleName = "✗ Moving walkways missing direction";

    // Levels (OST_Levels) cannot be scheduled by Revit ViewSchedule.CreateSchedule; level
    // ordinal/short_name checks live in ProjectReadinessEvaluator's level-metadata check and the
    // Parameters CSV workflow. Aligned 1-for-1 with standards/starter-kit/rte.json.
    public static IReadOnlyList<QaScheduleDefinition> QaSchedules { get; } = new[]
    {
        new QaScheduleDefinition(
            "qa-schedule-floors",
            FloorsScheduleName,
            "OST_Floors",
            new[]
            {
                GisSharedParameters.GisCategory,
                GisSharedParameters.GisRestriction,
                GisSharedParameters.Category,
            },
            new[]
            {
                GisSharedParameters.Name,
                GisSharedParameters.Id,
            }),
        new QaScheduleDefinition(
            "qa-schedule-circulation",
            CirculationScheduleName,
            string.Empty,
            new[]
            {
                GisSharedParameters.GisKind,
                GisSharedParameters.GisDirection,
                GisSharedParameters.GisLevelsServed,
            },
            new[]
            {
                GisSharedParameters.Name,
                GisSharedParameters.Id,
            },
            new[]
            {
                new QaScheduleFilterRule(GisSharedParameters.GisKind, "hasValue"),
            }),
        new QaScheduleDefinition(
            "qa-schedule-doors",
            DoorsScheduleName,
            "OST_Doors",
            new[]
            {
                GisSharedParameters.GisDoor,
                GisSharedParameters.GisAccessCon,
                GisSharedParameters.GisOpeningCategory,
            },
            new[]
            {
                GisSharedParameters.Name,
                GisSharedParameters.Id,
            }),
        new QaScheduleDefinition(
            "qa-schedule-columns",
            ColumnsScheduleName,
            "OST_Columns",
            new[]
            {
                GisSharedParameters.Id,
                GisSharedParameters.GisKey,
            }),
        new QaScheduleDefinition(
            "qa-schedule-structural-columns",
            StructuralColumnsScheduleName,
            "OST_StructuralColumns",
            new[]
            {
                GisSharedParameters.Id,
                GisSharedParameters.GisKey,
            }),
        new QaScheduleDefinition(
            "qa-exception-floors-missing-category",
            FloorsMissingCategoryScheduleName,
            "OST_Floors",
            new[]
            {
                GisSharedParameters.GisCategory,
                GisSharedParameters.Category,
                GisSharedParameters.GisRestriction,
            },
            new[]
            {
                GisSharedParameters.Name,
            },
            new[]
            {
                new QaScheduleFilterRule(GisSharedParameters.GisCategory, "isEmpty"),
                new QaScheduleFilterRule(GisSharedParameters.Category, "isEmpty"),
            },
            emptyMeansPass: true),
        new QaScheduleDefinition(
            "qa-exception-doors-unmapped",
            DoorsUnmappedScheduleName,
            "OST_Doors",
            new[]
            {
                GisSharedParameters.GisDoor,
                GisSharedParameters.GisAccessCon,
                GisSharedParameters.GisOpeningCategory,
            },
            new[]
            {
                GisSharedParameters.Name,
            },
            new[]
            {
                new QaScheduleFilterRule(GisSharedParameters.GisDoor, "isEmpty"),
            },
            emptyMeansPass: true),
        // Revit ANDs schedule filters, so each circulation kind that needs a direction gets its own
        // schedule scoped by gis_kind equality. A kind outside this list is never flagged.
        MissingDirectionSchedule("qa-exception-escalators-missing-direction", EscalatorsMissingDirectionScheduleName, "escalator"),
        MissingDirectionSchedule("qa-exception-moving-walkways-missing-direction", MovingWalkwaysMissingDirectionScheduleName, "moving_walkway"),
    };

    private static QaScheduleDefinition MissingDirectionSchedule(string id, string name, string gisKind) =>
        new(
            id,
            name,
            string.Empty,
            new[]
            {
                GisSharedParameters.GisKind,
                GisSharedParameters.GisDirection,
            },
            new[]
            {
                GisSharedParameters.Name,
            },
            new[]
            {
                new QaScheduleFilterRule(GisSharedParameters.GisKind, "equals", gisKind),
                new QaScheduleFilterRule(GisSharedParameters.GisDirection, "isEmpty"),
            },
            emptyMeansPass: true);

    public static string CategoryLabel(string categoryName) =>
        string.IsNullOrWhiteSpace(categoryName) ? "Multi-Category" : categoryName.Trim();

    /// <summary>Operator guidance for an existing schedule that can never become the standard schedule <paramref name="scheduleName"/>.</summary>
    public static string TypeConflictGuidance(string scheduleName, QaScheduleTypeConflict conflict) => conflict switch
    {
        QaScheduleTypeConflict.KeySchedule =>
            $"Existing schedule '{scheduleName}' is a key schedule. A key schedule lists key values, not model elements, and cannot be filtered, so it cannot check the model. "
            + $"Kanizu does not edit key schedules. Rename the key schedule, then run Prepare Template to create the standard '{scheduleName}' schedule.",
        QaScheduleTypeConflict.FiltersUnsupported =>
            $"Existing schedule '{scheduleName}' is a schedule type that Revit cannot filter, so it cannot check the model. "
            + $"Kanizu does not edit it. Rename it, then run Prepare Template to create the standard '{scheduleName}' schedule.",
        _ => string.Empty,
    };
}

/// <summary>Plans the idempotent QA schedule and view template steps for Prepare Template.</summary>
public static class TemplateStandardPlanner
{
    public static TemplatePreparationPlan Plan(
        IReadOnlyList<QaScheduleInfo> existingSchedules,
        IReadOnlyList<string> existingViewTemplateNames,
        IReadOnlyList<string>? exportPlanTemplateIssues = null,
        bool recognizeLegacyAlias = true)
    {
        Dictionary<string, QaScheduleInfo> schedulesByName = new(StringComparer.OrdinalIgnoreCase);
        foreach (QaScheduleInfo schedule in existingSchedules ?? Array.Empty<QaScheduleInfo>())
        {
            if (schedule != null && !string.IsNullOrWhiteSpace(schedule.Name) && !schedulesByName.ContainsKey(schedule.Name.Trim()))
            {
                schedulesByName[schedule.Name.Trim()] = schedule;
            }
        }

        List<QaSchedulePlanStep> scheduleSteps = new();
        foreach (QaScheduleDefinition definition in TemplateStandardDefinitions.QaSchedules)
        {
            if (!schedulesByName.TryGetValue(definition.Name, out QaScheduleInfo? existing))
            {
                scheduleSteps.Add(new QaSchedulePlanStep(
                    definition,
                    createSchedule: true,
                    definition.RequiredFields,
                    missingFilters: definition.RequiredFilters));
                continue;
            }

            // Checked before category and fields: a key schedule can carry the right category and fields,
            // yet it lists key values and cannot be filtered, so it would pass or be "repaired" forever.
            if (existing.TypeConflict != QaScheduleTypeConflict.None)
            {
                scheduleSteps.Add(new QaSchedulePlanStep(
                    definition,
                    createSchedule: false,
                    Array.Empty<string>(),
                    existing.ElementId,
                    actualCategoryName: existing.CategoryName,
                    typeConflict: existing.TypeConflict));
                continue;
            }

            if (!string.Equals(existing.CategoryName.Trim(), definition.CategoryName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                scheduleSteps.Add(new QaSchedulePlanStep(
                    definition,
                    createSchedule: false,
                    definition.RequiredFields,
                    existing.ElementId,
                    categoryMismatch: true,
                    actualCategoryName: existing.CategoryName));
                continue;
            }

            List<string> missing = definition.RequiredFields
                .Where(field => !HasStandardScheduleField(existing, field))
                .ToList();
            List<QaScheduleFilterRule> missingFilters = new();
            List<QaScheduleFilterRule> unexpectedFilters = new();
            if (existing.HasInspectedFilters)
            {
                missingFilters = definition.RequiredFilters
                    .Where(required => !existing.Filters.Any(actual => required.Matches(actual)))
                    .ToList();

                // Extra filters on a review schedule only narrow what a person browses, so they stay.
                // On an exception schedule they can hide failures behind an empty schedule.
                if (definition.EmptyMeansPass)
                {
                    unexpectedFilters = existing.Filters
                        .Where(actual => !definition.RequiredFilters.Any(required => required.Matches(actual)))
                        .ToList();
                }
            }

            if (missing.Count > 0 || missingFilters.Count > 0 || unexpectedFilters.Count > 0)
            {
                scheduleSteps.Add(new QaSchedulePlanStep(
                    definition,
                    createSchedule: false,
                    missing,
                    existing.ElementId,
                    missingFilters: missingFilters,
                    unexpectedFilters: unexpectedFilters));
            }
        }

        bool hasExportPlanTemplate = (existingViewTemplateNames ?? Array.Empty<string>())
            .Any(name =>
            {
                string trimmed = (name ?? string.Empty).Trim();
                return string.Equals(trimmed, TemplateStandardDefinitions.ExportPlanViewTemplateName, StringComparison.OrdinalIgnoreCase)
                    || (recognizeLegacyAlias && string.Equals(trimmed, TemplateStandardDefinitions.LegacyExportPlanViewTemplateName, StringComparison.OrdinalIgnoreCase));
            });
        List<string> templateIssues = (exportPlanTemplateIssues ?? Array.Empty<string>())
            .Where(issue => !string.IsNullOrWhiteSpace(issue))
            .ToList();

        return new TemplatePreparationPlan(
            scheduleSteps,
            createExportPlanTemplate: !hasExportPlanTemplate,
            repairExportPlanTemplate: hasExportPlanTemplate && templateIssues.Count > 0,
            exportPlanTemplateIssues: templateIssues);
    }

    public static IReadOnlyList<string> Describe(TemplatePreparationPlan plan)
    {
        if (plan is null)
        {
            throw new ArgumentNullException(nameof(plan));
        }

        List<string> lines = new();
        foreach (QaSchedulePlanStep step in plan.Schedules)
        {
            if (!step.IsActionable)
            {
                continue;
            }

            if (step.CreateSchedule)
            {
                lines.Add($"Create QA schedule {step.Definition.Name} ({string.Join(", ", step.Definition.RequiredFields)})");
            }
            else
            {
                List<string> updates = new();
                if (step.MissingFields.Count > 0)
                {
                    updates.Add($"add {string.Join(", ", step.MissingFields)}");
                }

                if (step.FiltersToAdd.Count > 0)
                {
                    updates.Add($"add filter {string.Join(", ", step.FiltersToAdd.Select(f => f.DisplayLabel))}");
                }

                lines.Add($"Update QA schedule {step.Definition.Name}: {string.Join("; ", updates)}");
            }
        }

        if (plan.CreateExportPlanTemplate)
        {
            lines.Add($"Create view template {TemplateStandardDefinitions.ExportPlanViewTemplateName}");
        }
        else if (plan.RepairExportPlanTemplate)
        {
            lines.Add($"Update view template {TemplateStandardDefinitions.ExportPlanViewTemplateName}: {string.Join("; ", plan.ExportPlanTemplateIssues)}");
        }

        return lines;
    }

    private static bool HasStandardScheduleField(QaScheduleInfo schedule, string requiredFieldName)
    {
        if (schedule.Fields.Count > 0)
        {
            if (GisSharedParameters.TryGet(requiredFieldName, out GisParameterDefinition expected))
            {
                return schedule.Fields.Any(field => field.SharedParameterGuid == expected.Guid);
            }

            return schedule.Fields.Any(field => string.Equals(field.Name, requiredFieldName, StringComparison.OrdinalIgnoreCase));
        }

        return schedule.FieldNames.Any(name => string.Equals(name, requiredFieldName, StringComparison.OrdinalIgnoreCase));
    }
}
