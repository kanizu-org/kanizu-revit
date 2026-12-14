using System;
using RevitGeoSuite.SharedUI.Shell;

namespace RevitGeoSuite.Shell;

internal static class WebShellWorkspace
{
    /// <summary>
    /// Shows <paramref name="route"/> in the shared shell window. A new window starts on it and an open
    /// window navigates to it, so the cold and the warm route are the same. Opening only navigates.
    /// </summary>
    public static void Open(IntPtr owner, string route, string titleKey)
    {
        var window = WebShellWindowManager.Instance.GetOrCreateWindow(new WebShellOptions
        {
            InitialRoute = route,
            TitleKey = titleKey,
            OwnerHandle = owner,
            Handlers = Array.Empty<IRpcHandler>(),
            RegisterHandlers = WebShellHandlerRegistry.RegisterAll,
        });
        window.NavigateTo(route);
        window.Show();
        window.Activate();
    }
}
