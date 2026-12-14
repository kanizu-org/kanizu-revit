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

    /// <summary><c>succeeded</c>, <c>failed</c> or <c>refused</c>.</summary>
    public string Outcome { get; set; } = string.Empty;

    /// <summary>When it finished, ISO 8601 UTC, when known.</summary>
    public string? FinishedAtUtc { get; set; }

    public int? WarningCount { get; set; }

    /// <summary>The refusal code or failure text, when there is one.</summary>
    public string? Detail { get; set; }

    /// <summary>A native sync can finish without passing through the web shell.
    /// Keep the detailed cached result on ties because the host stores whole seconds.</summary>
    public static ProjectOutcome? WithLastSync(ProjectOutcome? outcome, string? syncedAt)
    {
        const DateTimeStyles utc = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        if (!DateTimeOffset.TryParse(syncedAt, CultureInfo.InvariantCulture, utc, out var persisted) ||
            (DateTimeOffset.TryParse(outcome?.FinishedAtUtc, CultureInfo.InvariantCulture, utc, out var cached)
                && cached >= persisted))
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

    public ProjectOutcome? LastOutcome { get; set; }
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
