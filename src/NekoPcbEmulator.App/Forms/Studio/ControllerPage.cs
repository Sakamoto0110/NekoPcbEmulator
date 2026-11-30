using System.Drawing;
using System.Windows.Forms;
using NekoPcbEmulator.App.Rendering;
using NekoPcbEmulator.Core.Faults;

namespace NekoPcbEmulator.App.Forms.Studio;

/// <summary>
/// Controller context: arming on the left; on the right, the two things an operator must never
/// confuse — rules still waiting to fire, and faults already active on the hardware. Disarming a
/// rule repairs nothing; restoring does, so they live in separate lists with separate actions.
/// </summary>
internal sealed class ControllerPage : Panel
{
    private readonly StudioContext _context;
    private readonly SplitContainer _split = StudioTheme.Split(Orientation.Vertical, 330, 360, extent => extent * 38 / 100);
    private readonly ListView _rules = StudioTheme.List();
    private readonly ListView _effects = StudioTheme.List();
    private readonly Label _rulesEmpty = Empty("No rules armed.\nChoose a fault on the left and arm it.");
    private readonly Label _effectsEmpty = Empty("The hardware is healthy.\nNothing to restore.");
    private readonly Label _rulesCount = StudioTheme.Label("", StudioTheme.Small, StudioTheme.Muted);
    private readonly Label _effectsCount = StudioTheme.Label("", StudioTheme.Small, StudioTheme.Muted);
    private string _rulesSignature = "-";
    private string _effectsSignature = "-";

    public ControllerPage(StudioContext context, ArmPanel arm)
    {
        _context = context;
        Dock = DockStyle.Fill;
        BackColor = PcbPalette.Backdrop;
        Padding = new Padding(LogicalToDeviceUnits(14), LogicalToDeviceUnits(10), LogicalToDeviceUnits(14), LogicalToDeviceUnits(10));
        Arm = arm;

        var armCard = new Card { Dock = DockStyle.Fill, Padding = new Padding(1) };
        armCard.Controls.Add(arm);
        _split.Panel1.Controls.Add(armCard);
        _split.Panel1.Padding = new Padding(0, 0, LogicalToDeviceUnits(6), 0);
        _split.Panel2.Padding = new Padding(LogicalToDeviceUnits(6), 0, 0, 0);

        var lists = StudioTheme.Split(Orientation.Horizontal, 150, 150, extent => extent * 52 / 100);
        lists.Panel1.Controls.Add(BuildRules());
        lists.Panel2.Controls.Add(BuildEffects());
        lists.Panel1.Padding = new Padding(0, 0, 0, LogicalToDeviceUnits(5));
        lists.Panel2.Padding = new Padding(0, LogicalToDeviceUnits(5), 0, 0);

        _split.Panel2.Controls.Add(lists);
        _split.Panel2.Controls.Add(BuildScenarioBar());
        Controls.Add(_split);

        context.Tick += RefreshLists;
        context.SelectionChanged += () => _rulesSignature = _effectsSignature = "-";
    }

    /// <summary>The arm panel, lent to the compact view and taken back.</summary>
    public ArmPanel Arm { get; }

    public void TakeBackArm()
    {
        var card = (Card)_split.Panel1.Controls[0];
        if (Arm.Parent != card) card.Controls.Add(Arm);
    }

    private static Label Empty(string text) => new()
    {
        Text = text,
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleCenter,
        ForeColor = StudioTheme.Muted,
        BackColor = PcbPalette.Surface,
        Font = StudioTheme.Body,
        UseMnemonic = false,
    };

    private Control BuildScenarioBar()
    {
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(0, 0, 0, 6) };
        var load = StudioTheme.Button("Load scenario…");
        var save = StudioTheme.Button("Save armed rules…");
        load.Click += (_, _) => LoadScenario();
        save.Click += (_, _) => SaveScenario();
        var hint = StudioTheme.Label("Scenarios are the same JSON files --faults loads.", StudioTheme.Small, StudioTheme.Muted);
        hint.Margin = new Padding(6, 8, 0, 0);
        bar.Controls.AddRange([load, save, hint]);
        return bar;
    }

    private Control BuildRules()
    {
        var card = new Card { Dock = DockStyle.Fill };

        _rules.Columns.Add("Fault", 170);
        _rules.Columns.Add("Target", 90);
        _rules.Columns.Add("When", 110);
        _rules.Columns.Add("Fired", 50);
        _rules.Columns.Add("Status", 150);
        StudioTheme.FillLastColumn(_rules);
        _rules.MultiSelect = true;

        var body = new Panel { Dock = DockStyle.Fill };
        body.Controls.Add(_rules);
        body.Controls.Add(_rulesEmpty);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(0, 8, 0, 0) };
        var disarm = StudioTheme.Button("Disarm selected");
        var disarmAll = StudioTheme.Button("Disarm all");
        var clear = StudioTheme.Button("Clear finished");
        disarm.Click += (_, _) => Do(faults =>
        {
            int count = _rules.SelectedItems.Cast<ListViewItem>().Count(item => faults.Disarm((string)item.Tag!));
            return count == 0 ? "Select a waiting rule to disarm." : $"Disarmed {count} rule(s). Active faults stay until restored.";
        });
        disarmAll.Click += (_, _) => Do(faults => $"Disarmed {faults.DisarmAll()} rule(s). Active faults stay until restored.");
        clear.Click += (_, _) => Do(faults =>
        {
            faults.ClearFinished();
            return "Finished rules cleared.";
        });
        buttons.Controls.AddRange([disarm, disarmAll, clear]);

        card.Controls.Add(body);
        card.Controls.Add(buttons);
        card.Controls.Add(Header("WAITING RULES", "fire on matching requests · disarming repairs nothing", StudioTheme.Waiting, _rulesCount));
        return card;
    }

    private Control BuildEffects()
    {
        var card = new Card { Dock = DockStyle.Fill, Border = Color.FromArgb(0x5A, 0x4A, 0x22) };

        _effects.Columns.Add("Fault", 170);
        _effects.Columns.Add("On", 90);
        _effects.Columns.Add("Active for", 80);
        _effects.Columns.Add("Ends", 120);
        _effects.Columns.Add("Installed by", 110);
        StudioTheme.FillLastColumn(_effects);
        _effects.MultiSelect = true;

        var body = new Panel { Dock = DockStyle.Fill };
        body.Controls.Add(_effects);
        body.Controls.Add(_effectsEmpty);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(0, 8, 0, 0) };
        var restore = StudioTheme.Button("Restore selected", StudioTheme.ButtonKind.Danger);
        var restoreAll = StudioTheme.Button("Restore all", StudioTheme.ButtonKind.Danger);
        restore.Click += (_, _) => Do(faults =>
        {
            int count = _effects.SelectedItems.Cast<ListViewItem>().Count(item => faults.RestoreEffect((string)item.Tag!));
            return count == 0 ? "Select an active fault to restore." : $"Restored {count} active fault(s).";
        });
        restoreAll.Click += (_, _) => Do(faults => $"Restored {faults.Restore()} active fault(s). The hardware is healthy again.");
        buttons.Controls.AddRange([restore, restoreAll]);

        card.Controls.Add(body);
        card.Controls.Add(buttons);
        card.Controls.Add(Header("ACTIVE FAULTS ON THE HARDWARE", "stay until restored or their time runs out", StudioTheme.Active, _effectsCount));
        return card;
    }

    private Control Header(string title, string hint, Color colour, Label count)
    {
        var header = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(0, 2, 0, 6) };
        var dot = StudioTheme.Label("●", StudioTheme.Body, colour);
        dot.Margin = new Padding(0, 1, 4, 0);
        var name = StudioTheme.Label(title, StudioTheme.Caption, PcbPalette.Text);
        name.Margin = new Padding(0, 3, 8, 0);
        count.Margin = new Padding(0, 3, 10, 0);
        var note = StudioTheme.Label(hint, StudioTheme.Small, StudioTheme.Muted);
        note.Margin = new Padding(0, 3, 0, 0);
        header.Controls.AddRange([dot, name, count, note]);
        return header;
    }

    private void RefreshLists()
    {
        if (!Visible) return;
        var faults = _context.Faults;

        var rules = faults?.Rules ?? [];
        string signature = string.Join('|', rules.Select(rule => $"{rule.Id}:{rule.State}:{rule.Matches}:{rule.Applications}"));
        if (signature != _rulesSignature)
        {
            _rulesSignature = signature;
            var selected = _rules.SelectedItems.Cast<ListViewItem>().Select(item => (string)item.Tag!).ToHashSet();
            _rules.BeginUpdate();
            _rules.Items.Clear();
            foreach (var rule in rules.OrderByDescending(rule => rule.IsArmed).ThenBy(rule => rule.Order))
            {
                var (status, colour) = StudioTheme.Status(rule);
                var spec = rule.Spec;
                string when = StudioTheme.When(spec.Mode, spec.Count) + (spec.Command is { } command ? $" · {command}" : "");
                var item = new ListViewItem([StudioTheme.Name(rule.Kind), StudioTheme.Target(spec.Target), when, rule.Applications.ToString(), status])
                {
                    Tag = rule.Id,
                    ForeColor = rule.IsArmed ? PcbPalette.Text : StudioTheme.Muted,
                    BackColor = PcbPalette.Surface,
                    ToolTipText = $"{rule.Id}: {spec.Describe()}",
                    Selected = selected.Contains(rule.Id),
                };
                item.SubItems[4].ForeColor = colour;
                _rules.Items.Add(item);
            }
            _rules.EndUpdate();
            _rulesEmpty.Visible = rules.Count == 0;
            _rules.Visible = rules.Count > 0;
            int waiting = rules.Count(rule => rule.IsArmed);
            _rulesCount.Text = waiting == 0 ? "" : $"{waiting} waiting";
            _rulesCount.ForeColor = StudioTheme.Waiting;
        }

        var effects = faults?.Effects ?? [];
        long now = Environment.TickCount64;
        string effectSignature = string.Join('|', effects.Select(effect => $"{effect.Id}:{effect.ExpiresAt}")) + $"@{now / 1000}";
        if (effectSignature == _effectsSignature) return;
        _effectsSignature = effectSignature;

        var picked = _effects.SelectedItems.Cast<ListViewItem>().Select(item => (string)item.Tag!).ToHashSet();
        _effects.BeginUpdate();
        _effects.Items.Clear();
        foreach (var effect in effects)
        {
            string ends = effect.ExpiresAt > 0 ? $"in {Seconds(effect.ExpiresAt - now)}" : "when restored";
            _effects.Items.Add(new ListViewItem([StudioTheme.Name(effect.Kind), StudioTheme.Target(effect.Target), Seconds(now - effect.InstalledAt), ends,
                $"rule {effect.Rule.Id.Split('/')[^1]}"])
            {
                Tag = effect.Id,
                ForeColor = StudioTheme.Active,
                BackColor = PcbPalette.Surface,
                ToolTipText = $"{effect.Id} installed by {effect.Rule.Id}: {effect.Rule.Spec.Describe()}",
                Selected = picked.Contains(effect.Id),
            });
        }
        _effects.EndUpdate();
        _effectsEmpty.Visible = effects.Count == 0;
        _effects.Visible = effects.Count > 0;
        _effectsCount.Text = effects.Count == 0 ? "" : $"{effects.Count} active";
        _effectsCount.ForeColor = StudioTheme.Active;
    }

    private static string Seconds(long milliseconds) =>
        milliseconds < 60_000 ? $"{Math.Max(0, milliseconds) / 1000} s" : $"{milliseconds / 60_000} min {milliseconds / 1000 % 60} s";

    private void Do(Func<FaultInjector, string> action)
    {
        if (_context.Faults is not { } faults)
        {
            _context.Status($"{_context.Host.Device.DisplayName} has no fault injection.", error: true);
            return;
        }
        _context.Status(action(faults));
        _rulesSignature = _effectsSignature = "-";
        RefreshLists();
    }

    private void LoadScenario()
    {
        using var dialog = new OpenFileDialog { Filter = "Fault scenario (*.json)|*.json|All files|*.*", Title = "Load fault scenario" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var scenario = FaultScenario.Load(dialog.FileName);
            var report = new List<string>();
            foreach (var host in _context.Hosts)
            {
                if (!scenario.Boards.TryGetValue(host.Device.Id, out var specs) || specs.Count == 0) continue;
                report.Add(host.Device.Faults is { } faults
                    ? $"{host.Device.Id}: {scenario.ArmOn(faults).Count} rule(s) armed, injection on"
                    : $"{host.Device.Id}: needs simplified mode, {specs.Count} rule(s) skipped");
            }
            _context.Status($"Scenario \"{scenario.Name ?? Path.GetFileName(dialog.FileName)}\": {string.Join("; ", report)}.");
        }
        catch (Exception ex)
        {
            _context.Status($"Could not load {Path.GetFileName(dialog.FileName)}: {ex.Message}", error: true);
        }
        _rulesSignature = "-";
    }

    private void SaveScenario()
    {
        using var dialog = new SaveFileDialog { Filter = "Fault scenario (*.json)|*.json", FileName = "fault-scenario.json", Title = "Save armed rules as a scenario" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        FaultScenario.Capture(_context.Injectors, Path.GetFileNameWithoutExtension(dialog.FileName)).Save(dialog.FileName);
        _context.Status($"Armed rules saved to {dialog.FileName}.");
    }
}
