using System;
using System.Runtime.CompilerServices;
using Autodesk.Revit.UI;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;

namespace RevitGeoSuite.Shell;

/// <summary>
/// Revit's own light or dark UI theme, which the shell's Match Revit setting follows. Revit 2024 added
/// <see cref="UIThemeManager"/>; a Revit that cannot answer reports <see cref="RevitTheme.Unknown"/>, and the page
/// then shows light. Read on the Revit API thread.
/// </summary>
internal static class RevitUiTheme
{
    public static string Current()
    {
        try
        {
            return ReadIsDark() ? RevitTheme.Dark : RevitTheme.Light;
        }
        catch (Exception)
        {
            return RevitTheme.Unknown;
        }
    }

    // Kept out of Current so a Revit without the theme API fails here, inside Current's catch.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ReadIsDark() =>
        FollowsWindows() ? WindowsAppTheme.AppsUseDarkTheme() : UIThemeManager.CurrentTheme == UITheme.Dark;

    // "Use system setting" in Revit's Options: Revit then takes the Windows app theme.
    private static bool FollowsWindows()
    {
        try
        {
            return ReadFollowSystemColorTheme();
        }
        catch (Exception)
        {
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ReadFollowSystemColorTheme() => UIThemeManager.FollowSystemColorTheme;
}
