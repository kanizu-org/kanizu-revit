using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitGeoSuite.Shell.Commands;

/// <summary>Send changes, in the Kanizu Sync menu: opens Kanizu Sync on its Send tab for review. It sends nothing.</summary>
[Transaction(TransactionMode.Manual)]
public sealed class KanizuSyncSendCommand : IExternalCommand
{
    public const string Route = "/sync/send";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements) =>
        KanizuSyncCommand.Open(commandData, Route, ref message);
}
