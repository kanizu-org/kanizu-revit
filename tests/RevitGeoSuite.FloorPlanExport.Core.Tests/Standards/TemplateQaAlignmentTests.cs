using System;
using System.Collections.Generic;
using System.Linq;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using RevitGeoSuite.FloorPlanExport.Core.Tests.StarterKit;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Standards;

public sealed class TemplateQaAlignmentTests
{
    private static bool MatchesAndRules(
        IReadOnlyList<FilterRuleSpec> rules,
        IReadOnlyDictionary<string, string> values)
    {
        foreach (FilterRuleSpec rule in rules)
        {
            values.TryGetValue(rule.Parameter, out string? raw);
            string actual = (raw ?? string.Empty).Trim();
            bool matched = rule.Operator switch
            {
                "isEmpty" => actual.Length == 0,
                "hasValue" => actual.Length > 0,
                "equals" => string.Equals(actual, rule.Value ?? string.Empty, StringComparison.OrdinalIgnoreCase),
                "notEquals" => !string.Equals(actual, rule.Value ?? string.Empty, StringComparison.OrdinalIgnoreCase),
                "contains" => actual.IndexOf(rule.Value ?? string.Empty, StringComparison.OrdinalIgnoreCase) >= 0,
                _ => false,
            };

            if (!matched)
            {
                return false;
            }
        }

        return rules.Count > 0;
    }

    private const string EscalatorScheduleId = "qa-exception-escalators-missing-direction";
    private const string MovingWalkwayScheduleId = "qa-exception-moving-walkways-missing-direction";
    private const string EscalatorViewFilter = "KNZ_QA_WARN_Escalator_MissingDirection";
    private const string MovingWalkwayViewFilter = "KNZ_QA_WARN_MovingWalkway_MissingDirection";

    [Theory]
    [InlineData("escalator", "", true, false)]
    [InlineData("moving_walkway", "", false, true)]
    [InlineData("escalator", "up", false, false)]
    [InlineData("moving_walkway", "both", false, false)]
    [InlineData("elevator", "", false, false)]
    [InlineData("ticket_gate", "", false, false)]
    [InlineData("lift", "", false, false)]
    [InlineData("travelator", "", false, false)]
    [InlineData("stair", "", false, false)]
    [InlineData("", "", false, false)]
    public void QaDirectionChecks_FlagMissingDirectionForEscalatorsAndMovingWalkwaysOnly(
        string gisKind,
        string gisDirection,
        bool expectedEscalator,
        bool expectedMovingWalkway)
    {
        StarterKitSpec spec = StarterKitSpecLoaderTests.LoadShippedSpec();
        Dictionary<string, string> elementValues = new(StringComparer.Ordinal)
        {
            [GisSharedParameters.GisKind] = gisKind,
            [GisSharedParameters.GisDirection] = gisDirection,
        };

        Assert.Equal(expectedEscalator, MatchesAndRules(Assert.Single(spec.Rte.Schedules, s => s.Id == EscalatorScheduleId).Filters, elementValues));
        Assert.Equal(expectedMovingWalkway, MatchesAndRules(Assert.Single(spec.Rte.Schedules, s => s.Id == MovingWalkwayScheduleId).Filters, elementValues));
        Assert.Equal(expectedEscalator, MatchesAndRules(Assert.Single(spec.Rte.QaViewFilters, f => f.Name == EscalatorViewFilter).Rules, elementValues));
        Assert.Equal(expectedMovingWalkway, MatchesAndRules(Assert.Single(spec.Rte.QaViewFilters, f => f.Name == MovingWalkwayViewFilter).Rules, elementValues));

        // Prepare Template creates the same schedules as the Starter Kit.
        Assert.Equal(expectedEscalator, MatchesAndRules(ToSpecRules(Definition(EscalatorScheduleId).RequiredFilters), elementValues));
        Assert.Equal(expectedMovingWalkway, MatchesAndRules(ToSpecRules(Definition(MovingWalkwayScheduleId).RequiredFilters), elementValues));
    }

    [Fact]
    public void QaDirectionChecks_ScopeKindsPositivelyAndAppearInBothQaViewTemplates()
    {
        StarterKitSpec spec = StarterKitSpecLoaderTests.LoadShippedSpec();
        IEnumerable<IReadOnlyList<FilterRuleSpec>> directionRuleSets = spec.Rte.Schedules
            .Where(s => s.Id is EscalatorScheduleId or MovingWalkwayScheduleId)
            .Select(s => s.Filters)
            .Concat(spec.Rte.QaViewFilters
                .Where(f => f.Name is EscalatorViewFilter or MovingWalkwayViewFilter)
                .Select(f => f.Rules));
        Assert.Equal(4, directionRuleSets.Count());
        foreach (IReadOnlyList<FilterRuleSpec> rules in directionRuleSets)
        {
            FilterRuleSpec kindRule = Assert.Single(rules, r => r.Parameter == GisSharedParameters.GisKind);
            Assert.Equal("equals", kindRule.Operator);
            Assert.Contains(rules, r => r.Parameter == GisSharedParameters.GisDirection && r.Operator == "isEmpty");
        }

        Assert.DoesNotContain(spec.Rte.Schedules, s => s.Id == "qa-exception-circulation-incomplete");
        Assert.DoesNotContain(
            spec.Rte.Schedules.SelectMany(s => s.Filters).Concat(spec.Rte.QaViewFilters.SelectMany(f => f.Rules)),
            r => r.Operator == "notEquals" && r.Parameter == GisSharedParameters.GisKind);
        foreach (string templateName in new[] { "GIS QA Plan", "GIS QA 3D" })
        {
            ViewTemplateSpec template = Assert.Single(spec.Rte.ViewTemplates, t => t.Name == templateName);
            Assert.Contains(EscalatorViewFilter, template.Filters);
            Assert.Contains(MovingWalkwayViewFilter, template.Filters);
        }
    }

    [Fact]
    public void StarterKitSchedules_IncludeBothArchitecturalAndStructuralColumns()
    {
        StarterKitSpec spec = StarterKitSpecLoaderTests.LoadShippedSpec();

        ScheduleSpec archColumns = Assert.Single(spec.Rte.Schedules, s => s.Id == "qa-schedule-columns");
        Assert.Equal("OST_Columns", archColumns.Category);
        Assert.Contains(GisSharedParameters.Id, archColumns.Fields);
        Assert.Contains(GisSharedParameters.GisKey, archColumns.Fields);

        ScheduleSpec structColumns = Assert.Single(spec.Rte.Schedules, s => s.Id == "qa-schedule-structural-columns");
        Assert.Equal("OST_StructuralColumns", structColumns.Category);
        Assert.Contains(GisSharedParameters.Id, structColumns.Fields);
        Assert.Contains(GisSharedParameters.GisKey, structColumns.Fields);
    }

    [Fact]
    public void PrepareTemplateQaSchedules_AlignOneToOneWithStarterKitRteSpec()
    {
        StarterKitSpec spec = StarterKitSpecLoaderTests.LoadShippedSpec();

        Assert.Equal(
            spec.Rte.Schedules.Select(s => s.Id).OrderBy(x => x, StringComparer.Ordinal),
            TemplateStandardDefinitions.QaSchedules.Select(s => s.Id).OrderBy(x => x, StringComparer.Ordinal));

        foreach (ScheduleSpec expected in spec.Rte.Schedules)
        {
            QaScheduleDefinition actual = Assert.Single(TemplateStandardDefinitions.QaSchedules, s => s.Id == expected.Id);
            Assert.Equal(expected.Name, actual.Name);
            Assert.Equal(expected.Category, actual.CategoryName);
            Assert.Equal(
                expected.Fields.OrderBy(x => x, StringComparer.Ordinal),
                actual.AllSharedParameterFields.OrderBy(x => x, StringComparer.Ordinal));
            Assert.Equal(expected.EmptyMeansPass, actual.EmptyMeansPass);
            Assert.Equal(
                expected.Filters.Select(f => $"{f.Parameter}|{f.Operator}|{f.Value}").OrderBy(x => x, StringComparer.Ordinal),
                actual.RequiredFilters.Select(f => f.CanonicalKey).OrderBy(x => x, StringComparer.Ordinal));
            Assert.True(RuleCatalog.TryLookupByLegacyItemId(actual.Id, out RuleCatalogEntry entry));
            Assert.Equal("KZ-TPL-003", entry.RuleId);
        }
    }

    [Fact]
    public void TemplateStandardPlanner_DetectsMissingOrDriftedFiltersWhenInspectedAndKeepsLegacySnapshotsCompatible()
    {
        List<QaScheduleInfo> legacyUninspectedSchedules = TemplateStandardDefinitions.QaSchedules
            .Select((def, idx) => new QaScheduleInfo(
                1000 + idx,
                def.Name,
                def.RequiredFields,
                def.CategoryName,
                StandardFields(def)))
            .ToList();

        // Legacy callers passing filters: null stay backward-compatible.
        TemplatePreparationPlan legacyPlan = TemplateStandardPlanner.Plan(
            legacyUninspectedSchedules,
            new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName });
        Assert.True(legacyPlan.IsEmpty);

        List<QaScheduleInfo> driftedSchedules = AlignedSchedules(def => def.Id switch
        {
            "qa-schedule-circulation" => Array.Empty<QaScheduleFilterRule>(),
            EscalatorScheduleId => new[] { Shared(GisSharedParameters.GisDirection, "isEmpty") },
            _ => null,
        });

        TemplatePreparationPlan repairPlan = TemplateStandardPlanner.Plan(
            driftedSchedules,
            new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName });

        Assert.Equal(2, repairPlan.Schedules.Count);

        QaSchedulePlanStep circStep = Assert.Single(repairPlan.Schedules, s => s.Definition.Id == "qa-schedule-circulation");
        Assert.False(circStep.CreateSchedule);
        Assert.Empty(circStep.MissingFields);
        Assert.True(circStep.IsActionable);
        Assert.Equal(new[] { "gis_kind|hasValue|" }, circStep.FiltersToAdd.Select(f => f.CanonicalKey));

        QaSchedulePlanStep excStep = Assert.Single(repairPlan.Schedules, s => s.Definition.Id == EscalatorScheduleId);
        Assert.False(excStep.CreateSchedule);
        Assert.False(excStep.HasFilterConflict);
        Assert.True(excStep.IsActionable);
        Assert.Equal(new[] { "gis_kind|equals|escalator" }, excStep.FiltersToAdd.Select(f => f.CanonicalKey));

        IReadOnlyList<string> lines = TemplateStandardPlanner.Describe(repairPlan);
        Assert.Contains(lines, l => l.Contains(TemplateStandardDefinitions.CirculationScheduleName) && l.Contains("gis_kind hasValue"));
        Assert.Contains(lines, l => l.Contains(TemplateStandardDefinitions.EscalatorsMissingDirectionScheduleName) && l.Contains("gis_kind equals 'escalator'"));
    }

    [Fact]
    public void TemplateStandardPlanner_NewSchedulesGetEveryRequiredFilter()
    {
        TemplatePreparationPlan plan = TemplateStandardPlanner.Plan(
            Array.Empty<QaScheduleInfo>(),
            new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName });

        Assert.Equal(TemplateStandardDefinitions.QaSchedules.Count, plan.Schedules.Count);
        Assert.All(plan.Schedules, step =>
        {
            Assert.True(step.CreateSchedule);
            Assert.True(step.IsActionable);
            Assert.Equal(
                step.Definition.RequiredFilters.Select(f => f.CanonicalKey),
                step.FiltersToAdd.Select(f => f.CanonicalKey));
        });
    }

    [Fact]
    public void ReviewSchedule_KeepsOperatorFiltersAndAddsOnlyTheMissingRequiredFilter()
    {
        QaScheduleFilterRule userLevelFilter = QaScheduleFilterRule.NonShared("Level", "equals", "1FL");
        QaScheduleFilterRule userDirectionFilter = Shared(GisSharedParameters.GisDirection, "equals", "up");
        List<QaScheduleInfo> schedules = AlignedSchedules(def => def.Id switch
        {
            // The operator narrowed the review schedule to one level and lost gis_kind hasValue.
            "qa-schedule-circulation" => new[] { userLevelFilter },
            // An operator filter next to the required one on a review schedule is fine.
            "qa-schedule-floors" => new[] { userDirectionFilter },
            _ => null,
        });

        TemplatePreparationPlan plan = TemplateStandardPlanner.Plan(schedules, new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName });

        QaSchedulePlanStep step = Assert.Single(plan.Schedules);
        Assert.Equal("qa-schedule-circulation", step.Definition.Id);
        Assert.True(step.IsActionable);
        Assert.False(step.HasFilterConflict);
        Assert.Empty(step.UnexpectedFilters);
        Assert.Equal(new[] { "gis_kind|hasValue|" }, step.FiltersToAdd.Select(f => f.CanonicalKey));
    }

    [Fact]
    public void ExceptionSchedule_WithExtraBuiltInFilterIsAConflictNotAPass()
    {
        // A Level filter on "✗ Doors unmapped" hides unmapped doors on other levels, so an empty
        // schedule no longer means every door is mapped.
        List<QaScheduleInfo> schedules = AlignedSchedules(def => def.Id == "qa-exception-doors-unmapped"
            ? new[]
            {
                Shared(GisSharedParameters.GisDoor, "isEmpty"),
                QaScheduleFilterRule.NonShared("Level", "equals", "1FL"),
            }
            : null);

        TemplatePreparationPlan plan = TemplateStandardPlanner.Plan(schedules, new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName });

        QaSchedulePlanStep step = Assert.Single(plan.Schedules);
        Assert.True(step.HasFilterConflict);
        Assert.False(step.IsActionable);
        Assert.Empty(step.FiltersToAdd);
        Assert.Contains(step.UnexpectedFilters, f => f.Parameter == "Level");
        Assert.False(plan.HasActionableSteps);
        Assert.DoesNotContain(TemplateStandardPlanner.Describe(plan), l => l.Contains(TemplateStandardDefinitions.DoorsUnmappedScheduleName));

        ProjectReadinessReport report = ProjectReadinessEvaluator.Evaluate(Snapshot(schedules));
        ReadinessCheckItem item = Assert.Single(report.Groups.SelectMany(g => g.Items), i => i.Id == "qa-exception-doors-unmapped");
        Assert.Equal(ReadinessCheckStatus.Fail, item.Status);
        Assert.Equal(ReadinessActionKind.None, item.Action);
        Assert.Contains("Level", item.Detail);
        Assert.False(report.CanPrepareTemplate);
    }

    [Fact]
    public void ExceptionSchedule_FilterOnSameNamedForeignParameterIsNotTheStandardFilter()
    {
        Guid foreign = Guid.Parse("0f0f0f0f-1111-2222-3333-444444444444");
        List<QaScheduleInfo> schedules = AlignedSchedules(def => def.Id == EscalatorScheduleId
            ? new[]
            {
                new QaScheduleFilterRule(GisSharedParameters.GisKind, "equals", "escalator", foreign),
                Shared(GisSharedParameters.GisDirection, "isEmpty"),
            }
            : null);

        TemplatePreparationPlan plan = TemplateStandardPlanner.Plan(schedules, new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName });

        QaSchedulePlanStep step = Assert.Single(plan.Schedules);
        Assert.True(step.HasFilterConflict);
        Assert.False(step.IsActionable);
        Assert.Contains(step.MissingFilters, f => f.CanonicalKey == "gis_kind|equals|escalator");
        Assert.Contains(step.UnexpectedFilters, f => f.SharedParameterGuid == foreign);
    }

    [Fact]
    public void ExceptionSchedule_FilterWithWrongValueOrOperatorIsAConflict()
    {
        List<QaScheduleInfo> schedules = AlignedSchedules(def => def.Id switch
        {
            EscalatorScheduleId => new[]
            {
                Shared(GisSharedParameters.GisKind, "equals", "elevator"),
                Shared(GisSharedParameters.GisDirection, "isEmpty"),
            },
            MovingWalkwayScheduleId => new[]
            {
                Shared(GisSharedParameters.GisKind, "equals", "moving_walkway"),
                Shared(GisSharedParameters.GisDirection, "GreaterThan"),
            },
            _ => null,
        });

        TemplatePreparationPlan plan = TemplateStandardPlanner.Plan(schedules, new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName });

        Assert.Equal(2, plan.Schedules.Count);
        Assert.All(plan.Schedules, step =>
        {
            Assert.True(step.HasFilterConflict);
            Assert.False(step.IsActionable);
            Assert.Empty(step.FiltersToAdd);
        });
    }

    [Theory]
    [InlineData("Escalator")]
    [InlineData("escalator ")]
    public void ExceptionSchedule_FilterValueMustMatchExactly(string value)
    {
        List<QaScheduleInfo> schedules = AlignedSchedules(def => def.Id == EscalatorScheduleId
            ? new[]
            {
                Shared(GisSharedParameters.GisKind, "equals", value),
                Shared(GisSharedParameters.GisDirection, "isEmpty"),
            }
            : null);

        TemplatePreparationPlan plan = TemplateStandardPlanner.Plan(schedules, new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName });

        QaSchedulePlanStep step = Assert.Single(plan.Schedules);
        Assert.True(step.HasFilterConflict);
        Assert.Contains(step.UnexpectedFilters, f => f.Value == value);
    }

    [Fact]
    public void AlignedSchedules_WithOperatorReviewFilters_PlanNothingAndPassReadiness()
    {
        List<QaScheduleInfo> schedules = AlignedSchedules(def => def.EmptyMeansPass
            ? null
            : def.RequiredFilters.Select(r => Shared(r.Parameter, r.Operator, r.Value))
                .Append(QaScheduleFilterRule.NonShared("Level", "equals", "B1"))
                .ToArray());

        TemplatePreparationPlan plan = TemplateStandardPlanner.Plan(schedules, new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName });
        Assert.True(plan.IsEmpty);

        ProjectReadinessReport report = ProjectReadinessEvaluator.Evaluate(Snapshot(schedules));
        Assert.All(
            report.Groups.SelectMany(g => g.Items).Where(i => TemplateStandardDefinitions.QaSchedules.Any(d => d.Id == i.Id)),
            item => Assert.Equal(ReadinessCheckStatus.Pass, item.Status));
    }

    [Fact]
    public void LegacyCirculationIncompleteSchedule_IsLeftAloneAndTheDirectionSchedulesAreCreated()
    {
        List<QaScheduleInfo> schedules = AlignedSchedules(_ => null)
            .Where(s => s.Name != TemplateStandardDefinitions.EscalatorsMissingDirectionScheduleName
                && s.Name != TemplateStandardDefinitions.MovingWalkwaysMissingDirectionScheduleName)
            .Append(new QaScheduleInfo(
                9001,
                "✗ Circulation incomplete",
                new[] { GisSharedParameters.GisKind, GisSharedParameters.GisDirection },
                string.Empty,
                new[] { Field(GisSharedParameters.GisKind), Field(GisSharedParameters.GisDirection) },
                new[] { Shared(GisSharedParameters.GisKind, "hasValue"), Shared(GisSharedParameters.GisDirection, "isEmpty") }))
            .ToList();

        TemplatePreparationPlan plan = TemplateStandardPlanner.Plan(schedules, new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName });

        Assert.Equal(
            new[] { EscalatorScheduleId, MovingWalkwayScheduleId },
            plan.Schedules.Select(s => s.Definition.Id).OrderBy(x => x, StringComparer.Ordinal));
        Assert.All(plan.Schedules, s => Assert.True(s.CreateSchedule));
        Assert.DoesNotContain(plan.Schedules, s => s.ExistingScheduleId == 9001);
    }

    [Fact]
    public void DirectionSchedule_WithASingleCategoryIsACategoryMismatch()
    {
        List<QaScheduleInfo> schedules = AlignedSchedules(_ => null)
            .Select(s => s.Name == TemplateStandardDefinitions.EscalatorsMissingDirectionScheduleName
                ? new QaScheduleInfo(s.ElementId, s.Name, s.FieldNames, "OST_GenericModel", s.Fields, s.Filters)
                : s)
            .ToList();

        TemplatePreparationPlan plan = TemplateStandardPlanner.Plan(schedules, new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName });

        QaSchedulePlanStep step = Assert.Single(plan.Schedules);
        Assert.True(step.CategoryMismatch);
        Assert.False(step.IsActionable);
    }

    [Fact]
    public void ExceptionKeySchedule_IsATypeConflictThatPrepareTemplateNeverEdits()
    {
        // A Doors key schedule named "✗ Doors unmapped" has the right category and fields, but Revit
        // cannot filter it and it lists key values, not doors. It can never pass and must not be repaired.
        List<QaScheduleInfo> schedules = AlignedSchedules(_ => null)
            .Select(s => s.Name == TemplateStandardDefinitions.DoorsUnmappedScheduleName
                ? new QaScheduleInfo(s.ElementId, s.Name, s.FieldNames, s.CategoryName, s.Fields, Array.Empty<QaScheduleFilterRule>(), isKeySchedule: true, canFilter: false)
                : s)
            .ToList();

        TemplatePreparationPlan plan = TemplateStandardPlanner.Plan(schedules, new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName });

        QaSchedulePlanStep step = Assert.Single(plan.Schedules);
        Assert.Equal("qa-exception-doors-unmapped", step.Definition.Id);
        Assert.Equal(QaScheduleTypeConflict.KeySchedule, step.TypeConflict);
        Assert.False(step.IsActionable);
        Assert.False(step.CreateSchedule);
        Assert.Empty(step.MissingFields);
        Assert.Empty(step.FiltersToAdd);
        Assert.False(plan.HasActionableSteps);
        Assert.Empty(TemplateStandardPlanner.Describe(plan));

        ProjectReadinessReport report = ProjectReadinessEvaluator.Evaluate(Snapshot(schedules));
        ReadinessCheckItem item = Assert.Single(report.Groups.SelectMany(g => g.Items), i => i.Id == "qa-exception-doors-unmapped");
        Assert.Equal(ReadinessCheckStatus.Fail, item.Status);
        Assert.Equal(ReadinessActionKind.None, item.Action);
        Assert.Contains("key schedule", item.Detail);
        Assert.Contains("Rename", item.Detail);
        Assert.False(report.CanPrepareTemplate);
    }

    [Fact]
    public void ReviewKeySchedule_WithMatchingNameCategoryAndFieldsDoesNotPass()
    {
        // Without the type check a Doors key schedule named "Kanizu GIS - Doors" with every field was a pass.
        List<QaScheduleInfo> schedules = AlignedSchedules(_ => null)
            .Select(s => s.Name == TemplateStandardDefinitions.DoorsScheduleName
                ? new QaScheduleInfo(s.ElementId, s.Name, s.FieldNames, s.CategoryName, s.Fields, s.Filters, isKeySchedule: true, canFilter: false)
                : s)
            .ToList();

        TemplatePreparationPlan plan = TemplateStandardPlanner.Plan(schedules, new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName });

        QaSchedulePlanStep step = Assert.Single(plan.Schedules);
        Assert.Equal("qa-schedule-doors", step.Definition.Id);
        Assert.True(step.HasTypeConflict);
        Assert.False(step.IsActionable);

        ProjectReadinessReport report = ProjectReadinessEvaluator.Evaluate(Snapshot(schedules));
        ReadinessCheckItem item = Assert.Single(report.Groups.SelectMany(g => g.Items), i => i.Id == "qa-schedule-doors");
        Assert.Equal(ReadinessCheckStatus.Fail, item.Status);
        Assert.Equal(ReadinessActionKind.None, item.Action);
        Assert.False(report.CanPrepareTemplate);
    }

    [Fact]
    public void KeyScheduleWithMissingFieldsAndFilters_IsNotOfferedARepair()
    {
        // The writer used to add fields before AddFilter threw on the key schedule, so the repair
        // never finished and Prepare Template stayed on offer forever.
        List<QaScheduleInfo> schedules = AlignedSchedules(_ => null)
            .Select(s => s.Name == TemplateStandardDefinitions.CirculationScheduleName
                ? new QaScheduleInfo(s.ElementId, s.Name, Array.Empty<string>(), s.CategoryName, Array.Empty<QaScheduleFieldInfo>(), Array.Empty<QaScheduleFilterRule>(), isKeySchedule: true, canFilter: false)
                : s)
            .ToList();

        TemplatePreparationPlan plan = TemplateStandardPlanner.Plan(schedules, new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName });

        QaSchedulePlanStep step = Assert.Single(plan.Schedules);
        Assert.Equal(QaScheduleTypeConflict.KeySchedule, step.TypeConflict);
        Assert.False(step.IsActionable);
        Assert.Empty(step.MissingFields);
        Assert.Empty(step.FiltersToAdd);
        Assert.False(plan.HasActionableSteps);
    }

    [Fact]
    public void UnfilterableSchedule_IsATypeConflict()
    {
        List<QaScheduleInfo> schedules = AlignedSchedules(_ => null)
            .Select(s => s.Name == TemplateStandardDefinitions.FloorsMissingCategoryScheduleName
                ? new QaScheduleInfo(s.ElementId, s.Name, s.FieldNames, s.CategoryName, s.Fields, Array.Empty<QaScheduleFilterRule>(), canFilter: false)
                : s)
            .ToList();

        TemplatePreparationPlan plan = TemplateStandardPlanner.Plan(schedules, new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName });

        QaSchedulePlanStep step = Assert.Single(plan.Schedules);
        Assert.Equal(QaScheduleTypeConflict.FiltersUnsupported, step.TypeConflict);
        Assert.False(step.IsActionable);

        ProjectReadinessReport report = ProjectReadinessEvaluator.Evaluate(Snapshot(schedules));
        ReadinessCheckItem item = Assert.Single(report.Groups.SelectMany(g => g.Items), i => i.Id == "qa-exception-floors-missing-category");
        Assert.Equal(ReadinessCheckStatus.Fail, item.Status);
        Assert.Equal(ReadinessActionKind.None, item.Action);
        Assert.Contains("Rename", item.Detail);
    }

    [Fact]
    public void RegularSchedules_AreNotTypeConflicts()
    {
        // Regular schedules keep their behaviour: an aligned set plans nothing, and a review schedule
        // with an operator Level filter still gets its missing required filter added.
        TemplatePreparationPlan aligned = TemplateStandardPlanner.Plan(
            AlignedSchedules(_ => null),
            new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName });
        Assert.Empty(aligned.Schedules);

        List<QaScheduleInfo> schedules = AlignedSchedules(def => def.Id == "qa-schedule-circulation"
            ? new[] { QaScheduleFilterRule.NonShared("Level", "equals", "1FL") }
            : null);
        QaSchedulePlanStep step = Assert.Single(
            TemplateStandardPlanner.Plan(schedules, new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName }).Schedules);
        Assert.Equal(QaScheduleTypeConflict.None, step.TypeConflict);
        Assert.True(step.IsActionable);
        Assert.Equal(new[] { "gis_kind|hasValue|" }, step.FiltersToAdd.Select(f => f.CanonicalKey));
    }

    private static QaScheduleDefinition Definition(string id) =>
        Assert.Single(TemplateStandardDefinitions.QaSchedules, s => s.Id == id);

    private static IReadOnlyList<FilterRuleSpec> ToSpecRules(IEnumerable<QaScheduleFilterRule> rules) =>
        rules.Select(r => new FilterRuleSpec(r.Parameter, r.Operator, r.Value)).ToList();

    private static Guid StandardGuid(string name) =>
        GisSharedParameters.TryGet(name, out GisParameterDefinition p) ? p.Guid : throw new InvalidOperationException(name);

    private static QaScheduleFilterRule Shared(string parameter, string op, string value = "") =>
        new(parameter, op, value, StandardGuid(parameter));

    private static QaScheduleFieldInfo Field(string name) =>
        new(name, GisSharedParameters.TryGet(name, out GisParameterDefinition p) ? p.Guid : null);

    private static IEnumerable<QaScheduleFieldInfo> StandardFields(QaScheduleDefinition def) =>
        def.AllSharedParameterFields.Select(Field);

    /// <summary>Every standard schedule as Prepare Template leaves it, with optional filter overrides.</summary>
    private static List<QaScheduleInfo> AlignedSchedules(Func<QaScheduleDefinition, IReadOnlyList<QaScheduleFilterRule>?> overrideFilters) =>
        TemplateStandardDefinitions.QaSchedules
            .Select((def, idx) => new QaScheduleInfo(
                3000 + idx,
                def.Name,
                def.AllSharedParameterFields,
                def.CategoryName,
                StandardFields(def),
                overrideFilters(def) ?? def.RequiredFilters.Select(r => Shared(r.Parameter, r.Operator, r.Value)).ToArray()))
            .ToList();

    private static ReadinessCheckSnapshot Snapshot(IReadOnlyList<QaScheduleInfo> schedules)
    {
        GisToolStandard standard = GisToolStandard.LoadEmbedded();
        return new ReadinessCheckSnapshot
        {
            DocumentTitle = "Synthetic.rvt",
            DocumentPath = @"D:\Synthetic\Synthetic.rvt",
            IsEmptyModel = false,
            StandardVersionText = standard.Version.ToString(),
            BoundParameters = standard.Parameters
                .Select(p => new BoundParameterInfo(p.Name, p.Guid, p.Binding, p.Categories))
                .ToList(),
            Materials = standard.Materials
                .Select((m, idx) => new MaterialInfo(100 + idx, m.Name, m.FillHex))
                .ToList(),
            FloorTypes = standard.FloorTypes
                .Select((ft, idx) => new FloorTypeInfo(200 + idx, ft.Name, ft.GisCategory, ft.GisRestriction, ft.Material))
                .ToList(),
            Schedules = schedules,
            ViewTemplateNames = new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName },
            ProjectCrsEpsgCode = 6677,
            ProjectCrsName = "JGD2011 / Japan Plane Rectangular CS IX",
            IsGeoreferenceVerified = true,
            HostModelId = "synthetic-model-01",
            HasGisAreaScheme = true,
            Levels = new[] { new LevelInfo(501, "1FL", ordinal: 0, shortName: "1F", hasFloors: true) },
        };
    }

    [Fact]
    public void ImportTemplateReadinessEvaluator_AggregatesMissingStructuralColumnsAndExceptionSchedules()
    {
        GisToolStandard standard = GisToolStandard.LoadEmbedded();
        ReadinessCheckSnapshot snapshot = new()
        {
            DocumentTitle = "StationModel.rvt",
            DocumentPath = @"D:\Projects\StationModel.rvt",
            IsEmptyModel = false,
            StandardVersionText = standard.Version.ToString(),
            BoundParameters = standard.Parameters
                .Select(p => new BoundParameterInfo(p.Name, p.Guid, p.Binding, p.Categories))
                .ToList(),
            Materials = standard.Materials
                .Select((m, idx) => new MaterialInfo(100 + idx, m.Name, m.FillHex))
                .ToList(),
            FloorTypes = standard.FloorTypes
                .Select((ft, idx) => new FloorTypeInfo(200 + idx, ft.Name, ft.GisCategory, ft.GisRestriction, ft.Material))
                .ToList(),
            // Only the legacy 3 review schedules exist (missing Columns, Structural Columns, and 3 exception schedules).
            Schedules = TemplateStandardDefinitions.QaSchedules
                .Take(3)
                .Select((s, idx) => new QaScheduleInfo(400 + idx, s.Name, s.RequiredFields, s.CategoryName))
                .ToList(),
            ViewTemplateNames = new[] { TemplateStandardDefinitions.ExportPlanViewTemplateName },
            ProjectCrsEpsgCode = 6677,
            ProjectCrsName = "JGD2011 / Japan Plane Rectangular CS IX",
            IsGeoreferenceVerified = true,
            HostModelId = "station-model-01",
            HasGisAreaScheme = true,
            Levels = new[] { new LevelInfo(501, "1FL", ordinal: 0, shortName: "1F", hasFloors: true) },
        };

        ProjectReadinessReport report = ProjectReadinessEvaluator.Evaluate(snapshot);
        ImportTemplateReadinessSummary summary = ImportTemplateReadinessEvaluator.Summarize(
            snapshot,
            report,
            "path:D:\\PROJECTS\\STATIONMODEL.RVT");

        Assert.Equal(ImportTemplateReadinessStatus.NotPrepared, summary.Status);
        Assert.True(summary.CanPrepareTemplate);
        ImportTemplateReadinessItem qaItem = Assert.Single(summary.MissingItems, i => i.Id == ImportTemplateReadinessEvaluator.ItemQaSchedules);
        Assert.True(qaItem.FixableByPrepare);
        Assert.Contains(TemplateStandardDefinitions.StructuralColumnsScheduleName, qaItem.Detail);
        Assert.Contains(TemplateStandardDefinitions.EscalatorsMissingDirectionScheduleName, qaItem.Detail);
        Assert.Contains(TemplateStandardDefinitions.MovingWalkwaysMissingDirectionScheduleName, qaItem.Detail);
    }
}
