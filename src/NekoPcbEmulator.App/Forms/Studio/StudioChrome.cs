using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using NekoPcbEmulator.App.Rendering;

namespace NekoPcbEmulator.App.Forms.Studio;

/// <summary>
/// One chip per board, always visible: identity, link, injection switch, waiting rules, active
/// faults. Each chip and each switch is its own control, so screen readers and UI automation
/// see a named, placed, actionable element rather than a painted picture.
/// </summary>
internal sealed class BoardSelector : Panel
{
    private readonly BoardChip[] _chips;

    public BoardSelector(StudioContext context)
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        BackColor = PcbPalette.Backdrop;
        Dock = DockStyle.Top;
        Height = LogicalToDeviceUnits(64);
        AccessibleName = "Boards";
        AccessibleRole = AccessibleRole.Grouping;

        _chips = [.. context.Hosts.Select((_, index) => new BoardChip(context, index))];
        Controls.AddRange(_chips);
        Resize += (_, _) => Arrange();
    }

    /// <summary>Smaller chips for the compact view: board id, link and counts only.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Compact
    {
        get;
        set
        {
            field = value;
            foreach (var chip in _chips) chip.Compact = value;
            Height = LogicalToDeviceUnits(value ? 52 : 64);
            Arrange();
        }
    }

    private void Arrange()
    {
        int gap = LogicalToDeviceUnits(10);
        int width = (ClientSize.Width - gap * (_chips.Length - 1)) / Math.Max(1, _chips.Length);
        for (int i = 0; i < _chips.Length; i++)
            _chips[i].Bounds = new Rectangle(i * (width + gap), 0, width, Height - LogicalToDeviceUnits(4));
    }

    /// <summary>Repaints every chip, e.g. after counters changed.</summary>
    public void Repaint()
    {
        foreach (var chip in _chips) chip.Repaint();
    }
}

/// <summary>
/// One board: click to select it. Hosts the board's injection switch. Built on <see cref="Panel"/>
/// rather than a bare <see cref="Control"/> because only the former serves UI Automation its
/// accessible name and role; the same goes for the switch and the tabs.
/// </summary>
internal sealed class BoardChip : Panel
{
    private readonly StudioContext _context;
    private readonly int _index;
    private readonly InjectionSwitch _switch;

    public BoardChip(StudioContext context, int index)
    {
        _context = context;
        _index = index;
        SetStyle(ControlStyles.Selectable | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = PcbPalette.Backdrop;
        Cursor = Cursors.Hand;
        TabStop = true;
        AccessibleRole = AccessibleRole.RadioButton;
        AccessibleName = Host.Device.DisplayName;

        _switch = new InjectionSwitch(context, index);
        Controls.Add(_switch);
        context.SelectionChanged += Invalidate;
    }

    private Core.PcbHost Host => _context.Hosts[_index];

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Compact
    {
        get;
        set
        {
            field = value;
            _switch.Compact = value;
            Invalidate();
        }
    }

    private int Pad => LogicalToDeviceUnits(12);

    private int Line2 => LogicalToDeviceUnits(Compact ? 26 : 30);

    public void Repaint()
    {
        AccessibleDescription = Describe();
        Invalidate();
        _switch.Invalidate();
    }

    private string Describe()
    {
        var faults = Host.Device.Faults;
        string link = Host.IsPowered ? $"{Host.Endpoint}, {Host.ClientCount} client(s)" : "powered off";
        return faults is null ? $"{link}; no fault injection on this build"
            : $"{link}; injection {(faults.Enabled ? "on" : "off")}; {faults.ArmedCount} rule(s) waiting; {faults.Effects.Count} active fault(s)";
    }

    protected override AccessibleObject CreateAccessibilityInstance() =>
        new StateAccessible(this, () => _index == _context.Selected, AccessibleStates.Checked, "Select", () => _context.Select(_index));

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        _context.Select(_index);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode is Keys.Space or Keys.Enter) _context.Select(_index);
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        var size = _switch.GetPreferredSize(Size.Empty);
        _switch.Bounds = new Rectangle(Pad, Line2 - LogicalToDeviceUnits(2), size.Width, size.Height);
        _switch.Visible = Host.Device.Faults is not null;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var faults = Host.Device.Faults;
        bool selected = _index == _context.Selected;
        var chip = new Rectangle(0, 0, Width, Height);
        StudioTheme.PaintCard(g, chip, selected ? PcbPalette.Accent : PcbPalette.Divider, PcbPalette.SurfaceRaised);
        if (selected)
        {
            using var bar = new SolidBrush(PcbPalette.Accent);
            g.FillRectangle(bar, 1, LogicalToDeviceUnits(8), LogicalToDeviceUnits(3), Height - LogicalToDeviceUnits(16));
        }

        int line1 = LogicalToDeviceUnits(Compact ? 6 : 8);
        TextRenderer.DrawText(g, Compact ? Host.Device.Id : Host.Device.DisplayName, StudioTheme.Heading, new Point(Pad, line1), PcbPalette.Text);

        string link = Compact
            ? (Host.IsPowered ? $"● {Host.ClientCount} client(s)" : "○ off")
            : Host.IsPowered ? $"● {Host.Endpoint} · {Host.ClientCount} client(s)" : "○ powered off";
        var linkSize = TextRenderer.MeasureText(link, StudioTheme.Small);
        TextRenderer.DrawText(g, link, StudioTheme.Small, new Point(Width - Pad - linkSize.Width, line1 + 2), Host.IsPowered ? PcbPalette.Accent : StudioTheme.Muted);

        if (faults is null)
        {
            TextRenderer.DrawText(g, "no fault injection on the full build", StudioTheme.Small, new Point(Pad, Line2), StudioTheme.Muted);
            return;
        }

        int x = Pad + _switch.GetPreferredSize(Size.Empty).Width;
        int waiting = faults.ArmedCount, active = faults.Effects.Count;
        x = Word(g, Compact ? "  ·  " : "   ·   ", x, PcbPalette.Divider);
        x = Word(g, Compact ? $"{waiting} waiting" : waiting == 1 ? "1 rule waiting" : $"{waiting} rules waiting", x, waiting > 0 ? StudioTheme.Waiting : StudioTheme.Muted);
        x = Word(g, Compact ? "  ·  " : "   ·   ", x, PcbPalette.Divider);
        x = Word(g, Compact ? $"{active} active" : active == 1 ? "1 active fault" : $"{active} active faults", x, active > 0 ? StudioTheme.Active : StudioTheme.Muted);

        // Counters are secondary: shown only where they fit beside the state, never over it.
        if (Compact) return;
        string counters = $"{faults.Operations} requests · {faults.FaultsApplied} fired";
        var size = TextRenderer.MeasureText(counters, StudioTheme.Small);
        if (Width - Pad - size.Width > x + LogicalToDeviceUnits(16))
            TextRenderer.DrawText(g, counters, StudioTheme.Small, new Point(Width - Pad - size.Width, Line2), StudioTheme.Muted);
    }

    private int Word(Graphics g, string text, int x, Color colour)
    {
        TextRenderer.DrawText(g, text, StudioTheme.Small, new Point(x, Line2), colour, TextFormatFlags.NoPadding);
        return x + TextRenderer.MeasureText(g, text, StudioTheme.Small, Size.Empty, TextFormatFlags.NoPadding).Width;
    }
}

/// <summary>The per-board fault injection switch: a real toggle, with its state in words.</summary>
internal sealed class InjectionSwitch : Panel
{
    private readonly StudioContext _context;
    private readonly int _index;

    public InjectionSwitch(StudioContext context, int index)
    {
        _context = context;
        _index = index;
        SetStyle(ControlStyles.Selectable | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = PcbPalette.SurfaceRaised;
        Cursor = Cursors.Hand;
        TabStop = true;
        AccessibleRole = AccessibleRole.CheckButton;
        AccessibleName = $"Fault injection on {context.Hosts[index].Device.Id}";
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Compact { get; set; }

    private bool On => _context.Hosts[_index].Device.Faults?.Enabled == true;

    private string Label => Compact ? (On ? "on" : "off") : On ? "injection on" : "injection off";

    public override Size GetPreferredSize(Size proposedSize)
    {
        var text = TextRenderer.MeasureText("injection off", StudioTheme.Small);
        if (Compact) text = TextRenderer.MeasureText("off", StudioTheme.Small);
        return new Size(LogicalToDeviceUnits(38) + text.Width, Math.Max(LogicalToDeviceUnits(18), text.Height));
    }

    protected override AccessibleObject CreateAccessibilityInstance() =>
        new StateAccessible(this, () => On, AccessibleStates.Checked, "Toggle", Toggle);

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        Toggle();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode is Keys.Space or Keys.Enter) Toggle();
    }

    private void Toggle()
    {
        var host = _context.Hosts[_index];
        if (host.Device.Faults is not { } faults) return;
        faults.Enabled = !faults.Enabled;
        _context.Status(faults.Enabled
            ? $"Fault injection is on for {host.Device.Id}."
            : $"Fault injection is off for {host.Device.Id}. Active faults stay until restored.");
        Parent?.Invalidate(true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool on = On;
        AccessibleDescription = on ? "on" : "off";

        var track = new Rectangle(0, (Height - LogicalToDeviceUnits(16)) / 2, LogicalToDeviceUnits(30), LogicalToDeviceUnits(16));
        using (var path = BoardPainter.RoundedRect(track, track.Height / 2f))
        {
            using (var fill = new SolidBrush(on ? PcbPalette.AccentDim : PcbPalette.Surface)) g.FillPath(fill, path);
            using var pen = new Pen(on ? PcbPalette.Accent : PcbPalette.Divider, 1.2f);
            g.DrawPath(pen, path);
        }
        int knob = track.Height - 4;
        using (var brush = new SolidBrush(on ? PcbPalette.Accent : StudioTheme.Muted))
            g.FillEllipse(brush, on ? track.Right - knob - 2 : track.Left + 2, track.Top + 2, knob, knob);

        TextRenderer.DrawText(g, Label, StudioTheme.Small, new Point(track.Right + LogicalToDeviceUnits(8), (Height - StudioTheme.Small.Height) / 2),
            on ? PcbPalette.Text : StudioTheme.Muted, TextFormatFlags.NoPadding);
        if (Focused) ControlPaint.DrawFocusRectangle(g, ClientRectangle);
    }
}

/// <summary>The three contexts, one real control per tab, each able to carry a small count.</summary>
internal sealed class TabStrip : Panel
{
    private readonly TabButton[] _tabs;

    public TabStrip(params string[] titles)
    {
        Badges = new string[titles.Length];
        BackColor = PcbPalette.Backdrop;
        Height = LogicalToDeviceUnits(36);
        AccessibleRole = AccessibleRole.PageTabList;
        AccessibleName = "Contexts";
        _tabs = [.. titles.Select((title, index) => new TabButton(this, title, index))];
        Controls.AddRange(_tabs);
        Arrange();
    }

    public event Action<int>? Selected;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int SelectedIndex { get; set; }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string[] Badges { get; }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color[] BadgeColours { get; set; } = [];

    public int PreferredWidth => _tabs.Sum(tab => tab.PreferredWidth);

    internal void Select(int index) => Selected?.Invoke(index);

    /// <summary>Lays the tabs out again and repaints, after the selection or a badge changed.</summary>
    public void Arrange()
    {
        int x = 0;
        foreach (var tab in _tabs)
        {
            tab.Bounds = new Rectangle(x, 0, tab.PreferredWidth, Height);
            tab.Refresh();
            x += tab.PreferredWidth;
        }
        Width = Math.Max(x, 10);
    }

    private sealed class TabButton : Panel
    {
        private readonly TabStrip _strip;
        private readonly string _title;
        private readonly int _index;

        public TabButton(TabStrip strip, string title, int index)
        {
            _strip = strip;
            _title = title;
            _index = index;
            SetStyle(ControlStyles.Selectable | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = PcbPalette.Backdrop;
            Cursor = Cursors.Hand;
            TabStop = true;
            AccessibleRole = AccessibleRole.PageTab;
            AccessibleName = title;
        }

        private string Badge => _strip.Badges[_index] ?? "";

        public int PreferredWidth
        {
            get
            {
                int width = TextRenderer.MeasureText(_title, StudioTheme.Tab).Width + LogicalToDeviceUnits(28);
                if (Badge.Length > 0) width += TextRenderer.MeasureText(Badge, StudioTheme.Small).Width + LogicalToDeviceUnits(12);
                return width;
            }
        }

        protected override AccessibleObject CreateAccessibilityInstance() =>
            new StateAccessible(this, () => _index == _strip.SelectedIndex, AccessibleStates.Selected, "Switch", () => _strip.Select(_index));

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            _strip.Select(_index);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode is Keys.Space or Keys.Enter) _strip.Select(_index);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool selected = _index == _strip.SelectedIndex;
            AccessibleName = Badge.Length > 0 ? $"{_title} ({Badge})" : _title;

            var titleSize = TextRenderer.MeasureText(_title, StudioTheme.Tab);
            int textX = LogicalToDeviceUnits(14);
            int textY = (Height - titleSize.Height) / 2 - LogicalToDeviceUnits(2);
            TextRenderer.DrawText(g, _title, StudioTheme.Tab, new Point(textX, textY), selected ? PcbPalette.Text : StudioTheme.Muted);

            if (Badge.Length > 0)
            {
                var colour = _index < _strip.BadgeColours.Length ? _strip.BadgeColours[_index] : StudioTheme.Muted;
                var size = TextRenderer.MeasureText(Badge, StudioTheme.Small);
                var badge = new Rectangle(textX + titleSize.Width + LogicalToDeviceUnits(2), (Height - size.Height) / 2 - LogicalToDeviceUnits(2),
                    size.Width + LogicalToDeviceUnits(6), size.Height);
                using (var path = BoardPainter.RoundedRect(badge, badge.Height / 2f))
                using (var pen = new Pen(colour, 1f))
                    g.DrawPath(pen, path);
                TextRenderer.DrawText(g, Badge, StudioTheme.Small, badge, colour, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            if (selected)
            {
                using var underline = new SolidBrush(PcbPalette.Accent);
                g.FillRectangle(underline, LogicalToDeviceUnits(10), Height - LogicalToDeviceUnits(4), Width - LogicalToDeviceUnits(20), LogicalToDeviceUnits(3));
            }
            if (Focused) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -2, -2));
        }
    }
}

/// <summary>
/// The accessible face of a hand-drawn control: what <see cref="Control.AccessibleName"/> and
/// <see cref="Control.AccessibleRole"/> cannot say on their own, whether it is on or selected,
/// and what its default action does.
/// </summary>
internal sealed class StateAccessible(Control owner, Func<bool> isOn, AccessibleStates whenOn, string action, Action act)
    : Control.ControlAccessibleObject(owner)
{
    public override AccessibleStates State => base.State | AccessibleStates.Focusable | (isOn() ? whenOn : AccessibleStates.None);

    public override string DefaultAction => action;

    public override void DoDefaultAction() => act();
}
