namespace NekoPcbEmulator.Core.Devices.PcbA;

/// <summary>
/// A character LCD with a configurable grid (20x4 like a classic 2004 module in the full board,
/// 27x8 in the simplified one), plus five memory slots the host can stage text into.
///
/// Three buffers are involved, matching the command set:
/// <list type="bullet">
///   <item><c>Slots</c> — persistent storage written by <c>LCD SAVE</c>.</item>
///   <item><c>Loaded</c> — the staging buffer filled by <c>LCD LOAD</c> / <c>LCD TEXT</c>.</item>
///   <item><c>Displayed</c> — what the glass actually shows, published by <c>LCD SHOW</c>.</item>
/// </list>
/// <c>LCD CLR</c> blanks the glass only; the staging buffer survives, so
/// <c>LCD CLR; LCD SHOW;</c> brings the same text back.
/// </summary>
public sealed class LcdPanel
{
    /// <summary>Slot indices the protocol accepts, in either mode.</summary>
    public const int SlotCount = 5;

    private readonly string[] _slots = new string[SlotCount];

    public LcdPanel(int columns, int rows)
    {
        Columns = columns;
        Rows = rows;
        Clear();
    }

    public int Columns { get; }

    public int Rows { get; }

    public string Loaded { get; private set; } = "";

    public string Displayed { get; private set; } = "";

    public string GetSlot(int index) => _slots[index];

    public static bool IsValidSlot(int index) => index >= 0 && index < SlotCount;

    public void Save(int index, string text) => _slots[index] = text;

    public void Load(int index) => Loaded = _slots[index];

    public void SetText(string text) => Loaded = text;

    public void Show() => Displayed = Loaded;

    /// <summary>Blanks the glass. The staging buffer and the slots are untouched.</summary>
    public void ClearDisplay() => Displayed = "";

    public void Clear()
    {
        Array.Fill(_slots, "");
        Loaded = "";
        Displayed = "";
    }

    /// <summary>
    /// Lays the displayed text out over the character grid. <c>\n</c> forces a line break,
    /// anything longer than a row wraps, and content past the last row is dropped — the same
    /// visible behaviour as a real module with no scrolling.
    /// </summary>
    public string[] RenderLines() => Layout(Displayed, Columns, Rows);

    /// <summary>Lays <paramref name="displayed"/> out on a <paramref name="columns"/> x <paramref name="rows"/> grid.</summary>
    public static string[] Layout(string displayed, int columns, int rows)
    {
        var lines = new string[rows];
        Array.Fill(lines, "");

        int row = 0;
        foreach (string source in displayed.Replace("\r\n", "\n").Split('\n'))
        {
            if (row >= rows) break;

            if (source.Length == 0)
            {
                lines[row++] = "";
                continue;
            }

            for (int offset = 0; offset < source.Length && row < rows; offset += columns)
                lines[row++] = source.Substring(offset, Math.Min(columns, source.Length - offset));
        }

        return lines;
    }

    public LcdSnapshot Snapshot() => new(RenderLines(), Loaded, [.. _slots]);

    /// <summary>All three buffers, so an operation can be undone exactly.</summary>
    public LcdState Capture() => new(Loaded, Displayed, [.. _slots]);

    public void Restore(LcdState state)
    {
        Loaded = state.Loaded;
        Displayed = state.Displayed;
        state.Slots.CopyTo(_slots, 0);
    }
}

public sealed record LcdState(string Loaded, string Displayed, string[] Slots);

public readonly record struct LcdSnapshot(string[] Lines, string Loaded, string[] Slots);
