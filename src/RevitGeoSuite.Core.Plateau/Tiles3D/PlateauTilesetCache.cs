using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace RevitGeoSuite.Core.Plateau.Tiles3D;

/// <summary>
/// Disk cache for downloaded PLATEAU 3D Tiles. Files are keyed by absolute URL hash so a
/// tileset.json and its .b3dm children land in the same per-dataset folder.
/// </summary>
public sealed class PlateauTilesetCache
{
    private const int LockStripeCount = 64;

    private readonly string root;
    private readonly string? legacyRoot;
    private static readonly object[] PathLocks = CreateLockStripes();

    public PlateauTilesetCache(string? rootOverride = null, string? legacyRootOverride = null)
    {
        if (string.IsNullOrWhiteSpace(rootOverride))
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            root = Path.Combine(localAppData, "KanizuRevit", "PlateauOnline");
            legacyRoot = string.IsNullOrWhiteSpace(legacyRootOverride)
                ? Path.Combine(localAppData, "RevitGeoSuite", "PlateauOnline")
                : legacyRootOverride!.Trim();
        }
        else
        {
            root = rootOverride!.Trim();
            legacyRoot = string.IsNullOrWhiteSpace(legacyRootOverride)
                ? null
                : legacyRootOverride!.Trim();
        }

        Directory.CreateDirectory(root);
    }

    public string GetDatasetFolder(string areaCode, string typeEn, string? lod, bool? texture)
    {
        string variant = $"{typeEn}-lod{lod ?? "0"}-{(texture == true ? "tex" : "notex")}";
        string folder = Path.Combine(root, areaCode, variant);
        Directory.CreateDirectory(folder);
        return folder;
    }

    public string GetFilePath(string datasetFolder, Uri url)
    {
        string hash = ComputeHash(url.AbsoluteUri);
        string extension = Path.GetExtension(url.AbsolutePath);
        if (string.IsNullOrEmpty(extension)) extension = ".bin";
        return Path.Combine(datasetFolder, hash + extension);
    }

    public bool TryGet(string datasetFolder, Uri url, out string path)
    {
        string currentPath = GetFilePath(datasetFolder, url);
        if (File.Exists(currentPath))
        {
            path = currentPath;
            return true;
        }

        if (TryResolveLegacyFilePath(datasetFolder, url, out string legacyPath) && File.Exists(legacyPath))
        {
            path = legacyPath;
            return true;
        }

        path = currentPath;
        return false;
    }

    public void Store(string path, byte[] bytes)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Cache path is required.", nameof(path));
        if (bytes is null) throw new ArgumentNullException(nameof(bytes));

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory!);
        }

        // Write to a sibling temp file first so concurrent readers or interrupted writes
        // never observe a truncated or partially written cache entry.
        string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool published = false;
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            lock (GetPathLock(path))
            {
#if NETFRAMEWORK
                if (!File.Exists(path))
                {
                    try
                    {
                        File.Move(tempPath, path);
                        published = true;
                        return;
                    }
                    catch (IOException) when (File.Exists(path))
                    {
                        // Another writer created the target concurrently; fall through to atomic replace.
                    }
                }

                File.Replace(tempPath, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                published = true;
#else
                File.Move(tempPath, path, overwrite: true);
                published = true;
#endif
            }
        }
        finally
        {
            if (!published)
            {
                TryDeleteQuietly(tempPath);
            }
        }
    }

    internal bool TryRead(string datasetFolder, Uri url, out byte[]? bytes)
    {
        string currentPath = GetFilePath(datasetFolder, url);
        if (TryReadFile(currentPath, out bytes, out bool missing))
        {
            return true;
        }

        // A present but unreadable tile must be fetched again. An older copy
        // could otherwise authorize a refresh with obsolete geometry.
        return missing
            && TryResolveLegacyFilePath(datasetFolder, url, out string legacyPath)
            && TryReadFile(legacyPath, out bytes, out _);
    }

    private static bool TryReadFile(string path, out byte[]? bytes, out bool missing)
    {
        missing = false;
        lock (GetPathLock(path))
        {
            try
            {
                // An oversized entry cannot be a tile this importer would accept; fetch it again.
                if (new FileInfo(path).Length > Tiles3DLimits.MaxTileBytes)
                {
                    bytes = null;
                    return false;
                }

                bytes = File.ReadAllBytes(path);
                return true;
            }
            catch (IOException error)
            {
                missing = error is FileNotFoundException or DirectoryNotFoundException;
                bytes = null;
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                bytes = null;
                return false;
            }
        }
    }

    private static object GetPathLock(string path)
    {
        string fullPath = Path.GetFullPath(path);
        int hash = StringComparer.OrdinalIgnoreCase.GetHashCode(fullPath) & 0x7FFFFFFF;
        return PathLocks[hash % PathLocks.Length];
    }

    private static object[] CreateLockStripes()
    {
        object[] stripes = new object[LockStripeCount];
        for (int i = 0; i < stripes.Length; i++)
        {
            stripes[i] = new object();
        }

        return stripes;
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of unpublished temp file.
        }
    }

    private bool TryResolveLegacyFilePath(string datasetFolder, Uri url, out string legacyPath)
    {
        legacyPath = string.Empty;
        if (string.IsNullOrWhiteSpace(legacyRoot))
        {
            return false;
        }

        string normalizedRoot = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string normalizedFolder = Path.GetFullPath(datasetFolder);
        if (!normalizedFolder.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string relativeFolder = normalizedFolder.Substring(normalizedRoot.Length);
        string legacyDatasetFolder = Path.Combine(legacyRoot!, relativeFolder);
        legacyPath = GetFilePath(legacyDatasetFolder, url);
        return true;
    }

    private static string ComputeHash(string text)
    {
        using SHA1 sha = SHA1.Create();
        byte[] hashBytes = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
        StringBuilder sb = new StringBuilder(hashBytes.Length * 2);
        foreach (byte b in hashBytes) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }
}
