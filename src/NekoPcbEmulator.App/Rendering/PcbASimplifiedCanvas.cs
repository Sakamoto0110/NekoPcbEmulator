using System.Drawing;
using System.Drawing.Drawing2D;
using NekoPcbEmulator.App.Interaction;
using NekoPcbEmulator.Core;
using NekoPcbEmulator.Core.Devices.PcbA;

namespace NekoPcbEmulator.App.Rendering;

/// <summary>
/// The simplified PCB-A build: the 27x8 character LCD across the top with the UART header beside
/// it, and the 4x4 grid of RGBA indicators centred underneath, with the controller to its left.
/// No memory slots and no pixel panel.
/// </summary>
public sealed class PcbASimplifiedCanvas : PcbCanvas
{
    private static readonly RectangleF UartHeader = new(52, 150, 34, 150);

    // The glass keeps the same character pitch whatever the column count, so text stays the
    // same size on screen and the module just gets wider or narrower. The board follows it.
    private static readonly RectangleF LcdModule = new(170, 130, PcbADevice.SimplifiedLcdColumns * 19.75f + 60, 296);
    private static readonly RectangleF LcdGlass = RectangleF.Inflate(LcdModule, -30, -30);
    private static readonly RectangleF Board = new(24, 24, LcdModule.Right + 57 - 24, 762);

    // The status readout sits beside the title, flush with the LCD's right edge, so the modules
    // can start right under the title block.
    private static readonly RectangleF StatusPlate = new(330, 70, LcdModule.Right - 330, 28);

    private const float LedColumnPitch = 96f;
    private const float LedRowPitch = 76f;
    private const float LedRadius = 14f;

    /// <summary>The grid is centred under the LCD.</summary>
    private static readonly float LedOriginX = LcdModule.Left + LcdModule.Width / 2 - LedColumnPitch * 1.5f;
    private const float LedOriginY = 490f;

    /// <summary>The controller sits left of the grid, level with its middle rows.</summary>
    private static readonly RectangleF Mcu = new(130, LedOriginY + LedRowPitch * 1.5f - 65, 130, 130);

    /// <summary>Half the side of the silkscreen outline, which is also the clickable area.</summary>
    private const float LedOutline = 24f;

    /// <summary>Where the traces meet a package: just short of the solder pad.</summary>
    private const float LedPad = 22f;

    private static readonly PointF[] LedCenters =
    [
        .. Enumerable.Range(0, IndicatorPanel.Count).Select(index => new PointF(
            LedOriginX + index % IndicatorPanel.Columns * LedColumnPitch,
            LedOriginY + index / IndicatorPanel.Columns * LedRowPitch)),
    ];

    private static readonly string[] UartPins = ["VCC", "TX", "RX", "GND"];

    private readonly PcbADevice _device;
    private readonly LcdScreenRenderer _lcdRenderer = new(PcbADevice.SimplifiedLcdColumns, PcbADevice.SimplifiedLcdRows);
    private readonly Hotspot[] _hotspots;

    private PcbASnapshot _snapshot;
    private long _renderedVersion = -1;
    private int _renderedClients = -1;

    public PcbASimplifiedCanvas(PcbHost host) : base(host)
    {
        _device = (PcbADevice)host.Device;
        _snapshot = _device.Snapshot();

        _hotspots =
        [
            .. LedCenters.Select((center, index) => new Hotspot(
                $"LIGHT[{index}]",
                LedBounds(center),
                PcbACommands.Light(index))),

            new Hotspot($"LCD1 · character LCD {PcbADevice.SimplifiedLcdColumns}x{PcbADevice.SimplifiedLcdRows}", LcdModule, PcbACommands.Lcd(simplified: true), CornerRadius: 9f),
            new Hotspot("U1 · controller", Mcu, PcbACommands.System(), CornerRadius: 3f),
        ];
    }

    public override SizeF DesignSize => new(Board.Right + 24, Board.Bottom + 24);

    /// <summary>Just the board, plus enough to keep its edge stroke from being clipped.</summary>
    public override RectangleF DesignBounds => RectangleF.Inflate(Board, 3, 3);

    public override IReadOnlyList<Hotspot> Hotspots => _hotspots;

    /// <summary>Pulls fresh state and repaints only when something actually changed.</summary>
    public override void Sync()
    {
        long version = _device.StateVersion;
        int clients = Host.ClientCount;

        // Timeouts change the picture with no traffic at all, so animation forces a repaint.
        if (version == _renderedVersion && clients == _renderedClients && !_device.IsAnimating) return;

        _renderedVersion = version;
        _renderedClients = clients;
        _snapshot = _device.Snapshot();
        Invalidate();
    }

    private static RectangleF LedBounds(PointF center) =>
        new(center.X - LedOutline, center.Y - LedOutline, LedOutline * 2, LedOutline * 2);

    protected override void PaintStatic(Graphics g)
    {
        BoardPainter.DrawBoard(g, Board);
        DrawRouting(g);

        BoardPainter.DrawText(g, "PCB-A", BoardFonts.Title, PcbPalette.Silk, new RectangleF(112, 42, 400, 40));
        BoardPainter.DrawText(g, "RAW ASCII  ·  UART 8N1", BoardFonts.Subtitle, PcbPalette.SilkDim,
            new RectangleF(114, 82, 400, 22));
        BoardPainter.DrawSilkPlate(g, StatusPlate);

        // UART header on the left edge, the port the host attaches to.
        BoardPainter.DrawHeader(g, UartHeader, UartPins.Length, horizontal: false);
        for (int i = 0; i < UartPins.Length; i++)
        {
            float y = UartHeader.Top + UartHeader.Height * (i + 0.5f) / UartPins.Length - 8;
            BoardPainter.DrawText(g, UartPins[i], BoardFonts.Small, PcbPalette.SilkDim,
                new RectangleF(UartHeader.Right + 6, y, 46, 16));
        }
        BoardPainter.DrawText(g, "J1", BoardFonts.Label, PcbPalette.Silk,
            new RectangleF(UartHeader.Left, UartHeader.Top - 22, 40, 18));

        BoardPainter.DrawChip(g, Mcu, "EMU\nCORE", BoardFonts.Chip);
        BoardPainter.DrawText(g, "U1", BoardFonts.Small, PcbPalette.SilkDim,
            new RectangleF(Mcu.Left, Mcu.Bottom + 6, 60, 16));

        // Character LCD module.
        BoardPainter.DrawText(g, $"LCD1  ·  CHARACTER LCD {PcbADevice.SimplifiedLcdColumns}x{PcbADevice.SimplifiedLcdRows}", BoardFonts.Label,
            PcbPalette.SilkDim, new RectangleF(LcdModule.Left, LcdModule.Top - 24, 420, 18));
        DrawModuleFrame(g, LcdModule, LcdGlass);

        // Indicator LEDs.
        var first = LedBounds(LedCenters[0]);
        BoardPainter.DrawText(g, $"INDICATORS  ·  {IndicatorPanel.Columns}x{IndicatorPanel.Rows}", BoardFonts.Label,
            PcbPalette.SilkDim, new RectangleF(first.Left, first.Top - 24, 300, 18));
        for (int i = 0; i < LedCenters.Length; i++)
        {
            BoardPainter.DrawSilkOutline(g, LedBounds(LedCenters[i]));

            BoardPainter.DrawText(g, $"LIGHT[{i}]", BoardFonts.Label, PcbPalette.Silk,
                new RectangleF(LedCenters[i].X - 50, LedCenters[i].Y + LedOutline + 3, 100, 18),
                StringAlignment.Center);
        }
    }

    protected override void PaintDynamic(Graphics g)
    {
        string status =
            $"PORT {Host.Endpoint}   CLIENTS {Host.ClientCount}   " +
            $"CMD {_snapshot.Commands}   ERR {_snapshot.Errors}";
        BoardPainter.DrawText(g, status, BoardFonts.Mono,
            _snapshot.Errors > 0 ? PcbPalette.Warn : PcbPalette.Readout,
            RectangleF.Inflate(StatusPlate, -8, -5));

        for (int i = 0; i < LedCenters.Length && i < _snapshot.EffectiveLights.Length; i++)
        {
            var light = _snapshot.EffectiveLights[i];
            BoardPainter.DrawLed(g, LedCenters[i], LedRadius, light.Emitted);

            if (light.IsTimed)
                BoardPainter.DrawTimerRing(g, LedCenters[i], LedRadius + 5f, light.RemainingFraction,
                    BoardPainter.ToColor(light.Color));
        }

        _lcdRenderer.Draw(g, LcdGlass, _snapshot.EffectiveLcdLines);
    }

    /// <summary>Plastic module frame with a recessed window.</summary>
    private static void DrawModuleFrame(Graphics g, RectangleF outer, RectangleF glass)
    {
        using (var body = new LinearGradientBrush(outer, PcbPalette.PlasticLight, PcbPalette.Plastic, 62f))
        using (var path = BoardPainter.RoundedRect(outer, 9))
            g.FillPath(body, path);

        using (var pen = new Pen(Color.FromArgb(0x04, 0x05, 0x07), 2f))
        using (var path = BoardPainter.RoundedRect(outer, 9))
            g.DrawPath(pen, path);

        // Recess: dark inside, faint highlight on the lower right.
        using (var shadow = new Pen(Color.FromArgb(170, 0, 0, 0), 5f))
            g.DrawRectangle(shadow, glass.X - 2.5f, glass.Y - 2.5f, glass.Width + 5, glass.Height + 5);
        using (var lip = new Pen(Color.FromArgb(45, 255, 255, 255), 1.2f))
            g.DrawRectangle(lip, glass.X - 5, glass.Y - 5, glass.Width + 10, glass.Height + 10);

        foreach (var screw in new[]
                 {
                     new PointF(outer.Left + 13, outer.Top + 13),
                     new PointF(outer.Right - 13, outer.Top + 13),
                     new PointF(outer.Left + 13, outer.Bottom - 13),
                     new PointF(outer.Right - 13, outer.Bottom - 13),
                 })
        {
            using var head = new SolidBrush(PcbPalette.Metal);
            using var slot = new Pen(Color.FromArgb(0x30, 0x34, 0x38), 1.6f);
            g.FillEllipse(head, screw.X - 4.5f, screw.Y - 4.5f, 9, 9);
            g.DrawLine(slot, screw.X - 3, screw.Y, screw.X + 3, screw.Y);
        }
    }

    /// <summary>
    /// Copper routing. Every run connects two real components, which is what separates a
    /// board that looks designed from one that looks decorated.
    /// </summary>
    private static void DrawRouting(Graphics g)
    {
        // Power rail following the board outline, as wide as the plotter allows.
        var rail = RectangleF.Inflate(Board, -34, -34);
        BoardPainter.RouteBus(g, new PointF(rail.Left, rail.Top), new PointF(rail.Right, rail.Top), 2, 6, true, heavy: true);
        BoardPainter.RouteBus(g, new PointF(rail.Right, rail.Top), new PointF(rail.Right, rail.Bottom), 2, 6, false, heavy: true);
        BoardPainter.RouteBus(g, new PointF(rail.Left, rail.Top), new PointF(rail.Left, rail.Bottom), 2, 6, false, heavy: true);

        // UART header out past its pin labels, then down the gap beside the LCD into the controller.
        var uartCorner = new PointF(150, UartHeader.Top + UartHeader.Height / 2);
        BoardPainter.RouteBus(g, new PointF(UartHeader.Right, uartCorner.Y), uartCorner, 4, 8);
        BoardPainter.RouteBus(g, uartCorner, new PointF(uartCorner.X, Mcu.Top), 4, 8, horizontalFirst: false);

        // Controller straight up into the LCD.
        BoardPainter.RouteBus(g, new PointF(220, Mcu.Top), new PointF(220, LcdModule.Bottom), 6, 9, horizontalFirst: false);

        // Controller across to a drop beside the grid, then along each row.
        float dropX = LedOriginX - 42f;
        float RowY(int row) => LedCenters[row * IndicatorPanel.Columns].Y;
        float mcuY = Mcu.Top + Mcu.Height / 2;

        BoardPainter.RouteBus(g, new PointF(Mcu.Right, mcuY), new PointF(dropX, mcuY), 3, 8);
        BoardPainter.RouteBus(g, new PointF(dropX, RowY(0)), new PointF(dropX, RowY(IndicatorPanel.Rows - 1)), 3, 5, horizontalFirst: false);

        for (int row = 0; row < IndicatorPanel.Rows; row++)
        {
            int first = row * IndicatorPanel.Columns;
            BoardPainter.RouteBus(g,
                new PointF(dropX, RowY(row)), new PointF(LedCenters[first].X - LedPad, RowY(row)), 3, 6);

            for (int i = first; i < first + IndicatorPanel.Columns - 1; i++)
                BoardPainter.RouteBus(g,
                    new PointF(LedCenters[i].X + LedPad, LedCenters[i].Y),
                    new PointF(LedCenters[i + 1].X - LedPad, LedCenters[i + 1].Y), 3, 6);
        }

        BoardPainter.DrawVia(g, uartCorner);
        BoardPainter.DrawVia(g, new PointF(dropX, RowY(0)));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _lcdRenderer.Dispose();
        base.Dispose(disposing);
    }
}
