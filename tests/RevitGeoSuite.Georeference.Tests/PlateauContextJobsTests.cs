using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.Georeference.Tests;

public sealed class PlateauContextJobsTests
{
    [Fact]
    public async Task Six_mutations_share_one_lease_even_while_queued_and_validate_before_competing()
    {
        var queue = new Queue<Func<Task>>();
        var events = new List<object?>();
        var terminal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobs = new JobManager((name, payload) =>
        {
            lock (events) events.Add(payload);
            if (name is "job.failed" or "job.completed") terminal.TrySetResult(true);
        }, null, run => { queue.Enqueue(run); return Task.CompletedTask; });
        var entry = new JObject { ["documentId"] = "doc", ["revision"] = 4, ["entryId"] = "entry" };
        var local = new JObject { ["path"] = "synthetic", ["tileIds"] = new JArray("53394611") };
        var online = new JObject { ["areaCode"] = "13101", ["gridIds"] = new JArray("53394611") };
        var remove = new PlateauContextRemoveHandler(jobs);
        var tiles = new PlateauImportTilesHandler(jobs);
        var ground = new PlateauGroundImportHandler(jobs);
        var handlers = new (IRpcHandler Handler, JObject Request)[]
        {
            (remove, entry), (new PlateauContextReloadHandler(jobs), entry), (new PlateauContextUnloadHandler(jobs), entry),
            (tiles, local),
            (new PlateauOnlineImportHandler(jobs), online), (ground, local),
        };
        var started = Assert.IsType<JobStarted>(await remove.HandleAsync(entry));
        try
        {
            foreach (var (handler, request) in handlers)
            {
                var busy = await Assert.ThrowsAsync<RpcFailureException>(() => handler.HandleAsync(request));
                Assert.Equal("PLATEAU_CONTEXT_BUSY", busy.Code);
                var invalid = await Record.ExceptionAsync(() => handler.HandleAsync(new JObject()));
                Assert.NotNull(invalid);
                Assert.NotEqual("PLATEAU_CONTEXT_BUSY", (invalid as RpcFailureException)?.Code);
                if (request == entry) Assert.Equal("PLATEAU_CONTEXT_STALE", Assert.IsType<RpcFailureException>(invalid).Code);
            }
            var stale = await Assert.ThrowsAsync<RpcFailureException>(() => remove.HandleAsync(new JObject(entry) { ["revision"] = -1 }));
            Assert.Equal("PLATEAU_CONTEXT_STALE", stale.Code);
            var choices = await Assert.ThrowsAsync<RpcFailureException>(() => tiles.HandleAsync(new JObject(local) { ["featureTypes"] = new JArray() }));
            Assert.Equal("PLATEAU_IMPORT_CHOICES_INVALID", choices.Code);
            await Assert.ThrowsAsync<InvalidOperationException>(() => ground.HandleAsync(new JObject { ["source"] = "gsi" }));
            foreach (string field in new[] { "path", "tileIds", "gridIds", "ionToken", "geoidOffsetMeters" })
            {
                var gsi = new JObject { ["source"] = "gsi", ["documentId"] = "doc" };
                gsi[field] = field is "tileIds" or "gridIds" ? new JArray("53394611") : new JValue("unexpected");
                var invalid = await Assert.ThrowsAsync<InvalidOperationException>(() => ground.HandleAsync(gsi));
                Assert.Contains(field, invalid.Message);
            }
            var bundled = new JObject(local) { ["mode"] = "dxf", ["documentId"] = "doc", ["geometryMode"] = "DetailedDirectShape" };
            var unsupported = await Assert.ThrowsAsync<RpcFailureException>(() => tiles.HandleAsync(bundled));
            Assert.Equal("PLATEAU_IMPORT_CHOICES_INVALID", unsupported.Code);
            Assert.Single(queue);
        }
        finally
        {
            jobs.Cancel(started.JobId);
            await queue.Dequeue()();
        }
        Assert.Same(terminal.Task, await Task.WhenAny(terminal.Task, Task.Delay(5000)));
        lock (events) Assert.True(Assert.IsType<JobFailed>(Assert.Single(events, e => e is JobCompleted or JobFailed)).Cancelled);
        Assert.False(PlateauContextJobs.Slot.IsHeld);
    }

    [Theory]
    [InlineData(true, true, true, "PLATEAU_CONTEXT_FAMILY_DOCUMENT")]
    [InlineData(false, true, true, "PLATEAU_CONTEXT_READ_ONLY")]
    [InlineData(false, false, true, "PLATEAU_CONTEXT_UNAVAILABLE")]
    public void Invalid_document_states_refuse_before_inventory(bool family, bool readOnly, bool modifiable, string code)
    {
        Assert.Equal(code, Assert.Throws<RpcFailureException>(() => PlateauContextAction.RequireWritable(family, readOnly, modifiable)).Code);
    }
}
