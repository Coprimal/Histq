// Ported from App/Settings/TerminalSettings.swift at ee39bcc (monospacedFonts, 136-165): the installed monospaced font
// families, listed off the main thread for Settings › Terminal's Font row. Windows: Win2D's view of the DirectWrite
// system font set (CanvasFontSet.GetSystemFontSet, each family's first face's CanvasFontFace.IsMonospaced, which is
// IDWriteFontFace1::IsMonospacedFont), so no DirectWrite COM is declared by hand; the stored value is the family name
// itself (what the terminal page's CSS font-family takes), not a face name as on the Mac.
using System.Globalization;
using Histq.App.Shell;
using Microsoft.Graphics.Canvas.Text;

namespace Histq.App.Terminal;

/// <summary>The installed monospaced font families. Any thread.</summary>
internal static class MonospaceFonts
{
    /// <summary>The family names of the installed monospaced fonts (in the user's language, else US English, else the
    /// font's first name), de-duplicated (ignoring case) and sorted; listed on a background thread. Empty when the
    /// system font set cannot be read. Never throws.</summary>
    public static Task<IReadOnlyList<string>> ListAsync() => Task.Run(List);

    private static IReadOnlyList<string> List()
    {
        try
        {
            string locale = CultureInfo.CurrentUICulture.Name;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var names = new SortedSet<string>(StringComparer.CurrentCultureIgnoreCase);
            using CanvasFontSet set = CanvasFontSet.GetSystemFontSet();
            foreach (CanvasFontFace face in set.Fonts)
            {
                using (face)
                {
                    // A family is judged by its first face, as the families of the system collection are.
                    if (Name(face.FamilyNames, locale) is { } name && seen.Add(name) && !name.StartsWith('@')
                        && face.IsMonospaced)
                        names.Add(name);
                }
            }

            return [.. names];
        }
        catch (Exception error)
        {
            CrashLog.Recovered("MonospaceFonts (no font list)", error);
            return [];
        }
    }

    /// <summary>The name for <paramref name="locale"/>, else en-us, else the first one; null for none.</summary>
    private static string? Name(IReadOnlyDictionary<string, string> names, string locale)
    {
        string? english = null;
        string? first = null;
        foreach ((string key, string value) in names)
        {
            if (string.IsNullOrWhiteSpace(value))
                continue;
            if (locale.Length > 0 && string.Equals(key, locale, StringComparison.OrdinalIgnoreCase))
                return value.Trim();
            if (english is null && string.Equals(key, "en-us", StringComparison.OrdinalIgnoreCase))
                english = value;
            first ??= value;
        }

        return (english ?? first)?.Trim();
    }
}
