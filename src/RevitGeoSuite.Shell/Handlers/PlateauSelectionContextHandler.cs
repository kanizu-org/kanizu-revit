using System;
using System.Linq;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.RevitInterop.Storage;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;

namespace RevitGeoSuite.Shell.Handlers;

/// <summary>
/// <c>plateau.selectionContext</c>: read-only centre, station footprint and local solids choices for the
/// project the client verified with <c>project.getSnapshot</c>. Refusals carry a <c>PLATEAU_SELECTION_*</c> code.
/// </summary>
public sealed class PlateauSelectionContextHandler : IRpcHandler
{
    public string Method => "plateau.selectionContext";

    public Task<object?> HandleAsync(object? payload)
    {
        JObject? request = payload as JObject;
        string? requested = request?["documentId"]?.Type == JTokenType.String ? request.Value<string>("documentId") : null;
        return ReadAsync(PlateauSelectionContextReader.RequireDocumentId(requested));
    }

    private static async Task<object?> ReadAsync(string documentId) =>
        await RevitContext.Instance.InvokeAsync(app => PlateauSelectionContextReader.Read(
            ProjectObserver.ProjectDocument(app.ActiveUIDocument?.Document),
            documentId,
            new RevitHost())).ConfigureAwait(false);

    private sealed class RevitHost : IPlateauSelectionContextHost<Document>
    {
        private readonly CoordinateTransformer transformer = new(new CrsRegistry());

        // The same token project.getSnapshot reports for ProjectDocument(active).
        public string Identify(Document document) => DocumentIdentity.Create(document);

        public PlateauImportReferenceContext? ResolveReference(Document document) =>
            PlateauImportTilesHandler.ResolveReference(document, transformer, new ModuleStateStorage());

        public ModelFootprintOverlayResult BuildFootprint(Document document, PlateauImportReferenceContext reference) =>
            new RevitModelFootprintOverlayService(transformer).Build(document, reference);
    }
}

internal interface IPlateauSelectionContextHost<in TDocument>
    where TDocument : class
{
    string Identify(TDocument document);

    PlateauImportReferenceContext? ResolveReference(TDocument document);

    ModelFootprintOverlayResult BuildFootprint(TDocument document, PlateauImportReferenceContext reference);
}

internal static class PlateauSelectionContextReader
{
    public const string DocumentRequiredCode = "PLATEAU_SELECTION_DOCUMENT_REQUIRED";
    public const string NoProjectCode = "PLATEAU_SELECTION_NO_PROJECT";
    public const string DocumentChangedCode = "PLATEAU_SELECTION_DOCUMENT_CHANGED";

    public static string RequireDocumentId(string? requestedDocumentId)
    {
        if (string.IsNullOrWhiteSpace(requestedDocumentId))
        {
            throw new RpcFailureException(DocumentRequiredCode, "Read the open project first and send its documentId.");
        }

        return requestedDocumentId!.Trim();
    }

    /// <summary>
    /// Verifies the project, then reads the centre and footprint. A location or footprint that cannot be read is
    /// reported as unknown; a footprint never hides an available centre. Runs on the Revit API thread.
    /// </summary>
    public static PlateauSelectionContextResponse Read<TDocument>(
        TDocument? project,
        string? requestedDocumentId,
        IPlateauSelectionContextHost<TDocument> host)
        where TDocument : class
    {
        string documentId = RequireDocumentId(requestedDocumentId);
        if (project is null)
        {
            throw new RpcFailureException(NoProjectCode, "No Revit project is open. Open the project and review it again.");
        }

        string activeDocumentId;
        try
        {
            activeDocumentId = host.Identify(project);
        }
        catch (Exception)
        {
            throw new RpcFailureException(NoProjectCode, "The Revit project is no longer open. Open the project and review it again.");
        }

        if (!string.Equals(activeDocumentId, documentId, StringComparison.Ordinal))
        {
            throw new RpcFailureException(DocumentChangedCode, "A different Revit project is active than the one you reviewed. Review the project again.");
        }

        var response = new PlateauSelectionContextResponse
        {
            DocumentId = documentId,
            FeatureTypes = PlateauLocalImportChoices.FeatureTypeCodes.ToArray(),
            GeometryModes = PlateauLocalImportChoices.GeometryModeCodes.ToArray(),
        };

        PlateauImportReferenceContext? reference = Attempt(() => host.ResolveReference(project));
        if (reference is null || !IsUsableCentre(reference.AnchorLatitude, reference.AnchorLongitude))
        {
            return response;
        }

        response.Latitude = reference.AnchorLatitude;
        response.Longitude = reference.AnchorLongitude;
        ModelFootprintOverlayResult? footprint = Attempt(() => host.BuildFootprint(project, reference));
        response.FootprintGeoJson = footprint?.HasOverlay == true ? footprint.GeoJson : null;
        return response;
    }

    // (0, 0) is the unset default of a stored origin, never a PLATEAU project.
    private static bool IsUsableCentre(double latitude, double longitude) =>
        !double.IsNaN(latitude) && !double.IsInfinity(latitude) && Math.Abs(latitude) <= 90d
        && !double.IsNaN(longitude) && !double.IsInfinity(longitude) && Math.Abs(longitude) <= 180d
        && !(latitude == 0d && longitude == 0d);

    private static T? Attempt<T>(Func<T?> read)
        where T : class
    {
        try
        {
            return read();
        }
        catch (Exception)
        {
            // Raw Revit failures never reach the client; the value stays unknown.
            return null;
        }
    }
}
