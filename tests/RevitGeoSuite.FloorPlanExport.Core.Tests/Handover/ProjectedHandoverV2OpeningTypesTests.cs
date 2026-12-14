using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Handover;

public sealed class ProjectedHandoverV2OpeningTypesTests
{
    private const double Ft = ProjectedHandoverTransform.MetersToFeet;

    [Fact]
    public void StarterKitDefaultTypeIsNotReusedForANarrowerDoor()
    {
        var dims = StarterKitSpecLoader.LoadEmbedded().Spec!.FindFamily(StarterKitCatalogSelector.DoorAutoId)!.DefaultDimensionsMm;
        var kitType = new OpeningTypeDimensions("KNZ_OPEN_DoorAuto", dims.WidthMm / 1000.0 * Ft, dims.HeightMm / 1000.0 * Ft);

        var choice = ProjectedHandoverV2OpeningTypes.Choose(new[] { kitType }, 1.8, 2.4);

        Assert.Null(choice.Error);
        Assert.Null(choice.ReuseIndex);
        Assert.Equal(0, choice.DuplicateFromIndex);
        Assert.Equal("KNZ_1800x2400", choice.DuplicateName);
    }

    [Fact]
    public void ReusesTheTypeWhoseSizeMatches()
    {
        var types = new[]
        {
            new OpeningTypeDimensions("Default", 2.4 * Ft, 2.4 * Ft),
            new OpeningTypeDimensions("KNZ_1800x2400", 1.8 * Ft, 2.4 * Ft),
        };

        var choice = ProjectedHandoverV2OpeningTypes.Choose(types, 1.8, 2.4);

        Assert.Equal(1, choice.ReuseIndex);
        Assert.Null(choice.DuplicateName);
    }

    [Fact]
    public void PrefersADeclaredMatchOverATypeThatLeavesSizeToTheInstance()
    {
        var types = new[]
        {
            new OpeningTypeDimensions("Instance sized", null, null),
            new OpeningTypeDimensions("1800", 1.8 * Ft, 2.4 * Ft),
        };

        Assert.Equal(1, ProjectedHandoverV2OpeningTypes.Choose(types, 1.8, 2.4).ReuseIndex);
        Assert.Equal(0, ProjectedHandoverV2OpeningTypes.Choose(types, 0.9, 2.1).ReuseIndex);
    }

    [Fact]
    public void RefusesToReuseAVariantNameThatHasADifferentSize()
    {
        var types = new[]
        {
            new OpeningTypeDimensions("Default", 2.4 * Ft, 2.4 * Ft),
            new OpeningTypeDimensions("knz_1800x2400", 1.9 * Ft, 2.4 * Ft),
        };

        var choice = ProjectedHandoverV2OpeningTypes.Choose(types, 1.8, 2.4);

        Assert.Null(choice.ReuseIndex);
        Assert.Null(choice.DuplicateName);
        Assert.Contains("KNZ_1800x2400", choice.Error);
    }

    [Fact]
    public void EmptyFamilyFails()
    {
        Assert.NotNull(ProjectedHandoverV2OpeningTypes.Choose(new OpeningTypeDimensions[0], 1.8, 2.4).Error);
    }

    [Theory]
    [InlineData(1.8, 2.4, true)]
    [InlineData(1.804, 2.396, true)]
    [InlineData(2.4, 2.4, false)]
    [InlineData(1.8, 2.1, false)]
    public void SizeMatchesWithinFiveMillimetres(double builtWidth, double builtHeight, bool expected)
    {
        Assert.Equal(expected, ProjectedHandoverV2OpeningTypes.SizeMatches(builtWidth * Ft, builtHeight * Ft, 1.8, 2.4));
    }

    [Fact]
    public void UnknownBuiltSizeDoesNotMatch()
    {
        Assert.False(ProjectedHandoverV2OpeningTypes.SizeMatches(null, 2.4 * Ft, 1.8, 2.4));
        Assert.False(ProjectedHandoverV2OpeningTypes.SizeMatches(1.8 * Ft, null, 1.8, 2.4));
    }
}
