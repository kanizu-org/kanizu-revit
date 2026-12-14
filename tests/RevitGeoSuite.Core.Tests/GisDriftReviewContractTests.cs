using System;
using System.IO;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.SharedUI.Web.Contracts;
using Xunit;

namespace RevitGeoSuite.Core.Tests;

/// <summary>Review GDB edits: the opaque review stamp the inspect returns and every write echoes.</summary>
public sealed class GisDriftReviewContractTests
{
    [Theory]
    [InlineData("GisDriftInspectResponse")]
    [InlineData("GisDriftApplyRequest")]
    [InlineData("GisShapeApplyRequest")]
    public void TheGeneratedContractCarriesAnOptionalReviewStamp(string name)
    {
        string generated = File.ReadAllText(TestPaths.GetRepoPath(
            Path.Combine("src", "RevitGeoSuite.SharedUI.Web", "src", "lib", "bridge", "contracts.generated.ts")));

        Match body = Regex.Match(generated, @"export interface " + name + @" \{(?<body>[^}]*)\}");

        Assert.True(body.Success, name + " is missing from contracts.generated.ts.");
        Assert.Contains("  reviewStamp?: string | null\n", body.Groups["body"].Value.Replace("\r\n", "\n"), StringComparison.Ordinal);
    }

    [Fact]
    public void TheStampTravelsAsReviewStampAndDefaultsToNone()
    {
        Assert.Null(new GisDriftInspectResponse().ReviewStamp);
        Assert.Null(new GisDriftApplyRequest().ReviewStamp);
        Assert.Null(new GisShapeApplyRequest().ReviewStamp);

        Assert.Equal("gdr1:x", JObject.Parse("{\"path\":\"p\",\"reviewStamp\":\"gdr1:x\"}").ToObject<GisDriftApplyRequest>()!.ReviewStamp);
        Assert.Equal("gdr1:y", JObject.Parse("{\"path\":\"p\",\"reviewStamp\":\"gdr1:y\"}").ToObject<GisShapeApplyRequest>()!.ReviewStamp);
        Assert.Null(JObject.Parse("{\"path\":\"p\"}").ToObject<GisDriftApplyRequest>()!.ReviewStamp);
    }
}
