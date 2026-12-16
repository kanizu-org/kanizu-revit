using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.ShellImport;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using RevitGeoSuite.FloorPlanExport.Core.Tests.Handover;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Bootstrap
{
    public sealed class BootstrapCreateReviewFlowTests : IBootstrapCreateReviewHost<KanizuBootstrapSyncOptions>, IDisposable
    {
        private readonly ProjectedHandoverV2Tests fixture = new();
        private readonly BootstrapCreatePlanLedger ledger = new();
        private readonly BootstrapCreateReviewFlow<KanizuBootstrapSyncOptions> flow;
        private readonly string manifest;
        private readonly string template;
        private readonly string destination;
        private readonly string geoJson;
        private readonly string shell;
        private readonly string sidecar;
        private readonly KanizuBootstrapSyncOptions options;
        private int commits;
        private int writes;
        private bool replaceBeforeSave;
        private Func<Task<ResolvedTemplateSeed>> resolve;

        public BootstrapCreateReviewFlowTests()
        {
            manifest = fixture.CreateReviewManifest();
            string bundle = Path.GetDirectoryName(manifest)!;
            string root = Path.GetDirectoryName(bundle)!;
            shell = Path.Combine(bundle, "handover", "station-shell.v2.json");
            sidecar = ShellImportLinkFile.PathFor(shell);
            geoJson = Path.Combine(bundle, "site-map.geojson");
            File.WriteAllText(geoJson, "{\"type\":\"FeatureCollection\",\"features\":[]}");
            File.WriteAllText(sidecar, "{}");
            template = Path.Combine(root, "KanizuStationStarter.rte");
            File.WriteAllText(template, "seed");
            destination = Path.Combine(root, "station.rvt");
            options = new KanizuBootstrapSyncOptions { SaveAsRvtPath = destination, ProjectTemplatesDirectory = root };
            resolve = () => Task.FromResult(new ResolvedTemplateSeed(template, TemplateSeedKind.StarterKit, TemplateSeedResolutionSource.RememberedStarterKit));
            flow = new BootstrapCreateReviewFlow<KanizuBootstrapSyncOptions>(ledger, this);
        }

        public void Dispose() => fixture.Dispose();

        public Task<ResolvedTemplateSeed> ResolveTemplateSeedAsync(KanizuBootstrapSyncOptions _) => resolve();

        public KanizuBootstrapSyncOptions Execute(LoadedKanizuBootstrap loaded, KanizuBootstrapSyncOptions reviewed)
        {
            Assert.Equal("synthetic", loaded.Manifest.StationId);
            foreach (string path in new[] { manifest, geoJson, shell, sidecar }) Assert.True(BootstrapInputSnapshot.IsActiveFor(path));
            Assert.False(BootstrapInputSnapshot.IsActiveFor(template));
            using (File.Open(template, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            if (replaceBeforeSave) File.WriteAllText(destination, "external change");
            var current = BootstrapInputFingerprint.Stamp(BootstrapInputFingerprint.RoleOutput, destination);
            BootstrapInputSnapshot.EnsureOutputAsReviewed(destination, current.Exists ? current.Sha256 : null);
            writes++;
            return reviewed;
        }

        private Task<BootstrapCreatePreview> Inspect() => flow.InspectAsync(manifest, options);

        private KanizuBootstrapSyncOptions Run(BootstrapCreatePreview preview, string? path = null, bool commit = true) =>
            flow.ExecuteReviewed(preview.PlanId!, path ?? destination, () => { commits++; return commit; }, CancellationToken.None);

        [Fact]
        public async Task ExecutesOnlyThePinnedRecordOnceWithoutResolvingDefaultsAgain()
        {
            var preview = await Inspect();
            Assert.NotNull(preview.PlanId);
            Assert.Equal(template, preview.Seed!.Path);
            preview.Plan.Manifest.StationId = "edited";
            resolve = () => throw new InvalidOperationException("settings changed");
            options.IncludeShellImport = false;
            options.SaveAsRvtPath = "other.rvt";
            var reviewed = Run(preview);
            Assert.Equal(KanizuBootstrapSyncMode.CreateNewProject, reviewed.Mode);
            Assert.Equal(template, reviewed.ExplicitTemplatePath);
            Assert.Null(reviewed.ProjectTemplatesDirectory);
            Assert.Equal(destination, reviewed.SaveAsRvtPath);
            Assert.True(reviewed.IncludeShellImport);
            Assert.Equal(BootstrapReviewCodes.PlanExpired, Assert.Throws<BootstrapReviewRefusedException>(() => Run(preview)).Code);
            Assert.Equal(1, writes);
            Assert.False(BootstrapInputSnapshot.IsActiveFor(manifest));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task MissingTemplateOrDestinationReturnsPreviewButNoPlan(bool missingTemplate)
        {
            var first = await Inspect();
            if (missingTemplate)
            {
                options.ExplicitTemplatePath = template + ".missing";
                resolve = () => throw new FileNotFoundException("template missing");
            }
            else options.SaveAsRvtPath = null;
            var preview = await Inspect();
            Assert.Null(preview.PlanId);
            Assert.Equal(missingTemplate ? "template missing" : null, preview.ResolutionError);
            Assert.NotEmpty(preview.Plan.Levels);
            Assert.Equal(BootstrapReviewCodes.PlanExpired, Assert.Throws<BootstrapReviewRefusedException>(() => Run(first)).Code);
        }

        [Fact]
        public async Task RejectsInvalidDestinationsAndModelBoundHandoversBeforeSeedResolution()
        {
            options.SaveAsRvtPath = destination + ".txt";
            await Assert.ThrowsAsync<ArgumentException>(Inspect);
            options.SaveAsRvtPath = Path.Combine(Path.GetDirectoryName(manifest)!, "inside.rvt");
            await Assert.ThrowsAsync<InvalidOperationException>(Inspect);
            options.SaveAsRvtPath = destination;
            fixture.CreateReviewManifest(bound: true);
            var ex = await Assert.ThrowsAsync<KanizuBootstrapPreflightException>(Inspect);
            Assert.Equal("BS-HO-MODEL-MISMATCH", ex.Code);
        }

        [Fact]
        public async Task UnresolvableV2LevelFailsDuringReview()
        {
            fixture.CreateReviewManifest(gateLevel: "missing");
            await Assert.ThrowsAsync<KanizuBootstrapPreflightException>(Inspect);
        }

        [Theory]
        [InlineData("template")]
        [InlineData("manifest")]
        [InlineData("geojson")]
        [InlineData("shell")]
        [InlineData("sidecar")]
        [InlineData("listing")]
        [InlineData("dxf")]
        [InlineData("new-rvt")]
        [InlineData("existing-rvt")]
        public async Task ChangedInputOrOutputRefusesBeforeCommit(string role)
        {
            if (role == "existing-rvt") File.WriteAllText(destination, "seed");
            var preview = await Inspect();
            string file = role switch
            {
                "template" => template,
                "manifest" => manifest,
                "geojson" => geoJson,
                "shell" => shell,
                "sidecar" => sidecar,
                "listing" => ShellImportLinkFile.PathFor(shell + ".other"),
                "dxf" => preview.Plan.SiteMapDxfPlan.OutputDxfPath,
                _ => destination,
            };
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "edit");
            Assert.Equal(BootstrapReviewCodes.SourceChanged, Assert.Throws<BootstrapReviewRefusedException>(() => Run(preview)).Code);
            Assert.Equal(0, commits);
            Assert.Equal(0, writes);
        }

        [Fact]
        public async Task MissingTemplateCannotBeUsedOrReplacedByALaterDefault()
        {
            var review = await Inspect();
            File.Delete(template);
            Assert.Equal(BootstrapReviewCodes.SourceChanged, Assert.Throws<BootstrapReviewRefusedException>(() => Run(review)).Code);
            var preview = await Inspect();
            Assert.Null(preview.PlanId);
            Assert.NotNull(preview.ResolutionError);
            Assert.Equal(0, commits);
        }

        [Fact]
        public async Task MidTurnExternalWriteIsNotOverwritten()
        {
            var preview = await Inspect();
            replaceBeforeSave = true;
            Assert.Equal(BootstrapReviewCodes.SourceChanged, Assert.Throws<BootstrapReviewRefusedException>(() => Run(preview)).Code);
            Assert.Equal("external change", File.ReadAllText(destination));
            Assert.Equal(0, writes);
        }

        [Fact]
        public async Task DestinationChangeExpirationAndCancellationNeverWrite()
        {
            var stale = await Inspect();
            Assert.Equal(BootstrapReviewCodes.StaleReview, Assert.Throws<BootstrapReviewRefusedException>(() => Run(stale, destination + ".rvt")).Code);
            var expired = await Inspect();
            ledger.ExpirePlans();
            Assert.Equal(BootstrapReviewCodes.PlanExpired, Assert.Throws<BootstrapReviewRefusedException>(() => Run(expired)).Code);
            var cancelled = await Inspect();
            Assert.Throws<OperationCanceledException>(() => Run(cancelled, commit: false));
            Assert.Equal(1, commits);
            Assert.Equal(0, writes);
        }

        [Fact]
        public async Task LateInspectionCannotReplaceNewerReview()
        {
            var called = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var delayed = new TaskCompletionSource<ResolvedTemplateSeed>(TaskCreationOptions.RunContinuationsAsynchronously);
            var original = resolve;
            resolve = () => { called.SetResult(true); return delayed.Task; };
            var first = Inspect();
            Assert.Same(called.Task, await Task.WhenAny(called.Task, first));
            resolve = original;
            var second = await Inspect();
            delayed.SetResult(second.Seed!);
            Assert.Equal(BootstrapReviewCodes.PlanExpired, (await Assert.ThrowsAsync<BootstrapReviewRefusedException>(() => first)).Code);
            Run(second);
            Assert.Equal(1, writes);
        }
    }
}

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Handover
{
    // Reuse the signed twelve-kind synthetic producer fixture, including both v2 handovers.
    public sealed partial class ProjectedHandoverV2Tests
    {
        internal string CreateReviewManifest(bool bound = false, string gateLevel = "1F")
        {
            var pair = BuildFullTwelveKindPair(bound ? SyntheticModelId : "", 1, gateLevel: gateLevel);
            string path = WriteBundleAndLoadManifest(pair.Shell, pair.Vertical, null).Paths.ManifestPath;
            var manifest = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(path));
            manifest["siteMap"] = new Newtonsoft.Json.Linq.JObject { ["geoJsonPath"] = "site-map.geojson", ["dxfFileName"] = "site.dxf" };
            File.WriteAllText(path, manifest.ToString());
            return path;
        }
    }
}
