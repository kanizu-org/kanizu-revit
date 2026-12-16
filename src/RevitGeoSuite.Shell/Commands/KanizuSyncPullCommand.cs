using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitGeoSuite.Shell.Commands;

/// <summary>Pull latest, in the Kanizu Sync menu: opens Kanizu Sync on the GDB edits that wait for the model. It applies nothing.</summary>
[Transaction(TransactionMode.Manual)]
public sealed class KanizuSyncPullCommand : IExternalCommand
{
    public const string Route = "/sync/review";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements) =>
        KanizuSyncCommand.Open(commandData, Route, ref message);
}
