using NekoPcbEmulator.Core.Faults;

namespace NekoPcbEmulator.ProtocolTests;

/// <summary>
/// The three demonstration scenarios, end to end and headless. Each is a regular case; with
/// <c>--fault-scenarios</c> they run alone and narrate every step.
/// </summary>
internal sealed class FaultScenarioCases(bool narrate) : CaseRunner
{
    private const string Group = "Scenario";

    private void Say(string text)
    {
        if (narrate) Console.WriteLine("    · " + text);
    }

    public void Run()
    {
        Case(Group, "A — physical hardware fault on PCB-A simplified (LedStuckOff)", () =>
        {
            using var rig = FaultRig.Ascii();

            Equal(rig.Ask("LIGHT[7] #00FF00FF true;"), "OK;\r\n");
            var normal = rig.A.Snapshot();
            Require(normal.Lights[7].On && normal.EffectiveLights[7].On, "LED 7 did not light normally");
            Say("1. LIGHT[7] green -> OK; requested ON green, effective ON green");

            var rule = rig.Arm(FaultKind.LedStuckOff, spec => spec with { Target = FaultTarget.Led(7), Mode = TriggerMode.Persistent });
            Say($"2. armed {rule.Id}: {rule.Spec.Describe()}");

            Equal(rig.Ask("LIGHT[7] #00FF00FF true;"), "OK;\r\n");
            Say("3. LIGHT[7] green -> OK (the protocol has no LED feedback, so the consumer sees nothing wrong)");

            var broken = rig.A.Snapshot();
            Require(broken.Lights[7].On && !broken.EffectiveLights[7].On, "No divergence between requested and effective");
            Say($"4. requested {(broken.Lights[7].On ? "ON" : "OFF")} {broken.Lights[7].Color}, effective {(broken.EffectiveLights[7].On ? "ON" : "OFF")}: hardware fault active");

            rig.Faults.Disarm(rule.Id);
            Require(!rig.A.Snapshot().EffectiveLights[7].On, "Disarming alone repaired the LED");
            Equal(rig.Faults.Restore(FaultTarget.Led(7)), 1);
            Say("5. rule disarmed (LED still broken), then LED 7 restored");

            Equal(rig.Ask("LIGHT[7] #0000FFFF true;"), "OK;\r\n");
            var repaired = rig.A.Snapshot();
            Require(repaired.EffectiveLights[7].On && repaired.EffectiveLights[7].Color.B == 0xFF, "LED 7 did not recover");
            Say("6. LIGHT[7] blue -> effective ON blue: normal operation");
        });

        Case(Group, "B — binary protocol integrity on PCB-B (InvalidCrc, inbound and outbound)", () =>
        {
            using var rig = FaultRig.Binary();
            byte[] set = [3, 0x00, 0xFF, 0x00, 0xFF, 0, 0];

            Equal(Frames.Single(rig.Request(0x01, set)).Command, (byte)0x80);
            Say("1. LED_SET 3 -> ACK");

            rig.Arm(FaultKind.InvalidCrc, spec => spec with { Direction = FaultDirection.Inbound, Command = "LED_SET" });
            Say("2. armed InvalidCrc, inbound: the request's CRC is damaged just before the board checks it");

            var rejected = Frames.Single(rig.Request(0x01, [4, 0xFF, 0x00, 0x00, 0xFF, 0, 0]));
            Require(rejected.Command == 0x81 && rejected.Payload[0] == 0x00 && rejected.Payload[1] == 0x05, "Not rejected as BAD_CHECKSUM");
            Require(!rig.B.Snapshot().Cells[4].On, "The corrupted frame was executed");
            Say("3-4. LED_SET 4 -> NAK cmd=0x00 BAD_CHECKSUM from the board's own parser; LED 4 untouched");

            Equal(Frames.Single(rig.Request(0x01, [4, 0xFF, 0x00, 0x00, 0xFF, 0, 0])).Command, (byte)0x80);
            Require(rig.B.Snapshot().Cells[4].On, "No recovery");
            Say("5-6. LED_SET 4 again -> ACK, LED 4 on: the parser recovered");

            rig.Arm(FaultKind.InvalidCrc);
            var stale = Frames.Single(rig.Request(0x10, []));
            Require(!stale.CrcOk, "Outbound CRC not damaged");
            Equal(Frames.Single(rig.Request(0x10, [])).CrcOk, true);
            Say("outbound: PONG arrives with a stale CRC (the consumer must reject it); the next PONG is clean");

            var decode = rig.Faults.Events.All().Select(entry => entry.Code).Where(code => code.StartsWith("DECODE", StringComparison.Ordinal));
            Require(decode.Contains("DECODE_FAILED") && decode.Contains("DECODE_SUCCESS"), "Telemetry missing the rejection");
        });

        Case(Group, "C — communication recovery (ConnectionLost with the link down for a while)", () =>
        {
            using var rig = FaultRig.Ascii();
            Equal(rig.Ask("SYS PING;"), "OK PONG;\r\n");
            Say("1. SYS PING -> OK PONG");

            rig.Arm(FaultKind.ConnectionLost, spec => spec with { Command = null, EffectDurationMs = 1200 });
            Say("2. armed ConnectionLost, link down for 1200 ms once it drops");

            rig.Client.Send("SYS PING;");
            Require(rig.Client.WaitClosed(), "The link stayed up");
            Say("3. SYS PING -> the board hangs up");

            Require(rig.Reconnect().WaitClosed(), "A connection got through while the link was down");
            Say("4. reconnecting right away fails: the link is still down");

            // The consumer's recovery: retry with a backoff until the link is back.
            string reply = "";
            int attempts = 0;
            for (; attempts < 20 && reply != "OK PONG;\r\n"; attempts++)
            {
                Thread.Sleep(200);
                reply = rig.Reconnect().SendAndRead("SYS PING;", 400);
            }
            Equal(reply, "OK PONG;\r\n");
            Say($"5-6. retrying every 200 ms: the link came back by itself after its effect duration, attempt {attempts} -> OK PONG");
        });
    }
}
