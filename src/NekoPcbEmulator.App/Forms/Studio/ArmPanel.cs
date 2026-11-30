using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using NekoPcbEmulator.App.Rendering;
using NekoPcbEmulator.Core.Faults;

namespace NekoPcbEmulator.App.Forms.Studio;

/// <summary>
/// Choosing and arming a fault, with progressive disclosure: pick a fault, pick a target, arm.
/// Only the parameters that fault reads are shown, the everyday ones first and the rest behind
/// "More options". Targets and directions the fault cannot take are never offered. Rules are
/// built with <see cref="FaultCatalog.CreateSpec"/> and armed through the board's injector,
/// exactly as a scenario file or a headless harness would.
/// </summary>
internal sealed class ArmPanel : UserControl
{
    private static readonly string[] Categories = ["All", .. Enum.GetNames<FaultCategory>()];

    private readonly StudioContext _context;

    private readonly FlowLayoutPanel _categoryBar = new() { AutoSize = true, WrapContents = true, Dock = DockStyle.Top, Margin = new Padding(0, 0, 0, 6) };
    private readonly ListBox _faults = new();
    private readonly Label _description = new();
    private readonly TableLayoutPanel _basic = Grid();
    private readonly TableLayoutPanel _advanced = Grid();
    private readonly LinkLabel _more = new();
    private readonly TableLayoutPanel _content = new() { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1 };
    private readonly Label _stepOne = StudioTheme.SectionLabel("1   CHOOSE A FAULT");
    private readonly Label _stepTwo = StudioTheme.SectionLabel("2   WHERE AND WHEN");

    private readonly ComboBox _target = StudioTheme.Combo();
    private readonly RadioButton[] _modes;
    private readonly NumericUpDown _count = StudioTheme.Number(1, 10_000, 2);
    private readonly RadioButton[] _directions;
    private readonly NumericUpDown _delay = StudioTheme.Number(0, 60_000, FaultCatalog.Defaults.DelayMs);
    private readonly NumericUpDown _bytes = StudioTheme.Number(0, 4096, 0);
    private readonly NumericUpDown _percent = StudioTheme.Number(0, 100, 50);
    private readonly NumericUpDown _period = StudioTheme.Number(2, 60_000, FaultCatalog.Defaults.PeriodMs);
    private readonly NumericUpDown _cutoff = StudioTheme.Number(0, 65_535, FaultCatalog.Defaults.CutoffMs);
    private readonly ComboBox _channel = StudioTheme.Combo();
    private readonly TextBox _color = StudioTheme.Input();
    private readonly ComboBox _command = StudioTheme.Combo(editable: true);
    private readonly TextBox _pattern = StudioTheme.Input();
    private readonly NumericUpDown _seed = StudioTheme.Number(0, int.MaxValue, 0);
    private readonly NumericUpDown _effect = StudioTheme.Number(0, 3_600_000, 0);

    private readonly Dictionary<Control, Row> _rows = [];
    private FlowLayoutPanel _when = null!;
    private FlowLayoutPanel _direction = null!;

    private readonly Panel _notice = new() { Dock = DockStyle.Top, Height = 0, BackColor = Color.FromArgb(0x2A, 0x24, 0x14) };
    private readonly Label _noticeText = StudioTheme.Label("", StudioTheme.Small, StudioTheme.Active);
    private readonly Button _enable = StudioTheme.Button("Turn on", StudioTheme.ButtonKind.Danger);
    private readonly Label _result = new() { Dock = DockStyle.Top, AutoSize = false, Font = StudioTheme.Small, UseMnemonic = false };
    private readonly Button _arm = StudioTheme.Button("Arm", StudioTheme.ButtonKind.Primary);

    private readonly Panel _scroller = new() { Dock = DockStyle.Fill, AutoScroll = true };
    private string _category = "All";
    private bool _showMore;
    private bool _compact;

    private sealed record Row(Label Caption, Control Input, Label? Hint);

    public ArmPanel(StudioContext context)
    {
        _context = context;
        Dock = DockStyle.Fill;
        BackColor = PcbPalette.SurfaceRaised;
        Padding = new Padding(LogicalToDeviceUnits(14), LogicalToDeviceUnits(6), LogicalToDeviceUnits(14), LogicalToDeviceUnits(12));

        _modes = [Segment("next time"), Segment("every time"), Segment("next N"), Segment("Nth only")];
        _directions = [Segment("the reply — consumer rejects"), Segment("the request — board rejects")];
        _modes[0].Checked = true;
        _directions[0].Checked = true;
        _channel.Items.AddRange(["Red", "Green", "Blue"]);
        _channel.SelectedIndex = 0;

        BuildCategories();
        BuildFaultList();
        BuildRows();
        BuildArmArea();

        var scroller = _scroller;
        scroller.BackColor = BackColor;
        StudioTheme.DarkScrollbars(scroller);
        _content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var control in new Control[] { _stepOne, _categoryBar, _faults, _description, _stepTwo, _basic, _more, _advanced })
        {
            control.Dock = DockStyle.Fill;
            _content.Controls.Add(control);
        }
        scroller.Controls.Add(_content);
        scroller.Resize += (_, _) => FitList();
        Controls.Add(scroller);

        _context.SelectionChanged += BoardChanged;
        _context.Tick += RefreshNotice;
        BoardChanged();
    }

    /// <summary>
    /// The compact view keeps the everyday flow only: fault, target, when, arm. Descriptions and
    /// advanced options come back in the full view.
    /// </summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Compact
    {
        get => _compact;
        set
        {
            _compact = value;
            _categoryBar.Visible = _description.Visible = !value;

            // The category bar is hidden here, so a filter chosen earlier would hide faults silently.
            if (value && _category != "All") ((RadioButton)_categoryBar.Controls[0]).Checked = true;
            _stepOne.Visible = _stepTwo.Visible = !value;
            UpdateRows();
        }
    }

    // ------------------------------------------------------------------ building

    private static TableLayoutPanel Grid()
    {
        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 2, 0, 2) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return grid;
    }

    private static RadioButton Segment(string text)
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
            Margin = new Padding(0, 0, 4, 4),
            Padding = new Padding(6, 2, 6, 2),
            TextAlign = ContentAlignment.MiddleCenter,
            Cursor = Cursors.Hand,
            UseMnemonic = false,
        };
        radio.FlatAppearance.BorderColor = PcbPalette.Divider;
        radio.FlatAppearance.CheckedBackColor = PcbPalette.AccentDim;
        return radio;
    }

    private void BuildCategories()
    {
        foreach (string category in Categories)
        {
            var button = Segment(category == "All" ? "All faults" : category);
            button.Tag = category;
            button.Checked = category == "All";
            button.CheckedChanged += (_, _) =>
            {
                if (!button.Checked) return;
                _category = (string)button.Tag!;
                FillFaults();
            };
            _categoryBar.Controls.Add(button);
        }
    }

    private void BuildFaultList()
    {
        _faults.DrawMode = DrawMode.OwnerDrawFixed;
        _faults.ItemHeight = (int)Math.Ceiling(StudioTheme.BodyBold.GetHeight() + StudioTheme.Small.GetHeight()) + LogicalToDeviceUnits(10);
        _faults.IntegralHeight = false;
        _faults.Height = _faults.ItemHeight * 7 + 4;
        _faults.BorderStyle = BorderStyle.FixedSingle;
        _faults.BackColor = PcbPalette.Surface;
        _faults.ForeColor = PcbPalette.Text;
        _faults.Margin = new Padding(0, 0, 0, 6);
        StudioTheme.DarkScrollbars(_faults);

        _faults.DrawItem += (_, e) =>
        {
            if (e.Index < 0 || e.Index >= _faults.Items.Count) return;
            var info = (FaultInfo)_faults.Items[e.Index];
            bool selected = (e.State & DrawItemState.Selected) != 0;
            using (var fill = new SolidBrush(selected ? PcbPalette.AccentDim : PcbPalette.Surface))
                e.Graphics.FillRectangle(fill, e.Bounds);

            int pad = LogicalToDeviceUnits(8);
            var name = new Rectangle(e.Bounds.Left + pad, e.Bounds.Top + LogicalToDeviceUnits(4), e.Bounds.Width - pad * 2, (int)StudioTheme.BodyBold.GetHeight() + 2);
            TextRenderer.DrawText(e.Graphics, StudioTheme.Name(info.Kind), StudioTheme.BodyBold, name, selected ? Color.White : PcbPalette.Text,
                TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            string tag = info.Category.ToString().ToLowerInvariant();
            var tagSize = TextRenderer.MeasureText(tag, StudioTheme.Small);
            TextRenderer.DrawText(e.Graphics, tag, StudioTheme.Small, new Point(name.Right - tagSize.Width, name.Top + 1), StudioTheme.Muted);

            var summary = new Rectangle(name.Left, name.Bottom, name.Width, (int)StudioTheme.Small.GetHeight() + 2);
            TextRenderer.DrawText(e.Graphics, info.Summary, StudioTheme.Small, summary, selected ? PcbPalette.Text : StudioTheme.Muted,
                TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        };
        _faults.SelectedIndexChanged += (_, _) => FaultChanged();
        _faults.FormattingEnabled = true;
        _faults.Format += (_, e) => e.Value = e.ListItem is FaultInfo item ? StudioTheme.Name(item.Kind) : e.Value;
        (_faults.Name, _faults.AccessibleName) = ("faultList", "Faults");

        _description.AutoSize = true;
        _description.Font = StudioTheme.Small;
        _description.ForeColor = StudioTheme.Muted;
        _description.Margin = new Padding(0, 0, 0, 4);
        _description.UseMnemonic = false;
        _content.Resize += (_, _) => _description.MaximumSize = new Size(Math.Max(100, _content.Width - 8), 0);
    }

    private void BuildRows()
    {
        _when = Flow(_modes.Cast<Control>().Append(_count).ToArray());
        _direction = Flow(_directions);
        _count.Width = LogicalToDeviceUnits(64);
        _count.Margin = new Padding(4, 0, 0, 4);
        foreach (var mode in _modes) mode.CheckedChanged += (_, _) => UpdateRows();

        Add(_basic, "Target", _target, null);
        Add(_basic, "When", _when, null);
        Add(_basic, "Corrupt", _direction, null);
        Add(_basic, "Delay", _delay, "ms");
        Add(_basic, "Bytes", _bytes, "");
        Add(_basic, "Chance", _percent, "%");
        Add(_basic, "Blink period", _period, "ms");
        Add(_basic, "Goes dark after", _cutoff, "ms");
        Add(_basic, "Dead channel", _channel, null);
        Add(_basic, "Colour", _color, "#RRGGBBAA");

        Add(_advanced, "Only for command", _command, "empty: any command");
        Add(_advanced, "Only chunks with", _pattern, "empty: any chunk");
        Add(_advanced, "Seed", _seed, "same seed, same result");
        Add(_advanced, "Fault lasts", _effect, "ms · 0 = until restored");

        _more.Text = "▸ More options";
        _more.LinkColor = _more.ActiveLinkColor = _more.VisitedLinkColor = PcbPalette.Accent;
        _more.Font = StudioTheme.Small;
        _more.AutoSize = true;
        _more.Margin = new Padding(0, 4, 0, 4);
        _more.LinkClicked += (_, _) =>
        {
            _showMore = !_showMore;
            UpdateRows();
        };

        _target.SelectedIndexChanged += (_, _) => UpdateArmText();
        _command.TextChanged += (_, _) => UpdateArmText();
        foreach (var mode in _modes) mode.CheckedChanged += (_, _) => UpdateArmText();
        _count.ValueChanged += (_, _) => UpdateArmText();
        foreach (var direction in _directions) direction.CheckedChanged += (_, _) => UpdateArmText();
    }

    private static FlowLayoutPanel Flow(Control[] controls)
    {
        var flow = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = new Padding(0, 2, 0, 2), Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right };
        flow.Controls.AddRange(controls);
        return flow;
    }

    private void Add(TableLayoutPanel grid, string caption, Control input, string? hint)
    {
        var label = StudioTheme.Label(caption, StudioTheme.Small, StudioTheme.Muted);
        label.Anchor = AnchorStyles.Left | AnchorStyles.Top;
        label.Margin = new Padding(0, 8, 12, 0);

        Control cell = input;
        Label? hintLabel = null;
        if (hint is not null)
        {
            hintLabel = StudioTheme.Label(hint, StudioTheme.Small, StudioTheme.Muted);
            hintLabel.Margin = new Padding(6, 6, 0, 0);
            input.Margin = new Padding(0, 2, 0, 2);
            cell = Flow([input, hintLabel]);

        }
        else if (input is ComboBox or TextBox)
        {
            input.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            input.Margin = new Padding(0, 2, 0, 2);
        }

        if (input is TextBox or ComboBox && hint is not null) input.Width = LogicalToDeviceUnits(150);

        grid.Controls.Add(label);
        grid.Controls.Add(cell);
        _rows[input] = new Row(label, cell, hintLabel);
    }

    private void BuildArmArea()
    {
        var area = new Panel { Dock = DockStyle.Bottom, AutoSize = true, BackColor = BackColor, Padding = new Padding(0, 8, 0, 0) };

        _noticeText.Location = new Point(LogicalToDeviceUnits(10), LogicalToDeviceUnits(9));
        _enable.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _enable.Click += (_, _) =>
        {
            if (_context.Faults is { } faults)
            {
                faults.Enabled = true;
                _context.Status($"Fault injection is on for {_context.Host.Device.Id}.");
            }
            RefreshNotice();
        };
        _notice.Controls.Add(_noticeText);
        _notice.Controls.Add(_enable);
        _notice.Resize += (_, _) => _enable.Location = new Point(_notice.Width - _enable.Width - LogicalToDeviceUnits(8), LogicalToDeviceUnits(5));

        _result.Height = LogicalToDeviceUnits(36);
        _result.Padding = new Padding(0, 4, 0, 0);

        _arm.Dock = DockStyle.Top;
        _arm.AutoSize = false;
        _arm.Height = LogicalToDeviceUnits(42);
        _arm.Font = new Font("Segoe UI", 10.5f, FontStyle.Bold);
        _arm.Click += (_, _) => Arm();
        (_arm.Name, _target.Name, _target.AccessibleName, _enable.Name) = ("arm", "target", "Target", "enableInjection");

        area.Controls.Add(_result);
        area.Controls.Add(_arm);
        area.Controls.Add(_notice);
        Controls.Add(area);
    }

    // ------------------------------------------------------------------ behaviour

    private void BoardChanged()
    {
        _command.Items.Clear();
        _command.Items.AddRange(_context.Profile == FaultBoards.Binary
            ? ["LED_SET", "LED_CLEAR", "CLEAR_ALL", "SET_ALL", "SET_MASK", "SET_BATCH", "PING", "GET_STATE", "GET_INFO"]
            : ["LIGHT", "LCD SHOW", "LCD TEXT", "LCD CLR", "SYS PING", "SYS ID", "SYS STAT", "SYS RESET", "LCD SAVE", "LCD LOAD", "PANEL"]);
        FillFaults();
        RefreshNotice();
        _result.Text = "";
    }

    private void FillFaults()
    {
        var previous = (_faults.SelectedItem as FaultInfo)?.Kind;
        _faults.BeginUpdate();
        _faults.Items.Clear();
        foreach (var info in FaultCatalog.For(_context.Profile).Where(info => _category == "All" || info.Category.ToString() == _category))
            _faults.Items.Add(info);
        _faults.EndUpdate();

        int keep = _faults.Items.Cast<FaultInfo>().ToList().FindIndex(info => info.Kind == previous);
        if (_faults.Items.Count > 0) _faults.SelectedIndex = Math.Max(0, keep);
        else FaultChanged();
    }

    private FaultInfo? Selected => _faults.SelectedItem as FaultInfo;

    private void FaultChanged()
    {
        if (Selected is not { } info)
        {
            _description.Text = "";
            UpdateRows();
            return;
        }

        _description.Text = $"{info.Summary}  Strikes {StudioTheme.Stage(info.Stage)}.";

        _target.BeginUpdate();
        _target.Items.Clear();
        if (info.Targets.HasFlag(FaultTargets.Led))
            for (int i = 0; i < _context.LedCount; i++) _target.Items.Add(new Choice(FaultTarget.Led(i)));
        if (info.Targets.HasFlag(FaultTargets.AllLeds)) _target.Items.Add(new Choice(FaultTarget.AllLeds));
        if (info.Targets.HasFlag(FaultTargets.Lcd)) _target.Items.Add(new Choice(FaultTarget.Lcd));
        if (info.Targets.HasFlag(FaultTargets.Board)) _target.Items.Add(new Choice(FaultTarget.Board));
        if (info.Targets.HasFlag(FaultTargets.Any)) _target.Items.Add(new Choice(FaultTarget.Any));
        _target.EndUpdate();
        _target.SelectedIndex = 0;

        // Catalogue defaults, so an untouched form arms what a scenario file with no parameters would.
        _delay.Value = info.Kind switch
        {
            FaultKind.FragmentedTransmission => FaultCatalog.Defaults.FragmentGapMs,
            FaultKind.ConcatenatedFrames => FaultCatalog.Defaults.ConcatenateFlushMs,
            _ => FaultCatalog.Defaults.DelayMs,
        };
        (_rows[_bytes].Caption.Text, _rows[_bytes].Hint!.Text, _bytes.Value) = info.Kind switch
        {
            FaultKind.PartialTransmission => ("Bytes kept", "0 = half the reply", 0),
            FaultKind.TruncatedResponse => ("Characters kept", "0 = half the reply", 0),
            FaultKind.FragmentedTransmission => ("Piece size", "bytes", FaultCatalog.Defaults.FragmentBytes),
            FaultKind.NoiseInjection => ("Noise", "bytes", FaultCatalog.Defaults.NoiseBytes),
            FaultKind.TrailingGarbage => ("Garbage", "bytes", FaultCatalog.Defaults.GarbageBytes),
            FaultKind.TruncatedFrame => ("Bytes cut", "from the payload", FaultCatalog.Defaults.TruncatedFrameBytes),
            FaultKind.PartialExecution => ("LEDs reached", "the rest keep their state", FaultCatalog.Defaults.PartialExecutionLeds),
            _ => ("Bytes", "", 0),
        };
        (_rows[_percent].Caption.Text, _percent.Value) = info.Kind switch
        {
            FaultKind.IntermittentConnection => ("Chance of loss", FaultCatalog.Defaults.IntermittentPercent),
            FaultKind.BrightnessMismatch => ("Brightness", FaultCatalog.Defaults.BrightnessPercent),
            _ => ("Characters hit", FaultCatalog.Defaults.CorruptionPercent),
        };
        _color.Text = info.Kind == FaultKind.LedStuckOn ? $"#{FaultCatalog.Defaults.StuckOnColor:X8}" : "";
        _color.PlaceholderText = info.Kind == FaultKind.IncorrectColor ? "empty: rotate R→G→B" : "#RRGGBBAA";
        _rows[_color].Hint!.Text = info.Kind == FaultKind.IncorrectColor ? "shown instead" : "stuck colour";
        _command.Text = "";
        _pattern.Text = "";
        _pattern.PlaceholderText = _context.Profile == FaultBoards.Binary ? "hex, e.g. 01 07" : "text, e.g. LIGHT[7]";
        _seed.Value = 0;
        _effect.Value = 0;
        _directions[0].Checked = true;

        // A new fault starts as a one-off; "every time" is a deliberate choice, never a leftover.
        _modes[0].Checked = true;

        UpdateRows();
        UpdateArmText();
    }

    private void UpdateRows()
    {
        var info = Selected;
        var p = info?.Parameters ?? FaultParameters.None;
        bool rx = info?.Stage == FaultStage.RxTransport;
        bool countMode = _modes[2].Checked || _modes[3].Checked;

        Show(_target, info is not null && _target.Items.Count > 1);
        Show(_when, info is not null);
        _count.Visible = countMode;
        Show(_direction, p.HasFlag(FaultParameters.Direction));
        Show(_delay, p.HasFlag(FaultParameters.DelayMs));
        Show(_bytes, p.HasFlag(FaultParameters.Bytes));
        Show(_percent, p.HasFlag(FaultParameters.Percent));
        Show(_period, p.HasFlag(FaultParameters.PeriodMs));
        Show(_cutoff, p.HasFlag(FaultParameters.CutoffMs));
        Show(_channel, p.HasFlag(FaultParameters.Channel));
        Show(_color, p.HasFlag(FaultParameters.Color));

        // Before decoding only bytes are known, so RX faults filter on a pattern, never a command.
        bool more = !_compact && _showMore;
        Show(_command, more && info is not null && !rx);
        Show(_pattern, more && p.HasFlag(FaultParameters.Pattern));
        Show(_seed, more && p.HasFlag(FaultParameters.Seed));
        Show(_effect, more && p.HasFlag(FaultParameters.EffectDuration));

        bool anyMore = info is not null && (!rx || p.HasFlag(FaultParameters.Pattern) || p.HasFlag(FaultParameters.Seed) || p.HasFlag(FaultParameters.EffectDuration));
        _more.Visible = !_compact && anyMore;
        _more.Text = _showMore ? "▾ Fewer options" : "▸ More options" + (rx ? " (byte pattern, seed, duration)" : " (command filter, seed, duration)");
        _advanced.Visible = more;
        FitList();
    }

    /// <summary>
    /// Gives the fault list whatever height the options leave free, between 3 and 9 rows, so the
    /// options of the selected fault are visible without scrolling at any reasonable size.
    /// </summary>
    private void FitList()
    {
        if (_scroller.ClientSize.Height <= 0) return;
        int others = _content.GetPreferredSize(new Size(_scroller.ClientSize.Width, 0)).Height - _faults.Height;
        int free = _scroller.ClientSize.Height - others - LogicalToDeviceUnits(4);
        int rows = Math.Clamp(free / _faults.ItemHeight, 3, _compact ? 5 : 9);
        int height = rows * _faults.ItemHeight + 4;
        if (_faults.Height != height) _faults.Height = height;

        // Keep the chosen fault in sight when the list shrinks.
        int selected = _faults.SelectedIndex;
        if (selected >= 0 && (selected < _faults.TopIndex || selected >= _faults.TopIndex + rows))
            _faults.TopIndex = Math.Max(0, selected - rows / 2);
    }

    private void Show(Control input, bool visible)
    {
        var row = _rows[input];
        row.Caption.Visible = visible;
        row.Input.Visible = visible;
    }

    private TriggerMode Mode => _modes[1].Checked ? TriggerMode.Persistent
        : _modes[2].Checked ? TriggerMode.CountBased
        : _modes[3].Checked ? TriggerMode.NthOccurrence
        : TriggerMode.OneShot;

    private FaultTarget Target => (_target.SelectedItem as Choice)?.Target ?? FaultTarget.Any;

    private void UpdateArmText()
    {
        if (Selected is not { } info)
        {
            _arm.Text = "Arm";
            return;
        }
        string target = Target.Kind == FaultTargetKind.Any ? "" : $" on {StudioTheme.Target(Target)}";
        string command = string.IsNullOrWhiteSpace(_command.Text) ? "" : $" ({_command.Text.Trim()})";
        string where = info.Parameters.HasFlag(FaultParameters.Direction) && _directions[1].Checked ? " on the request" : "";
        _arm.Text = $"Arm  ·  {StudioTheme.Name(info.Kind)}{where}{target}, {StudioTheme.When(Mode, (int)_count.Value)}{command}";
    }

    private void RefreshNotice()
    {
        var faults = _context.Faults;
        string text = faults is null
            ? "Fault injection exists on PCB-A simplified and PCB-B only. Tick Simplified mode on the PCB-A card (board off)."
            : faults.Enabled ? "" : $"Fault injection is off for {_context.Host.Device.Id}.";

        bool show = text.Length > 0;
        _enable.Visible = faults is not null && !faults.Enabled;
        if (_noticeText.Text != text) _noticeText.Text = text;
        _noticeText.MaximumSize = new Size(Math.Max(120, _notice.Width - (_enable.Visible ? _enable.Width + 28 : 20)), 0);
        int height = show ? Math.Max(_noticeText.PreferredHeight + LogicalToDeviceUnits(18), LogicalToDeviceUnits(40)) : 0;
        if (_notice.Height != height) _notice.Height = height;
        _arm.Enabled = faults is { Enabled: true } && Selected is not null;
    }

    private void Arm()
    {
        if (_context.Faults is not { } faults || Selected is not { } info) return;

        try
        {
            var spec = BuildSpec(info);
            var rule = faults.Arm(spec);
            string what = spec.Command is { } command ? $"the next {command}" : info.Stage == FaultStage.RxTransport ? "the next incoming bytes" : "the next matching request";
            string target = spec.Target.Kind is FaultTargetKind.Any or FaultTargetKind.Board ? "" : $" that drives {StudioTheme.Target(spec.Target)}";
            SetResult($"Armed — waiting for {what}{target}.", StudioTheme.Waiting);
            _context.Status($"Armed {StudioTheme.Name(info.Kind)} on {_context.Host.Device.Id} ({rule.Id.Split('/')[^1]}): {StudioTheme.When(spec.Mode, spec.Count)}.");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
        {
            SetResult(ex.Message, StudioTheme.Failure);
        }
    }

    private void SetResult(string text, Color colour)
    {
        _result.Text = text;
        _result.ForeColor = colour;
    }

    private FaultRuleSpec BuildSpec(FaultInfo info)
    {
        var p = info.Parameters;
        var mode = Mode;
        int? Value(NumericUpDown input, FaultParameters flag, bool zeroIsDefault = false) =>
            !p.HasFlag(flag) || (zeroIsDefault && input.Value == 0) ? null : (int)input.Value;

        return FaultCatalog.CreateSpec(info.Kind, Target, mode) with
        {
            Command = info.Stage == FaultStage.RxTransport || string.IsNullOrWhiteSpace(_command.Text) ? null : _command.Text.Trim(),
            Pattern = p.HasFlag(FaultParameters.Pattern) && !string.IsNullOrWhiteSpace(_pattern.Text) ? _pattern.Text : null,
            Count = mode is TriggerMode.CountBased or TriggerMode.NthOccurrence ? (int)_count.Value : 1,
            Direction = p.HasFlag(FaultParameters.Direction) && _directions[1].Checked ? FaultDirection.Inbound : FaultDirection.Outbound,
            DelayMs = Value(_delay, FaultParameters.DelayMs),
            Bytes = Value(_bytes, FaultParameters.Bytes, zeroIsDefault: true),
            Seed = p.HasFlag(FaultParameters.Seed) && _seed.Value != 0 ? (int)_seed.Value : null,
            Percent = Value(_percent, FaultParameters.Percent),
            PeriodMs = Value(_period, FaultParameters.PeriodMs),
            CutoffMs = Value(_cutoff, FaultParameters.CutoffMs),
            Channel = p.HasFlag(FaultParameters.Channel) ? (ColorChannel)_channel.SelectedIndex : null,
            Color = p.HasFlag(FaultParameters.Color) ? ParseColor(_color.Text) : null,
            EffectDurationMs = Value(_effect, FaultParameters.EffectDuration, zeroIsDefault: true),
        };
    }

    private static uint? ParseColor(string text)
    {
        string value = text.Trim();
        if (value.Length == 0) return null;
        if (value.StartsWith('#')) value = value[1..];
        else if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) value = value[2..];
        if (value.Length == 6) value += "FF";
        return value.Length == 8 && uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint colour)
            ? colour
            : throw new FormatException($"'{text}' is not a colour. Use #RRGGBBAA, e.g. #FF0000FF.");
    }

    private sealed record Choice(FaultTarget Target)
    {
        public override string ToString() => StudioTheme.Target(Target);
    }
}
