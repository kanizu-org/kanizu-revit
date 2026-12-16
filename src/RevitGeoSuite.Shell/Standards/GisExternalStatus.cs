using System;

namespace RevitGeoSuite.Shell.Standards;

/// <summary>
/// What outside the model the Check button was last labelled from: when Kanizu last wrote the drift file
/// and which station exports existed. The Idling poll compares the disk with it, and every refresh records
/// a new reading. A reading that moved for the same model means the project status changed while the
/// model's revision did not, so the web shell must read the snapshot again, whichever refresh read it.
/// </summary>
internal sealed class GisExternalStatus
{
    private string? _modelKey;

    public DateTime DriftWritten { get; private set; }

    /// <summary>The station's export folders as <see cref="FloorPlanExport.Core.GisTools.RoundTrip.VersionStamp"/> lists them; null when they could not be listed.</summary>
    public string? VersionStamp { get; private set; }

    /// <summary>Records what a refresh read. True when the same model's drift file or exports moved since the last reading.</summary>
    public bool Record(string modelKey, DateTime driftWritten, string? versionStamp)
    {
        bool moved = string.Equals(_modelKey, modelKey, StringComparison.OrdinalIgnoreCase)
            && (driftWritten != DriftWritten || !string.Equals(versionStamp, VersionStamp, StringComparison.Ordinal));
        _modelKey = modelKey;
        DriftWritten = driftWritten;
        VersionStamp = versionStamp;
        return moved;
    }
}
