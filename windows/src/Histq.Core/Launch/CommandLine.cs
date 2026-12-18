using System.Text;

namespace Histq.Core;

/// <summary>
/// The raw command line of a launch (a second launch's arguments reach the running instance as one string) and the
/// registry entries of the <c>.histqws</c> file association, as plain data so a test guards both without a registry.
/// </summary>
public static class CommandLine
{
    /// <summary>The file extension Histq opens as a workspace.</summary>
    public const string Extension = ".histqws";

    /// <summary>The ProgId the extension points at.</summary>
    public const string ProgId = "Histq.Workspace";

    /// <summary>One registry value under <c>HKCU\Software\Classes</c>: <see cref="ValueName"/> null is the key's default
    /// value.</summary>
    public readonly record struct RegistryEntry(string SubKey, string? ValueName, string Value);

    /// <summary>
    /// Splits <paramref name="commandLine"/> (the arguments only, no program name) by the CommandLineToArgvW rules:
    /// spaces and tabs separate, double quotes group, 2n backslashes before a quote are n backslashes and the quote
    /// toggles, 2n+1 are n backslashes and a literal quote, other backslashes are literal, an unterminated quote runs to
    /// the end. A path ending in a backslash inside quotes (<c>"C:\a b\"</c>) therefore swallows its closing quote, as in
    /// every Windows program.
    /// </summary>
    public static IReadOnlyList<string> Split(string? commandLine)
    {
        var arguments = new List<string>();
        if (string.IsNullOrWhiteSpace(commandLine))
            return arguments;

        var current = new StringBuilder();
        bool inQuotes = false, started = false;
        for (var i = 0; i < commandLine.Length; i++)
        {
            char c = commandLine[i];
            if (c == '\\')
            {
                var slashes = 0;
                while (i < commandLine.Length && commandLine[i] == '\\')
                {
                    slashes++;
                    i++;
                }
                started = true;
                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    current.Append('\\', slashes / 2);
                    if (slashes % 2 == 1)
                        current.Append('"');
                    else
                        inQuotes = !inQuotes;
                }
                else
                {
                    current.Append('\\', slashes);
                    i--;
                }
            }
            else if (c == '"')
            {
                inQuotes = !inQuotes;
                started = true;
            }
            else if (!inQuotes && (c == ' ' || c == '\t'))
            {
                if (started)
                    arguments.Add(current.ToString());
                current.Clear();
                started = false;
            }
            else
            {
                current.Append(c);
                started = true;
            }
        }
        if (started)
            arguments.Add(current.ToString());
        return arguments;
    }

    /// <summary>
    /// The registry entries that make Explorer open a <c>.histqws</c> file with <paramref name="exePath"/>, in the order
    /// they are written. The exe and <c>%1</c> are both quoted, so a path with spaces or <c>&amp;</c> reaches
    /// <see cref="Split"/> as one argument.
    /// </summary>
    /// <exception cref="ArgumentException">The path is empty, not rooted, or holds a double quote.</exception>
    public static IReadOnlyList<RegistryEntry> AssociationEntries(string exePath)
    {
        // A drive path is checked by hand: Path.IsPathRooted reads it per OS, so it would refuse "C:\..." on the Mac.
        bool rooted = exePath is [var drive, ':', '\\' or '/', ..] && char.IsAsciiLetter(drive) || Path.IsPathRooted(exePath);
        if (string.IsNullOrEmpty(exePath) || !rooted || exePath.Contains('"', StringComparison.Ordinal))
            throw new ArgumentException("The exe path must be rooted and hold no double quote.", nameof(exePath));

        return
        [
            new(Extension, null, ProgId),
            new(ProgId, null, "Histq Workspace"),
            new($@"{ProgId}\DefaultIcon", null, $"\"{exePath}\",0"),
            new($@"{ProgId}\shell\open\command", null, $"\"{exePath}\" \"%1\""),
        ];
    }
}
