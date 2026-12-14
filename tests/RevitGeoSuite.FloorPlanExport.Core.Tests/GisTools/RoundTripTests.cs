using System;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.GisTools;

/// <summary>
/// The round trip's state (build list H1) read from a copy of the link contract's sample station,
/// the same answers Kanizu's <c>round_trip</c> test gives for that folder.
/// </summary>
public sealed class RoundTripTests
{
    private const string Model = "8d7f3c1e-0000-4000-8000-000000000001";
    private const string Folder = "tokyo-station-8d7f3c1e";
    private const string First = "revit/tokyo-station-8d7f3c1e/20261108T120000Z-130617a7";
    private const string Second = "revit/tokyo-station-8d7f3c1e/20261109T090000Z-11111111";

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string entry in Directory.GetFileSystemEntries(from))
        {
            string target = Path.Combine(to, Path.GetFileName(entry));
            if (Directory.Exists(entry))
            {
                CopyDir(entry, target);
            }
            else
            {
                File.Copy(entry, target);
            }
        }
    }

    /// <summary>A copy of the sample station: one model with one export, never applied.</summary>
    private static string Station(string name)
    {
        string dir = Path.Combine(Path.GetTempPath(), "rgs-round-trip", name);
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }

        CopyDir(SampleStation(), dir);
        return dir;
    }

    private static string SampleStation()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current != null && !File.Exists(Path.Combine(current.FullName, "RevitGeoSuite.sln")))
        {
            current = current.Parent;
        }

        Assert.NotNull(current);
        return Path.Combine(current!.FullName, "tests", "Fixtures", "Conformance", "station");
    }

    /// <summary>A second export of the model, a day after the first.</summary>
    private static void ExportAgain(string station)
    {
        CopyDir(Path.Combine(station, First.Replace('/', Path.DirectorySeparatorChar)), Path.Combine(station, Second.Replace('/', Path.DirectorySeparatorChar)));
        string manifest = Path.Combine(station, Second.Replace('/', Path.DirectorySeparatorChar), "cesium-package.json");
        string text = File.ReadAllText(manifest);
        string updated = text.Replace("2026-11-08T12:00:00Z", "2026-11-09T09:00:00Z");
        Assert.NotEqual(text, updated);
        File.WriteAllText(manifest, updated);
    }

    /// <summary>The drift file a GIS apply of <paramref name="applied"/> writes, with <paramref name="rows"/> GDB edits waiting.</summary>
    private static void Applied(string station, string applied, int rows, int version = GisDrift.Version)
    {
        JArray entries = new();
        for (int i = 0; i < rows; i++)
        {
            entries.Add(new JObject
            {
                ["revitKey"] = "model|u-" + i + "|0",
                ["uniqueId"] = "u-" + i,
                ["layer"] = "unit",
                ["field"] = "name",
                ["gdb"] = "edited",
            });
        }

        string text = new JObject
        {
            ["schema"] = GisDrift.Schema,
            ["version"] = version,
            ["model"] = Model,
            ["appliedVersion"] = applied,
            ["rows"] = entries,
        }.ToString();
        string dir = Path.Combine(station, GisDrift.Folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, GisDrift.FileName(Model)), text, new UTF8Encoding(false));
    }

    private static RoundTripState[] States(string station)
    {
        var states = new System.Collections.Generic.List<RoundTripState>();
        foreach (RoundTripModel model in RoundTrip.Models(station))
        {
            Assert.Equal((Model, Folder), (model.Model, model.Folder));
            states.Add(model.State);
        }

        return states.ToArray();
    }

    [Fact]
    public void EachModelReadsItsStateFromItsNewestExportAndItsDriftFile()
    {
        string dir = Station("states");
        Assert.Equal(new[] { RoundTripState.RevitAhead }, States(dir));

        Applied(dir, First, 0);
        Assert.Equal(new[] { RoundTripState.InSync }, States(dir));

        Applied(dir, First, 2);
        Assert.Equal(new[] { RoundTripState.GdbAhead }, States(dir));

        ExportAgain(dir);
        Assert.Equal(new[] { RoundTripState.BothChanged }, States(dir));

        Applied(dir, First, 0);
        Assert.Equal(new[] { RoundTripState.RevitAhead }, States(dir));

        Applied(dir, Second, 0);
        Assert.Equal(new[] { RoundTripState.InSync }, States(dir));
    }

    [Fact]
    public void ADriftFileThatCannotBeTrustedBlocksItsModel()
    {
        string dir = Station("blocked");
        Applied(dir, "revit/tokyo-station-8d7f3c1e/20261101T000000Z-gone0000", 0);
        Assert.Equal(new[] { RoundTripState.Blocked }, States(dir));

        string path = Path.Combine(dir, GisDrift.Folder, GisDrift.FileName(Model));
        File.WriteAllText(path, "{ not json");
        Assert.Equal(new[] { RoundTripState.Blocked }, States(dir));

        Applied(dir, First, 0);
        string text = File.ReadAllText(path);
        string newer = text.Replace("\"version\": " + GisDrift.Version, "\"version\": " + (GisDrift.Version + 1));
        Assert.NotEqual(text, newer);
        File.WriteAllText(path, newer);
        Assert.Equal(new[] { RoundTripState.Blocked }, States(dir));

        // Malformed drift payloads that Rust's serde_json rejects must also block here (never report InSync).
        string[] malformed =
        {
            $"{{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"model\":\"{Model}\",\"appliedVersion\":\"{First}\",\"rows\":\"corrupt\"}}",
            $"{{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"model\":\"{Model}\",\"appliedVersion\":\"{First}\",\"rows\":[null]}}",
            $"{{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"model\":\"{Model}\",\"appliedVersion\":\"{First}\",\"rows\":[],\"shapes\":\"corrupt\"}}",
            $"{{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"model\":\"{Model}\",\"appliedVersion\":\"{First}\",\"rows\":[],\"epsg\":\"6677\"}}",
            $"{{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"model\":\"{Model}\",\"appliedVersion\":\"{First}\",\"rows\":[],\"shapes\":[{{\"edit\":\"reshaped\",\"outline\":{{\"type\":\"Polygon\",\"coordinates\":[[[true,0],[1,0],[1,1],[0,0]]]}}}}]}}",
            $"{{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"model\":\"{Model}\",\"appliedVersion\":\"{First}\",\"rows\":[]}} trailing",
        };
        foreach (string payload in malformed)
        {
            File.WriteAllText(path, payload, new UTF8Encoding(false));
            Assert.Equal(new[] { RoundTripState.Blocked }, States(dir));
        }
    }

    private static string Local(string station, string relative) =>
        Path.Combine(station, relative.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>
    /// Kanizu's <c>missing_base_blocks_round_trip_and_sync_prepare_unless_explicitly_overridden</c>:
    /// an applied export older than the newest is the next apply's base, so it blocks the model
    /// unless its manifest still reads and lists GeoPackages that are on disk.
    /// </summary>
    [Fact]
    public void AnOlderBaseWithoutItsManifestOrGeoPackagesBlocksItsModel()
    {
        string dir = Station("older-base");
        ExportAgain(dir);
        Applied(dir, First, 1);
        Assert.Equal(new[] { RoundTripState.BothChanged }, States(dir));

        string first = Local(dir, First);
        string manifest = Path.Combine(first, "cesium-package.json");
        string original = File.ReadAllText(manifest);
        void Base(string text) => File.WriteAllText(manifest, text, new UTF8Encoding(false));
        string Edited(Action<JObject> edit)
        {
            JObject root = JObject.Parse(original);
            edit(root);
            return root.ToString();
        }

        void AssertBlocked(string because)
        {
            RoundTripState[] states = States(dir);
            Assert.True(states.Length == 1 && states[0] == RoundTripState.Blocked, because + ": " + string.Join(", ", states));
            Base(original);
            Assert.Equal(new[] { RoundTripState.BothChanged }, States(dir));
        }

        string geoPackage = Path.Combine(first, "gis", "tokyo-station.gpkg");
        File.Move(geoPackage, geoPackage + ".gone");
        Assert.Equal(new[] { RoundTripState.Blocked }, States(dir));
        File.Move(geoPackage + ".gone", geoPackage);
        Assert.Equal(new[] { RoundTripState.BothChanged }, States(dir));

        File.Delete(manifest);
        AssertBlocked("an empty base folder");

        Base("{ not valid json");
        AssertBlocked("a corrupt base manifest");

        Base(Edited(root => root.Remove("gis")));
        AssertBlocked("a base manifest without a gis section");

        Base(Edited(root => root["gis"]!["artifacts"] = new JArray(new JObject { ["path"] = "gis/tokyo-station.shp" })));
        AssertBlocked("a base manifest that lists no GeoPackage");

        Base(Edited(root => root["gis"]!["artifacts"] = new JArray(new JObject { ["path"] = "../20261109T090000Z-11111111/gis/tokyo-station.gpkg" })));
        AssertBlocked("a base GeoPackage path that leaves its version folder");

        Base(Edited(root => root["source"]!["modelRole"] = "showcase"));
        AssertBlocked("a showcase base");

        Base(Edited(root => root["schema"] = "kanizu.other"));
        AssertBlocked("a base of another schema");
    }

    [Fact]
    public void TheNewestExportAsBaseNeedsNoGeoPackageCheck()
    {
        // Kanizu opens the applied export without its GIS when it is the newest one.
        string dir = Station("current-base");
        Applied(dir, First, 0);
        File.Delete(Path.Combine(Local(dir, First), "gis", "tokyo-station.gpkg"));
        Assert.Equal(new[] { RoundTripState.InSync }, States(dir));

        Applied(dir, First, 2);
        Assert.Equal(new[] { RoundTripState.GdbAhead }, States(dir));
    }

    [Fact]
    public void AnAppliedVersionPathThatIsNotSafelyInsideTheStationBlocksItsModel()
    {
        string dir = Station("unsafe-base");
        ExportAgain(dir);

        Applied(dir, First.Replace('/', '\\'), 0);
        Assert.Equal(new[] { RoundTripState.RevitAhead }, States(dir));

        Applied(dir, "revit/tokyo-station-8d7f3c1e/../tokyo-station-8d7f3c1e/20261108T120000Z-130617a7", 0);
        Assert.Equal(new[] { RoundTripState.Blocked }, States(dir));

        Applied(dir, "./" + First, 0);
        Assert.Equal(new[] { RoundTripState.Blocked }, States(dir));

        Applied(dir, Path.GetFullPath(Local(dir, First)), 0);
        Assert.Equal(new[] { RoundTripState.Blocked }, States(dir));
    }

    [Fact]
    public void AStationTakesItsModelsWorstState()
    {
        RoundTripModel ModelOf(RoundTripState state) => new(string.Empty, string.Empty, state);
        RoundTripState? StationOf(params RoundTripState[] states)
        {
            var models = new RoundTripModel[states.Length];
            for (int i = 0; i < states.Length; i++)
            {
                models[i] = ModelOf(states[i]);
            }

            return RoundTrip.Station(models);
        }

        Assert.Null(StationOf());
        Assert.Equal(RoundTripState.InSync, StationOf(RoundTripState.InSync, RoundTripState.InSync));
        Assert.Equal(RoundTripState.RevitAhead, StationOf(RoundTripState.InSync, RoundTripState.RevitAhead));
        Assert.Equal(RoundTripState.GdbAhead, StationOf(RoundTripState.GdbAhead, RoundTripState.InSync));
        Assert.Equal(RoundTripState.BothChanged, StationOf(RoundTripState.RevitAhead, RoundTripState.GdbAhead));
        Assert.Equal(RoundTripState.BothChanged, StationOf(RoundTripState.BothChanged, RoundTripState.InSync));
        Assert.Equal(RoundTripState.Blocked, StationOf(RoundTripState.BothChanged, RoundTripState.Blocked));
    }

    [Fact]
    public void AMissingRevitFolderHasNoStateAndOneThatCannotBeListedIsBlocked()
    {
        string missing = Path.Combine(Path.GetTempPath(), "rgs-round-trip", "missing");
        Directory.CreateDirectory(missing);
        Assert.Empty(RoundTrip.Models(missing));
        Assert.Null(RoundTrip.Station(RoundTrip.Models(missing)));

        string blocked = Path.Combine(Path.GetTempPath(), "rgs-round-trip", "blocked-list");
        if (Directory.Exists(blocked))
        {
            Directory.Delete(blocked, recursive: true);
        }

        Directory.CreateDirectory(blocked);
        File.WriteAllText(Path.Combine(blocked, "revit"), "not a folder");
        RoundTripModel model = Assert.Single(RoundTrip.Models(blocked));
        Assert.Equal((string.Empty, string.Empty, RoundTripState.Blocked), (model.Model, model.Folder, model.State));
        Assert.Equal(RoundTripState.Blocked, RoundTrip.Station(RoundTrip.Models(blocked)));
    }
}
