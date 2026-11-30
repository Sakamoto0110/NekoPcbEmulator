namespace NekoPcbEmulator.Core.Faults;

/// <summary>Every fault the emulator can inject. Which board supports which is in <see cref="FaultCatalog"/>.</summary>
public enum FaultKind
{
    // Transport, P0.
    DroppedRequest,
    DroppedResponse,
    DelayedResponse,
    ConnectionLost,
    DeviceOffline,
    PartialTransmission,

    // Transport, P1.
    FragmentedTransmission,
    NoiseInjection,
    IntermittentConnection,
    DuplicateResponse,

    // ASCII protocol (PCB-A simplified).
    MalformedResponse,
    TruncatedResponse,
    MissingDelimiter,
    InvalidEncoding,
    InvalidFieldValue,
    UnexpectedResponse,
    InvalidResponseToken,
    TrailingGarbage,

    // Framed binary protocol (PCB-B), P0.
    InvalidCrc,
    TruncatedFrame,
    PayloadCorruption,
    InvalidPayloadValue,

    // Framed binary protocol (PCB-B), P1.
    InvalidFrameLength,
    InvalidOpcode,
    InvalidFrameBoundary,
    ConcatenatedFrames,
    Desynchronization,

    // Hardware.
    LedStuckOff,
    LedStuckOn,
    ColorChannelFailure,
    IncorrectColor,
    IntermittentLed,
    BrightnessMismatch,
    BoardReset,
    PowerLoss,
    LcdFrozen,
    LcdBlank,
    LcdCharacterCorruption,
    LedTimeoutIgnored,
    PrematureTimeout,

    // Execution.
    ExecutionSuppressed,
    ExecutionDelayed,
    ExecutionWithoutResponse,
    ResponseWithoutExecution,
    PartialExecution,
}

public enum FaultCategory
{
    Transport,
    Protocol,
    Hardware,
    Execution,
}

/// <summary>
/// The pipeline stage a fault is injected at. The order is the order a request travels in, and
/// it decides what the rule can match on: before decoding only raw bytes are known.
/// </summary>
public enum FaultStage
{
    RxTransport,
    Decoder,
    Dispatcher,
    Execution,
    Encoder,
    TxTransport,
}

public enum TriggerMode
{
    /// <summary>Fires on the next matching operation, then completes.</summary>
    OneShot,

    /// <summary>Fires on every matching operation until disarmed.</summary>
    Persistent,

    /// <summary>Fires on the next <c>Count</c> matching operations.</summary>
    CountBased,

    /// <summary>Fires only on the <c>Count</c>-th matching operation.</summary>
    NthOccurrence,
}

/// <summary>Which side of the link a protocol fault corrupts.</summary>
public enum FaultDirection
{
    /// <summary>The board's reply, so the consumer's parser has to cope.</summary>
    Outbound,

    /// <summary>The request, before the board checks it, so the board's own parser rejects it.</summary>
    Inbound,
}

public enum ColorChannel
{
    Red,
    Green,
    Blue,
}

[Flags]
public enum FaultBoards
{
    None = 0,

    /// <summary>PCB-A in its simplified build (raw ASCII).</summary>
    Ascii = 1,

    /// <summary>PCB-B (framed binary).</summary>
    Binary = 2,

    Both = Ascii | Binary,
}

/// <summary>Parameters a fault reads. Drives validation and which fields the controller shows.</summary>
[Flags]
public enum FaultParameters
{
    None = 0,
    DelayMs = 1 << 0,
    Bytes = 1 << 1,
    Seed = 1 << 2,
    Percent = 1 << 3,
    PeriodMs = 1 << 4,
    CutoffMs = 1 << 5,
    Channel = 1 << 6,
    Color = 1 << 7,
    EffectDuration = 1 << 8,
    Pattern = 1 << 9,
    Direction = 1 << 10,
}

/// <summary>What a rule may point at, depending on its fault.</summary>
[Flags]
public enum FaultTargets
{
    None = 0,
    Any = 1,
    Led = 2,
    AllLeds = 4,
    Lcd = 8,
    Board = 16,
}

/// <summary>Static description of one fault: where it lives, what it targets, what it reads.</summary>
public sealed record FaultInfo(
    FaultKind Kind,
    FaultCategory Category,
    FaultStage Stage,
    FaultBoards Boards,
    FaultTargets Targets,
    FaultParameters Parameters,
    string Summary)
{
    /// <summary>
    /// Faults that leave something behind on the board (a component fault, a dead link). They
    /// persist after the rule is disarmed until restored or until their effect duration ends.
    /// </summary>
    public bool InstallsEffect => Kind is
        FaultKind.ConnectionLost or FaultKind.DeviceOffline or FaultKind.PowerLoss or
        FaultKind.LedStuckOff or FaultKind.LedStuckOn or FaultKind.ColorChannelFailure or
        FaultKind.IncorrectColor or FaultKind.IntermittentLed or FaultKind.BrightnessMismatch or
        FaultKind.LcdFrozen or FaultKind.LcdBlank or FaultKind.LcdCharacterCorruption or
        FaultKind.LedTimeoutIgnored or FaultKind.PrematureTimeout;

    /// <summary>Stage a rule actually runs at, once its direction is known.</summary>
    public FaultStage StageFor(FaultDirection direction) =>
        Parameters.HasFlag(FaultParameters.Direction) && direction == FaultDirection.Inbound ? FaultStage.Decoder : Stage;
}

/// <summary>The fault catalogue: one entry per <see cref="FaultKind"/>.</summary>
public static class FaultCatalog
{
    private const FaultParameters HardwareTiming = FaultParameters.EffectDuration;

    private static readonly FaultInfo[] Entries =
    [
        // Transport. RX faults see only raw bytes, so they filter on a byte pattern.
        new(FaultKind.DroppedRequest, FaultCategory.Transport, FaultStage.RxTransport, FaultBoards.Both, FaultTargets.Any,
            FaultParameters.Pattern, "The request bytes never reach the board: no execution, no reply."),
        new(FaultKind.DroppedResponse, FaultCategory.Transport, FaultStage.TxTransport, FaultBoards.Both, FaultTargets.Any,
            FaultParameters.None, "The board executes and replies, but the reply is lost on the way back."),
        new(FaultKind.DelayedResponse, FaultCategory.Transport, FaultStage.TxTransport, FaultBoards.Both, FaultTargets.Any,
            FaultParameters.DelayMs, "The reply leaves the board late. Later replies on that link wait behind it."),
        new(FaultKind.ConnectionLost, FaultCategory.Transport, FaultStage.RxTransport, FaultBoards.Both, FaultTargets.Any,
            FaultParameters.Pattern | FaultParameters.EffectDuration,
            "The link drops when the request arrives. An effect duration keeps the link down for new connections too."),
        new(FaultKind.DeviceOffline, FaultCategory.Transport, FaultStage.RxTransport, FaultBoards.Both, FaultTargets.Any,
            FaultParameters.Pattern | FaultParameters.EffectDuration,
            "The board stops answering: connections stay open, every request is ignored until restored."),
        new(FaultKind.PartialTransmission, FaultCategory.Transport, FaultStage.TxTransport, FaultBoards.Both, FaultTargets.Any,
            FaultParameters.Bytes, "Only the first bytes of the reply are sent; the rest is lost."),
        new(FaultKind.FragmentedTransmission, FaultCategory.Transport, FaultStage.TxTransport, FaultBoards.Both, FaultTargets.Any,
            FaultParameters.Bytes | FaultParameters.DelayMs,
            "The reply arrives intact, but in small pieces with gaps between them. Legitimate stream behaviour."),
        new(FaultKind.NoiseInjection, FaultCategory.Transport, FaultStage.RxTransport, FaultBoards.Both, FaultTargets.Any,
            FaultParameters.Pattern | FaultParameters.Bytes | FaultParameters.Seed,
            "Random bytes are inserted ahead of the request, as line noise would."),
        new(FaultKind.IntermittentConnection, FaultCategory.Transport, FaultStage.RxTransport, FaultBoards.Both, FaultTargets.Any,
            FaultParameters.Pattern | FaultParameters.Percent | FaultParameters.Seed,
            "Each matching chunk of request bytes is lost with the given probability, reproducibly from the seed."),
        new(FaultKind.DuplicateResponse, FaultCategory.Transport, FaultStage.TxTransport, FaultBoards.Both, FaultTargets.Any,
            FaultParameters.None, "The reply is sent twice."),

        // ASCII replies.
        new(FaultKind.MalformedResponse, FaultCategory.Protocol, FaultStage.Encoder, FaultBoards.Ascii, FaultTargets.Any,
            FaultParameters.None, "A stray ';' splits the reply, so one reply frames as two broken ones."),
        new(FaultKind.TruncatedResponse, FaultCategory.Protocol, FaultStage.Encoder, FaultBoards.Ascii, FaultTargets.Any,
            FaultParameters.Bytes, "The reply is cut short but still terminated, e.g. OK PO;."),
        new(FaultKind.MissingDelimiter, FaultCategory.Protocol, FaultStage.Encoder, FaultBoards.Ascii, FaultTargets.Any,
            FaultParameters.None, "The reply is sent without its ';' terminator, so it runs into the next one."),
        new(FaultKind.InvalidEncoding, FaultCategory.Protocol, FaultStage.Encoder, FaultBoards.Ascii, FaultTargets.Any,
            FaultParameters.None, "Two non-ASCII bytes (FF FE) appear in the middle of the reply."),
        new(FaultKind.InvalidFieldValue, FaultCategory.Protocol, FaultStage.Encoder, FaultBoards.Ascii, FaultTargets.Any,
            FaultParameters.None, "The first KEY=value field gets a non-numeric value. Only replies with fields (SYS ID, SYS STAT)."),
        new(FaultKind.UnexpectedResponse, FaultCategory.Protocol, FaultStage.Encoder, FaultBoards.Ascii, FaultTargets.Any,
            FaultParameters.None, "A well-formed reply that belongs to a different command (OK PONG, or a bare OK to a ping)."),
        new(FaultKind.InvalidResponseToken, FaultCategory.Protocol, FaultStage.Encoder, FaultBoards.Ascii, FaultTargets.Any,
            FaultParameters.None, "The status token is garbled: OK becomes 0K, ERR becomes 3RR."),
        new(FaultKind.TrailingGarbage, FaultCategory.Protocol, FaultStage.Encoder, FaultBoards.Ascii, FaultTargets.Any,
            FaultParameters.Bytes | FaultParameters.Seed, "Unterminated printable garbage follows the reply."),

        // Binary frames. Outbound corrupts the reply, inbound corrupts the request before the CRC check.
        new(FaultKind.InvalidCrc, FaultCategory.Protocol, FaultStage.Encoder, FaultBoards.Binary, FaultTargets.Any,
            FaultParameters.Direction, "The CRC no longer matches the frame (both bytes inverted)."),
        new(FaultKind.TruncatedFrame, FaultCategory.Protocol, FaultStage.Encoder, FaultBoards.Binary, FaultTargets.Any,
            FaultParameters.Bytes,
            "Payload bytes are cut off with LEN and CRC recomputed: the frame is valid but too short for its opcode."),
        new(FaultKind.PayloadCorruption, FaultCategory.Protocol, FaultStage.Encoder, FaultBoards.Binary, FaultTargets.Any,
            FaultParameters.Direction | FaultParameters.Seed, "One payload byte is inverted and the CRC is NOT updated."),
        new(FaultKind.InvalidPayloadValue, FaultCategory.Protocol, FaultStage.Encoder, FaultBoards.Binary, FaultTargets.Any,
            FaultParameters.None, "The first payload byte becomes 0xEE with the CRC recomputed: valid frame, meaningless value."),
        new(FaultKind.InvalidFrameLength, FaultCategory.Protocol, FaultStage.Encoder, FaultBoards.Binary, FaultTargets.Any,
            FaultParameters.None, "LEN becomes 1, below the minimum of 2, with the CRC recomputed over it."),
        new(FaultKind.InvalidOpcode, FaultCategory.Protocol, FaultStage.Encoder, FaultBoards.Binary, FaultTargets.Any,
            FaultParameters.None, "CMD becomes 0xEE, which no response uses, with the CRC recomputed."),
        new(FaultKind.InvalidFrameBoundary, FaultCategory.Protocol, FaultStage.Encoder, FaultBoards.Binary, FaultTargets.Any,
            FaultParameters.None, "The sync word is broken (A5 A5 instead of A5 5A), so the frame is not found."),
        new(FaultKind.ConcatenatedFrames, FaultCategory.Protocol, FaultStage.TxTransport, FaultBoards.Binary, FaultTargets.Any,
            FaultParameters.DelayMs, "The reply is held back and written in the same chunk as the next one (or after the delay)."),
        new(FaultKind.Desynchronization, FaultCategory.Protocol, FaultStage.Encoder, FaultBoards.Binary, FaultTargets.Any,
            FaultParameters.None,
            "A false sync with the largest LEN (A5 5A FF) precedes the reply, so a decoder swallows real bytes until it resyncs."),

        // Hardware. A component fault is installed by the next command that addresses the component.
        new(FaultKind.LedStuckOff, FaultCategory.Hardware, FaultStage.Execution, FaultBoards.Both,
            FaultTargets.Led | FaultTargets.AllLeds, HardwareTiming, "The LED stays dark whatever it is told."),
        new(FaultKind.LedStuckOn, FaultCategory.Hardware, FaultStage.Execution, FaultBoards.Both,
            FaultTargets.Led | FaultTargets.AllLeds, HardwareTiming | FaultParameters.Color, "The LED stays lit in a fixed colour."),
        new(FaultKind.ColorChannelFailure, FaultCategory.Hardware, FaultStage.Execution, FaultBoards.Both,
            FaultTargets.Led | FaultTargets.AllLeds, HardwareTiming | FaultParameters.Channel, "One colour channel of the LED is dead."),
        new(FaultKind.IncorrectColor, FaultCategory.Hardware, FaultStage.Execution, FaultBoards.Both,
            FaultTargets.Led | FaultTargets.AllLeds, HardwareTiming | FaultParameters.Color,
            "When lit, the LED shows the given colour instead (default: channels rotated, R->G->B->R)."),
        new(FaultKind.IntermittentLed, FaultCategory.Hardware, FaultStage.Execution, FaultBoards.Both,
            FaultTargets.Led | FaultTargets.AllLeds, HardwareTiming | FaultParameters.PeriodMs,
            "When lit, the LED drops out for half of every period."),
        new(FaultKind.BrightnessMismatch, FaultCategory.Hardware, FaultStage.Execution, FaultBoards.Both,
            FaultTargets.Led | FaultTargets.AllLeds, HardwareTiming | FaultParameters.Percent,
            "The LED emits only the given percentage of its intensity."),
        new(FaultKind.BoardReset, FaultCategory.Hardware, FaultStage.Dispatcher, FaultBoards.Both, FaultTargets.Board,
            FaultParameters.None, "The board resets on the command: it is not executed, not answered, and all state is lost."),
        new(FaultKind.PowerLoss, FaultCategory.Hardware, FaultStage.Dispatcher, FaultBoards.Both, FaultTargets.Board,
            FaultParameters.EffectDuration,
            "The board loses power on the command: dark and silent until restored, then it boots with empty state."),
        new(FaultKind.LcdFrozen, FaultCategory.Hardware, FaultStage.Execution, FaultBoards.Ascii, FaultTargets.Lcd,
            HardwareTiming, "The glass keeps showing what it showed before the command; later updates never appear."),
        new(FaultKind.LcdBlank, FaultCategory.Hardware, FaultStage.Execution, FaultBoards.Ascii, FaultTargets.Lcd,
            HardwareTiming, "The glass goes blank whatever it is told."),
        new(FaultKind.LcdCharacterCorruption, FaultCategory.Hardware, FaultStage.Execution, FaultBoards.Ascii, FaultTargets.Lcd,
            HardwareTiming | FaultParameters.Percent | FaultParameters.Seed,
            "A reproducible share of the characters on the glass show the wrong glyph."),
        new(FaultKind.LedTimeoutIgnored, FaultCategory.Hardware, FaultStage.Execution, FaultBoards.Binary,
            FaultTargets.Led | FaultTargets.AllLeds, HardwareTiming,
            "When the LED's on-time expires it stays lit; an explicit clear still turns it off."),
        new(FaultKind.PrematureTimeout, FaultCategory.Hardware, FaultStage.Execution, FaultBoards.Binary,
            FaultTargets.Led | FaultTargets.AllLeds, HardwareTiming | FaultParameters.CutoffMs,
            "A timed LED goes dark after the cutoff instead of its full on-time."),

        // Execution. Decided after the real dispatch, so validation is always the real one.
        new(FaultKind.ExecutionSuppressed, FaultCategory.Execution, FaultStage.Dispatcher, FaultBoards.Both, FaultTargets.Any,
            FaultParameters.None, "The command is recognised but neither executed nor answered."),
        new(FaultKind.ExecutionDelayed, FaultCategory.Execution, FaultStage.Dispatcher, FaultBoards.Both, FaultTargets.Any,
            FaultParameters.DelayMs, "The reply goes out now; the command takes effect only after the delay."),
        new(FaultKind.ExecutionWithoutResponse, FaultCategory.Execution, FaultStage.Dispatcher, FaultBoards.Both, FaultTargets.Any,
            FaultParameters.None, "The command is executed, but the board never answers it."),
        new(FaultKind.ResponseWithoutExecution, FaultCategory.Execution, FaultStage.Dispatcher, FaultBoards.Both, FaultTargets.Any,
            FaultParameters.None, "The board answers exactly as usual, but nothing changes."),
        new(FaultKind.PartialExecution, FaultCategory.Execution, FaultStage.Dispatcher, FaultBoards.Binary, FaultTargets.Any,
            FaultParameters.Bytes, "A multi-LED command only reaches its first N LEDs; the reply is the usual one."),
    ];

    private static readonly Dictionary<FaultKind, FaultInfo> ByKind = Entries.ToDictionary(entry => entry.Kind);

    public static IReadOnlyList<FaultInfo> All => Entries;

    public static FaultInfo Get(FaultKind kind) => ByKind[kind];

    public static IReadOnlyList<FaultInfo> For(FaultBoards board) =>
        [.. Entries.Where(entry => (entry.Boards & board) != 0)];

    /// <summary>
    /// A rule with the catalogue defaults for <paramref name="kind"/>. The controller window and
    /// scenario files both start from this, so the GUI and headless runs build identical rules.
    /// </summary>
    public static FaultRuleSpec CreateSpec(FaultKind kind, FaultTarget? target = null, TriggerMode mode = TriggerMode.OneShot)
    {
        var info = Get(kind);
        target ??= info.Targets switch
        {
            var t when t.HasFlag(FaultTargets.Any) => FaultTarget.Any,
            var t when t.HasFlag(FaultTargets.Led) => FaultTarget.Led(0),
            var t when t.HasFlag(FaultTargets.Lcd) => FaultTarget.Lcd,
            _ => FaultTarget.Board,
        };
        return new FaultRuleSpec { Kind = kind, Target = target, Mode = mode };
    }

    /// <summary>Defaults applied when a rule leaves a parameter unset.</summary>
    public static class Defaults
    {
        public const int DelayMs = 500;
        public const int FragmentBytes = 1;
        public const int FragmentGapMs = 5;
        public const int NoiseBytes = 8;
        public const int GarbageBytes = 6;
        public const int IntermittentPercent = 50;
        public const int BrightnessPercent = 25;
        public const int CorruptionPercent = 25;
        public const int PeriodMs = 400;
        public const int CutoffMs = 200;
        public const int TruncatedFrameBytes = 1;
        public const int PartialExecutionLeds = 1;
        public const int ConcatenateFlushMs = 300;
        public const uint StuckOnColor = 0xFFFFFFFF;
    }
}
