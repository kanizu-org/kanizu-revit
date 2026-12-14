using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitGeoSuite.SharedUI.Localization;

namespace RevitGeoSuite.Shell.Commands;

/// <summary>The Help ribbon button: a native quick guide, so it works when the web shell cannot show.</summary>
[Transaction(TransactionMode.ReadOnly)]
public sealed class HelpCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        UiLanguage language = UiLocalizer.Instance.CurrentLanguage;
        new TaskDialog(KanizuRibbonLayout.HelpTitle.In(language))
        {
            MainContent = KanizuRibbonLayout.HelpText(language),
            CommonButtons = TaskDialogCommonButtons.Close,
        }.Show();
        return Result.Succeeded;
    }
}
