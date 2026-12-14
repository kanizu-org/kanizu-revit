using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Storage;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;
using RevitGeoSuite.Verticals.Handover;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Handover;

public sealed partial class ProjectedHandoverV2Tests
{
    // The Kanizu producer checks these same files in its full synthetic station test.
    private static string ReadSample(string name)
    {
        var assembly = typeof(ProjectedHandoverV2Tests).Assembly;
        using var stream = assembly.GetManifestResourceStream("SampleHub." + name)
            ?? throw new FileNotFoundException("Missing SampleHub test resource", name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public void RustSampleHub_ImportsAllKindsAndRepeatsWithoutReplacements()
    {
        string shellText = ReadSample("station-shell.v2.json");
        string verticalText = ReadSample("vertical-circulation.v2.json");
        var shell = JObject.Parse(shellText);
        var vertical = JObject.Parse(verticalText);
        string model = shell.Value<string>("model")!;
        WriteBundleAndLoadManifest(shell, vertical, model);
        var manifestPath = Path.Combine(_bundleDir, KanizuBootstrapContract.ManifestFileName);
        var manifest = JObject.Parse(File.ReadAllText(manifestPath));
        manifest["anchor"]!["northingM"] = -44350d;
        manifest["stationName"] = "SampleHub";
        manifest["anchor"]!["elevationTpM"] = 3.2d;
        foreach (JToken level in manifest["levels"]!)
            level["elevationTpM"] = 3.2d + 4.5d * level.Value<int>("ordinal");
        File.WriteAllText(manifestPath, manifest.ToString());
        var loaded = KanizuBootstrapManifestLoader.Load(manifestPath);

        // Exercise the original producer bytes without a JSON round trip or new signatures.
        File.WriteAllText(Path.Combine(_bundleDir, "handover", "station-shell.v2.json"), shellText);
        File.WriteAllText(Path.Combine(_bundleDir, "handover", "vertical-circulation.v2.json"), verticalText);
        var preflight = KanizuBootstrapHandoverPreflight.Validate(loaded,
            new KanizuBootstrapSyncOptions { IncludeShellImport = true, IncludeVerticalImport = true });
        var shellDoc = preflight.ValidatedShellV2!;
        var verticalDoc = preflight.ValidatedVerticalV2!;
        Assert.Equal(37, shellDoc.Elements.Count);
        Assert.Equal(6, verticalDoc.Elements.Count);
        Assert.Equal(8, shellDoc.Elements.Select(e => e.Kind).Distinct().Count());
        Assert.Equal(4, verticalDoc.Elements.Select(e => e.Kind).Distinct().Count());
        var levels = new List<ProjectedV2TargetLevel>();
        foreach (var row in manifest["levels"]!)
        {
            string id = row.Value<string>("id")!;
            int ordinal = row.Value<int>("ordinal");
            string name = row.Value<string>("name")!;
            levels.Add(new ProjectedV2TargetLevel(102 + ordinal, preflight.LevelAdoptsByManifestLevelId[id],
                name, ordinal * 4.5 * ProjectedHandoverTransform.MetersToFeet, id, name, ordinal, new[] { name }));
        }
        var frame = new ProjectedHandoverTransform(new VerticalImportReferenceFrame
        {
            ProjectEpsg = 6677, AnchorEastingMeters = BaseE,
            AnchorNorthingMeters = -44350d, AnchorElevationMeters = 3.2d,
        });
        var bindings = new KanizuSyncBindingStorePayload();
        var live = new Dictionary<string, LiveRevitElementDescriptor>(StringComparer.Ordinal);
        ProjectedHandoverV2Plan Plan(ProjectedHandoverV2Document document) =>
            ProjectedHandoverV2Planner.Plan(document, SyntheticStationUuid, model, frame, levels,
                bindings, uid => live.TryGetValue(uid, out var item) ? item : null);
        foreach (var doc in new[] { shellDoc, verticalDoc })
        {
            var first = Plan(doc);
            Assert.Equal(doc.Elements.Count - doc.Levels.Count, first.CreateCount);
            Assert.Equal(doc.Levels.Count, first.AdoptLevelCount);
            SimulateApply(first, bindings, live, "initial");
        }
        Assert.Equal(shellDoc.Elements.Count + verticalDoc.Elements.Count, bindings.Bindings.Count);
        foreach (var doc in new[] { shellDoc, verticalDoc })
        {
            var repeat = Plan(doc);
            Assert.Equal(doc.Elements.Count - doc.Levels.Count, repeat.SkipExistingCount);
            Assert.Equal(0, repeat.CreateCount);
            Assert.Equal(0, repeat.UpdateCount);
            Assert.Equal(0, repeat.DeleteCount);
        }
    }
}
