using System.Drawing;
using System.Windows.Forms;
using NekoPcbEmulator.App.Rendering;
using NekoPcbEmulator.Core.Faults;

namespace NekoPcbEmulator.App.Forms.Studio;

/// <summary>
/// Appears when a fault fires, so the operator sees it at a glance while their attention is on
/// the consumer: what fired, on which board and request, with a way to inspect or undo it.
/// </summary>
internal sealed class FaultBanner : Panel
{
    private static readonly TimeSpan ShowFor = TimeSpan.FromSeconds(12);

    private readonly StudioContext _context;
    private readonly Label _title = StudioTheme.Label("", StudioTheme.BodyBold, StudioTheme.Active);
    private readonly Label _detail = StudioTheme.Label("", StudioTheme.Small, PcbPalette.Text);
    private readonly Button _inspect = StudioTheme.Button("Inspect");
    private readonly Button _restore = StudioTheme.Button("Restore all", StudioTheme.ButtonKind.Danger);
    private readonly Button _dismiss = StudioTheme.Button("✕", StudioTheme.ButtonKind.Ghost);
    private DateTime _shownAt;
    private FaultEvent? _event;
    private int _count;

    public FaultBanner(StudioContext context)
    {
        _context = context;
        Dock = DockStyle.Top;
        Height = LogicalToDeviceUnits(52);
        Padding = new Padding(LogicalToDeviceUnits(18), LogicalToDeviceUnits(6), LogicalToDeviceUnits(10), LogicalToDeviceUnits(6));
        BackColor = Color.FromArgb(0x2A, 0x24, 0x14);
        Visible = false;

        var text = new Panel { Dock = DockStyle.Fill, BackColor = BackColor };
        _title.Location = new Point(0, 2);
        // One line, ellipsised: the full story is a click away in Traffic.
        _detail.Location = new Point(0, LogicalToDeviceUnits(22));
        _detail.AutoSize = false;
        _detail.AutoEllipsis = true;
        _detail.Height = (int)StudioTheme.Small.GetHeight() + 4;
        text.Controls.Add(_title);
        text.Controls.Add(_detail);
        text.Resize += (_, _) => _detail.Width = Math.Max(10, text.Width - 4);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, BackColor = BackColor, Padding = new Padding(0, 4, 0, 0) };
        buttons.Controls.AddRange([_inspect, _restore, _dismiss]);

        _inspect.Click += (_, _) =>
        {
            if (_event is not null) _context.Inspect(_event.Board, _event.Operation);
        };
        _restore.Click += (_, _) =>
        {
            int restored = _context.Injectors.Sum(faults => faults.Restore());
            _context.Status(restored == 0 ? "Nothing to restore: no fault is active on the hardware." : $"Restored {restored} active fault(s). The hardware is healthy again.");
            Visible = false;
        };
        _dismiss.Click += (_, _) => Visible = false;

        Controls.Add(text);
        Controls.Add(buttons);
        context.FaultFired += Show;
        context.Tick += () =>
        {
            if (Visible && DateTime.Now - _shownAt > ShowFor) Visible = false;
            _restore.Visible = _context.Injectors.Any(faults => faults.Effects.Count > 0);
        };
    }

    private void Show(FaultEvent fired)
    {
        bool same = _event is not null && Visible && _event.RuleId == fired.RuleId && DateTime.Now - _shownAt < TimeSpan.FromSeconds(2);
        _count = same ? _count + 1 : 1;
        _event = fired;
        _shownAt = DateTime.Now;

        string fault = fired.Fault is { } kind ? StudioTheme.Name(kind) : "Fault";
        _title.Text = $"⚡ {fault} fired on {fired.Board}" + (_count > 1 ? $"  ×{_count}" : "");
        string request = fired.Operation > 0 ? _context.DescribeOperation(fired.Board, fired.Operation).Split("  →")[0] : "";
        string what = StudioTheme.Plain(fired.Detail.Contains(": ") ? fired.Detail[(fired.Detail.IndexOf(": ", StringComparison.Ordinal) + 2)..] : fired.Detail);
        _detail.Text = (request.Length > 0 ? $"request #{fired.Operation} {request} — " : "") + what;
        _inspect.Visible = fired.Operation > 0;
        Visible = true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var bar = new SolidBrush(StudioTheme.Active);
        e.Graphics.FillRectangle(bar, 0, 0, LogicalToDeviceUnits(4), Height);
    }
}
