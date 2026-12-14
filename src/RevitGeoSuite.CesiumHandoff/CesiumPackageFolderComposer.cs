using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace RevitGeoSuite.CesiumHandoff;

/// <summary>
/// Writes a <c>cesium-package.json</c> into an arbitrary existing export folder (a 3D Tiles
/// bundle or a floor-plan GIS output) so the individual export dialogs' "Send to Cesium viewer"
/// action can push a tiles-only or GIS-only package without the tiles/-gis/ layout the combined
/// export produces. Artifacts are described wherever they actually are, path-relative to the folder.
/// A station version folder keeps its own manifest and is never written to. A folder that already
/// holds a manifest of the same model keeps what only its export knew: the model id and what the
/// 3D Tiles export covered.
/// </summary>
public static class CesiumPackageFolderComposer
{
    public static CesiumPackageManifest ComposeFromFolder(string folder, CesiumPackageBuildInputs inputs)
    {
        CesiumPackageManifest manifest = ComposeManifest(folder, inputs, out bool isVersionFolder);
        if (!isVersionFolder)
        {
            WriteManifest(folder, manifest);
        }

        return manifest;
    }

    /// <summary>
    /// Composes the <see cref="CesiumPackageManifest"/> for <paramref name="folder"/> in memory without
    /// modifying <c>cesium-package.json</c> on disk, preserving existing valid CRS, anchor, level map,
    /// GIS rules, model id, and export metadata from a same-model manifest (P1-5).
    /// </summary>
    public static CesiumPackageManifest ComposeManifest(
        string folder,
        CesiumPackageBuildInputs inputs,
        out bool isVersionFolder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            throw new ArgumentException("An export folder is required.", nameof(folder));
        }

        if (inputs is null)
        {
            throw new ArgumentNullException(nameof(inputs));
        }

        string root = folder.Trim();
        if (CesiumStationFolder.IsVersionFolder(root))
        {
            isVersionFolder = true;
            // Kanizu reads this manifest, and a version never changes once published.
            string manifestPath = Path.Combine(root, "cesium-package.json");
            if (!File.Exists(manifestPath))
            {
                throw new InvalidOperationException(
                    $"'{root}' is a station version folder without a manifest, so it cannot be sent.");
            }

            return CesiumPackageManifestSerializer.Deserialize(File.ReadAllText(manifestPath));
        }

        isVersionFolder = false;
        string? enclosingVersion = CesiumStationFolder.FindEnclosingVersionFolder(root);
        if (enclosingVersion != null)
        {
            throw new InvalidOperationException(
                $"'{root}' is inside the station version '{enclosingVersion}'. Send the version folder itself.");
        }

        HashSet<string>? managedPayload = CesiumPackageLayoutBuilder.ResolveManagedPackagePayload(root);
        CesiumPackageManifest? previous = ReadPreviousManifestOfSameModel(root, inputs);
        CesiumPackageTiles? tiles = FindTiles(root);
        CesiumPackageGis? gis = FindGis(root, inputs, previous?.Gis);
        if (tiles is null && gis is null)
        {
            throw new InvalidOperationException(
                $"'{root}' contains neither a tileset.json nor GIS artifacts (.gpkg/.shp); nothing to send.");
        }

        List<string> payload = CesiumPackagePayloadResolver.Resolve(root, new CesiumPackageManifest { Tiles = tiles, Gis = gis });
        if (managedPayload is not null)
        {
            RefuseUndeclaredFiles(
                root,
                managedPayload,
                payload.Append(gis?.Diagnostics).Concat(gis?.GeneratedFiles ?? Enumerable.Empty<string>()));
        }

        string? modelId = !string.IsNullOrWhiteSpace(previous?.Source?.ModelId)
            ? previous!.Source!.ModelId
            : inputs.ModelId;
        string? modelRole = CesiumModelRoles.Normalize(inputs.ModelRole)
            ?? CesiumModelRoles.Normalize(previous?.Source?.ModelRole);
        return new CesiumPackageManifest
        {
            PackageId = Guid.NewGuid().ToString(),
            CreatedUtc = DateTime.UtcNow,
            Generator = new CesiumPackageGenerator { Version = inputs.GeneratorVersion },
            Source = new CesiumPackageSource
            {
                Model = inputs.SourceModel,
                DocumentKey = inputs.DocumentKey,
                ModelId = string.IsNullOrWhiteSpace(modelId) ? null : modelId,
                ModelRole = modelRole,
            },
            Building = new CesiumPackageBuilding
            {
                Id = inputs.BuildingId,
                Name = inputs.BuildingName,
                Aliases = inputs.BuildingAliases is { Count: > 0 } ? inputs.BuildingAliases : previous?.Building?.Aliases,
            },
            Crs = CesiumPackageLayoutBuilder.CreateCrs(inputs) ?? previous?.Crs,
            Anchor = CesiumPackageLayoutBuilder.CreateAnchor(inputs) ?? previous?.Anchor,
            Tiles = tiles,
            Gis = gis,
            LevelMap = inputs.LevelMap is { Count: > 0 } ? inputs.LevelMap : previous?.LevelMap,
            Export = tiles is null ? null : inputs.Export ?? previous?.Export,
            ContentHash = CesiumPackageContentHasher.Compute(root, payload),
        };
    }

    /// <summary>
    /// A managed package (the combined export's <c>tiles/</c>, <c>gis/</c> and manifest) is replaced
    /// wholesale by its next publication. Describing a file its manifest does not already declare
    /// would hand that file to the publication to delete, and to the viewer to upload.
    /// </summary>
    private static void RefuseUndeclaredFiles(string root, HashSet<string> declared, IEnumerable<string?> described)
    {
        List<string> undeclared = described
            .Where(path => !string.IsNullOrWhiteSpace(path) && !declared.Contains(path!))
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (undeclared.Count > 0)
        {
            throw new InvalidOperationException(
                $"Refusing to send the Cesium package in '{root}': its 'cesium-package.json' does not declare " +
                $"{string.Join(", ", undeclared.Select(path => $"'{path}'"))}. Move those files out of the package " +
                "folder, or export the package again.");
        }
    }

    /// <summary>Atomically persists <paramref name="manifest"/> to <c>cesium-package.json</c> in <paramref name="folder"/>.</summary>
    public static void WriteManifest(string folder, CesiumPackageManifest manifest)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            throw new ArgumentException("An export folder is required.", nameof(folder));
        }

        if (manifest is null)
        {
            throw new ArgumentNullException(nameof(manifest));
        }

        string root = folder.Trim();
        if (CesiumStationFolder.IsVersionFolder(root) || CesiumStationFolder.FindEnclosingVersionFolder(root) is not null)
        {
            throw new InvalidOperationException($"Refusing to modify manifest inside immutable station version '{root}'.");
        }

        string manifestPath = Path.Combine(root, "cesium-package.json");
        string tempPath = Path.Combine(root, $".cesium-package.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tempPath, CesiumPackageManifestSerializer.Serialize(manifest), new UTF8Encoding(false));
            if (File.Exists(manifestPath))
            {
                File.Replace(tempPath, manifestPath, null);
            }
            else
            {
                File.Move(tempPath, manifestPath);
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }

    /// <summary>
    /// Composes a manifest in memory (preserving existing CRS &amp; anchor metadata), pushes it to the
    /// Cesium viewer without mutating <c>cesium-package.json</c> beforehand, and persists the updated
    /// manifest ONLY after the push succeeds (P1-5).
    /// </summary>
    public static async Task<(CesiumPackageManifest Manifest, CesiumViewerPushResult PushResult)> PushFolderAsync(
        string folder,
        CesiumPackageBuildInputs inputs,
        Func<CesiumViewerPushRequest, CancellationToken, Task<CesiumViewerPushResult>> pushAsync,
        string viewerUrl,
        string? token,
        CancellationToken cancellationToken,
        Action<CesiumPackageManifest>? validateBeforePush = null)
    {
        if (pushAsync is null)
        {
            throw new ArgumentNullException(nameof(pushAsync));
        }

        CesiumPackageManifest manifest = ComposeManifest(folder, inputs, out bool isVersionFolder);
        validateBeforePush?.Invoke(manifest);

        CesiumViewerPushResult pushResult = await pushAsync(
            new CesiumViewerPushRequest
            {
                ViewerUrl = viewerUrl,
                PackageRoot = folder,
                Token = token,
                ManifestOverride = isVersionFolder ? null : manifest,
            },
            cancellationToken).ConfigureAwait(false);

        if (pushResult.Status == CesiumViewerPushStatus.Success && !isVersionFolder)
        {
            WriteManifest(folder, manifest);
        }

        return (manifest, pushResult);
    }

    /// <summary>
    /// The manifest the folder already holds, when it reads as one and names the model of
    /// <paramref name="inputs"/>; null otherwise, so a folder reused for another model takes
    /// nothing from the model exported there before.
    /// </summary>
    private static CesiumPackageManifest? ReadPreviousManifestOfSameModel(string root, CesiumPackageBuildInputs inputs)
    {
        string manifestPath = Path.Combine(root, "cesium-package.json");
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        CesiumPackageManifest previous;
        try
        {
            previous = CesiumPackageManifestSerializer.Deserialize(File.ReadAllText(manifestPath));
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        string previousDocument = previous.Source?.DocumentKey ?? string.Empty;
        if (previousDocument.Length > 0 &&
            string.Equals(previousDocument, inputs.DocumentKey, StringComparison.OrdinalIgnoreCase))
        {
            return previous;
        }

        string previousModelId = previous.Source?.ModelId?.Trim() ?? string.Empty;
        string inputModelId = inputs.ModelId?.Trim() ?? string.Empty;
        return previousModelId.Length > 0 &&
               inputModelId.Length > 0 &&
               string.Equals(previousModelId, inputModelId, StringComparison.OrdinalIgnoreCase)
            ? previous
            : null;
    }

    private static CesiumPackageTiles? FindTiles(string root)
    {
        string? tilesetPath = Directory
            .EnumerateFiles(root, "tileset.json", SearchOption.AllDirectories)
            .OrderBy(path => path.Length)
            .FirstOrDefault();
        if (tilesetPath is null)
        {
            return null;
        }

        string tilesetDir = Path.GetDirectoryName(tilesetPath)!;
        string levelsPath = Path.Combine(tilesetDir, "levels.json");
        string elementsPath = Path.Combine(tilesetDir, "elements.json");
        string roomsPath = Path.Combine(tilesetDir, "rooms.json");
        return new CesiumPackageTiles
        {
            Tileset = ToRelative(root, tilesetPath),
            Levels = File.Exists(levelsPath) ? ToRelative(root, levelsPath) : null,
            Elements = File.Exists(elementsPath) ? ToRelative(root, elementsPath) : null,
            Rooms = File.Exists(roomsPath) ? ToRelative(root, roomsPath) : null,
        };
    }

    private static CesiumPackageGis? FindGis(string root, CesiumPackageBuildInputs inputs, CesiumPackageGis? previousGis)
    {
        List<string> gpkg = FindRelative(root, "*.gpkg");
        List<string> shp = FindRelative(root, "*.shp");
        List<string> artifacts = gpkg.Count > 0 ? gpkg : shp;
        if (artifacts.Count == 0)
        {
            return null;
        }

        Dictionary<string, List<string>> previousLayersByPath = new(StringComparer.OrdinalIgnoreCase);
        if (previousGis?.Artifacts is { Count: > 0 })
        {
            foreach (CesiumPackageGisArtifact prevArtifact in previousGis.Artifacts)
            {
                if (!string.IsNullOrWhiteSpace(prevArtifact.Path) && prevArtifact.Layers is { Count: > 0 })
                {
                    previousLayersByPath[prevArtifact.Path] = prevArtifact.Layers;
                }
            }
        }

        string? diagnostics = ResolveExistingFile(
            root,
            !string.IsNullOrWhiteSpace(inputs.GisDiagnosticsPath) ? inputs.GisDiagnosticsPath : previousGis?.Diagnostics);
        // The files the package already declares stay declared; a caller may name more.
        List<string> generatedFiles = (previousGis?.GeneratedFiles ?? new List<string>())
            .Concat(inputs.GisGeneratedFilePaths ?? new List<string>())
            .Select(path => ResolveExistingFile(root, path))
            .Where(path => path is not null)
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new CesiumPackageGis
        {
            Format = gpkg.Count > 0 ? "geopackage" : "shapefile",
            Artifacts = artifacts
                .Select(path => new CesiumPackageGisArtifact
                {
                    Path = path,
                    Layers = inputs.GisLayers is { Count: > 0 }
                        ? inputs.GisLayers
                        : (previousLayersByPath.TryGetValue(path, out List<string>? prevLayers) ? prevLayers : null),
                })
                .ToList(),
            PackageManifest = FindRelative(root, "package-manifest.json").FirstOrDefault(),
            Diagnostics = diagnostics,
            GeneratedFiles = generatedFiles.Count > 0 ? generatedFiles : null,
            Rules = inputs.GisRules ?? previousGis?.Rules,
        };
    }

    /// <summary>The path relative to <paramref name="root"/> of an existing file inside it, else null.</summary>
    private static string? ResolveExistingFile(string root, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string trimmed = candidate!.Trim();
        string fullCandidate = Path.IsPathRooted(trimmed)
            ? Path.GetFullPath(trimmed)
            : Path.GetFullPath(Path.Combine(fullRoot, trimmed.Replace('/', Path.DirectorySeparatorChar)));
        string prefix = fullRoot + Path.DirectorySeparatorChar;
        if (!fullCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullCandidate))
        {
            return null;
        }

        return fullCandidate.Substring(prefix.Length).Replace(Path.DirectorySeparatorChar, '/');
    }

    private static List<string> FindRelative(string root, string pattern)
    {
        return Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories)
            .Select(path => ToRelative(root, path))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string ToRelative(string root, string fullPath)
    {
        string trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string relative = fullPath.StartsWith(trimmedRoot, StringComparison.OrdinalIgnoreCase)
            ? fullPath.Substring(trimmedRoot.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : fullPath;
        return relative.Replace(Path.DirectorySeparatorChar, '/');
    }
}
