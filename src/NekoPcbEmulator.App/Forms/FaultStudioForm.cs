using System.Drawing;
using System.Windows.Forms;
using NekoPcbEmulator.App.Forms.Studio;
using NekoPcbEmulator.App.Rendering;
using NekoPcbEmulator.Core;
using NekoPcbEmulator.Core.Faults;

namespace NekoPcbEmulator.App.Forms;

/// <summary>
/// Fault Studio: arm faults, watch the hardware, read the traffic — one context per tab, under
/// a header that always shows both boards. A compact view keeps just arming, the board and the
/// fired-fault banner, for running beside the consumer and the board windows in a demo.
///
/// The window holds no fault logic: every action goes through the board's <c>FaultInjector</c>,
/// the same API a headless harness drives, with rules built from the same catalogue defaults.
/// </summary>
internal sealed class FaultStudioForm : Form
{
    private static readonly string[] Titles = ["Controller", "Observer", "Traffic"];

    private readonly StudioContext _context;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 120 };

    private readonly BoardSelector _boards;
    private readonly TabStrip _tabs = new(Titles);
    private readonly FaultBanner _banner;
    private readonly ControllerPage _controller;
    private readonly ObserverPage _observer;
    private readonly TrafficPage _traffic;
    private readonly Control[] _pages;
    private readonly Panel _content = new() { Dock = DockStyle.Fill };
    private readonly Panel _compactHost = new() { Dock = DockStyle.Fill, Visible = false };
    private readonly Panel _title = new() { Dock = DockStyle.Top };
    private readonly Panel _boardsHost = new() { Dock = DockStyle.Top };
    private readonly Button _compactToggle = StudioTheme.Button("Compact view");
    private readonly CheckBox _onTop = StudioTheme.Toggle("Keep on top");
    private readonly Label _status = new();
    private readonly KeepOnTop _keepOnTop;

    private bool _compact;
    private Rectangle _fullBounds;

    public FaultStudioForm(PcbHost hostA, PcbHost hostB)
    {
        SuspendLayout();
        _keepOnTop = new KeepOnTop(this);
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;

        _context = new StudioContext([hostA, hostB]);
        Name = "faultStudio";
        _boards = new BoardSelector(_context);
        _banner = new FaultBanner(_context);
        _controller = new ControllerPage(_context, new ArmPanel(_context));
        _observer = new ObserverPage(_context);
        _traffic = new TrafficPage(_context);
        _pages = [_controller, _observer, _traffic];
        (_boards.Name, _tabs.Name, _banner.Name, _compactToggle.Name) = ("boards", "tabs", "banner", "compactToggle");

        Text = "Fault Studio — NekoPcbEmulator";
        Icon = AppIcon.Create();
        BackColor = PcbPalette.Backdrop;
        ForeColor = PcbPalette.Text;
        Font = StudioTheme.Body;
        ClientSize = new Size(1240, 840);
        MinimumSize = new Size(900, 620);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;

        BuildHeader();

        foreach (var page in _pages) _content.Controls.Add(page);
        _compactHost.BackColor = PcbPalette.Backdrop;
        _compactHost.Padding = new Padding(12, 8, 12, 8);

        _status.Dock = DockStyle.Bottom;
        _status.Height = 28;
        _status.Padding = new Padding(16, 6, 16, 0);
        _status.ForeColor = StudioTheme.Muted;
        _status.Font = StudioTheme.Small;
        _status.UseMnemonic = false;
        _status.AutoEllipsis = true;
        _status.Text = "Ctrl+1/2/3 switch tabs · Ctrl+M compact view · fault injection stays off until switched on per board.";

        Controls.Add(_content);
        Controls.Add(_compactHost);
        Controls.Add(_status);
        Controls.Add(_banner);
        Controls.Add(_boardsHost);
        Controls.Add(_title);
        ResumeLayout(false);
        PerformLayout();

        _tabs.Selected += ShowTab;
        _context.StatusChanged += (text, error) =>
        {
            _status.Text = text;
            _status.ForeColor = error ? StudioTheme.Failure : PcbPalette.Text;
        };
        _context.InspectRequested += (_, _) =>
        {
            if (_compact) SetCompact(false);
            ShowTab(2);
        };
        _context.SelectionChanged += () => _boards.Repaint();
        _context.Tick += UpdateChrome;
        _timer.Tick += (_, _) => _context.Pump();

        // The selected board starts as the first one that can take faults.
        _context.Select(hostA.Device.Faults is null && hostB.Device.Faults is not null ? 1 : 0);
        ShowTab(0);
    }

    private void BuildHeader()
    {
        _title.Height = 54;
        _title.Padding = new Padding(16, 8, 16, 0);

        var name = StudioTheme.Label("Fault Studio", StudioTheme.Title);
        name.Location = new Point(16, 10);
        _tabs.Location = new Point(200, 12);

        var right = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, Padding = new Padding(0, 6, 0, 0) };
        _onTop.Visible = false;
        _onTop.CheckedChanged += (_, _) => _keepOnTop.On = _onTop.Checked;
        _keepOnTop.Changed += () => _onTop.Checked = _keepOnTop.On;
        _compactToggle.Click += (_, _) => SetCompact(!_compact);
        right.Controls.AddRange([_onTop, _compactToggle]);

        _title.Controls.Add(_tabs);
        _title.Controls.Add(name);
        _title.Controls.Add(right);

        _boardsHost.Padding = new Padding(16, 4, 16, 6);
        _boardsHost.Controls.Add(_boards);
        _boardsHost.Height = _boards.Height + 10;
        _boards.SizeChanged += (_, _) => _boardsHost.Height = _boards.Height + 10;
    }

    /// <summary>Selects a context. Pages refresh only while shown, so a hidden page costs nothing.</summary>
    private void ShowTab(int index)
    {
        _tabs.SelectedIndex = index;
        for (int i = 0; i < _pages.Length; i++) _pages[i].Visible = i == index;
        _tabs.Arrange();
        _context.Pump();
    }

    /// <summary>
    /// The compact view borrows the arm panel and the board view from their pages — one instance
    /// of each, moved, never a second copy — and gives them back on the way out.
    /// </summary>
    private void SetCompact(bool compact)
    {
        if (compact == _compact) return;
        _compact = compact;
        SuspendLayout();

        if (compact)
        {
            _fullBounds = Bounds;
            var armCard = new Card { Dock = DockStyle.Top, Height = LogicalToDeviceUnits(430), Padding = new Padding(1) };
            var boardCard = new Card { Dock = DockStyle.Fill, Padding = new Padding(1) };
            _controller.Arm.Compact = true;
            armCard.Controls.Add(_controller.Arm);
            boardCard.Controls.Add(_observer.View);

            _compactHost.Controls.Clear();
            _compactHost.Controls.Add(boardCard);
            _compactHost.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 8 });
            _compactHost.Controls.Add(armCard);

            _content.Visible = false;
            _compactHost.Visible = true;
            _tabs.Visible = false;
            _boards.Compact = true;
            _onTop.Visible = true;
            _compactToggle.Text = "Full view";
            MinimumSize = new Size(LogicalToDeviceUnits(440), LogicalToDeviceUnits(820));
            var area = Screen.FromControl(this).WorkingArea;
            int width = LogicalToDeviceUnits(500);
            Bounds = new Rectangle(Math.Max(area.Left, area.Right - width), area.Top, width, Math.Min(area.Height, LogicalToDeviceUnits(900)));
        }
        else
        {
            _controller.Arm.Compact = false;
            _controller.TakeBackArm();
            _observer.TakeBackView();
            _compactHost.Controls.Clear();
            _compactHost.Visible = false;
            _content.Visible = true;
            _tabs.Visible = true;
            _boards.Compact = false;
            _onTop.Checked = false;
            _onTop.Visible = false;
            _compactToggle.Text = "Compact view";
            MinimumSize = new Size(LogicalToDeviceUnits(900), LogicalToDeviceUnits(620));
            if (!_fullBounds.IsEmpty) Bounds = _fullBounds;
        }

        ResumeLayout(true);
        _context.Pump();
    }

    /// <summary>Keeps the header honest: board chips and the counts on each tab.</summary>
    private void UpdateChrome()
    {
        _boards.Repaint();

        var faults = _context.Faults;
        int waiting = faults?.ArmedCount ?? 0;
        int active = faults?.Effects.Count ?? 0;
        var model = _observer.View.Model;
        int diverging = (model?.Leds.Count(led => led.Differs) ?? 0) + (model?.LcdDiffers == true ? 1 : 0);
        int fired = _context.Events.Count(entry => entry.Kind == FaultEventKind.FaultApplied);

        _tabs.Badges[0] = active > 0 ? $"{active} active" : waiting > 0 ? $"{waiting} waiting" : "";
        _tabs.Badges[1] = diverging > 0 ? $"{diverging} differ" : "";
        _tabs.Badges[2] = fired > 0 ? $"⚡ {fired}" : "";
        _tabs.BadgeColours = [active > 0 ? StudioTheme.Active : StudioTheme.Waiting, StudioTheme.Active, StudioTheme.Active];
        _tabs.Arrange();
    }

    /// <summary>
    /// Window shortcuts. Handled here rather than in a key-down handler, so they work wherever
    /// the focus sits, including inside split panels and lists.
    /// </summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Control | Keys.D1 when !_compact:
            case Keys.Control | Keys.D2 when !_compact:
            case Keys.Control | Keys.D3 when !_compact:
                ShowTab((keyData & Keys.KeyCode) - Keys.D1);
                return true;

            case Keys.Control | Keys.M:
                SetCompact(!_compact);
                return true;

            case KeepOnTop.Shortcut:
                _keepOnTop.Toggle();
                return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void WndProc(ref Message m)
    {
        if (_keepOnTop is null || !_keepOnTop.HandleMessage(ref m)) base.WndProc(ref m);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        DarkTitleBar.Apply(this);
        _timer.Start();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Stop();
        _timer.Dispose();
        base.OnFormClosed(e);
    }
}
