using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using NekoPcbEmulator.App.Rendering;
using NekoPcbEmulator.Core.Faults;

namespace NekoPcbEmulator.App.Forms.Studio;

/// <summary>
/// Look and wording of the Fault Studio. Colours carry meaning and nothing else: green is
/// a rule waiting to fire, amber a fault active on the hardware or one that just fired, red
/// something that failed. Everything else stays in the neutral greys of the launcher.
/// </summary>
internal static partial class StudioTheme
{
    public static readonly Font Body = new("Segoe UI", 9f);
    public static readonly Font BodyBold = new("Segoe UI", 9f, FontStyle.Bold);
    public static readonly Font Small = new("Segoe UI", 8.25f);
    public static readonly Font Caption = new("Segoe UI", 8f, FontStyle.Bold);
    public static readonly Font Heading = new("Segoe UI", 10.5f, FontStyle.Bold);
    public static readonly Font Title = new("Segoe UI", 15f, FontStyle.Bold);
    public static readonly Font Tab = new("Segoe UI", 10f, FontStyle.Bold);
    public static readonly Font Mono = new("Consolas", 9f);
    public static readonly Font MonoSmall = new("Consolas", 8.5f);

    /// <summary>A rule armed and waiting to fire.</summary>
    public static Color Waiting => PcbPalette.Accent;

    /// <summary>A fault active on the hardware, or one that just fired.</summary>
    public static Color Active => PcbPalette.Warn;

    public static Color Failure => PcbPalette.Danger;

    public static Color Muted => PcbPalette.TextDim;

    // ------------------------------------------------------------------ wording

    private static readonly Dictionary<string, string> Acronyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Led"] = "LED",
        ["Lcd"] = "LCD",
        ["Crc"] = "CRC",
    };

    /// <summary><c>LedStuckOff</c> → "LED stuck off".</summary>
    public static string Name(FaultKind kind)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (char c in kind.ToString())
        {
            if (char.IsUpper(c) && word.Length > 0)
            {
                words.Add(word.ToString());
                word.Clear();
            }
            word.Append(c);
        }
        words.Add(word.ToString());

        for (int i = 0; i < words.Count; i++)
        {
            if (Acronyms.TryGetValue(words[i], out string? acronym)) words[i] = acronym;
            else if (i > 0) words[i] = words[i].ToLowerInvariant();
        }
        return string.Join(' ', words);
    }

    /// <summary>Where in the request's path the fault strikes, in plain words.</summary>
    public static string Stage(FaultStage stage) => stage switch
    {
        FaultStage.RxTransport => "on arrival",
        FaultStage.Decoder => "while decoding",
        FaultStage.Dispatcher => "at dispatch",
        FaultStage.Execution => "in the hardware",
        FaultStage.Encoder => "in the reply",
        FaultStage.TxTransport => "on the way back",
        _ => stage.ToString(),
    };

    /// <summary>Short stage label for the timeline.</summary>
    public static string StageShort(FaultStage stage) => stage switch
    {
        FaultStage.RxTransport => "RX",
        FaultStage.Decoder => "decode",
        FaultStage.Dispatcher => "dispatch",
        FaultStage.Execution => "execute",
        FaultStage.Encoder => "reply",
        FaultStage.TxTransport => "TX",
        _ => stage.ToString(),
    };

    public static string Target(FaultTarget target) => target.Kind switch
    {
        FaultTargetKind.Led => $"LED {target.Index}",
        FaultTargetKind.AllLeds => "every LED",
        FaultTargetKind.Lcd => "LCD",
        FaultTargetKind.Board => "whole board",
        _ => "any request",
    };

    public static string When(TriggerMode mode, int count) => mode switch
    {
        TriggerMode.Persistent => "every time",
        TriggerMode.CountBased => $"next {count} times",
        TriggerMode.NthOccurrence => $"only the {Ordinal(count)} time",
        _ => "next time",
    };

    /// <summary>Injector wording made readable: <c>led:7</c> → "LED 7", <c>leds</c> → "every LED", <c>lcd</c> → "the LCD".</summary>
    public static string Plain(string detail) =>
        System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Replace(detail, @"\bled:(\d+)\b", "LED $1"),
            @"\b(leds|lcd|board)\b", match => match.Value switch
            {
                "leds" => "every LED",
                "lcd" => "the LCD",
                _ => "the whole board",
            });

    public static string Ordinal(int n) => (n % 100) is 11 or 12 or 13 ? $"{n}th" : (n % 10) switch
    {
        1 => $"{n}st",
        2 => $"{n}nd",
        3 => $"{n}rd",
        _ => $"{n}th",
    };

    /// <summary>A rule's state as an operator reads it.</summary>
    public static (string Text, Color Colour) Status(FaultRule rule) => rule.State switch
    {
        RuleState.Armed when rule.Spec.Mode == TriggerMode.CountBased => ($"waiting · {rule.Remaining} left", Waiting),
        RuleState.Armed when rule.Spec.Mode == TriggerMode.NthOccurrence => ($"waiting · seen {rule.Matches} of {rule.Spec.Count}", Waiting),
        RuleState.Armed => (rule.Applications > 0 ? "waiting · fired before" : "waiting", Waiting),
        RuleState.Completed => ("fired · done", Muted),
        RuleState.Cancelled => ("disarmed", Muted),
        _ => ("could not inject", Failure),
    };

    // ------------------------------------------------------------------ controls

    public static ComboBox Combo(bool editable = false)
    {
        var combo = new ComboBox
        {
            DropDownStyle = editable ? ComboBoxStyle.DropDown : ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Flat,
            BackColor = PcbPalette.Surface,
            ForeColor = PcbPalette.Text,
            Font = Body,
        };
        DarkScrollbars(combo, "DarkMode_CFD");
        return combo;
    }

    public static NumericUpDown Number(int min, int max, int value) => new()
    {
        Minimum = min,
        Maximum = max,
        Value = value,
        BorderStyle = BorderStyle.FixedSingle,
        BackColor = PcbPalette.Surface,
        ForeColor = PcbPalette.Text,
        Font = Mono,
        Width = 110,
    };

    public static TextBox Input() => new()
    {
        BorderStyle = BorderStyle.FixedSingle,
        BackColor = PcbPalette.Surface,
        ForeColor = PcbPalette.Text,
        Font = Mono,
    };

    public static Label Label(string text, Font? font = null, Color? colour = null) => new()
    {
        Text = text,
        AutoSize = true,
        Font = font ?? Body,
        ForeColor = colour ?? PcbPalette.Text,
        UseMnemonic = false,
    };

    /// <summary>Section heading: small caps-style caption, muted.</summary>
    public static Label SectionLabel(string text, Color? colour = null) => new()
    {
        Text = text,
        AutoSize = false,
        Height = 24,
        Dock = DockStyle.Top,
        Font = Caption,
        ForeColor = colour ?? Muted,
        Padding = new Padding(0, 6, 0, 0),
        UseMnemonic = false,
    };

    public enum ButtonKind
    {
        Primary,
        Secondary,
        Danger,
        Ghost,
    }

    public static Button Button(string text, ButtonKind kind = ButtonKind.Secondary)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(0, 30),
            Padding = new Padding(8, 0, 8, 0),
            FlatStyle = FlatStyle.Flat,
            Font = kind == ButtonKind.Primary ? BodyBold : Body,
            Cursor = Cursors.Hand,
            Margin = new Padding(0, 0, 6, 6),
            UseMnemonic = false,
        };
        (button.BackColor, button.ForeColor, button.FlatAppearance.BorderColor) = kind switch
        {
            ButtonKind.Primary => (PcbPalette.Accent, Color.White, PcbPalette.Accent),
            ButtonKind.Danger => (PcbPalette.SurfaceRaised, PcbPalette.Warn, PcbPalette.Divider),
            ButtonKind.Ghost => (PcbPalette.Backdrop, PcbPalette.Text, PcbPalette.Backdrop),
            _ => (PcbPalette.SurfaceRaised, PcbPalette.Text, PcbPalette.Divider),
        };
        button.FlatAppearance.MouseOverBackColor = ControlPaint.Light(button.BackColor, 0.15f);
        return button;
    }

    public static CheckBox Toggle(string text) => new()
    {
        Text = text,
        AutoSize = true,
        ForeColor = PcbPalette.Text,
        FlatStyle = FlatStyle.Flat,
        Font = Body,
        Margin = new Padding(0, 6, 12, 0),
        UseMnemonic = false,
    };

    /// <summary>
    /// A resizable split. Minimum panel sizes, and the first splitter position when given, are
    /// applied once the container has a real size: a fresh SplitContainer is only 150 px wide
    /// and rejects them before that. Both are in logical pixels and scale with DPI.
    /// </summary>
    public static SplitContainer Split(Orientation orientation, int panel1Min = 120, int panel2Min = 120, Func<int, int>? initial = null)
    {
        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = orientation,
            BackColor = PcbPalette.Divider,
            SplitterWidth = 5,
        };
        split.Panel1.BackColor = split.Panel2.BackColor = PcbPalette.Backdrop;

        void Apply(object? sender, EventArgs e)
        {
            int min1 = split.LogicalToDeviceUnits(panel1Min), min2 = split.LogicalToDeviceUnits(panel2Min);
            int extent = orientation == Orientation.Vertical ? split.Width : split.Height;
            if (extent < min1 + min2 + split.SplitterWidth) return;

            split.SizeChanged -= Apply;
            split.Panel1MinSize = min1;
            split.Panel2MinSize = min2;
            if (initial is not null)
                split.SplitterDistance = Math.Clamp(initial(extent), min1, extent - min2 - split.SplitterWidth);
        }

        split.SizeChanged += Apply;
        return split;
    }

    /// <summary>A details list drawn in the dark palette; rows take their item's ForeColor.</summary>
    public static ListView List()
    {
        var list = new ListView
        {
            View = View.Details,
            FullRowSelect = true,
            HideSelection = false,
            OwnerDraw = true,
            BorderStyle = BorderStyle.None,
            BackColor = PcbPalette.Surface,
            ForeColor = PcbPalette.Text,
            Font = Body,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            ShowItemToolTips = true,
            Dock = DockStyle.Fill,
        };

        list.DrawColumnHeader += (_, e) =>
        {
            using var fill = new SolidBrush(PcbPalette.SurfaceRaised);
            e.Graphics.FillRectangle(fill, e.Bounds);
            using var line = new Pen(PcbPalette.Divider);
            e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            TextRenderer.DrawText(e.Graphics, e.Header?.Text, Caption, Rectangle.Inflate(e.Bounds, -6, 0), Muted,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        };
        list.DrawItem += (_, e) => e.DrawDefault = false;
        list.DrawSubItem += (_, e) =>
        {
            if (e.Item is null || e.SubItem is null) return;
            var back = e.Item.Selected ? PcbPalette.AccentDim : e.Item.BackColor;
            using var fill = new SolidBrush(back);
            e.Graphics.FillRectangle(fill, e.Bounds);
            var colour = e.Item.Selected ? Color.White : e.ColumnIndex == 0 || e.SubItem.ForeColor == list.ForeColor ? e.Item.ForeColor : e.SubItem.ForeColor;
            TextRenderer.DrawText(e.Graphics, e.SubItem.Text, e.Item.Font ?? list.Font, Rectangle.Inflate(e.Bounds, -6, 0), colour,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        };
        // ItemsView darkens the items but leaves the scrollbars light; Explorer darkens both.
        DarkScrollbars(list, "DarkMode_Explorer");
        return list;
    }

    /// <summary>Keeps the last column filling the list, so nothing important hides behind a scrollbar.</summary>
    public static void FillLastColumn(ListView list)
    {
        void Resize()
        {
            if (list.Columns.Count == 0) return;
            int used = 0;
            for (int i = 0; i < list.Columns.Count - 1; i++) used += list.Columns[i].Width;
            int width = list.ClientSize.Width - used;
            if (width > 60) list.Columns[^1].Width = width;
        }
        list.Resize += (_, _) => Resize();
        list.HandleCreated += (_, _) => Resize();
    }

    // ------------------------------------------------------------------ dark scrollbars

    [LibraryImport("uxtheme.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SetWindowTheme(nint hwnd, string? appName, string? idList);

    /// <summary>
    /// Asks Windows for the dark variant of a control's native parts (scrollbars, combo drop-down).
    /// Silently does nothing where the theme does not exist.
    /// </summary>
    public static void DarkScrollbars(Control control, string theme = "DarkMode_Explorer")
    {
        void Apply()
        {
            try
            {
                SetWindowTheme(control.Handle, theme, null);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                // Cosmetic only.
            }
        }

        if (control.IsHandleCreated) Apply();
        control.HandleCreated += (_, _) => Apply();
    }

    /// <summary>Rounded card outline painted on a panel's border.</summary>
    public static void PaintCard(Graphics g, Rectangle bounds, Color border, Color fill)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(bounds.X + 0.5f, bounds.Y + 0.5f, bounds.Width - 1.5f, bounds.Height - 1.5f);
        using var path = BoardPainter.RoundedRect(rect, 6);
        using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);
        using var pen = new Pen(border, 1.2f);
        g.DrawPath(pen, path);
    }
}

/// <summary>A panel with a rounded card outline, used to group a context's content.</summary>
internal class Card : Panel
{
    public Card()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = PcbPalette.SurfaceRaised;
        Padding = new Padding(12, 8, 12, 10);
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color Border { get; set; } = PcbPalette.Divider;

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? PcbPalette.Backdrop);
        StudioTheme.PaintCard(e.Graphics, ClientRectangle, Border, BackColor);
    }
}
