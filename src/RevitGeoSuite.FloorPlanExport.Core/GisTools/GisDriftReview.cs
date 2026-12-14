using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace RevitGeoSuite.FloorPlanExport.Core.GisTools;

/// <summary>
/// What a review of GDB edits was made against: the live open document's token, the project revision it saw,
/// and the station folder and model key the host located for that document.
/// </summary>
public sealed class GisDriftReviewScope
{
    public GisDriftReviewScope(string documentId, long revision, string station, string model)
    {
        DocumentId = documentId ?? string.Empty;
        Revision = revision;
        Station = station ?? string.Empty;
        Model = model ?? string.Empty;
    }

    public string DocumentId { get; }

    public long Revision { get; }

    public string Station { get; }

    public string Model { get; }
}

/// <summary>One read of a drift file: its normalized absolute path, the digest of the bytes read and those bytes parsed.</summary>
public sealed class GisDriftReviewedFile
{
    internal GisDriftReviewedFile(string path, string digest, GisDriftFile file)
    {
        Path = path;
        Digest = digest;
        File = file;
    }

    public string Path { get; }

    /// <summary>SHA-256 of the exact bytes <see cref="File"/> was parsed from, in lower-case hex.</summary>
    public string Digest { get; }

    public GisDriftFile File { get; }
}

/// <summary>A write named no review, or a review the project, the model or the drift file has moved on from.</summary>
public sealed class GisDriftReviewStaleException : InvalidOperationException
{
    public GisDriftReviewStaleException(string detail)
        : base("The GDB edits changed after they were reviewed (" + detail + "). Review them again.")
    {
        Detail = detail;
    }

    public string Code => GisDriftReview.StaleCode;

    public string Detail { get; }
}

/// <summary>
/// Review GDB edits binds every decision to the review it was made in. Inspect returns an opaque stamp of the
/// scope it read (<see cref="GisDriftReviewScope"/>) and the exact file bytes it parsed. Accept, Keep and Apply
/// shapes echo it; on the API thread, before any transaction or file write, the host reads the same path once,
/// rebuilds the stamp from that read and the live scope, and plans only from those bytes. An edit, undo, project
/// switch or Save As advances the revision; a rebuilt drift file changes the digest; a copied model is another
/// document. Each of them refuses the write with <see cref="StaleCode"/>.
/// </summary>
public static class GisDriftReview
{
    /// <summary>Stable wire code the page branches on. Never rename.</summary>
    public const string StaleCode = "GIS_DRIFT_REVIEW_STALE";

    private const string Prefix = "gdr1:";

    /// <summary>Reads <paramref name="path"/> once and parses those bytes as <see cref="GisDrift.Read"/> does.</summary>
    public static GisDriftReviewedFile Read(string path) => Read(path, null, null);

    private static GisDriftReviewedFile Read(string path, GisDriftReviewScope? scope, string? expected)
    {
        string full = System.IO.Path.GetFullPath(path);
        byte[] bytes = System.IO.File.ReadAllBytes(full);
        string digest = Sha256(bytes);
        // Even an interrupted rewrite or a new schema must invalidate the old review.
        if (scope != null && !string.Equals(Stamp(scope, full, digest), expected, StringComparison.Ordinal))
        {
            throw new GisDriftReviewStaleException("the project, the model or the drift file changed");
        }

        using StreamReader reader = new(new MemoryStream(bytes, writable: false), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        GisDriftFile file = GisDrift.Parse(reader.ReadToEnd());
        return new GisDriftReviewedFile(full, digest, file);
    }

    /// <summary>The opaque, nonempty stamp of <paramref name="file"/> reviewed in <paramref name="scope"/>.</summary>
    public static string Stamp(GisDriftReviewScope scope, GisDriftReviewedFile file)
    {
        if (scope is null) throw new ArgumentNullException(nameof(scope));
        if (file is null) throw new ArgumentNullException(nameof(file));

        return Stamp(scope, file.Path, file.Digest);
    }

    private static string Stamp(GisDriftReviewScope scope, string path, string digest)
    {
        StringBuilder canonical = new();
        foreach (string field in new[]
        {
            scope.DocumentId,
            scope.Revision.ToString(CultureInfo.InvariantCulture),
            NormalizedFolder(scope.Station),
            scope.Model,
            // Windows paths compare without case, as the station check does.
            path.ToUpperInvariant(),
            digest,
        })
        {
            // Length-prefixed, so no field can slide into the next.
            canonical.Append(field.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(field).Append('\n');
        }

        return Prefix + Sha256(Encoding.UTF8.GetBytes(canonical.ToString()));
    }

    /// <summary>
    /// The file at <paramref name="path"/> as reviewed under <paramref name="reviewStamp"/>, from one read whose
    /// bytes are both checked and returned. Throws <see cref="GisDriftReviewStaleException"/> for a missing stamp,
    /// a missing file, or a stamp the live <paramref name="scope"/> and those bytes do not reproduce.
    /// </summary>
    public static GisDriftReviewedFile Verify(string? reviewStamp, GisDriftReviewScope scope, string? path)
    {
        if (string.IsNullOrWhiteSpace(reviewStamp))
        {
            throw new GisDriftReviewStaleException("no review");
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            throw new GisDriftReviewStaleException("no drift file");
        }

        if (scope is null) throw new ArgumentNullException(nameof(scope));
        try
        {
            return Read(path!, scope, reviewStamp);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new GisDriftReviewStaleException("the drift file is unavailable");
        }
    }

    private static string NormalizedFolder(string folder)
    {
        if (folder.Length == 0)
        {
            return folder;
        }

        try
        {
            return System.IO.Path.GetFullPath(folder).TrimEnd('\\', '/').ToUpperInvariant();
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return folder.ToUpperInvariant();
        }
    }

    private static string Sha256(byte[] data)
    {
        using SHA256 sha = SHA256.Create();
        byte[] bytes = sha.ComputeHash(data);
        StringBuilder text = new(bytes.Length * 2);
        foreach (byte value in bytes)
        {
            text.Append(value.ToString("x2", CultureInfo.InvariantCulture));
        }

        return text.ToString();
    }
}
