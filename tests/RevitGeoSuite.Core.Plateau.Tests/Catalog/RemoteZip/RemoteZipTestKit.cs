using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.Core.Plateau.Catalog.RemoteZip;

namespace RevitGeoSuite.Core.Plateau.Tests.Catalog.RemoteZip;

/// <summary>One member for <see cref="TestZip"/>.</summary>
internal sealed class TestMember
{
    public TestMember(string name, byte[] data, bool deflate = true)
    {
        Name = name;
        Data = data;
        Deflate = deflate;
    }

    public string Name { get; }
    public byte[] Data { get; }
    public bool Deflate { get; }

    /// <summary>Extra bytes in the local header only (not in the central directory).</summary>
    public int LocalExtra { get; set; }

    /// <summary>Name written in the local header when it should differ from the directory.</summary>
    public string? LocalName { get; set; }

    /// <summary>CRC written to both headers instead of the real one.</summary>
    public uint? WrongCrc { get; set; }
}

/// <summary>Minimal ZIP writer with control over each record, for synthetic range tests.</summary>
internal static class TestZip
{
    public static byte[] Build(IEnumerable<TestMember> members, bool zip64 = false, int commentLength = 0, int? entryCountOverride = null)
    {
        using MemoryStream zip = new MemoryStream();
        using MemoryStream directory = new MemoryStream();
        int count = 0;
        foreach (TestMember member in members)
        {
            count++;
            byte[] payload = member.Deflate ? Deflate(member.Data) : member.Data;
            uint crc = member.WrongCrc ?? Crc(member.Data);
            ushort method = member.Deflate ? (ushort)8 : (ushort)0;
            byte[] name = Encoding.UTF8.GetBytes(member.Name);
            byte[] localName = Encoding.UTF8.GetBytes(member.LocalName ?? member.Name);
            long offset = zip.Position;

            W32(zip, 0x04034b50); W16(zip, 20); W16(zip, 0x0800); W16(zip, method); W16(zip, 0); W16(zip, 0);
            W32(zip, crc); W32(zip, (uint)payload.Length); W32(zip, (uint)member.Data.Length);
            W16(zip, (ushort)localName.Length); W16(zip, (ushort)member.LocalExtra);
            zip.Write(localName, 0, localName.Length);
            if (member.LocalExtra > 0)
            {
                // An unknown extra block: id 0xCAFE with the rest as data.
                byte[] extra = new byte[member.LocalExtra];
                extra[0] = 0xFE; extra[1] = 0xCA;
                int dataLength = member.LocalExtra - 4;
                extra[2] = (byte)dataLength; extra[3] = (byte)(dataLength >> 8);
                zip.Write(extra, 0, extra.Length);
            }

            zip.Write(payload, 0, payload.Length);

            W32(directory, 0x02014b50); W16(directory, 20); W16(directory, 20); W16(directory, 0x0800); W16(directory, method);
            W16(directory, 0); W16(directory, 0); W32(directory, crc); W32(directory, (uint)payload.Length); W32(directory, (uint)member.Data.Length);
            W16(directory, (ushort)name.Length); W16(directory, 0); W16(directory, 0); W16(directory, 0); W16(directory, 0); W32(directory, 0);
            W32(directory, (uint)offset);
            directory.Write(name, 0, name.Length);
        }

        long directoryOffset = zip.Position;
        directory.Position = 0;
        directory.CopyTo(zip);
        long directorySize = zip.Position - directoryOffset;
        int entries = entryCountOverride ?? count;

        if (zip64)
        {
            long recordOffset = zip.Position;
            W32(zip, 0x06064b50); W64(zip, 44); W16(zip, 45); W16(zip, 45); W32(zip, 0); W32(zip, 0);
            W64(zip, (ulong)entries); W64(zip, (ulong)entries); W64(zip, (ulong)directorySize); W64(zip, (ulong)directoryOffset);
            W32(zip, 0x07064b50); W32(zip, 0); W64(zip, (ulong)recordOffset); W32(zip, 1);
            W32(zip, 0x06054b50); W16(zip, 0); W16(zip, 0); W16(zip, 0xFFFF); W16(zip, 0xFFFF);
            W32(zip, 0xFFFFFFFF); W32(zip, 0xFFFFFFFF); W16(zip, (ushort)commentLength);
        }
        else
        {
            W32(zip, 0x06054b50); W16(zip, 0); W16(zip, 0); W16(zip, (ushort)entries); W16(zip, (ushort)entries);
            W32(zip, (uint)directorySize); W32(zip, (uint)directoryOffset); W16(zip, (ushort)commentLength);
        }

        zip.Write(new byte[commentLength], 0, commentLength);
        return zip.ToArray();
    }

    public static byte[] Text(string value) => Encoding.UTF8.GetBytes(value);

    /// <summary>Incompressible-ish bytes so archives can be made larger than the tail window.</summary>
    public static byte[] Noise(int length, int seed)
    {
        byte[] data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    public static uint Crc(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }

        return crc ^ 0xFFFFFFFF;
    }

    private static byte[] Deflate(byte[] data)
    {
        using MemoryStream output = new MemoryStream();
        using (DeflateStream deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(data, 0, data.Length);
        }

        return output.ToArray();
    }

    private static void W16(Stream s, ushort v) { s.WriteByte((byte)v); s.WriteByte((byte)(v >> 8)); }
    private static void W32(Stream s, uint v) { W16(s, (ushort)v); W16(s, (ushort)(v >> 16)); }
    private static void W64(Stream s, ulong v) { W32(s, (uint)v); W32(s, (uint)(v >> 32)); }
}

/// <summary>
/// In-memory HTTP range server over one file, with switches for each way a real server can misbehave. Records every
/// requested range so tests can prove what was (and wasn't) fetched.
/// </summary>
internal sealed class FakeRangeServer : IHttpRangeTransport
{
    public FakeRangeServer(byte[] file, string? etag = "\"v1\"")
    {
        File = file;
        ETag = etag;
    }

    public byte[] File { get; set; }
    public string? ETag { get; set; }
    public List<string> Requests { get; } = new List<string>();

    /// <summary>Answer every request with 200 and the whole file.</summary>
    public bool IgnoreRanges { get; set; }

    /// <summary>Report a Content-Range shifted by this many bytes.</summary>
    public long ShiftContentRange { get; set; }

    /// <summary>Send this many fewer body bytes than the range (non-tail requests).</summary>
    public int TruncateBody { get; set; }

    /// <summary>Send this many extra body bytes after the range (non-tail requests).</summary>
    public int ExtraBody { get; set; }

    public int? ShortSuffix { get; set; }

    public string? ContentEncoding { get; set; }

    /// <summary>Called before each request with its 0-based index; may change the server.</summary>
    public Action<FakeRangeServer, int>? BeforeRequest { get; set; }

    /// <summary>Cancels this source when the given request index is reached.</summary>
    public (int Index, CancellationTokenSource Source)? CancelAt { get; set; }

    public int MemberRequests => Requests.Count(range => !range.StartsWith("-", StringComparison.Ordinal));

    public Task<HttpRangeResponse> GetRangeAsync(Uri url, string range, string? ifMatch, CancellationToken cancellationToken)
    {
        int index = Requests.Count;
        Requests.Add(range);
        BeforeRequest?.Invoke(this, index);
        if (CancelAt is { } cancel && cancel.Index == index) cancel.Source.Cancel();
        cancellationToken.ThrowIfCancellationRequested();

        long total = File.Length;
        if (IgnoreRanges)
        {
            return Respond(200, null, total, File);
        }

        if (ifMatch is not null && ifMatch != ETag)
        {
            return Respond(412, null, 0, Array.Empty<byte>());
        }

        long start;
        long end;
        bool tail = range.StartsWith("-", StringComparison.Ordinal);
        if (tail)
        {
            long n = long.Parse(range.Substring(1), CultureInfo.InvariantCulture);
            start = Math.Max(0, total - (ShortSuffix ?? n));
            end = total - 1;
        }
        else
        {
            string[] parts = range.Split('-');
            start = long.Parse(parts[0], CultureInfo.InvariantCulture);
            end = Math.Min(long.Parse(parts[1], CultureInfo.InvariantCulture), total - 1);
        }

        byte[] body = new byte[end - start + 1];
        Buffer.BlockCopy(File, (int)start, body, 0, body.Length);
        if (!tail && TruncateBody > 0) body = body.Take(Math.Max(0, body.Length - TruncateBody)).ToArray();
        if (!tail && ExtraBody > 0) body = body.Concat(new byte[ExtraBody]).ToArray();
        string contentRange = $"bytes {start + ShiftContentRange}-{end + ShiftContentRange}/{total}";
        return Respond(206, contentRange, null, body);
    }

    private Task<HttpRangeResponse> Respond(int status, string? contentRange, long? length, byte[] body)
        => Task.FromResult(new HttpRangeResponse(status, contentRange, length, ETag, ContentEncoding, new MemoryStream(body)));
}
