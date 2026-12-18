// Repository › Open in Terminal (Ctrl+Alt+T), the Windows counterpart of the Mac's (HistqApp.swift openInTerminal
// 1387-1393 at dc864cb: the repo's folder opened in Terminal.app). Windows Terminal when wt.exe is found (an absolute,
// local PATH entry, else its App Execution Alias in %LOCALAPPDATA%\Microsoft\WindowsApps), else Windows PowerShell;
// both started by their absolute path (never a bare name, which CreateProcess would also look up in Histq's own current
// folder), with ProcessStartInfo.WorkingDirectory = the folder and a fixed ArgumentList: `-d .` for wt, `-NoExit` for
// PowerShell. The folder NEVER goes into argv: wt.exe splits every argv element on an unescaped `;` and starts a new
// subcommand there, even inside one quoted argument (microsoft/terminal AppCommandlineArgs.cpp,
// `_commandDelimiterRegex` `^;|[^\\];` applied per element by `_addCommandsForArg`; Windows Terminal command-line docs,
// 2025-11-10: commands are "separated by semicolons", `\;` escapes one), and an NTFS folder name may hold `;` (a
// mid-name `;` would inject a subcommand, a leading one would read as escaped: neither a raw nor an escaped path is
// safe). `-d .` is the folder wt was started in. No shell command is ever built from the path. A UNC or device path is
// refused before any file system call and again once made full (a share would get the user's credentials). The checks
// and the start run off the UI thread; a refusal, a gone folder or a terminal that does not start shows a toast.
//
// QA builds: `-HistqExternalTerminal record` (or RecordOnly set by a probe) records each launch (Recorded: the file
// name, the argument list and the working directory, kept in memory; probes write only the name, the list and a
// boolean) and starts nothing, as BrowserLaunch's RecordOnly, so no window opens on the shared VM screen.
using System.ComponentModel;
using System.Diagnostics;
using Histq.Core;

namespace Histq.App.Shell;

internal static class ExternalTerminal
{
    private const string Title = "Open in Terminal";
    private const string NotStarted = "The terminal could not be opened.";
    private const string Refused = "Histq does not open network, device or unusual paths in a terminal.";
    private const string Gone = "The repository's folder is gone.";

    /// <summary>Opens <paramref name="folder"/> (the repo's worktree folder) in an external terminal; a toast when it
    /// does not. UI thread.</summary>
    internal static async void Open(MainWindow window, string folder) => await OpenAsync(window, folder);

    /// <summary><see cref="Open"/>, awaitable (the QA probe waits for its record). UI thread.</summary>
    internal static async Task OpenAsync(MainWindow window, string folder)
    {
        string? problem;
        try
        {
            problem = await Task.Run(() => Launch(folder));
        }
        catch (Exception)
        {
            // Expected (a path Windows refuses, a terminal that does not start): a toast, not a crash.log entry.
            problem = NotStarted;
        }

        if (problem is not null)
            window.ShowToast(Title, problem);
    }

    /// <summary>Starts the terminal in <paramref name="folder"/>; the reason it did not, or null. Off the UI
    /// thread.</summary>
    private static string? Launch(string folder)
    {
        if (PathFlavor.Host.IsUncOrDevice(folder))
            return Refused;
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (PathFlavor.Host.IsUncOrDevice(full))
            return Refused;
        if (!Directory.Exists(full))
            return Gone;
        foreach (ProcessStartInfo start in Candidates(full))
        {
#if HISTQ_QA
            if (RecordOnly)
            {
                lock (s_recordedLock)
                    s_recorded.Add(new Launched(Path.GetFileName(start.FileName), [.. start.ArgumentList], start.WorkingDirectory));
                return null;
            }

            Interlocked.Increment(ref s_launched);
#endif
            try
            {
                using Process? process = Process.Start(start);
                if (process is not null)
                    return null;
            }
            catch (Win32Exception)
            {
                // This one did not start (an alias whose app was removed): the next one.
            }
        }

        return NotStarted;
    }

    /// <summary>Windows Terminal (when found), then Windows PowerShell, each in <paramref name="full"/>.</summary>
    private static IEnumerable<ProcessStartInfo> Candidates(string full)
    {
        if (WindowsTerminal() is { } wt)
            yield return Start(wt, full, ["-d", "."]);
        yield return Start(
            Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"), full, ["-NoExit"]);
    }

    private static ProcessStartInfo Start(string exe, string folder, string[] arguments)
    {
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = folder };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        return start;
    }

    /// <summary>wt.exe in the first absolute, local PATH entry that holds it (relative, empty, UNC and device entries
    /// skipped), else its App Execution Alias; null when neither exists.</summary>
    private static string? WindowsTerminal()
    {
        IEnumerable<string> entries = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
            .Select(entry => entry.Trim().Trim('"'));
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (local.Length > 0)
            entries = entries.Append(Path.Combine(local, "Microsoft", "WindowsApps"));
        foreach (string folder in entries)
        {
            if (folder.Length == 0 || !Path.IsPathFullyQualified(folder) || PathFlavor.Host.IsUncOrDevice(folder))
                continue;
            string exe = Path.Combine(folder, "wt.exe");
            if (File.Exists(exe))
                return exe;
        }

        return null;
    }

#if HISTQ_QA
    private static readonly object s_recordedLock = new();
    private static readonly List<Launched> s_recorded = [];
    private static int s_launched;

    /// <summary>QA builds: a launch as it would have started: the exe's file name (no folder), its argument list and
    /// its working directory (in memory only: a probe writes a boolean of it, never the path).</summary>
    internal sealed record Launched(string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory);

    /// <summary>QA builds: on with <c>-HistqExternalTerminal record</c> or when a probe sets it; launches are recorded
    /// (<see cref="Recorded"/>) and nothing starts. Off by default, so a Debug build used by hand opens the
    /// terminal.</summary>
    internal static bool RecordOnly { get; set; } = string.Equals(
        new LaunchFlags([.. Environment.GetCommandLineArgs().Skip(1)]).String("-HistqExternalTerminal"), "record",
        StringComparison.OrdinalIgnoreCase);

    /// <summary>QA builds: how many real terminal starts were tried (none while <see cref="RecordOnly"/> is
    /// on).</summary>
    internal static int LaunchCount => Volatile.Read(ref s_launched);

    /// <summary>QA builds: the launches taken while <see cref="RecordOnly"/> was on, oldest first.</summary>
    internal static IReadOnlyList<Launched> Recorded
    {
        get
        {
            lock (s_recordedLock)
                return [.. s_recorded];
        }
    }
#endif
}
