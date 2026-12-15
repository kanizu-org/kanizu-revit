using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Xml;
using System.Xml.Linq;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Union;
using RevitGeoSuite.Core.Plateau.Codelists;
using RevitGeoSuite.Core.Plateau.Schema;

namespace RevitGeoSuite.PlateauImport;

public sealed class CityGmlParser
{
    private static readonly SupportedFeatureDescriptor[] SupportedFeatures =
    {
        new SupportedFeatureDescriptor(PlateauConstants.BuildingNamespace, PlateauFeatureType.Building, "Building"),
        new SupportedFeatureDescriptor(PlateauConstants.BridgeNamespace, PlateauFeatureType.Bridge, "Bridge", "BridgePart", "BridgeConstructionElement"),
        new SupportedFeatureDescriptor(PlateauConstants.TransportationNamespace, PlateauFeatureType.Road, "Road", "TrafficArea", "AuxiliaryTrafficArea"),
        new SupportedFeatureDescriptor(PlateauConstants.VegetationNamespace, PlateauFeatureType.Vegetation, "SolitaryVegetationObject", "PlantCover"),
        new SupportedFeatureDescriptor(PlateauConstants.ReliefNamespace, PlateauFeatureType.Relief, "ReliefFeature", "TINRelief", "MassPointRelief", "BreaklineRelief"),
        new SupportedFeatureDescriptor(PlateauConstants.LandUseNamespace, PlateauFeatureType.LandUse, "LandUse"),
        new SupportedFeatureDescriptor(PlateauConstants.TransportationNamespace, PlateauFeatureType.Railway, "Railway"),
        new SupportedFeatureDescriptor(PlateauConstants.WaterBodyNamespace, PlateauFeatureType.WaterBody, "WaterBody", "WaterSurface", "WaterGroundSurface", "WaterClosureSurface"),
        new SupportedFeatureDescriptor(PlateauConstants.TransportationNamespace, PlateauFeatureType.Square, "Square"),
        new SupportedFeatureDescriptor(PlateauConstants.CityFurnitureNamespace, PlateauFeatureType.CityFurniture, "CityFurniture")
    };
    private static readonly Dictionary<XName, int> SupportedFeatureIndex = BuildSupportedFeatureIndex();
    private static readonly HashSet<string> SupportedNamespaces = BuildSupportedNamespaces();

    private readonly ConcurrentDictionary<string, CodelistRegistry?> codelistCache =
        new ConcurrentDictionary<string, CodelistRegistry?>(StringComparer.OrdinalIgnoreCase);
    private readonly CodelistReader codelistReader = new CodelistReader();

    public PlateauCityModel ParseFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("CityGML file path cannot be empty.", nameof(filePath));
        }

        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("CityGML file could not be found.", filePath);
        }

        using FileStream stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        string srsName = ReadSpatialReference(stream, filePath);
        stream.Position = 0;

        int? epsgCode = PlateauSchemaHelper.TryExtractEpsgCode(srsName, out int parsedEpsg)
            ? parsedEpsg
            : null;

        string tileId = PlateauSchemaHelper.TryExtractTileIdFromPath(filePath)
            ?? Path.GetFileNameWithoutExtension(filePath)
            ?? string.Empty;

        // Only the finished features and the current supported subtree stay in memory.
        FeatureCollector collector = new FeatureCollector();
        using (XmlReader reader = CreateReader(stream, filePath))
        {
            reader.Read();
            while (!reader.EOF)
            {
                if (reader.NodeType == XmlNodeType.Element
                    && SupportedNamespaces.Contains(reader.NamespaceURI)
                    && SupportedFeatureIndex.ContainsKey(XName.Get(reader.LocalName, reader.NamespaceURI)))
                {
                    XElement featureElement = (XElement)XNode.ReadFrom(reader);
                    ParseFeatureSubtree(featureElement, filePath, tileId, epsgCode, collector);
                    continue;
                }

                reader.Read();
            }
        }

        List<PlateauContextFeature> features = collector.Complete(out HashSet<PlateauFeatureType> rejected);
        return new PlateauCityModel
        {
            SourcePath = filePath,
            SrsName = PlateauSchemaHelper.NormalizeSrsName(srsName),
            EpsgCode = epsgCode,
            FileTileId = PlateauSchemaHelper.TryExtractTileIdFromPath(filePath),
            RejectedFeatureTypes = rejected,
            Features = features
        };
    }

    // Same reader settings as XDocument.Load(string).
    private static XmlReader CreateReader(Stream stream, string filePath)
    {
        XmlReaderSettings settings = new XmlReaderSettings
        {
            IgnoreWhitespace = true,
            DtdProcessing = DtdProcessing.Parse,
            MaxCharactersFromEntities = 10_000_000L,
            CloseInput = false
        };
        return XmlReader.Create(stream, settings, filePath);
    }

    // The root srsName wins; otherwise the first envelope with a nonblank srsName,
    // wherever it is in the document.
    private static string ReadSpatialReference(Stream stream, string filePath)
    {
        using XmlReader reader = CreateReader(stream, filePath);
        reader.MoveToContent();
        string? rootSrsName = reader.NodeType == XmlNodeType.Element ? reader.GetAttribute("srsName", string.Empty) : null;
        if (!string.IsNullOrWhiteSpace(rootSrsName))
        {
            return rootSrsName!;
        }

        string envelopeSrsName = string.Empty;
        do
        {
            if (reader.NodeType == XmlNodeType.Element
                && reader.LocalName == "Envelope"
                && reader.NamespaceURI == PlateauConstants.GmlNamespace.NamespaceName)
            {
                envelopeSrsName = reader.GetAttribute("srsName", string.Empty) ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(envelopeSrsName))
                {
                    break;
                }
            }
        }
        while (reader.Read());

        return envelopeSrsName;
    }

    // Parses one outermost supported feature and every supported feature nested in it.
    // Features are bucketed by descriptor so the result keeps whole-document order.
    private void ParseFeatureSubtree(XElement subtreeRoot, string filePath, string tileId, int? epsgCode, FeatureCollector collector)
    {
        XNamespace gml = PlateauConstants.GmlNamespace;
        List<(XElement Element, int Ordinal)>?[] matchedElements = new List<(XElement, int)>?[SupportedFeatures.Length];
        foreach (XElement element in subtreeRoot.DescendantsAndSelf())
        {
            if (SupportedFeatureIndex.TryGetValue(element.Name, out int index))
            {
                (matchedElements[index] ??= new List<(XElement, int)>()).Add((element, collector.NextOrdinal()));
            }
        }

        Dictionary<XElement, RoadChildSummary> roadChildSummaries = new Dictionary<XElement, RoadChildSummary>();
        HashSet<XElement> consumedSidewalkAreas = new HashSet<XElement>();
        for (int descriptorIndex = 0; descriptorIndex < SupportedFeatures.Length; descriptorIndex++)
        {
            List<(XElement Element, int Ordinal)>? elements = matchedElements[descriptorIndex];
            if (elements is null)
            {
                continue;
            }

            SupportedFeatureDescriptor descriptor = SupportedFeatures[descriptorIndex];
            if (descriptor.FeatureType == PlateauFeatureType.Road)
            {
                foreach ((XElement element, int ordinal) in elements)
                {
                    if (!string.Equals(element.Name.LocalName, "Road", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!GetRoadChildSummary(element, descriptor.Namespace, roadChildSummaries).HasChildTrafficAreas)
                    {
                        continue;
                    }

                    collector.Add(descriptorIndex, FeatureCollector.SidewalkGroupPhase, ordinal,
                        rejected => ParseRoadSidewalkGroup(element, descriptor.Namespace, gml, filePath, tileId, epsgCode, consumedSidewalkAreas, rejected));
                }
            }

            foreach ((XElement element, int ordinal) in elements)
            {
                if (consumedSidewalkAreas.Contains(element))
                {
                    continue;
                }

                if (ShouldSkipFeatureElement(descriptor.FeatureType, descriptor.Namespace, element.Name.LocalName, element, roadChildSummaries))
                {
                    continue;
                }

                collector.Add(descriptorIndex, FeatureCollector.FeaturePhase, ordinal, rejected =>
                {
                    var parsed = ParseFeatures(element, descriptor.FeatureType, gml, filePath, tileId, epsgCode, rejected);
                    // A road with only vertical curb faces can parse but emit nothing.
                    if (parsed.Count == 0) rejected.Add(descriptor.FeatureType);
                    return parsed;
                });
            }
        }
    }

    private static bool ShouldSkipFeatureElement(
        PlateauFeatureType featureType,
        XNamespace featureNamespace,
        string localName,
        XElement featureElement,
        IDictionary<XElement, RoadChildSummary> roadChildSummaries)
    {
        if (featureType == PlateauFeatureType.Bridge)
        {
            return HasNestedBridgePartGeometry(featureElement);
        }

        if (featureType == PlateauFeatureType.WaterBody
            && !string.Equals(localName, "WaterBody", StringComparison.OrdinalIgnoreCase))
        {
            return HasAncestor(featureElement, featureNamespace + "WaterBody");
        }

        if (featureType != PlateauFeatureType.Road)
        {
            return false;
        }

        if (string.Equals(localName, "Road", StringComparison.OrdinalIgnoreCase))
        {
            return GetRoadChildSummary(featureElement, featureNamespace, roadChildSummaries).HasChildTrafficAreas;
        }

        if (!string.Equals(localName, "TrafficArea", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(localName, "AuxiliaryTrafficArea", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        XElement? parentRoad = null;
        for (XElement? ancestor = featureElement.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            if (ancestor.Name == featureNamespace + "Railway"
                || ancestor.Name == featureNamespace + "Square")
            {
                return true;
            }

            if (ancestor.Name == featureNamespace + "Road")
            {
                parentRoad = ancestor;
                break;
            }
        }

        if (parentRoad is null)
        {
            return false;
        }

        int currentMaxLod = DetermineElementMaxLod(featureElement);
        int parentMaxChildLod = GetRoadChildSummary(parentRoad, featureNamespace, roadChildSummaries).MaxChildLod;
        return currentMaxLod > 0 && currentMaxLod < parentMaxChildLod;
    }

    private static bool HasNestedBridgePartGeometry(XElement featureElement)
    {
        foreach (XElement descendant in featureElement.Descendants())
        {
            if (descendant.Name.Namespace != PlateauConstants.BridgeNamespace)
            {
                continue;
            }

            if (string.Equals(descendant.Name.LocalName, "BridgePart", StringComparison.OrdinalIgnoreCase)
                && ContainsSupportedSurfaceGeometry(descendant))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsSupportedSurfaceGeometry(XElement element)
    {
        XNamespace gml = PlateauConstants.GmlNamespace;
        foreach (XElement descendant in element.Descendants())
        {
            if ((descendant.Name == gml + "Polygon"
                    || descendant.Name == gml + "PolygonPatch"
                    || descendant.Name == gml + "Triangle")
                && !IsInsideImplicitGeometry(descendant, element))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasAncestor(XElement element, XName ancestorName)
    {
        for (XElement? ancestor = element.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            if (ancestor.Name == ancestorName)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInsideImplicitGeometry(XElement element, XElement stopAt)
    {
        for (XElement? ancestor = element.Parent; ancestor is not null && ancestor != stopAt; ancestor = ancestor.Parent)
        {
            string localName = ancestor.Name.LocalName;
            if ((ancestor.Name.Namespace == PlateauConstants.CoreNamespace
                    && string.Equals(localName, "ImplicitGeometry", StringComparison.Ordinal))
                || localName.EndsWith("ImplicitRepresentation", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static int DetermineElementMaxLod(XElement element)
    {
        int maxLod = 0;
        foreach (XElement descendant in element.DescendantsAndSelf())
        {
            int lod = ExtractLod(descendant.Name.LocalName);
            if (lod > maxLod)
            {
                maxLod = lod;
            }
        }

        return maxLod;
    }

    private IReadOnlyCollection<PlateauContextFeature> ParseFeatures(
        XElement featureElement,
        PlateauFeatureType featureType,
        XNamespace gml,
        string sourcePath,
        string tileId,
        int? epsgCode,
        ISet<PlateauFeatureType> rejected)
    {
        List<GeometrySurfaceCandidate> candidates = GetSurfaceCandidates(featureElement, gml, epsgCode, featureType, rejected);
        if (candidates.Count == 0)
        {
            return Array.Empty<PlateauContextFeature>();
        }

        (string classCode, string className) classification = featureType == PlateauFeatureType.LandUse
            ? ResolveLandUseClassification(featureElement, sourcePath)
            : (string.Empty, string.Empty);

        string baseId = (string?)featureElement.Attribute(gml + "id") ?? Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        string? baseName = null;
        foreach (XElement nameElement in featureElement.Elements(gml + "name"))
        {
            baseName = nameElement.Value;
            break;
        }

        baseName ??= featureElement.Name.LocalName;

        int highestLod = 0;
        for (int index = 0; index < candidates.Count; index++)
        {
            int candidateLod = candidates[index].Surface.Lod;
            if (candidateLod > highestLod)
            {
                highestLod = candidateLod;
            }
        }

        List<GeometrySurfaceCandidate> highestLodCandidates = new List<GeometrySurfaceCandidate>();
        for (int index = 0; index < candidates.Count; index++)
        {
            GeometrySurfaceCandidate candidate = candidates[index];
            if (candidate.Surface.Lod == highestLod)
            {
                highestLodCandidates.Add(candidate);
            }
        }

        if (featureType.IsExtendedLocalTheme())
        {
            return ParseExtendedThemeFeatures(
                featureType,
                baseId,
                baseName,
                sourcePath,
                tileId,
                epsgCode,
                highestLod,
                highestLodCandidates,
                classification);
        }

        if (!ShouldPreserveAllTransportRings(featureType))
        {
            GeometrySurfaceCandidate selectedCandidate = SelectBestFootprintSurface(candidates, featureType) ?? SelectBestSurface(candidates)!;
            IReadOnlyList<GeometrySurfaceCandidate> footprintCandidates = SelectFootprintUnionCandidates(candidates, selectedCandidate, featureType);

            IReadOnlyList<FootprintPolygon> mergedPolygons = footprintCandidates.Count >= 2
                ? TryUnionCandidatePolygons(footprintCandidates, selectedCandidate)
                : Array.Empty<FootprintPolygon>();

            if (mergedPolygons.Count == 0)
            {
                mergedPolygons = new[] { new FootprintPolygon(selectedCandidate.Coordinates, selectedCandidate.Surface.InteriorRings) };
            }

            double? measuredHeightMeters = featureType == PlateauFeatureType.Building
                ? TryParseMeasuredHeightMeters(featureElement)
                : null;

            List<PlateauContextFeature> singleBucketFeatures = new List<PlateauContextFeature>(mergedPolygons.Count);
            bool ringsNeedSuffix = mergedPolygons.Count > 1;
            bool keepBaseIdForFirstRing = ShouldKeepBaseIdForFirstMultipartFeature(featureType, featureElement);
            for (int ringIndex = 0; ringIndex < mergedPolygons.Count; ringIndex++)
            {
                bool needsRingSuffix = ringsNeedSuffix && (!keepBaseIdForFirstRing || ringIndex > 0);
                string featureId = needsRingSuffix
                    ? string.Format(CultureInfo.InvariantCulture, "{0}::{1}", baseId, ringIndex + 1)
                    : baseId;
                string featureName = needsRingSuffix
                    ? string.Format(CultureInfo.InvariantCulture, "{0} [{1}]", baseName, ringIndex + 1)
                    : baseName;

                PlateauContextFeature feature = CreateFeature(
                    featureType,
                    featureId,
                    featureName,
                    sourcePath,
                    tileId,
                    mergedPolygons[ringIndex].ExteriorRing,
                    mergedPolygons[ringIndex].InteriorRings,
                    candidates,
                    highestLod,
                    BuildGeometrySurfaces(highestLodCandidates),
                    measuredHeightMeters);
                feature.ClassCode = classification.classCode;
                feature.ClassName = classification.className;
                singleBucketFeatures.Add(feature);
            }

            return singleBucketFeatures;
        }

        List<GeometrySurfaceCandidate> filteredHighestLod = new List<GeometrySurfaceCandidate>(highestLodCandidates.Count);
        foreach (GeometrySurfaceCandidate candidate in highestLodCandidates)
        {
            if (featureType == PlateauFeatureType.Road
                && ComputeVerticalCosine(candidate.Coordinates, epsgCode) < MinVerticalCosineForRoadSurface)
            {
                // Skip near-vertical curb / road-wall faces; their XY projection becomes
                // a thin sliver polygon that shows up as a "spike" artifact in the shapefile.
                continue;
            }

            filteredHighestLod.Add(candidate);
        }

        List<PlateauContextFeature> features = new List<PlateauContextFeature>(filteredHighestLod.Count);
        bool needsSuffix = filteredHighestLod.Count > 1;
        for (int index = 0; index < filteredHighestLod.Count; index++)
        {
            GeometrySurfaceCandidate candidate = filteredHighestLod[index];
            string featureId = needsSuffix
                ? string.Format(CultureInfo.InvariantCulture, "{0}::{1}", baseId, index + 1)
                : baseId;
            string featureName = needsSuffix
                ? string.Format(CultureInfo.InvariantCulture, "{0} [{1}]", baseName, index + 1)
                : baseName;
            PlateauContextFeature feature = CreateFeature(
                featureType,
                featureId,
                featureName,
                sourcePath,
                tileId,
                candidate.Coordinates,
                candidate.Surface.InteriorRings,
                new[] { candidate },
                candidate.Surface.Lod,
                new[] { candidate.Surface },
                measuredHeightMeters: null);
            feature.ClassCode = classification.classCode;
            feature.ClassName = classification.className;
            features.Add(feature);
        }

        return features;
    }

    private static bool ShouldKeepBaseIdForFirstMultipartFeature(PlateauFeatureType featureType, XElement featureElement)
    {
        return featureType == PlateauFeatureType.Bridge
            && string.Equals(featureElement.Name.LocalName, "Bridge", StringComparison.OrdinalIgnoreCase);
    }

    // cos(70°) ≈ 0.342. Polygons with a vertical-cosine below this are treated as
    // near-vertical and skipped from the Road shapefile output.
    private const double MinVerticalCosineForRoadSurface = 0.34d;
    private const double MinimumPlanAreaSquareMetres = 0.01d;
    private const double FootprintElevationToleranceMetres = 0.5d;
    private const double WaterLevelElevationToleranceMetres = 0.05d;

    private IReadOnlyCollection<PlateauContextFeature> ParseExtendedThemeFeatures(
        PlateauFeatureType featureType,
        string baseId,
        string baseName,
        string sourcePath,
        string tileId,
        int? epsgCode,
        int highestLod,
        IReadOnlyList<GeometrySurfaceCandidate> highestLodCandidates,
        (string ClassCode, string ClassName) classification)
    {
        List<GeometrySurfaceCandidate> planCandidates = new List<GeometrySurfaceCandidate>(highestLodCandidates.Count);
        foreach (GeometrySurfaceCandidate candidate in highestLodCandidates)
        {
            if (candidate.HasPlanArea && ComputeVerticalCosine(candidate.Coordinates, epsgCode) >= MinVerticalCosineForRoadSurface)
            {
                planCandidates.Add(candidate);
            }
        }

        if (planCandidates.Count == 0)
        {
            // Measured 3D surfaces exist (e.g., vertical sign board or water closure wall) but no horizontal footprint.
            // Keep GeometrySurfaces for DetailedDirectShape; Lightweight mode will report unusable footprint without fabricating a block.
            PlateauContextFeature verticalOnly = CreateFeature(
                featureType,
                baseId,
                baseName,
                sourcePath,
                tileId,
                Array.Empty<PlateauCoordinate3D>(),
                Array.Empty<IReadOnlyCollection<PlateauCoordinate3D>>(),
                highestLodCandidates,
                highestLod,
                BuildGeometrySurfaces(highestLodCandidates),
                measuredHeightMeters: null);
            verticalOnly.ClassCode = classification.ClassCode;
            verticalOnly.ClassName = classification.ClassName;
            return new[] { verticalOnly };
        }

        List<ExtendedThemePart> parts = featureType switch
        {
            PlateauFeatureType.WaterBody => BuildWaterBodyParts(highestLodCandidates, planCandidates),
            PlateauFeatureType.CityFurniture => BuildCityFurnitureParts(highestLodCandidates, planCandidates),
            _ => BuildTransportSurfaceParts(highestLodCandidates, planCandidates),
        };

        if (parts.Count == 0)
        {
            return Array.Empty<PlateauContextFeature>();
        }

        List<PlateauContextFeature> emitted = new List<PlateauContextFeature>(parts.Count);
        bool needsSuffix = parts.Count > 1;
        for (int index = 0; index < parts.Count; index++)
        {
            ExtendedThemePart part = parts[index];
            string featureId = needsSuffix
                ? string.Format(CultureInfo.InvariantCulture, "{0}::{1}", baseId, index + 1)
                : baseId;
            string featureName = needsSuffix
                ? string.Format(CultureInfo.InvariantCulture, "{0} [{1}]", baseName, index + 1)
                : baseName;

            PlateauContextFeature feature = CreateFeature(
                featureType,
                featureId,
                featureName,
                sourcePath,
                tileId,
                part.Footprint.ExteriorRing,
                part.Footprint.InteriorRings,
                part.Surfaces,
                highestLod,
                BuildGeometrySurfaces(part.Surfaces),
                measuredHeightMeters: null);
            feature.BaseElevationMeters = part.BaseElevationMeters;
            feature.TopElevationMeters = part.TopElevationMeters;
            feature.ClassCode = classification.ClassCode;
            feature.ClassName = classification.ClassName;
            emitted.Add(feature);
        }

        return emitted;
    }

    private static List<ExtendedThemePart> BuildWaterBodyParts(
        IReadOnlyList<GeometrySurfaceCandidate> highestLodCandidates,
        IReadOnlyList<GeometrySurfaceCandidate> planCandidates)
    {
        List<GeometrySurfaceCandidate> waterSurfacePlan = new List<GeometrySurfaceCandidate>();
        foreach (GeometrySurfaceCandidate candidate in planCandidates)
        {
            if (string.Equals(candidate.Surface.SemanticSurfaceType, "WaterSurface", StringComparison.OrdinalIgnoreCase))
            {
                waterSurfacePlan.Add(candidate);
            }
        }

        bool isSolid = false;
        foreach (GeometrySurfaceCandidate candidate in highestLodCandidates)
        {
            if (candidate.HeightSource == HeightSource.Solid)
            {
                isSolid = true;
                break;
            }
        }

        List<ExtendedThemePart> parts;
        if (waterSurfacePlan.Count > 0)
        {
            parts = BuildElevationBandParts(waterSurfacePlan, WaterLevelElevationToleranceMetres);
            AssignRemainingSurfacesToParts(parts, highestLodCandidates);
            // A bed is emitted once for detailed geometry, but may set the depth of
            // several adjacent reaches. A shared boundary alone gives no depth.
            var beds = new List<(Polygon Footprint, double MinZ)>();
            var factory = new GeometryFactory();
            foreach (GeometrySurfaceCandidate surface in highestLodCandidates)
            {
                if (surface.HasPlanArea && string.Equals(surface.Surface.SemanticSurfaceType,
                        "WaterGroundSurface", StringComparison.OrdinalIgnoreCase))
                {
                    beds.Add((WaterPolygon(factory, surface.Coordinates, surface.Surface.InteriorRings), surface.MinZ));
                }
            }

            foreach (ExtendedThemePart part in parts)
            {
                double waterTopZ = ComputeMinZ(part.PrimaryCandidates);
                double? bedMinZ = null;
                Polygon? reach = null;
                foreach (var bed in beds)
                {
                    if (bed.MinZ >= waterTopZ - 0.01d || !part.Envelope.Intersects(bed.Footprint.EnvelopeInternal)) continue;
                    reach ??= WaterPolygon(factory, part.Footprint.ExteriorRing, part.Footprint.InteriorRings);
                    if (reach.Relate(bed.Footprint, "T********"))
                    {
                        bedMinZ = Math.Min(bedMinZ ?? bed.MinZ, bed.MinZ);
                    }
                }

                if (bedMinZ.HasValue)
                {
                    part.BaseElevationMeters = bedMinZ.Value;
                    part.TopElevationMeters = waterTopZ;
                }
                else
                {
                    part.BaseElevationMeters = waterTopZ;
                    part.TopElevationMeters = null;
                }
            }

            return parts;
        }

        if (isSolid)
        {
            parts = BuildUnionedParts(planCandidates);
            AssignRemainingSurfacesToParts(parts, highestLodCandidates);
            foreach (ExtendedThemePart part in parts)
            {
                bool verticalSpan = HasObservedVerticalSpan(part.Surfaces, out double minZ, out double maxZ);
                part.BaseElevationMeters = minZ;
                part.TopElevationMeters = verticalSpan ? maxZ : null;
            }

            return parts;
        }

        parts = BuildElevationBandParts(planCandidates, WaterLevelElevationToleranceMetres);
        AssignRemainingSurfacesToParts(parts, highestLodCandidates);
        foreach (ExtendedThemePart part in parts)
        {
            part.BaseElevationMeters = ComputeMinZ(part.PrimaryCandidates);
            part.TopElevationMeters = null;
        }

        return parts;
    }

    private static Polygon WaterPolygon(
        GeometryFactory factory,
        IReadOnlyCollection<PlateauCoordinate3D> exterior,
        IReadOnlyCollection<IReadOnlyCollection<PlateauCoordinate3D>> interiors)
    {
        LinearRing Ring(IReadOnlyCollection<PlateauCoordinate3D> points) =>
            PlateauPolygonHelpers.CreateLinearRing(factory, ToXyArray(points))
            ?? throw new InvalidDataException("A water boundary has no valid footprint.");

        var holes = new List<LinearRing>(interiors.Count);
        foreach (var interior in interiors) holes.Add(Ring(interior));
        return factory.CreatePolygon(Ring(exterior), holes.ToArray());
    }

    private static List<ExtendedThemePart> BuildTransportSurfaceParts(
        IReadOnlyList<GeometrySurfaceCandidate> highestLodCandidates,
        IReadOnlyList<GeometrySurfaceCandidate> planCandidates)
    {
        bool isSolid = false;
        foreach (GeometrySurfaceCandidate candidate in highestLodCandidates)
        {
            if (candidate.HeightSource == HeightSource.Solid)
            {
                isSolid = true;
                break;
            }
        }

        if (isSolid)
        {
            List<ExtendedThemePart> solidParts = BuildUnionedParts(planCandidates);
            AssignRemainingSurfacesToParts(solidParts, highestLodCandidates);
            foreach (ExtendedThemePart part in solidParts)
            {
                bool verticalSpan = HasObservedVerticalSpan(part.Surfaces, out double minZ, out double maxZ);
                part.BaseElevationMeters = minZ;
                part.TopElevationMeters = verticalSpan ? maxZ : null;
            }

            return solidParts;
        }

        List<ExtendedThemePart> bandParts = BuildElevationBandParts(planCandidates, FootprintElevationToleranceMetres);
        AssignRemainingSurfacesToParts(bandParts, highestLodCandidates);
        foreach (ExtendedThemePart part in bandParts)
        {
            part.BaseElevationMeters = ComputeMinZ(part.PrimaryCandidates);
            part.TopElevationMeters = null;
        }

        return bandParts;
    }

    private static List<ExtendedThemePart> BuildCityFurnitureParts(
        IReadOnlyList<GeometrySurfaceCandidate> highestLodCandidates,
        IReadOnlyList<GeometrySurfaceCandidate> planCandidates)
    {
        List<ExtendedThemePart> parts = BuildUnionedParts(planCandidates);
        AssignRemainingSurfacesToParts(parts, highestLodCandidates);
        foreach (ExtendedThemePart part in parts)
        {
            bool verticalSpan = HasObservedVerticalSpan(part.Surfaces, out double minZ, out double maxZ);
            part.BaseElevationMeters = minZ;
            part.TopElevationMeters = verticalSpan ? maxZ : null;
        }

        return parts;
    }

    private static List<ExtendedThemePart> BuildElevationBandParts(
        IReadOnlyList<GeometrySurfaceCandidate> candidates,
        double elevationToleranceMetres)
    {
        List<GeometrySurfaceCandidate> sorted = new List<GeometrySurfaceCandidate>(candidates);
        sorted.Sort((left, right) =>
        {
            int cmp = left.AverageZ.CompareTo(right.AverageZ);
            return cmp != 0 ? cmp : left.Sequence.CompareTo(right.Sequence);
        });

        List<List<GeometrySurfaceCandidate>> bands = new List<List<GeometrySurfaceCandidate>>();
        foreach (GeometrySurfaceCandidate candidate in sorted)
        {
            if (bands.Count == 0
                || Math.Abs(candidate.AverageZ - bands[bands.Count - 1][0].AverageZ) > elevationToleranceMetres)
            {
                bands.Add(new List<GeometrySurfaceCandidate> { candidate });
            }
            else
            {
                bands[bands.Count - 1].Add(candidate);
            }
        }

        List<ExtendedThemePart> parts = new List<ExtendedThemePart>();
        foreach (List<GeometrySurfaceCandidate> band in bands)
        {
            parts.AddRange(BuildUnionedParts(band));
        }

        return parts;
    }

    private static List<ExtendedThemePart> BuildUnionedParts(IReadOnlyList<GeometrySurfaceCandidate> candidates)
    {
        if (candidates.Count == 0)
        {
            return new List<ExtendedThemePart>();
        }

        if (candidates.Count == 1)
        {
            GeometrySurfaceCandidate only = candidates[0];
            var footprint = new FootprintPolygon(only.Coordinates, only.Surface.InteriorRings);
            return new List<ExtendedThemePart> { new ExtendedThemePart(footprint, new List<GeometrySurfaceCandidate> { only }) };
        }

        GeometrySurfaceCandidate elevationSource = SelectBestSurface(candidates) ?? candidates[0];
        IReadOnlyList<FootprintPolygon> unioned = TryUnionCandidatePolygons(candidates, elevationSource);
        if (unioned.Count == 0)
        {
            List<ExtendedThemePart> fallback = new List<ExtendedThemePart>(candidates.Count);
            foreach (GeometrySurfaceCandidate candidate in candidates)
            {
                fallback.Add(new ExtendedThemePart(
                    new FootprintPolygon(candidate.Coordinates, candidate.Surface.InteriorRings),
                    new List<GeometrySurfaceCandidate> { candidate }));
            }

            return fallback;
        }

        if (unioned.Count == 1)
        {
            return new List<ExtendedThemePart> { new ExtendedThemePart(unioned[0], new List<GeometrySurfaceCandidate>(candidates)) };
        }

        List<ExtendedThemePart> parts = new List<ExtendedThemePart>(unioned.Count);
        foreach (FootprintPolygon polygon in unioned)
        {
            parts.Add(new ExtendedThemePart(polygon, new List<GeometrySurfaceCandidate>()));
        }

        foreach (GeometrySurfaceCandidate candidate in candidates)
        {
            ExtendedThemePart target = FindBestPartForCandidate(parts, candidate);
            target.PrimaryCandidates.Add(candidate);
            target.Surfaces.Add(candidate);
        }

        // Keep every part with its own elevation even if an overlapping candidate didn't land in it.
        foreach (ExtendedThemePart part in parts)
        {
            if (part.PrimaryCandidates.Count == 0)
            {
                part.PrimaryCandidates.Add(elevationSource);
            }
        }

        return parts;
    }

    /// <summary>
    /// Partitions every remaining candidate in <paramref name="allCandidates"/> so that every surface appears
    /// in exactly one emitted part's <see cref="ExtendedThemePart.Surfaces"/> (zero duplication, zero loss).
    /// </summary>
    private static void AssignRemainingSurfacesToParts(
        IReadOnlyList<ExtendedThemePart> parts,
        IReadOnlyList<GeometrySurfaceCandidate> allCandidates)
    {
        if (parts.Count == 0)
        {
            return;
        }

        HashSet<GeometrySurfaceCandidate> assigned = new HashSet<GeometrySurfaceCandidate>();
        foreach (ExtendedThemePart part in parts)
        {
            foreach (GeometrySurfaceCandidate surface in part.Surfaces)
            {
                assigned.Add(surface);
            }
        }

        foreach (GeometrySurfaceCandidate candidate in allCandidates)
        {
            if (assigned.Contains(candidate))
            {
                continue;
            }

            ExtendedThemePart target = parts.Count == 1
                ? parts[0]
                : FindBestPartForCandidate(parts, candidate);
            target.Surfaces.Add(candidate);
            assigned.Add(candidate);
        }

        foreach (ExtendedThemePart part in parts)
        {
            part.Surfaces.Sort((left, right) => left.Sequence.CompareTo(right.Sequence));
        }
    }

    private static ExtendedThemePart FindBestPartForCandidate(
        IReadOnlyList<ExtendedThemePart> parts,
        GeometrySurfaceCandidate candidate)
    {
        Envelope candidateEnvelope = ComputeEnvelope(candidate.Coordinates);
        ExtendedThemePart best = parts[0];
        double bestOverlap = -1d;
        double bestScore = double.PositiveInfinity;
        for (int index = 0; index < parts.Count; index++)
        {
            ExtendedThemePart part = parts[index];
            Envelope overlap = part.Envelope.Intersection(candidateEnvelope);
            double overlapArea = overlap.IsNull ? 0d : overlap.Area;
            double distance = part.Envelope.Distance(candidateEnvelope);
            double zDelta = Math.Abs(part.ReferenceZ - candidate.AverageZ);
            double score = (distance * 1000d) + zDelta;
            if (overlapArea > bestOverlap + 1e-9d
                || (Math.Abs(overlapArea - bestOverlap) <= 1e-9d && score < bestScore))
            {
                bestOverlap = overlapArea;
                bestScore = score;
                best = part;
            }
        }

        return best;
    }

    private static bool HasObservedVerticalSpan(
        IReadOnlyCollection<GeometrySurfaceCandidate> candidates,
        out double minZ,
        out double maxZ)
    {
        minZ = double.PositiveInfinity;
        maxZ = double.NegativeInfinity;
        bool hasSolidOrVertical = false;
        Dictionary<(double X, double Y), double>? elevations = null;
        bool stackedZ = false;
        foreach (GeometrySurfaceCandidate candidate in candidates)
        {
            if (candidate.MinZ < minZ) minZ = candidate.MinZ;
            if (candidate.MaxZ > maxZ) maxZ = candidate.MaxZ;
            if (candidate.HeightSource == HeightSource.Solid || candidate.IsVertical)
            {
                hasSolidOrVertical = true;
            }

            if (!hasSolidOrVertical && !stackedZ)
            {
                elevations ??= new Dictionary<(double, double), double>();
                foreach (PlateauCoordinate3D point in candidate.Coordinates)
                {
                    var key = (point.X, point.Y);
                    if (elevations.TryGetValue(key, out double otherZ) && Math.Abs(point.Z - otherZ) > 0.01d)
                    {
                        stackedZ = true;
                        break;
                    }

                    elevations[key] = point.Z;
                }
            }
        }

        if (double.IsPositiveInfinity(minZ)) minZ = 0d;
        if (double.IsNegativeInfinity(maxZ)) maxZ = minZ;
        return (hasSolidOrVertical || stackedZ) && (maxZ - minZ) > 0.01d;
    }

    private static double ComputeMinZ(IReadOnlyCollection<GeometrySurfaceCandidate> candidates)
    {
        double minZ = double.PositiveInfinity;
        foreach (GeometrySurfaceCandidate candidate in candidates)
        {
            if (candidate.MinZ < minZ)
            {
                minZ = candidate.MinZ;
            }
        }

        return double.IsPositiveInfinity(minZ) ? 0d : minZ;
    }

    private static Envelope ComputeEnvelope(IReadOnlyCollection<PlateauCoordinate3D> coordinates)
    {
        Envelope envelope = new Envelope();
        foreach (PlateauCoordinate3D point in coordinates)
        {
            envelope.ExpandToInclude(point.X, point.Y);
        }

        return envelope;
    }

    private IReadOnlyCollection<PlateauContextFeature> ParseRoadSidewalkGroup(
        XElement roadElement,
        XNamespace featureNamespace,
        XNamespace gml,
        string sourcePath,
        string tileId,
        int? epsgCode,
        ICollection<XElement> consumedSidewalkAreas,
        ISet<PlateauFeatureType> rejected)
    {
        List<XElement> sidewalkAreaElements = new List<XElement>();
        (string Code, string Name) classification = (string.Empty, string.Empty);
        foreach (XElement childContainer in roadElement.Elements())
        {
            if (childContainer.Name != featureNamespace + "trafficArea")
            {
                continue;
            }

            foreach (XElement childFeature in childContainer.Elements())
            {
                if (childFeature.Name != featureNamespace + "TrafficArea")
                {
                    continue;
                }

                (string Code, string Name) function = ResolveTrafficAreaFunction(childFeature, sourcePath);
                if (!IsSidewalkFunction(function.Code, function.Name))
                {
                    continue;
                }

                sidewalkAreaElements.Add(childFeature);
                if (string.IsNullOrEmpty(classification.Code))
                {
                    classification = function;
                }
            }
        }

        if (sidewalkAreaElements.Count == 0)
        {
            return Array.Empty<PlateauContextFeature>();
        }

        List<GeometrySurfaceCandidate> aggregatedCandidates = new List<GeometrySurfaceCandidate>();
        foreach (XElement sidewalkArea in sidewalkAreaElements)
        {
            aggregatedCandidates.AddRange(GetSurfaceCandidates(sidewalkArea, gml, epsgCode, PlateauFeatureType.Sidewalk, rejected));
        }

        if (aggregatedCandidates.Count == 0)
        {
            foreach (XElement sidewalkArea in sidewalkAreaElements)
            {
                consumedSidewalkAreas.Add(sidewalkArea);
            }
            return Array.Empty<PlateauContextFeature>();
        }

        GeometrySurfaceCandidate selectedCandidate = SelectBestSurface(aggregatedCandidates)!;
        List<GeometrySurfaceCandidate> planAreaCandidates = new List<GeometrySurfaceCandidate>();
        foreach (GeometrySurfaceCandidate candidate in aggregatedCandidates)
        {
            if (candidate.HasPlanArea)
            {
                planAreaCandidates.Add(candidate);
            }
        }

        IReadOnlyList<FootprintPolygon> mergedPolygons = planAreaCandidates.Count >= 2
            ? TryUnionCandidatePolygons(planAreaCandidates, selectedCandidate)
            : Array.Empty<FootprintPolygon>();

        if (mergedPolygons.Count == 0)
        {
            mergedPolygons = new[] { new FootprintPolygon(selectedCandidate.Coordinates, selectedCandidate.Surface.InteriorRings) };
        }

        int highestLod = 0;
        for (int index = 0; index < aggregatedCandidates.Count; index++)
        {
            int candidateLod = aggregatedCandidates[index].Surface.Lod;
            if (candidateLod > highestLod)
            {
                highestLod = candidateLod;
            }
        }

        List<GeometrySurfaceCandidate> highestLodCandidates = new List<GeometrySurfaceCandidate>();
        for (int index = 0; index < aggregatedCandidates.Count; index++)
        {
            GeometrySurfaceCandidate candidate = aggregatedCandidates[index];
            if (candidate.Surface.Lod == highestLod)
            {
                highestLodCandidates.Add(candidate);
            }
        }

        string baseId = (string?)roadElement.Attribute(gml + "id") ?? Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        string? baseName = null;
        foreach (XElement nameElement in roadElement.Elements(gml + "name"))
        {
            baseName = nameElement.Value;
            break;
        }
        baseName ??= roadElement.Name.LocalName;
        baseId = string.Concat(baseId, ":sidewalk");
        baseName = string.Concat(baseName, " (歩道)");

        List<PlateauContextFeature> emitted = new List<PlateauContextFeature>(mergedPolygons.Count);
        bool needsSuffix = mergedPolygons.Count > 1;
        for (int ringIndex = 0; ringIndex < mergedPolygons.Count; ringIndex++)
        {
            string featureId = needsSuffix
                ? string.Format(CultureInfo.InvariantCulture, "{0}::{1}", baseId, ringIndex + 1)
                : baseId;
            string featureName = needsSuffix
                ? string.Format(CultureInfo.InvariantCulture, "{0} [{1}]", baseName, ringIndex + 1)
                : baseName;

            PlateauContextFeature feature = CreateFeature(
                PlateauFeatureType.Sidewalk,
                featureId,
                featureName,
                sourcePath,
                tileId,
                mergedPolygons[ringIndex].ExteriorRing,
                mergedPolygons[ringIndex].InteriorRings,
                aggregatedCandidates,
                highestLod,
                BuildGeometrySurfaces(highestLodCandidates),
                measuredHeightMeters: null);
            feature.ClassCode = classification.Code;
            feature.ClassName = classification.Name;
            emitted.Add(feature);
        }

        foreach (XElement sidewalkArea in sidewalkAreaElements)
        {
            consumedSidewalkAreas.Add(sidewalkArea);
        }

        return emitted;
    }

    private (string Code, string Name) ResolveTrafficAreaFunction(XElement trafficAreaElement, string sourcePath)
    {
        XElement? functionElement = trafficAreaElement.Element(PlateauConstants.TransportationNamespace + "function");
        if (functionElement is null)
        {
            return (string.Empty, string.Empty);
        }

        string code = (functionElement.Value ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(code))
        {
            return (string.Empty, string.Empty);
        }

        string codeSpace = (string?)functionElement.Attribute("codeSpace") ?? string.Empty;
        string name = ResolveCodelistName(sourcePath, codeSpace, code);
        return (code, name);
    }

    private static bool IsSidewalkFunction(string code, string name)
    {
        if (string.Equals(code, "2000", StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(name) && name.IndexOf("歩道", StringComparison.Ordinal) >= 0)
        {
            return true;
        }

        return false;
    }

    private (string ClassCode, string ClassName) ResolveLandUseClassification(XElement featureElement, string sourcePath)
    {
        XElement? classElement = null;
        foreach (XElement child in featureElement.Elements())
        {
            if (child.Name.Namespace == PlateauConstants.LandUseNamespace
                && string.Equals(child.Name.LocalName, "class", StringComparison.Ordinal))
            {
                classElement = child;
                break;
            }
        }

        if (classElement is null)
        {
            return (string.Empty, string.Empty);
        }

        string code = (classElement.Value ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(code))
        {
            return (string.Empty, string.Empty);
        }

        string codeSpace = (string?)classElement.Attribute("codeSpace") ?? string.Empty;
        string name = ResolveCodelistName(sourcePath, codeSpace, code);
        return (code, name);
    }

    private string ResolveCodelistName(string sourcePath, string codeSpace, string code)
    {
        if (string.IsNullOrWhiteSpace(codeSpace) || string.IsNullOrWhiteSpace(code))
        {
            return string.Empty;
        }

        string? absoluteCodelistPath = TryResolveCodelistPath(sourcePath, codeSpace);
        if (absoluteCodelistPath is null)
        {
            return string.Empty;
        }

        CodelistRegistry? registry = codelistCache.GetOrAdd(absoluteCodelistPath, TryLoadCodelist);

        if (registry is null)
        {
            return string.Empty;
        }

        return registry.TryGetByCode(code, out CodelistEntry? entry) && entry is not null
            ? entry.Name
            : string.Empty;
    }

    private CodelistRegistry? TryLoadCodelist(string absolutePath)
    {
        try
        {
            if (!File.Exists(absolutePath))
            {
                return null;
            }

            IReadOnlyCollection<CodelistEntry> entries = codelistReader.ReadFromFile(absolutePath);
            return new CodelistRegistry(entries);
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static string? TryResolveCodelistPath(string sourcePath, string codeSpace)
    {
        try
        {
            string trimmed = codeSpace.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                return null;
            }

            // Reject rooted paths, drive-qualified paths, UNC paths, and URI schemes (http:, file:, etc.)
            // so an untrusted CityGML file cannot coerce local or SMB file reads outside the package.
            if (Path.IsPathRooted(trimmed)
                || trimmed.StartsWith("\\\\", StringComparison.Ordinal)
                || trimmed.StartsWith("//", StringComparison.Ordinal)
                || trimmed.IndexOf("://", StringComparison.Ordinal) >= 0
                || trimmed.IndexOf(':') >= 0)
            {
                return null;
            }

            string? sourceDirectory = Path.GetDirectoryName(sourcePath);
            if (string.IsNullOrEmpty(sourceDirectory))
            {
                return null;
            }

            string fullSourceDirectory = Path.GetFullPath(sourceDirectory);
            string confinementRoot = ResolveCodelistConfinementRoot(fullSourceDirectory);
            string resolved = Path.GetFullPath(Path.Combine(fullSourceDirectory, trimmed));

            if (!IsPathWithinDirectory(resolved, confinementRoot))
            {
                return null;
            }

            return resolved;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string ResolveCodelistConfinementRoot(string fullSourceDirectory)
    {
        // Standard PLATEAU CityGML packages place tiles under <packageRoot>/udx/<theme>/*.gml
        // and codelists under <packageRoot>/codelists/*.xml (referenced via ../../codelists/...).
        // Confine relative traversal to <packageRoot> when inside a udx/ subtree, and otherwise
        // to the GML file's own directory.
        DirectoryInfo? current = new DirectoryInfo(fullSourceDirectory);
        for (int depth = 0; depth <= 2 && current is not null; depth++)
        {
            if (string.Equals(current.Name, "udx", StringComparison.OrdinalIgnoreCase) && current.Parent is not null)
            {
                return current.Parent.FullName;
            }

            current = current.Parent;
        }

        return fullSourceDirectory;
    }

    private static bool IsPathWithinDirectory(string candidatePath, string rootDirectory)
    {
        string normalizedRoot = rootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return candidatePath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldPreserveAllTransportRings(PlateauFeatureType featureType)
    {
        return featureType == PlateauFeatureType.Road;
    }

    private static PlateauContextFeature CreateFeature(
        PlateauFeatureType featureType,
        string id,
        string name,
        string sourcePath,
        string tileId,
        PlateauCoordinate3D[] coordinates,
        IReadOnlyCollection<IReadOnlyCollection<PlateauCoordinate3D>> interiorRings,
        IReadOnlyCollection<GeometrySurfaceCandidate> candidates,
        int highestLod,
        IReadOnlyCollection<PlateauGeometrySurface> geometrySurfaces,
        double? measuredHeightMeters)
    {
        PlateauContextFeature feature;
        if (featureType == PlateauFeatureType.Building)
        {
            (double? baseElevationMeters, double? topElevationMeters) = ResolveBuildingElevationRange(candidates);
            feature = new PlateauBuildingFeature
            {
                FeatureType = featureType,
                BaseElevationMeters = baseElevationMeters,
                TopElevationMeters = topElevationMeters,
                MeasuredHeightMeters = measuredHeightMeters
            };
        }
        else
        {
            feature = new PlateauContextFeature { FeatureType = featureType };
        }

        feature.Id = id;
        feature.Name = name;
        feature.SourcePath = sourcePath;
        feature.TileId = tileId;
        feature.HighestLod = highestLod;
        feature.ExteriorRing = coordinates;
        feature.InteriorRings = interiorRings ?? Array.Empty<IReadOnlyCollection<PlateauCoordinate3D>>();
        feature.GeometrySurfaces = geometrySurfaces;
        return feature;
    }

    private static double? TryParseMeasuredHeightMeters(XElement featureElement)
    {
        XElement? measuredHeightElement = featureElement.Element(PlateauConstants.BuildingNamespace + "measuredHeight");
        if (measuredHeightElement is null)
        {
            return null;
        }

        string rawValue = (measuredHeightElement.Value ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(rawValue)
            || !double.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            || double.IsNaN(parsed)
            || double.IsInfinity(parsed)
            || parsed <= 0d)
        {
            return null;
        }

        string uom = ((string?)measuredHeightElement.Attribute("uom") ?? string.Empty).Trim();
        int delimiter = uom.LastIndexOfAny(new[] { ':', '#', '/' });
        string unit = uom.Substring(delimiter + 1).ToLowerInvariant();
        return unit switch
        {
            "" when uom.Length == 0 => parsed,
            "m" or "meter" or "meters" or "metre" or "metres" => parsed,
            "cm" or "centimeter" or "centimeters" or "centimetre" or "centimetres" => parsed * 0.01d,
            "mm" or "millimeter" or "millimeters" or "millimetre" or "millimetres" => parsed * 0.001d,
            "ft" or "foot" or "feet" => parsed * 0.3048d,
            _ => null
        };
    }

    private static (double? BaseElevationMeters, double? TopElevationMeters) ResolveBuildingElevationRange(
        IReadOnlyCollection<GeometrySurfaceCandidate> candidates)
    {
        double? baseElevationMeters = TryGetSemanticElevation(candidates, preferHighest: false, "GroundSurface");
        double? topElevationMeters = TryGetSemanticElevation(candidates, preferHighest: true, "RoofSurface", "OuterCeilingSurface", "ClosureSurface");

        // The Z range of a sloping footprint alone is not a building height. Prefer
        // a solid's own base to a separate (often zeroed) LOD0 footprint.
        double? solidBase = null, solidTop = null, footprint = null, roofEdge = null;
        double? faceBase = null, faceTop = null;
        Dictionary<(int Lod, double X, double Y), double>? elevations = null;
        bool verticalSpan = false;
        foreach (GeometrySurfaceCandidate candidate in candidates)
        {
            if (candidate.IsNestedBuildingInstallation) continue;
            if (candidate.HeightSource == HeightSource.Solid
                || string.Equals(candidate.Surface.SemanticSurfaceType, "WallSurface", StringComparison.OrdinalIgnoreCase))
            {
                solidBase = Math.Min(solidBase ?? candidate.MinZ, candidate.MinZ);
                solidTop = Math.Max(solidTop ?? candidate.MaxZ, candidate.MaxZ);
            }
            else if (candidate.HeightSource == HeightSource.Footprint)
            {
                footprint = Math.Min(footprint ?? candidate.MinZ, candidate.MinZ);
            }
            else if (candidate.HeightSource == HeightSource.RoofEdge)
            {
                roofEdge = Math.Max(roofEdge ?? candidate.MaxZ, candidate.MaxZ);
            }
            else if (candidate.Surface.Lod >= 1 && string.IsNullOrEmpty(candidate.Surface.SemanticSurfaceType))
            {
                // Unlabelled MultiSurface triangles can tessellate just one slope. A second
                // elevation at the same XY within one LOD establishes a vertical span.
                faceBase = Math.Min(faceBase ?? candidate.MinZ, candidate.MinZ);
                faceTop = Math.Max(faceTop ?? candidate.MaxZ, candidate.MaxZ);
                // A triangular gable can be vertical without a pair of stacked vertices.
                if (candidate.IsVertical)
                {
                    verticalSpan = true;
                }
                if (verticalSpan) continue;
                elevations ??= new Dictionary<(int, double, double), double>();
                foreach (var point in candidate.Coordinates)
                {
                    var key = (candidate.Surface.Lod, point.X, point.Y);
                    if (elevations.TryGetValue(key, out double otherZ) && Math.Abs(point.Z - otherZ) > 0.01)
                    {
                        verticalSpan = true;
                        break;
                    }
                    elevations[key] = point.Z;
                }
            }
        }

        if (verticalSpan)
        {
            solidBase ??= faceBase;
            solidTop ??= faceTop;
        }

        baseElevationMeters ??= solidBase ?? footprint;
        topElevationMeters ??= solidTop ?? roofEdge;
        return (baseElevationMeters, baseElevationMeters.HasValue ? topElevationMeters : null);
    }

    private static double? TryGetSemanticElevation(
        IReadOnlyCollection<GeometrySurfaceCandidate> candidates,
        bool preferHighest,
        params string[] semanticSurfaceNames)
    {
        double? selectedElevation = null;
        foreach (GeometrySurfaceCandidate candidate in candidates)
        {
            if (!MatchesSemanticSurface(candidate.Surface.SemanticSurfaceType, semanticSurfaceNames))
            {
                continue;
            }

            double candidateElevation = preferHighest ? candidate.MaxZ : candidate.MinZ;
            if (!selectedElevation.HasValue)
            {
                selectedElevation = candidateElevation;
            }
            else if (preferHighest)
            {
                selectedElevation = Math.Max(selectedElevation.Value, candidateElevation);
            }
            else
            {
                selectedElevation = Math.Min(selectedElevation.Value, candidateElevation);
            }
        }

        return selectedElevation;
    }

    private static List<GeometrySurfaceCandidate> GetSurfaceCandidates(
        XElement featureElement, XNamespace gml, int? epsgCode, PlateauFeatureType kind, ISet<PlateauFeatureType> rejected)
    {
        List<XElement> polygonElements = new List<XElement>();
        List<XElement> triangleElements = new List<XElement>();
        foreach (XElement element in featureElement.Descendants())
        {
            if (IsInsideImplicitGeometry(element, featureElement))
            {
                continue;
            }

            if (element.Name == gml + "Polygon" || element.Name == gml + "PolygonPatch")
            {
                polygonElements.Add(element);
            }
            else if (element.Name == gml + "Triangle")
            {
                triangleElements.Add(element);
            }
        }

        List<GeometrySurfaceCandidate> candidates = new List<GeometrySurfaceCandidate>(polygonElements.Count + triangleElements.Count);
        int sequence = 0;
        int lostInteriorRings = 0;
        AppendCandidates(candidates, polygonElements, featureElement, gml, epsgCode, ref sequence, ref lostInteriorRings);
        AppendCandidates(candidates, triangleElements, featureElement, gml, epsgCode, ref sequence, ref lostInteriorRings);
        // Record loss before grouping TrafficAreas or unioning a multipart feature.
        // A surviving sibling is not proof of complete coverage.
        if (candidates.Count == 0
            || candidates.Count < polygonElements.Count + triangleElements.Count
            || HasEmptyRequiredChildFeature(featureElement, kind)
            || (kind.IsExtendedLocalTheme() && (lostInteriorRings > 0 || HasUnresolvedGeometryReference(featureElement, gml))))
        {
            rejected.Add(kind);
        }
        return candidates;
    }

    private static readonly XName XLinkHref = XNamespace.Get("http://www.w3.org/1999/xlink") + "href";

    /// <summary>
    /// A geometry or boundary property given by reference (xlink:href) adds no polygon of its own. When the target is
    /// not inside the feature, its surface is never read, so the feature is incomplete. Implicit geometry templates are
    /// never read and are ignored here too.
    /// </summary>
    private static bool HasUnresolvedGeometryReference(XElement featureElement, XNamespace gml)
    {
        HashSet<string>? ids = null;
        foreach (XElement element in featureElement.Descendants())
        {
            string? target = (string?)element.Attribute(XLinkHref);
            string name = element.Name.LocalName;
            if (target is null
                || name.IndexOf("Implicit", StringComparison.Ordinal) >= 0
                || IsInsideImplicitGeometry(element, featureElement)
                || !(element.Name.Namespace == gml
                    || name.StartsWith("lod", StringComparison.Ordinal)
                    || name == "boundedBy"
                    || name == "trafficArea"
                    || name == "auxiliaryTrafficArea"))
            {
                continue;
            }

            if (ids is null)
            {
                ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (XElement candidate in featureElement.DescendantsAndSelf())
                {
                    if ((string?)candidate.Attribute(gml + "id") is string id)
                    {
                        ids.Add(id);
                    }
                }
            }

            if (!target.StartsWith("#", StringComparison.Ordinal) || !ids.Contains(target.Substring(1)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasEmptyRequiredChildFeature(XElement featureElement, PlateauFeatureType kind)
    {
        if (kind == PlateauFeatureType.Railway || kind == PlateauFeatureType.Square)
        {
            XNamespace tran = PlateauConstants.TransportationNamespace;
            foreach (XElement descendant in featureElement.Descendants())
            {
                if ((descendant.Name == tran + "TrafficArea" || descendant.Name == tran + "AuxiliaryTrafficArea")
                    && !ContainsSupportedSurfaceGeometry(descendant))
                {
                    return true;
                }
            }
        }
        else if (kind == PlateauFeatureType.WaterBody
            && string.Equals(featureElement.Name.LocalName, "WaterBody", StringComparison.OrdinalIgnoreCase))
        {
            XNamespace wtr = PlateauConstants.WaterBodyNamespace;
            foreach (XElement descendant in featureElement.Descendants())
            {
                if ((descendant.Name == wtr + "WaterSurface"
                        || descendant.Name == wtr + "WaterGroundSurface"
                        || descendant.Name == wtr + "WaterClosureSurface")
                    && !ContainsSupportedSurfaceGeometry(descendant))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static GeometrySurfaceCandidate? SelectBestSurface(IReadOnlyCollection<GeometrySurfaceCandidate> candidates)
    {
        GeometrySurfaceCandidate? bestCandidate = null;
        foreach (GeometrySurfaceCandidate candidate in candidates)
        {
            if (bestCandidate is null || CompareCandidate(candidate, bestCandidate) < 0)
            {
                bestCandidate = candidate;
            }
        }

        return bestCandidate;
    }

    private static GeometrySurfaceCandidate? SelectBestFootprintSurface(
        IReadOnlyCollection<GeometrySurfaceCandidate> candidates,
        PlateauFeatureType featureType)
    {
        if (featureType != PlateauFeatureType.Building && featureType != PlateauFeatureType.Bridge)
        {
            return SelectBestSurface(candidates);
        }

        GeometrySurfaceCandidate? bestCandidate = null;
        GeometrySurfaceCandidate? footprint = null;
        foreach (GeometrySurfaceCandidate candidate in candidates)
        {
            if (ShouldExcludeNestedComponentFromFootprint(candidate, featureType))
            {
                continue;
            }

            if (featureType == PlateauFeatureType.Building && candidate.HasPlanArea
                && candidate.HeightSource == HeightSource.Footprint
                && (footprint is null || CompareCandidate(candidate, footprint) < 0))
            {
                footprint = candidate;
            }

            if (bestCandidate is null || CompareCandidate(candidate, bestCandidate) < 0)
            {
                bestCandidate = candidate;
            }
        }

        // If no ground surface was supplied, a skylight in a detailed roof must
        // not become a courtyard through the explicit building footprint.
        return bestCandidate?.Priority == 0 ? bestCandidate : footprint ?? bestCandidate;
    }

    private static IReadOnlyList<GeometrySurfaceCandidate> SelectFootprintUnionCandidates(
        IReadOnlyCollection<GeometrySurfaceCandidate> candidates,
        GeometrySurfaceCandidate selectedCandidate,
        PlateauFeatureType featureType)
    {
        List<GeometrySurfaceCandidate> eligibleCandidates = new List<GeometrySurfaceCandidate>();
        foreach (GeometrySurfaceCandidate candidate in candidates)
        {
            if (!candidate.HasPlanArea)
            {
                continue;
            }

            if (ShouldExcludeNestedComponentFromFootprint(candidate, featureType))
            {
                continue;
            }

            eligibleCandidates.Add(candidate);
        }

        if (eligibleCandidates.Count == 0)
        {
            return Array.Empty<GeometrySurfaceCandidate>();
        }

        if (featureType == PlateauFeatureType.Building || featureType == PlateauFeatureType.Bridge)
        {
            List<GeometrySurfaceCandidate> groundSurfaceCandidates = new List<GeometrySurfaceCandidate>();
            foreach (GeometrySurfaceCandidate candidate in eligibleCandidates)
            {
                if (string.Equals(candidate.Surface.SemanticSurfaceType, "GroundSurface", StringComparison.OrdinalIgnoreCase))
                {
                    groundSurfaceCandidates.Add(candidate);
                }
            }

            if (featureType == PlateauFeatureType.Building && selectedCandidate.HeightSource == HeightSource.Footprint)
            {
                return eligibleCandidates.FindAll(candidate => candidate.HeightSource == HeightSource.Footprint);
            }

            if (groundSurfaceCandidates.Count > 1)
            {
                return groundSurfaceCandidates;
            }

            List<GeometrySurfaceCandidate> sameElevationCandidates = new List<GeometrySurfaceCandidate>();
            foreach (GeometrySurfaceCandidate candidate in eligibleCandidates)
            {
                if (IsSameFootprintElevation(candidate, selectedCandidate))
                {
                    sameElevationCandidates.Add(candidate);
                }
            }

            if (sameElevationCandidates.Count > 1)
            {
                return sameElevationCandidates;
            }

            if (groundSurfaceCandidates.Count == 1)
            {
                return groundSurfaceCandidates;
            }
        }

        List<GeometrySurfaceCandidate> selectedBucketCandidates = new List<GeometrySurfaceCandidate>();
        foreach (GeometrySurfaceCandidate candidate in eligibleCandidates)
        {
            if (candidate.Priority == selectedCandidate.Priority
                && IsSameFootprintElevation(candidate, selectedCandidate))
            {
                selectedBucketCandidates.Add(candidate);
            }
        }

        return selectedBucketCandidates;
    }

    private static bool ShouldExcludeNestedComponentFromFootprint(GeometrySurfaceCandidate candidate, PlateauFeatureType featureType)
    {
        return (featureType == PlateauFeatureType.Building && candidate.IsNestedBuildingInstallation)
            || (featureType == PlateauFeatureType.Bridge && candidate.IsNestedBridgeConstructionElement);
    }

    private static bool IsSameFootprintElevation(GeometrySurfaceCandidate candidate, GeometrySurfaceCandidate selectedCandidate)
    {
        return Math.Abs(candidate.AverageZ - selectedCandidate.AverageZ) <= FootprintElevationToleranceMetres;
    }

    private static GeometrySurfaceCandidate? CreateCandidate(XElement geometryElement, XElement featureElement, XNamespace gml, int? epsgCode, int sequence, ref int lostInteriorRings)
    {
        XElement? exteriorRingElement = geometryElement.Element(gml + "exterior")?.Element(gml + "LinearRing");
        if (exteriorRingElement is null)
        {
            foreach (XElement ringElement in geometryElement.Descendants(gml + "LinearRing"))
            {
                exteriorRingElement = ringElement;
                break;
            }
        }

        if (exteriorRingElement is null)
        {
            return null;
        }

        PlateauCoordinate3D[] exteriorCoordinates = ParseCoordinates(exteriorRingElement, gml);
        if (exteriorCoordinates.Length < 3)
        {
            return null;
        }

        double minZ = double.PositiveInfinity;
        double maxZ = double.NegativeInfinity;
        AccumulateElevationRange(exteriorCoordinates, ref minZ, ref maxZ);

        List<IReadOnlyCollection<PlateauCoordinate3D>> interiorRings = new List<IReadOnlyCollection<PlateauCoordinate3D>>();
        foreach (XElement interiorElement in geometryElement.Elements(gml + "interior"))
        {
            foreach (XElement ringElement in interiorElement.Elements(gml + "LinearRing"))
            {
                PlateauCoordinate3D[] interiorCoordinates = ParseCoordinates(ringElement, gml);
                // A hole with fewer than three distinct corners cannot be kept. Count it as lost.
                PlateauCoordinate3D first = interiorCoordinates.Length > 0 ? interiorCoordinates[0] : default;
                PlateauCoordinate3D last = interiorCoordinates.Length > 0 ? interiorCoordinates[interiorCoordinates.Length - 1] : default;
                bool closed = interiorCoordinates.Length > 1 && first.X == last.X && first.Y == last.Y && first.Z == last.Z;
                if (interiorCoordinates.Length - (closed ? 1 : 0) < 3)
                {
                    lostInteriorRings++;
                }

                if (interiorCoordinates.Length < 3)
                {
                    continue;
                }

                interiorRings.Add(interiorCoordinates);
                AccumulateElevationRange(interiorCoordinates, ref minZ, ref maxZ);
            }
        }

        ResolveGeometryMetadata(geometryElement, featureElement, out int lod, out int priority, out string semanticSurfaceType,
            out HeightSource heightSource);
        double planArea = ComputePlanAreaSquareMetres(exteriorCoordinates, epsgCode);
        double averageZ = ComputeAverageZ(exteriorCoordinates);

        PlateauGeometrySurface surface = new PlateauGeometrySurface
        {
            SurfaceId = (string?)geometryElement.Attribute(gml + "id")
                ?? Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture),
            Lod = lod,
            SemanticSurfaceType = semanticSurfaceType,
            ExteriorRing = exteriorCoordinates,
            InteriorRings = interiorRings.Count == 0
                ? Array.Empty<IReadOnlyCollection<PlateauCoordinate3D>>()
                : interiorRings.ToArray()
        };

        return new GeometrySurfaceCandidate
        {
            Surface = surface,
            Coordinates = exteriorCoordinates,
            Sequence = sequence,
            HeightSource = heightSource,
            Priority = priority,
            PlanArea = planArea,
            HasPlanArea = planArea > MinimumPlanAreaSquareMetres,
            // Decimal coordinates of a rotated vertical wall can yield a tiny residual normal Z.
            IsVertical = planArea <= MinimumPlanAreaSquareMetres && ComputeVerticalCosine(exteriorCoordinates, epsgCode) < 1e-7d,
            AverageZ = averageZ,
            MinZ = double.IsPositiveInfinity(minZ) ? 0d : minZ,
            MaxZ = double.IsNegativeInfinity(maxZ) ? 0d : maxZ,
            IsNestedBuildingInstallation = IsNestedBuildingInstallation(geometryElement, featureElement),
            IsNestedBridgeConstructionElement = IsNestedBridgeConstructionElement(geometryElement, featureElement)
        };
    }

    private static double ComputeAverageZ(IReadOnlyList<PlateauCoordinate3D> coordinates)
    {
        if (coordinates.Count == 0)
        {
            return 0d;
        }

        double sum = 0d;
        for (int index = 0; index < coordinates.Count; index++)
        {
            sum += coordinates[index].Z;
        }

        return sum / coordinates.Count;
    }

    private static void ResolveGeometryMetadata(
        XElement geometryElement,
        XElement featureElement,
        out int lod,
        out int priority,
        out string semanticSurfaceType,
        out HeightSource heightSource)
    {
        heightSource = HeightSource.None;
        lod = 0;
        priority = 3;
        semanticSurfaceType = string.Empty;
        for (XElement? ancestor = geometryElement.Parent; ancestor is not null && ancestor != featureElement; ancestor = ancestor.Parent)
        {
            string name = ancestor.Name.LocalName;
            if (name == "Solid") heightSource = HeightSource.Solid;
            else if (name.Equals("lod0FootPrint", StringComparison.OrdinalIgnoreCase)) heightSource = HeightSource.Footprint;
            else if (name.Equals("lod0RoofEdge", StringComparison.OrdinalIgnoreCase)) heightSource = HeightSource.RoofEdge;

            if (string.IsNullOrWhiteSpace(semanticSurfaceType)
                && ancestor.Name.Namespace != PlateauConstants.GmlNamespace
                && name.EndsWith("Surface", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(name, "MultiSurface", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(name, "CompositeSurface", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("lod", StringComparison.OrdinalIgnoreCase))
            {
                semanticSurfaceType = name;
            }

            int ancestorLod = ExtractLod(name);
            if (ancestorLod > lod)
            {
                lod = ancestorLod;
            }

            if (priority > 0 && string.Equals(name, "GroundSurface", StringComparison.OrdinalIgnoreCase))
            {
                priority = 0;
                continue;
            }

            if (priority > 1
                && name.StartsWith("lod", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("lod0", StringComparison.OrdinalIgnoreCase))
            {
                priority = 1;
                continue;
            }

            if (priority > 2 && string.Equals(name, "lod0FootPrint", StringComparison.OrdinalIgnoreCase))
            {
                priority = 2;
            }
        }
    }

    private static bool IsNestedBuildingInstallation(XElement geometryElement, XElement featureElement)
    {
        for (XElement? ancestor = geometryElement.Parent; ancestor is not null && ancestor != featureElement; ancestor = ancestor.Parent)
        {
            if (ancestor.Name.Namespace != PlateauConstants.BuildingNamespace)
            {
                continue;
            }

            string localName = ancestor.Name.LocalName;
            if (string.Equals(localName, "BuildingInstallation", StringComparison.OrdinalIgnoreCase)
                || string.Equals(localName, "IntBuildingInstallation", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsNestedBridgeConstructionElement(XElement geometryElement, XElement featureElement)
    {
        for (XElement? ancestor = geometryElement.Parent; ancestor is not null && ancestor != featureElement; ancestor = ancestor.Parent)
        {
            if (ancestor.Name.Namespace != PlateauConstants.BridgeNamespace)
            {
                continue;
            }

            if (string.Equals(ancestor.Name.LocalName, "BridgeConstructionElement", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static double ComputePlanArea(IReadOnlyList<PlateauCoordinate3D> coordinates)
    {
        if (coordinates.Count < 3)
        {
            return 0d;
        }

        double areaTwice = 0d;
        for (int index = 0; index < coordinates.Count; index++)
        {
            PlateauCoordinate3D current = coordinates[index];
            PlateauCoordinate3D next = coordinates[(index + 1) % coordinates.Count];
            areaTwice += (current.X * next.Y) - (next.X * current.Y);
        }

        return Math.Abs(areaTwice) * 0.5d;
    }

    private static double ComputePlanAreaSquareMetres(IReadOnlyList<PlateauCoordinate3D> coordinates, int? epsgCode)
    {
        if (coordinates.Count < 3)
        {
            return 0d;
        }

        if (!IsGeographicJgd2011(epsgCode))
        {
            return ComputePlanArea(coordinates);
        }

        PlateauCoordinate3D origin = coordinates[0];
        double latitudeRadians = origin.X * (Math.PI / 180d);
        double metresPerDegreeLatitude = 111_320d;
        double metresPerDegreeLongitude = Math.Max(1d, metresPerDegreeLatitude * Math.Cos(latitudeRadians));

        double areaTwice = 0d;
        for (int index = 0; index < coordinates.Count; index++)
        {
            PlateauCoordinate3D current = coordinates[index];
            PlateauCoordinate3D next = coordinates[(index + 1) % coordinates.Count];

            double currentX = (current.Y - origin.Y) * metresPerDegreeLongitude;
            double currentY = (current.X - origin.X) * metresPerDegreeLatitude;
            double nextX = (next.Y - origin.Y) * metresPerDegreeLongitude;
            double nextY = (next.X - origin.X) * metresPerDegreeLatitude;
            areaTwice += (currentX * nextY) - (nextX * currentY);
        }

        return Math.Abs(areaTwice) * 0.5d;
    }

    // Returns |n.Z| / |n| for the 3D normal of the polygon's plane, computed from
    // the largest triangle in a fan. 1.0 == perfectly horizontal, 0.0 == perfectly
    // vertical. For geographic PLATEAU CRSs, horizontal deltas are approximated as
    // local metres before comparing to metre Z. Degenerate input is treated as
    // horizontal so it is not filtered.
    private static double ComputeVerticalCosine(IReadOnlyList<PlateauCoordinate3D> coordinates, int? epsgCode)
    {
        if (coordinates.Count < 3)
        {
            return 1d;
        }

        PlateauCoordinate3D a = coordinates[0];
        bool useGeographicScale = IsGeographicJgd2011(epsgCode);
        double metresPerDegreeLatitude = 1d;
        double metresPerDegreeLongitude = 1d;
        if (useGeographicScale)
        {
            double latitudeRadians = a.X * (Math.PI / 180d);
            metresPerDegreeLatitude = 111_320d;
            metresPerDegreeLongitude = Math.Max(1d, metresPerDegreeLatitude * Math.Cos(latitudeRadians));
        }

        // Collinear vertices on a split edge can yield a tiny nonzero cross
        // product. Use the strongest normal instead of that rounding residue.
        double largestSquared = 0d;
        double normalZ = 0d;
        for (int index = 1; index < coordinates.Count - 1; index++)
        {
            PlateauCoordinate3D b = coordinates[index];
            PlateauCoordinate3D c = coordinates[index + 1];
            double v1X = b.X - a.X;
            double v1Y = b.Y - a.Y;
            double v1Z = b.Z - a.Z;
            double v2X = c.X - a.X;
            double v2Y = c.Y - a.Y;
            double v2Z = c.Z - a.Z;
            if (useGeographicScale)
            {
                // Parser geographic coordinates follow ContextGeometryBuilder's convention:
                // X is latitude and Y is longitude.
                v1X = (b.Y - a.Y) * metresPerDegreeLongitude;
                v1Y = (b.X - a.X) * metresPerDegreeLatitude;
                v2X = (c.Y - a.Y) * metresPerDegreeLongitude;
                v2Y = (c.X - a.X) * metresPerDegreeLatitude;
            }

            double nX = (v1Y * v2Z) - (v1Z * v2Y);
            double nY = (v1Z * v2X) - (v1X * v2Z);
            double nZ = (v1X * v2Y) - (v1Y * v2X);

            double squared = nX * nX + nY * nY + nZ * nZ;
            if (squared > largestSquared)
            {
                largestSquared = squared;
                normalZ = Math.Abs(nZ);
            }
        }

        return largestSquared > 0d ? normalZ / Math.Sqrt(largestSquared) : 1d;
    }

    private static bool IsGeographicJgd2011(int? epsgCode)
    {
        return epsgCode == 6668 || epsgCode == 6697;
    }

    private static PlateauCoordinate3D[] ParseCoordinates(XElement ringElement, XNamespace gml)
    {
        XElement? posListElement = ringElement.Element(gml + "posList");
        if (posListElement is not null)
        {
            return ParsePosListCoordinates(posListElement);
        }

        List<XElement> posElements = new List<XElement>();
        foreach (XElement posElement in ringElement.Elements(gml + "pos"))
        {
            posElements.Add(posElement);
        }

        if (posElements.Count == 0)
        {
            return Array.Empty<PlateauCoordinate3D>();
        }

        List<PlateauCoordinate3D> coordinates = new List<PlateauCoordinate3D>(posElements.Count);
        for (int index = 0; index < posElements.Count; index++)
        {
            List<double> rawValues = ParseDoubleValues(posElements[index].Value ?? string.Empty);
            if (rawValues.Count < 2)
            {
                continue;
            }

            double x = rawValues[0];
            double y = rawValues[1];
            double z = rawValues.Count >= 3
                ? rawValues[2]
                : 0d;
            coordinates.Add(new PlateauCoordinate3D(x, y, z));
        }

        return coordinates.ToArray();
    }

    private static PlateauCoordinate3D[] ParsePosListCoordinates(XElement posListElement)
    {
        List<double> rawValues = ParseDoubleValues(posListElement.Value ?? string.Empty);
        if (rawValues.Count < 6)
        {
            return Array.Empty<PlateauCoordinate3D>();
        }

        int dimension;
        if (int.TryParse((string?)posListElement.Attribute("srsDimension"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedDimension)
            && parsedDimension >= 2)
        {
            dimension = parsedDimension;
        }
        else if (rawValues.Count % 3 == 0)
        {
            dimension = 3;
        }
        else
        {
            dimension = 2;
        }

        List<PlateauCoordinate3D> coordinates = new List<PlateauCoordinate3D>(rawValues.Count / dimension);
        for (int index = 0; index <= rawValues.Count - dimension; index += dimension)
        {
            double x = rawValues[index];
            double y = rawValues[index + 1];
            double z = dimension >= 3
                ? rawValues[index + 2]
                : 0d;
            coordinates.Add(new PlateauCoordinate3D(x, y, z));
        }

        return coordinates.ToArray();
    }

    private static List<double> ParseDoubleValues(string rawText)
    {
        List<double> values = new List<double>();
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return values;
        }

        int index = 0;
        while (TryReadNextDouble(rawText, ref index, out double value))
        {
            values.Add(value);
        }

        return values;
    }

    private static bool TryReadNextDouble(string rawText, ref int index, out double value)
    {
        int length = rawText.Length;
        while (index < length && char.IsWhiteSpace(rawText[index]))
        {
            index++;
        }

        if (index >= length)
        {
            value = 0d;
            return false;
        }

        bool isNegative = false;
        if (rawText[index] == '+' || rawText[index] == '-')
        {
            isNegative = rawText[index] == '-';
            index++;
        }

        double integerPart = 0d;
        bool hasDigits = false;
        while (index < length && char.IsDigit(rawText[index]))
        {
            hasDigits = true;
            integerPart = (integerPart * 10d) + (rawText[index] - '0');
            index++;
        }

        double fractionalPart = 0d;
        double divisor = 1d;
        if (index < length && rawText[index] == '.')
        {
            index++;
            while (index < length && char.IsDigit(rawText[index]))
            {
                hasDigits = true;
                fractionalPart = (fractionalPart * 10d) + (rawText[index] - '0');
                divisor *= 10d;
                index++;
            }
        }

        if (!hasDigits)
        {
            throw new FormatException("Encountered an invalid coordinate token while parsing PLATEAU geometry.");
        }

        int exponent = 0;
        bool exponentNegative = false;
        if (index < length && (rawText[index] == 'e' || rawText[index] == 'E'))
        {
            index++;
            if (index < length && (rawText[index] == '+' || rawText[index] == '-'))
            {
                exponentNegative = rawText[index] == '-';
                index++;
            }

            bool hasExponentDigits = false;
            while (index < length && char.IsDigit(rawText[index]))
            {
                hasExponentDigits = true;
                exponent = (exponent * 10) + (rawText[index] - '0');
                index++;
            }

            if (!hasExponentDigits)
            {
                throw new FormatException("Encountered an invalid exponent while parsing PLATEAU geometry.");
            }
        }

        if (index < length && !char.IsWhiteSpace(rawText[index]))
        {
            throw new FormatException("Encountered an invalid character while parsing PLATEAU geometry.");
        }

        double parsed = integerPart + (fractionalPart / divisor);
        if (exponent != 0)
        {
            parsed *= Math.Pow(10d, exponentNegative ? -exponent : exponent);
        }

        value = isNegative ? -parsed : parsed;
        return true;
    }

    private static void AppendCandidates(
        ICollection<GeometrySurfaceCandidate> candidates,
        IReadOnlyCollection<XElement> geometryElements,
        XElement featureElement,
        XNamespace gml,
        int? epsgCode,
        ref int sequence,
        ref int lostInteriorRings)
    {
        foreach (XElement geometryElement in geometryElements)
        {
            GeometrySurfaceCandidate? candidate = CreateCandidate(geometryElement, featureElement, gml, epsgCode, sequence, ref lostInteriorRings);
            sequence++;
            if (candidate is not null)
            {
                candidates.Add(candidate);
            }
        }
    }

    private static Dictionary<XName, int> BuildSupportedFeatureIndex()
    {
        Dictionary<XName, int> lookup = new Dictionary<XName, int>();
        for (int descriptorIndex = 0; descriptorIndex < SupportedFeatures.Length; descriptorIndex++)
        {
            SupportedFeatureDescriptor descriptor = SupportedFeatures[descriptorIndex];
            foreach (string localName in descriptor.LocalNames)
            {
                lookup[descriptor.Namespace + localName] = descriptorIndex;
            }
        }

        return lookup;
    }

    private static HashSet<string> BuildSupportedNamespaces()
    {
        HashSet<string> namespaces = new HashSet<string>(StringComparer.Ordinal);
        foreach (SupportedFeatureDescriptor descriptor in SupportedFeatures)
        {
            namespaces.Add(descriptor.Namespace.NamespaceName);
        }

        return namespaces;
    }

    // Reproduces the whole-document processing order: descriptors in order, and within
    // the road descriptor every grouped sidewalk before the road elements themselves.
    // That order fixes the feature order, the rejected kinds' order (it orders
    // ContextGeometryBuilder's warnings) and which parse failure is reported. A failure
    // is rethrown only after the whole file has been read, so an XML error still wins.
    private sealed class FeatureCollector
    {
        public const int SidewalkGroupPhase = 0;
        public const int FeaturePhase = 1;

        private readonly List<PlateauContextFeature>?[] buckets = new List<PlateauContextFeature>?[SupportedFeatures.Length * 2];
        private readonly HashSet<PlateauFeatureType> itemRejected = new HashSet<PlateauFeatureType>();
        private readonly Dictionary<PlateauFeatureType, (int Bucket, int Ordinal, int Sequence)> firstRejection =
            new Dictionary<PlateauFeatureType, (int, int, int)>();
        private int nextOrdinal;
        private (int Bucket, int Ordinal) failureKey;
        private ExceptionDispatchInfo? failure;

        public int NextOrdinal() => nextOrdinal++;

        public void Add(
            int descriptorIndex,
            int phase,
            int ordinal,
            Func<ISet<PlateauFeatureType>, IReadOnlyCollection<PlateauContextFeature>> parse)
        {
            int bucket = (descriptorIndex * 2) + phase;
            if (failure is not null
                && (bucket > failureKey.Bucket || (bucket == failureKey.Bucket && ordinal > failureKey.Ordinal)))
            {
                return;
            }

            itemRejected.Clear();
            try
            {
                IReadOnlyCollection<PlateauContextFeature> parsed = parse(itemRejected);
                if (parsed.Count > 0)
                {
                    (buckets[bucket] ??= new List<PlateauContextFeature>()).AddRange(parsed);
                }
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
                failureKey = (bucket, ordinal);
                return;
            }

            int sequence = 0;
            foreach (PlateauFeatureType kind in itemRejected)
            {
                (int Bucket, int Ordinal, int Sequence) key = (bucket, ordinal, sequence++);
                if (!firstRejection.TryGetValue(kind, out var existing) || key.CompareTo(existing) < 0)
                {
                    firstRejection[kind] = key;
                }
            }
        }

        public List<PlateauContextFeature> Complete(out HashSet<PlateauFeatureType> rejected)
        {
            failure?.Throw();
            List<KeyValuePair<PlateauFeatureType, (int Bucket, int Ordinal, int Sequence)>> rejections =
                new List<KeyValuePair<PlateauFeatureType, (int, int, int)>>(firstRejection);
            rejections.Sort((left, right) => left.Value.CompareTo(right.Value));
            rejected = new HashSet<PlateauFeatureType>();
            foreach (var rejection in rejections)
            {
                rejected.Add(rejection.Key);
            }

            int count = 0;
            foreach (List<PlateauContextFeature>? bucket in buckets)
            {
                count += bucket?.Count ?? 0;
            }

            List<PlateauContextFeature> features = new List<PlateauContextFeature>(count);
            foreach (List<PlateauContextFeature>? bucket in buckets)
            {
                if (bucket is not null)
                {
                    features.AddRange(bucket);
                }
            }

            return features;
        }
    }

    private static RoadChildSummary GetRoadChildSummary(
        XElement roadElement,
        XNamespace featureNamespace,
        IDictionary<XElement, RoadChildSummary> roadChildSummaries)
    {
        if (roadChildSummaries.TryGetValue(roadElement, out RoadChildSummary? cachedSummary))
        {
            return cachedSummary;
        }

        bool hasChildTrafficAreas = false;
        int maxChildLod = 0;
        foreach (XElement childContainer in roadElement.Elements())
        {
            if (childContainer.Name != featureNamespace + "trafficArea"
                && childContainer.Name != featureNamespace + "auxiliaryTrafficArea")
            {
                continue;
            }

            foreach (XElement childFeature in childContainer.Elements())
            {
                hasChildTrafficAreas = true;
                int childLod = DetermineElementMaxLod(childFeature);
                if (childLod > maxChildLod)
                {
                    maxChildLod = childLod;
                }
            }
        }

        RoadChildSummary summary = new RoadChildSummary(hasChildTrafficAreas, maxChildLod);
        roadChildSummaries[roadElement] = summary;
        return summary;
    }

    private static bool MatchesSemanticSurface(string semanticSurfaceType, IReadOnlyCollection<string> semanticSurfaceNames)
    {
        if (string.IsNullOrWhiteSpace(semanticSurfaceType))
        {
            return false;
        }

        foreach (string surfaceName in semanticSurfaceNames)
        {
            if (string.Equals(semanticSurfaceType, surfaceName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<FootprintPolygon> TryUnionCandidatePolygons(
        IReadOnlyList<GeometrySurfaceCandidate> candidates,
        GeometrySurfaceCandidate elevationSource)
    {
        GeometryFactory geometryFactory = new GeometryFactory();
        List<Polygon> polygons = new List<Polygon>(candidates.Count);

        for (int index = 0; index < candidates.Count; index++)
        {
            GeometrySurfaceCandidate candidate = candidates[index];
            (double X, double Y)[] xy = ToXyArray(candidate.Coordinates);
            LinearRing? ring = PlateauPolygonHelpers.CreateLinearRing(geometryFactory, xy);
            if (ring is null)
            {
                continue;
            }

            List<LinearRing> holeRings = new List<LinearRing>();
            if (candidate.Surface.InteriorRings is { Count: > 0 })
            {
                foreach (IReadOnlyCollection<PlateauCoordinate3D> interiorRing in candidate.Surface.InteriorRings)
                {
                    LinearRing? hole = PlateauPolygonHelpers.CreateLinearRing(geometryFactory, ToXyArray(interiorRing));
                    if (hole is not null)
                    {
                        holeRings.Add(hole);
                    }
                }
            }

            Polygon polygon;
            try
            {
                polygon = holeRings.Count > 0
                    ? geometryFactory.CreatePolygon(ring, holeRings.ToArray())
                    : geometryFactory.CreatePolygon(ring);
            }
            catch (Exception)
            {
                try
                {
                    polygon = geometryFactory.CreatePolygon(ring);
                }
                catch (Exception)
                {
                    continue;
                }
            }

            if (!polygon.IsValid)
            {
                Geometry repaired = polygon.Buffer(0d);
                if (repaired is Polygon repairedPolygon && !repairedPolygon.IsEmpty)
                {
                    polygon = repairedPolygon;
                }
                else if (repaired is MultiPolygon repairedMulti && !repairedMulti.IsEmpty)
                {
                    for (int partIndex = 0; partIndex < repairedMulti.NumGeometries; partIndex++)
                    {
                        if (repairedMulti.GetGeometryN(partIndex) is Polygon multiPart && !multiPart.IsEmpty)
                        {
                            polygons.Add(multiPart);
                        }
                    }
                    continue;
                }
                else
                {
                    continue;
                }
            }

            if (polygon.IsEmpty)
            {
                continue;
            }

            polygons.Add(polygon);
        }

        if (polygons.Count == 0)
        {
            return Array.Empty<FootprintPolygon>();
        }

        double elevationZ = elevationSource.MinZ;

        Geometry? unioned = TryRunUnion(polygons);
        if (unioned is null || unioned.IsEmpty)
        {
            return Array.Empty<FootprintPolygon>();
        }

        List<FootprintPolygon> results = new List<FootprintPolygon>();
        AppendUnionPolygons(unioned, elevationZ, results);
        return results;
    }

    private static (double X, double Y)[] ToXyArray(IReadOnlyCollection<PlateauCoordinate3D> coordinates)
    {
        (double X, double Y)[] xy = new (double X, double Y)[coordinates.Count];
        int index = 0;
        foreach (PlateauCoordinate3D coordinate in coordinates)
        {
            xy[index++] = (coordinate.X, coordinate.Y);
        }

        return xy;
    }

    private static Geometry? TryRunUnion(IReadOnlyList<Polygon> polygons)
    {
        List<Geometry> unionInputs = new List<Geometry>(polygons.Count);
        foreach (Polygon polygon in polygons)
        {
            unionInputs.Add(polygon);
        }

        try
        {
            return CascadedPolygonUnion.Union(unionInputs);
        }
        catch (Exception ex) when (ex is TopologyException || ex is ArgumentException || ex is InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine("CityGmlParser: CascadedPolygonUnion failed, retrying with UnaryUnionOp. " + ex.Message);
        }

        try
        {
            return UnaryUnionOp.Union(unionInputs);
        }
        catch (Exception ex) when (ex is TopologyException || ex is ArgumentException || ex is InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine("CityGmlParser: UnaryUnionOp also failed, falling back to first valid input. " + ex.Message);
        }

        return polygons.Count > 0 ? polygons[0] : null;
    }

    private static void AppendUnionPolygons(Geometry geometry, double z, List<FootprintPolygon> polygons)
    {
        if (geometry is Polygon polygon)
        {
            PlateauCoordinate3D[]? exterior = BuildRingFromLinearRing(polygon.ExteriorRing, z);
            if (exterior is null)
            {
                return;
            }

            List<IReadOnlyCollection<PlateauCoordinate3D>> interiors = new List<IReadOnlyCollection<PlateauCoordinate3D>>(polygon.NumInteriorRings);
            for (int holeIndex = 0; holeIndex < polygon.NumInteriorRings; holeIndex++)
            {
                PlateauCoordinate3D[]? interior = BuildRingFromLinearRing(polygon.GetInteriorRingN(holeIndex), z);
                if (interior is not null)
                {
                    interiors.Add(interior);
                }
            }

            polygons.Add(new FootprintPolygon(
                exterior,
                interiors.Count == 0
                    ? Array.Empty<IReadOnlyCollection<PlateauCoordinate3D>>()
                    : interiors.ToArray()));
            return;
        }

        if (geometry is GeometryCollection collection)
        {
            for (int index = 0; index < collection.NumGeometries; index++)
            {
                AppendUnionPolygons(collection.GetGeometryN(index), z, polygons);
            }
        }
    }

    private static PlateauCoordinate3D[]? BuildRingFromLinearRing(LineString linearRing, double z)
    {
        Coordinate[] coordinates = linearRing.Coordinates;
        if (coordinates.Length < 4)
        {
            return null;
        }

        // NTS LinearRing repeats the first coordinate at the end; drop the closing duplicate.
        int pointCount = coordinates.Length - 1;
        PlateauCoordinate3D[] ring = new PlateauCoordinate3D[pointCount];
        for (int index = 0; index < pointCount; index++)
        {
            Coordinate coordinate = coordinates[index];
            ring[index] = new PlateauCoordinate3D(coordinate.X, coordinate.Y, z);
        }

        return ring;
    }

    private static IReadOnlyCollection<PlateauGeometrySurface> BuildGeometrySurfaces(IReadOnlyCollection<GeometrySurfaceCandidate> candidates)
    {
        PlateauGeometrySurface[] surfaces = new PlateauGeometrySurface[candidates.Count];
        int index = 0;
        foreach (GeometrySurfaceCandidate candidate in candidates)
        {
            surfaces[index++] = candidate.Surface;
        }

        return surfaces;
    }

    private static int CompareCandidate(GeometrySurfaceCandidate left, GeometrySurfaceCandidate right)
    {
        int comparison = left.Priority.CompareTo(right.Priority);
        if (comparison != 0)
        {
            return comparison;
        }

        comparison = (left.HasPlanArea ? 0 : 1).CompareTo(right.HasPlanArea ? 0 : 1);
        if (comparison != 0)
        {
            return comparison;
        }

        comparison = left.AverageZ.CompareTo(right.AverageZ);
        if (comparison != 0)
        {
            return comparison;
        }

        comparison = right.PlanArea.CompareTo(left.PlanArea);
        if (comparison != 0)
        {
            return comparison;
        }

        return left.Sequence.CompareTo(right.Sequence);
    }

    private static int ExtractLod(string localName)
    {
        if (!localName.StartsWith("lod", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        int index = 3;
        int lod = 0;
        bool hasDigits = false;
        while (index < localName.Length && char.IsDigit(localName[index]))
        {
            hasDigits = true;
            lod = (lod * 10) + (localName[index] - '0');
            index++;
        }

        return hasDigits ? lod : 0;
    }

    private static void AccumulateElevationRange(
        IReadOnlyCollection<PlateauCoordinate3D> coordinates,
        ref double minZ,
        ref double maxZ)
    {
        foreach (PlateauCoordinate3D point in coordinates)
        {
            if (point.Z < minZ)
            {
                minZ = point.Z;
            }

            if (point.Z > maxZ)
            {
                maxZ = point.Z;
            }
        }
    }

    private sealed class ExtendedThemePart
    {
        public ExtendedThemePart(FootprintPolygon footprint, List<GeometrySurfaceCandidate> primaryCandidates)
        {
            Footprint = footprint;
            PrimaryCandidates = primaryCandidates;
            Surfaces = new List<GeometrySurfaceCandidate>(primaryCandidates);
            Envelope = ComputeEnvelope(footprint.ExteriorRing);
            ReferenceZ = ComputeAverageZ(footprint.ExteriorRing);
        }

        public FootprintPolygon Footprint { get; }

        public List<GeometrySurfaceCandidate> PrimaryCandidates { get; }

        public List<GeometrySurfaceCandidate> Surfaces { get; }

        public Envelope Envelope { get; }

        public double ReferenceZ { get; }

        public double? BaseElevationMeters { get; set; }

        public double? TopElevationMeters { get; set; }
    }

    private sealed class FootprintPolygon
    {
        public FootprintPolygon(
            PlateauCoordinate3D[] exteriorRing,
            IReadOnlyCollection<IReadOnlyCollection<PlateauCoordinate3D>> interiorRings)
        {
            ExteriorRing = exteriorRing;
            InteriorRings = interiorRings ?? Array.Empty<IReadOnlyCollection<PlateauCoordinate3D>>();
        }

        public PlateauCoordinate3D[] ExteriorRing { get; }

        public IReadOnlyCollection<IReadOnlyCollection<PlateauCoordinate3D>> InteriorRings { get; }
    }

    private sealed class SupportedFeatureDescriptor
    {
        public SupportedFeatureDescriptor(XNamespace @namespace, PlateauFeatureType featureType, params string[] localNames)
        {
            Namespace = @namespace;
            FeatureType = featureType;
            LocalNames = localNames;
        }

        public XNamespace Namespace { get; }

        public PlateauFeatureType FeatureType { get; }

        public IReadOnlyCollection<string> LocalNames { get; }
    }

    private enum HeightSource { None, Solid, Footprint, RoofEdge }

    private sealed class GeometrySurfaceCandidate
    {
        public PlateauGeometrySurface Surface { get; set; } = new PlateauGeometrySurface();

        public PlateauCoordinate3D[] Coordinates { get; set; } = Array.Empty<PlateauCoordinate3D>();

        public int Sequence { get; set; }

        public int Priority { get; set; }

        public bool HasPlanArea { get; set; }

        public bool IsVertical { get; set; }

        public double PlanArea { get; set; }

        public double AverageZ { get; set; }

        public double MinZ { get; set; }

        public double MaxZ { get; set; }

        public HeightSource HeightSource { get; set; }

        public bool IsNestedBuildingInstallation { get; set; }

        public bool IsNestedBridgeConstructionElement { get; set; }
    }

    private sealed class RoadChildSummary
    {
        public RoadChildSummary(bool hasChildTrafficAreas, int maxChildLod)
        {
            HasChildTrafficAreas = hasChildTrafficAreas;
            MaxChildLod = maxChildLod;
        }

        public bool HasChildTrafficAreas { get; }

        public int MaxChildLod { get; }
    }
}
