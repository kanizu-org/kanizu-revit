using System;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitGeoSuite.SharedUI.Localization;

namespace RevitGeoSuite.Shell.Commands;

/// <summary>The Kanizu Sync ribbon button: opens the Sync workspace on its first tab. It sends nothing.</summary>
[Transaction(TransactionMode.Manual)]
public sealed class KanizuSyncCommand : IExternalCommand
{
    public const string Route = "/sync";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements) =>
        Open(commandData, Route, ref message);

    /// <summary>Opens Kanizu Sync on <paramref name="route"/>, or says why it cannot without a project model.</summary>
    internal static Result Open(ExternalCommandData commandData, string route, ref string message)
    {
        try
        {
            Document? document = commandData.Application.ActiveUIDocument?.Document;
            if (document == null || document.IsFamilyDocument)
            {
                UiLanguage language = UiLocalizer.Instance.CurrentLanguage;
                TaskDialog.Show(KanizuRibbonLayout.Button("KanizuSync").Label.In(language).Replace("\n", " "), KanizuRibbonLayout.SyncNeedsProject.In(language));
                return Result.Cancelled;
            }

            WebShellWorkspace.Open(commandData.Application.MainWindowHandle, route, "Nav.Sync");
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            return Result.Failed;
        }
    }
}
