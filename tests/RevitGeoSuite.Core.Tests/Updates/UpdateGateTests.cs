using System;
using System.Collections.Generic;
using RevitGeoSuite.Core.Updates;
using Xunit;

namespace RevitGeoSuite.Core.Tests.Updates;

public sealed class UpdateGateTests
{
    private readonly UpdateGate _gate = new();

    /// <summary>Revit's Idling queue: an offer is queued by a check and shown later.</summary>
    private readonly Queue<Action> _dialogs = new();

    /// <summary>What the ribbon and Settings' Check now do when GitHub has a newer release.</summary>
    private bool CheckFindsAnUpdate(Action? whileOpen = null)
    {
        if (!_gate.TryStartCheck())
        {
            return false;
        }

        _gate.FinishCheck(offering: true);
        _dialogs.Enqueue(() =>
        {
            whileOpen?.Invoke();
            _gate.CloseOffer();
        });
        return true;
    }

    [Fact]
    public void A_second_check_while_an_offer_waits_to_be_shown_is_busy_and_queues_no_second_offer()
    {
        Assert.True(CheckFindsAnUpdate());

        Assert.False(CheckFindsAnUpdate());
        Assert.Single(_dialogs);

        _dialogs.Dequeue()();
        Assert.True(CheckFindsAnUpdate());
        Assert.Single(_dialogs);
    }

    [Fact]
    public void A_check_while_the_offer_dialog_is_open_is_busy_until_it_is_answered()
    {
        bool? duringDialog = null;
        Assert.True(CheckFindsAnUpdate(whileOpen: () => duringDialog = _gate.TryStartCheck()));

        _dialogs.Dequeue()();

        Assert.False(duringDialog);
        Assert.True(_gate.TryStartCheck());
    }

    [Fact]
    public void A_check_that_offers_nothing_frees_the_gate_at_once()
    {
        Assert.True(_gate.TryStartCheck());
        Assert.False(_gate.TryStartCheck());

        _gate.FinishCheck(offering: false);
        Assert.True(_gate.TryStartCheck());
    }

    [Fact]
    public void Install_hands_the_gate_from_the_offer_to_the_download()
    {
        Assert.True(_gate.TryStartCheck());
        _gate.FinishCheck(offering: true);

        Assert.True(_gate.TryStartDownload());
        Assert.False(_gate.TryStartCheck());
        Assert.False(_gate.TryStartDownload());

        _gate.FinishDownload();
        Assert.True(_gate.TryStartCheck());
    }

    [Fact]
    public void A_download_starts_only_from_an_open_offer()
    {
        Assert.False(_gate.TryStartDownload());

        Assert.True(_gate.TryStartCheck());
        Assert.False(_gate.TryStartDownload());
    }
}
