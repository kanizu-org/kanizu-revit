using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;

namespace RevitGeoSuite.Core.Plateau.Cache;

/// <summary>One extracted PLATEAU CityGML package found in the Kanizu desktop cache.</summary>
public sealed class KanizuPlateauCachedPackage
{
    public KanizuPlateauCachedPackage(string code, int year, string folderPath, int fileCount)
    {
        Code = code ?? throw new ArgumentNullException(nameof(code));
        Year = year;
        FolderPath = folderPath ?? throw new ArgumentNullException(nameof(folderPath));
        FileCount = fileCount;
    }

    /// <summary>Five-digit JIS X 0402 municipality code (leading zeroes preserved).</summary>
    public string Code { get; }

    /// <summary>Four-digit PLATEAU dataset year.</summary>
    public int Year { get; }

    /// <summary>Full path to <c>&lt;cache&gt;/plateau/&lt;code&gt;-&lt;year&gt;</c>.</summary>
    public string FolderPath { get; }

    /// <summary>Number of extracted, supported CityGML files found under <c>udx</c>.</summary>
    public int FileCount { get; }
}

/// <summary>Result of a read-only scan of the Kanizu desktop PLATEAU cache.</summary>
public sealed class KanizuPlateauCacheListing
{
    public KanizuPlateauCacheListing(IReadOnlyList<KanizuPlateauCachedPackage> packages, bool incomplete)
    {
        Packages = packages ?? throw new ArgumentNullException(nameof(packages));
        Incomplete = incomplete;
    }

    public IReadOnlyList<KanizuPlateauCachedPackage> Packages { get; }

    /// <summary>True when cache root resolution failed, I/O or permission errors occurred, a malformed tree was seen, or traversal bounds were hit.</summary>
    public bool Incomplete { get; }
}

/// <summary>Traversal limits keeping offline cache enumeration bounded even on malformed directory trees.</summary>
public sealed class KanizuPlateauCacheBounds
{
    public static KanizuPlateauCacheBounds Default { get; } = new KanizuPlateauCacheBounds();

    public KanizuPlateauCacheBounds(
        int maxTopLevelEntries = 2048,
        int maxPackages = 512,
        int maxDirectoriesPerPackage = 512,
        int maxFilesPerPackage = 20_000,
        int maxTotalEntries = 100_000,
        int maxDepth = 8)
    {
        if (maxTopLevelEntries <= 0) throw new ArgumentOutOfRangeException(nameof(maxTopLevelEntries));
        if (maxPackages <= 0) throw new ArgumentOutOfRangeException(nameof(maxPackages));
        if (maxDirectoriesPerPackage <= 0) throw new ArgumentOutOfRangeException(nameof(maxDirectoriesPerPackage));
        if (maxFilesPerPackage <= 0) throw new ArgumentOutOfRangeException(nameof(maxFilesPerPackage));
        if (maxTotalEntries <= 0) throw new ArgumentOutOfRangeException(nameof(maxTotalEntries));
        if (maxDepth <= 0) throw new ArgumentOutOfRangeException(nameof(maxDepth));

        MaxTopLevelEntries = maxTopLevelEntries;
        MaxPackages = maxPackages;
        MaxDirectoriesPerPackage = maxDirectoriesPerPackage;
        MaxFilesPerPackage = maxFilesPerPackage;
        MaxTotalEntries = maxTotalEntries;
        MaxDepth = maxDepth;
    }

    public int MaxTopLevelEntries { get; }

    public int MaxPackages { get; }

    public int MaxDirectoriesPerPackage { get; }

    public int MaxFilesPerPackage { get; }

    public int MaxTotalEntries { get; }

    public int MaxDepth { get; }
}

/// <summary>
/// Read-only inspection and path recognition for extracted PLATEAU CityGML packages in the Kanizu desktop cache
/// (<c>&lt;cache&gt;/plateau/&lt;5-digit code&gt;-&lt;4-digit year&gt;/udx/...</c>). Uses the same root convention as
/// <see cref="Gsi.GsiDemTileCache"/> (<c>KANIZU_CACHE_DIR</c>, else <c>%LOCALAPPDATA%\Kanizu\cache</c>), never writes
/// or expands archives, excludes <c>catalog</c> and symlinks/junctions, and bounds traversal work.
/// </summary>
public static class KanizuPlateauCache
{
    private const string CacheDirEnvVar = "KANIZU_CACHE_DIR";
    private const string PlateauSubdirectoryName = "plateau";
    private const string UdxSubdirectoryName = "udx";
    private const string CatalogSubdirectoryName = "catalog";

    /// <summary>
    /// Resolves the Kanizu cache root using <c>KANIZU_CACHE_DIR</c> when set, otherwise
    /// <c>%LOCALAPPDATA%\Kanizu\cache</c>. Returns <c>null</c> if unavailable or invalid.
    /// </summary>
    public static string? ResolveCacheRoot(
        Func<string, string?>? getEnvironmentVariable = null,
        Func<Environment.SpecialFolder, string>? getFolderPath = null)
    {
        Func<string, string?> readEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        string? overridden = readEnv(CacheDirEnvVar);
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            return TryNormalizeDirectoryPath(overridden);
        }

        Func<Environment.SpecialFolder, string> readFolder = getFolderPath ?? Environment.GetFolderPath;
        string localAppData = readFolder(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? null
            : TryNormalizeDirectoryPath(Path.Combine(localAppData, "Kanizu", "cache"));
    }

    /// <summary>
    /// Parses an immediate package directory name of the exact form <c>&lt;5 ASCII digits&gt;-&lt;4 ASCII digits&gt;</c>
    /// (mirroring Kanizu's <c>parse_plateau_package_dir_name</c>).
    /// </summary>
    public static bool TryParsePackageDirectoryName(string? name, out string code, out int year)
    {
        code = string.Empty;
        year = 0;
        if (string.IsNullOrEmpty(name) || name!.Length != 10 || name[5] != '-')
        {
            return false;
        }

        for (int i = 0; i < 10; i++)
        {
            if (i == 5)
            {
                continue;
            }

            char c = name[i];
            if (c < '0' || c > '9')
            {
                return false;
            }
        }

        code = name.Substring(0, 5);
        year = int.Parse(name.Substring(6, 4), CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>Matches the CityGML file extensions accepted by <c>PlateauFolderScanService</c>.</summary>
    public static bool IsSupportedCityGmlFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string extension = Path.GetExtension(path);
        return string.Equals(extension, ".gml", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".xml", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true when <paramref name="folderPath"/> is a Kanizu desktop cached PLATEAU package directory
    /// (<c>&lt;cache&gt;/plateau/&lt;5-digit code&gt;-&lt;4-digit year&gt;</c>) or any descendant of one (such as
    /// <c>udx</c> or a themed subfolder like <c>udx/bldg</c>). Unrelated folders outside the cache return false.
    /// </summary>
    public static bool IsCachedPackagePath(string? folderPath, string? cacheRoot)
    {
        string? normalizedFolder = TryNormalizeDirectoryPath(folderPath);
        string? normalizedRoot = TryNormalizeDirectoryPath(cacheRoot);
        if (normalizedFolder is null || normalizedRoot is null)
        {
            return false;
        }

        string? plateauRoot = TryNormalizeDirectoryPath(Path.Combine(normalizedRoot, PlateauSubdirectoryName));
        if (plateauRoot is null)
        {
            return false;
        }

        string plateauPrefix = EnsureTrailingDirectorySeparator(plateauRoot);
        if (!normalizedFolder.StartsWith(plateauPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string relative = normalizedFolder.Substring(plateauPrefix.Length);
        if (relative.Length == 0)
        {
            return false;
        }

        int sep = relative.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
        string firstSegment = sep >= 0 ? relative.Substring(0, sep) : relative;
        return TryParsePackageDirectoryName(firstSegment, out _, out _);
    }

    /// <summary>Lists extracted PLATEAU packages from the configured Kanizu desktop cache root.</summary>
    public static KanizuPlateauCacheListing ListPackages(
        Func<string, string?>? getEnvironmentVariable = null,
        Func<Environment.SpecialFolder, string>? getFolderPath = null,
        KanizuPlateauCacheBounds? bounds = null)
    {
        string? cacheRoot = ResolveCacheRoot(getEnvironmentVariable, getFolderPath);
        return ListPackagesFromRoot(cacheRoot, bounds);
    }

    /// <summary>
    /// Lists extracted PLATEAU packages under <c>&lt;cacheRoot&gt;/plateau/</c>, ordered by municipality code ascending
    /// then year descending. Read-only: never writes, creates directories, or expands archives.
    /// </summary>
    public static KanizuPlateauCacheListing ListPackagesFromRoot(
        string? cacheRoot,
        KanizuPlateauCacheBounds? bounds = null)
    {
        KanizuPlateauCacheBounds limits = bounds ?? KanizuPlateauCacheBounds.Default;
        string? normalizedRoot = TryNormalizeDirectoryPath(cacheRoot);
        if (normalizedRoot is null)
        {
            return new KanizuPlateauCacheListing(Array.Empty<KanizuPlateauCachedPackage>(), incomplete: true);
        }

        if (File.Exists(normalizedRoot))
        {
            return new KanizuPlateauCacheListing(Array.Empty<KanizuPlateauCachedPackage>(), incomplete: true);
        }

        string plateauDir = Path.Combine(normalizedRoot, PlateauSubdirectoryName);
        DirectoryInfo plateauInfo;
        try
        {
            plateauInfo = new DirectoryInfo(plateauDir);
            if (IsReparsePoint(plateauInfo))
            {
                return new KanizuPlateauCacheListing(Array.Empty<KanizuPlateauCachedPackage>(), incomplete: true);
            }
        }
        catch (Exception ex) when (IsFilesystemException(ex))
        {
            return new KanizuPlateauCacheListing(Array.Empty<KanizuPlateauCachedPackage>(), incomplete: true);
        }

        if (File.Exists(plateauDir))
        {
            return new KanizuPlateauCacheListing(Array.Empty<KanizuPlateauCachedPackage>(), incomplete: true);
        }

        if (!Directory.Exists(plateauDir))
        {
            return new KanizuPlateauCacheListing(Array.Empty<KanizuPlateauCachedPackage>(), incomplete: false);
        }

        bool incomplete = false;
        int totalEntries = 0;
        int topLevelCount = 0;
        List<CandidatePackage> candidates = new List<CandidatePackage>();

        foreach (FileSystemInfo entry in SafeEnumerateFileSystemInfos(plateauInfo, () => incomplete = true))
        {
            topLevelCount++;
            totalEntries++;
            if (topLevelCount > limits.MaxTopLevelEntries || totalEntries > limits.MaxTotalEntries)
            {
                incomplete = true;
                break;
            }

            if (TryCheckReparsePoint(entry, out bool isReparse))
            {
                if (isReparse)
                {
                    continue;
                }
            }
            else
            {
                incomplete = true;
                continue;
            }

            if (entry is not DirectoryInfo dir)
            {
                continue;
            }

            if (string.Equals(dir.Name, CatalogSubdirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!TryParsePackageDirectoryName(dir.Name, out string code, out int year))
            {
                continue;
            }

            candidates.Add(new CandidatePackage(code, year, dir));
        }

        candidates.Sort((a, b) =>
        {
            int byCode = string.Compare(a.Code, b.Code, StringComparison.Ordinal);
            if (byCode != 0)
            {
                return byCode;
            }

            int byYear = b.Year.CompareTo(a.Year);
            if (byYear != 0)
            {
                return byYear;
            }

            return string.Compare(a.Directory.Name, b.Directory.Name, StringComparison.Ordinal);
        });

        List<KanizuPlateauCachedPackage> packages = new List<KanizuPlateauCachedPackage>();
        foreach (CandidatePackage candidate in candidates)
        {
            if (totalEntries >= limits.MaxTotalEntries)
            {
                incomplete = true;
                break;
            }

            bool atPackageLimit = packages.Count >= limits.MaxPackages;
            DirectoryInfo? udxDir = TryFindUdxDirectory(candidate.Directory, limits, ref totalEntries, ref incomplete);
            if (udxDir is null)
            {
                continue;
            }

            int fileCount = CountSupportedCityGmlFiles(
                udxDir,
                limits,
                stopAfterFirstMatch: atPackageLimit,
                ref totalEntries,
                ref incomplete);

            if (fileCount <= 0)
            {
                continue;
            }

            if (atPackageLimit)
            {
                incomplete = true;
                break;
            }

            packages.Add(new KanizuPlateauCachedPackage(
                candidate.Code,
                candidate.Year,
                Path.GetFullPath(candidate.Directory.FullName),
                fileCount));
        }

        return new KanizuPlateauCacheListing(packages, incomplete);
    }

    private static DirectoryInfo? TryFindUdxDirectory(
        DirectoryInfo packageDir,
        KanizuPlateauCacheBounds limits,
        ref int totalEntries,
        ref bool incomplete)
    {
        DirectoryInfo? udxDir = null;
        int inspected = 0;
        bool enumFailed = false;

        foreach (FileSystemInfo entry in SafeEnumerateFileSystemInfos(packageDir, () => enumFailed = true))
        {
            inspected++;
            totalEntries++;
            if (inspected > limits.MaxFilesPerPackage || totalEntries > limits.MaxTotalEntries)
            {
                incomplete = true;
                break;
            }

            if (!string.Equals(entry.Name, UdxSubdirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!TryCheckReparsePoint(entry, out bool isReparse))
            {
                incomplete = true;
                continue;
            }

            if (isReparse)
            {
                // Exclude symlinked/junctioned udx directory without following it.
                continue;
            }

            if (entry is DirectoryInfo dir)
            {
                if (udxDir is null || string.Equals(dir.Name, UdxSubdirectoryName, StringComparison.Ordinal))
                {
                    udxDir = dir;
                }
            }
            else
            {
                // Malformed package tree: udx exists as a regular file instead of a directory.
                incomplete = true;
            }
        }

        if (enumFailed)
        {
            incomplete = true;
        }

        return udxDir;
    }

    private static int CountSupportedCityGmlFiles(
        DirectoryInfo udxRoot,
        KanizuPlateauCacheBounds limits,
        bool stopAfterFirstMatch,
        ref int totalEntries,
        ref bool incomplete)
    {
        int directoriesVisited = 0;
        int filesVisited = 0;
        int supportedCount = 0;

        Queue<(DirectoryInfo Directory, int Depth)> queue = new Queue<(DirectoryInfo, int)>();
        queue.Enqueue((udxRoot, 0));

        while (queue.Count > 0)
        {
            (DirectoryInfo current, int depth) = queue.Dequeue();
            directoriesVisited++;
            if (directoriesVisited > limits.MaxDirectoriesPerPackage)
            {
                incomplete = true;
                break;
            }

            bool enumFailed = false;
            List<DirectoryInfo> subdirs = new List<DirectoryInfo>();
            bool hitLimit = false;

            foreach (FileSystemInfo child in SafeEnumerateFileSystemInfos(current, () => enumFailed = true))
            {
                totalEntries++;
                if (totalEntries > limits.MaxTotalEntries)
                {
                    incomplete = true;
                    hitLimit = true;
                    break;
                }

                if (!TryCheckReparsePoint(child, out bool isReparse))
                {
                    incomplete = true;
                    continue;
                }

                if (isReparse)
                {
                    continue;
                }

                if (child is DirectoryInfo subDir)
                {
                    if (string.Equals(subDir.Name, CatalogSubdirectoryName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (depth + 1 > limits.MaxDepth)
                    {
                        incomplete = true;
                        continue;
                    }

                    subdirs.Add(subDir);
                }
                else if (child is FileInfo file)
                {
                    filesVisited++;
                    if (filesVisited > limits.MaxFilesPerPackage)
                    {
                        incomplete = true;
                        hitLimit = true;
                        break;
                    }

                    if (IsSupportedCityGmlFile(file.Name))
                    {
                        supportedCount++;
                        if (stopAfterFirstMatch)
                        {
                            return supportedCount;
                        }
                    }
                }
            }

            if (enumFailed)
            {
                incomplete = true;
            }

            if (hitLimit)
            {
                break;
            }

            subdirs.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.Ordinal));
            foreach (DirectoryInfo subDir in subdirs)
            {
                queue.Enqueue((subDir, depth + 1));
            }
        }

        return supportedCount;
    }

    private static IEnumerable<FileSystemInfo> SafeEnumerateFileSystemInfos(DirectoryInfo directory, Action onError)
    {
        IEnumerator<FileSystemInfo>? enumerator = null;
        try
        {
            enumerator = directory.EnumerateFileSystemInfos().GetEnumerator();
        }
        catch (Exception ex) when (IsFilesystemException(ex))
        {
            onError();
            yield break;
        }

        using (enumerator)
        {
            while (true)
            {
                FileSystemInfo current;
                try
                {
                    if (!enumerator.MoveNext())
                    {
                        yield break;
                    }

                    current = enumerator.Current;
                }
                catch (Exception ex) when (IsFilesystemException(ex))
                {
                    onError();
                    yield break;
                }

                yield return current;
            }
        }
    }

    private static bool TryCheckReparsePoint(FileSystemInfo info, out bool isReparsePoint)
    {
        try
        {
            isReparsePoint = IsReparsePoint(info);
            return true;
        }
        catch (Exception ex) when (IsFilesystemException(ex))
        {
            isReparsePoint = false;
            return false;
        }
    }

    private static bool IsReparsePoint(FileSystemInfo info)
    {
        FileAttributes attributes = info.Attributes;
        if (attributes != (FileAttributes)(-1) && (attributes & FileAttributes.ReparsePoint) != 0)
        {
            return true;
        }

#if NET6_0_OR_GREATER
        if (info.LinkTarget is not null)
        {
            return true;
        }
#endif
        return false;
    }

    private static bool IsFilesystemException(Exception ex)
        => ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException || ex is PathTooLongException;

    private static string? TryNormalizeDirectoryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            string full = Path.GetFullPath(path!.Trim());
            string root = Path.GetPathRoot(full) ?? string.Empty;
            while (full.Length > root.Length
                && (full[full.Length - 1] == Path.DirectorySeparatorChar
                    || full[full.Length - 1] == Path.AltDirectorySeparatorChar))
            {
                full = full.Substring(0, full.Length - 1);
            }

            return full;
        }
        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is SecurityException)
        {
            return null;
        }
    }

    private static string EnsureTrailingDirectorySeparator(string path)
    {
        if (path.Length == 0)
        {
            return path;
        }

        char last = path[path.Length - 1];
        return last == Path.DirectorySeparatorChar || last == Path.AltDirectorySeparatorChar
            ? path
            : path + Path.DirectorySeparatorChar;
    }

    private readonly struct CandidatePackage
    {
        public CandidatePackage(string code, int year, DirectoryInfo directory)
        {
            Code = code;
            Year = year;
            Directory = directory;
        }

        public string Code { get; }

        public int Year { get; }

        public DirectoryInfo Directory { get; }
    }
}
