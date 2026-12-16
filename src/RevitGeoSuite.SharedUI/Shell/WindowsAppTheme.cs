using System;
using Microsoft.Win32;

namespace RevitGeoSuite.SharedUI.Shell;

/// <summary>
/// The Windows app theme, which Revit follows when set to use the system setting, and the frame colours
/// the shell window opens on so it does not flash the wrong ground before the page paints (Kanizu's
/// Framed sheet tokens).
/// </summary>
public static class WindowsAppTheme
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    /// <summary>Framed sheet frame colour, light: #E7EDEB.</summary>
    public static readonly (byte R, byte G, byte B) LightFrame = (0xE7, 0xED, 0xEB);

    /// <summary>Framed sheet frame colour, dark: #0F1211.</summary>
    public static readonly (byte R, byte G, byte B) DarkFrame = (0x0F, 0x12, 0x11);

    /// <summary>True when Windows apps use the dark theme (AppsUseLightTheme = 0).</summary>
    public static bool AppsUseDarkTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The frame colour for a light or dark page.</summary>
    public static (byte R, byte G, byte B) FrameColor(bool dark) => dark ? DarkFrame : LightFrame;
}
