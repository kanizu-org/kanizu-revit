using System;
using System.IO;

namespace RevitGeoSuite.FloorPlanExport.Core.Standards;

/// <summary>Why <see cref="KanizuStationLock.Run{T}"/> refused to run its work.</summary>
public enum KanizuStationLockRefusal
{
    /// <summary>Kanizu, or another Revit, holds the lock, or it could not be taken.</summary>
    Busy,

    /// <summary>A Kanizu transaction journal waits for Kanizu to finish it.</summary>
    Unrecovered,

    /// <summary>Something that is not an empty lock file in a plain folder is where the lock goes.</summary>
    NotALock,

    /// <summary>The station is not a full path to a folder that exists.</summary>
    InvalidStation,
}

/// <summary>The station lock was not taken, so the work did not run and nothing was written.</summary>
public sealed class KanizuStationLockException : InvalidOperationException
{
    public KanizuStationLockException(KanizuStationLockRefusal refusal, string message, Exception? inner = null)
        : base(message, inner)
    {
        Refusal = refusal;
    }

    public KanizuStationLockRefusal Refusal { get; }
}

/// <summary>
/// Kanizu's station lock, <c>&lt;station&gt;/.kanizu-transaction/station.lock</c>, taken from
/// RevitGeoSuite. Kanizu holds it for every write of the station's drift, link and keep files
/// (kanizu-core <c>working_copy/transaction.rs</c> and <c>replace.rs</c> <c>FileLock</c>): on
/// Windows an open handle with write access that shares read and write but not delete, on Unix
/// <c>flock(2)</c>. A handle opened here with <see cref="FileShare.None"/> excludes both: Windows
/// refuses either open while the other is held, and .NET takes <c>flock(LOCK_EX)</c> for it on Unix.
/// </summary>
/// <remarks>
/// Like Kanizu's own take, this never waits and never recovers: a busy lock, a journal a crashed
/// writer left, a lock file with contents or a link anywhere on the way refuses, and leaves what it
/// found as it is. On release the lock file, and then its folder if empty, go away as Kanizu's do.
/// </remarks>
public static class KanizuStationLock
{
    public const string Folder = ".kanizu-transaction";

    public const string LockName = "station.lock";

    public const string JournalName = "journal";

    /// <summary>As Kanizu retries when a writer finishing right then removes the folder or the file.</summary>
    private const int TakeAttempts = 16;

    /// <summary>
    /// Runs <paramref name="work"/> while holding <paramref name="station"/>'s lock, so no Kanizu
    /// transaction starts or runs meanwhile. Throws <see cref="KanizuStationLockException"/>, without
    /// running the work, when the lock cannot be taken at once or the station needs Kanizu's recovery.
    /// </summary>
    public static T Run<T>(string station, Func<T> work)
    {
        if (work is null) throw new ArgumentNullException(nameof(work));

        string folder = Path.Combine(StationFolder(station), Folder);
        using Held held = Held.Take(folder);
        string journal = Path.Combine(folder, JournalName);
        if (Attributes(journal, KanizuStationLockRefusal.Unrecovered) != null)
        {
            throw new KanizuStationLockException(
                KanizuStationLockRefusal.Unrecovered,
                $"Kanizu left unfinished work in this station ({journal}). Open the station in Kanizu to finish it, then answer again. Nothing was written.");
        }

        return work();
    }

    private static string StationFolder(string station)
    {
        string full;
        try
        {
            full = FullyQualified(station) ? Path.GetFullPath(station) : string.Empty;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            full = string.Empty;
        }

        if (full.Length == 0 || !Directory.Exists(full))
        {
            throw new KanizuStationLockException(
                KanizuStationLockRefusal.InvalidStation,
                $"The station folder '{station}' is not a full path to a folder that exists, so nothing was written.");
        }

        return full;
    }

    private static bool FullyQualified(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

#if NETFRAMEWORK
        // Path.IsPathFullyQualified is .NET Core only: C:\..., or \\server\... and \\?\....
        static bool Separator(char c) => c == '\\' || c == '/';
        return (path!.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && Separator(path[2])) ||
            (path!.Length >= 2 && Separator(path[0]) && Separator(path[1]));
#else
        return Path.IsPathFullyQualified(path);
#endif
    }

    private static bool IsWindows =>
#if NETFRAMEWORK
        true;
#else
        OperatingSystem.IsWindows();
#endif

    /// <summary>The attributes of <paramref name="path"/> itself, or null when nothing is there. Any other failure refuses.</summary>
    private static FileAttributes? Attributes(string path, KanizuStationLockRefusal refusal)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new KanizuStationLockException(refusal, $"Could not check {path}: {error.Message} Nothing was written.", error);
        }
    }

    private static KanizuStationLockException NotALock(string path) =>
        new(KanizuStationLockRefusal.NotALock, $"{path} is not Kanizu's station lock, so it was left as it is and nothing was written.");

    private sealed class Held : IDisposable
    {
        private readonly string _folder;
        private readonly string _path;
        private FileStream? _stream;

        private Held(string folder, string path, FileStream stream)
        {
            _folder = folder;
            _path = path;
            _stream = stream;
        }

        public static Held Take(string folder)
        {
            string path = Path.Combine(folder, LockName);
            for (int attempt = 0; attempt < TakeAttempts; attempt++)
            {
                if (!PlainFolder(folder))
                {
                    continue;
                }

                FileAttributes? existing = Attributes(path, KanizuStationLockRefusal.NotALock);
                if (existing is { } found && (found & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                {
                    throw NotALock(path);
                }

                FileStream stream;
                try
                {
                    stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
                {
                    // A writer finishing right now removed the folder.
                    continue;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    throw new KanizuStationLockException(
                        KanizuStationLockRefusal.Busy,
                        $"Kanizu is writing this station now, or its lock could not be taken ({error.Message}). Nothing was written; answer again once Kanizu has finished.",
                        error);
                }

                bool named, ours;
                try
                {
                    named = StillNamed(stream);
                    ours = named && Ours(stream, path);
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }

                if (!named)
                {
                    // Kanizu unlinked this file as it let go; the lock goes to the file now named there.
                    stream.Dispose();
                    continue;
                }

                if (!ours)
                {
                    stream.Dispose();
                    throw NotALock(path);
                }

                return new Held(folder, path, stream);
            }

            throw new KanizuStationLockException(
                KanizuStationLockRefusal.Busy,
                "Kanizu is writing this station now. Nothing was written; answer again once Kanizu has finished.");
        }

        /// <summary>Makes the lock folder when it is missing; false when it vanished meanwhile.</summary>
        private static bool PlainFolder(string folder)
        {
            if (Attributes(folder, KanizuStationLockRefusal.NotALock) == null)
            {
                try
                {
                    Directory.CreateDirectory(folder);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    throw new KanizuStationLockException(
                        KanizuStationLockRefusal.Busy,
                        $"The station lock could not be taken ({error.Message}). Nothing was written.",
                        error);
                }
            }

            FileAttributes? made = Attributes(folder, KanizuStationLockRefusal.NotALock);
            if (made is { } attributes && ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0))
            {
                throw NotALock(folder);
            }

            return made != null;
        }

        /// <summary>Whether the held file is what Kanizu's lock file always is: empty, at the path itself, not through a link.</summary>
        private static bool Ours(FileStream stream, string path)
        {
            if (stream.Length != 0)
            {
                return false;
            }

            FileAttributes? now = Attributes(path, KanizuStationLockRefusal.NotALock);
            return now is { } attributes && (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
        }

        /// <summary>
        /// Whether the path still names the held file. Kanizu unlinks its Unix lock file before it lets
        /// go, so a lock taken on the unlinked file guards nothing. Windows never lets the file go while
        /// it is open without delete sharing.
        /// </summary>
        private static bool StillNamed(FileStream stream)
        {
            if (IsWindows)
            {
                return true;
            }

#if NETFRAMEWORK
            return true;
#else
            if (!OperatingSystem.IsLinux())
            {
                throw new KanizuStationLockException(
                    KanizuStationLockRefusal.Busy,
                    "This system cannot confirm the station lock, so nothing was written.");
            }

            string? target = new FileInfo($"/proc/self/fd/{stream.SafeFileHandle.DangerousGetHandle().ToInt64()}").LinkTarget;
            return target != null && !target.EndsWith(" (deleted)", StringComparison.Ordinal);
#endif
        }

        /// <summary>
        /// As Kanizu's <c>FileLock</c> drop: on Unix the file is removed while still locked, so the next
        /// taker cannot lock a name about to vanish; on Windows the handle goes first, and the removal fails
        /// harmlessly when another taker has the file open. Then the folder goes if it is empty.
        /// </summary>
        public void Dispose()
        {
            FileStream? stream = _stream;
            _stream = null;
            if (stream is null)
            {
                return;
            }

            bool ours;
            try
            {
                ours = StillNamed(stream) && Ours(stream, _path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or KanizuStationLockException)
            {
                ours = false;
            }

            if (IsWindows)
            {
                stream.Dispose();
                if (ours)
                {
                    Quietly(() => File.Delete(_path));
                }
            }
            else
            {
                if (ours)
                {
                    Quietly(() => File.Delete(_path));
                }

                stream.Dispose();
            }

            Quietly(() => Directory.Delete(_folder, recursive: false));
        }

        private static void Quietly(Action action)
        {
            try
            {
                action();
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
