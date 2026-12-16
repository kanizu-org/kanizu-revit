using System;
using Autodesk.Revit.ApplicationServices;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;

namespace RevitGeoSuite.FloorPlanExport.StarterKit;

public static class StarterKitInAppHelpers
{
    public static StarterKitGenerationResult GenerateStarterKitInApp(
        Application app,
        NewKanizuProjectLanguage language,
        string revitYear,
        string outputDirectory,
        StarterKitSettingsStore settingsStore)
    {
        try
        {
            bool preferJapanese = language == NewKanizuProjectLanguage.Japanese || SafeIsJapaneseRevit(app);
            StarterKitBuildConfig config = StarterKitInAppBuildConfigResolver.Resolve(new StarterKitInAppBuildInputs
            {
                RevitYear = revitYear,
                OutputDirectory = outputDirectory,
                RevitFamilyTemplatePath = SafeReadApplicationString(() => app.FamilyTemplatePath),
                RevitDefaultProjectTemplatePath = SafeReadApplicationString(() => app.DefaultProjectTemplate),
                ProgramDataDirectory = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                PreferJapaneseSeedTemplates = preferJapanese,
                IncludeOptionalFamilies = true,
            });

            StarterKitBuildRunResult runResult = StarterKitBuildEntryPoint.Run(app, config);
            if (!runResult.Succeeded)
            {
                return StarterKitGenerationResult.Failure(
                    NewKanizuProjectStrings.FormatStarterKitVerificationFailedError(
                        language,
                        runResult.VerificationReport.DiffCount,
                        runResult.VerificationReport.RfaLintErrorCount,
                        runResult.BuildReportPath));
            }

            string generatedRtePath = runResult.TemplateResult.OutputRtePath;
            TryRememberTemplatePath(settingsStore, revitYear, generatedRtePath);
            return StarterKitGenerationResult.Success(
                generatedRtePath,
                runResult.CatalogResult.Results.Count,
                runResult.OutputDirectory);
        }
        catch (Exception ex)
        {
            return StarterKitGenerationResult.Failure(
                NewKanizuProjectStrings.FormatStarterKitGenerationFailedError(language, ex.Message));
        }
    }

    public static string ResolveRevitYear(Application app)
    {
#if REVIT2027
        const string fallbackYear = "2027";
#elif REVIT2026
        const string fallbackYear = "2026";
#elif REVIT2025
        const string fallbackYear = "2025";
#else
        const string fallbackYear = "2024";
#endif
        return StarterKitInAppBuildConfigResolver.NormalizeRevitYear(
            SafeReadApplicationString(() => app.VersionNumber),
            fallbackYear);
    }

    public static (string KitVersion, string TemplateFileName) ResolveEmbeddedKitMetadata()
    {
        try
        {
            StarterKitLoadResult loadResult = StarterKitSpecLoader.LoadEmbedded();
            if (loadResult.Spec != null)
            {
                return (
                    loadResult.Spec.Header.KitVersion,
                    StarterKitPackagePlanner.GetTemplateFileName(loadResult.Spec));
            }
        }
        catch (Exception)
        {
            // Fall back cleanly if embedded metadata lookup fails unexpectedly.
        }

        return ("1.0.0", StarterKitSettingsStore.DefaultTemplateFileName);
    }

    private static string? SafeReadApplicationString(Func<string?> reader)
    {
        try
        {
            string? value = reader();
            return string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool SafeIsJapaneseRevit(Application app)
    {
        try
        {
            return app.Language == LanguageType.Japanese;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static void TryRememberTemplatePath(StarterKitSettingsStore settingsStore, string revitYear, string templatePath)
    {
        try
        {
            settingsStore.SaveRememberedTemplatePath(revitYear, templatePath);
        }
        catch (Exception)
        {
            // Best-effort persistence: never fail project initialization or generation due to local settings I/O.
        }
    }
}
