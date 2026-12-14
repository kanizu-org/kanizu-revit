using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.SharedUI.Web.Contracts;
using Xunit;

namespace RevitGeoSuite.Core.Tests;

/// <summary>Check model: the opaque review stamp the checks return and every repair echoes.</summary>
public sealed class GisStandardReviewContractTests
{
    [Theory]
    [InlineData("GisStandardInspectResponse")]
    [InlineData("GisTemplateReadinessResponse")]
    [InlineData("GisStandardSetupRequest")]
    [InlineData("GisStandardPrepareTemplateRequest")]
    [InlineData("GisFixFloorTypesRequest")]
    [InlineData("GisResetFloorTypeRequest")]
    public void TheGeneratedContractCarriesAnOptionalReviewStamp(string name)
    {
        string generated = File.ReadAllText(TestPaths.GetRepoPath(
            Path.Combine("src", "RevitGeoSuite.SharedUI.Web", "src", "lib", "bridge", "contracts.generated.ts")));

        Match body = Regex.Match(generated, @"export interface " + name + @" \{(?<body>[^}]*)\}");

        Assert.True(body.Success, name + " is missing from contracts.generated.ts.");
        Assert.Contains("  reviewStamp?: string | null\n", body.Groups["body"].Value.Replace("\r\n", "\n"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("gisStandard.setup", typeof(GisStandardSetupRequest))]
    [InlineData("gisStandard.prepareTemplate", typeof(GisStandardPrepareTemplateRequest))]
    [InlineData("gisStandard.fixFloorTypes", typeof(GisFixFloorTypesRequest))]
    [InlineData("gisStandard.resetFloorType", typeof(GisResetFloorTypeRequest))]
    public void EveryRepairIsRegisteredWithARequestThatCarriesTheStamp(string method, Type request)
    {
        RpcMethodAttribute entry = typeof(RpcMethodAttribute).Assembly
            .GetCustomAttributes<RpcMethodAttribute>()
            .Single(attribute => attribute.Method == method);

        Assert.Equal(request, entry.RequestType);
        Assert.NotNull(request.GetProperty("ReviewStamp"));
    }

    [Fact]
    public void TheStampTravelsAsReviewStampAndDefaultsToNone()
    {
        Assert.Null(new GisStandardInspectResponse().ReviewStamp);
        Assert.Null(new GisTemplateReadinessResponse().ReviewStamp);
        Assert.Null(new GisStandardSetupRequest().ReviewStamp);

        Assert.Equal("gsr1:a", JObject.Parse("{\"reviewStamp\":\"gsr1:a\"}").ToObject<GisStandardSetupRequest>()!.ReviewStamp);
        GisStandardPrepareTemplateRequest prepare = JObject.Parse("{\"documentKey\":\"path:A\",\"reviewStamp\":\"gsr1:b\"}").ToObject<GisStandardPrepareTemplateRequest>()!;
        Assert.Equal("path:A", prepare.DocumentKey);
        Assert.Equal("gsr1:b", prepare.ReviewStamp);
        Assert.Equal("gsr1:c", JObject.Parse("{\"accepted\":[],\"reviewStamp\":\"gsr1:c\"}").ToObject<GisFixFloorTypesRequest>()!.ReviewStamp);
        GisResetFloorTypeRequest reset = JObject.Parse("{\"floorTypeId\":11,\"reviewStamp\":\"gsr1:d\"}").ToObject<GisResetFloorTypeRequest>()!;
        Assert.Equal(11, reset.FloorTypeId);
        Assert.Equal("gsr1:d", reset.ReviewStamp);
        Assert.Null(JObject.Parse("{}").ToObject<GisStandardSetupRequest>()!.ReviewStamp);
    }
}
