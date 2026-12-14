using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.ShellImport;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>
/// Exception thrown when Kanizu Bootstrap Sync preflight validation or a safety guard rejects execution
/// before any Revit document mutation begins.
/// </summary>
public sealed class KanizuBootstrapPreflightException : InvalidOperationException
{
    public KanizuBootstrapPreflightException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code ?? string.Empty;
    }

    public string Code { get; }
}

/// <summary>
/// Validated, pre-parsed handover payload cache produced during fail-fast preflight before
/// <c>CreateNewProjectDocument</c>, shared-coordinate placement, DXF staging, or any Revit transaction.
/// </summary>
public sealed class KanizuBootstrapHandoverPreflightResult
{
    public StationShellDocument? ValidatedShellV1 { get; set; }

    public VerticalCirculationDocument? ValidatedVerticalV1 { get; set; }

    public string? ShellPath { get; set; }

    public string? VerticalPath { get; set; }
}

/// <summary>
/// Pure-C# fail-fast preflight validator for declared Kanizu bootstrap handovers (P0-2 foundation)
/// and strict apply-result verification (rejecting failed elements and unrequested skips).
/// </summary>
public static class KanizuBootstrapHandoverPreflight
{
    public const string ExpectedShellSchema = "kanizu.station-shell";
    public const string ExpectedVerticalSchema = "kanizu.vertical-circulation";

    private static readonly JsonLoadSettings StrictJsonLoadSettings = new()
    {
        DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
    };

    /// <summary>
    /// Validates all enabled, declared handovers before any Revit document creation, DXF write, or transaction.
    /// <list type="bullet">
    ///   <item>Disabled handovers (<c>IncludeShellImport == false</c> / <c>IncludeVerticalImport == false</c>) are explicitly skipped.</item>
    ///   <item>Omitted optional handover paths (<c>null</c> / absent in manifest) mean no handover.</item>
    ///   <item>Any declared, enabled handover path that is blank, missing, unreadable, malformed, contains duplicate JSON properties, has the wrong schema, or has an unsupported version (e.g. v2 before v2 readers are wired) fails fast.</item>
    /// </list>
    /// </summary>
    public static KanizuBootstrapHandoverPreflightResult Validate(
        LoadedKanizuBootstrap loaded,
        KanizuBootstrapSyncOptions options)
    {
        if (loaded is null)
        {
            throw new ArgumentNullException(nameof(loaded));
        }

        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }

        KanizuBootstrapHandoverPreflightResult result = new();

        if (options.IncludeShellImport && loaded.Paths.StationShell is not null)
        {
            result.ValidatedShellV1 = ValidateShellHandover(loaded.Paths.StationShell);
            result.ShellPath = loaded.Paths.StationShell.FullPath;
        }

        if (options.IncludeVerticalImport && loaded.Paths.VerticalCirculation is not null)
        {
            result.ValidatedVerticalV1 = ValidateVerticalHandover(loaded.Paths.VerticalCirculation);
            result.VerticalPath = loaded.Paths.VerticalCirculation.FullPath;
        }

        return result;
    }

    /// <summary>
    /// Validates an individual handover apply response against the P0-2 fail-fast contract:
    /// rejects <paramref name="failedCount"/> &gt; 0, any item with <c>Status == "Failed"</c>, and
    /// any item with <c>Status == "Skipped"</c> whose <c>Action</c> is not <c>"SkipExisting"</c>.
    /// </summary>
    public static void ValidateApplyOutcome(
        string handoverKind,
        int failedCount,
        IEnumerable<(string Id, string Kind, string Action, string Status, string Message)>? items)
    {
        List<string> errors = new();

        if (failedCount > 0)
        {
            errors.Add($"reported {failedCount} failed element(s)");
        }

        if (items is not null)
        {
            foreach ((string id, string kind, string action, string status, string msg) in items)
            {
                if (string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"{kind} '{id}' failed: {msg}");
                }
                else if (string.Equals(status, "Skipped", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(action, "SkipExisting", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"{kind} '{id}' was unexpectedly skipped (action='{action}', detail='{msg}')");
                }
            }
        }

        if (errors.Count > 0)
        {
            string summary = string.Join("; ", errors.Take(5));
            if (errors.Count > 5)
            {
                summary += $" (+{errors.Count - 5} more)";
            }

            throw new KanizuBootstrapPreflightException(
                "BS-HO-APPLY",
                $"Handover '{handoverKind}' apply failed strict verification: {summary}.");
        }
    }

    private static StationShellDocument ValidateShellHandover(ResolvedBootstrapFile file)
    {
        (string json, JObject root) = ReadAndParseStrictJson(file, "handover.stationShellPath", ExpectedShellSchema);
        int version = ValidateEnvelopeHeader(root, file.FullPath, ExpectedShellSchema, supportedVersion: StationShellDocument.SupportedSchemaVersion);
        if (version != StationShellDocument.SupportedSchemaVersion)
        {
            throw CreateUnsupportedVersionException(file.FullPath, ExpectedShellSchema, version, StationShellDocument.SupportedSchemaVersion);
        }

        try
        {
            return StationShellParser.ParseJson(json, file.FullPath);
        }
        catch (Exception ex) when (ex is InvalidDataException || ex is JsonException || ex is ArgumentException)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-SHELL-INVALID",
                $"Declared station shell handover '{file.FullPath}' failed validation: {ex.Message}",
                ex);
        }
    }

    private static VerticalCirculationDocument ValidateVerticalHandover(ResolvedBootstrapFile file)
    {
        (string json, JObject root) = ReadAndParseStrictJson(file, "handover.verticalCirculationPath", ExpectedVerticalSchema);
        int version = ValidateEnvelopeHeader(root, file.FullPath, ExpectedVerticalSchema, supportedVersion: VerticalCirculationDocument.SupportedSchemaVersion);
        if (version != VerticalCirculationDocument.SupportedSchemaVersion)
        {
            throw CreateUnsupportedVersionException(file.FullPath, ExpectedVerticalSchema, version, VerticalCirculationDocument.SupportedSchemaVersion);
        }

        try
        {
            return VerticalCirculationParser.ParseJson(json, file.FullPath);
        }
        catch (Exception ex) when (ex is InvalidDataException || ex is JsonException || ex is ArgumentException)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-VERTICAL-INVALID",
                $"Declared vertical circulation handover '{file.FullPath}' failed validation: {ex.Message}",
                ex);
        }
    }

    private static (string Json, JObject Root) ReadAndParseStrictJson(
        ResolvedBootstrapFile file,
        string fieldName,
        string expectedSchema)
    {
        if (file.IsBlank || string.IsNullOrWhiteSpace(file.FullPath))
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-BLANK",
                $"Declared enabled handover '{fieldName}' ({expectedSchema}) has a blank path.");
        }

        if (!file.Exists || !File.Exists(file.FullPath))
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-MISSING",
                $"Declared enabled handover '{fieldName}' ('{file.RelativePath}') was not found at '{file.FullPath}'.");
        }

        string json;
        try
        {
            json = File.ReadAllText(file.FullPath, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-UNREADABLE",
                $"Declared enabled handover '{fieldName}' at '{file.FullPath}' could not be read: {ex.Message}",
                ex);
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-EMPTY",
                $"Declared enabled handover '{fieldName}' at '{file.FullPath}' is empty.");
        }

        try
        {
            JObject root = JObject.Parse(json, StrictJsonLoadSettings);
            return (json, root);
        }
        catch (JsonException ex)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-JSON",
                $"Declared enabled handover '{fieldName}' at '{file.FullPath}' contains invalid JSON or duplicate properties: {ex.Message}",
                ex);
        }
    }

    private static int ValidateEnvelopeHeader(JObject root, string path, string expectedSchema, int supportedVersion)
    {
        JToken? schemaToken = root["schema"];
        if (schemaToken is null || schemaToken.Type != JTokenType.String || string.IsNullOrWhiteSpace(schemaToken.Value<string>()))
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-SCHEMA",
                $"Handover '{path}' is missing required string field 'schema' (expected '{expectedSchema}').");
        }

        string actualSchema = schemaToken.Value<string>()!.Trim();
        if (!string.Equals(actualSchema, expectedSchema, StringComparison.Ordinal))
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-SCHEMA",
                $"Handover '{path}' has unexpected schema '{actualSchema}' (expected '{expectedSchema}').");
        }

        JToken? versionToken = root["schema_version"];
        if (versionToken is null || versionToken.Type != JTokenType.Integer)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-VERSION",
                $"Handover '{path}' is missing integer field 'schema_version' (supported: {supportedVersion}).");
        }

        int version = versionToken.Value<int>();
        if (version != supportedVersion)
        {
            throw CreateUnsupportedVersionException(path, expectedSchema, version, supportedVersion);
        }

        return version;
    }

    private static KanizuBootstrapPreflightException CreateUnsupportedVersionException(
        string path,
        string expectedSchema,
        int actualVersion,
        int supportedVersion)
    {
        string detail = actualVersion == 2
            ? $"Handover '{path}' ({expectedSchema}) uses projected schema_version 2, which is not yet supported by this build (supported: {supportedVersion}). Disable the handover option or upgrade to the v2 reader build."
            : $"Handover '{path}' ({expectedSchema}) has unsupported schema_version {actualVersion} (supported: {supportedVersion}).";
        return new KanizuBootstrapPreflightException("BS-HO-VERSION", detail);
    }
}
