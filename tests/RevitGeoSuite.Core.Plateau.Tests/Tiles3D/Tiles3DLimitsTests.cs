using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Plateau.Tiles3D;
using Xunit;

namespace RevitGeoSuite.Core.Plateau.Tests.Tiles3D;

public sealed class Tiles3DLimitsTests
{
    [Theory]
    [InlineData(2147483000L, 5)]
    [InlineData(-8L, 0)]
    [InlineData(0L, int.MaxValue - 1)]
    public void Batch_table_binary_reference_outside_the_buffer_yields_no_value(long byteOffset, int batchId)
    {
        JObject batchTable = JObject.Parse("{\"height\":{\"byteOffset\":" + byteOffset + ",\"componentType\":\"DOUBLE\",\"type\":\"SCALAR\"}}");

        IReadOnlyDictionary<string, object?> attributes = BatchTableReader.ReadAttributesForBatch(batchTable, new byte[64], batchId, int.MaxValue);

        Assert.False(attributes.ContainsKey("height"));
    }

    [Fact]
    public void Batch_table_binary_reference_inside_the_buffer_is_read()
    {
        byte[] binary = new byte[16];
        BitConverter.GetBytes(12.5d).CopyTo(binary, 8);
        JObject batchTable = JObject.Parse("{\"height\":{\"byteOffset\":0,\"componentType\":\"DOUBLE\",\"type\":\"SCALAR\"}}");

        IReadOnlyDictionary<string, object?> attributes = BatchTableReader.ReadAttributesForBatch(batchTable, binary, 1, 2);

        Assert.Equal(12.5d, attributes["height"]);
    }

    [Fact]
    public void Oversized_cache_entry_is_not_loaded_and_does_not_fall_back_to_an_older_copy()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "tiles3d-limits-" + Guid.NewGuid().ToString("N"));
        try
        {
            string legacyRoot = Path.Combine(tempRoot, "old");
            var legacy = new PlateauTilesetCache(legacyRoot);
            var cache = new PlateauTilesetCache(Path.Combine(tempRoot, "new"), legacyRoot);
            var url = new Uri("https://example.test/oversized.b3dm");
            string folder = cache.GetDatasetFolder("13101", "bldg", "2", false);
            legacy.Store(legacy.GetFilePath(legacy.GetDatasetFolder("13101", "bldg", "2", false), url), new byte[] { 1 });
            using (FileStream oversized = File.Create(cache.GetFilePath(folder, url)))
            {
                oversized.SetLength(Tiles3DLimits.MaxTileBytes + 1L);
            }

            Assert.False(cache.TryRead(folder, url, out byte[]? bytes));
            Assert.Null(bytes);
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
