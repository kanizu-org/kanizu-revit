using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using RevitGeoSuite.Core.Plateau.Cache;
using Xunit;

namespace RevitGeoSuite.Core.Plateau.Tests.Cache;

public sealed class KanizuPlateauCacheTests : IDisposable
{
    private readonly string root = CreateTempDirectory();

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(root))
            {
                RestorePermissions(root);
                Directory.Delete(root, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of isolated synthetic test directory.
        }
    }

    [Fact]
    public void ResolveCacheRoot_PrefersKanizuCacheDir_ThenLocalApplicationData()
    {
        string custom = Path.Combine(root, "custom-cache");
        string localAppData = Path.Combine(root, "local-app-data");

        string? fromEnv = KanizuPlateauCache.ResolveCacheRoot(
            name => name == "KANIZU_CACHE_DIR" ? custom : null,
            _ => localAppData);
        Assert.Equal(Path.GetFullPath(custom), fromEnv);

        string? fromDefault = KanizuPlateauCache.ResolveCacheRoot(
            _ => "   ",
            folder => folder == Environment.SpecialFolder.LocalApplicationData ? localAppData : string.Empty);
        Assert.Equal(Path.GetFullPath(Path.Combine(localAppData, "Kanizu", "cache")), fromDefault);

        string? missing = KanizuPlateauCache.ResolveCacheRoot(_ => null, _ => string.Empty);
        Assert.Null(missing);

        // End-to-end ListPackages via injected LocalApplicationData/Kanizu/cache default convention.
        WriteFile(Path.Combine(localAppData, "Kanizu", "cache", "plateau", "13101-2023", "udx", "bldg", "53394536_bldg_6697_op.gml"), "<gml/>");
        KanizuPlateauCacheListing fromDefaultListing = KanizuPlateauCache.ListPackages(
            _ => null,
            folder => folder == Environment.SpecialFolder.LocalApplicationData ? localAppData : string.Empty);
        Assert.False(fromDefaultListing.Incomplete);
        KanizuPlateauCachedPackage pkg = Assert.Single(fromDefaultListing.Packages);
        Assert.Equal("13101", pkg.Code);
        Assert.Equal(2023, pkg.Year);
        Assert.Equal(1, pkg.FileCount);

        // KANIZU_CACHE_DIR overrides LocalApplicationData when listing.
        WriteFile(Path.Combine(custom, "plateau", "01100-2024", "udx", "bldg", "64414277_bldg_6697_op.gml"), "<gml/>");
        KanizuPlateauCacheListing fromOverrideListing = KanizuPlateauCache.ListPackages(
            name => name == "KANIZU_CACHE_DIR" ? custom : null,
            folder => folder == Environment.SpecialFolder.LocalApplicationData ? localAppData : string.Empty);
        Assert.False(fromOverrideListing.Incomplete);
        KanizuPlateauCachedPackage overridePkg = Assert.Single(fromOverrideListing.Packages);
        Assert.Equal("01100", overridePkg.Code);
        Assert.Equal(2024, overridePkg.Year);
    }

    [Fact]
    public void ListPackages_ReportsIncompleteWhenCacheRootUnavailableOrMalformed()
    {
        KanizuPlateauCacheListing missing = KanizuPlateauCache.ListPackages(_ => null, _ => string.Empty);
        Assert.Empty(missing.Packages);
        Assert.True(missing.Incomplete);

        KanizuPlateauCacheListing invalidOverride = KanizuPlateauCache.ListPackages(
            name => name == "KANIZU_CACHE_DIR" ? "bad\0cache" : null,
            _ => Path.Combine(root, "local-app-data"));
        Assert.Empty(invalidOverride.Packages);
        Assert.True(invalidOverride.Incomplete);
    }

    [Fact]
    public void ListPackagesFromRoot_MissingPlateauSubdirectory_ReturnsEmptyCompleteWithoutCreatingDirectories()
    {
        string cacheRoot = Path.Combine(root, "nonexistent-cache");

        KanizuPlateauCacheListing listing = KanizuPlateauCache.ListPackagesFromRoot(cacheRoot);

        Assert.Empty(listing.Packages);
        Assert.False(listing.Incomplete);
        Assert.False(Directory.Exists(cacheRoot));
    }

    [Fact]
    public void ListPackagesFromRoot_ListsExtractedCityGmlInDeterministicOrder_AndIgnoresBareZipAndNonPackages()
    {
        string cacheRoot = Path.Combine(root, "cache");
        string plateau = Path.Combine(cacheRoot, "plateau");

        // Valid extracted packages across multiple codes and years (including leading zero).
        WriteFile(Path.Combine(plateau, "13101-2023", "udx", "bldg", "53394536_bldg_6697_op.gml"), "<gml/>");
        WriteFile(Path.Combine(plateau, "13101-2023", "udx", "tran", "533945_tran_6697_op.xml"), "<xml/>");
        WriteFile(Path.Combine(plateau, "13101-2023", "udx", "bldg", "53394537_bldg_6697_op.gml.part"), "temp");
        WriteFile(Path.Combine(plateau, "13101-2023", "udx", "bldg", "notes.txt"), "ignore");
        WriteFile(Path.Combine(plateau, "13101-2023", "codelists", "Building_usage.xml"), "<codelist/>");
        WriteFile(Path.Combine(plateau, "13101-2023", "package.json"), "{}");

        WriteFile(Path.Combine(plateau, "13101-2024", "udx", "bldg", "53394536_bldg_6697_op.gml"), "<gml/>");
        WriteFile(Path.Combine(plateau, "13101-2024", "package.zip"), "not-expanded");

        WriteFile(Path.Combine(plateau, "01100-2022", "udx", "dem", "644142_dem_6697_op.gml"), "<gml/>");

        // Bare package.zip without extracted udx must NOT be listed or expanded.
        string bareZipDir = Path.Combine(plateau, "13102-2023");
        string bareZipPath = Path.Combine(bareZipDir, "package.zip");
        WriteFile(bareZipPath, "PK\x05\x06" + new string('\0', 18));
        WriteFile(Path.Combine(bareZipDir, "package.json"), "{}");
        WriteFile(Path.Combine(bareZipDir, "codelists", "Building_usage.xml"), "<codelist/>");

        // Excluded directories: catalog, muni, non-matching names, nested non-immediate packages, empty udx, top-level files.
        WriteFile(Path.Combine(plateau, "catalog", "13101.json"), "{}");
        WriteFile(Path.Combine(plateau, "catalog", "udx", "bldg", "53394536_bldg_6697_op.gml"), "<gml/>");
        WriteFile(Path.Combine(plateau, "muni", "356800_1397600.json"), "{}");
        WriteFile(Path.Combine(plateau, "nested", "13104-2023", "udx", "bldg", "53394536_bldg_6697_op.gml"), "<gml/>");
        WriteFile(Path.Combine(plateau, "13101-2023 (Chiyoda-ku)", "udx", "bldg", "53394536_bldg_6697_op.gml"), "<gml/>");
        WriteFile(Path.Combine(plateau, "1310-2023", "udx", "bldg", "53394536_bldg_6697_op.gml"), "<gml/>");
        WriteFile(Path.Combine(plateau, "13101-23", "udx", "bldg", "53394536_bldg_6697_op.gml"), "<gml/>");
        Directory.CreateDirectory(Path.Combine(plateau, "13103-2023", "udx", "bldg"));
        WriteFile(Path.Combine(plateau, "stray.gml"), "<gml/>");

        // Nested catalog inside udx must also be excluded.
        WriteFile(Path.Combine(plateau, "13101-2024", "udx", "catalog", "53394536_bldg_6697_op.gml"), "<gml/>");

        string[] beforeEntries = SnapshotTree(cacheRoot);

        KanizuPlateauCacheListing listing = KanizuPlateauCache.ListPackagesFromRoot(cacheRoot);

        Assert.False(listing.Incomplete);
        Assert.Equal(3, listing.Packages.Count);

        Assert.Equal("01100", listing.Packages[0].Code);
        Assert.Equal(2022, listing.Packages[0].Year);
        Assert.Equal(Path.GetFullPath(Path.Combine(plateau, "01100-2022")), listing.Packages[0].FolderPath);
        Assert.Equal(1, listing.Packages[0].FileCount);

        Assert.Equal("13101", listing.Packages[1].Code);
        Assert.Equal(2024, listing.Packages[1].Year);
        Assert.Equal(Path.GetFullPath(Path.Combine(plateau, "13101-2024")), listing.Packages[1].FolderPath);
        Assert.Equal(1, listing.Packages[1].FileCount);

        Assert.Equal("13101", listing.Packages[2].Code);
        Assert.Equal(2023, listing.Packages[2].Year);
        Assert.Equal(Path.GetFullPath(Path.Combine(plateau, "13101-2023")), listing.Packages[2].FolderPath);
        Assert.Equal(2, listing.Packages[2].FileCount);

        // Read-only: no files created, no zip expanded, no markers written.
        Assert.False(Directory.Exists(Path.Combine(bareZipDir, "udx")));
        Assert.Equal(beforeEntries, SnapshotTree(cacheRoot));
    }

    [Fact]
    public void ListPackagesFromRoot_ExcludesSymlinksAndLoops()
    {
#if NET6_0_OR_GREATER
        string cacheRoot = Path.Combine(root, "cache-symlinks");
        string plateau = Path.Combine(cacheRoot, "plateau");
        string outside = Path.Combine(root, "outside");
        WriteFile(Path.Combine(outside, "udx", "bldg", "53394536_bldg_6697_op.gml"), "<gml/>");
        WriteFile(Path.Combine(outside, "53394537_bldg_6697_op.gml"), "<gml/>");

        // Real package with one real file, one symlinked file, one symlinked theme dir, and one symlink loop.
        string realPkg = Path.Combine(plateau, "13101-2023");
        string realBldg = Path.Combine(realPkg, "udx", "bldg");
        WriteFile(Path.Combine(realBldg, "53394536_bldg_6697_op.gml"), "<gml/>");

        // Package whose udx is a symlink.
        string linkedUdxPkg = Path.Combine(plateau, "13102-2023");
        Directory.CreateDirectory(linkedUdxPkg);

        try
        {
            Directory.CreateSymbolicLink(Path.Combine(plateau, "13103-2023"), outside);
            Directory.CreateSymbolicLink(Path.Combine(linkedUdxPkg, "udx"), Path.Combine(outside, "udx"));
            Directory.CreateSymbolicLink(Path.Combine(realPkg, "udx", "linked-theme"), Path.Combine(outside, "udx", "bldg"));
            Directory.CreateSymbolicLink(Path.Combine(realBldg, "loop"), realBldg);
            File.CreateSymbolicLink(Path.Combine(realBldg, "53394537_bldg_6697_op.gml"), Path.Combine(outside, "53394537_bldg_6697_op.gml"));
            File.CreateSymbolicLink(Path.Combine(realBldg, "53394538_bldg_6697_op.gml"), Path.Combine(outside, "missing-target.gml"));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
        {
            // Skip symlink creation only on Windows environments without developer-mode symlink privileges.
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return;
            }

            throw;
        }

        KanizuPlateauCacheListing listing = KanizuPlateauCache.ListPackagesFromRoot(cacheRoot);

        Assert.False(listing.Incomplete);
        KanizuPlateauCachedPackage only = Assert.Single(listing.Packages);
        Assert.Equal("13101", only.Code);
        Assert.Equal(2023, only.Year);
        Assert.Equal(1, only.FileCount);

        // Symlinked plateau/ root itself is refused and reported incomplete.
        string linkedCacheRoot = Path.Combine(root, "cache-linked-plateau");
        Directory.CreateDirectory(linkedCacheRoot);
        Directory.CreateSymbolicLink(Path.Combine(linkedCacheRoot, "plateau"), plateau);

        KanizuPlateauCacheListing linkedRootListing = KanizuPlateauCache.ListPackagesFromRoot(linkedCacheRoot);
        Assert.Empty(linkedRootListing.Packages);
        Assert.True(linkedRootListing.Incomplete);
#endif
    }

    [Fact]
    public void ListPackagesFromRoot_MalformedTreesAndBounds_ReportIncompleteAndBoundWork()
    {
        // 1. plateau is a regular file instead of a directory.
        string filePlateauRoot = Path.Combine(root, "file-plateau");
        WriteFile(Path.Combine(filePlateauRoot, "plateau"), "not a dir");
        KanizuPlateauCacheListing filePlateau = KanizuPlateauCache.ListPackagesFromRoot(filePlateauRoot);
        Assert.Empty(filePlateau.Packages);
        Assert.True(filePlateau.Incomplete);

        // 2. One package has udx as a file while another package is valid.
        string mixedRoot = Path.Combine(root, "mixed");
        WriteFile(Path.Combine(mixedRoot, "plateau", "13101-2023", "udx"), "not a dir");
        WriteFile(Path.Combine(mixedRoot, "plateau", "13102-2023", "udx", "bldg", "53394536_bldg_6697_op.gml"), "<gml/>");
        KanizuPlateauCacheListing mixed = KanizuPlateauCache.ListPackagesFromRoot(mixedRoot);
        Assert.True(mixed.Incomplete);
        KanizuPlateauCachedPackage validPkg = Assert.Single(mixed.Packages);
        Assert.Equal("13102", validPkg.Code);

        // 3. Depth bound stops deep trees and sets incomplete = true.
        string deepRoot = Path.Combine(root, "deep");
        WriteFile(Path.Combine(deepRoot, "plateau", "13101-2023", "udx", "a", "b", "c", "53394536_bldg_6697_op.gml"), "<gml/>");
        KanizuPlateauCacheListing deep = KanizuPlateauCache.ListPackagesFromRoot(
            deepRoot,
            new KanizuPlateauCacheBounds(maxDepth: 2));
        Assert.Empty(deep.Packages);
        Assert.True(deep.Incomplete);

        // 4. Max files per package bound stops counting and sets incomplete = true.
        string manyFilesRoot = Path.Combine(root, "many-files");
        for (int i = 0; i < 5; i++)
        {
            WriteFile(Path.Combine(manyFilesRoot, "plateau", "13101-2023", "udx", "bldg", $"5339453{i}_bldg_6697_op.gml"), "<gml/>");
        }

        KanizuPlateauCacheListing boundedFiles = KanizuPlateauCache.ListPackagesFromRoot(
            manyFilesRoot,
            new KanizuPlateauCacheBounds(maxFilesPerPackage: 2));
        Assert.True(boundedFiles.Incomplete);
        KanizuPlateauCachedPackage partialPkg = Assert.Single(boundedFiles.Packages);
        Assert.True(partialPkg.FileCount <= 2);

        // 5. Max packages bound preserves deterministic ordering and sets incomplete = true.
        string manyPkgsRoot = Path.Combine(root, "many-pkgs");
        WriteFile(Path.Combine(manyPkgsRoot, "plateau", "13103-2023", "udx", "bldg", "53394536_bldg_6697_op.gml"), "<gml/>");
        WriteFile(Path.Combine(manyPkgsRoot, "plateau", "13101-2023", "udx", "bldg", "53394536_bldg_6697_op.gml"), "<gml/>");
        WriteFile(Path.Combine(manyPkgsRoot, "plateau", "13101-2024", "udx", "bldg", "53394536_bldg_6697_op.gml"), "<gml/>");

        KanizuPlateauCacheListing boundedPkgs = KanizuPlateauCache.ListPackagesFromRoot(
            manyPkgsRoot,
            new KanizuPlateauCacheBounds(maxPackages: 2));
        Assert.True(boundedPkgs.Incomplete);
        Assert.Equal(2, boundedPkgs.Packages.Count);
        Assert.Equal(("13101", 2024), (boundedPkgs.Packages[0].Code, boundedPkgs.Packages[0].Year));
        Assert.Equal(("13101", 2023), (boundedPkgs.Packages[1].Code, boundedPkgs.Packages[1].Year));

        // 5b. Top-level, directory-per-package, and total-entry bounds report incomplete cleanly.
        KanizuPlateauCacheListing boundedTop = KanizuPlateauCache.ListPackagesFromRoot(
            manyPkgsRoot,
            new KanizuPlateauCacheBounds(maxTopLevelEntries: 1));
        Assert.True(boundedTop.Incomplete);

        KanizuPlateauCacheListing boundedDirs = KanizuPlateauCache.ListPackagesFromRoot(
            manyFilesRoot,
            new KanizuPlateauCacheBounds(maxDirectoriesPerPackage: 1));
        Assert.True(boundedDirs.Incomplete);

        KanizuPlateauCacheListing boundedTotal = KanizuPlateauCache.ListPackagesFromRoot(
            manyFilesRoot,
            new KanizuPlateauCacheBounds(maxTotalEntries: 3));
        Assert.True(boundedTotal.Incomplete);

        // 6. Unreadable subdirectory under udx sets incomplete = true while keeping readable files.
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            string unreadableRoot = Path.Combine(root, "unreadable");
            WriteFile(Path.Combine(unreadableRoot, "plateau", "13101-2023", "udx", "bldg", "53394536_bldg_6697_op.gml"), "<gml/>");
            string lockedDir = Path.Combine(unreadableRoot, "plateau", "13101-2023", "udx", "tran");
            WriteFile(Path.Combine(lockedDir, "533945_tran_6697_op.gml"), "<gml/>");
            Chmod(lockedDir, "000");
            try
            {
                KanizuPlateauCacheListing unreadableListing = KanizuPlateauCache.ListPackagesFromRoot(unreadableRoot);
                Assert.True(unreadableListing.Incomplete);
                KanizuPlateauCachedPackage readable = Assert.Single(unreadableListing.Packages);
                Assert.Equal(1, readable.FileCount);
            }
            finally
            {
                Chmod(lockedDir, "700");
            }
        }
    }

    [Fact]
    public void IsCachedPackagePath_DistinguishesDesktopCachePackagesAndSubfoldersFromUnrelatedFolders()
    {
        string cacheRoot = Path.Combine(root, "cache");
        string pkg = Path.Combine(cacheRoot, "plateau", "13101-2023");

        Assert.True(KanizuPlateauCache.IsCachedPackagePath(pkg, cacheRoot));
        Assert.True(KanizuPlateauCache.IsCachedPackagePath(pkg + Path.DirectorySeparatorChar, cacheRoot));
        Assert.True(KanizuPlateauCache.IsCachedPackagePath(Path.Combine(pkg, "udx"), cacheRoot));
        Assert.True(KanizuPlateauCache.IsCachedPackagePath(Path.Combine(pkg, "udx", "bldg"), cacheRoot));
        Assert.True(KanizuPlateauCache.IsCachedPackagePath(Path.Combine(pkg, "udx", "dem", "nested"), cacheRoot));
        Assert.True(KanizuPlateauCache.IsCachedPackagePath(Path.Combine(cacheRoot, "plateau", "other", "..", "01100-2024", "udx"), cacheRoot));

        Assert.False(KanizuPlateauCache.IsCachedPackagePath(Path.Combine(cacheRoot, "plateau"), cacheRoot));
        Assert.False(KanizuPlateauCache.IsCachedPackagePath(Path.Combine(cacheRoot, "plateau", "catalog"), cacheRoot));
        Assert.False(KanizuPlateauCache.IsCachedPackagePath(Path.Combine(cacheRoot, "plateau-other", "13101-2023"), cacheRoot));
        Assert.False(KanizuPlateauCache.IsCachedPackagePath(Path.Combine(root, "other", "plateau", "13101-2023"), cacheRoot));
        Assert.False(KanizuPlateauCache.IsCachedPackagePath(Path.Combine(root, "13101-2023"), cacheRoot));
        Assert.False(KanizuPlateauCache.IsCachedPackagePath(pkg, null));
        Assert.False(KanizuPlateauCache.IsCachedPackagePath(pkg, "   "));
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "KanizuPlateauCacheTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string[] SnapshotTree(string dir)
    {
        return Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
    }

    private static void Chmod(string path, string mode)
    {
        using Process? proc = Process.Start(new ProcessStartInfo("chmod", $"{mode} \"{path}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        });
        proc?.WaitForExit();
    }

    private static void RestorePermissions(string dir)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            using Process? proc = Process.Start(new ProcessStartInfo("chmod", $"-R u+rwx \"{dir}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            proc?.WaitForExit();
        }
    }
}
