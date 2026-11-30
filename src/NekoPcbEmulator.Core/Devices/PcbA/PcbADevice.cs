using System.Collections.Concurrent;
using System.Text;
using NekoPcbEmulator.Core.Faults;
using NekoPcbEmulator.Core.Transport;

namespace NekoPcbEmulator.Core.Devices.PcbA;

public sealed record PcbASnapshot(
    LedState[] Lights,
    string[] LcdLines,
    string LcdLoaded,
    string[] LcdSlots,
    int LitPixels,
    long Commands,
    long Errors,
    LedState[] EffectiveLights,
    string[] EffectiveLcdLines);

/// <summary>
/// PCB-A: a 4x4 grid of RGBA indicator LEDs and a character LCD, in one of two builds. Speaks
/// the raw ASCII protocol documented in <c>docs/protocol-a.md</c>: <c>;</c>-terminated
/// statements in, <c>OK</c>/<c>ERR</c> out.
///
/// <list type="bullet">
///   <item><b>Full</b> (default): a 20x4 LCD with five memory slots and a 360x120 RGBA pixel
///   panel.</item>
///   <item><b>Simplified</b>: a 27x8 LCD with no memory slots and no pixel panel. The commands
///   for the missing hardware (<c>PANEL ...</c>, <c>LCD SAVE</c>, <c>LCD LOAD</c>) stay on the
///   wire: they are parsed and validated exactly as in the full build, so a client gets the
///   same <c>OK</c>/<c>ERR</c>, and a valid one is simply a no-op.</item>
/// </list>
///
/// The simplified build also carries a <see cref="FaultInjector"/>: faults are injected at the
/// real pipeline stages (RX, decode, dispatch, execution, reply, TX) and every request is
/// reported as telemetry. The full build has none and runs exactly as it always has.
/// </summary>
public sealed class PcbADevice : PcbDevice
{
    public const string ProtocolVersion = "1.1";

    public const int FullLcdColumns = 20;
    public const int FullLcdRows = 4;
    public const int SimplifiedLcdColumns = 27;
    public const int SimplifiedLcdRows = 8;

    private static readonly Encoding Wire = Encoding.Latin1;

    private readonly IndicatorPanel _lights = new();
    private readonly ConcurrentDictionary<string, AsciiStatementReader> _readers = new();

    /// <summary>
    /// Serialises whole operations while faults are possible, so undoing one operation's
    /// effect can never undo another connection's.
    /// </summary>
    private readonly Lock _operationGate = new();

    private LcdPanel _lcd = null!;
    private PixelPanel? _panel;
    private FaultInjector? _faults;

    private long _commands;
    private long _errors;

    public PcbADevice(LogSink log, bool simplified = false) : base(log) => Build(simplified);

    public override string Id => "PCB-A";

    public override string DisplayName => Simplified ? "PCB-A · ASCII · simplified" : "PCB-A · ASCII";

    public override string ProtocolName => "raw ASCII";

    /// <summary>True for the simplified build: bigger LCD, no memory slots, no pixel panel.</summary>
    public bool Simplified { get; private set; }

    public int LcdColumns => _lcd.Columns;

    public int LcdRows => _lcd.Rows;

    /// <summary>Fault injection and telemetry. Only the simplified build has it; null on the full build.</summary>
    public override FaultInjector? Faults => _faults;

    public override bool IsAnimating
    {
        get
        {
            lock (Gate) if (_lights.HasPendingTimeouts()) return true;
            return _faults?.IsAnimating ?? false;
        }
    }

    /// <summary>
    /// Swaps the board for the other build. The hardware differs, so this is a full reset:
    /// LEDs, LCD, panel and counters all start clean. Meant to be called while powered off.
    /// </summary>
    public void SetSimplified(bool simplified)
    {
        lock (Gate)
        {
            if (simplified == Simplified) return;
            Build(simplified);
            _lights.Clear();
            _commands = 0;
            _errors = 0;
        }
        Log.Write(Id, LogLevel.Info, simplified ? "switched to the simplified build" : "switched to the full build");
        Touch();
    }

    private void Build(bool simplified)
    {
        Simplified = simplified;
        _lcd = simplified
            ? new LcdPanel(SimplifiedLcdColumns, SimplifiedLcdRows)
            : new LcdPanel(FullLcdColumns, FullLcdRows);
        _panel = simplified ? null : new PixelPanel();

        if (!simplified)
        {
            _faults = null;
            return;
        }

        var faults = new FaultInjector(Id, FaultBoards.Ascii, IndicatorPanel.Count);
        faults.PowerRestored += () =>
        {
            Log.Write(Id, LogLevel.Info, "power restored: the board boots with empty state");
            Reboot();
        };
        _faults = faults;
    }

    /// <summary>What a real reset or power cycle does: volatile state and half-read input are gone.</summary>
    private void Reboot()
    {
        Reset();
        foreach (var reader in _readers.Values) reader.Reset();
    }

    public override void Reset()
    {
        lock (Gate)
        {
            _lights.Clear();
            _lcd.Clear();
            _panel?.Clear(Rgba.Off);
            _commands = 0;
            _errors = 0;
        }
        Touch();
    }

    /// <summary>
    /// Requested state, as the protocol set it, and effective state, what the hardware actually
    /// shows once installed faults are applied. Identical on a healthy board.
    /// </summary>
    public PcbASnapshot Snapshot()
    {
        LedState[] lights;
        LcdSnapshot lcd;
        int lit;
        long commands, errors;

        lock (Gate)
        {
            if (_lights.ApplyTimeouts() > 0) Touch();
            lights = _lights.Snapshot();
            lcd = _lcd.Snapshot();
            lit = _panel?.LitPixelCount() ?? 0;
            commands = _commands;
            errors = _errors;
        }

        // Outside the lock: an effect ending here may power the board back up, which resets it.
        var faults = _faults;
        var effectiveLights = lights;
        var effectiveLines = lcd.Lines;
        if (faults is not null)
        {
            effectiveLights = new LedState[lights.Length];
            for (int i = 0; i < lights.Length; i++)
            {
                var (on, color) = faults.EffectiveLed(i, lights[i].On, lights[i].Color, lights[i].RemainingMs, lights[i].DurationMs, null);
                effectiveLights[i] = lights[i] with { On = on, Color = color };
            }
            effectiveLines = faults.EffectiveLcd(lcd.Lines);
        }

        return new PcbASnapshot(lights, lcd.Lines, lcd.Loaded, lcd.Slots, lit, commands, errors, effectiveLights, effectiveLines);
    }

    /// <summary>
    /// Copies the panel framebuffer as premultiplied BGRA. Kept out of the snapshot so the
    /// renderer can blit straight into a locked bitmap without a 170 KB allocation per frame.
    /// The simplified build has no panel and yields all zeros.
    /// </summary>
    public void CopyPanelTo(Span<uint> destination)
    {
        lock (Gate)
        {
            if (_panel is null) destination.Clear();
            else _panel.CopyToBgra(destination);
        }
    }

    public override void OnConnected(IPortConnection connection)
    {
        _readers[connection.Id] = new AsciiStatementReader();
        _faults?.OnConnected(connection);
    }

    public override void OnDisconnected(IPortConnection connection)
    {
        _readers.TryRemove(connection.Id, out _);
        _faults?.OnDisconnected(connection);
    }

    public override void OnReceived(IPortConnection connection, ReadOnlySpan<byte> data)
    {
        // RX transport stage. Only the simplified build has an injector.
        var faults = _faults;
        if (faults is not null)
        {
            if (!faults.OnReceive(connection, data, out byte[]? replaced)) return;
            if (replaced is not null) data = replaced;
        }

        var reader = _readers.GetOrAdd(connection.Id, static _ => new AsciiStatementReader());

        // The full build batches replies as text, exactly as before; the simplified build keeps
        // each reply's bytes and operation so the reply and TX stages can act on it.
        var response = faults is null ? new StringBuilder() : null;
        var replies = new List<(FaultOperation? Operation, byte[] Bytes)>();

        reader.Push(data, statement =>
        {
            if (statement is null)
            {
                Interlocked.Increment(ref _errors);
                Log.Write(Id, LogLevel.Warn, $"{connection.Id} statement exceeded the length limit");
                faults?.DecodeFailed(connection.Id, "statement exceeded the length limit");
                Reply(null, Error("OVERFLOW", "statement too long"));
                return;
            }

            Log.Write(Id, LogLevel.Rx, $"{connection.Id} {statement};");
            Interlocked.Increment(ref _commands);

            if (faults is null)
            {
                Reply(null, Run(statement, null));
                return;
            }

            var operation = faults.Begin(connection.Id, statement + ";", Wire.GetBytes(statement + ";"));
            if (RunWithFaults(faults, connection, statement, operation) is { } result) Reply(operation, result);
        });

        void Reply(FaultOperation? operation, string result)
        {
            if (result.StartsWith("ERR", StringComparison.Ordinal)) Interlocked.Increment(ref _errors);
            if (response is not null) Append(response, result);
            else replies.Add((operation, EncodeReply(faults!, operation, result)));
        }

        if (faults is not null)
        {
            if (replies.Count == 0) return;
            foreach (var (_, bytes) in replies)
                Log.Write(Id, LogLevel.Tx, $"{connection.Id} {FaultEventLog.Printable(bytes).Replace("\\r\\n", "")}");
            faults.Send(connection, replies);
            return;
        }

        if (response!.Length == 0) return;

        string text = response.ToString();
        foreach (string line in text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            Log.Write(Id, LogLevel.Tx, $"{connection.Id} {line}");

        connection.Send(Wire.GetBytes(text));
    }

    private string Run(string statement, FaultOperation? operation)
    {
        try
        {
            return Execute(statement, operation);
        }
        catch (Exception ex)
        {
            return Error("INTERNAL", ex.Message);
        }
    }

    /// <summary>
    /// Dispatch and execution stages. The statement always runs through the real dispatcher
    /// first, so validation, NO-OP detection and targets are the board's own; execution faults
    /// are then decided against that outcome, undoing the execution where the fault says it
    /// never happened. Returns the reply, or null when the board sends none.
    /// </summary>
    private string? RunWithFaults(FaultInjector faults, IPortConnection connection, string statement, FaultOperation operation)
    {
        lock (_operationGate)
        {
            var before = CaptureState();
            string result = Run(statement, operation);
            operation.Failed = result.StartsWith("ERR", StringComparison.Ordinal);
            faults.Dispatched(operation, result);

            if (faults.Claim(FaultStage.Dispatcher, operation) is { } hit)
            {
                byte[] reply = Wire.GetBytes(result + ";\r\n");
                switch (hit.Kind)
                {
                    case FaultKind.ExecutionSuppressed:
                        RestoreState(before);
                        faults.Applied(hit, operation, "recognised, but neither executed nor answered");
                        faults.Suppressed(connection, operation, reply, hit, "no reply: execution suppressed");
                        return null;

                    case FaultKind.ResponseWithoutExecution:
                        RestoreState(before);
                        faults.Applied(hit, operation, "answered as usual, nothing changed");
                        return result;

                    case FaultKind.ExecutionWithoutResponse:
                        faults.Applied(hit, operation, "executed, never answered");
                        faults.Completed(operation, result);
                        faults.Suppressed(connection, operation, reply, hit, "no reply: execution without response");
                        return null;

                    case FaultKind.ExecutionDelayed:
                    {
                        int delay = hit.Spec.DelayMs ?? FaultCatalog.Defaults.DelayMs;
                        RestoreState(before);
                        faults.Applied(hit, operation, $"answered now, takes effect in {delay} ms");
                        faults.Schedule(delay, () =>
                        {
                            lock (_operationGate)
                            {
                                string late = Run(statement, null);
                                faults.Completed(operation, $"delayed execution took effect: {late}");
                            }
                        });
                        return result;
                    }

                    case FaultKind.BoardReset:
                        faults.Applied(hit, operation, "board reset: command lost, volatile state wiped");
                        Reboot();
                        faults.Suppressed(connection, operation, reply, hit, "no reply: the board reset");
                        return null;

                    case FaultKind.PowerLoss:
                        RestoreState(before);
                        faults.Install(hit, FaultTarget.Board, operation);
                        faults.Suppressed(connection, operation, reply, hit, "no reply: the board lost power");
                        Touch();
                        return null;

                    default:
                        faults.FailedToApply(hit, operation, "not an execution fault on PCB-A");
                        break;
                }
            }

            if (operation.Noop || operation.Failed) return result;

            // A component fault is installed by the first command that drives the component.
            if (faults.Claim(FaultStage.Execution, operation) is { } component)
            {
                string[]? frozen = component.Kind == FaultKind.LcdFrozen
                    ? faults.EffectiveLcd(LcdPanel.Layout(before.Lcd.Displayed, _lcd.Columns, _lcd.Rows))
                    : null;
                faults.Install(component, component.Spec.Target, operation, frozenLines: frozen);
                Touch();
            }

            faults.Completed(operation, result);
            return result;
        }
    }

    private sealed record DeviceState(IndicatorState Lights, LcdState Lcd);

    private DeviceState CaptureState()
    {
        lock (Gate) return new DeviceState(_lights.Capture(), _lcd.Capture());
    }

    private void RestoreState(DeviceState state)
    {
        lock (Gate)
        {
            _lights.Restore(state.Lights);
            _lcd.Restore(state.Lcd);
        }
        Touch();
    }

    /// <summary>Reply stage: the reply as bytes, corrupted if an ASCII protocol fault fires on it.</summary>
    private static byte[] EncodeReply(FaultInjector faults, FaultOperation? operation, string result)
    {
        byte[] bytes = Wire.GetBytes(result + ";\r\n");
        if (operation is null) return bytes;

        if (faults.Claim(FaultStage.Encoder, operation, rule => AsciiResponseFaults.Applies(rule.Kind, result)) is not { } hit)
            return bytes;

        var (corrupted, detail) = AsciiResponseFaults.Apply(hit.Kind, hit.Spec, result, faults.RandomFor(hit.Rule));
        faults.Applied(hit, operation, detail, corrupted);
        return corrupted;
    }

    /// <summary>Every response is one <c>;</c>-terminated line, so a client can frame replies exactly like commands.</summary>
    private static void Append(StringBuilder builder, string response) => builder.Append(response).Append(";\r\n");

    private static string Ok() => "OK";

    private static string Ok(string payload) => "OK " + Sanitize(payload);

    private static string Error(string code, string detail) => $"ERR {code} {Sanitize(detail)}";

    /// <summary>
    /// Responses are framed on <c>;</c>, so a payload must never contain one, and a stray
    /// newline would split a single reply into two lines.
    /// </summary>
    private static string Sanitize(string text)
    {
        if (text.Length > 200) text = text[..200];
        return text.Replace(';', ',').Replace('\r', ' ').Replace('\n', ' ');
    }

    /// <summary>
    /// The dispatcher. With an <paramref name="operation"/>, it also records what the statement
    /// addresses as it works that out, so fault rules match on the board's own understanding.
    /// </summary>
    private string Execute(string statement, FaultOperation? operation)
    {
        if (TryMatchKeyword(statement, "LIGHT", out int rest)) return ExecuteLight(statement, rest, Named(operation, "LIGHT"));
        if (TryMatchKeyword(statement, "LCD", out rest)) return ExecuteLcd(statement, rest, operation);
        if (TryMatchKeyword(statement, "PANEL", out rest)) return ExecutePanel(statement, rest, operation);
        if (TryMatchKeyword(statement, "SYS", out rest)) return ExecuteSys(statement, rest, operation);

        Named(operation, statement.Split(' ')[0].ToUpperInvariant());
        return Error("UNKNOWN_CMD", statement.Split(' ')[0]);
    }

    private static FaultOperation? Named(FaultOperation? operation, string command)
    {
        if (operation is not null) operation.Command = command;
        return operation;
    }

    // LIGHT[<idx>] <rgba> <state>[ <ms>]
    private string ExecuteLight(string statement, int index, FaultOperation? operation)
    {
        if (!AsciiSyntax.TryExtractBlock(statement, index, '[', ']', out string inner, out int after))
            return Error("SYNTAX", "expected LIGHT[<index>]");

        if (!AsciiSyntax.TryParseInt32(inner, out int led))
            return Error("BAD_ARGS", $"bad index '{inner}'");

        if (!IndicatorPanel.IsValidIndex(led))
            return Error("RANGE", $"index {led} outside 0..{IndicatorPanel.Count - 1}");

        operation?.Leds.Add(led);

        var args = AsciiSyntax.SplitAll(statement[after..]);
        if (args.Count is not (2 or 3))
            return Error("BAD_ARGS", $"expected <rgba> <state>[ <ms>], got {args.Count} argument(s)");

        if (!AsciiSyntax.TryParseRgba(args[0], out var color))
            return Error("BAD_ARGS", $"bad rgba '{args[0]}'");

        if (!AsciiSyntax.TryParseBool(args[1], out bool on))
            return Error("BAD_ARGS", $"bad state '{args[1]}'");

        int durationMs = 0;
        if (args.Count == 3)
        {
            if (!AsciiSyntax.TryParseInt32(args[2], out durationMs))
                return Error("BAD_ARGS", $"bad duration '{args[2]}'");
            if (!IndicatorPanel.IsValidDuration(durationMs))
                return Error("RANGE", $"duration {durationMs} outside 0..{IndicatorPanel.MaxDurationMs}");
            if (!on && durationMs > 0)
                return Error("BAD_ARGS", "a duration needs state true");
        }

        lock (Gate) _lights.Set(led, color, on, durationMs);
        Touch();
        return Ok();
    }

    private string ExecuteLcd(string statement, int index, FaultOperation? operation)
    {
        string sub = ReadWord(statement, ref index).ToUpperInvariant();
        if (Named(operation, $"LCD {sub}".TrimEnd()) is { } named) named.Lcd = true;

        switch (sub)
        {
            // The simplified build has no memory slots: SAVE and LOAD are still validated in
            // full, slot range included, and a valid one changes nothing.
            case "SAVE":
            {
                if (!AsciiSyntax.TryExtractBlock(statement, index, '<', '>', out string inner, out int after))
                    return Error("SYNTAX", "expected LCD SAVE<index, text>");
                if (RequireEnd(statement, after) is { } trailing) return trailing;

                var args = AsciiSyntax.SplitArgs(inner, 2);
                if (args.Count == 0 || !AsciiSyntax.TryParseInt32(args[0], out int slot))
                    return Error("BAD_ARGS", "expected a slot index");
                if (!LcdPanel.IsValidSlot(slot))
                    return Error("RANGE", $"slot {slot} outside 0..{LcdPanel.SlotCount - 1}");

                string text = args.Count > 1 ? AsciiSyntax.Unescape(args[1]) : "";
                if (operation is not null) operation.Noop = Simplified;
                return Update(() => _lcd.Save(slot, text), when: !Simplified);
            }

            case "LOAD":
            {
                if (!AsciiSyntax.TryExtractBlock(statement, index, '<', '>', out string inner, out int after))
                    return Error("SYNTAX", "expected LCD LOAD<index>");
                if (RequireEnd(statement, after) is { } trailing) return trailing;

                if (!AsciiSyntax.TryParseInt32(inner.Trim(), out int slot))
                    return Error("BAD_ARGS", $"bad slot '{inner}'");
                if (!LcdPanel.IsValidSlot(slot))
                    return Error("RANGE", $"slot {slot} outside 0..{LcdPanel.SlotCount - 1}");

                if (operation is not null) operation.Noop = Simplified;
                return Update(() => _lcd.Load(slot), when: !Simplified);
            }

            case "TEXT":
            {
                if (!AsciiSyntax.TryExtractBlock(statement, index, '<', '>', out string inner, out int after))
                    return Error("SYNTAX", "expected LCD TEXT<text>");
                if (RequireEnd(statement, after) is { } trailing) return trailing;

                // Not trimmed: leading spaces are how a caller centres text on the glass.
                lock (Gate) _lcd.SetText(AsciiSyntax.Unescape(inner));
                Touch();
                return Ok();
            }

            case "SHOW":
            {
                // The simplified build has no memory to stage from, so SHOW can carry the text
                // itself and put it on the glass in one step. It still lands in staging too,
                // so CLR followed by a bare SHOW brings it back, as with TEXT.
                if (Simplified && statement.AsSpan(index).TrimStart().StartsWith("<"))
                {
                    if (!AsciiSyntax.TryExtractBlock(statement, index, '<', '>', out string inner, out int after))
                        return Error("SYNTAX", "expected LCD SHOW<text>");
                    if (RequireEnd(statement, after) is { } trailing) return trailing;

                    string text = AsciiSyntax.Unescape(inner);
                    return Update(() =>
                    {
                        _lcd.SetText(text);
                        _lcd.Show();
                    });
                }

                if (RequireEnd(statement, index) is { } showTrailing) return showTrailing;
                lock (Gate) _lcd.Show();
                Touch();
                return Ok();
            }

            case "CLR":
                if (RequireEnd(statement, index) is { } clrTrailing) return clrTrailing;
                lock (Gate) _lcd.ClearDisplay();
                Touch();
                return Ok();

            default:
                return Error("UNKNOWN_CMD", $"LCD {sub}");
        }
    }

    private string ExecutePanel(string statement, int index, FaultOperation? operation)
    {
        string sub = ReadWord(statement, ref index).ToUpperInvariant();
        if (Named(operation, $"PANEL {sub}".TrimEnd()) is { } named) named.Noop = _panel is null;

        // CLR is the only one whose argument block is optional.
        bool hasBlock = AsciiSyntax.TryExtractBlock(statement, index, '<', '>', out string inner, out int after);
        if (hasBlock && RequireEnd(statement, after) is { } trailing) return trailing;

        switch (sub)
        {
            case "POINT":
            {
                if (!hasBlock) return Error("SYNTAX", "expected PANEL POINT<x, y, rgba>");
                if (!TryTokens(inner, 3, 3, out var tokens, out string failure)) return failure;
                if (!TryInts(tokens, 2, out int[] v, out failure)) return failure;
                if (!AsciiSyntax.TryParseRgba(tokens[2], out var color)) return BadRgba(tokens[2]);

                return Draw(panel => panel.Point(v[0], v[1], color));
            }

            case "LINE":
            {
                if (!hasBlock) return Error("SYNTAX", "expected PANEL LINE<x0, y0, x1, y1, rgba>");
                if (!TryTokens(inner, 5, 5, out var tokens, out string failure)) return failure;
                if (!TryInts(tokens, 4, out int[] v, out failure)) return failure;
                if (!AsciiSyntax.TryParseRgba(tokens[4], out var color)) return BadRgba(tokens[4]);

                return Draw(panel => panel.Line(v[0], v[1], v[2], v[3], color));
            }

            case "RECT":
            {
                if (!hasBlock) return Error("SYNTAX", "expected PANEL RECT<x, y, w, h, rgba[, fill]>");
                if (!TryTokens(inner, 5, 6, out var tokens, out string failure)) return failure;
                if (!TryInts(tokens, 4, out int[] v, out failure)) return failure;
                if (!AsciiSyntax.TryParseRgba(tokens[4], out var color)) return BadRgba(tokens[4]);

                bool filled = false;
                if (tokens.Count == 6 && !AsciiSyntax.TryParseBool(tokens[5], out filled))
                    return Error("BAD_ARGS", $"bad fill flag '{tokens[5]}'");

                return Draw(panel => panel.Rect(v[0], v[1], v[2], v[3], color, filled));
            }

            case "CLR":
            {
                var color = Rgba.Off;
                if (hasBlock && inner.Trim().Length > 0 && !AsciiSyntax.TryParseRgba(inner.Trim(), out color))
                    return Error("BAD_ARGS", $"bad rgba '{inner.Trim()}'");
                if (!hasBlock && RequireEnd(statement, index) is { } clrTrailing) return clrTrailing;

                return Draw(panel => panel.Clear(color));
            }

            default:
                return Error("UNKNOWN_CMD", $"PANEL {sub}");
        }
    }

    /// <summary>
    /// Applies a validated state change and acknowledges it. With <paramref name="when"/> false
    /// the statement was valid but addresses hardware this build lacks, so it is a no-op.
    /// </summary>
    private string Update(Action change, bool when = true)
    {
        if (!when) return Ok();

        lock (Gate) change();
        Touch();
        return Ok();
    }

    /// <summary>Draws on the pixel panel; a no-op on the simplified build, which has none.</summary>
    private string Draw(Action<PixelPanel> draw)
    {
        lock (Gate)
        {
            if (_panel is null) return Ok();
            draw(_panel);
        }
        Touch();
        return Ok();
    }

    private string ExecuteSys(string statement, int index, FaultOperation? operation)
    {
        string sub = ReadWord(statement, ref index).ToUpperInvariant();
        if (Named(operation, $"SYS {sub}".TrimEnd()) is { } named)
        {
            named.Query = sub is "PING" or "ID" or "STAT";
            named.AllLeds = named.Lcd = sub == "RESET";
        }
        if (RequireEnd(statement, index) is { } trailing) return trailing;

        switch (sub)
        {
            case "PING":
                return Ok("PONG");

            // Same fields in both builds. A zero is how a client learns a peripheral is absent:
            // the simplified build reports no LCD memory slots (x0) and no pixel panel (0x0).
            case "ID":
            {
                int slots = Simplified ? 0 : LcdPanel.SlotCount;
                string panel = _panel is null ? "0x0" : $"{PixelPanel.Width}x{PixelPanel.Height}";
                return Ok($"{Id} ASCII/{ProtocolVersion} LIGHTS={IndicatorPanel.Count} " +
                          $"LCD={_lcd.Columns}x{_lcd.Rows}x{slots} PANEL={panel}");
            }

            case "STAT":
            {
                var snapshot = Snapshot();
                return Ok($"CMD={snapshot.Commands} ERR={snapshot.Errors} LIT={snapshot.LitPixels}");
            }

            case "RESET":
                Reset();
                return Ok();

            default:
                return Error("UNKNOWN_CMD", $"SYS {sub}");
        }
    }

    private static string BadRgba(string token) => Error("BAD_ARGS", $"bad rgba '{token}'");

    private static bool TryTokens(string inner, int min, int max, out List<string> tokens, out string failure)
    {
        failure = "";
        tokens = AsciiSyntax.SplitAll(inner);
        if (tokens.Count >= min && tokens.Count <= max) return true;

        string expected = min == max ? $"{min}" : $"{min} or {max}";
        failure = Error("BAD_ARGS", $"expected {expected} arguments, got {tokens.Count}");
        return false;
    }

    /// <summary>Parses the leading <paramref name="count"/> tokens as coordinates; later tokens are the caller's.</summary>
    private static bool TryInts(List<string> tokens, int count, out int[] values, out string failure)
    {
        failure = "";
        values = new int[count];

        for (int i = 0; i < count; i++)
        {
            if (AsciiSyntax.TryParseInt32(tokens[i], out values[i])) continue;
            failure = Error("BAD_ARGS", $"bad number '{tokens[i]}'");
            return false;
        }
        return true;
    }

    /// <summary>Returns an error response when anything follows the command, otherwise null.</summary>
    private static string? RequireEnd(string statement, int index)
    {
        string remainder = statement[Math.Min(index, statement.Length)..].Trim();
        return remainder.Length == 0 ? null : Error("SYNTAX", $"unexpected trailing input '{remainder}'");
    }

    /// <summary>Case-insensitive keyword match; the keyword must be followed by a separator, a bracket, or the end.</summary>
    private static bool TryMatchKeyword(string statement, string keyword, out int nextIndex)
    {
        nextIndex = 0;
        if (!statement.StartsWith(keyword, StringComparison.OrdinalIgnoreCase)) return false;

        if (statement.Length > keyword.Length)
        {
            char next = statement[keyword.Length];
            if (!char.IsWhiteSpace(next) && next is not ('[' or '<')) return false;
        }

        nextIndex = keyword.Length;
        return true;
    }

    private static string ReadWord(string text, ref int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
        int start = index;
        while (index < text.Length && char.IsLetterOrDigit(text[index])) index++;
        return text[start..index];
    }
}
