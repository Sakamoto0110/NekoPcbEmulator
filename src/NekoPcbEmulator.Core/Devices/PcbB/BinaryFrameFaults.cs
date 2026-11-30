using NekoPcbEmulator.Core.Faults;

namespace NekoPcbEmulator.Core.Devices.PcbB;

/// <summary>
/// Reply-frame faults for the framed binary protocol. Each takes a real reply frame
/// (<c>A5 5A LEN SEQ CMD DATA CRC16</c>) and damages it in one documented way. Two families
/// are kept apart on purpose:
/// <list type="bullet">
///   <item>integrity faults leave the CRC stale (<see cref="FaultKind.InvalidCrc"/>,
///   <see cref="FaultKind.PayloadCorruption"/>): a decoder must reject the frame;</item>
///   <item>semantic faults recompute LEN and CRC (<see cref="FaultKind.TruncatedFrame"/>,
///   <see cref="FaultKind.InvalidPayloadValue"/>, <see cref="FaultKind.InvalidFrameLength"/>,
///   <see cref="FaultKind.InvalidOpcode"/>): the frame passes the CRC and the consumer has to
///   validate the content itself.</item>
/// </list>
/// </summary>
internal static class BinaryFrameFaults
{
    /// <summary>An opcode and a payload value no reply uses.</summary>
    private const byte Unused = 0xEE;

    private static int PayloadLength(byte[] frame) => frame.Length - BinaryFrame.Overhead - BinaryFrame.MinBodyLength;

    /// <summary>False when the fault has nothing to act on in this frame, so the rule waits for one that does.</summary>
    public static bool Applies(FaultKind kind, FaultRuleSpec spec, byte[] frame) => kind switch
    {
        FaultKind.PayloadCorruption or FaultKind.InvalidPayloadValue => PayloadLength(frame) > 0,
        FaultKind.TruncatedFrame => PayloadLength(frame) >= Math.Max(1, spec.Bytes ?? FaultCatalog.Defaults.TruncatedFrameBytes),
        _ => true,
    };

    /// <summary>Which payload byte a corruption hits: chosen by the seed, so it replays exactly.</summary>
    public static int PayloadIndex(FaultRuleSpec spec, int payloadLength) =>
        payloadLength <= 0 ? 0 : (int)((uint)(spec.Seed ?? 0) % (uint)payloadLength);

    public static (byte[] Bytes, string Detail) Apply(FaultKind kind, FaultRuleSpec spec, byte[] reply, Random random)
    {
        byte[] frame = [.. reply];

        switch (kind)
        {
            case FaultKind.InvalidCrc:
                frame[^2] ^= 0xFF;
                frame[^1] ^= 0xFF;
                return (frame, $"CRC {Crc(reply):X4} sent as {Crc(frame):X4}");

            case FaultKind.PayloadCorruption:
            {
                int index = PayloadIndex(spec, PayloadLength(frame));
                frame[5 + index] ^= 0xFF;
                return (frame, $"payload byte {index} {reply[5 + index]:X2} -> {frame[5 + index]:X2}, CRC left stale");
            }

            case FaultKind.InvalidPayloadValue:
            {
                frame[5] = frame[5] == Unused ? (byte)(Unused + 1) : Unused;
                Reseal(frame);
                return (frame, $"payload byte 0 {reply[5]:X2} -> {frame[5]:X2}, CRC recomputed");
            }

            case FaultKind.TruncatedFrame:
            {
                int cut = Math.Max(1, spec.Bytes ?? FaultCatalog.Defaults.TruncatedFrameBytes);
                var shorter = new byte[frame.Length - cut];
                frame.AsSpan(0, shorter.Length - 2).CopyTo(shorter);
                shorter[2] = (byte)(frame[2] - cut);
                Reseal(shorter);
                return (shorter, $"last {cut} payload byte(s) cut, LEN {frame[2]} -> {shorter[2]}, CRC recomputed");
            }

            case FaultKind.InvalidFrameLength:
                frame[2] = 0x01;
                Reseal(frame);
                return (frame, $"LEN {reply[2]} -> 1 (minimum is 2), CRC recomputed");

            case FaultKind.InvalidOpcode:
                frame[4] = Unused;
                Reseal(frame);
                return (frame, $"CMD {PcbBCommand.Name(reply[4])} -> 0x{Unused:X2}, CRC recomputed");

            case FaultKind.InvalidFrameBoundary:
                frame[1] = BinaryFrame.Sof0;
                return (frame, "sync word A5 5A sent as A5 A5");

            case FaultKind.Desynchronization:
                return ([BinaryFrame.Sof0, BinaryFrame.Sof1, 0xFF, .. frame],
                    "false sync A5 5A FF ahead of the reply: a decoder waits for 260 bytes before it can resync");

            default:
                return (frame, "unchanged");
        }
    }

    private static ushort Crc(byte[] frame) => (ushort)((frame[^2] << 8) | frame[^1]);

    /// <summary>Recomputes the CRC over LEN and the body, as a sender would.</summary>
    private static void Reseal(byte[] frame)
    {
        ushort crc = Crc16Ccitt.Compute(frame.AsSpan(2, frame.Length - 4));
        frame[^2] = (byte)(crc >> 8);
        frame[^1] = (byte)crc;
    }
}
