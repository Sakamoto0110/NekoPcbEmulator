using System.Text;
using NekoPcbEmulator.Core.Faults;

namespace NekoPcbEmulator.Core.Devices.PcbA;

/// <summary>
/// Reply-stage faults for the raw ASCII protocol. Each one takes the reply the board really
/// produced (<c>OK</c>, <c>OK &lt;payload&gt;</c> or <c>ERR &lt;code&gt; &lt;detail&gt;</c>, without its
/// terminator) and damages it in one specific, documented way. Nothing here invents a token,
/// code or field the protocol does not have: the corruptions are of real replies.
/// </summary>
internal static class AsciiResponseFaults
{
    private const string Terminator = ";\r\n";

    private static readonly Encoding Wire = Encoding.Latin1;

    /// <summary>False when the fault has nothing to act on in this reply, so the rule waits for one that does.</summary>
    public static bool Applies(FaultKind kind, string reply) => kind switch
    {
        FaultKind.InvalidFieldValue => reply.Contains('='),
        FaultKind.TruncatedResponse or FaultKind.MalformedResponse or FaultKind.InvalidEncoding => reply.Length >= 2,
        _ => true,
    };

    public static (byte[] Bytes, string Detail) Apply(FaultKind kind, FaultRuleSpec spec, string reply, Random random)
    {
        int middle = reply.Length / 2;

        switch (kind)
        {
            case FaultKind.MalformedResponse:
                return (Wire.GetBytes(reply[..middle] + ";" + reply[middle..] + Terminator),
                    $"stray ';' after byte {middle}: one reply frames as two");

            case FaultKind.TruncatedResponse:
            {
                int keep = Math.Clamp(spec.Bytes ?? middle, 1, reply.Length - 1);
                return (Wire.GetBytes(reply[..keep] + Terminator), $"cut to {keep} of {reply.Length} character(s), still terminated");
            }

            case FaultKind.MissingDelimiter:
                return (Wire.GetBytes(reply), "sent without its ';' terminator");

            case FaultKind.InvalidEncoding:
                return ([.. Wire.GetBytes(reply[..middle]), 0xFF, 0xFE, .. Wire.GetBytes(reply[middle..] + Terminator)],
                    $"non-ASCII bytes FF FE inserted after byte {middle}");

            case FaultKind.InvalidFieldValue:
            {
                int equals = reply.IndexOf('=');
                int end = reply.IndexOf(' ', equals);
                if (end < 0) end = reply.Length;
                string field = reply[(reply.LastIndexOf(' ', equals) + 1)..equals];
                return (Wire.GetBytes(reply[..(equals + 1)] + "x?" + reply[end..] + Terminator),
                    $"{field} value replaced with 'x?'");
            }

            case FaultKind.UnexpectedResponse:
            {
                string other = reply == "OK PONG" ? "OK" : "OK PONG";
                return (Wire.GetBytes(other + Terminator), $"answered '{other}', which belongs to another command");
            }

            case FaultKind.InvalidResponseToken:
            {
                string garbled = reply.StartsWith("OK", StringComparison.Ordinal) ? "0K" + reply[2..]
                    : reply.StartsWith("ERR", StringComparison.Ordinal) ? "3RR" + reply[3..]
                    : "?" + reply;
                return (Wire.GetBytes(garbled + Terminator), $"status token garbled: '{garbled.Split(' ')[0]}'");
            }

            case FaultKind.TrailingGarbage:
            {
                int count = Math.Max(1, spec.Bytes ?? FaultCatalog.Defaults.GarbageBytes);
                var garbage = new char[count];
                lock (random)
                {
                    for (int i = 0; i < count; i++)
                    {
                        char c;
                        do c = (char)random.Next(0x21, 0x7F);
                        while (c is ';' or '\\');
                        garbage[i] = c;
                    }
                }
                return (Wire.GetBytes(reply + Terminator + new string(garbage)), $"{count} unterminated garbage byte(s) after the reply");
            }

            default:
                return (Wire.GetBytes(reply + Terminator), "unchanged");
        }
    }
}
