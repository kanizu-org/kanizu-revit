using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.Core.Plateau.Catalog.RemoteZip;
using Xunit;

namespace RevitGeoSuite.Core.Plateau.Tests.Catalog.RemoteZip;

public sealed class RemoteZipReaderTests
{
    private static readonly Uri Url = new Uri("https://example.invalid/13113_citygml.zip");

    [Fact]
    public async Task A_valid_end_record_does_not_make_a_short_suffix_complete()
    {
        var server = new FakeRangeServer(TestZip.Build(new[]
        {
            new TestMember("udx/bldg/53394536_bldg_6697_op.gml", TestZip.Noise(90000, 517))
        })) { ShortSuffix = 22 };

        var reader = new RemoteZipReader(server);
        var error = await Assert.ThrowsAsync<RemoteZipException>(() => reader.OpenAsync(Url, CancellationToken.None));
        Assert.Equal(RemoteZipFailure.Corrupt, error.Failure);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Deflated_and_stored_members_extract_through_ranges_with_their_crc_checked()
    {
        byte[] gml = TestZip.Text(string.Concat(Enumerable.Repeat("<bldg:Building/>", 500)));
        byte[] raw = TestZip.Noise(3000, 1);
        FakeRangeServer server = new FakeRangeServer(TestZip.Build(new[]
        {
            new TestMember("pkg/udx/bldg/53394611_bldg_6697_op.gml", gml),
            new TestMember("pkg/udx/dem/533946_dem_6697_op.gml", raw, deflate: false)
        }));

        RemoteZipReader reader = new RemoteZipReader(server);
        RemoteZipArchive archive = await reader.OpenAsync(Url, CancellationToken.None);

        Assert.Equal(2, archive.Entries.Count);
        Assert.Equal(gml, await Extract(reader, archive, 0));
        Assert.Equal(raw, await Extract(reader, archive, 1));
        Assert.Equal("-65577", server.Requests[0]);
        Assert.DoesNotContain(server.Requests, range => range == "0-" + (server.File.Length - 1));
    }

    [Fact]
    public async Task A_member_whose_bytes_do_not_match_its_crc_is_rejected()
    {
        FakeRangeServer server = new FakeRangeServer(TestZip.Build(new[]
        {
            new TestMember("udx/bldg/53394611_bldg_op.gml", TestZip.Text("<a/>"), deflate: false) { WrongCrc = 0x12345678 },
            new TestMember("udx/bldg/53394612_bldg_op.gml", TestZip.Text("<b/>")) { WrongCrc = 0x12345678 }
        }));
        RemoteZipReader reader = new RemoteZipReader(server);
        RemoteZipArchive archive = await reader.OpenAsync(Url, CancellationToken.None);

        foreach (int index in new[] { 0, 1 })
        {
            RemoteZipException error = await Assert.ThrowsAsync<RemoteZipException>(() => Extract(reader, archive, index));
            Assert.Equal(RemoteZipFailure.CrcMismatch, error.Failure);
        }
    }

    [Fact]
    public async Task A_local_extra_field_longer_than_the_slack_is_read_with_one_more_range()
    {
        byte[] data = TestZip.Text("<dem/>");
        FakeRangeServer server = new FakeRangeServer(TestZip.Build(new[]
        {
            new TestMember("udx/dem/533946_dem_op.gml", data) { LocalExtra = 4000 },
            new TestMember("udx/dem/533947_dem_op.gml", TestZip.Noise(9000, 2), deflate: false)
        }));
        RemoteZipReader reader = new RemoteZipReader(server);
        RemoteZipArchive archive = await reader.OpenAsync(Url, CancellationToken.None);

        int before = server.MemberRequests;
        Assert.Equal(data, await Extract(reader, archive, 0));
        Assert.Equal(2, server.MemberRequests - before);
    }

    [Fact]
    public async Task A_zip64_end_record_before_the_tail_window_is_read_with_its_own_range()
    {
        byte[] data = TestZip.Text("<veg/>");
        FakeRangeServer server = new FakeRangeServer(TestZip.Build(
            new[] { new TestMember("udx/veg/53394611_veg_op.gml", data) },
            zip64: true,
            commentLength: 65535));
        RemoteZipReader reader = new RemoteZipReader(server);

        RemoteZipArchive archive = await reader.OpenAsync(Url, CancellationToken.None);

        Assert.Single(archive.Entries);
        Assert.Contains(server.Requests, range => range.EndsWith("-" + (archive.Directory.Offset + archive.Directory.Size + 55), StringComparison.Ordinal));
        Assert.Equal(data, await Extract(reader, archive, 0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task A_directory_whose_entry_count_differs_from_the_end_record_is_rejected(int listed)
    {
        FakeRangeServer server = new FakeRangeServer(TestZip.Build(
            new[] { new TestMember("udx/bldg/53394611_bldg_op.gml", TestZip.Text("<a/>")) },
            entryCountOverride: listed));

        RemoteZipException error = await Assert.ThrowsAsync<RemoteZipException>(() => new RemoteZipReader(server).OpenAsync(Url, CancellationToken.None));
        Assert.Equal(RemoteZipFailure.Corrupt, error.Failure);
    }

    [Fact]
    public async Task A_local_name_that_differs_from_the_directory_is_rejected()
    {
        FakeRangeServer server = new FakeRangeServer(TestZip.Build(new[]
        {
            new TestMember("udx/bldg/53394611_bldg_op.gml", TestZip.Text("<a/>")) { LocalName = "udx/bldg/53394699_bldg_op.gml" }
        }));
        RemoteZipReader reader = new RemoteZipReader(server);
        RemoteZipArchive archive = await reader.OpenAsync(Url, CancellationToken.None);

        RemoteZipException error = await Assert.ThrowsAsync<RemoteZipException>(() => Extract(reader, archive, 0));
        Assert.Equal(RemoteZipFailure.Corrupt, error.Failure);
        Assert.Contains("does not match", error.Message);
    }

    [Fact]
    public async Task A_server_that_ignores_ranges_is_reported_and_nothing_else_is_requested()
    {
        FakeRangeServer server = new FakeRangeServer(SmallZip()) { IgnoreRanges = true };

        RemoteZipException error = await Assert.ThrowsAsync<RemoteZipException>(() => new RemoteZipReader(server).OpenAsync(Url, CancellationToken.None));

        Assert.Equal(RemoteZipFailure.RangesUnavailable, error.Failure);
        Assert.Contains("whole resource", error.Message);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("W/\"v1\"")]
    [InlineData("v1")]
    public async Task Ranges_need_a_strong_etag(string? etag)
    {
        FakeRangeServer server = new FakeRangeServer(SmallZip(), etag);

        RemoteZipException error = await Assert.ThrowsAsync<RemoteZipException>(() => new RemoteZipReader(server).OpenAsync(Url, CancellationToken.None));

        Assert.Equal(RemoteZipFailure.RangesUnavailable, error.Failure);
        Assert.Contains("strong ETag", error.Message);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task An_encoded_range_is_rejected()
    {
        FakeRangeServer server = new FakeRangeServer(SmallZip()) { ContentEncoding = "gzip" };

        RemoteZipException error = await Assert.ThrowsAsync<RemoteZipException>(() => new RemoteZipReader(server).OpenAsync(Url, CancellationToken.None));
        Assert.Equal(RemoteZipFailure.RangesUnavailable, error.Failure);
    }

    [Fact]
    public async Task A_range_answer_for_other_bytes_is_rejected()
    {
        FakeRangeServer server = new FakeRangeServer(SmallZip());
        RemoteZipReader reader = new RemoteZipReader(server);
        RemoteZipArchive archive = await reader.OpenAsync(Url, CancellationToken.None);
        server.ShiftContentRange = 1;

        RemoteZipException error = await Assert.ThrowsAsync<RemoteZipException>(() => Extract(reader, archive, 0));
        Assert.Contains("for requested bytes", error.Message);
    }

    [Theory]
    [InlineData(3, 0, RemoteZipFailure.Truncated)]
    [InlineData(0, 2, RemoteZipFailure.Corrupt)]
    public async Task A_range_body_of_the_wrong_length_is_rejected(int truncate, int extra, RemoteZipFailure expected)
    {
        FakeRangeServer server = new FakeRangeServer(SmallZip());
        RemoteZipReader reader = new RemoteZipReader(server);
        RemoteZipArchive archive = await reader.OpenAsync(Url, CancellationToken.None);
        server.TruncateBody = truncate;
        server.ExtraBody = extra;

        RemoteZipException error = await Assert.ThrowsAsync<RemoteZipException>(() => Extract(reader, archive, 0));
        Assert.Equal(expected, error.Failure);
    }

    [Fact]
    public async Task A_file_that_changes_after_opening_is_rejected()
    {
        FakeRangeServer server = new FakeRangeServer(SmallZip());
        RemoteZipReader reader = new RemoteZipReader(server);
        RemoteZipArchive archive = await reader.OpenAsync(Url, CancellationToken.None);
        server.ETag = "\"v2\"";

        RemoteZipException error = await Assert.ThrowsAsync<RemoteZipException>(() => Extract(reader, archive, 0));
        Assert.Equal(RemoteZipFailure.Changed, error.Failure);
    }

    [Fact]
    public async Task A_directory_over_the_limit_is_refused_before_it_is_read()
    {
        FakeRangeServer server = new FakeRangeServer(SmallZip());
        RemoteZipLimits limits = new RemoteZipLimits { MaxDirectoryBytes = 10 };

        RemoteZipException error = await Assert.ThrowsAsync<RemoteZipException>(() => new RemoteZipReader(server, limits).OpenAsync(Url, CancellationToken.None));

        Assert.Equal(RemoteZipFailure.LimitExceeded, error.Failure);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData("bytes 0-9/100", true)]
    [InlineData("bytes 0-9/*", false)]
    [InlineData("bytes 9-0/100", false)]
    [InlineData("bytes 0-100/100", false)]
    [InlineData("items 0-9/100", false)]
    [InlineData(null, false)]
    public void Content_range_needs_start_end_and_total(string? value, bool valid)
    {
        if (valid)
        {
            Assert.Equal((0L, 9L, 100L), RemoteZipReader.ParseContentRange(value));
        }
        else
        {
            Assert.Throws<RemoteZipException>(() => RemoteZipReader.ParseContentRange(value));
        }
    }

    private static byte[] SmallZip() => TestZip.Build(new[]
    {
        new TestMember("udx/bldg/53394611_bldg_op.gml", TestZip.Text("<a/>"))
    });

    private static async Task<byte[]> Extract(RemoteZipReader reader, RemoteZipArchive archive, int index)
    {
        using MemoryStream scratch = new MemoryStream();
        using MemoryStream output = new MemoryStream();
        await reader.ExtractAsync(archive, archive.Entries[index], scratch, output, CancellationToken.None);
        return output.ToArray();
    }
}
