using System.Drawing;
using System.Text;
using System.Windows.Forms;
using NekoPcbEmulator.App.Rendering;
using NekoPcbEmulator.Core.Devices.PcbB;
using NekoPcbEmulator.Core.Faults;

namespace NekoPcbEmulator.App.Forms.Studio;

/// <summary>
/// Traffic context: every event of both boards, filterable, with the events of one request
/// tied together, and an inspector for the bytes — ASCII, hex, and PCB-B frames field by field.
/// </summary>
internal sealed class TrafficPage : Panel
{
    private readonly StudioContext _context;
    private readonly ListView _timeline = StudioTheme.List();
    private readonly List<FaultEvent> _view = [];
    private readonly ComboBox _board = StudioTheme.Combo();
    private readonly CheckBox _faultsOnly = StudioTheme.Toggle("Faults only");
    private readonly CheckBox _hideRx = StudioTheme.Toggle("Hide raw RX/TX");
    private readonly CheckBox _follow = StudioTheme.Toggle("Follow latest");
    private readonly TextBox _find = StudioTheme.Input();
    private readonly Button _pause = StudioTheme.Button("Pause");
    private readonly Button _inspectorToggle = StudioTheme.Button("Inspector ▸");
    private readonly Label _count = StudioTheme.Label("", StudioTheme.Small, StudioTheme.Muted);
    private readonly SplitContainer _split = StudioTheme.Split(Orientation.Vertical, 360, 300, extent => extent * 63 / 100);

    // Inspector
    private readonly Label _code = StudioTheme.Label("Select an event", StudioTheme.Heading, StudioTheme.Muted);
    private readonly Label _meta = StudioTheme.Label("", StudioTheme.Small, StudioTheme.Muted);
    private readonly RadioButton[] _views;
    private readonly TextBox _body = StudioTheme.Input();
    private readonly ListBox _steps = new();
    private readonly Button _onlyThis = StudioTheme.Button("Show only this request");

    private long _eventsVersion = -1;
    private FaultEvent? _selected;
    private (string Board, long Operation)? _focus;

    public TrafficPage(StudioContext context)
    {
        _context = context;
        Dock = DockStyle.Fill;
        BackColor = PcbPalette.Backdrop;
        Padding = new Padding(LogicalToDeviceUnits(14), LogicalToDeviceUnits(10), LogicalToDeviceUnits(14), LogicalToDeviceUnits(10));

        _views = [ViewButton("Summary"), ViewButton("ASCII"), ViewButton("Hex"), ViewButton("Frame")];
        _views[0].Checked = true;

        var timelineCard = new Card { Dock = DockStyle.Fill, Padding = new Padding(1) };
        BuildTimeline();
        timelineCard.Controls.Add(_timeline);
        _split.Panel1.Controls.Add(timelineCard);
        _split.Panel1.Padding = new Padding(0, 0, LogicalToDeviceUnits(6), 0);
        _split.Panel2.Padding = new Padding(LogicalToDeviceUnits(6), 0, 0, 0);
        _split.Panel2.Controls.Add(BuildInspector());

        Controls.Add(_split);
        Controls.Add(BuildToolbar());

        context.Tick += Pull;
        context.InspectRequested += ShowRequest;
    }

    // ------------------------------------------------------------------ building

    private Control BuildToolbar()
    {
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(0, 0, 0, 8) };
        _board.Items.AddRange(["Both boards", .. _context.Hosts.Select(host => host.Device.Id)]);
        _board.SelectedIndex = 0;
        _board.Width = LogicalToDeviceUnits(120);
        _board.Margin = new Padding(0, 2, 12, 0);
        _find.PlaceholderText = "find text, or #12 for a request";
        (_find.Name, _board.Name) = ("find", "board");
        // Wide enough for the hint in full: a cut-off hint is a hint nobody reads.
        _find.Width = Math.Max(LogicalToDeviceUnits(170), TextRenderer.MeasureText(_find.PlaceholderText, _find.Font).Width + LogicalToDeviceUnits(16));
        _find.Margin = new Padding(0, 3, 12, 0);
        _follow.Checked = true;

        var clear = StudioTheme.Button("Clear");
        var export = StudioTheme.Button("Export evidence…");
        _count.Margin = new Padding(6, 8, 0, 0);

        _board.SelectedIndexChanged += (_, _) => Refilter();
        _faultsOnly.CheckedChanged += (_, _) => Refilter();
        _hideRx.CheckedChanged += (_, _) => Refilter();
        _find.TextChanged += (_, _) =>
        {
            _focus = null;
            Refilter();
        };
        _pause.Click += (_, _) =>
        {
            _context.Paused = !_context.Paused;
            _pause.Text = _context.Paused ? "Resume" : "Pause";
            _pause.ForeColor = _context.Paused ? StudioTheme.Active : PcbPalette.Text;
        };
        clear.Click += (_, _) =>
        {
            _context.ClearEvents();
            _focus = null;
            Refilter();
        };
        export.Click += (_, _) => Export();
        _inspectorToggle.Click += (_, _) => ShowInspector(_split.Panel2Collapsed);

        bar.Controls.AddRange([_board, _find, _faultsOnly, _hideRx, _follow, _pause, clear, export, _inspectorToggle, _count]);
        return bar;
    }

    private void BuildTimeline()
    {
        _timeline.Columns.Add("Time", 96);
        _timeline.Columns.Add("Board", 58);
        _timeline.Columns.Add("Request", 66);
        _timeline.Columns.Add("", 34);
        _timeline.Columns.Add("Stage", 66);
        _timeline.Columns.Add("Event", 168);
        _timeline.Columns.Add("Detail", 400);
        StudioTheme.FillLastColumn(_timeline);
        _timeline.VirtualMode = true;
        _timeline.Name = "timeline";
        _timeline.MultiSelect = false;
        _timeline.Font = StudioTheme.Small;
        // The list may ask for a row while it is being resized; never answer with a missing one.
        _timeline.RetrieveVirtualItem += (_, e) => e.Item = e.ItemIndex < _view.Count
            ? Row(_view[e.ItemIndex])
            : new ListViewItem(new string[7]) { BackColor = PcbPalette.Surface };
        _timeline.SelectedIndexChanged += (_, _) => Selected();
        _timeline.DoubleClick += (_, _) =>
        {
            if (_selected is { Operation: > 0 } entry) ShowOnly(entry.Board, entry.Operation);
        };
    }

    private RadioButton ViewButton(string text)
    {
        var radio = new RadioButton
        {
            Text = text,
            Appearance = Appearance.Button,
            FlatStyle = FlatStyle.Flat,
            AutoSize = true,
            BackColor = PcbPalette.Surface,
            ForeColor = PcbPalette.Text,
            Font = StudioTheme.Small,
            Margin = new Padding(0, 0, 4, 0),
            Padding = new Padding(6, 1, 6, 1),
            Cursor = Cursors.Hand,
        };
        radio.FlatAppearance.BorderColor = PcbPalette.Divider;
        radio.FlatAppearance.CheckedBackColor = PcbPalette.AccentDim;
        radio.CheckedChanged += (_, _) =>
        {
            if (radio.Checked) Inspect();
        };
        return radio;
    }

    private Control BuildInspector()
    {
        var card = new Card { Dock = DockStyle.Fill };

        var head = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(0, 2, 0, 6) };
        _meta.Margin = new Padding(0, 2, 0, 6);
        var views = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        views.Controls.AddRange(_views);
        head.Controls.AddRange([_code, _meta, views]);
        card.Resize += (_, _) => _meta.MaximumSize = new Size(Math.Max(100, card.Width - 30), 0);

        _body.Dock = DockStyle.Fill;
        _body.Multiline = true;
        _body.ReadOnly = true;
        _body.ScrollBars = ScrollBars.Vertical;
        _body.BorderStyle = BorderStyle.None;
        _body.BackColor = PcbPalette.Surface;
        _body.WordWrap = true;
        StudioTheme.DarkScrollbars(_body);

        var stepsPanel = new Panel { Dock = DockStyle.Bottom, Height = LogicalToDeviceUnits(170), Padding = new Padding(0, 8, 0, 0) };
        _steps.Dock = DockStyle.Fill;
        _steps.BorderStyle = BorderStyle.None;
        _steps.BackColor = PcbPalette.Surface;
        _steps.ForeColor = PcbPalette.Text;
        _steps.Font = StudioTheme.MonoSmall;
        _steps.IntegralHeight = false;
        _steps.HorizontalScrollbar = true;
        _steps.Name = "steps";
        StudioTheme.DarkScrollbars(_steps);
        _steps.DoubleClick += (_, _) =>
        {
            if (_steps.SelectedItem is StepItem step) Reveal(step.Event);
        };
        _onlyThis.Dock = DockStyle.Bottom;
        _onlyThis.Name = "onlyThis";
        _onlyThis.AutoSize = false;
        _onlyThis.Height = LogicalToDeviceUnits(30);
        _onlyThis.Click += (_, _) =>
        {
            if (_focus is not null) ShowOnly(null, 0);
            else if (_selected is { Operation: > 0 } entry) ShowOnly(entry.Board, entry.Operation);
        };
        stepsPanel.Controls.Add(_steps);
        stepsPanel.Controls.Add(StudioTheme.SectionLabel("STEPS OF THIS REQUEST · double-click to jump"));
        stepsPanel.Controls.Add(_onlyThis);
        // The event body and the steps share the card: steps take up to 40% of it, never the lot.
        card.Resize += (_, _) => stepsPanel.Height = Math.Clamp(card.Height * 40 / 100, LogicalToDeviceUnits(110), LogicalToDeviceUnits(220));

        card.Controls.Add(_body);
        card.Controls.Add(stepsPanel);
        card.Controls.Add(head);
        return card;
    }

    private sealed record StepItem(FaultEvent Event)
    {
        public override string ToString() => $"{Event.Timestamp:HH:mm:ss.fff}  {Event.Code,-20} {Event.Detail}";
    }

    // ------------------------------------------------------------------ rows

    private ListViewItem Row(FaultEvent entry)
    {
        string direction = entry.Direction switch
        {
            FaultEventDirection.Rx => "RX",
            FaultEventDirection.Tx => "TX",
            _ => "",
        };
        bool related = _selected is { Operation: > 0 } selected && selected.Board == entry.Board && selected.Operation == entry.Operation;
        var item = new ListViewItem([
            entry.Timestamp.ToString("HH:mm:ss.fff"), entry.Board, entry.Operation > 0 ? $"#{entry.Operation}" : "",
            direction, entry.Stage is { } stage ? StudioTheme.StageShort(stage) : "", entry.Code, entry.Detail,
        ])
        {
            ForeColor = Colour(entry),
            BackColor = related ? Color.FromArgb(0x24, 0x2B, 0x33) : PcbPalette.Surface,
            ToolTipText = entry.Detail,
        };
        item.SubItems[3].ForeColor = entry.Direction == FaultEventDirection.Rx ? PcbPalette.Rx : PcbPalette.Tx;
        return item;
    }

    private static Color Colour(FaultEvent entry) => entry.Kind switch
    {
        FaultEventKind.FaultFailed or FaultEventKind.DecodeFailed or FaultEventKind.ExecutionFailed => StudioTheme.Failure,
        _ when entry.Injected => StudioTheme.Active,
        FaultEventKind.CommandNoop or FaultEventKind.RxReceived or FaultEventKind.TxSent or FaultEventKind.CommandDispatched => StudioTheme.Muted,
        _ => PcbPalette.Text,
    };

    // ------------------------------------------------------------------ filtering

    private bool Shows(FaultEvent entry)
    {
        if (_focus is { } focus) return entry.Board == focus.Board && entry.Operation == focus.Operation;
        if (_board.SelectedIndex > 0 && entry.Board != (string)_board.SelectedItem!) return false;
        if (_faultsOnly.Checked && !entry.Injected) return false;
        if (_hideRx.Checked && entry.Kind is FaultEventKind.RxReceived or FaultEventKind.TxSent) return false;

        string find = _find.Text.Trim();
        if (find.Length == 0) return true;
        if (find.StartsWith('#') && long.TryParse(find[1..], out long operation)) return entry.Operation == operation;
        return entry.Detail.Contains(find, StringComparison.OrdinalIgnoreCase) || entry.Code.Contains(find, StringComparison.OrdinalIgnoreCase);
    }

    private void Refilter()
    {
        var next = _context.Events.Where(Shows).ToList();
        // A virtual list keeps its scroll offset when it shrinks, and then paints its rows outside
        // the visible area. Scroll to the top first, while the old rows still exist to be drawn.
        if (next.Count < _timeline.VirtualListSize && _timeline.VirtualListSize > 0)
        {
            _timeline.SelectedIndices.Clear();
            _timeline.EnsureVisible(0);
        }
        _view.Clear();
        _view.AddRange(next);
        _timeline.VirtualListSize = _view.Count;
        _count.Text = _focus is { } focus
            ? $"request #{focus.Operation} on {focus.Board} · {_view.Count} event(s)"
            : $"{_view.Count:N0} of {_context.Events.Count:N0} event(s)";
        _onlyThis.Text = _focus is null ? "Show only this request" : "Show all traffic again";
        _onlyThis.Enabled = _focus is not null || _selected is { Operation: > 0 };

        if (_follow.Checked && _focus is null && _view.Count > 0) _timeline.EnsureVisible(_view.Count - 1);
        _timeline.Invalidate();
    }

    private void Pull()
    {
        if (!Visible || _context.EventsVersion == _eventsVersion) return;
        _eventsVersion = _context.EventsVersion;
        Refilter();
    }

    private void ShowOnly(string? board, long operation)
    {
        _focus = board is null ? null : (board, operation);
        Refilter();
    }

    /// <summary>Another page asked to see one request: show it, select its first fault or step.</summary>
    private void ShowRequest(string board, long operation)
    {
        _eventsVersion = -1;
        ShowOnly(board, operation);
        ShowInspector(true);
        var first = _view.FirstOrDefault(entry => entry.Injected) ?? _view.FirstOrDefault();
        if (first is not null) Reveal(first);
    }

    private void Reveal(FaultEvent entry)
    {
        int index = _view.IndexOf(entry);
        if (index < 0) return;
        _timeline.SelectedIndices.Clear();
        _timeline.SelectedIndices.Add(index);
        _timeline.EnsureVisible(index);
    }

    private void ShowInspector(bool show)
    {
        _split.Panel2Collapsed = !show;
        _inspectorToggle.Text = show ? "Inspector ▸" : "◂ Inspector";
    }

    // ------------------------------------------------------------------ inspector

    private void Selected()
    {
        if (_timeline.SelectedIndices.Count == 0) return;
        int index = _timeline.SelectedIndices[0];
        if (index < 0 || index >= _view.Count) return;

        _selected = _view[index];
        _timeline.Invalidate();
        if (_split.Panel2Collapsed) ShowInspector(true);
        Inspect();

        _steps.BeginUpdate();
        _steps.Items.Clear();
        foreach (var step in _context.Operation(_selected.Board, _selected.Operation)) _steps.Items.Add(new StepItem(step));
        if (_steps.Items.Count == 0) _steps.Items.Add("(not part of a request)");
        // Scroll sideways rather than cut a step's detail off.
        _steps.HorizontalExtent = _steps.Items.Cast<object>()
            .Max(item => TextRenderer.MeasureText(item.ToString(), _steps.Font).Width) + LogicalToDeviceUnits(8);
        _steps.EndUpdate();
    }

    private void Inspect()
    {
        if (_selected is not { } entry) return;

        _code.Text = entry.Code;
        _code.ForeColor = Colour(entry) == StudioTheme.Muted ? PcbPalette.Text : Colour(entry);
        _meta.Text = $"{entry.Timestamp:HH:mm:ss.fff} · {entry.Board} · connection {entry.Connection ?? "—"}" +
                     (entry.Operation > 0 ? $" · request #{entry.Operation}" : "") +
                     (entry.Stage is { } stage ? $" · {StudioTheme.Stage(stage)}" : "") +
                     (entry.Injected && entry.Fault is { } fault ? $"\ninjected: {StudioTheme.Name(fault)} by rule {entry.RuleId?.Split('/')[^1]}" : "");

        bool binary = entry.Board == "PCB-B";
        _views[3].Visible = binary;
        if (_views[3].Checked && !binary) _views[0].Checked = true;

        var (bytes, source) = BytesFor(entry);
        string text = _views[1].Checked ? Ascii(bytes)
            : _views[2].Checked ? Hex(bytes)
            : _views[3].Checked ? Frame(bytes)
            : Summary(entry, bytes, binary);
        if (source is not null) text = $"[{source}]\n\n{text}";
        _body.Text = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
        _onlyThis.Enabled = _focus is not null || entry.Operation > 0;
    }

    /// <summary>
    /// The bytes behind an event. A frame the board rejected never became a request and its
    /// rejection carries no bytes, so they come from the event just before it on the same
    /// connection: the frame as a decoder-stage fault left it, or else the bytes as received.
    /// </summary>
    private (byte[] Bytes, string? Source) BytesFor(FaultEvent entry)
    {
        if (entry.Bytes is { Length: > 0 } own) return (own, null);
        if (entry.Kind != FaultEventKind.DecodeFailed) return ([], null);

        var events = _context.Events;
        int at = events.IndexOf(entry);
        for (int i = at - 1; i >= 0 && i >= at - 64; i--)
        {
            var before = events[i];
            if (before.Board != entry.Board || before.Connection != entry.Connection || before.Bytes is not { Length: > 0 } bytes) continue;
            if (before.Kind == FaultEventKind.FaultApplied && before.Stage == FaultStage.Decoder)
                return (bytes, $"the frame the board rejected, as {(before.Fault is { } kind ? StudioTheme.Name(kind) : "the fault")} left it at {before.Timestamp:HH:mm:ss.fff}");
            if (before.Kind == FaultEventKind.RxReceived)
                return (bytes, $"bytes received at {before.Timestamp:HH:mm:ss.fff}, which held the rejected frame");
        }
        return ([], null);
    }

    private static string Summary(FaultEvent entry, byte[] bytes, bool binary)
    {
        var text = new StringBuilder();
        text.AppendLine(entry.Detail);
        if (bytes.Length == 0) return text.ToString();

        text.AppendLine();
        text.AppendLine($"{bytes.Length} byte(s){(bytes.Length >= FaultEventLog.MaxBytes ? ", cut for inspection" : "")}");
        text.AppendLine(binary ? FaultEventLog.Hex(bytes, 48) : FaultEventLog.Printable(bytes, 300));
        if (binary)
        {
            text.AppendLine();
            text.Append(Frame(bytes));
        }
        return text.ToString();
    }

    private static string Ascii(byte[] bytes) =>
        bytes.Length == 0 ? "No bytes on this event." : FaultEventLog.Printable(bytes, 4000) + "\n\n(\\r \\n and \\xNN mark control and non-ASCII bytes)";

    private static string Hex(byte[] bytes)
    {
        if (bytes.Length == 0) return "No bytes on this event.";
        var text = new StringBuilder();
        for (int offset = 0; offset < bytes.Length; offset += 16)
        {
            var row = bytes.AsSpan(offset, Math.Min(16, bytes.Length - offset));
            text.Append($"{offset:X4}  {FaultEventLog.Hex(row).PadRight(48)}  ");
            foreach (byte b in row) text.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
            text.AppendLine();
        }
        return text.ToString();
    }

    /// <summary>A PCB-B frame field by field, with the CRC received against the CRC computed.</summary>
    private static string Frame(byte[] bytes)
    {
        if (bytes.Length == 0) return "No bytes on this event.";
        var text = new StringBuilder();
        int start = bytes.AsSpan().IndexOf(new byte[] { BinaryFrame.Sof0, BinaryFrame.Sof1 });
        if (start < 0 || bytes.Length - start < 7) return "No complete frame: no A5 5A sync word, or too few bytes after it.";
        if (start > 0) text.AppendLine($"{start} byte(s) before the sync word: {FaultEventLog.Hex(bytes.AsSpan(0, start))}");

        var frame = bytes.AsSpan(start);
        int length = frame[2];
        text.AppendLine("SOF   A5 5A");
        text.AppendLine($"LEN   {length}{(length < BinaryFrame.MinBodyLength ? "   invalid: below the minimum of 2" : "")}");
        if (length < BinaryFrame.MinBodyLength || frame.Length < length + BinaryFrame.Overhead)
        {
            text.AppendLine($"incomplete: {frame.Length} of {length + BinaryFrame.Overhead} byte(s)");
            return text.ToString();
        }

        text.AppendLine($"SEQ   {frame[3]}");
        text.AppendLine($"CMD   0x{frame[4]:X2}  {PcbBCommand.Name(frame[4])}");
        var payload = frame.Slice(5, length - BinaryFrame.MinBodyLength);
        text.AppendLine($"DATA  {(payload.IsEmpty ? "(none)" : FaultEventLog.Hex(payload, 64))}");
        ushort received = (ushort)((frame[3 + length] << 8) | frame[4 + length]);
        ushort computed = Crc16Ccitt.Compute(frame.Slice(2, length + 1));
        text.AppendLine($"CRC   received {received:X4}   computed {computed:X4}   {(received == computed ? "OK" : "MISMATCH")}");
        if (frame.Length > length + BinaryFrame.Overhead)
            text.AppendLine($"then {frame.Length - length - BinaryFrame.Overhead} more byte(s) in the same chunk");
        return text.ToString();
    }

    private void Export()
    {
        using var dialog = new SaveFileDialog { Filter = "JSON Lines (*.jsonl)|*.jsonl", FileName = "fault-events.jsonl", Title = "Export the events shown" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        using var writer = new StreamWriter(dialog.FileName);
        FaultEventLog.Export(_view, writer);
        _context.Status($"{_view.Count} event(s) exported to {dialog.FileName}.");
    }
}
