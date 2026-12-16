// Text pasted into the terminal (the clipboard, untrusted): every control character but tab, CR and LF is dropped, so
// an ESC (or the 8-bit CSI) cannot end bracketed paste early (ESC[201~) and have the rest run as typed commands, nor
// send any other sequence to the program. xterm.js 6.0.0's paste does not filter them. Windows only (the Mac pastes
// through SwiftTerm).
namespace Histq.Core;

public static class TerminalPaste
{
    /// <summary><paramref name="text"/> without its control characters (C0, DEL and C1), except tab, CR and LF.</summary>
    public static string Safe(string text)
    {
        var safe = new System.Text.StringBuilder(text.Length);
        foreach (var c in text)
            if (c is '\t' or '\r' or '\n' || !char.IsControl(c))
                safe.Append(c);
        return safe.ToString();
    }
}
