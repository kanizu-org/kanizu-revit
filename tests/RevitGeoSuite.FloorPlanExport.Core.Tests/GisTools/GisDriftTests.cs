using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using Xunit;
using static RevitGeoSuite.FloorPlanExport.Core.Tests.GisTools.GisToolsFixtures;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.GisTools;

public sealed class GisDriftTests
{
    private static JObject Entry(
        string field,
        string? gdb,
        string layer = "unit",
        string revit = "",
        string? @base = null,
        string parameter = "",
        string binding = "",
        bool conflict = false,
        string uniqueId = "u-1",
        string label = "改札") =>
        new()
        {
            ["revitKey"] = $"model|{uniqueId}|0",
            ["uniqueId"] = uniqueId,
            ["layer"] = layer,
            ["field"] = field,
            ["parameter"] = parameter,
            ["guid"] = "",
            ["binding"] = binding,
            ["label"] = label,
            ["revit"] = revit,
            ["gdb"] = gdb is null ? JValue.CreateNull() : new JValue(gdb),
            ["base"] = @base ?? revit,
            ["conflict"] = conflict,
        };

    private static string Text(IEnumerable<JObject> rows, string schema = GisDrift.Schema, int version = GisDrift.Version) =>
        new JObject
        {
            ["schema"] = schema,
            ["version"] = version,
            ["model"] = "abc",
            ["appliedVersion"] = "v/2",
            ["rows"] = new JArray(rows),
        }.ToString();

    /// <summary>Parameter values by (unique id, parameter, binding); a missing key is a missing parameter.</summary>
    private static Func<string, string, string, string?> Model(Dictionary<(string, string, string), string> values) =>
        (uniqueId, parameter, binding) => values.TryGetValue((uniqueId, parameter, binding), out string? value) ? value : null;

    [Fact]
    public void ReadsRowsAndTakesTheUniqueIdFromTheKeyWhenMissing()
    {
        JObject row = Entry("name", "北改札");
        row.Remove("uniqueId");

        GisDriftFile parsed = GisDrift.Parse(Text(new[] { row, Entry("alt_name", null) }));

        Assert.Equal("abc", parsed.Model);
        Assert.Equal("v/2", parsed.AppliedVersion);
        Assert.Equal("u-1", parsed.Rows[0].UniqueId);
        Assert.Equal("北改札", parsed.Rows[0].Gdb);
        Assert.Equal("", parsed.Rows[1].Gdb);
    }

    [Fact]
    public void KeepsDateLikeTextAsWritten()
    {
        GisDriftFile parsed = GisDrift.Parse(Text(new[] { Entry("name", "2026-11-08T12:00:00Z") }));

        Assert.Equal("2026-11-08T12:00:00Z", parsed.Rows[0].Gdb);
    }

    [Fact]
    public void RefusesAnotherSchemaOrVersion()
    {
        Assert.Throws<FormatException>(() => GisDrift.Parse(Text(Array.Empty<JObject>(), schema: "kanizu.link")));
        Assert.Throws<FormatException>(() => GisDrift.Parse(Text(Array.Empty<JObject>(), version: 2)));
        Assert.Throws<FormatException>(() => GisDrift.Parse("not json"));
    }

    [Fact]
    public void ReadsVersionOneOnlyAsAnInteger()
    {
        string text = Text(new[] { Entry("name", "北") });
        Assert.Contains("\"version\": 1,", text);
        Assert.Equal("北", GisDrift.Parse(text).Rows[0].Gdb);

        // Kanizu reads the version as a u32 and refuses 1.0; so does this.
        string decimalVersion = text.Replace("\"version\": 1,", "\"version\": 1.0,");
        Assert.Contains("1.0", decimalVersion);
        FormatException error = Assert.Throws<FormatException>(() => GisDrift.Parse(decimalVersion));
        Assert.Contains("version 1.0", error.Message);
        Assert.Throws<FormatException>(() => GisDrift.Parse(text.Replace("\"version\": 1,", "\"version\": \"1\",")));
    }

    [Fact]
    public void AStationCategoryCodeIsWrittenAsItsRevitCategoryAndItsSideOfTheGates()
    {
        JObject inside = Entry("category", "walkway_sta", revit: "walkway");
        inside["gdbCategory"] = "walkway";
        inside["gdbRestriction"] = "rachi_nai";
        JObject store = Entry("category", "store", revit: "ticket office", uniqueId: "u-2");
        store["gdbCategory"] = "retail";
        JObject wrongSide = Entry("category", "walkway_sta", revit: "walkway", uniqueId: "u-3");
        wrongSide["gdbCategory"] = "walkway";
        wrongSide["gdbRestriction"] = "rachi_nai";
        var model = Model(new Dictionary<(string, string, string), string>
        {
            [("u-1", "category", "instance")] = "room",
            [("u-1", "gis_restriction", "type")] = "rachi_nai",
            [("u-2", "category", "instance")] = "ticketing",
            [("u-2", "gis_restriction", "type")] = "",
            [("u-3", "category", "instance")] = "walkway",
            [("u-3", "gis_restriction", "type")] = "rachi_gai",
            [("u-4", "category", "instance")] = "room",
            [("u-4", "gis_restriction", "type")] = "RACHI-NAI",
        });
        JObject spelled = Entry("category", "walkway_sta", revit: "walkway", uniqueId: "u-4");
        spelled["gdbCategory"] = "walkway";
        spelled["gdbRestriction"] = "rachi_nai";

        var (changes, problems) = GisDrift.Plan(GisDrift.Parse(Text(new[] { inside, store, wrongSide, spelled })), model, Standard);

        Assert.Equal(
            new[] { ("u-1", "category", "walkway"), ("u-2", "category", "retail"), ("u-4", "category", "walkway") },
            changes.Select(change => (change.UniqueId, change.Parameter, change.NewValue)));
        string problem = Assert.Single(problems);
        Assert.Contains("rachi_nai", problem);
        Assert.Contains("floor type", problem);
    }

    [Fact]
    public void WaitingCountsEveryRowTheModelDoesNotMatchYet()
    {
        var model = Model(new Dictionary<(string, string, string), string>
        {
            [("u-1", "name", "instance")] = "北改札",
            [("u-2", "name", "instance")] = "南改札",
        });
        JObject[] rows =
        {
            Entry("name", "北改札", uniqueId: "u-1"),
            Entry("name", "東改札", uniqueId: "u-2"),
            Entry("name", "西改札", uniqueId: "u-gone"),
            Entry("height", "3", uniqueId: "u-1"),
        };

        var (changes, problems) = GisDrift.Plan(GisDrift.Parse(Text(rows)), model, Standard);

        Assert.Equal(3, GisDrift.Waiting(changes, problems, ShapePlan.Empty));
        Assert.Equal(0, GisDrift.Waiting(Array.Empty<GisDriftChange>(), Array.Empty<string>(), ShapePlan.Empty));
    }

    [Fact]
    public void ReadsAFileWrittenByKanizu()
    {
        // Written by Kanizu's DriftFile::save; see tests/Fixtures/Conformance/gis-drift/README.md.
        string path = Path.Combine(Path.GetDirectoryName(SourceFile())!, "..", "..", "Fixtures", "Conformance", "gis-drift", "8d7f3c1e-0000.gis-drift.json");
        GisDriftFile file = GisDrift.Read(path);
        Assert.Equal("8d7f3c1e-0000", file.Model);
        Assert.Equal("revit/lumine-8d7f3c1e/20261110T000000Z-aaaaaaaa", file.AppliedVersion);
        Assert.Equal(GisDrift.FileName(file.Model), Path.GetFileName(path));
        Assert.Equal(8, file.Rows.Count);
        Assert.Equal("", file.Rows[1].Revit);
        Assert.Equal("", file.Rows[5].Gdb);
        Assert.Equal(("walkway", "rachi_gai"), (file.Rows[4].GdbCategory, file.Rows[4].GdbRestriction));
        Assert.Equal(("", ""), (file.Rows[0].GdbCategory, file.Rows[0].GdbRestriction));
        var model = Model(new Dictionary<(string, string, string), string>
        {
            [("u-1", "name", "instance")] = "改札",
            [("u-1", "short_name", "instance")] = "",
            [("u-1", "kanizu_shop_hours", "type")] = "9-21",
            [("u-2", "category", "instance")] = "retail",
            [("u-2", "gis_restriction", "type")] = "rachi_gai",
            [("u-3", "name", "instance")] = "店舗",
            [("lvl", "ordinal", "instance")] = "1",
        });

        var (changes, problems) = GisDrift.Plan(file, model, Standard);

        Assert.Equal(
            new[]
            {
                "u-1 name 改札>北改札 -",
                "u-1 short_name >北 -",
                "u-1 kanizu_shop_hours 9-21>10-20 -",
                "u-2 category retail>walkway conflict",
                "u-3 name 店舗> -",
                "lvl ordinal 1>2 -",
            },
            changes.Select(change => $"{change.UniqueId} {change.Parameter} {change.OldValue}>{change.NewValue} {(change.Conflict ? "conflict" : "-")}"));
        // restrict (employeesonly to private) and level_id are listed for a change by hand.
        Assert.Equal(2, problems.Count);
        Assert.All(problems, problem => Assert.Contains("by hand", problem));
        Assert.Contains("restrict", problems[0]);
    }

    [Fact]
    public void ReadsTheShapeEditsKanizuWrote()
    {
        // The same file as ReadsAFileWrittenByKanizu: its shapes cover each shape edit.
        string path = Path.Combine(Path.GetDirectoryName(SourceFile())!, "..", "..", "Fixtures", "Conformance", "gis-drift", "8d7f3c1e-0000.gis-drift.json");
        GisDriftFile file = GisDrift.Read(path);

        Assert.Equal(6677, file.Epsg);
        Assert.Equal(
            new[]
            {
                "reshaped u-1  - 1",
                "split u-4 8d7f3c1e-0000|u-4|0 keeps 1",
                "split u-4 8d7f3c1e-0000|u-4|0 - 1",
                "merged u-5 8d7f3c1e-0000|u-5|0 keeps 1",
                "merged u-6 8d7f3c1e-0000|u-5|0 - 0",
                "handDrawn   - 1",
                "deleted u-7  - 0",
                "moved u-8  - 1",
            },
            file.Shapes.Select(shape => $"{shape.Edit} {shape.UniqueId} {shape.Group} {(shape.Keeps ? "keeps" : "-")} {shape.Outline.Count}"));
        Assert.Equal(new[] { GisDrift.Reshaped, GisDrift.Split, GisDrift.Merged, GisDrift.HandDrawn, GisDrift.Deleted, GisDrift.Moved },
            file.Shapes.Select(shape => shape.Edit).Distinct());

        // Both pieces of the split still carry the key of the floor they were cut from.
        Assert.All(file.Shapes.Where(shape => shape.Edit == GisDrift.Split), shape => Assert.Equal("8d7f3c1e-0000|u-4|0", shape.RevitKey));
        Assert.Equal("", file.Shapes[5].RevitKey);
        Assert.Equal("コインロッカー", file.Shapes[5].Label);
        Assert.Equal(("lvl-1f", ""), (file.Shapes[0].LevelId, file.Shapes[6].LevelId));

        // Outlines are in the model's project CRS: the split's second piece, outer ring first.
        var ring = file.Shapes[2].Outline[0][0];
        Assert.Equal((-5875.0, -35000.0), ring[0]);
        Assert.Equal((-5870.0, -34990.0), ring[2]);
        Assert.Equal(5, ring.Count);
    }

    [Fact]
    public void AFileWithoutShapesHasNone()
    {
        GisDriftFile parsed = GisDrift.Parse(Text(new[] { Entry("name", "北") }));

        Assert.Equal(0, parsed.Epsg);
        Assert.Empty(parsed.Shapes);
    }

    [Fact]
    public void AMultiPolygonOutlineReadsAsEachOfItsPolygons()
    {
        JObject root = JObject.Parse(Text(Array.Empty<JObject>()));
        root["epsg"] = 6677;
        root["shapes"] = new JArray(new JObject
        {
            ["edit"] = "reshaped",
            ["revitKey"] = "model|u-9|0",
            ["layer"] = "unit",
            ["outline"] = JObject.Parse("{\"type\":\"MultiPolygon\",\"coordinates\":[[[[0,0],[1,0],[1,1],[0,0]]],[[[5,5],[6,5],[6,6],[5,5]]]]}"),
        });

        GisDriftShape shape = Assert.Single(GisDrift.Parse(root.ToString()).Shapes);

        Assert.Equal("u-9", shape.UniqueId);
        Assert.Equal(2, shape.Outline.Count);
        Assert.Equal((5.0, 5.0), shape.Outline[1][0][0]);
    }

    private static string SourceFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    [Fact]
    public void FileNameMatchesKanizus()
    {
        Assert.Equal("0f3a-B2.gis-drift.json", GisDrift.FileName("0f3a-B2"));
        Assert.Equal("a_b_c.gis-drift.json", GisDrift.FileName("a b|c"));
        Assert.Equal("____.gis-drift.json", GisDrift.FileName("新宿駅_"));
        Assert.Equal("0f3a", GisDrift.ModelKey(" 0F3A "));
    }

    [Fact]
    public void ReadsAFileWithAByteOrderMark()
    {
        string folder = Path.Combine(Path.GetTempPath(), "rgs-drift-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string path = Path.Combine(folder, GisDrift.FileName("abc"));
            byte[] body = new UTF8Encoding(false).GetBytes(Text(new[] { Entry("name", "北") }));
            File.WriteAllBytes(path, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(body).ToArray());

            Assert.Equal("北", GisDrift.Read(path).Rows[0].Gdb);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void CoreFieldsMapToTheirParametersAndStationFieldsToTheirOwn()
    {
        JObject[] rows =
        {
            Entry("name", "北改札", revit: "改札"),
            Entry("alt_name", "北"),
            Entry("restrict", "employeesonly"),
            Entry("shop_hours", "10-20", parameter: "kanizu_shop_hours", binding: "type"),
            Entry("ordinal", "2", layer: "level", revit: "1", uniqueId: "lvl"),
            Entry("short_name", "B1", layer: "level", uniqueId: "lvl"),
        };
        var model = Model(new Dictionary<(string, string, string), string>
        {
            [("u-1", "name", "instance")] = "改札",
            [("u-1", "short_name", "instance")] = "",
            [("u-1", "gis_restriction", "type")] = "",
            [("u-1", "kanizu_shop_hours", "type")] = "",
            [("lvl", "ordinal", "instance")] = "1",
            [("lvl", "short_name", "instance")] = "",
        });

        var (changes, problems) = GisDrift.Plan(GisDrift.Parse(Text(rows)), model, Standard);

        // restrict holds IMDF restrictions in the GDB; gis_restriction is the side of the gates.
        Assert.Contains("by hand", Assert.Single(problems));
        Assert.Contains("restrict", problems[0]);
        Assert.Equal(
            new[]
            {
                ("name", "instance", "北改札"),
                ("short_name", "instance", "北"),
                ("kanizu_shop_hours", "type", "10-20"),
                ("ordinal", "instance", "2"),
                ("short_name", "instance", "B1"),
            },
            changes.Select(change => (change.Parameter, change.Binding, change.NewValue)));
        Assert.Contains("every element of the type", changes[2].Label());
    }

    [Fact]
    public void RowsRevitAlreadyAgreesWithAreLeftOut()
    {
        JObject[] rows = { Entry("name", "北改札"), Entry("ordinal", "2", layer: "level", uniqueId: "lvl") };
        var model = Model(new Dictionary<(string, string, string), string>
        {
            [("u-1", "name", "instance")] = " 北改札",
            [("lvl", "ordinal", "instance")] = "2",
        });

        var (changes, problems) = GisDrift.Plan(GisDrift.Parse(Text(rows)), model, Standard);

        Assert.Empty(changes);
        Assert.Empty(problems);
    }

    [Fact]
    public void FieldsWithoutAParameterBadValuesAndMissingElementsAreProblems()
    {
        JObject[] rows =
        {
            Entry("level_id", "x"),
            Entry("category", "not-a-category"),
            Entry("ordinal", "two", layer: "level", uniqueId: "lvl"),
            Entry("name", "北", uniqueId: "gone"),
            Entry("direction", "上り", revit: "down"),
            Entry("category", "checkin.desk", layer: "fixture", revit: "checkin.kiosk"),
            Entry("name", "B1ラチ外", layer: "level", revit: "B1FL", uniqueId: "lvl"),
        };
        var model = Model(new Dictionary<(string, string, string), string>
        {
            [("u-1", "gis_direction", "instance")] = "down",
            [("lvl", "ordinal", "instance")] = "1",
        });

        var (changes, problems) = GisDrift.Plan(GisDrift.Parse(Text(rows)), model, Standard);

        Assert.Equal(new[] { ("gis_direction", "up") }, changes.Select(change => (change.Parameter, change.NewValue)));
        Assert.Equal(6, problems.Count);
        Assert.Contains("by hand", problems[0]);
        Assert.Contains("not-a-category", problems[1]);
        Assert.Contains("whole number", problems[2]);
        Assert.Contains("not in this model", problems[3]);
        // A fixture's category only marks it a fixture, and a level's name is the Revit level's.
        Assert.Contains("fixture", problems[4]);
        Assert.Contains("by hand", problems[4]);
        Assert.Contains("level", problems[5]);
        Assert.Contains("by hand", problems[5]);
    }

    [Fact]
    public void ConflictsAreMarked()
    {
        JObject[] rows = { Entry("name", "北改札", revit: "南改札", @base: "改札", conflict: true) };
        var model = Model(new Dictionary<(string, string, string), string> { [("u-1", "name", "instance")] = "南改札" });

        var (changes, _) = GisDrift.Plan(GisDrift.Parse(Text(rows)), model, Standard);

        Assert.True(changes[0].Conflict);
        Assert.Contains("also changed in Revit", changes[0].Label());
    }

    [Fact]
    public void AcceptKeepsTickedChangesTheFileStillPlansAndListsTheRest()
    {
        GisDriftFile file = GisDrift.Parse(Text(new[] { Entry("name", "北改札"), Entry("alt_name", "北", uniqueId: "u-2") }));
        var model = Model(new Dictionary<(string, string, string), string>
        {
            [("u-1", "name", "instance")] = "改札",
            [("u-2", "short_name", "instance")] = "",
        });
        var (planned, _) = GisDrift.Plan(file, model, Standard);

        var (changes, skipped) = GisDrift.Accept(planned, new[]
        {
            ("u-1", "name", "instance", "改札", "北改札", "a"),
            ("u-1", "name", "instance", "改札", "北改札", "a"),
            ("u-2", "short_name", "instance", "", "南", "b"),
        });

        Assert.Equal(new[] { "u-1" }, changes.Select(change => change.UniqueId));
        Assert.Contains("Skipped b", Assert.Single(skipped));
    }

    [Fact]
    public void DifferingWritesToOnePhysicalParameterAreRefusedOrderIndependentlyAndPreserveConflicts()
    {
        JObject north = Entry("name", "North", revit: "Old", conflict: false, uniqueId: "u-stair:ms101");
        JObject south = Entry("name", "South", revit: "Old", conflict: true, uniqueId: "u-stair:ms202");
        var model = Model(new Dictionary<(string, string, string), string>
        {
            [("u-stair", "name", "instance")] = "Old",
        });

        var (fwdChanges, fwdProblems) = GisDrift.Plan(GisDrift.Parse(Text(new[] { north, south })), model, Standard);
        var (revChanges, revProblems) = GisDrift.Plan(GisDrift.Parse(Text(new[] { south, north })), model, Standard);

        Assert.Empty(fwdChanges);
        Assert.Empty(revChanges);
        string fwdProblem = Assert.Single(fwdProblems);
        string revProblem = Assert.Single(revProblems);
        Assert.Equal(fwdProblem, revProblem);
        Assert.Contains("North", fwdProblem);
        Assert.Contains("South", fwdProblem);
        Assert.Contains("also changed in Revit", fwdProblem);
        Assert.Contains("Nothing is written here.", fwdProblem);

        // Even if live Revit already holds one of the differing values, refuse instead of ping-ponging.
        var alreadyNorth = Model(new Dictionary<(string, string, string), string>
        {
            [("u-stair", "name", "instance")] = "North",
        });
        var (ppChanges, ppProblems) = GisDrift.Plan(GisDrift.Parse(Text(new[] { north, south })), alreadyNorth, Standard);
        Assert.Empty(ppChanges);
        Assert.Single(ppProblems);
    }

    [Fact]
    public void SameValueDuplicatesCollapseOrderIndependentlyAndKeepEveryRowForKeepEntries()
    {
        JObject firstStorey = Entry("name", "North", revit: "Old", conflict: false, uniqueId: "u-stair:ms101");
        JObject secondStorey = Entry("name", " North ", revit: "Old", conflict: true, uniqueId: "u-stair:ms202");
        var model = Model(new Dictionary<(string, string, string), string>
        {
            [("u-stair", "name", "instance")] = "Old",
        });

        var (fwdPlanned, fwdProblems) = GisDrift.Plan(GisDrift.Parse(Text(new[] { firstStorey, secondStorey })), model, Standard);
        var (revPlanned, revProblems) = GisDrift.Plan(GisDrift.Parse(Text(new[] { secondStorey, firstStorey })), model, Standard);

        Assert.Empty(fwdProblems);
        Assert.Empty(revProblems);
        GisDriftChange collapsed = Assert.Single(fwdPlanned);
        GisDriftChange reversed = Assert.Single(revPlanned);
        Assert.Equal("u-stair", collapsed.UniqueId);
        Assert.Equal("North", collapsed.NewValue);
        Assert.True(collapsed.Conflict);
        Assert.True(reversed.Conflict);
        Assert.Equal("North", reversed.NewValue);
        Assert.Equal(2, collapsed.Rows.Count);

        var (accepted, skipped) = GisDrift.Accept(fwdPlanned, new[]
        {
            (collapsed.UniqueId, collapsed.Parameter, collapsed.Binding, collapsed.OldValue, collapsed.NewValue, collapsed.Label()),
        });

        Assert.Empty(skipped);
        (IReadOnlyList<GisKeepEntry> entries, IReadOnlyList<string> notKept) = GisKeep.EntriesFor(
            accepted,
            "2026-11-21T09:30:00Z");

        Assert.Empty(notKept);
        Assert.Equal(
            new[]
            {
                new GisKeepEntry("model|u-stair:ms101|0", "unit", "name", "Old", "North", "2026-11-21T09:30:00Z"),
                new GisKeepEntry("model|u-stair:ms202|0", "unit", "name", "Old", " North ", "2026-11-21T09:30:00Z"),
            },
            entries);
    }

    [Fact]
    public void SplitFeatureWithMultipleGdbValuesIsRefusedAsDifferingWriteInsteadOfPickingByOrder()
    {
        JObject firstPiece = Entry("category", "walkway", revit: "retail", conflict: false, uniqueId: "u-2");
        JObject secondPiece = Entry("category", "office", revit: "retail", conflict: true, uniqueId: "u-2");
        var model = Model(new Dictionary<(string, string, string), string>
        {
            [("u-2", "category", "instance")] = "retail",
        });

        var (fwdPlanned, fwdProblems) = GisDrift.Plan(GisDrift.Parse(Text(new[] { firstPiece, secondPiece })), model, Standard);
        var (revPlanned, revProblems) = GisDrift.Plan(GisDrift.Parse(Text(new[] { secondPiece, firstPiece })), model, Standard);

        Assert.Empty(fwdPlanned);
        Assert.Empty(revPlanned);
        string fwdProblem = Assert.Single(fwdProblems);
        string revProblem = Assert.Single(revProblems);
        Assert.Equal(fwdProblem, revProblem);
        Assert.Contains("walkway", fwdProblem);
        Assert.Contains("office", fwdProblem);
        Assert.Contains("also changed in Revit", fwdProblem);
    }

    [Fact]
    public void KeepEntriesSkipRowsWhoseLiveRevitValueChangedSinceExport()
    {
        JObject editedInRevit = Entry("name", "北改札", revit: "旧改札", conflict: false, uniqueId: "u-1");
        JObject unchangedInRevit = Entry("name", "南改札", revit: "中央改札", conflict: false, uniqueId: "u-2");
        var model = Model(new Dictionary<(string, string, string), string>
        {
            [("u-1", "name", "instance")] = "新改札",
            [("u-2", "name", "instance")] = " 中央改札 ",
        });

        GisDriftFile file = GisDrift.Parse(Text(new[] { editedInRevit, unchangedInRevit }));
        var (planned, problems) = GisDrift.Plan(file, model, Standard);

        Assert.Empty(problems);
        Assert.Equal(2, planned.Count);

        (IReadOnlyList<GisKeepEntry> entries, IReadOnlyList<string> skipped) = GisKeep.EntriesFor(
            planned,
            "2026-11-21T09:30:00Z");

        GisKeepEntry kept = Assert.Single(entries);
        Assert.Equal("model|u-2|0", kept.RevitKey);
        Assert.Equal("中央改札", kept.Revit);
        Assert.Equal("南改札", kept.Gdb);
        string reason = Assert.Single(skipped);
        Assert.Contains("Revit changed since the last export", reason);
    }

    [Fact]
    public void KeepEntriesAllowStationCodedCategoriesInheritedBlanksAndNormalizedDirections()
    {
        JObject stationCodedCategory = Entry("category", "store", revit: "ticket office", conflict: true, uniqueId: "u-cat");
        stationCodedCategory["gdbCategory"] = "retail";

        JObject inheritedCategory = Entry("category", "walkway_sta", revit: "store_sta", conflict: true, uniqueId: "u-inh-cat");
        inheritedCategory["gdbCategory"] = "walkway";

        JObject inheritedOrdinal = Entry("ordinal", "2", layer: "level", revit: "1", conflict: false, uniqueId: "lvl-inh");
        JObject inheritedDirection = Entry("direction", "down", revit: "up", conflict: false, uniqueId: "u-inh-dir");
        JObject jpDirection = Entry("direction", "down", revit: "up", conflict: false, uniqueId: "u-dir-jp");
        JObject upperDirection = Entry("direction", "down", revit: "up", conflict: false, uniqueId: "u-dir-up");
        JObject editedDirection = Entry("direction", "both", revit: "up", conflict: false, uniqueId: "u-dir-edit", label: "");

        var model = Model(new Dictionary<(string, string, string), string>
        {
            [("u-cat", "category", "instance")] = "ticketing",
            [("u-inh-cat", "category", "instance")] = "",
            [("lvl-inh", "ordinal", "instance")] = "",
            [("u-inh-dir", "gis_direction", "instance")] = "",
            [("u-dir-jp", "gis_direction", "instance")] = "上り",
            [("u-dir-up", "gis_direction", "instance")] = "UP",
            [("u-dir-edit", "gis_direction", "instance")] = "down",
        });

        GisDriftFile file = GisDrift.Parse(Text(new[]
        {
            stationCodedCategory,
            inheritedCategory,
            inheritedOrdinal,
            inheritedDirection,
            jpDirection,
            upperDirection,
            editedDirection,
        }));
        var (planned, problems) = GisDrift.Plan(file, model, Standard);

        Assert.Empty(problems);
        Assert.Equal(7, planned.Count);

        (IReadOnlyList<GisKeepEntry> entries, IReadOnlyList<string> skipped) = GisKeep.EntriesFor(
            planned,
            "2026-11-21T09:30:00Z");

        Assert.Equal(
            new[]
            {
                ("model|u-cat|0", "ticket office", "store"),
                ("model|u-inh-cat|0", "store_sta", "walkway_sta"),
                ("model|lvl-inh|0", "1", "2"),
                ("model|u-inh-dir|0", "up", "down"),
                ("model|u-dir-jp|0", "up", "down"),
                ("model|u-dir-up|0", "up", "down"),
            },
            entries.Select(entry => (entry.RevitKey, entry.Revit, entry.Gdb)));

        string reason = Assert.Single(skipped);
        Assert.Contains("u-dir-edit", reason);
        Assert.Contains("Revit changed since the last export", reason);
    }

    public static IEnumerable<object[]> MalformedDriftDocuments() => new[]
    {
        new object[] { "trailing content after object", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"rows\":[]} trailing" },
        new object[] { "trailing second json value", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"rows\":[]} {}" },
        new object[] { "root array", "[]" },
        new object[] { "version boolean true", "{\"schema\":\"kanizu.gis-drift\",\"version\":true,\"rows\":[]}" },
        new object[] { "version string", "{\"schema\":\"kanizu.gis-drift\",\"version\":\"1\",\"rows\":[]}" },
        new object[] { "version fractional", "{\"schema\":\"kanizu.gis-drift\",\"version\":1.5,\"rows\":[]}" },
        new object[] { "model null", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"model\":null}" },
        new object[] { "model integer", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"model\":123}" },
        new object[] { "appliedVersion null", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"appliedVersion\":null}" },
        new object[] { "appliedVersion object", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"appliedVersion\":{}}" },
        new object[] { "rows string", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"rows\":\"bad\"}" },
        new object[] { "rows object", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"rows\":{}}" },
        new object[] { "rows null", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"rows\":null}" },
        new object[] { "rows contains scalar", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"rows\":[123]}" },
        new object[] { "rows contains null", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"rows\":[null]}" },
        new object[] { "row revitKey integer", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"rows\":[{\"revitKey\":123}]}" },
        new object[] { "row layer null", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"rows\":[{\"layer\":null}]}" },
        new object[] { "row gdb integer", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"rows\":[{\"gdb\":42}]}" },
        new object[] { "row revit boolean", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"rows\":[{\"revit\":true}]}" },
        new object[] { "row conflict string", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"rows\":[{\"conflict\":\"true\"}]}" },
        new object[] { "row conflict integer", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"rows\":[{\"conflict\":1}]}" },
        new object[] { "row conflict null", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"rows\":[{\"conflict\":null}]}" },
        new object[] { "shapes string", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"shapes\":\"bad\"}" },
        new object[] { "shapes null", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"shapes\":null}" },
        new object[] { "shapes contains scalar", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"shapes\":[\"bad\"]}" },
        new object[] { "shape keeps string", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"shapes\":[{\"edit\":\"split\",\"keeps\":\"yes\"}]}" },
        new object[] { "shape edit null", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"shapes\":[{\"edit\":null}]}" },
        new object[] { "shape gdbName integer", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"shapes\":[{\"edit\":\"split\",\"gdbName\":123}]}" },
        new object[] { "shape outline string", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"shapes\":[{\"edit\":\"reshaped\",\"outline\":\"bad\"}]}" },
        new object[] { "shape outline unsupported geometry type", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"shapes\":[{\"edit\":\"reshaped\",\"outline\":{\"type\":\"Point\",\"coordinates\":[0,0]}}]}" },
        new object[] { "shape outline boolean coordinate", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"shapes\":[{\"edit\":\"reshaped\",\"outline\":{\"type\":\"Polygon\",\"coordinates\":[[[true,0],[1,0],[1,1],[0,0]]]}}]}" },
        new object[] { "shape outline short point", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"shapes\":[{\"edit\":\"reshaped\",\"outline\":{\"type\":\"Polygon\",\"coordinates\":[[[0]]]}}]}" },
        new object[] { "epsg string", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"epsg\":\"6677\"}" },
        new object[] { "epsg negative", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"epsg\":-1}" },
        new object[] { "epsg float", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"epsg\":6677.5}" },
        new object[] { "epsg overflow", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"epsg\":9999999999999}" },
        new object[] { "notPlaced not array", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"notPlaced\":\"m|u|0\"}" },
        new object[] { "notPlaced non-string element", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"notPlaced\":[123]}" },
        new object[] { "gdbs not array", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"gdbs\":{}}" },
        new object[] { "notPlacedStops non-object element", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"notPlacedStops\":[123]}" },
        new object[] { "notPlacedStops non-string field", "{\"schema\":\"kanizu.gis-drift\",\"version\":1,\"notPlacedStops\":[{\"revitKey\":123}]}" },
    };

    [Theory]
    [MemberData(nameof(MalformedDriftDocuments))]
    public void FailsClosedOnMalformedDriftDocuments(string caseName, string json)
    {
        FormatException ex = Assert.Throws<FormatException>(() => GisDrift.Parse(json));
        Assert.False(string.IsNullOrWhiteSpace(caseName));
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
    }

    [Fact]
    public void AcceptsWellFormedMinimalAndNullableDriftDocuments()
    {
        const string json = """
        {
          "schema": "kanizu.gis-drift",
          "version": 1,
          "epsg": null,
          "notPlaced": ["m|x|0"],
          "notPlacedStops": [{ "revitKey": "m|x|0", "layer": "unit", "levelId": "L1" }],
          "gdbs": ["station.gdb"],
          "futureOptionalField": { "nested": [1, 2, 3] },
          "rows": [
            { "revitKey": "m|u-1|0", "layer": "unit", "field": "name", "revit": null, "gdb": null, "base": null, "gdbCategory": null, "gdbRestriction": null, "levelId": "L1" }
          ],
          "shapes": [
            { "edit": "deleted", "revitKey": "m|u-2|0", "layer": "unit", "outline": null, "gdbName": null, "gdbAltName": null, "gdbCategory": null, "gdbRestriction": null }
          ]
        }
        """;

        GisDriftFile parsed = GisDrift.Parse(json);

        Assert.Equal("", parsed.Model);
        Assert.Equal("", parsed.AppliedVersion);
        Assert.Equal(0, parsed.Epsg);
        Assert.Single(parsed.Rows);
        Assert.Single(parsed.Shapes);
        Assert.Empty(parsed.Shapes[0].Outline);
    }
}
