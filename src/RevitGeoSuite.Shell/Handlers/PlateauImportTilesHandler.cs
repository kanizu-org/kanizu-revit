using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.ProjectMetadata;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.RevitInterop;
using RevitGeoSuite.RevitInterop.GeoPlacement;
using RevitGeoSuite.RevitInterop.Storage;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;

namespace RevitGeoSuite.Shell.Handlers;

public sealed class PlateauImportTilesHandler : IRpcHandler
{
    private readonly JobManager jobs;

    public PlateauImportTilesHandler(JobManager jobs)
    {
        this.jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
    }

    public string Method => "plateau.importTiles";

    // Terrain has its own ground importer. Skip large DEM files before parsing and
    // exclude relief again when a file contains several feature types. Additional
    // local 3D themes (Railway, WaterBody, Square, CityFurniture) stay opt-in so
    // legacy solids and DXF requests never touch those folders.
    private static readonly PlateauFeatureType[] LegacyContextTypes =
    {
        PlateauFeatureType.Building,
        PlateauFeatureType.Bridge,
        PlateauFeatureType.Road,
        PlateauFeatureType.Sidewalk,
        PlateauFeatureType.Vegetation,
        PlateauFeatureType.LandUse,
    };

    internal static PlateauFolderScanResult ScanLocalContextFolder(
        string path,
        Action<PlateauScanProgress>? progress,
        IReadOnlyCollection<string> selectedTileIds) =>
        ScanLocalContextFolder(path, progress, selectedTileIds, LegacyContextTypes, CancellationToken.None);

    private static PlateauFolderScanResult ScanLocalContextFolder(
        string path,
        Action<PlateauScanProgress>? progress,
        IReadOnlyCollection<string> selectedTileIds,
        IReadOnlyCollection<PlateauFeatureType> featureTypes,
        CancellationToken cancellationToken) =>
        new PlateauFolderScanService(new CityGmlParser()).ScanFolder(path, progress, selectedTileIds, featureTypes, cancellationToken);

    /// <summary>
    /// Plan and replace only the chosen themes. Mass on relief also needs the DEM as a sample source.
    /// A cancel stops the parsers and ends in <see cref="OperationCanceledException"/>, never in an unreadable file.
    /// </summary>
    internal static ContextImportPlan PlanLocalImport(
        string path,
        IReadOnlyCollection<string> tileIds,
        PlateauLocalImportChoices choices,
        PlateauImportReferenceContext referenceContext,
        ICoordinateTransformer transformer,
        Action<PlateauScanProgress>? progress,
        Action? scanned = null,
        CancellationToken cancellationToken = default)
    {
        // Legacy refreshes must see the same mixed legacy files as an all-legacy import (e.g. a
        // building stored inside a transport file). Opt-in new themes are scanned only when requested.
        bool includesLegacyTheme = choices.FeatureTypes.Any(type => Array.IndexOf(LegacyContextTypes, type) >= 0);
        PlateauFeatureType[] scanTypes = (includesLegacyTheme
            ? LegacyContextTypes.Concat(choices.ScanTypes)
            : choices.ScanTypes).Distinct().ToArray();
        PlateauFolderScanResult scanResult = ScanLocalContextFolder(path, progress, tileIds, scanTypes, cancellationToken)
            .ForFeatureTypes(choices.ScanTypes);
        scanned?.Invoke();
        return new ContextGeometryBuilder(transformer).BuildPlan(
            scanResult,
            referenceContext,
            selectedFeatureTypes: choices.FeatureTypes,
            selectedTileIds: tileIds,
            choices.GeometryMode);
    }

    /// <summary>The working project base point every PLATEAU placement and selection reads. API thread only.</summary>
    internal static PlateauImportReferenceContext? ResolveReference(
        Document doc,
        ICoordinateTransformer transformer,
        ModuleStateStorage moduleStateStore,
        PlateauImportReferenceSource source = PlateauImportReferenceSource.WorkingProjectBasePoint)
    {
        var geoStore = new GeoProjectInfoStorage();
        var currentState = new ProjectLocationReader(geoStore, moduleStateStore: moduleStateStore).Read(doc);
        var info = geoStore.Load(new RevitDocumentHandle(doc));
        var resolver = new PlateauImportReferenceResolver(transformer, new RevitPlateauImportLocalBasisProvider(doc));
        return resolver.Resolve(currentState, info, source);
    }

    public Task<object?> HandleAsync(object? payload)
    {
        var jobj = payload as JObject;
        var path = jobj?.Value<string>("path");
        var tileIds = jobj?.Value<JArray>("tileIds")?.Select(t => t.ToString()).ToList();
        // "solids" (default) builds 3D DirectShapes; "dxf" links lightweight 2D linework, one DXF per grid.
        var mode = jobj?.Value<string>("mode");
        bool linkDxf = string.Equals(mode, "dxf", StringComparison.OrdinalIgnoreCase);
        var requestedDocumentId = jobj?.Value<string>("documentId")?.Trim();

        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("Path is required.");
        }
        if (tileIds == null || tileIds.Count == 0)
        {
            throw new InvalidOperationException("At least one tile ID is required.");
        }

        // Refuse unknown or empty choices before any job starts or the model is touched.
        PlateauLocalImportChoices choices = PlateauLocalImportChoices.Parse(jobj);

        string jobId = PlateauContextJobs.Start(jobs, Method, requestedDocumentId, async ctx =>
        {
            var ct = ctx.CancellationToken;
            var progress = ctx.Progress;
            var transformer = new CoordinateTransformer(new CrsRegistry());

            // 1) Resolve the georeference anchor + existing import state on the Revit API thread
            //    and bind the job to this document identity.
            progress.Report(new JobProgress { Phase = "preparing", Percent = 0, Message = "Resolving georeference…" });
            ImportPrep prep = await PlateauContextJobs.InvokeAsync(ct, requestedDocumentId, doc =>
            {
                ct.ThrowIfCancellationRequested();
                var moduleStateStore = new ModuleStateStorage();
                var referenceContext = ResolveReference(doc, transformer, moduleStateStore);
                var existingState = new PlateauImportStateService(moduleStateStore).Load(new RevitDocumentHandle(doc));
                // Linked linework needs a persistent folder next to the project: refuse before any scan.
                var linkTarget = linkDxf && referenceContext is not null ? PlateauLinkedDxfImporter.ResolveTarget(doc) : null;
                return new ImportPrep(referenceContext, existingState, DocumentIdentity.Create(doc), doc, linkTarget);
            }).ConfigureAwait(false);

            ctx.BindDocument(prep.DocumentId);
            if (prep.ReferenceContext is null)
            {
                throw new RpcFailureException(PlateauContextCodes.NotGeoreferenced,
                    "This project isn't georeferenced yet. Complete Georeference Setup (CRS + Project Base Point) before importing PLATEAU context.");
            }

            ct.ThrowIfCancellationRequested();

            // 2) Scan + build geometry off the UI thread (pure parsing, no Revit API). Only the
            //    selected tiles' files are parsed, so parse memory scales with the selection instead
            //    of the whole municipality — parsing everything is what crashed large 3D imports.
            progress.Report(new JobProgress { Phase = "scanning", Percent = 10, Message = "Scanning folder…" });
            ContextImportPlan plan = PlanLocalImport(
                path!,
                tileIds,
                choices,
                prep.ReferenceContext,
                transformer,
                p => progress.Report(new JobProgress
                {
                    Phase = "scanning",
                    Current = p.Current,
                    Total = p.Total,
                    Percent = 10 + (int)Math.Round(p.Percent * 0.5), // scan occupies 10–60%
                    Message = p.CurrentFileName
                }),
                scanned: () =>
                {
                    ct.ThrowIfCancellationRequested();
                    progress.Report(new JobProgress { Phase = "building", Percent = 65, Message = "Building geometry…" });
                },
                ct);

            ct.ThrowIfCancellationRequested();

            // 3a) Lightweight path: render the same outlines the export uses and link them as flat 2D
            // linework, one persistent DXF per grid, instead of 3D solids.
            if (linkDxf)
            {
                return await LinkDxfLineworkAsync(plan, prep.LinkTarget!, prep.DocumentId, prep.Document, progress, ct, transformer, ctx.TryCommit).ConfigureAwait(false);
            }

            // 3) Create the Revit geometry on the Revit API thread (bound to the captured document).
            progress.Report(new JobProgress { Phase = "importing", Percent = 80, Message = "Creating Revit geometry…" });
            PlateauImportResult result = await PlateauContextJobs.InvokeAsync(ct, prep.DocumentId,
                doc =>
                {
                    ct.ThrowIfCancellationRequested();
                    PlateauGroundImportHandler.EnsureSamePlacement(prep.ReferenceContext, ResolveReference(doc, transformer, new ModuleStateStorage()));
                    var handle = new RevitDocumentHandle(doc);
                    var coordinator = new PlateauImportCoordinator(
                        new PlateauContextImporter(),
                        new PlateauImportStateService(new ModuleStateStorage()));
                    return coordinator.Import(
                        handle,
                        plan,
                        PlateauImportReferenceSource.WorkingProjectBasePoint,
                        prep.ExistingState,
                        onProgress: (current, total, message) => progress.Report(new JobProgress
                        {
                            Phase = "importing",
                            Current = current,
                            Total = total,
                            Percent = 80 + (int)Math.Round(current / (double)Math.Max(1, total) * 20), // 80–100%
                            Message = message
                        }),
                        ct: ct, tryCommit: ctx.TryCommit);
                },
                prep.Document).ConfigureAwait(false);

            progress.Report(new JobProgress { Phase = "completed", Percent = 100, Message = "Import complete" });

            return SolidsResult(result);
        });

        return Task.FromResult<object?>(new JobStarted { JobId = jobId });
    }

    /// <summary>The job result of a 3D import: what the import reports, never the request's counts.</summary>
    internal static object SolidsResult(PlateauImportResult result) => new
    {
        tilesImported = result.ImportedTileIds.Count,
        importedElements = result.ImportedElementCount,
        groups = result.CreatedGroupCount,
        summary = result.SummaryMessage,
        warnings = result.WarningMessages
    };

    /// <summary>
    /// Links the PLATEAU 2D linework one grid (tile) at a time: each grid's DXF is written off-thread in the
    /// project's shared coordinates into the folder next to the project, then linked by shared coordinates or,
    /// when the grid was linked before, refreshed in place on the Revit API thread. Small per-grid files keep
    /// each load small, which avoids the crash a single combined DXF caused on large areas.
    /// </summary>
    private static async Task<object?> LinkDxfLineworkAsync(
        ContextImportPlan plan,
        PlateauLinkedDxfTarget target,
        string expectedDocumentId,
        Document expectedDocument,
        IProgress<JobProgress> progress,
        CancellationToken ct,
        ICoordinateTransformer transformer,
        Func<bool> tryCommit)
    {
        var importer = new PlateauContextDxfImporter();
        var warnings = new List<string>(plan.WarningMessages);

        progress.Report(new JobProgress { Phase = "importing", Percent = 80, Message = "Building 2D outlines…" });
        using PlateauLinkedDxfFiles files = target.OpenFiles();

        // 1) Split the merged plan into one plan per grid and stage a small DXF for each (pure file IO, off
        //    the Revit UI thread). Grids that produce nothing are skipped and keep any earlier link.
        List<ContextImportPlan> perGridPlans = SplitPlanByTile(plan);
        var grids = new List<PlateauLinkedDxfGrid>();
        for (int i = 0; i < perGridPlans.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            ContextImportPlan gridPlan = perGridPlans[i];
            PlateauLinkedDxfGrid? grid = StageGrid(importer, files, target.Frame, plan, gridPlan, warnings);
            if (grid is null) continue;

            grids.Add(grid);
            progress.Report(new JobProgress
            {
                Phase = "importing",
                Current = i + 1,
                Total = perGridPlans.Count,
                Percent = 80 + (int)Math.Round((i + 1) / (double)Math.Max(1, perGridPlans.Count) * 10), // 80–90%
                Message = $"Building 2D outlines… ({i + 1}/{perGridPlans.Count})"
            });
        }

        ct.ThrowIfCancellationRequested();
        if (grids.Count == 0)
        {
            throw new InvalidOperationException(
                warnings.FirstOrDefault()
                ?? "The selected PLATEAU tiles produced no 2D outlines to link.");
        }

        // 2) Link or refresh every grid on the Revit thread. The refresh checks for a cancellation that
        //    arrived while this call was queued before it writes anything.
        progress.Report(new JobProgress { Phase = "importing", Percent = 90, Message = $"Linking {grids.Count} grid(s)…" });
        PlateauLinkedDxfSummary summary = await PlateauContextJobs.InvokeAsync(ct, expectedDocumentId,
            doc =>
            {
                ct.ThrowIfCancellationRequested();
                PlateauGroundImportHandler.EnsureSamePlacement(plan.ReferenceContext, ResolveReference(doc, transformer, new ModuleStateStorage()));
                return new PlateauLinkedDxfImporter().Refresh(doc, target, PlateauLinkedDxfSource.Local, grids, files, ct, tryCommit);
            },
            expectedDocument).ConfigureAwait(false);

        warnings.AddRange(summary.Warnings);
        progress.Report(new JobProgress { Phase = "completed", Percent = 100, Message = "Import complete" });

        return (object?)new
        {
            tilesImported = summary.LinkedGrids,
            importedElements = summary.LinkedFeatures,
            groups = 0,
            mode = "dxf",
            summary = summary.Describe(),
            warnings
        };
    }

    internal static PlateauLinkedDxfGrid? StageGrid(
        PlateauContextDxfImporter importer,
        PlateauLinkedDxfFiles files,
        PlateauLinkedDxfFrame frame,
        ContextImportPlan plan,
        ContextImportPlan gridPlan,
        List<string> warnings)
    {
        string tileId = gridPlan.SelectedTileIds.Single();
        PlateauContextDxfImporter.DxfBuildResult? build = null;
        PlateauLinkedDxfStagedFile? staged = files.Stage(path => build = importer.WriteModelDxf(gridPlan, path, frame));
        warnings.AddRange(build!.Warnings);
        if (staged is null || build.FeatureCount == 0) return null;

        // Even a complete scan can lose outlines or fills when geometry is cleaned and written.
        bool complete = PlateauLinkedDxfImporter.IsComplete(plan, tileId) && build.Warnings.Count == 0;
        return new PlateauLinkedDxfGrid(tileId, staged, complete, build.FeatureCount);
    }

    /// <summary>
    /// Returns one shallow-copied plan per distinct <see cref="ContextShapePlan.TileId"/>, each
    /// carrying only that tile's shapes. Ordered by tile id for predictable layering.
    /// </summary>
    internal static List<ContextImportPlan> SplitPlanByTile(ContextImportPlan plan)
    {
        return plan.Shapes
            .GroupBy(shape => shape.TileId, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new ContextImportPlan
            {
                SourceFolderPath = plan.SourceFolderPath,
                ReferenceContext = plan.ReferenceContext,
                GeometryImportMode = plan.GeometryImportMode,
                SourceModels = plan.SourceModels,
                SelectedFeatureTypes = plan.SelectedFeatureTypes,
                SelectedTileIds = new[] { group.Key },
                Shapes = group.ToArray(),
                WarningMessages = Array.Empty<string>()
            })
            .ToList();
    }

    private sealed class ImportPrep
    {
        public ImportPrep(PlateauImportReferenceContext? referenceContext, PlateauImportState? existingState, string documentId, Document document, PlateauLinkedDxfTarget? linkTarget)
        {
            ReferenceContext = referenceContext;
            ExistingState = existingState;
            DocumentId = documentId;
            Document = document;
            LinkTarget = linkTarget;
        }

        public PlateauImportReferenceContext? ReferenceContext { get; }

        public PlateauImportState? ExistingState { get; }

        public string DocumentId { get; }

        public Document Document { get; }

        /// <summary>Where linked linework goes; set only for a DXF request.</summary>
        public PlateauLinkedDxfTarget? LinkTarget { get; }
    }
}
