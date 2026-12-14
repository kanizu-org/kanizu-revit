using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.Core.Standards;

namespace RevitGeoSuite.FloorPlanExport.GisTools;

/// <summary>
/// Idempotently prepares a Revit template (.rte) or project model in one single transaction:
/// runs Set up model, creates or updates the standard QA schedules, and creates or repairs
/// the canonical <c>GIS Export</c> view template.
/// </summary>
public static class TemplateStandardWriter
{
    public const string PrepareTemplateTransactionName = "Kanizu GIS: Prepare template";

    public static IReadOnlyList<string> PrepareTemplate(
        Document document,
        GisToolStandard standard,
        SetupPlan setupPlan,
        ExportViewPlan exportViews,
        TemplatePreparationPlan templatePlan)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        if (standard is null)
        {
            throw new ArgumentNullException(nameof(standard));
        }

        if (setupPlan is null)
        {
            throw new ArgumentNullException(nameof(setupPlan));
        }

        if (exportViews is null)
        {
            throw new ArgumentNullException(nameof(exportViews));
        }

        if (templatePlan is null)
        {
            throw new ArgumentNullException(nameof(templatePlan));
        }

        if (setupPlan.IsEmpty && exportViews.IsEmpty && !templatePlan.HasActionableSteps)
        {
            return Array.Empty<string>();
        }

        List<long> ownableIds = GisStandardWriter.SetupTargetElementIds(document, setupPlan, exportViews).ToList();
        foreach (QaSchedulePlanStep step in templatePlan.Schedules)
        {
            if (step.IsActionable && step.ExistingScheduleId.HasValue)
            {
                ownableIds.Add(step.ExistingScheduleId.Value);
            }
        }

        if (templatePlan.RepairExportPlanTemplate
            && ExportViewSetup.FindTemplateByName(document, TemplateStandardDefinitions.ExportPlanViewTemplateName) is { } existingTemplate)
        {
            ownableIds.Add(existingTemplate.Id.Value);
        }

        GisStandardWriter.RequireOwnable(document, ownableIds);

        List<string> log = new();
        GisStandardWriter.InTransaction(document, PrepareTemplateTransactionName, log, () =>
        {
            GisStandardWriter.ApplySetupCore(document, standard, setupPlan, exportViews, log);
            document.Regenerate();

            if (templatePlan.Schedules.Count > 0)
            {
                Dictionary<string, ElementId> sharedParamIds = SharedParameterIdsByName(document);
                foreach (QaSchedulePlanStep step in templatePlan.Schedules)
                {
                    if (step.HasTypeConflict)
                    {
                        log.Add($"Skipped QA schedule {step.Definition.Name}: {TemplateStandardDefinitions.TypeConflictGuidance(step.Definition.Name, step.TypeConflict)}");
                        continue;
                    }

                    if (step.CategoryMismatch)
                    {
                        string actual = TemplateStandardDefinitions.CategoryLabel(step.ActualCategoryName);
                        string expected = TemplateStandardDefinitions.CategoryLabel(step.Definition.CategoryName);
                        log.Add($"Skipped QA schedule {step.Definition.Name}: existing schedule targets {actual}, expected {expected}.");
                        continue;
                    }

                    if (step.HasFilterConflict)
                    {
                        log.Add($"Warning: QA schedule {step.Definition.Name} kept its filters: "
                            + $"{string.Join(", ", step.UnexpectedFilters.Select(f => f.DisplayLabel))} can hide failing elements, so an empty schedule does not mean pass. "
                            + "Remove those filters, or rename the schedule so Prepare Template can create the standard one.");
                    }

                    if (step.IsActionable)
                    {
                        EnsureQaSchedule(document, step, sharedParamIds, log);
                    }
                }
            }

            if (templatePlan.CreateExportPlanTemplate || templatePlan.RepairExportPlanTemplate)
            {
                ExportViewSetup.EnsureNamedExportPlanTemplate(
                    document,
                    TemplateStandardDefinitions.ExportPlanViewTemplateName,
                    log);
            }
        });

        return log;
    }

    /// <summary>
    /// Creates or updates one QA schedule in a sub-transaction, so a schedule is either fully updated
    /// or left as it was. Filters are only added, never removed or replaced.
    /// </summary>
    private static void EnsureQaSchedule(
        Document document,
        QaSchedulePlanStep step,
        IReadOnlyDictionary<string, ElementId> sharedParamIds,
        List<string> log)
    {
        List<string> stepLog = new();
        using SubTransaction subTransaction = new(document);
        subTransaction.Start();
        try
        {
            if (TryEnsureQaSchedule(document, step, sharedParamIds, stepLog))
            {
                subTransaction.Commit();
            }
            else
            {
                subTransaction.RollBack();
            }

            log.AddRange(stepLog);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            if (subTransaction.GetStatus() == TransactionStatus.Started)
            {
                subTransaction.RollBack();
            }

            log.Add($"Warning: QA schedule {step.Definition.Name} was left unchanged: Revit refused the update ({ex.Message}).");
        }
    }

    /// <summary>Applies one schedule step. Returns false when the caller must roll the schedule back.</summary>
    private static bool TryEnsureQaSchedule(
        Document document,
        QaSchedulePlanStep step,
        IReadOnlyDictionary<string, ElementId> sharedParamIds,
        List<string> log)
    {
        ViewSchedule? schedule = step.ExistingScheduleId.HasValue
            ? document.GetElement(new ElementId(step.ExistingScheduleId.Value)) as ViewSchedule
            : FindScheduleByName(document, step.Definition.Name);

        // The plan can be stale, or name a schedule found here by name: check the schedule type before
        // any edit, so a key schedule or an unfilterable schedule is never partly changed.
        if (schedule != null && RevitScheduleFilters.TypeConflict(schedule.Definition) is var conflict and not QaScheduleTypeConflict.None)
        {
            log.Add($"Skipped QA schedule {step.Definition.Name}: {TemplateStandardDefinitions.TypeConflictGuidance(step.Definition.Name, conflict)}");
            return false;
        }

        bool created = false;
        if (schedule is null)
        {
            ElementId categoryId = ResolveCategoryId(step.Definition.CategoryName);
            if (categoryId != ElementId.InvalidElementId && !ViewSchedule.IsValidCategoryForSchedule(categoryId))
            {
                throw new InvalidOperationException(
                    $"Cannot create QA schedule '{step.Definition.Name}': category '{step.Definition.CategoryName}' is not schedulable in Revit.");
            }

            schedule = ViewSchedule.CreateSchedule(document, categoryId);
            schedule.Name = step.Definition.Name;
            created = true;
        }

        ScheduleDefinition definition = schedule.Definition;
        IList<SchedulableField> schedulable = definition.GetSchedulableFields();
        HashSet<long> existingParamIds = new();
        HashSet<Guid> existingSharedGuids = new();
        Dictionary<Guid, ScheduleFieldId> fieldIdsBySharedGuid = new();

        int fieldCount = definition.GetFieldCount();
        for (int i = 0; i < fieldCount; i++)
        {
            ScheduleField existingField = definition.GetField(i);
            if (existingField.ParameterId != ElementId.InvalidElementId)
            {
                existingParamIds.Add(existingField.ParameterId.Value);
                if (document.GetElement(existingField.ParameterId) is SharedParameterElement shared)
                {
                    existingSharedGuids.Add(shared.GuidValue);
                    if (!fieldIdsBySharedGuid.ContainsKey(shared.GuidValue))
                    {
                        fieldIdsBySharedGuid[shared.GuidValue] = existingField.FieldId;
                    }
                }
            }
        }

        if (created)
        {
            AddDefaultIdentifierColumns(definition, schedulable, step.Definition.CategoryName, existingParamIds);
        }

        HashSet<string> requiredSet = new(step.Definition.RequiredFields, StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> fieldsToAdd = created
            ? step.Definition.AllSharedParameterFields
            : step.MissingFields;

        List<string> added = new();
        List<string> skippedRequired = new();
        List<string> skippedExtra = new();
        foreach (string paramName in fieldsToAdd)
        {
            if (GisSharedParameters.TryGet(paramName, out GisParameterDefinition standardDef)
                && existingSharedGuids.Contains(standardDef.Guid))
            {
                continue;
            }

            if (TryAddSharedParameterField(definition, schedulable, sharedParamIds, paramName, existingParamIds, existingSharedGuids, out ScheduleFieldId? addedFieldId))
            {
                added.Add(paramName);
                if (addedFieldId != null && GisSharedParameters.TryGet(paramName, out GisParameterDefinition addedDef))
                {
                    fieldIdsBySharedGuid[addedDef.Guid] = addedFieldId;
                }
            }
            else if (requiredSet.Contains(paramName))
            {
                skippedRequired.Add(paramName);
            }
            else
            {
                skippedExtra.Add(paramName);
            }
        }

        // Build every filter before adding any, so a schedule never ends up with part of its rules.
        List<ScheduleFilter> filtersToAdd = new();
        List<string> unavailableFilters = new();
        foreach (QaScheduleFilterRule rule in step.FiltersToAdd)
        {
            ScheduleFilter? filter = GisSharedParameters.TryGet(rule.Parameter, out GisParameterDefinition ruleDef)
                && fieldIdsBySharedGuid.TryGetValue(ruleDef.Guid, out ScheduleFieldId? fieldId)
                ? RevitScheduleFilters.TryCreate(definition, fieldId, rule.Operator, rule.Value)
                : null;
            if (filter is null)
            {
                unavailableFilters.Add(rule.DisplayLabel);
            }
            else
            {
                filtersToAdd.Add(filter);
            }
        }

        if (unavailableFilters.Count > 0)
        {
            if (created && step.Definition.EmptyMeansPass)
            {
                // Without its filters an exception schedule lists unrelated elements, or nothing in a
                // model without them; neither result is true, so the schedule is not created.
                log.Add($"Warning: Skipped creating QA schedule {step.Definition.Name}: cannot apply required filter(s) {string.Join(", ", unavailableFilters)}. "
                    + "Bind the shared parameters to the schedule's categories, then run Prepare Template again.");
                return false;
            }

            filtersToAdd.Clear();
        }

        foreach (ScheduleFilter filter in filtersToAdd)
        {
            definition.AddFilter(filter);
        }

        if (created)
        {
            log.Add(added.Count > 0
                ? $"Created QA schedule {step.Definition.Name} ({string.Join(", ", added)})"
                : $"Created QA schedule {step.Definition.Name}");
        }
        else if (added.Count > 0 || filtersToAdd.Count > 0)
        {
            List<string> changes = new();
            if (added.Count > 0)
            {
                changes.Add($"added {string.Join(", ", added)}");
            }

            if (filtersToAdd.Count > 0)
            {
                changes.Add($"added filter {string.Join(", ", step.FiltersToAdd.Select(f => f.DisplayLabel))}");
            }

            log.Add($"Updated QA schedule {step.Definition.Name}: {string.Join("; ", changes)}");
        }

        if (skippedRequired.Count > 0)
        {
            log.Add($"Warning: QA schedule {step.Definition.Name} skipped unavailable required field(s): {string.Join(", ", skippedRequired)}");
        }

        if (unavailableFilters.Count > 0)
        {
            log.Add($"Warning: QA schedule {step.Definition.Name} left its filters unchanged: cannot apply required filter(s) {string.Join(", ", unavailableFilters)}");
        }

        if (skippedExtra.Count > 0)
        {
            log.Add($"Note: QA schedule {step.Definition.Name} skipped unavailable optional field(s): {string.Join(", ", skippedExtra)}");
        }

        return true;
    }

    private static void AddDefaultIdentifierColumns(
        ScheduleDefinition definition,
        IList<SchedulableField> schedulable,
        string categoryName,
        HashSet<long> existingParamIds)
    {
        if (string.IsNullOrEmpty(categoryName))
        {
            TryAddBuiltInField(definition, schedulable, BuiltInParameter.ELEM_CATEGORY_PARAM, existingParamIds);
            TryAddBuiltInField(definition, schedulable, BuiltInParameter.ELEM_FAMILY_AND_TYPE_PARAM, existingParamIds);
            return;
        }

        TryAddBuiltInField(definition, schedulable, BuiltInParameter.ELEM_FAMILY_AND_TYPE_PARAM, existingParamIds);
    }

    private static void TryAddBuiltInField(
        ScheduleDefinition definition,
        IList<SchedulableField> schedulable,
        BuiltInParameter builtInParameter,
        HashSet<long> existingParamIds)
    {
        ElementId targetId = new(builtInParameter);
        if (existingParamIds.Contains(targetId.Value))
        {
            return;
        }

        SchedulableField? match = schedulable.FirstOrDefault(field => field.ParameterId == targetId);
        if (match is null)
        {
            return;
        }

        definition.AddField(match);
        existingParamIds.Add(targetId.Value);
    }

    private static bool TryAddSharedParameterField(
        ScheduleDefinition definition,
        IList<SchedulableField> schedulable,
        IReadOnlyDictionary<string, ElementId> sharedParamIds,
        string paramName,
        HashSet<long> existingParamIds,
        HashSet<Guid> existingSharedGuids,
        out ScheduleFieldId? addedFieldId)
    {
        addedFieldId = null;
        if (!sharedParamIds.TryGetValue(paramName, out ElementId? targetId))
        {
            return false;
        }

        if (existingParamIds.Contains(targetId.Value))
        {
            return false;
        }

        SchedulableField? match = schedulable.FirstOrDefault(field => field.ParameterId == targetId);
        if (match is null)
        {
            return false;
        }

        ScheduleField added = definition.AddField(match);
        addedFieldId = added.FieldId;
        existingParamIds.Add(targetId.Value);
        if (GisSharedParameters.TryGet(paramName, out GisParameterDefinition def))
        {
            existingSharedGuids.Add(def.Guid);
        }

        return true;
    }

    private static ViewSchedule? FindScheduleByName(Document document, string name) =>
        new FilteredElementCollector(document)
            .OfClass(typeof(ViewSchedule))
            .Cast<ViewSchedule>()
            .FirstOrDefault(schedule => !schedule.IsTemplate && string.Equals(schedule.Name, name, StringComparison.OrdinalIgnoreCase));

    private static ElementId ResolveCategoryId(string categoryName)
    {
        if (string.IsNullOrWhiteSpace(categoryName))
        {
            return ElementId.InvalidElementId;
        }

        if (Enum.TryParse(categoryName, ignoreCase: false, out BuiltInCategory category))
        {
            return new ElementId(category);
        }

        throw new InvalidOperationException($"Unknown Revit schedule category '{categoryName}'.");
    }

    private static Dictionary<string, ElementId> SharedParameterIdsByName(Document document)
    {
        List<SharedParameterElement> allShared = new FilteredElementCollector(document)
            .OfClass(typeof(SharedParameterElement))
            .Cast<SharedParameterElement>()
            .ToList();

        Dictionary<Guid, ElementId> byGuid = new();
        foreach (SharedParameterElement shared in allShared)
        {
            if (!byGuid.ContainsKey(shared.GuidValue))
            {
                byGuid[shared.GuidValue] = shared.Id;
            }
        }

        Dictionary<string, ElementId> resolved = new(StringComparer.OrdinalIgnoreCase);
        foreach (GisParameterDefinition def in GisSharedParameters.All)
        {
            if (byGuid.TryGetValue(def.Guid, out ElementId? exactId))
            {
                resolved[def.Name] = exactId;
            }
        }

        return resolved;
    }
}
