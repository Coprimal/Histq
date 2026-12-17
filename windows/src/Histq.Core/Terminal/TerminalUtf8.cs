// The terminal drawer's catch-up after a hide (TerminalSession.CatchUp in the App): the page's UTF-8 decoder starts
// again when the view stops being live, so a character whose first bytes went out just before the hide lost them with
// it. The catch-up starts that many bytes earlier, from the character's lead byte. Windows only (the Mac's SwiftTerm
// view is never torn down while the shell runs).
namespace Histq.Core;

public static class TerminalUtf8
{
    /// <summary>
    /// How many of the last bytes of <paramref name="before"/> (the bytes posted before a cut, at most the last 3 read)
    /// are the start of a UTF-8 character the cut left unfinished: its lead byte and the continuation bytes after it,
    /// 1 to 3; 0 when the last character is complete, or when no lead byte is among the last 3 bytes (stray
    /// continuation bytes, which a decoder never holds back).
    /// </summary>
    public static int UnfinishedLength(ReadOnlySpan<byte> before)
    {
        int stop = Math.Max(0, before.Length - 3);
        for (int index = before.Length - 1; index >= stop; index--)
        {
            byte value = before[index];
            if ((value & 0xC0) == 0x80)
                continue;
            int have = before.Length - index;
            return have < SequenceLength(value) ? have : 0;
        }

        return 0;
    }

    /// <summary>The bytes of the character <paramref name="lead"/> starts: 2 to 4 for a lead byte, 1 for ASCII and for
    /// a byte no UTF-8 character starts with (0xC0, 0xC1, 0xF5 and up), which a decoder replaces at once.</summary>
    private static int SequenceLength(byte lead) => lead switch
    {
        >= 0xC2 and <= 0xDF => 2,
        >= 0xE0 and <= 0xEF => 3,
        >= 0xF0 and <= 0xF4 => 4,
        _ => 1,
    };
}
