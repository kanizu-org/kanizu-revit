using System;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitGeoSuite.SharedUI.Localization;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Shell.Handlers;

namespace RevitGeoSuite.Shell.Commands;

/// <summary>
/// The earlier Send to Kanizu ribbon command, kept so old shortcuts and scripts still work. It is no
/// longer on the ribbon: it opens Kanizu Sync on its Send tab, which sends only when the user does.
/// </summary>
[Transaction(TransactionMode.Manual)]
public sealed class SendToKanizuCommand : IExternalCommand
{
    public const string Route = "/sync/send";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            Document? document = commandData.Application.ActiveUIDocument?.Document;
            if (document == null || document.IsFamilyDocument)
            {
                TaskDialog.Show(UiLocalizer.Instance.Get("Nav.Send"), UiLocalizer.Instance.Get("Send.Error.NoProject"));
                return Result.Cancelled;
            }

            var window = WebShellWindowManager.Instance.GetOrCreateWindow(new WebShellOptions
            {
                InitialRoute = Route,
                TitleKey = "Nav.Send",
                OwnerHandle = commandData.Application.MainWindowHandle,
                Handlers = Array.Empty<IRpcHandler>(),
                RegisterHandlers = WebShellHandlerRegistry.RegisterAll,
            });
            window.NavigateTo(Route);
            window.Show();
            window.Activate();
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            return Result.Failed;
        }
    }
}
