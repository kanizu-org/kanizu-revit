using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.SharedUI.Shell;

namespace RevitGeoSuite.Shell.Handlers;

/// <summary>
/// The themes and geometry a local <c>plateau.importTiles</c> request builds. Requests without the
/// fields keep the previous defaults: all six themes as lightweight extrusions.
/// </summary>
internal sealed class PlateauLocalImportChoices
{
    public const string InvalidChoicesCode = "PLATEAU_IMPORT_CHOICES_INVALID";

    /// <summary>
    /// The original six themes imported when a request omits <c>featureTypes</c>.
    /// Additional themes (Railway, WaterBody, Square, CityFurniture) stay opt-in.
    /// </summary>
    private static readonly PlateauFeatureType[] DefaultFeatureTypes =
    {
        PlateauFeatureType.Building,
        PlateauFeatureType.Bridge,
        PlateauFeatureType.Road,
        PlateauFeatureType.Sidewalk,
        PlateauFeatureType.Vegetation,
        PlateauFeatureType.LandUse,
    };

    private static readonly PlateauFeatureType[] SupportedFeatureTypes =
    {
        PlateauFeatureType.Building,
        PlateauFeatureType.Bridge,
        PlateauFeatureType.Road,
        PlateauFeatureType.Sidewalk,
        PlateauFeatureType.Vegetation,
        PlateauFeatureType.LandUse,
        PlateauFeatureType.Railway,
        PlateauFeatureType.WaterBody,
        PlateauFeatureType.Square,
        PlateauFeatureType.CityFurniture,
    };

    private static readonly PlateauGeometryImportMode[] SupportedGeometryModes =
    {
        PlateauGeometryImportMode.LightweightExtrusion,
        PlateauGeometryImportMode.DetailedDirectShape,
        PlateauGeometryImportMode.LightweightMassOnRelief,
    };

    public static readonly IReadOnlyList<string> FeatureTypeCodes = SupportedFeatureTypes.Select(type => type.ToString()).ToArray();

    public static readonly IReadOnlyList<string> GeometryModeCodes = SupportedGeometryModes.Select(mode => mode.ToString()).ToArray();

    private PlateauLocalImportChoices(IReadOnlyList<PlateauFeatureType> featureTypes, PlateauGeometryImportMode geometryMode)
    {
        FeatureTypes = featureTypes;
        GeometryMode = geometryMode;
        ScanTypes = geometryMode == PlateauGeometryImportMode.LightweightMassOnRelief
            ? featureTypes.Concat(new[] { PlateauFeatureType.Relief }).ToArray()
            : featureTypes;
    }

    /// <summary>The themes that become shapes and whose earlier shapes may be replaced.</summary>
    public IReadOnlyList<PlateauFeatureType> FeatureTypes { get; }

    public PlateauGeometryImportMode GeometryMode { get; }

    /// <summary>The themes read from disk: the output themes, plus Relief when mass on relief samples it.</summary>
    public IReadOnlyList<PlateauFeatureType> ScanTypes { get; }

    /// <summary>Validates the request before any job starts. Refusals carry <see cref="InvalidChoicesCode"/>.</summary>
    public static PlateauLocalImportChoices Parse(JObject? request)
    {
        JToken? featureTypesToken = Explicit(request, "featureTypes");
        JToken? geometryModeToken = Explicit(request, "geometryMode");
        if (featureTypesToken is null && geometryModeToken is null)
        {
            return new PlateauLocalImportChoices(DefaultFeatureTypes, PlateauGeometryImportMode.LightweightExtrusion);
        }

        if (string.Equals(request?.Value<string>("mode"), "dxf", StringComparison.OrdinalIgnoreCase))
        {
            throw Refuse("Theme and geometry choices apply only to local solids imports. Remove them for a DXF basemap.");
        }

        if (string.IsNullOrWhiteSpace(request?["documentId"]?.Type == JTokenType.String ? request.Value<string>("documentId") : null))
        {
            throw Refuse("Theme and geometry choices need the documentId of the project they were made for.");
        }

        IReadOnlyList<PlateauFeatureType> featureTypes = featureTypesToken is null
            ? DefaultFeatureTypes
            : ParseFeatureTypes(featureTypesToken);
        PlateauGeometryImportMode geometryMode = geometryModeToken is null
            ? PlateauGeometryImportMode.LightweightExtrusion
            : ParseGeometryMode(geometryModeToken);
        return new PlateauLocalImportChoices(featureTypes, geometryMode);
    }

    private static JToken? Explicit(JObject? request, string name)
    {
        JToken? token = request?[name];
        return token is null || token.Type == JTokenType.Null ? null : token;
    }

    private static IReadOnlyList<PlateauFeatureType> ParseFeatureTypes(JToken token)
    {
        if (token is not JArray array || array.Count == 0)
        {
            throw Refuse("Choose at least one PLATEAU theme to import.");
        }

        var chosen = new HashSet<PlateauFeatureType>();
        foreach (JToken item in array)
        {
            string? code = item.Type == JTokenType.String ? item.Value<string>() : null;
            int index = code is null ? -1 : IndexOf(FeatureTypeCodes, code);
            if (index < 0)
            {
                throw Refuse($"'{item}' is not a PLATEAU theme this import supports. Use {string.Join(", ", FeatureTypeCodes)}.");
            }

            chosen.Add(SupportedFeatureTypes[index]);
        }

        return SupportedFeatureTypes.Where(chosen.Contains).ToArray();
    }

    private static PlateauGeometryImportMode ParseGeometryMode(JToken token)
    {
        string? code = token.Type == JTokenType.String ? token.Value<string>() : null;
        int index = code is null ? -1 : IndexOf(GeometryModeCodes, code);
        if (index < 0)
        {
            throw Refuse($"'{token}' is not a PLATEAU geometry choice this import supports. Use {string.Join(", ", GeometryModeCodes)}.");
        }

        return SupportedGeometryModes[index];
    }

    private static int IndexOf(IReadOnlyList<string> codes, string code)
    {
        for (int i = 0; i < codes.Count; i++)
        {
            if (string.Equals(codes[i], code, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static RpcFailureException Refuse(string message) => new RpcFailureException(InvalidChoicesCode, message);
}
