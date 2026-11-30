# Fault injection and observation

**Since NekoPcbEmulator 1.4.0.** Deterministic faults for testing how a consumer — NekoLib and
the applications built on it — copes with a link, a protocol or a board that misbehaves. The
same rules work from the GUI and headless, and every request is reported as structured
telemetry, faulted or not.

- Available on **PCB-A simplified** (raw ASCII) and **PCB-B** (framed binary). The full PCB-A
  board has no fault injection and runs exactly as before.
- **Off by default.** Until it is enabled on a board nothing can be armed and nothing matches.
  Telemetry is always on, so the observer works on a healthy board too.
- **Faults never extend the protocols.** No new command, token, opcode, field or error code is
  ever sent. A fault damages, drops, delays or withholds what the board really produces, or
  changes what the hardware physically does.
- **The control plane is separate from the emulated port.** Nothing on the wire arms a fault.

## Three ways to drive it

| Where | How |
|-------|-----|
| GUI | **Fault Studio** button in the launcher footer, or `--fault-studio` at startup |
| Headless, separate process | `--faults <scenario.json>` arms a scenario at startup; `--fault-events <events.jsonl>` writes every event on exit |
| Headless, in process | `PcbDevice.Faults` returns the board's `FaultInjector` (see below) |

```powershell
NekoPcbEmulator.App.exe --simplified --power all --no-main --faults scenario-a.json --fault-events events.jsonl
```

`--faults` enables injection on each board the file has rules for. PCB-A rules need
`--simplified`; without it they are skipped and reported on stderr. Events are exported when the
application closes normally (closing the last board window under `--no-main` counts), not when
the process is killed.

There is deliberately no runtime control channel for another process: a separate server or
control protocol would be a second emulated surface to keep honest. A harness that needs to
change faults mid-run hosts the boards in process, as `tests/NekoPcbEmulator.ProtocolTests`
does:

```csharp
var device = new PcbBDevice(new LogSink());
using var host = new PcbHost(device, 0, "my-test") { Kind = PortKind.Tcp };
host.PowerOn();                              // host.Endpoint has the port

var faults = device.Faults;                  // PcbADevice(log, simplified: true).Faults for PCB-A
faults.Enabled = true;
var rule = faults.Arm(FaultCatalog.CreateSpec(FaultKind.InvalidCrc) with { Command = "LED_SET" });
// ... drive the board over TCP ...
faults.Disarm(rule.Id);                      // stops future injections
faults.Restore();                            // repairs installed effects (or one target)
faults.RestoreEffect(faults.Effects[0].Id);  // ...or exactly one installed effect
var events = faults.Events.All();            // structured telemetry
```

## Pipeline stages

Faults are injected where they would really happen, in the board's existing pipeline. There is
no parallel implementation: requests are decoded and dispatched by the board's own parser and
dispatcher, faulted or not.

| Stage | What a rule can match on | Faults |
|-------|-------------------------|--------|
| RX transport | raw bytes only: an optional byte **pattern** | DroppedRequest, ConnectionLost, DeviceOffline, NoiseInjection, IntermittentConnection |
| Decoder (PCB-B, inbound) | the frame's opcode, before its CRC is checked | InvalidCrc, PayloadCorruption |
| Dispatcher | the decoded command | ExecutionSuppressed, ExecutionDelayed, ExecutionWithoutResponse, ResponseWithoutExecution, PartialExecution, BoardReset, PowerLoss |
| Execution | the command and the component it drives | component faults (LEDs, LCD) |
| Reply | the command, and what its reply contains | ASCII and binary protocol faults |
| TX transport | the command | DroppedResponse, DelayedResponse, PartialTransmission, FragmentedTransmission, DuplicateResponse, ConcatenatedFrames |

Execution faults are decided **after** the real dispatcher has run, so validation, NO-OP
detection and the addressed LEDs are always the board's own. Where a fault says the command
never executed, the board state is put back exactly as it was. Operations are serialised while
this happens, so undoing one operation can never undo another connection's.

## Rules

A rule is a JSON object, the same in scenario files and in the GUI (the Fault Studio builds its
rules with the same catalogue defaults, `FaultCatalog.CreateSpec`).

| Field | Meaning |
|-------|---------|
| `kind` | the fault, see the matrix below |
| `target` | `any`, `board`, `lcd`, `leds` (every LED) or `led:<n>`, as the fault allows |
| `command` | decoded command to wait for: `LIGHT`, `LCD SHOW`, `SYS PING`, `LED_SET`, `PING`... A prefix matches whole words (`LCD` covers every LCD command). Omitted or `*`: any |
| `pattern` | RX-stage faults only: the chunk must contain it. Text on PCB-A, hex on PCB-B (`A5 5A 09`) |
| `mode` | `OneShot`, `Persistent`, `CountBased` (next `count` operations) or `NthOccurrence` (only the `count`-th) |
| `count` | for `CountBased` and `NthOccurrence` |
| `direction` | `Outbound` (default: the reply) or `Inbound` (the request, PCB-B `InvalidCrc` / `PayloadCorruption`) |
| `delayMs`, `bytes`, `seed`, `percent`, `periodMs`, `cutoffMs`, `channel`, `color` | fault parameters; unset ones take the catalogue defaults |
| `effectDurationMs` | how long an installed effect lasts; unset or `0`: until restored |

Matching rules:

- A rule matches only what its stage can know. Before decoding there is no command, so RX faults
  filter on bytes.
- Traffic that does not match never uses a rule up. A `PING` poll does not count toward a rule
  waiting for `LED_SET`, and does not count as an occurrence for `NthOccurrence`.
- A command the board rejected on its own (`ERR`, `NAK`), and a NO-OP on the simplified PCB-A,
  never match dispatcher or execution faults: nothing was executed. Faults on their replies
  still apply. A NO-OP is never evidence that an INOP feature executed.
- A reply-stage fault that has nothing to act on in a reply (`InvalidFieldValue` on a reply
  without fields, `TruncatedFrame` on an empty payload) waits for one that does.
- **Precedence:** at most one rule fires per stage per operation, the earliest armed one that
  matches. Rules at different stages can all fire on the same operation.
- One-shot consumption is atomic: however many connections race, exactly one operation gets it.

**Rule lifetime and effect lifetime are separate.** The mode decides how often a rule fires.
Faults that leave something behind — a broken LED, a frozen LCD, a dead link, a board without
power — install an **effect** that outlives the rule. Disarming a rule stops future injections
and repairs nothing; `Restore` (all effects, or one target) repairs. A rule firing again on the
same component refreshes its effect instead of stacking a second one, and so does another rule
installing the same fault there; different faults on one component are separate effects, each
restorable on its own. The counters keep fires and effects apart: `FaultsApplied` counts every
fire, `Effects` only what is installed now. Disabling
injection on a board stops matching but leaves installed effects in place.

## Fault matrix

`A` is PCB-A simplified, `B` is PCB-B.

### Transport

| Fault | A | B | What the consumer sees |
|-------|---|---|------------------------|
| DroppedRequest | ✓ | ✓ | no reply; nothing executed |
| DroppedResponse | ✓ | ✓ | no reply, although the command executed |
| DelayedResponse | ✓ | ✓ | the reply after `delayMs`; later replies on that link wait behind it |
| ConnectionLost | ✓ | ✓ | the link closes on the request. With `effectDurationMs`, new connections are closed too until it ends or is restored |
| DeviceOffline | ✓ | ✓ | the link stays open, every request is ignored until restored |
| PartialTransmission | ✓ | ✓ | only the first `bytes` of the reply (default half); the rest is lost |
| FragmentedTransmission | ✓ | ✓ | the reply intact, in `bytes`-sized pieces `delayMs` apart — legitimate, not corruption |
| NoiseInjection | ✓ | ✓ | `bytes` random bytes ahead of the request: a broken ASCII statement (`ERR`), or bytes PCB-B discards as noise before resynchronising |
| IntermittentConnection | ✓ | ✓ | each matching chunk lost with `percent` probability, reproducibly from `seed` |
| DuplicateResponse | ✓ | ✓ | the reply twice |
| ConcatenatedFrames | — | ✓ | the reply held and written in one chunk with the next one (or after `delayMs`) |

### ASCII protocol (PCB-A simplified)

All of them damage a real reply (`OK`, `OK <payload>`, `ERR <code> <detail>`):

| Fault | Example on `OK PONG;\r\n` |
|-------|---------------------------|
| MalformedResponse | `OK ;PONG;\r\n` — a stray `;`, so one reply frames as two broken ones |
| TruncatedResponse | `OK P;\r\n` with `bytes = 4` — cut short, still terminated |
| MissingDelimiter | `OK PONG` — no terminator, it runs into the next reply |
| InvalidEncoding | `OK ` `FF FE` `PONG;\r\n` — non-ASCII bytes |
| InvalidFieldValue | `SYS ID` → `... LIGHTS=x? ...` — first `KEY=value` gets a non-numeric value |
| UnexpectedResponse | `OK` to a ping, `OK PONG` to anything else — a valid reply for another command |
| InvalidResponseToken | `0K PONG;\r\n`, `3RR ...` |
| TrailingGarbage | `OK PONG;\r\n` + `bytes` printable characters without a terminator |

### Framed binary protocol (PCB-B)

Integrity faults leave the CRC **stale**, so a decoder must reject the frame; semantic faults
**recompute** LEN and CRC, so the frame passes the CRC and the consumer has to check the content.

| Fault | Effect on the reply frame | CRC |
|-------|---------------------------|-----|
| InvalidCrc | both CRC bytes inverted. `Inbound`: the request's CRC, so the board answers `NAK BAD_CHECKSUM` | stale |
| PayloadCorruption | one payload byte inverted (chosen by `seed`). `Inbound`: same on the request | stale |
| InvalidPayloadValue | first payload byte becomes `0xEE` | recomputed |
| TruncatedFrame | last `bytes` payload bytes cut, LEN adjusted: valid but short for the opcode | recomputed |
| InvalidFrameLength | LEN becomes 1, below the minimum of 2 | recomputed |
| InvalidOpcode | CMD becomes `0xEE`, which no reply uses | recomputed |
| InvalidFrameBoundary | sync word `A5 A5` instead of `A5 5A` | unchanged |
| Desynchronization | a false sync `A5 5A FF` ahead of the reply: a decoder waits for 260 bytes and swallows real ones before it resyncs | unchanged |

### Hardware

A component fault is installed by the next command that **drives** the component (a query
such as `SYS STAT` or `GET_STATE` does not).

| Fault | A | B | Effective state |
|-------|---|---|-----------------|
| LedStuckOff | ✓ | ✓ | dark whatever it is told |
| LedStuckOn | ✓ | ✓ | lit in `color` (default white) |
| ColorChannelFailure | ✓ | ✓ | `channel` (R, G or B) dead |
| IncorrectColor | ✓ | ✓ | when lit, `color` instead (default: channels rotated R→G→B→R) |
| IntermittentLed | ✓ | ✓ | when lit, dark for half of every `periodMs` |
| BrightnessMismatch | ✓ | ✓ | only `percent` of the intensity (alpha) |
| BoardReset | ✓ | ✓ | the command is lost and not answered; all volatile state is wiped |
| PowerLoss | ✓ | ✓ | dark and silent until restored; then the board boots with empty state |
| LcdFrozen | ✓ | — | the glass keeps what it showed before the command |
| LcdBlank | ✓ | — | the glass is blank |
| LcdCharacterCorruption | ✓ | — | a reproducible `percent` of the characters shows the wrong glyph (`seed`) |
| LedTimeoutIgnored | — | ✓ | when the on-time expires the LED stays lit; an explicit clear still turns it off |
| PrematureTimeout | — | ✓ | a timed LED goes dark after `cutoffMs` |

### Execution

| Fault | A | B | Executed | Answered |
|-------|---|---|----------|----------|
| ExecutionSuppressed | ✓ | ✓ | no | no |
| ExecutionWithoutResponse | ✓ | ✓ | yes | no |
| ResponseWithoutExecution | ✓ | ✓ | no | yes, the usual reply |
| ExecutionDelayed | ✓ | ✓ | after `delayMs`, on whatever the state is then | yes, at once |
| PartialExecution | — | ✓ | only the first `bytes` LEDs a multi-LED command changes | yes, the usual reply |

An executed command whose reply is lost is different from a command never executed, and the
telemetry says which happened.

### Not implemented, and why

- **RowFailure / ColumnFailure.** Optional in the specification. Neither board's drawing models
  shared drive lines precisely enough to say which LEDs a row fault would take down, and
  `LedStuckOff` with target `leds` covers the "whole matrix dark" case.
- **PartialExecution on PCB-A.** Every state-changing PCB-A command addresses a single component
  (`SYS RESET` aside), so there is nothing to execute partially.
- **ConcatenatedFrames and the binary faults on PCB-A.** The ASCII protocol has no frames, CRC,
  LEN or opcode. Its equivalents are `MissingDelimiter`, `MalformedResponse` and the transport
  faults.
- **Request-side ASCII corruption.** The ASCII protocol has no checksum for a corrupted request
  to fail; `NoiseInjection` produces the broken statement a damaged line would.
- **LedTimeoutIgnored / PrematureTimeout on PCB-A.** Scoped to PCB-B by the specification.

## Requested and effective state

Hardware faults sit between what the protocol asked for and what the hardware does:

- **Requested state** is what the protocol set, and what the protocol reports back. `GET_STATE`
  on PCB-B returns the registers, because the controller has no way to sense a broken LED. No
  fault ever adds an error the real hardware could not detect.
- **Effective state** is what the board physically shows. The board windows draw it, so they
  stay a faithful picture of the hardware, and the protocol-controlled LCD is never overwritten
  with diagnostics.
- The **Fault Studio observer** shows both: each LED's ring is the requested colour and its lens
  the effective one, divergent LEDs are outlined, and on PCB-A the LCD is shown as requested and
  as the glass shows it. This privileged view exists only in the emulator.

`PcbASnapshot` and `PcbBSnapshot` carry both (`Lights` / `EffectiveLights`, `LcdLines` /
`EffectiveLcdLines`, `Cells` / `EffectiveCells`).

## Fault Studio

The Fault Studio is one window for both boards, split into three contexts that share a header.

- **Header**, always visible: one chip per board with its link, its own **injection switch**,
  the rules waiting and the faults active on its hardware. Click a chip to work on that board.
  When a fault fires, a banner names it, the board and the request, with **Inspect** (opens the
  request in Traffic) and **Restore all**. Each tab carries a count: rules waiting or faults
  active, LEDs that differ, faults fired.
- **Controller** arms rules in two steps: choose a fault (filter by category; each has a one-line
  description), then where and when. Only the fields that fault uses appear, already filled with
  the catalogue defaults, and rarely needed ones (command filter, chunk pattern, seed, effect
  duration) sit under **More options**. The Arm button spells out the rule it will arm. On the
  right, **waiting rules** and **active faults on the hardware** are separate lists, because
  disarming a rule repairs nothing: restore an effect on its own (**Restore selected**) or all of
  them.
- **Observer** draws the selected board as requested against as it really is (see above), lists
  each difference with its cause, and shows the last request and whether a fault fired on it.
- **Traffic** is the live timeline of both boards: filter by board, text or `#12` for one
  request, faults only, hide raw RX/TX; pause, clear and export the evidence as JSON Lines. The
  inspector shows an event as a summary, ASCII, hex or, on PCB-B, a decoded frame, with every
  step of its request. A frame the board rejected never becomes a request; its inspector shows
  the bytes it rejected, taken from the fault or the reception just before it on that link.

**Compact view** (`Ctrl+M`) shrinks the window to the header, the arming controls and the board,
to sit next to a consumer and the board windows during a demo: pick the board, arm, run the
operation in the consumer, watch the banner and the board. **Keep on top** (or `Ctrl+T`, which works in
the board windows and the launcher too) holds it above other applications. `Ctrl+1`, `Ctrl+2`
and `Ctrl+3` switch tabs in the full view.

Tabs, board chips and injection switches are real controls with names and states, so screen
readers and UI automation can find and operate them.

## Telemetry

Every board with an injector publishes structured events to a bounded log of 8192 events
(oldest overwritten). Publishing takes a short lock and never waits on readers; the GUI and an
export read by sequence number without consuming.

| Event | When |
|-------|------|
| `RX_RECEIVED` | a chunk arrives |
| `DECODE_SUCCESS` / `DECODE_FAILED` | a statement or frame is decoded / rejected by the decoder |
| `COMMAND_DISPATCHED` | the dispatcher identified the command and its targets |
| `COMMAND_NOOP` | recognised, INOP on this build, nothing executed |
| `EXECUTION_COMPLETED` / `EXECUTION_FAILED` | executed / rejected by the board on its own |
| `FAULT_ARMED`, `FAULT_MATCHED`, `FAULT_APPLIED`, `FAULT_FAILED` | rule armed, fired, injected, could not be injected |
| `RULE_CONSUMED`, `RULE_DISARMED` | a rule used up / cancelled |
| `EFFECT_RESTORED` | an installed effect repaired or expired |
| `TX_SENT` / `TX_SUPPRESSED` | a reply written / produced but not sent |
| `CONNECTION_CHANGED` | a client connected or disconnected |

Each event carries the board, the connection, an **operation id** that correlates everything
that happened to one request (a delayed execution reports back on the same id), the stage, the
direction, the rule and fault when injected, an `Injected` flag that separates deliberate faults
from natural errors, and up to 300 bytes for inspection. The Fault Studio timeline shows them
live; its inspector decodes PCB-B frames field by field, with the CRC received against the CRC
computed. Exports are JSON Lines, one event per line, bytes in hex.

## Scenario files

A scenario is a set of rules per board:

```json
{
  "name": "Scenario B - binary protocol integrity",
  "boards": {
    "PCB-B": [
      { "kind": "InvalidCrc", "command": "LED_SET", "direction": "Inbound", "mode": "OneShot" }
    ]
  }
}
```

Load one with `--faults`, or with **Load scenario…** in the Fault Studio; **Save armed rules…**
writes the rules currently armed. The three demonstration scenarios are in
[`fault-scenarios/`](fault-scenarios/):

| File | Scenario |
|------|----------|
| `scenario-a-stuck-led.json` | A — physical hardware fault: LED 7 of PCB-A simplified sticks off |
| `scenario-b-invalid-crc.json` | B — binary integrity: the next `LED_SET` is rejected by PCB-B's parser; a later reply carries a stale CRC |
| `scenario-c-connection-lost.json` | C — communication recovery: the link drops on the third request and stays down for 3 s |

To watch one:

```powershell
NekoPcbEmulator.App.exe --simplified --power all --faults docs/fault-scenarios/scenario-a-stuck-led.json --fault-studio
NekoPcbEmulator.TestClient.exe a --demo
```

The same three scenarios run end to end, headless and narrated, from the protocol suite:

```powershell
dotnet run --project tests/NekoPcbEmulator.ProtocolTests -c Release -- --fault-scenarios
```

## Limitations

- Delays are real time. `DelayedResponse` and `FragmentedTransmission` hold that connection's
  pump, as a slow device would; other connections are unaffected.
- Randomness is reproducible (`seed`), but LED on-times and effect durations follow the system
  clock, so tests give them slack instead of expecting exact instants.
- `ExecutionDelayed` re-runs the command after the delay on the state at that moment.
- The event log keeps the latest 8192 events per board; the Fault Studio keeps the latest 6000.
- `ClearFinished` drops consumed rules and their random state; nothing else grows with time.
- The Fault Studio was validated at 100% display scaling, on Windows 11, driven through UI
  Automation. It scales with the system DPI, but other scale factors were not checked by eye.
- PCB-A rules are lost when PCB-A switches between full and simplified: the injector belongs to
  the simplified board.
- How NekoLib recovers is NekoLib's to test. The emulator provides the faults and the evidence;
  scenario C shows reconnection with the protocol suite's own client.
