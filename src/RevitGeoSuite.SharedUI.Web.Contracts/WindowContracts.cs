namespace RevitGeoSuite.SharedUI.Web.Contracts;

/// <summary>Empty payload for parameterless window control RPCs (<c>window.minimize</c>, <c>window.maximize</c>, <c>window.close</c>).</summary>
[TsExport]
public sealed class WindowEmptyRequest
{
}

/// <summary>Payload of the <c>window.resize</c> request.</summary>
[TsExport]
public sealed class WindowResizeRequest
{
    /// <summary>Resize edge or corner: "left", "right", "top", "bottom", "top-left", "top-right", "bottom-left", or "bottom-right".</summary>
    public string Direction { get; set; } = string.Empty;
}
