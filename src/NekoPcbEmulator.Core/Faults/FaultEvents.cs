using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NekoPcbEmulator.Core.Faults;

/// <summary>Structured telemetry events. <see cref="FaultEvents.Code"/> gives the wire-style name.</summary>
public enum FaultEventKind
{
    RxReceived,
    DecodeSuccess,
    DecodeFailed,
    CommandDispatched,
    CommandNoop,
    ExecutionCompleted,
    ExecutionFailed,
    FaultArmed,
    FaultMatched,
    FaultApplied,
    FaultFailed,
    RuleConsumed,
    RuleDisarmed,
    EffectRestored,
    TxSent,
    TxSuppressed,
    ConnectionChanged,
}

public enum FaultEventDirection
{
    None,
    Rx,
    Tx,
}

/// <summary>
/// One telemetry event. <see cref="Operation"/> correlates everything that happened to one
/// decoded request (0 when the event belongs to no request, e.g. control-plane actions or raw
/// RX chunks). <see cref="Injected"/> separates deliberate faults from natural errors.
/// </summary>
public sealed record FaultEvent(
    long Sequence,
    DateTime Timestamp,
    string Board,
    string? Connection,
    long Operation,
    FaultEventKind Kind,
    FaultEventDirection Direction,
    FaultStage? Stage,
    string Detail,
    string? RuleId = null,
    FaultKind? Fault = null,
    bool Injected = false,
    byte[]? Bytes = null)
{
    public string Code => FaultEvents.Code(Kind);
}

public static class FaultEvents
{
    public static string Code(FaultEventKind kind) => kind switch
    {
        FaultEventKind.RxReceived => "RX_RECEIVED",
        FaultEventKind.DecodeSuccess => "DECODE_SUCCESS",
        FaultEventKind.DecodeFailed => "DECODE_FAILED",
        FaultEventKind.CommandDispatched => "COMMAND_DISPATCHED",
        FaultEventKind.CommandNoop => "COMMAND_NOOP",
        FaultEventKind.ExecutionCompleted => "EXECUTION_COMPLETED",
        FaultEventKind.ExecutionFailed => "EXECUTION_FAILED",
        FaultEventKind.FaultArmed => "FAULT_ARMED",
        FaultEventKind.FaultMatched => "FAULT_MATCHED",
        FaultEventKind.FaultApplied => "FAULT_APPLIED",
        FaultEventKind.FaultFailed => "FAULT_FAILED",
        FaultEventKind.RuleConsumed => "RULE_CONSUMED",
        FaultEventKind.RuleDisarmed => "RULE_DISARMED",
        FaultEventKind.EffectRestored => "EFFECT_RESTORED",
        FaultEventKind.TxSent => "TX_SENT",
        FaultEventKind.TxSuppressed => "TX_SUPPRESSED",
        FaultEventKind.ConnectionChanged => "CONNECTION_CHANGED",
        _ => kind.ToString(),
    };
}

/// <summary>
/// Bounded event store. Publishing takes a short lock and never blocks on readers; readers
/// copy out what they need by sequence number, so the controller window, a test and an export
/// can all read the same events without consuming them. Oldest events are overwritten.
/// </summary>
public sealed class FaultEventLog
{
    /// <summary>Bytes kept per event for inspection. Larger payloads are cut and say so in the detail.</summary>
    public const int MaxBytes = 300;

    private readonly FaultEvent?[] _ring;
    private readonly Lock _gate = new();
    private long _next = 1;

    public FaultEventLog(int capacity = 8192) => _ring = new FaultEvent?[capacity];

    public int Capacity => _ring.Length;

    /// <summary>Sequence of the most recent event, 0 when empty.</summary>
    public long LastSequence
    {
        get { lock (_gate) return _next - 1; }
    }

    internal FaultEvent Publish(
        string board, string? connection, long operation, FaultEventKind kind, FaultEventDirection direction,
        FaultStage? stage, string detail, FaultRule? rule = null, bool injected = false, ReadOnlySpan<byte> bytes = default)
    {
        byte[]? copy = bytes.IsEmpty ? null : bytes[..Math.Min(bytes.Length, MaxBytes)].ToArray();

        lock (_gate)
        {
            var entry = new FaultEvent(_next, DateTime.Now, board, connection, operation, kind, direction, stage, detail,
                rule?.Id, rule?.Kind, injected, copy);
            _ring[_next % _ring.Length] = entry;
            _next++;
            return entry;
        }
    }

    /// <summary>Events newer than <paramref name="afterSequence"/>, oldest first, at most <paramref name="max"/>.</summary>
    public List<FaultEvent> ReadSince(long afterSequence, int max = int.MaxValue)
    {
        lock (_gate)
        {
            long first = Math.Max(afterSequence + 1, Math.Max(1, _next - _ring.Length));
            var result = new List<FaultEvent>((int)Math.Min(Math.Max(0, _next - first), Math.Min(max, _ring.Length)));
            for (long sequence = first; sequence < _next && result.Count < max; sequence++)
                if (_ring[sequence % _ring.Length] is { } entry) result.Add(entry);
            return result;
        }
    }

    public List<FaultEvent> All() => ReadSince(0);

    public void Clear()
    {
        lock (_gate) Array.Clear(_ring);
    }

    private static readonly JsonSerializerOptions ExportOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Writes events as JSON Lines: one object per line, with <c>code</c> and hex bytes.</summary>
    public static void Export(IEnumerable<FaultEvent> events, TextWriter writer)
    {
        foreach (var entry in events)
        {
            writer.WriteLine(JsonSerializer.Serialize(new
            {
                entry.Sequence,
                Timestamp = entry.Timestamp.ToString("O"),
                entry.Board,
                entry.Connection,
                entry.Operation,
                Code = entry.Code,
                entry.Direction,
                entry.Stage,
                entry.Detail,
                entry.RuleId,
                entry.Fault,
                entry.Injected,
                Bytes = entry.Bytes is null ? null : Convert.ToHexString(entry.Bytes),
            }, ExportOptions));
        }
    }

    public static string Hex(ReadOnlySpan<byte> data, int limit = 64)
    {
        if (data.IsEmpty) return "";
        var sb = new StringBuilder(Math.Min(data.Length, limit) * 3);
        for (int i = 0; i < Math.Min(data.Length, limit); i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(data[i].ToString("X2"));
        }
        if (data.Length > limit) sb.Append($" .. +{data.Length - limit}");
        return sb.ToString();
    }

    /// <summary>Printable rendering of ASCII traffic: control and non-ASCII bytes as <c>\xNN</c>.</summary>
    public static string Printable(ReadOnlySpan<byte> data, int limit = 120)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < Math.Min(data.Length, limit); i++)
        {
            byte b = data[i];
            sb.Append(b switch
            {
                (byte)'\r' => "\\r",
                (byte)'\n' => "\\n",
                >= 0x20 and < 0x7F => ((char)b).ToString(),
                _ => $"\\x{b:X2}",
            });
        }
        if (data.Length > limit) sb.Append($"… +{data.Length - limit}");
        return sb.ToString();
    }
}
