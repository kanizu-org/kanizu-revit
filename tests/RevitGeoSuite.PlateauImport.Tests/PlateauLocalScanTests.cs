using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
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

    [Fact]
    public async Task Folder_listing_cancelled_while_tiles_are_listed_ends_as_a_cancellation()
    {
        var events = new JobEvents();
        var jobs = new JobManager(events.Add);
        bool accepted = false;
        // The cancel lands once the tile list has been read once, inside the coverage pass of the tile listing.
        var tileFiles = new ListThatRunsAfterFirstRead(
            new[]
            {
                new PlateauTileFileSummary("533945", 900, new[] { "tran" }),
                new PlateauTileFileSummary("53394536", 100, new[] { "bldg" }),
                new PlateauTileFileSummary("53394537", 70, new[] { "bldg" }),
            },
            () => accepted = jobs.CancelAll() == 1);
        var handler = new PlateauScanFolderHandler(jobs, (_, _) => tileFiles);

        await handler.HandleAsync(new JObject { ["path"] = "C:/synthetic" });
        (string method, object? payload) = await events.Terminal;

        Assert.True(accepted);
        Assert.Equal("job.failed", method);
        Assert.True(Assert.IsType<JobFailed>(payload).Cancelled);
        Assert.DoesNotContain("job.completed", events.Methods);
    }

    [Fact]
    public async Task Folder_listing_cancelled_after_its_last_check_still_ends_as_a_cancellation()
    {
        var events = new JobEvents();
        var jobs = new JobManager(events.Add);
        bool accepted = false;
        // An empty folder lists no tile, so no per-tile check runs after this cancel: only the commit can refuse it.
        var handler = new PlateauScanFolderHandler(jobs, (_, _) =>
        {
            accepted = jobs.CancelAll() == 1;
            return Array.Empty<PlateauTileFileSummary>();
        });

        await handler.HandleAsync(new JObject { ["path"] = "C:/synthetic" });
        (string method, object? payload) = await events.Terminal;

        Assert.True(accepted);
        Assert.Equal("job.failed", method);
        Assert.True(Assert.IsType<JobFailed>(payload).Cancelled);
        Assert.DoesNotContain("job.completed", events.Methods);
    }

    [Fact]
    public async Task Folder_listing_that_is_not_cancelled_completes_with_the_selectable_tiles()
    {
        var events = new JobEvents();
        var jobs = new JobManager(events.Add);
        var handler = new PlateauScanFolderHandler(jobs, (_, _) => new[]
        {
            new PlateauTileFileSummary("533945", 900, new[] { "tran" }),
            new PlateauTileFileSummary("53394536", 100, new[] { "bldg" }),
        });

        await handler.HandleAsync(new JObject { ["path"] = "C:/synthetic" });
        (string method, object? payload) = await events.Terminal;

        Assert.Equal("job.completed", method);
        JObject result = JObject.FromObject(Assert.IsType<JobCompleted>(payload).Result!);
        JToken tile = Assert.Single(result["tiles"]!);
        Assert.Equal("53394536", tile.Value<string>("id"));
        Assert.Equal(new[] { "bldg", "tran" }, tile["themes"]!.Values<string>());
    }

    [Fact]
    public void Selectable_tiles_stop_when_cancelled()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => PlateauFolderScanService.SelectableTiles(
            new[] { new PlateauTileFileSummary("53394536", 100) }, cancellation.Token));
    }

    /// <summary>Collects job events and resolves on the first terminal one.</summary>
    private sealed class JobEvents
    {
        private readonly TaskCompletionSource<(string, object?)> terminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> methods = new();

        public Task<(string Method, object? Payload)> Terminal => WithTimeout(terminal.Task);

        public IReadOnlyList<string> Methods
        {
            get { lock (methods) return methods.ToArray(); }
        }

        public void Add(string method, object? payload)
        {
            lock (methods) methods.Add(method);
            if (method is "job.completed" or "job.failed") terminal.TrySetResult((method, payload));
        }

        private static async Task<(string, object?)> WithTimeout(Task<(string, object?)> task)
        {
            Assert.Same(task, await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(30))));
            return await task;
        }
    }

    /// <summary>A tile list that runs <c>afterFirstRead</c> once, as soon as it has been enumerated to the end once.</summary>
    private sealed class ListThatRunsAfterFirstRead : IReadOnlyList<PlateauTileFileSummary>
    {
        private readonly IReadOnlyList<PlateauTileFileSummary> items;
        private Action? afterFirstRead;

        public ListThatRunsAfterFirstRead(IReadOnlyList<PlateauTileFileSummary> items, Action afterFirstRead)
        {
            this.items = items;
            this.afterFirstRead = afterFirstRead;
        }

        public int Count => items.Count;

        public PlateauTileFileSummary this[int index] => items[index];

        public IEnumerator<PlateauTileFileSummary> GetEnumerator()
        {
            foreach (PlateauTileFileSummary item in items) yield return item;
            Interlocked.Exchange(ref afterFirstRead, null)?.Invoke();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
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
