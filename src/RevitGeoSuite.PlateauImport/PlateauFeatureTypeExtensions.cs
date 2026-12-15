using System;

namespace RevitGeoSuite.PlateauImport;

public static class PlateauFeatureTypeExtensions
{
    /// <summary>The opt-in themes imported only as local 3D context: Railway, WaterBody, Square and CityFurniture.</summary>
    internal static bool IsExtendedLocalTheme(this PlateauFeatureType featureType)
    {
        return featureType == PlateauFeatureType.Railway
            || featureType == PlateauFeatureType.WaterBody
            || featureType == PlateauFeatureType.Square
            || featureType == PlateauFeatureType.CityFurniture;
    }

    public static string GetDisplayName(this PlateauFeatureType featureType)
    {
        switch (featureType)
        {
            case PlateauFeatureType.Building:
                return "Building";
            case PlateauFeatureType.Bridge:
                return "Bridge";
            case PlateauFeatureType.Road:
                return "Road";
            case PlateauFeatureType.Sidewalk:
                return "Sidewalk";
            case PlateauFeatureType.Vegetation:
                return "Vegetation";
            case PlateauFeatureType.Relief:
                return "Relief";
            case PlateauFeatureType.LandUse:
                return "Land use";
            case PlateauFeatureType.Railway:
                return "Railway";
            case PlateauFeatureType.WaterBody:
                return "Water body";
            case PlateauFeatureType.Square:
                return "Square";
            case PlateauFeatureType.CityFurniture:
                return "City furniture";
            default:
                throw new ArgumentOutOfRangeException(nameof(featureType), featureType, "Unsupported PLATEAU feature type.");
        }
    }

    public static string GetPluralDisplayName(this PlateauFeatureType featureType)
    {
        switch (featureType)
        {
            case PlateauFeatureType.Building:
                return "Buildings";
            case PlateauFeatureType.Bridge:
                return "Bridges";
            case PlateauFeatureType.Road:
                return "Roads";
            case PlateauFeatureType.Sidewalk:
                return "Sidewalks";
            case PlateauFeatureType.Vegetation:
                return "Vegetation";
            case PlateauFeatureType.Relief:
                return "Relief";
            case PlateauFeatureType.LandUse:
                return "Land use";
            case PlateauFeatureType.Railway:
                return "Railways";
            case PlateauFeatureType.WaterBody:
                return "Water bodies";
            case PlateauFeatureType.Square:
                return "Squares";
            case PlateauFeatureType.CityFurniture:
                return "City furniture";
            default:
                throw new ArgumentOutOfRangeException(nameof(featureType), featureType, "Unsupported PLATEAU feature type.");
        }
    }
}
