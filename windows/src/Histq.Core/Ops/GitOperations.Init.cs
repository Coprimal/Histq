// A new repository in a folder the user picks (the Welcome page's Init), made by the Rust core ("init.run" of
// histq_core.h; core/histq-core/src/ops/init.rs) in the runner's write lane, as a local write (no timeout, never killed).
// The folder is created when missing (its parent must exist); a folder that already holds files is fine, the Mac's main
// use ("make my existing project a repo"): git only adds `.git` and leaves the files untracked.
//
// Safety: before git runs, the core refuses a path (IOException naming it, nothing created) that is a UNC or device path
// (nothing reaches the network), not a full path, a drive root, the user profile folder itself, a protected Windows
// folder (ProtectedFolders), or whose parent folder is missing. It looks at the path as given, in its full form, and with
// its links followed.
//
// The Swift side is GitOperations.swift (initRepository), which leaves the folder to its open panel and to git.
namespace Histq.Core;

public sealed partial class GitOperations
{
    /// <summary>
    /// Creates a repository in <paramref name="destination"/> in <paramref name="runner"/>'s write lane. The folder is
    /// created when missing; an existing one may hold files (they stay as they are, untracked). Refused with
    /// <see cref="IOException"/> naming the path (raw: sanitize to show it) before git runs: a UNC or device path, a path
    /// that is not full, a drive root, the user profile folder, a protected Windows folder, or a missing parent folder.
    /// <paramref name="env"/> is the write environment (<see cref="GitInvocation"/>'s write access).
    /// <paramref name="ct"/> cancels only while the init waits in the lane (a write is never killed).
    /// </summary>
    public static Task InitRepositoryAsync(
        string destination, GitRunner runner, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var (roots, exact) = ProtectedFolders();
        // The folder of the git means nothing here, but must be a full path, which the destination need not be.
        return runner.MutateAsync(
            _ => CoreReads.RunAsync(
                "init.run", git => new { git, folder = destination, Protected = new { home, roots, exact } },
                static _ => true, runner, GitInvocation.RootFolder, env, CancellationToken.None,
                mapError: OperationErrors.Of, writes: true), ct);
    }

    /// <summary>The folders no repository may be made in, from the environment (Windows only; empty elsewhere): the
    /// Windows folder and the Program Files folders hold everything below them, ProgramData and the roaming and local
    /// app-data roots only themselves (a subfolder there is an app's own).</summary>
    private static (IReadOnlyList<string> Roots, IReadOnlyList<string> Exact) ProtectedFolders()
    {
        if (!OperatingSystem.IsWindows())
        {
            return ([], []);
        }

        static string? Folder(Environment.SpecialFolder folder) =>
            Environment.GetFolderPath(folder) is { Length: > 0 } path ? path : null;

        string?[] roots =
        [
            Environment.GetEnvironmentVariable("WINDIR"), Folder(Environment.SpecialFolder.Windows),
            Folder(Environment.SpecialFolder.ProgramFiles), Folder(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetEnvironmentVariable("ProgramW6432"),
        ];
        string?[] exact =
        [
            Folder(Environment.SpecialFolder.CommonApplicationData),
            Folder(Environment.SpecialFolder.ApplicationData), Folder(Environment.SpecialFolder.LocalApplicationData),
        ];
        return ([.. roots.OfType<string>().Where(p => p.Length > 0)], [.. exact.OfType<string>()]);
    }
}
