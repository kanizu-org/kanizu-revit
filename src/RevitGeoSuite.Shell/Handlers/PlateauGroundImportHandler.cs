using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Plateau.Dem;
using RevitGeoSuite.Core.Plateau.Gsi;
using RevitGeoSuite.Core.Plateau.Terrain;
using RevitGeoSuite.Core.Plateau.Tiles3D;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.RevitInterop;
using RevitGeoSuite.RevitInterop.GeoPlacement;
using RevitGeoSuite.RevitInterop.Storage;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;

namespace RevitGeoSuite.Shell.Handlers;

/// <summary>
/// <c>plateau.importGround</c> — builds or refreshes the native Revit <see cref="Autodesk.Revit.DB.Toposolid"/>
/// for PLATEAU ground from DEM at correct heights, anchored on the project's georeference. Two sources feed the
/// same grid builder + toposolid importer:
/// <list type="bullet">
/// <item><c>local</c> — scans a PLATEAU folder and builds a <see cref="DemSampler"/> from its Relief
/// (dem) surfaces. Orthometric, so no geoid offset.</item>
/// <item><c>online</c> — fetches PLATEAU terrain from Cesium Ion (quantized-mesh) over a radius around
/// the project and builds a <see cref="DemSampler"/> from it. Ellipsoidal, so a geoid offset applies.</item>
/// <item><c>gsi</c> — loads GSI elevation tiles (国土地理院 標高タイル) over a radius around the project. They are already
/// elevations, so no geoid offset, no ion token, and every requested ground point must have a GSI elevation.</item>
/// </list>
/// </summary>
public sealed class PlateauGroundImportHandler : IRpcHandler
{
    private static readonly PlateauFeatureType[] LocalGroundFeatureTypes = { PlateauFeatureType.Relief };
    private readonly JobManager jobs;

    public PlateauGroundImportHandler(JobManager jobs)
    {
        this.jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
    }

    public string Method => "plateau.importGround";

    public Task<object?> HandleAsync(object? payload)
    {
        JObject? jobj = payload as JObject;
        string? path = jobj?.Value<string>("path");
        List<string>? tileIds = jobj?.Value<JArray>("tileIds")?.Select(t => t.ToString()).ToList();
        string source = jobj?.Value<string>("source") ?? "local";
        bool isOnline = string.Equals(source, "online", StringComparison.OrdinalIgnoreCase);
        bool isGsi = string.Equals(source, "gsi", StringComparison.OrdinalIgnoreCase);
        if (!isOnline && !isGsi && !string.Equals(source, "local", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Unknown ground source '{source}'.");
        }

        if (isGsi)
        {
            ValidateGsiRequest(jobj);
        }

        double gridSpacingMeters = jobj?.Value<double?>("gridSpacingMeters") ?? PlateauGroundSurfaceBuilder.DefaultGridSpacingMeters;
        double radiusMeters = jobj?.Value<double?>("radiusMeters") ?? 600d;
        double? manualGeoidOffsetMeters = isOnline ? jobj?.Value<double?>("geoidOffsetMeters") : null;
        IGeoidModel? onlineGeoidModel = !isOnline
            ? null
            : manualGeoidOffsetMeters.HasValue
                ? new ConstantGeoidModel(manualGeoidOffsetMeters.Value, "Manual")
                : Egm2008GeoidModel.Instance;
        string? requestedDocumentId = jobj?.Value<string>("documentId")?.Trim();
        // Only the PLATEAU terrain source reads a token; GSI needs none.
        string ionToken = isOnline ? ResolveCesiumIonToken(jobj?.Value<string>("ionToken")) : string.Empty;
        if (isOnline && string.IsNullOrWhiteSpace(ionToken))
        {
            throw new InvalidOperationException(
                "A Cesium Ion access token is required for online PLATEAU terrain import. Enter your token in the import options or set KANIZU_CESIUM_ION_TOKEN.");
        }
        if (!isOnline && !isGsi && string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("Path is required.");
        }
        if (!isOnline && !isGsi && (tileIds == null || tileIds.Count == 0))
        {
            throw new InvalidOperationException("At least one tile ID is required.");
        }

        string jobId = jobs.Start(async (ct, progress) =>
        {
            var transformer = new CoordinateTransformer(new CrsRegistry());

            // 1) Resolve the georeference anchor on the Revit API thread and bind the job to this document.
            progress.Report(new JobProgress { Phase = "preparing", Percent = 0, Message = "Resolving georeference…" });
            (PlateauImportReferenceContext? referenceContext, string capturedDocumentId, Document capturedDocument) =
                await RevitContext.Instance.InvokeWithExpectedDocumentAsync(requestedDocumentId, "PLATEAU ground import", doc =>
                    (ResolveReference(doc, transformer), DocumentIdentity.Create(doc), doc)).ConfigureAwait(false);

            if (referenceContext is null)
            {
                throw new InvalidOperationException(
                    "This project isn't georeferenced yet. Complete Georeference Setup (CRS + Project Base Point) before importing ground.");
            }

            ct.ThrowIfCancellationRequested();

            // 2) Build a DEM sampler from the chosen source (off the Revit thread).
            var warnings = new List<string>();
            DemSampler? sampler;
            GsiGround? gsiGround = null;
            if (isGsi)
            {
                progress.Report(new JobProgress { Phase = "downloading", Percent = 15, Message = "Loading GSI elevation tiles…" });
                var tileProgress = new Progress<string>(message =>
                    progress.Report(new JobProgress { Phase = "downloading", Percent = 50, Message = message }));
                var loader = new GsiDemLoader(GsiDemTileCache.CreateDefault(), new GsiDemHttpTransport());
                gsiGround = await RunStageAsync("gsi-elevation", () => GsiGroundSampler.BuildAsync(
                    loader,
                    referenceContext.AnchorProjectedCoordinate,
                    radiusMeters,
                    gridSpacingMeters,
                    transformer,
                    referenceContext.ProjectCrs,
                    PlateauGroundSurfaceBuilder.DefaultMaxPoints,
                    tileProgress,
                    ct)).ConfigureAwait(false);
                sampler = gsiGround.Sampler;
                warnings.AddRange(gsiGround.Warnings);
            }
            else if (isOnline)
            {
                progress.Report(new JobProgress { Phase = "downloading", Percent = 15, Message = "Resolving PLATEAU terrain…" });
                var transport = new CesiumTerrainHttpTransport();
                CesiumTerrainSource terrainSource = await RunStageAsync("terrain-endpoint", () =>
                    CesiumIonTerrainEndpoint.ResolveAsync(CesiumIonTerrainEndpoint.PlateauTerrainAssetId, ionToken, transport, ct)).ConfigureAwait(false);

                (double west, double south, double east, double north) =
                    BoundingBox(referenceContext.AnchorLatitude, referenceContext.AnchorLongitude, radiusMeters);
                var tileProgress = new Progress<string>(message =>
                    progress.Report(new JobProgress { Phase = "downloading", Percent = 50, Message = message }));
                sampler = await RunStageAsync("terrain-sampler", () => new CesiumTerrainSampler(transport).BuildAsync(
                    terrainSource, west, south, east, north, transformer, referenceContext.ProjectCrs, warnings, tileProgress, ct)).ConfigureAwait(false);
                if (sampler is null || sampler.IsEmpty)
                {
                    string detail = warnings.Count > 0
                        ? " (" + string.Join(" | ", warnings.Skip(Math.Max(0, warnings.Count - 2))) + ")"
                        : string.Empty;
                    throw new InvalidOperationException(
                        "No PLATEAU terrain was available for this area. Try a larger radius, or check the Cesium Ion token." + detail);
                }
            }
            else
            {
                progress.Report(new JobProgress { Phase = "scanning", Percent = 10, Message = "Scanning folder…" });
                PlateauFolderScanResult scanResult = RunStage("scan", () =>
                    ScanLocalGroundFolder(path!, tileIds, p =>
                    {
                        ct.ThrowIfCancellationRequested();
                        progress.Report(new JobProgress
                        {
                            Phase = "scanning",
                            Current = p.Current,
                            Total = p.Total,
                            Percent = 10 + (int)Math.Round(p.Percent * 0.45), // scan occupies 10–55%
                            Message = p.CurrentFileName
                        });
                    }));

                ct.ThrowIfCancellationRequested();
                progress.Report(new JobProgress { Phase = "building", Percent = 60, Message = "Reading DEM surfaces…" });
                sampler = RunStage("relief-sampler", () =>
                    new ContextGeometryBuilder(transformer).BuildReliefSampler(scanResult, referenceContext, tileIds, warnings));
                if (sampler is null || sampler.IsEmpty)
                {
                    string unreadable = scanResult.UnreadableFilePaths.Count > 0
                        ? " These files could not be read: " + string.Join(", ", scanResult.UnreadableFilePaths.Select(System.IO.Path.GetFileName)) + ". Fix them or download them again."
                        : string.Empty;
                    throw new InvalidOperationException(
                        "The selected tiles contain no DEM (Relief) surfaces. Pick tiles that include a 'dem' dataset, or download it for this area." + unreadable);
                }
            }

            ct.ThrowIfCancellationRequested();

            // 3) Grid-sample the ground into Revit-frame points.
            progress.Report(new JobProgress { Phase = "building", Percent = 75, Message = "Sampling ground grid…" });
            // Cesium terrain is ellipsoidal and needs the geoid. Local PLATEAU DEM and GSI tiles are already elevations.
            PlateauGroundSurfaceBuilder.GroundSurfaceResult ground = RunStage("ground-grid", () => isOnline
                ? new PlateauGroundSurfaceBuilder().Build(sampler, referenceContext, gridSpacingMeters, onlineGeoidModel!, transformer)
                : new PlateauGroundSurfaceBuilder().Build(sampler, referenceContext, gridSpacingMeters, geoidOffsetMeters: 0d));
            warnings.AddRange(ground.Warnings);
            if (gsiGround is not null)
            {
                EnsureCompleteGsiGround(ground);
                string? coarser = gsiGround.CoarserFallbackWarning();
                if (coarser is not null)
                {
                    warnings.Add(coarser);
                }
            }

            if (ground.PointCount < 3)
            {
                throw new InvalidOperationException(
                    "Not enough ground points fell inside the DEM coverage to build a surface. Try a finer grid or different tiles.");
            }

            ct.ThrowIfCancellationRequested();

            // 4) Create or refresh the toposolid on the Revit API thread (bound to the captured document).
            //    An incomplete DEM source is refused there before the model is read; see DemSampler.Gaps.
            IReadOnlyList<string> sourceGaps = sampler.Gaps;
            progress.Report(new JobProgress { Phase = "importing", Percent = 88, Message = $"Building the toposolid from {ground.PointCount:N0} points…" });
            PlateauTopographyImporter.TopographyImportResult result = await RevitContext.Instance.InvokeWithExpectedDocumentAsync(
                capturedDocumentId,
                "PLATEAU ground import",
                doc => RunStage("topography", () =>
                {
                    if (isGsi)
                    {
                        EnsureSamePlacement(referenceContext, ResolveReference(doc, transformer));
                    }

                    return new PlateauTopographyImporter().Import(doc, ground.Points, sourceGaps, warnings, ct);
                }),
                capturedDocument).ConfigureAwait(false);

            progress.Report(new JobProgress { Phase = "completed", Percent = 100, Message = "Ground import complete" });

            string summary = string.Format(
                CultureInfo.InvariantCulture,
                result.Unchanged
                    ? "The imported toposolid already matches these {0:N0} DEM points at {1:0.##} m spacing, so it was left unchanged."
                    : result.ReplacedSurfaceCount > 0
                        ? "Replaced the imported toposolid with one built from {0:N0} DEM points at {1:0.##} m spacing."
                        : "Created a toposolid from {0:N0} DEM points at {1:0.##} m spacing.",
                result.PointCount,
                ground.EffectiveSpacingMeters);
            if (gsiGround is not null)
            {
                summary += " " + gsiGround.Describe();
            }

            return (object?)new
            {
                mode = "ground",
                surfaceId = result.SurfaceId.Value,
                pointCount = result.PointCount,
                replaced = result.ReplacedSurfaceCount,
                spacingMeters = ground.EffectiveSpacingMeters,
                summary,
                warnings = result.Warnings
            };
        });

        return Task.FromResult<object?>(new JobStarted { JobId = jobId });
    }

    /// <summary>
    /// The <c>gsi</c> source takes only documentId, jobId, radiusMeters and gridSpacingMeters. A folder, grid,
    /// token or geoid offset means the request was built for another source, so it is refused rather than ignored.
    /// </summary>
    internal static void ValidateGsiRequest(JObject? request)
    {
        foreach (string field in new[] { "path", "tileIds", "gridIds", "ionToken", "geoidOffsetMeters" })
        {
            JToken? value = request?[field];
            if (value is not null && value.Type != JTokenType.Null)
            {
                throw new InvalidOperationException(
                    $"GSI elevation tiles don't use '{field}'. Their heights are already elevations and need no folder, grid, token or geoid offset.");
            }
        }

        if (string.IsNullOrWhiteSpace(request?.Value<string>("documentId")))
        {
            throw new InvalidOperationException("A GSI ground import must name the project it is for. Reopen the import page and try again.");
        }
    }

    /// <summary>Refuses a GSI ground whose grid did not land entirely inside the GSI elevation it was built from.</summary>
    internal static void EnsureCompleteGsiGround(PlateauGroundSurfaceBuilder.GroundSurfaceResult ground)
    {
        if (ground.SkippedSampleCount > 0)
        {
            throw new GsiDemException(
                GsiDemFailure.NoCoverage,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:N0} ground points fell outside the GSI elevation that was loaded. The ground was not changed.",
                    ground.SkippedSampleCount));
        }
    }

    /// <summary>Refuses to commit ground built for a placement the project no longer has.</summary>
    internal static void EnsureSamePlacement(PlateauImportReferenceContext built, PlateauImportReferenceContext? current)
    {
        string? change = PlateauGroundPlacement.Change(built, current);
        if (change is not null)
        {
            throw new PlateauGroundRefusedException(
                $"The ground was not imported because {change} while GSI elevation was loading. The model is unchanged. Import the ground again.");
        }
    }

    private static PlateauImportReferenceContext? ResolveReference(Document doc, CoordinateTransformer transformer)
    {
        var geoStore = new GeoProjectInfoStorage();
        var moduleStateStore = new ModuleStateStorage();
        var reader = new ProjectLocationReader(geoStore, moduleStateStore: moduleStateStore);
        var currentState = reader.Read(doc);
        var handle = new RevitDocumentHandle(doc);
        var info = geoStore.Load(handle);
        var resolver = new PlateauImportReferenceResolver(transformer, new RevitPlateauImportLocalBasisProvider(doc));
        return resolver.Resolve(currentState, info, PlateauImportReferenceSource.WorkingProjectBasePoint);
    }

    internal static PlateauFolderScanResult ScanLocalGroundFolder(
        string folderPath,
        IReadOnlyCollection<string>? tileIds,
        Action<PlateauScanProgress>? reportProgress = null)
    {
        var scanService = new PlateauFolderScanService(new CityGmlParser());
        return scanService.ScanFolder(
            folderPath,
            reportProgress,
            selectedTileIds: tileIds,
            selectedFeatureTypes: LocalGroundFeatureTypes);
    }

    private static string ResolveCesiumIonToken(string? payloadToken)
    {
        if (!string.IsNullOrWhiteSpace(payloadToken))
        {
            return payloadToken!.Trim();
        }

        string? envToken = Environment.GetEnvironmentVariable("KANIZU_CESIUM_ION_TOKEN");
        if (!string.IsNullOrWhiteSpace(envToken))
        {
            return envToken!.Trim();
        }

        envToken = Environment.GetEnvironmentVariable("REVITGEOSUITE_CESIUM_ION_TOKEN");
        return string.IsNullOrWhiteSpace(envToken) ? string.Empty : envToken!.Trim();
    }

    // Tags failures with the stage and the first RevitGeoSuite stack frame so a low-context CLR
    // message (e.g. "Array dimensions exceeded supported range") still pinpoints where it threw.
    private static T RunStage<T>(string stage, Func<T> work)
    {
        try
        {
            return work();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (PlateauGroundRefusedException)
        {
            // Already a complete, user-facing reason, and the model is unchanged.
            throw;
        }
        catch (GsiDemException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"[{stage}] {ex.GetType().Name}: {ex.Message} @ {FirstAppFrame(ex)}", ex);
        }
    }

    private static async Task<T> RunStageAsync<T>(string stage, Func<Task<T>> work)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (GsiDemException)
        {
            // Already a complete, user-facing reason, and nothing was changed.
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"[{stage}] {ex.GetType().Name}: {ex.Message} @ {FirstAppFrame(ex)}", ex);
        }
    }

    // Lon/lat box of the given metric radius around a point (small-area equirectangular approximation).
    private static (double West, double South, double East, double North) BoundingBox(double latitudeDegrees, double longitudeDegrees, double radiusMeters)
    {
        const double metersPerDegreeLat = 111320d;
        double deltaLat = radiusMeters / metersPerDegreeLat;
        double cosLat = Math.Cos(latitudeDegrees * Math.PI / 180d);
        double deltaLon = radiusMeters / (metersPerDegreeLat * Math.Max(0.01d, Math.Abs(cosLat)));
        return (longitudeDegrees - deltaLon, latitudeDegrees - deltaLat, longitudeDegrees + deltaLon, latitudeDegrees + deltaLat);
    }

    private static string FirstAppFrame(Exception ex)
    {
        string? stack = ex.StackTrace;
        if (string.IsNullOrEmpty(stack))
        {
            return "no stack";
        }

        foreach (string line in stack!.Split('\n'))
        {
            if (line.IndexOf("RevitGeoSuite", StringComparison.Ordinal) >= 0)
            {
                return line.Trim();
            }
        }

        return stack!.Split('\n')[0].Trim();
    }
}
