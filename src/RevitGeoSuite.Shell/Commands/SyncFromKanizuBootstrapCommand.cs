using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Microsoft.Win32;
using Newtonsoft.Json;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.Shell.Bootstrap;

namespace RevitGeoSuite.Shell.Commands;

/// <summary>Headless automation configuration JSON loaded when <see cref="KanizuBootstrapContract.DefaultConfigEnvironmentVariable"/> is set.</summary>
public sealed class KanizuBootstrapHeadlessConfig
{
    public string ManifestPath { get; set; } = string.Empty;

    public KanizuBootstrapSyncMode Mode { get; set; } = KanizuBootstrapSyncMode.CreateNewProject;

    public string? ExplicitTemplatePath { get; set; }

    public string? ProjectTemplatesDirectory { get; set; }

    public string? DxfOutputDirectory { get; set; }

    public string? SaveAsRvtPath { get; set; }

    public string? ResultOutputPath { get; set; }

    public bool IncludeSiteMapDxf { get; set; } = true;

    public bool IncludeFloorGdbDxfs { get; set; } = true;

    public bool IncludeContextBuildings3D { get; set; } = true;

    public bool IncludeShellImport { get; set; } = true;

    public bool IncludeVerticalImport { get; set; } = true;

    public bool AllowProjectAdoption { get; set; }

    public bool AllowCrsChange { get; set; }

    public bool AllowLevelMetadataOverwrite { get; set; }

    public bool AllowReanchor { get; set; }

    public double? ContextBuildingsMaxRadiusMeters { get; set; }

    public double? ContextBuildingsMinAreaSqMeters { get; set; }

    public int? ContextBuildingsMaxCount { get; set; }
}

/// <summary>
/// Revit <see cref="IExternalCommand"/> entry point for "Sync from Kanizu" (<c>PR-RVT-FromScratchSync</c>).
/// Works both from Revit's zero-document Home screen (creating a brand-new station project from
/// <c>kanizu-bootstrap.json</c>) and on an already-open project (choosing between in-place idempotent
/// re-sync or creating a new project), displaying the resolved external DXF destination and explicit
/// confirmation of any existing-vs-incoming identity, CRS, anchor, or level-metadata changes before applying.
/// </summary>
[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public sealed class SyncFromKanizuBootstrapCommand : IExternalCommand
{
    public const string Route = "/sync/bundle";
    private const string DialogTitle = "Sync Station from Kanizu";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        if (commandData?.Application?.Application is null)
        {
            message = "Revit Application context is unavailable.";
            return Result.Failed;
        }

        UIApplication uiApp = commandData.Application;
        Application app = uiApp.Application;

        // Headless automation support when KANIZU_BOOTSTRAP_SYNC_CONFIG is set.
        string? headlessConfigPath = Environment.GetEnvironmentVariable(KanizuBootstrapContract.DefaultConfigEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(headlessConfigPath))
        {
            return ExecuteHeadless(uiApp, app, headlessConfigPath!, ref message);
        }

        if (WebShellEnvironment.IsRuntimeAvailable())
        {
            WebShellWorkspace.Open(uiApp.MainWindowHandle, Route, "Nav.Sync");
            return Result.Succeeded;
        }

        return ExecuteInteractive(uiApp, app, ref message);
    }

    private static Result ExecuteInteractive(UIApplication uiApp, Application app, ref string message)
    {
        try
        {
            OpenFileDialog openDialog = new()
            {
                Title = "Select Kanizu Bootstrap Manifest (kanizu-bootstrap.json)",
                Filter = "Kanizu Bootstrap Manifest (kanizu-bootstrap.json)|kanizu-bootstrap.json|JSON Files (*.json)|*.json",
                CheckFileExists = true,
            };

            if (openDialog.ShowDialog() != true || string.IsNullOrWhiteSpace(openDialog.FileName))
            {
                return Result.Cancelled;
            }

            string manifestPath = openDialog.FileName;
            LoadedKanizuBootstrap loaded = KanizuBootstrapManifestLoader.Load(manifestPath);

            // P0-1: Resolve external DXF output directory using the shared resolver and display before applying.
            string resolvedDxfDir = KanizuBootstrapSyncPlanner.ResolveDxfOutputDirectory(
                loaded.Paths.BootstrapDirectory,
                explicitDir: null);

            Document? activeDoc = uiApp.ActiveUIDocument?.Document;
            bool hasEditableDoc = activeDoc is not null && !activeDoc.IsFamilyDocument && !activeDoc.IsReadOnly;

            KanizuBootstrapSyncMode mode = KanizuBootstrapSyncMode.CreateNewProject;
            if (hasEditableDoc)
            {
                TaskDialog modeDialog = new(DialogTitle)
                {
                    MainInstruction = $"Sync '{loaded.Manifest.StationName}' from Kanizu",
                    MainContent =
                        $"An editable project ('{activeDoc!.Title}') is currently open.\n"
                        + $"External reference DXFs will be written to:\n  {resolvedDxfDir}\n\n"
                        + "Choose whether to re-sync in place (reloading linked DXFs & updating 3D elements) "
                        + "or create a brand-new station project from the Kanizu StarterKit template.",
                    CommonButtons = TaskDialogCommonButtons.Cancel,
                };
                modeDialog.AddCommandLink(
                    TaskDialogCommandLinkId.CommandLink1,
                    $"Re-sync into open project ('{activeDoc.Title}')",
                    "Reloads KNZ_Ref_SiteMap.dxf & per-floor KNZ_Ref_GDB_*.dxf externally, refreshes 3D context buildings, and updates native 3D elements.");
                modeDialog.AddCommandLink(
                    TaskDialogCommandLinkId.CommandLink2,
                    "Create brand-new station project from template",
                    "Starts from Kanizu StarterKit .rte, configures shared coordinates, creates levels & views, links external reference DXFs, and builds 3D elements.");

                TaskDialogResult choice = modeDialog.Show();
                if (choice == TaskDialogResult.CommandLink1)
                {
                    mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument;
                }
                else if (choice == TaskDialogResult.CommandLink2)
                {
                    mode = KanizuBootstrapSyncMode.CreateNewProject;
                }
                else
                {
                    return Result.Cancelled;
                }
            }

            KanizuBootstrapSyncOptions options = new()
            {
                Mode = mode,
                DxfOutputDirectory = resolvedDxfDir,
            };

            // P0-3 / P0-4: Inspect existing vs incoming values and require explicit user confirmation before applying.
            if (mode == KanizuBootstrapSyncMode.SyncIntoOpenDocument && activeDoc is not null)
            {
                KanizuBootstrapExistingDocumentState existingState = KanizuBootstrapSyncCoordinator.ReadExistingDocumentState(activeDoc);
                IReadOnlyList<BootstrapAuthorizationRequirement> requirements =
                    KanizuBootstrapSyncPlanner.InspectAuthorizationRequirements(loaded, options, existingState);

                BootstrapAuthorizationRequirement? hardBlock = requirements.FirstOrDefault(r => r.IsHardBlock);
                if (hardBlock is not null)
                {
                    message = hardBlock.Message;
                    TaskDialog.Show(
                        DialogTitle,
                        $"Kanizu Bootstrap Sync was blocked by a safety check:\n\n{hardBlock.Message}\n\n"
                        + $"Existing: {hardBlock.ExistingValue}\nIncoming: {hardBlock.IncomingValue}");
                    return Result.Failed;
                }

                if (!ConfirmInteractiveApply(loaded, resolvedDxfDir, activeDoc.Title ?? string.Empty, requirements, options))
                {
                    return Result.Cancelled;
                }
            }
            else
            {
                SaveFileDialog saveDialog = new()
                {
                    Title = "Save New Kanizu Station Project (.rvt)",
                    Filter = "Revit Project (*.rvt)|*.rvt",
                    DefaultExt = ".rvt",
                    FileName = KanizuBootstrapSyncPlanner.SanitizeFileNameStem(loaded.Manifest.StationId, "station") + ".rvt",
                };
                if (saveDialog.ShowDialog() != true || string.IsNullOrWhiteSpace(saveDialog.FileName))
                {
                    return Result.Cancelled;
                }

                options.SaveAsRvtPath = saveDialog.FileName;

                if (!ConfirmInteractiveCreateNew(app, loaded, options, resolvedDxfDir, options.SaveAsRvtPath))
                {
                    return Result.Cancelled;
                }
            }

            (_, KanizuBootstrapSyncResult syncResult) = KanizuBootstrapSyncCoordinator.Execute(
                app,
                manifestPath,
                options,
                openDocument: mode == KanizuBootstrapSyncMode.SyncIntoOpenDocument ? activeDoc : null,
                closeCreatedDocumentAfterSave: mode == KanizuBootstrapSyncMode.CreateNewProject);

            if (!syncResult.Succeeded)
            {
                message = syncResult.FailureReason ?? "Kanizu Bootstrap Sync failed.";
                TaskDialog.Show(DialogTitle, syncResult.FormatHumanSummary());
                return Result.Failed;
            }

            if (mode == KanizuBootstrapSyncMode.CreateNewProject
                && !string.IsNullOrWhiteSpace(syncResult.SavedRvtPath)
                && File.Exists(syncResult.SavedRvtPath))
            {
                uiApp.OpenAndActivateDocument(syncResult.SavedRvtPath!);
            }

            TaskDialog.Show(DialogTitle, syncResult.FormatHumanSummary());
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            TaskDialog.Show(DialogTitle, $"Kanizu Bootstrap Sync failed:\n{ex.Message}");
            return Result.Failed;
        }
    }

    private static bool ConfirmInteractiveCreateNew(
        Application app,
        LoadedKanizuBootstrap loaded,
        KanizuBootstrapSyncOptions options,
        string resolvedDxfDir,
        string saveAsRvtPath)
    {
        string templateSeedLine;
        try
        {
            ResolvedTemplateSeed previewSeed = KanizuBootstrapSyncCoordinator.ResolveRuntimeTemplateSeed(app, options);
            templateSeedLine = ResolvedTemplateSeed.DescribePendingInspection(previewSeed.Path);
        }
        catch (Exception ex)
        {
            templateSeedLine = $"Template seed: could not resolve automatically ({ex.Message})";
        }

        TaskDialog confirmDialog = new(DialogTitle)
        {
            MainInstruction = $"Create new project for '{loaded.Manifest.StationName}'?",
            MainContent =
                $"Target RVT: {saveAsRvtPath}\n"
                + $"{templateSeedLine}\n"
                + $"External DXF output directory: {resolvedDxfDir}\n"
                + $"CRS: EPSG:{loaded.Manifest.Crs!.ProjectEpsg}"
                + (loaded.Manifest.Crs.VerticalDatumEpsg.HasValue ? $" / VDatum EPSG:{loaded.Manifest.Crs.VerticalDatumEpsg.Value}" : string.Empty)
                + (!string.IsNullOrWhiteSpace(loaded.Manifest.Crs.NorthReference) ? $" / {loaded.Manifest.Crs.NorthReference}" : string.Empty),
            CommonButtons = TaskDialogCommonButtons.Ok | TaskDialogCommonButtons.Cancel,
        };
        return confirmDialog.Show() == TaskDialogResult.Ok;
    }

    private static bool ConfirmInteractiveApply(
        LoadedKanizuBootstrap loaded,
        string resolvedDxfDir,
        string documentTitle,
        IReadOnlyList<BootstrapAuthorizationRequirement> requirements,
        KanizuBootstrapSyncOptions options)
    {
        StringBuilder details = new();
        details.AppendLine($"Target document: {documentTitle}");
        details.AppendLine($"Station: {loaded.Manifest.StationName} ({loaded.Manifest.StationId})");
        details.AppendLine($"External DXF output directory: {resolvedDxfDir}");

        if (requirements.Count > 0)
        {
            details.AppendLine();
            details.AppendLine("The following protected changes require explicit confirmation:");
            foreach (BootstrapAuthorizationRequirement req in requirements)
            {
                details.AppendLine($"- [{req.FlagName}] {req.Message}");
                details.AppendLine($"    Existing: {req.ExistingValue}");
                details.AppendLine($"    Incoming: {req.IncomingValue}");
            }
        }

        TaskDialog confirmDialog = new(DialogTitle)
        {
            MainInstruction = requirements.Count > 0
                ? $"Authorize protected changes and sync '{loaded.Manifest.StationName}'?"
                : $"Confirm sync '{loaded.Manifest.StationName}' into '{documentTitle}'?",
            MainContent = details.ToString(),
            CommonButtons = TaskDialogCommonButtons.Ok | TaskDialogCommonButtons.Cancel,
        };

        if (confirmDialog.Show() != TaskDialogResult.Ok)
        {
            return false;
        }

        foreach (BootstrapAuthorizationRequirement req in requirements)
        {
            if (string.Equals(req.FlagName, nameof(KanizuBootstrapSyncOptions.AllowProjectAdoption), StringComparison.Ordinal))
            {
                options.AllowProjectAdoption = true;
            }
            else if (string.Equals(req.FlagName, nameof(KanizuBootstrapSyncOptions.AllowCrsChange), StringComparison.Ordinal))
            {
                options.AllowCrsChange = true;
            }
            else if (string.Equals(req.FlagName, nameof(KanizuBootstrapSyncOptions.AllowLevelMetadataOverwrite), StringComparison.Ordinal))
            {
                options.AllowLevelMetadataOverwrite = true;
            }
            else if (string.Equals(req.FlagName, nameof(KanizuBootstrapSyncOptions.AllowReanchor), StringComparison.Ordinal))
            {
                options.AllowReanchor = true;
            }
        }

        return true;
    }

    private static Result ExecuteHeadless(UIApplication uiApp, Application app, string configPath, ref string message)
    {
        KanizuBootstrapHeadlessConfig? config = null;
        try
        {
            if (!File.Exists(configPath))
            {
                message = $"Kanizu bootstrap sync config not found at '{configPath}'.";
                return Result.Failed;
            }

            string json = File.ReadAllText(configPath, Encoding.UTF8);
            config = JsonConvert.DeserializeObject<KanizuBootstrapHeadlessConfig>(json)
                ?? throw new InvalidOperationException("Failed to deserialize KanizuBootstrapHeadlessConfig.");

            KanizuBootstrapSyncOptions options = new()
            {
                Mode = config.Mode,
                ExplicitTemplatePath = config.ExplicitTemplatePath,
                ProjectTemplatesDirectory = config.ProjectTemplatesDirectory,
                DxfOutputDirectory = config.DxfOutputDirectory,
                SaveAsRvtPath = config.SaveAsRvtPath,
                IncludeSiteMapDxf = config.IncludeSiteMapDxf,
                IncludeFloorGdbDxfs = config.IncludeFloorGdbDxfs,
                IncludeContextBuildings3D = config.IncludeContextBuildings3D,
                IncludeShellImport = config.IncludeShellImport,
                IncludeVerticalImport = config.IncludeVerticalImport,
                AllowProjectAdoption = config.AllowProjectAdoption,
                AllowCrsChange = config.AllowCrsChange,
                AllowLevelMetadataOverwrite = config.AllowLevelMetadataOverwrite,
                AllowReanchor = config.AllowReanchor,
                ContextBuildingsOptions = new ContextBuildingsPlanOptions
                {
                    Enabled = config.IncludeContextBuildings3D,
                    MaxRadiusMeters = config.ContextBuildingsMaxRadiusMeters ?? ContextBuildingsPlanOptions.DefaultMaxRadiusMeters,
                    MinFootprintAreaSqMeters = config.ContextBuildingsMinAreaSqMeters ?? ContextBuildingsPlanOptions.DefaultMinFootprintAreaSqMeters,
                    MaxBuildings = config.ContextBuildingsMaxCount ?? ContextBuildingsPlanOptions.DefaultMaxBuildings,
                },
            };

            if (config.Mode == KanizuBootstrapSyncMode.CreateNewProject
                && string.IsNullOrWhiteSpace(config.SaveAsRvtPath))
            {
                message = "Headless CreateNewProject mode requires a non-empty SaveAsRvtPath.";
                WriteHeadlessResultIfConfigured(config.ResultOutputPath, new KanizuBootstrapSyncResult
                {
                    Succeeded = false,
                    FailureReason = message,
                });
                return Result.Failed;
            }

            (Document? returnedDoc, KanizuBootstrapSyncResult result) = KanizuBootstrapSyncCoordinator.Execute(
                app,
                config.ManifestPath,
                options,
                openDocument: uiApp.ActiveUIDocument?.Document,
                closeCreatedDocumentAfterSave: config.Mode == KanizuBootstrapSyncMode.CreateNewProject);

            if (config.Mode == KanizuBootstrapSyncMode.CreateNewProject
                && returnedDoc is not null
                && returnedDoc.IsValidObject)
            {
                try
                {
                    returnedDoc.Close(false);
                }
                catch (Exception)
                {
                    // Best-effort cleanup of any unclosed created document in headless mode.
                }
            }

            WriteHeadlessResultIfConfigured(config.ResultOutputPath, result);

            if (!result.Succeeded)
            {
                message = result.FailureReason ?? "Kanizu Bootstrap Sync failed.";
                return Result.Failed;
            }

            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = $"Kanizu Bootstrap Sync failed: {ex.Message}";
            WriteHeadlessResultIfConfigured(config?.ResultOutputPath, new KanizuBootstrapSyncResult
            {
                Succeeded = false,
                FailureReason = ex.Message,
            });
            return Result.Failed;
        }
    }

    private static void WriteHeadlessResultIfConfigured(string? resultOutputPath, KanizuBootstrapSyncResult result)
    {
        if (string.IsNullOrWhiteSpace(resultOutputPath))
        {
            return;
        }

        try
        {
            string outPath = Path.GetFullPath(resultOutputPath!.Trim());
            string? outDir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            File.WriteAllText(outPath, result.ToJson(indented: true), new UTF8Encoding(false));
        }
        catch (Exception)
        {
            // Ignore secondary failure writing headless result JSON.
        }
    }
}
