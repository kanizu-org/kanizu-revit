using System;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RevitGeoSuite.Core.Modules;
using RevitGeoSuite.Core.Text;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using RevitGeoSuite.FloorPlanExport.StarterKit;
using RevitGeoSuite.Shell.Commands;
using RevitGeoSuite.Shell.Standards;
using RevitGeoSuite.Shell.Updates;

namespace RevitGeoSuite.Shell;

public sealed class App : IExternalApplication
{
    internal const string TabName = "Kanizu Revit";
    private const int MaxExitIdlingAttempts = 10;

    private string? _pendingStarterKitConfigPath;
    private int? _pendingUnattendedExitCode;
    private int _pendingExitIdlingAttempts;

    public Result OnStartup(UIControlledApplication application)
    {
        // Before any CSV or shapefile is read: Revit 2025+ runs on .NET, which lacks CP932 until registered.
        CodePageEncodings.EnsureRegistered();

        // Create the shared ExternalEvent marshaller while we're in a valid Revit API context.
        RevitContext.Initialize();
        ProjectObserver.Instance.Attach();
        HostJobLifetime.Instance.Attach(application);

        EnsureRibbonTab(application);
        PushButton? standardButton = AddWebShellButtons(application);
        GisStandardNotifier.Instance.Attach(application, standardButton);
        AddUpdateButton(application);

        string? starterKitConfigPath = StarterKitBuildStartupSupport.ResolveAutoRunConfigPath(
            Environment.GetEnvironmentVariable(StarterKitBuildConfig.DefaultConfigEnvironmentVariable),
            Environment.GetEnvironmentVariable(StarterKitBuildStartupSupport.AutoRunEnvironmentVariable));
        if (starterKitConfigPath != null)
        {
            _pendingStarterKitConfigPath = starterKitConfigPath;
            application.ControlledApplication.ApplicationInitialized += OnStarterKitBuildApplicationInitialized;
        }

        // An unattended Starter Kit build must never stop on an update prompt.
        SelfUpdater.Instance.Attach(application, checkAtStartup: starterKitConfigPath == null);
        return Result.Succeeded;
    }

    public Result OnShutdown(UIControlledApplication application)
    {
        application.ControlledApplication.ApplicationInitialized -= OnStarterKitBuildApplicationInitialized;
        application.Idling -= OnPendingStarterKitExitIdling;
        GisStandardNotifier.Instance.Detach(application);
        ProjectObserver.Instance.Detach();
        SelfUpdater.Instance.Detach(application);
        WebShellWindowManager.Instance.Shutdown();
        HostJobLifetime.Instance.Shutdown(application);
        return Result.Succeeded;
    }

    private void OnStarterKitBuildApplicationInitialized(object? sender, ApplicationInitializedEventArgs e)
    {
        string? configPath = _pendingStarterKitConfigPath;
        _pendingStarterKitConfigPath = null;

        if (sender is not Autodesk.Revit.ApplicationServices.Application revitApp)
        {
            if (!string.IsNullOrWhiteSpace(configPath))
            {
                RecordStarterKitFailure(
                    configPath!,
                    new InvalidOperationException("ApplicationInitialized sender was not an Autodesk.Revit.ApplicationServices.Application instance."));
            }

            Environment.ExitCode = 1;
            Environment.Exit(1);
            return;
        }

        try
        {
            revitApp.ApplicationInitialized -= OnStarterKitBuildApplicationInitialized;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Failed to detach ApplicationInitialized handler: {ex}");
        }

        if (string.IsNullOrWhiteSpace(configPath))
        {
            return;
        }

        int exitCode = 0;
        bool wroteErrorSummary = true;
        try
        {
            Trace.WriteLine($"Kanizu Starter Kit unattended build starting from config '{configPath}'.");
            StarterKitBuildRunResult result = StarterKitBuildEntryPoint.RunFromConfigFile(revitApp, configPath!);
            if (!result.Succeeded)
            {
                exitCode = 1;
                string summary = StarterKitBuildStartupSupport.FormatVerificationFailure(
                    configPath!,
                    result.VerificationReport,
                    result.BuildReportPath);
                wroteErrorSummary = TryWriteStarterKitErrorSummary(configPath!, summary);
                Trace.WriteLine(summary);
            }
            else
            {
                Trace.WriteLine($"Kanizu Starter Kit unattended build succeeded. Report: '{result.BuildReportPath}'.");
            }
        }
        catch (Exception ex)
        {
            exitCode = 1;
            wroteErrorSummary = RecordStarterKitFailure(configPath!, ex);
        }

        RequestUnattendedRevitExit(revitApp, exitCode, requireNonZeroProcessExit: exitCode != 0 && !wroteErrorSummary);
    }

    private void RequestUnattendedRevitExit(
        Autodesk.Revit.ApplicationServices.Application revitApp,
        int exitCode,
        bool requireNonZeroProcessExit)
    {
        Environment.ExitCode = exitCode;

        // If a failed build could not write starter-kit-build-error.txt, exit non-zero directly
        // so Build-StarterKit.ps1 still fails fast instead of seeing a clean exit code 0 with no error file.
        if (requireNonZeroProcessExit)
        {
            Trace.WriteLine($"Starter Kit build error summary could not be written; terminating immediately with exit code {exitCode}.");
            Environment.Exit(exitCode);
            return;
        }

        UIApplication? uiApp = null;
        try
        {
            uiApp = new UIApplication(revitApp);
            if (TryPostExitRevit(uiApp))
            {
                return;
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Could not create UIApplication or post ExitRevit during ApplicationInitialized: {ex}");
        }

        // PostCommand can be refused before Revit reaches its first Idling tick.
        // Defer ExitRevit to a one-shot Idling handler on the fresh UIApplication so Revit closes cleanly.
        if (uiApp != null)
        {
            try
            {
                _pendingUnattendedExitCode = exitCode;
                _pendingExitIdlingAttempts = 0;
                uiApp.Idling += OnPendingStarterKitExitIdling;
                return;
            }
            catch (Exception ex)
            {
                _pendingUnattendedExitCode = null;
                Trace.WriteLine($"Failed to attach Idling exit fallback handler: {ex}");
            }
        }

        Trace.WriteLine($"Could not schedule clean Revit exit; terminating directly with exit code {exitCode}.");
        Environment.Exit(exitCode);
    }

    private void OnPendingStarterKitExitIdling(object? sender, IdlingEventArgs e)
    {
        int exitCode = _pendingUnattendedExitCode ?? 0;
        _pendingExitIdlingAttempts++;

        if (sender is UIApplication uiApp && TryPostExitRevit(uiApp))
        {
            DetachPendingStarterKitExitIdling(uiApp);
            return;
        }

        if (_pendingExitIdlingAttempts < MaxExitIdlingAttempts)
        {
            // Keep Revit firing Idling ticks without waiting for user input until PostCommand is accepted.
            e.SetRaiseWithoutDelay();
            return;
        }

        DetachPendingStarterKitExitIdling(sender as UIApplication);
        Trace.WriteLine(
            $"PostCommand(ExitRevit) stayed unavailable after {_pendingExitIdlingAttempts} Idling tick(s); exiting with code {exitCode}.");
        Environment.Exit(exitCode);
    }

    private void DetachPendingStarterKitExitIdling(UIApplication? uiApp)
    {
        _pendingUnattendedExitCode = null;
        if (uiApp != null)
        {
            try
            {
                uiApp.Idling -= OnPendingStarterKitExitIdling;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"Failed to detach Idling exit fallback handler: {ex}");
            }
        }
    }

    private static bool TryPostExitRevit(UIApplication uiApp)
    {
        try
        {
            RevitCommandId? exitCommand = RevitCommandId.LookupPostableCommandId(PostableCommand.ExitRevit);
            if (exitCommand is null || !uiApp.CanPostCommand(exitCommand))
            {
                return false;
            }

            uiApp.PostCommand(exitCommand);
            return true;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Could not post ExitRevit command: {ex}");
            return false;
        }
    }

    private static bool RecordStarterKitFailure(string configPath, Exception ex)
    {
        string summary = StarterKitBuildStartupSupport.FormatExceptionFailure(configPath, ex);
        bool wrote = TryWriteStarterKitErrorSummary(configPath, summary);
        Trace.WriteLine(summary);
        return wrote;
    }

    private static bool TryWriteStarterKitErrorSummary(string configPath, string summary)
    {
        try
        {
            StarterKitBuildStartupSupport.WriteErrorSummary(configPath, summary);
            return true;
        }
        catch (Exception writeEx)
        {
            Trace.WriteLine($"Failed to write Starter Kit build error summary: {writeEx}");
            return false;
        }
    }

    // Adds the web-shell entry points to a single panel: Georeference, Import, Export and Send to
    // Kanizu, then the GIS standard button last, because its label shows the model's state. Each
    // opens the shared WebView2 shell on its route; icons are the sidebar's Lucide glyphs.
    // Returns the GIS standard button, whose label shows the active model's state.
    private static PushButton? AddWebShellButtons(UIControlledApplication application)
    {
        try
        {
            RibbonPanel panel = GetOrCreatePanel(application, "Kanizu Revit");

            // Separators between the three large buttons give a little horizontal breathing
            // room (Revit has no per-button margin API) while keeping the single "Kanizu Revit"
            // panel label.
            panel.AddItem(CreateButton(
                "NewKanizuProject",
                NewKanizuProjectStrings.RibbonButtonLabel,
                typeof(NewKanizuProjectCommand),
                RibbonIconKind.WebNewProject,
                NewKanizuProjectStrings.RibbonTooltip,
                typeof(ZeroDocumentCommandAvailability)));

            panel.AddItem(CreateButton(
                "SyncFromKanizuBootstrap",
                "Sync from\nKanizu",
                typeof(SyncFromKanizuBootstrapCommand),
                RibbonIconKind.WebBootstrapSync,
                "Create or re-sync a full station project from a Kanizu kanizu-bootstrap.json bundle (coordinates, levels, Site Map DXF, per-floor 2D GDB DXFs, 3D context buildings, and native 3D elements)",
                typeof(ShellZeroDocumentCommandAvailability)));

            panel.AddSeparator();

            panel.AddItem(CreateButton(
                "GeoreferenceSetup",
                "Georeference",
                typeof(GeoreferenceSetupCommand),
                RibbonIconKind.WebGeoreference,
                "Open the georeference workflow"));

            panel.AddSeparator();

            panel.AddItem(CreateButton(
                "PlateauImportNew",
                "Import",
                typeof(ImportCommand),
                RibbonIconKind.WebImport,
                "Open the PLATEAU import workflow"));

            panel.AddSeparator();

            panel.AddItem(CreateButton(
                "ExportNew",
                "Export",
                typeof(ExportCommand),
                RibbonIconKind.WebExport,
                "Open the export workflow"));

            panel.AddItem(CreateButton(
                "SendToKanizu",
                "Send to\nKanizu",
                typeof(SendToKanizuCommand),
                RibbonIconKind.WebSend,
                "Audit the model and write its GIS package to the station folder for Kanizu, without 3D Tiles"));

            panel.AddItem(CreateButton(
                "ContractorHandoverCheck",
                ContractorHandoverStrings.RibbonButtonLabel,
                typeof(ContractorHandoverCheckCommand),
                RibbonIconKind.WebHandoverCheck,
                ContractorHandoverStrings.RibbonTooltip));

            panel.AddSeparator();

            return panel.AddItem(CreateButton(
                "GisStandard",
                "GIS standard",
                typeof(GisStandardCommand),
                RibbonIconKind.Default,
                "Where the active model stands against the Kanizu GIS standard")) as PushButton;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Failed to add web shell buttons: {ex}");
            return null;
        }
    }

    private static void AddUpdateButton(UIControlledApplication application)
    {
        try
        {
            RibbonPanel panel = GetOrCreatePanel(application, "Kanizu Revit");
            panel.AddSeparator();
            panel.AddItem(CreateButton(
                "CheckForUpdates",
                "Check for\nupdates",
                typeof(CheckForUpdatesCommand),
                RibbonIconKind.WebUpdate,
                "Look for a newer Kanizu Revit on GitHub. Nothing is installed without your OK.",
                typeof(AlwaysAvailable)));
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Failed to add the Check for updates button: {ex}");
        }
    }

    private static PushButtonData CreateButton(
        string commandId,
        string buttonText,
        Type commandType,
        RibbonIconKind iconKind,
        string toolTip,
        Type? availabilityType = null)
    {
        RibbonAvailabilityGuard.ValidateAssembly(commandId, commandType, availabilityType);

        PushButtonData data = new PushButtonData(
            commandId,
            buttonText,
            commandType.Assembly.Location,
            commandType.FullName)
        {
            ToolTip = toolTip,
            Image = RibbonIconFactory.CreateSmall(iconKind),
            LargeImage = RibbonIconFactory.CreateLarge(iconKind)
        };

        if (availabilityType != null)
        {
            data.AvailabilityClassName = availabilityType.FullName;
        }

        return data;
    }

    private static RibbonPanel GetOrCreatePanel(UIControlledApplication application, string panelName)
    {
        RibbonPanel? existing = application
            .GetRibbonPanels(TabName)
            .FirstOrDefault(panel => panel.Name == panelName);

        return existing ?? application.CreateRibbonPanel(TabName, panelName);
    }

    private static void EnsureRibbonTab(UIControlledApplication application)
    {
        try
        {
            application.CreateRibbonTab(TabName);
        }
        catch (Exception ex) when (IsDuplicateRibbonTabException(ex))
        {
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Failed to create ribbon tab '{TabName}': {ex}");
            throw;
        }
    }

    internal static bool IsDuplicateRibbonTabException(Exception exception)
    {
        return exception.GetType().Name.EndsWith("ArgumentException", StringComparison.Ordinal)
            && exception.Message.IndexOf("already exists", StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
