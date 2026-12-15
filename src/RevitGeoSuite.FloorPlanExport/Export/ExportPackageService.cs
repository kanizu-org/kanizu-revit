using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using RevitGeoSuite.FloorPlanExport.Core.Coordinates;
using RevitGeoSuite.FloorPlanExport.Core.Diagnostics;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Core.Preview;
using RevitGeoSuite.FloorPlanExport.Core.Qgis;
using RevitGeoSuite.FloorPlanExport.Core.Shapefile;

namespace RevitGeoSuite.FloorPlanExport.Export;

public sealed class ExportPackageService
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public ExportPackageResult BuildPackage(
        PreparedExportSession session,
        ExportDiagnosticsReport report,
        FloorGeoPackageExportResult exportResult,
        CancellationToken cancellationToken = default,
        Action<string>? onOutputWritten = null)
    {
        if (session == null)
        {
            throw new ArgumentNullException(nameof(session));
        }

        if (report == null)
        {
            throw new ArgumentNullException(nameof(report));
        }

        if (exportResult == null)
        {
            throw new ArgumentNullException(nameof(exportResult));
        }

        cancellationToken.ThrowIfCancellationRequested();

        string? packageDirectory = session.PackageOptions.Enabled
            ? Path.Combine(session.OutputDirectory, $"handoff-package-{DateTime.Now:yyyyMMdd-HHmmss}")
            : null;
        if (!string.IsNullOrWhiteSpace(packageDirectory))
        {
            Directory.CreateDirectory(packageDirectory);
            onOutputWritten?.Invoke(packageDirectory!);
        }

        ExportPackageManifest manifest = BuildManifest(session, exportResult, packageDirectory, report.ExportedAtUtc);

        string? diagnosticsReportPath = exportResult.DiagnosticsReportPath;
        if (!string.IsNullOrWhiteSpace(diagnosticsReportPath) && File.Exists(diagnosticsReportPath))
        {
            string diagnosticsOutputPath = diagnosticsReportPath!;
            if (!string.IsNullOrWhiteSpace(packageDirectory))
            {
                diagnosticsOutputPath = Path.Combine(packageDirectory!, Path.GetFileName(diagnosticsReportPath));
                File.Copy(diagnosticsReportPath, diagnosticsOutputPath, overwrite: true);
            }

            manifest.Files.Add(new ExportPackageManifestFile
            {
                Kind = "diagnostics",
                RelativePath = Path.GetFileName(diagnosticsOutputPath) ?? string.Empty,
                OutputFilePath = diagnosticsOutputPath,
            });
        }

        string? verticalSidecarPath = exportResult.VerticalCirculationSidecarPath;
        string? verticalSidecarJson = exportResult.VerticalCirculationSidecarJson;
        if (!string.IsNullOrWhiteSpace(verticalSidecarPath)
            && (verticalSidecarJson != null || File.Exists(verticalSidecarPath)))
        {
            WriteVerticalCirculationSidecar(
                manifest,
                packageDirectory,
                verticalSidecarPath!,
                verticalSidecarJson,
                onOutputWritten);
        }

        if (!string.IsNullOrWhiteSpace(packageDirectory))
        {
            string packageDirectoryPath = packageDirectory!;
            foreach (ExportPackageManifestFile artifact in manifest.Files.Where(file => file.IsArtifact))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ExportArtifactResult? sourceArtifact = exportResult.ArtifactResults.FirstOrDefault(result =>
                    string.Equals(result.ArtifactKey, artifact.ArtifactKey, StringComparison.Ordinal));
                if (sourceArtifact != null && !string.IsNullOrWhiteSpace(artifact.OutputFilePath))
                {
                    CopyArtifactOutput(sourceArtifact.OutputFilePath, artifact.OutputFilePath);
                    onOutputWritten?.Invoke(packageDirectoryPath);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            WritePreviewImages(session, manifest, packageDirectoryPath, cancellationToken);

            if (session.PackageOptions.IncludeLegendFile)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WriteLegendFile(session, manifest, packageDirectoryPath);
            }

        }

        // The QGIS project goes beside the files it opens: into the package when there is one,
        // else into the output folder next to the exported files.
        string? qgisProjectPath = null;
        List<string> qgisArtifactPaths = new();
        if (session.PackageOptions.GenerateQgisArtifacts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string qgisTarget = packageDirectory ?? session.OutputDirectory;
            qgisProjectPath = WriteQgisArtifacts(session, manifest, qgisTarget, cancellationToken);
            onOutputWritten?.Invoke(qgisTarget);
            qgisArtifactPaths = manifest.Files
                .Where(file => file.Kind is "qgis-project" or "qgis-style" or "qgis-metadata")
                .Select(file => file.OutputFilePath)
                .ToList();
        }

        string? manifestPath = null;
        if (!string.IsNullOrWhiteSpace(packageDirectory))
        {
            string packageDirectoryPath = packageDirectory!;
            manifestPath = Path.Combine(packageDirectoryPath, "package-manifest.json");
            manifest.Files.Add(new ExportPackageManifestFile
            {
                Kind = "manifest",
                RelativePath = "package-manifest.json",
                OutputFilePath = manifestPath,
            });
        }

        PackageValidationResult? validationResult = null;
        if (session.PackageOptions.ValidateAfterWrite)
        {
            cancellationToken.ThrowIfCancellationRequested();
            validationResult = new PackageValidationService().Validate(manifest);
            manifest.ValidationResult = validationResult;
        }

        if (!string.IsNullOrWhiteSpace(packageDirectory))
        {
            string packageDirectoryPath = packageDirectory!;
            WriteQaReport(report, manifest, packageDirectoryPath);

            if (session.PackageOptions.GenerateQgisArtifacts)
            {
                WriteReadmeFile(session, manifest, packageDirectoryPath);
            }

            File.WriteAllText(manifestPath!, JsonConvert.SerializeObject(manifest, Formatting.Indented));
        }

        return new ExportPackageResult(manifest, packageDirectory, manifestPath, validationResult, qgisProjectPath, qgisArtifactPaths);
    }

    /// <summary>
    /// Attaches a standalone vertical-circulation v2 handover published at export commit to an already
    /// built <see cref="ExportPackageResult"/>: writes the exact committed JSON text captured under the
    /// standalone lock into the handoff package (never rereading the public output file) and updates
    /// <c>package-manifest.json</c>.
    /// </summary>
    public void AttachPublishedVerticalCirculation(
        ExportPackageResult packageResult,
        string sidecarPath,
        string exactSidecarJson,
        Action<string>? onOutputWritten = null)
    {
        if (packageResult is null)
        {
            throw new ArgumentNullException(nameof(packageResult));
        }

        if (string.IsNullOrWhiteSpace(sidecarPath))
        {
            throw new ArgumentException("Sidecar path is required.", nameof(sidecarPath));
        }

        if (exactSidecarJson is null)
        {
            throw new ArgumentNullException(nameof(exactSidecarJson));
        }

        WriteVerticalCirculationSidecar(
            packageResult.Manifest,
            packageResult.PackageDirectory,
            sidecarPath,
            exactSidecarJson,
            onOutputWritten);

        if (!string.IsNullOrWhiteSpace(packageResult.ManifestPath))
        {
            WriteUtf8NoBomAtomically(
                packageResult.ManifestPath!,
                JsonConvert.SerializeObject(packageResult.Manifest, Formatting.Indented));
        }
    }

    /// <summary>
    /// Refreshes <c>qa-report.json</c> inside an existing handoff package after post-commit warnings
    /// (for example standalone handover publication warnings) are recorded.
    /// </summary>
    public void RefreshQaReport(ExportDiagnosticsReport report, ExportPackageResult packageResult)
    {
        if (report is null || packageResult is null || string.IsNullOrWhiteSpace(packageResult.PackageDirectory))
        {
            return;
        }

        string qaPath = Path.Combine(packageResult.PackageDirectory!, "qa-report.json");
        if (!File.Exists(qaPath))
        {
            return;
        }

        WriteQaReportContent(report, packageResult.Manifest, qaPath);
    }

    internal static void WriteVerticalCirculationSidecar(
        ExportPackageManifest manifest,
        string? packageDirectory,
        string sidecarPath,
        string? exactSidecarJson,
        Action<string>? onOutputWritten = null)
    {
        if (manifest is null)
        {
            throw new ArgumentNullException(nameof(manifest));
        }

        if (string.IsNullOrWhiteSpace(sidecarPath))
        {
            throw new ArgumentException("Sidecar path is required.", nameof(sidecarPath));
        }

        string sidecarOutputPath = sidecarPath;
        if (!string.IsNullOrWhiteSpace(packageDirectory))
        {
            sidecarOutputPath = Path.Combine(packageDirectory!, Path.GetFileName(sidecarPath));
            if (exactSidecarJson != null)
            {
                WriteUtf8NoBomAtomically(sidecarOutputPath, exactSidecarJson);
            }
            else
            {
                File.Copy(sidecarPath, sidecarOutputPath, overwrite: true);
            }

            onOutputWritten?.Invoke(packageDirectory!);
        }

        manifest.Files.RemoveAll(file =>
            string.Equals(file.Kind, "vertical-circulation-v2", StringComparison.Ordinal));
        manifest.Files.Add(new ExportPackageManifestFile
        {
            Kind = "vertical-circulation-v2",
            RelativePath = Path.GetFileName(sidecarOutputPath) ?? string.Empty,
            OutputFilePath = sidecarOutputPath,
        });
    }

    private static void WriteUtf8NoBomAtomically(string filePath, string text)
    {
        string fullPath = Path.GetFullPath(filePath);
        string directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException($"'{filePath}' has no directory.", nameof(filePath));
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            byte[] bytes = Utf8NoBom.GetBytes(text);
            using (FileStream stream = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(fullPath))
            {
                try
                {
                    File.Replace(temp, fullPath, destinationBackupFileName: null);
                }
                catch (Exception ex) when ((ex is IOException || ex is PlatformNotSupportedException) && File.Exists(temp))
                {
                    File.Delete(fullPath);
                    File.Move(temp, fullPath);
                }
            }
            else
            {
                File.Move(temp, fullPath);
            }
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    private static ExportPackageManifest BuildManifest(
        PreparedExportSession session,
        FloorGeoPackageExportResult exportResult,
        string? packageDirectory,
        DateTimeOffset exportedAtUtc)
    {
        ExportPackageManifest manifest = new()
        {
            SourceModelName = session.SourceModelName,
            SourceDocumentKey = session.SourceDocumentKey,
            ProfileName = session.ProfileName,
            SchemaProfileName = session.ActiveSchemaProfile.Name,
            ValidationPolicyProfileName = session.ActiveValidationPolicyProfile.Name,
            OperatorName = Environment.UserName ?? string.Empty,
            CoordinateMode = session.CoordinateMode.ToString(),
            SourceEpsg = session.SourceEpsg,
            SourceCoordinateSystemId = session.SourceCoordinateSystemId,
            SourceCoordinateSystemDefinition = session.SourceCoordinateSystemDefinition,
            PackagingMode = session.PackageOptions.PackagingMode.ToString(),
            PackageDirectory = packageDirectory ?? string.Empty,
            TargetEpsg = session.OutputEpsg,
            ExportedAtUtc = exportedAtUtc,
            IncludedLinks = session.IncludedLinks
                .Select(link => ExportLinkedModelInfo.Create(
                    link.LinkInstanceId,
                    link.LinkInstanceName,
                    link.SourceDocumentKey,
                    link.SourceDocumentName))
                .ToList(),
        };

        foreach (ExportArtifactResult artifact in exportResult.ArtifactResults)
        {
            string kind = string.Equals(Path.GetExtension(artifact.OutputFilePath), ".shp", StringComparison.OrdinalIgnoreCase)
                ? "shapefile"
                : "gpkg";
            manifest.Files.Add(new ExportPackageManifestFile
            {
                ArtifactKey = artifact.ArtifactKey,
                Kind = kind,
                RelativePath = Path.GetFileName(artifact.OutputFilePath),
                OutputFilePath = string.IsNullOrWhiteSpace(packageDirectory)
                    ? artifact.OutputFilePath
                    : Path.Combine(packageDirectory, Path.GetFileName(artifact.OutputFilePath)),
                PackagingMode = artifact.PackagingMode.ToString(),
                Disposition = artifact.Disposition.ToString(),
                FeatureCount = artifact.FeatureCount,
                ContributingViewIds = artifact.ContributingViewIds.ToList(),
                ContributingViewNames = artifact.ContributingViewNames.ToList(),
                ContributingLevelNames = artifact.ContributingLevelNames.ToList(),
                ContainedLayers = artifact.LayerNames.ToList(),
                MandatoryLayers = artifact.LayerNames.ToList(),
                IsArtifact = true,
            });
        }

        return manifest;
    }

    private static void CopyArtifactOutput(string sourcePath, string destinationPath)
    {
        if (string.Equals(Path.GetExtension(sourcePath), ".shp", StringComparison.OrdinalIgnoreCase))
        {
            CopyShapefileSet(sourcePath, destinationPath);
            return;
        }

        File.Copy(sourcePath, destinationPath, overwrite: true);
    }

    private static void CopyShapefileSet(string sourceShapefilePath, string destinationShapefilePath)
    {
        string sourceDirectory = Path.GetDirectoryName(sourceShapefilePath) ?? string.Empty;
        string destinationDirectory = Path.GetDirectoryName(destinationShapefilePath) ?? string.Empty;
        string sourceStem = Path.GetFileNameWithoutExtension(sourceShapefilePath);
        string destinationStem = Path.GetFileNameWithoutExtension(destinationShapefilePath);

        if (string.IsNullOrWhiteSpace(sourceDirectory) || string.IsNullOrWhiteSpace(destinationDirectory))
        {
            throw new FileNotFoundException("Could not resolve shapefile source or destination directory.", sourceShapefilePath);
        }

        string[] sourceFiles = Directory.GetFiles(sourceDirectory, sourceStem + ".*");
        if (sourceFiles.Length == 0)
        {
            throw new FileNotFoundException("Could not find any shapefile components for the exported artifact.", sourceShapefilePath);
        }

        Directory.CreateDirectory(destinationDirectory);
        foreach (string sourceFile in sourceFiles)
        {
            string destinationFile = Path.Combine(destinationDirectory, destinationStem + Path.GetExtension(sourceFile));
            File.Copy(sourceFile, destinationFile, overwrite: true);
        }
    }

    private static void WritePreviewImages(
        PreparedExportSession session,
        ExportPackageManifest manifest,
        string packageDirectory,
        CancellationToken cancellationToken)
    {
        HashSet<string> usedFileNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (PreparedViewExportData view in session.Prepared.Views)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fileName = BuildUniquePreviewFileName(view, usedFileNames);
            string imagePath = Path.Combine(packageDirectory, fileName);
            using Bitmap bitmap = RenderPreviewBitmap(view);
            bitmap.Save(imagePath);
            manifest.Files.Add(new ExportPackageManifestFile
            {
                Kind = "preview-image",
                RelativePath = Path.GetFileName(imagePath),
                OutputFilePath = imagePath,
            });
        }
    }

    private static void WriteLegendFile(PreparedExportSession session, ExportPackageManifest manifest, string packageDirectory)
    {
        string legendPath = Path.Combine(packageDirectory, "legend.txt");
        File.WriteAllLines(
            legendPath,
            session.Prepared.Views
                .SelectMany(view => view.UnitLayer?.Features.OfType<ExportPolygon>() ?? Array.Empty<ExportPolygon>())
                .GroupBy(feature => feature.Attributes.TryGetValue("category", out object? value) ? value?.ToString() ?? "<none>" : "<none>")
                .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                .Select(group => $"{group.Key}: {group.Count()}"));
        manifest.Files.Add(new ExportPackageManifestFile
        {
            Kind = "legend",
            RelativePath = "legend.txt",
            OutputFilePath = legendPath,
        });
    }

    private static void WriteQaReport(ExportDiagnosticsReport report, ExportPackageManifest manifest, string packageDirectory)
    {
        string qaPath = Path.Combine(packageDirectory, "qa-report.json");
        WriteQaReportContent(report, manifest, qaPath);
        manifest.Files.Add(new ExportPackageManifestFile
        {
            Kind = "qa-report",
            RelativePath = "qa-report.json",
            OutputFilePath = qaPath,
        });
    }

    private static void WriteQaReportContent(ExportDiagnosticsReport report, ExportPackageManifest manifest, string qaPath)
    {
        object qaReport = new
        {
            report.SourceModelName,
            report.ProfileName,
            report.ExportedAtUtc,
            report.DurationMilliseconds,
            ValidationIssues = report.ValidationIssues.Select(issue => new
            {
                issue.Severity,
                issue.Code,
                issue.Message,
                issue.ViewName,
                issue.OwningViewId,
                issue.SourceElementId,
            }),
            Warnings = report.ExportWarnings,
            Views = report.Views.Select(view => new
            {
                view.ViewName,
                view.LevelName,
                view.DroppedPolygonCount,
                view.DroppedOpeningCount,
                view.SimplifiedPolygonCount,
                view.UnsnappedOpeningCount,
                view.UnassignedFloorTypes,
                view.UnsupportedOpeningFamilies,
            }),
            PackageValidation = manifest.ValidationResult,
        };
        WriteUtf8NoBomAtomically(qaPath, JsonConvert.SerializeObject(qaReport, Formatting.Indented));
    }

    private static string WriteQgisArtifacts(
        PreparedExportSession session,
        ExportPackageManifest manifest,
        string targetDirectory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(targetDirectory);
        bool isLegacy = session.OutputFormat == ExportFormat.LegacyShapefile;
        List<ExportPackageManifestFile> artifactFiles = manifest.Files.Where(file => file.IsArtifact).ToList();
        IReadOnlyList<AttributeDefinition>? unitAttributes = session.Prepared.Views
            .Select(view => view.UnitLayer?.Attributes)
            .FirstOrDefault(attributes => attributes != null);

        List<QgisArtifactSource> artifacts = artifactFiles
            .Select(file =>
            {
                bool isShapefile = string.Equals(Path.GetExtension(file.RelativePath), ".shp", StringComparison.OrdinalIgnoreCase);
                List<QgisArtifactLayer> layers = file.ContainedLayers
                    .Select(layerName => (LayerName: layerName, Kind: ToQgisLayerKind(layerName)))
                    .Where(entry => entry.Kind.HasValue)
                    .Select(entry => new QgisArtifactLayer(
                        entry.LayerName,
                        entry.Kind!.Value,
                        entry.Kind == QgisLayerKind.Unit ? ResolveUnitColorField(isShapefile, isLegacy, unitAttributes) : null))
                    .ToList();
                return new QgisArtifactSource(file.RelativePath, isShapefile, isLegacy, file.ContributingViewIds, layers);
            })
            .ToList();

        List<QgisFloorSource> floors = session.Prepared.Views
            .Select(view => new QgisFloorSource(
                view.ViewId,
                view.ViewName,
                view.LevelId,
                view.LevelOrdinal,
                (view.UnitLayer?.Features ?? Array.Empty<IExportFeature>())
                    .Select(feature => new QgisUnitColor(
                        ReadText(feature.Attributes, "id"),
                        ReadText(feature.Attributes, "category"),
                        ReadText(feature.Attributes, "preview_fill_color")))
                    .ToList()))
            .ToList();

        Bounds2D extent = ToOutputCrs(session, FeatureBoundsCalculator.FromFeatures(session.Prepared.Views.SelectMany(view =>
            (view.LevelLayer?.Features ?? Array.Empty<IExportFeature>())
                .Concat(view.UnitLayer?.Features ?? Array.Empty<IExportFeature>()))));
        string title = string.IsNullOrWhiteSpace(session.OutputNamePrefix) ? session.SourceModelName : session.OutputNamePrefix.Trim();
        // QGIS restores a CRS from its WKT, not from an EPSG code alone.
        string? crsWkt = CoordinateSystemCatalog.TryGetDefinitionWkt(session.OutputEpsg, out string wkt) ? wkt : null;
        QgisProject project = QgisProjectPlanner.Plan(title, session.OutputEpsg, crsWkt, extent, floors, artifacts);

        string projectFileName = $"{ToSafeFileName(title)}.qgs";
        string projectPath = Path.Combine(targetDirectory, projectFileName);
        File.WriteAllText(projectPath, QgisProjectWriter.WriteProject(project));
        manifest.Files.Add(new ExportPackageManifestFile
        {
            Kind = "qgis-project",
            RelativePath = projectFileName,
            OutputFilePath = projectPath,
        });

        // One style per layer name, for loading onto the files by hand. Unit styles carry every
        // floor's colours.
        foreach (IGrouping<string, QgisLayer> layerGroup in project.Floors
            .SelectMany(floor => floor.Layers)
            .GroupBy(layer => layer.FileLayerName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            QgisLayer first = layerGroup.First();
            QgisLayer style = first.Kind == QgisLayerKind.Unit
                ? new QgisLayer(
                    first.Id,
                    layerGroup.Key,
                    layerGroup.Key,
                    first.DataSource,
                    first.Kind,
                    QgisProjectPlanner.BuildColorRules(
                        artifacts.SelectMany(artifact => artifact.Layers)
                            .FirstOrDefault(layer => layer.Kind == QgisLayerKind.Unit)?.ColorField,
                        floors.SelectMany(floor => floor.UnitColors)))
                : first;
            string styleFileName = $"{ToSafeFileName(layerGroup.Key)}.qml";
            string stylePath = Path.Combine(targetDirectory, styleFileName);
            File.WriteAllText(stylePath, QgisProjectWriter.WriteLayerStyle(style));
            manifest.Files.Add(new ExportPackageManifestFile
            {
                Kind = "qgis-style",
                RelativePath = styleFileName,
                OutputFilePath = stylePath,
            });
        }

        string metadataPath = Path.Combine(targetDirectory, "layer-groups.json");
        File.WriteAllText(
            metadataPath,
            JsonConvert.SerializeObject(
                project.Floors.Select(floor => new
                {
                    Floor = floor.Name,
                    floor.Ordinal,
                    Layers = floor.Layers.Select(layer => new { layer.Name, layer.DataSource }),
                }),
                Formatting.Indented));
        manifest.Files.Add(new ExportPackageManifestFile
        {
            Kind = "qgis-metadata",
            RelativePath = "layer-groups.json",
            OutputFilePath = metadataPath,
        });

        return projectPath;
    }

    /// <summary>
    /// The prepared features stay in the model's shared coordinates; only the copies written to
    /// disk are converted when the export converts to a target CRS. So the project's opening
    /// extent is converted the same way, corner by corner, or left out if that fails.
    /// </summary>
    private static Bounds2D ToOutputCrs(PreparedExportSession session, Bounds2D bounds)
    {
        bool converts = session.CoordinateMode == CoordinateExportMode.ConvertToTargetCrs &&
                        session.SourceEpsg.GetValueOrDefault() != session.TargetEpsg;
        if (!converts || bounds.IsEmpty)
        {
            return bounds;
        }

        try
        {
            if (!CoordinateSystemCatalog.TryCreateSourceCoordinateSystem(
                    session.SourceCoordinateSystemDefinition,
                    session.SourceCoordinateSystemId,
                    session.SourceEpsg,
                    out ProjNet.CoordinateSystems.CoordinateSystem? source,
                    out _) ||
                source == null ||
                !CoordinateSystemCatalog.TryCreateFromEpsg(session.TargetEpsg, out ProjNet.CoordinateSystems.CoordinateSystem? target) ||
                target == null)
            {
                return Bounds2D.Empty;
            }

            Point2D[] corners =
            {
                new(bounds.MinX, bounds.MinY),
                new(bounds.MaxX, bounds.MinY),
                new(bounds.MaxX, bounds.MaxY),
                new(bounds.MinX, bounds.MaxY),
            };
            Point2D[] projected = corners.Select(corner => CoordinateSystemCatalog.ReprojectPoint(corner, source, target)).ToArray();
            return new Bounds2D(
                projected.Min(point => point.X),
                projected.Min(point => point.Y),
                projected.Max(point => point.X),
                projected.Max(point => point.Y));
        }
        catch (Exception)
        {
            return Bounds2D.Empty;
        }
    }

    private static QgisLayerKind? ToQgisLayerKind(string layerName)
    {
        return (layerName ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "unit" or "space" => QgisLayerKind.Unit,
            "level" or "floor" => QgisLayerKind.Level,
            "detail" or "drawing" => QgisLayerKind.Detail,
            "opening" => QgisLayerKind.Opening,
            "fixture" => QgisLayerKind.Fixture,
            _ => null,
        };
    }

    /// <summary>
    /// The column the unit fill colour is in: <c>preview_fill_color</c> in a GeoPackage, its
    /// shortened DBF name in a shapefile, and none in a legacy Space shapefile, whose units the
    /// project then matches by id.
    /// </summary>
    private static string? ResolveUnitColorField(bool isShapefile, bool isLegacy, IReadOnlyList<AttributeDefinition>? unitAttributes)
    {
        const string colorAttribute = "preview_fill_color";
        if (isLegacy)
        {
            return null;
        }

        if (!isShapefile)
        {
            return colorAttribute;
        }

        return unitAttributes != null &&
               ShapefileWriter.BuildColumnNameMap(unitAttributes).TryGetValue(colorAttribute, out string? column)
            ? column
            : null;
    }

    private static string ReadText(IReadOnlyDictionary<string, object?> attributes, string name)
    {
        return attributes.TryGetValue(name, out object? value) ? value?.ToString() ?? string.Empty : string.Empty;
    }

    private static string ToSafeFileName(string value)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string safe = new((value ?? string.Empty).Trim().Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
        return safe.Length > 0 ? safe : "Model";
    }

    private static void WriteReadmeFile(PreparedExportSession session, ExportPackageManifest manifest, string packageDirectory)
    {
        string readmePath = Path.Combine(packageDirectory, "README.txt");
        File.WriteAllLines(readmePath, BuildReadmeLines(session, manifest));

        ExportPackageManifestFile? existing = manifest.Files.FirstOrDefault(file =>
            string.Equals(file.Kind, "readme", StringComparison.OrdinalIgnoreCase));
        if (existing == null)
        {
            manifest.Files.Add(new ExportPackageManifestFile
            {
                Kind = "readme",
                RelativePath = "README.txt",
                OutputFilePath = readmePath,
            });
            return;
        }

        existing.RelativePath = "README.txt";
        existing.OutputFilePath = readmePath;
    }

    private static IEnumerable<string> BuildReadmeLines(PreparedExportSession session, ExportPackageManifest manifest)
    {
        yield return $"Source model: {session.SourceModelName}";
        yield return $"Packaging mode: {session.PackageOptions.PackagingMode}";
        yield return $"Output CRS: EPSG:{session.OutputEpsg}";
        yield return $"Coordinate mode: {session.CoordinateMode}";
        yield return $"Profile: {session.ProfileName ?? "<none>"}";
        yield return $"Schema profile: {session.ActiveSchemaProfile.Name}";
        yield return $"Validation policy: {session.ActiveValidationPolicyProfile.Name}";
        yield return string.Empty;
        yield return "Artifacts:";
        foreach (ExportPackageManifestFile file in manifest.Files.Where(file => file.IsArtifact))
        {
            yield return $"- {file.RelativePath} [{string.Join(", ", file.ContainedLayers)}]";
        }

        if (manifest.ValidationResult != null)
        {
            yield return string.Empty;
            yield return $"Validation errors: {manifest.ValidationResult.Issues.Count(issue => issue.Severity == PackageValidationSeverity.Error)}";
            yield return $"Validation warnings: {manifest.ValidationResult.Issues.Count(issue => issue.Severity == PackageValidationSeverity.Warning)}";
        }
    }

    private static Bitmap RenderPreviewBitmap(PreparedViewExportData view)
    {
        List<IExportFeature> features = new();
        if (view.LevelLayer != null)
        {
            features.AddRange(view.LevelLayer.Features);
        }

        if (view.UnitLayer != null)
        {
            features.AddRange(view.UnitLayer.Features);
        }

        if (view.DetailLayer != null)
        {
            features.AddRange(view.DetailLayer.Features);
        }

        if (view.OpeningLayer != null)
        {
            features.AddRange(view.OpeningLayer.Features);
        }

        Bounds2D bounds = FeatureBoundsCalculator.FromFeatures(features);
        Bitmap bitmap = new(1400, 900);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.Clear(Color.White);
        ViewTransform2D transform = ViewTransform2D.Fit(bounds, bitmap.Width, bitmap.Height, 24d);

        if (view.LevelLayer != null)
        {
            foreach (ExportPolygon feature in view.LevelLayer.Features.OfType<ExportPolygon>())
            {
                DrawPolygon(graphics, transform, feature, Color.FromArgb(90, 221, 231, 240), Color.SlateGray);
            }
        }

        if (view.UnitLayer != null)
        {
            foreach (ExportPolygon feature in view.UnitLayer.Features.OfType<ExportPolygon>())
            {
                Color fill = Color.LightGray;
                if (feature.Attributes.TryGetValue("preview_fill_color", out object? fillValue))
                {
                    fill = ParseColor(fillValue?.ToString(), Color.LightGray);
                }

                DrawPolygon(graphics, transform, feature, Color.FromArgb(210, fill), Color.DimGray);
            }
        }

        if (view.DetailLayer != null)
        {
            foreach (ExportLineString feature in view.DetailLayer.Features.OfType<ExportLineString>())
            {
                DrawLine(graphics, transform, feature, Color.DimGray, 1.5f);
            }
        }

        if (view.OpeningLayer != null)
        {
            foreach (ExportLineString feature in view.OpeningLayer.Features.OfType<ExportLineString>())
            {
                DrawLine(graphics, transform, feature, Color.OrangeRed, 2f);
            }
        }

        return bitmap;
    }

    private static void DrawPolygon(Graphics graphics, ViewTransform2D transform, ExportPolygon polygon, Color fill, Color outline)
    {
        using GraphicsPath path = new() { FillMode = FillMode.Alternate };
        foreach (Polygon2D featurePolygon in polygon.Polygons)
        {
            path.AddPolygon(featurePolygon.ExteriorRing.Select(point => ToPointF(transform.WorldToScreen(point))).ToArray());
            for (int i = 0; i < featurePolygon.InteriorRings.Count; i++)
            {
                path.AddPolygon(featurePolygon.InteriorRings[i].Select(point => ToPointF(transform.WorldToScreen(point))).ToArray());
            }
        }

        using SolidBrush brush = new(fill);
        using Pen pen = new(outline, 1.4f);
        graphics.FillPath(brush, path);
        graphics.DrawPath(pen, path);
    }

    private static void DrawLine(Graphics graphics, ViewTransform2D transform, ExportLineString line, Color color, float width)
    {
        PointF[] points = line.LineString.Points.Select(point => ToPointF(transform.WorldToScreen(point))).ToArray();
        if (points.Length < 2)
        {
            return;
        }

        using Pen pen = new(color, width)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
        };
        graphics.DrawLines(pen, points);
    }

    private static PointF ToPointF(Point2D point)
    {
        return new PointF((float)point.X, (float)point.Y);
    }

    private static string Sanitize(string value)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string sanitized = string.IsNullOrWhiteSpace(value) ? "view" : value.Trim();
        for (int i = 0; i < invalid.Length; i++)
        {
            sanitized = sanitized.Replace(invalid[i], '_');
        }

        return sanitized;
    }

    private static string BuildUniquePreviewFileName(PreparedViewExportData view, ISet<string> usedFileNames)
    {
        string baseName = $"{Sanitize(view.ViewName)}-preview";
        string fileName = $"{baseName}.png";
        if (usedFileNames.Add(fileName))
        {
            return fileName;
        }

        fileName = $"{baseName}-{view.ViewId}.png";
        if (usedFileNames.Add(fileName))
        {
            return fileName;
        }

        int suffix = 2;
        while (!usedFileNames.Add($"{baseName}-{view.ViewId}-{suffix}.png"))
        {
            suffix++;
        }

        return $"{baseName}-{view.ViewId}-{suffix}.png";
    }

    private static Color ParseColor(string? hex, Color fallback)
    {
        string normalized = (hex ?? string.Empty).Trim().TrimStart('#');
        if (normalized.Length != 6)
        {
            return fallback;
        }

        try
        {
            return ColorTranslator.FromHtml($"#{normalized}");
        }
        catch
        {
            return fallback;
        }
    }
}

public sealed class ExportPackageResult
{
    public ExportPackageResult(
        ExportPackageManifest manifest,
        string? packageDirectory,
        string? manifestPath,
        PackageValidationResult? validationResult,
        string? qgisProjectPath = null,
        IReadOnlyList<string>? qgisArtifactPaths = null)
    {
        Manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
        PackageDirectory = packageDirectory;
        ManifestPath = manifestPath;
        ValidationResult = validationResult;
        QgisProjectPath = qgisProjectPath;
        QgisArtifactPaths = qgisArtifactPaths ?? Array.Empty<string>();
    }

    public ExportPackageManifest Manifest { get; }

    public string? PackageDirectory { get; }

    public string? ManifestPath { get; }

    public PackageValidationResult? ValidationResult { get; }

    /// <summary>The QGIS project written for this export, or null when none was asked for.</summary>
    public string? QgisProjectPath { get; }

    /// <summary>Every QGIS file written for this export: the project, its layer styles and its layer-group metadata.</summary>
    public IReadOnlyList<string> QgisArtifactPaths { get; }
}
