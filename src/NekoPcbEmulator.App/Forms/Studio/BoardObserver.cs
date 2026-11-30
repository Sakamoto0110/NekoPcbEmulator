using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using NekoPcbEmulator.App.Rendering;
using NekoPcbEmulator.Core;
using NekoPcbEmulator.Core.Devices;
using NekoPcbEmulator.Core.Devices.PcbA;
using NekoPcbEmulator.Core.Devices.PcbB;
using NekoPcbEmulator.Core.Faults;

namespace NekoPcbEmulator.App.Forms.Studio;

/// <summary>One LED as the protocol asked for it, as it really is, and the faults acting on it.</summary>
internal sealed record LedView(int Index, bool WantOn, Rgba Want, bool IsOn, Rgba Is, IReadOnlyList<HardwareEffect> Faults)
{
    public bool Differs => WantOn != IsOn || (WantOn && Want != Is);

    public bool Affected => Faults.Count > 0;

    public static string Describe(bool on, Rgba colour) => on ? $"ON {colour}" : "OFF";
}

/// <summary>
/// The observer's model of one board: requested against effective state, with the active
/// faults responsible. Emulator-privileged information; consumers never see it.
/// </summary>
internal sealed record BoardModel(
    PcbDevice Device,
    LedView[] Leds,
    int Columns,
    string[]? LcdRequested,
    string[]? LcdEffective,
    IReadOnlyList<HardwareEffect> LcdFaults,
    IReadOnlyList<HardwareEffect> BoardFaults)
{
    public bool LcdDiffers => LcdRequested is not null && LcdEffective is not null && !LcdRequested.SequenceEqual(LcdEffective);

    public static BoardModel Capture(PcbDevice device)
    {
        var effects = device.Faults?.Effects ?? [];
        var board = effects.Where(effect => effect.Kind is FaultKind.PowerLoss or FaultKind.DeviceOffline or FaultKind.ConnectionLost).ToList();
        var power = effects.Where(effect => effect.Kind == FaultKind.PowerLoss).ToList();

        IReadOnlyList<HardwareEffect> On(int index) =>
            [.. effects.Where(effect => effect.Target.CoversLed(index)), .. power];

        switch (device)
        {
            case PcbADevice a:
            {
                var snapshot = a.Snapshot();
                var leds = snapshot.Lights.Select((light, i) =>
                    new LedView(i, light.On, light.Color, snapshot.EffectiveLights[i].On, snapshot.EffectiveLights[i].Color, On(i))).ToArray();
                var lcd = a.Simplified ? effects.Where(effect => effect.Target.Kind == FaultTargetKind.Lcd).Concat(power).ToList() : [];
                return new BoardModel(device, leds, IndicatorPanel.Columns,
                    a.Simplified ? snapshot.LcdLines : null, a.Simplified ? snapshot.EffectiveLcdLines : null, lcd, board);
            }

            case PcbBDevice b:
            {
                var snapshot = b.Snapshot();
                var leds = snapshot.Cells.Select((cell, i) =>
                    new LedView(i, cell.On, cell.Color, snapshot.EffectiveCells[i].On, snapshot.EffectiveCells[i].Color, On(i))).ToArray();
                return new BoardModel(device, leds, LedGrid.Columns, null, null, [], board);
            }

            default:
                return new BoardModel(device, [], 1, null, null, [], board);
        }
    }

    public static string Causes(IReadOnlyList<HardwareEffect> faults) =>
        faults.Count == 0 ? "no active fault (state still settling, e.g. an on-time)" : string.Join(", ", faults.Select(effect => StudioTheme.Name(effect.Kind)).Distinct());
}

/// <summary>
/// Draws a board the way the PCB windows do, but as a diagnostic: each LED's ring is what the
/// protocol asked for and its lens what it really emits. LEDs with an active fault are marked
/// (dashed), LEDs whose state actually diverges are marked solid. Scales with its size.
/// </summary>
internal sealed class BoardObserverView : Control
{
    private readonly ToolTip _tip = new() { InitialDelay = 200, ReshowDelay = 100 };
    private BoardModel? _model;
    private readonly List<(RectangleF Bounds, LedView Led)> _hits = [];
    private RectangleF _lcdBounds;
    private string _tipText = "";

    public BoardObserverView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = PcbPalette.Surface;
        Dock = DockStyle.Fill;
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public BoardModel? Model
    {
        get => _model;
        set
        {
            _model = value;
            Invalidate();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        string text = "";
        foreach (var (bounds, led) in _hits)
        {
            if (!bounds.Contains(e.Location)) continue;
            text = $"LED {led.Index}\nasked:  {LedView.Describe(led.WantOn, led.Want)}\nshows:  {LedView.Describe(led.IsOn, led.Is)}" +
                   (led.Affected ? $"\nfault:  {BoardModel.Causes(led.Faults)}" : "");
        }
        if (text.Length == 0 && _lcdBounds.Contains(e.Location) && _model?.LcdFaults.Count > 0)
            text = $"LCD fault: {BoardModel.Causes(_model.LcdFaults)}";

        if (text == _tipText) return;
        _tipText = text;
        _tip.SetToolTip(this, text);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        _hits.Clear();
        _lcdBounds = RectangleF.Empty;

        if (_model is not { Leds.Length: > 0 } model)
        {
            TextRenderer.DrawText(g, "No board selected.", StudioTheme.Body, ClientRectangle, StudioTheme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }

        float margin = LogicalToDeviceUnits(16);
        float legend = LogicalToDeviceUnits(26);
        var area = new RectangleF(margin, margin, Width - margin * 2, Height - margin * 2 - legend);
        if (area.Height < LogicalToDeviceUnits(90) || area.Width < LogicalToDeviceUnits(120))
        {
            TextRenderer.DrawText(g, "Make the window larger to see the board.", StudioTheme.Small, ClientRectangle, StudioTheme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
            return;
        }

        // The LCD only gets drawn where it can be read; the LEDs always come first.
        bool wide = area.Width > area.Height * 1.25f;
        bool lcd = model.LcdRequested is not null &&
                   (wide ? area.Width >= LogicalToDeviceUnits(420) && area.Height >= LogicalToDeviceUnits(130) : area.Height >= LogicalToDeviceUnits(300));

        // The LCD goes beside the LEDs on a wide view and under them on a tall one.
        bool beside = lcd && wide;
        var ledArea = lcd ? (beside ? area with { Width = area.Width * 0.42f } : area with { Height = area.Height * 0.55f }) : area;
        var lcdArea = !lcd ? RectangleF.Empty
            : beside ? new RectangleF(ledArea.Right + margin, area.Top, area.Width - ledArea.Width - margin, area.Height)
            : new RectangleF(area.Left, ledArea.Bottom + margin * 0.5f, area.Width, area.Height - ledArea.Height - margin * 0.5f);

        DrawLeds(g, model, ledArea);
        if (lcd) DrawLcd(g, model, lcdArea);

        int divergent = model.Leds.Count(led => led.Differs);
        string text = "ring = what was asked   ·   lens = what it shows   ·   dashed = fault active   ·   solid = diverges";
        // Narrow views get the short form rather than a legend with its last key cut off.
        if (TextRenderer.MeasureText(text, StudioTheme.Small).Width > Width - margin * 2)
            text = "ring = asked · lens = shown · dashed = fault · solid = differs";
        TextRenderer.DrawText(g, text, StudioTheme.Small, new Rectangle((int)margin, Height - (int)legend, Width - (int)margin * 2, (int)legend),
            divergent > 0 ? StudioTheme.Active : StudioTheme.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    private void DrawLeds(Graphics g, BoardModel model, RectangleF area)
    {
        int columns = model.Columns;
        int rows = (model.Leds.Length + columns - 1) / columns;
        float pitch = Math.Min(area.Width / (columns + 0.6f), area.Height / (rows + 0.6f));
        pitch = Math.Clamp(pitch, LogicalToDeviceUnits(26), LogicalToDeviceUnits(92));
        float boardWidth = pitch * (columns + 0.6f), boardHeight = pitch * (rows + 0.6f);
        var board = new RectangleF(area.Left + (area.Width - boardWidth) / 2, area.Top + (area.Height - boardHeight) / 2, boardWidth, boardHeight);
        BoardPainter.DrawBoard(g, board);

        if (model.BoardFaults.Count > 0)
        {
            using var pen = new Pen(StudioTheme.Active, 2f) { DashStyle = DashStyle.Dash };
            using var path = BoardPainter.RoundedRect(RectangleF.Inflate(board, 4, 4), 12);
            g.DrawPath(pen, path);
            TextRenderer.DrawText(g, BoardModel.Causes(model.BoardFaults).ToUpperInvariant(), StudioTheme.Caption,
                Rectangle.Round(new RectangleF(board.Left, board.Top - LogicalToDeviceUnits(20), board.Width, LogicalToDeviceUnits(18))), StudioTheme.Active,
                TextFormatFlags.HorizontalCenter);
        }

        using var indexFont = new Font("Segoe UI", Math.Max(6.5f, pitch / LogicalToDeviceUnits(9)), FontStyle.Regular, GraphicsUnit.Point);
        foreach (var led in model.Leds)
        {
            var center = new PointF(board.Left + pitch * (0.8f + led.Index % columns), board.Top + pitch * (0.8f + led.Index / columns));
            float radius = pitch * 0.24f;

            // Lens first, then the ring over the package: what it shows, circled by what was asked.
            BoardPainter.DrawLed(g, center, radius, led.IsOn ? led.Is : Rgba.Off);
            var ring = led.WantOn ? Color.FromArgb(255, led.Want.R, led.Want.G, led.Want.B) : Color.FromArgb(110, PcbPalette.SilkDim);
            using (var pen = new Pen(ring, led.WantOn ? Math.Max(2.5f, pitch / 14) : 1.2f))
                g.DrawEllipse(pen, center.X - radius * 1.3f, center.Y - radius * 1.3f, radius * 2.6f, radius * 2.6f);

            var cell = new RectangleF(center.X - pitch * 0.46f, center.Y - pitch * 0.46f, pitch * 0.92f, pitch * 0.92f);
            if (led.Affected || led.Differs)
            {
                using var pen = new Pen(StudioTheme.Active, led.Differs ? 2.2f : 1.4f) { DashStyle = led.Differs ? DashStyle.Solid : DashStyle.Dash };
                using var path = BoardPainter.RoundedRect(cell, 6);
                g.DrawPath(pen, path);
            }

            TextRenderer.DrawText(g, led.Index.ToString(), indexFont, Point.Round(new PointF(cell.Left + 3, cell.Top + 1)),
                led.Affected || led.Differs ? StudioTheme.Active : PcbPalette.SilkDim, TextFormatFlags.NoPadding);
            _hits.Add((cell, led));
        }
    }

    private void DrawLcd(Graphics g, BoardModel model, RectangleF area)
    {
        _lcdBounds = area;
        string[] requested = model.LcdRequested!, effective = model.LcdEffective!;
        float half = (area.Height - LogicalToDeviceUnits(8)) / 2;
        Block(g, new RectangleF(area.Left, area.Top, area.Width, half), "LCD · AS SENT", requested, null, model.LcdFaults.Count > 0);
        Block(g, new RectangleF(area.Left, area.Top + half + LogicalToDeviceUnits(8), area.Width, half),
            model.LcdDiffers ? "LCD · ON THE GLASS — DIFFERS" : "LCD · ON THE GLASS", effective, requested, model.LcdFaults.Count > 0);
    }

    private void Block(Graphics g, RectangleF area, string title, string[] lines, string[]? compare, bool faulted)
    {
        int titleHeight = LogicalToDeviceUnits(18);
        bool differs = compare is not null && !lines.SequenceEqual(compare);
        TextRenderer.DrawText(g, title, StudioTheme.Caption, Point.Round(area.Location), differs ? StudioTheme.Active : StudioTheme.Muted);

        var glass = new RectangleF(area.Left, area.Top + titleHeight, area.Width, area.Height - titleHeight);
        using (var fill = new SolidBrush(Color.FromArgb(0x10, 0x14, 0x10)))
        using (var path = BoardPainter.RoundedRect(glass, 5))
        {
            g.FillPath(fill, path);
            if (faulted && compare is not null)
            {
                using var pen = new Pen(StudioTheme.Active, differs ? 2f : 1.2f) { DashStyle = differs ? DashStyle.Solid : DashStyle.Dash };
                g.DrawPath(pen, path);
            }
        }

        float lineHeight = Math.Max(10, (glass.Height - 8) / Math.Max(1, lines.Length));
        float size = Math.Clamp(lineHeight * 0.62f * 72 / DeviceDpi, 6.5f, 11f);
        using var font = new Font("Consolas", size, FontStyle.Regular, GraphicsUnit.Point);
        for (int row = 0; row < lines.Length; row++)
        {
            bool lineDiffers = compare is not null && row < compare.Length && lines[row] != compare[row];
            var colour = lineDiffers ? StudioTheme.Active : lines[row].Length == 0 ? PcbPalette.Divider : PcbPalette.Readout;
            TextRenderer.DrawText(g, lines[row].Length == 0 ? "·" : lines[row], font,
                Rectangle.Round(new RectangleF(glass.Left + 6, glass.Top + 4 + row * lineHeight, glass.Width - 12, lineHeight)), colour,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _tip.Dispose();
        base.Dispose(disposing);
    }
}
