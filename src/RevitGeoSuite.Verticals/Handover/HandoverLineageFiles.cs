using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

// This file is compiled into RevitGeoSuite.Verticals and, linked, into RevitGeoSuite.CesiumHandoff, which
// references no other project. Its types are internal to each assembly, so both follow one layout and one
// lock protocol without a project reference between them.
namespace RevitGeoSuite.Verticals.Handover;

/// <summary>
/// Where a handover destination keeps its private lineage: a hidden <c>.kanizu-lineage</c> folder beside
/// the public output and outside every package payload, holding one record per model and the lock file.
/// </summary>
internal static class HandoverLineageLayout
{
    public const string FolderName = ".kanizu-lineage";

    private const string StoreName = "vertical-circulation-v2";

    private const string LockFileName = "publish.lock";

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>The store folder of the destination folder <paramref name="destinationDirectory"/>.</summary>
    public static string StoreDirectory(string destinationDirectory)
    {
        if (string.IsNullOrWhiteSpace(destinationDirectory))
        {
            throw new ArgumentException("A destination folder is required.", nameof(destinationDirectory));
        }

        return Path.Combine(Path.GetFullPath(destinationDirectory), FolderName, StoreName);
    }

    public static string LockPath(string storeDirectory) => Path.Combine(storeDirectory, LockFileName);

    /// <summary>The record of <paramref name="model"/>: a hash of the id, so any id is a safe file name.</summary>
    public static string RecordPath(string storeDirectory, string model)
    {
        using SHA256 sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(model ?? string.Empty));
        var name = new StringBuilder(32);
        for (int i = 0; i < 16; i++)
        {
            name.Append(hash[i].ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
        }

        return Path.Combine(storeDirectory, name + ".json");
    }

    /// <summary>Takes the destination's lock, and hides the store folder where the file system can.</summary>
    public static IDisposable Lock(string storeDirectory, CancellationToken cancellationToken, TimeSpan? wait)
    {
        HandoverDestinationLock held = HandoverDestinationLock.Acquire(LockPath(storeDirectory), cancellationToken, wait);
        try
        {
            string root = Path.GetDirectoryName(storeDirectory)!;
            FileAttributes attributes = File.GetAttributes(root);
            if ((attributes & FileAttributes.Hidden) == 0)
            {
                File.SetAttributes(root, attributes | FileAttributes.Hidden);
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is PlatformNotSupportedException)
        {
            // Hiding is cosmetic; the dot prefix already keeps the folder out of every scan.
        }

        return held;
    }

    /// <summary>
    /// Writes <paramref name="text"/> to a hidden temporary file beside <paramref name="filePath"/> and then
    /// swaps it into place, so a reader sees the old file or the whole new one and never a partial one.
    /// </summary>
    public static void WriteTextAtomically(string filePath, string text)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path is required.", nameof(filePath));
        }

        string fullPath = Path.GetFullPath(filePath);
        string directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException($"'{filePath}' has no directory.", nameof(filePath));
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            byte[] bytes = Utf8NoBom.GetBytes(text);
            using (FileStream stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(fullPath))
            {
                try
                {
                    File.Replace(temp, fullPath, destinationBackupFileName: null);
                }
                catch (Exception ex) when ((ex is IOException || ex is PlatformNotSupportedException) && File.Exists(temp))
                {
                    // Some network file systems refuse ReplaceFile. Removing first can leave no file for a
                    // moment, which reads as "no review data", but never a partly written one.
                    File.Delete(fullPath);
                    File.Move(temp, fullPath);
                }
            }
            else
            {
                File.Move(temp, fullPath);
            }
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }
}

/// <summary>
/// Serializes cooperating writers of one handover destination across threads, processes and machines.
/// The lock is an open handle on a lock file that shares nothing (<see cref="FileShare.None"/>): Windows
/// and SMB enforce that for every client, and .NET on Unix takes an exclusive <c>flock</c>. The operating
/// system (or the file server, when the session drops) releases it when the holder exits or dies, so a
/// left-over lock file never locks anyone out. The file itself is kept, empty, for the next writer.
/// </summary>
internal sealed class HandoverDestinationLock : IDisposable
{
    /// <summary>How long a writer waits for another one to finish publishing before giving up.</summary>
    public static readonly TimeSpan DefaultWait = TimeSpan.FromMinutes(10);

    private FileStream? _handle;

    private HandoverDestinationLock(string path, FileStream handle)
    {
        Path = path;
        _handle = handle;
    }

    /// <summary>Full path of the lock file.</summary>
    public string Path { get; }

    /// <summary>
    /// Waits until no other writer holds <paramref name="lockPath"/>, then holds it until disposed.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled while waiting.</exception>
    /// <exception cref="IOException">The destination cannot be reached, or another writer held the lock for all of <paramref name="wait"/>.</exception>
    public static HandoverDestinationLock Acquire(string lockPath, CancellationToken cancellationToken, TimeSpan? wait = null)
    {
        if (string.IsNullOrWhiteSpace(lockPath))
        {
            throw new ArgumentException("A lock path is required.", nameof(lockPath));
        }

        string fullPath = System.IO.Path.GetFullPath(lockPath);
        string directory = System.IO.Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException($"'{lockPath}' has no directory.", nameof(lockPath));
        TimeSpan limit = wait ?? DefaultWait;
        Stopwatch waited = Stopwatch.StartNew();
        int delayMs = 50;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException)
            {
                throw new IOException($"The destination is not available: the publication lock folder '{directory}' cannot be created ({ex.Message}).", ex);
            }

            IOException busy;
            try
            {
                var handle = new FileStream(fullPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.None);
                return new HandoverDestinationLock(fullPath, handle);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is DirectoryNotFoundException || ex is FileNotFoundException
                                       || ex is PathTooLongException || ex is NotSupportedException || ex is DriveNotFoundException)
            {
                throw new IOException($"The destination is not available: the publication lock '{fullPath}' cannot be opened ({ex.Message}).", ex);
            }
            catch (IOException ex)
            {
                // A sharing violation: another writer holds the lock (or the share hiccuped); wait and retry.
                busy = ex;
            }

            if (waited.Elapsed >= limit)
            {
                throw new IOException(
                    $"Another export is still publishing to this destination (lock '{fullPath}' held for over {limit.TotalMinutes:0.#} minutes: {busy.Message}). Try again when it has finished.",
                    busy);
            }

            if (cancellationToken.WaitHandle.WaitOne(delayMs))
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            delayMs = Math.Min(delayMs * 2, 1000);
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _handle, null)?.Dispose();
    }
}
