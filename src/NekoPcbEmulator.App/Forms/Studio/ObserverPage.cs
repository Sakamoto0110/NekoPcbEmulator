using System.Drawing;
using System.Windows.Forms;
using NekoPcbEmulator.App.Rendering;
using NekoPcbEmulator.Core.Faults;

namespace NekoPcbEmulator.App.Forms.Studio;

/// <summary>
/// Observer context: the selected board as requested against as it really is, which components
/// diverge and the fault behind each, and the last request with what happened to it.
/// </summary>
internal sealed class ObserverPage : Panel
{
    private readonly StudioContext _context;
    private readonly ListBox _divergences = new();
    private readonly Label _lastRequest = StudioTheme.Label("", StudioTheme.Body, PcbPalette.Text);
    private readonly Label _lastOutcome = StudioTheme.Label("", StudioTheme.Small, StudioTheme.Muted);
    private readonly Label _lastFaults = StudioTheme.Label("", StudioTheme.Small, StudioTheme.Active);
    private readonly Button _inspect = StudioTheme.Button("Inspect in Traffic");
    private readonly Card _viewCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private long _version = -1;
    private long _filled = -1;
    private long _eventsVersion = -1;
    private object? _device;
    private (string Board, long Operation) _last;

    public ObserverPage(StudioContext context)
    {
        _context = context;
        Dock = DockStyle.Fill;
        BackColor = PcbPalette.Backdrop;
        Padding = new Padding(LogicalToDeviceUnits(14), LogicalToDeviceUnits(10), LogicalToDeviceUnits(14), LogicalToDeviceUnits(10));

        _viewCard.Controls.Add(View);
        View.Name = "boardView";

        var split = StudioTheme.Split(Orientation.Vertical, 360, 280, extent => extent * 64 / 100);
        split.Panel1.Controls.Add(_viewCard);
        split.Panel1.Padding = new Padding(0, 0, LogicalToDeviceUnits(6), 0);
        split.Panel2.Padding = new Padding(LogicalToDeviceUnits(6), 0, 0, 0);

        var side = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        side.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        side.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        side.Controls.Add(BuildDivergences(), 0, 0);
        side.Controls.Add(BuildLastRequest(), 0, 1);
        split.Panel2.Controls.Add(side);
        Controls.Add(split);

        context.Tick += PullModel;
        context.SelectionChanged += () => _version = -1;
    }

    /// <summary>The board view, lent to the compact view and taken back.</summary>
    public BoardObserverView View { get; } = new();

    public void TakeBackView()
    {
        if (View.Parent != _viewCard) _viewCard.Controls.Add(View);
    }

    private Control BuildDivergences()
    {
        var card = new Card { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, LogicalToDeviceUnits(10)) };
        _divergences.Dock = DockStyle.Fill;
        _divergences.BorderStyle = BorderStyle.None;
        _divergences.BackColor = PcbPalette.SurfaceRaised;
        _divergences.ForeColor = PcbPalette.Text;
        _divergences.DrawMode = DrawMode.OwnerDrawFixed;
        _divergences.ItemHeight = (int)(StudioTheme.BodyBold.GetHeight() + StudioTheme.Small.GetHeight() * 2) + LogicalToDeviceUnits(14);
        _divergences.IntegralHeight = false;
        _divergences.SelectionMode = SelectionMode.None;
        StudioTheme.DarkScrollbars(_divergences);
        _divergences.DrawItem += DrawDivergence;

        card.Controls.Add(_divergences);
        card.Controls.Add(StudioTheme.SectionLabel("WHAT DIFFERS, AND WHY"));
        return card;
    }

    private Control BuildLastRequest()
    {
        var card = new Card { Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0) };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        foreach (var label in new[] { _lastRequest, _lastOutcome, _lastFaults }) label.Margin = new Padding(0, 0, 0, 4);
        _inspect.Margin = new Padding(0, 6, 0, 0);
        _inspect.Click += (_, _) =>
        {
            if (_last.Operation > 0) _context.Inspect(_last.Board, _last.Operation);
        };
        flow.Controls.AddRange([_lastRequest, _lastOutcome, _lastFaults, _inspect]);
        flow.Resize += (_, _) =>
        {
            foreach (var label in new[] { _lastRequest, _lastOutcome, _lastFaults }) label.MaximumSize = new Size(Math.Max(100, flow.Width - 4), 0);
        };
        card.Controls.Add(flow);
        card.Controls.Add(StudioTheme.SectionLabel("LAST REQUEST"));
        return card;
    }

    private sealed record Item(string Title, string Line1, string Line2, bool Differs);

    private void DrawDivergence(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _divergences.Items.Count) return;
        using (var fill = new SolidBrush(_divergences.BackColor)) e.Graphics.FillRectangle(fill, e.Bounds);

        int pad = LogicalToDeviceUnits(4);
        if (_divergences.Items[e.Index] is string note)
        {
            TextRenderer.DrawText(e.Graphics, note, StudioTheme.Body, Rectangle.Inflate(e.Bounds, -pad, -pad), StudioTheme.Muted,
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            return;
        }

        var item = (Item)_divergences.Items[e.Index];
        using (var bar = new SolidBrush(item.Differs ? StudioTheme.Active : PcbPalette.Divider))
            e.Graphics.FillRectangle(bar, e.Bounds.Left, e.Bounds.Top + pad, LogicalToDeviceUnits(3), e.Bounds.Height - pad * 2);

        int x = e.Bounds.Left + LogicalToDeviceUnits(12);
        int y = e.Bounds.Top + pad;
        int width = e.Bounds.Width - LogicalToDeviceUnits(16);
        TextRenderer.DrawText(e.Graphics, item.Title, StudioTheme.BodyBold, new Rectangle(x, y, width, (int)StudioTheme.BodyBold.GetHeight() + 2),
            PcbPalette.Text, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        y += (int)StudioTheme.BodyBold.GetHeight() + 2;
        TextRenderer.DrawText(e.Graphics, item.Line1, StudioTheme.Small, new Rectangle(x, y, width, (int)StudioTheme.Small.GetHeight() + 2),
            StudioTheme.Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        y += (int)StudioTheme.Small.GetHeight() + 1;
        TextRenderer.DrawText(e.Graphics, item.Line2, StudioTheme.Small, new Rectangle(x, y, width, (int)StudioTheme.Small.GetHeight() + 2),
            StudioTheme.Active, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private void PullModel()
    {
        var device = _context.Host.Device;
        if (!View.Visible && !Visible) return;

        if (!ReferenceEquals(device, _device) || device.StateVersion != _version || device.IsAnimating)
        {
            _device = device;
            _version = device.StateVersion;
            var model = BoardModel.Capture(device);
            View.Model = model;
            _filled = -1;
        }

        // The list is refilled whenever it is shown with stale content, not only on a change.
        if (Visible && _filled != _version)
        {
            _filled = _version;
            FillDivergences(View.Model ?? BoardModel.Capture(device));
        }

        if (Visible && _context.EventsVersion != _eventsVersion)
        {
            _eventsVersion = _context.EventsVersion;
            FillLastRequest(device.Id);
        }
    }

    private void FillDivergences(BoardModel model)
    {
        var items = new List<object>();
        foreach (var effect in model.BoardFaults)
            items.Add(new Item($"Whole board — {StudioTheme.Name(effect.Kind)}", effect.Kind switch
            {
                FaultKind.PowerLoss => "no power: dark and silent",
                FaultKind.DeviceOffline => "offline: connected but answers nothing",
                _ => "link down: connections are refused",
            }, "until restored" + (effect.ExpiresAt > 0 ? " or its time runs out" : ""), true));

        foreach (var led in model.Leds.Where(led => led.Differs || led.Affected))
            items.Add(new Item($"LED {led.Index}",
                $"asked {LedView.Describe(led.WantOn, led.Want)}   ·   shows {LedView.Describe(led.IsOn, led.Is)}",
                led.Affected ? $"cause: {BoardModel.Causes(led.Faults)}" + (led.Differs ? "" : " (no visible effect right now)") : $"cause: {BoardModel.Causes(led.Faults)}",
                led.Differs));

        if (model.LcdRequested is not null && (model.LcdDiffers || model.LcdFaults.Count > 0))
            items.Add(new Item("LCD", model.LcdDiffers ? "the glass shows something other than what was sent" : "shows what was sent, for now",
                $"cause: {BoardModel.Causes(model.LcdFaults)}", model.LcdDiffers));

        if (items.Count == 0)
            items.Add(_context.Faults is null
                ? "This build has no fault injection. What it shows is always what was asked."
                : "Nothing differs: every component shows what the protocol asked for.");

        _divergences.BeginUpdate();
        _divergences.Items.Clear();
        _divergences.Items.AddRange([.. items]);
        _divergences.EndUpdate();
    }

    private void FillLastRequest(string board)
    {
        var last = _context.Events.LastOrDefault(entry => entry.Board == board && entry.Operation > 0);
        if (last is null)
        {
            _last = default;
            _lastRequest.Text = "No request yet on this board.";
            _lastOutcome.Text = "Send something from the consumer or the test client.";
            _lastFaults.Text = "";
            _inspect.Visible = false;
            return;
        }

        _last = (board, last.Operation);
        var steps = _context.Operation(board, last.Operation);
        string[] parts = _context.DescribeOperation(board, last.Operation).Split("  →  ");
        _lastRequest.Text = $"#{last.Operation}   {parts[0]}";
        _lastOutcome.Text = parts.Length > 1 ? parts[1] : "";
        var fired = steps.Where(entry => entry.Kind == FaultEventKind.FaultApplied && entry.Fault is not null)
            .Select(entry => StudioTheme.Name(entry.Fault!.Value)).Distinct().ToList();
        _lastFaults.Text = fired.Count == 0 ? "no fault fired on it" : $"⚡ {string.Join(", ", fired)}";
        _lastFaults.ForeColor = fired.Count == 0 ? StudioTheme.Muted : StudioTheme.Active;
        _inspect.Visible = true;
    }
}
