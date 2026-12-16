using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Mesh;
using RevitGeoSuite.Core.Plateau.Catalog;
using RevitGeoSuite.Core.Plateau.Tiles3D;
using Xunit;

namespace RevitGeoSuite.Core.Plateau.Tests.Tiles3D;

public sealed class PlateauTilesetDownloaderWindowTests
{
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RedFastTimeout = TimeSpan.FromMilliseconds(400);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadAsync_runs_window_of_four_concurrent_leaves_and_never_exceeds_cap(bool ionEntryPoint)
    {
        string tempRoot = CreateTempDirectory();
        GatedHttpClient http = new GatedHttpClient();
        try
        {
            Uri rootUrl = new Uri("https://example.test/window/tileset.json");
            int leafCount = 8;
            List<Uri> leafUrls = new List<Uri>(leafCount);
            List<string> leafJsonEntries = new List<string>(leafCount);
            string transformJson = FormatTransform(BuildEquatorEastNorthUpTransform(0));

            for (int i = 0; i < leafCount; i++)
            {
                string fileName = $"leaf-{i}.b3dm";
                Uri leafUrl = new Uri(rootUrl, fileName);
                leafUrls.Add(leafUrl);
                leafJsonEntries.Add($"{{\"transform\":[{transformJson}],\"content\":{{\"uri\":\"{fileName}\"}}}}");
                http.ConfigureGatedResponse(leafUrl, BuildSingleTriangleB3dm($"bldg-{i}", heightMeters: 10 + i));
            }

            http.StringResponses[rootUrl] = "{\"root\":{\"children\":[" + string.Join(",", leafJsonEntries) + "]}}";

            PlateauTilesetDownloader downloader = CreateDownloader(http, new MissingDracoMeshDecoder(), tempRoot);
            Task<PlateauTilesetModel> downloadTask = StartDownload(downloader, rootUrl, ionEntryPoint, CancellationToken.None);

            try
            {
                bool reachedFour = await http.WaitForRequestedCountAsync(4, RedFastTimeout);
                Assert.True(reachedFour, $"Expected 4 concurrent leaves in flight, observed {http.TotalRequestsStarted} started (max active {http.MaxActiveRequests}).");

                // Give a brief window to confirm no 5th leaf is started before slot capacity returns.
                await Task.Delay(50);
                Assert.Equal(4, http.TotalRequestsStarted);
                Assert.Equal(4, http.ActiveRequests);
                Assert.Equal(4, http.MaxActiveRequests);
                Assert.Equal(leafUrls.Take(4), http.StartedOrder.ToArray());

                // Release leaf 0 -> exactly leaf 4 should start.
                http.Release(leafUrls[0]);
                Assert.True(await http.WaitForRequestedCountAsync(5, GateTimeout), "Leaf 4 should start once leaf 0 finishes.");
                await Task.Delay(30);
                Assert.Equal(5, http.TotalRequestsStarted);
                Assert.Equal(4, http.MaxActiveRequests);

                // Release remaining leaves in order.
                for (int i = 1; i < leafCount; i++)
                {
                    http.Release(leafUrls[i]);
                }

                PlateauTilesetModel model = await WaitWithTimeoutAsync(downloadTask, GateTimeout, "Download did not complete.");
                Assert.Equal(leafCount, model.Features.Count);
                Assert.Equal(4, http.MaxActiveRequests);
                Assert.Equal(leafUrls, http.StartedOrder.ToArray());
                Assert.Empty(downloader.Warnings);
            }
            finally
            {
                http.ReleaseAll();
                await ObserveQuietlyAsync(downloadTask);
            }
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task DownloadAsync_applies_backpressure_on_slow_first_leaf_without_scheduling_beyond_window()
    {
        string tempRoot = CreateTempDirectory();
        GatedHttpClient http = new GatedHttpClient();
        try
        {
            Uri rootUrl = new Uri("https://example.test/slow-first/tileset.json");
            List<Uri> leafUrls = new List<Uri>();
            List<string> leafEntries = new List<string>();
            string transformJson = FormatTransform(BuildEquatorEastNorthUpTransform(0));

            for (int i = 0; i < 6; i++)
            {
                string name = $"tile-{i}.b3dm";
                Uri url = new Uri(rootUrl, name);
                leafUrls.Add(url);
                leafEntries.Add($"{{\"transform\":[{transformJson}],\"content\":{{\"uri\":\"{name}\"}}}}");
                http.ConfigureGatedResponse(url, BuildDracoTagB3dm(tag: i, gmlId: $"bldg-{i}"));
            }

            http.StringResponses[rootUrl] = "{\"root\":{\"children\":[" + string.Join(",", leafEntries) + "]}}";

            NonReentrantDracoSpy dracoSpy = new NonReentrantDracoSpy();
            RecordingProgress progress = new RecordingProgress();
            PlateauTilesetDownloader downloader = CreateDownloader(http, dracoSpy, tempRoot);

            PlateauDatasetEntry entry = new PlateauDatasetEntry { Url = rootUrl.AbsoluteUri, TypeEn = "bldg", Lod = "2", Texture = false };
            Task<PlateauTilesetModel> downloadTask = downloader.DownloadAsync(entry, "13101", progress, CancellationToken.None);

            try
            {
                bool reachedFour = await http.WaitForRequestedCountAsync(4, RedFastTimeout);
                Assert.True(reachedFour, $"Expected 4 leaves scheduled initially, observed {http.TotalRequestsStarted}.");

                // Leaves 1, 2, 3 arrive quickly while leaf 0 remains blocked.
                http.Release(leafUrls[3]);
                http.Release(leafUrls[2]);
                http.Release(leafUrls[1]);
                await Task.Delay(80);

                // Backpressure: leaf 4 and 5 must NOT have started yet, and decode/progress must not overtake leaf 0.
                Assert.Equal(4, http.TotalRequestsStarted);
                Assert.DoesNotContain(leafUrls[4], http.StartedOrder);
                Assert.DoesNotContain(leafUrls[5], http.StartedOrder);
                Assert.Empty(dracoSpy.DecodedTags);

                PlateauTilesetDownloadProgress[] reportsWhileBlocked = progress.Snapshot();
                Assert.Single(reportsWhileBlocked);
                Assert.Equal(0, reportsWhileBlocked[0].Completed);
                Assert.Equal(6, reportsWhileBlocked[0].Total);
                Assert.Equal(leafUrls[0].AbsoluteUri, reportsWhileBlocked[0].CurrentItem);

                // Now unblock leaf 0; leaves 4 and 5 should schedule as slots drain.
                http.Release(leafUrls[0]);
                Assert.True(await http.WaitForRequestedCountAsync(6, GateTimeout), "Leaves 4 and 5 should schedule after leaf 0 drains.");
                http.Release(leafUrls[4]);
                http.Release(leafUrls[5]);

                PlateauTilesetModel model = await WaitWithTimeoutAsync(downloadTask, GateTimeout, "Download did not finish.");
                Assert.Equal(new[] { 0, 1, 2, 3, 4, 5 }, dracoSpy.DecodedTags);
                Assert.False(dracoSpy.ObservedReentrancy);
                Assert.Equal(4, http.MaxActiveRequests);
                Assert.Equal(new[] { "bldg-0", "bldg-1", "bldg-2", "bldg-3", "bldg-4", "bldg-5" }, model.Features.Select(f => f.Id).ToArray());

                PlateauTilesetDownloadProgress[] allReports = progress.Snapshot();
                Assert.Equal(7, allReports.Length);
                for (int i = 0; i < 6; i++)
                {
                    Assert.Equal(i, allReports[i].Completed);
                    Assert.Equal(6, allReports[i].Total);
                    Assert.Equal(leafUrls[i].AbsoluteUri, allReports[i].CurrentItem);
                }
                Assert.Equal(6, allReports[6].Completed);
                Assert.Equal(6, allReports[6].Total);
                Assert.Equal("completed", allReports[6].CurrentItem);
            }
            finally
            {
                http.ReleaseAll();
                await ObserveQuietlyAsync(downloadTask);
            }
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task DownloadAsync_out_of_order_arrival_preserves_decode_warnings_merge_transforms_duplicate_ids_and_progress()
    {
        string tempRoot = CreateTempDirectory();
        GatedHttpClient http = new GatedHttpClient();
        try
        {
            Uri rootUrl = new Uri("https://example.test/ooo/tileset.json");
            Uri u0 = new Uri(rootUrl, "t0.b3dm"); // shared-bldg part 1 (draco tag 0, east offset 0)
            Uri u1 = new Uri(rootUrl, "t1.b3dm"); // malformed -> warning #1
            Uri u2 = new Uri(rootUrl, "t2.b3dm"); // shared-bldg part 2 (draco tag 2, east offset 20)
            Uri u3 = new Uri(rootUrl, "t3.b3dm"); // missing gml_id (draco tag 3, east offset 30)
            Uri u4 = new Uri(rootUrl, "t4.b3dm"); // malformed -> warning #2
            Uri u5 = new Uri(rootUrl, "t5.b3dm"); // missing gml_id (draco tag 5, east offset 50)

            string[] leafEntries =
            {
                $"{{\"transform\":[{FormatTransform(BuildEquatorEastNorthUpTransform(0))}],\"content\":{{\"uri\":\"t0.b3dm\"}}}}",
                $"{{\"transform\":[{FormatTransform(BuildEquatorEastNorthUpTransform(10))}],\"content\":{{\"uri\":\"t1.b3dm\"}}}}",
                $"{{\"transform\":[{FormatTransform(BuildEquatorEastNorthUpTransform(20))}],\"content\":{{\"uri\":\"t2.b3dm\"}}}}",
                $"{{\"transform\":[{FormatTransform(BuildEquatorEastNorthUpTransform(30))}],\"content\":{{\"uri\":\"t3.b3dm\"}}}}",
                $"{{\"transform\":[{FormatTransform(BuildEquatorEastNorthUpTransform(40))}],\"content\":{{\"uri\":\"t4.b3dm\"}}}}",
                $"{{\"transform\":[{FormatTransform(BuildEquatorEastNorthUpTransform(50))}],\"content\":{{\"uri\":\"t5.b3dm\"}}}}"
            };
            http.StringResponses[rootUrl] = "{\"root\":{\"children\":[" + string.Join(",", leafEntries) + "]}}";

            http.ConfigureGatedResponse(u0, BuildDracoTagB3dm(tag: 0, gmlId: "shared-bldg", extraAttrKey: "origin", extraAttrValue: "first-leaf"));
            http.ConfigureGatedResponse(u1, new byte[] { 1, 2, 3 });
            http.ConfigureGatedResponse(u2, BuildDracoTagB3dm(tag: 2, gmlId: "shared-bldg", extraAttrKey: "origin", extraAttrValue: "second-leaf"));
            http.ConfigureGatedResponse(u3, BuildDracoTagB3dm(tag: 3, gmlId: null));
            http.ConfigureGatedResponse(u4, new byte[] { 4, 5, 6 });
            http.ConfigureGatedResponse(u5, BuildDracoTagB3dm(tag: 5, gmlId: null));

            NonReentrantDracoSpy dracoSpy = new NonReentrantDracoSpy();
            RecordingProgress progress = new RecordingProgress();
            PlateauTilesetCache cache = new PlateauTilesetCache(tempRoot);
            PlateauTilesetDownloader downloader = CreateDownloader(http, dracoSpy, cache);
            PlateauDatasetEntry entry = new PlateauDatasetEntry { Url = rootUrl.AbsoluteUri, TypeEn = "bldg", Lod = "2", Texture = false };

            Task<PlateauTilesetModel> downloadTask = downloader.DownloadAsync(entry, "13101", progress, CancellationToken.None);

            try
            {
                Assert.True(await http.WaitForRequestedCountAsync(4, RedFastTimeout), "Expected 4 leaves in flight.");

                // Release first window strictly out of order: 3, 2, 1, then 0.
                http.Release(u3);
                http.Release(u2);
                http.Release(u1);
                await Task.Delay(30);
                http.Release(u0);

                Assert.True(await http.WaitForRequestedCountAsync(6, GateTimeout), "Expected leaves 4 and 5 to start.");
                // Release second batch out of order: 5 then 4.
                http.Release(u5);
                http.Release(u4);

                PlateauTilesetModel model = await WaitWithTimeoutAsync(downloadTask, GateTimeout, "Out-of-order download timed out.");

                // Non-reentrant decoder was invoked strictly in leaf order (malformed u1/u4 fail in B3dmParser before Draco).
                Assert.False(dracoSpy.ObservedReentrancy);
                Assert.Equal(new[] { 0, 2, 3, 5 }, dracoSpy.DecodedTags);

                // Warnings appear in exact leaf order (u1 before u4), and malformed tiles are not cached.
                Assert.Equal(2, downloader.Warnings.Count);
                Assert.Contains(u1.AbsoluteUri, downloader.Warnings[0]);
                Assert.Contains(u4.AbsoluteUri, downloader.Warnings[1]);
                string folder = cache.GetDatasetFolder("13101", "bldg", "2", false);
                Assert.False(File.Exists(cache.GetFilePath(folder, u1)));
                Assert.False(File.Exists(cache.GetFilePath(folder, u4)));
                Assert.True(File.Exists(cache.GetFilePath(folder, u0)));
                Assert.True(File.Exists(cache.GetFilePath(folder, u2)));
                Assert.True(File.Exists(cache.GetFilePath(folder, u3)));
                Assert.True(File.Exists(cache.GetFilePath(folder, u5)));

                // Feature order, duplicate gml_id merge order, first-leaf attributes, transforms, and fallback IDs.
                Assert.Equal(3, model.Features.Count);
                PlateauTilesetFeature shared = model.Features[0];
                Assert.Equal("shared-bldg", shared.Id);
                Assert.Equal("first-leaf", shared.GetStringAttribute("origin"));
                Assert.Equal(2, shared.Triangles.Count);
                // Leaf 0 triangle has height Z = 10 + 0 = 10; Leaf 2 triangle has height Z = 10 + 2 = 12 (ordered!).
                Assert.Equal(10.0, shared.Triangles[0].C.Z, 2);
                Assert.Equal(12.0, shared.Triangles[1].C.Z, 2);
                // Distinct transforms preserved (east offset 0 vs 20 -> longitude difference).
                Assert.True(shared.Triangles[1].A.X > shared.Triangles[0].A.X);

                // Fallback IDs for missing gml_id are scoped per leaf and ordered (u3 before u5).
                Assert.StartsWith("tile-", model.Features[1].Id);
                Assert.StartsWith("tile-", model.Features[2].Id);
                Assert.NotEqual(model.Features[1].Id, model.Features[2].Id);
                Assert.Equal(13.0, model.Features[1].Triangles[0].C.Z, 2);
                Assert.Equal(15.0, model.Features[2].Triangles[0].C.Z, 2);

                // Progress strictly monotonic 0..6.
                PlateauTilesetDownloadProgress[] reports = progress.Snapshot();
                Assert.Equal(7, reports.Length);
                Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 6 }, reports.Select(r => r.Completed).ToArray());
                Assert.Equal("completed", reports[6].CurrentItem);
            }
            finally
            {
                http.ReleaseAll();
                await ObserveQuietlyAsync(downloadTask);
            }
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task DownloadAsync_repeated_urls_coalesce_in_window_preserve_distinct_transforms_and_handle_corrupt_cache()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            Uri rootUrl = new Uri("https://example.test/repeat/tileset.json");
            Uri sharedUrl = new Uri(rootUrl, "shared.b3dm");
            Uri otherUrl = new Uri(rootUrl, "other.b3dm");
            Uri badUrl = new Uri(rootUrl, "bad.b3dm");

            // 1) Cache miss: repeated URL twice inside the first window (different transforms) + once later.
            {
                string cacheRoot = Path.Combine(tempRoot, "miss");
                GatedHttpClient http = new GatedHttpClient();
                http.StringResponses[rootUrl] = "{\"root\":{\"children\":[" +
                    $"{{\"transform\":[{FormatTransform(BuildEquatorEastNorthUpTransform(0))}],\"content\":{{\"uri\":\"shared.b3dm\"}}}}," +
                    $"{{\"transform\":[{FormatTransform(BuildEquatorEastNorthUpTransform(50))}],\"content\":{{\"uri\":\"shared.b3dm\"}}}}," +
                    $"{{\"transform\":[{FormatTransform(BuildEquatorEastNorthUpTransform(100))}],\"content\":{{\"uri\":\"other.b3dm\"}}}}," +
                    $"{{\"transform\":[{FormatTransform(BuildEquatorEastNorthUpTransform(150))}],\"content\":{{\"uri\":\"shared.b3dm\"}}}}" +
                    "]}}";

                http.ConfigureGatedResponse(sharedUrl, BuildSingleTriangleB3dm("dup-bldg", heightMeters: 10));
                http.ConfigureGatedResponse(otherUrl, BuildSingleTriangleB3dm("other-bldg", heightMeters: 15));

                PlateauTilesetCache cache = new PlateauTilesetCache(cacheRoot);
                PlateauTilesetDownloader downloader = CreateDownloader(http, new MissingDracoMeshDecoder(), cache);
                PlateauDatasetEntry entry = new PlateauDatasetEntry { Url = rootUrl.AbsoluteUri, TypeEn = "bldg", Lod = "2", Texture = false };

                Task<PlateauTilesetModel> task = downloader.DownloadAsync(entry, "13101", null, CancellationToken.None);
                try
                {
                    // shared.b3dm (coalesced across 3 leaves in the window) + other.b3dm = 2 concurrent HTTP requests.
                    Assert.True(await http.WaitForRequestedCountAsync(2, RedFastTimeout),
                        $"Expected 2 concurrent requests (coalesced shared.b3dm + other.b3dm), observed {http.TotalRequestsStarted}.");
                    http.Release(otherUrl);
                    http.Release(sharedUrl);

                    PlateauTilesetModel model = await WaitWithTimeoutAsync(task, GateTimeout, "Repeated-URL download timed out.");
                    Assert.Empty(downloader.Warnings);
                    Assert.Equal(1, http.StartedOrder.Count(u => u == sharedUrl));
                    Assert.Equal(1, http.StartedOrder.Count(u => u == otherUrl));

                    PlateauTilesetFeature dup = model.Features.Single(f => f.Id == "dup-bldg");
                    Assert.Equal(3, dup.Triangles.Count);
                    Assert.True(dup.Triangles[0].A.X < dup.Triangles[1].A.X);
                    Assert.True(dup.Triangles[1].A.X < dup.Triangles[2].A.X);
                }
                finally
                {
                    http.ReleaseAll();
                    await ObserveQuietlyAsync(task);
                }
            }

            // 2) Corrupt legacy cache on repeated URL: single HTTP retry repairs current cache, legacy untouched, 0 warnings.
            {
                string currentRoot = Path.Combine(tempRoot, "corrupt-cur");
                string legacyRoot = Path.Combine(tempRoot, "corrupt-old");
                PlateauTilesetCache legacy = new PlateauTilesetCache(legacyRoot);
                PlateauTilesetCache current = new PlateauTilesetCache(currentRoot, legacyRoot);
                byte[] broken = new byte[] { 9, 8, 7 };
                byte[] valid = BuildSingleTriangleB3dm("repaired-bldg", heightMeters: 12);
                string legacyPath = legacy.GetFilePath(legacy.GetDatasetFolder("13101", "bldg", "2", false), sharedUrl);
                File.WriteAllBytes(legacyPath, broken);

                GatedHttpClient http = new GatedHttpClient();
                http.StringResponses[rootUrl] = "{\"root\":{\"children\":[" +
                    $"{{\"transform\":[{FormatTransform(BuildEquatorEastNorthUpTransform(0))}],\"content\":{{\"uri\":\"shared.b3dm\"}}}}," +
                    $"{{\"transform\":[{FormatTransform(BuildEquatorEastNorthUpTransform(40))}],\"content\":{{\"uri\":\"shared.b3dm\"}}}}" +
                    "]}}";
                http.ConfigureImmediateResponse(sharedUrl, valid);

                PlateauTilesetDownloader downloader = CreateDownloader(http, new MissingDracoMeshDecoder(), current);
                PlateauDatasetEntry entry = new PlateauDatasetEntry { Url = rootUrl.AbsoluteUri, TypeEn = "bldg", Lod = "2", Texture = false };

                PlateauTilesetModel model = await downloader.DownloadAsync(entry, "13101", null, CancellationToken.None);
                Assert.Empty(downloader.Warnings);
                Assert.Equal(1, http.StartedOrder.Count(u => u == sharedUrl));
                Assert.Equal(2, Assert.Single(model.Features).Triangles.Count);
                Assert.Equal(broken, File.ReadAllBytes(legacyPath));
                string currentPath = current.GetFilePath(current.GetDatasetFolder("13101", "bldg", "2", false), sharedUrl);
                Assert.Equal(valid, File.ReadAllBytes(currentPath));
            }

            // 3) Malformed repeated URL: both leaves produce warnings and nothing is cached.
            {
                string cacheRoot = Path.Combine(tempRoot, "malformed-dup");
                GatedHttpClient http = new GatedHttpClient();
                http.StringResponses[rootUrl] = "{\"root\":{\"children\":[" +
                    $"{{\"transform\":[{FormatTransform(BuildEquatorEastNorthUpTransform(0))}],\"content\":{{\"uri\":\"bad.b3dm\"}}}}," +
                    $"{{\"transform\":[{FormatTransform(BuildEquatorEastNorthUpTransform(40))}],\"content\":{{\"uri\":\"bad.b3dm\"}}}}" +
                    "]}}";
                http.ConfigureImmediateResponse(badUrl, new byte[] { 1, 2, 3 });

                PlateauTilesetCache cache = new PlateauTilesetCache(cacheRoot);
                PlateauTilesetDownloader downloader = CreateDownloader(http, new MissingDracoMeshDecoder(), cache);
                PlateauDatasetEntry entry = new PlateauDatasetEntry { Url = rootUrl.AbsoluteUri, TypeEn = "bldg", Lod = "2", Texture = false };

                PlateauTilesetModel model = await downloader.DownloadAsync(entry, "13101", null, CancellationToken.None);
                Assert.Empty(model.Features);
                Assert.Equal(2, downloader.Warnings.Count);
                Assert.All(downloader.Warnings, w => Assert.Contains(badUrl.AbsoluteUri, w));
                string badPath = cache.GetFilePath(cache.GetDatasetFolder("13101", "bldg", "2", false), badUrl);
                Assert.False(File.Exists(badPath));
            }
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task DownloadAsync_sibling_http_failure_stops_scheduling_cancels_and_observes_outstanding_work_and_propagates_failure()
    {
        string tempRoot = CreateTempDirectory();
        GatedHttpClient http = new GatedHttpClient();
        try
        {
            Uri rootUrl = new Uri("https://example.test/fail-sibling/tileset.json");
            List<Uri> leafUrls = new List<Uri>();
            List<string> leafEntries = new List<string>();
            string transformJson = FormatTransform(BuildEquatorEastNorthUpTransform(0));

            for (int i = 0; i < 6; i++)
            {
                string name = $"leaf-{i}.b3dm";
                Uri url = new Uri(rootUrl, name);
                leafUrls.Add(url);
                leafEntries.Add($"{{\"transform\":[{transformJson}],\"content\":{{\"uri\":\"{name}\"}}}}");
                http.ConfigureGatedResponse(url, BuildSingleTriangleB3dm($"bldg-{i}"));
            }

            http.StringResponses[rootUrl] = "{\"root\":{\"children\":[" + string.Join(",", leafEntries) + "]}}";

            RecordingProgress progress = new RecordingProgress();
            PlateauTilesetDownloader downloader = CreateDownloader(http, new MissingDracoMeshDecoder(), tempRoot);
            PlateauDatasetEntry entry = new PlateauDatasetEntry { Url = rootUrl.AbsoluteUri, TypeEn = "bldg", Lod = "2", Texture = false };

            Task<PlateauTilesetModel> downloadTask = downloader.DownloadAsync(entry, "13101", progress, CancellationToken.None);

            try
            {
                Assert.True(await http.WaitForRequestedCountAsync(4, RedFastTimeout),
                    $"Expected 4 leaves in flight before failing leaf 1, observed {http.TotalRequestsStarted}.");

                // Fail leaf 1 while leaf 0, 2, 3 are still blocked in flight.
                HttpRequestException expected = new HttpRequestException("synthetic 503 on leaf 1");
                http.Fail(leafUrls[1], expected);

                HttpRequestException thrown = await Assert.ThrowsAsync<HttpRequestException>(
                    () => WaitWithTimeoutAsync(downloadTask, GateTimeout, "Download did not propagate sibling failure."));
                Assert.Same(expected, thrown);

                // No further leaves were scheduled, and all outstanding in-flight leaves were cancelled and observed before exit.
                Assert.Equal(4, http.TotalRequestsStarted);
                Assert.DoesNotContain(leafUrls[4], http.StartedOrder);
                Assert.DoesNotContain(leafUrls[5], http.StartedOrder);
                Assert.Equal(0, http.ActiveRequests);
                Assert.True(http.WasCancellationObserved(leafUrls[0]));
                Assert.True(http.WasCancellationObserved(leafUrls[2]));
                Assert.True(http.WasCancellationObserved(leafUrls[3]));
                Assert.DoesNotContain(progress.Snapshot(), p => p.CurrentItem == "completed");
            }
            finally
            {
                http.ReleaseAll();
                await ObserveQuietlyAsync(downloadTask);
            }
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task DownloadAsync_draco_unavailable_stops_scheduling_cancels_and_observes_outstanding_work_and_does_not_cache()
    {
        string tempRoot = CreateTempDirectory();
        GatedHttpClient http = new GatedHttpClient();
        try
        {
            Uri rootUrl = new Uri("https://example.test/draco-missing/tileset.json");
            List<Uri> leafUrls = new List<Uri>();
            List<string> leafEntries = new List<string>();
            string transformJson = FormatTransform(BuildEquatorEastNorthUpTransform(0));

            for (int i = 0; i < 6; i++)
            {
                string name = $"leaf-{i}.b3dm";
                Uri url = new Uri(rootUrl, name);
                leafUrls.Add(url);
                leafEntries.Add($"{{\"transform\":[{transformJson}],\"content\":{{\"uri\":\"{name}\"}}}}");
                http.ConfigureGatedResponse(url, BuildDracoTagB3dm(tag: i, gmlId: $"bldg-{i}"));
            }

            http.StringResponses[rootUrl] = "{\"root\":{\"children\":[" + string.Join(",", leafEntries) + "]}}";

            PlateauTilesetCache cache = new PlateauTilesetCache(tempRoot);
            PlateauTilesetDownloader downloader = CreateDownloader(http, new MissingDracoMeshDecoder(), cache);
            PlateauDatasetEntry entry = new PlateauDatasetEntry { Url = rootUrl.AbsoluteUri, TypeEn = "bldg", Lod = "2", Texture = false };

            Task<PlateauTilesetModel> downloadTask = downloader.DownloadAsync(entry, "13101", null, CancellationToken.None);

            try
            {
                Assert.True(await http.WaitForRequestedCountAsync(4, RedFastTimeout),
                    $"Expected 4 leaves in flight, observed {http.TotalRequestsStarted}.");

                // Release leaf 0; decoding hits MissingDracoMeshDecoder -> DracoDecoderUnavailableException.
                http.Release(leafUrls[0]);

                await Assert.ThrowsAsync<DracoDecoderUnavailableException>(
                    () => WaitWithTimeoutAsync(downloadTask, GateTimeout, "DracoDecoderUnavailableException was not propagated."));

                Assert.Equal(4, http.TotalRequestsStarted);
                Assert.DoesNotContain(leafUrls[4], http.StartedOrder);
                Assert.Equal(0, http.ActiveRequests);
                Assert.True(http.WasCancellationObserved(leafUrls[1]));
                Assert.True(http.WasCancellationObserved(leafUrls[2]));
                Assert.True(http.WasCancellationObserved(leafUrls[3]));

                string folder = cache.GetDatasetFolder("13101", "bldg", "2", false);
                Assert.False(File.Exists(cache.GetFilePath(folder, leafUrls[0])));
            }
            finally
            {
                http.ReleaseAll();
                await ObserveQuietlyAsync(downloadTask);
            }
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task DownloadAsync_http_timeout_when_caller_not_cancelled_propagates_timeout_and_cancels_outstanding_work()
    {
        string tempRoot = CreateTempDirectory();
        GatedHttpClient http = new GatedHttpClient();
        try
        {
            Uri rootUrl = new Uri("https://example.test/timeout/tileset.json");
            List<Uri> leafUrls = new List<Uri>();
            List<string> leafEntries = new List<string>();
            string transformJson = FormatTransform(BuildEquatorEastNorthUpTransform(0));

            for (int i = 0; i < 6; i++)
            {
                string name = $"leaf-{i}.b3dm";
                Uri url = new Uri(rootUrl, name);
                leafUrls.Add(url);
                leafEntries.Add($"{{\"transform\":[{transformJson}],\"content\":{{\"uri\":\"{name}\"}}}}");
                http.ConfigureGatedResponse(url, BuildSingleTriangleB3dm($"bldg-{i}"));
            }

            http.StringResponses[rootUrl] = "{\"root\":{\"children\":[" + string.Join(",", leafEntries) + "]}}";

            PlateauTilesetDownloader downloader = CreateDownloader(http, new MissingDracoMeshDecoder(), tempRoot);
            PlateauDatasetEntry entry = new PlateauDatasetEntry { Url = rootUrl.AbsoluteUri, TypeEn = "bldg", Lod = "2", Texture = false };
            Task<PlateauTilesetModel> downloadTask = downloader.DownloadAsync(entry, "13101", null, CancellationToken.None);

            try
            {
                Assert.True(await http.WaitForRequestedCountAsync(4, RedFastTimeout),
                    $"Expected 4 leaves in flight, observed {http.TotalRequestsStarted}.");

                // Simulate HttpClient.Timeout throwing TaskCanceledException while caller CT is NOT cancelled.
                TaskCanceledException timeoutEx = new TaskCanceledException("synthetic request timeout on leaf 1");
                http.Fail(leafUrls[1], timeoutEx);

                TaskCanceledException thrown = await Assert.ThrowsAsync<TaskCanceledException>(
                    () => WaitWithTimeoutAsync(downloadTask, GateTimeout, "Timeout exception did not propagate."));
                Assert.Same(timeoutEx, thrown);

                Assert.Equal(4, http.TotalRequestsStarted);
                Assert.Equal(0, http.ActiveRequests);
                Assert.True(http.WasCancellationObserved(leafUrls[0]));
                Assert.True(http.WasCancellationObserved(leafUrls[2]));
                Assert.True(http.WasCancellationObserved(leafUrls[3]));
            }
            finally
            {
                http.ReleaseAll();
                await ObserveQuietlyAsync(downloadTask);
            }
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task DownloadAsync_caller_cancellation_stops_scheduling_cancels_and_observes_outstanding_work_and_never_reports_completed()
    {
        string tempRoot = CreateTempDirectory();
        GatedHttpClient http = new GatedHttpClient();
        using CancellationTokenSource cts = new CancellationTokenSource();
        try
        {
            Uri rootUrl = new Uri("https://example.test/cancel/tileset.json");
            List<Uri> leafUrls = new List<Uri>();
            List<string> leafEntries = new List<string>();
            string transformJson = FormatTransform(BuildEquatorEastNorthUpTransform(0));

            for (int i = 0; i < 6; i++)
            {
                string name = $"leaf-{i}.b3dm";
                Uri url = new Uri(rootUrl, name);
                leafUrls.Add(url);
                leafEntries.Add($"{{\"transform\":[{transformJson}],\"content\":{{\"uri\":\"{name}\"}}}}");
                http.ConfigureGatedResponse(url, BuildSingleTriangleB3dm($"bldg-{i}"));
            }

            http.StringResponses[rootUrl] = "{\"root\":{\"children\":[" + string.Join(",", leafEntries) + "]}}";

            RecordingProgress progress = new RecordingProgress();
            PlateauTilesetCache cache = new PlateauTilesetCache(tempRoot);
            PlateauTilesetDownloader downloader = CreateDownloader(http, new MissingDracoMeshDecoder(), cache);
            PlateauDatasetEntry entry = new PlateauDatasetEntry { Url = rootUrl.AbsoluteUri, TypeEn = "bldg", Lod = "2", Texture = false };

            Task<PlateauTilesetModel> downloadTask = downloader.DownloadAsync(entry, "13101", progress, cts.Token);

            try
            {
                Assert.True(await http.WaitForRequestedCountAsync(4, RedFastTimeout),
                    $"Expected 4 leaves in flight before cancel, observed {http.TotalRequestsStarted}.");

                cts.Cancel();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => WaitWithTimeoutAsync(downloadTask, GateTimeout, "Cancellation did not complete download task."));

                Assert.Equal(4, http.TotalRequestsStarted);
                Assert.DoesNotContain(leafUrls[4], http.StartedOrder);
                Assert.DoesNotContain(leafUrls[5], http.StartedOrder);
                Assert.Equal(0, http.ActiveRequests);
                for (int i = 0; i < 4; i++)
                {
                    Assert.True(http.WasCancellationObserved(leafUrls[i]));
                }
                Assert.DoesNotContain(progress.Snapshot(), p => p.CurrentItem == "completed");

                string folder = cache.GetDatasetFolder("13101", "bldg", "2", false);
                foreach (Uri url in leafUrls)
                {
                    Assert.False(File.Exists(cache.GetFilePath(folder, url)));
                }
            }
            finally
            {
                http.ReleaseAll();
                await ObserveQuietlyAsync(downloadTask);
            }
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task DownloadAsync_selection_by_mesh_and_bbox_prunes_leaves_and_downloads_selected_concurrently()
    {
        string tempRoot = CreateTempDirectory();
        GatedHttpClient http = new GatedHttpClient();
        try
        {
            Uri rootUrl = new Uri("https://example.test/select/tileset.json");
            string transformJson = FormatTransform(BuildEquatorEastNorthUpTransform(0));
            List<string> leafEntries = new List<string>();
            List<Uri> included = new List<Uri>();

            for (int i = 0; i < 5; i++)
            {
                string name = $"in-{i}.b3dm";
                Uri url = new Uri(rootUrl, name);
                included.Add(url);
                leafEntries.Add(BuildRegionLeafJson(name, 139.700, 35.680, 139.705, 35.685, transformJson));
                http.ConfigureGatedResponse(url, BuildSingleTriangleB3dm($"in-bldg-{i}"));
            }

            Uri excludedUrl = new Uri(rootUrl, "out.b3dm");
            leafEntries.Add(BuildRegionLeafJson("out.b3dm", 139.900, 35.680, 139.905, 35.685, transformJson));
            http.ConfigureImmediateResponse(excludedUrl, BuildSingleTriangleB3dm("out-bldg"));

            http.StringResponses[rootUrl] = "{\"root\":{\"children\":[" + string.Join(",", leafEntries) + "]}}";

            string selectedMeshId = new JapanMeshCalculator().Calculate(35.681, 139.701, JapanMeshLevel.Tertiary).Value;

            // 1) Mesh selection path
            PlateauTilesetDownloader meshDownloader = CreateDownloader(http, new MissingDracoMeshDecoder(), Path.Combine(tempRoot, "mesh"));
            PlateauDatasetEntry entry = new PlateauDatasetEntry { Url = rootUrl.AbsoluteUri, TypeEn = "bldg", Lod = "2", Texture = false };
            Task<PlateauTilesetModel> meshTask = meshDownloader.DownloadAsync(entry, "13101", new[] { selectedMeshId }, null, CancellationToken.None);
            try
            {
                Assert.True(await http.WaitForRequestedCountAsync(4, RedFastTimeout), "Expected 4 selected leaves in flight.");
                foreach (Uri url in included) http.Release(url);
                PlateauTilesetModel meshModel = await WaitWithTimeoutAsync(meshTask, GateTimeout, "Mesh-selected download timed out.");
                Assert.Equal(5, meshModel.Features.Count);
                Assert.DoesNotContain(excludedUrl, http.StartedOrder);
                var omitted = Assert.Single(meshModel.OmittedRegions);
                Assert.Equal(139.900, omitted.MinX, 6);
                Assert.Equal(35.685, omitted.MaxY, 6);
            }
            finally
            {
                http.ReleaseAll();
                await ObserveQuietlyAsync(meshTask);
            }

            // 2) Bbox selection path
            GatedHttpClient bboxHttp = new GatedHttpClient();
            bboxHttp.StringResponses[rootUrl] = http.StringResponses[rootUrl];
            foreach (Uri url in included)
            {
                bboxHttp.ConfigureGatedResponse(url, BuildSingleTriangleB3dm($"bbox-{url.Segments.Last()}"));
            }
            bboxHttp.ConfigureImmediateResponse(excludedUrl, BuildSingleTriangleB3dm("out-bldg"));

            PlateauTilesetDownloader bboxDownloader = CreateDownloader(bboxHttp, new MissingDracoMeshDecoder(), Path.Combine(tempRoot, "bbox"));
            BoundingBoxDegrees bbox = new BoundingBoxDegrees(139.699, 35.679, 139.706, 35.686);
            Task<PlateauTilesetModel> bboxTask = bboxDownloader.DownloadAsync(rootUrl, "OSM Buildings", bbox, null, CancellationToken.None);
            try
            {
                Assert.True(await bboxHttp.WaitForRequestedCountAsync(4, RedFastTimeout), "Expected 4 bbox leaves in flight.");
                foreach (Uri url in included) bboxHttp.Release(url);
                PlateauTilesetModel bboxModel = await WaitWithTimeoutAsync(bboxTask, GateTimeout, "Bbox-selected download timed out.");
                Assert.Equal(5, bboxModel.Features.Count);
                Assert.DoesNotContain(excludedUrl, bboxHttp.StartedOrder);
            }
            finally
            {
                bboxHttp.ReleaseAll();
                await ObserveQuietlyAsync(bboxTask);
            }
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public void Unreadable_current_tile_must_not_resurrect_an_older_building()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string legacyRoot = Path.Combine(tempRoot, "old");
            var legacy = new PlateauTilesetCache(legacyRoot);
            var cache = new PlateauTilesetCache(Path.Combine(tempRoot, "new"), legacyRoot);
            var url = new Uri("https://example.test/building.b3dm");
            string folder = cache.GetDatasetFolder("13101", "bldg", "2", false);
            string currentPath = cache.GetFilePath(folder, url);
            byte[] oldData = { 1 };
            byte[] newData = { 2 };
            legacy.Store(legacy.GetFilePath(legacy.GetDatasetFolder("13101", "bldg", "2", false), url), oldData);
            Assert.True(cache.TryRead(folder, url, out byte[]? fromLegacy));
            Assert.Equal(oldData, fromLegacy);
            cache.Store(currentPath, newData);
            using (File.Open(currentPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(cache.TryRead(folder, url, out byte[]? unreadable));
                Assert.Null(unreadable);
            }

            Assert.True(cache.TryRead(folder, url, out byte[]? current));
            Assert.Equal(newData, current);
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task PlateauTilesetCache_parallel_store_and_read_is_atomic_and_preserves_legacy_fallback()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string currentRoot = Path.Combine(tempRoot, "current");
            string legacyRoot = Path.Combine(tempRoot, "legacy");
            PlateauTilesetCache legacy = new PlateauTilesetCache(legacyRoot);
            PlateauTilesetCache cache = new PlateauTilesetCache(currentRoot, legacyRoot);

            Uri sharedUrl = new Uri("https://example.test/cache/shared.b3dm");
            Uri legacyOnlyUrl = new Uri("https://example.test/cache/legacy-only.b3dm");
            string folder = cache.GetDatasetFolder("13101", "bldg", "2", false);
            string targetPath = cache.GetFilePath(folder, sharedUrl);

            byte[] legacyPayload = Encoding.UTF8.GetBytes("legacy-payload-content");
            string legacyOnlyPath = legacy.GetFilePath(legacy.GetDatasetFolder("13101", "bldg", "2", false), legacyOnlyUrl);
            legacy.Store(legacyOnlyPath, legacyPayload);

            byte[] payloadA = Enumerable.Repeat((byte)0x41, 64 * 1024).ToArray();
            byte[] payloadB = Enumerable.Repeat((byte)0x42, 64 * 1024).ToArray();
            cache.Store(targetPath, payloadA);

            // Stress concurrent writers and readers against the exact same cache path.
            List<Task> workers = new List<Task>();
            for (int w = 0; w < 4; w++)
            {
                byte[] writerPayload = (w % 2 == 0) ? payloadA : payloadB;
                workers.Add(Task.Run(() =>
                {
                    for (int i = 0; i < 40; i++)
                    {
                        cache.Store(targetPath, writerPayload);
                    }
                }));
            }

            for (int r = 0; r < 4; r++)
            {
                var reader = new PlateauTilesetCache(currentRoot, legacyRoot);
                workers.Add(Task.Run(() =>
                {
                    for (int i = 0; i < 60; i++)
                    {
                        Assert.True(reader.TryRead(folder, sharedUrl, out byte[]? read));
                        Assert.NotNull(read);
                        Assert.Equal(64 * 1024, read.Length);
                        byte first = read[0];
                        Assert.True(first == 0x41 || first == 0x42);
                        // Every byte must belong to the same atomic publication (never torn/mixed).
                        Assert.All(read, b => Assert.Equal(first, b));
                    }
                }));
            }

            await Task.WhenAll(workers);

            // No leftover temp files in dataset folder.
            Assert.Empty(Directory.GetFiles(folder, "*.tmp"));

            // Legacy fallback still works and is untouched.
            Assert.True(cache.TryGet(folder, legacyOnlyUrl, out string resolvedLegacyPath));
            Assert.Equal(legacyPayload, File.ReadAllBytes(resolvedLegacyPath));
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task PlateauHttpClients_support_parallel_reads_preserving_headers_and_cancellation()
    {
        GatedMessageHandler plainHandler = new GatedMessageHandler(expectedBearer: null);
        GatedMessageHandler authHandler = new GatedMessageHandler(expectedBearer: "secret-ion-token");

        using HttpClient plainInner = new HttpClient(plainHandler);
        using HttpClient authInner = new HttpClient(authHandler);
        using PlateauHttpClient plainClient = new PlateauHttpClient(plainInner);
        using AuthenticatedPlateauHttpClient authClient = new AuthenticatedPlateauHttpClient("secret-ion-token", authInner);

        Uri[] urls = Enumerable.Range(0, 4).Select(i => new Uri($"https://example.test/http/t{i}.b3dm")).ToArray();

        // Plain client: 4 concurrent GetBytesAsync calls execute in parallel.
        Task<byte[]>[] plainTasks = urls.Select(u => plainClient.GetBytesAsync(u, CancellationToken.None)).ToArray();
        try
        {
            Assert.True(await plainHandler.WaitForCountAsync(4, GateTimeout));
            Assert.Equal(4, plainHandler.MaxActive);
            plainHandler.ReleaseAll();
            byte[][] results = await Task.WhenAll(plainTasks);
            Assert.Equal(4, results.Length);
        }
        finally
        {
            plainHandler.ReleaseAll();
            await ObserveQuietlyAsync(Task.WhenAll(plainTasks));
        }

        // Authenticated client: 4 concurrent GetBytesAsync calls attach Bearer header and respect cancellation.
        using CancellationTokenSource cts = new CancellationTokenSource();
        Task<byte[]>[] authTasks = urls.Select(u => authClient.GetBytesAsync(u, cts.Token)).ToArray();
        try
        {
            Assert.True(await authHandler.WaitForCountAsync(4, GateTimeout));
            Assert.Equal(4, authHandler.MaxActive);
            Assert.True(authHandler.AllRequestsHadExpectedBearer);

            cts.Cancel();
            foreach (Task<byte[]> t in authTasks)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WaitWithTimeoutAsync(t, GateTimeout, "Cancelled HTTP call did not exit."));
            }
        }
        finally
        {
            authHandler.ReleaseAll();
            await ObserveQuietlyAsync(Task.WhenAll(authTasks));
        }
    }

    [Fact]
    public async Task DownloadAsync_handles_empty_leaf_set_and_streams_twenty_leaves_within_window_cap()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            // 1) Empty leaf set (all pruned by bbox) still reports completed and makes no leaf requests.
            {
                Uri rootUrl = new Uri("https://example.test/empty/tileset.json");
                string transformJson = FormatTransform(BuildEquatorEastNorthUpTransform(0));
                GatedHttpClient http = new GatedHttpClient();
                http.StringResponses[rootUrl] = "{\"root\":{\"children\":[" +
                    BuildRegionLeafJson("far.b3dm", 139.900, 35.680, 139.905, 35.685, transformJson) + "]}}";

                RecordingProgress progress = new RecordingProgress();
                PlateauTilesetDownloader downloader = CreateDownloader(http, new MissingDracoMeshDecoder(), Path.Combine(tempRoot, "empty"));
                BoundingBoxDegrees bbox = new BoundingBoxDegrees(139.700, 35.680, 139.705, 35.685);

                PlateauTilesetModel model = await downloader.DownloadAsync(rootUrl, "OSM Buildings", bbox, progress, CancellationToken.None);
                Assert.Empty(model.Features);
                Assert.Equal(0, http.TotalRequestsStarted);
                PlateauTilesetDownloadProgress completed = Assert.Single(progress.Snapshot());
                Assert.Equal(0, completed.Completed);
                Assert.Equal(0, completed.Total);
                Assert.Equal("completed", completed.CurrentItem);
            }

            // 2) 20 leaves streamed through a 4-leaf window: cap never exceeded, all 20 projected in order.
            {
                Uri rootUrl = new Uri("https://example.test/many/tileset.json");
                string transformJson = FormatTransform(BuildEquatorEastNorthUpTransform(0));
                GatedHttpClient http = new GatedHttpClient();
                List<string> leafEntries = new List<string>(20);
                List<Uri> leafUrls = new List<Uri>(20);
                for (int i = 0; i < 20; i++)
                {
                    string name = $"m-{i:D2}.b3dm";
                    Uri url = new Uri(rootUrl, name);
                    leafUrls.Add(url);
                    leafEntries.Add($"{{\"transform\":[{transformJson}],\"content\":{{\"uri\":\"{name}\"}}}}");
                    http.ConfigureGatedResponse(url, BuildSingleTriangleB3dm($"bldg-{i:D2}", heightMeters: 10 + i));
                }

                http.StringResponses[rootUrl] = "{\"root\":{\"children\":[" + string.Join(",", leafEntries) + "]}}";

                PlateauTilesetDownloader downloader = CreateDownloader(http, new MissingDracoMeshDecoder(), Path.Combine(tempRoot, "many"));
                PlateauDatasetEntry entry = new PlateauDatasetEntry { Url = rootUrl.AbsoluteUri, TypeEn = "bldg", Lod = "2", Texture = false };
                Task<PlateauTilesetModel> task = downloader.DownloadAsync(entry, "13101", null, CancellationToken.None);
                try
                {
                    for (int i = 0; i < 20; i++)
                    {
                        int expectedStarted = Math.Min(20, i + 4);
                        Assert.True(await http.WaitForRequestedCountAsync(expectedStarted, GateTimeout),
                            $"Expected {expectedStarted} requests started at step {i}, got {http.TotalRequestsStarted}.");
                        Assert.True(http.MaxActiveRequests <= 4, $"Observed {http.MaxActiveRequests} active requests (> 4).");
                        http.Release(leafUrls[i]);
                    }

                    PlateauTilesetModel model = await WaitWithTimeoutAsync(task, GateTimeout, "20-leaf stream timed out.");
                    Assert.Equal(4, http.MaxActiveRequests);
                    Assert.Equal(20, model.Features.Count);
                    Assert.Equal(Enumerable.Range(0, 20).Select(i => $"bldg-{i:D2}").ToArray(), model.Features.Select(f => f.Id).ToArray());
                }
                finally
                {
                    http.ReleaseAll();
                    await ObserveQuietlyAsync(task);
                }
            }
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task DownloadAsync_progress_callback_failure_cancels_and_observes_all_in_flight_leaves()
    {
        string tempRoot = CreateTempDirectory();
        GatedHttpClient http = new GatedHttpClient();
        try
        {
            Uri rootUrl = new Uri("https://example.test/progress-fail/tileset.json");
            string transformJson = FormatTransform(BuildEquatorEastNorthUpTransform(0));
            List<Uri> leafUrls = new List<Uri>();
            List<string> leafEntries = new List<string>();
            for (int i = 0; i < 6; i++)
            {
                string name = $"p-{i}.b3dm";
                Uri url = new Uri(rootUrl, name);
                leafUrls.Add(url);
                leafEntries.Add($"{{\"transform\":[{transformJson}],\"content\":{{\"uri\":\"{name}\"}}}}");
                http.ConfigureGatedResponse(url, BuildSingleTriangleB3dm($"bldg-{i}"));
            }

            http.StringResponses[rootUrl] = "{\"root\":{\"children\":[" + string.Join(",", leafEntries) + "]}}";

            InvalidOperationException expected = new InvalidOperationException("synthetic progress failure");
            IProgress<PlateauTilesetDownloadProgress> throwingProgress = new DelegateProgress(_ => throw expected);
            PlateauTilesetDownloader downloader = CreateDownloader(http, new MissingDracoMeshDecoder(), tempRoot);
            PlateauDatasetEntry entry = new PlateauDatasetEntry { Url = rootUrl.AbsoluteUri, TypeEn = "bldg", Lod = "2", Texture = false };

            InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(
                () => downloader.DownloadAsync(entry, "13101", throwingProgress, CancellationToken.None));
            Assert.Same(expected, thrown);

            Assert.Equal(4, http.TotalRequestsStarted);
            Assert.Equal(0, http.ActiveRequests);
            for (int i = 0; i < 4; i++)
            {
                Assert.True(http.WasCancellationObserved(leafUrls[i]));
            }
        }
        finally
        {
            http.ReleaseAll();
            CleanupDirectory(tempRoot);
        }
    }

    private sealed class DelegateProgress : IProgress<PlateauTilesetDownloadProgress>
    {
        private readonly Action<PlateauTilesetDownloadProgress> callback;

        public DelegateProgress(Action<PlateauTilesetDownloadProgress> callback) => this.callback = callback;

        public void Report(PlateauTilesetDownloadProgress value) => callback(value);
    }

    private static PlateauTilesetDownloader CreateDownloader(IPlateauHttpClient http, IDracoMeshDecoder draco, string cacheRoot)
    {
        return CreateDownloader(http, draco, new PlateauTilesetCache(cacheRoot));
    }

    private static PlateauTilesetDownloader CreateDownloader(IPlateauHttpClient http, IDracoMeshDecoder draco, PlateauTilesetCache cache)
    {
        EcefToProjectTransformer transformer = new EcefToProjectTransformer(
            new IdentityCoordinateTransformer(),
            new CrsReference { EpsgCode = 0 },
            altitudeAnchorMeters: 0,
            outputVerticalDatum: VerticalDatum.Ellipsoidal);
        return new PlateauTilesetDownloader(http, new GltfMeshDecoder(draco), transformer, cache);
    }

    private static Task<PlateauTilesetModel> StartDownload(
        PlateauTilesetDownloader downloader,
        Uri rootUrl,
        bool ionEntryPoint,
        CancellationToken ct)
    {
        if (ionEntryPoint)
        {
            return downloader.DownloadAsync(rootUrl, "OSM Buildings", bbox: null, progress: null, ct);
        }

        PlateauDatasetEntry entry = new PlateauDatasetEntry
        {
            Url = rootUrl.AbsoluteUri,
            TypeEn = "bldg",
            Lod = "2",
            Texture = false
        };
        return downloader.DownloadAsync(entry, "13101", progress: null, ct);
    }

    private static async Task<T> WaitWithTimeoutAsync<T>(Task<T> task, TimeSpan timeout, string message)
    {
        Task completed = await Task.WhenAny(task, Task.Delay(timeout));
        Assert.True(ReferenceEquals(completed, task), message);
        return await task;
    }

    private static async Task ObserveQuietlyAsync(Task task)
    {
        try
        {
            await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(1)));
            if (task.IsCompleted)
            {
                await task;
            }
        }
        catch
        {
            // Expected in failure/cancellation cleanup paths.
        }
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "PlateauWindowTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static string BuildRegionLeafJson(string uri, double westDeg, double southDeg, double eastDeg, double northDeg, string transformJson)
    {
        return string.Format(
            CultureInfo.InvariantCulture,
            "{{\"boundingVolume\":{{\"region\":[{0},{1},{2},{3},0,100]}},\"transform\":[{4}],\"content\":{{\"uri\":\"{5}\"}}}}",
            westDeg * Math.PI / 180.0,
            southDeg * Math.PI / 180.0,
            eastDeg * Math.PI / 180.0,
            northDeg * Math.PI / 180.0,
            transformJson,
            uri);
    }

    private static string FormatTransform(double[] transform)
    {
        return string.Join(",", transform.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));
    }

    private static double[] BuildEquatorEastNorthUpTransform(double eastOffsetMeters)
    {
        double a = EcefGeodeticConverter.WgsSemiMajorMeters;
        return new[]
        {
            0.0, 1.0, 0.0, 0.0,
            0.0, 0.0, 1.0, 0.0,
            1.0, 0.0, 0.0, 0.0,
            a, eastOffsetMeters, 0.0, 1.0
        };
    }

    private static byte[] BuildSingleTriangleB3dm(string gmlId, float heightMeters = 10f)
    {
        float[] positions =
        {
            0, 0, 0,
            1, 0, 0,
            0, heightMeters, 0
        };
        ushort[] batchIds = { 0, 0, 0 };
        ushort[] indices = { 0, 1, 2 };

        byte[] bin = new byte[positions.Length * 4 + indices.Length * 2 + batchIds.Length * 2];
        int offset = 0;
        Buffer.BlockCopy(positions, 0, bin, offset, positions.Length * 4);
        offset += positions.Length * 4;
        Buffer.BlockCopy(indices, 0, bin, offset, indices.Length * 2);
        offset += indices.Length * 2;
        Buffer.BlockCopy(batchIds, 0, bin, offset, batchIds.Length * 2);

        int bvPosLen = positions.Length * 4;
        int bvIdxLen = indices.Length * 2;
        int bvBatchLen = batchIds.Length * 2;

        string json = "{" +
            "\"asset\":{\"version\":\"2.0\"}," +
            "\"buffers\":[{\"byteLength\":" + bin.Length + "}]," +
            "\"bufferViews\":[" +
                "{\"buffer\":0,\"byteOffset\":0,\"byteLength\":" + bvPosLen + "}," +
                "{\"buffer\":0,\"byteOffset\":" + bvPosLen + ",\"byteLength\":" + bvIdxLen + "}," +
                "{\"buffer\":0,\"byteOffset\":" + (bvPosLen + bvIdxLen) + ",\"byteLength\":" + bvBatchLen + "}" +
            "]," +
            "\"accessors\":[" +
                "{\"bufferView\":0,\"componentType\":5126,\"count\":3,\"type\":\"VEC3\"}," +
                "{\"bufferView\":1,\"componentType\":5123,\"count\":3,\"type\":\"SCALAR\"}," +
                "{\"bufferView\":2,\"componentType\":5123,\"count\":3,\"type\":\"SCALAR\"}" +
            "]," +
            "\"meshes\":[{\"primitives\":[{\"attributes\":{\"POSITION\":0,\"_BATCHID\":2},\"indices\":1,\"mode\":4}]}]," +
            "\"nodes\":[{\"mesh\":0}],\"scenes\":[{\"nodes\":[0]}],\"scene\":0" +
        "}";

        string batchTable = "{\"gml_id\":[\"" + gmlId + "\"]}";
        return BuildB3dm("{\"BATCH_LENGTH\":1}", batchTable, BuildGlb(json, bin));
    }

    private static byte[] BuildDracoTagB3dm(int tag, string? gmlId, string? extraAttrKey = null, string? extraAttrValue = null)
    {
        string json = "{" +
            "\"asset\":{\"version\":\"2.0\"}," +
            "\"buffers\":[{\"byteLength\":4}]," +
            "\"bufferViews\":[{\"buffer\":0,\"byteOffset\":0,\"byteLength\":4}]," +
            "\"meshes\":[{\"primitives\":[{\"attributes\":{},\"extensions\":{\"KHR_draco_mesh_compression\":{\"bufferView\":0,\"attributes\":{\"POSITION\":0,\"_BATCHID\":1}}}}]}]" +
        "}";

        byte[] dracoBytes = BitConverter.GetBytes(tag);
        byte[] glb = BuildGlb(json, dracoBytes);

        string batchTable;
        if (gmlId is null)
        {
            batchTable = string.Empty;
        }
        else if (extraAttrKey is not null)
        {
            batchTable = $"{{\"gml_id\":[\"{gmlId}\"],\"{extraAttrKey}\":[\"{extraAttrValue}\"]}}";
        }
        else
        {
            batchTable = $"{{\"gml_id\":[\"{gmlId}\"]}}";
        }

        return BuildB3dm("{\"BATCH_LENGTH\":1}", batchTable, glb);
    }

    private static byte[] BuildGlb(string json, byte[] bin)
    {
        byte[] jsonBytes = Encoding.UTF8.GetBytes(PadTo4(json));
        int binPadding = (4 - (bin.Length % 4)) % 4;
        int binPaddedLen = bin.Length + binPadding;
        int total = 12 + 8 + jsonBytes.Length + 8 + binPaddedLen;
        byte[] glb = new byte[total];
        Encoding.ASCII.GetBytes("glTF", 0, 4, glb, 0);
        BitConverter.GetBytes(2).CopyTo(glb, 4);
        BitConverter.GetBytes(total).CopyTo(glb, 8);

        int offset = 12;
        BitConverter.GetBytes(jsonBytes.Length).CopyTo(glb, offset);
        Encoding.ASCII.GetBytes("JSON", 0, 4, glb, offset + 4);
        Buffer.BlockCopy(jsonBytes, 0, glb, offset + 8, jsonBytes.Length);
        offset += 8 + jsonBytes.Length;

        BitConverter.GetBytes(binPaddedLen).CopyTo(glb, offset);
        glb[offset + 4] = (byte)'B';
        glb[offset + 5] = (byte)'I';
        glb[offset + 6] = (byte)'N';
        glb[offset + 7] = 0x00;
        Buffer.BlockCopy(bin, 0, glb, offset + 8, bin.Length);
        return glb;
    }

    private static byte[] BuildB3dm(string featureTableJson, string batchTableJson, byte[] gltf)
    {
        byte[] ftj = Encoding.UTF8.GetBytes(PadTo4(featureTableJson));
        byte[] btj = batchTableJson.Length == 0 ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(PadTo4(batchTableJson));
        int total = 28 + ftj.Length + btj.Length + gltf.Length;
        byte[] payload = new byte[total];
        Encoding.ASCII.GetBytes("b3dm", 0, 4, payload, 0);
        BitConverter.GetBytes(1).CopyTo(payload, 4);
        BitConverter.GetBytes(total).CopyTo(payload, 8);
        BitConverter.GetBytes(ftj.Length).CopyTo(payload, 12);
        BitConverter.GetBytes(0).CopyTo(payload, 16);
        BitConverter.GetBytes(btj.Length).CopyTo(payload, 20);
        BitConverter.GetBytes(0).CopyTo(payload, 24);
        int offset = 28;
        Buffer.BlockCopy(ftj, 0, payload, offset, ftj.Length);
        offset += ftj.Length;
        Buffer.BlockCopy(btj, 0, payload, offset, btj.Length);
        offset += btj.Length;
        Buffer.BlockCopy(gltf, 0, payload, offset, gltf.Length);
        return payload;
    }

    private static string PadTo4(string text)
    {
        int padding = (4 - (text.Length % 4)) % 4;
        return text + new string(' ', padding);
    }

    private sealed class NonReentrantDracoSpy : IDracoMeshDecoder
    {
        private int activeCalls;
        private readonly object logLock = new object();
        private readonly List<int> decodedTags = new List<int>();

        public bool ObservedReentrancy { get; private set; }

        public int[] DecodedTags
        {
            get
            {
                lock (logLock) return decodedTags.ToArray();
            }
        }

        public DracoDecodedMesh Decode(ReadOnlySpan<byte> dracoBuffer, DracoMeshAttributes attributes, int maxVertexCount, int maxTriangleCount)
        {
            if (Interlocked.Increment(ref activeCalls) > 1)
            {
                ObservedReentrancy = true;
                Interlocked.Decrement(ref activeCalls);
                throw new InvalidOperationException("Non-reentrant Draco decoder was invoked concurrently.");
            }

            try
            {
                int tag = BitConverter.ToInt32(dracoBuffer.ToArray(), 0);
                lock (logLock)
                {
                    decodedTags.Add(tag);
                }

                float height = 10f + tag;
                return new DracoDecodedMesh(
                    positions: new[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, height, 0f },
                    batchIds: new uint[] { 0, 0, 0 },
                    indices: new uint[] { 0, 1, 2 });
            }
            finally
            {
                Interlocked.Decrement(ref activeCalls);
            }
        }
    }

    private sealed class RecordingProgress : IProgress<PlateauTilesetDownloadProgress>
    {
        private readonly object gate = new object();
        private readonly List<PlateauTilesetDownloadProgress> reports = new List<PlateauTilesetDownloadProgress>();

        public void Report(PlateauTilesetDownloadProgress value)
        {
            lock (gate) reports.Add(value);
        }

        public PlateauTilesetDownloadProgress[] Snapshot()
        {
            lock (gate) return reports.ToArray();
        }
    }

    private sealed class GatedHttpClient : IPlateauHttpClient
    {
        private readonly object gate = new object();
        private readonly Dictionary<Uri, GateEntry> entries = new Dictionary<Uri, GateEntry>();
        private readonly List<Uri> startedOrder = new List<Uri>();
        private readonly List<(int TargetCount, TaskCompletionSource<bool> Waiter)> countWaiters = new List<(int, TaskCompletionSource<bool>)>();
        private int activeRequests;
        private int maxActiveRequests;

        public Dictionary<Uri, string> StringResponses { get; } = new Dictionary<Uri, string>();

        public int ActiveRequests => Volatile.Read(ref activeRequests);

        public int MaxActiveRequests => Volatile.Read(ref maxActiveRequests);

        public int TotalRequestsStarted
        {
            get
            {
                lock (gate) return startedOrder.Count;
            }
        }

        public IReadOnlyList<Uri> StartedOrder
        {
            get
            {
                lock (gate) return startedOrder.ToArray();
            }
        }

        public void ConfigureGatedResponse(Uri url, byte[] payload)
        {
            lock (gate)
            {
                entries[url] = new GateEntry(payload, immediate: false);
            }
        }

        public void ConfigureImmediateResponse(Uri url, byte[] payload)
        {
            lock (gate)
            {
                entries[url] = new GateEntry(payload, immediate: true);
            }
        }

        public void Release(Uri url)
        {
            GateEntry? entry;
            lock (gate) entries.TryGetValue(url, out entry);
            entry?.Release();
        }

        public void Fail(Uri url, Exception exception)
        {
            GateEntry? entry;
            lock (gate) entries.TryGetValue(url, out entry);
            entry?.Fail(exception);
        }

        public void ReleaseAll()
        {
            GateEntry[] snapshot;
            lock (gate) snapshot = entries.Values.ToArray();
            foreach (GateEntry entry in snapshot) entry.Release();
        }

        public bool WasCancellationObserved(Uri url)
        {
            lock (gate)
            {
                return entries.TryGetValue(url, out GateEntry? entry) && entry.CancellationObserved;
            }
        }

        public async Task<bool> WaitForRequestedCountAsync(int targetCount, TimeSpan timeout)
        {
            TaskCompletionSource<bool>? waiter = null;
            lock (gate)
            {
                if (startedOrder.Count >= targetCount)
                {
                    return true;
                }

                waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                countWaiters.Add((targetCount, waiter));
            }

            Task finished = await Task.WhenAny(waiter.Task, Task.Delay(timeout));
            return ReferenceEquals(finished, waiter.Task);
        }

        public Task<string> GetStringAsync(Uri url, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (StringResponses.TryGetValue(url, out string? body))
            {
                return Task.FromResult(body);
            }

            throw new InvalidOperationException("No string response for " + url.AbsoluteUri);
        }

        public async Task<byte[]> GetBytesAsync(Uri url, CancellationToken cancellationToken)
        {
            GateEntry? entry;
            List<TaskCompletionSource<bool>>? toNotify = null;
            lock (gate)
            {
                startedOrder.Add(url);
                entries.TryGetValue(url, out entry);
                for (int i = countWaiters.Count - 1; i >= 0; i--)
                {
                    if (startedOrder.Count >= countWaiters[i].TargetCount)
                    {
                        toNotify ??= new List<TaskCompletionSource<bool>>();
                        toNotify.Add(countWaiters[i].Waiter);
                        countWaiters.RemoveAt(i);
                    }
                }
            }

            if (toNotify is not null)
            {
                foreach (TaskCompletionSource<bool> w in toNotify) w.TrySetResult(true);
            }

            if (entry is null)
            {
                throw new InvalidOperationException("No byte response for " + url.AbsoluteUri);
            }

            int current = Interlocked.Increment(ref activeRequests);
            UpdateMax(ref maxActiveRequests, current);
            try
            {
                if (entry.Immediate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return entry.Payload;
                }

                return await entry.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref activeRequests);
            }
        }

        public Task DownloadAsync(Uri url, Stream destination, IProgress<double>? progress, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task DownloadResumableAsync(Uri url, string destinationPath, IProgress<double>? progress, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        private static void UpdateMax(ref int target, int candidate)
        {
            int initial;
            do
            {
                initial = Volatile.Read(ref target);
                if (candidate <= initial) return;
            }
            while (Interlocked.CompareExchange(ref target, candidate, initial) != initial);
        }

        private sealed class GateEntry
        {
            private readonly TaskCompletionSource<byte[]> tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

            public GateEntry(byte[] payload, bool immediate)
            {
                Payload = payload;
                Immediate = immediate;
            }

            public byte[] Payload { get; }

            public bool Immediate { get; }

            public bool CancellationObserved { get; private set; }

            public void Release() => tcs.TrySetResult(Payload);

            public void Fail(Exception ex) => tcs.TrySetException(ex);

            public async Task<byte[]> WaitAsync(CancellationToken ct)
            {
                using CancellationTokenRegistration reg = ct.Register(() =>
                {
                    CancellationObserved = true;
                    tcs.TrySetCanceled(ct);
                });
                return await tcs.Task.ConfigureAwait(false);
            }
        }
    }

    private sealed class GatedMessageHandler : HttpMessageHandler
    {
        private readonly string? expectedBearer;
        private readonly TaskCompletionSource<bool> releaseGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object gate = new object();
        private readonly List<(int Target, TaskCompletionSource<bool> Waiter)> waiters = new List<(int, TaskCompletionSource<bool>)>();
        private int startedCount;
        private int activeCount;
        private int maxActive;
        private bool bearerMismatch;

        public GatedMessageHandler(string? expectedBearer)
        {
            this.expectedBearer = expectedBearer;
        }

        public int MaxActive => Volatile.Read(ref maxActive);

        public bool AllRequestsHadExpectedBearer => !Volatile.Read(ref bearerMismatch);

        public void ReleaseAll() => releaseGate.TrySetResult(true);

        public async Task<bool> WaitForCountAsync(int target, TimeSpan timeout)
        {
            TaskCompletionSource<bool>? waiter;
            lock (gate)
            {
                if (startedCount >= target) return true;
                waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.Add((target, waiter));
            }

            Task done = await Task.WhenAny(waiter.Task, Task.Delay(timeout));
            return ReferenceEquals(done, waiter.Task);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (expectedBearer is not null)
            {
                if (request.Headers.Authorization is null
                    || !string.Equals(request.Headers.Authorization.Scheme, "Bearer", StringComparison.Ordinal)
                    || !string.Equals(request.Headers.Authorization.Parameter, expectedBearer, StringComparison.Ordinal))
                {
                    Volatile.Write(ref bearerMismatch, true);
                }
            }

            int active = Interlocked.Increment(ref activeCount);
            UpdateMax(ref maxActive, active);
            try
            {
                List<TaskCompletionSource<bool>>? notify = null;
                lock (gate)
                {
                    startedCount++;
                    for (int i = waiters.Count - 1; i >= 0; i--)
                    {
                        if (startedCount >= waiters[i].Target)
                        {
                            notify ??= new List<TaskCompletionSource<bool>>();
                            notify.Add(waiters[i].Waiter);
                            waiters.RemoveAt(i);
                        }
                    }
                }
                if (notify is not null)
                {
                    foreach (var w in notify) w.TrySetResult(true);
                }

                TaskCompletionSource<bool> cancelTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using CancellationTokenRegistration reg = cancellationToken.Register(() => cancelTcs.TrySetCanceled(cancellationToken));
                Task completed = await Task.WhenAny(releaseGate.Task, cancelTcs.Task).ConfigureAwait(false);
                await completed.ConfigureAwait(false);

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes(request.RequestUri!.AbsoluteUri))
                };
            }
            finally
            {
                Interlocked.Decrement(ref activeCount);
            }
        }

        private static void UpdateMax(ref int target, int candidate)
        {
            int initial;
            do
            {
                initial = Volatile.Read(ref target);
                if (candidate <= initial) return;
            }
            while (Interlocked.CompareExchange(ref target, candidate, initial) != initial);
        }
    }

    private sealed class IdentityCoordinateTransformer : ICoordinateTransformer
    {
        public ProjectedCoordinate Project(GeographicCoordinate coordinate, CrsReference targetCrs) =>
            new ProjectedCoordinate(coordinate.Longitude, coordinate.Latitude);

        public GeographicCoordinate Unproject(ProjectedCoordinate coordinate, CrsReference sourceCrs) =>
            new GeographicCoordinate(coordinate.Northing, coordinate.Easting);
    }
}
