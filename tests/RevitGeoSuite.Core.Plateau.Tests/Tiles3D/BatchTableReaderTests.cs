using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Plateau.Tiles3D;
using Xunit;

namespace RevitGeoSuite.Core.Plateau.Tests.Tiles3D;

public sealed class BatchTableReaderTests
{
    [Fact]
    public void ReadAttributesForBatch_returns_per_batch_values_from_inline_arrays()
    {
        JObject json = JObject.Parse("{\"gml_id\":[\"a\",\"b\",\"c\"],\"feature_type\":[\"bldg:Building\",\"bldg:Building\",\"bldg:Building\"]}");
        IReadOnlyDictionary<string, object?> attrs = BatchTableReader.ReadAttributesForBatch(json, new byte[0], batchId: 1, batchLength: 3);
        Assert.Equal("b", attrs["gml_id"]);
        Assert.Equal("bldg:Building", attrs["feature_type"]);
    }

    [Fact]
    public void ReadAttributesForBatch_returns_empty_when_index_out_of_range()
    {
        JObject json = JObject.Parse("{\"gml_id\":[\"a\"]}");
        IReadOnlyDictionary<string, object?> attrs = BatchTableReader.ReadAttributesForBatch(json, new byte[0], batchId: 5, batchLength: 1);
        Assert.False(attrs.ContainsKey("gml_id"));
    }

    [Fact]
    public void ReadAttributesForBatch_reads_a_binary_reference_in_range()
    {
        JObject json = JObject.Parse("{\"height\":{\"byteOffset\":4,\"componentType\":\"UNSIGNED_SHORT\"}}");
        byte[] binary = { 0, 0, 0, 0, 1, 0, 7, 0 };

        IReadOnlyDictionary<string, object?> attrs = BatchTableReader.ReadAttributesForBatch(json, binary, batchId: 1, batchLength: 2);

        Assert.Equal((ushort)7, attrs["height"]);
    }

    [Theory]
    [InlineData("9223372036854775807", "UNSIGNED_BYTE", "SCALAR", 0, 1)]
    [InlineData("9223372036854775807", "DOUBLE", "VEC4", 1, 2)]
    [InlineData("9223372036854775804", "FLOAT", "SCALAR", 1, 2)]
    [InlineData("9223372036854775808", "UNSIGNED_BYTE", "SCALAR", 0, 1)]
    [InlineData("100000000000000000000000", "UNSIGNED_BYTE", "SCALAR", 0, 1)]
    [InlineData("-1", "UNSIGNED_BYTE", "SCALAR", 0, 1)]
    [InlineData("-9223372036854775808", "INT", "SCALAR", 0, 1)]
    [InlineData("9", "UNSIGNED_BYTE", "SCALAR", 0, 1)]
    [InlineData("0", "DOUBLE", "VEC4", 2147483646, 2147483647)]
    [InlineData("4", "INT", "SCALAR", 1, 2)]
    public void ReadAttributesForBatch_returns_no_value_for_an_out_of_range_binary_reference(
        string byteOffset, string componentType, string type, int batchId, int batchLength)
    {
        JObject json = JObject.Parse(
            "{\"value\":{\"byteOffset\":" + byteOffset + ",\"componentType\":\"" + componentType + "\",\"type\":\"" + type + "\"}}");
        byte[] binary = new byte[8];

        IReadOnlyDictionary<string, object?> attrs = BatchTableReader.ReadAttributesForBatch(json, binary, batchId, batchLength);

        Assert.False(attrs.ContainsKey("value"));
    }
}
