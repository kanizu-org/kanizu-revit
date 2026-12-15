using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Plateau.Cache;
using RevitGeoSuite.Core.Plateau.Catalog.RemoteZip;
using RevitGeoSuite.Core.Plateau.Dem;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>
/// Host-side offline reuse of Kanizu desktop CityGML cache folders: partial-package scan protections
/// (root, udx, themed subfolder, evicted folder) without writing markers, leaving unrelated local folders
/// unaffected, and the read-only <c>plateau.cachedPackages</c> handler running outside the model API thread.
/// </summary>
public sealed class PlateauKanizuCacheTests : IDisposable
{
    private readonly string root = PlateauP0CoverageAndGeometryTests.CreateTempDirectory("KanizuCache");

    public void Dispose() => PlateauP0CoverageAndGeometryTests.DeleteTempDirectory(root);

    [Fact]
    public void Scanning_a_kanizu_desktop_cache_package_enforces_partial_semantics_for_root_udx_and_theme_without_writing_markers()
    {
        string cacheRoot = Path.Combine(root, "kanizu-cache");
        string package = Path.Combine(cacheRoot, "plateau", "13101-2023");
        WriteSource(package);

        string[] targets =
        {
            package,
            package + Path.DirectorySeparatorChar,
            Path.Combine(package, "udx"),
            Path.Combine(package, "udx", "bldg"),
            Path.Combine(cacheRoot, "plateau", "other", "..", "13101-2023", "udx", "bldg")
        };

        foreach (string folder in targets)
        {
            PlateauFolderScanResult first = Scan(folder, cacheRoot);
            PlateauFolderScanResult cached = Scan(folder, cacheRoot);

            Assert.True(cached.IsFromCache, folder);
            foreach (PlateauFolderScanResult result in new[] { first, cached, first.ForFeatureTypes(new[] { PlateauFeatureType.Building }) })
            {
                Assert.True(result.IsPartialPackage, folder);
                Assert.Contains(result.CityModels, model => model.FileTileId == "53394536");
                Assert.Contains(result.WarningMessages, warning => warning.Contains("Kanizu desktop cache"));
            }
        }

        // Never writes marker files into cache or user data.
        Assert.Null(PlateauPartialPackage.FindMarker(package));
        Assert.Empty(Directory.EnumerateFiles(cacheRoot, PlateauPartialPackage.MarkerFileName, SearchOption.AllDirectories));

        // Session cache key separates full vs Kanizu desktop cache partial scans of the same folder.
        PlateauFolderScanResult fullFirst = Scan(package, Path.Combine(root, "different-cache"));
        Assert.False(fullFirst.IsPartialPackage);
        PlateauFolderScanResult partialAfter = Scan(package, cacheRoot);
        Assert.True(partialAfter.IsPartialPackage);
    }

    [Fact]
    public void An_import_from_kanizu_desktop_cache_never_removes_existing_geometry_or_creates_or_replaces_ground()
    {
        string cacheRoot = Path.Combine(root, "kanizu-cache");
        string package = Path.Combine(cacheRoot, "plateau", "13101-2023");
        WriteSource(package);

        PlateauFolderScanResult scan = Scan(package, cacheRoot);
        Assert.True(scan.IsPartialPackage);

        // Even without warnings, IsPartialPackage marks the context plan incomplete so replacement cannot retire anything.
        PlateauFolderScanResult quiet = new PlateauFolderScanResult
        {
            FolderPath = scan.FolderPath,
            SearchRootPath = scan.SearchRootPath,
            IsRecursivePackageScan = scan.IsRecursivePackageScan,
            SupportedFilePaths = scan.SupportedFilePaths,
            CityModels = scan.CityModels,
            IsPartialPackage = scan.IsPartialPackage
        };
        ContextImportPlan plan = new ContextGeometryBuilder()
            .BuildPlan(quiet, PlateauP0CoverageAndGeometryTests.BuildIdentityReferenceContext(), new[] { PlateauFeatureType.Building }, null);
        Assert.NotEmpty(plan.Shapes);
        Assert.True(plan.IncompleteScan);

        PlateauReplacementLedger ledger = new PlateauReplacementLedger(!plan.IncompleteScan);
        foreach (ContextShapePlan shape in plan.Shapes)
        {
            ledger.Plan(shape.TileId, shape.SourceFeatureId);
            ledger.Built(shape.TileId, shape.SourceFeatureId);
        }

        ContextShapePlan rebuilt = plan.Shapes.First();
        PlateauReplacementDecision decision = PlateauReplacementPolicy.Decide(new[]
        {
            new PlateauReplacementCandidate(1, rebuilt.TileId, rebuilt.SourceFeatureId, PlateauReplacementMatch.SameFeature),
            new PlateauReplacementCandidate(2, rebuilt.TileId, "other-building", PlateauReplacementMatch.SamePartition),
            new PlateauReplacementCandidate(3, "53394537", "bldg-37", PlateauReplacementMatch.None)
        }, ledger);
        Assert.Empty(decision.SupersededElementIds);

        // Ground creation or replacement is refused for root, udx, and udx/dem.
        string[] tiles = { "53394536" };
        foreach (string groundFolder in new[] { package, Path.Combine(package, "udx"), Path.Combine(package, "udx", "dem") })
        {
            PlateauFolderScanResult groundScan = Scan(groundFolder, cacheRoot, tiles, new[] { PlateauFeatureType.Relief });
            Assert.True(groundScan.IsPartialPackage, groundFolder);
            DemSampler? sampler = new ContextGeometryBuilder()
                .BuildReliefSampler(groundScan, PlateauP0CoverageAndGeometryTests.BuildIdentityReferenceContext(), tiles, new List<string>());

            Assert.NotNull(sampler);
            Assert.False(sampler!.IsEmpty);
            Assert.NotEmpty(sampler.Gaps);
            Assert.Throws<PlateauGroundRefusedException>(() =>
                PlateauGroundPlan.Create(new[] { new ContextShapePoint3D(0, 0, 0), new ContextShapePoint3D(1, 0, 0), new ContextShapePoint3D(0, 1, 0) }, sampler.Gaps));
        }
    }

    [Fact]
    public void An_evicted_kanizu_desktop_cache_package_still_scans_as_partial_without_writing_markers()
    {
        string cacheRoot = Path.Combine(root, "kanizu-cache");
        string evicted = Path.Combine(cacheRoot, "plateau", "13101-2023");
        Directory.CreateDirectory(Path.Combine(evicted, "udx", "bldg"));

        PlateauFolderScanResult result = Scan(evicted, cacheRoot);

        Assert.True(result.IsPartialPackage);
        Assert.Empty(result.SupportedFilePaths);
        Assert.Null(PlateauPartialPackage.FindMarker(evicted));
    }

    [Fact]
    public void Unrelated_full_local_folders_remain_unaffected_even_with_matching_code_year_names()
    {
        string cacheRoot = Path.Combine(root, "kanizu-cache");
        string cachedPkg = Path.Combine(cacheRoot, "plateau", "13101-2023");
        WriteSource(cachedPkg);

        string[] fullFolders =
        {
            Path.Combine(root, "13101-2023"),
            Path.Combine(root, "local-downloads", "plateau", "13101-2023"),
            Path.Combine(cacheRoot, "plateau-full", "13101-2023")
        };

        foreach (string full in fullFolders)
        {
            WriteSource(full);
            PlateauFolderScanResult result = Scan(full, cacheRoot);
            Assert.False(result.IsPartialPackage, full);
            Assert.Empty(result.WarningMessages);

            ContextImportPlan plan = new ContextGeometryBuilder()
                .BuildPlan(result, PlateauP0CoverageAndGeometryTests.BuildIdentityReferenceContext(), new[] { PlateauFeatureType.Building }, null);
            Assert.False(plan.IncompleteScan, full);

            PlateauFolderScanResult groundScan = Scan(full, cacheRoot, new[] { "53394536" }, new[] { PlateauFeatureType.Relief });
            DemSampler? sampler = new ContextGeometryBuilder()
                .BuildReliefSampler(groundScan, PlateauP0CoverageAndGeometryTests.BuildIdentityReferenceContext(), new[] { "53394536" }, new List<string>());
            Assert.NotNull(sampler);
            Assert.Empty(sampler!.Gaps);
        }
    }

    [Fact]
    public async Task CachedPackages_handler_runs_off_caller_thread_with_no_project_dependency_and_returns_typed_wire_payload()
    {
        string cacheRoot = Path.Combine(root, "kanizu-cache");
        string plateau = Path.Combine(cacheRoot, "plateau");
        WriteSource(Path.Combine(plateau, "13101-2023"));
        WriteSource(Path.Combine(plateau, "01100-2024"));

        int callerThreadId = -1;
        int workerThreadId = -1;
        bool workerOnThreadPool = false;

        PlateauCachedPackagesHandler handler = new PlateauCachedPackagesHandler(() =>
        {
            workerThreadId = Thread.CurrentThread.ManagedThreadId;
            workerOnThreadPool = Thread.CurrentThread.IsThreadPoolThread;
            return KanizuPlateauCache.ListPackagesFromRoot(cacheRoot);
        });

        Assert.Equal("plateau.cachedPackages", handler.Method);

        // Invoke from a dedicated non-thread-pool thread to verify work leaves the caller/UI thread.
        Task<object?>? handleTask = null;
        Thread caller = new Thread(() =>
        {
            callerThreadId = Thread.CurrentThread.ManagedThreadId;
            handleTask = handler.HandleAsync(new JObject());
        });
        caller.Start();
        caller.Join();

        PlateauCachedPackagesResponse response = Assert.IsType<PlateauCachedPackagesResponse>(await handleTask!);
        Assert.True(workerOnThreadPool);
        Assert.NotEqual(callerThreadId, workerThreadId);
        Assert.False(response.Incomplete);
        Assert.Equal(2, response.Packages.Length);
        Assert.Equal("01100", response.Packages[0].Code);
        Assert.Equal(2024, response.Packages[0].Year);
        Assert.Equal(2, response.Packages[0].FileCount);
        Assert.Equal("13101", response.Packages[1].Code);
        Assert.Equal(2023, response.Packages[1].Year);

        // Verify exact camelCase JSON wire shape through WebRpcBridge.
        WebRpcBridge bridge = new WebRpcBridge(new[] { handler });
        string rawResponse = await bridge.DispatchRequestAsync("{\"kind\":\"req\",\"id\":\"c1\",\"method\":\"plateau.cachedPackages\",\"payload\":{}}");
        JObject envelope = JObject.Parse(rawResponse);
        Assert.True(envelope["error"] is null || envelope["error"]!.Type == JTokenType.Null);
        JObject payload = Assert.IsType<JObject>(envelope["payload"]);
        Assert.Equal(new[] { "incomplete", "packages" }, payload.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.False(payload.Value<bool>("incomplete"));

        JArray packages = Assert.IsType<JArray>(payload["packages"]);
        Assert.Equal(2, packages.Count);
        JObject first = Assert.IsType<JObject>(packages[0]);
        Assert.Equal(new[] { "code", "fileCount", "folderPath", "year" }, first.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal("01100", first.Value<string>("code"));
        Assert.Equal(2024, first.Value<int>("year"));
        Assert.Equal(2, first.Value<int>("fileCount"));
        Assert.Equal(Path.GetFullPath(Path.Combine(plateau, "01100-2024")), first.Value<string>("folderPath"));
    }

    private static PlateauFolderScanResult Scan(
        string folder,
        string cacheRoot,
        IReadOnlyCollection<string>? selectedTileIds = null,
        IReadOnlyCollection<PlateauFeatureType>? selectedFeatureTypes = null)
        => new PlateauFolderScanService(new CityGmlParser(), () => cacheRoot)
            .ScanFolder(folder, selectedTileIds: selectedTileIds, selectedFeatureTypes: selectedFeatureTypes);

    private static void WriteSource(string folder)
    {
        PlateauP0CoverageAndGeometryTests.WriteSimpleFeatureGml(Path.Combine(folder, "udx", "bldg", "53394536_bldg_6697_op.gml"), "bldg", "bldg-36", 0, 0, 10, 10, 0, 12);
        PlateauP0CoverageAndGeometryTests.WriteDemGmlInTile(Path.Combine(folder, "udx", "dem", "533945_dem_6697_op.gml"), "53394536", elevationMeters: 15d);
    }
}
