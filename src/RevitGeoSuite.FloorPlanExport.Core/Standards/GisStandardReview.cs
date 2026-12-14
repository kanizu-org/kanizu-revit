using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace RevitGeoSuite.FloorPlanExport.Core.Standards;

/// <summary>A Check model write named no review, or a review of another open document or an older revision of it.</summary>
public sealed class GisStandardReviewStaleException : InvalidOperationException
{
    public GisStandardReviewStaleException(string detail)
        : base("The model changed after it was checked (" + detail + "). Check it again.")
    {
        Detail = detail;
    }

    public string Code => GisStandardReview.StaleCode;

    public string Detail { get; }
}

/// <summary>
/// Binds every Check model repair (Set up model, Prepare Template, Fix floor types, Reset to standard) to the
/// check the user saw. <c>gisStandard.inspect</c> and <c>gisStandard.templateReadiness</c> return an opaque stamp
/// of the live open document's token and the project revision they read at; each repair echoes it, and on the
/// API thread, before any transaction, the host refuses it with <see cref="StaleCode"/> unless the live document
/// at the live revision reproduces it. Switching to another model and back, closing and reopening, any edit, undo
/// or Save As each advance the revision or change the token.
/// </summary>
public static class GisStandardReview
{
    /// <summary>Stable wire code the page branches on. Never rename.</summary>
    public const string StaleCode = "GIS_STANDARD_REVIEW_STALE";

    private const string Prefix = "gsr1:";

    /// <summary>The opaque, nonempty stamp of a check of <paramref name="documentId"/> at <paramref name="revision"/>.</summary>
    public static string Stamp(string documentId, long revision)
    {
        if (string.IsNullOrWhiteSpace(documentId))
        {
            throw new ArgumentException("A review needs the live document's token.", nameof(documentId));
        }

        string canonical = Field(documentId) + Field(revision.ToString(CultureInfo.InvariantCulture));
        using SHA256 sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(canonical));
        StringBuilder text = new(Prefix.Length + hash.Length * 2);
        text.Append(Prefix);
        foreach (byte value in hash)
        {
            text.Append(value.ToString("x2", CultureInfo.InvariantCulture));
        }

        return text.ToString();
    }

    /// <summary>
    /// Throws <see cref="GisStandardReviewStaleException"/> unless <paramref name="reviewStamp"/> is the stamp of
    /// <paramref name="documentId"/> at <paramref name="revision"/>. A missing or blank stamp is stale.
    /// </summary>
    public static void Verify(string? reviewStamp, string documentId, long revision)
    {
        if (string.IsNullOrWhiteSpace(reviewStamp))
        {
            throw new GisStandardReviewStaleException("no check");
        }

        if (!string.Equals(reviewStamp, Stamp(documentId, revision), StringComparison.Ordinal))
        {
            throw new GisStandardReviewStaleException("another model is active, or the model was edited");
        }
    }

    // Length-prefixed, so no field can slide into the next.
    private static string Field(string value) => value.Length.ToString(CultureInfo.InvariantCulture) + ":" + value + "\n";
}
