using NekoPcbEmulator.Core.Devices.PcbA;

namespace NekoPcbEmulator.ProtocolTests;

/// <summary>
/// PCB-A in its simplified build: 27x8 LCD, no memory slots, no pixel panel. The protocol is
/// the same as the full build's, so these cases cover what differs: the reported geometry, the
/// bigger LCD, and the slot and panel commands being validated exactly as before but having no
/// effect. Runs against an isolated in-process host only.
/// </summary>
internal sealed class SimplifiedCases(WireClient a, PcbADevice device) : CaseRunner
{
    private const string Group = "A simplified";

    public void Run()
    {
        Case(Group, "SYS ID reports the 27x8 LCD with no slots and no panel", () =>
        {
            A("SYS RESET;");
            A("SYS ID;", "OK PCB-A ASCII/1.1 LIGHTS=16 LCD=27x8x0 PANEL=0x0");
            Require(device.Simplified, "Device is not in the simplified build");
        });
        Case(Group, "All 16 indicators work exactly as in the full build", () =>
        {
            for (int index = 0; index < 16; index++) A($"LIGHT[{index}] 0x2040FFFF true;");
            A("LIGHT[3] #20FF60FF true 250;");
            ErrorA("LIGHT[16] 0xFFFFFFFF true;", "RANGE");
            ErrorA("LIGHT[0] 0xFF2020FF false 250;", "BAD_ARGS");
            Require(device.Snapshot().Lights.All(light => light.On), "Not every LED is on");
        });
        Case(Group, "LCD TEXT stages without touching the glass; CLR preserves staging; SHOW restores it", () =>
        {
            A("LCD CLR;");
            A("LCD TEXT<BOOT OK>;");
            Require(device.Snapshot().LcdLines.All(line => line.Length == 0), "LCD TEXT reached the glass before SHOW");
            A("LCD SHOW;");
            Equal(device.Snapshot().LcdLines[0], "BOOT OK");
            A("LCD CLR;");
            var cleared = device.Snapshot();
            Require(cleared.LcdLines.All(line => line.Length == 0), "LCD CLR did not clear the display");
            Equal(cleared.LcdLoaded, "BOOT OK");
            A("LCD SHOW;");
            Equal(device.Snapshot().LcdLines[0], "BOOT OK");
        });
        Case(Group, "LCD SHOW<text> puts text on the glass in one step and stages it", () =>
        {
            A("LCD CLR;");
            A(@"LCD SHOW<  direct\nsecond line\; ok>;");
            var shown = device.Snapshot();
            Require(shown.LcdLines.Take(2).SequenceEqual(new[] { "  direct", "second line; ok" }), "LCD SHOW<text> did not reach the glass");
            Equal(shown.LcdLoaded, "  direct\nsecond line; ok");
            A("LCD CLR;");
            A("LCD SHOW;");
            Equal(device.Snapshot().LcdLines[0], "  direct");
            A("LCD SHOW <spaced>;");
            Equal(device.Snapshot().LcdLines[0], "spaced");
        });
        Case(Group, "LCD SHOW<text> rejects an unclosed block and trailing input", () =>
        {
            ErrorA("LCD SHOW<unclosed;", "SYNTAX");
            ErrorA("LCD SHOW<text> extra;", "SYNTAX");
            ErrorA("LCD SHOW extra;", "SYNTAX");
            Equal(device.Snapshot().LcdLines[0], "spaced");
        });
        Case(Group, "LCD wraps at 27 columns and clips after eight rows", () =>
        {
            A(@"LCD TEXT<123456789012345678901234567X\nrow3\nrow4\nrow5\nrow6\nrow7\nrow8\nclipped>;");
            A("LCD SHOW;");
            Require(device.Snapshot().LcdLines.SequenceEqual(new[]
            {
                "123456789012345678901234567", "X", "row3", "row4", "row5", "row6", "row7", "row8",
            }), "LCD wrap or row clipping is wrong");
        });
        Case(Group, "LCD SAVE and LOAD are no-ops: staging, glass, and slots stay as they were", () =>
        {
            A("LCD TEXT<staged>;");
            A("LCD SHOW;");
            long version = device.StateVersion;
            A("LCD SAVE<0, other text>;");
            A("LCD LOAD<0>;");
            A("LCD SAVE<4>;");
            A("LCD LOAD<4>;");
            var snapshot = device.Snapshot();
            Equal(device.StateVersion, version);
            Equal(snapshot.LcdLoaded, "staged");
            Equal(snapshot.LcdLines[0], "staged");
            Require(snapshot.LcdSlots.All(slot => slot.Length == 0), "A slot was written");
        });
        Case(Group, "LCD SAVE and LOAD keep the full build's validation", () =>
        {
            ErrorA("LCD LOAD<7>;", "RANGE");
            ErrorA("LCD SAVE<-1, invalid>;", "RANGE");
            ErrorA("LCD LOAD<bad>;", "BAD_ARGS");
            ErrorA("LCD SAVE<>;", "BAD_ARGS");
            ErrorA("LCD LOAD 0;", "SYNTAX");
        });
        Case(Group, "PANEL commands are accepted as no-ops and never light a pixel", () =>
        {
            A("PANEL CLR;");
            A("PANEL CLR<0x0A1830FF>;");
            A("PANEL POINT<10, 20, 0xFF0000FF>;");
            A("PANEL POINT<11 20 #00FF00FF>;");
            A("PANEL LINE<0, 0, 359, 119, 0xFFFFFF80>;");
            A("PANEL RECT<0, 0, 3, 3, 0xFFFFFFFF, true>;");
            A("PANEL RECT<0, 0, 3, -1, 0xFFFFFFFF, true>;");
            Equal(Stats()["LIT"], 0L);
            Equal(device.Snapshot().LitPixels, 0);
        });
        Case(Group, "PANEL keeps the full build's validation", () =>
        {
            ErrorA("PANEL POINT<0, 0>;", "BAD_ARGS");
            ErrorA("PANEL LINE<bad, 0, 1, 1, 0xFFFFFFFF>;", "BAD_ARGS");
            ErrorA("PANEL RECT<0, 0, 1, 1, bad>;", "BAD_ARGS");
            ErrorA("PANEL RECT<0, 0, 1, 1, 0xFFFFFFFF, maybe>;", "BAD_ARGS");
            ErrorA("PANEL CLR trailing;", "SYNTAX");
        });
        Case(Group, "PANEL commands leave the LEDs and the LCD untouched", () =>
        {
            A("LIGHT[2] #FF8000FF true;");
            A("LCD TEXT<keep me>;");
            A("LCD SHOW;");
            long version = device.StateVersion;
            A("PANEL CLR<0x0000FFFF>;");
            A("PANEL RECT<0, 0, 360, 120, 0xFFFFFFFF, true>;");
            var snapshot = device.Snapshot();
            Equal(device.StateVersion, version);
            Require(snapshot.Lights[2].On && snapshot.Lights[2].Color.Packed == 0xFF8000FF, "PANEL changed an LED");
            Equal(snapshot.LcdLines[0], "keep me");
        });
        Case(Group, "SYS RESET clears LEDs, LCD screen, and staging", () =>
        {
            A("SYS RESET;");
            var snapshot = device.Snapshot();
            Require(snapshot.Lights.All(light => !light.On && light.Color.Packed == 0)
                && !device.IsAnimating
                && snapshot.LcdLines.All(line => line.Length == 0)
                && snapshot.LcdLoaded.Length == 0, "Reset left peripheral state behind");
            Equal(Stats()["CMD"], 1L);
        });
        Case(Group, "Switching builds resets the board, changes the geometry, and gates LCD SHOW<text>", () =>
        {
            A("LIGHT[0] #FF0000FF true;");
            device.SetSimplified(false);
            A("SYS ID;", "OK PCB-A ASCII/1.1 LIGHTS=16 LCD=20x4x5 PANEL=360x120");
            ErrorA("LCD SHOW<text>;", "SYNTAX");
            Require(!device.Snapshot().Lights[0].On, "Switching builds kept LED state");
            A("PANEL POINT<0, 0, 0xFFFFFFFF>;");
            Equal(Stats()["LIT"], 1L);
            device.SetSimplified(true);
            A("SYS ID;", "OK PCB-A ASCII/1.1 LIGHTS=16 LCD=27x8x0 PANEL=0x0");
            Equal(Stats()["LIT"], 0L);
        });
        Case(Group, "No unsolicited or duplicate responses remain", () =>
        {
            Thread.Sleep(40);
            Require(!a.HasData, "Extra response bytes remain");
        });
    }

    private void A(string command, string expected = "OK")
    {
        a.SendAscii(command);
        Equal(a.ReadAscii(), expected);
    }

    private void ErrorA(string command, string code)
    {
        a.SendAscii(command);
        string response = a.ReadAscii();
        Require(response.StartsWith("ERR " + code + " ", StringComparison.Ordinal), $"Expected ERR {code}, received {response}");
    }

    private Dictionary<string, long> Stats()
    {
        a.SendAscii("SYS STAT;");
        string response = a.ReadAscii();
        Require(response.StartsWith("OK CMD=", StringComparison.Ordinal), "Invalid statistics response: " + response);
        return response.Split(' ').Skip(1).Select(item => item.Split('=')).ToDictionary(item => item[0], item => long.Parse(item[1]));
    }

    protected override void OnCaseFailed(string group) => a.Drain();
}
