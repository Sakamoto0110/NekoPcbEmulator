using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NekoPcbEmulator.Core.Faults;

public enum FaultTargetKind
{
    Any,
    Led,
    AllLeds,
    Lcd,
    Board,
}

/// <summary>
/// What a rule points at. Written as text in scenario files and the controller:
/// <c>any</c>, <c>led:7</c>, <c>leds</c>, <c>lcd</c>, <c>board</c>.
/// </summary>
[JsonConverter(typeof(FaultTargetJsonConverter))]
public sealed record FaultTarget(FaultTargetKind Kind, int Index = -1)
{
    public static readonly FaultTarget Any = new(FaultTargetKind.Any);
    public static readonly FaultTarget AllLeds = new(FaultTargetKind.AllLeds);
    public static readonly FaultTarget Lcd = new(FaultTargetKind.Lcd);
    public static readonly FaultTarget Board = new(FaultTargetKind.Board);

    public static FaultTarget Led(int index) => new(FaultTargetKind.Led, index);

    public override string ToString() => Kind switch
    {
        FaultTargetKind.Led => $"led:{Index}",
        FaultTargetKind.AllLeds => "leds",
        FaultTargetKind.Lcd => "lcd",
        FaultTargetKind.Board => "board",
        _ => "any",
    };

    public static FaultTarget Parse(string text)
    {
        string value = text.Trim().ToLowerInvariant();
        if (value.StartsWith("led:", StringComparison.Ordinal) &&
            int.TryParse(value.AsSpan(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
            return Led(index);

        return value switch
        {
            "any" or "*" or "" => Any,
            "leds" => AllLeds,
            "lcd" => Lcd,
            "board" => Board,
            _ => throw new FormatException($"unknown fault target '{text}'"),
        };
    }

    /// <summary>The <see cref="FaultTargets"/> flag this target falls under, for validation.</summary>
    public FaultTargets Flag => Kind switch
    {
        FaultTargetKind.Led => FaultTargets.Led,
        FaultTargetKind.AllLeds => FaultTargets.AllLeds,
        FaultTargetKind.Lcd => FaultTargets.Lcd,
        FaultTargetKind.Board => FaultTargets.Board,
        _ => FaultTargets.Any,
    };

    /// <summary>True when this target covers LED <paramref name="index"/>.</summary>
    public bool CoversLed(int index) => Kind == FaultTargetKind.AllLeds || (Kind == FaultTargetKind.Led && Index == index);
}

internal sealed class FaultTargetJsonConverter : JsonConverter<FaultTarget>
{
    public override FaultTarget Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        FaultTarget.Parse(reader.GetString() ?? "any");

    public override void Write(Utf8JsonWriter writer, FaultTarget value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

/// <summary>
/// Everything that defines a rule, before it is armed. This is also the format of a scenario
/// file entry. Unset parameters take the catalogue defaults (<see cref="FaultCatalog.Defaults"/>).
/// </summary>
public sealed record FaultRuleSpec
{
    public FaultKind Kind { get; init; }

    public FaultTarget Target { get; init; } = FaultTarget.Any;

    /// <summary>
    /// Decoded command the rule waits for, e.g. <c>LIGHT</c>, <c>LCD SHOW</c>, <c>LED_SET</c>.
    /// A prefix matches whole words, so <c>LCD</c> covers every LCD command. Null or <c>*</c>: any.
    /// </summary>
    public string? Command { get; init; }

    /// <summary>
    /// RX-stage faults see only bytes: the chunk must contain this. Text for PCB-A, hex
    /// (<c>A5 5A 09</c>) for PCB-B. Null: any chunk.
    /// </summary>
    public string? Pattern { get; init; }

    public TriggerMode Mode { get; init; } = TriggerMode.OneShot;

    /// <summary>How many operations (count-based) or which one (Nth occurrence).</summary>
    public int Count { get; init; } = 1;

    public FaultDirection Direction { get; init; } = FaultDirection.Outbound;

    public int? DelayMs { get; init; }

    public int? Bytes { get; init; }

    public int? Seed { get; init; }

    public int? Percent { get; init; }

    public int? PeriodMs { get; init; }

    public int? CutoffMs { get; init; }

    public ColorChannel? Channel { get; init; }

    /// <summary>RGBA as <c>0xRRGGBBAA</c>.</summary>
    public uint? Color { get; init; }

    /// <summary>
    /// How long the effect lasts once applied, in milliseconds. Independent of the rule's own
    /// lifetime: a one-shot rule can leave a component broken until restored. 0 or unset: until
    /// <see cref="FaultInjector.Restore"/>.
    /// </summary>
    public int? EffectDurationMs { get; init; }

    public string Describe()
    {
        var parts = new List<string> { Kind.ToString(), Target.ToString() };
        if (!string.IsNullOrWhiteSpace(Command) && Command != "*") parts.Add($"cmd={Command}");
        if (!string.IsNullOrWhiteSpace(Pattern)) parts.Add($"pattern={Pattern}");
        parts.Add(Mode switch
        {
            TriggerMode.CountBased => $"count={Count}",
            TriggerMode.NthOccurrence => $"nth={Count}",
            TriggerMode.Persistent => "persistent",
            _ => "one-shot",
        });
        if (Direction == FaultDirection.Inbound) parts.Add("inbound");
        return string.Join(' ', parts);
    }
}

public enum RuleState
{
    Armed,
    Completed,
    Cancelled,
    Failed,
}

/// <summary>
/// An armed rule. Matching and consumption are lock-free and atomic: however many connections
/// race for a one-shot rule, exactly one operation gets it.
/// </summary>
public sealed class FaultRule
{
    private int _state = (int)RuleState.Armed;
    private long _matches;
    private long _applications;
    private long _remaining;

    internal FaultRule(string id, string board, long order, FaultRuleSpec spec, DateTime armedAt)
    {
        Id = id;
        Board = board;
        Order = order;
        Spec = spec;
        Info = FaultCatalog.Get(spec.Kind);
        Stage = Info.StageFor(spec.Direction);
        ArmedAt = armedAt;
        _remaining = spec.Mode == TriggerMode.CountBased ? Math.Max(1, spec.Count) : 1;
    }

    public string Id { get; }

    public string Board { get; }

    /// <summary>Arm order. Among rules competing at one stage, the lowest wins.</summary>
    public long Order { get; }

    public FaultRuleSpec Spec { get; }

    public FaultInfo Info { get; }

    public FaultKind Kind => Spec.Kind;

    public FaultStage Stage { get; }

    public DateTime ArmedAt { get; }

    /// <summary>The RX pattern as bytes (Latin-1 text or parsed hex), or null to match any chunk.</summary>
    internal byte[]? PatternBytes { get; init; }

    public RuleState State => (RuleState)Volatile.Read(ref _state);

    public bool IsArmed => State == RuleState.Armed;

    /// <summary>Operations that matched the filter, fired or not (counts toward the Nth occurrence).</summary>
    public long Matches => Interlocked.Read(ref _matches);

    /// <summary>Times the fault was actually injected.</summary>
    public long Applications => Interlocked.Read(ref _applications);

    /// <summary>
    /// Records a match and decides atomically whether this operation gets the fault.
    /// <paramref name="completed"/> is true when the claim used up the rule.
    /// </summary>
    internal bool TryClaim(out bool completed)
    {
        completed = false;
        if (!IsArmed) return false;

        long match = Interlocked.Increment(ref _matches);

        switch (Spec.Mode)
        {
            case TriggerMode.Persistent:
                return true;

            case TriggerMode.OneShot:
                completed = Interlocked.CompareExchange(ref _state, (int)RuleState.Completed, (int)RuleState.Armed) == (int)RuleState.Armed;
                return completed;

            case TriggerMode.CountBased:
            {
                long left = Interlocked.Decrement(ref _remaining);
                if (left < 0) return false;
                if (left == 0)
                    completed = Interlocked.CompareExchange(ref _state, (int)RuleState.Completed, (int)RuleState.Armed) == (int)RuleState.Armed;
                return true;
            }

            case TriggerMode.NthOccurrence:
                if (match != Math.Max(1, Spec.Count)) return false;
                completed = Interlocked.CompareExchange(ref _state, (int)RuleState.Completed, (int)RuleState.Armed) == (int)RuleState.Armed;
                return completed;

            default:
                return false;
        }
    }

    internal void CountApplication() => Interlocked.Increment(ref _applications);

    internal bool Cancel() =>
        Interlocked.CompareExchange(ref _state, (int)RuleState.Cancelled, (int)RuleState.Armed) == (int)RuleState.Armed;

    internal void Fail() => Interlocked.Exchange(ref _state, (int)RuleState.Failed);

    /// <summary>Remaining operations for a count-based rule; 1 otherwise while armed.</summary>
    public long Remaining => Math.Max(0, Interlocked.Read(ref _remaining));

    public override string ToString() => $"{Id} {Spec.Describe()} [{State}]";
}
