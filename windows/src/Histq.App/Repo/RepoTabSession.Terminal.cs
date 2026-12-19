// Ported from App/Repo/RepoSession.swift at ee39bcc (makeTerminal 1734-1745: the shell starts once the tab's profile
// is known, writeProfile) and App/Terminal/TerminalPanel.swift at ee39bcc (start 103-117: the login shell in the tab's
// folder with the user's environment and the profile's variables). The shell itself belongs to the window
// (WindowTerminals), so it outlives this session's keep-alive unmount.
using System.Collections;
using System.ComponentModel;
using Histq.App.Terminal;
using Histq.Core;
using Histq.Platform.SystemServices;

namespace Histq.App.Repo;

internal sealed partial class RepoTabSession
{
    /// <summary>The tab's folder (its worktree root), where its terminal starts.</summary>
    internal string TerminalFolder => _path;

    /// <summary>
    /// Starts <paramref name="session"/>'s shell, all off the UI thread: once the tab's profile is resolved
    /// (<see cref="ProfileResolved"/>; a shell started before it would keep the global identity for good), with
    /// <see cref="CurrentProfile"/> (none while the tab's workspace profile is missing, as on the Mac), the shell of
    /// <see cref="PrefKey.TerminalShell"/> (<see cref="TerminalShell.Resolve"/>) and
    /// <see cref="GitInvocation.TerminalEnvironment"/> of this process's environment. Null when it started (or the
    /// session ended first); else the drawer's error text. Throws <see cref="OperationCanceledException"/> when the
    /// tab's layout went away before the profile was known (nothing started).
    /// </summary>
    internal Task<string?> StartTerminalAsync(TerminalSession session) => Task.Run(async () =>
    {
        CancellationToken ct = _cancel.Token;
        await ProfileResolved.WaitAsync(ct).ConfigureAwait(false);
        // Resolved by the close: no profile was bound, so the shell would get the global identity.
        ct.ThrowIfCancellationRequested();
        Profile? profile = MissingProfileName is null ? CurrentProfile : null;

        string custom = _preferences.Get<string>(PrefKey.TerminalShell);
        TerminalShellResult resolved = TerminalShell.Resolve(
            custom, File.Exists, Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("SystemRoot") ?? "",
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            DriveKinds.IsPlainFixedDrive);
        if (resolved.Shell is not { } shell)
            return resolved.Error ?? TerminalShell.NoWindowsPowerShellError;
        // The login shell's last choice (Windows PowerShell) is not checked by Resolve.
        if (!File.Exists(shell.ExePath))
            return (custom.Trim().Length > 0 ? TerminalShell.Validate(shell.ExePath, File.Exists) : null)
                ?? TerminalShell.NoWindowsPowerShellError;

        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && entry.Value is string value)
                environment[name] = value;
        }

        try
        {
            session.Start(shell.ExePath, shell.Arguments, GitInvocation.TerminalEnvironment(profile, environment));
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return "The repository's folder was not found.";
        }
        catch (Win32Exception error)
        {
            return "The shell did not start: " + error.Message;
        }
        catch (Exception error) when (error is ArgumentException or IOException
            or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return "The shell did not start.";
        }
    });
}
