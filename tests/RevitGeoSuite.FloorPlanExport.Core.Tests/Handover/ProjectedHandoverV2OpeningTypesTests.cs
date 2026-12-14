using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Handover;

public sealed class ProjectedHandoverV2OpeningTypesTests
{
    private const double Ft = ProjectedHandoverTransform.MetersToFeet;

    private static OpeningTypeDimensions KitDefaultType(string familyId)
    {
        var dims = StarterKitSpecLoader.LoadEmbedded().Spec!.FindFamily(familyId)!.DefaultDimensionsMm;
        return new OpeningTypeDimensions(familyId, dims.WidthMm / 1000.0 * Ft, dims.HeightMm / 1000.0 * Ft);
    }

    [Theory]
    [InlineData(StarterKitCatalogSelector.DoorAutoId, 2.4, 2.4)]
    [InlineData(StarterKitCatalogSelector.DoorSwingId, 0.9, 2.1)]
    [InlineData(StarterKitCatalogSelector.OpeningId, 2.0, 2.4)]
    public void StarterKitFamiliesHaveAFixedBodyAtTheirSpecSize(string familyName, double widthM, double heightM)
    {
        FixedOpeningBody body = ProjectedHandoverV2OpeningTypes.StarterKitBody(familyName.ToLowerInvariant())!.Value;

        Assert.Equal(widthM * Ft, body.WidthFeet!.Value, 9);
        Assert.Equal(heightM * Ft, body.HeightFeet!.Value, 9);
    }

    [Fact]
    public void AnUnknownKitOpeningFamilyIsFixedAtNoSize()
    {
        FixedOpeningBody body = ProjectedHandoverV2OpeningTypes.StarterKitBody("KNZ_OPEN_Revolving")!.Value;

        Assert.Null(body.WidthFeet);
        Assert.Null(body.HeightFeet);
        Assert.NotNull(ProjectedHandoverV2OpeningTypes.Choose(
            new[] { new OpeningTypeDimensions("KNZ_OPEN_Revolving", 2.4 * Ft, 2.4 * Ft) }, 2.4, 2.4, body).CutReason);
    }

    [Fact]
    public void OtherFamiliesAreResizable()
    {
        Assert.Null(ProjectedHandoverV2OpeningTypes.StarterKitBody("M_Single-Flush"));
        Assert.Null(ProjectedHandoverV2OpeningTypes.StarterKitBody(null));
    }

    [Fact]
    public void StarterKitDoorAtItsBodySizeReusesTheKitType()
    {
        var choice = ProjectedHandoverV2OpeningTypes.Choose(
            new[] { KitDefaultType(StarterKitCatalogSelector.DoorAutoId) },
            2.4,
            2.4,
            ProjectedHandoverV2OpeningTypes.StarterKitBody(StarterKitCatalogSelector.DoorAutoId));

        Assert.Null(choice.CutReason);
        Assert.Equal(0, choice.ReuseIndex);
    }

    [Theory]
    [InlineData(1.8, 2.4)]
    [InlineData(2.4, 2.1)]
    public void StarterKitDoorAtAnotherSizeIsCutNotResized(double widthM, double heightM)
    {
        var choice = ProjectedHandoverV2OpeningTypes.Choose(
            new[] { KitDefaultType(StarterKitCatalogSelector.DoorAutoId) },
            widthM,
            heightM,
            ProjectedHandoverV2OpeningTypes.StarterKitBody(StarterKitCatalogSelector.DoorAutoId));

        Assert.Null(choice.ReuseIndex);
        Assert.Null(choice.DuplicateName);
        Assert.Contains("2.4 x 2.4", choice.CutReason);
        Assert.Contains($"{widthM} x {heightM}", choice.CutReason);
    }

    [Fact]
    public void AResizedStarterKitTypeIsNotTrusted()
    {
        // An earlier sync duplicated the kit type and set Width to 1.8 m; its jambs still build 2.4 m.
        var types = new[]
        {
            KitDefaultType(StarterKitCatalogSelector.DoorAutoId),
            new OpeningTypeDimensions("KNZ_1800x2400", 1.8 * Ft, 2.4 * Ft),
        };

        var choice = ProjectedHandoverV2OpeningTypes.Choose(
            types, 1.8, 2.4, ProjectedHandoverV2OpeningTypes.StarterKitBody(StarterKitCatalogSelector.DoorAutoId));

        Assert.Null(choice.ReuseIndex);
        Assert.NotNull(choice.CutReason);
    }

    [Fact]
    public void AStarterKitFamilyWithoutATypeAtItsBodySizeIsCut()
    {
        var choice = ProjectedHandoverV2OpeningTypes.Choose(
            new[] { new OpeningTypeDimensions("Edited", 2.0 * Ft, 2.4 * Ft), new OpeningTypeDimensions("Undeclared", null, null) },
            2.4,
            2.4,
            ProjectedHandoverV2OpeningTypes.StarterKitBody(StarterKitCatalogSelector.DoorAutoId));

        Assert.Null(choice.ReuseIndex);
        Assert.Contains("no type", choice.CutReason);
    }

    [Fact]
    public void ResizableFamilyGetsItsOwnVariantType()
    {
        var types = new[] { new OpeningTypeDimensions("Default", 0.9 * Ft, 2.1 * Ft) };

        var choice = ProjectedHandoverV2OpeningTypes.Choose(types, 1.8, 2.4, null);

        Assert.Null(choice.CutReason);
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

        var choice = ProjectedHandoverV2OpeningTypes.Choose(types, 1.8, 2.4, null);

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

        Assert.Equal(1, ProjectedHandoverV2OpeningTypes.Choose(types, 1.8, 2.4, null).ReuseIndex);
        Assert.Equal(0, ProjectedHandoverV2OpeningTypes.Choose(types, 0.9, 2.1, null).ReuseIndex);
    }

    [Fact]
    public void AVariantNameThatHasADifferentSizeIsCut()
    {
        var types = new[]
        {
            new OpeningTypeDimensions("Default", 2.4 * Ft, 2.4 * Ft),
            new OpeningTypeDimensions("knz_1800x2400", 1.9 * Ft, 2.4 * Ft),
        };

        var choice = ProjectedHandoverV2OpeningTypes.Choose(types, 1.8, 2.4, null);

        Assert.Null(choice.ReuseIndex);
        Assert.Null(choice.DuplicateName);
        Assert.Contains("KNZ_1800x2400", choice.CutReason);
    }

    [Fact]
    public void EmptyFamilyIsCut()
    {
        Assert.NotNull(ProjectedHandoverV2OpeningTypes.Choose(new OpeningTypeDimensions[0], 1.8, 2.4, null).CutReason);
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
