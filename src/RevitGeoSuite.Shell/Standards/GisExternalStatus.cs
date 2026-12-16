using System;

namespace RevitGeoSuite.Shell.Standards;

/// <summary>
/// What outside the model the Check button was last labelled from: when Kanizu last wrote the drift file
/// and which station exports existed. The Idling poll compares the disk with it, and every refresh records
/// a new reading. A reading that moved for the same live document means the project status changed while
/// the model's revision did not, so the web shell must read the snapshot again, whichever refresh read it.
/// Readings are keyed by the live document id that project.getSnapshot reports, not by the model id: the
/// first station send assigns the model id, and that send's export must still be reported.
/// </summary>
internal sealed class GisExternalStatus
{
    private string? _documentId;

    public DateTime DriftWritten { get; private set; }

    /// <summary>The station's export folders as <see cref="FloorPlanExport.Core.GisTools.RoundTrip.VersionStamp"/> lists them; null when they could not be listed.</summary>
    public string? VersionStamp { get; private set; }

    /// <summary>
    /// Records what a refresh read. Returns the document id to send project.statusChanged for when the same
    /// live document's drift file or exports moved since the last reading, else null.
    /// </summary>
    public string? Record(string? documentId, DateTime driftWritten, string? versionStamp)
    {
        bool moved = documentId != null
            && string.Equals(_documentId, documentId, StringComparison.Ordinal)
            && (driftWritten != DriftWritten || !string.Equals(versionStamp, VersionStamp, StringComparison.Ordinal));
        _documentId = documentId;
        DriftWritten = driftWritten;
        VersionStamp = versionStamp;
        return moved ? documentId : null;
    }
}
