using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace RevitGeoSuite.Core.Plateau.Catalog.RemoteZip;

/// <summary>One HTTP response to a byte-range request, with the headers the range reader checks.</summary>
public sealed class HttpRangeResponse : IDisposable
{
    public HttpRangeResponse(int statusCode, string? contentRange, long? contentLength, string? etag, string? contentEncoding, Stream body, IDisposable? owner = null)
    {
        StatusCode = statusCode;
        ContentRange = contentRange;
        ContentLength = contentLength;
        ETag = etag;
        ContentEncoding = contentEncoding;
        Body = body ?? throw new ArgumentNullException(nameof(body));
        this.owner = owner;
    }

    private readonly IDisposable? owner;

    public int StatusCode { get; }
    public string? ContentRange { get; }
    public long? ContentLength { get; }
    public string? ETag { get; }
    public string? ContentEncoding { get; }
    public Stream Body { get; }

    public void Dispose()
    {
        Body.Dispose();
        owner?.Dispose();
    }
}

/// <summary>
/// Sends one GET with a <c>Range</c> header. <paramref name="range"/> is the header value after <c>bytes=</c>,
/// such as <c>-65577</c> or <c>100-199</c>. The response body must not be decoded or decompressed.
/// </summary>
public interface IHttpRangeTransport
{
    Task<HttpRangeResponse> GetRangeAsync(Uri url, string range, string? ifMatch, CancellationToken cancellationToken);
}

/// <summary>Range transport over its own <see cref="HttpClient"/> with automatic decompression off.</summary>
public sealed class HttpClientRangeTransport : IHttpRangeTransport
{
    private static readonly Lazy<HttpClient> SharedClient = new Lazy<HttpClient>(CreateClient, LazyThreadSafetyMode.ExecutionAndPublication);

    public async Task<HttpRangeResponse> GetRangeAsync(Uri url, string range, string? ifMatch, CancellationToken cancellationToken)
    {
        HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Range", "bytes=" + range);
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        HttpResponseMessage response;
        try
        {
            response = await SharedClient.Value.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            request.Dispose();
        }

        try
        {
            HttpContentHeaders headers = response.Content.Headers;
            string? contentRange = headers.ContentRange?.ToString();
            string? encoding = headers.ContentEncoding.Count == 0 ? null : string.Join(",", headers.ContentEncoding);
            Stream body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            return new HttpRangeResponse((int)response.StatusCode, contentRange, headers.ContentLength, response.Headers.ETag?.ToString(), encoding, body, response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static HttpClient CreateClient()
    {
#if NETFRAMEWORK
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11;
#endif
        HttpClientHandler handler = new HttpClientHandler
        {
            // Ranges address the stored bytes; a decoded body would not match them.
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 2
        };
        HttpClient client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RevitGeoSuite-PlateauOnline", "1.0"));
        return client;
    }
}

/// <summary>Size and count limits for ranged PLATEAU ZIP reads. Every one is checked before allocating or writing.</summary>
public sealed class RemoteZipLimits
{
    /// <summary>Largest Central Directory read into memory (16 MiB, the Rust probe budget).</summary>
    public long MaxDirectoryBytes { get; set; } = 16L * 1024 * 1024;

    /// <summary>Largest compressed or uncompressed size of one member (2 GiB, the Rust DEM entry limit).</summary>
    public long MaxMemberBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    /// <summary>Range requests allowed per member: the first range plus two follow-ups for a long local extra field.</summary>
    public int MaxRangeRequestsPerMember { get; set; } = 3;
}

/// <summary>One archive representation: its size, strong ETag, directory and the hashes that identify it.</summary>
public sealed class RemoteZipArchive
{
    internal RemoteZipArchive(Uri url, long totalSize, string etag, RemoteZipCentralDirectory directory, IReadOnlyList<RemoteZipEntry> entries, string directoryDigest)
    {
        Url = url;
        TotalSize = totalSize;
        ETag = etag;
        Directory = directory;
        Entries = entries;
        DirectoryDigest = directoryDigest;
    }

    public Uri Url { get; }
    public long TotalSize { get; }
    public string ETag { get; }
    public RemoteZipCentralDirectory Directory { get; }
    public IReadOnlyList<RemoteZipEntry> Entries { get; }

    /// <summary>SHA-256 over the archive tail and the Central Directory bytes, in hex.</summary>
    public string DirectoryDigest { get; }
}

/// <summary>
/// Reads a remote ZIP's directory and single members through byte ranges of one representation. Every response
/// must be <c>206</c> with exactly the requested <c>Content-Range</c>, the same total size, the same strong ETag
/// and no content coding, and must deliver exactly the requested bytes. Nothing falls back to a full download.
/// </summary>
public sealed class RemoteZipReader
{
    private readonly IHttpRangeTransport transport;
    private readonly RemoteZipLimits limits;

    public RemoteZipReader(IHttpRangeTransport transport, RemoteZipLimits? limits = null)
    {
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.limits = limits ?? new RemoteZipLimits();
    }

    public async Task<RemoteZipArchive> OpenAsync(Uri url, CancellationToken cancellationToken)
    {
        if (url is null) throw new ArgumentNullException(nameof(url));

        byte[] tail;
        long total;
        string etag;
        using (HttpRangeResponse response = await transport.GetRangeAsync(url, "-" + RemoteZipFormat.TailWindow.ToString(CultureInfo.InvariantCulture), null, cancellationToken).ConfigureAwait(false))
        {
            if (response.StatusCode != 206)
            {
                throw new RemoteZipException(RemoteZipFailure.RangesUnavailable, response.StatusCode == 200
                    ? "The server sent the whole file instead of a byte range, so single grids can't be downloaded from it. Download the whole resource instead."
                    : $"The server answered the byte-range request with HTTP {response.StatusCode}.");
            }

            etag = StrongETag(response.ETag) ?? throw new RemoteZipException(RemoteZipFailure.RangesUnavailable,
                "The server doesn't identify this file with a strong ETag, so a grid download can't prove every range comes from the same file. Download the whole resource instead.");
            CheckIdentity(response);
            (long start, long end, long length) = ParseContentRange(response.ContentRange);
            if (end != length - 1 || start != Math.Max(0L, length - RemoteZipFormat.TailWindow))
            {
                throw new RemoteZipException(RemoteZipFailure.Corrupt, $"The server answered the request for the end of the file with range '{response.ContentRange}'.");
            }

            total = length;
            tail = await ReadExactlyAsync(response, end - start + 1, cancellationToken).ConfigureAwait(false);
        }

        RemoteZipArchive Fixed(RemoteZipCentralDirectory directory, IReadOnlyList<RemoteZipEntry> entries, string digest)
            => new RemoteZipArchive(url, total, etag, directory, entries, digest);

        RemoteZipEocd eocd = RemoteZipFormat.ReadEocd(tail, total);
        RemoteZipCentralDirectory? cd = eocd.Directory;
        RemoteZipArchive probe = Fixed(new RemoteZipCentralDirectory(0, 0, 0), Array.Empty<RemoteZipEntry>(), string.Empty);
        if (cd is null)
        {
            byte[] record = await ReadRangeAsync(probe, eocd.Zip64RecordOffset, eocd.Zip64RecordOffset + RemoteZipFormat.Zip64EocdMinSize, cancellationToken).ConfigureAwait(false);
            cd = RemoteZipFormat.ReadZip64Eocd(record, eocd.Zip64RecordOffset);
        }

        if (cd.Size > limits.MaxDirectoryBytes)
        {
            throw new RemoteZipException(RemoteZipFailure.LimitExceeded,
                $"The ZIP directory is {cd.Size:N0} bytes, more than the {limits.MaxDirectoryBytes:N0}-byte limit for grid inspection.");
        }

        byte[] directoryBytes = cd.Size == 0
            ? Array.Empty<byte>()
            : await ReadRangeAsync(probe, cd.Offset, cd.Offset + cd.Size, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<RemoteZipEntry> entriesRead = RemoteZipFormat.ReadEntries(directoryBytes, cd.Entries);

        string digest;
        using (SHA256 sha = SHA256.Create())
        {
            sha.TransformBlock(tail, 0, tail.Length, null, 0);
            sha.TransformFinalBlock(directoryBytes, 0, directoryBytes.Length);
            digest = ToHex(sha.Hash!);
        }

        return Fixed(cd, entriesRead, digest);
    }

    /// <summary>
    /// Fetches one member's local record into <paramref name="scratch"/> (truncated first) and writes its verified
    /// payload to <paramref name="output"/>. Uses at most <see cref="RemoteZipLimits.MaxRangeRequestsPerMember"/> requests.
    /// </summary>
    public async Task ExtractAsync(RemoteZipArchive archive, RemoteZipEntry entry, Stream scratch, Stream output, CancellationToken cancellationToken)
    {
        if (entry.CompressedSize > limits.MaxMemberBytes || entry.UncompressedSize > limits.MaxMemberBytes)
        {
            throw new RemoteZipException(RemoteZipFailure.LimitExceeded, $"ZIP member '{entry.Name}' is larger than the {limits.MaxMemberBytes:N0}-byte member limit.");
        }

        (long start, long end) = entry.InitialRange(archive.Directory.Offset);
        scratch.SetLength(0);
        scratch.Position = 0;
        long needed = -1;
        for (int request = 0; ; request++)
        {
            if (request >= limits.MaxRangeRequestsPerMember)
            {
                throw new RemoteZipException(RemoteZipFailure.LimitExceeded, $"ZIP member '{entry.Name}' needed more than {limits.MaxRangeRequestsPerMember} range requests.");
            }

            await CopyRangeAsync(archive, start, end, scratch, cancellationToken).ConfigureAwait(false);
            if (needed < 0 && scratch.Length >= RemoteZipFormat.LocalHeaderFixedSize)
            {
                byte[] header = new byte[RemoteZipFormat.LocalHeaderFixedSize];
                scratch.Position = 0;
                int filled = 0;
                while (filled < header.Length) filled += scratch.Read(header, filled, header.Length - filled);
                needed = RemoteZipFormat.LocalRecordLength(header, entry);
                if (entry.LocalHeaderOffset + needed > archive.Directory.Offset)
                {
                    throw new RemoteZipException(RemoteZipFailure.Corrupt, $"ZIP member '{entry.Name}' runs into the central directory.");
                }
            }

            if (needed >= 0 && scratch.Length >= needed) break;
            start = entry.LocalHeaderOffset + scratch.Length;
            end = needed >= 0 ? entry.LocalHeaderOffset + needed : Math.Min(start + RemoteZipFormat.LocalHeaderFixedSize, archive.Directory.Offset);
            if (end <= start)
            {
                throw new RemoteZipException(RemoteZipFailure.Truncated, $"ZIP member '{entry.Name}' ends at the central directory before its data is complete.");
            }

            scratch.Position = scratch.Length;
        }

        scratch.Flush();
        RemoteZipFormat.ExtractMember(scratch, scratch.Length, entry, output, cancellationToken);
    }

    private async Task<byte[]> ReadRangeAsync(RemoteZipArchive archive, long start, long endExclusive, CancellationToken cancellationToken)
    {
        using MemoryStream buffer = new MemoryStream((int)(endExclusive - start));
        await CopyRangeAsync(archive, start, endExclusive, buffer, cancellationToken).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private async Task CopyRangeAsync(RemoteZipArchive archive, long start, long endExclusive, Stream sink, CancellationToken cancellationToken)
    {
        if (start < 0 || endExclusive <= start || endExclusive > archive.TotalSize)
        {
            throw new RemoteZipException(RemoteZipFailure.Corrupt, $"The ZIP asks for bytes {start}-{endExclusive} outside its {archive.TotalSize}-byte file.");
        }

        string range = start.ToString(CultureInfo.InvariantCulture) + "-" + (endExclusive - 1).ToString(CultureInfo.InvariantCulture);
        using HttpRangeResponse response = await transport.GetRangeAsync(archive.Url, range, archive.ETag, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == 412)
        {
            throw Changed();
        }

        if (response.StatusCode != 206)
        {
            throw new RemoteZipException(RemoteZipFailure.RangesUnavailable, response.StatusCode == 200
                ? "The server stopped honouring byte ranges and sent the whole file. Nothing was saved. Download the whole resource instead."
                : $"The server answered a byte-range request with HTTP {response.StatusCode}.");
        }

        if (!string.Equals(StrongETag(response.ETag), archive.ETag, StringComparison.Ordinal)) throw Changed();
        CheckIdentity(response);
        (long gotStart, long gotEnd, long gotTotal) = ParseContentRange(response.ContentRange);
        if (gotTotal != archive.TotalSize) throw Changed();
        if (gotStart != start || gotEnd != endExclusive - 1)
        {
            throw new RemoteZipException(RemoteZipFailure.Corrupt, $"The server sent range '{response.ContentRange}' for requested bytes {range}.");
        }

        long length = endExclusive - start;
        if (response.ContentLength.HasValue && response.ContentLength.Value != length)
        {
            throw new RemoteZipException(RemoteZipFailure.Corrupt, $"The server announced {response.ContentLength.Value} bytes for a {length}-byte range.");
        }

        byte[] buffer = new byte[(int)Math.Min(81920, length)];
        long remaining = length;
        while (remaining > 0)
        {
            int read = await response.Body.ReadAsync(buffer, 0, (int)Math.Min(buffer.Length, remaining), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                throw new RemoteZipException(RemoteZipFailure.Truncated, $"The server sent {length - remaining} of {length} bytes for range {range}.");
            }

            await sink.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
            remaining -= read;
        }

        if (await response.Body.ReadAsync(buffer, 0, 1, cancellationToken).ConfigureAwait(false) > 0)
        {
            throw new RemoteZipException(RemoteZipFailure.Corrupt, $"The server sent more than the {length} bytes of range {range}.");
        }
    }

    private static async Task<byte[]> ReadExactlyAsync(HttpRangeResponse response, long length, CancellationToken cancellationToken)
    {
        if (response.ContentLength.HasValue && response.ContentLength.Value != length)
        {
            throw new RemoteZipException(RemoteZipFailure.Corrupt, $"The server announced {response.ContentLength.Value} bytes for a {length}-byte range.");
        }

        byte[] data = new byte[length];
        int filled = 0;
        while (filled < data.Length)
        {
            int read = await response.Body.ReadAsync(data, filled, data.Length - filled, cancellationToken).ConfigureAwait(false);
            if (read <= 0) throw new RemoteZipException(RemoteZipFailure.Truncated, $"The server sent {filled} of {length} bytes of the file's end.");
            filled += read;
        }

        byte[] extra = new byte[1];
        if (await response.Body.ReadAsync(extra, 0, 1, cancellationToken).ConfigureAwait(false) > 0)
        {
            throw new RemoteZipException(RemoteZipFailure.Corrupt, "The server sent more bytes than the range it announced.");
        }

        return data;
    }

    private static void CheckIdentity(HttpRangeResponse response)
    {
        string? encoding = response.ContentEncoding?.Trim();
        if (!string.IsNullOrEmpty(encoding) && !string.Equals(encoding, "identity", StringComparison.OrdinalIgnoreCase))
        {
            throw new RemoteZipException(RemoteZipFailure.RangesUnavailable, $"The server encoded the byte range as '{encoding}', so its bytes don't address the ZIP file.");
        }
    }

    /// <summary>Parses <c>bytes start-end/total</c>, all three required.</summary>
    internal static (long Start, long End, long Total) ParseContentRange(string? value)
    {
        string text = value?.Trim() ?? string.Empty;
        if (text.StartsWith("bytes ", StringComparison.OrdinalIgnoreCase))
        {
            string[] parts = text.Substring(6).Trim().Split('/');
            if (parts.Length == 2)
            {
                string[] span = parts[0].Split('-');
                if (span.Length == 2
                    && long.TryParse(span[0], NumberStyles.None, CultureInfo.InvariantCulture, out long start)
                    && long.TryParse(span[1], NumberStyles.None, CultureInfo.InvariantCulture, out long end)
                    && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long total)
                    && start <= end && end < total)
                {
                    return (start, end, total);
                }
            }
        }

        throw new RemoteZipException(RemoteZipFailure.Corrupt, $"The server sent a missing or malformed Content-Range '{value}'.");
    }

    /// <summary>The ETag when it is a strong quoted entity tag (RFC 9110 8.8.3), else null.</summary>
    internal static string? StrongETag(string? etag)
    {
        string? trimmed = etag?.Trim();
        if (trimmed is null || trimmed.Length < 2 || trimmed[0] != '"' || trimmed[trimmed.Length - 1] != '"') return null;
        return trimmed;
    }

    private static RemoteZipException Changed() => new RemoteZipException(RemoteZipFailure.Changed,
        "The file on the server changed during the download, so nothing was saved. Check grid coverage again.");

    internal static string ToHex(byte[] bytes)
    {
        char[] chars = new char[bytes.Length * 2];
        const string digits = "0123456789abcdef";
        for (int i = 0; i < bytes.Length; i++)
        {
            chars[2 * i] = digits[bytes[i] >> 4];
            chars[2 * i + 1] = digits[bytes[i] & 0xF];
        }

        return new string(chars);
    }
}
