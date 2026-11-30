using System.Drawing;
using System.Windows.Forms;
using NekoPcbEmulator.App.Rendering;
using NekoPcbEmulator.Core;
using NekoPcbEmulator.Core.Devices.PcbA;
using NekoPcbEmulator.Core.Devices.PcbB;
using NekoPcbEmulator.Core.Faults;

namespace NekoPcbEmulator.App.Forms;

/// <summary>
/// The launcher. Powering a board on opens its port and its window; closing that window powers
/// the board back off.
/// </summary>
public sealed class MainForm : Form
{
    private const int LogCapacity = 4000;

    private readonly LogSink _log = new(LogCapacity);
    private readonly PcbHost _hostA;
    private readonly PcbHost _hostB;
    private readonly PcbCard _cardA;
    private readonly PcbCard _cardB;
    private readonly Dictionary<PcbHost, PcbWindow> _windows = [];

    private readonly ListBox _logView = new();
    private readonly System.Windows.Forms.Timer _pump = new() { Interval = 100 };

    private readonly StartupOptions _startup;
    private readonly KeepOnTop _keepOnTop;

    public MainForm(StartupOptions? startup = null)
    {
        _keepOnTop = new KeepOnTop(this);
        _startup = startup ?? StartupOptions.Parse([]);

        _hostA = new PcbHost(new PcbADevice(_log, _startup.SimplifiedA), _startup.PortA, pipeName: "pcb-a")
        {
            Kind = _startup.Kind,
            ComPort = _startup.ComPortA,
        };
        _hostB = new PcbHost(new PcbBDevice(_log), _startup.PortB, pipeName: "pcb-b")
        {
            Kind = _startup.Kind,
            ComPort = _startup.ComPortB,
        };

        string[] boardPorts = [_startup.ComPortA, _startup.ComPortB];
        _cardA = new PcbCard(_hostA, "4x4 RGBA indicators with auto-off · character LCD 20x4 with 5 slots\n360x120 RGBA pixel panel (POINT / LINE / RECT)", boardPorts)
        {
            SimplifiedSummary = "4x4 RGBA indicators with auto-off · character LCD 27x8\nLCD SHOW<text> shows text directly · slot and panel commands are NO-OPs",
        };
        _cardB = new PcbCard(_hostB, "5x5 addressable matrix over a ribbon bus\nper-LED colour and on-time, CRC16 framing", boardPorts);

        Text = "NekoPcbEmulator";
        Icon = AppIcon.Create();
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = PcbPalette.Backdrop;
        ClientSize = new Size(1000, 740);
        MinimumSize = new Size(880, 620);
        StartPosition = FormStartPosition.CenterScreen;

        BuildLayout();

        _cardA.ToggleRequested += (_, _) => Toggle(_hostA, _cardA);
        _cardB.ToggleRequested += (_, _) => Toggle(_hostB, _cardB);

        _pump.Tick += OnPump;
        _pump.Start();

        ArmStartupFaults();
        _log.Write("host", LogLevel.Info, "ready — power a board to open its port");
    }

    private FaultStudioForm? _studio;

    /// <summary>
    /// <c>--faults</c>: arms a scenario file before any board is powered, so a scripted run
    /// meets the faults from its very first request. Problems go to the log and stderr.
    /// </summary>
    private void ArmStartupFaults()
    {
        if (_startup.FaultScenarioPath is not { } path) return;

        try
        {
            var scenario = FaultScenario.Load(path);
            foreach (var host in new[] { _hostA, _hostB })
            {
                if (!scenario.Boards.TryGetValue(host.Device.Id, out var specs) || specs.Count == 0) continue;

                if (host.Device.Faults is not { } faults)
                {
                    Report($"{host.Device.Id}: fault rules need the simplified build (--simplified); {specs.Count} rule(s) skipped");
                    continue;
                }

                var armed = scenario.ArmOn(faults);
                _log.Write("faults", LogLevel.Info, $"{host.Device.Id}: armed {armed.Count} rule(s) from {Path.GetFileName(path)}");
            }
        }
        catch (Exception ex)
        {
            Report($"fault scenario {path}: {ex.Message}");
        }

        void Report(string message)
        {
            _log.Write("faults", LogLevel.Error, message);
            Console.Error.WriteLine($"faults: {message}");
        }
    }

    /// <summary><c>--fault-events</c>: both boards' events, oldest first, as JSON Lines.</summary>
    private void ExportFaultEvents()
    {
        if (_startup.FaultEventsPath is not { } path) return;

        try
        {
            var events = new[] { _hostA, _hostB }
                .Select(host => host.Device.Faults)
                .OfType<FaultInjector>()
                .SelectMany(faults => faults.Events.All())
                .OrderBy(entry => entry.Timestamp)
                .ThenBy(entry => entry.Board, StringComparer.Ordinal)
                .ThenBy(entry => entry.Sequence);

            using var writer = new StreamWriter(path);
            FaultEventLog.Export(events, writer);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"faults: could not export events to {path}: {ex.Message}");
        }
    }

    private void ShowFaultStudio()
    {
        if (_studio is { IsDisposed: false })
        {
            _studio.Activate();
            return;
        }

        try
        {
            _studio = new FaultStudioForm(_hostA, _hostB);
            _studio.Show(this);
        }
        catch (Exception ex)
        {
            // The boards keep running without the Studio; say why it did not open.
            _studio?.Dispose();
            _studio = null;
            _log.Write("faults", LogLevel.Error, $"Fault Studio could not open: {ex.Message}");
            Console.Error.WriteLine($"Fault Studio could not open: {ex}");
        }
    }

    private void BuildLayout()
    {
        var footer = BuildFooter();

        var logPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(20, 0, 20, 0) };
        _logView.Dock = DockStyle.Fill;
        _logView.DrawMode = DrawMode.OwnerDrawFixed;
        _logView.ItemHeight = 18;
        _logView.IntegralHeight = false;
        _logView.BorderStyle = BorderStyle.FixedSingle;
        _logView.BackColor = PcbPalette.Surface;
        _logView.ForeColor = PcbPalette.Text;
        _logView.DrawItem += OnDrawLogItem;
        logPanel.Controls.Add(_logView);

        var logHeader = new Panel { Dock = DockStyle.Top, Height = 34, Padding = new Padding(20, 8, 20, 0) };
        logHeader.Controls.Add(new Label
        {
            Text = "TRAFFIC LOG",
            Dock = DockStyle.Left,
            Font = new Font("Segoe UI", 8f, FontStyle.Bold),
            ForeColor = PcbPalette.TextDim,
            AutoSize = true,
        });

        var cards = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 214,
            ColumnCount = 2,
            RowCount = 1,
            Padding = new Padding(20, 0, 20, 14),
        };
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        _cardA.Dock = DockStyle.Fill;
        _cardB.Dock = DockStyle.Fill;
        _cardA.Margin = new Padding(0, 0, 8, 0);
        _cardB.Margin = new Padding(8, 0, 0, 0);
        cards.Controls.Add(_cardA, 0, 0);
        cards.Controls.Add(_cardB, 1, 0);

        var header = new Panel { Dock = DockStyle.Top, Height = 78, Padding = new Padding(20, 18, 20, 0) };
        header.Controls.Add(new Label
        {
            Text = "NekoPcbEmulator",
            Font = new Font("Segoe UI", 17f, FontStyle.Bold),
            ForeColor = PcbPalette.Text,
            AutoSize = true,
            Location = new Point(20, 16),
        });
        header.Controls.Add(new Label
        {
            Text = "emulated boards with an RX/TX port for an external test suite",
            Font = new Font("Segoe UI", 9f),
            ForeColor = PcbPalette.TextDim,
            AutoSize = true,
            Location = new Point(22, 48),
        });

        // Docked children fill in reverse order of addition.
        Controls.Add(logPanel);
        Controls.Add(logHeader);
        Controls.Add(cards);
        Controls.Add(header);
        Controls.Add(footer);
    }

    private Panel BuildFooter()
    {
        var footer = new Panel { Dock = DockStyle.Bottom, Height = 56, Padding = new Padding(20, 10, 20, 12) };

        var clear = MakeFooterButton("Clear log", new Point(20, 14));
        clear.Click += (_, _) => _logView.Items.Clear();

        var reset = MakeFooterButton("Reset boards", new Point(140, 14));
        reset.Click += (_, _) =>
        {
            _hostA.Device.Reset();
            _hostB.Device.Reset();
            _log.Write("host", LogLevel.Info, "both boards reset");
        };

        var studio = MakeFooterButton("Fault Studio", new Point(260, 14));
        studio.Click += (_, _) => ShowFaultStudio();

        footer.Controls.Add(clear);
        footer.Controls.Add(reset);
        footer.Controls.Add(studio);
        var onTop = Studio.StudioTheme.Toggle("Keep on top");
        onTop.Font = new Font("Segoe UI", 8.5f);
        onTop.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        onTop.CheckedChanged += (_, _) => _keepOnTop.On = onTop.Checked;
        _keepOnTop.Changed += () => onTop.Checked = _keepOnTop.On;
        footer.Controls.Add(onTop);
        footer.Resize += (_, _) => onTop.Location = new Point(footer.ClientSize.Width - onTop.Width - 20, 20);

        footer.Controls.Add(new Label
        {
            Text = "F5 resets a board · Ctrl+T keeps a window on top",
            Font = new Font("Segoe UI", 8.5f),
            ForeColor = PcbPalette.TextDim,
            AutoSize = true,
            Location = new Point(396, 22),
        });
        return footer;
    }

    private static Button MakeFooterButton(string text, Point location)
    {
        var button = new Button
        {
            Text = text,
            Location = location,
            Size = new Size(110, 30),
            FlatStyle = FlatStyle.Flat,
            BackColor = PcbPalette.SurfaceRaised,
            ForeColor = PcbPalette.Text,
            Font = new Font("Segoe UI", 8.5f),
            Cursor = Cursors.Hand,
        };
        button.FlatAppearance.BorderColor = PcbPalette.Divider;
        return button;
    }

    private void Toggle(PcbHost host, PcbCard card)
    {
        if (host.IsPowered)
        {
            // Closing the window is the single power-off path; it tears the host down for us.
            if (_windows.TryGetValue(host, out var open)) open.Close();
            else host.PowerOff();

            card.RefreshState();
            return;
        }

        if (TryPowerOn(host, card) is not { } error) return;

        MessageBox.Show(
            this,
            $"Could not open the port for {host.Device.Id}.\n\n{error.Message}",
            "NekoPcbEmulator",
            MessageBoxButtons.OK,
            MessageBoxIcon.Warning);
    }

    /// <summary>
    /// Opens the port and the board window. Returns the reason when the port could not be
    /// opened, already logged, and leaves it to the caller whether anyone is there to be asked.
    /// </summary>
    private Exception? TryPowerOn(PcbHost host, PcbCard card)
    {
        card.ApplySettings();

        try
        {
            host.PowerOn();
        }
        catch (Exception ex)
        {
            _log.Write(host.Device.Id, LogLevel.Error, $"power on failed: {ex.Message}");
            card.RefreshState();
            return ex;
        }

        var window = CreateWindow(host);
        _windows[host] = window;

        window.FormClosed += (_, _) =>
        {
            // Closing the launcher raises this again for every window it owns, this one included
            // while it is still closing. Once is enough, and a second Close below would recurse.
            if (!_windows.Remove(host)) return;

            host.PowerOff();
            card.RefreshState();

            // With the launcher hidden there is nothing left to interact with once the last
            // board window is gone, so exit instead of leaving an invisible process behind.
            if (_startup.HideLauncher && _windows.Count == 0 && !IsDisposed) Close();
        };

        window.Show(this);
        card.RefreshState();
        return null;
    }

    private PcbWindow CreateWindow(PcbHost host)
    {
        var screen = Screen.FromControl(this).WorkingArea;

        // The client area takes the canvas's exact aspect, so the board opens with no
        // letterbox bars. The scales keep each board at roughly its established size.
        PcbCanvas canvas = host.Device switch
        {
            PcbADevice { Simplified: true } => new PcbASimplifiedCanvas(host),
            PcbADevice => new PcbACanvas(host),
            _ => new PcbBCanvas(host),
        };
        float scale = canvas switch
        {
            PcbASimplifiedCanvas => 0.9f,
            PcbACanvas => 0.885f,
            _ => 0.81f,
        };

        var window = new PcbWindow(host, canvas, canvas.FittedClientSize(scale, screen));

        // Cascade to the right of the launcher so nothing lands on top of it.
        int x = Math.Min(Right + 16 + _windows.Count * 32, screen.Right - window.Width - 16);
        int y = Math.Min(Top + _windows.Count * 32, screen.Bottom - window.Height - 16);
        window.Location = new Point(Math.Max(screen.Left, x), Math.Max(screen.Top, y));

        return window;
    }

    private void OnPump(object? sender, EventArgs e)
    {
        _cardA.RefreshState();
        _cardB.RefreshState();

        var entries = _log.Drain();
        if (entries.Count == 0) return;

        bool atBottom = _logView.TopIndex >= _logView.Items.Count - (_logView.ClientSize.Height / _logView.ItemHeight) - 1;

        _logView.BeginUpdate();
        foreach (var entry in entries) _logView.Items.Add(entry);

        int excess = _logView.Items.Count - LogCapacity;
        for (int i = 0; i < excess; i++) _logView.Items.RemoveAt(0);
        _logView.EndUpdate();

        if (atBottom && _logView.Items.Count > 0)
            _logView.TopIndex = _logView.Items.Count - 1;
    }

    private void OnDrawLogItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _logView.Items.Count) return;

        var entry = (LogEntry)_logView.Items[e.Index]!;
        var bounds = e.Bounds;

        using (var background = new SolidBrush(e.Index % 2 == 0 ? PcbPalette.Surface : PcbPalette.Backdrop))
            e.Graphics.FillRectangle(background, bounds);

        Color color = entry.Level switch
        {
            LogLevel.Rx => PcbPalette.Rx,
            LogLevel.Tx => PcbPalette.Tx,
            LogLevel.Warn => PcbPalette.Warn,
            LogLevel.Error => PcbPalette.Danger,
            _ => PcbPalette.TextDim,
        };

        var font = new Font("Consolas", 9f);
        const TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;

        TextRenderer.DrawText(e.Graphics, entry.Timestamp.ToString("HH:mm:ss.fff"), font,
            new Rectangle(bounds.X + 6, bounds.Y, 90, bounds.Height), PcbPalette.TextDim, flags);
        TextRenderer.DrawText(e.Graphics, entry.Source, font,
            new Rectangle(bounds.X + 100, bounds.Y, 56, bounds.Height), PcbPalette.Text, flags);
        TextRenderer.DrawText(e.Graphics, LevelTag(entry.Level), font,
            new Rectangle(bounds.X + 160, bounds.Y, 40, bounds.Height), color, flags);
        TextRenderer.DrawText(e.Graphics, entry.Message, font,
            new Rectangle(bounds.X + 202, bounds.Y, bounds.Width - 208, bounds.Height), color, flags);

        font.Dispose();
    }

    private static string LevelTag(LogLevel level) => level switch
    {
        LogLevel.Rx => "RX",
        LogLevel.Tx => "TX",
        LogLevel.Warn => "WARN",
        LogLevel.Error => "ERR",
        _ => "",
    };

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        DarkTitleBar.Apply(this);
    }

    protected override void WndProc(ref Message m)
    {
        if (_keepOnTop is null || !_keepOnTop.HandleMessage(ref m)) base.WndProc(ref m);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
        _keepOnTop.HandleKey(keyData) || base.ProcessCmdKey(ref msg, keyData);

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);

        // --power opens the requested ports and windows without anyone clicking, which is what
        // makes the emulator usable from a scripted test run. Nobody may be watching, so a board
        // that fails is reported without a dialog and never holds back the next one.
        bool allUp = true;
        if (_startup.PowerA) allUp &= PowerOnAtStartup(_hostA, _cardA);
        if (_startup.PowerB) allUp &= PowerOnAtStartup(_hostB, _cardB);

        // Without the launcher there is no way to see the failure or retry, and a supervisor
        // would wait for a port that never opens. Exiting tells it right away.
        if (_startup.HideLauncher && !allUp)
        {
            ExitAfterFailedStartup();
            return;
        }

        // --no-main drops the launcher once the boards are up. The board windows are separate
        // top-level forms and stay visible; the ports stay open. Guarded on a board actually
        // being powered so the process can never end up with no reachable window.
        if (_startup.HideLauncher && _windows.Count > 0)
        {
            ShowInTaskbar = false;
            Hide();
        }

        if (_startup.ShowFaultStudio) ShowFaultStudio();
    }

    private bool PowerOnAtStartup(PcbHost host, PcbCard card)
    {
        if (TryPowerOn(host, card) is not { } error) return true;

        // The traffic log lives in the launcher, so this is all a supervising process gets to
        // see. It goes nowhere when standard error is not redirected.
        Console.Error.WriteLine($"{host.Device.Id}: power on failed: {error.Message}");
        return false;
    }

    private void ExitAfterFailedStartup()
    {
        Environment.ExitCode = Program.PowerOnFailedExitCode;

        // Closes the boards that did come up along with the launcher.
        Close();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _pump.Stop();
        ExportFaultEvents();
        foreach (var window in _windows.Values.ToArray()) window.Close();
        _hostA.Dispose();
        _hostB.Dispose();
        base.OnFormClosed(e);
    }
}
