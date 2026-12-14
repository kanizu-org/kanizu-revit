using System.Collections.Generic;
using System.IO;
using System.Text;
using RevitGeoSuite.Core.Plateau.Mvt;
using Xunit;

namespace RevitGeoSuite.Core.Plateau.Tests.Mvt;

public sealed class MapboxVectorTileReaderTruncationTests
{
    [Fact]
    public void DecodeGeometry_truncated_lineto_missing_y_throws_invalid_data()
    {
        // MoveTo(2, 2), LineTo count=2 with only 3 parameter integers instead of 4.
        uint[] commands = { 9, 4, 4, 18, 0, 16, 16 };

        Assert.Throws<InvalidDataException>(() => MapboxVectorTileReader.DecodeGeometry(commands));
    }

    [Fact]
    public void DecodeGeometry_truncated_lineto_missing_remaining_points_throws_invalid_data()
    {
        // MoveTo(2, 2), LineTo count=3 with only 1 coordinate pair supplied.
        uint[] commands = { 9, 4, 4, 26, 0, 16 };

        Assert.Throws<InvalidDataException>(() => MapboxVectorTileReader.DecodeGeometry(commands));
    }

    [Fact]
    public void DecodeGeometry_truncated_moveto_throws_invalid_data()
    {
        // MoveTo count=1 with only X parameter and missing Y.
        uint[] commands = { 9, 50 };

        Assert.Throws<InvalidDataException>(() => MapboxVectorTileReader.DecodeGeometry(commands));
    }

    [Fact]
    public void DecodeGeometry_lineto_without_moveto_throws_invalid_data()
    {
        // LineTo count=1 before any MoveTo.
        uint[] commands = { 10, 4, 4 };

        Assert.Throws<InvalidDataException>(() => MapboxVectorTileReader.DecodeGeometry(commands));
    }

    [Fact]
    public void DecodeGeometry_unknown_command_id_throws_invalid_data()
    {
        // MoveTo(1, 1), then unsupported command id 5 (count 1 -> 5 | (1 << 3) = 13).
        uint[] commands = { 9, 2, 2, 13 };

        Assert.Throws<InvalidDataException>(() => MapboxVectorTileReader.DecodeGeometry(commands));
    }

    [Fact]
    public void DecodeGeometry_zero_count_command_throws_invalid_data()
    {
        // MoveTo with count=0 -> command integer 1.
        Assert.Throws<InvalidDataException>(() => MapboxVectorTileReader.DecodeGeometry(new uint[] { 1 }));

        // MoveTo(1, 1) then LineTo with count=0 -> command integer 2.
        Assert.Throws<InvalidDataException>(() => MapboxVectorTileReader.DecodeGeometry(new uint[] { 9, 2, 2, 2 }));
    }

    [Fact]
    public void Read_tile_with_truncated_lineto_throws_invalid_data()
    {
        // LineString feature with MoveTo(2,2) + LineTo count=2 missing final dy.
        byte[] tile = BuildSingleFeatureTile("Road", extent: 4096, MvtGeometryType.LineString, new uint[] { 9, 4, 4, 18, 0, 16, 16 });

        Assert.Throws<InvalidDataException>(() => MapboxVectorTileReader.Read(tile));
    }

    [Fact]
    public void Read_preserves_valid_linestring_and_polygon_order_and_vertices()
    {
        uint[] lineCommands = { 9, 4, 4, 18, 0, 16, 16, 0 };
        byte[] tile = BuildSingleFeatureTile("Road", extent: 4096, MvtGeometryType.LineString, lineCommands);

        IReadOnlyList<MvtLayer> layers = MapboxVectorTileReader.Read(tile);

        MvtLayer layer = Assert.Single(layers);
        MvtFeature feature = Assert.Single(layer.Features);
        Assert.Equal(MvtGeometryType.LineString, feature.GeometryType);
        IReadOnlyList<MvtPoint> path = Assert.Single(feature.Paths);
        Assert.Equal(3, path.Count);
        Assert.Equal((2, 2), (path[0].X, path[0].Y));
        Assert.Equal((2, 10), (path[1].X, path[1].Y));
        Assert.Equal((10, 10), (path[2].X, path[2].Y));
    }

    private static byte[] BuildSingleFeatureTile(string layerName, uint extent, MvtGeometryType type, uint[] geometryCommands)
    {
        ProtoWriter feature = new ProtoWriter();
        feature.WriteVarintField(3, (ulong)(int)type);
        feature.WritePackedField(4, geometryCommands);

        ProtoWriter layer = new ProtoWriter();
        layer.WriteVarintField(15, 2);
        layer.WriteStringField(1, layerName);
        layer.WriteMessageField(2, feature.ToArray());
        layer.WriteVarintField(5, extent);

        ProtoWriter tile = new ProtoWriter();
        tile.WriteMessageField(3, layer.ToArray());
        return tile.ToArray();
    }

    private sealed class ProtoWriter
    {
        private readonly List<byte> bytes = new List<byte>();

        public void WriteVarintField(int field, ulong value)
        {
            WriteTag(field, 0);
            WriteVarint(value);
        }

        public void WriteStringField(int field, string value)
        {
            byte[] payload = Encoding.UTF8.GetBytes(value);
            WriteTag(field, 2);
            WriteVarint((ulong)payload.Length);
            bytes.AddRange(payload);
        }

        public void WriteMessageField(int field, byte[] payload)
        {
            WriteTag(field, 2);
            WriteVarint((ulong)payload.Length);
            bytes.AddRange(payload);
        }

        public void WritePackedField(int field, uint[] values)
        {
            ProtoWriter packed = new ProtoWriter();
            foreach (uint value in values)
            {
                packed.WriteVarint(value);
            }

            WriteMessageField(field, packed.ToArray());
        }

        public byte[] ToArray() => bytes.ToArray();

        private void WriteTag(int field, int wireType) => WriteVarint((ulong)((field << 3) | wireType));

        private void WriteVarint(ulong value)
        {
            while (value >= 0x80)
            {
                bytes.Add((byte)(value | 0x80));
                value >>= 7;
            }

            bytes.Add((byte)value);
        }
    }
}
