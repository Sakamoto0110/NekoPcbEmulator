namespace NekoPcbEmulator.Core.Devices.PcbB;

public readonly record struct LedCell(bool On, Rgba Color, int RemainingMs, int DurationMs)
{
    /// <summary>1 when the timeout has just started, 0 at expiry. Drives the countdown ring.</summary>
    public float RemainingFraction => DurationMs <= 0 ? 1f : Math.Clamp(RemainingMs / (float)DurationMs, 0f, 1f);

    public bool IsTimed => On && DurationMs > 0;
}

/// <summary>
/// The 5x5 LED grid. Index is row-major with the origin top-left:
/// <c>index = row * 5 + column</c>.
///
/// Timeouts are stored as an absolute deadline on the monotonic
/// <see cref="Environment.TickCount64"/> clock and applied lazily whenever the state is read,
/// so the grid stays correct without a background timer.
/// </summary>
public sealed class LedGrid
{
    public const int Rows = 5;
    public const int Columns = 5;
    public const int Count = Rows * Columns;

    private readonly bool[] _on = new bool[Count];
    private readonly Rgba[] _colors = new Rgba[Count];
    private readonly long[] _deadlines = new long[Count];
    private readonly int[] _durations = new int[Count];

    /// <summary>
    /// The colour each LED had when its on-time ran out, until it is set or cleared again. A
    /// controller that ignores timeouts would have kept showing exactly this.
    /// </summary>
    private readonly Rgba?[] _expired = new Rgba?[Count];

    public static bool IsValidIndex(int index) => index >= 0 && index < Count;

    public static int IndexOf(int row, int column) => row * Columns + column;

    public void Set(int index, Rgba color, int durationMs)
    {
        _expired[index] = null;
        _on[index] = true;
        _colors[index] = color;
        _durations[index] = durationMs;
        _deadlines[index] = durationMs > 0 ? Environment.TickCount64 + durationMs : 0;
    }

    public void Clear(int index)
    {
        _expired[index] = null;
        _on[index] = false;
        _colors[index] = Rgba.Off;
        _deadlines[index] = 0;
        _durations[index] = 0;
    }

    public void ClearAll()
    {
        for (int i = 0; i < Count; i++) Clear(i);
    }

    /// <summary>Turns off everything whose deadline has passed. Returns how many expired.</summary>
    public int ApplyTimeouts()
    {
        long now = Environment.TickCount64;
        int expired = 0;

        for (int i = 0; i < Count; i++)
        {
            if (!_on[i] || _deadlines[i] == 0 || _deadlines[i] > now) continue;
            var color = _colors[i];
            Clear(i);
            _expired[i] = color;
            expired++;
        }
        return expired;
    }

    /// <summary>True while at least one LED is counting down, i.e. the view needs to keep repainting.</summary>
    public bool HasPendingTimeouts()
    {
        for (int i = 0; i < Count; i++)
            if (_on[i] && _deadlines[i] != 0) return true;
        return false;
    }

    public LedCell[] Snapshot()
    {
        long now = Environment.TickCount64;
        var cells = new LedCell[Count];

        for (int i = 0; i < Count; i++)
        {
            int remaining = _deadlines[i] == 0 ? 0 : (int)Math.Max(0, _deadlines[i] - now);
            cells[i] = new LedCell(_on[i], _colors[i], remaining, _durations[i]);
        }
        return cells;
    }

    public Rgba? ExpiredColor(int index) => _expired[index];

    /// <summary>A copy of the whole grid, so an operation can be undone exactly.</summary>
    public GridState Capture() => new([.. _on], [.. _colors], [.. _deadlines], [.. _durations], [.. _expired]);

    public void Restore(GridState state)
    {
        for (int i = 0; i < Count; i++) RestoreLed(state, i);
    }

    /// <summary>Puts one LED back as it was in <paramref name="state"/>.</summary>
    public void RestoreLed(GridState state, int index)
    {
        _on[index] = state.On[index];
        _colors[index] = state.Colors[index];
        _deadlines[index] = state.Deadlines[index];
        _durations[index] = state.Durations[index];
        _expired[index] = state.Expired[index];
    }

    /// <summary>LEDs whose state differs between two captures, in index order.</summary>
    public static List<int> Changed(GridState before, GridState after)
    {
        var changed = new List<int>();
        for (int i = 0; i < Count; i++)
        {
            if (before.On[i] != after.On[i] || before.Colors[i] != after.Colors[i] ||
                before.Deadlines[i] != after.Deadlines[i] || before.Durations[i] != after.Durations[i])
                changed.Add(i);
        }
        return changed;
    }

    public int LitCount()
    {
        int count = 0;
        for (int i = 0; i < Count; i++)
            if (_on[i]) count++;
        return count;
    }
}

public sealed record GridState(bool[] On, Rgba[] Colors, long[] Deadlines, int[] Durations, Rgba?[] Expired);
