using System;

namespace RevitGeoSuite.SharedUI.Web.Contracts;

/// <summary>Payload of the <c>dialog.openFolder</c> request.</summary>
[TsExport]
public sealed class DialogOpenFolderRequest
{
    public string? InitialPath { get; set; }

    public string? Title { get; set; }
}

/// <summary>Response of the <c>dialog.openFolder</c> request.</summary>
[TsExport]
public sealed class DialogOpenFolderResponse
{
    public string? Path { get; set; }

    public string? Error { get; set; }
}

[TsExport]
public sealed class DialogSaveFileRequest
{
    public string? InitialPath { get; set; }
    public string? FileName { get; set; }
    public string? Title { get; set; }
    /// <summary>Revit project (<c>rvt</c>) by default.</summary>
    public string? Filter { get; set; }
}

[TsExport]
public sealed class DialogSaveFileResponse
{
    public string? Path { get; set; }
    public string? Error { get; set; }
}

/// <summary>Payload of the <c>dialog.openFile</c> request.</summary>
[TsExport]
public sealed class DialogOpenFileRequest
{
    public string? InitialPath { get; set; }

    public string? Title { get; set; }

    /// <summary>Optional file filter preset: <c>gis</c> (default: .shp/.gpkg), <c>json</c> (.json), <c>bootstrap</c> (kanizu-bootstrap.json) or <c>rte</c> (.rte).</summary>
    public string? Filter { get; set; }

    /// <summary>Whether multiple files may be selected. Defaults to true when omitted.</summary>
    public bool? MultiSelect { get; set; }
}

/// <summary>Response of the <c>dialog.openFile</c> request.</summary>
[TsExport]
public sealed class DialogOpenFileResponse
{
    public string? Path { get; set; }

    public string[] Paths { get; set; } = Array.Empty<string>();

    public string? Error { get; set; }
}
