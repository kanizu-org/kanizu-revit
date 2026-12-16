using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.Core.Plateau.Cache;
using RevitGeoSuite.Core.Plateau.Catalog.RemoteZip;
using RevitGeoSuite.Core.Plateau.Schema;

namespace RevitGeoSuite.PlateauImport;

public sealed class PlateauFolderScanService
{
    private readonly CityGmlParser cityGmlParser;
    private readonly Func<string?> resolveKanizuCacheRoot;

    public PlateauFolderScanService(
        CityGmlParser? cityGmlParser = null,
        Func<string?>? resolveKanizuCacheRoot = null)
    {
        this.cityGmlParser = cityGmlParser ?? new CityGmlParser();
        this.resolveKanizuCacheRoot = resolveKanizuCacheRoot ?? (() => KanizuPlateauCache.ResolveCacheRoot());
    }

    /// <summary>
    /// Scans the PLATEAU folder and parses its CityGML features. When <paramref name="selectedTileIds"/>
    /// is non-empty, only files covering those tiles are parsed — per theme, exact/finer child tiles win
    /// and a 6-digit secondary parent mesh is included only when a selected child has no finer file in
    /// that theme (never pulling in unrelated sibling children or duplicating data). When
    /// <paramref name="selectedFeatureTypes"/> is non-empty, files whose theme is identifiable from the
    /// package folder or filename are restricted to matching themes (untagged files are kept safely).
    /// A <c>null</c>/empty selection parses every supported file (the folder enumeration behaviour).
    /// </summary>
    public PlateauFolderScanResult ScanFolder(
        string folderPath,
        Action<PlateauScanProgress>? reportProgress = null,
        IReadOnlyCollection<string>? selectedTileIds = null,
        IReadOnlyCollection<PlateauFeatureType>? selectedFeatureTypes = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            throw new ArgumentException("PLATEAU folder path cannot be empty.", nameof(folderPath));
        }

        if (!Directory.Exists(folderPath))
        {
            throw new DirectoryNotFoundException($"PLATEAU folder '{folderPath}' could not be found.");
        }

        ScanTarget scanTarget = ResolveScanTarget(folderPath);
        reportProgress?.Invoke(new PlateauScanProgress(PlateauScanPhase.Enumerating, 0, 0, string.Empty));
        List<PlateauCityModel> models = new List<PlateauCityModel>();
        List<string> warnings = new List<string>();
        IEnumerable<string> discoveredFiles = Directory
            .EnumerateFiles(scanTarget.SearchRootPath, "*.*", scanTarget.SearchOption)
            .Where(IsSupportedFile)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> themeFilteredFiles = FilterFilesByFeatureTypes(discoveredFiles, scanTarget, selectedFeatureTypes);
        string[] supportedFiles = FilterFilesForSelectedTiles(themeFilteredFiles, scanTarget, selectedTileIds);
        // A package may be inside a larger udx tree, or inside the evictable Kanizu desktop
        // cache where only some meshes may be present. A marker can also arrive without any
        // of the GML files or their timestamps changing.
        bool hasPartialMarker = PlateauPartialPackage.FindMarker(folderPath) is not null
            || (scanTarget.IsRecursivePackageScan && supportedFiles
                .Select(path => Path.GetDirectoryName(path))
                .Distinct(StringComparer.Ordinal)
                .Any(directory => PlateauPartialPackage.FindMarker(directory) is not null));
        string? kanizuCacheRoot = resolveKanizuCacheRoot();
        bool inKanizuDesktopCache = KanizuPlateauCache.IsCachedPackagePath(folderPath, kanizuCacheRoot)
            || (scanTarget.IsRecursivePackageScan && supportedFiles
                .Select(path => Path.GetDirectoryName(path))
                .Distinct(StringComparer.Ordinal)
                .Any(directory => KanizuPlateauCache.IsCachedPackagePath(directory, kanizuCacheRoot)));
        bool partialPackage = hasPartialMarker || inKanizuDesktopCache;
        string cacheKey = PlateauScanSessionCache.BuildPlateauKey(
            folderPath,
            scanTarget.SearchRootPath,
            scanTarget.IsRecursivePackageScan,
            supportedFiles,
            partialPackage,
            selectedTileIds,
            selectedFeatureTypes);
        if (PlateauScanSessionCache.TryGetPlateau(cacheKey, out PlateauFolderScanResult? cachedResult) && cachedResult is not null)
        {
            reportProgress?.Invoke(new PlateauScanProgress(PlateauScanPhase.Completed, cachedResult.SupportedFilePaths.Count, cachedResult.SupportedFilePaths.Count, string.Empty));
            return CreateCachedResult(cachedResult);
        }

        reportProgress?.Invoke(new PlateauScanProgress(PlateauScanPhase.Parsing, 0, supportedFiles.Length, string.Empty));

        IndexedParseResult?[] parseResults = new IndexedParseResult?[supportedFiles.Length];
        int processedFileCount = 0;
        object progressLock = new object();
        ParallelOptions parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1),
            CancellationToken = cancellationToken
        };

        // A tran file may supply roads, sidewalks, railways and squares. Inspect selected children
        // before deciding whether their parent has any work left to do.
        var selected = new HashSet<string>((selectedTileIds ?? Array.Empty<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()), StringComparer.Ordinal);
        var deferred = new Dictionary<int, (string Tile, string? Theme)>();
        if (selected.Count > 0)
        {
            for (int i = 0; i < supportedFiles.Length; i++)
            {
                string? tile = PlateauSchemaHelper.TryExtractTileIdFromPath(supportedFiles[i]);
                if (tile is null || tile.Length != 6 || selected.Contains(tile)) continue;
                string? theme = TryExtractThemeFromPath(supportedFiles[i], scanTarget.SearchRootPath, scanTarget.IsRecursivePackageScan);
                if (theme is null || theme == "tran") deferred.Add(i, (tile, theme));
            }
        }

        void Parse(int index, HashSet<PlateauFeatureType>? needed)
        {
            string filePath = supportedFiles[index];
            PlateauCityModel? model = null;
            string? warning = null;
            bool unreadable = false;
            try
            {
                model = cityGmlParser.ParseFile(filePath, cancellationToken);
                bool parsedAnything = model.Features.Count > 0 || model.RejectedFeatureTypes.Count > 0;
                model = KeepSuppliedThemes(model, TryExtractThemeFromPath(filePath, scanTarget.SearchRootPath, scanTarget.IsRecursivePackageScan));
                if (model.Features.Count == 0)
                {
                    unreadable = model.RejectedFeatureTypes.Count > 0;
                    // A file whose every feature belongs to a theme its folder does not supply is simply not a source.
                    if (unreadable || !parsedAnything)
                    {
                        warning = unreadable
                            ? $"Skipped '{Path.GetFileName(filePath)}' because none of its features has usable geometry."
                            : $"Skipped '{Path.GetFileName(filePath)}' because no supported PLATEAU features were found.";
                    }

                    model = null;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                unreadable = true;
                warning = $"Skipped '{Path.GetFileName(filePath)}' because it could not be parsed: {ex.Message}";
            }
            finally
            {
                if (needed is null || model is null || model.Features.Any(feature => needed.Contains(feature.FeatureType)))
                {
                    parseResults[index] = new IndexedParseResult(model, warning, unreadable ? filePath : null);
                }
                int processed = Interlocked.Increment(ref processedFileCount);
                if (reportProgress is not null)
                {
                    lock (progressLock)
                    {
                        reportProgress(new PlateauScanProgress(PlateauScanPhase.Parsing, processed, supportedFiles.Length, filePath));
                    }
                }
            }
        }

        Parallel.For(0, supportedFiles.Length, parallelOptions, index =>
        {
            if (!deferred.ContainsKey(index)) Parse(index, null);
        });

        // The context import reads DEM files for elevation samples only. Incidental
        // features inside them cannot stand in for real parent or child coverage.
        IEnumerable<PlateauContextFeature> Coverage(PlateauCityModel model) =>
            TryExtractThemeFromPath(model.SourcePath, scanTarget.SearchRootPath, scanTarget.IsRecursivePackageScan) == "dem"
                ? model.Features.Where(feature => feature.FeatureType == PlateauFeatureType.Relief)
                : model.Features;

        if (deferred.Count != 0)
        {
            // The opt-in themes are wanted from a parent only when a request names them.
            var requested = selectedFeatureTypes is { Count: > 0 }
                ? selectedFeatureTypes
                : ((PlateauFeatureType[])Enum.GetValues(typeof(PlateauFeatureType))).Where(type => !type.IsExtendedLocalTheme()).ToArray();
            var covered = new Dictionary<string, HashSet<PlateauFeatureType>>(StringComparer.Ordinal);
            foreach (string child in selected.Where(tile => tile.Length > 6))
            {
                covered.Add(child, new HashSet<PlateauFeatureType>());
            }

            foreach (IndexedParseResult? parsed in parseResults)
            {
                if (parsed?.Model is not PlateauCityModel model) continue;
                foreach (PlateauContextFeature feature in Coverage(model))
                {
                    string tile = string.IsNullOrEmpty(feature.TileId) ? model.FileTileId ?? string.Empty : feature.TileId;
                    if (covered.TryGetValue(tile, out var kinds)) kinds.Add(feature.FeatureType);
                }
            }

            Parallel.ForEach(deferred, parallelOptions, entry =>
            {
                var (parent, theme) = entry.Value;
                var needed = new HashSet<PlateauFeatureType>(requested.Where(type =>
                    (theme is null || IsTransportationKind(type))
                    && covered.Any(pair => pair.Key.StartsWith(parent, StringComparison.Ordinal) && !pair.Value.Contains(type))));
                if (needed.Count > 0) Parse(entry.Key, needed);
            });
        }

        // For an explicit parent, keep finer transportation files only for kinds
        // the parent lacks. A road-only parent can still have sidewalk or railway children.
        foreach (string parent in selected.Where(id => id.Length == 6))
        {
            var supplied = new HashSet<PlateauFeatureType>(parseResults
                .Where(result => result?.Model?.FileTileId == parent)
                .SelectMany(result => Coverage(result!.Model!))
                .Select(feature => feature.FeatureType)
                .Where(IsTransportationKind));
            if (supplied.Count == 0) continue;
            for (int i = 0; i < parseResults.Length; i++)
            {
                if (parseResults[i]?.Model is not PlateauCityModel child || child.FileTileId is not string id
                    || id.Length <= 6 || !id.StartsWith(parent, StringComparison.Ordinal) || selected.Contains(id)) continue;
                child.Features = child.Features.Where(feature => !supplied.Contains(feature.FeatureType)).ToArray();
                if (child.Features.Count == 0) parseResults[i] = null;
            }
        }

        supportedFiles = supportedFiles.Where((_, index) => parseResults[index] is not null).ToArray();
        List<string> unreadableFiles = new List<string>();
        foreach (IndexedParseResult? parseResult in parseResults)
        {
            if (parseResult is null) continue;
            if (parseResult.UnreadablePath is not null)
            {
                unreadableFiles.Add(parseResult.UnreadablePath);
            }

            if (parseResult.Model is not null)
            {
                models.Add(parseResult.Model);
            }

            string? parseWarning = parseResult.Warning;
            if (!string.IsNullOrWhiteSpace(parseWarning))
            {
                warnings.Add(parseWarning!);
            }
        }

        if (partialPackage)
        {
            warnings.Add(hasPartialMarker
                ? "This folder is a grid download with only some of its source's grids, so imports from it never remove other geometry and can't create or replace the ground."
                : "This folder is in the Kanizu desktop cache and may hold only some of its source's grids, so imports from it never remove other geometry and can't create or replace the ground.");
        }

        if (supportedFiles.Length == 0)
        {
            warnings.Add(scanTarget.IsRecursivePackageScan
                ? "No .gml or .xml files were found under the detected PLATEAU package root (udx)."
                : "No .gml or .xml files were found in the selected folder.");
        }

        reportProgress?.Invoke(new PlateauScanProgress(PlateauScanPhase.Completed, supportedFiles.Length, supportedFiles.Length, string.Empty));

        PlateauFolderScanResult result = new PlateauFolderScanResult
        {
            FolderPath = folderPath,
            SearchRootPath = scanTarget.SearchRootPath,
            IsRecursivePackageScan = scanTarget.IsRecursivePackageScan,
            SupportedFilePaths = supportedFiles,
            CityModels = models,
            WarningMessages = warnings,
            UnreadableFilePaths = unreadableFiles,
            IsPartialPackage = partialPackage
        };
        PlateauScanSessionCache.StorePlateau(cacheKey, result);
        return result;
    }

    /// <summary>
    /// Lists the tiles in a PLATEAU folder <em>without parsing any geometry</em>: tile id, total file size and the
    /// data themes come straight from the file and folder names (<see cref="PlateauSchemaHelper.TryExtractTileIdFromPath"/>).
    /// Used to draw the tile grid on folder selection; parsing the whole package just to count features
    /// loads the entire municipality into memory and is what crashed large 3D imports.
    /// </summary>
    public IReadOnlyList<PlateauTileFileSummary> EnumerateTileFiles(string folderPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            throw new ArgumentException("PLATEAU folder path cannot be empty.", nameof(folderPath));
        }

        if (!Directory.Exists(folderPath))
        {
            throw new DirectoryNotFoundException($"PLATEAU folder '{folderPath}' could not be found.");
        }

        ScanTarget scanTarget = ResolveScanTarget(folderPath);
        var tiles = new SortedDictionary<string, TileFiles>(StringComparer.Ordinal);
        foreach (string filePath in Directory.EnumerateFiles(scanTarget.SearchRootPath, "*.*", scanTarget.SearchOption).Where(IsSupportedFile))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? tileId = PlateauSchemaHelper.TryExtractTileIdFromPath(filePath);
            if (string.IsNullOrWhiteSpace(tileId))
            {
                continue;
            }

            long length;
            try
            {
                length = new FileInfo(filePath).Length;
            }
            catch
            {
                length = 0L;
            }

            if (!tiles.TryGetValue(tileId!, out TileFiles? files))
            {
                files = new TileFiles();
                tiles.Add(tileId!, files);
            }

            files.Bytes += length;
            string? theme = TryExtractThemeFromPath(filePath, scanTarget.SearchRootPath, scanTarget.IsRecursivePackageScan);
            if (theme is null) files.Unthemed = true;
            else files.Themes.Add(theme);
        }

        return tiles
            .Select(pair => new PlateauTileFileSummary(pair.Key, pair.Value.Bytes, pair.Value.Themes.ToArray(), pair.Value.Unthemed))
            .ToList();
    }

    /// <summary>
    /// The tiles a user picks from: leaf tiles only, so a coarse parent (a 6-digit <c>tran</c>, <c>luse</c> or
    /// <c>dem</c> file) never draws one giant cell over its children. Each keeps the size of its own files and
    /// names the themes of its own files and of every coarser file it lies in, because an import of the tile
    /// reads those parents too. A theme here says a file is present, not that it holds features.
    /// </summary>
    public static IReadOnlyList<PlateauTileFileSummary> SelectableTiles(
        IReadOnlyList<PlateauTileFileSummary> tileFiles,
        CancellationToken cancellationToken = default)
    {
        var leaves = new HashSet<string>(PlateauSchemaHelper.SelectLeafTileIds(tileFiles.Select(tile => tile.TileId)), StringComparer.Ordinal);
        // The files covering a tile are those whose id is a prefix of its own, itself included. Looking each prefix
        // up keeps the scan linear in the tile count instead of comparing every tile with every other.
        ILookup<string, PlateauTileFileSummary> byTileId = tileFiles.ToLookup(tile => tile.TileId, StringComparer.Ordinal);
        var selectable = new List<PlateauTileFileSummary>(leaves.Count);
        foreach (PlateauTileFileSummary tile in tileFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!leaves.Contains(tile.TileId))
            {
                continue;
            }

            PlateauTileFileSummary[] covering = Enumerable.Range(1, tile.TileId.Length)
                .SelectMany(length => byTileId[tile.TileId.Substring(0, length)])
                .ToArray();
            string[] themes = covering
                .SelectMany(other => other.Themes)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(theme => theme, StringComparer.Ordinal)
                .ToArray();
            selectable.Add(new PlateauTileFileSummary(tile.TileId, tile.FileSizeBytes, themes, covering.Any(other => other.HasUnthemedFiles)));
        }

        return selectable;
    }

    /// <summary>
    /// Keeps only the files that cover the selected tiles, evaluated independently per PLATEAU theme.
    /// For a selected tile within a theme:
    /// <list type="number">
    /// <item>Exact tile matches (<c>fileTileId == selected</c>) are kept.</item>
    /// <item>Otherwise, finer children (<c>fileTileId.StartsWith(selected)</c>) are kept.</item>
    /// <item>Otherwise, when <c>selected</c> is finer than 6 digits, a covering 6-digit secondary parent
    /// (<c>fileTileId.Length == 6 &amp;&amp; selected.StartsWith(fileTileId)</c>) is kept.</item>
    /// </list>
    /// This preserves 6-digit secondary-mesh themes (such as <c>tran</c>, <c>luse</c>, and <c>dem</c>)
    /// for selected tertiary tiles without pulling in unrelated sibling children or duplicating a parent
    /// when the theme already has finer files for that tile. Each file is returned at most once, in its
    /// original deterministic discovery order. A <c>null</c>/empty selection keeps everything.
    /// </summary>
    private static string[] FilterFilesForSelectedTiles(
        IEnumerable<string> files,
        ScanTarget scanTarget,
        IReadOnlyCollection<string>? selectedTileIds)
    {
        if (selectedTileIds is null || selectedTileIds.Count == 0)
        {
            return files.ToArray();
        }

        string[] selected = selectedTileIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (selected.Length == 0)
        {
            return files.ToArray();
        }

        List<CandidateTileFile> candidates = new List<CandidateTileFile>();
        int originalIndex = 0;
        foreach (string filePath in files)
        {
            string? fileTileId = PlateauSchemaHelper.TryExtractTileIdFromPath(filePath);
            if (string.IsNullOrWhiteSpace(fileTileId))
            {
                originalIndex++;
                continue;
            }

            string? theme = TryExtractThemeFromPath(filePath, scanTarget.SearchRootPath, scanTarget.IsRecursivePackageScan);
            candidates.Add(new CandidateTileFile(filePath, fileTileId!, theme, originalIndex));
            originalIndex++;
        }

        Dictionary<int, string> keptByIndex = new Dictionary<int, string>();
        Dictionary<string, List<CandidateTileFile>> knownThemeGroups = new Dictionary<string, List<CandidateTileFile>>(StringComparer.OrdinalIgnoreCase);
        List<CandidateTileFile> mixedFiles = new List<CandidateTileFile>();

        foreach (CandidateTileFile candidate in candidates)
        {
            if (candidate.Theme is null || candidate.Theme == "tran")
            {
                mixedFiles.Add(candidate);
                continue;
            }

            if (!knownThemeGroups.TryGetValue(candidate.Theme, out List<CandidateTileFile>? group))
            {
                group = new List<CandidateTileFile>();
                knownThemeGroups[candidate.Theme] = group;
            }

            group.Add(candidate);
        }

        foreach (List<CandidateTileFile> themeFiles in knownThemeGroups.Values)
        {
            foreach (string selectedTileId in selected)
            {
                bool matchedExact = false;
                foreach (CandidateTileFile candidate in themeFiles)
                {
                    if (string.Equals(candidate.TileId, selectedTileId, StringComparison.Ordinal))
                    {
                        keptByIndex[candidate.OriginalIndex] = candidate.FilePath;
                        matchedExact = true;
                    }
                }

                if (matchedExact)
                {
                    continue;
                }

                bool matchedFinerChild = false;
                foreach (CandidateTileFile candidate in themeFiles)
                {
                    if (candidate.TileId.Length > selectedTileId.Length
                        && candidate.TileId.StartsWith(selectedTileId, StringComparison.Ordinal))
                    {
                        keptByIndex[candidate.OriginalIndex] = candidate.FilePath;
                        matchedFinerChild = true;
                    }
                }

                if (matchedFinerChild)
                {
                    continue;
                }

                if (selectedTileId.Length > 6)
                {
                    foreach (CandidateTileFile candidate in themeFiles)
                    {
                        if (candidate.TileId.Length == 6
                            && selectedTileId.StartsWith(candidate.TileId, StringComparison.Ordinal))
                        {
                            keptByIndex[candidate.OriginalIndex] = candidate.FilePath;
                        }
                    }
                }
            }
        }

        // Untagged files and covering transportation meshes may contain several
        // feature kinds. Keep them as candidates until we know child coverage.
        foreach (CandidateTileFile candidate in mixedFiles)
        {
            foreach (string selectedTileId in selected)
            {
                bool isExactOrFiner = candidate.TileId.StartsWith(selectedTileId, StringComparison.Ordinal);
                bool isCoveringSixDigitParent = selectedTileId.Length > 6
                    && candidate.TileId.Length == 6
                    && selectedTileId.StartsWith(candidate.TileId, StringComparison.Ordinal);
                if (isExactOrFiner || isCoveringSixDigitParent)
                {
                    keptByIndex[candidate.OriginalIndex] = candidate.FilePath;
                    break;
                }
            }
        }

        return keptByIndex
            .OrderBy(pair => pair.Key)
            .Select(pair => pair.Value)
            .ToArray();
    }

    private static IEnumerable<string> FilterFilesByFeatureTypes(
        IEnumerable<string> files,
        ScanTarget scanTarget,
        IReadOnlyCollection<PlateauFeatureType>? selectedFeatureTypes)
    {
        if (selectedFeatureTypes is null || selectedFeatureTypes.Count == 0)
        {
            return files;
        }

        HashSet<string> allowedThemes = BuildAllowedThemes(selectedFeatureTypes);
        if (allowedThemes.Count == 0)
        {
            return files;
        }

        List<string> filtered = new List<string>();
        foreach (string filePath in files)
        {
            string? theme = TryExtractThemeFromPath(filePath, scanTarget.SearchRootPath, scanTarget.IsRecursivePackageScan);
            if (theme is null || allowedThemes.Contains(theme))
            {
                filtered.Add(filePath);
            }
        }

        return filtered;
    }

    private static HashSet<string> BuildAllowedThemes(IReadOnlyCollection<PlateauFeatureType> featureTypes)
    {
        HashSet<string> themes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (PlateauFeatureType featureType in featureTypes)
        {
            switch (featureType)
            {
                case PlateauFeatureType.Building:
                    themes.Add("bldg");
                    break;
                case PlateauFeatureType.Bridge:
                    themes.Add("brid");
                    break;
                case PlateauFeatureType.Road:
                case PlateauFeatureType.Sidewalk:
                    themes.Add("tran");
                    break;
                case PlateauFeatureType.Vegetation:
                    themes.Add("veg");
                    break;
                case PlateauFeatureType.Relief:
                    themes.Add("dem");
                    break;
                case PlateauFeatureType.LandUse:
                    themes.Add("luse");
                    break;
                case PlateauFeatureType.Railway:
                    themes.Add("rwy");
                    themes.Add("tran");
                    break;
                case PlateauFeatureType.WaterBody:
                    themes.Add("wtr");
                    break;
                case PlateauFeatureType.Square:
                    themes.Add("squr");
                    themes.Add("tran");
                    break;
                case PlateauFeatureType.CityFurniture:
                    themes.Add("frn");
                    break;
            }
        }

        return themes;
    }

    /// <summary>The opt-in local 3D themes' own package folders.</summary>
    private static readonly HashSet<string> OptInThemeFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "rwy", "wtr", "squr", "frn" };

    /// <summary>
    /// Whether files in the <paramref name="theme"/> folder supply <paramref name="type"/>. Each theme reads a fixed set of
    /// folders, whatever else a request selects: a railway file that also holds buildings would otherwise add Building
    /// shapes only while Railway is selected too, and the next Building-only import would delete them. The original
    /// themes never come from the opt-in folders. An opt-in theme comes from its own folder, and railways and squares
    /// also from transportation files. Files without a recognisable folder supply every theme, as before.
    /// </summary>
    private static bool Supplies(string? theme, PlateauFeatureType type)
    {
        if (theme is null)
        {
            return true;
        }

        switch (type)
        {
            case PlateauFeatureType.Railway:
                return string.Equals(theme, "rwy", StringComparison.OrdinalIgnoreCase) || string.Equals(theme, "tran", StringComparison.OrdinalIgnoreCase);
            case PlateauFeatureType.Square:
                return string.Equals(theme, "squr", StringComparison.OrdinalIgnoreCase) || string.Equals(theme, "tran", StringComparison.OrdinalIgnoreCase);
            case PlateauFeatureType.WaterBody:
                return string.Equals(theme, "wtr", StringComparison.OrdinalIgnoreCase);
            case PlateauFeatureType.CityFurniture:
                return string.Equals(theme, "frn", StringComparison.OrdinalIgnoreCase);
            case PlateauFeatureType.Relief:
                return true;
            default:
                return !OptInThemeFolders.Contains(theme);
        }
    }

    private static PlateauCityModel KeepSuppliedThemes(PlateauCityModel model, string? theme)
    {
        if (model.Features.All(feature => Supplies(theme, feature.FeatureType))
            && model.RejectedFeatureTypes.All(type => Supplies(theme, type)))
        {
            return model;
        }

        return new PlateauCityModel
        {
            SourcePath = model.SourcePath,
            FileTileId = model.FileTileId,
            SrsName = model.SrsName,
            EpsgCode = model.EpsgCode,
            Features = model.Features.Where(feature => Supplies(theme, feature.FeatureType)).ToArray(),
            RejectedFeatureTypes = model.RejectedFeatureTypes.Where(type => Supplies(theme, type)).ToArray()
        };
    }

    private static bool IsTransportationKind(PlateauFeatureType type) =>
        type == PlateauFeatureType.Road
        || type == PlateauFeatureType.Sidewalk
        || type == PlateauFeatureType.Railway
        || type == PlateauFeatureType.Square;

    internal static string? TryExtractThemeFromPath(string filePath, string searchRootPath, bool isRecursivePackageScan)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        if (isRecursivePackageScan && !string.IsNullOrWhiteSpace(searchRootPath))
        {
            try
            {
                string fullRoot = Path.GetFullPath(searchRootPath)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                string fullFile = Path.GetFullPath(filePath);
                if (fullFile.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                {
                    string relative = fullFile.Substring(fullRoot.Length);
                    int separatorIndex = relative.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
                    if (separatorIndex > 0)
                    {
                        string themeFolder = relative.Substring(0, separatorIndex).Trim();
                        return PlateauSchemaHelper.TryExtractTheme(filePath, themeFolder);
                    }
                }
            }
            catch
            {
            }
        }

        return PlateauSchemaHelper.TryExtractTheme(filePath);
    }

    private static PlateauFolderScanResult CreateCachedResult(PlateauFolderScanResult cachedResult)
    {
        return new PlateauFolderScanResult
        {
            FolderPath = cachedResult.FolderPath,
            SearchRootPath = cachedResult.SearchRootPath,
            IsRecursivePackageScan = cachedResult.IsRecursivePackageScan,
            SupportedFilePaths = cachedResult.SupportedFilePaths,
            CityModels = cachedResult.CityModels,
            WarningMessages = cachedResult.WarningMessages,
            UnreadableFilePaths = cachedResult.UnreadableFilePaths,
            IsFromCache = true,
            IsPartialPackage = cachedResult.IsPartialPackage
        };
    }

    private static ScanTarget ResolveScanTarget(string folderPath)
    {
        string normalizedPath = Path.GetFullPath(folderPath);
        string folderName = Path.GetFileName(normalizedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.Equals(folderName, "udx", StringComparison.OrdinalIgnoreCase))
        {
            return new ScanTarget(normalizedPath, SearchOption.AllDirectories, isRecursivePackageScan: true);
        }

        string? udxFolder = Directory
            .EnumerateDirectories(normalizedPath, "*", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(path => string.Equals(Path.GetFileName(path), "udx", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(udxFolder))
        {
            return new ScanTarget(udxFolder, SearchOption.AllDirectories, isRecursivePackageScan: true);
        }

        return new ScanTarget(normalizedPath, SearchOption.TopDirectoryOnly, isRecursivePackageScan: false);
    }

    private static bool IsSupportedFile(string path)
    {
        string extension = Path.GetExtension(path);
        return string.Equals(extension, ".gml", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".xml", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class TileFiles
    {
        public long Bytes { get; set; }

        public SortedSet<string> Themes { get; } = new SortedSet<string>(StringComparer.Ordinal);

        public bool Unthemed { get; set; }
    }

    private sealed class ScanTarget
    {
        public ScanTarget(string searchRootPath, SearchOption searchOption, bool isRecursivePackageScan)
        {
            SearchRootPath = searchRootPath;
            SearchOption = searchOption;
            IsRecursivePackageScan = isRecursivePackageScan;
        }

        public string SearchRootPath { get; }

        public SearchOption SearchOption { get; }

        public bool IsRecursivePackageScan { get; }
    }

    private sealed class CandidateTileFile
    {
        public CandidateTileFile(string filePath, string tileId, string? theme, int originalIndex)
        {
            FilePath = filePath;
            TileId = tileId;
            Theme = theme;
            OriginalIndex = originalIndex;
        }

        public string FilePath { get; }

        public string TileId { get; }

        public string? Theme { get; }

        public int OriginalIndex { get; }
    }

    private sealed class IndexedParseResult
    {
        public IndexedParseResult(PlateauCityModel? model, string? warning, string? unreadablePath)
        {
            Model = model;
            Warning = warning;
            UnreadablePath = unreadablePath;
        }

        public PlateauCityModel? Model { get; }

        public string? Warning { get; }

        /// <summary>The file's path when it was dropped because it could not be read.</summary>
        public string? UnreadablePath { get; }
    }
}

/// <summary>One tile, summarised from file and folder names only (no geometry parsed).</summary>
public sealed class PlateauTileFileSummary
{
    public PlateauTileFileSummary(string tileId, long fileSizeBytes, IReadOnlyList<string>? themes = null, bool hasUnthemedFiles = false)
    {
        TileId = tileId ?? throw new ArgumentNullException(nameof(tileId));
        FileSizeBytes = fileSizeBytes;
        Themes = themes ?? Array.Empty<string>();
        HasUnthemedFiles = hasUnthemedFiles;
    }

    public string TileId { get; }

    public long FileSizeBytes { get; }

    /// <summary>The PLATEAU themes (<c>bldg</c>, <c>tran</c>, <c>dem</c>, ...) its files name, in ordinal order.</summary>
    public IReadOnlyList<string> Themes { get; }

    /// <summary>True when a file's name and folder name no theme, so <see cref="Themes"/> may be incomplete.</summary>
    public bool HasUnthemedFiles { get; }
}
