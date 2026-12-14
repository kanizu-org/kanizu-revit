using System;
using System.Collections.Generic;
using System.Threading;
using RevitGeoSuite.Core.Threading;
using Xunit;

namespace RevitGeoSuite.Core.Tests;

/// <summary>
/// Drives <see cref="HostCallbackQueue{TContext}"/> with a controlled stand-in for Revit's
/// ExternalEvent and UI dispatcher on one thread: a raised event runs one turn, and the
/// dispatcher handles one UI message (such as a Cancel click) between turns.
/// </summary>
public sealed class HostCallbackQueueTests
{
    [Fact]
    public void Cancel_click_is_handled_between_chunks_that_queue_their_successor_during_a_turn()
    {
        var host = new ControlledHost();
        var queue = new HostCallbackQueue<string>(host.Raise);
        host.RunTurn = () => queue.RunTurn("api");
        using var cts = new CancellationTokenSource();
        var chunksRun = new List<int>();

        // A chunked export queues its next Revit callback as soon as the current one finishes,
        // which can land while the host is still inside the same ExternalEvent turn.
        void QueueChunk(int index)
        {
            queue.Enqueue(_ =>
            {
                if (cts.IsCancellationRequested) return;
                chunksRun.Add(index);
                if (index < 50) QueueChunk(index + 1);
            });
        }

        QueueChunk(1);
        host.PostUiMessage(() => cts.Cancel());
        host.RunUntilIdle();

        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(new[] { 1 }, chunksRun);
    }

    [Fact]
    public void Work_queued_before_a_turn_runs_in_that_turn_in_order()
    {
        var host = new ControlledHost();
        var queue = new HostCallbackQueue<string>(host.Raise);
        host.RunTurn = () => queue.RunTurn("api");
        var seen = new List<string>();

        queue.Enqueue(context => seen.Add("a:" + context));
        queue.Enqueue(context => seen.Add("b:" + context));
        queue.Enqueue(context => seen.Add("c:" + context));
        host.RunOneTurn();

        Assert.Equal(new[] { "a:api", "b:api", "c:api" }, seen);
        Assert.Equal(1, host.TurnsRun);
    }

    [Fact]
    public void Work_queued_during_a_turn_runs_in_the_next_turn()
    {
        var host = new ControlledHost();
        var queue = new HostCallbackQueue<string>(host.Raise);
        host.RunTurn = () => queue.RunTurn("api");
        var seen = new List<string>();

        queue.Enqueue(_ =>
        {
            seen.Add("first turn");
            queue.Enqueue(_ => seen.Add("second turn"));
        });
        host.RunUntilIdle();

        Assert.Equal(new[] { "first turn", "second turn" }, seen);
        Assert.Equal(2, host.TurnsRun);
    }

    [Fact]
    public void Leftover_work_is_abandoned_with_an_error_when_the_host_refuses_another_turn()
    {
        var host = new ControlledHost();
        var queue = new HostCallbackQueue<string>(host.Raise);
        host.RunTurn = () => queue.RunTurn("api");
        Exception? abandoned = null;
        bool secondRan = false;

        queue.Enqueue(_ =>
        {
            host.RefuseRaises = true;
            queue.Enqueue(_ => secondRan = true, error => abandoned = error);
        });
        host.RunUntilIdle();

        Assert.False(secondRan);
        Assert.IsType<InvalidOperationException>(abandoned);
    }

    [Fact]
    public void A_failing_work_item_does_not_strand_the_rest_of_the_turn()
    {
        var host = new ControlledHost();
        var queue = new HostCallbackQueue<string>(host.Raise);
        host.RunTurn = () => queue.RunTurn("api");
        bool secondRan = false;

        queue.Enqueue(_ => throw new InvalidOperationException("boom"));
        queue.Enqueue(_ => secondRan = true);

        Assert.Throws<InvalidOperationException>(() => host.RunOneTurn());
        host.RunUntilIdle();
        Assert.True(secondRan);
    }

    /// <summary>
    /// One-thread model of Revit's idle loop: a raised ExternalEvent runs one turn, then the
    /// UI dispatcher handles one queued message before the next turn.
    /// </summary>
    private sealed class ControlledHost
    {
        private readonly Queue<Action> uiMessages = new();
        private bool eventPending;

        public Action RunTurn { get; set; } = () => { };

        public bool RefuseRaises { get; set; }

        public int TurnsRun { get; private set; }

        public bool Raise()
        {
            if (RefuseRaises) return false;
            eventPending = true;
            return true;
        }

        public void PostUiMessage(Action message) => uiMessages.Enqueue(message);

        public void RunOneTurn()
        {
            eventPending = false;
            TurnsRun++;
            RunTurn();
        }

        public void RunUntilIdle()
        {
            for (int step = 0; step < 1000; step++)
            {
                bool didWork = false;
                if (eventPending)
                {
                    RunOneTurn();
                    didWork = true;
                }

                if (uiMessages.Count > 0)
                {
                    uiMessages.Dequeue()();
                    didWork = true;
                }

                if (!didWork) return;
            }

            throw new InvalidOperationException("Host did not go idle.");
        }
    }
}
