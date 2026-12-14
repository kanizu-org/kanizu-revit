using System;
using System.Collections.Generic;
using System.Linq;
using RevitGeoSuite.SharedUI.Web.Contracts;

namespace RevitGeoSuite.SharedUI.Shell;

public enum HostJobOutcome
{
    Succeeded,
    Cancelled,
    Failed,
}

/// <summary>
/// Detached terminal summary of a host job. Holds only scalar/string fields — never a Revit
/// <c>Document</c>, <c>View</c>, or WPF <c>Window</c> reference — so it is safe to retain across
/// web-shell window reopens for the same live document.
/// </summary>
public sealed class HostJobSummary
{
    public string JobId { get; init; } = string.Empty;

    public string JobType { get; init; } = string.Empty;

    public string DocumentId { get; init; } = string.Empty;

    public HostJobOutcome Outcome { get; init; }

    public DateTimeOffset CompletedAtUtc { get; init; }

    public int WarningCount { get; init; }

    public string? OutputPath { get; init; }

    public bool HasPartialOutput { get; init; }

    public string? Message { get; init; }

    public HostJobSummaryPayload ToPayload()
    {
        return new HostJobSummaryPayload
        {
            JobId = JobId,
            JobType = JobType,
            DocumentId = DocumentId,
            Outcome = Outcome switch
            {
                HostJobOutcome.Succeeded => "succeeded",
                HostJobOutcome.Cancelled => "cancelled",
                _ => "failed",
            },
            CompletedAtUtc = CompletedAtUtc.ToString("O"),
            WarningCount = WarningCount,
            OutputPath = string.IsNullOrWhiteSpace(OutputPath) ? null : OutputPath,
            HasPartialOutput = HasPartialOutput,
            Message = string.IsNullOrWhiteSpace(Message) ? null : Message,
        };
    }
}

/// <summary>
/// Application-scoped, thread-safe bounded store of terminal job summaries and detached floor-plan
/// export result payloads keyed by live <c>DocumentIdentity</c> token. Closing a document clears
/// and revokes its token, and <see cref="Close"/> clears everything on shutdown, so a job that
/// finishes afterwards cannot write a summary or result for a document that is gone.
/// </summary>
public sealed class HostJobSummaryStore
{
    public const int DefaultMaxEntries = 64;
    public const int DefaultMaxFloorPlanResults = 16;
    public const int MaxRevokedDocuments = 1024;

    private readonly object gate = new();
    private readonly int maxEntries;
    private readonly int maxFloorPlanResults;
    private readonly List<HostJobSummary> summaries = new();
    private readonly List<string> floorPlanResultOrder = new();
    private readonly Dictionary<string, ExportResultInitialStateResponse> floorPlanResultsByDocument = new(StringComparer.Ordinal);
    private readonly HashSet<string> revokedDocuments = new(StringComparer.Ordinal);
    private readonly Queue<string> revokedOrder = new();
    private bool closed;

    public HostJobSummaryStore(
        int maxEntries = DefaultMaxEntries,
        int maxFloorPlanResults = DefaultMaxFloorPlanResults)
    {
        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Maximum summary entries must be positive.");
        }

        if (maxFloorPlanResults <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFloorPlanResults), "Maximum floor-plan result entries must be positive.");
        }

        this.maxEntries = maxEntries;
        this.maxFloorPlanResults = maxFloorPlanResults;
    }

    public void Record(HostJobSummary summary)
    {
        if (summary is null || string.IsNullOrWhiteSpace(summary.JobId))
        {
            return;
        }

        HostJobSummary detached = new()
        {
            JobId = summary.JobId.Trim(),
            JobType = summary.JobType?.Trim() ?? string.Empty,
            DocumentId = summary.DocumentId?.Trim() ?? string.Empty,
            Outcome = summary.Outcome,
            CompletedAtUtc = summary.CompletedAtUtc == default ? DateTimeOffset.UtcNow : summary.CompletedAtUtc,
            WarningCount = Math.Max(0, summary.WarningCount),
            OutputPath = string.IsNullOrWhiteSpace(summary.OutputPath) ? null : summary.OutputPath!.Trim(),
            HasPartialOutput = summary.HasPartialOutput,
            Message = string.IsNullOrWhiteSpace(summary.Message) ? null : summary.Message!.Trim(),
        };

        lock (gate)
        {
            if (IsRevoked(detached.DocumentId))
            {
                return;
            }

            summaries.Add(detached);
            while (summaries.Count > maxEntries)
            {
                summaries.RemoveAt(0);
            }
        }
    }

    public HostJobSummary? TryGetLatestForDocument(string? documentId) =>
        TryGetLatestForDocument(documentId, jobType: null);

    /// <summary>Latest summary for the document, optionally only of <paramref name="jobType"/>.</summary>
    public HostJobSummary? TryGetLatestForDocument(string? documentId, string? jobType)
    {
        if (string.IsNullOrWhiteSpace(documentId))
        {
            return null;
        }

        string normalized = documentId!.Trim();
        lock (gate)
        {
            return FindLatest(normalized, jobType);
        }
    }

    /// <summary>A follow-up push must describe the model that just wrote these files.</summary>
    public bool CanPushFloorPlanOutput(string documentId, string jobId, string folder)
    {
        HostJobSummary? latest = TryGetLatestForDocument(documentId, FloorPlanExportRunCoordinator.FloorPlanJobType);
        return latest != null &&
               latest.Outcome == HostJobOutcome.Succeeded &&
               !latest.HasPartialOutput &&
               !string.IsNullOrWhiteSpace(latest.OutputPath) &&
               string.Equals(latest.JobId, jobId, StringComparison.Ordinal) &&
               string.Equals(latest.OutputPath, folder, StringComparison.Ordinal);
    }

    /// <summary>The summary of one job of the document, or null when it is unknown or evicted.</summary>
    public HostJobSummary? TryGetJob(string? documentId, string? jobId)
    {
        if (string.IsNullOrWhiteSpace(documentId) || string.IsNullOrWhiteSpace(jobId))
        {
            return null;
        }

        string normalizedDocument = documentId!.Trim();
        string normalizedJob = jobId!.Trim();
        lock (gate)
        {
            for (int i = summaries.Count - 1; i >= 0; i--)
            {
                if (string.Equals(summaries[i].DocumentId, normalizedDocument, StringComparison.Ordinal) &&
                    string.Equals(summaries[i].JobId, normalizedJob, StringComparison.Ordinal))
                {
                    return summaries[i];
                }
            }

            return null;
        }
    }

    /// <summary>
    /// The folder of the floor-plan job the user is looking at: <paramref name="jobId"/> when given,
    /// otherwise the document's latest floor-plan job. A cancelled or failed job names its partial
    /// output folder; one that wrote nothing has none.
    /// </summary>
    public string? TryGetFloorPlanOutputPath(string? documentId, string? jobId)
    {
        HostJobSummary? summary = string.IsNullOrWhiteSpace(jobId)
            ? TryGetLatestForDocument(documentId, FloorPlanExportRunCoordinator.FloorPlanJobType)
            : TryGetJob(documentId, jobId);
        return summary?.OutputPath;
    }

    public IReadOnlyList<HostJobSummary> GetRecentForDocument(string? documentId)
    {
        if (string.IsNullOrWhiteSpace(documentId))
        {
            return Array.Empty<HostJobSummary>();
        }

        string normalized = documentId!.Trim();
        lock (gate)
        {
            return summaries
                .Where(entry => string.Equals(entry.DocumentId, normalized, StringComparison.Ordinal))
                .ToArray();
        }
    }

    public IReadOnlyList<HostJobSummary> GetAll()
    {
        lock (gate)
        {
            return summaries.ToArray();
        }
    }

    public void RecordFloorPlanResult(string? documentId, ExportResultInitialStateResponse? result)
    {
        if (string.IsNullOrWhiteSpace(documentId) || result is null)
        {
            return;
        }

        string normalized = documentId!.Trim();
        ExportResultInitialStateResponse clone = CloneResult(result);
        lock (gate)
        {
            if (IsRevoked(normalized))
            {
                return;
            }

            floorPlanResultsByDocument[normalized] = clone;
            floorPlanResultOrder.Remove(normalized);
            floorPlanResultOrder.Add(normalized);
            while (floorPlanResultOrder.Count > maxFloorPlanResults)
            {
                string evicted = floorPlanResultOrder[0];
                floorPlanResultOrder.RemoveAt(0);
                floorPlanResultsByDocument.Remove(evicted);
            }
        }
    }

    /// <summary>
    /// The detailed result of the document's latest floor-plan job. Null when a later floor-plan
    /// job (for example a cancelled one) ended after it, so a stale success is never shown.
    /// </summary>
    public ExportResultInitialStateResponse? TryGetLatestFloorPlanResult(string? documentId)
    {
        if (string.IsNullOrWhiteSpace(documentId))
        {
            return null;
        }

        string normalized = documentId!.Trim();
        lock (gate)
        {
            if (!floorPlanResultsByDocument.TryGetValue(normalized, out ExportResultInitialStateResponse? existing))
            {
                return null;
            }

            HostJobSummary? latest = FindLatest(normalized, FloorPlanExportRunCoordinator.FloorPlanJobType);
            if (latest != null &&
                !string.IsNullOrEmpty(existing.JobId) &&
                !string.Equals(latest.JobId, existing.JobId, StringComparison.Ordinal))
            {
                return null;
            }

            return CloneResult(existing);
        }
    }

    /// <summary>
    /// Removes all summaries and detached export results for a closed live document and refuses
    /// later writes for it, so a job finishing after the close leaves nothing behind.
    /// </summary>
    public int ClearDocument(string? documentId)
    {
        if (string.IsNullOrWhiteSpace(documentId))
        {
            return 0;
        }

        string normalized = documentId!.Trim();
        lock (gate)
        {
            if (revokedDocuments.Add(normalized))
            {
                revokedOrder.Enqueue(normalized);
                while (revokedOrder.Count > MaxRevokedDocuments)
                {
                    revokedDocuments.Remove(revokedOrder.Dequeue());
                }
            }

            int removed = summaries.RemoveAll(entry =>
                string.Equals(entry.DocumentId, normalized, StringComparison.Ordinal));
            floorPlanResultsByDocument.Remove(normalized);
            floorPlanResultOrder.Remove(normalized);
            return removed;
        }
    }

    /// <summary>Clears everything and refuses all later writes. Called on application shutdown.</summary>
    public void Close()
    {
        lock (gate)
        {
            closed = true;
            summaries.Clear();
            floorPlanResultsByDocument.Clear();
            floorPlanResultOrder.Clear();
        }
    }

    private bool IsRevoked(string documentId) => closed || revokedDocuments.Contains(documentId);

    private HostJobSummary? FindLatest(string documentId, string? jobType)
    {
        for (int i = summaries.Count - 1; i >= 0; i--)
        {
            HostJobSummary entry = summaries[i];
            if (string.Equals(entry.DocumentId, documentId, StringComparison.Ordinal) &&
                (jobType == null || string.Equals(entry.JobType, jobType, StringComparison.Ordinal)))
            {
                return entry;
            }
        }

        return null;
    }

    private static ExportResultInitialStateResponse CloneResult(ExportResultInitialStateResponse source)
    {
        return new ExportResultInitialStateResponse
        {
            JobId = source.JobId,
            Language = source.Language ?? "english",
            Title = source.Title ?? string.Empty,
            Message = source.Message ?? string.Empty,
            OutputDirectory = source.OutputDirectory ?? string.Empty,
            CanOpenOutputDirectory = source.CanOpenOutputDirectory,
            Summary = source.Summary == null
                ? new ExportResultSummaryPayload()
                : new ExportResultSummaryPayload
                {
                    ViewCount = source.Summary.ViewCount,
                    ArtifactCount = source.Summary.ArtifactCount,
                    WrittenArtifactCount = source.Summary.WrittenArtifactCount,
                    ReusedArtifactCount = source.Summary.ReusedArtifactCount,
                    FeatureCount = source.Summary.FeatureCount,
                    WarningCount = source.Summary.WarningCount,
                    PackageErrorCount = source.Summary.PackageErrorCount,
                    PackageWarningCount = source.Summary.PackageWarningCount,
                },
            Files = (source.Files ?? new List<ExportResultFilePayload>())
                .Select(file => new ExportResultFilePayload
                {
                    ViewName = file.ViewName,
                    LevelName = file.LevelName,
                    FeatureType = file.FeatureType,
                    FeatureCount = file.FeatureCount,
                    OutputFilePath = file.OutputFilePath,
                })
                .ToList(),
            Warnings = (source.Warnings ?? new List<string>()).ToList(),
            Changes = (source.Changes ?? new List<string>()).ToList(),
            PackageLines = (source.PackageLines ?? new List<string>()).ToList(),
            Timings = (source.Timings ?? new List<ExportResultTimingPayload>())
                .Select(timing => new ExportResultTimingPayload
                {
                    PhaseName = timing.PhaseName,
                    DurationMilliseconds = timing.DurationMilliseconds,
                    DurationText = timing.DurationText,
                })
                .ToList(),
        };
    }
}
