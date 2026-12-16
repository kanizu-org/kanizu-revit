using System.Threading;

namespace RevitGeoSuite.Core.Updates;

/// <summary>
/// Lets one update check, offer or download run at a time. An offer holds the gate from the moment a check queues
/// it until the user answers its dialog, so a second check meanwhile is busy and never queues a second offer.
/// </summary>
public sealed class UpdateGate
{
    private const int Idle = 0;
    private const int Working = 1;
    private const int Offering = 2;

    private int _state;

    /// <summary>False while a check or download runs or an offer waits for its answer.</summary>
    public bool TryStartCheck() => Interlocked.CompareExchange(ref _state, Working, Idle) == Idle;

    /// <summary>Ends the check this caller started. With an offer to queue, call it before queuing the offer.</summary>
    public void FinishCheck(bool offering) => Volatile.Write(ref _state, offering ? Offering : Idle);

    /// <summary>The user chose Install in the open offer: the download holds the gate from here.</summary>
    public bool TryStartDownload() => Interlocked.CompareExchange(ref _state, Working, Offering) == Offering;

    public void FinishDownload() => Volatile.Write(ref _state, Idle);

    /// <summary>The offer was answered, or not shown, without starting a download.</summary>
    public void CloseOffer() => Interlocked.CompareExchange(ref _state, Idle, Offering);
}
