using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;

namespace RevitGeoSuite.Shell.Handlers;

/// <summary>Stable refusal codes shared with the Manage PLATEAU context web drawer.</summary>
internal static class PlateauContextInventoryCodes
{
    public const string NoProject = PlateauContextCodes.NoProject;
    public const string Stale = PlateauContextCodes.Stale;
    public const string Unavailable = PlateauContextCodes.Unavailable;
}

/// <summary>
/// <c>plateau.context.inspect</c>: read-only inventory of PLATEAU context elements in the verified open project.
/// Runs on the Revit API thread with no transaction and returns no retained document references.
/// </summary>
public sealed class PlateauContextInspectHandler : IRpcHandler
{
    public string Method => "plateau.context.inspect";

    public Task<object?> HandleAsync(object? payload)
    {
        (string documentId, long revision) = PlateauContextInventorySelectionService.ParseInspectRequest(payload as JObject);
        return InspectAsync(documentId, revision);
    }

    private static async Task<object?> InspectAsync(string documentId, long revision) =>
        await RevitContext.Instance.InvokeAsync(app =>
        {
            UIDocument? uiDocument = app.ActiveUIDocument;
            Document? project = ProjectObserver.ProjectDocument(uiDocument?.Document);
            if (project is null)
            {
                ProjectObserver.Instance.Ledger.Observe(null);
            }

            return PlateauContextInventorySelectionService.Inspect(
                project is null ? null : uiDocument,
                documentId,
                revision,
                new RevitPlateauContextInventoryHost());
        }).ConfigureAwait(false);
}

/// <summary>
/// <c>plateau.context.select</c>: selects the live elements of one verified PLATEAU context inventory entry in Revit,
/// replacing the current selection without modifying visibility or model data.
/// </summary>
public sealed class PlateauContextSelectHandler : IRpcHandler
{
    public string Method => "plateau.context.select";

    public Task<object?> HandleAsync(object? payload)
    {
        (string documentId, long revision, string entryId) = PlateauContextInventorySelectionService.ParseSelectRequest(payload as JObject);
        return SelectAsync(documentId, revision, entryId);
    }

    private static async Task<object?> SelectAsync(string documentId, long revision, string entryId) =>
        await RevitContext.Instance.InvokeAsync(app =>
        {
            UIDocument? uiDocument = app.ActiveUIDocument;
            Document? project = ProjectObserver.ProjectDocument(uiDocument?.Document);
            if (project is null)
            {
                ProjectObserver.Instance.Ledger.Observe(null);
            }

            return PlateauContextInventorySelectionService.Select(
                project is null ? null : uiDocument,
                documentId,
                revision,
                entryId,
                new RevitPlateauContextInventoryHost());
        }).ConfigureAwait(false);
}

public sealed class PlateauContextRemoveHandler(JobManager jobs) : IRpcHandler
{
    public string Method => "plateau.context.remove";
    public Task<object?> HandleAsync(object? payload) => Task.FromResult<object?>(new JobStarted
    {
        JobId = PlateauContextAction.Start(jobs, payload, "remove"),
    });
}

public sealed class PlateauContextReloadHandler(JobManager jobs) : IRpcHandler
{
    public string Method => "plateau.context.reload";
    public Task<object?> HandleAsync(object? payload) => Task.FromResult<object?>(new JobStarted
    {
        JobId = PlateauContextAction.Start(jobs, payload, "reload"),
    });
}

public sealed class PlateauContextUnloadHandler(JobManager jobs) : IRpcHandler
{
    public string Method => "plateau.context.unload";
    public Task<object?> HandleAsync(object? payload) => Task.FromResult<object?>(new JobStarted
    {
        JobId = PlateauContextAction.Start(jobs, payload, "unload"),
    });
}

internal static class PlateauContextAction
{
    internal static string Start(JobManager jobs, object? payload, string action)
    {
        var (documentId, revision, entryId) = PlateauContextInventorySelectionService.ParseSelectRequest(payload as JObject);
        return PlateauContextJobs.Start(jobs, "plateau.context." + action, documentId, async ctx =>
        {
            // Never cancel the dispatch task: the exclusive lease must outlive the Revit callback.
            try
            {
                return await RevitContext.Instance.InvokeAsync(app =>
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    var ui = app.ActiveUIDocument;
                    Document? doc = ui?.Document;
                    if (doc is null || !doc.IsValidObject || doc.IsLinked)
                    {
                        ProjectObserver.Instance.Ledger.Observe(null);
                        throw new RpcFailureException(PlateauContextCodes.NoProject, "Open a Revit project first.");
                    }
                    if (doc.IsFamilyDocument) ProjectObserver.Instance.Ledger.Observe(null);
                    RequireWritable(doc.IsFamilyDocument, doc.IsReadOnly, doc.IsModifiable);
                    var host = new RevitPlateauContextInventoryHost();
                    PlateauContextInventorySelectionService.VerifyContext(ui, documentId, revision, host);
                    ctx.BindDocument(documentId);
                    var entry = PlateauContextInventorySelectionService.Resolve(ui!, documentId, revision, entryId, host);
                    var observer = ProjectObserver.Instance;
                    return ExecuteAndRecord(documentId, revision, entry, action, ctx.TryCommit,
                        () => observer.Ledger.Revision, observer.NoteModelChanged,
                        commit => RevitPlateauContextMutationAdapter.Apply(doc, entry, action, ctx.CancellationToken, commit));
                }).ConfigureAwait(false);
            }
            catch (PlateauContextRefusal ex) { throw new RpcFailureException(ex.Code, ex.Message); }
            catch (RpcFailureException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { throw new RpcFailureException(PlateauContextCodes.Unavailable, "Revit could not complete the PLATEAU operation. Check the model."); }
        });
    }

    internal static PlateauContextMutationResponse ExecuteAndRecord(string documentId, long revision,
        PlateauContextInventoryEntry entry, string action, Func<bool> tryCommit, Func<long> readRevision,
        Action noteModelChanged, Action<Func<bool>> apply)
    {
        bool commitAccepted = false;
        bool WrappedTryCommit()
        {
            bool accepted = tryCommit();
            if (accepted) commitAccepted = true;
            return accepted;
        }

        try { apply(WrappedTryCommit); }
        finally
        {
            // An irreversible operation can fail verification without raising DocumentChanged.
            if (commitAccepted && readRevision() == revision) noteModelChanged();
        }
        return Result(documentId, revision, readRevision(), entry, action);
    }

    internal static void RequireWritable(bool family, bool readOnly, bool modifiable)
    {
        if (family) throw new RpcFailureException(PlateauContextCodes.FamilyDocument, "Open a project, not a family.");
        if (readOnly) throw new RpcFailureException(PlateauContextCodes.ReadOnly, "The project is read-only.");
        if (modifiable) throw new RpcFailureException(PlateauContextCodes.Unavailable, "Finish the open transaction first.");
    }

    internal static PlateauContextMutationResponse Result(string documentId, long previous, long current,
        PlateauContextInventoryEntry entry, string action) => new()
    {
        DocumentId = documentId, PreviousRevision = previous, NewRevision = current, EntryId = entry.EntryId,
        Action = action, AffectedCount = entry.Count,
        Undoable = action == "remove" || (action == "reload" && entry.Representation == "linked-dxf"),
        LinkStatus = action == "reload" ? "loaded" : action == "unload" ? "unloaded" : null,
        Summary = action switch
        {
            "unload" => "Unloaded PLATEAU linked Revit model. Cannot be undone.",
            "reload" when entry.Representation == "linked-rvt" => "Reloaded PLATEAU linked Revit model. Cannot be undone.",
            "reload" => "Reloaded PLATEAU linked DXF.",
            _ => "Removed PLATEAU context. Use Ctrl+Z to undo.",
        },
    };
}

internal interface IPlateauContextInventoryHost<in TContext>
    where TContext : class
{
    string Identify(TContext context);

    (string? ActiveDocumentId, long Revision) Observe(string? documentId);

    IReadOnlyList<PlateauContextInventoryElementFacts> ReadFacts(TContext context, int maxElements);

    int SelectElements(TContext context, IReadOnlyList<long> elementIds);
}

internal static class PlateauContextInventorySelectionService
{
    public static (string DocumentId, long Revision) ParseInspectRequest(JObject? request)
    {
        string documentId = RequireDocumentId(ReadString(request, "documentId"));
        long revision = RequireRevision(ReadRevision(request));
        return (documentId, revision);
    }

    public static (string DocumentId, long Revision, string EntryId) ParseSelectRequest(JObject? request)
    {
        string documentId = RequireDocumentId(ReadString(request, "documentId"));
        long revision = RequireRevision(ReadRevision(request));
        string entryId = RequireEntryId(ReadString(request, "entryId"));
        return (documentId, revision, entryId);
    }

    public static PlateauContextInspectResponse Inspect<TContext>(
        TContext? activeContext,
        string? requestedDocumentId,
        long? requestedRevision,
        IPlateauContextInventoryHost<TContext> host,
        int maxElements = PlateauContextInventoryReader.DefaultMaxElements,
        int maxEntries = PlateauContextInventoryReader.DefaultMaxEntries)
        where TContext : class
    {
        if (host is null) throw new ArgumentNullException(nameof(host));

        string documentId = RequireDocumentId(requestedDocumentId);
        long revision = RequireRevision(requestedRevision);
        TContext context = VerifyContext(activeContext, documentId, revision, host);
        PlateauContextInventoryResult inventory = ReadLiveInventory(context, documentId, revision, host, maxElements, maxEntries);

        return new PlateauContextInspectResponse
        {
            DocumentId = documentId,
            Revision = revision,
            Entries = inventory.Entries.Select(ToContractEntry).ToArray(),
            LegacyCount = inventory.LegacyCount,
        };
    }

    public static PlateauContextSelectResponse Select<TContext>(
        TContext? activeContext,
        string? requestedDocumentId,
        long? requestedRevision,
        string? requestedEntryId,
        IPlateauContextInventoryHost<TContext> host,
        int maxElements = PlateauContextInventoryReader.DefaultMaxElements,
        int maxEntries = PlateauContextInventoryReader.DefaultMaxEntries)
        where TContext : class
    {
        if (host is null) throw new ArgumentNullException(nameof(host));

        string documentId = RequireDocumentId(requestedDocumentId);
        long revision = RequireRevision(requestedRevision);
        string entryId = RequireEntryId(requestedEntryId);
        TContext context = VerifyContext(activeContext, documentId, revision, host);
        var match = Resolve(context, documentId, revision, entryId, host, maxElements, maxEntries);

        int selectedCount;
        try
        {
            selectedCount = host.SelectElements(context, match.ElementIds);
        }
        catch (RpcFailureException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new RpcFailureException(
                PlateauContextInventoryCodes.Unavailable,
                "Could not select those PLATEAU context elements in Revit.");
        }

        if (selectedCount != match.ElementIds.Count)
        {
            throw new RpcFailureException(
                PlateauContextInventoryCodes.Unavailable,
                "Could not select those PLATEAU context elements in Revit.");
        }

        return new PlateauContextSelectResponse
        {
            DocumentId = documentId,
            Revision = revision,
            SelectedCount = selectedCount,
        };
    }

    internal static PlateauContextInventoryEntry Resolve<TContext>(TContext context, string documentId, long revision,
        string entryId, IPlateauContextInventoryHost<TContext> host,
        int maxElements = PlateauContextInventoryReader.DefaultMaxElements, int maxEntries = PlateauContextInventoryReader.DefaultMaxEntries)
        where TContext : class
    {
        var inventory = ReadLiveInventory(context, documentId, revision, host, maxElements, maxEntries);
        return inventory.Entries.FirstOrDefault(e => e.EntryId == entryId && e.Count != 0)
            ?? throw new RpcFailureException(PlateauContextCodes.Stale, "The requested PLATEAU context entry is no longer current. Inspect the project again.");
    }

    internal static TContext VerifyContext<TContext>(
        TContext? activeContext,
        string documentId,
        long revision,
        IPlateauContextInventoryHost<TContext> host)
        where TContext : class
    {
        if (activeContext is null)
        {
            throw new RpcFailureException(
                PlateauContextInventoryCodes.NoProject,
                "No Revit project is open. Open a project and inspect again.");
        }

        string liveDocumentId;
        try
        {
            liveDocumentId = host.Identify(activeContext);
        }
        catch (Exception)
        {
            throw new RpcFailureException(
                PlateauContextInventoryCodes.NoProject,
                "The Revit project is no longer open. Open a project and inspect again.");
        }

        if (string.IsNullOrWhiteSpace(liveDocumentId))
        {
            throw new RpcFailureException(
                PlateauContextInventoryCodes.NoProject,
                "No Revit project is open. Open a project and inspect again.");
        }

        (string? activeDocumentId, long liveRevision) = host.Observe(liveDocumentId);
        if (string.IsNullOrWhiteSpace(activeDocumentId))
        {
            throw new RpcFailureException(
                PlateauContextInventoryCodes.NoProject,
                "No Revit project is open. Open a project and inspect again.");
        }

        if (!string.Equals(liveDocumentId, documentId, StringComparison.Ordinal)
            || !string.Equals(activeDocumentId, liveDocumentId, StringComparison.Ordinal)
            || liveRevision != revision)
        {
            throw new RpcFailureException(
                PlateauContextInventoryCodes.Stale,
                "The active Revit project changed since it was last reviewed. Inspect again.");
        }

        return activeContext;
    }

    private static PlateauContextInventoryResult ReadLiveInventory<TContext>(
        TContext context,
        string documentId,
        long revision,
        IPlateauContextInventoryHost<TContext> host,
        int maxElements,
        int maxEntries)
        where TContext : class
    {
        try
        {
            IReadOnlyList<PlateauContextInventoryElementFacts> facts = host.ReadFacts(context, maxElements);
            return PlateauContextInventoryReader.Build(documentId, revision, facts, maxElements, maxEntries);
        }
        catch (PlateauContextInventoryBoundExceededException)
        {
            throw new RpcFailureException(
                PlateauContextInventoryCodes.Unavailable,
                "PLATEAU context inventory could not be read within host safety bounds.");
        }
        catch (RpcFailureException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new RpcFailureException(
                PlateauContextInventoryCodes.Unavailable,
                "PLATEAU context inventory could not be read from the active Revit project.");
        }
    }

    private static PlateauContextEntry ToContractEntry(PlateauContextInventoryEntry entry) => new()
    {
        EntryId = entry.EntryId,
        ContextId = entry.ContextId,
        Layer = entry.Layer,
        Partition = entry.Partition,
        Count = entry.Count,
        Status = entry.Status,
        Representation = entry.Representation,
        LinkStatus = entry.LinkStatus,
        Lod = entry.Lod,
        IsProtected = entry.IsProtected,
        ProtectionReasons = entry.ProtectionReasons,
        SupportedActions = entry.SupportedActions,
    };

    private static string RequireDocumentId(string? requestedDocumentId)
    {
        if (string.IsNullOrWhiteSpace(requestedDocumentId))
        {
            throw new RpcFailureException(
                PlateauContextInventoryCodes.Stale,
                "Read the open project snapshot first and send its documentId and revision.");
        }

        return requestedDocumentId!.Trim();
    }

    private static long RequireRevision(long? requestedRevision)
    {
        if (!requestedRevision.HasValue || requestedRevision.Value < 0)
        {
            throw new RpcFailureException(
                PlateauContextInventoryCodes.Stale,
                "Read the open project snapshot first and send its documentId and revision.");
        }

        return requestedRevision.Value;
    }

    private static string RequireEntryId(string? requestedEntryId)
    {
        if (string.IsNullOrWhiteSpace(requestedEntryId))
        {
            throw new RpcFailureException(
                PlateauContextInventoryCodes.Stale,
                "Choose a current PLATEAU context entry from the latest inspection.");
        }

        return requestedEntryId!.Trim();
    }

    private static string? ReadString(JObject? request, string name)
        => request?[name]?.Type == JTokenType.String ? request.Value<string>(name) : null;

    private static long? ReadRevision(JObject? request)
    {
        if (request?["revision"] is not JValue { Type: JTokenType.Integer } value)
        {
            return null;
        }

        return value.Value switch
        {
            long l => l,
            int i => i,
            short s => s,
            sbyte sb => sb,
            byte b => b,
            ushort us => us,
            uint ui => ui,
            ulong ul when ul <= long.MaxValue => (long)ul,
            _ => null,
        };
    }
}

internal sealed class RevitPlateauContextInventoryHost : IPlateauContextInventoryHost<UIDocument>
{
    public string Identify(UIDocument context) => DocumentIdentity.Create(context.Document);

    public (string? ActiveDocumentId, long Revision) Observe(string? documentId)
    {
        ProjectReviewLedger ledger = ProjectObserver.Instance.Ledger;
        ledger.Observe(documentId);
        return (ledger.ActiveDocumentId, ledger.Revision);
    }

    public IReadOnlyList<PlateauContextInventoryElementFacts> ReadFacts(UIDocument context, int maxElements)
        => RevitPlateauContextInventoryAdapter.ReadFacts(context.Document, maxElements);

    public int SelectElements(UIDocument context, IReadOnlyList<long> elementIds)
        => RevitPlateauContextInventoryAdapter.SelectElements(context, elementIds);
}
