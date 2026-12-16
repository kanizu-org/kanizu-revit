using System;
using RevitGeoSuite.Shell.Standards;
using Xunit;

namespace RevitGeoSuite.Georeference.Tests;

// The Check button's refreshes and its Idling poll both read the drift file and the station's exports.
// Whichever reads a change first must report it to the web shell as project.statusChanged.
public sealed class GisExternalStatusTests
{
    private static readonly DateTime Labelled = new(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_forced_refresh_after_a_station_send_reports_the_new_export_the_poll_then_misses()
    {
        var status = new GisExternalStatus();
        Assert.False(status.Record("model-a", Labelled, "v1"));

        // The station send publishes v2 and forces a refresh on the next idle, before the poll runs.
        string onDisk = "v1|v2";
        Assert.True(status.Record("model-a", Labelled, onDisk));

        // The poll that follows compares the disk with what the refresh recorded and finds nothing new.
        Assert.Equal(onDisk, status.VersionStamp);
    }

    [Fact]
    public void Gdb_edits_written_after_a_model_change_are_reported_by_the_refresh_the_model_change_triggers()
    {
        var status = new GisExternalStatus();
        status.Record("model-a", Labelled, "v1");

        // A model edit set the change flag and its snapshot returned. Kanizu then wrote GDB edits before the
        // poll, which refreshes for the model change and reads the new drift file with it.
        DateTime gdbEditsWritten = Labelled.AddSeconds(3);
        Assert.True(status.Record("model-a", gdbEditsWritten, "v1"));
        Assert.Equal(gdbEditsWritten, status.DriftWritten);
    }

    [Fact]
    public void A_model_change_that_leaves_the_files_alone_is_not_a_status_change()
    {
        var status = new GisExternalStatus();
        status.Record("model-a", Labelled, "v1");

        Assert.False(status.Record("model-a", Labelled, "v1"));
    }

    [Fact]
    public void Switching_to_another_model_is_not_a_status_change()
    {
        var status = new GisExternalStatus();
        status.Record("model-a", Labelled, "v1");

        Assert.False(status.Record("model-b", Labelled.AddMinutes(1), "v7"));
        Assert.True(status.Record("MODEL-B", Labelled.AddMinutes(2), "v7"));
    }
}
