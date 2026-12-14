using System;
using System.Collections.Concurrent;

namespace RevitGeoSuite.Core.Threading;

/// <summary>
/// Work waiting for the host's API thread. The host signals a turn (Revit raises an
/// ExternalEvent) and <see cref="RunTurn"/> runs the queued work on that thread.
/// </summary>
/// <remarks>
/// A turn runs only the work that was queued when it began. Work queued during the turn, such as
/// the next chunk of an export whose continuation ran while the turn was still going, waits for
/// the next turn, so the host's UI thread handles its own messages (a Cancel click, a window
/// close) between the two. Nothing here pumps messages.
/// </remarks>
public sealed class HostCallbackQueue<TContext>
{
    private readonly ConcurrentQueue<WorkItem> queue = new();
    private readonly Func<bool> requestTurn;

    /// <param name="requestTurn">Asks the host for a turn; false when the host refused.</param>
    public HostCallbackQueue(Func<bool> requestTurn)
    {
        this.requestTurn = requestTurn ?? throw new ArgumentNullException(nameof(requestTurn));
    }

    /// <summary>Queues <paramref name="work"/> and asks the host for a turn.</summary>
    /// <param name="abandon">
    /// Told why when the work will never run because the host refused a later turn.
    /// </param>
    /// <returns>False when the host refused the turn.</returns>
    public bool Enqueue(Action<TContext> work, Action<Exception>? abandon = null)
    {
        if (work == null) throw new ArgumentNullException(nameof(work));
        queue.Enqueue(new WorkItem(work, abandon));
        return requestTurn();
    }

    /// <summary>Runs, on the host's API thread, the work queued before this turn began.</summary>
    public void RunTurn(TContext context)
    {
        int queuedAtStart = queue.Count;
        try
        {
            for (int i = 0; i < queuedAtStart && queue.TryDequeue(out WorkItem? item); i++)
            {
                item!.Work(context);
            }
        }
        finally
        {
            RequestTurnForRemainingWork();
        }
    }

    private void RequestTurnForRemainingWork()
    {
        if (queue.IsEmpty || requestTurn())
        {
            return;
        }

        var refused = new InvalidOperationException(
            "Revit could not schedule the operation. Close any active Revit dialog or command and try again.");
        while (queue.TryDequeue(out WorkItem? item))
        {
            item!.Abandon?.Invoke(refused);
        }
    }

    private sealed class WorkItem
    {
        public WorkItem(Action<TContext> work, Action<Exception>? abandon)
        {
            Work = work;
            Abandon = abandon;
        }

        public Action<TContext> Work { get; }

        public Action<Exception>? Abandon { get; }
    }
}
