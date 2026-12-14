using RevitGeoSuite.FloorPlanExport.Core.Coordinates;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Coordinates;

/// <summary>
/// The EPSG code Revit's site CRS names: its id, else the authority of the CRS its WKT definition
/// describes, never one of the codes nested inside it (its ellipsoid, datum or base CRS).
/// </summary>
public sealed class SiteCrsEpsgTests
{
    private const string ZoneIxWkt1 =
        "PROJCS[\"JGD2011 / Japan Plane Rectangular CS IX\"," +
        "GEOGCS[\"JGD2011\",DATUM[\"Japanese_Geodetic_Datum_2011\",SPHEROID[\"GRS 1980\",6378137,298.257222101,AUTHORITY[\"EPSG\",\"7019\"]],AUTHORITY[\"EPSG\",\"1128\"]]," +
        "PRIMEM[\"Greenwich\",0,AUTHORITY[\"EPSG\",\"8901\"]],UNIT[\"degree\",0.0174532925199433,AUTHORITY[\"EPSG\",\"9122\"]],AUTHORITY[\"EPSG\",\"6668\"]]," +
        "PROJECTION[\"Transverse_Mercator\"],PARAMETER[\"latitude_of_origin\",36],PARAMETER[\"central_meridian\",139.833333333333]," +
        "PARAMETER[\"scale_factor\",0.9999],PARAMETER[\"false_easting\",0],PARAMETER[\"false_northing\",0]," +
        "UNIT[\"metre\",1,AUTHORITY[\"EPSG\",\"9001\"]],AXIS[\"Northing\",NORTH],AXIS[\"Easting\",EAST],AUTHORITY[\"EPSG\",\"6677\"]]";

    private const string ZoneIxWkt2 = """
        PROJCRS [ "JGD2011 / Japan Plane Rectangular CS IX",
            BASEGEOGCRS["JGD2011",
                DATUM["Japanese Geodetic Datum 2011",
                    ELLIPSOID["GRS 1980",6378137,298.257222101,LENGTHUNIT["metre",1]]],
                PRIMEM["Greenwich",0,ANGLEUNIT["degree",0.0174532925199433]],
                ID["EPSG",6668]],
            CONVERSION["Japan Plane Rectangular CS zone IX",
                METHOD["Transverse Mercator",ID["EPSG",9807]],
                PARAMETER["Latitude of natural origin",36,ANGLEUNIT["degree",0.0174532925199433],ID["EPSG",8801]]],
            CS[Cartesian,2],
                AXIS["northing (X)",north,ORDER[1],LENGTHUNIT["metre",1]],
                AXIS["easting (Y)",east,ORDER[2],LENGTHUNIT["metre",1]],
            USAGE[SCOPE["Cadastre, engineering survey."],AREA["Japan - onshore - Tokyo"],BBOX[24.67,138.4,37.98,141.11]],
            ID [ "EPSG" , 6677 ] ]
        """;

    [Fact]
    public void ABlankSiteIdReadsTheProjectedCrsNotItsEllipsoid()
    {
        // Observed: zone IX WKT whose first authority is its SPHEROID's (7019); the export was refused as a conflict.
        Assert.Equal(6677, SiteCrsEpsg.TryResolve("", ZoneIxWkt1));
        Assert.Equal(6677, SiteCrsEpsg.TryResolve("Some-Autodesk-CS-Name", ZoneIxWkt1));
        Assert.Null(ExportSourceCrs.Resolve(SiteCrsEpsg.TryResolve("", ZoneIxWkt1), true, 6677).AuthoritativeOutputProblem(CoordinateExportMode.SharedCoordinates));
    }

    [Fact]
    public void AWkt2DefinitionWithSpacesAndLinesReadsItsOwnIdNotItsBaseCrs()
    {
        Assert.Equal(6677, SiteCrsEpsg.TryResolve(null, ZoneIxWkt2));
        Assert.Null(ExportSourceCrs.Resolve(SiteCrsEpsg.TryResolve(null, ZoneIxWkt2), true, 6677).Conflict);
    }

    [Fact]
    public void BracketsQuotesAndAuthorityTextInsideStringsAreNotStructure()
    {
        string wkt = "PROJCS[\"Zone ]IX[ \"\"site\"\" AUTHORITY[\"\"EPSG\"\",\"\"4326\"\"]\",GEOGCS[\"x\",AUTHORITY[\"EPSG\",\"6668\"]]," +
                     "AUTHORITY[\"EPSG\",\"6677\"]]";

        Assert.Equal(6677, SiteCrsEpsg.TryResolve("", wkt));
    }

    [Fact]
    public void AnOuterCrsWithoutAnAuthorityIsNotGivenANestedOne()
    {
        // Its GEOGCS is 6668, but the PROJCS itself names no code: nothing is guessed.
        string wkt = ZoneIxWkt1.Replace(",AUTHORITY[\"EPSG\",\"6677\"]]", "]");

        Assert.Null(SiteCrsEpsg.TryResolve("", wkt));
        // The site declares a CRS that cannot be read, so the saved project CRS is not put in its place.
        Assert.Null(ExportSourceCrs.Resolve(SiteCrsEpsg.TryResolve("", wkt), true, 6677).Epsg);
    }

    [Fact]
    public void AnOuterAuthorityThatIsNotEpsgOrIsNotOneCodeReadsAsNone()
    {
        Assert.Null(SiteCrsEpsg.TryResolve("", "PROJCS[\"x\",GEOGCS[\"y\",AUTHORITY[\"EPSG\",\"6668\"]],AUTHORITY[\"ESRI\",\"102610\"]]"));
        Assert.Null(SiteCrsEpsg.TryResolve("", "PROJCRS[\"x\",BASEGEOGCRS[\"y\",ID[\"EPSG\",6668]],ID[\"EPSG\",6677],ID[\"EPSG\",6676]]"));
        Assert.Equal(6677, SiteCrsEpsg.TryResolve("", "PROJCRS[\"x\",ID[\"ESRI\",1],ID[\"EPSG\",6677],ID[\"epsg\",\"6677\"]]"));
    }

    [Fact]
    public void ADefinitionThatIsNotWholeWktReadsAsNone()
    {
        Assert.Null(SiteCrsEpsg.TryResolve("", ZoneIxWkt1.Substring(0, ZoneIxWkt1.Length - 1)));
        Assert.Null(SiteCrsEpsg.TryResolve("", ZoneIxWkt1 + "]"));
        Assert.Null(SiteCrsEpsg.TryResolve("", "PROJCS[\"unterminated,AUTHORITY[\"EPSG\",\"6677\"]]"));
        Assert.Null(SiteCrsEpsg.TryResolve("", "<CoordinateSystem><Authority>EPSG:6677</Authority></CoordinateSystem>"));
        Assert.Null(SiteCrsEpsg.TryResolve("", "AUTHORITY[\"EPSG\",\"6677\"]"));
    }

    [Fact]
    public void AnOuterCodeThatDisagreesWithTheSavedProjectCrsIsStillRefused()
    {
        string zoneViii = ZoneIxWkt1.Replace("\"6677\"]]", "\"6676\"]]");

        ExportSourceCrs source = ExportSourceCrs.Resolve(SiteCrsEpsg.TryResolve("", zoneViii), true, 6677);

        Assert.Equal(6676, source.Epsg);
        Assert.NotNull(source.Conflict);
    }

    [Fact]
    public void ASiteWithNoCrsLeavesTheSavedProjectCrs()
    {
        Assert.Null(SiteCrsEpsg.TryResolve("", ""));
        Assert.Null(SiteCrsEpsg.TryResolve(null, null));

        ExportSourceCrs source = ExportSourceCrs.Resolve(SiteCrsEpsg.TryResolve("", ""), false, 6677);
        Assert.Equal((6677, ExportSourceCrsOrigin.SavedProject), (source.Epsg!.Value, source.Origin));
    }

    [Fact]
    public void ARecognizedSiteIdStillComesFirst()
    {
        Assert.Equal(6677, SiteCrsEpsg.TryResolve("EPSG:6677", ""));
        Assert.Equal(6677, SiteCrsEpsg.TryResolve("EPSG:6677", "PROJCS[\"x\",AUTHORITY[\"EPSG\",\"6676\"]]"));
    }
}
