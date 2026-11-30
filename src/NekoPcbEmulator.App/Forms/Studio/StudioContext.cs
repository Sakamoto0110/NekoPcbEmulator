using NekoPcbEmulator.Core;
using NekoPcbEmulator.Core.Devices.PcbA;
using NekoPcbEmulator.Core.Devices.PcbB;
using NekoPcbEmulator.Core.Faults;

namespace NekoPcbEmulator.App.Forms.Studio;

/// <summary>
/// What every part of the Fault Studio shares: the boards, which one is selected, and one
/// event store fed from all injectors on the UI timer. Pages read from here; nothing here
/// holds fault logic, which stays in each board's <see cref="FaultInjector"/>.
/// </summary>
internal sealed class StudioContext
{
    public const int MaxEvents = 6000;

    private readonly Dictionary<FaultInjector, long> _cursors = [];

    public StudioContext(PcbHost[] hosts) => Hosts = hosts;

    public PcbHost[] Hosts { get; }

    public int Selected { get; private set; }

    public PcbHost Host => Hosts[Selected];

    public FaultInjector? Faults => Host.Device.Faults;

    public FaultBoards Profile => Host.Device is PcbBDevice ? FaultBoards.Binary : FaultBoards.Ascii;

    public int LedCount => Host.Device is PcbBDevice ? LedGrid.Count : IndicatorPanel.Count;

    public IEnumerable<FaultInjector> Injectors => Hosts.Select(host => host.Device.Faults).OfType<FaultInjector>();

    /// <summary>Every board's events, in arrival order, newest last.</summary>
    public List<FaultEvent> Events { get; } = [];

    /// <summary>Bumped whenever <see cref="Events"/> changes.</summary>
    public long EventsVersion { get; private set; }

    public bool Paused { get; set; }

    public event Action? SelectionChanged;

    /// <summary>Raised on every UI tick, after new events were pulled.</summary>
    public event Action? Tick;

    /// <summary>A fault was injected (fired, or an installed fault acted). Drives the banner.</summary>
    public event Action<FaultEvent>? FaultFired;

    public event Action<string, bool>? StatusChanged;

    /// <summary>Request from one page to show an operation in the traffic view.</summary>
    public event Action<string, long>? InspectRequested;

    public void Select(int index)
    {
        if (index == Selected) return;
        Selected = index;
        SelectionChanged?.Invoke();
    }

    public void Status(string text, bool error = false) => StatusChanged?.Invoke(text, error);

    public void Inspect(string board, long operation) => InspectRequested?.Invoke(board, operation);

    public void ClearEvents()
    {
        Events.Clear();
        EventsVersion++;
    }

    public void Pump()
    {
        if (!Paused) Pull();
        Tick?.Invoke();
    }

    private void Pull()
    {
        bool added = false;
        foreach (var faults in Injectors)
        {
            _cursors.TryGetValue(faults, out long cursor);
            var fresh = faults.Events.ReadSince(cursor, 2000);
            if (fresh.Count == 0) continue;

            _cursors[faults] = fresh[^1].Sequence;
            Events.AddRange(fresh);
            added = true;

            // Only the newest firing per pull: under heavy traffic the banner would otherwise flicker.
            var fired = fresh.LastOrDefault(entry => entry.Kind == FaultEventKind.FaultApplied);
            if (fired is not null) FaultFired?.Invoke(fired);
        }

        if (!added) return;
        if (Events.Count > MaxEvents) Events.RemoveRange(0, Events.Count - MaxEvents);
        EventsVersion++;
    }

    /// <summary>All events of one operation on one board, in order.</summary>
    public List<FaultEvent> Operation(string board, long operation) =>
        operation <= 0 ? [] : [.. Events.Where(entry => entry.Board == board && entry.Operation == operation)];

    /// <summary>A one-line account of an operation: request, outcome, reply, faults.</summary>
    public string DescribeOperation(string board, long operation)
    {
        var steps = Operation(board, operation);
        if (steps.Count == 0) return "";

        string request = steps.FirstOrDefault(entry => entry.Kind == FaultEventKind.DecodeSuccess)?.Detail ?? "?";
        string outcome = steps.Any(entry => entry.Kind == FaultEventKind.CommandNoop) ? "NO-OP on this build"
            : steps.Any(entry => entry.Kind == FaultEventKind.ExecutionFailed) ? "rejected by the board"
            : steps.Any(entry => entry.Kind == FaultEventKind.ExecutionCompleted) ? "executed"
            : "not executed";
        string reply = steps.Any(entry => entry.Kind == FaultEventKind.TxSuppressed) ? "no reply sent"
            : steps.Any(entry => entry.Kind == FaultEventKind.TxSent) ? "reply sent"
            : "no reply yet";
        return $"{request}  →  {outcome} · {reply}";
    }
}
