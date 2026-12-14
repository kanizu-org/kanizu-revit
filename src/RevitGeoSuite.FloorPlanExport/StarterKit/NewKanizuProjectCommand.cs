using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Interop;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Microsoft.Win32;
using RevitGeoSuite.FloorPlanExport.Commands;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using RevitGeoSuite.FloorPlanExport.UI;

namespace RevitGeoSuite.FloorPlanExport.StarterKit;

/// <summary>
/// Allows the <c>New Kanizu Project</c> ribbon button to stay enabled in Revit's zero-document state
/// (Revit Home / no active project open) as well as on project documents, while disabling it on family documents.
/// </summary>
public sealed class ZeroDocumentCommandAvailability : IExternalCommandAvailability
{
    public bool IsCommandAvailable(UIApplication applicationData, CategorySet selectedCategories)
    {
        if (applicationData is null)
        {
            return false;
        }

        Document? activeDoc = applicationData.ActiveUIDocument?.Document;
        return activeDoc is null || !activeDoc.IsFamilyDocument;
    }
}

/// <summary>
/// Revit <see cref="IExternalCommand"/> entry point for T9 ("New Kanizu Project").
/// Supports BOTH interactive UI execution (via <see cref="NewKanizuProjectDialog"/> + bilingual
/// EN/JA <see cref="NewKanizuProjectResultDialog"/>) and headless/batch automation via the
/// <see cref="NewKanizuProjectOptions.DefaultConfigEnvironmentVariable"/> JSON configuration path.
/// </summary>
[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public sealed class NewKanizuProjectCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        if (commandData?.Application?.Application is null)
        {
            message = "Revit Application context is unavailable.";
            return Result.Failed;
        }

        UIApplication uiApp = commandData.Application;
        Application app = uiApp.Application;

        // Headless / automation entry point when KANIZU_NEW_PROJECT_CONFIG is set.
        string? configPath = Environment.GetEnvironmentVariable(NewKanizuProjectOptions.DefaultConfigEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            return ExecuteHeadless(uiApp, app, configPath!, ref message);
        }

        return ExecuteInteractive(uiApp, app, ref message);
    }

    /// <summary>Headless execution path usable from automated test harnesses or batch scripts.</summary>
    public static NewKanizuProjectResult RunHeadless(
        Application application,
        NewKanizuProjectOptions options,
        Document? activeDocument = null,
        StarterKitSpec? kitSpec = null)
    {
        if (application is null)
        {
            throw new ArgumentNullException(nameof(application));
        }

        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }

        NewKanizuProjectPlanner.ValidateHeadlessOptions(options, hasActiveDocument: activeDocument != null);

        NewKanizuProjectResult result;
        if (options.InitializationMode == NewKanizuProjectInitializationMode.CreateFromTemplate)
        {
            (_, result) = NewKanizuProjectBootstrapper.CreateNewProject(
                application,
                options,
                kitSpec,
                options.SaveAsRvtPath,
                closeAfterSave: true);
        }
        else
        {
            result = NewKanizuProjectBootstrapper.InitializeOpenDocument(activeDocument!, options, kitSpec);
        }

        if (!string.IsNullOrWhiteSpace(options.ResultOutputPath))
        {
            string outPath = Path.GetFullPath(options.ResultOutputPath!.Trim());
            string? dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(outPath, result.ToJson(indented: true), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        return result;
    }

    private static Result ExecuteHeadless(UIApplication uiApp, Application app, string configPath, ref string message)
    {
        try
        {
            if (!File.Exists(configPath))
            {
                message = $"New Kanizu Project config file not found at '{configPath}'.";
                return Result.Failed;
            }

            string json = File.ReadAllText(configPath, Encoding.UTF8);
            NewKanizuProjectOptions options = NewKanizuProjectOptions.FromJson(json);
            NewKanizuProjectResult result = RunHeadless(app, options, uiApp.ActiveUIDocument?.Document);
            if (!result.Succeeded)
            {
                message = options.InitializationMode == NewKanizuProjectInitializationMode.CreateFromTemplate
                    ? NewKanizuProjectStrings.FormatCreateProjectRefused(
                        NewKanizuProjectLanguage.English,
                        result.PostInitReadiness,
                        result.TemplateSeed,
                        options.SaveAsRvtPath)
                    : $"New Kanizu Project post-init readiness failed ({result.PostInitReadiness.FailCount} failure(s)).";
                return Result.Failed;
            }

            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = $"New Kanizu Project failed: {ex.Message}";
            return Result.Failed;
        }
    }

    private static Result ExecuteInteractive(UIApplication uiApp, Application app, ref string message)
    {
        NewKanizuProjectLanguage language = CommandLanguageResolver.Resolve() == UiLanguage.Japanese
            ? NewKanizuProjectLanguage.Japanese
            : NewKanizuProjectLanguage.English;

        Document? activeDoc = uiApp.ActiveUIDocument?.Document;
        bool hasEditableActiveDoc = activeDoc != null && !activeDoc.IsFamilyDocument && !activeDoc.IsReadOnly;
        StaleIdentitySnapshot? staleSnapshot = hasEditableActiveDoc
            ? NewKanizuProjectBootstrapper.ReadStaleIdentitySnapshot(activeDoc!)
            : null;

        string revitYear = ResolveRevitYear(app);
        (string kitVersion, string templateFileName) = ResolveEmbeddedKitMetadata();
        StarterKitSettingsStore settingsStore = new();
        string? initialTemplatePath = settingsStore.ResolveExistingTemplatePath(revitYear, kitVersion, templateFileName);
        string defaultStarterKitOutputDir = settingsStore.GetDefaultOutputDirectory(kitVersion, revitYear);

        try
        {
            NewKanizuProjectDialog dialog = new(
                language,
                staleSnapshot,
                hasEditableActiveDoc,
                initialTemplatePath,
                defaultStarterKitOutputDir,
                outputDir => GenerateStarterKitInApp(app, language, revitYear, outputDir, settingsStore));
            if (uiApp.MainWindowHandle != IntPtr.Zero)
            {
                new WindowInteropHelper(dialog).Owner = uiApp.MainWindowHandle;
            }

            if (dialog.ShowDialog() != true || dialog.SelectedOptions is null)
            {
                return Result.Cancelled;
            }

            NewKanizuProjectOptions options = dialog.SelectedOptions;
            NewKanizuProjectResult result;
            if (options.InitializationMode == NewKanizuProjectInitializationMode.CreateFromTemplate)
            {
                if (string.IsNullOrWhiteSpace(options.SaveAsRvtPath))
                {
                    NewKanizuProjectPlan previewPlan = NewKanizuProjectPlanner.Plan(options);
                    SaveFileDialog saveDialog = new()
                    {
                        Title = NewKanizuProjectStrings.Select(
                            language,
                            "Save New Kanizu Project (.rvt)",
                            "新規 Kanizu プロジェクト (.rvt) の保存先"),
                        Filter = "Revit Project (*.rvt)|*.rvt",
                        DefaultExt = ".rvt",
                        FileName = previewPlan.ProjectKey + ".rvt",
                    };
                    if (saveDialog.ShowDialog() != true || string.IsNullOrWhiteSpace(saveDialog.FileName))
                    {
                        return Result.Cancelled;
                    }

                    options.SaveAsRvtPath = saveDialog.FileName;
                }

                (_, NewKanizuProjectResult createdResult) = NewKanizuProjectBootstrapper.CreateNewProject(
                    app,
                    options,
                    saveAsRvtPath: options.SaveAsRvtPath,
                    closeAfterSave: true);
                if (!createdResult.Succeeded)
                {
                    // Nothing was saved or opened; the template is not remembered as a working seed.
                    message = NewKanizuProjectStrings.FormatCreateProjectRefused(
                        language,
                        createdResult.PostInitReadiness,
                        createdResult.TemplateSeed,
                        options.SaveAsRvtPath);
                    TaskDialog.Show(NewKanizuProjectStrings.CommandTitle(language), message);
                    return Result.Failed;
                }

                result = createdResult;

                if (!string.IsNullOrWhiteSpace(options.TemplatePath) && File.Exists(options.TemplatePath))
                {
                    TryRememberTemplatePath(settingsStore, revitYear, options.TemplatePath!);
                }

                if (!string.IsNullOrWhiteSpace(options.SaveAsRvtPath) && File.Exists(options.SaveAsRvtPath))
                {
                    uiApp.OpenAndActivateDocument(options.SaveAsRvtPath!);
                }
            }
            else
            {
                result = NewKanizuProjectBootstrapper.InitializeOpenDocument(activeDoc!, options);
            }

            NewKanizuProjectResultSummary summary = new(
                result.ModelId,
                result.Plan.ModelRole,
                result.Plan.KitVersion,
                result.Plan.GisStandardVersion,
                result.PostInitReadiness.IsReady,
                result.Levels
                    .Select(l => new NewKanizuProjectResultLevelSummary(l.LevelName, l.Ordinal, l.ElevationMeters, l.LevelId))
                    .ToList(),
                result.CreatedWorksets,
                result.CreatedViews,
                result.Warnings,
                templateSeedSummary: result.TemplateSeed.Describe(language));

            NewKanizuProjectResultDialog resultDialog = new(language, summary);
            if (uiApp.MainWindowHandle != IntPtr.Zero)
            {
                new WindowInteropHelper(resultDialog).Owner = uiApp.MainWindowHandle;
            }

            resultDialog.ShowDialog();
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            TaskDialog.Show(
                NewKanizuProjectStrings.CommandTitle(language),
                NewKanizuProjectStrings.Select(
                    language,
                    $"Could not initialize New Kanizu Project:\n{ex.Message}",
                    $"新規 Kanizu プロジェクトの初期化に失敗しました:\n{ex.Message}"));
            return Result.Failed;
        }
    }

    private static StarterKitGenerationResult GenerateStarterKitInApp(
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

    private static string ResolveRevitYear(Application app)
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

    private static (string KitVersion, string TemplateFileName) ResolveEmbeddedKitMetadata()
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

    private static void TryRememberTemplatePath(StarterKitSettingsStore settingsStore, string revitYear, string templatePath)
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
