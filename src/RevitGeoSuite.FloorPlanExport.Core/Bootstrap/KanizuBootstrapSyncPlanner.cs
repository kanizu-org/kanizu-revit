using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Storage;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>
/// Pure-C# planner that computes a deterministic, idempotent <see cref="KanizuBootstrapSyncPlan"/>
/// from a validated <see cref="LoadedKanizuBootstrap"/> manifest, user options, and optional
/// existing Revit document snapshot while enforcing P0-1, P0-3, and P0-4 safety guards.
/// </summary>
public static class KanizuBootstrapSyncPlanner
{
    public const string StepTemplate = "1.template";
    public const string StepCoordinates = "2.coordinates";
    public const string StepLevels = "3.levels";
    public const string StepSiteMapDxf = "4.site-map-dxf";
    public const string StepFloorGdbDxfs = "5.floor-gdb-dxfs";
    public const string StepContextBuildings3D = "6.context-buildings-3d";
    public const string StepShellImport = "7.shell-import";
    public const string StepVerticalImport = "8.vertical-import";

    public const double LevelElevationMatchToleranceMeters = 0.01d; // 10 mm
    public const double AnchorProjectedToleranceMeters = 0.0005d;   // 0.5 mm per projected/elevation component
    public const double AnchorAngleToleranceRadians = 1e-8d;        // wrapped angular tolerance
    public const double AnchorGeographicToleranceDegrees = 1e-8d;   // per geographic component

    private const double DegreesToRadiansFactor = Math.PI / 180.0d;

    private static readonly string[] CanonicalStepOrder =
    {
        StepTemplate,
        StepCoordinates,
        StepLevels,
        StepSiteMapDxf,
        StepFloorGdbDxfs,
        StepContextBuildings3D,
        StepShellImport,
        StepVerticalImport,
    };

    /// <summary>
    /// Shared external DXF output directory resolver used by interactive, headless, and RPC sync paths (P0-1).
    /// Defaults to <c>Path.Combine(B.Parent.FullName, B.Name + "-dxf-ref")</c> and rejects any destination
    /// equal to or beneath <paramref name="bootstrapDirectory"/> (including reparse-point escapes).
    /// </summary>
    public static string ResolveDxfOutputDirectory(string bootstrapDirectory, string? explicitDir)
    {
        return KanizuBootstrapDxfPathResolver.ResolveOutputDirectory(bootstrapDirectory, explicitDir);
    }

    /// <summary>
    /// Computes the wrapped angular difference in radians in <c>[0, pi]</c>.
    /// Returns <see cref="double.NaN"/> when either input is non-finite.
    /// </summary>
    public static double WrappedAngleDifferenceRadians(double aRadians, double bRadians)
    {
        if (!IsFinite(aRadians) || !IsFinite(bRadians))
        {
            return double.NaN;
        }

        double diff = (aRadians - bRadians) % (2.0d * Math.PI);
        if (diff > Math.PI)
        {
            diff -= 2.0d * Math.PI;
        }
        else if (diff < -Math.PI)
        {
            diff += 2.0d * Math.PI;
        }

        return Math.Abs(diff);
    }

    /// <summary>
    /// Pure-C# builder and fail-closed validator for live Revit shared-coordinate transform samples (P0-4 / F7).
    /// Fails closed whenever <c>ActiveProjectLocation</c>, <c>SurveyPoint</c>, <c>ProjectPosition</c>, or
    /// <c>SiteLocation</c> is missing (never fabricating zero coordinates!) or when any numeric component
    /// is <c>NaN</c> or infinite.
    /// </summary>
    public static bool TryCreateSampledTransformSnapshot(
        bool hasActiveProjectLocation,
        bool hasSurveyPoint,
        bool hasSurveyPosition,
        bool hasSiteLocation,
        string? activeProjectLocationName,
        string? activeProjectLocationUniqueId,
        double siteLatitudeDeg,
        double siteLongitudeDeg,
        double surveyPointEastWestMeters,
        double surveyPointNorthSouthMeters,
        double surveyPointElevationMeters,
        double surveyPointInternalElevationMeters,
        double trueNorthAngleRadians,
        out SampledSharedCoordinateTransformSnapshot? snapshot,
        out string? error)
    {
        snapshot = null;
        error = null;

        if (!hasActiveProjectLocation)
        {
            error = "Document.ActiveProjectLocation is null.";
            return false;
        }

        if (!hasSurveyPoint)
        {
            error = "BasePoint.GetSurveyPoint(doc) returned null.";
            return false;
        }

        if (!hasSurveyPosition)
        {
            error = "ActiveProjectLocation.GetProjectPosition(surveyPoint.Position) returned null.";
            return false;
        }

        if (!hasSiteLocation)
        {
            error = "Document.SiteLocation is null; refusing to fabricate zero latitude/longitude coordinates.";
            return false;
        }

        SampledSharedCoordinateTransformSnapshot candidate = new()
        {
            ActiveProjectLocationName = activeProjectLocationName ?? string.Empty,
            ActiveProjectLocationUniqueId = activeProjectLocationUniqueId ?? string.Empty,
            SiteLatitudeDeg = siteLatitudeDeg,
            SiteLongitudeDeg = siteLongitudeDeg,
            SurveyPointEastWestMeters = surveyPointEastWestMeters,
            SurveyPointNorthSouthMeters = surveyPointNorthSouthMeters,
            SurveyPointElevationMeters = surveyPointElevationMeters,
            SurveyPointInternalElevationMeters = surveyPointInternalElevationMeters,
            TrueNorthAngleRadians = trueNorthAngleRadians,
        };

        if (!TryValidateTransformSnapshot(candidate, "live shared-coordinate transform", out error))
        {
            return false;
        }

        snapshot = candidate;
        return true;
    }

    /// <summary>
    /// Validates that <paramref name="snapshot"/> is non-null and every numeric component is finite
    /// (<c>!double.IsNaN(v) &amp;&amp; !double.IsInfinity(v)</c>) so non-finite values can never evade
    /// tolerance comparisons (P0-4 / F7).
    /// </summary>
    public static bool TryValidateTransformSnapshot(
        SampledSharedCoordinateTransformSnapshot? snapshot,
        string label,
        out string? error)
    {
        if (snapshot is null)
        {
            error = $"{label} is null.";
            return false;
        }

        List<string> invalid = new();
        CheckFinite(snapshot.SurveyPointEastWestMeters, nameof(snapshot.SurveyPointEastWestMeters), invalid);
        CheckFinite(snapshot.SurveyPointNorthSouthMeters, nameof(snapshot.SurveyPointNorthSouthMeters), invalid);
        CheckFinite(snapshot.SurveyPointElevationMeters, nameof(snapshot.SurveyPointElevationMeters), invalid);
        if (snapshot.SurveyPointInternalElevationMeters.HasValue)
        {
            CheckFinite(snapshot.SurveyPointInternalElevationMeters.Value, nameof(snapshot.SurveyPointInternalElevationMeters), invalid);
        }

        CheckFinite(snapshot.TrueNorthAngleRadians, nameof(snapshot.TrueNorthAngleRadians), invalid);
        CheckFinite(snapshot.SiteLatitudeDeg, nameof(snapshot.SiteLatitudeDeg), invalid);
        CheckFinite(snapshot.SiteLongitudeDeg, nameof(snapshot.SiteLongitudeDeg), invalid);

        if (invalid.Count > 0)
        {
            error = $"{label} contains non-finite numeric component(s): {string.Join(", ", invalid)}.";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>
    /// Validates that <paramref name="anchor"/> is non-null and every numeric component is finite (P0-4 / F7).
    /// </summary>
    public static bool TryValidateAnchorSnapshot(
        AdoptedBootstrapAnchorSnapshot? anchor,
        string label,
        out string? error)
    {
        if (anchor is null)
        {
            error = $"{label} is null.";
            return false;
        }

        List<string> invalid = new();
        CheckFinite(anchor.EastingMeters, nameof(anchor.EastingMeters), invalid);
        CheckFinite(anchor.NorthingMeters, nameof(anchor.NorthingMeters), invalid);
        CheckFinite(anchor.ElevationTpMeters, nameof(anchor.ElevationTpMeters), invalid);
        CheckFinite(anchor.TrueNorthAngleDeg, nameof(anchor.TrueNorthAngleDeg), invalid);
        CheckFinite(anchor.Latitude, nameof(anchor.Latitude), invalid);
        CheckFinite(anchor.Longitude, nameof(anchor.Longitude), invalid);

        if (invalid.Count > 0)
        {
            error = $"{label} contains non-finite numeric component(s): {string.Join(", ", invalid)}.";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>
    /// Validates that incoming manifest <paramref name="anchor"/> is non-null and every numeric component is finite (P0-4 / F7).
    /// </summary>
    public static bool TryValidateIncomingAnchor(
        KanizuBootstrapAnchor? anchor,
        string label,
        out string? error)
    {
        if (anchor is null)
        {
            error = $"{label} is null.";
            return false;
        }

        List<string> invalid = new();
        CheckFinite(anchor.EastingM, nameof(anchor.EastingM), invalid);
        CheckFinite(anchor.NorthingM, nameof(anchor.NorthingM), invalid);
        CheckFinite(anchor.ElevationTpM, nameof(anchor.ElevationTpM), invalid);
        CheckFinite(anchor.TrueNorthAngleDeg, nameof(anchor.TrueNorthAngleDeg), invalid);
        CheckFinite(anchor.Latitude, nameof(anchor.Latitude), invalid);
        CheckFinite(anchor.Longitude, nameof(anchor.Longitude), invalid);

        if (invalid.Count > 0)
        {
            error = $"{label} contains non-finite numeric component(s): {string.Join(", ", invalid)}.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private static void CheckFinite(double value, string name, List<string> invalid)
    {
        if (!IsFinite(value))
        {
            invalid.Add($"{name}={value.ToString(CultureInfo.InvariantCulture)}");
        }
    }

    /// <summary>
    /// Inspects all P0-3 and P0-4 safety guards and explicit authorization requirements without throwing
    /// for flag-gated changes, enabling interactive dialogs to present existing vs incoming values
    /// before execution.
    /// </summary>
    public static IReadOnlyList<BootstrapAuthorizationRequirement> InspectAuthorizationRequirements(
        LoadedKanizuBootstrap loaded,
        KanizuBootstrapSyncOptions? options = null,
        KanizuBootstrapExistingDocumentState? existingDocument = null)
    {
        if (loaded is null)
        {
            throw new ArgumentNullException(nameof(loaded));
        }

        KanizuBootstrapSyncOptions effectiveOptions = options ?? new KanizuBootstrapSyncOptions();
        KanizuBootstrapManifest manifest = loaded.Manifest;
        List<BootstrapAuthorizationRequirement> requirements = new();

        ValidateProjectIdentityAndModelId(manifest, effectiveOptions, existingDocument, requirements);
        BootstrapCoordinateSetupPlan coordinatePlan = EvaluateCoordinateAndDriftGuards(manifest, effectiveOptions, existingDocument, requirements, out _);
        MatchAndValidateLevels(manifest, coordinatePlan, effectiveOptions, existingDocument, requirements);

        return Array.AsReadOnly(requirements.ToArray());
    }

    /// <summary>
    /// Enforces fail-closed validation on <c>NewKanizuProjectBootstrapper</c> results so stale-identity,
    /// readiness, or initialization failures are never ignored or bypassed by falling back to raw
    /// <c>NewProjectDocument</c>.
    /// </summary>
    public static void EnsureStarterKitInitializationSucceeded(
        bool documentCreated,
        bool succeeded,
        string? mintedModelId,
        ProjectInitializationReadinessSummary? postInitReadiness,
        IEnumerable<string>? warnings = null,
        ResolvedTemplateSeed? resolvedTemplateSeed = null)
    {
        List<string> failures = new();
        // A project that failed initialization is closed by the bootstrapper, so a missing document is a
        // failure of its own only when initialization reported success.
        if (!documentCreated && succeeded)
        {
            failures.Add("StarterKit did not return a Revit document.");
        }

        if (resolvedTemplateSeed is not null && !resolvedTemplateSeed.IsStarterKit)
        {
            failures.Add(
                $"Resolved template seed is not a verified Kanizu Starter Kit: {resolvedTemplateSeed.DescribeEn()}"
                + (string.IsNullOrWhiteSpace(resolvedTemplateSeed.Path) ? "." : $" (path='{resolvedTemplateSeed.Path}')."));
        }

        if (!succeeded)
        {
            failures.Add("StarterKit reported Succeeded=false.");
        }

        if (postInitReadiness is not null && !postInitReadiness.IsReady)
        {
            string failedChecks = string.Join(
                "; ",
                postInitReadiness.Items
                    .Where(i => i.Status == ProjectInitializationCheckStatus.Fail)
                    .Select(i => $"{i.Code}: {i.DetailEn}"));
            failures.Add(string.IsNullOrWhiteSpace(failedChecks)
                ? $"Post-init readiness failed ({postInitReadiness.FailCount} failure(s))."
                : $"Post-init readiness failed ({failedChecks}).");
        }

        if (string.IsNullOrWhiteSpace(mintedModelId))
        {
            failures.Add("StarterKit did not mint a valid ModelId.");
        }

        if (failures.Count > 0)
        {
            string seedPrefix = resolvedTemplateSeed is not null
                ? $"Template seed: {resolvedTemplateSeed.DescribeEn()}. "
                : string.Empty;
            string warnSuffix = warnings is not null
                ? string.Join(" | ", warnings.Where(w => !string.IsNullOrWhiteSpace(w)).Take(3))
                : string.Empty;
            string detail = seedPrefix + string.Join(" ", failures)
                + (string.IsNullOrWhiteSpace(warnSuffix) ? string.Empty : $" Warnings: {warnSuffix}");
            throw new KanizuBootstrapPreflightException(
                "BS-STARTER-INIT",
                $"Kanizu StarterKit project initialization failed; refusing to fall back to raw NewProjectDocument: {detail}");
        }
    }

    /// <summary>
    /// Verifies post-sync template readiness on a newly created project before <c>TransactionGroup.Assimilate()</c>:
    /// checks all 19 frozen shared-parameter bindings by GUID, strict GUID readback of Project Information
    /// (<c>gis_model_role</c>, <c>gis_kit_version</c>, <c>gis_standard_version</c>), expected required Starter Kit
    /// families loaded, and real non-template FloorPlan <c>GIS_*</c> export views with the canonical
    /// <c>GIS Export</c> view template on every bound/required level.
    /// </summary>
    public static void VerifyFinalCreatedProjectReadiness(
        IReadOnlyList<BootstrapLevelSyncItem> plannedLevels,
        IReadOnlyList<PersistedBootstrapLevelBinding> persistedBindings,
        IReadOnlyList<BoundParameterInfo> boundParameters,
        ObservedProjectInfoGuidReadback? projectInfoReadback,
        IReadOnlyList<string> loadedFamilyNames,
        IReadOnlyList<ObservedGisExportViewInfo> observedExportViews,
        GisToolStandard? standard = null,
        StarterKitSpec? kitSpec = null)
    {
        if (plannedLevels is null)
        {
            throw new ArgumentNullException(nameof(plannedLevels));
        }

        if (persistedBindings is null)
        {
            throw new ArgumentNullException(nameof(persistedBindings));
        }

        if (boundParameters is null)
        {
            throw new ArgumentNullException(nameof(boundParameters));
        }

        if (loadedFamilyNames is null)
        {
            throw new ArgumentNullException(nameof(loadedFamilyNames));
        }

        if (observedExportViews is null)
        {
            throw new ArgumentNullException(nameof(observedExportViews));
        }

        GisToolStandard effectiveStandard = standard ?? GisToolStandard.LoadEmbedded();
        List<string> errors = new();

        // 1. All 19 frozen shared-parameter bindings by exact GUID, binding kind, and categories
        Dictionary<string, BoundParameterInfo> boundByName = new(StringComparer.Ordinal);
        foreach (BoundParameterInfo bp in boundParameters)
        {
            if (bp != null && !string.IsNullOrWhiteSpace(bp.Name) && !boundByName.ContainsKey(bp.Name))
            {
                boundByName[bp.Name] = bp;
            }
        }

        List<string> paramIssues = new();
        foreach (GisParameterDefinition def in effectiveStandard.Parameters)
        {
            if (!boundByName.TryGetValue(def.Name, out BoundParameterInfo? bound))
            {
                paramIssues.Add($"{def.Name} (missing)");
                continue;
            }

            if (bound.Guid != def.Guid)
            {
                paramIssues.Add($"{def.Name} (GUID mismatch: expected {def.Guid:D}, actual {(bound.Guid.HasValue ? bound.Guid.Value.ToString("D") : "none")})");
            }

            if (bound.Binding != def.Binding)
            {
                paramIssues.Add($"{def.Name} (binding mismatch: expected {def.Binding}, actual {bound.Binding})");
            }

            if (def.Categories.Except(bound.Categories, StringComparer.Ordinal).Any())
            {
                paramIssues.Add($"{def.Name} (missing categories)");
            }
        }

        if (paramIssues.Count > 0)
        {
            errors.Add($"Shared parameter GUID bindings failed: {string.Join(", ", paramIssues)}.");
        }

        // 2. Project Information strict GUID readback
        if (projectInfoReadback is null)
        {
            errors.Add("Project Information strict GUID readback was not collected.");
        }
        else
        {
            if (!projectInfoReadback.HasModelRoleByGuid
                || !string.Equals(
                    ShowcaseExportGuard.NormalizeModelRole(projectInfoReadback.ModelRole),
                    ShowcaseExportGuard.AuthoringModelRole,
                    StringComparison.Ordinal))
            {
                errors.Add($"Project Information gis_model_role GUID readback failed (found='{projectInfoReadback.ModelRole}', byGuid={projectInfoReadback.HasModelRoleByGuid}).");
            }

            if (!projectInfoReadback.HasKitVersionByGuid || string.IsNullOrWhiteSpace(projectInfoReadback.KitVersion))
            {
                errors.Add($"Project Information gis_kit_version GUID readback failed (found='{projectInfoReadback.KitVersion}', byGuid={projectInfoReadback.HasKitVersionByGuid}).");
            }

            if (!projectInfoReadback.HasStandardVersionByGuid
                || !int.TryParse((projectInfoReadback.StandardVersion ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int stdVer)
                || stdVer < 3)
            {
                errors.Add($"Project Information gis_standard_version GUID readback failed (found='{projectInfoReadback.StandardVersion}', byGuid={projectInfoReadback.HasStandardVersionByGuid}).");
            }
        }

        // 3. Expected required Starter Kit families loaded
        IReadOnlyList<string> expectedFamilies = TemplateSeedResolver.GetExpectedRequiredFamilyNames(kitSpec);
        HashSet<string> loadedSet = new(
            loadedFamilyNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()),
            StringComparer.OrdinalIgnoreCase);
        List<string> missingFamilies = expectedFamilies.Where(f => !loadedSet.Contains(f)).ToList();
        if (missingFamilies.Count > 0)
        {
            errors.Add($"Missing {missingFamilies.Count}/{expectedFamilies.Count} required Starter Kit family(ies): {string.Join(", ", missingFamilies)}.");
        }

        // 4. Real non-template FloorPlan GIS_* export views with canonical GIS Export template on every bound level
        Dictionary<string, long> levelElementIdByManifestId = new(StringComparer.OrdinalIgnoreCase);
        foreach (PersistedBootstrapLevelBinding binding in persistedBindings)
        {
            if (!string.IsNullOrWhiteSpace(binding.ManifestLevelId) && binding.RevitLevelElementId > 0)
            {
                levelElementIdByManifestId[binding.ManifestLevelId.Trim()] = binding.RevitLevelElementId;
            }
        }

        List<ObservedGisExportViewInfo> realGisFloorPlans = observedExportViews
            .Where(v => v != null && !v.IsTemplate && v.IsFloorPlan && v.ViewName.StartsWith(GisModelFile.GisViewPrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();

        List<string> missingViews = new();
        List<string> untemplatedViews = new();
        foreach (BootstrapLevelSyncItem level in plannedLevels)
        {
            bool hasBoundId = levelElementIdByManifestId.TryGetValue(level.LevelId.Trim(), out long levelElemId);
            List<ObservedGisExportViewInfo> matching = realGisFloorPlans
                .Where(v =>
                    v.GenLevelElementId.HasValue
                    && (hasBoundId
                        ? v.GenLevelElementId.Value == levelElemId
                        : string.Equals(v.GenLevelName, level.Name, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (matching.Count == 0)
            {
                missingViews.Add(level.Name);
            }
            else if (!matching.Any(v => NewKanizuProjectPlanner.IsCanonicalExportViewTemplateName(v.AppliedViewTemplateName)))
            {
                untemplatedViews.Add($"{level.Name} ({string.Join(", ", matching.Select(m => m.ViewName))})");
            }
        }

        if (missingViews.Count > 0)
        {
            errors.Add($"Missing real non-template GIS_* FloorPlan export view on required level(s): {string.Join(", ", missingViews)}.");
        }

        if (untemplatedViews.Count > 0)
        {
            errors.Add($"GIS_* export view(s) missing canonical '{TemplateStandardDefinitions.ExportPlanViewTemplateName}' view template on level(s): {string.Join(", ", untemplatedViews)}.");
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                "Final state verification failed (created project template readiness): " + string.Join(" ", errors));
        }
    }

    /// <summary>
    /// Validates the outcome of writing a required level metadata parameter (<c>level_id</c>,
    /// <c>short_name</c>, or <c>ordinal</c>). Throws immediately if the parameter is missing,
    /// read-only, has an incompatible storage type, or <c>Parameter.Set(...)</c> returned <c>false</c>.
    /// </summary>
    public static void VerifyRequiredParameterWrite(
        string levelName,
        long levelElementId,
        string parameterName,
        bool parameterFound,
        bool isReadOnly,
        bool storageTypeCompatible,
        string expectedStorageType,
        string actualStorageType,
        bool setSucceeded)
    {
        if (!parameterFound)
        {
            throw new InvalidOperationException(
                $"Required level metadata parameter '{parameterName}' is missing on level '{levelName}' (#{levelElementId}).");
        }

        if (isReadOnly)
        {
            throw new InvalidOperationException(
                $"Required level metadata parameter '{parameterName}' on level '{levelName}' (#{levelElementId}) is read-only.");
        }

        if (!storageTypeCompatible)
        {
            throw new InvalidOperationException(
                $"Required level metadata parameter '{parameterName}' on level '{levelName}' (#{levelElementId}) has incompatible storage type '{actualStorageType}' (expected {expectedStorageType}).");
        }

        if (!setSucceeded)
        {
            throw new InvalidOperationException(
                $"Revit Parameter.Set returned false while writing required level metadata '{parameterName}' on level '{levelName}' (#{levelElementId}).");
        }
    }

    /// <summary>
    /// Verifies readback of all bound level metadata (<c>level_id</c>, <c>short_name</c>, <c>ordinal</c>)
    /// after level synchronization and before TransactionGroup assimilation / <c>Succeeded = true</c>.
    /// </summary>
    public static void VerifyFinalLevelMetadataReadback(
        IReadOnlyList<BootstrapLevelSyncItem> plannedLevels,
        IReadOnlyList<PersistedBootstrapLevelBinding> persistedBindings,
        IReadOnlyList<ExistingBootstrapLevelSnapshot> actualLevels)
    {
        if (plannedLevels is null)
        {
            throw new ArgumentNullException(nameof(plannedLevels));
        }

        if (persistedBindings is null)
        {
            throw new ArgumentNullException(nameof(persistedBindings));
        }

        if (actualLevels is null)
        {
            throw new ArgumentNullException(nameof(actualLevels));
        }

        Dictionary<string, PersistedBootstrapLevelBinding> bindingByManifestId = new(StringComparer.OrdinalIgnoreCase);
        foreach (PersistedBootstrapLevelBinding binding in persistedBindings)
        {
            if (!string.IsNullOrWhiteSpace(binding.ManifestLevelId))
            {
                bindingByManifestId[binding.ManifestLevelId.Trim()] = binding;
            }
        }

        Dictionary<string, ExistingBootstrapLevelSnapshot> levelByUniqueId = new(StringComparer.Ordinal);
        Dictionary<long, ExistingBootstrapLevelSnapshot> levelByElementId = new();
        foreach (ExistingBootstrapLevelSnapshot lvl in actualLevels)
        {
            if (!string.IsNullOrWhiteSpace(lvl.UniqueId))
            {
                levelByUniqueId[lvl.UniqueId!.Trim()] = lvl;
            }

            levelByElementId[lvl.ElementId] = lvl;
        }

        List<string> errors = new();
        foreach (BootstrapLevelSyncItem planned in plannedLevels)
        {
            string expectedId = planned.LevelId.Trim();
            string expectedShortName = planned.Name.Trim();
            int expectedOrdinal = planned.Ordinal;

            if (!bindingByManifestId.TryGetValue(expectedId, out PersistedBootstrapLevelBinding? binding))
            {
                errors.Add($"Missing persisted level binding for manifest level '{expectedShortName}' ({expectedId}).");
                continue;
            }

            ExistingBootstrapLevelSnapshot? actual = null;
            if (!string.IsNullOrWhiteSpace(binding.RevitLevelUniqueId))
            {
                levelByUniqueId.TryGetValue(binding.RevitLevelUniqueId.Trim(), out actual);
            }

            if (actual is null && binding.RevitLevelElementId > 0)
            {
                levelByElementId.TryGetValue(binding.RevitLevelElementId, out actual);
            }

            if (actual is null)
            {
                errors.Add(
                    $"Bound Revit level for '{expectedShortName}' ({expectedId}, uid='{binding.RevitLevelUniqueId}', id=#{binding.RevitLevelElementId}) was not found during final verification.");
                continue;
            }

            string actualLevelId = (actual.GisLevelId ?? string.Empty).Trim();
            if (!string.Equals(actualLevelId, expectedId, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add(
                    $"Level '{actual.Name}' (#{actual.ElementId}) level_id readback mismatch: expected '{expectedId}', actual '{actualLevelId}'.");
            }

            string actualShortName = (actual.GisShortName ?? string.Empty).Trim();
            if (!string.Equals(actualShortName, expectedShortName, StringComparison.Ordinal))
            {
                errors.Add(
                    $"Level '{actual.Name}' (#{actual.ElementId}) short_name readback mismatch: expected '{expectedShortName}', actual '{actualShortName}'.");
            }

            if (!actual.GisOrdinal.HasValue || actual.GisOrdinal.Value != expectedOrdinal)
            {
                errors.Add(
                    $"Level '{actual.Name}' (#{actual.ElementId}) ordinal readback mismatch: expected {expectedOrdinal}, actual {(actual.GisOrdinal.HasValue ? actual.GisOrdinal.Value.ToString(CultureInfo.InvariantCulture) : "(empty)")}.");
            }
        }

        if (errors.Count > 0)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-VERIFY-LVL-META",
                "Final state verification failed on required level metadata readback: " + string.Join(" ", errors));
        }
    }

    /// <summary>
    /// Computes the next persisted adopted anchor and sampled transform baseline for
    /// <see cref="KanizuBootstrapSyncState"/>.
    /// When placement is skipped (<see cref="BootstrapCoordinateAction.SkipUnchangedAdoptedFrame"/>),
    /// preserves the ORIGINAL persisted adopted anchor and sampled transform baseline verbatim so sub-tolerance
    /// drifts (e.g. 0.4 mm + 0.4 mm) can never creep past the 0.5 mm guard undetected.
    /// Updates the baseline ONLY on initial adoption or an explicitly authorized re-anchor / CRS update.
    /// A preserved baseline persisted before the survey point's internal Z was recorded gets only that value from
    /// the live sample: this sync placed its levels on that Z, so the next sync must see a later vertical move.
    /// </summary>
    public static (AdoptedBootstrapAnchorSnapshot AdoptedAnchor, SampledSharedCoordinateTransformSnapshot AdoptedTransform)
        ResolveNextPersistedBaseline(
            BootstrapCoordinateSetupPlan coordPlan,
            KanizuBootstrapSyncState? existingSyncState,
            SampledSharedCoordinateTransformSnapshot? currentLiveTransform)
    {
        if (coordPlan is null)
        {
            throw new ArgumentNullException(nameof(coordPlan));
        }

        if (coordPlan.Action == BootstrapCoordinateAction.SkipUnchangedAdoptedFrame
            && existingSyncState?.AdoptedAnchor is not null
            && existingSyncState.AdoptedTransform is not null)
        {
            if (!TryValidateAnchorSnapshot(existingSyncState.AdoptedAnchor, "persisted adopted anchor", out string? anchorErr))
            {
                throw new KanizuBootstrapPreflightException("BS-DRIFT-SAMPLE-FAILED", anchorErr!);
            }

            SampledSharedCoordinateTransformSnapshot preserved = PreserveTransform(existingSyncState.AdoptedTransform, currentLiveTransform);
            if (!TryValidateTransformSnapshot(preserved, "persisted adopted transform", out string? transformErr))
            {
                throw new KanizuBootstrapPreflightException("BS-DRIFT-SAMPLE-FAILED", transformErr!);
            }

            return (CloneAnchor(existingSyncState.AdoptedAnchor), preserved);
        }

        if (coordPlan.Action == BootstrapCoordinateAction.SkipUnchangedAdoptedFrame)
        {
            AdoptedBootstrapAnchorSnapshot preservedOrInitialAnchor = existingSyncState?.AdoptedAnchor is not null
                ? CloneAnchor(existingSyncState.AdoptedAnchor)
                : BuildAnchorFromPlan(coordPlan, existingSyncState?.AdoptedAnchor?.AnchorRevision);

            if (!TryValidateAnchorSnapshot(preservedOrInitialAnchor, "adopted anchor", out string? anchorErr))
            {
                throw new KanizuBootstrapPreflightException("BS-DRIFT-SAMPLE-FAILED", anchorErr!);
            }

            SampledSharedCoordinateTransformSnapshot preservedOrInitialTransform =
                existingSyncState?.AdoptedTransform is not null
                    ? PreserveTransform(existingSyncState.AdoptedTransform, currentLiveTransform)
                    : currentLiveTransform is not null
                        ? CloneTransform(currentLiveTransform)
                        : throw new KanizuBootstrapPreflightException(
                            "BS-DRIFT-SAMPLE-FAILED",
                            "Could not sample active ProjectLocation shared-coordinate transform while adopting initial baseline.");

            if (!TryValidateTransformSnapshot(preservedOrInitialTransform, "adopted transform", out string? transformErr))
            {
                throw new KanizuBootstrapPreflightException("BS-DRIFT-SAMPLE-FAILED", transformErr!);
            }

            return (preservedOrInitialAnchor, preservedOrInitialTransform);
        }

        if (currentLiveTransform is null)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-DRIFT-SAMPLE-FAILED",
                "Could not sample active ProjectLocation shared-coordinate transform after placement.");
        }

        if (!TryValidateTransformSnapshot(currentLiveTransform, "live shared-coordinate transform", out string? liveErr))
        {
            throw new KanizuBootstrapPreflightException("BS-DRIFT-SAMPLE-FAILED", liveErr!);
        }

        AdoptedBootstrapAnchorSnapshot nextAnchor = BuildAnchorFromPlan(coordPlan, existingSyncState?.AdoptedAnchor?.AnchorRevision);
        if (!TryValidateAnchorSnapshot(nextAnchor, "adopted anchor", out string? nextAnchorErr))
        {
            throw new KanizuBootstrapPreflightException("BS-DRIFT-SAMPLE-FAILED", nextAnchorErr!);
        }

        return (nextAnchor, CloneTransform(currentLiveTransform));
    }

    private static AdoptedBootstrapAnchorSnapshot BuildAnchorFromPlan(
        BootstrapCoordinateSetupPlan coordPlan,
        int? fallbackRevision) =>
        new()
        {
            ProjectEpsg = coordPlan.ProjectEpsg,
            VerticalDatumEpsg = coordPlan.VerticalDatumEpsg,
            NorthReference = coordPlan.NorthReference,
            CombinedScaleFactor = coordPlan.CombinedScaleFactor,
            MeridianConvergenceRad = coordPlan.MeridianConvergenceRad,
            AnchorRevision = coordPlan.AnchorRevision ?? fallbackRevision,
            Latitude = coordPlan.Latitude,
            Longitude = coordPlan.Longitude,
            EastingMeters = coordPlan.EastingMeters,
            NorthingMeters = coordPlan.NorthingMeters,
            ElevationTpMeters = coordPlan.ElevationTpMeters,
            TrueNorthAngleDeg = coordPlan.TrueNorthAngleDeg,
        };

    private static AdoptedBootstrapAnchorSnapshot CloneAnchor(AdoptedBootstrapAnchorSnapshot src) =>
        new()
        {
            ProjectEpsg = src.ProjectEpsg,
            VerticalDatumEpsg = src.VerticalDatumEpsg,
            NorthReference = src.NorthReference,
            CombinedScaleFactor = src.CombinedScaleFactor,
            MeridianConvergenceRad = src.MeridianConvergenceRad,
            AnchorRevision = src.AnchorRevision,
            Latitude = src.Latitude,
            Longitude = src.Longitude,
            EastingMeters = src.EastingMeters,
            NorthingMeters = src.NorthingMeters,
            ElevationTpMeters = src.ElevationTpMeters,
            TrueNorthAngleDeg = src.TrueNorthAngleDeg,
        };

    private static SampledSharedCoordinateTransformSnapshot PreserveTransform(
        SampledSharedCoordinateTransformSnapshot persisted,
        SampledSharedCoordinateTransformSnapshot? live)
    {
        SampledSharedCoordinateTransformSnapshot preserved = CloneTransform(persisted);
        preserved.SurveyPointInternalElevationMeters ??= live?.SurveyPointInternalElevationMeters;
        return preserved;
    }

    private static SampledSharedCoordinateTransformSnapshot CloneTransform(SampledSharedCoordinateTransformSnapshot src) =>
        new()
        {
            ActiveProjectLocationName = src.ActiveProjectLocationName,
            ActiveProjectLocationUniqueId = src.ActiveProjectLocationUniqueId,
            SiteLatitudeDeg = src.SiteLatitudeDeg,
            SiteLongitudeDeg = src.SiteLongitudeDeg,
            SurveyPointEastWestMeters = src.SurveyPointEastWestMeters,
            SurveyPointNorthSouthMeters = src.SurveyPointNorthSouthMeters,
            SurveyPointElevationMeters = src.SurveyPointElevationMeters,
            SurveyPointInternalElevationMeters = src.SurveyPointInternalElevationMeters,
            TrueNorthAngleRadians = src.TrueNorthAngleRadians,
        };

    /// <summary>
    /// Read-only preview of syncing into an open document, running the same preflight the coordinator runs before
    /// it mutates: the DXF destination check, handover validation (which supplies level <c>sync.adopts</c>), the
    /// shared planning of <see cref="PlanAgainstDocument"/>, and the handover model check.
    /// </summary>
    public static KanizuBootstrapSyncPlan PreviewSyncIntoOpenDocument(
        LoadedKanizuBootstrap loaded,
        KanizuBootstrapSyncOptions options,
        KanizuBootstrapExistingDocumentState existingState) =>
        PreviewSyncIntoOpenDocument(loaded, options, existingState, null, null);

    public static KanizuBootstrapSyncPlan PreviewSyncIntoOpenDocument(
        LoadedKanizuBootstrap loaded,
        KanizuBootstrapSyncOptions options,
        KanizuBootstrapExistingDocumentState existingState,
        KanizuSyncBindingStorePayload? existingV2Bindings,
        Func<string, LiveRevitElementDescriptor?>? resolveLiveElementByUniqueId)
    {
        if (loaded is null)
        {
            throw new ArgumentNullException(nameof(loaded));
        }

        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }

        ResolveDxfOutputDirectory(loaded.Paths.BootstrapDirectory, options.DxfOutputDirectory);
        KanizuBootstrapHandoverPreflightResult preflight = KanizuBootstrapHandoverPreflight.Validate(loaded, options);
        KanizuBootstrapSyncPlan plan = PlanAgainstDocument(loaded, options, existingState, preflight);
        KanizuBootstrapHandoverPreflight.ValidateHandoverModelsAgainstTarget(preflight, existingState.ExistingModelId, createsNewProject: false);
        if ((preflight.HasShellV2 || preflight.HasVerticalV2) && existingV2Bindings is not null && resolveLiveElementByUniqueId is not null)
        {
            var bindings = existingV2Bindings.Clone();
            plan.HandoverFrame.StampUnrecordedBindings(bindings);
            return plan.WithV2Plans(KanizuBootstrapHandoverPreflight.PlanV2Handovers(plan, preflight,
                loaded.Manifest.StationUuid, existingState.ExistingModelId, existingState.ExistingLevels, bindings,
                resolveLiveElementByUniqueId, options.AllowPlannedDeletions,
                existingState.HasEstablishedStreamIdentity(loaded.Manifest.StationUuid), allowBlockedDeletionPreview: true));
        }
        return plan;
    }

    /// <summary>
    /// Plans a sync against an existing document exactly as the coordinator executes it: v2 level
    /// <c>sync.adopts</c> from handover preflight are merged into <paramref name="existingState"/>, and the plan
    /// options are the coordinator's. The RPC review and the execution both call this, so the reviewed level
    /// actions are the executed ones. A project created from a template passes the <paramref name="openedTemplateSeed"/>
    /// Revit opened and the Starter Kit bootstrapper inspected; the plan reports that seed instead of guessing from its file name.
    /// </summary>
    public static KanizuBootstrapSyncPlan PlanAgainstDocument(
        LoadedKanizuBootstrap loaded,
        KanizuBootstrapSyncOptions options,
        KanizuBootstrapExistingDocumentState existingState,
        KanizuBootstrapHandoverPreflightResult preflightHandovers,
        bool createdFromTemplate = false,
        ResolvedTemplateSeed? openedTemplateSeed = null)
    {
        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }

        if (existingState is null)
        {
            throw new ArgumentNullException(nameof(existingState));
        }

        if (preflightHandovers is null)
        {
            throw new ArgumentNullException(nameof(preflightHandovers));
        }

        foreach (KeyValuePair<string, string> adopt in preflightHandovers.LevelAdoptsByManifestLevelId)
        {
            existingState.LevelAdoptsByManifestLevelId[adopt.Key] = adopt.Value;
        }

        KanizuBootstrapSyncOptions planOptions = new()
        {
            Mode = createdFromTemplate ? KanizuBootstrapSyncMode.CreateNewProject : KanizuBootstrapSyncMode.SyncIntoOpenDocument,
            ExplicitTemplatePath = openedTemplateSeed?.Path ?? options.ExplicitTemplatePath,
            ProjectTemplatesDirectory = options.ProjectTemplatesDirectory,
            PreferJapaneseTemplates = options.PreferJapaneseTemplates,
            DxfOutputDirectory = options.DxfOutputDirectory,
            SaveAsRvtPath = options.SaveAsRvtPath,
            IncludeSiteMapDxf = options.IncludeSiteMapDxf,
            IncludeFloorGdbDxfs = options.IncludeFloorGdbDxfs,
            IncludeContextBuildings3D = options.IncludeContextBuildings3D,
            IncludeShellImport = options.IncludeShellImport,
            IncludeVerticalImport = options.IncludeVerticalImport,
            AllowProjectAdoption = options.AllowProjectAdoption,
            AllowPlannedDeletions = !createdFromTemplate && options.AllowPlannedDeletions,
            AllowCrsChange = options.AllowCrsChange,
            AllowLevelMetadataOverwrite = options.AllowLevelMetadataOverwrite,
            AllowReanchor = options.AllowReanchor,
            ContextBuildingsOptions = options.ContextBuildingsOptions ?? new ContextBuildingsPlanOptions(),
        };

        return Plan(loaded, planOptions, existingState, openedTemplateSeed: openedTemplateSeed);
    }

    /// <summary>
    /// Computes the ordered bootstrap sync execution plan.
    /// Enforces P0-1 external DXF path isolation, P0-3 identity/CRS/level-metadata guards, and P0-4
    /// anchor-drift guards before returning an executable plan.
    /// Optionally pass <paramref name="siteMapGeoJsonContentOverride"/> for pure in-memory testing
    /// without reading <c>site-map.geojson</c> from disk.
    /// </summary>
    public static KanizuBootstrapSyncPlan Plan(
        LoadedKanizuBootstrap loaded,
        KanizuBootstrapSyncOptions? options = null,
        KanizuBootstrapExistingDocumentState? existingDocument = null,
        string? siteMapGeoJsonContentOverride = null,
        ResolvedTemplateSeed? openedTemplateSeed = null)
    {
        if (loaded is null)
        {
            throw new ArgumentNullException(nameof(loaded));
        }

        KanizuBootstrapSyncOptions effectiveOptions = options ?? new KanizuBootstrapSyncOptions();
        KanizuBootstrapManifest manifest = loaded.Manifest;
        KanizuBootstrapResolvedPaths paths = loaded.Paths;
        List<string> warnings = new(loaded.Warnings);

        // P0-1: Resolve & validate external DXF output directory (rejects paths equal to or beneath B and reparse escapes).
        string dxfOutputDir = ResolveDxfOutputDirectory(paths.BootstrapDirectory, effectiveOptions.DxfOutputDirectory);

        // P0-3 & P0-4: Evaluate all identity, CRS, anchor-drift, and level-matching/metadata guards.
        List<BootstrapAuthorizationRequirement> requirements = new();
        ValidateProjectIdentityAndModelId(manifest, effectiveOptions, existingDocument, requirements);
        BootstrapCoordinateSetupPlan coordinatePlan = EvaluateCoordinateAndDriftGuards(
            manifest,
            effectiveOptions,
            existingDocument,
            requirements,
            out List<string> coordWarnings);
        List<BootstrapLevelSyncItem> levelPlans = MatchAndValidateLevels(
            manifest,
            coordinatePlan,
            effectiveOptions,
            existingDocument,
            requirements);

        EnforceAuthorizationRequirements(requirements, effectiveOptions);
        warnings.AddRange(coordWarnings);

        // Step 1: Template resolution
        BootstrapTemplatePlan templatePlan = PlanTemplate(effectiveOptions, openedTemplateSeed, warnings);

        // Step 4: Site Map DXF plan (ImportPlacement.Shared, ThisViewOnly = false)
        List<string> legacyFilesForCleanup = new();
        BootstrapLevelSyncItem? siteTargetLevel = SelectSiteTargetLevel(levelPlans, manifest);
        BootstrapDxfLinkPlan siteMapDxfPlan = PlanSiteMapDxf(
            paths,
            dxfOutputDir,
            siteTargetLevel,
            effectiveOptions,
            existingDocument,
            legacyFilesForCleanup);

        // Step 5: Per-floor 2D GDB Reference DXFs (ImportPlacement.Shared, ThisViewOnly = true)
        List<BootstrapDxfLinkPlan> floorGdbDxfPlans = PlanFloorGdbDxfs(
            levelPlans,
            paths,
            dxfOutputDir,
            effectiveOptions,
            existingDocument,
            legacyFilesForCleanup);

        // Step 6: Lightweight toggleable 3D surrounding PLATEAU buildings (KNZ_Ref_ContextBuildings_3D)
        BootstrapContextBuildingsPlan contextBuildingsPlan = PlanContextBuildings(
            manifest,
            paths,
            effectiveOptions,
            existingDocument,
            siteMapGeoJsonContentOverride);
        warnings.AddRange(contextBuildingsPlan.Warnings);

        // Step 7 & 8: Native 3D ShellImport & VerticalImport handover delegation
        BootstrapHandoverStepPlan shellPlan = PlanHandoverStep(
            "station-shell",
            paths.StationShell,
            effectiveOptions.IncludeShellImport,
            warnings);

        BootstrapHandoverStepPlan verticalPlan = PlanHandoverStep(
            "vertical-circulation",
            paths.VerticalCirculation,
            effectiveOptions.IncludeVerticalImport,
            warnings);

        return new KanizuBootstrapSyncPlan(
            manifest,
            paths,
            effectiveOptions.Mode,
            templatePlan,
            coordinatePlan,
            Array.AsReadOnly(levelPlans.ToArray()),
            siteMapDxfPlan,
            Array.AsReadOnly(floorGdbDxfPlans.ToArray()),
            contextBuildingsPlan,
            shellPlan,
            verticalPlan,
            Array.AsReadOnly(CanonicalStepOrder),
            Array.AsReadOnly(warnings.ToArray()),
            dxfOutputDir,
            Array.AsReadOnly(legacyFilesForCleanup.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()),
            HandoverFrameRevision.For(coordinatePlan, existingDocument?.AdoptedAnchor));
    }

    /// <summary>Lightweight pure-C# descriptor of a candidate FloorPlan view for one Revit level.</summary>
    public sealed class FloorPlanViewCandidate
    {
        public FloorPlanViewCandidate(long elementId, string name, bool hasViewTemplate)
        {
            ElementId = elementId;
            Name = name ?? string.Empty;
            HasViewTemplate = hasViewTemplate;
        }

        public long ElementId { get; }

        public string Name { get; }

        public bool HasViewTemplate { get; }
    }

    /// <summary>
    /// Selects the preferred non-export/working FloorPlan view on a level for per-floor
    /// <c>ThisViewOnly</c> GDB overlays: prefers an exact match to <paramref name="levelName"/>,
    /// then <c>GIS_Working_*</c>, then an untemplated non-export view, then any non-export view.
    /// Never selects <c>GIS_Export_*</c> views (returns <c>null</c> so a clean FloorPlan is created).
    /// </summary>
    public static FloorPlanViewCandidate? SelectPreferredFloorPlanView(
        string levelName,
        IReadOnlyList<FloorPlanViewCandidate>? candidates)
    {
        if (candidates is null || candidates.Count == 0)
        {
            return null;
        }

        string targetName = (levelName ?? string.Empty).Trim();
        FloorPlanViewCandidate? best = null;
        int bestRank = int.MaxValue;

        foreach (FloorPlanViewCandidate candidate in candidates)
        {
            if (candidate is null)
            {
                continue;
            }

            string viewName = candidate.Name.Trim();
            if (viewName.StartsWith("GIS_Export_", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int rank;
            if (!string.IsNullOrEmpty(targetName)
                && string.Equals(viewName, targetName, StringComparison.OrdinalIgnoreCase))
            {
                rank = 0;
            }
            else if (viewName.StartsWith("GIS_Working_", StringComparison.OrdinalIgnoreCase))
            {
                rank = 1;
            }
            else if (!candidate.HasViewTemplate)
            {
                rank = 2;
            }
            else
            {
                rank = 3;
            }

            if (best is null
                || rank < bestRank
                || (rank == bestRank && string.Compare(viewName, best.Name, StringComparison.OrdinalIgnoreCase) < 0))
            {
                best = candidate;
                bestRank = rank;
            }
        }

        return best;
    }

    /// <summary>Sanitizes a station/file stem (e.g. for SaveFileDialog defaults) to filesystem-safe characters.</summary>
    public static string SanitizeFileNameStem(string? raw, string fallback = "station")
    {
        string source = string.IsNullOrWhiteSpace(raw) ? fallback : raw!.Trim();
        char[] invalid = Path.GetInvalidFileNameChars();
        StringBuilder sb = new(source.Length);
        foreach (char ch in source)
        {
            bool disallowed = ch == '/' || ch == '\\' || ch == ':' || ch == '*' || ch == '?'
                || ch == '"' || ch == '<' || ch == '>' || ch == '|'
                || Array.IndexOf(invalid, ch) >= 0;
            sb.Append(disallowed ? '_' : ch);
        }

        string cleaned = sb.ToString().Trim(' ', '.', '_');
        return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
    }

    /// <summary>Builds the canonical per-floor 2D GDB reference DXF filename: <c>KNZ_Ref_GDB_&lt;Floor&gt;.dxf</c>.</summary>
    public static string BuildFloorGdbDxfFileName(string levelName)
    {
        return KanizuBootstrapContract.FloorGdbDxfFileNamePrefix + SanitizeFloorToken(levelName) + ".dxf";
    }

    /// <summary>
    /// Builds a unique per-floor 2D GDB reference DXF filename, appending deterministic numeric
    /// suffixes (<c>_2</c>, <c>_3</c>, ...) if another level sanitized to the same token.
    /// </summary>
    public static string ReserveUniqueFloorGdbDxfFileName(string levelName, ISet<string> usedFileNames)
    {
        string token = SanitizeFloorToken(levelName);
        string candidate = KanizuBootstrapContract.FloorGdbDxfFileNamePrefix + token + ".dxf";
        if (usedFileNames.Add(candidate))
        {
            return candidate;
        }

        for (int suffix = 2; suffix < 10000; suffix++)
        {
            candidate = KanizuBootstrapContract.FloorGdbDxfFileNamePrefix + token + "_" + suffix + ".dxf";
            if (usedFileNames.Add(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException($"Unable to allocate a unique floor GDB DXF filename for level '{levelName}'.");
    }

    private static void EnforceAuthorizationRequirements(
        IReadOnlyList<BootstrapAuthorizationRequirement> requirements,
        KanizuBootstrapSyncOptions options)
    {
        foreach (BootstrapAuthorizationRequirement req in requirements)
        {
            if (req.IsHardBlock)
            {
                throw new KanizuBootstrapPreflightException(req.Code, req.Message);
            }

            bool authorized = req.FlagName switch
            {
                nameof(KanizuBootstrapSyncOptions.AllowProjectAdoption) => options.AllowProjectAdoption,
                nameof(KanizuBootstrapSyncOptions.AllowCrsChange) => options.AllowCrsChange,
                nameof(KanizuBootstrapSyncOptions.AllowLevelMetadataOverwrite) => options.AllowLevelMetadataOverwrite,
                nameof(KanizuBootstrapSyncOptions.AllowReanchor) => options.AllowReanchor,
                _ => false,
            };

            if (!authorized)
            {
                throw new KanizuBootstrapPreflightException(req.Code, req.Message);
            }
        }
    }

    private static void ValidateProjectIdentityAndModelId(
        KanizuBootstrapManifest manifest,
        KanizuBootstrapSyncOptions options,
        KanizuBootstrapExistingDocumentState? existingDocument,
        List<BootstrapAuthorizationRequirement> requirements)
    {
        string incomingModelId = (manifest.ModelId ?? string.Empty).Trim();
        string existingModelId = (existingDocument?.ExistingModelId ?? string.Empty).Trim();

        // P0-3 Hard Rule 1: Reject a nonempty incoming modelId that differs from the existing model's ID.
        // Never overwrite or clone an existing model identity to resolve a conflict.
        if (incomingModelId.Length > 0)
        {
            if (options.Mode == KanizuBootstrapSyncMode.CreateNewProject)
            {
                requirements.Add(new BootstrapAuthorizationRequirement(
                    "BS-ID-MODEL-CLONE",
                    flagName: null,
                    isHardBlock: true,
                    existingValue: "(new project)",
                    incomingValue: incomingModelId,
                    message: $"Manifest declares modelId '{incomingModelId}', which cannot be cloned onto a newly created project. Export an unbound bundle (modelId=\"\") or sync into the matching existing model."));
            }
            else if (existingModelId.Length == 0)
            {
                requirements.Add(new BootstrapAuthorizationRequirement(
                    "BS-ID-MODEL-MISMATCH",
                    flagName: null,
                    isHardBlock: true,
                    existingValue: "(none)",
                    incomingValue: incomingModelId,
                    message: $"Manifest declares modelId '{incomingModelId}', but the target document has no matching ModelId. Never clone an existing model identity onto an unbound document."));
            }
            else if (!string.Equals(incomingModelId, existingModelId, StringComparison.OrdinalIgnoreCase))
            {
                requirements.Add(new BootstrapAuthorizationRequirement(
                    "BS-ID-MODEL-MISMATCH",
                    flagName: null,
                    isHardBlock: true,
                    existingValue: existingModelId,
                    incomingValue: incomingModelId,
                    message: $"Manifest modelId '{incomingModelId}' does not match existing document ModelId '{existingModelId}'. Refusing to overwrite or clone model identity."));
            }
        }

        if (options.Mode != KanizuBootstrapSyncMode.SyncIntoOpenDocument
            || existingDocument is null
            || !existingDocument.HasPopulatedState)
        {
            return;
        }

        string incomingStationUuid = (manifest.StationUuid ?? string.Empty).Trim();
        string existingStationUuid = (existingDocument.ExistingStationUuid ?? string.Empty).Trim();

        // P0-3 Hard Rule 3 & station identity protection:
        if (incomingStationUuid.Length == 0)
        {
            // Legacy manifest lacking stable stationUuid into a populated document always requires AllowProjectAdoption.
            // A display-name match alone grants NO authority.
            string existingLabel = existingStationUuid.Length > 0
                ? existingStationUuid
                : !string.IsNullOrWhiteSpace(existingDocument.ExistingStationName)
                    ? $"name='{existingDocument.ExistingStationName}' (no stationUuid)"
                    : "(populated document)";
            requirements.Add(new BootstrapAuthorizationRequirement(
                "BS-ID-LEGACY-ADOPT",
                nameof(KanizuBootstrapSyncOptions.AllowProjectAdoption),
                isHardBlock: false,
                existingValue: existingLabel,
                incomingValue: $"legacy manifest '{manifest.StationId}' ('{manifest.StationName}') without stationUuid",
                message: $"Legacy manifest '{manifest.StationId}' lacks a stable stationUuid and cannot sync into a populated document without explicit AllowProjectAdoption authorization (a display-name match alone grants no authority)."));
        }
        else if (existingStationUuid.Length == 0)
        {
            // Populated project has no stationUuid bound yet -> requires AllowProjectAdoption.
            string existingLabel = !string.IsNullOrWhiteSpace(existingDocument.ExistingStationId)
                ? $"stationId='{existingDocument.ExistingStationId}' (no stationUuid)"
                : !string.IsNullOrWhiteSpace(existingDocument.ExistingStationName)
                    ? $"name='{existingDocument.ExistingStationName}' (no stationUuid)"
                    : "(unidentified populated project)";
            requirements.Add(new BootstrapAuthorizationRequirement(
                "BS-ID-UNBOUND-ADOPT",
                nameof(KanizuBootstrapSyncOptions.AllowProjectAdoption),
                isHardBlock: false,
                existingValue: existingLabel,
                incomingValue: incomingStationUuid,
                message: $"Populated document has no bound stationUuid; adopting station '{manifest.StationName}' ({incomingStationUuid}) requires explicit AllowProjectAdoption authorization."));
        }
        else if (!string.Equals(incomingStationUuid, existingStationUuid, StringComparison.OrdinalIgnoreCase))
        {
            // Different stationUuid -> switching station identity requires AllowProjectAdoption.
            requirements.Add(new BootstrapAuthorizationRequirement(
                "BS-ID-STATION-MISMATCH",
                nameof(KanizuBootstrapSyncOptions.AllowProjectAdoption),
                isHardBlock: false,
                existingValue: existingStationUuid,
                incomingValue: incomingStationUuid,
                message: $"Existing document is bound to stationUuid '{existingStationUuid}', which differs from manifest stationUuid '{incomingStationUuid}'. Switching station identity requires explicit AllowProjectAdoption authorization."));
        }
    }

    private static BootstrapCoordinateSetupPlan EvaluateCoordinateAndDriftGuards(
        KanizuBootstrapManifest manifest,
        KanizuBootstrapSyncOptions options,
        KanizuBootstrapExistingDocumentState? existingDocument,
        List<BootstrapAuthorizationRequirement> requirements,
        out List<string> warnings)
    {
        warnings = new List<string>();
        KanizuBootstrapCrs crs = manifest.Crs!;
        KanizuBootstrapAnchor anchor = manifest.Anchor!;

        // Defense in depth: strictly require a supported metric projected CRS from CrsRegistry before any mutation.
        if (!KanizuBootstrapManifestLoader.TryResolveSupportedMetricProjectedCrs(crs.ProjectEpsg, out _, out string? crsError))
        {
            requirements.Add(new BootstrapAuthorizationRequirement(
                "BS-CRS-UNSUPPORTED",
                flagName: null,
                isHardBlock: true,
                existingValue: existingDocument?.ExistingProjectEpsg?.ToString(CultureInfo.InvariantCulture) ?? "(none)",
                incomingValue: $"EPSG:{crs.ProjectEpsg}",
                message: crsError ?? $"EPSG:{crs.ProjectEpsg} is not a supported metric projected CRS."));
        }

        NorthReference? parsedNorth = null;
        if (!string.IsNullOrWhiteSpace(crs.NorthReference)
            && NorthReferenceExtensions.TryParse(crs.NorthReference, out NorthReference nr))
        {
            parsedNorth = nr;
        }

        int? effectiveVerticalDatum = crs.VerticalDatumEpsg;
        NorthReference? effectiveNorthRef = parsedNorth;
        BootstrapCoordinateAction action = BootstrapCoordinateAction.ApplySharedCoordinates;

        // F7: Validate incoming manifest anchor has strictly finite numeric components so NaN/Infinity can never bypass guards.
        if (!TryValidateIncomingAnchor(anchor, "incoming manifest anchor", out string? incomingAnchorError))
        {
            requirements.Add(new BootstrapAuthorizationRequirement(
                "BS-ANCHOR-NONFINITE",
                flagName: null,
                isHardBlock: true,
                existingValue: "(none)",
                incomingValue: FormatAnchorSummary(anchor, manifest.AnchorRevision),
                message: incomingAnchorError!));
        }

        if (options.Mode == KanizuBootstrapSyncMode.SyncIntoOpenDocument && existingDocument is not null)
        {
            // P0-4 Step A: Independently compare live project location against persisted transform.
            // Fail closed whenever a persisted adopted transform exists and live sampling failed, returned null,
            // or either transform contains non-finite (NaN / Infinity) values!
            if (existingDocument.PersistedTransform is not null)
            {
                if (!TryValidateTransformSnapshot(existingDocument.PersistedTransform, "persisted adopted transform", out string? persistedError))
                {
                    requirements.Add(new BootstrapAuthorizationRequirement(
                        "BS-DRIFT-SAMPLE-FAILED",
                        flagName: null,
                        isHardBlock: true,
                        existingValue: FormatTransformSummary(existingDocument.PersistedTransform),
                        incomingValue: "(invalid persisted transform)",
                        message: $"Cannot verify live shared-coordinate drift because {persistedError} Refusing to proceed with non-finite transform values."));
                }
                else if (existingDocument.LiveTransform is null)
                {
                    string sampleReason = !string.IsNullOrWhiteSpace(existingDocument.LiveTransformSamplingError)
                        ? existingDocument.LiveTransformSamplingError!
                        : "Live Revit ProjectLocation / SurveyPoint transform could not be sampled.";
                    requirements.Add(new BootstrapAuthorizationRequirement(
                        "BS-DRIFT-SAMPLE-FAILED",
                        flagName: null,
                        isHardBlock: true,
                        existingValue: FormatTransformSummary(existingDocument.PersistedTransform),
                        incomingValue: "(sampling failed)",
                        message: $"Cannot verify live shared-coordinate drift against the persisted adopted transform because live transform sampling failed ({sampleReason}). Refusing to proceed without live drift verification."));
                }
                else if (!TryValidateTransformSnapshot(existingDocument.LiveTransform, "live shared-coordinate transform", out string? liveError))
                {
                    requirements.Add(new BootstrapAuthorizationRequirement(
                        "BS-DRIFT-SAMPLE-FAILED",
                        flagName: null,
                        isHardBlock: true,
                        existingValue: FormatTransformSummary(existingDocument.PersistedTransform),
                        incomingValue: FormatTransformSummary(existingDocument.LiveTransform),
                        message: $"Cannot verify live shared-coordinate drift because {liveError} Refusing to proceed with non-finite transform values."));
                }
                else if (DetectTransformDrift(existingDocument.PersistedTransform, existingDocument.LiveTransform, out string liveDriftDetail))
                {
                    requirements.Add(new BootstrapAuthorizationRequirement(
                        "BS-DRIFT-LIVE",
                        flagName: null,
                        isHardBlock: true,
                        existingValue: FormatTransformSummary(existingDocument.PersistedTransform),
                        incomingValue: FormatTransformSummary(existingDocument.LiveTransform),
                        message: $"Unexplained live shared-coordinate drift detected in Revit document since last adopted sync ({liveDriftDetail}). Restore the adopted project location before re-syncing."));
                }
            }
            else if (existingDocument.IsGeoreferenced)
            {
                if (existingDocument.LiveTransform is null && !string.IsNullOrWhiteSpace(existingDocument.LiveTransformSamplingError))
                {
                    requirements.Add(new BootstrapAuthorizationRequirement(
                        "BS-DRIFT-SAMPLE-FAILED",
                        flagName: null,
                        isHardBlock: true,
                        existingValue: "(georeferenced document)",
                        incomingValue: "(sampling failed)",
                        message: $"Cannot verify existing georeferenced placement because live transform sampling failed ({existingDocument.LiveTransformSamplingError})."));
                }
                else if (existingDocument.LiveTransform is not null
                    && !TryValidateTransformSnapshot(existingDocument.LiveTransform, "live shared-coordinate transform", out string? liveGeoError))
                {
                    requirements.Add(new BootstrapAuthorizationRequirement(
                        "BS-DRIFT-SAMPLE-FAILED",
                        flagName: null,
                        isHardBlock: true,
                        existingValue: "(georeferenced document)",
                        incomingValue: FormatTransformSummary(existingDocument.LiveTransform),
                        message: $"Cannot verify existing georeferenced placement because {liveGeoError}"));
                }
            }

            // P0-3 Step B: Check CRS changes (projected EPSG, vertical datum, north reference) independently.
            int? existingEpsg = existingDocument.AdoptedAnchor?.ProjectEpsg ?? existingDocument.ExistingProjectEpsg;
            int? existingVDatum = existingDocument.AdoptedAnchor?.VerticalDatumEpsg ?? existingDocument.ExistingVerticalDatumEpsg;
            NorthReference? existingNorth = existingDocument.AdoptedAnchor?.NorthReference ?? existingDocument.ExistingNorthReference;

            bool epsgChanged = existingEpsg.HasValue && existingEpsg.Value > 0 && existingEpsg.Value != crs.ProjectEpsg;
            bool vDatumChanged = existingVDatum.HasValue
                && crs.VerticalDatumEpsg.HasValue
                && existingVDatum.Value != crs.VerticalDatumEpsg.Value;
            bool northChanged = existingNorth.HasValue
                && parsedNorth.HasValue
                && existingNorth.Value != parsedNorth.Value;

            if (!effectiveVerticalDatum.HasValue && existingVDatum.HasValue)
            {
                effectiveVerticalDatum = existingVDatum;
            }

            if (!effectiveNorthRef.HasValue && existingNorth.HasValue)
            {
                effectiveNorthRef = existingNorth;
            }

            if (epsgChanged)
            {
                requirements.Add(new BootstrapAuthorizationRequirement(
                    "BS-CRS-EPSG",
                    nameof(KanizuBootstrapSyncOptions.AllowCrsChange),
                    isHardBlock: false,
                    existingValue: $"EPSG:{existingEpsg!.Value}",
                    incomingValue: $"EPSG:{crs.ProjectEpsg}",
                    message: $"Existing document projected CRS EPSG:{existingEpsg.Value} differs from manifest EPSG:{crs.ProjectEpsg}. Changing projected CRS requires explicit AllowCrsChange authorization."));
            }

            if (vDatumChanged)
            {
                requirements.Add(new BootstrapAuthorizationRequirement(
                    "BS-CRS-VDATUM",
                    nameof(KanizuBootstrapSyncOptions.AllowCrsChange),
                    isHardBlock: false,
                    existingValue: JapanVerticalDatums.Describe(existingVDatum),
                    incomingValue: JapanVerticalDatums.Describe(crs.VerticalDatumEpsg),
                    message: $"Existing document vertical datum EPSG:{existingVDatum!.Value} differs from manifest EPSG:{crs.VerticalDatumEpsg!.Value}. Changing vertical datum requires explicit AllowCrsChange authorization."));
            }

            if (northChanged)
            {
                requirements.Add(new BootstrapAuthorizationRequirement(
                    "BS-CRS-NORTH",
                    nameof(KanizuBootstrapSyncOptions.AllowCrsChange),
                    isHardBlock: false,
                    existingValue: existingNorth!.Value.ToContractString(),
                    incomingValue: parsedNorth!.Value.ToContractString(),
                    message: $"Existing document north reference '{existingNorth.Value.ToContractString()}' differs from manifest '{parsedNorth.Value.ToContractString()}'. Changing north reference requires explicit AllowCrsChange authorization."));
            }

            bool crsChanged = epsgChanged || vDatumChanged || northChanged;
            if (crsChanged && options.AllowCrsChange)
            {
                warnings.Add(
                    $"Authorized CRS change applied (EPSG:{existingEpsg?.ToString(CultureInfo.InvariantCulture) ?? "none"} -> EPSG:{crs.ProjectEpsg}).");
            }

            // P0-4 Step C: Compare incoming anchor against persisted AdoptedAnchor (or established georeference).
            if (existingDocument.AdoptedAnchor is not null)
            {
                AdoptedBootstrapAnchorSnapshot adopted = existingDocument.AdoptedAnchor;
                if (!TryValidateAnchorSnapshot(adopted, "persisted adopted anchor", out string? adoptedAnchorError))
                {
                    requirements.Add(new BootstrapAuthorizationRequirement(
                        "BS-ANCHOR-NONFINITE",
                        flagName: null,
                        isHardBlock: true,
                        existingValue: FormatAnchorSummary(adopted),
                        incomingValue: FormatAnchorSummary(anchor, manifest.AnchorRevision),
                        message: $"Cannot compare incoming anchor because {adoptedAnchorError}"));
                }
                else
                {
                    int adoptedRev = adopted.AnchorRevision ?? 0;

                    if (adopted.AnchorRevision.HasValue
                        && manifest.AnchorRevision.HasValue
                        && manifest.AnchorRevision.Value < adopted.AnchorRevision.Value)
                    {
                        requirements.Add(new BootstrapAuthorizationRequirement(
                            "BS-ANCHOR-REGRESSION",
                            flagName: null,
                            isHardBlock: true,
                            existingValue: $"anchorRevision={adopted.AnchorRevision.Value}",
                            incomingValue: $"anchorRevision={manifest.AnchorRevision.Value}",
                            message: $"Incoming manifest anchorRevision ({manifest.AnchorRevision.Value}) is lower than the document's adopted anchorRevision ({adopted.AnchorRevision.Value})."));
                    }

                    bool anchorChanged = DetectAnchorDifference(adopted, anchor, out string anchorDiffDetail);
                    if (anchorChanged)
                    {
                        if (!manifest.AnchorRevision.HasValue || manifest.AnchorRevision.Value <= adoptedRev)
                        {
                            requirements.Add(new BootstrapAuthorizationRequirement(
                                "BS-ANCHOR-REV",
                                flagName: null,
                                isHardBlock: true,
                                existingValue: $"anchorRevision={adoptedRev}",
                                incomingValue: $"anchorRevision={manifest.AnchorRevision?.ToString(CultureInfo.InvariantCulture) ?? "none"} ({anchorDiffDetail})",
                                message: $"Incoming anchor differs from adopted placement ({anchorDiffDetail}) without a higher anchorRevision (adopted: {adoptedRev}, incoming: {manifest.AnchorRevision?.ToString(CultureInfo.InvariantCulture) ?? "none"}). Re-export with --reanchor to increment anchorRevision."));
                        }
                        else
                        {
                            requirements.Add(new BootstrapAuthorizationRequirement(
                                "BS-ANCHOR-REANCHOR",
                                nameof(KanizuBootstrapSyncOptions.AllowReanchor),
                                isHardBlock: false,
                                existingValue: FormatAnchorSummary(adopted),
                                incomingValue: FormatAnchorSummary(anchor, manifest.AnchorRevision),
                                message: $"Incoming anchor (revision {manifest.AnchorRevision.Value}) differs from adopted placement ({anchorDiffDetail}). Re-anchoring requires explicit AllowReanchor authorization."));
                        }

                        action = BootstrapCoordinateAction.UpdateSharedCoordinates;
                    }
                    else if (crsChanged)
                    {
                        action = BootstrapCoordinateAction.UpdateSharedCoordinates;
                    }
                    else
                    {
                        // P0-4: Skip placement completely on an unchanged already-adopted frame.
                        action = BootstrapCoordinateAction.SkipUnchangedAdoptedFrame;
                    }
                }
            }
            else if (existingDocument.IsGeoreferenced)
            {
                if (existingDocument.LiveTransform is not null
                    && DetectAnchorVsLiveTransformDifference(anchor, existingDocument.LiveTransform, out string liveVsIncomingDiff))
                {
                    requirements.Add(new BootstrapAuthorizationRequirement(
                        "BS-ANCHOR-REANCHOR",
                        nameof(KanizuBootstrapSyncOptions.AllowReanchor),
                        isHardBlock: false,
                        existingValue: FormatTransformSummary(existingDocument.LiveTransform),
                        incomingValue: FormatAnchorSummary(anchor, manifest.AnchorRevision),
                        message: $"Existing georeferenced placement differs from incoming manifest anchor ({liveVsIncomingDiff}). Changing an established placement requires explicit AllowReanchor authorization."));
                    action = BootstrapCoordinateAction.UpdateSharedCoordinates;
                }
                else if (existingDocument.LiveTransform is not null && !crsChanged)
                {
                    action = BootstrapCoordinateAction.SkipUnchangedAdoptedFrame;
                }
                else
                {
                    action = BootstrapCoordinateAction.UpdateSharedCoordinates;
                }
            }
        }

        // Step 2 writes the anchor at the survey point, or keeps the live frame when the adopted frame is unchanged.
        // Levels are planned against that same point, wherever it sits in internal Z.
        SampledSharedCoordinateTransformSnapshot? live = existingDocument?.LiveTransform;
        double surveyPointSharedElevation = action == BootstrapCoordinateAction.SkipUnchangedAdoptedFrame && live is not null
            ? live.SurveyPointElevationMeters
            : anchor.ElevationTpM;

        return new BootstrapCoordinateSetupPlan
        {
            SurveyPointInternalElevationMeters = live?.SurveyPointInternalElevationMeters ?? 0.0d,
            SurveyPointSharedElevationMeters = surveyPointSharedElevation,
            Action = action,
            ProjectEpsg = crs.ProjectEpsg,
            VerticalDatumEpsg = effectiveVerticalDatum,
            NorthReference = effectiveNorthRef,
            CombinedScaleFactor = crs.CombinedScaleFactor,
            MeridianConvergenceRad = crs.MeridianConvergenceRad,
            AnchorRevision = manifest.AnchorRevision,
            Latitude = anchor.Latitude,
            Longitude = anchor.Longitude,
            EastingMeters = anchor.EastingM,
            NorthingMeters = anchor.NorthingM,
            ElevationTpMeters = anchor.ElevationTpM,
            TrueNorthAngleDeg = anchor.TrueNorthAngleDeg,
        };
    }

    /// <summary>
    /// Fails unless every planned level reads back at its manifest T.P. elevation in the live shared frame, within
    /// <see cref="AnchorProjectedToleranceMeters"/>, the tolerance the planner keeps an adopted elevation within.
    /// <paramref name="sharedElevationMetersByLevelId"/> holds the shared elevation of each bound level by manifest level ID.
    /// </summary>
    public static void VerifyLevelSharedElevationReadback(
        IReadOnlyList<BootstrapLevelSyncItem> plannedLevels,
        IReadOnlyDictionary<string, double> sharedElevationMetersByLevelId)
    {
        if (plannedLevels is null)
        {
            throw new ArgumentNullException(nameof(plannedLevels));
        }

        if (sharedElevationMetersByLevelId is null)
        {
            throw new ArgumentNullException(nameof(sharedElevationMetersByLevelId));
        }

        List<string> failures = new();
        foreach (BootstrapLevelSyncItem item in plannedLevels)
        {
            if (!sharedElevationMetersByLevelId.TryGetValue(item.LevelId, out double shared))
            {
                failures.Add($"'{item.Name}' ({item.LevelId}) has no bound Revit level to read back");
                continue;
            }

            double delta = shared - item.ElevationTpMeters;
            if (!IsFinite(delta) || Math.Abs(delta) > AnchorProjectedToleranceMeters)
            {
                failures.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "'{0}' ({1}) is at {2:F4} m T.P., expected {3:F4} m",
                    item.Name,
                    item.LevelId,
                    shared,
                    item.ElevationTpMeters));
            }
        }

        if (failures.Count > 0)
        {
            throw new InvalidOperationException(
                "Final state verification failed: level shared elevation readback differs from the manifest: "
                + string.Join("; ", failures) + ".");
        }
    }

    /// <summary>
    /// Compares two sampled Revit transforms against the exact P0-4 drift tolerances:
    /// <c>0.0005 m</c> per projected/elevation component, <c>1e-8 rad</c> wrapped angular difference,
    /// and <c>1e-8 deg</c> per geographic component.
    /// Explicitly validates that every numeric component of both transforms is finite so <c>NaN</c>
    /// or infinity can never evade <c>&gt;</c> tolerance checks (F7).
    /// </summary>
    public static bool DetectTransformDrift(
        SampledSharedCoordinateTransformSnapshot persisted,
        SampledSharedCoordinateTransformSnapshot live,
        out string detail)
    {
        List<string> diffs = new();

        if (!TryValidateTransformSnapshot(persisted, "persisted transform", out string? persistedErr))
        {
            diffs.Add(persistedErr!);
        }

        if (!TryValidateTransformSnapshot(live, "live transform", out string? liveErr))
        {
            diffs.Add(liveErr!);
        }

        if (diffs.Count > 0)
        {
            detail = string.Join("; ", diffs);
            return true;
        }

        if (!string.IsNullOrWhiteSpace(persisted.ActiveProjectLocationUniqueId)
            && !string.IsNullOrWhiteSpace(live.ActiveProjectLocationUniqueId)
            && !string.Equals(persisted.ActiveProjectLocationUniqueId.Trim(), live.ActiveProjectLocationUniqueId.Trim(), StringComparison.Ordinal))
        {
            diffs.Add($"ActiveProjectLocation changed ('{persisted.ActiveProjectLocationName}' -> '{live.ActiveProjectLocationName}')");
        }
        else if (string.IsNullOrWhiteSpace(persisted.ActiveProjectLocationUniqueId)
            && !string.IsNullOrWhiteSpace(persisted.ActiveProjectLocationName)
            && !string.IsNullOrWhiteSpace(live.ActiveProjectLocationName)
            && !string.Equals(persisted.ActiveProjectLocationName.Trim(), live.ActiveProjectLocationName.Trim(), StringComparison.Ordinal))
        {
            diffs.Add($"ActiveProjectLocation name changed ('{persisted.ActiveProjectLocationName}' -> '{live.ActiveProjectLocationName}')");
        }

        double dE = Math.Abs(live.SurveyPointEastWestMeters - persisted.SurveyPointEastWestMeters);
        if (!IsFinite(dE) || dE > AnchorProjectedToleranceMeters)
        {
            diffs.Add(string.Format(CultureInfo.InvariantCulture, "dE={0:F6} m (> {1} m)", dE, AnchorProjectedToleranceMeters));
        }

        double dN = Math.Abs(live.SurveyPointNorthSouthMeters - persisted.SurveyPointNorthSouthMeters);
        if (!IsFinite(dN) || dN > AnchorProjectedToleranceMeters)
        {
            diffs.Add(string.Format(CultureInfo.InvariantCulture, "dN={0:F6} m (> {1} m)", dN, AnchorProjectedToleranceMeters));
        }

        double dZ = Math.Abs(live.SurveyPointElevationMeters - persisted.SurveyPointElevationMeters);
        if (!IsFinite(dZ) || dZ > AnchorProjectedToleranceMeters)
        {
            diffs.Add(string.Format(CultureInfo.InvariantCulture, "dZ={0:F6} m (> {1} m)", dZ, AnchorProjectedToleranceMeters));
        }

        // Transforms persisted before the survey point's internal Z was recorded carry no value to compare.
        if (persisted.SurveyPointInternalElevationMeters.HasValue && live.SurveyPointInternalElevationMeters.HasValue)
        {
            double dLocalZ = Math.Abs(live.SurveyPointInternalElevationMeters.Value - persisted.SurveyPointInternalElevationMeters.Value);
            if (!IsFinite(dLocalZ) || dLocalZ > AnchorProjectedToleranceMeters)
            {
                diffs.Add(string.Format(CultureInfo.InvariantCulture, "survey point internal dZ={0:F6} m (> {1} m)", dLocalZ, AnchorProjectedToleranceMeters));
            }
        }

        double dAngle = WrappedAngleDifferenceRadians(live.TrueNorthAngleRadians, persisted.TrueNorthAngleRadians);
        if (!IsFinite(dAngle) || dAngle > AnchorAngleToleranceRadians)
        {
            diffs.Add(string.Format(CultureInfo.InvariantCulture, "dAngle={0:E3} rad (> {1:E1} rad)", dAngle, AnchorAngleToleranceRadians));
        }

        double dLat = Math.Abs(live.SiteLatitudeDeg - persisted.SiteLatitudeDeg);
        if (!IsFinite(dLat) || dLat > AnchorGeographicToleranceDegrees)
        {
            diffs.Add(string.Format(CultureInfo.InvariantCulture, "dLat={0:E3} deg (> {1:E1} deg)", dLat, AnchorGeographicToleranceDegrees));
        }

        double dLon = Math.Abs(live.SiteLongitudeDeg - persisted.SiteLongitudeDeg);
        if (!IsFinite(dLon) || dLon > AnchorGeographicToleranceDegrees)
        {
            diffs.Add(string.Format(CultureInfo.InvariantCulture, "dLon={0:E3} deg (> {1:E1} deg)", dLon, AnchorGeographicToleranceDegrees));
        }

        detail = string.Join(", ", diffs);
        return diffs.Count > 0;
    }

    /// <summary>
    /// Compares a persisted adopted anchor against an incoming manifest anchor using the exact P0-4 tolerances.
    /// Explicitly validates that every numeric component of both anchors is finite so <c>NaN</c> or
    /// infinity can never evade <c>&gt;</c> tolerance checks (F7).
    /// </summary>
    public static bool DetectAnchorDifference(
        AdoptedBootstrapAnchorSnapshot adopted,
        KanizuBootstrapAnchor incoming,
        out string detail)
    {
        List<string> diffs = new();

        if (!TryValidateAnchorSnapshot(adopted, "adopted anchor", out string? adoptedErr))
        {
            diffs.Add(adoptedErr!);
        }

        if (!TryValidateIncomingAnchor(incoming, "incoming anchor", out string? incomingErr))
        {
            diffs.Add(incomingErr!);
        }

        if (diffs.Count > 0)
        {
            detail = string.Join("; ", diffs);
            return true;
        }

        double dE = Math.Abs(incoming.EastingM - adopted.EastingMeters);
        if (!IsFinite(dE) || dE > AnchorProjectedToleranceMeters)
        {
            diffs.Add(string.Format(CultureInfo.InvariantCulture, "dE={0:F6} m", dE));
        }

        double dN = Math.Abs(incoming.NorthingM - adopted.NorthingMeters);
        if (!IsFinite(dN) || dN > AnchorProjectedToleranceMeters)
        {
            diffs.Add(string.Format(CultureInfo.InvariantCulture, "dN={0:F6} m", dN));
        }

        double dZ = Math.Abs(incoming.ElevationTpM - adopted.ElevationTpMeters);
        if (!IsFinite(dZ) || dZ > AnchorProjectedToleranceMeters)
        {
            diffs.Add(string.Format(CultureInfo.InvariantCulture, "dZ={0:F6} m", dZ));
        }

        double dAngle = WrappedAngleDifferenceRadians(
            incoming.TrueNorthAngleDeg * DegreesToRadiansFactor,
            adopted.TrueNorthAngleDeg * DegreesToRadiansFactor);
        if (!IsFinite(dAngle) || dAngle > AnchorAngleToleranceRadians)
        {
            diffs.Add(string.Format(CultureInfo.InvariantCulture, "dAngle={0:E3} rad", dAngle));
        }

        double dLat = Math.Abs(incoming.Latitude - adopted.Latitude);
        if (!IsFinite(dLat) || dLat > AnchorGeographicToleranceDegrees)
        {
            diffs.Add(string.Format(CultureInfo.InvariantCulture, "dLat={0:E3} deg", dLat));
        }

        double dLon = Math.Abs(incoming.Longitude - adopted.Longitude);
        if (!IsFinite(dLon) || dLon > AnchorGeographicToleranceDegrees)
        {
            diffs.Add(string.Format(CultureInfo.InvariantCulture, "dLon={0:E3} deg", dLon));
        }

        detail = string.Join(", ", diffs);
        return diffs.Count > 0;
    }

    private static bool DetectAnchorVsLiveTransformDifference(
        KanizuBootstrapAnchor incoming,
        SampledSharedCoordinateTransformSnapshot live,
        out string detail)
    {
        AdoptedBootstrapAnchorSnapshot asAdopted = new()
        {
            EastingMeters = live.SurveyPointEastWestMeters,
            NorthingMeters = live.SurveyPointNorthSouthMeters,
            ElevationTpMeters = live.SurveyPointElevationMeters,
            TrueNorthAngleDeg = live.TrueNorthAngleRadians / DegreesToRadiansFactor,
            Latitude = live.SiteLatitudeDeg,
            Longitude = live.SiteLongitudeDeg,
        };
        return DetectAnchorDifference(asAdopted, incoming, out detail);
    }

    /// <summary>
    /// P0-3 Hard Rules 4 &amp; 5:
    /// Matches levels in strict order (<c>sync.adopts</c> -&gt; persisted binding -&gt; GIS <c>level_id</c>
    /// -&gt; unique exact name -&gt; unique elevation within 10 mm), rejects ambiguous matches and conflicting
    /// strong identifiers, and protects populated <c>level_id</c>, <c>short_name</c>, and <c>ordinal</c>
    /// (preserving <c>0</c> as populated!) unless <see cref="KanizuBootstrapSyncOptions.AllowLevelMetadataOverwrite"/> is set.
    /// </summary>
    private static List<BootstrapLevelSyncItem> MatchAndValidateLevels(
        KanizuBootstrapManifest manifest,
        BootstrapCoordinateSetupPlan coordinatePlan,
        KanizuBootstrapSyncOptions options,
        KanizuBootstrapExistingDocumentState? existingDocument,
        List<BootstrapAuthorizationRequirement> requirements)
    {
        IReadOnlyList<ExistingBootstrapLevelSnapshot> existingLevels =
            existingDocument?.ExistingLevels ?? new List<ExistingBootstrapLevelSnapshot>();
        IReadOnlyList<PersistedBootstrapLevelBinding> persistedBindings =
            existingDocument?.PersistedLevelBindings ?? new List<PersistedBootstrapLevelBinding>();
        IDictionary<string, string> adoptsMap =
            existingDocument?.LevelAdoptsByManifestLevelId ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        List<KanizuBootstrapLevel> sortedLevels = manifest.Levels
            .OrderBy(l => l.ElevationTpM)
            .ThenBy(l => l.Ordinal)
            .ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        HashSet<string> allManifestLevelIds = new(
            sortedLevels.Select(l => l.Id.Trim()),
            StringComparer.OrdinalIgnoreCase);

        Dictionary<int, (ExistingBootstrapLevelSnapshot Level, string Method)> matchedByIndex = new();
        HashSet<long> claimedExistingElementIds = new();

        // Pass 1: sync.adopts (exact Revit Level.UniqueId)
        for (int i = 0; i < sortedLevels.Count; i++)
        {
            KanizuBootstrapLevel level = sortedLevels[i];
            string levelId = level.Id.Trim();
            string? adoptsUniqueId = ResolveAdoptsTargetUniqueId(level, levelId, adoptsMap, requirements);
            if (string.IsNullOrWhiteSpace(adoptsUniqueId))
            {
                continue;
            }

            List<ExistingBootstrapLevelSnapshot> matches = existingLevels
                .Where(e => !string.IsNullOrWhiteSpace(e.UniqueId)
                    && string.Equals(e.UniqueId!.Trim(), adoptsUniqueId!.Trim(), StringComparison.Ordinal))
                .ToList();

            if (matches.Count == 0)
            {
                requirements.Add(new BootstrapAuthorizationRequirement(
                    "BS-LVL-ADOPTS-MISSING",
                    flagName: null,
                    isHardBlock: true,
                    existingValue: "(not found)",
                    incomingValue: adoptsUniqueId!,
                    message: $"Level '{level.Name}' ({levelId}) declares sync.adopts='{adoptsUniqueId}', which does not match any existing Revit Level.UniqueId."));
                continue;
            }

            if (matches.Count > 1 || !claimedExistingElementIds.Add(matches[0].ElementId))
            {
                requirements.Add(new BootstrapAuthorizationRequirement(
                    "BS-LVL-ADOPTS-CONFLICT",
                    flagName: null,
                    isHardBlock: true,
                    existingValue: adoptsUniqueId!,
                    incomingValue: levelId,
                    message: $"Level '{level.Name}' ({levelId}) sync.adopts='{adoptsUniqueId}' conflicts with another matched level or duplicate UniqueId."));
                continue;
            }

            VerifyNoConflictingStrongIdsForStrongMatch(levelId, matches[0], existingLevels, persistedBindings, requirements);
            matchedByIndex[i] = (matches[0], "sync.adopts");
        }

        // Pass 2: Persisted binding (ManifestLevelId -> RevitLevelUniqueId)
        for (int i = 0; i < sortedLevels.Count; i++)
        {
            if (matchedByIndex.ContainsKey(i))
            {
                continue;
            }

            KanizuBootstrapLevel level = sortedLevels[i];
            string levelId = level.Id.Trim();
            List<PersistedBootstrapLevelBinding> matchingBindings = persistedBindings
                .Where(b => string.Equals(b.ManifestLevelId?.Trim(), levelId, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(b.RevitLevelUniqueId))
                .ToList();

            if (matchingBindings.Count == 0)
            {
                continue;
            }

            List<string> distinctTargets = matchingBindings
                .Select(b => b.RevitLevelUniqueId.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (distinctTargets.Count > 1)
            {
                requirements.Add(new BootstrapAuthorizationRequirement(
                    "BS-LVL-BINDING-AMBIGUOUS",
                    flagName: null,
                    isHardBlock: true,
                    existingValue: string.Join(", ", distinctTargets),
                    incomingValue: levelId,
                    message: $"Ambiguous persisted level bindings for '{levelId}': multiple Revit Level.UniqueIds ({string.Join(", ", distinctTargets)})."));
                continue;
            }

            string targetUniqueId = distinctTargets[0];
            ExistingBootstrapLevelSnapshot? target = existingLevels.FirstOrDefault(e =>
                !string.IsNullOrWhiteSpace(e.UniqueId)
                && string.Equals(e.UniqueId!.Trim(), targetUniqueId, StringComparison.Ordinal));
            if (target is null)
            {
                // Bound level was deleted from Revit; fall through to lower tiers or recreate cleanly.
                continue;
            }

            if (!claimedExistingElementIds.Add(target.ElementId))
            {
                requirements.Add(new BootstrapAuthorizationRequirement(
                    "BS-LVL-BINDING-CONFLICT",
                    flagName: null,
                    isHardBlock: true,
                    existingValue: targetUniqueId,
                    incomingValue: levelId,
                    message: $"Persisted level binding for '{levelId}' targets Revit level '{target.Name}' ({targetUniqueId}), which is already claimed by another level."));
                continue;
            }

            VerifyNoConflictingGisLevelIdOnOtherLevel(levelId, target, existingLevels, requirements);
            matchedByIndex[i] = (target, "persisted-binding");
        }

        // Pass 3: GIS level_id (exact unique match)
        for (int i = 0; i < sortedLevels.Count; i++)
        {
            if (matchedByIndex.ContainsKey(i))
            {
                continue;
            }

            KanizuBootstrapLevel level = sortedLevels[i];
            string levelId = level.Id.Trim();
            List<ExistingBootstrapLevelSnapshot> byId = existingLevels
                .Where(e => !string.IsNullOrWhiteSpace(e.GisLevelId)
                    && string.Equals(e.GisLevelId!.Trim(), levelId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (byId.Count > 1)
            {
                requirements.Add(new BootstrapAuthorizationRequirement(
                    "BS-LVL-ID-AMBIGUOUS",
                    flagName: null,
                    isHardBlock: true,
                    existingValue: string.Join(", ", byId.Select(e => $"{e.Name} (#{e.ElementId})")),
                    incomingValue: levelId,
                    message: $"Ambiguous GIS level_id '{levelId}': {byId.Count} existing Revit levels share the same level_id."));
                continue;
            }

            if (byId.Count == 1)
            {
                if (!claimedExistingElementIds.Add(byId[0].ElementId))
                {
                    requirements.Add(new BootstrapAuthorizationRequirement(
                        "BS-LVL-ID-CONFLICT",
                        flagName: null,
                        isHardBlock: true,
                        existingValue: byId[0].Name,
                        incomingValue: levelId,
                        message: $"GIS level_id '{levelId}' matched level '{byId[0].Name}' (#{byId[0].ElementId}), which is already claimed by another level."));
                    continue;
                }

                matchedByIndex[i] = (byId[0], "gis-level-id");
            }
        }

        // Pass 4: Unique exact name match
        for (int i = 0; i < sortedLevels.Count; i++)
        {
            if (matchedByIndex.ContainsKey(i))
            {
                continue;
            }

            KanizuBootstrapLevel level = sortedLevels[i];
            string levelName = level.Name.Trim();
            List<ExistingBootstrapLevelSnapshot> byName = existingLevels
                .Where(e => !claimedExistingElementIds.Contains(e.ElementId)
                    && string.Equals(e.Name?.Trim(), levelName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (byName.Count > 1)
            {
                requirements.Add(new BootstrapAuthorizationRequirement(
                    "BS-LVL-NAME-AMBIGUOUS",
                    flagName: null,
                    isHardBlock: true,
                    existingValue: string.Join(", ", byName.Select(e => $"{e.Name} (#{e.ElementId})")),
                    incomingValue: levelName,
                    message: $"Ambiguous level name match for '{levelName}': {byName.Count} unclaimed Revit levels share this exact name."));
                continue;
            }

            if (byName.Count == 1)
            {
                VerifyUnclaimedMatchHasNoOtherManifestStrongId(level.Id.Trim(), byName[0], allManifestLevelIds, requirements);
                claimedExistingElementIds.Add(byName[0].ElementId);
                matchedByIndex[i] = (byName[0], "exact-name");
            }
        }

        // Pass 5: Unique elevation match within 10 mm
        for (int i = 0; i < sortedLevels.Count; i++)
        {
            if (matchedByIndex.ContainsKey(i))
            {
                continue;
            }

            KanizuBootstrapLevel level = sortedLevels[i];
            double internalElevationMeters = coordinatePlan.ToInternalElevationMeters(level.ElevationTpM);
            List<ExistingBootstrapLevelSnapshot> byElev = existingLevels
                .Where(e => !claimedExistingElementIds.Contains(e.ElementId)
                    && Math.Abs(e.InternalElevationMeters - internalElevationMeters) <= LevelElevationMatchToleranceMeters)
                .ToList();

            if (byElev.Count > 1)
            {
                requirements.Add(new BootstrapAuthorizationRequirement(
                    "BS-LVL-ELEV-AMBIGUOUS",
                    flagName: null,
                    isHardBlock: true,
                    existingValue: string.Join(", ", byElev.Select(e => $"{e.Name} ({e.InternalElevationMeters:F4} m)")),
                    incomingValue: $"{level.Name} ({internalElevationMeters:F4} m)",
                    message: $"Ambiguous level elevation match for '{level.Name}' ({internalElevationMeters:F4} m): {byElev.Count} unclaimed Revit levels lie within 10 mm."));
                continue;
            }

            if (byElev.Count == 1)
            {
                VerifyUnclaimedMatchHasNoOtherManifestStrongId(level.Id.Trim(), byElev[0], allManifestLevelIds, requirements);
                claimedExistingElementIds.Add(byElev[0].ElementId);
                matchedByIndex[i] = (byElev[0], "elevation");
            }
        }

        // Build final items & enforce P0-3 Hard Rule 5 (level metadata protection, preserving ordinal 0 as populated!).
        List<BootstrapLevelSyncItem> items = new(sortedLevels.Count);
        for (int i = 0; i < sortedLevels.Count; i++)
        {
            KanizuBootstrapLevel level = sortedLevels[i];
            string levelId = level.Id.Trim();
            string levelName = level.Name.Trim();
            double internalElevationMeters = coordinatePlan.ToInternalElevationMeters(level.ElevationTpM);
            IReadOnlyList<string> handoverLabels = level.HandoverLabels is { Count: > 0 }
                ? Array.AsReadOnly(level.HandoverLabels.ToArray())
                : Array.Empty<string>();

            ExistingBootstrapLevelSnapshot? matched = null;
            string matchMethod = "create";
            if (matchedByIndex.TryGetValue(i, out (ExistingBootstrapLevelSnapshot Level, string Method) found))
            {
                matched = found.Level;
                matchMethod = found.Method;
            }

            bool writeLevelId = true;
            bool writeShortName = true;
            bool writeOrdinal = true;

            if (matched is not null)
            {
                // 1. level_id
                string existingGisLevelId = (matched.GisLevelId ?? string.Empty).Trim();
                if (existingGisLevelId.Length == 0)
                {
                    writeLevelId = true;
                }
                else if (string.Equals(existingGisLevelId, levelId, StringComparison.OrdinalIgnoreCase))
                {
                    writeLevelId = false;
                }
                else
                {
                    requirements.Add(new BootstrapAuthorizationRequirement(
                        "BS-LVL-META-ID",
                        nameof(KanizuBootstrapSyncOptions.AllowLevelMetadataOverwrite),
                        isHardBlock: false,
                        existingValue: $"level '{matched.Name}' level_id='{existingGisLevelId}'",
                        incomingValue: $"level_id='{levelId}'",
                        message: $"Matched level '{matched.Name}' already has populated level_id '{existingGisLevelId}' (incoming: '{levelId}'). Overwriting populated level metadata requires AllowLevelMetadataOverwrite."));
                    writeLevelId = options.AllowLevelMetadataOverwrite;
                }

                // 2. short_name
                string existingShortName = (matched.GisShortName ?? string.Empty).Trim();
                if (existingShortName.Length == 0)
                {
                    writeShortName = true;
                }
                else if (string.Equals(existingShortName, levelName, StringComparison.Ordinal))
                {
                    writeShortName = false;
                }
                else
                {
                    requirements.Add(new BootstrapAuthorizationRequirement(
                        "BS-LVL-META-SHORTNAME",
                        nameof(KanizuBootstrapSyncOptions.AllowLevelMetadataOverwrite),
                        isHardBlock: false,
                        existingValue: $"level '{matched.Name}' short_name='{existingShortName}'",
                        incomingValue: $"short_name='{levelName}'",
                        message: $"Matched level '{matched.Name}' already has populated short_name '{existingShortName}' (incoming: '{levelName}'). Overwriting populated level metadata requires AllowLevelMetadataOverwrite."));
                    writeShortName = options.AllowLevelMetadataOverwrite;
                }

                // 3. ordinal (nullable int? — 0 IS populated!)
                if (!matched.GisOrdinal.HasValue)
                {
                    writeOrdinal = true;
                }
                else if (matched.GisOrdinal.Value == level.Ordinal)
                {
                    writeOrdinal = false;
                }
                else
                {
                    requirements.Add(new BootstrapAuthorizationRequirement(
                        "BS-LVL-META-ORDINAL",
                        nameof(KanizuBootstrapSyncOptions.AllowLevelMetadataOverwrite),
                        isHardBlock: false,
                        existingValue: $"level '{matched.Name}' ordinal={matched.GisOrdinal.Value}",
                        incomingValue: $"ordinal={level.Ordinal}",
                        message: $"Matched level '{matched.Name}' already has populated ordinal {matched.GisOrdinal.Value} (incoming: {level.Ordinal}). Overwriting populated level metadata requires AllowLevelMetadataOverwrite."));
                    writeOrdinal = options.AllowLevelMetadataOverwrite;
                }
            }

            bool hasFloorPlan = matched is not null && matched.FloorPlanViewId.HasValue && matched.FloorPlanViewId.Value > 0;
            string targetViewName = hasFloorPlan && !string.IsNullOrWhiteSpace(matched!.FloorPlanViewName)
                ? matched.FloorPlanViewName!
                : levelName;

            items.Add(new BootstrapLevelSyncItem
            {
                LevelId = levelId,
                Name = levelName,
                Ordinal = level.Ordinal,
                ElevationTpMeters = level.ElevationTpM,
                InternalElevationMeters = internalElevationMeters,
                FloorHeightMeters = level.FloorHeightM,
                Action = matched is not null ? BootstrapLevelAction.ReuseExistingLevel : BootstrapLevelAction.CreateLevel,
                MatchedLevelElementId = matched?.ElementId,
                MatchedLevelUniqueId = matched?.UniqueId,
                MatchMethod = matchMethod,
                WriteGisLevelId = writeLevelId,
                WriteGisShortName = writeShortName,
                WriteGisOrdinal = writeOrdinal,
                HandoverLabels = handoverLabels,
                NeedsFloorPlanView = !hasFloorPlan,
                MatchedFloorPlanViewId = hasFloorPlan ? matched!.FloorPlanViewId : null,
                TargetFloorPlanViewName = targetViewName,
            });
        }

        return items;
    }

    private static string? ResolveAdoptsTargetUniqueId(
        KanizuBootstrapLevel level,
        string levelId,
        IDictionary<string, string> adoptsMap,
        List<BootstrapAuthorizationRequirement> requirements)
    {
        HashSet<string> targets = new(StringComparer.Ordinal);
        if (adoptsMap.TryGetValue(levelId, out string? byId) && !string.IsNullOrWhiteSpace(byId))
        {
            targets.Add(byId.Trim());
        }

        if (level.HandoverLabels is not null)
        {
            foreach (string label in level.HandoverLabels)
            {
                if (!string.IsNullOrWhiteSpace(label)
                    && adoptsMap.TryGetValue(label.Trim(), out string? byLabel)
                    && !string.IsNullOrWhiteSpace(byLabel))
                {
                    targets.Add(byLabel.Trim());
                }
            }
        }

        if (targets.Count > 1)
        {
            requirements.Add(new BootstrapAuthorizationRequirement(
                "BS-LVL-ADOPTS-AMBIGUOUS",
                flagName: null,
                isHardBlock: true,
                existingValue: string.Join(", ", targets),
                incomingValue: levelId,
                message: $"Level '{level.Name}' ({levelId}) has conflicting sync.adopts targets: {string.Join(", ", targets)}."));
            return null;
        }

        return targets.FirstOrDefault();
    }

    private static void VerifyNoConflictingStrongIdsForStrongMatch(
        string manifestLevelId,
        ExistingBootstrapLevelSnapshot matched,
        IReadOnlyList<ExistingBootstrapLevelSnapshot> allExisting,
        IReadOnlyList<PersistedBootstrapLevelBinding> persistedBindings,
        List<BootstrapAuthorizationRequirement> requirements)
    {
        // Reject if persisted binding for this manifestLevelId points to a DIFFERENT existing Revit level.
        foreach (PersistedBootstrapLevelBinding binding in persistedBindings)
        {
            if (string.Equals(binding.ManifestLevelId?.Trim(), manifestLevelId, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(binding.RevitLevelUniqueId)
                && !string.Equals(binding.RevitLevelUniqueId.Trim(), matched.UniqueId?.Trim(), StringComparison.Ordinal))
            {
                bool otherStillExists = allExisting.Any(e =>
                    !string.IsNullOrWhiteSpace(e.UniqueId)
                    && string.Equals(e.UniqueId!.Trim(), binding.RevitLevelUniqueId.Trim(), StringComparison.Ordinal));
                if (otherStillExists)
                {
                    requirements.Add(new BootstrapAuthorizationRequirement(
                        "BS-LVL-STRONG-CONFLICT",
                        flagName: null,
                        isHardBlock: true,
                        existingValue: binding.RevitLevelUniqueId,
                        incomingValue: matched.UniqueId ?? string.Empty,
                        message: $"Conflicting strong level identifiers for '{manifestLevelId}': sync.adopts targets '{matched.UniqueId}', but persisted binding targets existing level '{binding.RevitLevelUniqueId}'."));
                }
            }
        }

        VerifyNoConflictingGisLevelIdOnOtherLevel(manifestLevelId, matched, allExisting, requirements);
    }

    private static void VerifyNoConflictingGisLevelIdOnOtherLevel(
        string manifestLevelId,
        ExistingBootstrapLevelSnapshot matched,
        IReadOnlyList<ExistingBootstrapLevelSnapshot> allExisting,
        List<BootstrapAuthorizationRequirement> requirements)
    {
        ExistingBootstrapLevelSnapshot? conflictingOther = allExisting.FirstOrDefault(e =>
            e.ElementId != matched.ElementId
            && !string.IsNullOrWhiteSpace(e.GisLevelId)
            && string.Equals(e.GisLevelId!.Trim(), manifestLevelId, StringComparison.OrdinalIgnoreCase));
        if (conflictingOther is not null)
        {
            requirements.Add(new BootstrapAuthorizationRequirement(
                "BS-LVL-STRONG-CONFLICT",
                flagName: null,
                isHardBlock: true,
                existingValue: $"{conflictingOther.Name} (#{conflictingOther.ElementId})",
                incomingValue: $"{matched.Name} (#{matched.ElementId})",
                message: $"Conflicting strong level identifiers for '{manifestLevelId}': matched level '{matched.Name}' (#{matched.ElementId}) conflicts with another level '{conflictingOther.Name}' (#{conflictingOther.ElementId}) that already carries level_id='{manifestLevelId}'."));
        }
    }

    private static void VerifyUnclaimedMatchHasNoOtherManifestStrongId(
        string manifestLevelId,
        ExistingBootstrapLevelSnapshot matched,
        HashSet<string> allManifestLevelIds,
        List<BootstrapAuthorizationRequirement> requirements)
    {
        string existingGisId = (matched.GisLevelId ?? string.Empty).Trim();
        if (existingGisId.Length > 0
            && !string.Equals(existingGisId, manifestLevelId, StringComparison.OrdinalIgnoreCase)
            && allManifestLevelIds.Contains(existingGisId))
        {
            requirements.Add(new BootstrapAuthorizationRequirement(
                "BS-LVL-STRONG-CONFLICT",
                flagName: null,
                isHardBlock: true,
                existingValue: existingGisId,
                incomingValue: manifestLevelId,
                message: $"Conflicting strong level identifiers: level '{matched.Name}' (#{matched.ElementId}) carries level_id='{existingGisId}' belonging to another manifest level and cannot match '{manifestLevelId}'."));
        }
    }

    private static string SanitizeFloorToken(string? levelName)
    {
        string raw = string.IsNullOrWhiteSpace(levelName) ? "FLOOR" : levelName!.Trim();
        StringBuilder sb = new(raw.Length);
        foreach (char ch in raw)
        {
            bool safe = char.IsLetterOrDigit(ch) || ch == '_' || ch == '-';
            sb.Append(safe ? ch : '_');
        }

        string token = sb.ToString().Trim('_');
        return token.Length == 0 ? "FLOOR" : token;
    }

    private static BootstrapTemplatePlan PlanTemplate(
        KanizuBootstrapSyncOptions options,
        ResolvedTemplateSeed? openedTemplateSeed,
        List<string> warnings)
    {
        if (options.Mode == KanizuBootstrapSyncMode.SyncIntoOpenDocument)
        {
            return new BootstrapTemplatePlan
            {
                Action = BootstrapTemplateAction.UseExistingDocument,
                ResolvedTemplatePath = null,
                SeedKind = TemplateSeedKind.OpenDocument,
                ResolutionSource = TemplateSeedResolutionSource.None,
                SaveAsRvtPath = options.SaveAsRvtPath,
            };
        }

        if (openedTemplateSeed is not null)
        {
            // Inspecting the opened seed outranks its file name: a Starter Kit may be saved under any name,
            // and a file named KanizuStationStarter.rte may lack the kit stamp or a required family.
            if (!openedTemplateSeed.IsStarterKit)
            {
                warnings.Add(
                    $"Opened {openedTemplateSeed.DescribeEn()}; create-from-bundle requires a verified Kanizu Starter Kit template.");
            }

            return new BootstrapTemplatePlan
            {
                Action = BootstrapTemplateAction.CreateFromTemplate,
                ResolvedTemplatePath = openedTemplateSeed.Path,
                SeedKind = openedTemplateSeed.Kind,
                ResolutionSource = openedTemplateSeed.Source,
                SaveAsRvtPath = options.SaveAsRvtPath,
            };
        }

        string? resolvedPath = null;
        TemplateSeedResolutionSource source = TemplateSeedResolutionSource.None;
        if (!string.IsNullOrWhiteSpace(options.ExplicitTemplatePath)
            || !string.IsNullOrWhiteSpace(options.ProjectTemplatesDirectory))
        {
            resolvedPath = StarterKitProjectTemplateResolver.ResolveProjectTemplatePath(
                options.ProjectTemplatesDirectory,
                options.ExplicitTemplatePath,
                options.PreferJapaneseTemplates);
            source = !string.IsNullOrWhiteSpace(options.ExplicitTemplatePath)
                ? TemplateSeedResolutionSource.ExplicitPath
                : TemplateSeedResolutionSource.ConfiguredTemplatesDirectory;

            warnings.Add(ResolvedTemplateSeed.DescribePendingInspection(resolvedPath));
        }
        else
        {
            warnings.Add("No explicit .rte template path or templates directory was supplied; Revit runtime will resolve and verify the StarterKit template seed.");
        }

        return new BootstrapTemplatePlan
        {
            Action = BootstrapTemplateAction.CreateFromTemplate,
            ResolvedTemplatePath = resolvedPath,
            SeedKind = TemplateSeedKind.Unknown,
            ResolutionSource = source,
            SaveAsRvtPath = options.SaveAsRvtPath,
        };
    }

    private static BootstrapLevelSyncItem? SelectSiteTargetLevel(
        IReadOnlyList<BootstrapLevelSyncItem> levels,
        KanizuBootstrapManifest manifest)
    {
        if (levels.Count == 0)
        {
            return null;
        }

        // Prefer ground floor (ordinal == 0), else closest to siteMap.elevationTpM / anchor.elevationTpM.
        BootstrapLevelSyncItem? ground = levels.FirstOrDefault(l => l.Ordinal == 0);
        if (ground is not null)
        {
            return ground;
        }

        double referenceTp = manifest.SiteMap?.ElevationTpM ?? manifest.Anchor!.ElevationTpM;
        return levels
            .OrderBy(l => Math.Abs(l.ElevationTpMeters - referenceTp))
            .ThenBy(l => l.ElevationTpMeters)
            .First();
    }

    private static BootstrapDxfLinkPlan PlanSiteMapDxf(
        KanizuBootstrapResolvedPaths paths,
        string dxfOutputDir,
        BootstrapLevelSyncItem? siteTargetLevel,
        KanizuBootstrapSyncOptions options,
        KanizuBootstrapExistingDocumentState? existingDocument,
        List<string> legacyFilesForCleanup)
    {
        string dxfFileName = paths.SiteMapDxfFileName;
        string outputPath = Path.Combine(dxfOutputDir, dxfFileName);

        if (!options.IncludeSiteMapDxf)
        {
            return new BootstrapDxfLinkPlan
            {
                Kind = BootstrapDxfKind.SiteMap,
                Action = BootstrapDxfLinkAction.SkipDisabled,
                SourceGeoJsonPath = paths.SiteMapGeoJson?.FullPath ?? string.Empty,
                OutputDxfFileName = dxfFileName,
                OutputDxfPath = outputPath,
                ThisViewOnly = false,
                UseSharedPlacement = true,
                TargetLevelId = siteTargetLevel?.LevelId,
                TargetLevelName = siteTargetLevel?.Name,
                TargetViewName = siteTargetLevel?.TargetFloorPlanViewName,
            };
        }

        if (paths.SiteMapGeoJson is null || !paths.SiteMapGeoJson.Exists)
        {
            return new BootstrapDxfLinkPlan
            {
                Kind = BootstrapDxfKind.SiteMap,
                Action = BootstrapDxfLinkAction.SkipMissingSource,
                SourceGeoJsonPath = paths.SiteMapGeoJson?.FullPath ?? string.Empty,
                OutputDxfFileName = dxfFileName,
                OutputDxfPath = outputPath,
                ThisViewOnly = false,
                UseSharedPlacement = true,
                TargetLevelId = siteTargetLevel?.LevelId,
                TargetLevelName = siteTargetLevel?.Name,
                TargetViewName = siteTargetLevel?.TargetFloorPlanViewName,
            };
        }

        ExistingCadLinkSnapshot? existingLink = MatchExistingCadLink(
            existingDocument?.ExistingCadLinks,
            paths.BootstrapDirectory,
            dxfFileName,
            outputPath,
            thisViewOnly: false,
            preferredOwnerViewId: null,
            out bool isLegacyMigration);

        if (isLegacyMigration && existingLink is not null && !string.IsNullOrWhiteSpace(existingLink.FullPath))
        {
            legacyFilesForCleanup.Add(existingLink.FullPath);
        }

        return new BootstrapDxfLinkPlan
        {
            Kind = BootstrapDxfKind.SiteMap,
            Action = existingLink is not null
                ? BootstrapDxfLinkAction.ReloadExistingLink
                : BootstrapDxfLinkAction.CreateNewLink,
            SourceGeoJsonPath = paths.SiteMapGeoJson.FullPath,
            OutputDxfFileName = dxfFileName,
            OutputDxfPath = outputPath,
            ThisViewOnly = false,
            UseSharedPlacement = true,
            TargetLevelId = siteTargetLevel?.LevelId,
            TargetLevelName = siteTargetLevel?.Name,
            TargetViewName = siteTargetLevel?.TargetFloorPlanViewName,
            ExistingCadLinkTypeId = existingLink?.CadLinkTypeId,
            ExistingOwnerViewId = existingLink?.OwnerViewId,
            IsMigrationFromLegacyBundleDir = isLegacyMigration,
            LegacySourcePath = isLegacyMigration ? existingLink?.FullPath : null,
        };
    }

    private static List<BootstrapDxfLinkPlan> PlanFloorGdbDxfs(
        IReadOnlyList<BootstrapLevelSyncItem> levels,
        KanizuBootstrapResolvedPaths paths,
        string dxfOutputDir,
        KanizuBootstrapSyncOptions options,
        KanizuBootstrapExistingDocumentState? existingDocument,
        List<string> legacyFilesForCleanup)
    {
        List<BootstrapDxfLinkPlan> plans = new();
        HashSet<string> usedFileNames = new(StringComparer.OrdinalIgnoreCase)
        {
            paths.SiteMapDxfFileName,
        };

        foreach (BootstrapLevelSyncItem level in levels)
        {
            if (!paths.LevelGdb2dGeoJsonsByLevelId.TryGetValue(level.LevelId, out ResolvedBootstrapFile? sourceFile))
            {
                continue;
            }

            string dxfFileName = ReserveUniqueFloorGdbDxfFileName(level.Name, usedFileNames);
            string outputPath = Path.Combine(dxfOutputDir, dxfFileName);

            BootstrapDxfLinkAction action;
            ExistingCadLinkSnapshot? existingLink = null;
            bool isLegacyMigration = false;
            if (!options.IncludeFloorGdbDxfs)
            {
                action = BootstrapDxfLinkAction.SkipDisabled;
            }
            else if (!sourceFile.Exists)
            {
                action = BootstrapDxfLinkAction.SkipMissingSource;
            }
            else
            {
                existingLink = MatchExistingCadLink(
                    existingDocument?.ExistingCadLinks,
                    paths.BootstrapDirectory,
                    dxfFileName,
                    outputPath,
                    thisViewOnly: true,
                    preferredOwnerViewId: level.MatchedFloorPlanViewId,
                    out isLegacyMigration);
                action = existingLink is not null
                    ? BootstrapDxfLinkAction.ReloadExistingLink
                    : BootstrapDxfLinkAction.CreateNewLink;
                if (isLegacyMigration && existingLink is not null && !string.IsNullOrWhiteSpace(existingLink.FullPath))
                {
                    legacyFilesForCleanup.Add(existingLink.FullPath);
                }
            }

            plans.Add(new BootstrapDxfLinkPlan
            {
                Kind = BootstrapDxfKind.FloorGdb2d,
                Action = action,
                SourceGeoJsonPath = sourceFile.FullPath,
                OutputDxfFileName = dxfFileName,
                OutputDxfPath = outputPath,
                ThisViewOnly = true,
                UseSharedPlacement = true,
                TargetLevelId = level.LevelId,
                TargetLevelName = level.Name,
                TargetViewName = level.TargetFloorPlanViewName,
                ExistingCadLinkTypeId = existingLink?.CadLinkTypeId,
                ExistingOwnerViewId = existingLink?.OwnerViewId,
                IsMigrationFromLegacyBundleDir = isLegacyMigration,
                LegacySourcePath = isLegacyMigration ? existingLink?.FullPath : null,
            });
        }

        return plans;
    }

    private static BootstrapContextBuildingsPlan PlanContextBuildings(
        KanizuBootstrapManifest manifest,
        KanizuBootstrapResolvedPaths paths,
        KanizuBootstrapSyncOptions options,
        KanizuBootstrapExistingDocumentState? existingDocument,
        string? siteMapGeoJsonContentOverride)
    {
        ContextBuildingsPlanOptions ctxOptions = options.ContextBuildingsOptions ?? new ContextBuildingsPlanOptions();
        ContextBuildingsPlanOptions effective = new()
        {
            Enabled = options.IncludeContextBuildings3D && ctxOptions.Enabled,
            MaxRadiusMeters = ctxOptions.MaxRadiusMeters,
            MinFootprintAreaSqMeters = ctxOptions.MinFootprintAreaSqMeters,
            MinHeightMeters = ctxOptions.MinHeightMeters,
            MaxBuildings = ctxOptions.MaxBuildings,
        };

        double fallbackBaseZ = manifest.SiteMap?.ElevationTpM ?? manifest.Anchor!.ElevationTpM;

        if (siteMapGeoJsonContentOverride is not null)
        {
            return KanizuBootstrapContextBuildingsPlanner.PlanFromGeoJson(
                siteMapGeoJsonContentOverride,
                manifest.Anchor!.EastingM,
                manifest.Anchor!.NorthingM,
                fallbackBaseZ,
                effective,
                existingDocument?.ExistingContextBuildingsElementId);
        }

        if (paths.SiteMapGeoJson is null || !paths.SiteMapGeoJson.Exists)
        {
            return KanizuBootstrapContextBuildingsPlanner.PlanFromGeoJson(
                siteMapGeoJsonContent: null,
                manifest.Anchor!.EastingM,
                manifest.Anchor!.NorthingM,
                fallbackBaseZ,
                effective,
                existingDocument?.ExistingContextBuildingsElementId);
        }

        return KanizuBootstrapContextBuildingsPlanner.PlanFromGeoJsonFile(
            paths.SiteMapGeoJson.FullPath,
            manifest.Anchor!.EastingM,
            manifest.Anchor!.NorthingM,
            fallbackBaseZ,
            effective,
            existingDocument?.ExistingContextBuildingsElementId);
    }

    private static BootstrapHandoverStepPlan PlanHandoverStep(
        string kind,
        ResolvedBootstrapFile? resolvedFile,
        bool enabled,
        List<string> warnings)
    {
        if (!enabled)
        {
            return new BootstrapHandoverStepPlan
            {
                HandoverKind = kind,
                Action = BootstrapHandoverAction.SkipDisabled,
                FilePath = resolvedFile?.FullPath,
                UpdateExistingOnChange = true,
            };
        }

        if (resolvedFile is null)
        {
            warnings.Add($"Optional handover '{kind}' is not specified in kanizu-bootstrap.json; skipping.");
            return new BootstrapHandoverStepPlan
            {
                HandoverKind = kind,
                Action = BootstrapHandoverAction.SkipMissingFile,
                FilePath = null,
                UpdateExistingOnChange = true,
            };
        }

        // Declared and enabled: return ExecuteImport so fail-fast preflight validates blank/missing/corrupt/unsupported handovers.
        return new BootstrapHandoverStepPlan
        {
            HandoverKind = kind,
            Action = BootstrapHandoverAction.ExecuteImport,
            FilePath = resolvedFile.FullPath,
            UpdateExistingOnChange = true,
        };
    }

    /// <summary>
    /// Matches an existing managed CAD link strictly by canonical path (either the expected external
    /// output path or the legacy <c>B/dxf-ref/&lt;file&gt;</c> path) AND matching owner view (P0-1).
    /// NEVER matches by bare filename independently of canonical path so an unrelated DXF with the same
    /// filename from another project can never be repointed.
    /// </summary>
    private static ExistingCadLinkSnapshot? MatchExistingCadLink(
        IReadOnlyList<ExistingCadLinkSnapshot>? existingLinks,
        string bootstrapDirectory,
        string dxfFileName,
        string expectedOutputPath,
        bool thisViewOnly,
        long? preferredOwnerViewId,
        out bool isLegacyMigration)
    {
        isLegacyMigration = false;
        if (existingLinks is null || existingLinks.Count == 0)
        {
            return null;
        }

        string normalizedExpected = TryNormalizePath(expectedOutputPath);
        string canonicalExpected = KanizuBootstrapDxfPathResolver.TryNormalizeCanonicalPath(expectedOutputPath);
        string legacyPath = Path.Combine(
            KanizuBootstrapDxfPathResolver.NormalizeLogicalPath(bootstrapDirectory),
            KanizuBootstrapDxfPathResolver.LegacyBundleDxfSubdirectoryName,
            dxfFileName);
        string legacyExpected = TryNormalizePath(legacyPath);
        string canonicalLegacyExpected = KanizuBootstrapDxfPathResolver.TryNormalizeCanonicalPath(legacyPath);

        List<(ExistingCadLinkSnapshot Link, int Rank, bool IsLegacy)> candidates = new();
        foreach (ExistingCadLinkSnapshot link in existingLinks)
        {
            if (link is null || string.IsNullOrWhiteSpace(link.FullPath))
            {
                continue;
            }

            if (thisViewOnly)
            {
                if (!link.IsViewSpecific || !preferredOwnerViewId.HasValue || link.OwnerViewId != preferredOwnerViewId.Value)
                {
                    continue;
                }
            }
            else if (link.IsViewSpecific)
            {
                continue;
            }

            string linkNormalizedPath = TryNormalizePath(link.FullPath);
            string linkCanonicalPath = KanizuBootstrapDxfPathResolver.TryNormalizeCanonicalPath(link.FullPath);
            string linkFileName = Path.GetFileName(linkNormalizedPath);
            if (!string.Equals(linkFileName, dxfFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool exactExternalMatch =
                (!string.IsNullOrEmpty(linkNormalizedPath)
                    && string.Equals(linkNormalizedPath, normalizedExpected, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(linkCanonicalPath)
                    && !string.IsNullOrEmpty(canonicalExpected)
                    && string.Equals(linkCanonicalPath, canonicalExpected, StringComparison.OrdinalIgnoreCase));

            bool exactLegacyMatch =
                (!string.IsNullOrEmpty(linkNormalizedPath)
                    && string.Equals(linkNormalizedPath, legacyExpected, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(linkCanonicalPath)
                    && !string.IsNullOrEmpty(canonicalLegacyExpected)
                    && string.Equals(linkCanonicalPath, canonicalLegacyExpected, StringComparison.OrdinalIgnoreCase));

            if (exactExternalMatch)
            {
                candidates.Add((link, Rank: 0, IsLegacy: false));
            }
            else if (exactLegacyMatch)
            {
                candidates.Add((link, Rank: 1, IsLegacy: true));
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        (ExistingCadLinkSnapshot chosen, _, bool chosenIsLegacy) = candidates
            .OrderBy(c => c.Rank)
            .ThenBy(c => c.Link.CadLinkTypeId)
            .First();

        isLegacyMigration = chosenIsLegacy
            && KanizuBootstrapDxfPathResolver.IsInsideLegacyBundleDxfDirectory(chosen.FullPath, bootstrapDirectory);
        return chosen;
    }

    private static string TryNormalizePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        try
        {
            return KanizuBootstrapDxfPathResolver.NormalizeLogicalPath(raw!);
        }
        catch (Exception)
        {
            return raw!.Trim();
        }
    }

    private static string FormatAnchorSummary(AdoptedBootstrapAnchorSnapshot anchor) =>
        string.Format(
            CultureInfo.InvariantCulture,
            "rev={0}, E={1:F4} m, N={2:F4} m, Z={3:F4} m, angle={4:F6} deg, lat={5:F8}, lon={6:F8}",
            anchor.AnchorRevision?.ToString(CultureInfo.InvariantCulture) ?? "none",
            anchor.EastingMeters,
            anchor.NorthingMeters,
            anchor.ElevationTpMeters,
            anchor.TrueNorthAngleDeg,
            anchor.Latitude,
            anchor.Longitude);

    private static string FormatAnchorSummary(KanizuBootstrapAnchor anchor, int? revision) =>
        string.Format(
            CultureInfo.InvariantCulture,
            "rev={0}, E={1:F4} m, N={2:F4} m, Z={3:F4} m, angle={4:F6} deg, lat={5:F8}, lon={6:F8}",
            revision?.ToString(CultureInfo.InvariantCulture) ?? "none",
            anchor.EastingM,
            anchor.NorthingM,
            anchor.ElevationTpM,
            anchor.TrueNorthAngleDeg,
            anchor.Latitude,
            anchor.Longitude);

    private static string FormatTransformSummary(SampledSharedCoordinateTransformSnapshot transform) =>
        string.Format(
            CultureInfo.InvariantCulture,
            "loc='{0}', E={1:F4} m, N={2:F4} m, Z={3:F4} m, angle={4:F6} rad, lat={5:F8}, lon={6:F8}",
            transform.ActiveProjectLocationName,
            transform.SurveyPointEastWestMeters,
            transform.SurveyPointNorthSouthMeters,
            transform.SurveyPointElevationMeters,
            transform.TrueNorthAngleRadians,
            transform.SiteLatitudeDeg,
            transform.SiteLongitudeDeg);
}
