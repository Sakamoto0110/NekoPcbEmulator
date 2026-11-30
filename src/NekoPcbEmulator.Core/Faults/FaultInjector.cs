using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using NekoPcbEmulator.Core.Transport;

namespace NekoPcbEmulator.Core.Faults;

/// <summary>
/// One decoded request on its way through the pipeline. The device fills in what the request
/// addresses as its real dispatcher works that out, so rules match on exactly what the board
/// understood — never on a second, separate parse.
/// </summary>
public sealed class FaultOperation
{
    internal FaultOperation(long id, string connection, string text, bool replay)
    {
        Id = id;
        Connection = connection;
        Text = text;
        Replay = replay;
    }

    public long Id { get; }

    public string Connection { get; }

    /// <summary>The request as received: the ASCII statement, or the frame in hex.</summary>
    public string Text { get; }

    /// <summary>Delayed re-execution of an earlier request. Never matches rules again.</summary>
    public bool Replay { get; }

    /// <summary>Command name, e.g. <c>LIGHT</c>, <c>LCD SHOW</c>, <c>LED_SET</c>.</summary>
    public string Command { get; set; } = "";

    /// <summary>Recognised by the protocol but addressing hardware this build does not have.</summary>
    public bool Noop { get; set; }

    /// <summary>Reads state without changing it (ping, info, state, stat).</summary>
    public bool Query { get; set; }

    public bool AllLeds { get; set; }

    public List<int> Leds { get; } = [];

    public bool Lcd { get; set; }

    /// <summary>The board rejected the request on its own (ERR / NAK): nothing was executed.</summary>
    public bool Failed { get; set; }

    public bool AddressesLed(int index) => AllLeds || Leds.Contains(index);

    internal bool Addresses(FaultTarget target) => target.Kind switch
    {
        FaultTargetKind.Led => AddressesLed(target.Index),
        FaultTargetKind.AllLeds => AllLeds || Leds.Count > 0,
        FaultTargetKind.Lcd => Lcd,
        _ => true,
    };

    internal bool MatchesCommand(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter) || filter.Trim() == "*") return true;
        string wanted = filter.Trim();
        return Command.Equals(wanted, StringComparison.OrdinalIgnoreCase)
            || Command.StartsWith(wanted + " ", StringComparison.OrdinalIgnoreCase);
    }

    public string Describe()
    {
        var parts = new List<string> { Command.Length > 0 ? Command : "?" };
        if (AllLeds) parts.Add("all LEDs");
        else if (Leds.Count > 0) parts.Add("LED " + string.Join(',', Leds));
        if (Lcd) parts.Add("LCD");
        if (Noop) parts.Add("NO-OP");
        return string.Join(' ', parts);
    }
}

/// <summary>
/// A fault that stays on the board after it fired: a broken component, a dead link, a board
/// without power. Lives until <see cref="FaultInjector.Restore"/> or until <see cref="ExpiresAt"/>,
/// independently of the rule that installed it.
/// </summary>
public sealed record HardwareEffect(
    string Id,
    FaultRule Rule,
    FaultTarget Target,
    long InstalledAt,
    long ExpiresAt,
    string[]? FrozenLines = null)
{
    public FaultKind Kind => Rule.Kind;

    public FaultRuleSpec Spec => Rule.Spec;

    internal bool IsExpired(long now) => ExpiresAt > 0 && now >= ExpiresAt;

    public string Describe() => $"{Kind} {Target}" + (ExpiresAt > 0 ? $" (until +{Math.Max(0, ExpiresAt - Environment.TickCount64)} ms)" : "");
}

/// <summary>A successful claim: the rule fires on this operation.</summary>
public readonly record struct FaultHit(FaultRule Rule, bool Completed)
{
    public FaultKind Kind => Rule.Kind;

    public FaultRuleSpec Spec => Rule.Spec;
}

/// <summary>
/// Fault injection and observation for one board instance. Owns the rules, the installed
/// effects and the event log, and implements the transport-level faults shared by both
/// protocols. Protocol- and device-specific faults are applied by the device at its own stages,
/// through <see cref="Claim"/> and <see cref="Applied"/>.
///
/// Disabled by default: until <see cref="Enabled"/> is set nothing can be armed and no rule
/// matches, but telemetry still flows so the observer works on a healthy board.
///
/// Precedence is deterministic: at each stage at most one rule fires per operation, the
/// earliest armed one that matches. Installed effects compose in installation order.
/// </summary>
public sealed class FaultInjector
{
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, HeldReply> _held = new();
    private readonly ConcurrentDictionary<string, Random> _rngs = new();
    private FaultRule[] _rules = [];
    private HardwareEffect[] _effects = [];
    private long _nextRule;
    private long _nextEffect;
    private long _nextOperation;
    private long _faultsApplied;
    private long _rxChunks;
    private long _version;
    private volatile bool _enabled;

    public FaultInjector(string board, FaultBoards profile, int ledCount)
    {
        Board = board;
        Profile = profile;
        LedCount = ledCount;
    }

    public string Board { get; }

    public FaultBoards Profile { get; }

    public int LedCount { get; }

    public FaultEventLog Events { get; } = new();

    public IReadOnlyList<FaultInfo> Catalog => FaultCatalog.For(Profile);

    /// <summary>Gates arming and matching. Installed effects stay until restored.</summary>
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public IReadOnlyList<FaultRule> Rules => Volatile.Read(ref _rules);

    public int ArmedCount => Rules.Count(rule => rule.IsArmed);

    public IReadOnlyList<HardwareEffect> Effects
    {
        get
        {
            Prune();
            return Volatile.Read(ref _effects);
        }
    }

    public long Operations => Interlocked.Read(ref _nextOperation);

    public long FaultsApplied => Interlocked.Read(ref _faultsApplied);

    public long RxChunks => Interlocked.Read(ref _rxChunks);

    /// <summary>Changes whenever rules or installed effects change, so views know to repaint.</summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>
    /// Raised when a power-loss effect ends, on the thread that ended it. The device reboots:
    /// volatile state is gone, exactly as after a real power cycle.
    /// </summary>
    public event Action? PowerRestored;

    // ------------------------------------------------------------------ control plane

    public FaultRule Arm(FaultRuleSpec spec)
    {
        if (!_enabled) throw new InvalidOperationException($"Fault injection is disabled on {Board}. Enable it before arming rules.");
        byte[]? pattern = Validate(spec);

        FaultRule rule;
        lock (_gate)
        {
            long order = ++_nextRule;
            rule = new FaultRule($"{Board}/R{order}", Board, order, spec, DateTime.Now) { PatternBytes = pattern };
            _rules = [.. _rules, rule];
            Interlocked.Increment(ref _version);
        }

        Events.Publish(Board, null, 0, FaultEventKind.FaultArmed, FaultEventDirection.None, rule.Stage, spec.Describe(), rule);
        return rule;
    }

    /// <summary>Stops a rule from firing again. Effects it already installed stay until restored.</summary>
    public bool Disarm(string ruleId)
    {
        var rule = Rules.FirstOrDefault(candidate => candidate.Id == ruleId);
        if (rule is null || !rule.Cancel()) return false;

        Events.Publish(Board, null, 0, FaultEventKind.RuleDisarmed, FaultEventDirection.None, rule.Stage, rule.Spec.Describe(), rule);
        return true;
    }

    public int DisarmAll() => Rules.Count(rule => Disarm(rule.Id));

    /// <summary>Forgets rules that can no longer fire. Armed rules are kept.</summary>
    public void ClearFinished()
    {
        FaultRule[] finished;
        lock (_gate)
        {
            finished = [.. _rules.Where(rule => !rule.IsArmed)];
            _rules = [.. _rules.Where(rule => rule.IsArmed)];
        }

        // A forgotten rule's generator is never needed again.
        foreach (var rule in finished) _rngs.TryRemove(rule.Id, out _);
        Interlocked.Increment(ref _version);
    }

    /// <summary>
    /// Repairs installed effects: all of them, or those installed for exactly
    /// <paramref name="target"/>. An effect on every LED (<c>leds</c>) is only repaired by
    /// restoring <c>leds</c> or everything; restoring <c>led:2</c> leaves it in place.
    /// Restoring power reboots the board. Returns how many effects were removed.
    /// </summary>
    public int Restore(FaultTarget? target = null) => RemoveEffects(effect => target is null || effect.Target == target);

    /// <summary>Repairs one installed effect, leaving any other effect on the same component.</summary>
    public bool RestoreEffect(string effectId) => RemoveEffects(effect => effect.Id == effectId) > 0;

    private int RemoveEffects(Func<HardwareEffect, bool> which)
    {
        HardwareEffect[] removed;
        lock (_gate)
        {
            removed = [.. _effects.Where(which)];
            if (removed.Length == 0) return 0;
            _effects = [.. _effects.Except(removed)];
            Interlocked.Increment(ref _version);
        }

        foreach (var effect in removed)
            Events.Publish(Board, null, 0, FaultEventKind.EffectRestored, FaultEventDirection.None, effect.Rule.Stage,
                $"{effect.Kind} on {effect.Target} restored", effect.Rule, injected: true);

        if (removed.Any(effect => effect.Kind == FaultKind.PowerLoss)) PowerRestored?.Invoke();
        foreach (var held in _held.Keys) FlushHeld(held);
        return removed.Length;
    }

    private byte[]? Validate(FaultRuleSpec spec)
    {
        var info = FaultCatalog.Get(spec.Kind);
        if ((info.Boards & Profile) == 0)
            throw new ArgumentException($"{spec.Kind} is not available on {Board}.");

        if ((info.Targets & spec.Target.Flag) == 0)
            throw new ArgumentException($"{spec.Kind} cannot target {spec.Target}; allowed: {info.Targets}.");

        if (spec.Target.Kind == FaultTargetKind.Led && (spec.Target.Index < 0 || spec.Target.Index >= LedCount))
            throw new ArgumentException($"LED {spec.Target.Index} does not exist on {Board} (0..{LedCount - 1}).");

        if (spec.Mode is TriggerMode.CountBased or TriggerMode.NthOccurrence && spec.Count < 1)
            throw new ArgumentException("Count must be at least 1.");

        if (spec.Direction == FaultDirection.Inbound && !info.Parameters.HasFlag(FaultParameters.Direction))
            throw new ArgumentException($"{spec.Kind} only applies to the board's replies.");

        foreach (var (name, value) in new[]
                 {
                     ("DelayMs", spec.DelayMs), ("Bytes", spec.Bytes), ("PeriodMs", spec.PeriodMs),
                     ("CutoffMs", spec.CutoffMs), ("EffectDurationMs", spec.EffectDurationMs),
                 })
        {
            if (value < 0) throw new ArgumentException($"{name} cannot be negative.");
        }

        if (spec.Percent is < 0 or > 100) throw new ArgumentException("Percent must be within 0..100.");
        if (spec.PeriodMs is 0) throw new ArgumentException("PeriodMs must be positive.");

        if (string.IsNullOrWhiteSpace(spec.Pattern)) return null;
        if (!info.Parameters.HasFlag(FaultParameters.Pattern))
            throw new ArgumentException($"{spec.Kind} is decided after decoding; filter it by command, not by byte pattern.");

        return Profile == FaultBoards.Binary ? ParseHex(spec.Pattern) : Encoding.Latin1.GetBytes(spec.Pattern);
    }

    private static byte[] ParseHex(string text)
    {
        string digits = new([.. text.Where(c => !char.IsWhiteSpace(c) && c != '-' && c != ':')]);
        if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) digits = digits[2..];
        if (digits.Length == 0 || digits.Length % 2 != 0)
            throw new ArgumentException($"pattern '{text}' is not a whole number of hex bytes");

        var bytes = new byte[digits.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            if (!byte.TryParse(digits.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                throw new ArgumentException($"pattern '{text}' is not valid hex");
        }
        return bytes;
    }

    // ------------------------------------------------------------------ matching

    /// <summary>
    /// Finds the rule that fires at <paramref name="stage"/> for this operation, if any, and
    /// claims it atomically. <paramref name="applicable"/> lets the caller skip rules that make
    /// no sense for this particular reply, so they are not used up by it.
    /// </summary>
    public FaultHit? Claim(FaultStage stage, FaultOperation? operation, Func<FaultRule, bool>? applicable = null,
        ReadOnlySpan<byte> rx = default, string? connection = null)
    {
        if (!_enabled) return null;

        foreach (var rule in Volatile.Read(ref _rules))
        {
            if (rule.Stage != stage || !rule.IsArmed) continue;
            if (!Matches(rule, stage, operation, rx)) continue;
            if (applicable is not null && !applicable(rule)) continue;
            if (!rule.TryClaim(out bool completed)) continue;

            Events.Publish(Board, operation?.Connection ?? connection, operation?.Id ?? 0, FaultEventKind.FaultMatched,
                FaultEventDirection.None, stage, $"{rule.Kind}: match #{rule.Matches}", rule, injected: true);
            return new FaultHit(rule, completed);
        }
        return null;
    }

    private static bool Matches(FaultRule rule, FaultStage stage, FaultOperation? operation, ReadOnlySpan<byte> rx)
    {
        if (stage == FaultStage.RxTransport)
            return rule.PatternBytes is null || rx.IndexOf(rule.PatternBytes) >= 0;

        if (operation is null || operation.Replay) return false;
        if (!operation.MatchesCommand(rule.Spec.Command) || !operation.Addresses(rule.Spec.Target)) return false;

        // A NO-OP or a request the board rejected never executed anything, so nothing about its
        // execution can fail. Faults on the way back still apply: the reply exists.
        if (stage is FaultStage.Dispatcher or FaultStage.Execution && (operation.Noop || operation.Failed)) return false;

        // A component fault shows up when something actually drives the component.
        if (stage == FaultStage.Execution && operation.Query) return false;

        return true;
    }

    /// <summary>Records that a claimed fault was injected, and that its rule is used up if so.</summary>
    public void Applied(FaultHit hit, FaultOperation? operation, string detail, ReadOnlySpan<byte> bytes = default,
        string? connection = null)
    {
        hit.Rule.CountApplication();
        Interlocked.Increment(ref _faultsApplied);
        Events.Publish(Board, operation?.Connection ?? connection, operation?.Id ?? 0, FaultEventKind.FaultApplied,
            FaultEventDirection.None, hit.Rule.Stage, $"{hit.Kind}: {detail}", hit.Rule, injected: true, bytes);
        Consumed(hit, operation, connection);
    }

    /// <summary>A claimed fault that could not be injected. The rule moves to Failed.</summary>
    public void FailedToApply(FaultHit hit, FaultOperation? operation, string reason)
    {
        hit.Rule.Fail();
        Events.Publish(Board, operation?.Connection, operation?.Id ?? 0, FaultEventKind.FaultFailed,
            FaultEventDirection.None, hit.Rule.Stage, $"{hit.Kind}: {reason}", hit.Rule, injected: true);
    }

    private void Consumed(FaultHit hit, FaultOperation? operation, string? connection)
    {
        if (!hit.Completed) return;
        Events.Publish(Board, operation?.Connection ?? connection, operation?.Id ?? 0, FaultEventKind.RuleConsumed,
            FaultEventDirection.None, hit.Rule.Stage, $"{hit.Rule.Spec.Describe()} after {hit.Rule.Applications} application(s)",
            hit.Rule, injected: true);
    }

    /// <summary>Per-rule generator, so a seeded rule replays the same sequence every run.</summary>
    internal Random RandomFor(FaultRule rule) => _rngs.GetOrAdd(rule.Id, _ => new Random(rule.Spec.Seed ?? 0));

    // ------------------------------------------------------------------ operations and telemetry

    /// <summary>Starts a decoded request: assigns its correlation id and reports the decode.</summary>
    public FaultOperation Begin(string connection, string text, ReadOnlySpan<byte> bytes, bool replay = false)
    {
        var operation = new FaultOperation(Interlocked.Increment(ref _nextOperation), connection, text, replay);
        Events.Publish(Board, connection, operation.Id, FaultEventKind.DecodeSuccess, FaultEventDirection.Rx,
            FaultStage.Decoder, replay ? $"replay: {text}" : text, bytes: bytes);
        return operation;
    }

    public void DecodeFailed(string connection, string detail, ReadOnlySpan<byte> bytes = default) =>
        Events.Publish(Board, connection, 0, FaultEventKind.DecodeFailed, FaultEventDirection.Rx, FaultStage.Decoder, detail,
            bytes: bytes);

    /// <summary>Reports how the dispatcher handled the request: executed, NO-OP, or rejected.</summary>
    public void Dispatched(FaultOperation operation, string result)
    {
        Events.Publish(Board, operation.Connection, operation.Id, FaultEventKind.CommandDispatched, FaultEventDirection.None,
            FaultStage.Dispatcher, operation.Describe());

        if (operation.Failed)
            Events.Publish(Board, operation.Connection, operation.Id, FaultEventKind.ExecutionFailed, FaultEventDirection.None,
                FaultStage.Execution, $"rejected by the board: {result}");
        else if (operation.Noop)
            Events.Publish(Board, operation.Connection, operation.Id, FaultEventKind.CommandNoop, FaultEventDirection.None,
                FaultStage.Execution, $"{operation.Command} is INOP on this build: accepted, nothing executed");
    }

    public void Completed(FaultOperation operation, string detail) =>
        Events.Publish(Board, operation.Connection, operation.Id, FaultEventKind.ExecutionCompleted, FaultEventDirection.None,
            FaultStage.Execution, detail);

    public void OnConnected(IPortConnection connection)
    {
        Events.Publish(Board, connection.Id, 0, FaultEventKind.ConnectionChanged, FaultEventDirection.None, null,
            $"connected from {connection.Peer}");

        if (FindEffect(FaultKind.ConnectionLost) is { } linkDown)
        {
            Events.Publish(Board, connection.Id, 0, FaultEventKind.FaultApplied, FaultEventDirection.None, FaultStage.RxTransport,
                "ConnectionLost: link is down, connection dropped", linkDown.Rule, injected: true);
            connection.Close();
        }
    }

    public void OnDisconnected(IPortConnection connection)
    {
        FlushHeld(connection.Id);
        Events.Publish(Board, connection.Id, 0, FaultEventKind.ConnectionChanged, FaultEventDirection.None, null, "disconnected");
    }

    // ------------------------------------------------------------------ RX transport

    /// <summary>
    /// First stage for incoming bytes. Returns false when the bytes never reach the board;
    /// <paramref name="replaced"/> is set when they reach it altered (noise).
    /// </summary>
    public bool OnReceive(IPortConnection connection, ReadOnlySpan<byte> data, out byte[]? replaced)
    {
        replaced = null;
        Interlocked.Increment(ref _rxChunks);
        Events.Publish(Board, connection.Id, 0, FaultEventKind.RxReceived, FaultEventDirection.Rx, FaultStage.RxTransport,
            $"{data.Length} byte(s)", bytes: data);

        // Standing effects come first: a dead link or an unpowered board takes nothing in.
        if (FindEffect(FaultKind.ConnectionLost) is { } linkDown)
        {
            Standing(linkDown, connection, "link is down, connection dropped");
            connection.Close();
            return false;
        }
        if (FindEffect(FaultKind.PowerLoss) is { } unpowered)
        {
            Standing(unpowered, connection, "board has no power, bytes ignored");
            return false;
        }
        if (FindEffect(FaultKind.DeviceOffline) is { } offline)
        {
            Standing(offline, connection, "board is offline, bytes ignored");
            return false;
        }

        if (Claim(FaultStage.RxTransport, null, rx: data, connection: connection.Id) is not { } hit) return true;

        switch (hit.Kind)
        {
            case FaultKind.DroppedRequest:
                Applied(hit, null, $"{data.Length} byte(s) lost before the board", data, connection.Id);
                return false;

            case FaultKind.ConnectionLost:
                Applied(hit, null, "link dropped", data, connection.Id);
                if (hit.Spec.EffectDurationMs is > 0) Install(hit, FaultTarget.Board, null, connection.Id);
                connection.Close();
                return false;

            case FaultKind.DeviceOffline:
                Install(hit, FaultTarget.Board, null, connection.Id);
                return false;

            case FaultKind.NoiseInjection:
            {
                var noise = new byte[hit.Spec.Bytes ?? FaultCatalog.Defaults.NoiseBytes];
                var random = RandomFor(hit.Rule);
                lock (random) random.NextBytes(noise);
                replaced = [.. noise, .. data];
                Applied(hit, null, $"{noise.Length} noise byte(s) ahead of the request", replaced, connection.Id);
                return true;
            }

            case FaultKind.IntermittentConnection:
            {
                var random = RandomFor(hit.Rule);
                int roll;
                lock (random) roll = random.Next(100);
                if (roll >= (hit.Spec.Percent ?? FaultCatalog.Defaults.IntermittentPercent)) return true;
                Applied(hit, null, $"chunk lost (roll {roll})", data, connection.Id);
                return false;
            }

            default:
                FailedToApply(hit, null, "not an RX fault");
                return true;
        }
    }

    private void Standing(HardwareEffect effect, IPortConnection connection, string detail) =>
        Events.Publish(Board, connection.Id, 0, FaultEventKind.FaultApplied, FaultEventDirection.None, FaultStage.RxTransport,
            $"{effect.Kind}: {detail}", effect.Rule, injected: true);

    // ------------------------------------------------------------------ TX transport

    /// <summary>
    /// Sends the replies produced by one chunk of input, in order. Replies no TX fault touches
    /// go out together in a single write, as they always have.
    /// </summary>
    public void Send(IPortConnection connection, IReadOnlyList<(FaultOperation? Operation, byte[] Bytes)> replies)
    {
        var batch = new List<byte>();

        foreach (var (operation, bytes) in replies)
        {
            var hit = operation is null ? null : Claim(FaultStage.TxTransport, operation);
            if (hit is null)
            {
                Sent(connection, operation, bytes, null);
                batch.AddRange(bytes);
                continue;
            }

            WriteBatch(connection, batch);
            batch.Clear();
            SendFaulted(connection, operation!, bytes, hit.Value);
        }

        WriteBatch(connection, batch);
    }

    private void SendFaulted(IPortConnection connection, FaultOperation operation, byte[] bytes, FaultHit hit)
    {
        switch (hit.Kind)
        {
            case FaultKind.DroppedResponse:
                Applied(hit, operation, "reply lost after execution", bytes);
                Suppressed(connection, operation, bytes, hit, "reply dropped");
                break;

            case FaultKind.DelayedResponse:
            {
                int delay = hit.Spec.DelayMs ?? FaultCatalog.Defaults.DelayMs;
                Applied(hit, operation, $"reply held for {delay} ms");
                Thread.Sleep(delay);
                Sent(connection, operation, bytes, hit);
                Write(connection, bytes);
                break;
            }

            case FaultKind.PartialTransmission:
            {
                int keep = Math.Clamp(hit.Spec.Bytes ?? bytes.Length / 2, 1, Math.Max(1, bytes.Length - 1));
                byte[] part = bytes[..keep];
                Applied(hit, operation, $"sent {keep} of {bytes.Length} byte(s)", part);
                Sent(connection, operation, part, hit);
                Write(connection, part);
                break;
            }

            case FaultKind.FragmentedTransmission:
            {
                int size = Math.Max(1, hit.Spec.Bytes ?? FaultCatalog.Defaults.FragmentBytes);
                int gap = hit.Spec.DelayMs ?? FaultCatalog.Defaults.FragmentGapMs;
                Applied(hit, operation, $"reply split in {(bytes.Length + size - 1) / size} piece(s) of {size} byte(s), {gap} ms apart");
                Sent(connection, operation, bytes, hit);
                for (int offset = 0; offset < bytes.Length; offset += size)
                {
                    if (offset > 0 && gap > 0) Thread.Sleep(gap);
                    Write(connection, bytes.AsSpan(offset, Math.Min(size, bytes.Length - offset)));
                }
                break;
            }

            case FaultKind.DuplicateResponse:
                Applied(hit, operation, "reply sent twice");
                Sent(connection, operation, bytes, hit);
                Sent(connection, operation, bytes, hit);
                Write(connection, (ReadOnlySpan<byte>)[.. bytes, .. bytes]);
                break;

            case FaultKind.ConcatenatedFrames:
            {
                int flush = hit.Spec.DelayMs ?? FaultCatalog.Defaults.ConcatenateFlushMs;
                Applied(hit, operation, $"reply held to go out with the next one (at most {flush} ms)");
                Hold(connection, operation, bytes, flush);
                break;
            }

            default:
                FailedToApply(hit, operation, "not a TX fault");
                Sent(connection, operation, bytes, null);
                Write(connection, bytes);
                break;
        }
    }

    private void Sent(IPortConnection connection, FaultOperation? operation, ReadOnlySpan<byte> bytes, FaultHit? hit) =>
        Events.Publish(Board, connection.Id, operation?.Id ?? 0, FaultEventKind.TxSent, FaultEventDirection.Tx,
            FaultStage.TxTransport, $"{bytes.Length} byte(s)", hit?.Rule, hit is not null, bytes);

    /// <summary>Reports a reply that the board produced but did not send.</summary>
    public void Suppressed(IPortConnection connection, FaultOperation? operation, ReadOnlySpan<byte> bytes, FaultHit hit, string why) =>
        Events.Publish(Board, connection.Id, operation?.Id ?? 0, FaultEventKind.TxSuppressed, FaultEventDirection.Tx,
            hit.Rule.Stage, why, hit.Rule, injected: true, bytes);

    private void Write(IPortConnection connection, ReadOnlySpan<byte> bytes)
    {
        if (_held.TryRemove(connection.Id, out var held))
        {
            held.Cancel();
            byte[] joined = [.. held.Bytes, .. bytes];
            connection.Send(joined);
            return;
        }
        if (!bytes.IsEmpty) connection.Send(bytes);
    }

    /// <summary>Writes accumulated replies. An empty batch writes nothing, so a held reply stays held.</summary>
    private void WriteBatch(IPortConnection connection, List<byte> bytes)
    {
        if (bytes.Count > 0) Write(connection, (ReadOnlySpan<byte>)[.. bytes]);
    }

    private void Hold(IPortConnection connection, FaultOperation operation, byte[] bytes, int flushMs)
    {
        Sent(connection, operation, bytes, null);
        var held = _held.AddOrUpdate(connection.Id,
            _ => new HeldReply(connection, bytes),
            (_, existing) => { existing.Cancel(); return new HeldReply(connection, [.. existing.Bytes, .. bytes]); });
        held.Arm(flushMs, () => FlushHeld(connection.Id));
    }

    private void FlushHeld(string connectionId)
    {
        if (!_held.TryRemove(connectionId, out var held)) return;
        held.Cancel();
        if (held.Connection.IsOpen) held.Connection.Send(held.Bytes);
    }

    private sealed class HeldReply(IPortConnection connection, byte[] bytes)
    {
        private Timer? _timer;

        public IPortConnection Connection { get; } = connection;

        public byte[] Bytes { get; } = bytes;

        public void Arm(int milliseconds, Action flush) =>
            _timer = new Timer(_ => flush(), null, Math.Max(1, milliseconds), Timeout.Infinite);

        public void Cancel() => _timer?.Dispose();
    }

    /// <summary>Runs <paramref name="action"/> later, for delayed execution. Never on the caller's thread.</summary>
    public void Schedule(int delayMs, Action action) =>
        _ = Task.Delay(Math.Max(0, delayMs)).ContinueWith(_ => action(), TaskScheduler.Default);

    // ------------------------------------------------------------------ effects

    /// <summary>
    /// Installs the lasting effect of a fired rule and reports it as applied. When an equivalent
    /// effect is already on that component — the same rule firing again, or another rule doing
    /// the same damage — that effect's duration is refreshed instead of stacking a copy; what it
    /// captured, like a frozen LCD, is kept.
    /// </summary>
    public HardwareEffect Install(FaultHit hit, FaultTarget target, FaultOperation? operation, string? connection = null,
        string[]? frozenLines = null)
    {
        long now = Environment.TickCount64;
        int duration = hit.Spec.EffectDurationMs ?? 0;
        long expires = duration > 0 ? now + duration : 0;
        HardwareEffect effect;
        bool refreshed;
        lock (_gate)
        {
            int existing = Array.FindIndex(_effects, candidate => candidate.Target == target && Equivalent(candidate.Spec, hit.Spec));
            refreshed = existing >= 0;
            if (refreshed)
            {
                effect = _effects[existing] with { ExpiresAt = expires };
                _effects = [.. _effects[..existing], effect, .. _effects[(existing + 1)..]];
            }
            else
            {
                effect = new HardwareEffect($"{Board}/E{++_nextEffect}", hit.Rule, target, now, expires, frozenLines);
                _effects = [.. _effects, effect];
            }
            Interlocked.Increment(ref _version);
        }

        string lifetime = duration > 0 ? $" for {duration} ms" : " until restored";
        Applied(hit, operation, refreshed ? $"effect on {target} still active, refreshed{lifetime}" : $"effect on {target} installed{lifetime}",
            connection: connection);
        return effect;
    }

    /// <summary>
    /// Two effects that would break the component the same way. A second one would change nothing
    /// on the board, only clutter the list and make a restore look like it did nothing.
    /// </summary>
    private static bool Equivalent(FaultRuleSpec installed, FaultRuleSpec incoming) =>
        installed.Kind == incoming.Kind &&
        installed.Color == incoming.Color &&
        installed.Channel == incoming.Channel &&
        installed.Percent == incoming.Percent &&
        installed.PeriodMs == incoming.PeriodMs &&
        installed.CutoffMs == incoming.CutoffMs &&
        installed.Seed == incoming.Seed;

    private HardwareEffect? FindEffect(FaultKind kind)
    {
        Prune();
        foreach (var effect in Volatile.Read(ref _effects))
            if (effect.Kind == kind) return effect;
        return null;
    }

    public bool IsPoweredDown => FindEffect(FaultKind.PowerLoss) is not null;

    /// <summary>True while an effect changes the picture with time: blinking or about to expire.</summary>
    public bool IsAnimating => Volatile.Read(ref _effects).Any(effect =>
        effect.ExpiresAt > 0 || effect.Kind is FaultKind.IntermittentLed or FaultKind.PrematureTimeout);

    private void Prune()
    {
        long now = Environment.TickCount64;
        if (!Volatile.Read(ref _effects).Any(effect => effect.IsExpired(now))) return;

        HardwareEffect[] expired;
        lock (_gate)
        {
            expired = [.. _effects.Where(effect => effect.IsExpired(now))];
            if (expired.Length == 0) return;
            _effects = [.. _effects.Except(expired)];
            Interlocked.Increment(ref _version);
        }

        foreach (var effect in expired)
            Events.Publish(Board, null, 0, FaultEventKind.EffectRestored, FaultEventDirection.None, effect.Rule.Stage,
                $"{effect.Kind} on {effect.Target} ended after its effect duration", effect.Rule, injected: true);

        if (expired.Any(effect => effect.Kind == FaultKind.PowerLoss)) PowerRestored?.Invoke();
    }

    /// <summary>
    /// What LED <paramref name="index"/> actually emits, given what it was told to do. Effects
    /// apply in installation order, so a later one wins where two disagree.
    /// </summary>
    public (bool On, Rgba Color) EffectiveLed(int index, bool on, Rgba color, int remainingMs, int durationMs, Rgba? expiredColor)
    {
        var effects = Effects;
        if (effects.Count == 0) return (on, color);

        long now = Environment.TickCount64;
        foreach (var effect in effects)
        {
            if (effect.Kind == FaultKind.PowerLoss) return (false, Rgba.Off);
            if (!effect.Target.CoversLed(index)) continue;

            var spec = effect.Spec;
            switch (effect.Kind)
            {
                case FaultKind.LedStuckOff:
                    on = false;
                    break;

                case FaultKind.LedStuckOn:
                    on = true;
                    color = Rgba.FromPacked(spec.Color ?? FaultCatalog.Defaults.StuckOnColor);
                    break;

                case FaultKind.ColorChannelFailure:
                    color = (spec.Channel ?? ColorChannel.Red) switch
                    {
                        ColorChannel.Green => color with { G = 0 },
                        ColorChannel.Blue => color with { B = 0 },
                        _ => color with { R = 0 },
                    };
                    break;

                case FaultKind.IncorrectColor:
                    if (on) color = spec.Color is { } wrong ? Rgba.FromPacked(wrong) : new Rgba(color.B, color.R, color.G, color.A);
                    break;

                case FaultKind.IntermittentLed:
                {
                    long half = Math.Max(1, (spec.PeriodMs ?? FaultCatalog.Defaults.PeriodMs) / 2);
                    if (on && (now - effect.InstalledAt) / half % 2 == 1) on = false;
                    break;
                }

                case FaultKind.BrightnessMismatch:
                    color = color with { A = (byte)(color.A * (spec.Percent ?? FaultCatalog.Defaults.BrightnessPercent) / 100) };
                    break;

                case FaultKind.LedTimeoutIgnored:
                    if (!on && expiredColor is { } kept)
                    {
                        on = true;
                        color = kept;
                    }
                    break;

                case FaultKind.PrematureTimeout:
                    if (on && durationMs > 0 && durationMs - remainingMs >= (spec.CutoffMs ?? FaultCatalog.Defaults.CutoffMs))
                        on = false;
                    break;
            }
        }
        return (on, color);
    }

    /// <summary>What the LCD glass actually shows, given the lines it was told to display.</summary>
    public string[] EffectiveLcd(string[] lines)
    {
        var effects = Effects;
        if (effects.Count == 0) return lines;

        foreach (var effect in effects)
        {
            switch (effect.Kind)
            {
                case FaultKind.PowerLoss:
                case FaultKind.LcdBlank:
                    lines = [.. lines.Select(_ => "")];
                    break;

                case FaultKind.LcdFrozen:
                    lines = effect.FrozenLines ?? lines;
                    break;

                case FaultKind.LcdCharacterCorruption:
                    lines = Corrupt(lines, effect.Spec.Seed ?? 0, effect.Spec.Percent ?? FaultCatalog.Defaults.CorruptionPercent);
                    break;
            }
        }
        return lines;
    }

    private const string GlitchGlyphs = "#%&@$?*§¤¿";

    /// <summary>Same seed, same cells, same glyphs: the corruption does not flicker and replays exactly.</summary>
    private static string[] Corrupt(string[] lines, int seed, int percent)
    {
        var result = new string[lines.Length];
        for (int row = 0; row < lines.Length; row++)
        {
            var chars = lines[row].ToCharArray();
            for (int column = 0; column < chars.Length; column++)
            {
                if (char.IsWhiteSpace(chars[column])) continue;
                uint hash = Mix((uint)seed, (uint)row, (uint)column);
                if (hash % 100 < percent) chars[column] = GlitchGlyphs[(int)(hash / 100 % (uint)GlitchGlyphs.Length)];
            }
            result[row] = new string(chars);
        }
        return result;
    }

    private static uint Mix(uint seed, uint row, uint column)
    {
        uint hash = seed * 0x9E3779B1u ^ row * 0x85EBCA77u ^ column * 0xC2B2AE3Du;
        hash ^= hash >> 15;
        hash *= 0x2C1B3C6Du;
        hash ^= hash >> 12;
        return hash;
    }
}
