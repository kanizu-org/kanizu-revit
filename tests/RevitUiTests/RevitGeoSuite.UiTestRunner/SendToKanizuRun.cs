using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace RevitGeoSuite.UiTestRunner;

/// <summary>
/// F1, Send to Kanizu: the GIS package with level and room indexes and no 3D Tiles goes to the
/// station folder as a new version, places its levels where a Cesium export does, says what changed
/// since the last send, and stops on audit errors until Send anyway. Step ids F1.*. Everything is
/// written under the run folder's station/ and kept in locals, so the scenario can share a Revit.
/// </summary>
internal sealed partial class GisStandardRun
{
    internal static string SendStamp(JsonNode? state) =>
        state?["linkStamp"]?.GetValue<string>() is { Length: > 0 } stamp
            ? stamp
            : throw new InvalidOperationException("Send state has no reviewed station link.");

    private async Task SendToKanizuSteps()
    {
        string station = Path.Combine(options.OutputFolder, "station");
        string? cesiumVersion = null;
        string? firstSend = null;
        await Step("F1.0", "A first send that fails after recording its folder leaves the model with no station folder", FailedFirstSend);

        await Step("F1.1", "Set up model and export to Cesium into a station folder in the run folder: the version a send compares with", async step =>
        {
            if ((await Inspect()).SetupLines.Length > 0)
            {
                await ApplySetup(step);
            }

            Stopwatch clock = Stopwatch.StartNew();
            CesiumRun? cesium = await ExportCesium(step, station);
            step.Note($"Cesium export took {clock.Elapsed.TotalSeconds:F1} s.");
            cesiumVersion = cesium?.PackageRoot;
            await Shell.GoToAsync("/gis-standard");
        });

        await Step("F1.2", "station.send.run writes GIS, levels.json and rooms.json, no tileset, and finds nothing changed since the Cesium export", async step =>
        {
            if (cesiumVersion == null)
            {
                step.NotRun("No Cesium version to compare with.");
                return;
            }

            int seq = host.LastEvent();
            JsonNode? state = await Shell.RpcAsync("station.send.getState", new { stationFolder = station });
            step.Note($"State: {state?.ToJsonString()}");
            step.Check(state?["folderKind"]?.GetValue<string>() == "station", "The Cesium export's folder reads as a station folder.");
            JsonNode? result = await Shell.JobAsync(
                "station.send.run",
                new { stationFolder = station, documentKey = state?["documentKey"]?.GetValue<string>() ?? string.Empty, linkStamp = SendStamp(state), confirmNewFolder = false },
                CesiumWait);
            firstSend = result?["versionFolder"]?.GetValue<string>();
            step.Note($"Send: {result?.ToJsonString()}");
            step.Note($"Transactions: {string.Join(" / ", host.EventsAfter(seq).Where(item => item.Kind == "commit"))}.");
            if (!step.Check(firstSend != null && Directory.Exists(firstSend), $"The new version exists ({firstSend})."))
            {
                return;
            }

            step.Check(result?["changesCounted"]?.GetValue<bool>() == true, "The changes were counted.");
            step.Check(result?["hasPrevious"]?.GetValue<bool>() == true, "It compares with the Cesium export's version.");
            step.Check(result?["elementsChanged"]?.GetValue<int>() == 0, $"Nothing changed since the Cesium export ({result?["elementsChanged"]} element(s); layers {result?["layers"]?.ToJsonString()}).");
            CheckSendPackage(step, firstSend!, cesiumVersion!);
        });

        await Step("F1.3", "The old Send link waits for confirmation and an explicit send reports no changes", async step =>
        {
            if (firstSend == null)
            {
                step.NotRun("No first send.");
                return;
            }

            int before = Versions(station).Length;
            bool blocked = await ReviewAndSend(step, station);
            if (!step.Check(!blocked, "The page sent without stopping: the copy has no audit errors after Set up model."))
            {
                await Shell.Button("Send anyway").ClickAsync();
            }

            if (!step.Check(await Shell.ShowsAsync(Shell.Text("Sent to Kanizu"), 300000), "The page shows 'Sent to Kanizu'."))
            {
                return;
            }

            step.Check(await Shell.ShowsAsync(Shell.Text("Nothing changed since the last send."), 5000), "It says nothing changed since the last send.");
            step.Check(Versions(station).Length == before + 1, $"One new version ({before} before, {Versions(station).Length} after).");
            step.Check(await Shell.Page.EvaluateAsync<string>("() => location.hash") == "#/sync/send", "The old address resolved to the Send tab.");
            await Shot(step, "F1-3-sent-nothing-changed");
        });

        await Step("F1.4", $"Change {PlatformType}'s category: the page stops on the audit error and sends nothing; Send anyway reports edited elements", async step =>
        {
            long typeId = FloorTypeId(PlatformType);
            if (!step.Check(typeId != 0, $"The model has a floor type {PlatformType}."))
            {
                return;
            }

            JsonObject fixture = host.Call("fixture", new { values = new[] { new { id = typeId, name = "gis_category", value = "walkway" } } });
            step.Note($"Fixture: {fixture["log"]?.ToJsonString()}.");
            int before = Versions(station).Length;
            bool blocked = await ReviewAndSend(step, station);
            FindingItem? finding = (await Inspect()).Findings.FirstOrDefault(item => item.FixTargetId == typeId);
            step.Note($"Finding: {finding?.Severity} {finding?.Message}");
            if (!step.Check(finding?.Severity == "error", "The changed category is an audit error on the platform floor type."))
            {
                return;
            }

            step.Check(blocked, "The page lists the audit errors instead of sending.");
            step.Check(Versions(station).Length == before, "No version was written.");
            await Shot(step, "F1-4-blocked");
            if (!blocked)
            {
                return;
            }

            await Shell.Button("Send anyway").ClickAsync();

            if (!step.Check(await Shell.ShowsAsync(Shell.Text("Sent to Kanizu"), 300000), "The page shows 'Sent to Kanizu'."))
            {
                return;
            }

            ILocator line = Shell.Text(new Regex(@"(\d+) element\(s\) changed since the last send: (\d+) added, (\d+) edited, (\d+) removed\."));
            if (step.Check(await Shell.ShowsAsync(line, 5000), "It counts the changed elements."))
            {
                string text = await line.First.InnerTextAsync();
                Match match = Regex.Match(text, @"(\d+) element\(s\) changed since the last send: (\d+) added, (\d+) edited, (\d+) removed\.");
                int edited = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
                step.Note(text);
                step.Check(edited > 0 && match.Groups[2].Value == "0" && match.Groups[4].Value == "0", "Only edits: the platform floors changed category, none was added or removed.");
            }

            step.Check(await Shell.ShowsAsync(Shell.Page.GetByRole(AriaRole.Cell, new() { Name = "Units", Exact = true }), 5000), "The Units row lists the edits.");
            int rows = await Shell.Page.Locator("table tbody tr").CountAsync();
            step.Check(rows == 1, $"Only the Units layer changed ({rows} layer row(s)): the category change touches the platform units and nothing else.");
            await Shot(step, "F1-4-sent-edits");
        });
        await Step("F1.5", "station.send.run refuses another model's key, and a second send while one runs; neither writes a version", async step =>
        {
            JsonNode? state = await Shell.RpcAsync("station.send.getState", new { stationFolder = station });
            string documentKey = state?["documentKey"]?.GetValue<string>() ?? string.Empty;
            int before = Versions(station).Length;
            string? refused = null;
            try
            {
                await Shell.JobAsync("station.send.run", new { stationFolder = station, documentKey = "path:C:\\NOT-THIS-MODEL.RVT", linkStamp = SendStamp(state), confirmNewFolder = false }, CesiumWait);
            }
            catch (Exception ex)
            {
                refused = ex.Message;
            }

            step.Check(refused?.Contains("Another model is active now", StringComparison.Ordinal) == true, $"A run with another model's key is refused as another model ({refused}).");
            step.Check(Versions(station).Length == before, "It wrote no version.");

            // The send makes its staging folder (revit/.tmp-*) as it starts, after taking the one-send
            // lock, so once that folder shows the first send is surely running.
            Task<JsonNode?> first = Shell.JobAsync("station.send.run", new { stationFolder = station, documentKey, linkStamp = SendStamp(state), confirmNewFolder = false }, CesiumWait);
            string revit = Path.Combine(station, "revit");
            bool started = false;
            for (int waited = 0; waited < 60000 && !first.IsCompleted; waited += 50)
            {
                if (Directory.EnumerateDirectories(revit, ".tmp-*").Any())
                {
                    started = true;
                    break;
                }

                await Task.Delay(50);
            }

            step.Check(started, "The first send started (its staging folder showed) before the second was asked for.");
            string? busy = null;
            try
            {
                await Shell.RpcAsync("station.send.run", new { stationFolder = station, documentKey, linkStamp = SendStamp(state), confirmNewFolder = false });
            }
            catch (Exception ex)
            {
                busy = ex.Message;
            }

            JsonNode? result = await first;
            step.Check(busy?.Contains("A send is already running", StringComparison.Ordinal) == true, $"A second run while the first is going is refused as busy ({busy}).");
            step.Check(result?["versionFolder"] != null, "The first run finished.");
            step.Check(Versions(station).Length == before + 1, $"Exactly one new version ({before} before, {Versions(station).Length} after).");
        });

        await Step("F1.6", "A send that fails after recording a new folder puts back the folder the model had and leaves nothing in the new one", async step =>
        {
            if (firstSend == null)
            {
                step.NotRun("No send to take the model folder's name from.");
                return;
            }

            JsonNode? state = await Shell.RpcAsync("station.send.getState", new { });
            string documentKey = state?["documentKey"]?.GetValue<string>() ?? string.Empty;
            string remembered = state?["stationFolder"]?.GetValue<string>() ?? string.Empty;
            if (!step.Check(SamePath(remembered, station), $"The model remembers the station folder ({remembered})."))
            {
                return;
            }

            // A file where this model's folder goes: the send records the new folder, exports, and
            // then cannot publish, so it must put the old folder back.
            string broken = Path.Combine(options.OutputFolder, "station-broken");
            string brokenRevit = Path.Combine(broken, "revit");
            Directory.CreateDirectory(brokenRevit);
            File.WriteAllText(Path.Combine(brokenRevit, Path.GetFileName(Path.GetDirectoryName(firstSend)!)), "Stands in for the model folder so the send cannot publish.");
            string? failed = null;
            try
            {
                await Shell.JobAsync("station.send.run", new { stationFolder = broken, documentKey, linkStamp = SendStamp(state), confirmNewFolder = true }, CesiumWait);
            }
            catch (Exception ex)
            {
                failed = ex.Message;
            }

            step.Check(failed != null, $"The send failed ({failed}).");
            step.Check(failed?.Contains("could not be pointed back", StringComparison.Ordinal) != true, "It did not say the folder could not be put back.");
            string now = (await Shell.RpcAsync("station.send.getState", new { }))?["stationFolder"]?.GetValue<string>() ?? string.Empty;
            step.Check(SamePath(now, station), $"The model points at its station folder again ({now}).");
            string[] left = Directory.GetDirectories(brokenRevit);
            step.Check(left.Length == 0, $"No version or staging folder was left in the failed folder ({string.Join(", ", left.Select(Path.GetFileName))}).");
        });

        await Step("F1.7", "rooms.json holds every placed room of the host and of the linked models the GIS export took", step =>
        {
            if (firstSend == null)
            {
                step.NotRun("No send to read rooms.json from.");
                return Task.CompletedTask;
            }

            CheckRoomIndex(step, firstSend, station);
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// F1.0: on a copy that records no station folder, a send into a new folder is cancelled once it
    /// has recorded that folder (or fails on its own after it). The model must record no folder
    /// afterwards, the new folder must hold no version, and one Undo takes back only the clearing.
    /// </summary>
    private async Task FailedFirstSend(StepResult step)
    {
        JsonNode? state = await Shell.RpcAsync("station.send.getState", new { });
        string remembered = state?["stationFolder"]?.GetValue<string>() ?? string.Empty;
        if (remembered.Length > 0)
        {
            step.NotRun($"The copy already records a station folder ({remembered}), so a send into a new folder is not its first.");
            return;
        }

        string first = Path.Combine(options.OutputFolder, "station-first");
        Directory.CreateDirectory(first);
        int seq = host.LastEvent();
        string handle = await Shell.StartJobAsync("station.send.run", new { stationFolder = first, documentKey = state?["documentKey"]?.GetValue<string>() ?? string.Empty, linkStamp = SendStamp(state), confirmNewFolder = true });
        bool recorded = false;
        bool cancelSent = false;
        JsonNode? job = null;
        for (DateTime end = DateTime.UtcNow + CesiumWait; DateTime.UtcNow < end; await Shell.Page.WaitForTimeoutAsync(200))
        {
            job = await Shell.JobStateAsync(handle);
            string jobState = job?["state"]?.GetValue<string>() ?? string.Empty;
            if (jobState is "completed" or "failed")
            {
                break;
            }

            recorded = recorded || host.EventsAfter(seq).Any(item => item.Kind == "commit" && item.Names.Contains(StationFolderTransaction));
            string? jobId = job?["jobId"]?.GetValue<string>();
            if (recorded && !cancelSent && jobId != null)
            {
                await Shell.RpcAsync("job.cancel", new { jobId });
                cancelSent = true;
                step.Note("The send recorded the folder; the run cancelled it.");
            }
        }

        List<RevitEvent> commits = host.EventsAfter(seq).Where(item => item.Kind == "commit").ToList();
        recorded = commits.Any(item => item.Names.Contains(StationFolderTransaction));
        step.Note($"Job: {job?.ToJsonString()}");
        step.Note($"Transactions: {string.Join(" / ", commits)}.");
        string jobEnd = job?["state"]?.GetValue<string>() ?? "no end";
        if (jobEnd == "completed")
        {
            step.NotRun("The send finished before the cancel landed, so nothing failed; the model now records station-first, and F1.1 records its own folder.");
            return;
        }

        if (!recorded)
        {
            step.NotRun($"The send ended ({jobEnd}: {job?["error"]}) before it recorded the folder, so there was nothing to clear.");
            return;
        }

        step.Check(jobEnd == "failed", $"The send failed or was cancelled ({job?["error"]}).");
        step.Check(job?["error"]?.ToString().Contains("still points at", StringComparison.Ordinal) != true, "It did not say the folder could not be cleared.");
        string now = (await Shell.RpcAsync("station.send.getState", new { }))?["stationFolder"]?.GetValue<string>() ?? string.Empty;
        step.Check(now.Length == 0, $"The model records no station folder again ({(now.Length == 0 ? "none" : now)}).");
        step.Check(Versions(first).Length == 0, $"The new folder holds no version ({string.Join(", ", Versions(first).Select(Path.GetFileName))}).");
        int folderCommits = commits.Count(item => item.Names.Contains(StationFolderTransaction));
        step.Check(folderCommits == 2, $"Two '{StationFolderTransaction}' transactions: the record and the clearing ({folderCommits}).");

        // One Undo takes back the clearing only, so the model points at the failed folder again; Redo clears it.
        if (UndoOrRedo(step, "undo", StationFolderTransaction))
        {
            string afterUndo = (await Shell.RpcAsync("station.send.getState", new { }))?["stationFolder"]?.GetValue<string>() ?? string.Empty;
            step.Check(SamePath(afterUndo, first), $"After one Undo the model records the folder the send had recorded ({afterUndo}).");
            UndoOrRedo(step, "redo", StationFolderTransaction);
            string afterRedo = (await Shell.RpcAsync("station.send.getState", new { }))?["stationFolder"]?.GetValue<string>() ?? string.Empty;
            step.Check(afterRedo.Length == 0, $"After Redo it records none again ({(afterRedo.Length == 0 ? "none" : afterRedo)}).");
        }
    }

    private const string StationFolderTransaction = "Save Station Folder";

    /// <summary>
    /// F1.7: rooms.json against the test host's count of placed rooms with a boundary, the host's and
    /// each link's the GIS export took (the links its gis-model.json lists). With no loaded link, the
    /// link part is NOT RUN and says so.
    /// </summary>
    private void CheckRoomIndex(StepResult step, string send, string station)
    {
        JsonArray rooms = JsonNode.Parse(File.ReadAllText(Path.Combine(send, "tiles", "rooms.json")))!["rooms"]!.AsArray();
        Dictionary<string, int> byLink = rooms
            .GroupBy(room => room!["sourceLinkInstanceUniqueId"]?.GetValue<string>() ?? string.Empty)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        JsonObject model = host.Call("rooms", new { });
        int hostRooms = model["host"]!.GetValue<int>();
        step.Check(byLink.GetValueOrDefault(string.Empty) == hostRooms, $"Host rooms: {byLink.GetValueOrDefault(string.Empty)} in rooms.json, {hostRooms} placed in the model.");

        JsonArray links = model["links"]?.AsArray() ?? new JsonArray();
        string[] modelFiles = Directory.Exists(Path.Combine(station, "gis-models")) ? Directory.GetFiles(Path.Combine(station, "gis-models"), "*.gis-model.json") : Array.Empty<string>();
        JsonArray? listed = modelFiles.Length == 1 ? JsonNode.Parse(File.ReadAllText(modelFiles[0]))?["links"]?.AsArray() : null;
        HashSet<string> taken = new((listed ?? new JsonArray()).Select(link => link?["uniqueId"]?.GetValue<string>() ?? string.Empty), StringComparer.OrdinalIgnoreCase);
        step.Note($"Links in the model: {links.ToJsonString()}; gis-model.json ({modelFiles.Length} file(s)) lists {(listed == null ? "none" : listed.ToJsonString())}.");
        if (!links.Any(link => link?["loaded"]?.GetValue<bool>() == true))
        {
            step.Note("Linked rooms: NOT RUN. The copy has no loaded linked model.");
            step.Check(byLink.Keys.All(key => key.Length == 0), "rooms.json has no linked rooms either.");
            return;
        }

        if (listed == null)
        {
            step.Note("Linked rooms: NOT RUN. gis-model.json lists no links, so the export took the profile's own link choice, which the run cannot read.");
            return;
        }

        foreach (JsonNode? link in links)
        {
            string uniqueId = link!["uniqueId"]!.GetValue<string>();
            int expected = taken.Contains(uniqueId) && link["loaded"]!.GetValue<bool>() ? link["rooms"]!.GetValue<int>() : 0;
            step.Check(byLink.GetValueOrDefault(uniqueId) == expected,
                $"{link["name"]}: {byLink.GetValueOrDefault(uniqueId)} room(s) in rooms.json, {expected} expected ({(taken.Contains(uniqueId) ? "the GIS export took it" : "not taken")}).");
        }
    }

    private async Task<bool> ReviewAndSend(StepResult step, string station)
    {
        // Unmount any previous result before opening the old shortcut again.
        await Shell.GoToAsync("/project");
        ILocator panel = Shell.Page.GetByTestId("send-panel");
        await panel.WaitForAsync(new() { State = WaitForSelectorState.Detached });
        int before = Versions(station).Length;
        await Shell.GoToAsync("/send/now");
        await panel.GetByText("Nothing has been sent").First.WaitForAsync();
        await Microsoft.Playwright.Assertions.Expect(panel.Locator("span[title]").Filter(new() { HasText = station }))
            .ToHaveAttributeAsync("title", station, new() { Timeout = 60000 });
        ILocator send = Shell.Page.GetByTestId("continue-bar").GetByRole(AriaRole.Button, new() { Name = "Send", Exact = true });
        await Microsoft.Playwright.Assertions.Expect(send).ToBeEnabledAsync(new() { Timeout = 60000 });
        if (!step.Check(Versions(station).Length == before, "Opening the old address wrote no station version."))
        {
            throw new InvalidOperationException("Unexpected publication before pressing Send.");
        }

        await send.ClickAsync();
        ILocator blocked = Shell.Text(new Regex(@"The audit found \d+ error\(s\)\. Nothing was sent\."));
        await blocked.Or(Shell.Text("Sent to Kanizu")).First.WaitForAsync(new() { Timeout = 300000 });
        return await blocked.IsVisibleAsync();
    }

    private static string[] Versions(string station)
    {
        string revit = Path.Combine(station, "revit");
        return Directory.Exists(revit)
            ? Directory.GetDirectories(revit).SelectMany(Directory.GetDirectories).Where(path => !Path.GetFileName(path).StartsWith('.')).ToArray()
            : Array.Empty<string>();
    }

    /// <summary>
    /// The send's package against the Cesium export's: no tileset, the index files there, every GIS
    /// level in levels.json under the same key and UniqueId, at the same height above TP within 1 cm.
    /// </summary>
    private static void CheckSendPackage(StepResult step, string send, string cesium)
    {
        step.Check(!File.Exists(Path.Combine(send, "tiles", "tileset.json")), "No tileset.json.");
        step.Check(Directory.GetFiles(send, "*.glb", SearchOption.AllDirectories).Length == 0, "No GLB.");
        step.Check(Directory.GetFiles(Path.Combine(send, "gis"), "*.gpkg").Length > 0, "A GeoPackage in gis/.");
        JsonNode manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(send, "cesium-package.json")))!;
        JsonNode cesiumManifest = JsonNode.Parse(File.ReadAllText(Path.Combine(cesium, "cesium-package.json")))!;
        step.Check(manifest["tiles"]?["tileset"] == null && manifest["tiles"]?["levels"]?.GetValue<string>() == "tiles/levels.json" && manifest["tiles"]?["rooms"]?.GetValue<string>() == "tiles/rooms.json",
            $"The manifest lists levels and rooms and no tileset ({manifest["tiles"]?.ToJsonString()}).");
        step.Check(manifest["export"] == null, "No export section: no tiles were exported.");
        step.Check(manifest["source"]?["modelId"]?.ToString() == cesiumManifest["source"]?["modelId"]?.ToString(), "The same model id as the Cesium export, so Kanizu reads it as a new version of the same model.");

        double sendBase = manifest["anchor"]?["orthometricHeightMeters"]?.GetValue<double>() ?? double.NaN;
        double cesiumBase = cesiumManifest["anchor"]?["orthometricHeightMeters"]?.GetValue<double>() ?? double.NaN;
        JsonArray sendLevels = JsonNode.Parse(File.ReadAllText(Path.Combine(send, "tiles", "levels.json")))!["levels"]!.AsArray();
        JsonArray cesiumLevels = JsonNode.Parse(File.ReadAllText(Path.Combine(cesium, "tiles", "levels.json")))!["levels"]!.AsArray();
        JsonArray levelMap = manifest["levelMap"]?.AsArray() ?? new JsonArray();
        step.Check(levelMap.Count > 0 && levelMap.Count == sendLevels.Count, $"levels.json has one level per levelMap entry ({sendLevels.Count} levels, {levelMap.Count} entries).");
        int matched = 0;
        foreach (JsonNode? entry in levelMap)
        {
            string key = entry!["tilesLevelKey"]!.GetValue<string>();
            JsonNode? mine = sendLevels.FirstOrDefault(level => level!["levelKey"]!.GetValue<string>() == key);
            JsonNode? theirs = cesiumLevels.FirstOrDefault(level => level!["levelKey"]!.GetValue<string>() == key);
            if (!step.Check(mine != null, $"Level {key} is in levels.json."))
            {
                continue;
            }

            double height = sendBase + mine!["levelElevationMeters"]!.GetValue<double>();
            if (theirs == null)
            {
                step.Note($"{key}: {height:F3} m; the Cesium export has no element on it.");
                continue;
            }

            double cesiumHeight = cesiumBase + theirs["levelElevationMeters"]!.GetValue<double>();
            bool sameIds = theirs["levelUniqueIds"]!.AsArray().Select(id => id!.GetValue<string>()).Contains(mine["levelUniqueIds"]![0]!.GetValue<string>());
            step.Check(sameIds && Math.Abs(height - cesiumHeight) < 0.01,
                $"{key}: {height:F3} m above TP, Cesium {cesiumHeight:F3} m; {mine["elementCount"]} GIS feature(s); same UniqueId {sameIds}.");
            matched++;
        }

        step.Check(matched > 0, $"{matched} level(s) compared with the Cesium export.");
    }
}
