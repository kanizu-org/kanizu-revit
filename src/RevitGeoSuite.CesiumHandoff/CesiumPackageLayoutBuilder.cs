using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace RevitGeoSuite.CesiumHandoff;

/// <summary>
/// Paths of one package folder: <c>&lt;root&gt;/cesium-package.json</c>, <c>tiles/</c>, <c>gis/</c>.
/// </summary>
public sealed class CesiumPackageLayout
{
    public CesiumPackageLayout(string rootDirectory)
    {
        RootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
            ? throw new ArgumentException("A package root directory is required.", nameof(rootDirectory))
            : rootDirectory.Trim();
    }

    public string RootDirectory { get; }

    public string TilesDirectory => Path.Combine(RootDirectory, "tiles");

    public string GisDirectory => Path.Combine(RootDirectory, "gis");

    public string ManifestPath => Path.Combine(RootDirectory, "cesium-package.json");
}

/// <summary>
/// Everything the manifest needs that the file system cannot tell us — building identity,
/// CRS, anchor, and the GIS↔tiles level map computed at export time.
/// </summary>
public sealed class CesiumPackageBuildInputs
{
    public string BuildingId { get; set; } = string.Empty;

    public string BuildingName { get; set; } = string.Empty;

    public List<string>? BuildingAliases { get; set; }

    public string SourceModel { get; set; } = string.Empty;

    public string DocumentKey { get; set; } = string.Empty;

    public string GeneratorVersion { get; set; } = string.Empty;

    public int? ProjectEpsg { get; set; }

    public string CoordinateMode { get; set; } = string.Empty;

    public int? GisEpsg { get; set; }

    public double? AnchorLat { get; set; }

    public double? AnchorLon { get; set; }

    public double? AnchorElevationMeters { get; set; }

    public double? GeoidOffsetMeters { get; set; }

    public string? GeoidModel { get; set; }

    public string? HeightDatum { get; set; }

    public double? AnchorEasting { get; set; }

    public double? AnchorNorthing { get; set; }

    /// <summary>Optional explicit vertical datum EPSG (<c>6695</c> GSIGEO2011 vs <c>11317</c> JPGEO2024).</summary>
    public int? VerticalDatumEpsg { get; set; }

    /// <summary>Optional north reference (<c>"gridNorth"</c> or <c>"trueNorth"</c>).</summary>
    public string? NorthReference { get; set; }

    /// <summary>Optional control-anchored Combined Scale Factor (<c>k_grid * k_elev</c>).</summary>
    public double? CombinedScaleFactor { get; set; }

    /// <summary>Optional meridian convergence <c>gamma</c> in radians.</summary>
    public double? MeridianConvergenceRad { get; set; }

    /// <summary>Optional surveyed control benchmark Easting in metres.</summary>
    public double? ControlPointEastingM { get; set; }

    /// <summary>Optional surveyed control benchmark Northing in metres.</summary>
    public double? ControlPointNorthingM { get; set; }

    public string? ModelId { get; set; }

    /// <summary>Optional additive <c>source.modelRole</c> (<c>"authoring"</c> or <c>"showcase"</c>); omitted when null/unset.</summary>
    public string? ModelRole { get; set; }

    public List<CesiumPackageLevelMapEntry>? LevelMap { get; set; }

    public List<string>? GisLayers { get; set; }

    public CesiumPackageGisRules? GisRules { get; set; }

    /// <summary>Optional path (absolute or package-relative) to the generated GIS diagnostics report (e.g. <c>gis/export-diagnostics.json</c>).</summary>
    public string? GisDiagnosticsPath { get; set; }

    /// <summary>
    /// Optional paths (absolute or package-relative) of the other files the GIS export wrote into
    /// <c>gis/</c>, such as its QGIS project and styles; written as <c>gis.generatedFiles</c>.
    /// </summary>
    public List<string>? GisGeneratedFilePaths { get; set; }

    /// <summary>What the 3D Tiles export covered and how; written as the manifest's <c>export</c>.</summary>
    public CesiumPackageExport? Export { get; set; }

    /// <summary>
    /// The freshly exported vertical-circulation handover to declare as <c>gis.verticalCirculationV2</c>,
    /// from <see cref="CesiumVerticalCirculationV2.Prepare"/>. Null declares none, and a
    /// <c>vertical_circulation.v2.json</c> found in the staged <c>gis/</c> is then removed, not shipped.
    /// </summary>
    public CesiumVerticalCirculationV2Input? GisVerticalCirculationV2 { get; set; }
}

/// <summary>
/// Creates the package folder layout and composes <c>cesium-package.json</c> from the
/// artifacts actually present on disk, so partially produced packages (tiles-only,
/// GIS-only) describe themselves correctly.
/// </summary>
public sealed class CesiumPackageLayoutBuilder
{
    public CesiumPackageLayout CreateLayout(string rootDirectory)
    {
        var layout = new CesiumPackageLayout(rootDirectory);
        ValidatePublishDestination(layout.RootDirectory);
        Directory.CreateDirectory(layout.RootDirectory);
        foreach (string directory in new[] { layout.TilesDirectory, layout.GisDirectory })
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }

            Directory.CreateDirectory(directory);
        }

        if (File.Exists(layout.ManifestPath))
        {
            File.Delete(layout.ManifestPath);
        }
        return layout;
    }

    /// <summary>
    /// Verifies that <paramref name="destinationRootDirectory"/> is safe for non-versioned Cesium
    /// package publication (P1-4): rejects symlinks, junctions, and reparse points, and requires a
    /// valid Kanizu <c>cesium-package.json</c> manifest with no unowned or unexpected files inside
    /// existing <c>tiles/</c> or <c>gis/</c> directories before anything is replaced or deleted.
    /// </summary>
    public void ValidatePublishDestination(string destinationRootDirectory)
    {
        ValidateDestinationAndResolveOwnedPayload(destinationRootDirectory);
    }

    /// <summary>
    /// The payload the manifest of the managed package at <paramref name="rootDirectory"/> declares,
    /// after every <see cref="ValidatePublishDestination"/> check has passed; null when the folder
    /// holds no managed package (no <c>cesium-package.json</c> beside a <c>tiles</c> or <c>gis</c> entry).
    /// </summary>
    internal static HashSet<string>? ResolveManagedPackagePayload(string rootDirectory)
    {
        var layout = new CesiumPackageLayout(Path.GetFullPath(rootDirectory));
        bool managed = PathExistsAsAnyEntry(layout.ManifestPath)
            && (PathExistsAsAnyEntry(layout.TilesDirectory) || PathExistsAsAnyEntry(layout.GisDirectory));
        return managed ? ValidateDestinationAndResolveOwnedPayload(layout.RootDirectory) : null;
    }

    /// <returns>The owned payload paths, or null when the destination holds none of <c>tiles</c>, <c>gis</c> and the manifest.</returns>
    private static HashSet<string>? ValidateDestinationAndResolveOwnedPayload(string destinationRootDirectory)
    {
        var destination = new CesiumPackageLayout(Path.GetFullPath(destinationRootDirectory));
        string fullRoot = destination.RootDirectory;

        ValidateDestinationAncestors(fullRoot);

        if (PathExistsAsAnyEntry(fullRoot))
        {
            if (IsReparsePoint(fullRoot))
            {
                throw new InvalidOperationException(
                    $"Refusing to publish Cesium package to '{fullRoot}': the destination directory is a symbolic link, junction, or reparse point.");
            }

            if (!Directory.Exists(fullRoot))
            {
                throw new InvalidOperationException(
                    $"Refusing to publish Cesium package to '{fullRoot}': the destination path is not a directory.");
            }
        }

        bool tilesEntryExists = PathExistsAsAnyEntry(destination.TilesDirectory);
        bool gisEntryExists = PathExistsAsAnyEntry(destination.GisDirectory);
        bool manifestEntryExists = PathExistsAsAnyEntry(destination.ManifestPath);

        if (tilesEntryExists && IsReparsePoint(destination.TilesDirectory))
        {
            throw new InvalidOperationException(
                $"Refusing to replace '{destination.TilesDirectory}': it is a symbolic link, junction, or reparse point.");
        }

        if (gisEntryExists && IsReparsePoint(destination.GisDirectory))
        {
            throw new InvalidOperationException(
                $"Refusing to replace '{destination.GisDirectory}': it is a symbolic link, junction, or reparse point.");
        }

        if (manifestEntryExists && IsReparsePoint(destination.ManifestPath))
        {
            throw new InvalidOperationException(
                $"Refusing to replace '{destination.ManifestPath}': it is a symbolic link, junction, or reparse point.");
        }

        if (tilesEntryExists && !Directory.Exists(destination.TilesDirectory))
        {
            throw new InvalidOperationException(
                $"Refusing to publish Cesium package to '{fullRoot}': '{destination.TilesDirectory}' exists as a file rather than a managed tiles directory.");
        }

        if (gisEntryExists && !Directory.Exists(destination.GisDirectory))
        {
            throw new InvalidOperationException(
                $"Refusing to publish Cesium package to '{fullRoot}': '{destination.GisDirectory}' exists as a file rather than a managed gis directory.");
        }

        if (manifestEntryExists && !File.Exists(destination.ManifestPath))
        {
            throw new InvalidOperationException(
                $"Refusing to publish Cesium package to '{fullRoot}': '{destination.ManifestPath}' is not a regular manifest file.");
        }

        if (!tilesEntryExists && !gisEntryExists && !manifestEntryExists)
        {
            return null;
        }

        if (!manifestEntryExists)
        {
            throw new InvalidOperationException(
                $"Refusing to replace existing 'tiles' or 'gis' directory in '{fullRoot}': " +
                "no Kanizu 'cesium-package.json' manifest is present to confirm package ownership.");
        }

        CesiumPackageManifest existingManifest;
        try
        {
            existingManifest = CesiumPackageManifestSerializer.Deserialize(File.ReadAllText(destination.ManifestPath));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Refusing to replace existing package in '{fullRoot}': 'cesium-package.json' is not a valid Kanizu package manifest ({ex.Message}).",
                ex);
        }

        if (string.IsNullOrWhiteSpace(existingManifest.PackageId)
            || (existingManifest.Tiles is null && existingManifest.Gis is null))
        {
            throw new InvalidOperationException(
                $"Refusing to replace existing package in '{fullRoot}': 'cesium-package.json' is missing required package ownership fields.");
        }

        HashSet<string> ownedTilesPaths;
        HashSet<string> ownedGisPaths;
        try
        {
            ownedTilesPaths = ResolveScopedOwnedPaths(
                fullRoot,
                new CesiumPackageManifest { Tiles = existingManifest.Tiles },
                requiredSectionPrefix: "tiles/");
            ownedGisPaths = ResolveScopedOwnedPaths(
                fullRoot,
                new CesiumPackageManifest { Gis = existingManifest.Gis },
                requiredSectionPrefix: "gis/");

            if (!string.IsNullOrWhiteSpace(existingManifest.Gis?.Diagnostics))
            {
                string declaredDiagnostics = NormalizeScopedManagedPath(
                    fullRoot,
                    existingManifest.Gis!.Diagnostics!,
                    requiredSectionPrefix: "gis/");
                ownedGisPaths.Add(declaredDiagnostics);
            }

            foreach (string generated in existingManifest.Gis?.GeneratedFiles ?? new List<string>())
            {
                ownedGisPaths.Add(NormalizeScopedManagedPath(fullRoot, generated, requiredSectionPrefix: "gis/"));
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Refusing to replace existing package in '{fullRoot}': could not verify existing package manifest payload ({ex.Message}).",
                ex);
        }

        if (tilesEntryExists)
        {
            ValidateManagedSubtree(fullRoot, destination.TilesDirectory, ownedTilesPaths);
        }

        if (gisEntryExists)
        {
            ValidateManagedSubtree(fullRoot, destination.GisDirectory, ownedGisPaths);
        }

        ownedTilesPaths.UnionWith(ownedGisPaths);
        return ownedTilesPaths;
    }

    public CesiumPackageLayout CreateStagingLayout(string destinationRootDirectory)
    {
        string destination = Path.GetFullPath(new CesiumPackageLayout(destinationRootDirectory).RootDirectory);
        ValidateDestinationAncestors(destination);
        string parent = Path.GetDirectoryName(destination)
            ?? throw new InvalidOperationException($"Cannot determine the parent of package directory '{destination}'.");
        Directory.CreateDirectory(parent);
        string name = Path.GetFileName(destination.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string stagingRoot = Path.Combine(parent, $".{name}.staging-{Guid.NewGuid():N}");
        return CreateLayout(stagingRoot);
    }

    public CesiumPackageLayout PublishLayout(CesiumPackageLayout stagingLayout, string destinationRootDirectory)
    {
        if (stagingLayout is null)
        {
            throw new ArgumentNullException(nameof(stagingLayout));
        }

        if (!File.Exists(stagingLayout.ManifestPath))
        {
            throw new InvalidOperationException("The staged package has no manifest.");
        }

        var destination = new CesiumPackageLayout(Path.GetFullPath(destinationRootDirectory));
        ValidatePublishDestination(destination.RootDirectory);
        string parent = Path.GetDirectoryName(destination.RootDirectory)
            ?? throw new InvalidOperationException($"Cannot determine the parent of package directory '{destination.RootDirectory}'.");
        Directory.CreateDirectory(destination.RootDirectory);
        string backupRoot = Path.Combine(parent, $".{Path.GetFileName(destination.RootDirectory)}.backup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(backupRoot);

        var replacements = new[]
        {
            (Staged: stagingLayout.TilesDirectory, Destination: destination.TilesDirectory, Backup: Path.Combine(backupRoot, "tiles"), IsDirectory: true),
            (Staged: stagingLayout.GisDirectory, Destination: destination.GisDirectory, Backup: Path.Combine(backupRoot, "gis"), IsDirectory: true),
            (Staged: stagingLayout.ManifestPath, Destination: destination.ManifestPath, Backup: Path.Combine(backupRoot, "cesium-package.json"), IsDirectory: false),
        };

        var installedDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool backupCanBeDeleted = false;
        try
        {
            foreach (var replacement in replacements)
            {
                if (replacement.IsDirectory && Directory.Exists(replacement.Destination))
                {
                    Directory.Move(replacement.Destination, replacement.Backup);
                }
                else if (!replacement.IsDirectory && File.Exists(replacement.Destination))
                {
                    File.Move(replacement.Destination, replacement.Backup);
                }

                if (replacement.IsDirectory)
                {
                    Directory.Move(replacement.Staged, replacement.Destination);
                }
                else
                {
                    File.Move(replacement.Staged, replacement.Destination);
                }
                installedDestinations.Add(replacement.Destination);
            }
            backupCanBeDeleted = true;
        }
        catch (Exception publicationException)
        {
            try
            {
                foreach (var replacement in replacements.Reverse())
                {
                    if (replacement.IsDirectory)
                    {
                        if (installedDestinations.Contains(replacement.Destination) && Directory.Exists(replacement.Destination))
                        {
                            Directory.Delete(replacement.Destination, recursive: true);
                        }
                        if (Directory.Exists(replacement.Backup))
                        {
                            Directory.Move(replacement.Backup, replacement.Destination);
                        }
                    }
                    else
                    {
                        if (installedDestinations.Contains(replacement.Destination) && File.Exists(replacement.Destination))
                        {
                            File.Delete(replacement.Destination);
                        }
                        if (File.Exists(replacement.Backup))
                        {
                            File.Move(replacement.Backup, replacement.Destination);
                        }
                    }
                }
                backupCanBeDeleted = true;
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Package publication failed and the previous package could not be fully restored.", publicationException, rollbackException);
            }
            throw;
        }
        finally
        {
            if (backupCanBeDeleted && Directory.Exists(backupRoot))
            {
                Directory.Delete(backupRoot, recursive: true);
            }
            if (Directory.Exists(stagingLayout.RootDirectory))
            {
                Directory.Delete(stagingLayout.RootDirectory, recursive: true);
            }
        }

        return destination;
    }

    public void DeleteStagingLayout(CesiumPackageLayout stagingLayout)
    {
        if (stagingLayout is not null && Directory.Exists(stagingLayout.RootDirectory))
        {
            Directory.Delete(stagingLayout.RootDirectory, recursive: true);
        }
    }

    /// <param name="warnings">Receives why a staged vertical-circulation handover was left out, if it was.</param>
    public CesiumPackageManifest WriteManifest(CesiumPackageLayout layout, CesiumPackageBuildInputs inputs, ICollection<string>? warnings = null)
    {
        if (layout is null)
        {
            throw new ArgumentNullException(nameof(layout));
        }

        if (inputs is null)
        {
            throw new ArgumentNullException(nameof(inputs));
        }

        CesiumPackageTiles? tiles = ScanTiles(layout);
        CesiumPackageGis? gis = ScanGis(layout, inputs);
        if (tiles?.Tileset is null && gis is null)
        {
            throw new InvalidOperationException(
                $"The package at '{layout.RootDirectory}' contains neither a tileset nor GIS artifacts; nothing to describe.");
        }

        string? verticalCirculation = DeclareVerticalCirculation(layout, inputs, gis is not null, warnings);
        if (gis is not null)
        {
            gis.VerticalCirculationV2 = verticalCirculation;
        }

        var payloadManifest = new CesiumPackageManifest { Tiles = tiles, Gis = gis };
        List<string> payloadPaths = CesiumPackagePayloadResolver.Resolve(layout.RootDirectory, payloadManifest);

        var manifest = new CesiumPackageManifest
        {
            PackageId = Guid.NewGuid().ToString(),
            CreatedUtc = DateTime.UtcNow,
            Generator = new CesiumPackageGenerator { Version = inputs.GeneratorVersion },
            Source = new CesiumPackageSource
            {
                Model = inputs.SourceModel,
                DocumentKey = inputs.DocumentKey,
                ModelId = string.IsNullOrWhiteSpace(inputs.ModelId) ? null : inputs.ModelId,
                ModelRole = CesiumModelRoles.Normalize(inputs.ModelRole),
            },
            Building = new CesiumPackageBuilding
            {
                Id = inputs.BuildingId,
                Name = inputs.BuildingName,
                Aliases = inputs.BuildingAliases is { Count: > 0 } ? inputs.BuildingAliases : null,
            },
            Crs = CreateCrs(inputs),
            Anchor = CreateAnchor(inputs),
            Tiles = tiles,
            Gis = gis,
            LevelMap = inputs.LevelMap is { Count: > 0 } ? inputs.LevelMap : null,
            Export = tiles?.Tileset is null ? null : inputs.Export,
            ContentHash = CesiumPackageContentHasher.Compute(layout.RootDirectory, payloadPaths),
        };

        File.WriteAllText(layout.ManifestPath, CesiumPackageManifestSerializer.Serialize(manifest));
        return manifest;
    }

    /// <summary>
    /// The package-relative path of the staged handover to declare, or null. A handover is declared only
    /// when its model is <c>source.modelId</c>, its frame EPSG is <c>crs.gisEpsg</c>, its scope is partial,
    /// and its seq and parent still follow the destination's latest handover; otherwise, and for any
    /// <c>vertical_circulation.v2.json</c> nobody asked to declare, the staged file is removed.
    /// </summary>
    private static string? DeclareVerticalCirculation(
        CesiumPackageLayout layout,
        CesiumPackageBuildInputs inputs,
        bool hasGis,
        ICollection<string>? warnings)
    {
        string? declared = null;
        string? declaredFull = null;
        CesiumVerticalCirculationV2Input? input = inputs.GisVerticalCirculationV2;
        if (input is not null)
        {
            string? reason;
            string? relative = null;
            try
            {
                relative = ResolveDeclaredGisFile(layout, input.Path, "vertical-circulation handover");
                reason = relative is null ? "the staged file is missing" : null;
            }
            catch (InvalidOperationException ex)
            {
                reason = ex.Message;
            }

            if (relative is null)
            {
                warnings?.Add($"This package carries no vertical-circulation review data ({CesiumVerticalCirculationV2.FileName}): {reason}.");
            }
            else
            {
                string full = Path.Combine(Path.GetFullPath(layout.RootDirectory), relative.Replace('/', Path.DirectorySeparatorChar));
                reason = hasGis
                    ? CesiumVerticalCirculationV2.CheckDeclaration(full, inputs.ModelId, inputs.GisEpsg, input.CurrentHead())
                    : "the package has no GIS artifacts";
                if (reason is null)
                {
                    declared = relative;
                    declaredFull = full;
                }
                else
                {
                    CesiumVerticalCirculationV2.Omit(full, reason, warnings);
                }
            }
        }

        string undeclared = Path.Combine(Path.GetFullPath(layout.GisDirectory), CesiumVerticalCirculationV2.FileName);
        if (File.Exists(undeclared) && !string.Equals(undeclared, declaredFull, StringComparison.OrdinalIgnoreCase))
        {
            CesiumVerticalCirculationV2.Omit(
                undeclared,
                "the export did not ask for it to be declared, so it was removed from the package",
                input is null ? warnings : null);
        }

        return declared;
    }

    internal static CesiumPackageCrs? CreateCrs(CesiumPackageBuildInputs inputs)
    {
        return inputs.ProjectEpsg.HasValue && inputs.GisEpsg.HasValue && !string.IsNullOrWhiteSpace(inputs.CoordinateMode)
            ? new CesiumPackageCrs
            {
                ProjectEpsg = inputs.ProjectEpsg.Value,
                CoordinateMode = inputs.CoordinateMode,
                GisEpsg = inputs.GisEpsg.Value,
                VerticalDatumEpsg = CesiumVerticalDatums.Normalize(inputs.VerticalDatumEpsg),
                NorthReference = CesiumNorthReferences.Normalize(inputs.NorthReference),
            }
            : null;
    }

    internal static CesiumPackageAnchor? CreateAnchor(CesiumPackageBuildInputs inputs)
    {
        return inputs.AnchorLat.HasValue && inputs.AnchorLon.HasValue && inputs.AnchorElevationMeters.HasValue
            ? new CesiumPackageAnchor
            {
                Lat = inputs.AnchorLat.Value,
                Lon = inputs.AnchorLon.Value,
                ElevationMeters = inputs.AnchorElevationMeters.Value,
                GeoidOffsetMeters = inputs.GeoidOffsetMeters ?? 0d,
                GeoidModel = string.IsNullOrWhiteSpace(inputs.GeoidModel) ? null : inputs.GeoidModel,
                OrthometricHeightMeters = inputs.AnchorElevationMeters.Value - (inputs.GeoidOffsetMeters ?? 0d),
                HeightDatum = CesiumHeightDatums.Normalize(inputs.HeightDatum),
                Easting = inputs.AnchorEasting,
                Northing = inputs.AnchorNorthing,
                CombinedScaleFactor = inputs.CombinedScaleFactor,
                MeridianConvergenceRad = inputs.MeridianConvergenceRad,
                ControlPointEastingM = inputs.ControlPointEastingM,
                ControlPointNorthingM = inputs.ControlPointNorthingM,
            }
            : null;
    }

    private static CesiumPackageTiles? ScanTiles(CesiumPackageLayout layout)
    {
        // Send to Kanizu writes levels.json and rooms.json without a tileset; anything else
        // without a tileset has no tiles section.
        bool hasTileset = File.Exists(Path.Combine(layout.TilesDirectory, "tileset.json"));
        bool hasLevels = File.Exists(Path.Combine(layout.TilesDirectory, "levels.json"));
        if (!hasTileset && !hasLevels)
        {
            return null;
        }

        bool hasElements = File.Exists(Path.Combine(layout.TilesDirectory, "elements.json"));
        bool hasRooms = File.Exists(Path.Combine(layout.TilesDirectory, "rooms.json"));
        return new CesiumPackageTiles
        {
            Tileset = hasTileset ? "tiles/tileset.json" : null,
            Levels = hasLevels ? "tiles/levels.json" : null,
            Elements = hasElements ? "tiles/elements.json" : null,
            Rooms = hasRooms ? "tiles/rooms.json" : null,
        };
    }

    private static CesiumPackageGis? ScanGis(CesiumPackageLayout layout, CesiumPackageBuildInputs inputs)
    {
        if (!Directory.Exists(layout.GisDirectory))
        {
            return null;
        }

        List<string> gpkgFiles = ListRelative(layout, "*.gpkg");
        List<string> shpFiles = ListRelative(layout, "*.shp");
        List<string> artifactPaths = gpkgFiles.Count > 0 ? gpkgFiles : shpFiles;
        if (artifactPaths.Count == 0)
        {
            return null;
        }

        string? packageManifest = ListRelative(layout, "package-manifest.json").FirstOrDefault();
        string? diagnostics = ResolveGisDiagnosticsPath(layout, inputs.GisDiagnosticsPath);
        return new CesiumPackageGis
        {
            Format = gpkgFiles.Count > 0 ? "geopackage" : "shapefile",
            Artifacts = artifactPaths
                .Select(path => new CesiumPackageGisArtifact
                {
                    Path = path,
                    Layers = inputs.GisLayers is { Count: > 0 } ? inputs.GisLayers : null,
                })
                .ToList(),
            PackageManifest = packageManifest,
            Diagnostics = diagnostics,
            GeneratedFiles = ResolveGisGeneratedFiles(layout, inputs.GisGeneratedFilePaths),
            Rules = inputs.GisRules,
        };
    }

    private static List<string>? ResolveGisGeneratedFiles(CesiumPackageLayout layout, List<string>? explicitPaths)
    {
        List<string> declared = (explicitPaths ?? new List<string>())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => ResolveDeclaredGisFile(layout, path, "generated GIS file"))
            .Where(path => path is not null)
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return declared.Count > 0 ? declared : null;
    }

    /// <summary>
    /// The package-relative path of a file the GIS export says it wrote, or null when it is not there.
    /// Throws when the path lies outside <c>gis/</c> or is a link.
    /// </summary>
    private static string? ResolveDeclaredGisFile(CesiumPackageLayout layout, string path, string description)
    {
        string fullRoot = Path.GetFullPath(layout.RootDirectory);
        string trimmed = path.Trim();
        string candidateFull = Path.IsPathRooted(trimmed)
            ? Path.GetFullPath(trimmed)
            : Path.GetFullPath(Path.Combine(fullRoot, trimmed.Replace('/', Path.DirectorySeparatorChar)));

        string relative = NormalizeScopedManagedFullPath(fullRoot, candidateFull, requiredSectionPrefix: "gis/");
        if (PathExistsAsAnyEntry(candidateFull) && IsReparsePoint(candidateFull))
        {
            throw new InvalidOperationException(
                $"Refusing to declare {description} '{relative}': it is a symbolic link, junction, or reparse point.");
        }

        return File.Exists(candidateFull) ? relative : null;
    }

    private static string? ResolveGisDiagnosticsPath(CesiumPackageLayout layout, string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return ResolveDeclaredGisFile(layout, explicitPath!, "GIS diagnostics file");
        }

        string defaultPath = Path.Combine(layout.GisDirectory, "export-diagnostics.json");
        if (File.Exists(defaultPath) && !IsReparsePoint(defaultPath))
        {
            return ToRelativePackagePath(layout.RootDirectory, defaultPath);
        }

        return null;
    }

    private static List<string> ListRelative(CesiumPackageLayout layout, string pattern)
    {
        // Top level only: a handoff-package-* subfolder holds copies of the same artifacts.
        return Directory.EnumerateFiles(layout.GisDirectory, pattern, SearchOption.TopDirectoryOnly)
            .Select(path => ToRelativePackagePath(layout.RootDirectory, path))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string ToRelativePackagePath(string root, string fullPath)
    {
        string trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string relative = fullPath.StartsWith(trimmedRoot, StringComparison.OrdinalIgnoreCase)
            ? fullPath.Substring(trimmedRoot.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : fullPath;
        return relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    private static void ValidateManagedSubtree(string packageRoot, string managedRoot, HashSet<string> ownedPayloadPaths)
    {
        HashSet<string> ownedDirectories = new(StringComparer.OrdinalIgnoreCase);
        foreach (string ownedPath in ownedPayloadPaths)
        {
            string? dir = Path.GetDirectoryName(ownedPath.Replace('/', Path.DirectorySeparatorChar));
            while (!string.IsNullOrWhiteSpace(dir))
            {
                ownedDirectories.Add(dir!.Replace(Path.DirectorySeparatorChar, '/'));
                dir = Path.GetDirectoryName(dir);
            }
        }

        Stack<string> pendingDirectories = new();
        pendingDirectories.Push(managedRoot);
        while (pendingDirectories.Count > 0)
        {
            string currentDir = pendingDirectories.Pop();
            foreach (string entry in Directory.EnumerateFileSystemEntries(currentDir))
            {
                string relative = ToRelativePackagePath(packageRoot, entry);
                if (IsReparsePoint(entry))
                {
                    throw new InvalidOperationException(
                        $"Refusing to replace existing package in '{packageRoot}': '{relative}' is a symbolic link, junction, or reparse point.");
                }

                if (Directory.Exists(entry))
                {
                    if (!ownedDirectories.Contains(relative))
                    {
                        throw new InvalidOperationException(
                            $"Refusing to replace existing package in '{packageRoot}': found unowned or unexpected subdirectory '{relative}' not declared by 'cesium-package.json'.");
                    }

                    pendingDirectories.Push(entry);
                    continue;
                }

                if (!ownedPayloadPaths.Contains(relative))
                {
                    throw new InvalidOperationException(
                        $"Refusing to replace existing package in '{packageRoot}': found unowned or unexpected file '{relative}' not declared by 'cesium-package.json'.");
                }
            }
        }
    }

    private static void ValidateDestinationAncestors(string fullRoot)
    {
        string current = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? pathRoot = Path.GetPathRoot(fullRoot)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        while (!string.IsNullOrEmpty(current)
               && !string.Equals(current, pathRoot, StringComparison.OrdinalIgnoreCase))
        {
            if (PathExistsAsAnyEntry(current) && IsReparsePoint(current))
            {
                throw new InvalidOperationException(
                    $"Refusing to publish Cesium package to '{fullRoot}': path segment '{current}' is a symbolic link, junction, or reparse point.");
            }

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = parent!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static HashSet<string> ResolveScopedOwnedPaths(
        string packageRoot,
        CesiumPackageManifest sectionManifest,
        string requiredSectionPrefix)
    {
        HashSet<string> scoped = new(StringComparer.OrdinalIgnoreCase);
        foreach (string resolvedPath in CesiumPackagePayloadResolver.Resolve(packageRoot, sectionManifest))
        {
            scoped.Add(NormalizeScopedManagedPath(packageRoot, resolvedPath, requiredSectionPrefix));
        }

        return scoped;
    }

    private static string NormalizeScopedManagedPath(string packageRoot, string relativePath, string requiredSectionPrefix)
    {
        string fullPath = Path.GetFullPath(Path.Combine(
            packageRoot,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));
        return NormalizeScopedManagedFullPath(packageRoot, fullPath, requiredSectionPrefix);
    }

    private static string NormalizeScopedManagedFullPath(string packageRoot, string fullPath, string requiredSectionPrefix)
    {
        string rootPrefix = packageRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Manifest path '{fullPath}' escapes package root '{packageRoot}'.");
        }

        string relative = fullPath.Substring(rootPrefix.Length).Replace(Path.DirectorySeparatorChar, '/');
        if (!relative.StartsWith(requiredSectionPrefix, StringComparison.OrdinalIgnoreCase)
            || relative.Length <= requiredSectionPrefix.Length)
        {
            throw new InvalidOperationException(
                $"Manifest path '{relative}' is outside its managed section '{requiredSectionPrefix}'.");
        }

        return relative;
    }

    private static bool PathExistsAsAnyEntry(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
        {
            return true;
        }

        return IsReparsePoint(path);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
#if NET6_0_OR_GREATER
            FileInfo fileInfo = new(path);
            if (fileInfo.LinkTarget is not null)
            {
                return true;
            }

            DirectoryInfo dirInfo = new(path);
            if (dirInfo.LinkTarget is not null)
            {
                return true;
            }
#endif
            FileAttributes attributes = File.GetAttributes(path);
            return (attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }
}
