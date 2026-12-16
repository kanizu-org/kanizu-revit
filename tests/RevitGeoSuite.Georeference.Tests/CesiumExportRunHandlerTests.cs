using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.Georeference.Tests;

// One Cesium export at a time: the page can start a second one after it lost track of the first, so the host refuses it.
public sealed class CesiumExportRunHandlerTests
{
    private static CesiumExportRunRequest Request() => new()
    {
        OutputFolder = "C:\\Exports\\Cesium",
        FloorPlanProfileName = "station",
        DocumentKey = "path:model-a",
        Push = false,
    };

    [Fact]
    public async Task A_second_export_while_one_is_in_flight_is_refused_until_the_first_ends()
    {
        var queue = new List<Func<Task>>();
        var manager = new JobManager((_, _) => { }, null, work =>
        {
            queue.Add(work);
            return Task.CompletedTask;
        });
        var handler = new CesiumExportRunHandler(manager);

        var first = Assert.IsType<JobStarted>(await handler.HandleAsync(Request()));

        var busy = await Assert.ThrowsAsync<RpcFailureException>(() => handler.HandleAsync(Request()));
        Assert.Equal(CesiumExportRunHandler.BusyCode, busy.Code);
        Assert.Single(queue);

        // The first export ends (here: cancelled before Revit ran it), and the next one may start.
        Assert.True(manager.Cancel(first.JobId));
        await queue[0]();
        var next = Assert.IsType<JobStarted>(await handler.HandleAsync(Request()));
        Assert.True(manager.Cancel(next.JobId));
        await queue[1]();
    }
}
