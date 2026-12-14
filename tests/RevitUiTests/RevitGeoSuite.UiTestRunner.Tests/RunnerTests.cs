using System.Text.Json.Nodes;
using Xunit;

namespace RevitGeoSuite.UiTestRunner.Tests;

public class DevToolsPortTests
{
    [Theory]
    [InlineData("53412\n/devtools/browser/0b6c\n", 53412)]
    [InlineData("9222\r\n", 9222)]
    public void Reads_the_port_from_the_first_line(string content, int port) => Assert.Equal(port, DevToolsPort.Parse(content));

    [Theory]
    [InlineData("")]
    [InlineData("0\n")]
    [InlineData("/devtools/browser/x\n")]
    public void Rejects_a_file_without_a_port(string content) => Assert.Throws<FormatException>(() => DevToolsPort.Parse(content));

    [Fact]
    public void Refuses_a_file_left_from_an_earlier_Revit()
    {
        string file = Path.GetTempFileName();
        File.WriteAllText(file, "1234\n");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));

        Assert.Throws<InvalidOperationException>(() => DevToolsPort.Read(file, DateTime.UtcNow.AddMinutes(-5)));
        Assert.Equal(1234, DevToolsPort.Read(file, DateTime.UtcNow.AddHours(-2)));
    }
}

public class JournalScanTests
{
    [Fact]
    public void Passes_when_every_name_is_there_and_nothing_failed()
    {
        string[] lines =
        {
            "Jrn.Data \"Transaction Successful\" , \"Kanizu GIS: Set up model\"",
            "Jrn.Command \"Ribbon\" , \"Undo , ID_EDIT_UNDO\"",
            "' 0:< Kanizu GIS: Fix floor types",
        };

        JournalResult result = JournalScan.Scan(lines, new[] { "Kanizu GIS: Set up model", "Kanizu GIS: Fix floor types" });

        Assert.True(result.Passed);
        Assert.Equal(2, result.KanizuLines.Count);
    }

    [Fact]
    public void Reports_missing_names_and_error_lines()
    {
        string[] lines = { "' HANDLER_ERROR gisStandard.setup", "Revit did not commit the transaction" };

        JournalResult result = JournalScan.Scan(lines, new[] { "Kanizu GIS: Parameters" });

        Assert.False(result.Passed);
        Assert.Equal(new[] { "Kanizu GIS: Parameters" }, result.MissingNames);
        Assert.Equal(2, result.BadLines.Count);
    }
}

public class JournalMarkTests
{
    [Fact]
    public void A_scenario_reads_only_the_journal_lines_written_after_its_mark()
    {
        string folder = Directory.CreateTempSubdirectory().FullName;
        string journal = Path.Combine(folder, "journal.0042.txt");
        File.WriteAllText(journal, "'C earlier scenario\r\nHANDLER_ERROR from the earlier scenario\r\n'C half a li");

        JournalMark mark = JournalScan.Mark(folder);
        File.AppendAllText(journal, "ne\r\n'C Kanizu GIS: Set up model\r\n");
        (IReadOnlyList<string> journals, List<string> lines) = mark.LinesAfter();

        Assert.Equal(new[] { journal }, journals);
        Assert.Equal(new[] { "'C half a line", "'C Kanizu GIS: Set up model", "" }, lines);
        Assert.True(JournalScan.Scan(lines, new[] { "Kanizu GIS: Set up model" }).Passed);
    }
}

public class RunOptionsTests
{
    [Fact]
    public void Parses_every_option()
    {
        RunOptions options = RunOptions.Parse(new[]
        {
            "--model", "/tmp/revit-test/pristine.rvt", "--out", "/tmp/revit-test/auto/1", "--steps", "1, 2,10",
            "--export-view", "1F", "--excel", "--real-drift", "--revit-year", "2027",
        });

        Assert.Equal(Path.GetFullPath("/tmp/revit-test/pristine.rvt"), options.Model);
        Assert.True(options.Runs("10"));
        Assert.False(options.Runs("3"));
        Assert.Equal("1F", options.ExportView);
        Assert.True(options.Excel);
        Assert.True(options.RealDrift);
        Assert.Equal("2027", options.RevitYear);
    }

    [Fact]
    public void Picks_the_script()
    {
        Assert.Equal(RunOptions.GisStandardScript, RunOptions.Parse(new[] { "--model", "/tmp/revit-test/a.rvt" }).Script);
        Assert.Equal("floor-types", RunOptions.Parse(new[] { "--model", "/tmp/revit-test/a.rvt", "--script", "floor-types" }).Script);
        Assert.Equal("b1", RunOptions.Parse(new[] { "--model", "/tmp/revit-test/a.rvt", "--script", "b1" }).Script);
        Assert.Equal("b2a", RunOptions.Parse(new[] { "--model", "/tmp/revit-test/a.rvt", "--script", "b2a" }).Script);
        RunOptions reshape = RunOptions.Parse(new[] { "--model", "/tmp/revit-test/a.rvt", "--scenario", "c3a-reshape", "--drift", "/tmp/revit-test/r.gis-drift.json" });
        Assert.Equal("c3a-reshape", reshape.Script);
        Assert.Equal(Path.GetFullPath("/tmp/revit-test/r.gis-drift.json"), reshape.Drift);
        Assert.All(GisStandardRun.Scenarios, scenario => Assert.Contains(scenario.Name, RunOptions.Usage));
        Assert.Equal(Path.GetFullPath("/tmp/revit-test/before"), RunOptions.Parse(new[] { "--model", "/tmp/revit-test/a.rvt", "--baseline-export", "/tmp/revit-test/before" }).BaselineExport);
        Assert.Throws<ArgumentException>(() => RunOptions.Parse(new[] { "--model", "/tmp/revit-test/a.rvt", "--script", "everything" }));
    }

    private const string SandboxSettings = "/tmp/revit-test/auto/9/appdata/RevitGeoSuite/FloorPlanExport/settings.json";

    [Theory]
    [InlineData(null)]
    [InlineData("/tmp/appdata/RevitGeoSuite/FloorPlanExport/settings.json")]
    public void Several_scenarios_refuse_an_export_store_outside_the_run(string? settings)
    {
        var args = new List<string> { "--model", "/tmp/revit-test/a.rvt", "--out", "/tmp/revit-test/auto/9", "--scenario", "b1,b2a" };
        if (settings != null)
        {
            args.AddRange(new[] { "--export-settings", settings });
        }

        Assert.Contains("-FloorPlanDataSandbox", Assert.Throws<ArgumentException>(() => RunOptions.Parse(args.ToArray())).Message);
    }

    [Fact]
    public void Several_scenarios_run_in_order_each_in_a_folder_of_its_own()
    {
        RunOptions options = RunOptions.Parse(new[] { "--model", "/tmp/revit-test/a.rvt", "--out", "/tmp/revit-test/auto/9", "--scenario", "b1, c3a-reshape", "--export-settings", SandboxSettings });

        Assert.Equal(new[] { "b1", "c3a-reshape" }, options.ScenarioNames);
        RunOptions reshape = options.ForScenario("c3a-reshape");
        Assert.Equal("c3a-reshape", reshape.Script);
        Assert.Equal(Path.Combine(Path.GetFullPath("/tmp/revit-test/auto/9"), "c3a-reshape"), reshape.OutputFolder);
        Assert.Equal(Path.GetFullPath("/tmp/revit-test/auto/9"), reshape.RunFolder);
    }

    [Fact]
    public void One_scenario_writes_into_out_itself()
    {
        RunOptions options = RunOptions.Parse(new[] { "--model", "/tmp/revit-test/a.rvt", "--out", "/tmp/revit-test/auto/9", "--scenario", "b1" });

        Assert.Equal(Path.GetFullPath("/tmp/revit-test/auto/9"), options.ForScenario("b1").OutputFolder);
    }

    [Fact]
    public void All_names_known_scenarios_with_h4_last()
    {
        RunOptions options = RunOptions.Parse(new[] { "--model", "/tmp/revit-test/a.rvt", "--out", "/tmp/revit-test/auto/9", "--scenario", "all", "--export-settings", SandboxSettings });

        Assert.Equal(RunOptions.AllScenarios, options.ScenarioNames);
        Assert.All(options.ScenarioNames, name => Assert.Contains(GisStandardRun.Scenarios, scenario => scenario.Name == name));
        Assert.Equal("h4-shared-rules", options.ScenarioNames[^1]);
        Assert.DoesNotContain("undo-probe", options.ScenarioNames);
    }

    [Theory]
    [InlineData("b1,b1")]
    [InlineData("b1,everything")]
    [InlineData(",")]
    public void Refuses_a_repeated_unknown_or_empty_scenario_list(string value) =>
        Assert.Throws<ArgumentException>(() => RunOptions.Parse(new[] { "--model", "/tmp/revit-test/a.rvt", "--scenario", value }));

    [Fact]
    public void Export_settings_must_be_the_pages_settings_file()
    {
        Assert.Equal(Path.GetFullPath("/tmp/appdata/settings.json"), RunOptions.Parse(new[] { "--model", "/tmp/revit-test/a.rvt", "--export-settings", "/tmp/appdata/settings.json" }).ExportSettings);
        Assert.Throws<ArgumentException>(() => RunOptions.Parse(new[] { "--model", "/tmp/revit-test/a.rvt", "--export-settings", "/tmp/appdata/profiles.json" }));
    }

    [Fact]
    public void Needs_a_model() => Assert.Throws<ArgumentException>(() => RunOptions.Parse(new[] { "--excel" }));

    [Fact]
    public void Refuses_a_model_outside_the_test_folder()
    {
        RunOptions inside = RunOptions.Parse(new[] { "--model", "/tmp/revit-test/a.rvt", "--out", "/tmp/revit-test/auto/1" });
        RunOptions original = inside with { Model = "/tmp/models/LUMINE.rvt" };
        RunOptions sibling = inside with { Model = "/tmp/revit-test-other/a.rvt" };

        inside.RequireInside("/tmp/revit-test");
        Assert.Throws<ArgumentException>(() => original.RequireInside("/tmp/revit-test"));
        Assert.Throws<ArgumentException>(() => sibling.RequireInside("/tmp/revit-test"));
    }
}

public class RenameOptionTests
{
    [Fact]
    public void Defaults_to_the_run_2_renames()
    {
        RunOptions options = RunOptions.Parse(new[] { "--model", "/tmp/revit-test/a.rvt" });

        Assert.Equal(RunOptions.DefaultRenames, options.Renames);
    }

    [Fact]
    public void Replaces_the_defaults_with_the_given_renames()
    {
        RunOptions options = RunOptions.Parse(new[] { "--model", "/tmp/revit-test/a.rvt", "--rename-type", "Toilet => Toilet ラチ内" });

        Assert.Equal(new[] { ("Toilet", "Toilet ラチ内") }, options.Renames);
    }

    [Fact]
    public void Rejects_a_rename_without_an_arrow() =>
        Assert.Throws<ArgumentException>(() => RunOptions.Parse(new[] { "--model", "/tmp/revit-test/a.rvt", "--rename-type", "Toilet" }));
}

public class DriftFixtureTests
{
    [Fact]
    public void Writes_one_name_row_in_the_kanizu_drift_schema()
    {
        JsonObject file = JsonNode.Parse(DriftFixture.Write("lumine-id", "abc-123", "北改札", "UIテスト"))!.AsObject();

        Assert.Equal("kanizu.gis-drift", file["schema"]!.GetValue<string>());
        Assert.Equal(1, file["version"]!.GetValue<int>());
        Assert.Equal("lumine-id", file["model"]!.GetValue<string>());
        JsonObject row = Assert.Single(file["rows"]!.AsArray())!.AsObject();
        Assert.Equal("lumine-id|abc-123|0", row["revitKey"]!.GetValue<string>());
        Assert.Equal(("unit", "name"), (row["layer"]!.GetValue<string>(), row["field"]!.GetValue<string>()));
        Assert.Equal("北改札", row["revit"]!.GetValue<string>());
        Assert.Equal("UIテスト", row["gdb"]!.GetValue<string>());
        Assert.False(row["conflict"]!.GetValue<bool>());
    }

    [Fact]
    public void Has_the_same_fields_as_the_conformance_fixture()
    {
        string fixture = Path.Combine(AppContext.BaseDirectory, "fixtures", "other-model.gis-drift.json");
        JsonObject expected = JsonNode.Parse(File.ReadAllText(fixture))!.AsObject();
        JsonObject written = JsonNode.Parse(DriftFixture.Write("m", "u", "a", "b"))!.AsObject();

        Assert.Equal(expected.Select(pair => pair.Key).OrderBy(key => key), written.Select(pair => pair.Key).OrderBy(key => key));
        Assert.Equal(
            expected["rows"]!.AsArray().SelectMany(row => row!.AsObject().Select(pair => pair.Key)).Distinct().OrderBy(key => key),
            written["rows"]![0]!.AsObject().Select(pair => pair.Key).OrderBy(key => key));
    }
}

public class ReviewInputTests
{
    [Theory]
    [InlineData("station", "one.json", "one.json", true)]
    [InlineData("picked", "one.json", "one.json", false)]
    [InlineData("station", "one.json", "two.json", false)]
    [InlineData("station", "", "", false)]
    [InlineData("none", "", "one.json", false)]
    public void RealDriftRequiresTheStationFileOnScreen(string source, string expected, string shown, bool allowed)
    {
        Assert.Equal(allowed, GisStandardRun.IsStationReview(source, expected, shown));
    }

    [Fact]
    public void ADirectSendRequiresTheLinkStampFromTheStateRead()
    {
        var state = new JsonObject { ["linkStamp"] = "station-A" };
        Assert.Equal("station-A", GisStandardRun.SendStamp(state));
        Assert.Throws<InvalidOperationException>(() => GisStandardRun.SendStamp(new JsonObject()));
        Assert.Throws<InvalidOperationException>(() => GisStandardRun.SendStamp(null));
    }
}
