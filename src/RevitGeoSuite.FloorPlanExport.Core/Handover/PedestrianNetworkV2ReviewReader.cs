using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.Verticals.Handover;

namespace RevitGeoSuite.FloorPlanExport.Core.Handover;

/// <summary>
/// Strict, read-only parser, validator, and review summarizer for an explicitly provided
/// <c>kanizu.pedestrian-network</c> (<c>schema_version: 2</c>) document.
/// <para>
/// Reuses <see cref="ProjectedHandoverV2Parser.ParseStrictJsonObject"/> for strict JSON parsing and
/// <see cref="CanonicalFacetHasher"/> for all canonical facet and <c>handover_id</c> hashes.
/// Rejects <c>kanizu.gis-network</c> v1 overlays (handled separately by <see cref="GisNetwork"/>),
/// performs no automatic file discovery, infers no deletions, and performs no Revit writes.
/// </para>
/// </summary>
public static class PedestrianNetworkV2ReviewReader
{
    private const double FrameConstantTolerance = 1e-12d;
    private const double RevitFrameTolerance = 1e-9d;
    private const double WireCoordToleranceMeters = 1e-9d;
    private const double EdgeEndpointHeightToleranceMeters = 1e-6d;
    private const double SiblingLevelElevationToleranceMeters = 1e-4d;

    private static readonly HashSet<string> AllowedScopeKinds = new(PedestrianNetworkV2Contract.ScopeKinds, StringComparer.Ordinal);
    private static readonly HashSet<string> AllowedSuppressedKinds = new(PedestrianNetworkV2Contract.SuppressedKinds, StringComparer.Ordinal);
    private static readonly HashSet<string> AllowedFacetNames = new(new[] { "geometry", "type", "attrs", "rails" }, StringComparer.Ordinal);

    /// <summary>Loads and strictly validates an explicitly provided <c>kanizu.pedestrian-network</c> v2 file.</summary>
    public static PedestrianNetworkV2Document Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Pedestrian network v2 file path is required.", nameof(path));
        }

        string fullPath = Path.GetFullPath(path.Trim());
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Pedestrian network v2 file not found at '{fullPath}'.", fullPath);
        }

        string json = File.ReadAllText(fullPath, Encoding.UTF8);
        return ParseJson(json, fullPath);
    }

    /// <summary>Parses and strictly validates an explicitly provided <c>kanizu.pedestrian-network</c> v2 JSON string.</summary>
    public static PedestrianNetworkV2Document ParseJson(string json, string? sourcePath = null)
    {
        JObject root = ProjectedHandoverV2Parser.ParseStrictJsonObject(json, sourcePath);
        return ParseObject(root, sourcePath);
    }

    /// <summary>Validates a pre-parsed <see cref="JObject"/> as a <c>kanizu.pedestrian-network</c> v2 document.</summary>
    public static PedestrianNetworkV2Document ParseObject(JObject root, string? sourcePath = null)
    {
        if (root is null)
        {
            throw new ArgumentNullException(nameof(root));
        }

        VerifyAllNumbersFinite(root, "$", sourcePath);

        string schema = RequireNonEmptyString(root, "schema", "NET-V2-SCHEMA", sourcePath);
        if (string.Equals(schema, GisNetwork.Schema, StringComparison.Ordinal))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-SCHEMA",
                $"Document '{DescribePath(sourcePath)}' uses schema '{GisNetwork.Schema}' (v1 review overlay). Read it with GisNetwork instead of the '{PedestrianNetworkV2Contract.Schema}' v2 review reader.");
        }

        if (!string.Equals(schema, PedestrianNetworkV2Contract.Schema, StringComparison.Ordinal))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-SCHEMA",
                $"Document '{DescribePath(sourcePath)}' has unsupported schema '{schema}'. Expected '{PedestrianNetworkV2Contract.Schema}'.");
        }

        int schemaVersion = RequireExactInt32(root, "schema_version", "NET-V2-VERSION", sourcePath);
        if (schemaVersion != PedestrianNetworkV2Contract.SupportedSchemaVersion)
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-VERSION",
                $"Document '{DescribePath(sourcePath)}' has schema_version {schemaVersion}; expected {PedestrianNetworkV2Contract.SupportedSchemaVersion}.");
        }

        string stationName = RequireNonEmptyString(root, "station_name", "NET-V2-STATION-NAME", sourcePath);
        string model = RequireStringAllowEmpty(root, "model", "NET-V2-MODEL", sourcePath);
        string handoverId = RequireNonEmptyString(root, "handover_id", "NET-V2-HANDOVER-ID", sourcePath);
        if (!CanonicalFacetHasher.IsValidHandoverId(handoverId))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-HANDOVER-ID",
                $"Document '{DescribePath(sourcePath)}' has invalid handover_id '{handoverId}' (must match ^h:[0-9a-f]{{16}}$).");
        }

        string? parentHandoverId = ReadOptionalString(root, "parent_handover_id", "NET-V2-PARENT-HANDOVER-ID", sourcePath);
        if (parentHandoverId is not null)
        {
            if (!CanonicalFacetHasher.IsValidHandoverId(parentHandoverId))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-PARENT-HANDOVER-ID",
                    $"Document '{DescribePath(sourcePath)}' has invalid parent_handover_id '{parentHandoverId}' (must be null or match ^h:[0-9a-f]{{16}}$).");
            }

            if (string.Equals(parentHandoverId, handoverId, StringComparison.Ordinal))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-PARENT-HANDOVER-ID",
                    $"Document '{DescribePath(sourcePath)}' parent_handover_id cannot equal handover_id '{handoverId}'.");
            }
        }

        ulong seq = RequireUInt64(root, "seq", "NET-V2-SEQ", sourcePath);
        if (seq == 0UL)
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-SEQ",
                $"Document '{DescribePath(sourcePath)}' seq must be 1 or greater (found 0).");
        }

        ProjectedHandoverScope scope = ParseScope(root, sourcePath);
        HashSet<string> declaredScopeKinds = new(scope.Kinds, StringComparer.Ordinal);
        PedestrianNetworkV2Origin origin = ParseOrigin(root, sourcePath);
        ProjectedHandoverFrame frame = ParseFrame(root, sourcePath);
        IReadOnlyList<string> suppressed = ParseSuppressed(root, sourcePath);
        HashSet<string> suppressedSet = new(suppressed, StringComparer.Ordinal);

        HashSet<string> seenSyncKeys = new(StringComparer.Ordinal);
        List<CanonicalFacetHasher.HandoverIdElement> idElements = new();

        IReadOnlyList<PedestrianNetworkV2Level> levels = ParseLevels(
            root,
            declaredScopeKinds,
            seenSyncKeys,
            idElements,
            sourcePath,
            out Dictionary<string, PedestrianNetworkV2Level> levelsById);

        IReadOnlyList<PedestrianNetworkV2Node> nodes = ParseNodes(
            root,
            declaredScopeKinds,
            levelsById,
            seenSyncKeys,
            idElements,
            sourcePath,
            out Dictionary<string, PedestrianNetworkV2Node> nodesBySyncKey);

        IReadOnlyList<PedestrianNetworkV2Edge> edges = ParseEdges(
            root,
            declaredScopeKinds,
            levelsById,
            nodesBySyncKey,
            seenSyncKeys,
            idElements,
            sourcePath);

        foreach (string suppressedKey in suppressedSet)
        {
            if (seenSyncKeys.Contains(suppressedKey))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-SUPPRESSED-CONFLICT",
                    $"Document '{DescribePath(sourcePath)}' lists sync_key '{suppressedKey}' in both suppressed and emitted elements.");
            }
        }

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
                "NET-V2-HANDOVER-ID-MISMATCH",
                $"Document '{DescribePath(sourcePath)}' handover_id '{handoverId}' does not match recomputed digest '{recomputedHandoverId}'.");
        }

        return new PedestrianNetworkV2Document(
            schema,
            schemaVersion,
            stationName,
            model,
            handoverId,
            parentHandoverId,
            seq,
            scope,
            origin,
            frame,
            levels,
            suppressed,
            nodes,
            edges,
            sourcePath);
    }

    /// <summary>Loads an explicitly provided file path and produces a read-only review summary.</summary>
    public static PedestrianNetworkV2ReviewSummary ReviewFile(string path, PedestrianNetworkV2ReviewContext? context = null)
    {
        PedestrianNetworkV2Document document = Load(path);
        return Review(document, context);
    }

    /// <summary>Parses an explicitly provided JSON document and produces a read-only review summary.</summary>
    public static PedestrianNetworkV2ReviewSummary ReviewJson(
        string json,
        PedestrianNetworkV2ReviewContext? context = null,
        string? sourcePath = null)
    {
        PedestrianNetworkV2Document document = ParseJson(json, sourcePath);
        return Review(document, context);
    }

    /// <summary>
    /// Validates a parsed <see cref="PedestrianNetworkV2Document"/> against an optional explicit
    /// <see cref="PedestrianNetworkV2ReviewContext"/> and produces an immutable read-only review summary.
    /// </summary>
    public static PedestrianNetworkV2ReviewSummary Review(
        PedestrianNetworkV2Document document,
        PedestrianNetworkV2ReviewContext? context = null)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        List<string> notes = new();
        HashSet<string> networkOnlyLevelSet = new(StringComparer.Ordinal);
        HashSet<string> siblingElementKeys = new(StringComparer.Ordinal);

        if (context is not null)
        {
            ValidateReviewContext(document, context, notes, networkOnlyLevelSet, siblingElementKeys);
        }

        Dictionary<PedestrianNetworkV2NodeKind, int> nodeCounts = new()
        {
            [PedestrianNetworkV2NodeKind.Walk] = 0,
            [PedestrianNetworkV2NodeKind.ConnectorPortal] = 0,
            [PedestrianNetworkV2NodeKind.LandingHub] = 0,
        };
        Dictionary<string, int> levelNodeCounts = new(StringComparer.Ordinal);
        Dictionary<string, int> levelHubCounts = new(StringComparer.Ordinal);
        int poiNodeCount = 0;

        foreach (PedestrianNetworkV2Node node in document.Nodes)
        {
            nodeCounts[node.Kind]++;
            levelNodeCounts[node.LevelId] = levelNodeCounts.TryGetValue(node.LevelId, out int nc) ? nc + 1 : 1;
            if (node.Kind == PedestrianNetworkV2NodeKind.LandingHub)
            {
                levelHubCounts[node.LevelId] = levelHubCounts.TryGetValue(node.LevelId, out int hc) ? hc + 1 : 1;
            }

            if (!string.IsNullOrEmpty(node.PoiSymbolId))
            {
                poiNodeCount++;
            }
        }

        Dictionary<PedestrianNetworkV2ConnectorKind, int> edgeCounts = new()
        {
            [PedestrianNetworkV2ConnectorKind.Walk] = 0,
            [PedestrianNetworkV2ConnectorKind.Elevator] = 0,
            [PedestrianNetworkV2ConnectorKind.Escalator] = 0,
            [PedestrianNetworkV2ConnectorKind.Stairs] = 0,
            [PedestrianNetworkV2ConnectorKind.Ramp] = 0,
            [PedestrianNetworkV2ConnectorKind.MovingWalkway] = 0,
        };
        Dictionary<string, int> levelEdgeCounts = new(StringComparer.Ordinal);
        Dictionary<string, int> levelBlockedEdgeCounts = new(StringComparer.Ordinal);

        int crossFloorEdgeCount = 0;
        int oneWayEdgeCount = 0;
        int stepFreeEdgeCount = 0;
        int pinnedEdgeCount = 0;
        int revitKeyedEdgeCount = 0;
        int waypointEdgeCount = 0;
        int totalViaWaypointCount = 0;
        int landingHubTraversalEdgeCount = 0;
        List<PedestrianNetworkV2BlockedEdgeFinding> blockedEdges = new();

        foreach (PedestrianNetworkV2Edge edge in document.Edges)
        {
            edgeCounts[edge.Connector]++;
            levelEdgeCounts[edge.LevelId] = levelEdgeCounts.TryGetValue(edge.LevelId, out int ec) ? ec + 1 : 1;

            PedestrianNetworkV2Node fromNode = document.NodesBySyncKey[edge.FromSyncKey];
            PedestrianNetworkV2Node toNode = document.NodesBySyncKey[edge.ToSyncKey];
            if (fromNode.FloorOrdinal != toNode.FloorOrdinal || !string.Equals(fromNode.LevelId, toNode.LevelId, StringComparison.Ordinal))
            {
                crossFloorEdgeCount++;
            }

            if (edge.OneWay)
            {
                oneWayEdgeCount++;
            }

            if (edge.StepFree)
            {
                stepFreeEdgeCount++;
            }

            if (edge.Pinned)
            {
                pinnedEdgeCount++;
            }

            if (!string.IsNullOrEmpty(edge.RevitKey))
            {
                revitKeyedEdgeCount++;
            }

            if (edge.Via.Count > 0)
            {
                waypointEdgeCount++;
                totalViaWaypointCount += edge.Via.Count;
            }

            if (edge.LandingHubs.Count > 0)
            {
                landingHubTraversalEdgeCount++;
            }

            if (edge.BlockedBy.Count > 0)
            {
                levelBlockedEdgeCounts[edge.LevelId] = levelBlockedEdgeCounts.TryGetValue(edge.LevelId, out int bc) ? bc + 1 : 1;
                List<string> resolvedBlockers = new();
                List<string> unresolvedBlockers = new();
                foreach (string blocker in edge.BlockedBy)
                {
                    if (siblingElementKeys.Contains(blocker))
                    {
                        resolvedBlockers.Add(blocker);
                    }
                    else
                    {
                        unresolvedBlockers.Add(blocker);
                    }
                }

                blockedEdges.Add(new PedestrianNetworkV2BlockedEdgeFinding(
                    edge.EdgeId,
                    edge.SyncKey,
                    edge.LevelId,
                    edge.Connector,
                    edge.FromSyncKey,
                    edge.ToSyncKey,
                    edge.BlockedBy,
                    Array.AsReadOnly(resolvedBlockers.ToArray()),
                    Array.AsReadOnly(unresolvedBlockers.ToArray())));
            }
        }

        List<PedestrianNetworkV2LevelSummary> levelSummaries = new(document.Levels.Count);
        foreach (PedestrianNetworkV2Level level in document.Levels)
        {
            levelSummaries.Add(new PedestrianNetworkV2LevelSummary(
                level.LevelId,
                level.Name,
                level.BuildingKey,
                level.FloorOrdinal,
                level.ElevationMeters,
                level.SyncKey,
                level.Adopts,
                levelNodeCounts.TryGetValue(level.LevelId, out int nc) ? nc : 0,
                levelEdgeCounts.TryGetValue(level.LevelId, out int ec) ? ec : 0,
                levelHubCounts.TryGetValue(level.LevelId, out int hc) ? hc : 0,
                levelBlockedEdgeCounts.TryGetValue(level.LevelId, out int bc) ? bc : 0,
                networkOnlyLevelSet.Contains(level.LevelId)));
        }

        if (document.Edges.Count > 0)
        {
            notes.Add("Edge width_m values carry no measured-vs-default flag in kanizu.pedestrian-network v2; treat walk, elevator, ramp, and unmatched stair/escalator widths as defaults rather than measurements.");
        }

        if (!document.Scope.Complete)
        {
            notes.Add($"Document declares partial scope (complete=false, kinds=[{string.Join(", ", document.Scope.Kinds)}]); omitted network elements are never treated as deletions.");
        }

        if (document.Suppressed.Count > 0)
        {
            notes.Add($"{document.Suppressed.Count} suppressed network key(s) recorded for read-only review only; no deletions are inferred.");
        }

        List<string> networkOnlyIds = networkOnlyLevelSet.OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (networkOnlyIds.Count > 0)
        {
            notes.Add($"Network declares {networkOnlyIds.Count} network-only level(s) absent from sibling station-shell v2: {string.Join(", ", networkOnlyIds)}.");
        }

        return new PedestrianNetworkV2ReviewSummary(
            document,
            new ReadOnlyDictionary<PedestrianNetworkV2NodeKind, int>(nodeCounts),
            new ReadOnlyDictionary<PedestrianNetworkV2ConnectorKind, int>(edgeCounts),
            crossFloorEdgeCount,
            oneWayEdgeCount,
            stepFreeEdgeCount,
            pinnedEdgeCount,
            revitKeyedEdgeCount,
            waypointEdgeCount,
            totalViaWaypointCount,
            landingHubTraversalEdgeCount,
            poiNodeCount,
            Array.AsReadOnly(levelSummaries.ToArray()),
            Array.AsReadOnly(blockedEdges.ToArray()),
            Array.AsReadOnly(networkOnlyIds.ToArray()),
            Array.AsReadOnly(notes.ToArray()));
    }

    private static void ValidateReviewContext(
        PedestrianNetworkV2Document doc,
        PedestrianNetworkV2ReviewContext context,
        List<string> notes,
        HashSet<string> networkOnlyLevelSet,
        HashSet<string> siblingElementKeys)
    {
        if (!string.IsNullOrWhiteSpace(context.ExpectedStationName))
        {
            string expectedStation = context.ExpectedStationName!.Trim();
            if (!string.Equals(doc.StationName.Trim(), expectedStation, StringComparison.OrdinalIgnoreCase))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-STATION-MISMATCH",
                    $"Pedestrian network v2 station_name '{doc.StationName}' does not match expected station '{expectedStation}'.");
            }
        }

        if (!string.IsNullOrWhiteSpace(context.ExpectedModelId))
        {
            string expectedModel = context.ExpectedModelId!.Trim();
            string actualModel = doc.Model.Trim();
            if (actualModel.Length == 0)
            {
                if (!context.AllowUnboundModel)
                {
                    throw new ProjectedHandoverV2ValidationException(
                        "NET-V2-MODEL-MISMATCH",
                        $"Pedestrian network v2 document is unbound (empty model), which does not match expected model '{expectedModel}'.");
                }
            }
            else if (!string.Equals(actualModel, expectedModel, StringComparison.OrdinalIgnoreCase))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-MODEL-MISMATCH",
                    $"Pedestrian network v2 model '{actualModel}' does not match expected model '{expectedModel}'.");
            }
        }

        if (context.ExpectedEpsg.HasValue && doc.Frame.Epsg != context.ExpectedEpsg.Value)
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-FRAME-EPSG-MISMATCH",
                $"Pedestrian network v2 uses EPSG:{doc.Frame.Epsg}, which does not match expected EPSG:{context.ExpectedEpsg.Value}.");
        }

        if (context.ExpectedRevitFrame is not null)
        {
            if (doc.Frame.RevitFrame is null)
            {
                if (context.RequireRevitFrame)
                {
                    throw new ProjectedHandoverV2ValidationException(
                        "NET-V2-REVIT-FRAME-MISMATCH",
                        "Pedestrian network v2 omits frame.revit_frame, but the review context requires a matching Revit frame guard.");
                }

                notes.Add("Document carries no frame.revit_frame guard; only projected EPSG was verified against the review context.");
            }
            else if (!RevitFramesMatch(doc.Frame.RevitFrame, context.ExpectedRevitFrame))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-REVIT-FRAME-MISMATCH",
                    $"Pedestrian network v2 frame.revit_frame (EPSG:{doc.Frame.RevitFrame.Epsg}, location='{doc.Frame.RevitFrame.Location}') does not match the active Revit frame guard (EPSG:{context.ExpectedRevitFrame.Epsg}, location='{context.ExpectedRevitFrame.Location}').");
            }
        }

        if (context.PreviousSeq.HasValue && doc.Seq <= context.PreviousSeq.Value)
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-SEQ-REGRESSION",
                $"Pedestrian network v2 seq ({doc.Seq}) must be strictly greater than previously reviewed seq ({context.PreviousSeq.Value}).");
        }

        if (!string.IsNullOrWhiteSpace(context.ExpectedParentHandoverId))
        {
            string expectedParent = context.ExpectedParentHandoverId!.Trim();
            if (!string.Equals(doc.ParentHandoverId, expectedParent, StringComparison.Ordinal))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-PARENT-MISMATCH",
                    $"Pedestrian network v2 parent_handover_id '{doc.ParentHandoverId ?? "(null)"}' does not match expected parent '{expectedParent}'.");
            }
        }

        HashSet<string> siblingSuppressedKeys = new(StringComparer.Ordinal);
        if (context.SiblingShell is not null)
        {
            if (!context.SiblingShell.IsStationShell)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-SIBLING-SCHEMA",
                    $"SiblingShell must use schema '{ProjectedHandoverV2Contract.StationShellSchema}' (found '{context.SiblingShell.Schema}').");
            }

            ValidateSiblingEnvelope(doc, context.SiblingShell, "station-shell");
            ValidateSiblingShellLevels(doc, context.SiblingShell, networkOnlyLevelSet);
            CollectSiblingKeys(doc, context.SiblingShell, siblingElementKeys, siblingSuppressedKeys);
        }

        if (context.SiblingVertical is not null)
        {
            if (!context.SiblingVertical.IsVerticalCirculation)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-SIBLING-SCHEMA",
                    $"SiblingVertical must use schema '{ProjectedHandoverV2Contract.VerticalCirculationSchema}' (found '{context.SiblingVertical.Schema}').");
            }

            ValidateSiblingEnvelope(doc, context.SiblingVertical, "vertical-circulation");
            CollectSiblingKeys(doc, context.SiblingVertical, siblingElementKeys, siblingSuppressedKeys);
        }

        if (siblingSuppressedKeys.Count > 0)
        {
            foreach (PedestrianNetworkV2Edge edge in doc.Edges)
            {
                foreach (string blocker in edge.BlockedBy)
                {
                    if (siblingSuppressedKeys.Contains(blocker))
                    {
                        throw new ProjectedHandoverV2ValidationException(
                            "NET-V2-SIBLING-SUPPRESSED-BLOCKER",
                            $"Pedestrian network v2 edge '{edge.SyncKey}' blocked_by references sibling key '{blocker}', which is suppressed in the sibling handover.");
                    }
                }
            }
        }
    }

    private static void ValidateSiblingEnvelope(
        PedestrianNetworkV2Document network,
        ProjectedHandoverV2Document sibling,
        string siblingLabel)
    {
        if (!string.Equals(network.StationName.Trim(), sibling.StationName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-SIBLING-STATION-MISMATCH",
                $"Pedestrian network v2 station_name '{network.StationName}' does not match sibling {siblingLabel} v2 station_name '{sibling.StationName}'.");
        }

        if (!string.Equals(network.Model.Trim(), sibling.Model.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-SIBLING-MODEL-MISMATCH",
                $"Pedestrian network v2 model '{network.Model}' does not match sibling {siblingLabel} v2 model '{sibling.Model}'.");
        }

        if (network.Seq != sibling.Seq)
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-SIBLING-SEQ-MISMATCH",
                $"Pedestrian network v2 seq ({network.Seq}) does not match sibling {siblingLabel} v2 seq ({sibling.Seq}).");
        }

        if (network.Scope.Complete != sibling.Scope.Complete)
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-SIBLING-SCOPE-MISMATCH",
                $"Pedestrian network v2 scope.complete ({network.Scope.Complete}) does not match sibling {siblingLabel} v2 scope.complete ({sibling.Scope.Complete}).");
        }

        if (network.Frame.Epsg != sibling.Frame.Epsg
            || !string.Equals(network.Frame.Kind, sibling.Frame.Kind, StringComparison.Ordinal)
            || !string.Equals(network.Frame.HeightBasis, sibling.Frame.HeightBasis, StringComparison.Ordinal)
            || Math.Abs(network.Frame.QuantumMeters - sibling.Frame.QuantumMeters) > FrameConstantTolerance
            || Math.Abs(network.Frame.EqTolMeters - sibling.Frame.EqTolMeters) > FrameConstantTolerance
            || !RevitFramesMatch(network.Frame.RevitFrame, sibling.Frame.RevitFrame))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-SIBLING-FRAME-MISMATCH",
                $"Pedestrian network v2 frame (EPSG:{network.Frame.Epsg}) does not match sibling {siblingLabel} v2 frame (EPSG:{sibling.Frame.Epsg}).");
        }
    }

    private static void ValidateSiblingShellLevels(
        PedestrianNetworkV2Document network,
        ProjectedHandoverV2Document shell,
        HashSet<string> networkOnlyLevelSet)
    {
        Dictionary<string, ProjectedLevelElement> shellLevelsByKey = new(StringComparer.Ordinal);
        Dictionary<string, ProjectedLevelElement> shellLevelsByLabel = new(StringComparer.OrdinalIgnoreCase);
        foreach (ProjectedLevelElement shellLevel in shell.Levels)
        {
            shellLevelsByKey[shellLevel.SyncKey] = shellLevel;
            shellLevelsByLabel[shellLevel.Level] = shellLevel;
        }

        HashSet<string> shellSuppressed = new(shell.Suppressed, StringComparer.Ordinal);
        foreach (PedestrianNetworkV2Level netLevel in network.Levels)
        {
            if (shellSuppressed.Contains(netLevel.SyncKey))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-SIBLING-SUPPRESSED-CONFLICT",
                    $"Pedestrian network v2 emits level '{netLevel.SyncKey}', which is listed in sibling station-shell v2 suppressed.");
            }

            ProjectedLevelElement? matchedShellLevel = null;
            if (shellLevelsByKey.TryGetValue(netLevel.SyncKey, out ProjectedLevelElement? byKey))
            {
                matchedShellLevel = byKey;
            }
            else if (shellLevelsByLabel.TryGetValue(netLevel.LevelId, out ProjectedLevelElement? byLabel))
            {
                matchedShellLevel = byLabel;
            }

            if (matchedShellLevel is null)
            {
                // Real writer behavior (network_v2.rs): floors with network nodes but no station-shell
                // units are emitted as network-only levels. Surface them for review without rejecting.
                networkOnlyLevelSet.Add(netLevel.LevelId);
                continue;
            }

            if (!string.Equals(netLevel.SyncKey, matchedShellLevel.SyncKey, StringComparison.Ordinal)
                || !string.Equals(netLevel.LevelId, matchedShellLevel.Level, StringComparison.Ordinal)
                || Math.Abs(netLevel.ElevationMeters - matchedShellLevel.ElevationMeters) > SiblingLevelElevationToleranceMeters
                || !string.Equals(netLevel.Adopts, matchedShellLevel.Sync.Adopts, StringComparison.Ordinal))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-SIBLING-LEVEL-MISMATCH",
                    $"Pedestrian network v2 level '{netLevel.LevelId}' ({netLevel.SyncKey}, elev={netLevel.ElevationMeters.ToString(CultureInfo.InvariantCulture)} m, adopts='{netLevel.Adopts ?? ""}') disagrees with sibling station-shell v2 level '{matchedShellLevel.Level}' ({matchedShellLevel.SyncKey}, elev={matchedShellLevel.ElevationMeters.ToString(CultureInfo.InvariantCulture)} m, adopts='{matchedShellLevel.Sync.Adopts ?? ""}').");
            }
        }
    }

    private static void CollectSiblingKeys(
        PedestrianNetworkV2Document network,
        ProjectedHandoverV2Document sibling,
        HashSet<string> siblingElementKeys,
        HashSet<string> siblingSuppressedKeys)
    {
        foreach (string key in sibling.ElementsBySyncKey.Keys)
        {
            siblingElementKeys.Add(key);
            if (network.NodesBySyncKey.ContainsKey(key) || network.EdgesBySyncKey.ContainsKey(key))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-SIBLING-KEY-COLLISION",
                    $"Duplicate sync_key '{key}' collides between pedestrian-network v2 and sibling '{sibling.Schema}'.");
            }
        }

        foreach (string suppressedKey in sibling.Suppressed)
        {
            siblingSuppressedKeys.Add(suppressedKey);
            if (network.NodesBySyncKey.ContainsKey(suppressedKey) || network.EdgesBySyncKey.ContainsKey(suppressedKey))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-SIBLING-SUPPRESSED-CONFLICT",
                    $"Pedestrian network v2 emits '{suppressedKey}', which is suppressed in sibling '{sibling.Schema}'.");
            }
        }
    }

    private static ProjectedHandoverScope ParseScope(JObject root, string? sourcePath)
    {
        JObject scopeObj = RequireObject(root, "scope", "NET-V2-SCOPE", sourcePath);
        bool complete = RequireBoolean(scopeObj, "complete", "NET-V2-SCOPE", sourcePath);
        JArray kindsArr = RequireArray(scopeObj, "kinds", "NET-V2-SCOPE", sourcePath);

        List<string> kinds = new(kindsArr.Count);
        HashSet<string> seen = new(StringComparer.Ordinal);
        for (int i = 0; i < kindsArr.Count; i++)
        {
            string kind = RequireNonEmptyStringToken(kindsArr[i], $"scope.kinds[{i}]", "NET-V2-SCOPE", sourcePath);
            if (!AllowedScopeKinds.Contains(kind))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-SCOPE-KIND",
                    $"Document '{DescribePath(sourcePath)}' scope.kinds[{i}] contains unsupported kind '{kind}' for '{PedestrianNetworkV2Contract.Schema}'.");
            }

            if (!seen.Add(kind))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-SCOPE-KIND",
                    $"Document '{DescribePath(sourcePath)}' scope.kinds contains duplicate kind '{kind}'.");
            }

            kinds.Add(kind);
        }

        if (complete && seen.Count != AllowedScopeKinds.Count)
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-SCOPE-KIND",
                $"Document '{DescribePath(sourcePath)}' declares scope.complete=true, which requires all owned network kinds ({string.Join(", ", PedestrianNetworkV2Contract.ScopeKinds)}).");
        }

        return new ProjectedHandoverScope(complete, Array.AsReadOnly(kinds.ToArray()));
    }

    private static PedestrianNetworkV2Origin ParseOrigin(JObject root, string? sourcePath)
    {
        JObject originObj = RequireObject(root, "origin", "NET-V2-ORIGIN", sourcePath);
        JArray wgsArr = RequireArray(originObj, "wgs84", "NET-V2-ORIGIN", sourcePath, "origin");
        if (wgsArr.Count != 2)
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-ORIGIN",
                $"Document '{DescribePath(sourcePath)}' origin.wgs84 must be a 2-element [lon, lat] array.");
        }

        double lon = RequireFiniteNumberToken(wgsArr[0], "origin.wgs84[0]", "NET-V2-ORIGIN", sourcePath);
        double lat = RequireFiniteNumberToken(wgsArr[1], "origin.wgs84[1]", "NET-V2-ORIGIN", sourcePath);
        if (lon < -180.0d || lon > 180.0d || lat < -90.0d || lat > 90.0d)
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-ORIGIN",
                $"Document '{DescribePath(sourcePath)}' origin.wgs84 [{lon.ToString(CultureInfo.InvariantCulture)}, {lat.ToString(CultureInfo.InvariantCulture)}] is outside valid WGS84 lon/lat bounds.");
        }

        JArray gridArr = RequireArray(originObj, "grid_en", "NET-V2-ORIGIN", sourcePath, "origin");
        if (gridArr.Count != 2)
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-ORIGIN",
                $"Document '{DescribePath(sourcePath)}' origin.grid_en must be a 2-element [easting_m, northing_m] array.");
        }

        double easting = RequireFiniteNumberToken(gridArr[0], "origin.grid_en[0]", "NET-V2-ORIGIN", sourcePath);
        double northing = RequireFiniteNumberToken(gridArr[1], "origin.grid_en[1]", "NET-V2-ORIGIN", sourcePath);
        double elevationTp = RequireFiniteNumber(originObj, "elevation_tp_m", "NET-V2-ORIGIN", sourcePath, "origin");

        return new PedestrianNetworkV2Origin(lon, lat, easting, northing, elevationTp);
    }

    private static ProjectedHandoverFrame ParseFrame(JObject root, string? sourcePath)
    {
        JObject frameObj = RequireObject(root, "frame", "NET-V2-FRAME", sourcePath);

        string kind = RequireNonEmptyString(frameObj, "kind", "NET-V2-FRAME-KIND", sourcePath, "frame");
        if (!string.Equals(kind, ProjectedHandoverV2Contract.ExpectedFrameKind, StringComparison.Ordinal))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-FRAME-KIND",
                $"Document '{DescribePath(sourcePath)}' frame.kind '{kind}' is invalid (expected '{ProjectedHandoverV2Contract.ExpectedFrameKind}').");
        }

        uint epsg = RequireUInt32(frameObj, "epsg", "NET-V2-FRAME-EPSG", sourcePath, "frame");
        string? epsgError = null;
        if (epsg == 0
            || epsg > int.MaxValue
            || !KanizuBootstrapManifestLoader.TryResolveSupportedMetricProjectedCrs((int)epsg, out _, out epsgError))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-FRAME-EPSG",
                $"Document '{DescribePath(sourcePath)}' frame.epsg EPSG:{epsg} is not a supported metric projected CRS: {epsgError ?? "unsupported EPSG"}");
        }

        double quantumM = RequireFiniteNumber(frameObj, "quantum_m", "NET-V2-FRAME-QUANTUM", sourcePath, "frame");
        if (Math.Abs(quantumM - ProjectedHandoverV2Contract.ExpectedQuantumMeters) > FrameConstantTolerance)
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-FRAME-QUANTUM",
                $"Document '{DescribePath(sourcePath)}' frame.quantum_m ({quantumM.ToString(CultureInfo.InvariantCulture)}) must equal {ProjectedHandoverV2Contract.ExpectedQuantumMeters.ToString(CultureInfo.InvariantCulture)}.");
        }

        double eqTolM = RequireFiniteNumber(frameObj, "eq_tol_m", "NET-V2-FRAME-EQ-TOL", sourcePath, "frame");
        if (Math.Abs(eqTolM - ProjectedHandoverV2Contract.ExpectedEqTolMeters) > FrameConstantTolerance)
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-FRAME-EQ-TOL",
                $"Document '{DescribePath(sourcePath)}' frame.eq_tol_m ({eqTolM.ToString(CultureInfo.InvariantCulture)}) must equal {ProjectedHandoverV2Contract.ExpectedEqTolMeters.ToString(CultureInfo.InvariantCulture)}.");
        }

        string heightBasis = RequireNonEmptyString(frameObj, "height_basis", "NET-V2-FRAME-HEIGHT-BASIS", sourcePath, "frame");
        if (!string.Equals(heightBasis, ProjectedHandoverV2Contract.ExpectedHeightBasis, StringComparison.Ordinal))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-FRAME-HEIGHT-BASIS",
                $"Document '{DescribePath(sourcePath)}' frame.height_basis '{heightBasis}' is invalid (expected '{ProjectedHandoverV2Contract.ExpectedHeightBasis}').");
        }

        ProjectedHandoverRevitFrame? revitFrame = null;
        if (frameObj.TryGetValue("revit_frame", StringComparison.Ordinal, out JToken? rfToken)
            && rfToken is not null
            && rfToken.Type != JTokenType.Null)
        {
            if (rfToken is not JObject rfObj)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-FRAME-REVIT",
                    $"Document '{DescribePath(sourcePath)}' frame.revit_frame must be null or an object.");
            }

            uint rfEpsg = RequireUInt32(rfObj, "epsg", "NET-V2-FRAME-REVIT", sourcePath, "frame.revit_frame");
            if (rfEpsg != epsg)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-FRAME-REVIT",
                    $"Document '{DescribePath(sourcePath)}' frame.revit_frame.epsg ({rfEpsg}) does not match frame.epsg ({epsg}).");
            }

            double ewFt = RequireFiniteNumber(rfObj, "ew_ft", "NET-V2-FRAME-REVIT", sourcePath, "frame.revit_frame");
            double nsFt = RequireFiniteNumber(rfObj, "ns_ft", "NET-V2-FRAME-REVIT", sourcePath, "frame.revit_frame");
            double elevFt = RequireFiniteNumber(rfObj, "elev_ft", "NET-V2-FRAME-REVIT", sourcePath, "frame.revit_frame");
            double angleRad = RequireFiniteNumber(rfObj, "angle_rad", "NET-V2-FRAME-REVIT", sourcePath, "frame.revit_frame");
            string location = RequireStringAllowEmpty(rfObj, "location", "NET-V2-FRAME-REVIT", sourcePath, "frame.revit_frame");
            revitFrame = new ProjectedHandoverRevitFrame(rfEpsg, ewFt, nsFt, elevFt, angleRad, location);
        }

        return new ProjectedHandoverFrame(kind, epsg, quantumM, eqTolM, heightBasis, revitFrame);
    }

    private static IReadOnlyList<string> ParseSuppressed(JObject root, string? sourcePath)
    {
        JArray arr = RequireArray(root, "suppressed", "NET-V2-SUPPRESSED", sourcePath);
        List<string> suppressed = new(arr.Count);
        HashSet<string> seen = new(StringComparer.Ordinal);
        for (int i = 0; i < arr.Count; i++)
        {
            string key = RequireNonEmptyStringToken(arr[i], $"suppressed[{i}]", "NET-V2-SUPPRESSED", sourcePath);
            RequireCanonicalToken(key, $"suppressed[{i}]", "NET-V2-SUPPRESSED", sourcePath);
            RejectReservedSeparator(key, $"suppressed[{i}]", sourcePath);

            string? keyKind = ProjectedHandoverV2Contract.KeyKind(key);
            if (keyKind is null || !AllowedSuppressedKinds.Contains(keyKind))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-SUPPRESSED",
                    $"Document '{DescribePath(sourcePath)}' suppressed key '{key}' must use a network-owned kind ({string.Join(", ", PedestrianNetworkV2Contract.SuppressedKinds)}).");
            }

            if (!seen.Add(key))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-SUPPRESSED",
                    $"Document '{DescribePath(sourcePath)}' suppressed contains duplicate key '{key}'.");
            }

            suppressed.Add(key);
        }

        return Array.AsReadOnly(suppressed.ToArray());
    }

    private static IReadOnlyList<PedestrianNetworkV2Level> ParseLevels(
        JObject root,
        HashSet<string> declaredScopeKinds,
        HashSet<string> seenSyncKeys,
        List<CanonicalFacetHasher.HandoverIdElement> idElements,
        string? sourcePath,
        out Dictionary<string, PedestrianNetworkV2Level> levelsById)
    {
        JArray arr = RequireArray(root, "levels", "NET-V2-LEVELS", sourcePath);
        if (arr.Count > 0 && !declaredScopeKinds.Contains("level"))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-SCOPE-KIND",
                $"Document '{DescribePath(sourcePath)}' emits {arr.Count} level(s), but 'level' is not declared in scope.kinds.");
        }

        List<PedestrianNetworkV2Level> levels = new(arr.Count);
        levelsById = new Dictionary<string, PedestrianNetworkV2Level>(StringComparer.Ordinal);
        HashSet<string> seenLevelIdsCaseInsensitive = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < arr.Count; i++)
        {
            string ctx = $"levels[{i}]";
            if (arr[i] is not JObject obj)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-LEVEL",
                    $"Document '{DescribePath(sourcePath)}' {ctx} must be a JSON object.");
            }

            string levelId = RequireNonEmptyString(obj, "level_id", "NET-V2-LEVEL", sourcePath, ctx);
            RequireCanonicalToken(levelId, $"{ctx}.level_id", "NET-V2-LEVEL", sourcePath);
            RejectReservedSeparator(levelId, $"{ctx}.level_id", sourcePath);
            if (!seenLevelIdsCaseInsensitive.Add(levelId))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-DUPLICATE-LEVEL",
                    $"Document '{DescribePath(sourcePath)}' declares duplicate level_id '{levelId}'.");
            }

            string name = RequireNonEmptyString(obj, "name", "NET-V2-LEVEL", sourcePath, ctx);
            string buildingKey = RequireNonEmptyString(obj, "building_key", "NET-V2-LEVEL", sourcePath, ctx);
            long floorOrdinal = RequireExactInt64(obj, "floor_ordinal", "NET-V2-LEVEL", sourcePath, ctx);
            double elevationMeters = RequireFiniteNumber(obj, "elevation_m", "NET-V2-LEVEL", sourcePath, ctx);
            string syncKey = RequireNonEmptyString(obj, "sync_key", "NET-V2-SYNC-KEY", sourcePath, ctx);
            string? adopts = ReadOptionalCanonicalNonEmptyString(obj, "adopts", "NET-V2-LEVEL", sourcePath, ctx);

            JObject syncObj = RequireObject(obj, "sync", "NET-V2-SYNC", sourcePath, ctx);
            ProjectedHandoverSync sync = ParseSync(
                syncObj,
                expectedKind: "level",
                expectedSyncKey: syncKey,
                expectedAdopts: adopts,
                requireTypeFacet: false,
                requireAttrsFacet: false,
                seenSyncKeys,
                sourcePath,
                ctx);

            VerifyExactFacetKeys(sync.GeometryFacet, new[] { "elevation_m" }, "NET-V2-LEVEL-FACET", sourcePath, $"{ctx}.sync.facets.geometry");
            double facetElev = RequireFiniteNumber(sync.GeometryFacet, "elevation_m", "NET-V2-LEVEL-FACET", sourcePath, $"{ctx}.sync.facets.geometry");
            if (Math.Abs(facetElev - elevationMeters) > WireCoordToleranceMeters)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-LEVEL-FACET",
                    $"Document '{DescribePath(sourcePath)}' {ctx} elevation_m ({elevationMeters.ToString(CultureInfo.InvariantCulture)}) disagrees with sync.facets.geometry.elevation_m ({facetElev.ToString(CultureInfo.InvariantCulture)}).");
            }

            PedestrianNetworkV2Level level = new(levelId, name, buildingKey, floorOrdinal, elevationMeters, syncKey, adopts, sync);
            levels.Add(level);
            levelsById[levelId] = level;
            idElements.Add(new CanonicalFacetHasher.HandoverIdElement("level", sync.Key, sync.Hashes));
        }

        return Array.AsReadOnly(levels.ToArray());
    }

    private static IReadOnlyList<PedestrianNetworkV2Node> ParseNodes(
        JObject root,
        HashSet<string> declaredScopeKinds,
        Dictionary<string, PedestrianNetworkV2Level> levelsById,
        HashSet<string> seenSyncKeys,
        List<CanonicalFacetHasher.HandoverIdElement> idElements,
        string? sourcePath,
        out Dictionary<string, PedestrianNetworkV2Node> nodesBySyncKey)
    {
        JArray arr = RequireArray(root, "nodes", "NET-V2-NODES", sourcePath);
        if (arr.Count > 0 && !declaredScopeKinds.Contains("node"))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-SCOPE-KIND",
                $"Document '{DescribePath(sourcePath)}' emits {arr.Count} node(s), but 'node' is not declared in scope.kinds.");
        }

        List<PedestrianNetworkV2Node> nodes = new(arr.Count);
        nodesBySyncKey = new Dictionary<string, PedestrianNetworkV2Node>(StringComparer.Ordinal);
        HashSet<string> seenNodeIds = new(StringComparer.Ordinal);

        for (int i = 0; i < arr.Count; i++)
        {
            string ctx = $"nodes[{i}]";
            if (arr[i] is not JObject obj)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-NODE",
                    $"Document '{DescribePath(sourcePath)}' {ctx} must be a JSON object.");
            }

            string nodeId = RequireNonEmptyString(obj, "node_id", "NET-V2-NODE", sourcePath, ctx);
            RejectReservedSeparator(nodeId, $"{ctx}.node_id", sourcePath);
            if (!seenNodeIds.Add(nodeId))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-DUPLICATE-NODE-ID",
                    $"Document '{DescribePath(sourcePath)}' contains duplicate node_id '{nodeId}' at {ctx}.");
            }

            string syncKey = RequireNonEmptyString(obj, "sync_key", "NET-V2-SYNC-KEY", sourcePath, ctx);
            string kindText = RequireNonEmptyString(obj, "kind", "NET-V2-NODE-KIND", sourcePath, ctx);
            PedestrianNetworkV2NodeKind kind = ParseNodeKind(kindText, ctx, sourcePath);
            long floorOrdinal = RequireExactInt64(obj, "floor_ordinal", "NET-V2-NODE", sourcePath, ctx);
            string levelId = RequireNonEmptyString(obj, "level_id", "NET-V2-LEVEL-REF", sourcePath, ctx);
            RequireCanonicalToken(levelId, $"{ctx}.level_id", "NET-V2-LEVEL-REF", sourcePath);

            if (!levelsById.TryGetValue(levelId, out PedestrianNetworkV2Level? level))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-LEVEL-REF",
                    $"Document '{DescribePath(sourcePath)}' node '{syncKey}' references undeclared level_id '{levelId}'.");
            }

            if (level.FloorOrdinal != floorOrdinal)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-NODE-FLOOR",
                    $"Document '{DescribePath(sourcePath)}' node '{syncKey}' floor_ordinal ({floorOrdinal}) does not match level '{levelId}' floor_ordinal ({level.FloorOrdinal}).");
            }

            ProjectedPoint3D at = ParsePoint3D(
                RequireArray(obj, "at", "NET-V2-NODE", sourcePath, ctx),
                $"{ctx}.at",
                "NET-V2-NODE",
                sourcePath);

            string? poiSymbolId = ReadOptionalNonEmptyString(obj, "poi_symbol_id", "NET-V2-NODE", sourcePath, ctx);

            JObject syncObj = RequireObject(obj, "sync", "NET-V2-SYNC", sourcePath, ctx);
            ProjectedHandoverSync sync = ParseSync(
                syncObj,
                expectedKind: "node",
                expectedSyncKey: syncKey,
                expectedAdopts: null,
                requireTypeFacet: true,
                requireAttrsFacet: true,
                seenSyncKeys,
                sourcePath,
                ctx);

            VerifyExactFacetKeys(sync.GeometryFacet, new[] { "at" }, "NET-V2-NODE-FACET", sourcePath, $"{ctx}.sync.facets.geometry");
            ProjectedPoint3D facetAt = ParsePoint3D(
                RequireArray(sync.GeometryFacet, "at", "NET-V2-NODE-FACET", sourcePath, $"{ctx}.sync.facets.geometry"),
                $"{ctx}.sync.facets.geometry.at",
                "NET-V2-NODE-FACET",
                sourcePath);
            if (!PointsMatch(at, facetAt, WireCoordToleranceMeters))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-NODE-FACET",
                    $"Document '{DescribePath(sourcePath)}' node '{syncKey}' at disagrees with sync.facets.geometry.at.");
            }

            VerifyExactFacetKeys(sync.TypeFacet!, new[] { "node_kind" }, "NET-V2-NODE-FACET", sourcePath, $"{ctx}.sync.facets.type");
            string facetKind = RequireNonEmptyString(sync.TypeFacet!, "node_kind", "NET-V2-NODE-FACET", sourcePath, $"{ctx}.sync.facets.type");
            if (!string.Equals(facetKind, kindText, StringComparison.Ordinal))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-NODE-FACET",
                    $"Document '{DescribePath(sourcePath)}' node '{syncKey}' kind '{kindText}' disagrees with sync.facets.type.node_kind '{facetKind}'.");
            }

            string[] expectedNodeAttrsKeys = poiSymbolId is null
                ? new[] { "floor_ordinal", "level_id" }
                : new[] { "floor_ordinal", "level_id", "poi_symbol_id" };
            VerifyExactFacetKeys(sync.AttrsFacet!, expectedNodeAttrsKeys, "NET-V2-NODE-FACET", sourcePath, $"{ctx}.sync.facets.attrs");
            long facetOrdinal = RequireExactInt64(sync.AttrsFacet!, "floor_ordinal", "NET-V2-NODE-FACET", sourcePath, $"{ctx}.sync.facets.attrs");
            string facetLevelId = RequireNonEmptyString(sync.AttrsFacet!, "level_id", "NET-V2-NODE-FACET", sourcePath, $"{ctx}.sync.facets.attrs");
            string? facetPoi = ReadOptionalNonEmptyString(sync.AttrsFacet!, "poi_symbol_id", "NET-V2-NODE-FACET", sourcePath, $"{ctx}.sync.facets.attrs");
            if (facetOrdinal != floorOrdinal
                || !string.Equals(facetLevelId, levelId, StringComparison.Ordinal)
                || !string.Equals(facetPoi, poiSymbolId, StringComparison.Ordinal))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-NODE-FACET",
                    $"Document '{DescribePath(sourcePath)}' node '{syncKey}' attributes disagree with sync.facets.attrs.");
            }

            PedestrianNetworkV2Node node = new(nodeId, syncKey, kind, floorOrdinal, levelId, at, poiSymbolId, sync);
            nodes.Add(node);
            nodesBySyncKey[syncKey] = node;
            idElements.Add(new CanonicalFacetHasher.HandoverIdElement("node", sync.Key, sync.Hashes));
        }

        return Array.AsReadOnly(nodes.ToArray());
    }

    private static IReadOnlyList<PedestrianNetworkV2Edge> ParseEdges(
        JObject root,
        HashSet<string> declaredScopeKinds,
        Dictionary<string, PedestrianNetworkV2Level> levelsById,
        Dictionary<string, PedestrianNetworkV2Node> nodesBySyncKey,
        HashSet<string> seenSyncKeys,
        List<CanonicalFacetHasher.HandoverIdElement> idElements,
        string? sourcePath)
    {
        JArray arr = RequireArray(root, "edges", "NET-V2-EDGES", sourcePath);
        if (arr.Count > 0 && !declaredScopeKinds.Contains("edge"))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-SCOPE-KIND",
                $"Document '{DescribePath(sourcePath)}' emits {arr.Count} edge(s), but 'edge' is not declared in scope.kinds.");
        }

        List<PedestrianNetworkV2Edge> edges = new(arr.Count);
        HashSet<ulong> seenEdgeIds = new();

        for (int i = 0; i < arr.Count; i++)
        {
            string ctx = $"edges[{i}]";
            if (arr[i] is not JObject obj)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-EDGE",
                    $"Document '{DescribePath(sourcePath)}' {ctx} must be a JSON object.");
            }

            ulong edgeId = RequireUInt64(obj, "edge_id", "NET-V2-EDGE", sourcePath, ctx);
            if (!seenEdgeIds.Add(edgeId))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-DUPLICATE-EDGE-ID",
                    $"Document '{DescribePath(sourcePath)}' contains duplicate edge_id {edgeId} at {ctx}.");
            }

            string syncKey = RequireNonEmptyString(obj, "sync_key", "NET-V2-SYNC-KEY", sourcePath, ctx);
            string fromKey = RequireNonEmptyString(obj, "from", "NET-V2-EDGE-NODE-REF", sourcePath, ctx);
            string fromNodeId = RequireNonEmptyString(obj, "from_node_id", "NET-V2-EDGE-NODE-ID", sourcePath, ctx);
            string toKey = RequireNonEmptyString(obj, "to", "NET-V2-EDGE-NODE-REF", sourcePath, ctx);
            string toNodeId = RequireNonEmptyString(obj, "to_node_id", "NET-V2-EDGE-NODE-ID", sourcePath, ctx);

            if (string.Equals(fromKey, toKey, StringComparison.Ordinal))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-EDGE-SELF-LOOP",
                    $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' cannot connect node '{fromKey}' to itself.");
            }

            if (!nodesBySyncKey.TryGetValue(fromKey, out PedestrianNetworkV2Node? fromNode))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-EDGE-NODE-REF",
                    $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' from='{fromKey}' references a missing or suppressed node.");
            }

            if (!nodesBySyncKey.TryGetValue(toKey, out PedestrianNetworkV2Node? toNode))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-EDGE-NODE-REF",
                    $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' to='{toKey}' references a missing or suppressed node.");
            }

            if (!string.Equals(fromNodeId, fromNode.NodeId, StringComparison.Ordinal))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-EDGE-NODE-ID",
                    $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' from_node_id '{fromNodeId}' does not match node '{fromKey}' node_id '{fromNode.NodeId}'.");
            }

            if (!string.Equals(toNodeId, toNode.NodeId, StringComparison.Ordinal))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-EDGE-NODE-ID",
                    $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' to_node_id '{toNodeId}' does not match node '{toKey}' node_id '{toNode.NodeId}'.");
            }

            string levelId = RequireNonEmptyString(obj, "level_id", "NET-V2-LEVEL-REF", sourcePath, ctx);
            RequireCanonicalToken(levelId, $"{ctx}.level_id", "NET-V2-LEVEL-REF", sourcePath);
            if (!levelsById.TryGetValue(levelId, out PedestrianNetworkV2Level? edgeLevel))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-LEVEL-REF",
                    $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' references undeclared level_id '{levelId}'.");
            }

            PedestrianNetworkV2Node expectedBaseNode = fromNode.FloorOrdinal <= toNode.FloorOrdinal ? fromNode : toNode;
            if (!string.Equals(levelId, expectedBaseNode.LevelId, StringComparison.Ordinal))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-EDGE-LEVEL",
                    $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' level_id '{levelId}' does not match base endpoint level '{expectedBaseNode.LevelId}'.");
            }

            string connectorText = RequireNonEmptyString(obj, "connector", "NET-V2-EDGE-CONNECTOR", sourcePath, ctx);
            PedestrianNetworkV2ConnectorKind connector = ParseConnectorKind(connectorText, ctx, sourcePath);
            bool oneWay = RequireBoolean(obj, "one_way", "NET-V2-EDGE", sourcePath, ctx);
            bool stepFree = RequireBoolean(obj, "step_free", "NET-V2-EDGE", sourcePath, ctx);
            double widthMeters = RequirePositiveFiniteNumber(obj, "width_m", "NET-V2-EDGE", sourcePath, ctx);
            double cost = RequirePositiveFiniteNumber(obj, "cost", "NET-V2-EDGE", sourcePath, ctx);
            bool pinned = RequireBoolean(obj, "pinned", "NET-V2-EDGE", sourcePath, ctx);
            string? revitKey = ReadOptionalNonEmptyString(obj, "revit_key", "NET-V2-EDGE", sourcePath, ctx);

            IReadOnlyList<ProjectedPoint3D> via = ParsePoint3DArray(
                RequireArray(obj, "via", "NET-V2-EDGE", sourcePath, ctx),
                $"{ctx}.via",
                "NET-V2-EDGE",
                sourcePath);

            IReadOnlyList<string> landingHubs = ParseOptionalDistinctStringArray(
                obj,
                "landing_hubs",
                "NET-V2-LANDING-HUB-REF",
                sourcePath,
                ctx);
            foreach (string hubKey in landingHubs)
            {
                if (!nodesBySyncKey.TryGetValue(hubKey, out PedestrianNetworkV2Node? hubNode))
                {
                    throw new ProjectedHandoverV2ValidationException(
                        "NET-V2-LANDING-HUB-REF",
                        $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' landing_hubs references missing or suppressed node '{hubKey}'.");
                }

                if (hubNode.Kind != PedestrianNetworkV2NodeKind.LandingHub)
                {
                    throw new ProjectedHandoverV2ValidationException(
                        "NET-V2-LANDING-HUB-REF",
                        $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' landing_hubs references node '{hubKey}' with kind '{hubNode.Kind}' (expected LandingHub).");
                }
            }

            IReadOnlyList<string> blockedBy = ParseDistinctStringArray(
                RequireArray(obj, "blocked_by", "NET-V2-EDGE", sourcePath, ctx),
                $"{ctx}.blocked_by",
                "NET-V2-EDGE",
                sourcePath);

            JObject syncObj = RequireObject(obj, "sync", "NET-V2-SYNC", sourcePath, ctx);
            ProjectedHandoverSync sync = ParseSync(
                syncObj,
                expectedKind: "edge",
                expectedSyncKey: syncKey,
                expectedAdopts: null,
                requireTypeFacet: true,
                requireAttrsFacet: true,
                seenSyncKeys,
                sourcePath,
                ctx);

            // Validate edge sync.facets.geometry against endpoint nodes, via waypoints, and width_m.
            VerifyExactFacetKeys(sync.GeometryFacet, new[] { "pts", "via", "width_m" }, "NET-V2-EDGE-FACET", sourcePath, $"{ctx}.sync.facets.geometry");
            JArray ptsArr = RequireArray(sync.GeometryFacet, "pts", "NET-V2-EDGE-GEOM", sourcePath, $"{ctx}.sync.facets.geometry");
            if (ptsArr.Count != 2)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-EDGE-GEOM",
                    $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' sync.facets.geometry.pts must contain exactly 2 points.");
            }

            ProjectedPoint3D facetP0 = ParsePoint3D(
                ptsArr[0] as JArray ?? throw new ProjectedHandoverV2ValidationException("NET-V2-EDGE-GEOM", $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' pts[0] must be a 3-number array."),
                $"{ctx}.sync.facets.geometry.pts[0]",
                "NET-V2-EDGE-GEOM",
                sourcePath);
            ProjectedPoint3D facetP1 = ParsePoint3D(
                ptsArr[1] as JArray ?? throw new ProjectedHandoverV2ValidationException("NET-V2-EDGE-GEOM", $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' pts[1] must be a 3-number array."),
                $"{ctx}.sync.facets.geometry.pts[1]",
                "NET-V2-EDGE-GEOM",
                sourcePath);

            PedestrianNetworkV2Level fromLevel = levelsById[fromNode.LevelId];
            PedestrianNetworkV2Level toLevel = levelsById[toNode.LevelId];
            double expectedFromH = (fromLevel.ElevationMeters + fromNode.At.HeightAboveLevelMeters) - edgeLevel.ElevationMeters;
            double expectedToH = (toLevel.ElevationMeters + toNode.At.HeightAboveLevelMeters) - edgeLevel.ElevationMeters;
            if (Math.Abs(facetP0.EastingMeters - fromNode.At.EastingMeters) > WireCoordToleranceMeters
                || Math.Abs(facetP0.NorthingMeters - fromNode.At.NorthingMeters) > WireCoordToleranceMeters
                || Math.Abs(facetP0.HeightAboveLevelMeters - expectedFromH) > EdgeEndpointHeightToleranceMeters
                || Math.Abs(facetP1.EastingMeters - toNode.At.EastingMeters) > WireCoordToleranceMeters
                || Math.Abs(facetP1.NorthingMeters - toNode.At.NorthingMeters) > WireCoordToleranceMeters
                || Math.Abs(facetP1.HeightAboveLevelMeters - expectedToH) > EdgeEndpointHeightToleranceMeters)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-EDGE-GEOM",
                    $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' sync.facets.geometry.pts disagrees with its endpoint nodes' projected coordinates or level-relative heights.");
            }

            IReadOnlyList<ProjectedPoint3D> facetVia = ParsePoint3DArray(
                RequireArray(sync.GeometryFacet, "via", "NET-V2-EDGE-FACET", sourcePath, $"{ctx}.sync.facets.geometry"),
                $"{ctx}.sync.facets.geometry.via",
                "NET-V2-EDGE-FACET",
                sourcePath);
            if (facetVia.Count != via.Count)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-EDGE-FACET",
                    $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' sync.facets.geometry.via length ({facetVia.Count}) disagrees with via ({via.Count}).");
            }

            for (int v = 0; v < via.Count; v++)
            {
                if (!PointsMatch(via[v], facetVia[v], WireCoordToleranceMeters))
                {
                    throw new ProjectedHandoverV2ValidationException(
                        "NET-V2-EDGE-FACET",
                        $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' via[{v}] disagrees with sync.facets.geometry.via[{v}].");
                }
            }

            double facetWidth = RequirePositiveFiniteNumber(sync.GeometryFacet, "width_m", "NET-V2-EDGE-FACET", sourcePath, $"{ctx}.sync.facets.geometry");
            if (Math.Abs(facetWidth - widthMeters) > WireCoordToleranceMeters)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-EDGE-FACET",
                    $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' width_m disagrees with sync.facets.geometry.width_m.");
            }

            // Validate edge sync.facets.type.
            VerifyExactFacetKeys(sync.TypeFacet!, new[] { "connector", "one_way", "step_free" }, "NET-V2-EDGE-FACET", sourcePath, $"{ctx}.sync.facets.type");
            string facetConnector = RequireNonEmptyString(sync.TypeFacet!, "connector", "NET-V2-EDGE-FACET", sourcePath, $"{ctx}.sync.facets.type");
            bool facetOneWay = RequireBoolean(sync.TypeFacet!, "one_way", "NET-V2-EDGE-FACET", sourcePath, $"{ctx}.sync.facets.type");
            bool facetStepFree = RequireBoolean(sync.TypeFacet!, "step_free", "NET-V2-EDGE-FACET", sourcePath, $"{ctx}.sync.facets.type");
            if (!string.Equals(facetConnector, connectorText, StringComparison.Ordinal)
                || facetOneWay != oneWay
                || facetStepFree != stepFree)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-EDGE-FACET",
                    $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' type fields disagree with sync.facets.type.");
            }

            // Validate edge sync.facets.attrs (matching Rust f64::round() -> AwayFromZero for cost_permille).
            List<string> expectedAttrKeys = new() { "blocked_by", "cost_permille", "from", "pinned", "to" };
            if (landingHubs.Count > 0)
            {
                expectedAttrKeys.Add("landing_hubs");
            }

            if (revitKey is not null)
            {
                expectedAttrKeys.Add("revit_key");
            }

            VerifyExactFacetKeys(sync.AttrsFacet!, expectedAttrKeys, "NET-V2-EDGE-FACET", sourcePath, $"{ctx}.sync.facets.attrs");
            IReadOnlyList<string> facetBlockedBy = ParseDistinctStringArray(
                RequireArray(sync.AttrsFacet!, "blocked_by", "NET-V2-EDGE-FACET", sourcePath, $"{ctx}.sync.facets.attrs"),
                $"{ctx}.sync.facets.attrs.blocked_by",
                "NET-V2-EDGE-FACET",
                sourcePath);
            long facetCostPermille = RequireExactInt64(sync.AttrsFacet!, "cost_permille", "NET-V2-EDGE-FACET", sourcePath, $"{ctx}.sync.facets.attrs");
            long expectedCostPermille = (long)Math.Round(cost * 1000.0d, MidpointRounding.AwayFromZero);
            string facetFrom = RequireNonEmptyString(sync.AttrsFacet!, "from", "NET-V2-EDGE-FACET", sourcePath, $"{ctx}.sync.facets.attrs");
            string facetTo = RequireNonEmptyString(sync.AttrsFacet!, "to", "NET-V2-EDGE-FACET", sourcePath, $"{ctx}.sync.facets.attrs");
            bool facetPinned = RequireBoolean(sync.AttrsFacet!, "pinned", "NET-V2-EDGE-FACET", sourcePath, $"{ctx}.sync.facets.attrs");
            IReadOnlyList<string> facetLandingHubs = ParseOptionalDistinctStringArray(
                sync.AttrsFacet!,
                "landing_hubs",
                "NET-V2-EDGE-FACET",
                sourcePath,
                $"{ctx}.sync.facets.attrs");
            string? facetRevitKey = ReadOptionalNonEmptyString(sync.AttrsFacet!, "revit_key", "NET-V2-EDGE-FACET", sourcePath, $"{ctx}.sync.facets.attrs");

            if (!facetBlockedBy.SequenceEqual(blockedBy, StringComparer.Ordinal)
                || facetCostPermille != expectedCostPermille
                || !string.Equals(facetFrom, fromKey, StringComparison.Ordinal)
                || !string.Equals(facetTo, toKey, StringComparison.Ordinal)
                || facetPinned != pinned
                || !facetLandingHubs.SequenceEqual(landingHubs, StringComparer.Ordinal)
                || !string.Equals(facetRevitKey, revitKey, StringComparison.Ordinal))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-EDGE-FACET",
                    $"Document '{DescribePath(sourcePath)}' edge '{syncKey}' attributes disagree with sync.facets.attrs.");
            }

            PedestrianNetworkV2Edge edge = new(
                edgeId,
                syncKey,
                fromKey,
                fromNodeId,
                toKey,
                toNodeId,
                levelId,
                connector,
                oneWay,
                stepFree,
                widthMeters,
                cost,
                pinned,
                revitKey,
                via,
                landingHubs,
                blockedBy,
                sync);
            edges.Add(edge);
            idElements.Add(new CanonicalFacetHasher.HandoverIdElement("edge", sync.Key, sync.Hashes));
        }

        return Array.AsReadOnly(edges.ToArray());
    }

    private static ProjectedHandoverSync ParseSync(
        JObject syncObj,
        string expectedKind,
        string expectedSyncKey,
        string? expectedAdopts,
        bool requireTypeFacet,
        bool requireAttrsFacet,
        HashSet<string> seenSyncKeys,
        string? sourcePath,
        string ctx)
    {
        RequireCanonicalToken(expectedSyncKey, $"{ctx}.sync_key", "NET-V2-SYNC-KEY", sourcePath);
        RejectReservedSeparator(expectedSyncKey, $"{ctx}.sync_key", sourcePath);

        string key = RequireNonEmptyString(syncObj, "key", "NET-V2-SYNC-KEY", sourcePath, $"{ctx}.sync");
        RequireCanonicalToken(key, $"{ctx}.sync.key", "NET-V2-SYNC-KEY", sourcePath);
        RejectReservedSeparator(key, $"{ctx}.sync.key", sourcePath);

        if (!string.Equals(key, expectedSyncKey, StringComparison.Ordinal))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-SYNC-KEY",
                $"Document '{DescribePath(sourcePath)}' {ctx} sync.key '{key}' does not match sync_key '{expectedSyncKey}'.");
        }

        if (!string.Equals(ProjectedHandoverV2Contract.KeyKind(key), expectedKind, StringComparison.Ordinal))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-SYNC-KEY",
                $"Document '{DescribePath(sourcePath)}' {ctx} sync.key '{key}' must start with '{expectedKind}:<id>'.");
        }

        if (!seenSyncKeys.Add(key))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-DUPLICATE-KEY",
                $"Document '{DescribePath(sourcePath)}' contains duplicate sync_key '{key}' at {ctx}.");
        }

        string steward = RequireNonEmptyString(syncObj, "steward", "NET-V2-SYNC-STEWARD", sourcePath, $"{ctx}.sync");
        string expectedSteward = string.Equals(expectedKind, "level", StringComparison.Ordinal)
            ? ProjectedHandoverV2Contract.StewardRevit
            : ProjectedHandoverV2Contract.StewardKanizu;
        if (!string.Equals(steward, expectedSteward, StringComparison.Ordinal))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-SYNC-STEWARD",
                $"Document '{DescribePath(sourcePath)}' {expectedKind} '{key}' must declare steward '{expectedSteward}' (found '{steward}').");
        }

        string? adopts = ReadOptionalCanonicalNonEmptyString(syncObj, "adopts", "NET-V2-SYNC-ADOPTS", sourcePath, $"{ctx}.sync");
        if (!string.Equals(adopts, expectedAdopts, StringComparison.Ordinal))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-SYNC-ADOPTS",
                $"Document '{DescribePath(sourcePath)}' {expectedKind} '{key}' sync.adopts ('{adopts ?? ""}') disagrees with expected adopts ('{expectedAdopts ?? ""}').");
        }

        Dictionary<string, string> seen = new(StringComparer.Ordinal);
        if (syncObj.TryGetValue("seen", StringComparison.Ordinal, out JToken? seenToken)
            && seenToken is not null
            && seenToken.Type != JTokenType.Null)
        {
            if (seenToken is not JObject seenObj)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-SYNC-SEEN",
                    $"Document '{DescribePath(sourcePath)}' element '{key}' sync.seen must be an object.");
            }

            foreach (JProperty prop in seenObj.Properties())
            {
                if (!AllowedFacetNames.Contains(prop.Name))
                {
                    throw new ProjectedHandoverV2ValidationException(
                        "NET-V2-SYNC-SEEN",
                        $"Document '{DescribePath(sourcePath)}' element '{key}' sync.seen contains unsupported facet '{prop.Name}'.");
                }

                string h = RequireNonEmptyStringToken(prop.Value, $"{ctx}.sync.seen.{prop.Name}", "NET-V2-SYNC-SEEN", sourcePath);
                if (!CanonicalFacetHasher.IsValidFacetHash(h))
                {
                    throw new ProjectedHandoverV2ValidationException(
                        "NET-V2-SYNC-SEEN",
                        $"Document '{DescribePath(sourcePath)}' element '{key}' sync.seen.{prop.Name}='{h}' is not a valid 16-hex facet hash.");
                }

                seen[prop.Name] = h;
            }
        }

        JObject facetsObj = RequireObject(syncObj, "facets", "NET-V2-FACETS", sourcePath, $"{ctx}.sync");
        foreach (JProperty prop in facetsObj.Properties())
        {
            if (!AllowedFacetNames.Contains(prop.Name))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-FACETS",
                    $"Document '{DescribePath(sourcePath)}' element '{key}' sync.facets contains unknown facet '{prop.Name}'.");
            }
        }

        JObject geometryFacet = RequireObject(facetsObj, "geometry", "NET-V2-FACETS", sourcePath, $"{ctx}.sync.facets");
        JObject? typeFacet = ReadOptionalObject(facetsObj, "type", "NET-V2-FACETS", sourcePath, $"{ctx}.sync.facets");
        JObject? attrsFacet = ReadOptionalObject(facetsObj, "attrs", "NET-V2-FACETS", sourcePath, $"{ctx}.sync.facets");
        JObject? railsFacet = ReadOptionalObject(facetsObj, "rails", "NET-V2-FACETS", sourcePath, $"{ctx}.sync.facets");

        if (railsFacet is not null)
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-FACETS",
                $"Document '{DescribePath(sourcePath)}' {expectedKind} '{key}' must not carry a rails facet.");
        }

        if (requireTypeFacet != (typeFacet is not null))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-FACETS",
                requireTypeFacet
                    ? $"Document '{DescribePath(sourcePath)}' {expectedKind} '{key}' is missing required sync.facets.type."
                    : $"Document '{DescribePath(sourcePath)}' {expectedKind} '{key}' must not carry sync.facets.type.");
        }

        if (requireAttrsFacet != (attrsFacet is not null))
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-FACETS",
                requireAttrsFacet
                    ? $"Document '{DescribePath(sourcePath)}' {expectedKind} '{key}' is missing required sync.facets.attrs."
                    : $"Document '{DescribePath(sourcePath)}' {expectedKind} '{key}' must not carry sync.facets.attrs.");
        }

        JObject hashesObj = RequireObject(syncObj, "hashes", "NET-V2-HASH", sourcePath, $"{ctx}.sync");
        Dictionary<string, string> hashes = new(StringComparer.Ordinal);
        foreach (JProperty prop in hashesObj.Properties())
        {
            if (!AllowedFacetNames.Contains(prop.Name))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-HASH",
                    $"Document '{DescribePath(sourcePath)}' element '{key}' sync.hashes contains unknown facet '{prop.Name}'.");
            }

            string suppliedHash = RequireNonEmptyStringToken(prop.Value, $"{ctx}.sync.hashes.{prop.Name}", "NET-V2-HASH", sourcePath);
            if (!CanonicalFacetHasher.IsValidFacetHash(suppliedHash))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-HASH",
                    $"Document '{DescribePath(sourcePath)}' element '{key}' sync.hashes.{prop.Name}='{suppliedHash}' must be 16 lowercase hex characters.");
            }

            hashes[prop.Name] = suppliedHash;
        }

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

        if (presentFacets.Count != hashes.Count)
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-HASH-MISMATCH",
                $"Document '{DescribePath(sourcePath)}' element '{key}' sync.hashes keys ({string.Join(",", hashes.Keys)}) do not match sync.facets keys ({string.Join(",", presentFacets.Keys)}).");
        }

        foreach (KeyValuePair<string, JObject> facetEntry in presentFacets)
        {
            if (!hashes.TryGetValue(facetEntry.Key, out string? suppliedHash))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-HASH-MISMATCH",
                    $"Document '{DescribePath(sourcePath)}' element '{key}' is missing sync.hashes.{facetEntry.Key}.");
            }

            string computedHash;
            try
            {
                computedHash = CanonicalFacetHasher.HashFacet(facetEntry.Value);
            }
            catch (Exception ex)
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-CANON",
                    $"Document '{DescribePath(sourcePath)}' element '{key}' facet '{facetEntry.Key}' failed canonical hashing: {ex.Message}",
                    ex);
            }

            if (!string.Equals(suppliedHash, computedHash, StringComparison.Ordinal))
            {
                throw new ProjectedHandoverV2ValidationException(
                    "NET-V2-HASH-MISMATCH",
                    $"Document '{DescribePath(sourcePath)}' element '{key}' facet '{facetEntry.Key}' hash '{suppliedHash}' does not match recomputed canonical hash '{computedHash}'.");
            }
        }

        return new ProjectedHandoverSync(
            key,
            steward,
            adopts,
            new ReadOnlyDictionary<string, string>(seen),
            geometryFacet,
            typeFacet,
            attrsFacet,
            railsFacet: null,
            new ReadOnlyDictionary<string, string>(hashes));
    }

    private static PedestrianNetworkV2NodeKind ParseNodeKind(string value, string ctx, string? sourcePath) =>
        value switch
        {
            "walk" => PedestrianNetworkV2NodeKind.Walk,
            "connector_portal" => PedestrianNetworkV2NodeKind.ConnectorPortal,
            "landing_hub" => PedestrianNetworkV2NodeKind.LandingHub,
            _ => throw new ProjectedHandoverV2ValidationException(
                "NET-V2-NODE-KIND",
                $"Document '{DescribePath(sourcePath)}' {ctx}.kind '{value}' is unsupported (expected one of: {string.Join(", ", PedestrianNetworkV2Contract.ValidNodeKinds)})."),
        };

    private static PedestrianNetworkV2ConnectorKind ParseConnectorKind(string value, string ctx, string? sourcePath) =>
        value switch
        {
            "walk" => PedestrianNetworkV2ConnectorKind.Walk,
            "elevator" => PedestrianNetworkV2ConnectorKind.Elevator,
            "escalator" => PedestrianNetworkV2ConnectorKind.Escalator,
            "stairs" => PedestrianNetworkV2ConnectorKind.Stairs,
            "ramp" => PedestrianNetworkV2ConnectorKind.Ramp,
            "movingwalkway" => PedestrianNetworkV2ConnectorKind.MovingWalkway,
            _ => throw new ProjectedHandoverV2ValidationException(
                "NET-V2-EDGE-CONNECTOR",
                $"Document '{DescribePath(sourcePath)}' {ctx}.connector '{value}' is unsupported (expected one of: {string.Join(", ", PedestrianNetworkV2Contract.ValidConnectorKinds)})."),
        };

    private static bool RevitFramesMatch(ProjectedHandoverRevitFrame? a, ProjectedHandoverRevitFrame? b)
    {
        if (a is null && b is null)
        {
            return true;
        }

        if (a is null || b is null)
        {
            return false;
        }

        return a.Epsg == b.Epsg
            && Math.Abs(a.EastWestFeet - b.EastWestFeet) <= RevitFrameTolerance
            && Math.Abs(a.NorthSouthFeet - b.NorthSouthFeet) <= RevitFrameTolerance
            && Math.Abs(a.ElevationFeet - b.ElevationFeet) <= RevitFrameTolerance
            && Math.Abs(a.AngleRadians - b.AngleRadians) <= RevitFrameTolerance
            && string.Equals(a.Location, b.Location, StringComparison.Ordinal);
    }

    private static bool PointsMatch(ProjectedPoint3D a, ProjectedPoint3D b, double tol) =>
        Math.Abs(a.EastingMeters - b.EastingMeters) <= tol
        && Math.Abs(a.NorthingMeters - b.NorthingMeters) <= tol
        && Math.Abs(a.HeightAboveLevelMeters - b.HeightAboveLevelMeters) <= tol;

    private static void VerifyExactFacetKeys(
        JObject facet,
        IEnumerable<string> expectedKeys,
        string code,
        string? sourcePath,
        string ctx)
    {
        HashSet<string> expected = new(expectedKeys, StringComparer.Ordinal);
        HashSet<string> actual = new(facet.Properties().Select(p => p.Name), StringComparer.Ordinal);
        if (!expected.SetEquals(actual))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {ctx} keys [{string.Join(", ", actual.OrderBy(x => x, StringComparer.Ordinal))}] do not match expected keys [{string.Join(", ", expected.OrderBy(x => x, StringComparer.Ordinal))}].");
        }
    }

    private static ProjectedPoint3D ParsePoint3D(JArray arr, string fieldPath, string code, string? sourcePath)
    {
        if (arr.Count != 3)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {fieldPath} must be a 3-element [E, N, h] array (found {arr.Count}).");
        }

        double e = RequireFiniteNumberToken(arr[0], $"{fieldPath}[0]", code, sourcePath);
        double n = RequireFiniteNumberToken(arr[1], $"{fieldPath}[1]", code, sourcePath);
        double h = RequireFiniteNumberToken(arr[2], $"{fieldPath}[2]", code, sourcePath);
        return new ProjectedPoint3D(e, n, h);
    }

    private static IReadOnlyList<ProjectedPoint3D> ParsePoint3DArray(JArray arr, string fieldPath, string code, string? sourcePath)
    {
        if (arr.Count == 0)
        {
            return Array.Empty<ProjectedPoint3D>();
        }

        ProjectedPoint3D[] points = new ProjectedPoint3D[arr.Count];
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i] is not JArray ptArr)
            {
                throw new ProjectedHandoverV2ValidationException(
                    code,
                    $"Document '{DescribePath(sourcePath)}' {fieldPath}[{i}] must be a 3-element [E, N, h] array.");
            }

            points[i] = ParsePoint3D(ptArr, $"{fieldPath}[{i}]", code, sourcePath);
        }

        return Array.AsReadOnly(points);
    }

    private static IReadOnlyList<string> ParseOptionalDistinctStringArray(
        JObject parent,
        string name,
        string code,
        string? sourcePath,
        string ctx)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token)
            || token is null
            || token.Type == JTokenType.Null)
        {
            return Array.Empty<string>();
        }

        if (token is not JArray arr)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {ctx}.{name} must be a JSON array when present.");
        }

        return ParseDistinctStringArray(arr, $"{ctx}.{name}", code, sourcePath);
    }

    private static IReadOnlyList<string> ParseDistinctStringArray(JArray arr, string fieldPath, string code, string? sourcePath)
    {
        if (arr.Count == 0)
        {
            return Array.Empty<string>();
        }

        string[] result = new string[arr.Count];
        HashSet<string> seen = new(StringComparer.Ordinal);
        for (int i = 0; i < arr.Count; i++)
        {
            string val = RequireNonEmptyStringToken(arr[i], $"{fieldPath}[{i}]", code, sourcePath);
            if (!seen.Add(val))
            {
                throw new ProjectedHandoverV2ValidationException(
                    code,
                    $"Document '{DescribePath(sourcePath)}' {fieldPath} contains duplicate value '{val}'.");
            }

            result[i] = val;
        }

        return Array.AsReadOnly(result);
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
                        "NET-V2-NON-FINITE",
                        $"Document '{DescribePath(sourcePath)}' contains non-finite number at '{path}'.");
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

    private static void RequireCanonicalToken(string value, string fieldPath, string code, string? sourcePath)
    {
        if (value.Length == 0 || char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[value.Length - 1]))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {fieldPath} '{value}' must not have leading or trailing whitespace.");
        }

        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i]))
            {
                throw new ProjectedHandoverV2ValidationException(
                    code,
                    $"Document '{DescribePath(sourcePath)}' {fieldPath} contains a control character.");
            }
        }
    }

    private static void RejectReservedSeparator(string value, string fieldPath, string? sourcePath)
    {
        if (value.IndexOf(ProjectedHandoverV2Contract.ReservedHostSeparator, StringComparison.Ordinal) >= 0)
        {
            throw new ProjectedHandoverV2ValidationException(
                "NET-V2-RESERVED-TOKEN",
                $"Document '{DescribePath(sourcePath)}' {fieldPath} '{value}' cannot contain reserved separator '{ProjectedHandoverV2Contract.ReservedHostSeparator}'.");
        }
    }

    private static JObject RequireObject(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token) || token is not JObject obj)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be a JSON object.");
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
                $"Document '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be a JSON object when present.");
        }

        return obj;
    }

    private static JArray RequireArray(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token) || token is not JArray arr)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be a JSON array.");
        }

        return arr;
    }

    private static string RequireNonEmptyString(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' is missing required string field '{FormatFieldPath(ctx, name)}'.");
        }

        return RequireNonEmptyStringToken(token, FormatFieldPath(ctx, name), code, sourcePath);
    }

    private static string RequireNonEmptyStringToken(JToken token, string fieldPath, string code, string? sourcePath)
    {
        if (token.Type != JTokenType.String)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {fieldPath} must be a string (found {token.Type}).");
        }

        string value = token.Value<string>() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {fieldPath} must be a non-empty string.");
        }

        return value;
    }

    private static string RequireStringAllowEmpty(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token) || token.Type != JTokenType.String)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be a string.");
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
                $"Document '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be a string or null (found {token.Type}).");
        }

        return token.Value<string>();
    }

    private static string? ReadOptionalNonEmptyString(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        string? value = ReadOptionalString(parent, name, code, sourcePath, ctx);
        if (value is not null && string.IsNullOrWhiteSpace(value))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be non-empty when present.");
        }

        return value;
    }

    private static string? ReadOptionalCanonicalNonEmptyString(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        string? value = ReadOptionalNonEmptyString(parent, name, code, sourcePath, ctx);
        if (value is not null)
        {
            RequireCanonicalToken(value, FormatFieldPath(ctx, name), code, sourcePath);
        }

        return value;
    }

    private static bool RequireBoolean(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token) || token.Type != JTokenType.Boolean)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be a boolean.");
        }

        return token.Value<bool>();
    }

    private static int RequireExactInt32(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        long value = RequireExactInt64(parent, name, code, sourcePath, ctx);
        if (value < int.MinValue || value > int.MaxValue)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)}={value} is out of Int32 range.");
        }

        return (int)value;
    }

    private static long RequireExactInt64(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token) || token.Type != JTokenType.Integer)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be an integer.");
        }

        string text = ((JValue)token).ToString(CultureInfo.InvariantCulture);
        if (!long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)}={text} is out of Int64 range.");
        }

        return value;
    }

    private static uint RequireUInt32(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token) || token.Type != JTokenType.Integer)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be a non-negative integer.");
        }

        string text = ((JValue)token).ToString(CultureInfo.InvariantCulture);
        if (!uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out uint value))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)}={text} is out of UInt32 range.");
        }

        return value;
    }

    private static ulong RequireUInt64(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token) || token.Type != JTokenType.Integer)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} must be a non-negative integer.");
        }

        string text = ((JValue)token).ToString(CultureInfo.InvariantCulture);
        if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong value))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)}={text} is out of UInt64 range.");
        }

        return value;
    }

    private static double RequireFiniteNumber(JObject parent, string name, string code, string? sourcePath, string? ctx = null)
    {
        if (!parent.TryGetValue(name, StringComparison.Ordinal, out JToken? token))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' is missing required number '{FormatFieldPath(ctx, name)}'.");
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
                $"Document '{DescribePath(sourcePath)}' {FormatFieldPath(ctx, name)} ({value.ToString(CultureInfo.InvariantCulture)}) must be strictly positive.");
        }

        return value;
    }

    private static double RequireFiniteNumberToken(JToken token, string fieldPath, string code, string? sourcePath)
    {
        if (token.Type != JTokenType.Integer && token.Type != JTokenType.Float)
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {fieldPath} must be a finite JSON number (found {token.Type}).");
        }

        double value = token.Value<double>();
        if (!IsFinite(value))
        {
            throw new ProjectedHandoverV2ValidationException(
                code,
                $"Document '{DescribePath(sourcePath)}' {fieldPath} must be a finite number.");
        }

        return value;
    }

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private static string DescribePath(string? sourcePath) =>
        string.IsNullOrWhiteSpace(sourcePath) ? "<memory>" : sourcePath!;

    private static string FormatFieldPath(string? ctx, string name) =>
        string.IsNullOrWhiteSpace(ctx) ? name : $"{ctx}.{name}";
}
