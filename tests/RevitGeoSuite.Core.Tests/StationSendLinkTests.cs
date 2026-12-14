using RevitGeoSuite.Core.ProjectMetadata;
using Xunit;

namespace RevitGeoSuite.Core.Tests;

public sealed class StationSendLinkTests
{
    [Fact]
    public void Same_live_model_linked_to_another_station_requires_new_review()
    {
        var info = new GeoProjectInfo { ModelId = "m", StationUuid = "a", GisStationFolder = "first" };
        string reviewed = StationSendLink.Capture("open-doc", info);
        Assert.Equal(reviewed, StationSendLink.Capture("open-doc", info));
        Assert.NotEqual(reviewed, StationSendLink.Capture("reopened", info));
        info.StationUuid = "b";
        Assert.NotEqual(reviewed, StationSendLink.Capture("open-doc", info));
        info.StationUuid = "a";
        info.GisStationFolder = "second";
        Assert.NotEqual(reviewed, StationSendLink.Capture("open-doc", info));
    }

    [Fact]
    public void First_send_cannot_replace_a_link_added_during_the_audit()
    {
        string empty = StationSendLink.Capture("open-doc", null);
        Assert.Equal(empty, StationSendLink.Capture("open-doc", new GeoProjectInfo()));
        Assert.NotEqual(empty, StationSendLink.Capture("open-doc", new GeoProjectInfo { GisStationFolder = "assigned" }));
    }

    [Fact]
    public void Failed_send_restores_only_its_own_change()
    {
        Assert.True(StationSendLink.CanRestore("attempted", "attempted"));
        Assert.False(StationSendLink.CanRestore(null, "attempted"));
        Assert.False(StationSendLink.CanRestore("new-link", "attempted"));
    }
}
