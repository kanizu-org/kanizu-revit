using System;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.ProjectMetadata;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.RevitInterop;
using RevitGeoSuite.RevitInterop.GeoPlacement;
using RevitGeoSuite.RevitInterop.Storage;
using RevitGeoSuite.SharedUI.Localization;
using RevitGeoSuite.SharedUI.Shell;

namespace RevitGeoSuite.Shell.Handlers;

/// <summary>
/// <c>project.confirmHeightDatum</c>: stores the user's answer to the height question for the project they
/// reviewed (its <c>documentId</c>, <c>revision</c> and <c>heightDatumFrame</c> from <c>project.getSnapshot</c>).
/// Every check runs again on the API thread immediately before the write; the change commits only after its
/// readback matches. Returns the updated snapshot. Refusals carry a <c>HEIGHT_DATUM_*</c> code.
/// </summary>
public sealed class ProjectConfirmHeightDatumHandler : IRpcHandler
{
    public string Method => "project.confirmHeightDatum";

    public async Task<object?> HandleAsync(object? payload)
    {
        JObject? request = payload as JObject;
        HeightDatumConfirmation confirmation = new()
        {
            DocumentId = Text(request, "documentId"),
            Revision = Revision(request),
            Frame = Text(request, "heightDatumFrame"),
            Answer = Text(request, "answer"),
        };

        try
        {
            // A missing or unrecognized answer is refused before anything is queued.
            if (HeightDatumAnswers.Parse(confirmation.Answer) is null)
            {
                throw new HeightDatumRefusedException(HeightDatumRefusal.AnswerInvalid);
            }

            return await RevitContext.Instance.InvokeAsync(app =>
            {
                Document? document = ProjectObserver.ProjectDocument(app.ActiveUIDocument?.Document);
                HeightDatumConfirmFlow.Confirm(new RevitHeightDatumHost(), document, confirmation, () => DateTime.UtcNow);
                return ProjectObserver.Instance.ReadSnapshot(app);
            }).ConfigureAwait(false);
        }
        catch (HeightDatumRefusedException refused)
        {
            throw new RpcFailureException(refused.Code, UiLocalizer.Instance.Get("HeightDatum.Refused." + refused.Refusal), refused);
        }
    }

    private static string? Text(JObject? request, string name) =>
        request?[name]?.Type == JTokenType.String ? request.Value<string>(name) : null;

    private static long? Revision(JObject? request) =>
        request?["revision"] is JValue { Type: JTokenType.Integer } value ? value.Value<long>() : null;

    private sealed class RevitHeightDatumHost : IHeightDatumHost<Document>
    {
        private readonly GeoProjectInfoStorage storage = new();

        public string Identify(Document document) => DocumentIdentity.Create(document);

        public (string? ActiveDocumentId, long Revision) Observe(string documentId)
        {
            ProjectReviewLedger ledger = ProjectObserver.Instance.Ledger;
            ledger.Observe(documentId);
            return (ledger.ActiveDocumentId, ledger.Revision);
        }

        public HeightDatumPlacement? ReadPlacement(Document document) =>
            HeightDatumFrameReader.Read(document, HeightDatumFrameReader.TryLoad(document));

        public HeightDatumVerification? ReadStored(Document document) =>
            HeightDatumFrameReader.TryLoad(document)?.HeightDatumVerification;

        public void InTransaction(Document document, Action write)
        {
            if (document.IsReadOnly || document.IsModifiable)
            {
                throw new HeightDatumRefusedException(HeightDatumRefusal.WriteFailed, "the model is read-only or busy");
            }

            using Transaction transaction = new(document, "Confirm Height Datum");
            try
            {
                transaction.Start();
                write();
                if (transaction.Commit() != TransactionStatus.Committed)
                {
                    throw new HeightDatumRefusedException(HeightDatumRefusal.WriteFailed, "Revit did not commit");
                }
            }
            catch (Exception ex)
            {
                if (transaction.GetStatus() == TransactionStatus.Started)
                {
                    transaction.RollBack();
                }

                if (ex is HeightDatumRefusedException)
                {
                    throw;
                }

                // A workshared model whose Project Information another user borrowed lands here.
                throw new HeightDatumRefusedException(HeightDatumRefusal.WriteFailed, ex.Message);
            }
        }

        public void EnsureModelId(Document document) => storage.EnsureModelIdInPayload(new RevitDocumentHandle(document));

        public void Save(Document document, HeightDatumVerification verification) =>
            storage.SaveHeightDatumVerification(new RevitDocumentHandle(document), verification);
    }
}
