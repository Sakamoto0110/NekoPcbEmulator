using NekoPcbEmulator.Core;

namespace NekoPcbEmulator.App;

/// <summary>
/// Command line for the launcher. The interesting one is <c>--power</c>: it opens the ports
/// and the board windows at startup, so an external test suite can be pointed at a known
/// endpoint without anyone clicking anything.
/// </summary>
public sealed record StartupOptions
{
    public bool PowerA { get; private init; }

    public bool PowerB { get; private init; }

    public int PortA { get; private init; } = 5001;

    public int PortB { get; private init; } = 5002;

    public PortKind Kind { get; private init; } = PortKind.Tcp;

    /// <summary>Serial port for PCB-A. Only used when <see cref="Kind"/> is <see cref="PortKind.Serial"/>.</summary>
    public string ComPortA { get; private init; } = "COM5";

    /// <summary>Serial port for PCB-B.</summary>
    public string ComPortB { get; private init; } = "COM4";

    /// <summary>
    /// Hides the launcher window while keeping the powered boards, their windows and their
    /// ports fully live. Intended for a supervising process that drives the emulator as a
    /// sidecar and only wants the board views on screen.
    ///
    /// Only meaningful together with <c>--power</c>: with no board powered there would be
    /// no window at all and no way to reach the application. If a requested board fails to
    /// power on, the process exits with <see cref="Program.PowerOnFailedExitCode"/> instead.
    /// </summary>
    public bool HideLauncher { get; private init; }

    /// <summary>
    /// Starts PCB-A as the simplified build: 27x8 LCD, no memory slots, no pixel panel. Same
    /// as ticking "Simplified mode" on its launcher card, but usable with <c>--no-main</c>.
    /// </summary>
    public bool SimplifiedA { get; private init; }

    /// <summary>
    /// A fault scenario file (<see cref="Core.Faults.FaultScenario"/>) armed at startup. Enables
    /// fault injection on the boards it has rules for; PCB-A rules need <c>--simplified</c>.
    /// </summary>
    public string? FaultScenarioPath { get; private init; }

    /// <summary>Where to write both boards' fault and traffic events, as JSON Lines, on exit.</summary>
    public string? FaultEventsPath { get; private init; }

    /// <summary>Opens the Fault Studio window at startup, alongside the launcher or the boards.</summary>
    public bool ShowFaultStudio { get; private init; }

    public static StartupOptions Parse(string[] args)
    {
        var options = new StartupOptions();

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--power" when i + 1 < args.Length:
                {
                    string value = args[++i].ToLowerInvariant();
                    bool all = value is "all" or "ab" or "a,b";
                    options = options with
                    {
                        PowerA = all || value.Contains('a'),
                        PowerB = all || value.Contains('b'),
                    };
                    break;
                }

                case "--port-a" when i + 1 < args.Length && int.TryParse(args[i + 1], out int portA):
                    options = options with { PortA = portA };
                    i++;
                    break;

                case "--port-b" when i + 1 < args.Length && int.TryParse(args[i + 1], out int portB):
                    options = options with { PortB = portB };
                    i++;
                    break;

                case "--pipe":
                    options = options with { Kind = PortKind.NamedPipe };
                    break;

                case "--serial":
                case "--com0com":
                    options = options with { Kind = PortKind.Serial };
                    break;

                case "--com-a" when i + 1 < args.Length:
                    options = options with { ComPortA = args[++i] };
                    break;

                case "--com-b" when i + 1 < args.Length:
                    options = options with { ComPortB = args[++i] };
                    break;

                case "--no-main":
                case "--hide-launcher":
                    options = options with { HideLauncher = true };
                    break;

                case "--simplified":
                case "--simplified-a":
                    options = options with { SimplifiedA = true };
                    break;

                case "--faults" when i + 1 < args.Length:
                    options = options with { FaultScenarioPath = args[++i] };
                    break;

                case "--fault-events" when i + 1 < args.Length:
                    options = options with { FaultEventsPath = args[++i] };
                    break;

                case "--fault-studio":
                    options = options with { ShowFaultStudio = true };
                    break;
            }
        }

        return options;
    }
}
