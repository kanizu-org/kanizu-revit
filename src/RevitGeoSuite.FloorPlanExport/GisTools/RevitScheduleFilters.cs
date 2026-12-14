using System.Collections.Generic;
using System.Globalization;
using Autodesk.Revit.DB;
using RevitGeoSuite.FloorPlanExport.Core.Standards;

namespace RevitGeoSuite.FloorPlanExport.GisTools;

/// <summary>Reads and creates Revit schedule filters in the Kanizu rule vocabulary (isEmpty, hasValue, equals, notEquals, contains).</summary>
internal static class RevitScheduleFilters
{
    /// <summary>
    /// Reads every filter of a schedule. A filter on a shared-parameter field carries the parameter's
    /// name and GUID; a filter on any other field (such as Level) is read as <see cref="QaScheduleFilterRule.NonShared"/>.
    /// </summary>
    public static List<QaScheduleFilterRule> Read(Document document, ScheduleDefinition definition)
    {
        List<QaScheduleFilterRule> rules = new();
        if (!definition.CanFilter())
        {
            return rules;
        }

        int count = definition.GetFilterCount();
        for (int index = 0; index < count; index++)
        {
            ScheduleFilter filter = definition.GetFilter(index);
            (string op, string value) = Describe(filter);
            ScheduleField field = definition.GetField(filter.FieldId);
            if (field.ParameterId != ElementId.InvalidElementId
                && document.GetElement(field.ParameterId) is SharedParameterElement shared
                && (shared.GetDefinition()?.Name ?? shared.Name ?? string.Empty).Trim() is { Length: > 0 } name)
            {
                rules.Add(new QaScheduleFilterRule(name, op, value, shared.GuidValue));
            }
            else
            {
                rules.Add(QaScheduleFilterRule.NonShared(field.GetName() ?? string.Empty, op, value));
            }
        }

        return rules;
    }

    /// <summary>
    /// Why <paramref name="definition"/> can never be a standard QA schedule: key schedules and schedules
    /// Revit cannot filter (Revit throws from ClearFilters and AddFilter on them).
    /// </summary>
    public static QaScheduleTypeConflict TypeConflict(ScheduleDefinition definition) =>
        definition.IsKeySchedule ? QaScheduleTypeConflict.KeySchedule
        : !definition.CanFilter() ? QaScheduleTypeConflict.FiltersUnsupported
        : QaScheduleTypeConflict.None;

    /// <summary>Maps a filter to an operator and value. Types outside the vocabulary keep their Revit name, so they never match a rule.</summary>
    public static (string Operator, string Value) Describe(ScheduleFilter filter)
    {
        switch (filter.FilterType)
        {
            case ScheduleFilterType.HasNoValue:
                return ("isEmpty", string.Empty);
            case ScheduleFilterType.HasValue:
                return ("hasValue", string.Empty);
            case ScheduleFilterType.Equal:
                return ("equals", ValueText(filter));
            case ScheduleFilterType.NotEqual:
                return ("notEquals", ValueText(filter));
            case ScheduleFilterType.Contains:
                return ("contains", ValueText(filter));
            default:
                return (filter.FilterType.ToString(), ValueText(filter));
        }
    }

    /// <summary>Creates a filter, or returns null when the operator is unknown or Revit cannot filter the field that way.</summary>
    public static ScheduleFilter? TryCreate(ScheduleDefinition definition, ScheduleFieldId fieldId, string op, string value)
    {
        switch (op)
        {
            case "isEmpty":
                return definition.CanFilterByValuePresence(fieldId) ? new ScheduleFilter(fieldId, ScheduleFilterType.HasNoValue) : null;
            case "hasValue":
                return definition.CanFilterByValuePresence(fieldId) ? new ScheduleFilter(fieldId, ScheduleFilterType.HasValue) : null;
            case "equals":
                return definition.CanFilterByValue(fieldId) ? new ScheduleFilter(fieldId, ScheduleFilterType.Equal, value ?? string.Empty) : null;
            case "notEquals":
                return definition.CanFilterByValue(fieldId) ? new ScheduleFilter(fieldId, ScheduleFilterType.NotEqual, value ?? string.Empty) : null;
            case "contains":
                return definition.CanFilterBySubstring(fieldId) ? new ScheduleFilter(fieldId, ScheduleFilterType.Contains, value ?? string.Empty) : null;
            default:
                return null;
        }
    }

    private static string ValueText(ScheduleFilter filter)
    {
        if (filter.IsStringValue)
        {
            return filter.GetStringValue() ?? string.Empty;
        }

        if (filter.IsIntegerValue)
        {
            return "#" + filter.GetIntegerValue().ToString(CultureInfo.InvariantCulture);
        }

        if (filter.IsDoubleValue)
        {
            return "#" + filter.GetDoubleValue().ToString("R", CultureInfo.InvariantCulture);
        }

        if (filter.IsElementIdValue)
        {
            return "#id:" + filter.GetElementIdValue().Value.ToString(CultureInfo.InvariantCulture);
        }

        return string.Empty;
    }
}
