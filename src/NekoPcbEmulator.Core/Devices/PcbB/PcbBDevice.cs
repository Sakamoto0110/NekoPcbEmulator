using System.Collections.Concurrent;
using System.Text;
using NekoPcbEmulator.Core.Faults;
using NekoPcbEmulator.Core.Transport;

namespace NekoPcbEmulator.Core.Devices.PcbB;

public sealed record PcbBSnapshot(LedCell[] Cells, long Frames, long Errors, long DiscardedBytes, LedCell[] EffectiveCells);

/// <summary>
/// PCB-B: a 5x5 addressable LED grid on the far end of a ribbon cable, driven by the framed
/// binary protocol documented in <c>docs/protocol-b.md</c>. Every request is answered, with
/// the request's sequence number echoed back, so a test suite can match replies to requests.
///
/// Faults are injected at the real pipeline stages through <see cref="Faults"/>: RX, the
/// decoder (inbound corruption, right before the CRC check), dispatch, execution, the reply
/// frame, and TX. With nothing armed the board behaves exactly as without it.
/// </summary>
public sealed class PcbBDevice : PcbDevice
{
    public const byte ProtocolVersion = 1;

    /// <summary>Layout of one LED inside a <see cref="PcbBCommand.State"/> payload.</summary>
    public const int StateBytesPerLed = 7;

    private readonly LedGrid _grid = new();
    private readonly ConcurrentDictionary<string, FrameDecoder> _decoders = new();

    /// <summary>
    /// Serialises whole operations, so undoing one operation's effect for an execution fault
    /// can never undo another connection's.
    /// </summary>
    private readonly Lock _operationGate = new();

    private long _frames;
    private long _errors;

    public PcbBDevice(LogSink log) : base(log)
    {
        Faults = new FaultInjector(Id, FaultBoards.Binary, LedGrid.Count);
        Faults.PowerRestored += () =>
        {
            Log.Write(Id, LogLevel.Info, "power restored: the board boots with empty state");
            Reboot();
        };
    }

    public override string Id => "PCB-B";

    public override string DisplayName => "PCB-B · Binary";

    public override string ProtocolName => "framed binary";

    public override FaultInjector Faults { get; }

    /// <summary>LED timeouts change the picture with no traffic involved, so the view must keep painting.</summary>
    public override bool IsAnimating
    {
        get
        {
            lock (Gate) if (_grid.HasPendingTimeouts()) return true;
            return Faults.IsAnimating;
        }
    }

    public override void Reset()
    {
        lock (Gate)
        {
            _grid.ClearAll();
            _frames = 0;
            _errors = 0;
        }
        Touch();
    }

    /// <summary>What a real reset or power cycle does: LED state and half-read frames are gone.</summary>
    private void Reboot()
    {
        Reset();
        foreach (var decoder in _decoders.Values) decoder.Reset();
    }

    /// <summary>
    /// Requested state (the registers the protocol writes and <c>GET_STATE</c> reads back) and
    /// effective state (what the LEDs actually emit once installed faults are applied).
    /// </summary>
    public PcbBSnapshot Snapshot()
    {
        bool expired;
        LedCell[] cells;
        Rgba?[] expiredColors = new Rgba?[LedGrid.Count];
        long frames, errors;

        lock (Gate)
        {
            expired = _grid.ApplyTimeouts() > 0;
            cells = _grid.Snapshot();
            for (int i = 0; i < LedGrid.Count; i++) expiredColors[i] = _grid.ExpiredColor(i);
            frames = _frames;
            errors = _errors;
        }

        if (expired) Touch();

        // Outside the lock: an effect ending here may power the board back up, which resets it.
        var effective = new LedCell[cells.Length];
        for (int i = 0; i < cells.Length; i++)
        {
            var (on, color) = Faults.EffectiveLed(i, cells[i].On, cells[i].Color, cells[i].RemainingMs, cells[i].DurationMs, expiredColors[i]);
            effective[i] = cells[i] with { On = on, Color = color };
        }

        long discarded = 0;
        foreach (var decoder in _decoders.Values) discarded += decoder.DiscardedBytes;
        return new PcbBSnapshot(cells, frames, errors, discarded, effective);
    }

    public override void OnConnected(IPortConnection connection)
    {
        _decoders[connection.Id] = NewDecoder(connection);
        Faults.OnConnected(connection);
    }

    public override void OnDisconnected(IPortConnection connection)
    {
        _decoders.TryRemove(connection.Id, out _);
        Faults.OnDisconnected(connection);
    }

    private FrameDecoder NewDecoder(IPortConnection connection) =>
        new() { BeforeChecksum = frame => CorruptInbound(connection, frame) };

    public override void OnReceived(IPortConnection connection, ReadOnlySpan<byte> data)
    {
        // RX transport stage.
        if (!Faults.OnReceive(connection, data, out byte[]? replaced)) return;
        if (replaced is not null) data = replaced;

        // The decoder is only ever touched by this connection's own read pump.
        var decoder = _decoders.GetOrAdd(connection.Id, _ => NewDecoder(connection));
        decoder.Push(data);

        while (true)
        {
            var status = decoder.TryRead(out var frame, out byte offendingSeq);

            switch (status)
            {
                case FrameDecodeStatus.NeedMoreData:
                    return;

                case FrameDecodeStatus.ChecksumError:
                    Interlocked.Increment(ref _errors);
                    Log.Write(Id, LogLevel.Warn, $"{connection.Id} CRC mismatch (seq {offendingSeq})");
                    Faults.DecodeFailed(connection.Id, $"CRC mismatch (seq {offendingSeq})");
                    Respond(connection, null, Encode(offendingSeq, PcbBCommand.Nak, [0x00, PcbBError.BadChecksum]));
                    break;

                case FrameDecodeStatus.LengthError:
                    Interlocked.Increment(ref _errors);
                    Log.Write(Id, LogLevel.Warn, $"{connection.Id} invalid length byte, resyncing");
                    Faults.DecodeFailed(connection.Id, "invalid length byte, resyncing");
                    Respond(connection, null, Encode(0, PcbBCommand.Nak, [0x00, PcbBError.BadFrame]));
                    break;

                case FrameDecodeStatus.Frame:
                {
                    Interlocked.Increment(ref _frames);
                    Log.Write(Id, LogLevel.Rx,
                        $"{connection.Id} seq={frame.Seq} {PcbBCommand.Name(frame.Cmd)} [{Hex(frame.Data)}]");

                    var operation = Faults.Begin(connection.Id, $"seq={frame.Seq} {PcbBCommand.Name(frame.Cmd)} [{Hex(frame.Data)}]",
                        BinaryFrame.Encode(frame.Seq, frame.Cmd, frame.Data));
                    if (DispatchWithFaults(connection, frame, operation) is { } reply) Respond(connection, operation, reply);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Decoder stage, inbound: a complete frame is about to have its CRC checked. Corrupting it
    /// here makes the board's own parser reject it, exactly as a damaged line would.
    /// </summary>
    private void CorruptInbound(IPortConnection connection, Span<byte> frame)
    {
        var peek = new FaultOperation(0, connection.Id, FaultEventLog.Hex(frame), replay: false)
        {
            Command = frame.Length > 4 ? PcbBCommand.Name(frame[4]) : "",
        };
        int payload = frame.Length - BinaryFrame.Overhead - BinaryFrame.MinBodyLength;

        if (Faults.Claim(FaultStage.Decoder, peek, rule => rule.Kind != FaultKind.PayloadCorruption || payload > 0) is not { } hit)
            return;

        switch (hit.Kind)
        {
            case FaultKind.InvalidCrc:
                frame[^2] ^= 0xFF;
                frame[^1] ^= 0xFF;
                Faults.Applied(hit, peek, "incoming CRC inverted before the board checked it", frame);
                break;

            case FaultKind.PayloadCorruption:
            {
                int index = BinaryFrameFaults.PayloadIndex(hit.Spec, payload);
                frame[5 + index] ^= 0xFF;
                Faults.Applied(hit, peek, $"incoming payload byte {index} inverted, CRC left as sent", frame);
                break;
            }

            default:
                Faults.FailedToApply(hit, peek, "not an inbound fault");
                break;
        }
    }

    /// <summary>
    /// Dispatch and execution stages. The frame always runs through the real dispatcher first,
    /// so validation, NAKs and targets are the board's own; execution faults are decided
    /// against that outcome, undoing the execution where the fault says it never happened.
    /// Returns the reply frame, or null when the board sends none.
    /// </summary>
    private byte[]? DispatchWithFaults(IPortConnection connection, DecodedFrame frame, FaultOperation operation)
    {
        lock (_operationGate)
        {
            var before = CaptureState();
            byte[] reply = Dispatch(frame, operation);
            operation.Failed = reply[4] == PcbBCommand.Nak;
            Faults.Dispatched(operation, PcbBCommand.Name(reply[4]));

            if (Faults.Claim(FaultStage.Dispatcher, operation, rule => Partial(rule, operation)) is { } hit)
            {
                switch (hit.Kind)
                {
                    case FaultKind.ExecutionSuppressed:
                        RestoreState(before);
                        Faults.Applied(hit, operation, "recognised, but neither executed nor answered");
                        Faults.Suppressed(connection, operation, reply, hit, "no reply: execution suppressed");
                        return null;

                    case FaultKind.ResponseWithoutExecution:
                        RestoreState(before);
                        Faults.Applied(hit, operation, "answered as usual, nothing changed");
                        return reply;

                    case FaultKind.ExecutionWithoutResponse:
                        Faults.Applied(hit, operation, "executed, never answered");
                        Faults.Completed(operation, PcbBCommand.Name(reply[4]));
                        Faults.Suppressed(connection, operation, reply, hit, "no reply: execution without response");
                        return null;

                    case FaultKind.ExecutionDelayed:
                    {
                        int delay = hit.Spec.DelayMs ?? FaultCatalog.Defaults.DelayMs;
                        RestoreState(before);
                        Faults.Applied(hit, operation, $"answered now, takes effect in {delay} ms");
                        Faults.Schedule(delay, () =>
                        {
                            lock (_operationGate)
                            {
                                byte[] late = Dispatch(frame, null);
                                Faults.Completed(operation, $"delayed execution took effect: {PcbBCommand.Name(late[4])}");
                            }
                        });
                        return reply;
                    }

                    case FaultKind.PartialExecution:
                    {
                        int keep = Math.Max(1, hit.Spec.Bytes ?? FaultCatalog.Defaults.PartialExecutionLeds);
                        var after = CaptureState();
                        var changed = LedGrid.Changed(before, after);
                        lock (Gate)
                            foreach (int index in changed.Skip(keep)) _grid.RestoreLed(before, index);
                        Touch();
                        Faults.Applied(hit, operation,
                            $"reached LED(s) {string.Join(',', changed.Take(keep))} of {changed.Count}; the rest kept their old state");
                        Faults.Completed(operation, PcbBCommand.Name(reply[4]));
                        return reply;
                    }

                    case FaultKind.BoardReset:
                        Faults.Applied(hit, operation, "board reset: command lost, volatile state wiped");
                        Reboot();
                        Faults.Suppressed(connection, operation, reply, hit, "no reply: the board reset");
                        return null;

                    case FaultKind.PowerLoss:
                        RestoreState(before);
                        Faults.Install(hit, FaultTarget.Board, operation);
                        Faults.Suppressed(connection, operation, reply, hit, "no reply: the board lost power");
                        Touch();
                        return null;

                    default:
                        Faults.FailedToApply(hit, operation, "not an execution fault on PCB-B");
                        break;
                }
            }

            if (operation.Failed) return reply;

            // A component fault is installed by the first command that drives the component.
            if (Faults.Claim(FaultStage.Execution, operation) is { } component)
            {
                Faults.Install(component, component.Spec.Target, operation);
                Touch();
            }

            Faults.Completed(operation, PcbBCommand.Name(reply[4]));
            return reply;
        }
    }

    /// <summary>A partial execution only makes sense for a command that reaches more LEDs than it keeps.</summary>
    private static bool Partial(FaultRule rule, FaultOperation operation) =>
        rule.Kind != FaultKind.PartialExecution ||
        operation.AllLeds || operation.Leds.Count > Math.Max(1, rule.Spec.Bytes ?? FaultCatalog.Defaults.PartialExecutionLeds);

    private GridState CaptureState()
    {
        lock (Gate) return _grid.Capture();
    }

    private void RestoreState(GridState state)
    {
        lock (Gate) _grid.Restore(state);
        Touch();
    }

    /// <summary>Reply and TX stages: corrupt the frame if a protocol fault fires, then send.</summary>
    private void Respond(IPortConnection connection, FaultOperation? operation, byte[] reply)
    {
        if (operation is not null &&
            Faults.Claim(FaultStage.Encoder, operation, rule => BinaryFrameFaults.Applies(rule.Kind, rule.Spec, reply)) is { } hit)
        {
            var (corrupted, detail) = BinaryFrameFaults.Apply(hit.Kind, hit.Spec, reply, Faults.RandomFor(hit.Rule));
            Faults.Applied(hit, operation, detail, corrupted);
            reply = corrupted;
        }

        Faults.Send(connection, [(operation, reply)]);
    }

    /// <summary>
    /// The dispatcher: validates and executes one frame and returns its reply frame. With an
    /// <paramref name="operation"/>, it also records what the frame addresses.
    /// </summary>
    private byte[] Dispatch(DecodedFrame frame, FaultOperation? operation)
    {
        var data = frame.Data;
        if (operation is not null) operation.Command = PcbBCommand.Name(frame.Cmd);

        switch (frame.Cmd)
        {
            case PcbBCommand.LedSet:
            {
                if (data.Length != 7) return Nak(frame, PcbBError.BadLength);
                int index = data[0];
                if (!LedGrid.IsValidIndex(index)) return Nak(frame, PcbBError.BadIndex);
                operation?.Leds.Add(index);

                var color = new Rgba(data[1], data[2], data[3], data[4]);
                int duration = (data[5] << 8) | data[6];
                lock (Gate) _grid.Set(index, color, duration);
                break;
            }

            case PcbBCommand.LedClear:
            {
                if (data.Length != 1) return Nak(frame, PcbBError.BadLength);
                int index = data[0];
                if (!LedGrid.IsValidIndex(index)) return Nak(frame, PcbBError.BadIndex);
                operation?.Leds.Add(index);

                lock (Gate) _grid.Clear(index);
                break;
            }

            case PcbBCommand.ClearAll:
            {
                if (data.Length != 0) return Nak(frame, PcbBError.BadLength);
                if (operation is not null) operation.AllLeds = true;
                lock (Gate) _grid.ClearAll();
                break;
            }

            case PcbBCommand.SetAll:
            {
                if (data.Length != 6) return Nak(frame, PcbBError.BadLength);
                if (operation is not null) operation.AllLeds = true;
                var color = new Rgba(data[0], data[1], data[2], data[3]);
                int duration = (data[4] << 8) | data[5];

                lock (Gate)
                    for (int i = 0; i < LedGrid.Count; i++) _grid.Set(i, color, duration);
                break;
            }

            case PcbBCommand.SetMask:
            {
                if (data.Length != 10) return Nak(frame, PcbBError.BadLength);
                uint mask = (uint)((data[0] << 24) | (data[1] << 16) | (data[2] << 8) | data[3]);
                var color = new Rgba(data[4], data[5], data[6], data[7]);
                int duration = (data[8] << 8) | data[9];

                // Bit n selects LED n; anything above bit 24 is undefined and rejected.
                if ((mask >> LedGrid.Count) != 0) return Nak(frame, PcbBError.BadParameter);

                // Unselected LEDs are cleared, so the mask drives the whole grid.
                if (operation is not null) operation.AllLeds = true;
                lock (Gate)
                {
                    for (int i = 0; i < LedGrid.Count; i++)
                    {
                        if ((mask & (1u << i)) != 0) _grid.Set(i, color, duration);
                        else _grid.Clear(i);
                    }
                }
                break;
            }

            case PcbBCommand.SetBatch:
            {
                if (data.Length < 1) return Nak(frame, PcbBError.BadLength);
                int count = data[0];
                if (data.Length != 1 + count * 7) return Nak(frame, PcbBError.BadLength);

                for (int i = 0; i < count; i++)
                    if (!LedGrid.IsValidIndex(data[1 + i * 7])) return Nak(frame, PcbBError.BadIndex);

                lock (Gate)
                {
                    for (int i = 0; i < count; i++)
                    {
                        int offset = 1 + i * 7;
                        operation?.Leds.Add(data[offset]);
                        _grid.Set(
                            data[offset],
                            new Rgba(data[offset + 1], data[offset + 2], data[offset + 3], data[offset + 4]),
                            (data[offset + 5] << 8) | data[offset + 6]);
                    }
                }
                break;
            }

            case PcbBCommand.Ping:
            {
                if (data.Length != 0) return Nak(frame, PcbBError.BadLength);
                if (operation is not null) operation.Query = true;
                return Encode(frame.Seq, PcbBCommand.Pong, []); // No visual change.
            }

            case PcbBCommand.GetState:
            {
                if (data.Length != 0) return Nak(frame, PcbBError.BadLength);
                if (operation is not null) operation.Query = true;
                return Encode(frame.Seq, PcbBCommand.State, BuildStatePayload());
            }

            case PcbBCommand.GetInfo:
            {
                if (data.Length != 0) return Nak(frame, PcbBError.BadLength);
                if (operation is not null) operation.Query = true;

                var payload = new List<byte> { ProtocolVersion, LedGrid.Rows, LedGrid.Columns };
                payload.AddRange(Encoding.ASCII.GetBytes(Id));
                return Encode(frame.Seq, PcbBCommand.Info, [.. payload]);
            }

            default:
                return Nak(frame, PcbBError.UnknownCommand);
        }

        Touch();
        return Encode(frame.Seq, PcbBCommand.Ack, [frame.Cmd]);
    }

    /// <summary>
    /// The registers, as <c>GET_STATE</c> reports them. A broken LED does not show here: the
    /// controller has no way to sense what the LED really emits.
    /// </summary>
    private byte[] BuildStatePayload()
    {
        LedCell[] cells;
        lock (Gate)
        {
            _grid.ApplyTimeouts();
            cells = _grid.Snapshot();
        }

        // Seven bytes per LED: on, r, g, b, a, remaining_ms (big-endian u16).
        var payload = new byte[LedGrid.Count * StateBytesPerLed];
        for (int i = 0; i < cells.Length; i++)
        {
            var cell = cells[i];
            int remaining = Math.Min(cell.RemainingMs, ushort.MaxValue);
            int offset = i * StateBytesPerLed;

            payload[offset] = (byte)(cell.On ? 1 : 0);
            payload[offset + 1] = cell.Color.R;
            payload[offset + 2] = cell.Color.G;
            payload[offset + 3] = cell.Color.B;
            payload[offset + 4] = cell.Color.A;
            payload[offset + 5] = (byte)(remaining >> 8);
            payload[offset + 6] = (byte)remaining;
        }
        return payload;
    }

    private byte[] Nak(DecodedFrame frame, byte error)
    {
        Interlocked.Increment(ref _errors);
        Log.Write(Id, LogLevel.Warn, $"{PcbBCommand.Name(frame.Cmd)} rejected: {PcbBError.Name(error)}");
        return Encode(frame.Seq, PcbBCommand.Nak, [frame.Cmd, error]);
    }

    private byte[] Encode(byte seq, byte command, byte[] payload)
    {
        Log.Write(Id, LogLevel.Tx, $"seq={seq} {PcbBCommand.Name(command)} [{Hex(payload)}]");
        return BinaryFrame.Encode(seq, command, payload);
    }

    private static string Hex(ReadOnlySpan<byte> data) => FaultEventLog.Hex(data, 16);
}
