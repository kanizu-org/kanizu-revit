using System;
using RevitGeoSuite.Shell.Standards;
using Xunit;

namespace RevitGeoSuite.Georeference.Tests;

// The Check button's refreshes and its Idling poll both read the drift file and the station's exports.
// Whichever reads a change first must report it to the web shell as project.statusChanged, for the live
// document id that project.getSnapshot answers with.
public sealed class GisExternalStatusTests
{
    private static readonly DateTime Labelled = new(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_forced_refresh_after_a_station_send_reports_the_new_export_the_poll_then_misses()
    {
        var status = new GisExternalStatus();
        Assert.Null(status.Record("doc-a", Labelled, "v1"));

        // The station send publishes v2 and forces a refresh on the next idle, before the poll runs.
        string onDisk = "v1|v2";
        Assert.Equal("doc-a", status.Record("doc-a", Labelled, onDisk));

        // The poll that follows compares the disk with what the refresh recorded and finds nothing new.
        Assert.Equal(onDisk, status.VersionStamp);
    }

    [Fact]
    public void The_first_send_reports_its_export_although_it_assigned_the_model_id()
    {
        var status = new GisExternalStatus();

        // Before the first send the model has no model id and no export. The send assigns the model id and
        // publishes v1; the live document stays the same, so the web shell must leave "Not sent yet".
        Assert.Null(status.Record("doc-a", Labelled, string.Empty));
        Assert.Equal("doc-a", status.Record("doc-a", Labelled, "v1"));
    }

    [Fact]
    public void Gdb_edits_written_after_a_model_change_are_reported_by_the_refresh_the_model_change_triggers()
    {
        var status = new GisExternalStatus();
        status.Record("doc-a", Labelled, "v1");

        // A model edit set the change flag and its snapshot returned. Kanizu then wrote GDB edits before the
        // poll, which refreshes for the model change and reads the new drift file with it.
        DateTime gdbEditsWritten = Labelled.AddSeconds(3);
        Assert.Equal("doc-a", status.Record("doc-a", gdbEditsWritten, "v1"));
        Assert.Equal(gdbEditsWritten, status.DriftWritten);
    }

    [Fact]
    public void A_model_change_that_leaves_the_files_alone_is_not_a_status_change()
    {
        var status = new GisExternalStatus();
        status.Record("doc-a", Labelled, "v1");

        Assert.Null(status.Record("doc-a", Labelled, "v1"));
    }

    [Fact]
    public void Switching_to_another_document_is_not_a_status_change()
    {
        var status = new GisExternalStatus();
        status.Record("doc-a", Labelled, "v1");

        Assert.Null(status.Record("doc-b", Labelled.AddMinutes(1), "v7"));
        Assert.Equal("doc-b", status.Record("doc-b", Labelled.AddMinutes(2), "v7"));
    }

    [Fact]
    public void A_document_without_a_live_id_is_never_reported()
    {
        var status = new GisExternalStatus();
        status.Record(null, Labelled, "v1");

        Assert.Null(status.Record(null, Labelled, "v1|v2"));
    }
}
