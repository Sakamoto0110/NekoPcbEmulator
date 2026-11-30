using System.Diagnostics;
using System.Text;
using System.Text.Json;
using NekoPcbEmulator.Core;
using NekoPcbEmulator.Core.Devices.PcbA;
using NekoPcbEmulator.Core.Devices.PcbB;
using NekoPcbEmulator.Core.Faults;

namespace NekoPcbEmulator.ProtocolTests;

/// <summary>
/// Fault injection and observation, headless, against isolated in-process boards. Every case
/// builds its own board so rules and effects can never leak between cases.
/// </summary>
internal sealed class FaultCases : CaseRunner
{
    private const string Group = "Faults";

    private const byte LedSet = 0x01, LedClear = 0x02, SetAll = 0x04, Ping = 0x10, GetState = 0x11, GetInfo = 0x12;
    private const byte Ack = 0x80, Nak = 0x81, Pong = 0x90;

    private static readonly byte[] Green = [0x00, 0xFF, 0x00, 0xFF];

    private static byte[] LedSetPayload(int index, byte[] rgba, int durationMs = 0) =>
        [(byte)index, .. rgba, (byte)(durationMs >> 8), (byte)durationMs];

    private static bool Silent(byte[] raw) => raw.Length == 0;

    public void Run()
    {
        RunControlPlane();
        RunMatching();
        RunStages();
        RunBinaryProtocol();
        RunAsciiProtocol();
        RunHardware();
        RunTransport();
        RunTelemetry();
    }

    // ------------------------------------------------------------------ control plane

    private void RunControlPlane()
    {
        Case(Group, "Fault injection is off by default, and arming needs it enabled", () =>
        {
            var full = new PcbADevice(new LogSink());
            Require(full.Faults is null, "The full PCB-A build must not carry a fault injector");

            foreach (var injector in new[] { new PcbADevice(new LogSink(), simplified: true).Faults!, new PcbBDevice(new LogSink()).Faults })
            {
                Require(!injector.Enabled, $"{injector.Board} starts with fault injection enabled");
                try
                {
                    injector.Arm(FaultCatalog.CreateSpec(FaultKind.DroppedResponse));
                    throw new InvalidDataException($"{injector.Board} armed a rule while disabled");
                }
                catch (InvalidOperationException)
                {
                    // Expected.
                }
            }
        });

        Case(Group, "Rules are validated against the board they are armed on", () =>
        {
            using var a = FaultRig.Ascii();
            using var b = FaultRig.Binary();
            Throws<ArgumentException>(() => a.Arm(FaultKind.InvalidCrc), "PCB-A accepted a binary fault");
            Throws<ArgumentException>(() => b.Arm(FaultKind.TrailingGarbage), "PCB-B accepted an ASCII fault");
            Throws<ArgumentException>(() => a.Arm(FaultKind.PartialExecution), "PCB-A accepted partial execution");
            Throws<ArgumentException>(() => b.Arm(FaultKind.LedStuckOff, spec => spec with { Target = FaultTarget.Led(25) }), "LED 25 accepted");
            Throws<ArgumentException>(() => a.Arm(FaultKind.LcdBlank, spec => spec with { Target = FaultTarget.Led(1) }), "LCD fault on an LED");
            Throws<ArgumentException>(() => b.Arm(FaultKind.DroppedResponse, spec => spec with { Pattern = "A5" }), "pattern on a TX fault");
            Throws<ArgumentException>(() => b.Arm(FaultKind.InvalidOpcode, spec => spec with { Direction = FaultDirection.Inbound }), "inbound opcode fault");
        });

        Case(Group, "Scenario files and the controller defaults build identical rules (GUI/headless parity)", () =>
        {
            var specs = new List<FaultRuleSpec>
            {
                FaultCatalog.CreateSpec(FaultKind.LedStuckOff, FaultTarget.Led(7)),
                FaultCatalog.CreateSpec(FaultKind.InvalidCrc, mode: TriggerMode.CountBased) with { Count = 3, Command = "LED_SET" },
                FaultCatalog.CreateSpec(FaultKind.DelayedResponse) with { DelayMs = 250, Mode = TriggerMode.NthOccurrence, Count = 2 },
            };
            var scenario = new FaultScenario { Name = "parity", Boards = new(StringComparer.OrdinalIgnoreCase) { ["PCB-B"] = specs } };
            var loaded = FaultScenario.Parse(scenario.ToJson());
            Require(loaded.Boards["pcb-b"].SequenceEqual(specs), "A scenario file does not round-trip its rules");

            var device = new PcbBDevice(new LogSink());
            var armed = loaded.ArmOn(device.Faults);
            Require(device.Faults.Enabled, "Arming a scenario must enable injection");
            Require(armed.Select(rule => rule.Spec).SequenceEqual(specs), "Scenario rules differ from the specs armed");
            var captured = FaultScenario.Capture([device.Faults]);
            Require(captured.Boards["PCB-B"].SequenceEqual(specs), "Capturing armed rules does not reproduce the scenario");
        });

        Case(Group, "The documented scenario files load and arm on their boards", () =>
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "docs", "fault-scenarios")))
                directory = directory.Parent;
            Require(directory is not null, "docs/fault-scenarios not found above the test binaries");

            var files = Directory.GetFiles(Path.Combine(directory!.FullName, "docs", "fault-scenarios"), "*.json");
            Require(files.Length >= 3, "Expected the three demonstration scenarios");
            foreach (string file in files)
            {
                var scenario = FaultScenario.Load(file);
                var a = new PcbADevice(new LogSink(), simplified: true);
                var b = new PcbBDevice(new LogSink());
                int armed = scenario.ArmOn(a.Faults!).Count + scenario.ArmOn(b.Faults).Count;
                Require(armed > 0 && armed == scenario.Boards.Values.Sum(list => list.Count), $"{Path.GetFileName(file)} armed {armed} rule(s)");
            }
        });
    }

    // ------------------------------------------------------------------ matching and modes

    private void RunMatching()
    {
        Case(Group, "Rules are isolated per board instance", () =>
        {
            using var one = FaultRig.Binary();
            using var two = FaultRig.Binary();
            one.Arm(FaultKind.DroppedResponse, spec => spec with { Mode = TriggerMode.Persistent });

            Require(Silent(one.Request(Ping, [], 300)), "The armed board answered");
            Equal(Frames.Single(two.Request(Ping, [])).Command, Pong);
            Equal(two.Faults.FaultsApplied, 0L);
        });

        Case(Group, "Rules match by command and target; other traffic does not use them up", () =>
        {
            using var rig = FaultRig.Ascii();
            var stuck = rig.Arm(FaultKind.LedStuckOff, spec => spec with { Target = FaultTarget.Led(7) });
            var dropped = rig.Arm(FaultKind.DroppedResponse, spec => spec with { Command = "SYS PING" });

            Equal(rig.Ask("LIGHT[3] #00FF00FF true;"), "OK;\r\n");
            Equal(rig.Ask("SYS STAT;").StartsWith("OK CMD=", StringComparison.Ordinal), true);
            Require(stuck.IsArmed && stuck.Matches == 0 && dropped.IsArmed, "Unrelated traffic consumed a rule");

            Equal(rig.Ask("LIGHT[7] #00FF00FF true;"), "OK;\r\n");
            Equal(stuck.State, RuleState.Completed);
            Require(Silent(rig.Client.Collect(0)) && rig.Ask("SYS PING;", 300).Length == 0, "SYS PING was answered");
            Equal(dropped.State, RuleState.Completed);
            Equal(rig.Ask("SYS PING;"), "OK PONG;\r\n");

            var snapshot = rig.A.Snapshot();
            Require(snapshot.Lights[7].On && !snapshot.EffectiveLights[7].On, "LED 7 should be requested on and effectively off");
            Require(snapshot.EffectiveLights[3].On, "LED 3 was affected by a rule for LED 7");
        });

        Case(Group, "A one-shot rule is claimed exactly once by concurrent operations", () =>
        {
            using var rig = FaultRig.Binary();
            var rule = rig.Arm(FaultKind.ResponseWithoutExecution);
            var operation = rig.Faults.Begin("#race", "race", []);
            operation.Command = "LED_SET";

            const int threads = 64;
            int claimed = 0;
            using var start = new Barrier(threads);
            var workers = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
            {
                start.SignalAndWait();
                if (rig.Faults.Claim(FaultStage.Dispatcher, operation) is not null) Interlocked.Increment(ref claimed);
            })).ToList();
            workers.ForEach(worker => worker.Start());
            workers.ForEach(worker => worker.Join());

            Equal(claimed, 1);
            Equal(rule.State, RuleState.Completed);
        });

        Case(Group, "A one-shot rule drops exactly one reply among concurrent clients", () =>
        {
            using var rig = FaultRig.Binary();
            rig.Arm(FaultKind.DroppedResponse);
            var clients = Enumerable.Range(0, 8).Select(_ => rig.Connect()).ToList();
            Thread.Sleep(100);

            Parallel.ForEach(clients, client => client.Send(WireClient.Frame(1, Ping, [])));
            int answered = clients.Count(client => Frames.Parse(client.Collect(600)).Count == 1);
            Equal(answered, clients.Count - 1);
        });

        Case(Group, "Persistent, count-based and Nth-occurrence rules fire on the documented operations", () =>
        {
            foreach (var (mode, count, expected) in new[]
                     {
                         (TriggerMode.Persistent, 1, "-----"),
                         (TriggerMode.CountBased, 2, "--PPP"),
                         (TriggerMode.NthOccurrence, 3, "PP-PP"),
                         (TriggerMode.OneShot, 1, "-PPPP"),
                     })
            {
                using var rig = FaultRig.Binary();
                rig.Arm(FaultKind.DroppedResponse, spec => spec with { Mode = mode, Count = count, Command = "PING" });
                var pattern = new StringBuilder();
                for (int i = 0; i < 5; i++)
                {
                    // An unrelated command between pings must not count as an occurrence.
                    rig.Request(GetInfo, [], 400);
                    pattern.Append(Silent(rig.Request(Ping, [], 300)) ? '-' : 'P');
                }
                Equal($"{mode}:{pattern}", $"{mode}:{expected}");
            }
        });

        Case(Group, "Overlapping rules at one stage resolve by arm order, one fault per operation", () =>
        {
            using var rig = FaultRig.Ascii();
            var first = rig.Arm(FaultKind.DroppedResponse);
            var second = rig.Arm(FaultKind.DuplicateResponse);

            Require(rig.Ask("SYS PING;", 300).Length == 0, "The earlier rule did not win");
            Require(first.State == RuleState.Completed && second.IsArmed, "The later rule fired on the same operation");
            Equal(rig.Ask("SYS PING;"), "OK PONG;\r\nOK PONG;\r\n");
        });
    }

    // ------------------------------------------------------------------ before and after execution

    private void RunStages()
    {
        Case(Group, "Faults before and after execution leave different traces", () =>
        {
            foreach (var (kind, answered, executed) in new[]
                     {
                         (FaultKind.DroppedRequest, false, false),
                         (FaultKind.ExecutionSuppressed, false, false),
                         (FaultKind.ExecutionWithoutResponse, false, true),
                         (FaultKind.DroppedResponse, false, true),
                         (FaultKind.ResponseWithoutExecution, true, false),
                     })
            {
                using var rig = FaultRig.Binary();
                rig.Arm(kind);
                byte[] reply = rig.Request(LedSet, LedSetPayload(4, Green), answered ? 800 : 300);

                Equal($"{kind} answered={!Silent(reply)}", $"{kind} answered={answered}");
                if (answered) Equal(Frames.Single(reply).Command, Ack);
                Equal($"{kind} executed={rig.B.Snapshot().Cells[4].On}", $"{kind} executed={executed}");

                var codes = rig.Faults.Events.All().Select(entry => entry.Code).ToList();
                bool decoded = codes.Contains("DECODE_SUCCESS");
                Equal($"{kind} decoded={decoded}", $"{kind} decoded={kind != FaultKind.DroppedRequest}");
                if (kind == FaultKind.DroppedResponse || kind == FaultKind.ExecutionWithoutResponse)
                    Require(codes.Contains("TX_SUPPRESSED") || codes.Contains("FAULT_APPLIED"), $"{kind} left no trace of the lost reply");
            }
        });

        Case(Group, "Delayed execution answers now and takes effect later, on the same operation", () =>
        {
            using var rig = FaultRig.Binary();
            rig.Arm(FaultKind.ExecutionDelayed, spec => spec with { DelayMs = 400 });

            var clock = Stopwatch.StartNew();
            var reply = Frames.Single(rig.Request(LedSet, LedSetPayload(3, Green)));
            Equal(reply.Command, Ack);
            Require(clock.ElapsedMilliseconds < 350 && !rig.B.Snapshot().Cells[3].On, "The LED changed before the delay");
            long operation = rig.Faults.Operations;

            Thread.Sleep(700);
            Require(rig.B.Snapshot().Cells[3].On, "The delayed execution never took effect");
            Require(rig.EventsFor(operation).Any(entry => entry.Kind == FaultEventKind.ExecutionCompleted && entry.Detail.Contains("delayed")),
                "The late execution is not correlated to its request");
        });

        Case(Group, "Partial execution reaches only the first LEDs of a multi-LED command", () =>
        {
            using var rig = FaultRig.Binary();
            rig.Arm(FaultKind.PartialExecution, spec => spec with { Bytes = 3 });

            Require(Frames.Single(rig.Request(LedSet, LedSetPayload(9, Green))).Command == Ack, "LED_SET was not answered");
            Require(rig.B.Snapshot().Cells[9].On, "A single-LED command was cut by a partial execution rule");

            Equal(Frames.Single(rig.Request(SetAll, [0xFF, 0x00, 0x00, 0xFF, 0, 0])).Command, Ack);
            var lit = rig.B.Snapshot().Cells.Select((cell, index) => (cell, index)).Where(item => item.cell.Color.R == 0xFF).Select(item => item.index);
            Equal(string.Join(',', lit), "0,1,2");
        });
    }

    // ------------------------------------------------------------------ binary protocol

    private void RunBinaryProtocol()
    {
        Case(Group, "Inbound corruption is rejected by the board's own parser, which then recovers", () =>
        {
            foreach (var kind in new[] { FaultKind.InvalidCrc, FaultKind.PayloadCorruption })
            {
                using var rig = FaultRig.Binary();
                rig.Arm(kind, spec => spec with { Direction = FaultDirection.Inbound, Command = "LED_SET" });

                var rejected = Frames.Single(rig.Request(LedSet, LedSetPayload(2, Green), sequence: 0x21));
                Require(rejected.CrcOk && rejected.Command == Nak && rejected.Payload.SequenceEqual(new byte[] { 0x00, 0x05 }),
                    $"{kind}: expected NAK cmd=0 BAD_CHECKSUM, got {Convert.ToHexString(rejected.Payload)}");
                Equal(rejected.Sequence, (byte)0x21);
                Require(!rig.B.Snapshot().Cells[2].On, $"{kind}: the corrupted frame was executed");

                Equal(Frames.Single(rig.Request(LedSet, LedSetPayload(2, Green))).Command, Ack);
                Require(rig.B.Snapshot().Cells[2].On, $"{kind}: the board did not recover");
                Require(rig.Faults.Events.All().Any(entry => entry.Kind == FaultEventKind.DecodeFailed), $"{kind}: no DECODE_FAILED");
            }
        });

        Case(Group, "Outbound integrity faults leave the CRC stale; semantic faults recompute it", () =>
        {
            using var rig = FaultRig.Binary();
            ParsedFrame Corrupted(FaultKind kind, byte command, byte[] payload)
            {
                rig.Arm(kind);
                return Frames.Single(rig.Request(command, payload));
            }

            var crc = Corrupted(FaultKind.InvalidCrc, Ping, []);
            Require(!crc.CrcOk && crc.Command == Pong, "InvalidCrc: the CRC still matches");

            var payload = Corrupted(FaultKind.PayloadCorruption, LedSet, LedSetPayload(1, Green));
            Require(!payload.CrcOk && payload.Payload[0] == (LedSet ^ 0xFF), "PayloadCorruption: CRC updated or byte untouched");

            var value = Corrupted(FaultKind.InvalidPayloadValue, LedSet, LedSetPayload(1, Green));
            Require(value.CrcOk && value.Command == Ack && value.Payload[0] == 0xEE, "InvalidPayloadValue: CRC stale or value kept");

            var info = Frames.Single(rig.Request(GetInfo, []));
            var truncated = Corrupted(FaultKind.TruncatedFrame, GetInfo, []);
            Require(truncated.CrcOk && truncated.Length == info.Length - 1 && truncated.Payload.Length == info.Payload.Length - 1,
                "TruncatedFrame: not a valid, one-byte-shorter frame");

            var opcode = Corrupted(FaultKind.InvalidOpcode, Ping, []);
            Require(opcode.CrcOk && opcode.Command == 0xEE, "InvalidOpcode: CRC stale or opcode kept");

            rig.Arm(FaultKind.InvalidFrameLength);
            byte[] length = rig.Request(Ping, []);
            Require(length[2] == 0x01 && WireClient.Crc(length.AsSpan(2, length.Length - 4)) == (ushort)((length[^2] << 8) | length[^1]),
                "InvalidFrameLength: LEN not 1 or CRC not recomputed over it");

            rig.Arm(FaultKind.InvalidFrameBoundary);
            byte[] boundary = rig.Request(Ping, []);
            Require(boundary[0] == 0xA5 && boundary[1] == 0xA5 && Frames.Parse(boundary).Count == 0, "InvalidFrameBoundary: sync still found");

            rig.Arm(FaultKind.Desynchronization);
            byte[] desync = rig.Request(Ping, []);
            Require(desync.AsSpan(0, 3).SequenceEqual(new byte[] { 0xA5, 0x5A, 0xFF }), "Desynchronization: no false sync ahead");
            Equal(Frames.Single(desync[3..]).Command, Pong);

            Equal(Frames.Single(rig.Request(Ping, [])).Command, Pong);
        });

        Case(Group, "Concatenated frames go out in one chunk with the next reply, or after the hold time", () =>
        {
            using var rig = FaultRig.Binary();
            rig.Arm(FaultKind.ConcatenatedFrames, spec => spec with { DelayMs = 2000 });

            rig.Client.Send(WireClient.Frame(1, Ping, []));
            Require(Silent(rig.Client.Collect(250)), "The held reply went out on its own");
            rig.Client.Send(WireClient.Frame(2, Ping, []));
            var both = Frames.Parse(rig.Client.Collect());
            Equal(string.Join(',', both.Select(frame => frame.Sequence)), "1,2");

            rig.Arm(FaultKind.ConcatenatedFrames, spec => spec with { DelayMs = 200 });
            rig.Client.Send(WireClient.Frame(3, Ping, []));
            Equal(Frames.Single(rig.Client.Collect(800)).Sequence, (byte)3);
        });

        Case(Group, "LED on-time faults: premature timeout and ignored timeout", () =>
        {
            using var rig = FaultRig.Binary();
            rig.Arm(FaultKind.PrematureTimeout, spec => spec with { Target = FaultTarget.Led(5), CutoffMs = 100 });
            rig.Arm(FaultKind.LedTimeoutIgnored, spec => spec with { Target = FaultTarget.Led(6) });

            rig.Request(LedSet, LedSetPayload(5, Green, 3000));
            rig.Request(LedSet, LedSetPayload(6, [0xFF, 0x80, 0x00, 0xFF], 150));
            Thread.Sleep(350);

            var snapshot = rig.B.Snapshot();
            Require(snapshot.Cells[5].On && !snapshot.EffectiveCells[5].On, "LED 5 should be requested on, effectively off early");
            Require(!snapshot.Cells[6].On && snapshot.EffectiveCells[6].On && snapshot.EffectiveCells[6].Color.R == 0xFF,
                "LED 6 should have timed out in the registers but kept shining");

            var state = Frames.Single(rig.Request(GetState, [])).Payload;
            Require(state[5 * 7] == 1 && state[6 * 7] == 0, "GET_STATE must report the registers, not what the LEDs show");

            rig.Request(LedClear, [6]);
            Require(!rig.B.Snapshot().EffectiveCells[6].On, "An explicit clear must still turn the LED off");
        });
    }

    // ------------------------------------------------------------------ ASCII protocol

    private void RunAsciiProtocol()
    {
        Case(Group, "ASCII reply faults damage real replies in their documented way", () =>
        {
            using var rig = FaultRig.Ascii();
            string Corrupted(FaultKind kind, string statement, Func<FaultRuleSpec, FaultRuleSpec>? configure = null)
            {
                rig.Arm(kind, configure);
                return rig.Ask(statement);
            }

            Equal(Corrupted(FaultKind.MalformedResponse, "SYS PING;"), "OK ;PONG;\r\n");
            Equal(Corrupted(FaultKind.TruncatedResponse, "SYS PING;", spec => spec with { Bytes = 4 }), "OK P;\r\n");
            Equal(Corrupted(FaultKind.MissingDelimiter, "SYS PING;"), "OK PONG");
            Equal(Convert.ToHexString(Encoding.Latin1.GetBytes(Corrupted(FaultKind.InvalidEncoding, "SYS PING;"))),
                Convert.ToHexString([.. "OK "u8, 0xFF, 0xFE, .. "PONG;\r\n"u8]));
            Equal(Corrupted(FaultKind.UnexpectedResponse, "LIGHT[0] #FF0000FF true;"), "OK PONG;\r\n");
            Equal(Corrupted(FaultKind.InvalidResponseToken, "SYS PING;"), "0K PONG;\r\n");
            Require(Corrupted(FaultKind.InvalidResponseToken, "NOPE;").StartsWith("3RR UNKNOWN_CMD ", StringComparison.Ordinal),
                "An error reply's token was not garbled");

            string garbage = Corrupted(FaultKind.TrailingGarbage, "SYS PING;", spec => spec with { Seed = 7 });
            Require(garbage.StartsWith("OK PONG;\r\n", StringComparison.Ordinal) && garbage.Length == "OK PONG;\r\n".Length + 6
                && !garbage[10..].Contains(';'), $"TrailingGarbage: '{garbage}'");

            // A reply without fields leaves the rule armed for one that has them.
            var field = rig.Arm(FaultKind.InvalidFieldValue);
            Equal(rig.Ask("SYS PING;"), "OK PONG;\r\n");
            Require(field.IsArmed, "InvalidFieldValue was used up by a reply without fields");
            Equal(rig.Ask("SYS ID;"), "OK PCB-A ASCII/1.1 LIGHTS=x? LCD=27x8x0 PANEL=0x0;\r\n");

            Equal(rig.Ask("SYS PING;"), "OK PONG;\r\n");
        });

        Case(Group, "PCB-A full and simplified answer the shared protocol identically", () =>
        {
            using var simplified = FaultRig.Ascii();
            var fullDevice = new PcbADevice(new LogSink());
            using var fullHost = new PcbHost(fullDevice, 0, "fault-tests-full") { Kind = PortKind.Tcp };
            fullHost.PowerOn();
            using var full = new RawClient(new Uri(fullHost.Endpoint).Port);

            string[] statements =
            [
                "LIGHT[3] #00FF00FF true;", "LIGHT[16] #00FF00FF true;", "LIGHT[0] #FF0000FF false 10;",
                "LCD TEXT<hello>;", "LCD SHOW;", "LCD CLR;", "LCD SAVE<0, slot>;", "LCD LOAD<0>;",
                "LCD LOAD<9>;", "LCD SAVE<x>;", "PANEL POINT<1, 1, 0xFFFFFFFF>;", "PANEL RECT<0, 0, 1, 1, bad>;",
                "PANEL CLR trailing;", "SYS PING;", "SYS RESET;", "NOPE;",
            ];
            foreach (string statement in statements)
                Equal($"{statement} -> {simplified.Ask(statement).TrimEnd()}", $"{statement} -> {full.SendAndRead(statement).TrimEnd()}");
        });

        Case(Group, "NO-OP commands are reported as COMMAND_NOOP and never as an execution", () =>
        {
            using var rig = FaultRig.Ascii();
            var blank = rig.Arm(FaultKind.LcdBlank);

            foreach (string noop in new[] { "LCD SAVE<0, kept>;", "LCD LOAD<0>;", "PANEL POINT<1, 1, 0xFFFFFFFF>;" })
            {
                Equal(rig.Ask(noop), "OK;\r\n");
                var codes = rig.CodesFor(rig.Faults.Operations);
                Require(codes.Contains("COMMAND_NOOP") && !codes.Contains("EXECUTION_COMPLETED"), $"{noop}: {string.Join(',', codes)}");
            }
            Require(blank.IsArmed, "A NO-OP on the LCD set off an LCD hardware fault");

            Equal(rig.Ask("LCD SHOW<shown>;"), "OK;\r\n");
            Equal(blank.State, RuleState.Completed);
            var snapshot = rig.A.Snapshot();
            Require(snapshot.LcdLines[0] == "shown" && snapshot.EffectiveLcdLines[0] == "", "LCD should be requested 'shown', effectively blank");
        });
    }

    // ------------------------------------------------------------------ hardware

    private void RunHardware()
    {
        Case(Group, "Disarming keeps an installed effect; Restore repairs it", () =>
        {
            using var rig = FaultRig.Ascii();
            var rule = rig.Arm(FaultKind.LedStuckOff, spec => spec with { Target = FaultTarget.Led(2), Mode = TriggerMode.Persistent });
            rig.Ask("LIGHT[2] #0000FFFF true;");
            rig.Ask("LIGHT[2] #0000FFFF true;");
            Require(!rig.A.Snapshot().EffectiveLights[2].On, "Stuck LED lit up");
            Equal(rule.Applications, 2L);
            Require(rig.Faults.Effects.Count == 1, "A persistent rule stacked a second effect on the same LED instead of refreshing it");

            Require(rig.Faults.Disarm(rule.Id), "Disarm failed");
            Equal(rule.State, RuleState.Cancelled);
            Require(!rig.A.Snapshot().EffectiveLights[2].On && rig.Faults.Effects.Count == 1, "Disarming repaired the LED");

            Equal(rig.Faults.Restore(FaultTarget.Led(2)), 1);
            var snapshot = rig.A.Snapshot();
            Require(snapshot.EffectiveLights[2].On && snapshot.EffectiveLights[2].Color.B == 0xFF, "Restore did not bring the LED back");
            var codes = rig.Faults.Events.All().Select(entry => entry.Code).ToList();
            Require(codes.Contains("RULE_DISARMED") && codes.Contains("EFFECT_RESTORED"), "Missing control-plane events");
        });

        Case(Group, "A long-running persistent rule keeps one effect; fires and effects are counted apart", () =>
        {
            using var rig = FaultRig.Binary();
            var rule = rig.Arm(FaultKind.LedStuckOff, spec => spec with { Target = FaultTarget.Led(2), Mode = TriggerMode.Persistent });
            for (int i = 0; i < 300; i++) rig.Client.Send(WireClient.Frame((byte)i, LedSet, LedSetPayload(2, Green)));
            rig.Client.Collect(2000, quietMs: 250);

            Equal(rule.Applications, 300L);
            Equal(rig.Faults.Effects.Count, 1);
            Equal(rig.Faults.FaultsApplied, 300L);
        });

        Case(Group, "Equivalent effects from different rules do not stack; distinct ones restore separately", () =>
        {
            using var rig = FaultRig.Ascii();
            rig.Arm(FaultKind.LedStuckOff, spec => spec with { Target = FaultTarget.Led(2) });
            rig.Arm(FaultKind.LedStuckOff, spec => spec with { Target = FaultTarget.Led(2) });
            rig.Ask("LIGHT[2] #FFFFFFFF true;");
            rig.Ask("LIGHT[2] #FFFFFFFF true;");
            Equal(rig.Faults.Effects.Count, 1);

            // Different faults on the same LED, and one on every LED: three real effects.
            rig.Arm(FaultKind.ColorChannelFailure, spec => spec with { Target = FaultTarget.Led(2), Channel = ColorChannel.Red });
            rig.Arm(FaultKind.BrightnessMismatch, spec => spec with { Target = FaultTarget.AllLeds, Percent = 50 });
            rig.Ask("LIGHT[2] #FFFFFFFF true;");
            rig.Ask("LIGHT[2] #FFFFFFFF true;");
            Equal(rig.Faults.Effects.Count, 3);

            // Restoring LED 2 repairs what was installed on LED 2, not the all-LED fault.
            Equal(rig.Faults.Restore(FaultTarget.Led(2)), 2);
            var dimmed = rig.A.Snapshot().EffectiveLights[2];
            Require(dimmed.On && dimmed.Color.Packed == 0xFFFFFF7F, $"Expected the all-LED fault alone, got {dimmed.Color}");

            var leds = rig.Faults.Effects.Single();
            Require(rig.Faults.RestoreEffect(leds.Id) && rig.Faults.Effects.Count == 0, "Restoring one effect by id failed");
            Equal(rig.A.Snapshot().EffectiveLights[2].Color.Packed, 0xFFFFFFFFu);
        });

        Case(Group, "LED hardware faults shape the effective colour only", () =>
        {
            using var rig = FaultRig.Ascii();
            rig.Arm(FaultKind.LedStuckOn, spec => spec with { Target = FaultTarget.Led(0), Color = 0xFF000080 });
            rig.Arm(FaultKind.ColorChannelFailure, spec => spec with { Target = FaultTarget.Led(1), Channel = ColorChannel.Green });
            rig.Arm(FaultKind.IncorrectColor, spec => spec with { Target = FaultTarget.Led(2) });
            rig.Arm(FaultKind.BrightnessMismatch, spec => spec with { Target = FaultTarget.Led(3), Percent = 50 });
            for (int i = 0; i < 4; i++) rig.Ask($"LIGHT[{i}] #10203040 {(i == 0 ? "false" : "true")};");

            var snapshot = rig.A.Snapshot();
            Require(snapshot.EffectiveLights[0].On && snapshot.EffectiveLights[0].Color.Packed == 0xFF000080, "Stuck-on LED");
            Equal(snapshot.EffectiveLights[1].Color.Packed, 0x10003040u);
            Equal(snapshot.EffectiveLights[2].Color.Packed, 0x30102040u);
            Equal(snapshot.EffectiveLights[3].Color.Packed, 0x10203020u);
            Require(snapshot.Lights.Take(4).All(light => light.Color.Packed == 0x10203040), "A hardware fault changed the requested state");
        });

        Case(Group, "An intermittent LED drops out for half of each period", () =>
        {
            using var rig = FaultRig.Ascii();
            rig.Arm(FaultKind.IntermittentLed, spec => spec with { Target = FaultTarget.Led(4), PeriodMs = 120 });
            rig.Ask("LIGHT[4] #FFFFFFFF true;");
            Require(rig.A.IsAnimating, "A blinking LED must keep the view repainting");

            var seen = new HashSet<bool>();
            for (int i = 0; i < 24; i++)
            {
                seen.Add(rig.A.Snapshot().EffectiveLights[4].On);
                Thread.Sleep(17);
            }
            Require(seen.Count == 2, "The LED never changed state");
        });

        Case(Group, "LCD faults: frozen glass, and corruption that replays exactly from its seed", () =>
        {
            using var rig = FaultRig.Ascii();
            rig.Ask("LCD SHOW<first>;");
            rig.Arm(FaultKind.LcdFrozen);
            rig.Ask("LCD SHOW<second>;");
            var frozen = rig.A.Snapshot();
            Require(frozen.LcdLines[0] == "second" && frozen.EffectiveLcdLines[0] == "first", "Frozen LCD");
            rig.Faults.Restore();
            Equal(rig.A.Snapshot().EffectiveLcdLines[0], "second");

            string Corrupt()
            {
                using var other = FaultRig.Ascii();
                other.Arm(FaultKind.LcdCharacterCorruption, spec => spec with { Seed = 3, Percent = 50 });
                other.Ask("LCD SHOW<THE QUICK BROWN FOX JUMPS\\nOVER THE LAZY DOG>;");
                var lines = other.A.Snapshot().EffectiveLcdLines;
                Equal(other.A.Snapshot().LcdLines[0], "THE QUICK BROWN FOX JUMPS");
                return string.Join('|', lines);
            }
            string once = Corrupt(), again = Corrupt();
            Require(once == again && once != "THE QUICK BROWN FOX JUMPS|OVER THE LAZY DOG|||||| ", $"Corruption is not reproducible: {once} vs {again}");
            Require(once.Split('|')[0] != "THE QUICK BROWN FOX JUMPS", "Nothing was corrupted");
        });

        Case(Group, "Board reset loses the command and the state; power loss goes dark until restored", () =>
        {
            using var rig = FaultRig.Binary();
            rig.Request(LedSet, LedSetPayload(1, Green));
            rig.Arm(FaultKind.BoardReset, spec => spec with { Command = "PING" });
            Require(Silent(rig.Request(Ping, [], 300)), "A resetting board answered");
            Require(!rig.B.Snapshot().Cells[1].On, "Reset kept LED state");
            Equal(Frames.Single(rig.Request(Ping, [])).Command, Pong);

            rig.Request(LedSet, LedSetPayload(2, Green));
            rig.Arm(FaultKind.PowerLoss, spec => spec with { Command = "PING" });
            Require(Silent(rig.Request(Ping, [], 300)), "The board answered as it lost power");
            var dark = rig.B.Snapshot();
            Require(dark.Cells[2].On && dark.EffectiveCells.All(cell => !cell.On), "Unpowered board still lit");
            Require(Silent(rig.Request(Ping, [], 300)), "An unpowered board answered");

            rig.Faults.Restore();
            Require(!rig.B.Snapshot().Cells[2].On, "Power came back without a reboot");
            Equal(Frames.Single(rig.Request(Ping, [])).Command, Pong);
        });
    }

    // ------------------------------------------------------------------ transport

    private void RunTransport()
    {
        Case(Group, "Connection loss drops the link; reconnection works once the link is back", () =>
        {
            using var rig = FaultRig.Ascii();
            rig.Arm(FaultKind.ConnectionLost);
            rig.Client.Send("SYS PING;");
            Require(rig.Client.WaitClosed(), "The link was not dropped");
            Equal(rig.Reconnect().SendAndRead("SYS PING;"), "OK PONG;\r\n");

            rig.Arm(FaultKind.ConnectionLost, spec => spec with { EffectDurationMs = 60_000 });
            rig.Client.Send("SYS PING;");
            Require(rig.Client.WaitClosed(), "The link was not dropped");
            Require(rig.Reconnect().WaitClosed(), "A new connection got through a link that is down");

            rig.Faults.Restore();
            Equal(rig.Reconnect().SendAndRead("SYS PING;"), "OK PONG;\r\n");
            Require(rig.Faults.Events.All().Count(entry => entry.Kind == FaultEventKind.ConnectionChanged) >= 6, "Connection changes not reported");
        });

        Case(Group, "An offline board keeps the link but answers nothing until restored", () =>
        {
            using var rig = FaultRig.Binary();
            rig.Arm(FaultKind.DeviceOffline);
            Require(Silent(rig.Request(Ping, [], 300)) && Silent(rig.Request(Ping, [], 300)) && !rig.Client.Closed, "Offline board");
            rig.Faults.Restore();
            Equal(Frames.Single(rig.Request(Ping, [])).Command, Pong);
        });

        Case(Group, "TX faults: delayed, partial, fragmented and duplicated replies", () =>
        {
            using var rig = FaultRig.Ascii();
            rig.Arm(FaultKind.DelayedResponse, spec => spec with { DelayMs = 300 });
            var clock = Stopwatch.StartNew();
            Equal(rig.Ask("SYS PING;", 1500), "OK PONG;\r\n");
            Require(clock.ElapsedMilliseconds >= 280, $"Reply came after {clock.ElapsedMilliseconds} ms");

            rig.Arm(FaultKind.PartialTransmission, spec => spec with { Bytes = 3 });
            Equal(rig.Ask("SYS PING;"), "OK ");

            rig.Arm(FaultKind.FragmentedTransmission, spec => spec with { Bytes = 2, DelayMs = 20 });
            Equal(rig.Ask("SYS PING;"), "OK PONG;\r\n");

            rig.Arm(FaultKind.DuplicateResponse);
            Equal(rig.Ask("SYS PING;"), "OK PONG;\r\nOK PONG;\r\n");

            Equal(rig.Ask("SYS PING;"), "OK PONG;\r\n");
        });

        Case(Group, "Noise ahead of a request: ASCII sees a broken statement, binary resynchronises", () =>
        {
            using var ascii = FaultRig.Ascii();
            ascii.Arm(FaultKind.NoiseInjection, spec => spec with { Bytes = 4, Seed = 1 });
            Require(ascii.Ask("SYS PING;").StartsWith("ERR ", StringComparison.Ordinal), "Noise did not break the statement");
            Equal(ascii.Ask("SYS PING;"), "OK PONG;\r\n");

            using var binary = FaultRig.Binary();
            binary.Arm(FaultKind.NoiseInjection, spec => spec with { Bytes = 16, Seed = 1 });
            var frames = Frames.Parse(binary.Request(Ping, []));
            Require(frames.Count >= 1 && frames[^1].Command == Pong, "The board did not find the frame after the noise");
            Require(binary.B.Snapshot().DiscardedBytes > 0, "Noise was not discarded as noise");
        });

        Case(Group, "An intermittent link loses the same chunks for the same seed", () =>
        {
            string Pattern()
            {
                using var rig = FaultRig.Binary();
                rig.Arm(FaultKind.IntermittentConnection, spec => spec with { Mode = TriggerMode.Persistent, Percent = 50, Seed = 11 });
                return new string([.. Enumerable.Range(0, 10).Select(_ => Silent(rig.Request(Ping, [], 250)) ? '-' : 'P')]);
            }
            string once = Pattern(), again = Pattern();
            Equal(again, once);
            Require(once.Contains('-') && once.Contains('P'), $"50% loss should both drop and pass: {once}");
        });
    }

    // ------------------------------------------------------------------ telemetry

    private void RunTelemetry()
    {
        Case(Group, "A healthy board reports the whole pipeline, with no fault events", () =>
        {
            using var rig = FaultRig.Binary();
            Equal(Frames.Single(rig.Request(LedSet, LedSetPayload(0, Green))).Command, Ack);
            Equal(string.Join(',', rig.CodesFor(rig.Faults.Operations)), "DECODE_SUCCESS,COMMAND_DISPATCHED,EXECUTION_COMPLETED,TX_SENT");

            var all = rig.Faults.Events.All();
            Require(all.Any(entry => entry.Code == "RX_RECEIVED") && all.Any(entry => entry.Code == "CONNECTION_CHANGED"), "RX/connection events");
            Require(all.All(entry => !entry.Injected), "A healthy board reported injected faults");
        });

        Case(Group, "Events of one faulted operation are correlated and export as JSON Lines", () =>
        {
            using var rig = FaultRig.Ascii();
            var rule = rig.Arm(FaultKind.DroppedResponse);
            rig.Ask("LIGHT[5] #FFFFFFFF true;", 300);
            long operation = rig.Faults.Operations;

            Equal(string.Join(',', rig.CodesFor(operation)),
                "DECODE_SUCCESS,COMMAND_DISPATCHED,EXECUTION_COMPLETED,FAULT_MATCHED,FAULT_APPLIED,RULE_CONSUMED,TX_SUPPRESSED");
            Require(rig.EventsFor(operation).Where(entry => entry.Injected).All(entry => entry.RuleId == rule.Id), "Fault events not tied to their rule");

            var writer = new StringWriter();
            FaultEventLog.Export(rig.Faults.Events.All(), writer);
            var lines = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Require(lines.Length >= 8, "Too few exported events");
            foreach (string line in lines)
            {
                using var json = JsonDocument.Parse(line);
                Require(json.RootElement.TryGetProperty("Code", out _) && json.RootElement.TryGetProperty("Operation", out _), "Missing fields");
            }
        });

        Case(Group, "The event log is bounded and keeps the newest events", () =>
        {
            using var rig = FaultRig.Binary();
            var log = rig.Faults.Events;
            int capacity = log.Capacity;
            for (int i = 0; i < capacity / 3 + 50; i++) rig.Client.Send(WireClient.Frame((byte)i, Ping, []));
            rig.Client.Collect(1500, quietMs: 300);
            var all = log.All();
            Require(all.Count == capacity && all[^1].Sequence == log.LastSequence && all[0].Sequence == log.LastSequence - capacity + 1,
                $"Log kept {all.Count} of {log.LastSequence} events; expected the newest {capacity}");
        });
    }

    private static void Throws<T>(Action action, string message) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidDataException(message);
    }
}
