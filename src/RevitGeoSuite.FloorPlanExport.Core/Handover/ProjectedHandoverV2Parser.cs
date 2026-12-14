using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NetTopologySuite.Geometries;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.Verticals.Handover;

namespace RevitGeoSuite.FloorPlanExport.Core.Handover;

/// <summary>
/// Strict parser, schema/semantic validator, and canonical hash verifier for projected Handover v2
/// documents (<c>kanizu.station-shell</c> and <c>kanizu.vertical-circulation</c>, <c>schema_version: 2</c>).
/// Reuses <see cref="CanonicalFacetHasher"/> as the single canonical hashing implementation.
/// </summary>
public static class ProjectedHandoverV2Parser
{
    private const double FrameConstantTolerance = 1e-12d;
    private const double MinDistinctVertexDistanceMeters = 1e-6d;
    private const double MinSegmentLengthMeters = ProjectedHandoverV2Contract.MinPlanSegmentLengthMeters;
    private const double MinRingAreaSquareMeters = 1e-6d;

    private static readonly JsonLoadSettings StrictLoadSettings = new()
    {
        DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
        CommentHandling = CommentHandling.Ignore,
    };

    private static readonly HashSet<string> ShellKindSet = new(ProjectedHandoverV2Contract.ShellScopeKinds, StringComparer.Ordinal);
    private static readonly HashSet<string> VerticalKindSet = new(ProjectedHandoverV2Contract.VerticalScopeKinds, StringComparer.Ordinal);
    private static readonly HashSet<string> ShellSuppressedKindSet = new(ProjectedHandoverV2Contract.ShellSuppressedKinds, StringComparer.Ordinal);
    private static readonly HashSet<string> ValidWallClassSet = new(ProjectedHandoverV2Contract.ValidWallClasses, StringComparer.Ordinal);
    private static readonly HashSet<string> ValidDoorKindSet = new(ProjectedHandoverV2Contract.ValidDoorKinds, StringComparer.Ordinal);
    private static readonly HashSet<string> ValidDirectionSet = new(ProjectedHandoverV2Contract.ValidFlightDirections, StringComparer.Ordinal);
    private static readonly HashSet<string> ValidVoidReasonSet = new(ProjectedHandoverV2Contract.ValidVoidReasons, StringComparer.Ordinal);
    private static readonly HashSet<string> ValidEscalatorFamilySet = new(ProjectedHandoverV2Contract.ValidEscalatorFamilies, StringComparer.Ordinal);
    private static readonly GeometryFactory RingFactory = new();
    private static readonly HashSet<string> AllowedFacetNames = new(new[] { "geometry", "type", "attrs", "rails" }, StringComparer.Ordinal);

    /// <summary>
    /// Parses a JSON string strictly (rejecting duplicate JSON keys at any depth, trailing tokens,
    /// and non-finite numbers) and returns the root <see cref="JObject"/>.
    /// </summary>
    public static JObject ParseStrictJsonObject(string json, string? sourcePath = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-JSON-EMPTY",
                $"Handover JSON '{DescribePath(sourcePath)}' is empty.");
        }

        try
        {
            using StringReader sr = new(json);
            using JsonTextReader reader = new(sr)
            {
                DateParseHandling = DateParseHandling.None,
                FloatParseHandling = FloatParseHandling.Double,
            };

            if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-JSON-ROOT",
                    $"Handover '{DescribePath(sourcePath)}' root JSON value must be an object.");
            }

            JObject root = JObject.Load(reader, StrictLoadSettings);
            while (reader.Read())
            {
                if (reader.TokenType != JsonToken.Comment)
                {
                    throw new ProjectedHandoverV2ValidationException(
                        "V2-JSON-TRAILING",
                        $"Handover '{DescribePath(sourcePath)}' contains unexpected trailing JSON content.");
                }
            }

            VerifyAllNumbersFinite(root, "$", sourcePath);
            return root;
        }
        catch (ProjectedHandoverV2ValidationException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-JSON-INVALID",
                $"Handover '{DescribePath(sourcePath)}' contains invalid JSON or duplicate properties: {ex.Message}",
                ex);
        }
    }

    /// <summary>
    /// Inspects a handover JSON envelope strictly and returns its exact <c>schema</c> string and integer
    /// <c>schema_version</c> for versioned dispatch.
    /// </summary>
    public static (string Schema, int SchemaVersion, JObject Root) InspectEnvelope(string json, string? sourcePath = null)
    {
        JObject root = ParseStrictJsonObject(json, sourcePath);
        string schema = RequireNonEmptyString(root, "schema", "V2-SCHEMA", sourcePath);
        int version = RequireExactInt32(root, "schema_version", "V2-VERSION", sourcePath);
        return (schema, version, root);
    }

    /// <summary>Loads and strictly validates a projected Handover v2 JSON file from disk.</summary>
    public static ProjectedHandoverV2Document Load(string path, string? expectedSchema = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Handover file path is required.", nameof(path));
        }

        string fullPath = Path.GetFullPath(path.Trim());
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Handover v2 file not found at '{fullPath}'.", fullPath);
        }

        string json = File.ReadAllText(fullPath, Encoding.UTF8);
        return ParseJson(json, expectedSchema, fullPath);
    }

    /// <summary>
    /// Parses and strictly validates a projected Handover v2 JSON string (either
    /// <c>kanizu.station-shell</c> or <c>kanizu.vertical-circulation</c>, <c>schema_version: 2</c>).
    /// </summary>
    public static ProjectedHandoverV2Document ParseJson(
        string json,
        string? expectedSchema = null,
        string? sourcePath = null)
    {
        JObject root = ParseStrictJsonObject(json, sourcePath);
        return ParseObject(root, expectedSchema, sourcePath);
    }

    /// <summary>Parses and strictly validates a pre-parsed strict <see cref="JObject"/> as a projected Handover v2 document.</summary>
    public static ProjectedHandoverV2Document ParseObject(
        JObject root,
        string? expectedSchema = null,
        string? sourcePath = null)
    {
        if (root is null)
        {
            throw new ArgumentNullException(nameof(root));
        }

        VerifyAllNumbersFinite(root, "$", sourcePath);

        string schema = RequireNonEmptyString(root, "schema", "V2-SCHEMA", sourcePath);
        if (!string.Equals(schema, ProjectedHandoverV2Contract.StationShellSchema, StringComparison.Ordinal)
            && !string.Equals(schema, ProjectedHandoverV2Contract.VerticalCirculationSchema, StringComparison.Ordinal))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-SCHEMA",
                $"Handover '{DescribePath(sourcePath)}' has unsupported schema '{schema}'. Expected '{ProjectedHandoverV2Contract.StationShellSchema}' or '{ProjectedHandoverV2Contract.VerticalCirculationSchema}'.");
        }

        if (!string.IsNullOrWhiteSpace(expectedSchema)
            && !string.Equals(schema, expectedSchema!.Trim(), StringComparison.Ordinal))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-SCHEMA",
                $"Handover '{DescribePath(sourcePath)}' has unexpected schema '{schema}' (expected '{expectedSchema}').");
        }

        int schemaVersion = RequireExactInt32(root, "schema_version", "V2-VERSION", sourcePath);
        if (schemaVersion != ProjectedHandoverV2Contract.SupportedSchemaVersion)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-VERSION",
                $"Handover '{DescribePath(sourcePath)}' ({schema}) has schema_version {schemaVersion}; projected v2 reader requires integer schema_version {ProjectedHandoverV2Contract.SupportedSchemaVersion}.");
        }

        // Optional `source` field (Rust documents omit it; do NOT require it).
        string? source = ReadOptionalString(root, "source", "V2-SOURCE", sourcePath);

        string stationName = RequireNonEmptyString(root, "station_name", "V2-STATION-NAME", sourcePath);
        string model = RequireStringAllowEmpty(root, "model", "V2-MODEL", sourcePath);
        string handoverId = RequireNonEmptyString(root, "handover_id", "V2-HANDOVER-ID", sourcePath);
        if (!CanonicalFacetHasher.IsValidHandoverId(handoverId))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-HANDOVER-ID",
                $"Handover '{DescribePath(sourcePath)}' has invalid handover_id '{handoverId}' (must match ^h:[0-9a-f]{{16}}$).");
        }

        string? parentHandoverId = ReadOptionalString(root, "parent_handover_id", "V2-PARENT-HANDOVER-ID", sourcePath);
        if (parentHandoverId is not null && !CanonicalFacetHasher.IsValidHandoverId(parentHandoverId))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-PARENT-HANDOVER-ID",
                $"Handover '{DescribePath(sourcePath)}' has invalid parent_handover_id '{parentHandoverId}' (must be null or match ^h:[0-9a-f]{{16}}$).");
        }

        ulong seq = RequireUInt64(root, "seq", "V2-SEQ", sourcePath);

        HashSet<string> allowedKindsForSchema = string.Equals(schema, ProjectedHandoverV2Contract.StationShellSchema, StringComparison.Ordinal)
            ? ShellKindSet
            : VerticalKindSet;

        ProjectedHandoverScope scope = ParseScope(root, allowedKindsForSchema, sourcePath);
        HashSet<string> declaredScopeKinds = new(scope.Kinds, StringComparer.Ordinal);

        ProjectedHandoverFrame frame = ParseFrame(root, sourcePath);
        IReadOnlyList<string> suppressed = ParseSuppressed(
            root,
            allowedKindsForSchema == ShellKindSet ? ShellSuppressedKindSet : VerticalKindSet,
            sourcePath);

        JArray elementsArray = RequireArray(root, "elements", "V2-ELEMENTS", sourcePath);
        List<ProjectedHandoverElement> elements = new(elementsArray.Count);
        HashSet<string> seenSyncKeys = new(StringComparer.Ordinal);
        List<CanonicalFacetHasher.HandoverIdElement> idElements = new(elementsArray.Count);

        for (int i = 0; i < elementsArray.Count; i++)
        {
            if (elementsArray[i] is not JObject elObj)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-ELEMENT-TYPE",
                    $"Handover '{DescribePath(sourcePath)}' elements[{i}] must be a JSON object.");
            }

            ProjectedHandoverElement element = ParseElement(
                elObj,
                i,
                schema,
                allowedKindsForSchema,
                declaredScopeKinds,
                seenSyncKeys,
                sourcePath);
            elements.Add(element);
            idElements.Add(new CanonicalFacetHasher.HandoverIdElement(element.Kind, element.SyncKey, element.Sync.Hashes));
        }

        // A key cannot be both delivered and suppressed: that contradiction would let suppression drive a
        // delete-and-recreate of the very element it claims to retire.
        foreach (string suppressedKey in suppressed)
        {
            if (seenSyncKeys.Contains(suppressedKey))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-SUPPRESSED-CONFLICT",
                    $"Handover '{DescribePath(sourcePath)}' lists sync.key '{suppressedKey}' in both suppressed and elements.");
            }
        }

        // Verify deterministic document-level handover_id using the single shared CanonicalFacetHasher.
        string recomputedHandoverId = CanonicalFacetHasher.ComputeHandoverId(
            schema,
            model,
            seq,
            frame.Epsg,
            idElements,
            suppressed);
        if (!string.Equals(handoverId, recomputedHandoverId, StringComparison.Ordinal))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-HANDOVER-ID-MISMATCH",
                $"Handover '{DescribePath(sourcePath)}' handover_id '{handoverId}' does not match recomputed digest '{recomputedHandoverId}'.");
        }

        ProjectedHandoverV2Document document = new(
            schema,
            schemaVersion,
            source,
            stationName,
            model,
            handoverId,
            parentHandoverId,
            seq,
            scope,
            frame,
            suppressed,
            Array.AsReadOnly(elements.ToArray()),
            sourcePath);

        ValidateCrossElementIntegrity(document, sourcePath);
        return document;
    }

    private static ProjectedHandoverScope ParseScope(
        JObject root,
        HashSet<string> allowedKindsForSchema,
        string? sourcePath)
    {
        JObject scopeObj = RequireObject(root, "scope", "V2-SCOPE", sourcePath);
        bool complete = RequireBoolean(scopeObj, "complete", "V2-SCOPE", sourcePath);
        JArray kindsArr = RequireArray(scopeObj, "kinds", "V2-SCOPE", sourcePath);

        List<string> kinds = new(kindsArr.Count);
        HashSet<string> seen = new(StringComparer.Ordinal);
        for (int i = 0; i < kindsArr.Count; i++)
        {
            string kind = RequireNonEmptyStringToken(kindsArr[i], $"scope.kinds[{i}]", "V2-SCOPE", sourcePath);
            if (!allowedKindsForSchema.Contains(kind))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-SCOPE-KIND",
                    $"Handover '{DescribePath(sourcePath)}' scope.kinds[{i}] contains unsupported kind '{kind}' for this schema.");
            }

            if (!seen.Add(kind))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-SCOPE-KIND",
                    $"Handover '{DescribePath(sourcePath)}' scope.kinds contains duplicate kind '{kind}'.");
            }

            kinds.Add(kind);
        }

        return new ProjectedHandoverScope(complete, Array.AsReadOnly(kinds.ToArray()));
    }

    private static ProjectedHandoverFrame ParseFrame(JObject root, string? sourcePath)
    {
        JObject frameObj = RequireObject(root, "frame", "V2-FRAME", sourcePath);

        string kind = RequireNonEmptyString(frameObj, "kind", "V2-FRAME", sourcePath);
        if (!string.Equals(kind, ProjectedHandoverV2Contract.ExpectedFrameKind, StringComparison.Ordinal))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-FRAME-KIND",
                $"Handover '{DescribePath(sourcePath)}' frame.kind '{kind}' is invalid (expected '{ProjectedHandoverV2Contract.ExpectedFrameKind}').");
        }

        uint epsg = RequireUInt32(frameObj, "epsg", "V2-FRAME-EPSG", sourcePath);
        string? epsgError = null;
        if (epsg == 0
            || epsg > int.MaxValue
            || !KanizuBootstrapManifestLoader.TryResolveSupportedMetricProjectedCrs((int)epsg, out _, out epsgError))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-FRAME-EPSG",
                $"Handover '{DescribePath(sourcePath)}' frame.epsg EPSG:{epsg} is not a valid supported metric projected CRS: {epsgError ?? "unsupported EPSG"}");
        }

        double quantumM = RequireFiniteNumber(frameObj, "quantum_m", "V2-FRAME-QUANTUM", sourcePath);
        if (Math.Abs(quantumM - ProjectedHandoverV2Contract.ExpectedQuantumMeters) > FrameConstantTolerance)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-FRAME-QUANTUM",
                $"Handover '{DescribePath(sourcePath)}' frame.quantum_m ({quantumM.ToString(CultureInfo.InvariantCulture)}) must equal {ProjectedHandoverV2Contract.ExpectedQuantumMeters.ToString(CultureInfo.InvariantCulture)}.");
        }

        double eqTolM = RequireFiniteNumber(frameObj, "eq_tol_m", "V2-FRAME-EQ-TOL", sourcePath);
        if (Math.Abs(eqTolM - ProjectedHandoverV2Contract.ExpectedEqTolMeters) > FrameConstantTolerance)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-FRAME-EQ-TOL",
                $"Handover '{DescribePath(sourcePath)}' frame.eq_tol_m ({eqTolM.ToString(CultureInfo.InvariantCulture)}) must equal {ProjectedHandoverV2Contract.ExpectedEqTolMeters.ToString(CultureInfo.InvariantCulture)}.");
        }

        string heightBasis = RequireNonEmptyString(frameObj, "height_basis", "V2-FRAME-HEIGHT-BASIS", sourcePath);
        if (!string.Equals(heightBasis, ProjectedHandoverV2Contract.ExpectedHeightBasis, StringComparison.Ordinal))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-FRAME-HEIGHT-BASIS",
                $"Handover '{DescribePath(sourcePath)}' frame.height_basis '{heightBasis}' is invalid (expected '{ProjectedHandoverV2Contract.ExpectedHeightBasis}').");
        }

        ProjectedHandoverRevitFrame? revitFrame = null;
        if (frameObj.TryGetValue("revit_frame", StringComparison.Ordinal, out JToken? rfToken)
            && rfToken is not null
            && rfToken.Type != JTokenType.Null)
        {
            if (rfToken is not JObject rfObj)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-FRAME-REVIT",
                    $"Handover '{DescribePath(sourcePath)}' frame.revit_frame must be null or an object.");
            }

            uint rfEpsg = RequireUInt32(rfObj, "epsg", "V2-FRAME-REVIT", sourcePath);
            if (rfEpsg != epsg)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-FRAME-REVIT",
                    $"Handover '{DescribePath(sourcePath)}' frame.revit_frame.epsg ({rfEpsg}) does not match frame.epsg ({epsg}).");
            }

            double ewFt = RequireFiniteNumber(rfObj, "ew_ft", "V2-FRAME-REVIT", sourcePath);
            double nsFt = RequireFiniteNumber(rfObj, "ns_ft", "V2-FRAME-REVIT", sourcePath);
            double elevFt = RequireFiniteNumber(rfObj, "elev_ft", "V2-FRAME-REVIT", sourcePath);
            double angleRad = RequireFiniteNumber(rfObj, "angle_rad", "V2-FRAME-REVIT", sourcePath);
            string location = RequireStringAllowEmpty(rfObj, "location", "V2-FRAME-REVIT", sourcePath);
            revitFrame = new ProjectedHandoverRevitFrame(rfEpsg, ewFt, nsFt, elevFt, angleRad, location);
        }

        return new ProjectedHandoverFrame(kind, epsg, quantumM, eqTolM, heightBasis, revitFrame);
    }

    private static IReadOnlyList<string> ParseSuppressed(JObject root, HashSet<string> allowedKinds, string? sourcePath)
    {
        JArray arr = RequireArray(root, "suppressed", "V2-SUPPRESSED", sourcePath);
        List<string> suppressed = new(arr.Count);
        HashSet<string> seen = new(StringComparer.Ordinal);
        for (int i = 0; i < arr.Count; i++)
        {
            string key = RequireNonEmptyStringToken(arr[i], $"suppressed[{i}]", "V2-SUPPRESSED", sourcePath);
            RequireCanonicalToken(key, $"suppressed[{i}]", "V2-SUPPRESSED", sourcePath);
            RejectReservedSeparator(key, $"suppressed[{i}]", sourcePath);
            string? keyKind = ProjectedHandoverV2Contract.KeyKind(key);
            if (keyKind is null || !allowedKinds.Contains(keyKind))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-SUPPRESSED",
                    $"Handover '{DescribePath(sourcePath)}' suppressed key '{key}' must be '<kind>:<id>' with a kind this schema owns ({string.Join(", ", allowedKinds.OrderBy(k => k, StringComparer.Ordinal))}).");
            }

            if (!seen.Add(key))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-SUPPRESSED",
                    $"Handover '{DescribePath(sourcePath)}' suppressed contains duplicate key '{key}'.");
            }

            suppressed.Add(key);
        }

        return Array.AsReadOnly(suppressed.ToArray());
    }

    private static ProjectedHandoverElement ParseElement(
        JObject elObj,
        int index,
        string schema,
        HashSet<string> allowedKindsForSchema,
        HashSet<string> declaredScopeKinds,
        HashSet<string> seenSyncKeys,
        string? sourcePath)
    {
        string ctx = $"elements[{index}]";
        string id = RequireNonEmptyString(elObj, "id", "V2-ELEMENT-ID", sourcePath, ctx);
        RejectReservedSeparator(id, $"{ctx}.id", sourcePath);

        string kind = RequireNonEmptyString(elObj, "kind", "V2-ELEMENT-KIND", sourcePath, ctx);
        if (!allowedKindsForSchema.Contains(kind))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-ELEMENT-KIND",
                $"Handover '{DescribePath(sourcePath)}' {ctx} ('{id}') has kind '{kind}', which is not valid for schema '{schema}'.");
        }

        if (!declaredScopeKinds.Contains(kind))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-SCOPE-KIND",
                $"Handover '{DescribePath(sourcePath)}' {ctx} ('{id}') has kind '{kind}', which is not declared in scope.kinds.");
        }

        string level = RequireNonEmptyString(elObj, "level", "V2-ELEMENT-LEVEL", sourcePath, ctx);
        RequireCanonicalToken(level, $"{ctx}.level", "V2-ELEMENT-LEVEL", sourcePath);

        JObject syncObj = RequireObject(elObj, "sync", "V2-SYNC", sourcePath, ctx);
        ProjectedHandoverSync sync = ParseSync(syncObj, kind, id, seenSyncKeys, sourcePath, ctx);

        return kind switch
        {
            "level" => ParseLevelElement(id, level, sync, sourcePath, ctx),
            "wall" => ParseWallElement(id, level, sync, sourcePath, ctx),
            "slab" => ParseSlabElement(id, level, sync, sourcePath, ctx),
            "opening" => ParseOpeningElement(id, level, sync, sourcePath, ctx),
            "gate" => ParseGateElement(id, level, sync, sourcePath, ctx),
            "locker" => ParseLockerElement(id, level, sync, sourcePath, ctx),
            "track" => ParseTrackElement(id, level, sync, sourcePath, ctx),
            "tactile" => ParseTactileElement(id, level, sync, sourcePath, ctx),
            "assembly" => ParseAssemblyElement(id, level, sync, sourcePath, ctx),
            "escalator" => ParseEscalatorElement(id, level, sync, sourcePath, ctx),
            "shaft" => ParseShaftElement(id, level, sync, sourcePath, ctx),
            "void" => ParseVoidElement(id, level, sync, sourcePath, ctx),
            _ => throw new ProjectedHandoverV2ValidationException(
                "V2-ELEMENT-KIND",
                $"Handover '{DescribePath(sourcePath)}' {ctx} has unsupported kind '{kind}'."),
        };
    }

    private static ProjectedHandoverSync ParseSync(
        JObject syncObj,
        string kind,
        string diagnosticId,
        HashSet<string> seenSyncKeys,
        string? sourcePath,
        string ctx)
    {
        string key = RequireNonEmptyString(syncObj, "key", "V2-SYNC-KEY", sourcePath, $"{ctx}.sync");
        RequireCanonicalToken(key, $"{ctx}.sync.key", "V2-SYNC-KEY", sourcePath);
        RejectReservedSeparator(key, $"{ctx}.sync.key", sourcePath);

        // Rust keys are `<kind>:<id>` (SyncKey::new). A key minted for another kind names another element's
        // binding, so planning it would replace that element.
        if (!string.Equals(ProjectedHandoverV2Contract.KeyKind(key), kind, StringComparison.Ordinal))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-SYNC-KEY",
                $"Handover '{DescribePath(sourcePath)}' {kind} element '{diagnosticId}' has sync.key '{key}'; a {kind} key must be '{kind}:<id>'.");
        }

        if (!seenSyncKeys.Add(key))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-DUPLICATE-KEY",
                $"Handover '{DescribePath(sourcePath)}' contains duplicate sync.key '{key}' at {ctx} (id='{diagnosticId}').");
        }

        string steward = RequireNonEmptyString(syncObj, "steward", "V2-SYNC-STEWARD", sourcePath, $"{ctx}.sync");
        if (!string.Equals(steward, ProjectedHandoverV2Contract.StewardKanizu, StringComparison.Ordinal)
            && !string.Equals(steward, ProjectedHandoverV2Contract.StewardRevit, StringComparison.Ordinal))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-SYNC-STEWARD",
                $"Handover '{DescribePath(sourcePath)}' element '{key}' has invalid steward '{steward}' (expected 'kanizu' or 'revit').");
        }

        bool isLevel = string.Equals(kind, "level", StringComparison.Ordinal);
        bool revitStewarded = string.Equals(steward, ProjectedHandoverV2Contract.StewardRevit, StringComparison.Ordinal);
        if (isLevel != revitStewarded)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-SYNC-STEWARD",
                isLevel
                    ? $"Handover '{DescribePath(sourcePath)}' level element '{key}' must declare steward 'revit' (found '{steward}')."
                    : $"Handover '{DescribePath(sourcePath)}' {kind} element '{key}' must declare steward 'kanizu'; steward 'revit' is valid only for levels.");
        }

        string? adopts = ReadOptionalString(syncObj, "adopts", "V2-SYNC-ADOPTS", sourcePath, $"{ctx}.sync");
        if (adopts is not null && string.IsNullOrWhiteSpace(adopts))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-SYNC-ADOPTS",
                $"Handover '{DescribePath(sourcePath)}' element '{key}' has blank sync.adopts.");
        }

        if (adopts is not null)
        {
            if (!isLevel)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-SYNC-ADOPTS",
                    $"Handover '{DescribePath(sourcePath)}' {kind} element '{key}' declares sync.adopts; only levels adopt existing Revit elements.");
            }

            RequireCanonicalToken(adopts, $"{ctx}.sync.adopts", "V2-SYNC-ADOPTS", sourcePath);
        }

        Dictionary<string, string> seen = new(StringComparer.Ordinal);
        if (syncObj.TryGetValue("seen", StringComparison.Ordinal, out JToken? seenToken)
            && seenToken is not null
            && seenToken.Type != JTokenType.Null)
        {
            if (seenToken is not JObject seenObj)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-SYNC-SEEN",
                    $"Handover '{DescribePath(sourcePath)}' element '{key}' sync.seen must be an object.");
            }

            foreach (JProperty prop in seenObj.Properties())
            {
                if (!AllowedFacetNames.Contains(prop.Name))
                {
                    throw new ProjectedHandoverV2ValidationException(
                        "V2-SYNC-SEEN",
                        $"Handover '{DescribePath(sourcePath)}' element '{key}' sync.seen contains unsupported facet '{prop.Name}'.");
                }

                string h = RequireNonEmptyStringToken(prop.Value, $"{ctx}.sync.seen.{prop.Name}", "V2-SYNC-SEEN", sourcePath);
                if (!CanonicalFacetHasher.IsValidFacetHash(h))
                {
                    throw new ProjectedHandoverV2ValidationException(
                        "V2-SYNC-SEEN",
                        $"Handover '{DescribePath(sourcePath)}' element '{key}' sync.seen.{prop.Name}='{h}' is not a valid 16-hex facet hash.");
                }

                seen[prop.Name] = h;
            }
        }

        JObject facetsObj = RequireObject(syncObj, "facets", "V2-FACETS", sourcePath, $"{ctx}.sync");
        foreach (JProperty prop in facetsObj.Properties())
        {
            if (!AllowedFacetNames.Contains(prop.Name))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-FACETS",
                    $"Handover '{DescribePath(sourcePath)}' element '{key}' sync.facets contains unknown facet '{prop.Name}'.");
            }
        }

        JObject geometryFacet = RequireObject(facetsObj, "geometry", "V2-FACETS", sourcePath, $"{ctx}.sync.facets");
        JObject? typeFacet = ReadOptionalObject(facetsObj, "type", "V2-FACETS", sourcePath, $"{ctx}.sync.facets");
        JObject? attrsFacet = ReadOptionalObject(facetsObj, "attrs", "V2-FACETS", sourcePath, $"{ctx}.sync.facets");
        JObject? railsFacet = ReadOptionalObject(facetsObj, "rails", "V2-FACETS", sourcePath, $"{ctx}.sync.facets");

        JObject hashesObj = RequireObject(syncObj, "hashes", "V2-HASH", sourcePath, $"{ctx}.sync");
        Dictionary<string, string> hashes = new(StringComparer.Ordinal);
        foreach (JProperty prop in hashesObj.Properties())
        {
            if (!AllowedFacetNames.Contains(prop.Name))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-HASH",
                    $"Handover '{DescribePath(sourcePath)}' element '{key}' sync.hashes contains unknown facet '{prop.Name}'.");
            }

            string suppliedHash = RequireNonEmptyStringToken(prop.Value, $"{ctx}.sync.hashes.{prop.Name}", "V2-HASH", sourcePath);
            if (!CanonicalFacetHasher.IsValidFacetHash(suppliedHash))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-HASH",
                    $"Handover '{DescribePath(sourcePath)}' element '{key}' sync.hashes.{prop.Name}='{suppliedHash}' must be 16 lowercase hex characters.");
            }

            hashes[prop.Name] = suppliedHash;
        }

        // Require exact 1:1 facet <-> hash set and verify EVERY facet hash via CanonicalFacetHasher.
        Dictionary<string, JObject> presentFacets = new(StringComparer.Ordinal)
        {
            ["geometry"] = geometryFacet,
        };
        if (typeFacet is not null)
        {
            presentFacets["type"] = typeFacet;
        }

        if (attrsFacet is not null)
        {
            presentFacets["attrs"] = attrsFacet;
        }

        if (railsFacet is not null)
        {
            presentFacets["rails"] = railsFacet;
        }

        if (presentFacets.Count != hashes.Count)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-HASH-MISMATCH",
                $"Handover '{DescribePath(sourcePath)}' element '{key}' sync.hashes keys ({string.Join(",", hashes.Keys)}) do not match sync.facets keys ({string.Join(",", presentFacets.Keys)}).");
        }

        foreach (KeyValuePair<string, JObject> facetKvp in presentFacets)
        {
            if (!hashes.TryGetValue(facetKvp.Key, out string? suppliedHash))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-HASH-MISMATCH",
                    $"Handover '{DescribePath(sourcePath)}' element '{key}' is missing sync.hashes['{facetKvp.Key}'].");
            }

            string computedHash;
            try
            {
                computedHash = CanonicalFacetHasher.HashFacet(facetKvp.Value);
            }
            catch (Exception ex)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-HASH-CANON",
                    $"Handover '{DescribePath(sourcePath)}' element '{key}' facet '{facetKvp.Key}' failed canonical hashing: {ex.Message}",
                    ex);
            }

            if (!string.Equals(suppliedHash, computedHash, StringComparison.Ordinal))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-HASH-MISMATCH",
                    $"Handover '{DescribePath(sourcePath)}' element '{key}' facet '{facetKvp.Key}' hash mismatch: supplied '{suppliedHash}', expected '{computedHash}'.");
            }
        }

        return new ProjectedHandoverSync(
            key,
            steward,
            adopts,
            seen,
            geometryFacet,
            typeFacet,
            attrsFacet,
            railsFacet,
            hashes);
    }

    private static ProjectedLevelElement ParseLevelElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        string? sourcePath,
        string ctx)
    {
        RequireAbsentFacet(sync.TypeFacet, "type", sync.Key, "level", sourcePath);
        RequireAbsentFacet(sync.AttrsFacet, "attrs", sync.Key, "level", sourcePath);
        RequireAbsentFacet(sync.RailsFacet, "rails", sync.Key, "level", sourcePath);

        double elevationM = RequireFiniteNumber(sync.GeometryFacet, "elevation_m", "V2-LEVEL-GEOM", sourcePath, $"{ctx}.geometry");
        return new ProjectedLevelElement(id, level, sync, elevationM);
    }

    private static ProjectedWallElement ParseWallElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        string? sourcePath,
        string ctx)
    {
        RequirePresentFacet(sync.TypeFacet, "type", sync.Key, "wall", sourcePath);
        RequireAbsentFacet(sync.AttrsFacet, "attrs", sync.Key, "wall", sourcePath);
        RequireAbsentFacet(sync.RailsFacet, "rails", sync.Key, "wall", sourcePath);

        (ProjectedPoint3D p0, ProjectedPoint3D p1) = ParseP2(sync.GeometryFacet, "pts", sync.Key, "V2-WALL-GEOM", sourcePath, $"{ctx}.geometry");
        double heightM = RequirePositiveFiniteNumber(sync.GeometryFacet, "height_m", "V2-WALL-GEOM", sourcePath, $"{ctx}.geometry");
        double thicknessM = RequirePositiveFiniteNumber(sync.GeometryFacet, "thickness_m", "V2-WALL-GEOM", sourcePath, $"{ctx}.geometry");

        string wallClass = RequireNonEmptyString(sync.TypeFacet!, "wall_class", "V2-WALL-TYPE", sourcePath, $"{ctx}.type");
        if (!ValidWallClassSet.Contains(wallClass))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-ENUM",
                $"Handover '{DescribePath(sourcePath)}' wall '{sync.Key}' has invalid wall_class '{wallClass}' (expected one of: {string.Join(", ", ProjectedHandoverV2Contract.ValidWallClasses)}).");
        }

        string wallType = RequireNonEmptyString(sync.TypeFacet!, "wall_type", "V2-WALL-TYPE", sourcePath, $"{ctx}.type");
        return new ProjectedWallElement(id, level, sync, p0, p1, heightM, thicknessM, wallClass, wallType);
    }

    private static ProjectedSlabElement ParseSlabElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        string? sourcePath,
        string ctx)
    {
        RequirePresentFacet(sync.TypeFacet, "type", sync.Key, "slab", sourcePath);
        RequireAbsentFacet(sync.RailsFacet, "rails", sync.Key, "slab", sourcePath);

        IReadOnlyList<ProjectedPoint3D> ring = ParseRing(sync.GeometryFacet, "ring", sync.Key, "V2-SLAB-GEOM", sourcePath, $"{ctx}.geometry");
        double thicknessM = RequirePositiveFiniteNumber(sync.GeometryFacet, "thickness_m", "V2-SLAB-GEOM", sourcePath, $"{ctx}.geometry");
        string floorType = RequireNonEmptyString(sync.TypeFacet!, "floor_type", "V2-SLAB-TYPE", sourcePath, $"{ctx}.type");

        string? role = null;
        if (sync.AttrsFacet is not null)
        {
            role = ReadOptionalString(sync.AttrsFacet, "role", "V2-SLAB-ATTRS", sourcePath, $"{ctx}.attrs");
            if (role is not null && !string.Equals(role, "ramp", StringComparison.Ordinal))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-ENUM",
                    $"Handover '{DescribePath(sourcePath)}' slab '{sync.Key}' has unsupported attrs.role '{role}' (expected 'ramp').");
            }
        }

        return new ProjectedSlabElement(id, level, sync, ring, thicknessM, floorType, role);
    }

    private static ProjectedOpeningElement ParseOpeningElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        string? sourcePath,
        string ctx)
    {
        RequirePresentFacet(sync.TypeFacet, "type", sync.Key, "opening", sourcePath);
        RequirePresentFacet(sync.AttrsFacet, "attrs", sync.Key, "opening", sourcePath);
        RequireAbsentFacet(sync.RailsFacet, "rails", sync.Key, "opening", sourcePath);

        JArray ptsArr = RequireArray(sync.GeometryFacet, "pts", "V2-OPENING-GEOM", sourcePath, $"{ctx}.geometry");
        if (ptsArr.Count != 1)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-OPENING-GEOM",
                $"Handover '{DescribePath(sourcePath)}' opening '{sync.Key}' geometry.pts must contain exactly 1 point (found {ptsArr.Count}).");
        }

        ProjectedPoint3D pt = ParsePoint3D(ptsArr[0], $"{ctx}.geometry.pts[0]", "V2-OPENING-GEOM", sourcePath);
        if (pt.HeightAboveLevelMeters < 0.0d)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-OPENING-GEOM",
                $"Handover '{DescribePath(sourcePath)}' opening '{sync.Key}' sill height ({pt.HeightAboveLevelMeters.ToString(CultureInfo.InvariantCulture)} m) must be non-negative.");
        }

        double widthM = RequirePositiveFiniteNumber(sync.GeometryFacet, "width_m", "V2-OPENING-GEOM", sourcePath, $"{ctx}.geometry");
        double heightM = RequirePositiveFiniteNumber(sync.GeometryFacet, "height_m", "V2-OPENING-GEOM", sourcePath, $"{ctx}.geometry");

        string doorKind = RequireNonEmptyString(sync.TypeFacet!, "door_kind", "V2-OPENING-TYPE", sourcePath, $"{ctx}.type");
        if (!ValidDoorKindSet.Contains(doorKind))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-ENUM",
                $"Handover '{DescribePath(sourcePath)}' opening '{sync.Key}' has invalid door_kind '{doorKind}' (expected one of: {string.Join(", ", ProjectedHandoverV2Contract.ValidDoorKinds)}).");
        }

        string family = RequireNonEmptyString(sync.TypeFacet!, "family", "V2-OPENING-TYPE", sourcePath, $"{ctx}.type");
        string host = RequireStringAllowEmpty(sync.AttrsFacet!, "host", "V2-OPENING-ATTRS", sourcePath, $"{ctx}.attrs");
        bool? freestanding = ReadOptionalBoolean(sync.AttrsFacet!, "freestanding", "V2-OPENING-ATTRS", sourcePath, $"{ctx}.attrs");
        if (host.Length > 0)
        {
            RequireCanonicalToken(host, $"{ctx}.attrs.host", "V2-OPENING-HOST", sourcePath);
        }

        if (host.Length == 0)
        {
            if (freestanding != true)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-OPENING-HOST",
                    $"Handover '{DescribePath(sourcePath)}' opening '{sync.Key}' has empty attrs.host without freestanding:true.");
            }
        }
        else if (freestanding == true)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-OPENING-HOST",
                $"Handover '{DescribePath(sourcePath)}' opening '{sync.Key}' cannot declare both non-empty attrs.host '{host}' and freestanding:true.");
        }

        return new ProjectedOpeningElement(
            id,
            level,
            sync,
            pt,
            widthM,
            heightM,
            doorKind,
            family,
            host,
            freestanding == true);
    }

    private static ProjectedGateElement ParseGateElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        string? sourcePath,
        string ctx)
    {
        RequirePresentFacet(sync.TypeFacet, "type", sync.Key, "gate", sourcePath);
        RequirePresentFacet(sync.AttrsFacet, "attrs", sync.Key, "gate", sourcePath);
        RequireAbsentFacet(sync.RailsFacet, "rails", sync.Key, "gate", sourcePath);

        (ProjectedPoint3D p0, ProjectedPoint3D p1) = ParseP2(sync.GeometryFacet, "path", sync.Key, "V2-GATE-GEOM", sourcePath, $"{ctx}.geometry");
        double depthM = RequirePositiveFiniteNumber(sync.GeometryFacet, "depth_m", "V2-GATE-GEOM", sourcePath, $"{ctx}.geometry");
        double heightM = RequirePositiveFiniteNumber(sync.GeometryFacet, "height_m", "V2-GATE-GEOM", sourcePath, $"{ctx}.geometry");

        string family = RequireNonEmptyString(sync.TypeFacet!, "family", "V2-GATE-TYPE", sourcePath, $"{ctx}.type");
        RequireFixedString(family, ProjectedHandoverV2Contract.GateFamilyName, $"gate '{sync.Key}' type.family", sourcePath);
        uint lanes = RequireUInt32(sync.TypeFacet!, "lanes", "V2-GATE-TYPE", sourcePath, $"{ctx}.type");
        if (lanes < 1)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-GATE-TYPE",
                $"Handover '{DescribePath(sourcePath)}' gate '{sync.Key}' type.lanes must be >= 1.");
        }

        string icPads = RequireNonEmptyString(sync.AttrsFacet!, "ic_pads", "V2-GATE-ATTRS", sourcePath, $"{ctx}.attrs");
        RequireFixedString(icPads, ProjectedHandoverV2Contract.GateIcPads, $"gate '{sync.Key}' attrs.ic_pads", sourcePath);
        string paidSide = RequireStringAllowEmpty(sync.AttrsFacet!, "paid_side", "V2-GATE-ATTRS", sourcePath, $"{ctx}.attrs");
        bool symmetric = RequireBoolean(sync.AttrsFacet!, "symmetric", "V2-GATE-ATTRS", sourcePath, $"{ctx}.attrs");
        if (!symmetric)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-FIXED-VALUE",
                $"Handover '{DescribePath(sourcePath)}' gate '{sync.Key}' attrs.symmetric must be true.");
        }

        return new ProjectedGateElement(id, level, sync, p0, p1, depthM, heightM, family, lanes, icPads, paidSide, symmetric);
    }

    private static ProjectedLockerElement ParseLockerElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        string? sourcePath,
        string ctx)
    {
        RequirePresentFacet(sync.TypeFacet, "type", sync.Key, "locker", sourcePath);
        RequirePresentFacet(sync.AttrsFacet, "attrs", sync.Key, "locker", sourcePath);
        RequireAbsentFacet(sync.RailsFacet, "rails", sync.Key, "locker", sourcePath);

        (ProjectedPoint3D p0, ProjectedPoint3D p1) = ParseP2(sync.GeometryFacet, "path", sync.Key, "V2-LOCKER-GEOM", sourcePath, $"{ctx}.geometry");
        double depthM = RequirePositiveFiniteNumber(sync.GeometryFacet, "depth_m", "V2-LOCKER-GEOM", sourcePath, $"{ctx}.geometry");
        double heightM = RequirePositiveFiniteNumber(sync.GeometryFacet, "height_m", "V2-LOCKER-GEOM", sourcePath, $"{ctx}.geometry");

        string family = RequireNonEmptyString(sync.TypeFacet!, "family", "V2-LOCKER-TYPE", sourcePath, $"{ctx}.type");
        RequireFixedString(family, ProjectedHandoverV2Contract.LockerFamilyName, $"locker '{sync.Key}' type.family", sourcePath);
        uint cols = RequireUInt32(sync.TypeFacet!, "cols", "V2-LOCKER-TYPE", sourcePath, $"{ctx}.type");
        if (cols < 1)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-LOCKER-TYPE",
                $"Handover '{DescribePath(sourcePath)}' locker '{sync.Key}' type.cols must be >= 1.");
        }

        JArray seamsArr = RequireArray(sync.TypeFacet!, "tier_seams_mm", "V2-LOCKER-TYPE", sourcePath, $"{ctx}.type");
        List<uint> seams = new(seamsArr.Count);
        for (int i = 0; i < seamsArr.Count; i++)
        {
            seams.Add(RequireUInt32Token(seamsArr[i], $"{ctx}.type.tier_seams_mm[{i}]", "V2-LOCKER-TYPE", sourcePath));
        }

        string classifiedBy = RequireStringAllowEmpty(sync.AttrsFacet!, "classified_by", "V2-LOCKER-ATTRS", sourcePath, $"{ctx}.attrs");
        string source = RequireStringAllowEmpty(sync.AttrsFacet!, "source", "V2-LOCKER-ATTRS", sourcePath, $"{ctx}.attrs");

        return new ProjectedLockerElement(
            id,
            level,
            sync,
            p0,
            p1,
            depthM,
            heightM,
            family,
            cols,
            Array.AsReadOnly(seams.ToArray()),
            classifiedBy,
            source);
    }

    private static ProjectedTrackElement ParseTrackElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        string? sourcePath,
        string ctx)
    {
        RequirePresentFacet(sync.TypeFacet, "type", sync.Key, "track", sourcePath);
        RequireAbsentFacet(sync.AttrsFacet, "attrs", sync.Key, "track", sourcePath);
        RequireAbsentFacet(sync.RailsFacet, "rails", sync.Key, "track", sourcePath);

        JArray pathArr = RequireArray(sync.GeometryFacet, "path", "V2-TRACK-GEOM", sourcePath, $"{ctx}.geometry");
        if (pathArr.Count < 2)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-TRACK-GEOM",
                $"Handover '{DescribePath(sourcePath)}' track '{sync.Key}' geometry.path must contain at least 2 points.");
        }

        List<ProjectedPoint3D> pts = new(pathArr.Count);
        for (int i = 0; i < pathArr.Count; i++)
        {
            ProjectedPoint3D pt = ParsePoint3D(pathArr[i], $"{ctx}.geometry.path[{i}]", "V2-TRACK-GEOM", sourcePath);
            if (i > 0)
            {
                // Every segment becomes a rail extrusion; a short or vertical-only one could not be built.
                double segment2D = pts[i - 1].Distance2DTo(pt);
                if (segment2D < MinSegmentLengthMeters)
                {
                    throw new ProjectedHandoverV2ValidationException(
                        "V2-TRACK-GEOM",
                        $"Handover '{DescribePath(sourcePath)}' track '{sync.Key}' geometry.path segment {i - 1}->{i} has horizontal length {segment2D.ToString("F6", CultureInfo.InvariantCulture)} m, below the {MinSegmentLengthMeters.ToString(CultureInfo.InvariantCulture)} m minimum.");
                }
            }

            pts.Add(pt);
        }

        double gaugeM = RequirePositiveFiniteNumber(sync.GeometryFacet, "gauge_m", "V2-TRACK-GEOM", sourcePath, $"{ctx}.geometry");
        string family = RequireNonEmptyString(sync.TypeFacet!, "family", "V2-TRACK-TYPE", sourcePath, $"{ctx}.type");
        return new ProjectedTrackElement(id, level, sync, Array.AsReadOnly(pts.ToArray()), gaugeM, family);
    }

    private static ProjectedTactileElement ParseTactileElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        string? sourcePath,
        string ctx)
    {
        RequirePresentFacet(sync.TypeFacet, "type", sync.Key, "tactile", sourcePath);
        RequirePresentFacet(sync.AttrsFacet, "attrs", sync.Key, "tactile", sourcePath);
        RequireAbsentFacet(sync.RailsFacet, "rails", sync.Key, "tactile", sourcePath);

        (ProjectedPoint3D p0, ProjectedPoint3D p1) = ParseP2(sync.GeometryFacet, "path", sync.Key, "V2-TACTILE-GEOM", sourcePath, $"{ctx}.geometry");
        double widthM = RequirePositiveFiniteNumber(sync.GeometryFacet, "width_m", "V2-TACTILE-GEOM", sourcePath, $"{ctx}.geometry");
        string finish = RequireNonEmptyString(sync.TypeFacet!, "finish", "V2-TACTILE-TYPE", sourcePath, $"{ctx}.type");
        string faces = RequireStringAllowEmpty(sync.AttrsFacet!, "faces", "V2-TACTILE-ATTRS", sourcePath, $"{ctx}.attrs");
        if (faces.Length > 0)
        {
            RequireCanonicalToken(faces, $"{ctx}.attrs.faces", "V2-TACTILE-FACES", sourcePath);
        }

        return new ProjectedTactileElement(id, level, sync, p0, p1, widthM, finish, faces);
    }

    private static ProjectedAssemblyElement ParseAssemblyElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        string? sourcePath,
        string ctx)
    {
        RequirePresentFacet(sync.TypeFacet, "type", sync.Key, "assembly", sourcePath);
        RequirePresentFacet(sync.AttrsFacet, "attrs", sync.Key, "assembly", sourcePath);
        RequirePresentFacet(sync.RailsFacet, "rails", sync.Key, "assembly", sourcePath);

        JObject geomFlightsObj = RequireObject(sync.GeometryFacet, "flights", "V2-ASSEMBLY-GEOM", sourcePath, $"{ctx}.geometry");
        JObject geomLandingsObj = RequireObject(sync.GeometryFacet, "landings", "V2-ASSEMBLY-GEOM", sourcePath, $"{ctx}.geometry");
        string stairsType = RequireNonEmptyString(sync.TypeFacet!, "stairs_type", "V2-ASSEMBLY-TYPE", sourcePath, $"{ctx}.type");
        RequireFixedString(stairsType, ProjectedHandoverV2Contract.AssemblyStairsType, $"assembly '{sync.Key}' type.stairs_type", sourcePath);
        JObject attrsFlightsObj = RequireObject(sync.AttrsFacet!, "flights", "V2-ASSEMBLY-ATTRS", sourcePath, $"{ctx}.attrs");
        JObject attrsLandingsObj = RequireObject(sync.AttrsFacet!, "landings", "V2-ASSEMBLY-ATTRS", sourcePath, $"{ctx}.attrs");
        JObject railsObj = sync.RailsFacet!;

        if (!geomFlightsObj.Properties().Any())
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-ASSEMBLY-EMPTY",
                $"Handover '{DescribePath(sourcePath)}' assembly '{sync.Key}' must declare at least one flight.");
        }

        HashSet<string> geomFlightLabels = CollectChildLabels(geomFlightsObj, $"{ctx}.geometry.flights", sourcePath);
        HashSet<string> attrsFlightLabels = CollectChildLabels(attrsFlightsObj, $"{ctx}.attrs.flights", sourcePath);
        HashSet<string> railFlightLabels = CollectChildLabels(railsObj, $"{ctx}.rails", sourcePath);

        if (!geomFlightLabels.SetEquals(attrsFlightLabels) || !geomFlightLabels.SetEquals(railFlightLabels))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-ASSEMBLY-LABEL-MISMATCH",
                $"Handover '{DescribePath(sourcePath)}' assembly '{sync.Key}' flight label sets must match across geometry.flights ({FormatSet(geomFlightLabels)}), attrs.flights ({FormatSet(attrsFlightLabels)}), and rails ({FormatSet(railFlightLabels)}).");
        }

        HashSet<string> geomLandingLabels = CollectChildLabels(geomLandingsObj, $"{ctx}.geometry.landings", sourcePath);
        HashSet<string> attrsLandingLabels = CollectChildLabels(attrsLandingsObj, $"{ctx}.attrs.landings", sourcePath);
        if (!geomLandingLabels.SetEquals(attrsLandingLabels))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-ASSEMBLY-LABEL-MISMATCH",
                $"Handover '{DescribePath(sourcePath)}' assembly '{sync.Key}' landing label sets must match across geometry.landings ({FormatSet(geomLandingLabels)}) and attrs.landings ({FormatSet(attrsLandingLabels)}).");
        }

        Dictionary<string, ProjectedAssemblyLanding> landings = new(StringComparer.Ordinal);
        foreach (string label in geomLandingLabels.OrderBy(x => x, StringComparer.Ordinal))
        {
            JObject glObj = RequireObject(geomLandingsObj, label, "V2-ASSEMBLY-LANDING", sourcePath, $"{ctx}.geometry.landings");
            JObject alObj = RequireObject(attrsLandingsObj, label, "V2-ASSEMBLY-LANDING", sourcePath, $"{ctx}.attrs.landings");
            IReadOnlyList<ProjectedPoint3D> ring = ParseRing(
                glObj,
                "ring",
                $"{sync.Key}/{label}",
                "V2-ASSEMBLY-LANDING",
                sourcePath,
                $"{ctx}.geometry.landings.{label}");
            string branchFloor = RequireStringAllowEmpty(
                alObj,
                "branch_floor",
                "V2-ASSEMBLY-LANDING",
                sourcePath,
                $"{ctx}.attrs.landings.{label}");
            if (branchFloor.Length > 0)
            {
                RequireCanonicalToken(branchFloor, $"{ctx}.attrs.landings.{label}.branch_floor", "V2-ASSEMBLY-LANDING", sourcePath);
            }

            landings[label] = new ProjectedAssemblyLanding(label, ring, branchFloor);
        }

        Dictionary<string, ProjectedAssemblyFlight> flights = new(StringComparer.Ordinal);
        foreach (string label in geomFlightLabels.OrderBy(x => x, StringComparer.Ordinal))
        {
            JObject gfObj = RequireObject(geomFlightsObj, label, "V2-ASSEMBLY-FLIGHT", sourcePath, $"{ctx}.geometry.flights");
            JObject afObj = RequireObject(attrsFlightsObj, label, "V2-ASSEMBLY-FLIGHT", sourcePath, $"{ctx}.attrs.flights");
            JObject rObj = RequireObject(railsObj, label, "V2-ASSEMBLY-RAILS", sourcePath, $"{ctx}.rails");

            (ProjectedPoint3D p0, ProjectedPoint3D p1) = ParseP2(
                gfObj,
                "path",
                $"{sync.Key}/{label}",
                "V2-ASSEMBLY-FLIGHT",
                sourcePath,
                $"{ctx}.geometry.flights.{label}");
            double widthM = RequirePositiveFiniteNumber(gfObj, "width_m", "V2-ASSEMBLY-FLIGHT", sourcePath, $"{ctx}.geometry.flights.{label}");
            double treadM = RequirePositiveFiniteNumber(gfObj, "tread_m", "V2-ASSEMBLY-FLIGHT", sourcePath, $"{ctx}.geometry.flights.{label}");
            double riserM = RequirePositiveFiniteNumber(gfObj, "riser_m", "V2-ASSEMBLY-FLIGHT", sourcePath, $"{ctx}.geometry.flights.{label}");

            string fromRaw = RequireNonEmptyString(afObj, "from", "V2-ASSEMBLY-ENDPOINT", sourcePath, $"{ctx}.attrs.flights.{label}");
            string toRaw = RequireNonEmptyString(afObj, "to", "V2-ASSEMBLY-ENDPOINT", sourcePath, $"{ctx}.attrs.flights.{label}");
            AssemblyFlightEndpoint fromEp = ParseAndResolveAssemblyEndpoint(fromRaw, p0.HeightAboveLevelMeters, landings, sync.Key, label, "from", sourcePath);
            AssemblyFlightEndpoint toEp = ParseAndResolveAssemblyEndpoint(toRaw, p1.HeightAboveLevelMeters, landings, sync.Key, label, "to", sourcePath);

            bool leftOn = ParseRailState(rObj, "left", sync.Key, label, sourcePath);
            bool rightOn = ParseRailState(rObj, "right", sync.Key, label, sourcePath);
            if (rObj.Properties().Count() != 2)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-ASSEMBLY-RAILS",
                    $"Handover '{DescribePath(sourcePath)}' assembly '{sync.Key}' rails['{label}'] must contain only 'left' and 'right'.");
            }

            flights[label] = new ProjectedAssemblyFlight(
                label,
                p0,
                p1,
                widthM,
                treadM,
                riserM,
                fromEp,
                toEp,
                leftOn,
                rightOn);
        }

        return new ProjectedAssemblyElement(id, level, sync, stairsType, flights, landings);
    }

    private static AssemblyFlightEndpoint ParseAndResolveAssemblyEndpoint(
        string raw,
        double endpointHeightMeters,
        Dictionary<string, ProjectedAssemblyLanding> landings,
        string assemblyKey,
        string flightLabel,
        string fieldName,
        string? sourcePath)
    {
        if (raw.StartsWith("F:", StringComparison.Ordinal))
        {
            // Manifest ordinals are resolved in bootstrap preflight; here the token itself must be an exact integer.
            string ordText = raw.Substring(2);
            if (!IsExactIntegerText(ordText)
                || !int.TryParse(ordText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int ordinal))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-ASSEMBLY-ENDPOINT",
                    $"Handover '{DescribePath(sourcePath)}' assembly '{assemblyKey}' flight '{flightLabel}' {fieldName}='{raw}' has invalid floor ordinal.");
            }

            return new AssemblyFlightEndpoint(raw, AssemblyEndpointKind.FloorOrdinal, floorOrdinal: ordinal);
        }

        if (raw.StartsWith("L:", StringComparison.Ordinal))
        {
            string landingLabel = raw.Substring(2);
            if (landingLabel.Length == 0 || !landings.ContainsKey(landingLabel))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-ASSEMBLY-LANDING-REF",
                    $"Handover '{DescribePath(sourcePath)}' assembly '{assemblyKey}' flight '{flightLabel}' {fieldName}='{raw}' references unknown landing '{landingLabel}'.");
            }

            return new AssemblyFlightEndpoint(raw, AssemblyEndpointKind.LandingLabel, landingLabel: landingLabel);
        }

        if (raw.StartsWith("D:", StringComparison.Ordinal) && raw.EndsWith("m", StringComparison.Ordinal) && raw.Length > 3)
        {
            // Rust writes deck terminals as `D:{z_m:.2}m`: metres above the assembly base level, finite and positive.
            string heightText = raw.Substring(2, raw.Length - 3);
            if (!double.TryParse(heightText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double deckM)
                || !IsFinite(deckM)
                || deckM <= 0.0d)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-ASSEMBLY-ENDPOINT",
                    $"Handover '{DescribePath(sourcePath)}' assembly '{assemblyKey}' flight '{flightLabel}' {fieldName}='{raw}' must be a finite positive deck height.");
            }

            if (Math.Abs(deckM - endpointHeightMeters) > ProjectedHandoverV2Contract.DeckEndpointHeightToleranceMeters)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-ASSEMBLY-ENDPOINT",
                    $"Handover '{DescribePath(sourcePath)}' assembly '{assemblyKey}' flight '{flightLabel}' {fieldName}='{raw}' does not match the flight {fieldName} endpoint height {endpointHeightMeters.ToString("0.###", CultureInfo.InvariantCulture)} m.");
            }

            return new AssemblyFlightEndpoint(raw, AssemblyEndpointKind.DeltaHeightMeters, deltaHeightMeters: deckM);
        }

        throw new ProjectedHandoverV2ValidationException(
            "V2-ASSEMBLY-ENDPOINT",
            $"Handover '{DescribePath(sourcePath)}' assembly '{assemblyKey}' flight '{flightLabel}' {fieldName}='{raw}' must use F:<ordinal>, L:<landing-label>, or D:<height>m.");
    }

    private static bool ParseRailState(JObject railsObj, string side, string assemblyKey, string flightLabel, string? sourcePath)
    {
        string value = RequireNonEmptyString(railsObj, side, "V2-ASSEMBLY-RAILS", sourcePath, $"assembly '{assemblyKey}' rails['{flightLabel}']");
        if (string.Equals(value, "on", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(value, "off", StringComparison.Ordinal))
        {
            return false;
        }

        throw new ProjectedHandoverV2ValidationException(
            "V2-ENUM",
            $"Handover '{DescribePath(sourcePath)}' assembly '{assemblyKey}' rails['{flightLabel}'].{side}='{value}' must be 'on' or 'off'.");
    }

    private static ProjectedEscalatorElement ParseEscalatorElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        string? sourcePath,
        string ctx)
    {
        RequirePresentFacet(sync.TypeFacet, "type", sync.Key, "escalator", sourcePath);
        RequirePresentFacet(sync.AttrsFacet, "attrs", sync.Key, "escalator", sourcePath);
        RequireAbsentFacet(sync.RailsFacet, "rails", sync.Key, "escalator", sourcePath);

        (ProjectedPoint3D p0, ProjectedPoint3D p1) = ParseP2(sync.GeometryFacet, "path", sync.Key, "V2-ESCALATOR-GEOM", sourcePath, $"{ctx}.geometry");
        double widthM = RequirePositiveFiniteNumber(sync.GeometryFacet, "width_m", "V2-ESCALATOR-GEOM", sourcePath, $"{ctx}.geometry");

        string family = RequireNonEmptyString(sync.TypeFacet!, "family", "V2-ESCALATOR-TYPE", sourcePath, $"{ctx}.type");
        if (!ValidEscalatorFamilySet.Contains(family))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-ENUM",
                $"Handover '{DescribePath(sourcePath)}' escalator '{sync.Key}' has unsupported family '{family}' (expected one of: {string.Join(", ", ProjectedHandoverV2Contract.ValidEscalatorFamilies)}).");
        }

        string direction = RequireNonEmptyString(sync.AttrsFacet!, "direction", "V2-ESCALATOR-ATTRS", sourcePath, $"{ctx}.attrs");
        if (!ValidDirectionSet.Contains(direction))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-ENUM",
                $"Handover '{DescribePath(sourcePath)}' escalator '{sync.Key}' has invalid direction '{direction}' (expected one of: {string.Join(", ", ProjectedHandoverV2Contract.ValidFlightDirections)}).");
        }

        string upperLevel = RequireStringAllowEmpty(sync.AttrsFacet!, "upper_level", "V2-ESCALATOR-ATTRS", sourcePath, $"{ctx}.attrs");
        if (upperLevel.Length > 0)
        {
            RequireCanonicalToken(upperLevel, $"{ctx}.attrs.upper_level", "V2-ESCALATOR-ATTRS", sourcePath);
        }

        // Tolerate optional additive `attrs.upper_bridge_s_m` per P0-2 contract.
        double? upperBridgeSM = null;
        if (sync.AttrsFacet!.TryGetValue("upper_bridge_s_m", StringComparison.Ordinal, out JToken? bridgeToken)
            && bridgeToken is not null
            && bridgeToken.Type != JTokenType.Null)
        {
            double val = RequireFiniteNumberToken(bridgeToken, $"{ctx}.attrs.upper_bridge_s_m", "V2-ESCALATOR-ATTRS", sourcePath);
            if (val < 0.0d)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-ESCALATOR-ATTRS",
                    $"Handover '{DescribePath(sourcePath)}' escalator '{sync.Key}' attrs.upper_bridge_s_m ({val.ToString(CultureInfo.InvariantCulture)}) must be non-negative.");
            }

            upperBridgeSM = val;
        }

        return new ProjectedEscalatorElement(id, level, sync, p0, p1, widthM, family, direction, upperLevel, upperBridgeSM);
    }

    private static ProjectedShaftElement ParseShaftElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        string? sourcePath,
        string ctx)
    {
        RequirePresentFacet(sync.TypeFacet, "type", sync.Key, "shaft", sourcePath);
        RequirePresentFacet(sync.AttrsFacet, "attrs", sync.Key, "shaft", sourcePath);
        RequireAbsentFacet(sync.RailsFacet, "rails", sync.Key, "shaft", sourcePath);

        IReadOnlyList<ProjectedPoint3D> ring = ParseRing(sync.GeometryFacet, "ring", sync.Key, "V2-SHAFT-GEOM", sourcePath, $"{ctx}.geometry");
        double heightM = RequirePositiveFiniteNumber(sync.GeometryFacet, "height_m", "V2-SHAFT-GEOM", sourcePath, $"{ctx}.geometry");

        string enclosure = RequireNonEmptyString(sync.TypeFacet!, "enclosure", "V2-SHAFT-TYPE", sourcePath, $"{ctx}.type");
        RequireFixedString(enclosure, ProjectedHandoverV2Contract.ShaftEnclosure, $"shaft '{sync.Key}' type.enclosure", sourcePath);
        bool glass = RequireBoolean(sync.TypeFacet!, "glass", "V2-SHAFT-TYPE", sourcePath, $"{ctx}.type");
        if (glass != ProjectedHandoverV2Contract.ShaftGlass)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-FIXED-VALUE",
                $"Handover '{DescribePath(sourcePath)}' shaft '{sync.Key}' type.glass must be false.");
        }

        string door = RequireNonEmptyString(sync.TypeFacet!, "door", "V2-SHAFT-TYPE", sourcePath, $"{ctx}.type");
        RequireFixedString(door, ProjectedHandoverV2Contract.ShaftDoor, $"shaft '{sync.Key}' type.door", sourcePath);

        JArray stopsArr = RequireArray(sync.AttrsFacet!, "stops", "V2-SHAFT-ATTRS", sourcePath, $"{ctx}.attrs");
        if (stopsArr.Count < 2)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-SHAFT-ATTRS",
                $"Handover '{DescribePath(sourcePath)}' shaft '{sync.Key}' attrs.stops must declare at least 2 stops.");
        }

        List<string> stops = new(stopsArr.Count);
        for (int i = 0; i < stopsArr.Count; i++)
        {
            string stop = RequireNonEmptyStringToken(stopsArr[i], $"{ctx}.attrs.stops[{i}]", "V2-SHAFT-ATTRS", sourcePath);
            RequireCanonicalToken(stop, $"{ctx}.attrs.stops[{i}]", "V2-SHAFT-ATTRS", sourcePath);
            stops.Add(stop);
        }

        string doorFacing = RequireNonEmptyString(sync.AttrsFacet!, "door_facing", "V2-SHAFT-ATTRS", sourcePath, $"{ctx}.attrs");

        Dictionary<string, string> stopDoors = new(StringComparer.Ordinal);
        if (sync.AttrsFacet!.TryGetValue("stop_doors", StringComparison.Ordinal, out JToken? sdToken)
            && sdToken is not null
            && sdToken.Type != JTokenType.Null)
        {
            if (sdToken is not JObject sdObj)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-SHAFT-ATTRS",
                    $"Handover '{DescribePath(sourcePath)}' shaft '{sync.Key}' attrs.stop_doors must be an object.");
            }

            foreach (JProperty prop in sdObj.Properties())
            {
                if (string.IsNullOrWhiteSpace(prop.Name))
                {
                    throw new ProjectedHandoverV2ValidationException(
                        "V2-SHAFT-ATTRS",
                        $"Handover '{DescribePath(sourcePath)}' shaft '{sync.Key}' attrs.stop_doors contains an empty level key.");
                }

                RequireCanonicalToken(prop.Name, $"{ctx}.attrs.stop_doors['{prop.Name}']", "V2-SHAFT-ATTRS", sourcePath);
                string dir = RequireNonEmptyStringToken(prop.Value, $"{ctx}.attrs.stop_doors['{prop.Name}']", "V2-SHAFT-ATTRS", sourcePath);
                stopDoors[prop.Name] = dir;
            }
        }

        return new ProjectedShaftElement(
            id,
            level,
            sync,
            ring,
            heightM,
            enclosure,
            glass,
            door,
            Array.AsReadOnly(stops.ToArray()),
            doorFacing,
            stopDoors);
    }

    private static ProjectedVoidElement ParseVoidElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        string? sourcePath,
        string ctx)
    {
        RequireAbsentFacet(sync.TypeFacet, "type", sync.Key, "void", sourcePath);
        RequirePresentFacet(sync.AttrsFacet, "attrs", sync.Key, "void", sourcePath);
        RequireAbsentFacet(sync.RailsFacet, "rails", sync.Key, "void", sourcePath);

        IReadOnlyList<ProjectedPoint3D> ring = ParseRing(sync.GeometryFacet, "ring", sync.Key, "V2-VOID-GEOM", sourcePath, $"{ctx}.geometry");
        string reason = RequireNonEmptyString(sync.AttrsFacet!, "reason", "V2-VOID-ATTRS", sourcePath, $"{ctx}.attrs");
        if (!ValidVoidReasonSet.Contains(reason))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-ENUM",
                $"Handover '{DescribePath(sourcePath)}' void '{sync.Key}' has invalid attrs.reason '{reason}' (expected one of: {string.Join(", ", ProjectedHandoverV2Contract.ValidVoidReasons)}).");
        }

        return new ProjectedVoidElement(id, level, sync, ring, reason);
    }

    private static void ValidateCrossElementIntegrity(ProjectedHandoverV2Document doc, string? sourcePath)
    {
        if (doc.IsStationShell)
        {
            // Level resolution downstream matches labels case-insensitively, so labels must be unique that way too.
            HashSet<string> declaredLevels = new(StringComparer.OrdinalIgnoreCase);
            foreach (ProjectedLevelElement lvl in doc.Levels)
            {
                if (!declaredLevels.Add(lvl.Level))
                {
                    throw new ProjectedHandoverV2ValidationException(
                        "V2-LEVEL-DUPLICATE",
                        $"Handover '{DescribePath(sourcePath)}' declares duplicate level '{lvl.Level}'.");
                }
            }

            if (declaredLevels.Count > 0)
            {
                foreach (ProjectedHandoverElement el in doc.Elements)
                {
                    if (el is ProjectedLevelElement)
                    {
                        continue;
                    }

                    if (!declaredLevels.Contains(el.Level))
                    {
                        throw new ProjectedHandoverV2ValidationException(
                            "V2-LEVEL-REF",
                            $"Handover '{DescribePath(sourcePath)}' {el.Kind} '{el.SyncKey}' references undeclared level '{el.Level}'.");
                    }
                }
            }

            Dictionary<string, ProjectedWallElement> wallsByKey = new(StringComparer.Ordinal);
            foreach (ProjectedWallElement wall in doc.Walls)
            {
                wallsByKey[wall.SyncKey] = wall;
            }

            foreach (ProjectedOpeningElement opening in doc.Openings)
            {
                if (!opening.Freestanding)
                {
                    if (!wallsByKey.TryGetValue(opening.HostWallKey, out ProjectedWallElement? hostWall))
                    {
                        throw new ProjectedHandoverV2ValidationException(
                            "V2-OPENING-HOST",
                            $"Handover '{DescribePath(sourcePath)}' opening '{opening.SyncKey}' references missing host wall sync.key '{opening.HostWallKey}'.");
                    }

                    if (!string.Equals(opening.Level, hostWall.Level, StringComparison.Ordinal))
                    {
                        throw new ProjectedHandoverV2ValidationException(
                            "V2-OPENING-HOST",
                            $"Handover '{DescribePath(sourcePath)}' opening '{opening.SyncKey}' (level '{opening.Level}') references host wall '{hostWall.SyncKey}' on a different level ('{hostWall.Level}').");
                    }
                }
            }

            HashSet<string> trackKeys = new(StringComparer.Ordinal);
            foreach (ProjectedTrackElement track in doc.Tracks)
            {
                trackKeys.Add(track.SyncKey);
            }

            foreach (ProjectedTactileElement tactile in doc.Tactiles)
            {
                if (!string.IsNullOrWhiteSpace(tactile.FacesTrackKey)
                    && !trackKeys.Contains(tactile.FacesTrackKey))
                {
                    throw new ProjectedHandoverV2ValidationException(
                        "V2-TACTILE-FACES",
                        $"Handover '{DescribePath(sourcePath)}' tactile '{tactile.SyncKey}' attrs.faces references missing track sync.key '{tactile.FacesTrackKey}'.");
                }
            }
        }
    }

    private static (ProjectedPoint3D Start, ProjectedPoint3D End) ParseP2(
        JObject obj,
        string field,
        string ownerKey,
        string errorCode,
        string? sourcePath,
        string ctx)
    {
        JArray arr = RequireArray(obj, field, errorCode, sourcePath, ctx);
        if (arr.Count != 2)
        {
            throw new ProjectedHandoverV2ValidationException(
                errorCode,
                $"Handover '{DescribePath(sourcePath)}' '{ownerKey}' {ctx}.{field} must contain exactly 2 points (found {arr.Count}).");
        }

        ProjectedPoint3D p0 = ParsePoint3D(arr[0], $"{ctx}.{field}[0]", errorCode, sourcePath);
        ProjectedPoint3D p1 = ParsePoint3D(arr[1], $"{ctx}.{field}[1]", errorCode, sourcePath);
        // Every P2 (wall centerline, fixture path, flight, escalator) is built along its horizontal run,
        // so a vertical-only or sub-minimum segment is unbuildable, not merely degenerate.
        double dist2D = p0.Distance2DTo(p1);
        if (dist2D < MinSegmentLengthMeters)
        {
            throw new ProjectedHandoverV2ValidationException(
                errorCode,
                $"Handover '{DescribePath(sourcePath)}' '{ownerKey}' {ctx}.{field} has horizontal length {dist2D.ToString("F6", CultureInfo.InvariantCulture)} m, below the {MinSegmentLengthMeters.ToString(CultureInfo.InvariantCulture)} m minimum.");
        }

        return (p0, p1);
    }

    private static IReadOnlyList<ProjectedPoint3D> ParseRing(
        JObject obj,
        string field,
        string ownerKey,
        string errorCode,
        string? sourcePath,
        string ctx)
    {
        JArray arr = RequireArray(obj, field, errorCode, sourcePath, ctx);
        if (arr.Count < 3)
        {
            throw new ProjectedHandoverV2ValidationException(
                errorCode,
                $"Handover '{DescribePath(sourcePath)}' '{ownerKey}' {ctx}.{field} must contain at least 3 vertices (found {arr.Count}).");
        }

        List<ProjectedPoint3D> raw = new(arr.Count);
        for (int i = 0; i < arr.Count; i++)
        {
            raw.Add(ParsePoint3D(arr[i], $"{ctx}.{field}[{i}]", errorCode, sourcePath));
        }

        // Remove consecutive duplicate / closing vertex for distinctness & area check, while keeping original vertices.
        List<ProjectedPoint3D> distinct = new(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            ProjectedPoint3D pt = raw[i];
            if (distinct.Count == 0 || distinct[distinct.Count - 1].Distance2DTo(pt) > MinDistinctVertexDistanceMeters)
            {
                distinct.Add(pt);
            }
        }

        while (distinct.Count > 1 && distinct[0].Distance2DTo(distinct[distinct.Count - 1]) <= MinDistinctVertexDistanceMeters)
        {
            distinct.RemoveAt(distinct.Count - 1);
        }

        if (distinct.Count < 3)
        {
            throw new ProjectedHandoverV2ValidationException(
                errorCode,
                $"Handover '{DescribePath(sourcePath)}' '{ownerKey}' {ctx}.{field} must contain at least 3 distinct vertices (found {distinct.Count}).");
        }

        for (int i = 0; i < distinct.Count; i++)
        {
            double edge = distinct[i].Distance2DTo(distinct[(i + 1) % distinct.Count]);
            if (edge < MinSegmentLengthMeters)
            {
                throw new ProjectedHandoverV2ValidationException(
                    errorCode,
                    $"Handover '{DescribePath(sourcePath)}' '{ownerKey}' {ctx}.{field} edge {i} has length {edge.ToString("F6", CultureInfo.InvariantCulture)} m, below the {MinSegmentLengthMeters.ToString(CultureInfo.InvariantCulture)} m minimum.");
            }
        }

        Coordinate[] coords = new Coordinate[distinct.Count + 1];
        for (int i = 0; i < distinct.Count; i++)
        {
            coords[i] = new Coordinate(distinct[i].EastingMeters, distinct[i].NorthingMeters);
        }

        coords[distinct.Count] = coords[0].Copy();
        if (!RingFactory.CreateLinearRing(coords).IsSimple)
        {
            throw new ProjectedHandoverV2ValidationException(
                errorCode,
                $"Handover '{DescribePath(sourcePath)}' '{ownerKey}' {ctx}.{field} is self-intersecting.");
        }

        double signedArea2 = 0.0d;
        for (int i = 0; i < distinct.Count; i++)
        {
            ProjectedPoint3D a = distinct[i];
            ProjectedPoint3D b = distinct[(i + 1) % distinct.Count];
            signedArea2 += (a.EastingMeters * b.NorthingMeters) - (b.EastingMeters * a.NorthingMeters);
        }

        double area = Math.Abs(signedArea2) * 0.5d;
        if (!IsFinite(area) || area < MinRingAreaSquareMeters)
        {
            throw new ProjectedHandoverV2ValidationException(
                errorCode,
                $"Handover '{DescribePath(sourcePath)}' '{ownerKey}' {ctx}.{field} has degenerate polygon area ({area:F6} m^2).");
        }

        return Array.AsReadOnly(distinct.ToArray());
    }

    private static ProjectedPoint3D ParsePoint3D(JToken token, string fieldPath, string errorCode, string? sourcePath)
    {
        if (token is not JArray arr || arr.Count != 3)
        {
            throw new ProjectedHandoverV2ValidationException(
                errorCode,
                $"Handover '{DescribePath(sourcePath)}' {fieldPath} must be a 3-number coordinate array [E, N, h].");
        }

        double e = RequireFiniteNumberToken(arr[0], $"{fieldPath}[0]", errorCode, sourcePath);
        double n = RequireFiniteNumberToken(arr[1], $"{fieldPath}[1]", errorCode, sourcePath);
        double h = RequireFiniteNumberToken(arr[2], $"{fieldPath}[2]", errorCode, sourcePath);
        return new ProjectedPoint3D(e, n, h);
    }

    private static HashSet<string> CollectChildLabels(JObject mapObj, string fieldPath, string? sourcePath)
    {
        HashSet<string> labels = new(StringComparer.Ordinal);
        foreach (JProperty prop in mapObj.Properties())
        {
            if (string.IsNullOrWhiteSpace(prop.Name))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "V2-ASSEMBLY-LABEL",
                    $"Handover '{DescribePath(sourcePath)}' {fieldPath} contains an empty child label.");
            }

            RequireCanonicalToken(prop.Name, $"{fieldPath}['{prop.Name}']", "V2-ASSEMBLY-LABEL", sourcePath);
            RejectReservedSeparator(prop.Name, $"{fieldPath}['{prop.Name}']", sourcePath);
            labels.Add(prop.Name);
        }

        return labels;
    }

    /// <summary>
    /// Rejects identity tokens (sync keys, labels, level references) that a whitespace trim, control
    /// character, or Unicode normalization could make collide with another token after storage.
    /// </summary>
    private static void RequireCanonicalToken(string value, string fieldPath, string code, string? sourcePath)
    {
        bool hasControl = false;
        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                hasControl = true;
                break;
            }
        }

        if (value.Length == 0
            || !string.Equals(value, value.Trim(), StringComparison.Ordinal)
            || hasControl
            || !value.IsNormalized(NormalizationForm.FormC))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {fieldPath}={JsonConvert.ToString(value)} must not have leading or trailing whitespace or control characters and must be NFC-normalized.");
        }
    }

    private static void RequireFixedString(string actual, string expected, string fieldDescription, string? sourcePath)
    {
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-FIXED-VALUE",
                $"Handover '{DescribePath(sourcePath)}' {fieldDescription}='{actual}' must be '{expected}'.");
        }
    }

    private static bool IsExactIntegerText(string text)
    {
        int start = text.StartsWith("-", StringComparison.Ordinal) ? 1 : 0;
        if (text.Length <= start)
        {
            return false;
        }

        for (int i = start; i < text.Length; i++)
        {
            if (text[i] < '0' || text[i] > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static void RejectReservedSeparator(string value, string fieldPath, string? sourcePath)
    {
        if (value.IndexOf(ProjectedHandoverV2Contract.ReservedHostSeparator, StringComparison.Ordinal) >= 0)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-RESERVED-SEPARATOR",
                $"Handover '{DescribePath(sourcePath)}' {fieldPath}='{value}' contains reserved separator '{ProjectedHandoverV2Contract.ReservedHostSeparator}'.");
        }
    }

    private static void RequirePresentFacet(JObject? facet, string facetName, string syncKey, string kind, string? sourcePath)
    {
        if (facet is null)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-FACET-MISSING",
                $"Handover '{DescribePath(sourcePath)}' {kind} '{syncKey}' is missing required facet '{facetName}'.");
        }
    }

    private static void RequireAbsentFacet(JObject? facet, string facetName, string syncKey, string kind, string? sourcePath)
    {
        if (facet is not null)
        {
            throw new ProjectedHandoverV2ValidationException(
                "V2-FACET-UNEXPECTED",
                $"Handover '{DescribePath(sourcePath)}' {kind} '{syncKey}' must not declare facet '{facetName}'.");
        }
    }

    private static void VerifyAllNumbersFinite(JToken token, string path, string? sourcePath)
    {
        switch (token.Type)
        {
            case JTokenType.Float:
                double d = token.Value<double>();
                if (!IsFinite(d))
                {
                    throw new ProjectedHandoverV2ValidationException(
                        "V2-NONFINITE",
                        $"Handover '{DescribePath(sourcePath)}' contains non-finite number at '{path}'.");
                }

                break;

            case JTokenType.Object:
                foreach (JProperty prop in ((JObject)token).Properties())
                {
                    VerifyAllNumbersFinite(prop.Value, $"{path}.{prop.Name}", sourcePath);
                }

                break;

            case JTokenType.Array:
                JArray arr = (JArray)token;
                for (int i = 0; i < arr.Count; i++)
                {
                    VerifyAllNumbersFinite(arr[i], $"{path}[{i}]", sourcePath);
                }

                break;
        }
    }

    private static JObject RequireObject(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token) || token is not JObject obj)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be a JSON object.");
        }

        return obj;
    }

    private static JObject? ReadOptionalObject(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token) || token is null || token.Type == JTokenType.Null)
        {
            return null;
        }

        if (token is not JObject obj)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be a JSON object when present.");
        }

        return obj;
    }

    private static JArray RequireArray(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token) || token is not JArray arr)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be a JSON array.");
        }

        return arr;
    }

    private static string RequireNonEmptyString(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' is missing required string field '{FormatFieldPath(ctx, name)}'.");
        }

        return RequireNonEmptyStringToken(token, FormatFieldPath(ctx, name), code, sourcePath);
    }

    private static string RequireNonEmptyStringToken(JToken token, string fieldPath, string code, string? sourcePath)
    {
        if (token.Type != JTokenType.String)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {fieldPath} must be a string (found {token.Type}).");
        }

        string value = token.Value<string>() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {fieldPath} must be a non-empty string.");
        }

        return value;
    }

    private static string RequireStringAllowEmpty(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token) || token.Type != JTokenType.String)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be a string.");
        }

        return token.Value<string>() ?? string.Empty;
    }

    private static string? ReadOptionalString(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token) || token is null || token.Type == JTokenType.Null)
        {
            return null;
        }

        if (token.Type != JTokenType.String)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be a string or null (found {token.Type}).");
        }

        return token.Value<string>();
    }

    private static bool RequireBoolean(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token) || token.Type != JTokenType.Boolean)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be a boolean.");
        }

        return token.Value<bool>();
    }

    private static bool? ReadOptionalBoolean(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token) || token is null || token.Type == JTokenType.Null)
        {
            return null;
        }

        if (token.Type != JTokenType.Boolean)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be a boolean when present.");
        }

        return token.Value<bool>();
    }

    private static int RequireExactInt32(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token) || token.Type != JTokenType.Integer)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be an integer.");
        }

        if (!long.TryParse(IntegerText(token), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long raw)
            || raw < int.MinValue
            || raw > int.MaxValue)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)}={IntegerText(token)} is out of Int32 range.");
        }

        return (int)raw;
    }

    private static uint RequireUInt32(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' is missing required unsigned integer '{FormatFieldPath(ctx, name)}'.");
        }

        return RequireUInt32Token(token, FormatFieldPath(ctx, name), code, sourcePath);
    }

    private static uint RequireUInt32Token(JToken token, string fieldPath, string code, string? sourcePath)
    {
        if (token.Type != JTokenType.Integer)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {fieldPath} must be a non-negative integer (found {token.Type}).");
        }

        string text = IntegerText(token);
        if (!uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out uint value))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {fieldPath}={text} must be a non-negative 32-bit integer.");
        }

        return value;
    }

    private static ulong RequireUInt64(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token) || token.Type != JTokenType.Integer)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be a non-negative integer.");
        }

        // Newtonsoft surfaces integers above Int64.MaxValue (for example u64::MAX) as BigInteger, so parse
        // the exact decimal text rather than casting the boxed value.
        string text = IntegerText(token);
        if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong value))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)}={text} must be an integer in 0..{ulong.MaxValue}.");
        }

        return value;
    }

    private static string IntegerText(JToken token) =>
        ((JValue)token).ToString(CultureInfo.InvariantCulture);

    private static double RequireFiniteNumber(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' is missing required number '{FormatFieldPath(ctx, name)}'.");
        }

        return RequireFiniteNumberToken(token, FormatFieldPath(ctx, name), code, sourcePath);
    }

    private static double RequirePositiveFiniteNumber(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        double value = RequireFiniteNumber(parent, name, code, sourcePath, ctx);
        if (value <= 0.0d)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} ({value.ToString(CultureInfo.InvariantCulture)}) must be strictly positive.");
        }

        return value;
    }

    private static double RequireFiniteNumberToken(JToken token, string fieldPath, string code, string? sourcePath)
    {
        if (token.Type != JTokenType.Integer && token.Type != JTokenType.Float)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {fieldPath} must be a finite JSON number (found {token.Type}).");
        }

        double value = token.Value<double>();
        if (!IsFinite(value))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Handover '{DescribePath(sourcePath)}' {fieldPath} must be a finite number.");
        }

        return value;
    }

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private static string DescribePath(string? sourcePath) =>
        string.IsNullOrWhiteSpace(sourcePath) ? "<memory>" : sourcePath!;

    private static string FormatFieldPath(string? ctx, string name) =>
        string.IsNullOrWhiteSpace(ctx) ? name : $"{ctx}.{name}";

    private static string FormatSet(HashSet<string> set) =>
        string.Join(", ", set.OrderBy(x => x, StringComparer.Ordinal));
}
