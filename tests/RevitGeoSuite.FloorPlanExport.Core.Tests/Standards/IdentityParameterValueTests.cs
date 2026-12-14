using System;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Standards;

/// <summary>
/// Which parameter holds an element's GIS identity when the standard GUID and parameters of the same
/// name both exist, and when a Send may go ahead with a level's id (W2-R1 P1-6).
/// </summary>
public sealed class IdentityParameterValueTests
{
    private const string LevelId = GisSharedParameters.LevelId;

    [Fact]
    public void TheStandardGuidParameterWinsOverAnotherOfTheSameName()
    {
        // Observed: a project parameter named level_id beside the standard one; a by-name read could take either.
        IdentityParameterValue value = IdentityParameterValue.Choose(LevelId, hasStandard: true, standardValue: "lvl-a", sameNameValues: new[] { "lvl-b" });

        Assert.Equal(("lvl-a", IdentityValueSource.Standard), (value.Value, value.Source));
        Assert.Null(LevelIdentity.Problem("1F", 101, value));
    }

    [Fact]
    public void AModelThatKeptItsOwnDefinitionIsReadByNameWhenThatIsUnambiguous()
    {
        IdentityParameterValue value = IdentityParameterValue.Choose(LevelId, hasStandard: false, standardValue: null, sameNameValues: new[] { " lvl-legacy " });

        Assert.Equal(("lvl-legacy", IdentityValueSource.Legacy), (value.Value, value.Source));
        Assert.Equal(IdentityWriteTarget.None, value.WriteTarget);
    }

    [Fact]
    public void AnEmptyStandardParameterDoesNotHideAnIdTheModelAlreadyHas()
    {
        // A new id would replace the one Kanizu knows the level by.
        IdentityParameterValue value = IdentityParameterValue.Choose(LevelId, hasStandard: true, standardValue: "  ", sameNameValues: new[] { "lvl-legacy" });

        Assert.Equal(("lvl-legacy", IdentityValueSource.Legacy), (value.Value, value.Source));
        Assert.Equal(IdentityWriteTarget.None, value.WriteTarget);
    }

    [Fact]
    public void SameNamedParametersWithDifferentIdsAreAmbiguousAndNothingIsWritten()
    {
        IdentityParameterValue value = IdentityParameterValue.Choose(LevelId, hasStandard: false, standardValue: null, sameNameValues: new[] { "lvl-a", "lvl-b" });

        Assert.Null(value.Value);
        Assert.Equal(IdentityValueSource.Ambiguous, value.Source);
        Assert.Equal(IdentityWriteTarget.None, value.WriteTarget);
        Assert.Contains("lvl-a", value.Problem);
        Assert.Contains("lvl-b", value.Problem);

        // Two copies of the same id are one identity.
        Assert.Equal("lvl-a", IdentityParameterValue.Choose(LevelId, false, null, new[] { "lvl-a", "lvl-a" }).Value);
        // Two empty parameters of that name and no standard one: there is nowhere certain to write.
        Assert.Equal(IdentityValueSource.Ambiguous, IdentityParameterValue.Choose(LevelId, false, null, new string?[] { null, "" }).Source);
    }

    [Fact]
    public void AnEmptyIdIsWrittenIntoTheStandardParameterOrTheOnlyOneThereIs()
    {
        Assert.Equal(IdentityWriteTarget.Standard, IdentityParameterValue.Choose(LevelId, true, null, Array.Empty<string?>()).WriteTarget);
        Assert.Equal(IdentityWriteTarget.Standard, IdentityParameterValue.Choose(LevelId, true, "", new string?[] { "" }).WriteTarget);
        Assert.Equal(IdentityWriteTarget.Legacy, IdentityParameterValue.Choose(LevelId, false, null, new string?[] { null }).WriteTarget);

        IdentityParameterValue missing = IdentityParameterValue.Choose(LevelId, false, null, Array.Empty<string?>());
        Assert.Equal((IdentityValueSource.Missing, IdentityWriteTarget.None), (missing.Source, missing.WriteTarget));
    }

    [Fact]
    public void ASendWithALevelWithoutASavedIdIsRefusedWithWhatToDo()
    {
        string? missing = LevelIdentity.Problem("B1", 7, IdentityParameterValue.Choose(LevelId, false, null, Array.Empty<string?>()));
        string? empty = LevelIdentity.Problem("2F", 8, IdentityParameterValue.Choose(LevelId, true, null, Array.Empty<string?>()));
        string? ambiguous = LevelIdentity.Problem("3F", 9, IdentityParameterValue.Choose(LevelId, false, null, new[] { "x", "y" }));

        Assert.Contains("B1", missing);
        Assert.Contains("no level_id parameter", missing);
        Assert.Contains("could not be saved", empty);
        Assert.Contains("x", ambiguous);

        InvalidOperationException refused = Assert.Throws<InvalidOperationException>(() => LevelIdentity.ThrowIfAny(new[] { missing, null, empty, ambiguous }));
        Assert.Contains("B1", refused.Message);
        Assert.Contains("2F", refused.Message);
        Assert.Contains("3F", refused.Message);
        Assert.Contains("Send", refused.Message);

        LevelIdentity.ThrowIfAny(new string?[] { null, null });
    }

    [Fact]
    public void SeveralLegacyParametersThatAgreeAreReadButNotRewritten()
    {
        // Observed: two non-standard 'id' parameters both hold "a"; a copy's new id went into one only.
        IdentityParameterValue value = IdentityParameterValue.Choose(GisSharedParameters.Id, false, null, new[] { "a", " a " });

        Assert.Equal(("a", IdentityValueSource.Legacy), (value.Value, value.Source));
        Assert.Contains("2 parameters named 'id'", value.RewriteProblem);
        // An empty standard parameter does not change that: the id stays in the legacy ones.
        Assert.NotNull(IdentityParameterValue.Choose(GisSharedParameters.Id, true, "", new[] { "a", "a" }).RewriteProblem);
        // What the rewrite left behind: the element's id can no longer be read.
        Assert.Equal(IdentityValueSource.Ambiguous, IdentityParameterValue.Choose(GisSharedParameters.Id, false, null, new[] { "b", "a" }).Source);
    }

    [Fact]
    public void TheStandardParameterOrOneLegacyHolderMayBeRewritten()
    {
        Assert.Null(IdentityParameterValue.Choose(GisSharedParameters.Id, true, "a", new[] { "a", "a" }).RewriteProblem);
        Assert.Null(IdentityParameterValue.Choose(GisSharedParameters.Id, false, null, new[] { "a" }).RewriteProblem);
        Assert.Null(IdentityParameterValue.Choose(GisSharedParameters.Id, false, null, new string?[] { "a", "", null }).RewriteProblem);
    }
}
