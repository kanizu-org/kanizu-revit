using System;
using System.Collections.Generic;
using System.Linq;
using RevitGeoSuite.Core.Mesh;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>Online linework is linked per grid: every feature goes to exactly one selected grid.</summary>
public sealed class PlateauOnlineLineworkGridTests
{
    private static readonly KeyValuePair<string, MeshBounds>[] Grids = new[] { "53394611", "53394612" }
        .Select(id => new KeyValuePair<string, MeshBounds>(id, new JapanMeshCalculator().GetBounds(new MeshCode { Value = id })))
        .ToArray();

    [Fact]
    public void A_feature_goes_to_the_selected_grid_that_holds_its_centre()
    {
        Assert.Equal("53394612", PlateauOnlineImportHandler.AssignGrid((0d, 0d), Grids, _ => Centre("53394612")));
        Assert.Equal("53394611", PlateauOnlineImportHandler.AssignGrid((0d, 0d), Grids, _ => Centre("53394611")));
    }

    [Fact]
    public void A_feature_outside_every_selected_grid_goes_to_the_nearest_one()
    {
        MeshBounds east = new JapanMeshCalculator().GetBounds(new MeshCode { Value = "53394612" });
        (double, double) beyondEast = ((east.SouthLatitude + east.NorthLatitude) / 2d, east.EastLongitude + 0.001d);

        Assert.Equal("53394612", PlateauOnlineImportHandler.AssignGrid((0d, 0d), Grids, _ => beyondEast));
    }

    [Fact]
    public void An_unplaceable_feature_stops_the_import()
    {
        Assert.Throws<InvalidOperationException>(() => PlateauOnlineImportHandler.AssignGrid((0d, 0d), Grids, _ => null));
    }

    private static (double, double) Centre(string gridId)
    {
        MeshBounds bounds = new JapanMeshCalculator().GetBounds(new MeshCode { Value = gridId });
        return ((bounds.SouthLatitude + bounds.NorthLatitude) / 2d, (bounds.WestLongitude + bounds.EastLongitude) / 2d);
    }
}
