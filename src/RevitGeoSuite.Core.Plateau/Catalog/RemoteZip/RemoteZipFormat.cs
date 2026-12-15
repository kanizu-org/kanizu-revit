using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;

namespace RevitGeoSuite.Core.Plateau.Catalog.RemoteZip;

/// <summary>Why a ranged ZIP read stopped. Every kind leaves the destination unpublished.</summary>
public enum RemoteZipFailure
{
    /// <summary>The archive's own records are inconsistent or malformed.</summary>
    Corrupt,

    /// <summary>A feature this reader doesn't handle (multi-disk, encryption, a compression method other than stored or deflate).</summary>
    Unsupported,

    /// <summary>A response or member ended before the bytes it promised.</summary>
    Truncated,

    /// <summary>A member inflated to a size other than the directory states.</summary>
    SizeMismatch,

    /// <summary>A member's CRC-32 differs from the directory.</summary>
    CrcMismatch,

    /// <summary>The server returned a different representation than the one inspected.</summary>
    Changed,

    /// <summary>The server can't serve byte ranges of one fixed representation (no 206, or no strong ETag).</summary>
    RangesUnavailable,

    /// <summary>A size or count limit was reached before anything was allocated or written.</summary>
    LimitExceeded
}

public sealed class RemoteZipException : IOException
{
    public RemoteZipException(RemoteZipFailure failure, string message)
        : base(message)
    {
        Failure = failure;
    }

    public RemoteZipFailure Failure { get; }
}

/// <summary>Location and size of an archive's Central Directory.</summary>
public sealed class RemoteZipCentralDirectory
{
    public RemoteZipCentralDirectory(long offset, long size, long entries)
    {
        Offset = offset;
        Size = size;
        Entries = entries;
    }

    public long Offset { get; }
    public long Size { get; }
    public long Entries { get; }
}

/// <summary>Result of reading the archive tail: either the directory, or where the ZIP64 record lies before the tail.</summary>
internal sealed class RemoteZipEocd
{
    private RemoteZipEocd(RemoteZipCentralDirectory? directory, long zip64RecordOffset)
    {
        Directory = directory;
        Zip64RecordOffset = zip64RecordOffset;
    }

    public RemoteZipCentralDirectory? Directory { get; }

    /// <summary>When <see cref="Directory"/> is null: fetch <see cref="RemoteZipFormat.Zip64EocdMinSize"/> bytes here.</summary>
    public long Zip64RecordOffset { get; }

    public static RemoteZipEocd Found(RemoteZipCentralDirectory directory) => new RemoteZipEocd(directory, -1);

    public static RemoteZipEocd NeedZip64Record(long offset) => new RemoteZipEocd(null, offset);
}

/// <summary>One member listed in the Central Directory.</summary>
public sealed class RemoteZipEntry
{
    internal RemoteZipEntry(
        string name,
        byte[] rawName,
        long localHeaderOffset,
        long compressedSize,
        long uncompressedSize,
        uint crc32,
        ushort method,
        ushort flags,
        ushort centralExtraLength)
    {
        Name = name;
        RawName = rawName;
        LocalHeaderOffset = localHeaderOffset;
        CompressedSize = compressedSize;
        UncompressedSize = uncompressedSize;
        Crc32 = crc32;
        Method = method;
        Flags = flags;
        CentralExtraLength = centralExtraLength;
    }

    public string Name { get; }
    internal byte[] RawName { get; }
    public long LocalHeaderOffset { get; }
    public long CompressedSize { get; }
    public long UncompressedSize { get; }
    public uint Crc32 { get; }
    public ushort Method { get; }
    public ushort Flags { get; }
    internal ushort CentralExtraLength { get; }

    public bool IsDirectory => Name.EndsWith("/", StringComparison.Ordinal) || Name.EndsWith("\\", StringComparison.Ordinal);

    public bool IsEncrypted => (Flags & RemoteZipFormat.FlagEncrypted) != 0;

    public bool IsSupportedMethod => Method == RemoteZipFormat.MethodStored || Method == RemoteZipFormat.MethodDeflate;

    /// <summary>
    /// First byte range to fetch for this member: the fixed local header, its name, the compressed payload and an
    /// extra-field allowance, clamped to the Central Directory. End is exclusive.
    /// </summary>
    internal (long Start, long End) InitialRange(long centralDirectoryOffset)
    {
        long minimum = checked(RemoteZipFormat.LocalHeaderFixedSize + RawName.Length + CompressedSize);
        long minimumEnd = checked(LocalHeaderOffset + minimum);
        if (minimumEnd > centralDirectoryOffset)
        {
            throw new RemoteZipException(RemoteZipFailure.Corrupt, $"ZIP member '{Name}' extends past the central directory.");
        }

        long allowance = Math.Min(CentralExtraLength + RemoteZipFormat.Slack, RemoteZipFormat.MaxExtraLength);
        long end = Math.Min(LocalHeaderOffset + minimum + allowance, centralDirectoryOffset);
        return (LocalHeaderOffset, end);
    }

    /// <summary>Upper bound of bytes one member can need, with the largest possible local extra field.</summary>
    internal long MaxFetchBytes => RemoteZipFormat.LocalHeaderFixedSize + RawName.Length + RemoteZipFormat.MaxExtraLength + CompressedSize;
}

/// <summary>
/// Sans-IO reader for the ZIP records needed to extract single members through HTTP byte ranges: the End of
/// Central Directory (including ZIP64), the Central Directory entries, and verified member extraction. Follows
/// kanizu-core <c>reference/remote_zip.rs</c>.
/// </summary>
internal static class RemoteZipFormat
{
    /// <summary>Largest EOCD (22 + 65,535 comment bytes) plus the 20-byte ZIP64 locator before it.</summary>
    public const long TailWindow = 65_577;
    public const long Zip64EocdMinSize = 56;
    public const long LocalHeaderFixedSize = 30;
    public const long Slack = 1024;
    public const long MaxExtraLength = ushort.MaxValue;

    public const ushort MethodStored = 0;
    public const ushort MethodDeflate = 8;
    public const ushort FlagEncrypted = 0x0001;
    public const ushort FlagDataDescriptor = 0x0008;
    public const ushort FlagUtf8 = 0x0800;

    private const uint EocdSignature = 0x06054b50;
    private const uint Zip64LocatorSignature = 0x07064b50;
    private const uint Zip64EocdSignature = 0x06064b50;
    private const uint CentralSignature = 0x02014b50;
    private const uint LocalSignature = 0x04034b50;
    private const ushort Zip64ExtraId = 0x0001;
    private const ushort UnicodePathExtraId = 0x7075;
    private const int EocdMinSize = 22;
    private const int Zip64LocatorSize = 20;
    private const int CentralFixedSize = 46;

    /// <summary>Locates the Central Directory from <paramref name="tail"/>, the last bytes of an archive of <paramref name="totalSize"/> bytes.</summary>
    public static RemoteZipEocd ReadEocd(byte[] tail, long totalSize)
    {
        if (tail.Length > totalSize) throw Corrupt("the archive tail is longer than the archive.");
        if (tail.Length < EocdMinSize) throw Corrupt("the archive tail is shorter than the 22-byte end record.");

        long tailStart = totalSize - tail.Length;
        RemoteZipException? first = null;
        for (int pos = tail.Length - EocdMinSize; pos >= 0; pos--)
        {
            if (U32(tail, pos) != EocdSignature) continue;
            int commentLength = U16(tail, pos + 20);
            if (pos + EocdMinSize + commentLength != tail.Length) continue;
            try
            {
                return ParseEocdAt(tail, tailStart, pos);
            }
            catch (RemoteZipException ex)
            {
                first ??= ex;
            }
        }

        throw first ?? Corrupt("no valid end of central directory record was found.");
    }

    private static RemoteZipEocd ParseEocdAt(byte[] tail, long tailStart, int pos)
    {
        ushort disk = U16(tail, pos + 4);
        ushort directoryDisk = U16(tail, pos + 6);
        ushort entriesOnDisk = U16(tail, pos + 8);
        ushort entriesTotal = U16(tail, pos + 10);
        uint directorySize = U32(tail, pos + 12);
        uint directoryOffset = U32(tail, pos + 16);
        long eocdOffset = tailStart + pos;

        if (pos >= Zip64LocatorSize && U32(tail, pos - Zip64LocatorSize) == Zip64LocatorSignature)
        {
            int locator = pos - Zip64LocatorSize;
            uint zip64Disk = U32(tail, locator + 4);
            ulong zip64Offset = U64(tail, locator + 8);
            uint totalDisks = U32(tail, locator + 16);
            if (zip64Disk != 0 || totalDisks > 1) throw MultiDisk();
            long locatorOffset = eocdOffset - Zip64LocatorSize;
            if (zip64Offset > long.MaxValue - (ulong)Zip64EocdMinSize || (long)zip64Offset + Zip64EocdMinSize > locatorOffset)
            {
                throw new RemoteZipException(RemoteZipFailure.Corrupt, "Corrupt ZIP64 header: the ZIP64 end record overlaps or follows its locator.");
            }

            long recordOffset = (long)zip64Offset;
            if (recordOffset >= tailStart)
            {
                int relative = (int)(recordOffset - tailStart);
                byte[] record = new byte[Zip64EocdMinSize];
                Buffer.BlockCopy(tail, relative, record, 0, record.Length);
                return RemoteZipEocd.Found(ReadZip64Eocd(record, recordOffset));
            }

            return RemoteZipEocd.NeedZip64Record(recordOffset);
        }

        if (disk == ushort.MaxValue || directoryDisk == ushort.MaxValue || directorySize == uint.MaxValue || directoryOffset == uint.MaxValue)
        {
            throw new RemoteZipException(RemoteZipFailure.Corrupt, "Corrupt ZIP64 header: the end record has ZIP64 sentinels without a ZIP64 locator.");
        }

        if (disk != 0 || directoryDisk != 0 || entriesOnDisk != entriesTotal) throw MultiDisk();
        if ((long)directoryOffset + directorySize > eocdOffset) throw Corrupt("the central directory runs past the end record.");
        return RemoteZipEocd.Found(new RemoteZipCentralDirectory(directoryOffset, directorySize, entriesTotal));
    }

    /// <summary>Parses the 56-byte fixed part of a ZIP64 end record fetched from <paramref name="recordOffset"/>.</summary>
    public static RemoteZipCentralDirectory ReadZip64Eocd(byte[] record, long recordOffset)
    {
        if (record.Length < Zip64EocdMinSize) throw Zip64("the ZIP64 end record is shorter than 56 bytes.");
        if (U32(record, 0) != Zip64EocdSignature) throw Zip64("bad ZIP64 end record signature.");
        if (U64(record, 4) < 44) throw Zip64("the ZIP64 end record is smaller than 44 bytes.");
        uint disk = U32(record, 16);
        uint directoryDisk = U32(record, 20);
        ulong entriesOnDisk = U64(record, 24);
        ulong entriesTotal = U64(record, 32);
        ulong directorySize = U64(record, 40);
        ulong directoryOffset = U64(record, 48);
        if (disk != 0 || directoryDisk != 0 || entriesOnDisk != entriesTotal) throw MultiDisk();
        if (directoryOffset > long.MaxValue || directorySize > long.MaxValue || entriesTotal > long.MaxValue
            || directoryOffset + directorySize < directoryOffset
            || (long)(directoryOffset + directorySize) > recordOffset)
        {
            throw Zip64("the central directory runs past the ZIP64 end record.");
        }

        return new RemoteZipCentralDirectory((long)directoryOffset, (long)directorySize, (long)entriesTotal);
    }

    /// <summary>Parses every Central Directory entry and checks the count against the end record.</summary>
    public static IReadOnlyList<RemoteZipEntry> ReadEntries(byte[] directory, long expectedEntries)
    {
        // Each entry has a 46-byte fixed header, so the buffer bounds the count before anything is allocated per entry.
        if (expectedEntries < 0 || expectedEntries > directory.Length / CentralFixedSize)
        {
            throw Corrupt($"the end record lists {expectedEntries} entries, more than a {directory.Length}-byte central directory can hold.");
        }

        List<RemoteZipEntry> entries = new List<RemoteZipEntry>((int)expectedEntries);
        int pos = 0;
        while (pos < directory.Length)
        {
            if (directory.Length - pos < CentralFixedSize) throw Corrupt("truncated central directory header.");
            if (U32(directory, pos) != CentralSignature) throw Corrupt("bad central directory header signature.");
            ushort flags = U16(directory, pos + 8);
            ushort method = U16(directory, pos + 10);
            uint crc = U32(directory, pos + 16);
            uint compressed32 = U32(directory, pos + 20);
            uint uncompressed32 = U32(directory, pos + 24);
            int nameLength = U16(directory, pos + 28);
            ushort extraLength = U16(directory, pos + 30);
            int commentLength = U16(directory, pos + 32);
            ushort diskStart16 = U16(directory, pos + 34);
            uint offset32 = U32(directory, pos + 42);

            int nameStart = pos + CentralFixedSize;
            long next = (long)nameStart + nameLength + extraLength + commentLength;
            if (next > directory.Length) throw Corrupt("a central directory entry runs past the directory.");

            byte[] rawName = new byte[nameLength];
            Buffer.BlockCopy(directory, nameStart, rawName, 0, nameLength);
            byte[] extra = new byte[extraLength];
            Buffer.BlockCopy(directory, nameStart + nameLength, extra, 0, extraLength);

            ResolveZip64Extra(extra, uncompressed32, compressed32, offset32, diskStart16,
                out long uncompressed, out long compressed, out long localOffset, out uint diskStart);
            if (diskStart != 0) throw MultiDisk();

            entries.Add(new RemoteZipEntry(DecodeName(rawName, flags, extra), rawName, localOffset, compressed, uncompressed, crc, method, flags, extraLength));
            pos = (int)next;
        }

        if (entries.Count != expectedEntries)
        {
            throw Corrupt($"the central directory has {entries.Count} entries but the end record lists {expectedEntries}.");
        }

        return entries;
    }

    private static void ResolveZip64Extra(
        byte[] extra,
        uint uncompressed32,
        uint compressed32,
        uint offset32,
        ushort diskStart16,
        out long uncompressed,
        out long compressed,
        out long offset,
        out uint diskStart)
    {
        bool needUncompressed = uncompressed32 == uint.MaxValue;
        bool needCompressed = compressed32 == uint.MaxValue;
        bool needOffset = offset32 == uint.MaxValue;
        bool needDisk = diskStart16 == ushort.MaxValue;
        uncompressed = uncompressed32;
        compressed = compressed32;
        offset = offset32;
        diskStart = diskStart16;
        if (!(needUncompressed || needCompressed || needOffset || needDisk)) return;

        byte[]? data = FindExtraField(extra, Zip64ExtraId);
        if (data is null) throw Corrupt("a ZIP64 sentinel has no 0x0001 extra field.");
        int at = 0;
        long ReadU64()
        {
            if (data.Length - at < 8) throw Corrupt("truncated ZIP64 extra field.");
            ulong value = U64(data, at);
            at += 8;
            if (value > long.MaxValue) throw Corrupt("a ZIP64 size or offset is out of range.");
            return (long)value;
        }

        if (needUncompressed) uncompressed = ReadU64();
        if (needCompressed) compressed = ReadU64();
        if (needOffset) offset = ReadU64();
        if (needDisk)
        {
            if (data.Length - at < 4) throw Corrupt("truncated ZIP64 disk number.");
            diskStart = U32(data, at);
        }
    }

    private static byte[]? FindExtraField(byte[] extra, ushort id)
    {
        int pos = 0;
        while (extra.Length - pos >= 4)
        {
            ushort fieldId = U16(extra, pos);
            int length = U16(extra, pos + 2);
            int start = pos + 4;
            if (start + length > extra.Length) return null;
            if (fieldId == id)
            {
                byte[] data = new byte[length];
                Buffer.BlockCopy(extra, start, data, 0, length);
                return data;
            }

            pos = start + length;
        }

        return null;
    }

    private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Unicode path extra (when its CRC matches the raw name), else UTF-8. A name that isn't valid UTF-8 keeps
    /// replacement characters, which never match a supported member pattern, so it is never selected.
    /// </summary>
    internal static string DecodeName(byte[] raw, ushort flags, byte[] extra)
    {
        byte[]? unicodePath = FindExtraField(extra, UnicodePathExtraId);
        if (unicodePath is not null && unicodePath.Length >= 5 && unicodePath[0] == 1 && U32(unicodePath, 1) == Crc32.Compute(raw))
        {
            try
            {
                return StrictUtf8.GetString(unicodePath, 5, unicodePath.Length - 5);
            }
            catch (DecoderFallbackException)
            {
            }
        }

        try
        {
            return StrictUtf8.GetString(raw);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.UTF8.GetString(raw);
        }
    }

    /// <summary>
    /// Verifies the member's local record in <paramref name="raw"/> (the bytes from its local header on, at least
    /// <paramref name="rawLength"/> long) against the directory entry, then writes the stored or inflated payload to
    /// <paramref name="output"/> and checks its size and CRC-32.
    /// </summary>
    public static void ExtractMember(Stream raw, long rawLength, RemoteZipEntry entry, Stream output, CancellationToken cancellationToken)
    {
        if (entry.IsEncrypted) throw new RemoteZipException(RemoteZipFailure.Unsupported, $"ZIP member '{entry.Name}' is encrypted.");
        if (!entry.IsSupportedMethod) throw new RemoteZipException(RemoteZipFailure.Unsupported, $"ZIP member '{entry.Name}' uses unsupported compression method {entry.Method}.");

        long dataOffset = LocalDataOffset(raw, rawLength, entry);
        long needed = dataOffset + entry.CompressedSize;
        if (rawLength < needed)
        {
            throw new RemoteZipException(RemoteZipFailure.Truncated, $"ZIP member '{entry.Name}' is truncated: expected {needed} bytes, got {rawLength}.");
        }

        raw.Position = dataOffset;
        using BoundedReadStream compressed = new BoundedReadStream(raw, entry.CompressedSize);
        Crc32 crc = new Crc32();
        long written = 0;
        byte[] buffer = new byte[81920];
        Stream source = entry.Method == MethodDeflate
            ? new DeflateStream(compressed, CompressionMode.Decompress, leaveOpen: true)
            : compressed;
        try
        {
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                written += read;
                if (written > entry.UncompressedSize)
                {
                    throw new RemoteZipException(RemoteZipFailure.SizeMismatch,
                        $"ZIP member '{entry.Name}' inflates past its stated {entry.UncompressedSize} bytes.");
                }

                crc.Append(buffer, 0, read);
                output.Write(buffer, 0, read);
            }
        }
        catch (InvalidDataException ex)
        {
            throw new RemoteZipException(RemoteZipFailure.Corrupt, $"ZIP member '{entry.Name}' has a broken deflate stream: {ex.Message}");
        }
        finally
        {
            if (!ReferenceEquals(source, compressed)) source.Dispose();
        }

        if (written != entry.UncompressedSize)
        {
            throw new RemoteZipException(RemoteZipFailure.SizeMismatch,
                $"ZIP member '{entry.Name}' has {written} bytes, but the directory states {entry.UncompressedSize}.");
        }

        if (crc.Value != entry.Crc32)
        {
            throw new RemoteZipException(RemoteZipFailure.CrcMismatch,
                $"ZIP member '{entry.Name}' failed its CRC-32 check (expected 0x{entry.Crc32:x8}, got 0x{crc.Value:x8}).");
        }
    }

    /// <summary>Checks the local header against the directory entry and returns where the payload starts.</summary>
    internal static long LocalDataOffset(Stream raw, long rawLength, RemoteZipEntry entry)
    {
        if (rawLength < LocalHeaderFixedSize)
        {
            throw new RemoteZipException(RemoteZipFailure.Truncated, $"ZIP member '{entry.Name}' is truncated before its local header ends.");
        }

        byte[] header = new byte[LocalHeaderFixedSize];
        raw.Position = 0;
        ReadExactly(raw, header);
        if (U32(header, 0) != LocalSignature) throw LocalCorrupt(entry, "bad local file header signature.");
        ushort localFlags = U16(header, 6);
        if ((localFlags & FlagEncrypted) != 0) throw new RemoteZipException(RemoteZipFailure.Unsupported, $"ZIP member '{entry.Name}' is encrypted.");
        ushort localMethod = U16(header, 8);
        if (localMethod != entry.Method) throw LocalCorrupt(entry, $"local compression method {localMethod} differs from the directory's {entry.Method}.");
        if ((localFlags & FlagDataDescriptor) == 0)
        {
            uint localCrc = U32(header, 14);
            uint localCompressed = U32(header, 18);
            uint localUncompressed = U32(header, 22);
            if (localCrc != entry.Crc32) throw LocalCorrupt(entry, "local CRC-32 differs from the directory.");
            if (localCompressed != uint.MaxValue && localCompressed != entry.CompressedSize) throw LocalCorrupt(entry, "local compressed size differs from the directory.");
            if (localUncompressed != uint.MaxValue && localUncompressed != entry.UncompressedSize) throw LocalCorrupt(entry, "local size differs from the directory.");
        }

        int nameLength = U16(header, 26);
        int extraLength = U16(header, 28);
        long headerEnd = LocalHeaderFixedSize + nameLength;
        if (rawLength < headerEnd)
        {
            throw new RemoteZipException(RemoteZipFailure.Truncated, $"ZIP member '{entry.Name}' is truncated inside its local name.");
        }

        byte[] name = new byte[nameLength];
        ReadExactly(raw, name);
        if (!SameBytes(name, entry.RawName))
        {
            throw new RemoteZipException(RemoteZipFailure.Corrupt,
                $"ZIP local header name '{DecodeName(name, localFlags, Array.Empty<byte>())}' does not match '{entry.Name}'.");
        }

        return headerEnd + extraLength;
    }

    /// <summary>Total bytes the member's local record occupies, once its fixed header is known.</summary>
    internal static long LocalRecordLength(byte[] fixedHeader, RemoteZipEntry entry)
    {
        if (U32(fixedHeader, 0) != LocalSignature) throw LocalCorrupt(entry, "bad local file header signature.");
        return LocalHeaderFixedSize + U16(fixedHeader, 26) + U16(fixedHeader, 28) + entry.CompressedSize;
    }

    private static void ReadExactly(Stream stream, byte[] buffer)
    {
        int filled = 0;
        while (filled < buffer.Length)
        {
            int read = stream.Read(buffer, filled, buffer.Length - filled);
            if (read <= 0) throw new RemoteZipException(RemoteZipFailure.Truncated, "The ZIP data ended early.");
            filled += read;
        }
    }

    private static bool SameBytes(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return false;
        }

        return true;
    }

    private static RemoteZipException Corrupt(string why) => new RemoteZipException(RemoteZipFailure.Corrupt, "Corrupt ZIP directory: " + why);

    private static RemoteZipException Zip64(string why) => new RemoteZipException(RemoteZipFailure.Corrupt, "Corrupt ZIP64 header: " + why);

    private static RemoteZipException MultiDisk() => new RemoteZipException(RemoteZipFailure.Unsupported, "Multi-disk ZIP archives are not supported.");

    private static RemoteZipException LocalCorrupt(RemoteZipEntry entry, string why)
        => new RemoteZipException(RemoteZipFailure.Corrupt, $"Corrupt ZIP local header for '{entry.Name}': {why}");

    internal static ushort U16(byte[] b, int at) => (ushort)(b[at] | (b[at + 1] << 8));

    internal static uint U32(byte[] b, int at) => (uint)(b[at] | (b[at + 1] << 8) | (b[at + 2] << 16) | (b[at + 3] << 24));

    internal static ulong U64(byte[] b, int at) => U32(b, at) | ((ulong)U32(b, at + 4) << 32);

    /// <summary>Read-only view of the next <c>length</c> bytes of a stream; never reads past them.</summary>
    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream inner;
        private long remaining;

        public BoundedReadStream(Stream inner, long length)
        {
            this.inner = inner;
            remaining = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (remaining <= 0) return 0;
            int read = inner.Read(buffer, offset, (int)Math.Min(count, remaining));
            remaining -= read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>CRC-32 (IEEE 802.3, the ZIP polynomial).</summary>
internal sealed class Crc32
{
    private static readonly uint[] Table = BuildTable();
    private uint state = 0xFFFFFFFFu;

    public uint Value => state ^ 0xFFFFFFFFu;

    public void Append(byte[] buffer, int offset, int count)
    {
        uint crc = state;
        for (int i = offset; i < offset + count; i++)
        {
            crc = Table[(crc ^ buffer[i]) & 0xFF] ^ (crc >> 8);
        }

        state = crc;
    }

    public static uint Compute(byte[] data)
    {
        Crc32 crc = new Crc32();
        crc.Append(data, 0, data.Length);
        return crc.Value;
    }

    private static uint[] BuildTable()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }
}
