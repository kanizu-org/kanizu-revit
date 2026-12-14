using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Coordinates;

namespace RevitGeoSuite.Core.ProjectMetadata;

/// <summary>The user's answer to "Was the survey point elevation set from T.P.?", and the export wire values.</summary>
public static class HeightDatumAnswers
{
    /// <summary>Tokyo Peil. The only answer that lets Kanizu apply the model's heights.</summary>
    public const string Tp = "TP";

    /// <summary>"No, or I have not checked". Kept distinct from an unanswered question inside Revit.</summary>
    public const string NotTp = "notTp";

    /// <summary>What an export publishes for anything but a verified T.P. answer.</summary>
    public const string Unknown = "unknown";

    /// <summary><see cref="Tp"/>, <see cref="NotTp"/>, or null for a missing, blank or unrecognized value.</summary>
    public static string? Parse(string? value)
    {
        string trimmed = value?.Trim() ?? string.Empty;
        if (string.Equals(trimmed, Tp, StringComparison.OrdinalIgnoreCase))
        {
            return Tp;
        }

        return string.Equals(trimmed, NotTp, StringComparison.OrdinalIgnoreCase) ? NotTp : null;
    }
}

/// <summary>
/// Everything a height answer depends on, read from one Revit document: model and station identity, the
/// active location, both CRS codes, the shared coordinates of the internal origin, of the survey point and of
/// the project base point, the rotation, and the georeference anchor. Lengths are Revit feet, angles radians.
/// </summary>
public sealed class HeightDatumPlacement
{
    private const string FramePrefix = "hdf1:";

    /// <summary>
    /// The stored <see cref="GeoProjectInfo.ModelId"/>; survives Save As and copies. Empty until the model gets one;
    /// a confirmation gives it one in the same transaction.
    /// </summary>
    public string ModelId { get; set; } = string.Empty;

    /// <summary><c>Document.CreationGUID</c>. Survives Save As; a new project from a template gets its own.</summary>
    public string CreationGuid { get; set; } = string.Empty;

    public string? StationUuid { get; set; }

    public string? StationId { get; set; }

    /// <summary>The active <c>ProjectLocation</c>'s UniqueId.</summary>
    public string LocationUniqueId { get; set; } = string.Empty;

    public string? SiteCoordinateSystemId { get; set; }

    public double SiteLatitudeRadians { get; set; }

    public double SiteLongitudeRadians { get; set; }

    public int HorizontalEpsg { get; set; }

    public int? VerticalEpsg { get; set; }

    /// <summary>Shared east, north and elevation of internal (0,0,0).</summary>
    public double[] InternalOriginShared { get; set; } = Array.Empty<double>();

    /// <summary>The shared-coordinate rotation of the active location.</summary>
    public double AngleRadians { get; set; }

    /// <summary>Survey point: internal x, y, z then shared east, north, elevation.</summary>
    public double[] SurveyPoint { get; set; } = Array.Empty<double>();

    /// <summary>Project base point: internal x, y, z then shared east, north, elevation.</summary>
    public double[] ProjectBasePoint { get; set; } = Array.Empty<double>();

    /// <summary>
    /// The georeference anchor: latitude and longitude in degrees, elevation in metres and the stored true north
    /// angle. Empty when the georeference records no anchor.
    /// </summary>
    public double[] Anchor { get; set; } = Array.Empty<double>();

    public string? NorthReference { get; set; }

    /// <summary>
    /// The opaque frame this placement describes, or null when it cannot be verified: no document or location
    /// identity, no horizontal CRS, or a missing or non-finite coordinate.
    /// </summary>
    public string? Fingerprint()
    {
        string? canonical = Canonical();
        if (canonical is null)
        {
            return null;
        }

        using SHA256 sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(canonical));
        StringBuilder text = new(FramePrefix, FramePrefix.Length + (hash.Length * 2));
        foreach (byte b in hash)
        {
            text.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        }

        return text.ToString();
    }

    /// <summary>True when the placements differ at most in <see cref="ModelId"/>.</summary>
    public static bool SameExceptModelId(HeightDatumPlacement? left, HeightDatumPlacement? right)
    {
        if (left is null || right is null)
        {
            return false;
        }

        HeightDatumPlacement leftCopy = left.WithModelId("-");
        HeightDatumPlacement rightCopy = right.WithModelId("-");
        string? a = leftCopy.Canonical();
        return a is not null && string.Equals(a, rightCopy.Canonical(), StringComparison.Ordinal);
    }

    private HeightDatumPlacement WithModelId(string modelId)
    {
        HeightDatumPlacement copy = (HeightDatumPlacement)MemberwiseClone();
        copy.ModelId = modelId;
        return copy;
    }

    private string? Canonical()
    {
        if (Blank(CreationGuid) || Blank(LocationUniqueId) || HorizontalEpsg <= 0 ||
            InternalOriginShared?.Length != 3 || SurveyPoint?.Length != 6 || ProjectBasePoint?.Length != 6 ||
            (Anchor?.Length ?? -1) is not (0 or 4))
        {
            return null;
        }

        StringBuilder text = new();
        Field(text, "model", ModelId?.Trim());
        Field(text, "creation", CreationGuid.Trim().ToLowerInvariant());
        Field(text, "stationUuid", StationUuid?.Trim().ToLowerInvariant());
        Field(text, "stationId", StationId?.Trim());
        Field(text, "location", LocationUniqueId.Trim());
        Field(text, "siteCs", SiteCoordinateSystemId?.Trim());
        Field(text, "epsg", HorizontalEpsg.ToString(CultureInfo.InvariantCulture));
        Field(text, "vertical", VerticalEpsg?.ToString(CultureInfo.InvariantCulture));
        Field(text, "north", NorthReference?.Trim());
        return Numbers(text, "site", "F10", SiteLatitudeRadians, SiteLongitudeRadians)
            && Numbers(text, "angle", "F9", AngleRadians)
            && Numbers(text, "origin", "F6", InternalOriginShared!)
            && Numbers(text, "survey", "F6", SurveyPoint!)
            && Numbers(text, "pbp", "F6", ProjectBasePoint!)
            && Numbers(text, "anchor", "F9", Anchor!)
            ? text.ToString()
            : null;
    }

    private static bool Blank(string? value) => string.IsNullOrWhiteSpace(value);

    private static void Field(StringBuilder text, string name, string? value) =>
        text.Append(name).Append('=').Append(value ?? "-").Append('\n');

    private static bool Numbers(StringBuilder text, string name, string format, params double[] values)
    {
        text.Append(name).Append('=');
        foreach (double value in values)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return false;
            }

            string number = value.ToString(format, CultureInfo.InvariantCulture);
            // Rounding a tiny negative value prints "-0.000…"; the frame must not depend on its sign.
            if (number.StartsWith("-", StringComparison.Ordinal) && number.Skip(1).All(c => c == '0' || c == '.'))
            {
                number = number.Substring(1);
            }

            text.Append(number).Append(';');
        }

        text.Append('\n');
        return true;
    }
}

/// <summary>
/// The one optional height answer in the <see cref="GeoProjectInfo"/> envelope: the answer, the frame it was
/// given for and the placement that frame was computed from. Written only by a successful confirmation.
/// </summary>
public sealed class HeightDatumVerification
{
    public string? Answer { get; set; }

    public string? Frame { get; set; }

    public HeightDatumPlacement? Placement { get; set; }

    /// <summary>ISO 8601 UTC. Informational.</summary>
    public string? ConfirmedAtUtc { get; set; }

    public static HeightDatumVerification Create(string answer, HeightDatumPlacement placement, DateTime utcNow)
    {
        string parsed = HeightDatumAnswers.Parse(answer) ?? throw new ArgumentException("Unrecognized height answer.", nameof(answer));
        string frame = placement?.Fingerprint() ?? throw new ArgumentException("The placement cannot be verified.", nameof(placement));
        return new HeightDatumVerification
        {
            Answer = parsed,
            Frame = frame,
            Placement = placement,
            ConfirmedAtUtc = utcNow.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        };
    }
}

/// <summary>What a document's height answer means now, for the snapshot and for exports.</summary>
public sealed class HeightDatumStatus
{
    private HeightDatumStatus(string? answer, string? frame, bool stale)
    {
        Answer = answer;
        Frame = frame;
        Stale = stale;
    }

    /// <summary><see cref="HeightDatumAnswers.Tp"/>, <see cref="HeightDatumAnswers.NotTp"/>, or null when unanswered.</summary>
    public string? Answer { get; }

    /// <summary>The current frame, or null when it cannot be verified.</summary>
    public string? Frame { get; }

    /// <summary>An answer exists but was given for another frame, or the current frame cannot be verified.</summary>
    public bool Stale { get; }

    public bool IsVerifiedTp => Answer == HeightDatumAnswers.Tp && !Stale && Frame is not null;

    internal HeightDatumStatus AsStale() => new(Answer, Frame, stale: true);

    /// <summary>The wire value an export may publish now: <c>TP</c> or <c>unknown</c>.</summary>
    public string ExportDatum => IsVerifiedTp ? HeightDatumAnswers.Tp : HeightDatumAnswers.Unknown;

    /// <summary>
    /// Compares the stored answer with the current placement. A malformed answer, or one whose placement does not
    /// produce its frame, reads as unanswered. So does one recorded in another document (a template seed or copied
    /// metadata), which a different <see cref="HeightDatumPlacement.CreationGuid"/> shows.
    /// </summary>
    public static HeightDatumStatus Evaluate(HeightDatumVerification? stored, HeightDatumPlacement? current)
    {
        string? currentFrame = current?.Fingerprint();
        string? answer = HeightDatumAnswers.Parse(stored?.Answer);
        string? storedFrame = stored?.Placement?.Fingerprint();
        if (answer is null || storedFrame is null || !string.Equals(storedFrame, stored!.Frame, StringComparison.Ordinal))
        {
            return new HeightDatumStatus(null, currentFrame, false);
        }

        if (current is not null && !string.Equals(
                stored.Placement!.CreationGuid.Trim(), current.CreationGuid?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return new HeightDatumStatus(null, currentFrame, false);
        }

        bool stale = currentFrame is null || !string.Equals(currentFrame, storedFrame, StringComparison.Ordinal);
        return new HeightDatumStatus(answer, currentFrame, stale);
    }
}

/// <summary>Why a height confirmation was refused. Every refusal happens before the write.</summary>
public enum HeightDatumRefusal
{
    /// <summary>The answer is missing, blank or not TP or notTp.</summary>
    AnswerInvalid,

    /// <summary>Another document is active, the reviewed one closed, or there is no project.</summary>
    DocumentChanged,

    /// <summary>The project or its frame changed after the review.</summary>
    ReviewStale,

    /// <summary>The current frame cannot be verified: no georeference, CRS or readable placement.</summary>
    FrameUnavailable,

    /// <summary>The model's vertical CRS is not a Japanese T.P. datum, so a T.P. answer would contradict it.</summary>
    CrsIncompatible,

    /// <summary>The model cannot be written, Revit refused the change, or the readback did not match.</summary>
    WriteFailed,
}

/// <summary>Stable machine-readable codes the web client branches on. Never rename.</summary>
public static class HeightDatumCodes
{
    public const string AnswerInvalid = "HEIGHT_DATUM_ANSWER_INVALID";
    public const string DocumentChanged = "HEIGHT_DATUM_DOCUMENT_CHANGED";
    public const string ReviewStale = "HEIGHT_DATUM_REVIEW_STALE";
    public const string FrameUnavailable = "HEIGHT_DATUM_FRAME_UNAVAILABLE";
    public const string CrsIncompatible = "HEIGHT_DATUM_CRS_INCOMPATIBLE";
    public const string WriteFailed = "HEIGHT_DATUM_WRITE_FAILED";

    public static string For(HeightDatumRefusal refusal) => refusal switch
    {
        HeightDatumRefusal.AnswerInvalid => AnswerInvalid,
        HeightDatumRefusal.DocumentChanged => DocumentChanged,
        HeightDatumRefusal.ReviewStale => ReviewStale,
        HeightDatumRefusal.FrameUnavailable => FrameUnavailable,
        HeightDatumRefusal.CrsIncompatible => CrsIncompatible,
        _ => WriteFailed,
    };
}

/// <summary>A refused confirmation. The message is English fallback text; the host shows the UI language's.</summary>
public sealed class HeightDatumRefusedException : InvalidOperationException
{
    public HeightDatumRefusedException(HeightDatumRefusal refusal, string? detail = null)
        : base(FallbackText(refusal) + (string.IsNullOrWhiteSpace(detail) ? string.Empty : " (" + detail + ")"))
    {
        Refusal = refusal;
    }

    public HeightDatumRefusal Refusal { get; }

    public string Code => HeightDatumCodes.For(Refusal);

    public static string FallbackText(HeightDatumRefusal refusal) => refusal switch
    {
        HeightDatumRefusal.AnswerInvalid => "Choose whether the survey point elevation was set from T.P.",
        HeightDatumRefusal.DocumentChanged => "A different Revit project is active than the one you reviewed. Review the project again.",
        HeightDatumRefusal.ReviewStale => "The project changed after you reviewed it. Review the project again before you answer.",
        HeightDatumRefusal.FrameUnavailable => "This project's placement cannot be checked. Georeference it first.",
        HeightDatumRefusal.CrsIncompatible => "The model's vertical datum is not a T.P. datum, so it cannot be confirmed as T.P.",
        _ => "The answer could not be saved in the model. Nothing was changed.",
    };
}

/// <summary>The request a client sends after reviewing <c>project.getSnapshot</c>.</summary>
public sealed class HeightDatumConfirmation
{
    public string? DocumentId { get; set; }

    public long? Revision { get; set; }

    public string? Frame { get; set; }

    public string? Answer { get; set; }
}

/// <summary>The Revit side of a confirmation, so the flow runs against stand-in documents in tests.</summary>
public interface IHeightDatumHost<TDocument>
    where TDocument : class
{
    /// <summary>The live document token (<c>DocumentIdentity</c>).</summary>
    string Identify(TDocument document);

    /// <summary>Tells the project observer which document is active and returns what it holds now.</summary>
    (string? ActiveDocumentId, long Revision) Observe(string documentId);

    /// <summary>The current placement, or null when it cannot be read. Read-only.</summary>
    HeightDatumPlacement? ReadPlacement(TDocument document);

    /// <summary>The stored answer, or null when absent or unreadable.</summary>
    HeightDatumVerification? ReadStored(TDocument document);

    /// <summary>
    /// Runs <paramref name="write"/> in one transaction and commits only when it returns. Rolls back and
    /// rethrows when it throws. Throws <see cref="HeightDatumRefusedException"/> when the model cannot be
    /// written or Revit does not commit.
    /// </summary>
    void InTransaction(TDocument document, Action write);

    /// <summary>Gives the stored georeference a model id when it has none. Inside a transaction.</summary>
    void EnsureModelId(TDocument document);

    /// <summary>Stores <paramref name="verification"/>, keeping the rest of the stored record. Inside a transaction.</summary>
    void Save(TDocument document, HeightDatumVerification verification);
}

/// <summary>
/// Confirms a height answer for the project a client reviewed. Runs on the API thread. Checks the document, the
/// observer revision and the frame immediately before the write, and commits only after the readback matches.
/// </summary>
public static class HeightDatumConfirmFlow
{
    public static void Confirm<TDocument>(
        IHeightDatumHost<TDocument> host,
        TDocument? document,
        HeightDatumConfirmation request,
        Func<DateTime> utcNow)
        where TDocument : class
    {
        if (host is null)
        {
            throw new ArgumentNullException(nameof(host));
        }

        string answer = HeightDatumAnswers.Parse(request?.Answer)
            ?? throw new HeightDatumRefusedException(HeightDatumRefusal.AnswerInvalid);
        if (document is null || string.IsNullOrWhiteSpace(request!.DocumentId))
        {
            throw new HeightDatumRefusedException(HeightDatumRefusal.DocumentChanged);
        }

        string liveId = host.Identify(document);
        (string? activeId, long revision) = host.Observe(liveId);
        if (!string.Equals(liveId, request.DocumentId!.Trim(), StringComparison.Ordinal) ||
            !string.Equals(activeId, liveId, StringComparison.Ordinal))
        {
            throw new HeightDatumRefusedException(HeightDatumRefusal.DocumentChanged);
        }

        if (request.Revision != revision)
        {
            throw new HeightDatumRefusedException(HeightDatumRefusal.ReviewStale, "revision");
        }

        HeightDatumPlacement reviewed = host.ReadPlacement(document)
            ?? throw new HeightDatumRefusedException(HeightDatumRefusal.FrameUnavailable);
        string frame = reviewed.Fingerprint()
            ?? throw new HeightDatumRefusedException(HeightDatumRefusal.FrameUnavailable);
        if (!string.Equals(frame, request.Frame?.Trim(), StringComparison.Ordinal))
        {
            throw new HeightDatumRefusedException(HeightDatumRefusal.ReviewStale, "frame");
        }

        if (answer == HeightDatumAnswers.Tp && reviewed.VerticalEpsg.HasValue &&
            !JapanVerticalDatums.IsKnownJapaneseVerticalDatum(reviewed.VerticalEpsg))
        {
            throw new HeightDatumRefusedException(HeightDatumRefusal.CrsIncompatible);
        }

        host.InTransaction(document, () =>
        {
            host.EnsureModelId(document);
            HeightDatumPlacement written = host.ReadPlacement(document)
                ?? throw new HeightDatumRefusedException(HeightDatumRefusal.WriteFailed, "placement");
            if (!HeightDatumPlacement.SameExceptModelId(written, reviewed))
            {
                throw new HeightDatumRefusedException(HeightDatumRefusal.ReviewStale, "frame");
            }

            host.Save(document, HeightDatumVerification.Create(answer, written, utcNow()));
            HeightDatumStatus readback = HeightDatumStatus.Evaluate(host.ReadStored(document), host.ReadPlacement(document));
            if (readback.Answer != answer || readback.Stale)
            {
                throw new HeightDatumRefusedException(HeightDatumRefusal.WriteFailed, "readback");
            }
        });
    }
}

/// <summary>What an export publishes, decided from the project's answer and never from the client.</summary>
public static class HeightDatumExport
{
    /// <summary>
    /// <c>TP</c> only when the answer was a verified T.P. for the same frame both when the export was prepared and
    /// at its final check before publishing, and the client did not say otherwise. Anything else is <c>unknown</c>.
    /// </summary>
    public static string Resolve(HeightDatumStatus atPreparation, HeightDatumStatus atPublish, string? clientAnswer = null)
    {
        bool verified = atPreparation is not null && atPublish is not null &&
            atPreparation.IsVerifiedTp && atPublish.IsVerifiedTp &&
            string.Equals(atPreparation.Frame, atPublish.Frame, StringComparison.Ordinal);
        return verified && HeightDatumAnswers.Parse(clientAnswer) != HeightDatumAnswers.NotTp
            ? HeightDatumAnswers.Tp
            : HeightDatumAnswers.Unknown;
    }

    /// <summary>Half a millimetre, the anchor tolerance the bootstrap sync uses.</summary>
    private const double AnchorElevationToleranceMeters = 0.0005d;

    private const double FeetToMeters = 0.3048d;

    /// <summary>
    /// <paramref name="status"/> for a package whose anchor, at internal Z <paramref name="anchorInternalZFeet"/>,
    /// publishes <paramref name="anchorElevationMeters"/> in EPSG <paramref name="anchorEpsg"/>. A verified T.P.
    /// stays verified only when <paramref name="placement"/> is the one the status was read from, uses that
    /// horizontal CRS and puts that internal Z at that shared height. Otherwise it reads as stale, so the export
    /// publishes unknown and warns. Revit's shared frame turns about Z only, so the shared height of an internal
    /// point is the internal origin's shared height plus its internal Z.
    /// </summary>
    public static HeightDatumStatus ForPublishedAnchor(
        HeightDatumStatus status,
        HeightDatumPlacement? placement,
        int anchorEpsg,
        double anchorInternalZFeet,
        double anchorElevationMeters)
    {
        if (!status.IsVerifiedTp)
        {
            return status;
        }

        bool accounted = placement is not null &&
            string.Equals(placement.Fingerprint(), status.Frame, StringComparison.Ordinal) &&
            placement.HorizontalEpsg == anchorEpsg &&
            Math.Abs(((placement.InternalOriginShared[2] + anchorInternalZFeet) * FeetToMeters) - anchorElevationMeters)
                <= AnchorElevationToleranceMeters;
        return accounted ? status : status.AsStale();
    }

    /// <summary>
    /// True when T.P. was claimed (by the client or a stored answer) but the export publishes unknown because the
    /// project has no current T.P. confirmation. Not when the client itself answered notTp.
    /// </summary>
    public static bool ClaimNotPublished(string published, HeightDatumStatus status, string? clientAnswer = null)
    {
        string? client = HeightDatumAnswers.Parse(clientAnswer);
        return published != HeightDatumAnswers.Tp && client != HeightDatumAnswers.NotTp &&
            (client == HeightDatumAnswers.Tp || status?.Answer == HeightDatumAnswers.Tp);
    }
}

/// <summary>
/// Edits of the stored <see cref="GeoProjectInfo"/> JSON that change one value and keep every other one as stored,
/// including values this version does not know, instead of re-serializing the whole record.
/// </summary>
public static class GeoProjectInfoPayload
{
    /// <summary>Gives the payload a <see cref="GeoProjectInfo.ModelId"/> when it has none.</summary>
    public static string EnsureModelId(string payloadJson, Func<Guid> newGuid, out string modelId)
    {
        JObject payload = JObject.Parse(payloadJson);
        string? existing = payload[nameof(GeoProjectInfo.ModelId)]?.Type == JTokenType.String
            ? payload.Value<string>(nameof(GeoProjectInfo.ModelId))
            : null;
        if (!string.IsNullOrWhiteSpace(existing))
        {
            modelId = existing!;
            return payloadJson;
        }

        modelId = newGuid().ToString("D");
        payload[nameof(GeoProjectInfo.ModelId)] = modelId;
        return payload.ToString(Formatting.None);
    }

    public static string WithHeightDatumVerification(string payloadJson, HeightDatumVerification verification)
    {
        if (verification is null)
        {
            throw new ArgumentNullException(nameof(verification));
        }

        JObject payload = JObject.Parse(payloadJson);
        payload[nameof(GeoProjectInfo.HeightDatumVerification)] = JObject.FromObject(verification);
        return payload.ToString(Formatting.None);
    }
}

/// <summary>
/// Reads a nested object and gives null instead of failing when it is malformed, so a damaged optional value
/// never makes the whole stored record unreadable.
/// </summary>
public sealed class LenientObjectConverter<T> : JsonConverter
    where T : class
{
    public override bool CanWrite => false;

    public override bool CanConvert(Type objectType) => objectType == typeof(T);

    public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer)
    {
        JToken token = JToken.Load(reader);
        if (token.Type != JTokenType.Object)
        {
            return null;
        }

        try
        {
            return token.ToObject<T>();
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidCastException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer) =>
        throw new NotSupportedException();
}
