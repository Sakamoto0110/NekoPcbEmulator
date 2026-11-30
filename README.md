# NekoPcbEmulator

[![CI](https://github.com/Sakamoto0110/NekoPcbEmulator/actions/workflows/ci.yml/badge.svg)](https://github.com/Sakamoto0110/NekoPcbEmulator/actions/workflows/ci.yml)

Download the Windows x64 packages from [GitHub Releases](https://github.com/Sakamoto0110/NekoPcbEmulator/releases/latest).
The self-contained package includes the runtime; the framework-dependent package requires
the .NET 10 Desktop Runtime. Both contain the emulator, reference client, and protocol documents.

Visual PCB emulator with an emulated RX/TX port. Each board that is "powered on" opens a port and a
window showing the board and its peripherals.

It is a standalone app with no dependency on any testing suite: anything that needs
virtual PCBs can connect to the emulated port — a testing suite for an RX/TX module, another
control app, or a script. The included `TestClient` is simply a reference for communicating using each protocol.

- **PCB-A** — raw ASCII protocol. 16 RGBA LEDs in a 4x4 grid, with optional auto-off,
  a 20x4 character LCD with 5 memory slots, and a 360x120 RGBA LED panel supporting
  POINT / LINE / RECT. A **simplified mode** (since 1.3.0) keeps the LEDs and a larger 27x8 LCD
  only, where `LCD SHOW<text>` shows text directly; the slot and panel commands become NO-OPs.
- **PCB-B** — framed binary protocol. An addressable 5x5 grid at the end of a ribbon cable,
  with per-LED color and on-time.

**Fault injection** (since 1.4.0) breaks PCB-A simplified and PCB-B on purpose — dropped and
delayed replies, corrupted frames, stuck LEDs, lost power — from the **Fault Studio** window or a
scenario file, with every request traced as structured events. See
[`docs/fault-injection.md`](docs/fault-injection.md).

Changes in each version are listed in [GitHub Releases](https://github.com/Sakamoto0110/NekoPcbEmulator/releases).

.NET 10 / VS 2026 solution (`NekoPcbEmulator.slnx`).

---

## Using from another program

The workflow for controlling the emulator from another process. Each board's contract
is documented under [Protocols](#protocols).

**1. Download.** Each `vX.Y.Z` release publishes:

| Asset | Contents |
|---|---|
| `NekoPcbEmulator-X.Y.Z-win-x64-self-contained.zip` | no runtime required |
| `NekoPcbEmulator-X.Y.Z-win-x64-framework-dependent.zip` | requires the .NET 10 Desktop Runtime |
| `SHA256SUMS.txt` | one `<sha256>  <file>` line per ZIP |

URL: `https://github.com/Sakamoto0110/NekoPcbEmulator/releases/download/vX.Y.Z/<asset>`. Pin a
version and verify the hash. The executables inside the ZIP are `NekoPcbEmulator.App.exe` and
`NekoPcbEmulator.TestClient.exe`. Windows x64 only, in a desktop session.

**2. Start.**

```powershell
NekoPcbEmulator.App.exe --power all --no-main --port-a 5001 --port-b 5002
```

For PCB-A in simplified mode, add `--simplified` (1.3.0 or newer):

```powershell
NekoPcbEmulator.App.exe --power all --no-main --port-a 5001 --port-b 5002 --simplified
```

To meet deliberate faults, add a scenario file and, optionally, an event export (1.4.0 or newer;
see [`docs/fault-injection.md`](docs/fault-injection.md)):

```powershell
NekoPcbEmulator.App.exe --power all --no-main --simplified --faults scenario.json --fault-events events.jsonl
```

**3. Wait until ready.** There is no readiness signal: retry connecting to each port until
successful. Boards start sequentially, A followed by B, and the emulator is ready only when **all**
requested boards respond. Stop waiting if the process exits, and use a timeout. Then confirm which board
you are talking to: `SYS ID;` on A, `GET_INFO` on B. On A, `SYS ID` also tells the two modes apart:
`LCD=20x4x5 PANEL=360x120` is the full board, `LCD=27x8x0 PANEL=0x0` the simplified one.

**4. Shut down.** Terminate the process, or close the last board window when using `--no-main`: the
app exits with code 0. No state is saved to disk: each process starts with the boards reset.

What to know before relying on this:

- **A board that fails to power on at startup does not open a dialog.** The other boards are still attempted, and each failure
  (a busy port, for example) is written to the log and stderr: `PCB-A: power on failed: <reason>`. With
  `--no-main`, the process then closes everything and exits with code **2**, and a board that already started
  may briefly accept connections before that happens. Without `--no-main`, the launcher stays open
  with the boards that started successfully.
- **Simplified mode needs 1.3.0 or newer.** Older versions ignore `--simplified` like any unknown
  flag and start the full board without an error, so check `SYS ID` instead of trusting the flag.
  The full board behaves exactly as in 1.2.1.
- **Fault injection needs 1.4.0 or newer**, and is off unless a scenario or the Fault Studio arms
  it. Older versions ignore `--faults` silently and run a healthy board. With no rule armed, the
  wire behaviour is exactly that of 1.3.0.
- **The three 1.2.0 failures were fixed in 1.2.1:** in 1.2.0, a busy port opened a modal dialog,
  the 8th named pipe client received no response, and closing the last board with `--no-main`
  crashed the app (`0xC00000FD`). Pin version 1.2.1 or newer.
- Unknown flags, or flags without a valid value, are **silently ignored**, and the default applies.
  Use ports from 1 to 65535; `0` lets the system choose, and the port appears only in the window and log.
- TCP listens **only on `127.0.0.1`**. It is not accessible from another machine.
- **State belongs to the board, not the connection.** All clients view and modify the same board, and
  disconnecting clears nothing. Powering the board off and on again in the launcher also preserves its state.
  Start each run with `SYS RESET;` on A and `CLEAR_ALL` on B.
- **Responses go only to the requester.** There are no broadcasts or unsolicited messages.
- One client per test is simplest. Named pipes serve at most **8 simultaneous clients**
  per board; a 9th gets "pipe busy" until someone disconnects. With `--pipe`, run a single emulator
  instance per machine, because the names are fixed.

---

## Running from source

```bash
dotnet run --project src/NekoPcbEmulator.App
```

The launcher opens with one card per board. **POWER ON** opens the port and the board window; closing the
window powers off the board and releases the port.

To start with everything already powered on (useful in CI or test scripts):

```bash
dotnet run --project src/NekoPcbEmulator.App -- --power all
```

| Flag | Effect |
|------|--------|
| `--power a` \| `b` \| `all` | powers on the boards at startup |
| `--port-a <n>` / `--port-b <n>` | TCP ports (default 5001 / 5002) |
| `--pipe` | uses named pipes instead of TCP for both boards |
| `--serial` / `--com0com` | uses serial ports for both boards; each port is validated when the board powers on |
| `--com-a <name>` / `--com-b <name>` | emulator-side serial ports (default COM5 / COM4) |
| `--no-main` / `--hide-launcher` | hides the launcher and keeps the boards open; only takes effect with `--power`. If a requested board fails to power on, exits with code 2; closing the last board exits the app |
| `--simplified` | starts PCB-A in simplified mode (27x8 LCD, no memory slots, no pixel panel); same as the **Simplified mode** box on its launcher card |
| `--faults <file>` | arms a fault scenario at startup and enables fault injection on the boards it covers; PCB-A rules need `--simplified` (since 1.4.0) |
| `--fault-events <file>` | writes both boards' events as JSON Lines when the application closes (since 1.4.0) |
| `--fault-studio` | opens the Fault Studio window at startup (since 1.4.0) |

Inside a board window, **F5** resets that board.

**Ctrl+T** keeps any window on top of other applications (since 1.4.0): a board window, the
launcher or the Fault Studio. The same switch is in each window's title-bar menu (right-click
the title, or Alt+Space), and as a **Keep on top** checkbox in the launcher footer; a board
window says "on top" in its title while it is.

## Fault injection

**Fault Studio**, in the launcher footer, arms faults on PCB-A simplified and PCB-B and observes
both boards: rules and installed effects, each LED as requested against what it really shows,
and a timeline of every request through RX, decoder, dispatcher, execution, reply and TX, with
an inspector that decodes the bytes. Injection is off until enabled per board; the full PCB-A
board has none. Faults damage or withhold what the board really produces and never add
commands, tokens or error codes to the protocols. Its **compact view** sits beside a consumer
for demos: pick a board, arm, run the operation, see the fault fire and restore it.

The same rules run headless: `--faults <scenario.json>` arms a scenario at startup, and an in-process
harness drives `PcbDevice.Faults` directly. The fault matrix, rule model, telemetry and the three
demonstration scenarios are in [`docs/fault-injection.md`](docs/fault-injection.md).

## Sending commands from the board window

Hovering over a peripheral opens a menu of the commands it accepts; selecting one opens
a dialog with its properties, a preview of what will be sent, and the **Send to
board** / **Cancel** buttons.

| Peripheral | Commands |
|---|---|
| PCB-A · each `LIGHT[i]` | `LIGHT` (color + state + optional auto-off) |
| PCB-A · LCD | `TEXT`, `SHOW`, `CLR`, `SAVE`, `LOAD` (simplified mode: `SHOW<text>`, `CLR`) |
| PCB-A · U1 controller | `SYS PING`, `SYS ID`, `SYS STAT`, `SYS RESET` |
| PCB-B · each grid LED | `LED_SET` (color + time), `LED_CLEAR` |
| PCB-B · U1 controller | `SET_ALL`, `SET_MASK`, `CLEAR_ALL`, `PING`, `GET_STATE`, `GET_INFO` |

The pixel panel intentionally has no menu: drawing commands do not fit well in a
form and are much more useful in scripts.

The command does **not** call the device API directly — it is assembled as a protocol
message and injected through a loopback connection, so it goes through the same parser, validation, and
logging as a message arriving from the socket. An invalid color entered for PCB-A produces an `ERR`, and a
mask bit above bit 24 on PCB-B produces a `NAK` in the traffic log, exactly as it would from the
network. The preview shows the actual bytes
because it is generated by the same encoder that produces what goes out through the port.

## Test client

Connects to the board, runs a scripted sequence, or opens an interactive prompt. Serves as both
a smoke test and a reference for communicating using each protocol.

```bash
dotnet run --project src/NekoPcbEmulator.TestClient -- a --demo
dotnet run --project src/NekoPcbEmulator.TestClient -- b --demo
dotnet run --project src/NekoPcbEmulator.TestClient -- a           # ASCII prompt
dotnet run --project src/NekoPcbEmulator.TestClient -- b           # binary prompt
dotnet run --project src/NekoPcbEmulator.TestClient -- a --pipe    # via named pipe
```

The PCB-A demo asks `SYS ID` first and adapts to the board's mode: a pixel panel animation on the
full board, an LCD marquee in simplified mode.

Together, the two demos deliberately exercise error paths (out-of-range index, unknown
command, incorrect length, corrupted CRC) — these are the cases you want to see your framework's RX
handling.

---

## Protocol verification

The regression runner covers both protocol documents using an independent binary encoder
and CRC implementation. It checks commands, response framing, errors, fragmented and
coalesced messages, limits, recovery, and peripheral state, plus the named pipe client limit.

```bash
# Start isolated board hosts over loopback TCP.
dotnet run --project tests/NekoPcbEmulator.ProtocolTests -c Release

# Start both board hosts over existing COM5/COM6 and COM4/COM3 pairs.
dotnet run --project tests/NekoPcbEmulator.ProtocolTests -c Release -- --serial

# Test a running emulator with PCB-A powered on COM5 and PCB-B powered on COM4.
dotnet run --project tests/NekoPcbEmulator.ProtocolTests -c Release -- --external
```

Serial endpoints can be overridden with `--com-a`, `--com-b`, `--client-a`, and `--client-b`.
Results are saved under `artifacts/protocol-tests/`, or to a custom `--report <path>`.
External mode checks wire-visible behavior; LED, LCD, and framebuffer snapshot checks run only
against isolated hosts, and so do the PCB-A simplified-mode cases, on a second in-process board.
Test runs reset both boards and exercise deliberate protocol errors.

Fault injection is covered by its own cases, each on fresh in-process boards, plus the three
demonstration scenarios. To run only the scenarios, narrated step by step:

```bash
dotnet run --project tests/NekoPcbEmulator.ProtocolTests -c Release -- --fault-scenarios
```

For a running emulator using TCP, pass `--external-tcp` with optional `--port-a` and `--port-b`.

Unattended startup (`--power` with busy ports, with and without `--no-main`) is checked against an
executable, which opens its windows while it runs:

```bash
dotnet run --project tests/NekoPcbEmulator.ProtocolTests -c Release -- --app src/NekoPcbEmulator.App/bin/Release/net10.0-windows/NekoPcbEmulator.App.exe
```

## CI and releases

The Windows CI workflow runs on pushes to `master`, pull requests, and manual dispatch.
It builds with warnings treated as errors, runs the isolated protocol suite, publishes both
Windows x64 package flavors, and tests both packaged applications and reference clients.
Protocol reports and validated packages are retained as workflow artifacts.

Release tags such as `v1.4.0` must match `Version` in `Directory.Build.props`. Pushing a release
tag reruns the same CI workflow and publishes its validated ZIP packages and SHA-256
checksums to GitHub Releases. The release workflow cannot publish if validation fails.

The packaging steps can also be run locally from PowerShell:

```powershell
dotnet build NekoPcbEmulator.slnx -c Release -warnaserror
./.github/scripts/Publish-Windows.ps1
./.github/scripts/Test-Published.ps1
```

## Publishing a single file

**Self-contained** — a single `.exe` and nothing else, runs on machines with no runtime installed:

```bash
dotnet publish src/NekoPcbEmulator.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o publish/self-contained
```

**Framework-dependent** — requires the .NET 10 Desktop Runtime, but is ~70× smaller:

```bash
dotnet publish src/NekoPcbEmulator.App -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o publish/framework-dependent
```

Replacing `NekoPcbEmulator.App` with `NekoPcbEmulator.TestClient` publishes the client the same way.

| | App | TestClient |
|---|---|---|
| self-contained | 49.5 MB | 35.9 MB |
| framework-dependent | 0.7 MB | 0.4 MB |

Four details that are not obvious:

- `IncludeNativeLibrariesForSelfExtract` is required for self-contained publishing. Without it, the native
  DLLs remain as separate files alongside the executable, so it is not truly a single file.
- `EnableCompressionInSingleFile` applies only to self-contained publishing — for framework-dependent publishing, the SDK
  fails with `NETSDK1176`.
- `PublishTrimmed` is intentionally **disabled**: WinForms relies heavily on reflection, and
  trimming breaks the app at runtime, not at build time.
- The icon is embedded as a resource and read from the manifest, not from a file. This keeps the title
  bar correct inside the bundle, where there is no `.ico` alongside the executable.

---

## Emulated ports

Each board has its own transport selector in the launcher. Powering on opens the selected
endpoint; powering off releases it.

| Transport | Endpoint | Usage |
|-----------|----------|-------|
| **TCP** (default) | `tcp://127.0.0.1:5001` (A), `:5002` (B) | loopback socket for external clients |
| **Named pipe** | `\\.\pipe\pcb-a`, `\\.\pipe\pcb-b` | local byte stream |
| **Serial (COM)** | e.g. `serial://COM5@115200` | physical serial ports or existing virtual pairs |

All transports carry byte streams; the board protocol supplies framing. TCP and named pipes
support multiple clients with independent reassembly buffers (named pipes serve up to 8 per
board; further clients get "pipe busy" until one leaves). Serial has one implicit peer, and a board never learns that it went away.

### Serial ports

Choose **Serial (COM)** and select a port from **COM PORT**. The dropdown shows only detected
emulator-side ports configured by `--com-a` and `--com-b`: **COM5 and COM4** by default.
Client-side COM6/COM3, unrelated COM ports, and internal driver names are omitted.
The list refreshes when serial is selected and whenever the port dropdown opens, without
opening any ports. Serial selection does not require a com0com installation. Availability
is checked when the board powers on; a missing or busy port leaves that board off and
reports the error, without switching to TCP.

Serial settings are **115200 baud, 8 data bits, no parity, 1 stop bit, no flow control**.
Each virtual pair connects one board to one external client. For example, with existing
pairs **COM5 ↔ COM6** and **COM4 ↔ COM3**:

| Board | Emulator port | External client port |
|-------|---------------|----------------------|
| PCB-A | COM5 | COM6 |
| PCB-B | COM4 | COM3 |

```bash
dotnet run --project src/NekoPcbEmulator.App -- --serial --com-a COM5 --com-b COM4 --power all
```

Use matching serial settings in the external client. The included `TestClient` currently
supports TCP and named pipes only. The emulator uses existing ports; it does not install
drivers or create virtual pairs.

### com0com setup, Secure Boot, and kernel anti-cheats

[com0com](https://sourceforge.net/projects/com0com/) is an optional third-party kernel driver
that creates virtual null-modem pairs. Install it separately, create two pairs, and assign
one endpoint in each pair to the emulator and the other to your client, as shown above.
Installing the emulator does not install com0com or change Windows security settings.

**Security warning:** legacy or test-signed com0com builds may require Windows Test Mode.
When that configuration is required, **Secure Boot must be disabled** for the test-signing
setup to work. Disabling Secure Boot and relaxing driver-signing requirements is dangerous:
it weakens boot-chain and kernel-driver protections and increases exposure to malicious
code. Treat this as a deliberate testing-machine tradeoff, not a routine prerequisite for
running the emulator. Microsoft documents the Secure Boot restriction and the risks of
changing boot configuration in its [test-signed driver guidance](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/the-testsigning-boot-configuration-option).

**Kernel anti-cheat warning:** some kernel-level anti-cheats can block com0com or prevent
protected games from starting when they reject an installed driver or the boot/signing
configuration it requires. **Riot Vanguard is a confirmed incompatibility in the
maintainer-reported com0com setup.** This local compatibility report depends on the driver,
Windows version, and anti-cheat policy. Riot separately documents that Vanguard can refuse
to launch protected games until required security settings, including Secure Boot, are
enabled; see [Vanguard security restrictions](https://support.riotgames.com/en-us/riot/penalties/error-van-restriction).

Prefer TCP or named pipes when you need to keep the normal security configuration, or use
a supported virtual-port driver accepted by your system's signing policy. Physical serial
ports do not inherently require these com0com-specific security changes.

---

## Protocols

- [`docs/protocol-a.md`](docs/protocol-a.md) — raw ASCII, statements terminated by `;`
  (`ASCII/1.1`: 16 LEDs and optional time in `LIGHT`; simplified mode and version history in the document)
- [`docs/protocol-b.md`](docs/protocol-b.md) — binary frames with CRC-16/CCITT-FALSE (version 1)
- [`docs/fault-injection.md`](docs/fault-injection.md) — deliberate faults on both protocols and
  the telemetry that traces them; nothing on the wire changes while no fault is armed

Summary of what you can assume for both:

- **Every well-formed request produces exactly one response, in arrival order.** On B,
  correlation is explicit (`SEQ` is echoed); on A, it relies only on order. Bytes that do not form a
  request have their own rules in each document.
- Errors are reported, not swallowed — each has a **stable code**. The text accompanying
  the code on A is informational and may change: make decisions based on the code.
- There is no timeout: an incomplete message waits for the rest and is discarded if the client disconnects.
- A read may return several responses together, or only part of one. Frame messages according to the
  protocol, never by read boundaries.
- Command, error, and noise counters appear on the board's silkscreen, so you can
  check them visually without reading the log.

---

## Structure

```
NekoPcbEmulator.slnx
├── src/NekoPcbEmulator.Core/            net10.0 — no UI dependency
│   ├── Rgba.cs                 RGBA color 0xRRGGBBAA + compositing
│   ├── LogSink.cs              lock-free log buffer
│   ├── PcbHost.cs              connects device + port ("powering on the board")
│   ├── Transport/              TCP, named pipe, and serial over a shared base
│   ├── Faults/                 fault rules, injector, effects, telemetry, scenarios
│   └── Devices/
│       ├── PcbA/               ASCII parser, indicators, LCD, pixel panel, reply faults
│       └── PcbB/               binary framing, CRC16, LED grid, frame faults
├── src/NekoPcbEmulator.App/             net10.0-windows — WinForms
│   ├── Forms/                  launcher, board window, card, command dialog, Fault Studio
│   ├── Interaction/            command catalog for each peripheral
│   └── Rendering/              board rendering
├── src/NekoPcbEmulator.TestClient/      net10.0 — reference client
├── tests/NekoPcbEmulator.ProtocolTests/ net10.0 — regression tests for both protocols
└── docs/                       protocols, fault injection, scenarios, release notes
```

The core has no knowledge of the UI. Device state is mutated by socket threads under a lock and
read by the UI thread through snapshots; the window checks a `StateVersion` and repaints only when
something has actually changed or an LED timer is counting down, so an idle board costs nothing.

---

## Why WinForms instead of raylib

raylib is **single-window per process** — it has no multi-window API. A launcher plus
N board windows would require one process per window plus IPC, which adds considerable complexity
for no benefit here.

The only part that seemed expensive, the 360x120 panel (43,200 pixels), is not expensive in practice: the
framebuffer comes from the device already in premultiplied BGRA, which is bit-for-bit what a GDI+
`Format32bppPArgb` bitmap stores. Updating becomes one memcpy per row, and drawing becomes a
single `DrawImage` with nearest-neighbor sampling. The cost is in microseconds.

The rest of the drawing is even cheaper because the static board artwork (fiberglass, copper,
component packages, silkscreen) is rendered **once** into a cached layer — only LEDs, the LCD, and
the panel are redrawn each frame.

Alternatives considered, should requirements change:

| Option | Multi-window | Notes |
|-------|--------------|------------|
| **WinForms + GDI+** | native | chosen; more than sufficient here |
| Silk.NET / OpenTK | yes (GLFW) | real GPU rendering; only worthwhile with thousands of animated sprites |
| Avalonia | yes | cross-platform, rendering via Skia; if running outside Windows ever becomes necessary |
| WPF | yes | retained mode gets in the way more than it helps for immediate drawing |
| raylib | **no** | the blocker |

All drawing takes place in a fixed design space, scaled and centered in the window, so
resizing and DPI work without calculations scattered throughout the layout.
