// The terminal's shell: a custom absolute `.exe` path from Settings › Terminal, else the login shell (PowerShell 7's
// `pwsh.exe` from its install folder, then from an absolute PATH entry, else Windows PowerShell 5.1), and its fixed
// arguments. Security: the result is always a drive-letter path (`C:\...`), never a relative name, the
// current folder, a UNC or device path, a stream (`file:stream`) or a script; the install folder wins over
// PATH so a user-writable PATH entry cannot pick the shell when PowerShell 7 is installed; a `pwsh.exe` on a network,
// removable or subst drive is not trusted (the caller's drive check; a custom path is the user's own choice). Pure
// string work with the file check injected and Windows path rules spelled out, so it is tested on the Mac. Ported
// from TerminalPanel.swift (173-197) / TerminalSettings.swift (229-241) at ee39bcc; unlike the Mac, an unusable custom
// path is an error, not a quiet fallback to the login shell.
namespace Histq.Core;

/// <summary>The shell a terminal starts: its absolute exe path, its arguments and its name for the Settings hint.</summary>
public sealed record ResolvedShell(string ExePath, IReadOnlyList<string> Arguments, string DisplayName);

/// <summary><see cref="TerminalShell.Resolve"/>'s answer: a shell, or the error text to show.</summary>
public sealed record TerminalShellResult(ResolvedShell? Shell, string? Error);

public static class TerminalShell
{
    public const string AbsolutePathError = "Enter an absolute path.";
    public const string NoWindowsPowerShellError = "Windows PowerShell was not found.";

    /// <summary>
    /// The custom shell when <paramref name="customPath"/> is not blank (an error when <see cref="Validate"/> refuses it),
    /// else <c>&lt;programFiles&gt;\PowerShell\7\pwsh.exe</c>, else <c>pwsh.exe</c> in the first local drive entry of
    /// <paramref name="pathVariable"/> (relative, empty, UNC and device entries skipped), else
    /// <c>&lt;systemRoot&gt;\System32\WindowsPowerShell\v1.0\powershell.exe</c>. A <c>pwsh.exe</c> counts only on a
    /// drive <paramref name="isPlainFixedDrive"/> accepts (null: every drive).
    /// </summary>
    public static TerminalShellResult Resolve(
        string customPath, Func<string, bool> fileExists, string? pathVariable, string systemRoot, string programFiles,
        Func<char, bool>? isPlainFixedDrive = null)
    {
        isPlainFixedDrive ??= _ => true;
        string custom = customPath.Trim();
        if (custom.Length > 0)
        {
            string? error = Validate(custom, fileExists);
            return error is null ? new(Shell(custom), null) : new(null, error);
        }

        if (IsSafeLocalPath(programFiles) && isPlainFixedDrive(programFiles[0])
            && Existing(Join(programFiles, @"PowerShell\7\pwsh.exe"), fileExists) is { } installed)
            return new(Shell(installed), null);

        foreach (string entry in (pathVariable ?? "").Split(';'))
        {
            string folder = entry.Trim().Trim('"');
            if (IsSafeLocalPath(folder) && isPlainFixedDrive(folder[0]) && Existing(Join(folder, "pwsh.exe"), fileExists) is { } onPath)
                return new(Shell(onPath), null);
        }

        return IsSafeLocalPath(systemRoot)
            ? new(Shell(Join(systemRoot, @"System32\WindowsPowerShell\v1.0\powershell.exe")), null)
            : new(null, NoWindowsPowerShellError);
    }

    /// <summary>
    /// Settings › Terminal's check of a custom shell path (spaces around it ignored): null when it is a local drive path
    /// (<c>C:\...</c>) to an existing <c>.exe</c>, else the error text to show.
    /// </summary>
    public static string? Validate(string path, Func<string, bool> fileExists)
    {
        string trimmed = path.Trim();
        if (!IsLocalDrivePath(trimmed))
            return AbsolutePathError;
        return IsSafeLocalPath(trimmed) && FileName(trimmed).EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && fileExists(trimmed)
            ? null
            : $"{trimmed} is not an executable file.";
    }

    /// <summary>The shell's name for the resolved-shell hint: PowerShell 7, Windows PowerShell, Command Prompt, Git Bash,
    /// else its file name.</summary>
    public static string DisplayName(string exePath)
    {
        string name = FileName(exePath);
        return name.ToUpperInvariant() switch
        {
            "PWSH.EXE" => "PowerShell 7",
            "POWERSHELL.EXE" => "Windows PowerShell",
            "CMD.EXE" => "Command Prompt",
            "BASH.EXE" => "Git Bash",
            _ => name,
        };
    }

    /// <summary>The fixed argument table, by file name: bash gets a login interactive shell, PowerShell no banner.</summary>
    public static IReadOnlyList<string> Arguments(string exePath) => FileName(exePath).ToUpperInvariant() switch
    {
        "BASH.EXE" => ["--login", "-i"],
        "PWSH.EXE" or "POWERSHELL.EXE" => ["-NoLogo"],
        _ => [],
    };

    private static ResolvedShell Shell(string exePath) => new(exePath, Arguments(exePath), DisplayName(exePath));

    private static string? Existing(string path, Func<string, bool> fileExists) => fileExists(path) ? path : null;

    /// <summary>A drive letter, a colon and a separator (<c>C:\</c> or <c>C:/</c>): never relative, <c>C:x</c>,
    /// <c>\x</c>, UNC or device.</summary>
    private static bool IsLocalDrivePath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';

    /// <summary>A local drive path with no quote, no control character (NUL) and no further colon (an NTFS stream).</summary>
    private static bool IsSafeLocalPath(string path) =>
        IsLocalDrivePath(path) && !path.Contains('"', StringComparison.Ordinal)
        && path.IndexOf(':', 2) < 0 && !path.Any(char.IsControl);

    private static string Join(string folder, string relative) => folder.TrimEnd('\\', '/') + @"\" + relative;

    private static string FileName(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
}
