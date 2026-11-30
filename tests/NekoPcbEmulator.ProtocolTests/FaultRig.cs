using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using NekoPcbEmulator.Core;
using NekoPcbEmulator.Core.Devices;
using NekoPcbEmulator.Core.Devices.PcbA;
using NekoPcbEmulator.Core.Devices.PcbB;
using NekoPcbEmulator.Core.Faults;

namespace NekoPcbEmulator.ProtocolTests;

/// <summary>
/// One isolated board on its own loopback TCP port, with fault injection enabled and a raw
/// client attached. Raw on purpose: fault tests need to see exactly the bytes that arrive,
/// including the broken ones, and to notice silence and dropped links.
/// </summary>
internal sealed class FaultRig : IDisposable
{
    private static int _instances;
    private readonly List<RawClient> _clients = [];

    private FaultRig(PcbDevice device)
    {
        Device = device;
        Host = new PcbHost(device, 0, $"fault-tests-{Interlocked.Increment(ref _instances)}") { Kind = PortKind.Tcp };
        Host.PowerOn();
        Port = new Uri(Host.Endpoint).Port;
        Faults = device.Faults ?? throw new InvalidOperationException($"{device.DisplayName} has no fault injector");
        Faults.Enabled = true;
        Client = Connect();
    }

    public static FaultRig Ascii() => new(new PcbADevice(new LogSink(), simplified: true));

    public static FaultRig Binary() => new(new PcbBDevice(new LogSink()));

    public PcbDevice Device { get; }

    public PcbADevice A => (PcbADevice)Device;

    public PcbBDevice B => (PcbBDevice)Device;

    public PcbHost Host { get; }

    public int Port { get; }

    public FaultInjector Faults { get; }

    public RawClient Client { get; private set; }

    public RawClient Connect()
    {
        var client = new RawClient(Port);
        _clients.Add(client);
        return client;
    }

    public RawClient Reconnect()
    {
        Client = Connect();
        return Client;
    }

    /// <summary>Arms a rule built from the catalogue defaults, exactly as the controller window does.</summary>
    public FaultRule Arm(FaultKind kind, Func<FaultRuleSpec, FaultRuleSpec>? configure = null)
    {
        var spec = FaultCatalog.CreateSpec(kind);
        return Faults.Arm(configure is null ? spec : configure(spec));
    }

    /// <summary>ASCII round trip: the text of whatever came back, empty when nothing did.</summary>
    public string Ask(string statement, int waitMs = 800) => Client.SendAndRead(statement, waitMs);

    private byte _sequence;

    public byte NextSequence() => ++_sequence;

    /// <summary>Binary round trip: the raw bytes of whatever came back.</summary>
    public byte[] Request(byte command, byte[] payload, int waitMs = 800, byte? sequence = null)
    {
        Client.Send(WireClient.Frame(sequence ?? NextSequence(), command, payload));
        return Client.Collect(waitMs);
    }

    public List<FaultEvent> EventsFor(long operation) => [.. Faults.Events.All().Where(entry => entry.Operation == operation)];

    public List<string> CodesFor(long operation) => [.. EventsFor(operation).Select(entry => entry.Code)];

    public void Dispose()
    {
        foreach (var client in _clients) client.Dispose();
        Host.Dispose();
    }
}

/// <summary>A socket that reports exactly what arrives, and when the board hangs up.</summary>
internal sealed class RawClient : IDisposable
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;

    public RawClient(int port)
    {
        _client = new TcpClient("127.0.0.1", port) { NoDelay = true };
        _stream = _client.GetStream();
    }

    public bool Closed { get; private set; }

    public void Send(ReadOnlySpan<byte> bytes)
    {
        try
        {
            _stream.Write(bytes);
            _stream.Flush();
        }
        catch (IOException)
        {
            Closed = true;
        }
    }

    public void Send(string text) => Send(Encoding.Latin1.GetBytes(text));

    public string SendAndRead(string text, int waitMs = 800)
    {
        Send(text);
        return Encoding.Latin1.GetString(Collect(waitMs));
    }

    /// <summary>
    /// Everything that arrives: waits up to <paramref name="waitMs"/> for the first byte, then
    /// until the link has been quiet for <paramref name="quietMs"/>. Notices a closed link.
    /// </summary>
    public byte[] Collect(int waitMs = 800, int quietMs = 80)
    {
        var result = new List<byte>();
        var buffer = new byte[4096];
        var clock = Stopwatch.StartNew();
        long last = -1;

        while (!Closed)
        {
            long now = clock.ElapsedMilliseconds;
            if (last >= 0 ? now - last >= quietMs : now >= waitMs) break;

            bool readable;
            try
            {
                readable = _client.Client.Poll(5_000, SelectMode.SelectRead);
            }
            catch (Exception)
            {
                Closed = true;
                break;
            }
            if (!readable) continue;

            try
            {
                int available = _client.Available;
                if (available == 0)
                {
                    Closed = true;
                    break;
                }

                int read = _stream.Read(buffer, 0, Math.Min(buffer.Length, available));
                if (read <= 0)
                {
                    Closed = true;
                    break;
                }

                result.AddRange(buffer.AsSpan(0, read));
                last = clock.ElapsedMilliseconds;
            }
            catch (IOException)
            {
                Closed = true;
            }
        }

        return [.. result];
    }

    /// <summary>Waits for the board to hang up, up to <paramref name="waitMs"/>.</summary>
    public bool WaitClosed(int waitMs = 1000)
    {
        Collect(waitMs, quietMs: waitMs);
        return Closed;
    }

    public void Dispose() => _client.Dispose();
}

/// <summary>A frame found in raw bytes by the test's own scanner, valid or not.</summary>
internal sealed record ParsedFrame(int Offset, byte Length, byte Sequence, byte Command, byte[] Payload, bool CrcOk);

internal static class Frames
{
    /// <summary>Scans for <c>A5 5A</c> and reads each complete frame, checking its CRC independently.</summary>
    public static List<ParsedFrame> Parse(byte[] raw)
    {
        var frames = new List<ParsedFrame>();
        int i = 0;
        while (i + 2 < raw.Length)
        {
            if (raw[i] != 0xA5 || raw[i + 1] != 0x5A)
            {
                i++;
                continue;
            }

            byte length = raw[i + 2];
            int total = length + 5;
            if (length < 2 || i + total > raw.Length)
            {
                i++;
                continue;
            }

            ushort crc = WireClient.Crc(raw.AsSpan(i + 2, length + 1));
            ushort received = (ushort)((raw[i + total - 2] << 8) | raw[i + total - 1]);
            frames.Add(new ParsedFrame(i, length, raw[i + 3], raw[i + 4], raw[(i + 5)..(i + 3 + length)], crc == received));
            i += total;
        }
        return frames;
    }

    public static ParsedFrame Single(byte[] raw)
    {
        var frames = Parse(raw);
        if (frames.Count != 1)
            throw new InvalidDataException($"Expected one frame, found {frames.Count} in {Convert.ToHexString(raw)}");
        return frames[0];
    }
}
