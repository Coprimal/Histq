// The keys a worktree's state files are named by (its undo journal, its saved graph view): the same on the Mac and
// here for the same real path, so no path character ever reaches a file name. On Windows the real path takes each
// name's case on disk, as macOS realpath does, so `C:\Repo` and `C:\repo` share one key; a UNC or device path is
// never probed (no file call reaches a share) and keys as its standardized form. Ported from RepoSession.stateKey and
// ProfileStore.repoKey at 6fa6d40.
using System.Security.Cryptography;
using System.Text;

namespace Histq.Core;

public static class RepoKeys
{
    /// <summary>
    /// <paramref name="path"/>'s real path (every link resolved, as realpath(3); the Mac's <c>/var</c> becomes
    /// <c>/private/var</c>; on Windows each name in its case on disk), or its standardized path when it cannot be
    /// resolved (it does not exist) or is a UNC or device path, which is never probed.
    /// </summary>
    public static string RepoKey(string path) =>
        RepoKey(path, PathFlavor.Host, WorkspaceDisk.Host.RealPath, WorkspaceDisk.OnDiskCase);

    /// <summary><see cref="RepoKey(string)"/> with <paramref name="flavor"/>'s rules and the given disk calls, so the
    /// UNC guard is tested on any host.</summary>
    internal static string RepoKey(
        string path, PathFlavor flavor, Func<string, string?> realPath, Func<string, string> onDiskCase)
    {
        var standardized = flavor.Standardized(path);
        if (flavor.IsUncOrDevice(standardized))
        {
            return standardized;
        }

        // An NT path (`\??\C:\x`) has no root to standardize: kept as written.
        if (flavor.IsUncOrDevice(path))
        {
            return path;
        }

        return realPath(standardized) is { } real ? onDiskCase(real) : standardized;
    }

    /// <summary>
    /// A file name for the worktree's state: the first 16 bytes of the SHA-256 of the UTF-8 bytes of its
    /// <see cref="RepoKey"/>, as 32 lowercase hex digits, so each worktree of a repo has its own state.
    /// </summary>
    public static string StateKey(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(RepoKey(path))).AsSpan(0, 16));
}
