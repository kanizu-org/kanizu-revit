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
    public const string NoProject = "PLATEAU_CONTEXT_NO_PROJECT";
    public const string Stale = "PLATEAU_CONTEXT_STALE";
    public const string Unavailable = "PLATEAU_CONTEXT_UNAVAILABLE";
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
        PlateauContextInventoryResult inventory = ReadLiveInventory(context, documentId, revision, host, maxElements, maxEntries);

        PlateauContextInventoryEntry? match = inventory.Entries
            .FirstOrDefault(entry => string.Equals(entry.EntryId, entryId, StringComparison.Ordinal));
        if (match is null || match.ElementIds.Count == 0)
        {
            throw new RpcFailureException(
                PlateauContextInventoryCodes.Stale,
                "The requested PLATEAU context entry is no longer current. Inspect the project again.");
        }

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

    private static TContext VerifyContext<TContext>(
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
