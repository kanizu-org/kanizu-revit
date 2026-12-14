using System;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitGeoSuite.Shell.Commands;

/// <summary>The Project ribbon button: opens the Project workspace, also with no project open.</summary>
[Transaction(TransactionMode.Manual)]
public sealed class ProjectCommand : IExternalCommand
{
    public const string Route = "/project";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            WebShellWorkspace.Open(commandData.Application.MainWindowHandle, Route, "Nav.Project");
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            return Result.Failed;
        }
    }
}
