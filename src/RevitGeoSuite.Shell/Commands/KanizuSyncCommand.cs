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

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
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

            WebShellWorkspace.Open(commandData.Application.MainWindowHandle, Route, "Nav.Sync");
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            return Result.Failed;
        }
    }
}
