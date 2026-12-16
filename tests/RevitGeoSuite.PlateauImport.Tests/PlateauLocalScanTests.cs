using System;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>
/// The local PLATEAU folder as the Context page sees it: what each selectable tile holds, and how a cancel from
/// the page stops the scan inside the import and ground jobs.
/// </summary>
public sealed class PlateauLocalScanTests
{
    private const string Tile = "53394536";

    [Fact]
    public void Cancelled_import_scan_ends_as_a_cancellation_and_leaves_nothing_for_the_next_scan()
    {
        string root = NewFolder();
        try
        {
            PlateauLocalImportChoicesTests.WriteFixtureFolder(root, withDem: false);
            PlateauLocalImportChoices choices = PlateauLocalImportChoices.Parse(new JObject());
            using var cancellation = new CancellationTokenSource();
            bool scanned = false;

            Assert.ThrowsAny<OperationCanceledException>(() => PlateauImportTilesHandler.PlanLocalImport(
                root,
                new[] { Tile },
                choices,
                PlateauLocalImportChoicesTests.IdentityReference(),
                new CoordinateTransformer(new CrsRegistry()),
                CancelWhenParsingStarts(cancellation),
                scanned: () => scanned = true,
                cancellationToken: cancellation.Token));
            Assert.False(scanned);

            PlateauFolderScanResult next = PlateauImportTilesHandler.ScanLocalContextFolder(root, null, new[] { Tile });
            Assert.False(next.IsFromCache);
            Assert.Empty(next.UnreadableFilePaths);
            Assert.Equal(3, next.CityModels.Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Cancelled_ground_scan_ends_as_a_cancellation_and_leaves_nothing_for_the_next_scan()
    {
        string root = NewFolder();
        try
        {
            PlateauLocalImportChoicesTests.WriteFixtureFolder(root, withDem: true);
            using var cancellation = new CancellationTokenSource();

            Assert.ThrowsAny<OperationCanceledException>(() => PlateauGroundImportHandler.ScanLocalGroundFolder(
                root, new[] { Tile }, CancelWhenParsingStarts(cancellation), cancellation.Token));

            PlateauFolderScanResult next = PlateauGroundImportHandler.ScanLocalGroundFolder(root, new[] { Tile });
            Assert.False(next.IsFromCache);
            Assert.Empty(next.UnreadableFilePaths);
            Assert.NotEmpty(next.CityModels);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Cancelled_folder_listing_ends_as_a_cancellation()
    {
        string root = NewFolder();
        try
        {
            PlateauLocalImportChoicesTests.WriteFixtureFolder(root, withDem: true);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            Assert.ThrowsAny<OperationCanceledException>(() => new PlateauFolderScanService().EnumerateTileFiles(root, cancellation.Token));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Selectable_tiles_name_the_data_of_their_own_files_and_of_coarser_files_that_cover_them()
    {
        string root = NewFolder();
        try
        {
            Touch(root, @"udx/bldg/53394536_bldg_6697_op.gml", 100);
            Touch(root, @"udx/luse/53394536_luse_6697_op.gml", 40);
            Touch(root, @"udx/bldg/53394537_bldg_6697_op.gml", 70);
            Touch(root, @"udx/misc/53394537_extra.gml", 5);
            Touch(root, @"udx/tran/533945_tran_6697_op.gml", 900);
            Touch(root, @"udx/dem/533945_dem_6697_op.gml", 800);
            Touch(root, @"udx/bldg/53394600_bldg_6697_op.gml", 60);

            PlateauTileFileSummary[] tiles = PlateauFolderScanService
                .SelectableTiles(new PlateauFolderScanService().EnumerateTileFiles(root))
                .ToArray();

            // The coarse 533945 files are not a tile to pick; their data reaches the tiles inside them.
            Assert.Equal(new[] { "53394536", "53394537", "53394600" }, tiles.Select(tile => tile.TileId));
            Assert.Equal(new[] { "bldg", "dem", "luse", "tran" }, tiles[0].Themes);
            Assert.False(tiles[0].HasUnthemedFiles);
            Assert.Equal(new[] { "bldg", "dem", "tran" }, tiles[1].Themes);
            Assert.True(tiles[1].HasUnthemedFiles);
            Assert.Equal(new[] { "bldg" }, tiles[2].Themes);
            Assert.False(tiles[2].HasUnthemedFiles);

            // A tile's size stays the size of its own files.
            Assert.Equal(new[] { 140L, 75L, 60L }, tiles.Select(tile => tile.FileSizeBytes));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static Action<PlateauScanProgress> CancelWhenParsingStarts(CancellationTokenSource cancellation) => progress =>
    {
        if (progress.Phase == PlateauScanPhase.Parsing) cancellation.Cancel();
    };

    private static void Touch(string root, string relativePath, int bytes)
    {
        string path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
    }

    private static string NewFolder()
    {
        string path = Path.Combine(Path.GetTempPath(), "RevitGeoSuite_LocalScan_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
