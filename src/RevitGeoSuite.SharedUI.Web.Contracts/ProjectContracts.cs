using System;
using System.Globalization;

namespace RevitGeoSuite.SharedUI.Web.Contracts;

/// <summary>Payload of the <c>project.getSnapshot</c> request.</summary>
[TsExport]
public sealed class ProjectSnapshotRequest
{
}

/// <summary>Station the open project was last synced with from Kanizu.</summary>
[TsExport]
public sealed class ProjectStation
{
    public string Id { get; set; } = string.Empty;

    public string? Name { get; set; }
}

/// <summary>Most recent sync or job outcome known for the open project.</summary>
[TsExport]
public sealed class ProjectOutcome
{
    /// <summary>What ran, for example <c>bootstrapSync</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary><c>succeeded</c>, <c>failed</c>, <c>cancelled</c> or <c>refused</c>.</summary>
    public string Outcome { get; set; } = string.Empty;

    /// <summary>When it finished, ISO 8601 UTC, when known.</summary>
    public string? FinishedAtUtc { get; set; }

    public int? WarningCount { get; set; }

    /// <summary>The refusal code or failure text, when there is one.</summary>
    public string? Detail { get; set; }

    private static bool IsNewer(string? candidate, string? current)
    {
        const DateTimeStyles utc = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        return DateTimeOffset.TryParse(candidate, CultureInfo.InvariantCulture, utc, out var next) &&
            (!DateTimeOffset.TryParse(current, CultureInfo.InvariantCulture, utc, out var last) || next > last);
    }

    public static ProjectOutcome? WithLatestJob(ProjectOutcome? outcome, HostJobSummaryPayload? job)
    {
        if (job is null || !IsNewer(job.CompletedAtUtc, outcome?.FinishedAtUtc))
        {
            return outcome;
        }

        return new ProjectOutcome
        {
            Kind = job.JobType,
            Outcome = job.Outcome,
            FinishedAtUtc = job.CompletedAtUtc,
            WarningCount = job.WarningCount,
            Detail = job.Message,
        };
    }

    /// <summary>A native sync can finish without passing through the web shell.
    /// Keep the detailed cached result on ties because the host stores whole seconds.</summary>
    public static ProjectOutcome? WithLastSync(ProjectOutcome? outcome, string? syncedAt)
    {
        if (!IsNewer(syncedAt, outcome?.FinishedAtUtc))
        {
            return outcome;
        }

        return new ProjectOutcome { Kind = "bootstrapSync", Outcome = "succeeded", FinishedAtUtc = syncedAt };
    }
}

/// <summary>
/// Response of <c>project.getSnapshot</c>: one read for the shell header and readiness list. Unavailable
/// values are null. <see cref="State"/> is <c>none</c> when no project is active; then every other value is
/// null and mutations are refused.
/// </summary>
[TsExport]
public sealed class ProjectSnapshotResponse
{
    /// <summary><c>active</c> or <c>none</c>.</summary>
    public string State { get; set; } = "none";

    /// <summary>The live document token. Survives Save As; a reopened file gets a new one.</summary>
    public string? DocumentId { get; set; }

    /// <summary>Advances on every switch, close, Save As, edit, undo and redo. Pass it to inspect.</summary>
    public long Revision { get; set; }

    public string? Title { get; set; }

    public string? ModelId { get; set; }

    public ProjectStation? Station { get; set; }

    public int? CrsEpsg { get; set; }

    public int? VerticalDatumEpsg { get; set; }

    /// <summary>GIS standard state: <c>notSetUp</c>, <c>current</c>, <c>updateAvailable</c> and so on.</summary>
    public string? TemplateStatus { get; set; }

    /// <summary>
    /// Where the station stands in the round trip, the word the ribbon shows: <c>inSync</c>, <c>revitAhead</c>,
    /// <c>gdbAhead</c>, <c>bothChanged</c> or <c>blocked</c>. Null when the model has no station folder or the
    /// station holds no Revit export yet.
    /// </summary>
    public string? SyncState { get; set; }

    public ProjectOutcome? LastOutcome { get; set; }

    /// <summary>
    /// The project's answer to the height question: <c>TP</c> or <c>notTp</c>; null while unanswered. Only a
    /// confirmation for the current frame counts: check <see cref="HeightDatumStale"/> before treating it as current.
    /// </summary>
    public string? HeightDatumAnswer { get; set; }

    /// <summary>The opaque frame to send back with <c>project.confirmHeightDatum</c>; null when it cannot be verified.</summary>
    public string? HeightDatumFrame { get; set; }

    /// <summary>True when <see cref="HeightDatumAnswer"/> was given for a frame that no longer matches; it then does not apply.</summary>
    public bool? HeightDatumStale { get; set; }
}

/// <summary>
/// Payload of <c>project.confirmHeightDatum</c>: the user's deliberate answer for the project they reviewed, with
/// the <see cref="DocumentId"/>, <see cref="Revision"/> and <see cref="HeightDatumFrame"/> of that snapshot. Refused
/// with a <c>HEIGHT_DATUM_*</c> code when any no longer matches; review again then. Returns the updated snapshot.
/// </summary>
[TsExport]
public sealed class ProjectConfirmHeightDatumRequest
{
    public string DocumentId { get; set; } = string.Empty;

    public long Revision { get; set; }

    public string HeightDatumFrame { get; set; } = string.Empty;

    /// <summary><c>TP</c> or <c>notTp</c>.</summary>
    public string Answer { get; set; } = string.Empty;
}

/// <summary>
/// Emitted when something outside the model changed what the snapshot reports, such as Kanizu writing GDB
/// edits or a new export in the station folder. The revision does not move, so reviews stay valid; the shell
/// only reads the snapshot again.
/// </summary>
[TsExport]
public sealed class ProjectStatusChangedEvent
{
    public string? DocumentId { get; set; }
}

/// <summary>
/// Emitted on Revit idle at most once per change of document or revision, so the shell refreshes its
/// snapshot and drops reviews of an older state.
/// </summary>
[TsExport]
public sealed class ProjectChangedEvent
{
    public string? DocumentId { get; set; }

    public long Revision { get; set; }
}
