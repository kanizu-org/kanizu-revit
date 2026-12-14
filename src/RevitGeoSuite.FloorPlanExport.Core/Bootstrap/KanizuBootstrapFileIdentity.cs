using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>
/// Filesystem identity of one file or directory: the volume plus the file index on Windows
/// (<c>GetFileInformationByHandle</c>), or the device plus the inode on Linux (<c>statx</c>).
/// Two paths name the same object exactly when their identities are equal.
/// </summary>
public readonly struct FileSystemObjectIdentity : IEquatable<FileSystemObjectIdentity>
{
    public FileSystemObjectIdentity(ulong volumeId, ulong fileId, ulong linkCount, bool isDirectory, bool isLink)
    {
        VolumeId = volumeId;
        FileId = fileId;
        LinkCount = linkCount;
        IsDirectory = isDirectory;
        IsLink = isLink;
    }

    public ulong VolumeId { get; }

    public ulong FileId { get; }

    /// <summary>Number of hard links (<c>nNumberOfLinks</c> / <c>st_nlink</c>).</summary>
    public ulong LinkCount { get; }

    public bool IsDirectory { get; }

    /// <summary>True for a symbolic link, junction, or any other reparse point.</summary>
    public bool IsLink { get; }

    public bool Equals(FileSystemObjectIdentity other) => VolumeId == other.VolumeId && FileId == other.FileId;

    public override bool Equals(object? obj) => obj is FileSystemObjectIdentity other && Equals(other);

    public override int GetHashCode() => unchecked(((int)VolumeId * 397) ^ FileId.GetHashCode());

    public override string ToString() => $"volume {VolumeId:X}, file {FileId:X}, links {LinkCount}";
}

/// <summary>
/// Reads filesystem identities without following a final symbolic link or reparse point, and restores or
/// deletes a file only through a handle whose identity was verified first (P0-1 / F1).
/// </summary>
public static class KanizuBootstrapFileIdentity
{
    /// <summary>
    /// Reads the identity of the entry at <paramref name="path"/> itself (a link is described, not followed).
    /// Returns false when nothing exists at the path. Throws when the identity cannot be read.
    /// </summary>
    public static bool TryGetNoFollow(string path, out FileSystemObjectIdentity identity)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path is required.", nameof(path));
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return Windows.TryGetNoFollow(path, out identity);
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return Linux.TryGetNoFollow(path, out identity);
        }

        throw new PlatformNotSupportedException("Filesystem identity checks are supported on Windows and Linux only.");
    }

    /// <summary>Reads the identity of the object an open handle refers to.</summary>
    public static FileSystemObjectIdentity FromHandle(SafeFileHandle handle)
    {
        if (handle is null || handle.IsInvalid)
        {
            throw new ArgumentException("A valid file handle is required.", nameof(handle));
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return Windows.FromHandle(handle, isLinkHint: false);
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return Linux.FromHandle(handle);
        }

        throw new PlatformNotSupportedException("Filesystem identity checks are supported on Windows and Linux only.");
    }

    /// <summary>
    /// Throws unless no existing segment of <paramref name="path"/> (the entry itself and every ancestor
    /// directory up to the root) is a symbolic link, junction, or other reparse point.
    /// </summary>
    public static void EnsureNoLinkedSegments(string path, string description)
    {
        string? probe = KanizuBootstrapDxfPathResolver.NormalizeLogicalPath(path);
        while (!string.IsNullOrEmpty(probe))
        {
            if (TryGetNoFollow(probe!, out FileSystemObjectIdentity identity) && identity.IsLink)
            {
                throw new InvalidOperationException(
                    $"{description} '{path}' traverses a symbolic link, junction, or reparse point at '{probe}'.");
            }

            string? parent = Path.GetDirectoryName(probe);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, probe, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            probe = parent;
        }
    }

    /// <summary>Returns the SHA-256 of a file's content, read without following a final link check (callers check identity first).</summary>
    public static string ComputeSha256(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ComputeSha256(stream);
    }

    /// <summary>Returns the SHA-256 of <paramref name="content"/> as upper-case hex, the format every fingerprint here uses.</summary>
    public static string ComputeSha256(byte[] content)
    {
        using SHA256 sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(content)).Replace("-", string.Empty);
    }

    /// <summary>
    /// Reads every byte of the file at <paramref name="path"/> through ONE open handle and returns those exact bytes,
    /// but only after verifying on that handle that it is <paramref name="expected"/> and a regular file with exactly one
    /// hard link, and (when <paramref name="expectedSha256"/> is given) that the bytes read hash to it. Callers use the
    /// returned bytes and never read the path again, so a file swapped after the check is never used.
    /// </summary>
    public static byte[] ReadVerified(string path, FileSystemObjectIdentity expected, string? expectedSha256)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        EnsureSameSingleLinkFile(path, expected, FromHandle(stream.SafeFileHandle));
        using MemoryStream buffer = new();
        stream.CopyTo(buffer);
        byte[] content = buffer.ToArray();
        if (expectedSha256 is not null)
        {
            EnsureFingerprint(path, expectedSha256, ComputeSha256(content));
        }

        return content;
    }

    /// <summary>
    /// Creates a new file at <paramref name="path"/> (failing if any entry already exists there), writes
    /// <paramref name="content"/>, and returns the identity of the file that handle created.
    /// </summary>
    public static FileSystemObjectIdentity WriteNew(string path, byte[] content)
    {
        using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(content, 0, content.Length);
        stream.Flush(flushToDisk: true);
        return FromHandle(stream.SafeFileHandle);
    }

    /// <summary>
    /// Overwrites the file at <paramref name="path"/> with <paramref name="content"/> only if the opened file is
    /// <paramref name="expected"/>, is a regular file with exactly one hard link, and still holds content whose
    /// SHA-256 is <paramref name="expectedSha256"/>. The checks run on the open handle, so a file substituted after
    /// an earlier path check (including one that reused a freed inode) is never written.
    /// </summary>
    public static void OverwriteVerified(string path, FileSystemObjectIdentity expected, string expectedSha256, byte[] content)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        EnsureSameSingleLinkFile(path, expected, FromHandle(stream.SafeFileHandle));
        EnsureFingerprint(path, expectedSha256, ComputeSha256(stream));
        stream.Position = 0;
        stream.SetLength(0);
        stream.Write(content, 0, content.Length);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Deletes the file at <paramref name="path"/> only if it is <paramref name="expected"/>, is a regular file with
    /// exactly one hard link, and its content SHA-256 is <paramref name="expectedSha256"/>. On Windows the delete goes
    /// through the verified handle, opened with no sharing so the file cannot be renamed or replaced in between.
    /// </summary>
    public static void DeleteVerified(string path, FileSystemObjectIdentity expected, string expectedSha256)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Windows.DeleteVerified(path, expected, expectedSha256);
            return;
        }

        using (FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            EnsureSameSingleLinkFile(path, expected, FromHandle(stream.SafeFileHandle));
            EnsureFingerprint(path, expectedSha256, ComputeSha256(stream));
        }

        if (!TryGetNoFollow(path, out FileSystemObjectIdentity current))
        {
            return;
        }

        EnsureSameSingleLinkFile(path, expected, current);
        File.Delete(path);
    }

    private static string ComputeSha256(Stream stream)
    {
        stream.Position = 0;
        using SHA256 sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty);
    }

    private static void EnsureFingerprint(string path, string expectedSha256, string actualSha256)
    {
        if (!string.Equals(expectedSha256, actualSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"'{path}' no longer holds the content this stage recorded (SHA-256 {expectedSha256}, found {actualSha256}); refusing to modify an unrelated file.");
        }
    }

    internal static void EnsureSameSingleLinkFile(string path, FileSystemObjectIdentity expected, FileSystemObjectIdentity actual)
    {
        if (actual.IsLink || actual.IsDirectory)
        {
            throw new InvalidOperationException($"'{path}' is no longer a regular file.");
        }

        if (!actual.Equals(expected))
        {
            throw new InvalidOperationException(
                $"'{path}' was substituted after staging (expected {expected}, found {actual}); refusing to modify an unrelated file.");
        }

        if (actual.LinkCount != 1)
        {
            throw new InvalidOperationException(
                $"'{path}' has {actual.LinkCount} hard links; refusing to modify a file that is shared with another path.");
        }
    }

    private static class Windows
    {
        private const uint FileReadAttributes = 0x00000080;
        private const uint GenericRead = 0x80000000;
        private const uint Delete = 0x00010000;
        private const uint FileShareAll = 0x00000007;
        private const uint OpenExisting = 3;
        private const uint FileFlagBackupSemantics = 0x02000000;
        private const uint FileFlagOpenReparsePoint = 0x00200000;
        private const uint FileAttributeDirectory = 0x00000010;
        private const uint FileAttributeReparsePoint = 0x00000400;
        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int FileDispositionInfoClass = 4;

        public static bool TryGetNoFollow(string path, out FileSystemObjectIdentity identity)
        {
            using SafeFileHandle handle = CreateFileW(
                path,
                FileReadAttributes,
                FileShareAll,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                if (error == ErrorFileNotFound || error == ErrorPathNotFound)
                {
                    identity = default;
                    return false;
                }

                throw new IOException($"Cannot open '{path}' to read its filesystem identity.", new Win32Exception(error));
            }

            identity = FromHandle(handle, isLinkHint: false);
            return true;
        }

        public static FileSystemObjectIdentity FromHandle(SafeFileHandle handle, bool isLinkHint)
        {
            if (!GetFileInformationByHandle(handle, out ByHandleFileInformation info))
            {
                throw new IOException("GetFileInformationByHandle failed.", new Win32Exception(Marshal.GetLastWin32Error()));
            }

            return new FileSystemObjectIdentity(
                info.VolumeSerialNumber,
                ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow,
                info.NumberOfLinks,
                (info.FileAttributes & FileAttributeDirectory) != 0,
                isLinkHint || (info.FileAttributes & FileAttributeReparsePoint) != 0);
        }

        public static void DeleteVerified(string path, FileSystemObjectIdentity expected, string expectedSha256)
        {
            SafeFileHandle handle = CreateFileW(
                path,
                GenericRead | Delete | FileReadAttributes,
                0,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                if (error == ErrorFileNotFound || error == ErrorPathNotFound)
                {
                    return;
                }

                throw new IOException($"Cannot open '{path}' for verified deletion.", new Win32Exception(error));
            }

            // The stream owns the handle; the disposition is set before the stream closes it, so the delete
            // applies to exactly the file whose identity and content were verified through this handle.
            using FileStream stream = new(handle, FileAccess.Read);
            EnsureSameSingleLinkFile(path, expected, FromHandle(handle, isLinkHint: false));
            EnsureFingerprint(path, expectedSha256, ComputeSha256(stream));
            FileDispositionInformation disposition = new() { DeleteFile = 1 };
            if (!SetFileInformationByHandle(handle, FileDispositionInfoClass, ref disposition, (uint)Marshal.SizeOf<FileDispositionInformation>()))
            {
                throw new IOException($"Cannot delete '{path}'.", new Win32Exception(Marshal.GetLastWin32Error()));
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            public uint FileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileDispositionInformation
        {
            public byte DeleteFile;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(
            SafeFileHandle hFile,
            int fileInformationClass,
            ref FileDispositionInformation lpFileInformation,
            uint dwBufferSize);
    }

    /// <summary>
    /// <c>statx</c> has one structure layout on every Linux architecture, unlike <c>struct stat</c>.
    /// </summary>
    private static class Linux
    {
        private const int AtFdCwd = -100;
        private const int AtSymlinkNoFollow = 0x100;
        private const int AtEmptyPath = 0x1000;
        private const uint StatxBasicStats = 0x7ff;
        private const int StatxBufferSize = 256;
        private const int ENOENT = 2;
        private const int ENOTDIR = 20;
        private const ushort SIfMt = 0xF000;
        private const ushort SIfLnk = 0xA000;
        private const ushort SIfDir = 0x4000;

        public static bool TryGetNoFollow(string path, out FileSystemObjectIdentity identity)
        {
            byte[] buffer = new byte[StatxBufferSize];
            if (statx(AtFdCwd, path, AtSymlinkNoFollow, StatxBasicStats, buffer) != 0)
            {
                int errno = Marshal.GetLastWin32Error();
                if (errno == ENOENT || errno == ENOTDIR)
                {
                    identity = default;
                    return false;
                }

                throw new IOException($"statx('{path}') failed with errno {errno}.");
            }

            identity = Parse(buffer);
            return true;
        }

        public static FileSystemObjectIdentity FromHandle(SafeFileHandle handle)
        {
            byte[] buffer = new byte[StatxBufferSize];
            int fd = handle.DangerousGetHandle().ToInt32();
            if (statx(fd, string.Empty, AtEmptyPath | AtSymlinkNoFollow, StatxBasicStats, buffer) != 0)
            {
                throw new IOException($"statx(fd {fd}) failed with errno {Marshal.GetLastWin32Error()}.");
            }

            return Parse(buffer);
        }

        private static FileSystemObjectIdentity Parse(byte[] b)
        {
            uint nlink = BitConverter.ToUInt32(b, 16);
            ushort mode = BitConverter.ToUInt16(b, 28);
            ulong ino = BitConverter.ToUInt64(b, 32);
            uint devMajor = BitConverter.ToUInt32(b, 136);
            uint devMinor = BitConverter.ToUInt32(b, 140);
            ushort type = (ushort)(mode & SIfMt);
            return new FileSystemObjectIdentity(
                ((ulong)devMajor << 32) | devMinor,
                ino,
                nlink,
                type == SIfDir,
                type == SIfLnk);
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, int flags, uint mask, byte[] statxbuf);
    }
}
