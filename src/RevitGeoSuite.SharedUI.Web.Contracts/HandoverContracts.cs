using System.Collections.Generic;

namespace RevitGeoSuite.SharedUI.Web.Contracts;

/// <summary>
/// Payload of <c>handover.check.run</c>: the <see cref="DocumentId"/> and <see cref="Revision"/> of the snapshot the
/// page shows. Refused with <c>HANDOVER_CHECK_STALE</c> when another model is active or this one changed since.
/// </summary>
[TsExport]
public sealed class HandoverCheckRunRequest
{
    public string DocumentId { get; set; } = string.Empty;

    public long Revision { get; set; }
}

/// <summary>Payload of <c>handover.check.getLatest</c> and <c>handover.check.openReceipt</c>: the active model is implied.</summary>
[TsExport]
public sealed class HandoverCheckLatestRequest
{
}

/// <summary>One rule row of a handover receipt.</summary>
[TsExport]
public sealed class HandoverCheckRule
{
    public string RuleId { get; set; } = string.Empty;

    /// <summary><c>error</c>, <c>warning</c> or <c>info</c>.</summary>
    public string Severity { get; set; } = string.Empty;

    /// <summary><c>pass</c>, <c>warn</c>, <c>fail</c> or <c>notApplicable</c>.</summary>
    public string Status { get; set; } = string.Empty;

    public int Count { get; set; }

    public string Summary { get; set; } = string.Empty;

    /// <summary>A maintainer waiver covers this row; the row keeps its raw status.</summary>
    public bool Waived { get; set; }
}

/// <summary>
/// The verdict sheet of one Contractor Handover Check: the result of <c>handover.check.run</c> and of
/// <c>handover.check.getLatest</c>. The receipt binds to the saved .rvt version, not to the revision.
/// </summary>
[TsExport]
public sealed class HandoverCheckReport
{
    public string DocumentId { get; set; } = string.Empty;

    /// <summary>The project revision the check was started at.</summary>
    public long Revision { get; set; }

    /// <summary><c>pass</c>, <c>passWithWaivers</c> or <c>fail</c>.</summary>
    public string Verdict { get; set; } = string.Empty;

    public int ScorePercent { get; set; }

    /// <summary>ISO 8601 UTC.</summary>
    public string GeneratedAtUtc { get; set; } = string.Empty;

    public string DocumentVersionGuid { get; set; } = string.Empty;

    public int NumberOfSaves { get; set; }

    public List<HandoverCheckRule> Rules { get; set; } = new();

    public int WaiverIssueCount { get; set; }

    public List<string> Diagnostics { get; set; } = new();

    public string ReceiptJsonPath { get; set; } = string.Empty;

    public string ReceiptHtmlPath { get; set; } = string.Empty;

    /// <summary>
    /// True while the model has no unsaved edits and its saved version is the one the receipt names. A save or an
    /// edit after the check makes it false: the receipt then describes an earlier model.
    /// </summary>
    public bool Current { get; set; }

    public HandoverCheckReport WithCurrent(bool current)
    {
        var copy = (HandoverCheckReport)MemberwiseClone();
        copy.Current = current;
        return copy;
    }
}

/// <summary>Response of <c>handover.check.getLatest</c>: the last check of the active model, or none.</summary>
[TsExport]
public sealed class HandoverCheckLatestResponse
{
    public HandoverCheckReport? Report { get; set; }
}

/// <summary>Response of <c>handover.check.openReceipt</c>.</summary>
[TsExport]
public sealed class HandoverCheckOpenReceiptResponse
{
    public bool Opened { get; set; }
}
