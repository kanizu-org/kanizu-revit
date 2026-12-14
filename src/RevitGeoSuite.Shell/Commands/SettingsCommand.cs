using System;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitGeoSuite.Shell.Commands;

/// <summary>The Settings ribbon button: opens Settings in the shared window, also with no project open.</summary>
[Transaction(TransactionMode.Manual)]
public sealed class SettingsCommand : IExternalCommand
{
    public const string Route = "/settings";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            WebShellWorkspace.Open(commandData.Application.MainWindowHandle, Route, "Nav.Settings");
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            return Result.Failed;
        }
    }
}
