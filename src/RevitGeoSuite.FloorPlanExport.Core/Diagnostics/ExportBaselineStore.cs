using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using RevitGeoSuite.FloorPlanExport.Core.Safety;
using Newtonsoft.Json;
using RevitGeoSuite.FloorPlanExport.Core.Utilities;

namespace RevitGeoSuite.FloorPlanExport.Core.Diagnostics;

public sealed class ExportBaselineStore
{
    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        Formatting = Formatting.Indented,
    };

    private readonly string _rootDirectory;
    private readonly string[] _legacyRootDirectories;

    public ExportBaselineStore(string? rootDirectory = null, string? legacyRootDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            _rootDirectory = FloorPlanExportAppDataPaths.CurrentBaselinesDirectory;
            _legacyRootDirectories = string.IsNullOrWhiteSpace(legacyRootDirectory)
                ? new[]
                {
                    FloorPlanExportAppDataPaths.LegacyRevitGeoSuiteBaselinesDirectory,
                    FloorPlanExportAppDataPaths.LegacyBaselinesDirectory,
                }
                : new[] { legacyRootDirectory!.Trim() };
        }
        else
        {
            _rootDirectory = rootDirectory!.Trim();
            _legacyRootDirectories = string.IsNullOrWhiteSpace(legacyRootDirectory)
                ? Array.Empty<string>()
                : new[] { legacyRootDirectory!.Trim() };
        }
    }

    public ExportBaselineLoadResult Load(string baselineKey)
    {
        string sanitized = SanitizeKey(baselineKey);
        string rootDirectory = ResolveLoadRootDirectory(sanitized);
        string diagnosticsPath = Path.Combine(rootDirectory, $"{sanitized}-diagnostics.json");
        string manifestPath = Path.Combine(rootDirectory, $"{sanitized}-manifest.json");
        string snapshotPath = Path.Combine(rootDirectory, $"{sanitized}-snapshot.json");
        LoadResult<ExportDiagnosticsReport> report = JsonFileLoadHelper.Load(
            diagnosticsPath,
            () => new ExportDiagnosticsReport(),
            json => JsonConvert.DeserializeObject<ExportDiagnosticsReport>(json),
            "Export baseline diagnostics");
        LoadResult<ExportPackageManifest> manifest = JsonFileLoadHelper.Load(
            manifestPath,
            () => new ExportPackageManifest(),
            json => JsonConvert.DeserializeObject<ExportPackageManifest>(json),
            "Export baseline manifest");
        LoadResult<ExportBaselineSnapshot> snapshot = JsonFileLoadHelper.Load(
            snapshotPath,
            () => new ExportBaselineSnapshot(),
            json => JsonConvert.DeserializeObject<ExportBaselineSnapshot>(json),
            "Export baseline snapshot");

        bool hasReport = File.Exists(diagnosticsPath) && report.Value.OutputFiles.Count > 0;
        bool hasManifest = File.Exists(manifestPath) && manifest.Value.Files.Count > 0;
        bool hasSnapshot = File.Exists(snapshotPath) && snapshot.Value.Views.Count > 0;
        return new ExportBaselineLoadResult
        {
            Report = hasReport ? report.Value : null,
            Manifest = hasManifest ? manifest.Value : null,
            Snapshot = hasSnapshot ? snapshot.Value : null,
            Warnings = report.Warnings.Concat(manifest.Warnings).Concat(snapshot.Warnings).ToList(),
        };
    }

    private string ResolveLoadRootDirectory(string sanitizedBaselineKey)
    {
        if (HasBaselineFiles(_rootDirectory, sanitizedBaselineKey))
        {
            return _rootDirectory;
        }

        foreach (string legacyDirectory in _legacyRootDirectories)
        {
            if (!string.IsNullOrWhiteSpace(legacyDirectory) &&
                HasBaselineFiles(legacyDirectory, sanitizedBaselineKey))
            {
                return legacyDirectory;
            }
        }

        return _rootDirectory;
    }

    private static bool HasBaselineFiles(string rootDirectory, string sanitizedBaselineKey)
    {
        return File.Exists(Path.Combine(rootDirectory, $"{sanitizedBaselineKey}-diagnostics.json")) ||
               File.Exists(Path.Combine(rootDirectory, $"{sanitizedBaselineKey}-manifest.json")) ||
               File.Exists(Path.Combine(rootDirectory, $"{sanitizedBaselineKey}-snapshot.json"));
    }

    public void Save(string baselineKey, ExportDiagnosticsReport report, ExportPackageManifest manifest, ExportBaselineSnapshot snapshot)
    {
        Save(baselineKey, report, manifest, snapshot, CancellationToken.None, null);
    }

    public void Save(
        string baselineKey,
        ExportDiagnosticsReport report,
        ExportPackageManifest manifest,
        ExportBaselineSnapshot snapshot,
        CancellationToken cancellationToken,
        Action? commit)
    {
        if (report == null)
        {
            throw new ArgumentNullException(nameof(report));
        }

        if (manifest == null)
        {
            throw new ArgumentNullException(nameof(manifest));
        }

        if (snapshot == null)
        {
            throw new ArgumentNullException(nameof(snapshot));
        }

        Directory.CreateDirectory(_rootDirectory);
        string sanitized = SanitizeKey(baselineKey);
        string diagnosticsPath = Path.Combine(_rootDirectory, $"{sanitized}-diagnostics.json");
        string manifestPath = Path.Combine(_rootDirectory, $"{sanitized}-manifest.json");
        string snapshotPath = Path.Combine(_rootDirectory, $"{sanitized}-snapshot.json");
        // Keep backups until all three files are installed and the host has
        // stopped accepting cancellation for this job.
        using var diagnostics = new StandaloneSidecarTransaction(diagnosticsPath);
        using var package = new StandaloneSidecarTransaction(manifestPath);
        using var baseline = new StandaloneSidecarTransaction(snapshotPath);
        try
        {
            SaveFile(diagnostics, report);
            SaveFile(package, manifest);
            SaveFile(baseline, snapshot);
            cancellationToken.ThrowIfCancellationRequested();
            commit?.Invoke();
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            foreach (var file in new[] { baseline, package, diagnostics })
            {
                try
                {
                    file.Rollback();
                }
                catch (Exception rollbackError)
                {
                    errors.Add(rollbackError);
                }
            }

            if (errors.Count > 1)
            {
                throw new AggregateException("The previous export baseline could not be fully restored.", errors);
            }

            throw;
        }

        diagnostics.Complete();
        package.Complete();
        baseline.Complete();

        void SaveFile(StandaloneSidecarTransaction file, object data)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string json = JsonConvert.SerializeObject(data, JsonSettings);
            cancellationToken.ThrowIfCancellationRequested();
            file.Apply(json);
        }
    }

    private static string SanitizeKey(string baselineKey)
    {
        if (string.IsNullOrWhiteSpace(baselineKey))
        {
            return "default";
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        string value = baselineKey.Trim();
        for (int i = 0; i < invalid.Length; i++)
        {
            value = value.Replace(invalid[i], '_');
        }

        return value;
    }
}
