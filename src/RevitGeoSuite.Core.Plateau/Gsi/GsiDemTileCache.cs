using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace RevitGeoSuite.Core.Plateau.Gsi;

/// <summary>
/// Disposable GSI tile files in the Kanizu cache, in the format of Kanizu's <c>TileStore</c>:
/// <c>&lt;root&gt;/gsi-dem5a/&lt;z&gt;/&lt;x&gt;/&lt;y&gt;.txt</c> holds the tile text exactly as served, and a 0-byte file
/// records that GSI answered 404. A file younger than 30 days is fresh. Writes go through a
/// <c>&lt;y&gt;.txt.&lt;pid&gt;-&lt;n&gt;.part</c> file renamed into place. Only canonical tile paths for the requested layer are pruned.
/// </summary>
public sealed class GsiDemTileCache
{
    public static readonly TimeSpan Fresh = TimeSpan.FromDays(30);

    /// <summary>The size each GSI DEM folder is pruned to, as in Kanizu's cache policy (512 MiB).</summary>
    public const long BudgetBytes = 512L << 20;

    private static long writes;

    public GsiDemTileCache(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("A cache root is required.", nameof(root));
        Root = Path.GetFullPath(root);
    }

    public string Root { get; }

    /// <summary>
    /// <c>KANIZU_CACHE_DIR</c> when set, else <c>%LOCALAPPDATA%\Kanizu\cache</c>: the root the Kanizu app uses on
    /// Windows. Null when neither is available, so nothing is cached.
    /// </summary>
    public static GsiDemTileCache? CreateDefault()
    {
        string? overridden = Environment.GetEnvironmentVariable("KANIZU_CACHE_DIR");
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            return new GsiDemTileCache(overridden!);
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData) ? null : new GsiDemTileCache(Path.Combine(localAppData, "Kanizu", "cache"));
    }

    public string PathFor(GsiDemLayer layer, int x, int y) => Path.Combine(
        Root,
        GsiDemLayers.CacheFolder(layer),
        GsiDemLayers.Zoom(layer).ToString(CultureInfo.InvariantCulture),
        x.ToString(CultureInfo.InvariantCulture),
        y.ToString(CultureInfo.InvariantCulture) + ".txt");

    /// <summary>
    /// The stored bytes and whether they are fresh, or null when there is no usable file. A file that can't be read
    /// or is larger than <see cref="GsiDemLayers.MaxTileBytes"/> counts as absent, so the next import fetches it again.
    /// </summary>
    public GsiDemCachedTile? TryRead(GsiDemLayer layer, int x, int y)
    {
        string path = PathFor(layer, x, y);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > GsiDemLayers.MaxTileBytes)
            {
                return null;
            }

            bool fresh = DateTime.UtcNow - info.LastWriteTimeUtc < Fresh;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > GsiDemLayers.MaxTileBytes)
            {
                return null;
            }

            byte[] bytes = new byte[stream.Length];
            int read = 0;
            while (read < bytes.Length)
            {
                int n = stream.Read(bytes, read, bytes.Length - read);
                if (n == 0)
                {
                    return null;
                }

                read += n;
            }

            return new GsiDemCachedTile(bytes, fresh);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>Writes a tile (or an empty 404 marker) atomically. Throws on failure; the caller decides if that matters.</summary>
    public void Write(GsiDemLayer layer, int x, int y, byte[] bytes)
    {
        if (bytes is null) throw new ArgumentNullException(nameof(bytes));

        string path = PathFor(layer, x, y);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        long attempt = Interlocked.Increment(ref writes);
        string partial = string.Format(CultureInfo.InvariantCulture, "{0}.{1}-{2}.part", path, CurrentProcessId(), attempt);
        try
        {
            File.WriteAllBytes(partial, bytes);
            if (File.Exists(path))
            {
                File.Replace(partial, path, null);
            }
            else
            {
                File.Move(partial, path);
            }
        }
        finally
        {
            TryDelete(partial);
        }
    }

    /// <summary>
    /// Deletes the oldest <c>.txt</c> tiles of one layer until it is at most <paramref name="budgetBytes"/>.
    /// Returns how many were removed. Failures are skipped: a later import tries again.
    /// </summary>
    public int Prune(GsiDemLayer layer, long budgetBytes = BudgetBytes)
    {
        List<FileInfo> files;
        long total;
        try
        {
            files = Tiles(layer).ToList();
            total = files.Sum(file => file.Length);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
        {
            return 0;
        }

        int removed = 0;
        foreach (FileInfo file in files.OrderBy(file => file.LastWriteTimeUtc))
        {
            if (total <= budgetBytes)
            {
                break;
            }

            try
            {
                long length = file.Length;
                file.Delete();
                total -= length;
                removed++;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
            }
        }

        return removed;
    }

    private IEnumerable<FileInfo> Tiles(GsiDemLayer layer)
    {
        int zoom = GsiDemLayers.Zoom(layer);
        bool IsIndex(string name) =>
            int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int index)
            && index >= 0 && index < (1 << zoom)
            && name == index.ToString(CultureInfo.InvariantCulture);

        var folder = new DirectoryInfo(Path.Combine(Root, GsiDemLayers.CacheFolder(layer)));
        var level = new DirectoryInfo(Path.Combine(folder.FullName, zoom.ToString(CultureInfo.InvariantCulture)));
        if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0
            || !level.Exists || (level.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            yield break;
        }

        foreach (DirectoryInfo column in level.EnumerateDirectories())
        {
            if (!IsIndex(column.Name) || (column.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            foreach (FileInfo file in column.EnumerateFiles("*.txt"))
            {
                if (file.Extension == ".txt" && IsIndex(Path.GetFileNameWithoutExtension(file.Name))
                    && (file.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    yield return file;
                }
            }
        }
    }

    private static int CurrentProcessId()
    {
        using Process process = Process.GetCurrentProcess();
        return process.Id;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>A cached tile's bytes. Empty bytes mean GSI answered 404 for it.</summary>
public sealed class GsiDemCachedTile
{
    public GsiDemCachedTile(byte[] bytes, bool fresh)
    {
        Bytes = bytes ?? throw new ArgumentNullException(nameof(bytes));
        IsFresh = fresh;
    }

    public byte[] Bytes { get; }

    public bool IsFresh { get; }

    public bool IsAbsenceMarker => Bytes.Length == 0;
}
