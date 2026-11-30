// Show in Explorer and Reveal in Explorer (the Mac's Reveal in Finder), the one way Histq starts Explorer: the
// workspace label's menu, the tab menu and the files cards' rows. Explorer opens the item's folder with the item
// selected. Explorer reads its own command line (not the C runtime's rules), so the path goes in ONE always-quoted
// argument, `/select,"<full path>"`: unquoted, a comma in a name would end the path there (.NET quotes an argument only
// when it holds whitespace). NTFS forbids `"` in names, so a path holding one is refused, never escaped. A network
// (UNC) or device path is refused before any file system call and again once made full: opening a share sends the
// user's credentials to its host. The checks and the launch run off the UI thread; a refusal, a gone item or an
// Explorer that does not start shows a toast.
using System.Diagnostics;
using Histq.Core;

namespace Histq.App.Support;

internal static class ExplorerReveal
{
    private const string NotStarted = "Explorer could not be opened.";
    private const string Refused = "Histq does not open network, device or unusual paths in Explorer.";

    /// <summary>Explorer with <paramref name="path"/> (an absolute file or folder) selected; a drive root opens itself.
    /// <paramref name="gone"/> is the toast's text when it does not exist. UI thread.</summary>
    internal static async void Show(MainWindow window, string title, string path, string gone)
    {
        string? problem;
        try
        {
            problem = await Task.Run(() => Reveal(path, gone));
        }
        catch (Exception)
        {
            // Expected (a path Windows refuses, Explorer not starting): a toast, not a crash.log entry.
            problem = NotStarted;
        }

        if (problem is not null)
            window.ShowToast(title, problem);
    }

    /// <summary>Explorer with the root-relative <paramref name="relative"/> (git's path of a file or a folder, from the
    /// repo: untrusted) under the worktree <paramref name="root"/> selected; its nearest existing folder when it is gone
    /// (a deleted file). UI thread.</summary>
    internal static async void ShowInRepo(MainWindow window, string root, string relative)
    {
        string? problem;
        try
        {
            problem = await Task.Run(() => RevealInRepo(root, relative));
        }
        catch (Exception)
        {
            problem = NotStarted;
        }

        if (problem is not null)
            window.ShowToast("Reveal in Explorer", problem);
    }

    /// <summary>The argument that has Explorer select <paramref name="full"/>: <c>/select,"&lt;full&gt;"</c>.</summary>
    internal static string SelectArgument(string full) => "/select,\"" + full + "\"";

    /// <summary>Starts Explorer on <paramref name="path"/>; the reason it did not, or null. Off the UI thread.</summary>
    private static string? Reveal(string path, string gone)
    {
        if (IsRefused(path))
            return Refused;
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (IsRefused(full))
            return Refused;
        return File.Exists(full) || Directory.Exists(full) ? Start(full) : gone;
    }

    /// <summary>Starts Explorer on <paramref name="relative"/> under <paramref name="root"/> (or its nearest existing
    /// folder there); the reason it did not, or null. A path that is not a plain one inside the worktree, or that goes
    /// through a linked folder (which could lead to a share), is refused. Off the UI thread.</summary>
    private static string? RevealInRepo(string root, string relative)
    {
        if (IsRefused(root) || IsRefused(relative) || !RepoPath.IsSafe(relative))
            return Refused;
        string top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (IsRefused(top) || RepoPath.IsBelowLink(top, relative))
            return Refused;
        string full = Path.GetFullPath(Path.Combine(top, relative.Replace('/', Path.DirectorySeparatorChar)));
        // A drive root keeps its separator ("D:\"): no second one after it.
        string inside = Path.EndsInDirectorySeparator(top) ? top : top + Path.DirectorySeparatorChar;
        if (IsRefused(full) || !full.StartsWith(inside, StringComparison.OrdinalIgnoreCase))
            return Refused;
        while (!File.Exists(full) && !Directory.Exists(full) && full.Length > top.Length
            && Path.GetDirectoryName(full) is { } parent)
        {
            full = parent;
        }

        return File.Exists(full) || Directory.Exists(full) ? Start(full) : "The repository's folder is gone.";
    }

    /// <summary>A UNC or device path, or one holding a quote (no NTFS name has one).</summary>
    private static bool IsRefused(string path) =>
        PathFlavor.Host.IsUncOrDevice(path) || path.Contains('"', StringComparison.Ordinal);

    /// <summary>Starts Explorer: a drive root opened, anything else selected in its folder.</summary>
    private static string? Start(string full)
    {
        string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var start = new ProcessStartInfo(explorer)
        {
            UseShellExecute = false,
            // A drive root ("C:\") has no comma or space and must not end a quoted argument with a backslash.
            Arguments = Path.GetDirectoryName(full) is null ? full : SelectArgument(full),
        };
        // Explorer hands the window to its running instance and exits with 1: its exit code means nothing.
        using Process? process = Process.Start(start);
        return process is null ? NotStarted : null;
    }
}
