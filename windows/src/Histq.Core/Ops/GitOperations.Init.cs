// A new repository in a folder the user picks (the Welcome page's Init): `git init -q -- <folder>`, run in the folder's
// parent in the runner's write lane, as a local write (no timeout, never killed). The folder is created when missing
// (its parent must exist); a folder that already holds files is fine, the Mac's main use ("make my existing project a
// repo"): git only adds `.git` and leaves the files untracked.
//
// Safety: the folder goes after `--`. Before git runs, the path is refused (IOException naming it, nothing created)
// when it is a UNC or device path (`\\server\share`, `//server/share`, `\\?\`, `\\.\`, `\??\`; checked as a string, so
// nothing reaches the network), not a full path (relative, `\x`, drive-relative `C:x`), a drive root, the user profile
// folder itself, or when its parent folder is missing. The checks run on the path as given and again on its full form
// (Path.GetFullPath, which folds `..` and the trailing dots and spaces Windows drops), so `C:\x\..` or `C:\Users\me.`
// cannot slip past them.
//
// Ported from GitOperations.swift at dc864cb (initRepository 1748). Deviations: the Windows refusals above (the Mac
// leaves the folder to its open panel and to git).
namespace Histq.Core;

public sealed partial class GitOperations
{
    /// <summary>Why <see cref="InitDestinationRefusal"/> refuses a folder for <see cref="InitRepositoryAsync"/>.</summary>
    internal enum InitRefusal
    {
        None,

        /// <summary>A UNC or device path (<see cref="PathFlavorRules.IsUncOrDevice"/>).</summary>
        NetworkOrDevicePath,

        /// <summary>Empty, holding a NUL, relative or drive-relative.</summary>
        NotFullPath,

        /// <summary>A drive root (<c>C:\</c>), or <c>/</c> off Windows.</summary>
        DriveRoot,

        /// <summary>The user profile folder itself.</summary>
        UserProfile,
    }

    /// <summary>
    /// Creates a repository in <paramref name="destination"/> (<c>init -q -- &lt;folder&gt;</c>, run in its parent) in
    /// <paramref name="runner"/>'s write lane. The folder is created when missing; an existing one may hold files
    /// (they stay as they are, untracked). Refused with <see cref="IOException"/> naming the path (raw: sanitize to
    /// show it) before git runs: a UNC or device path, a path that is not full, a drive root, the user profile folder,
    /// or a missing parent folder. <paramref name="env"/> is the write environment
    /// (<see cref="GitInvocation"/>'s write access). <paramref name="ct"/> cancels only while the init waits in the
    /// lane (a write is never killed).
    /// </summary>
    public static async Task InitRepositoryAsync(
        string destination, GitRunner runner, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        var folder = InitDestination(destination);
        var parent = Path.GetDirectoryName(folder);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
        {
            throw new IOException($"{destination} cannot become a repository: its parent folder must exist.");
        }

        await runner.MutateAsync(
            _ => runner.RunAsync(["init", "-q", "--", folder], parent, env), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Why <paramref name="destination"/> cannot take a new repository by <paramref name="flavor"/>'s rules, as a pure
    /// string check (nothing on disk is read): <see cref="InitRefusal.None"/> when it can. <paramref name="profile"/>
    /// is the user profile folder (empty or relative: not checked).
    /// </summary>
    internal static InitRefusal InitDestinationRefusal(string destination, string? profile, PathFlavor flavor)
    {
        if (flavor.IsUncOrDevice(destination))
        {
            return InitRefusal.NetworkOrDevicePath;
        }

        if (destination.Length == 0 || destination.Contains('\0', StringComparison.Ordinal)
            || !flavor.IsAbsolute(destination))
        {
            return InitRefusal.NotFullPath;
        }

        var folder = flavor.Standardized(destination);
        if (flavor.KeysEqual(flavor.Parent(folder), folder))
        {
            return InitRefusal.DriveRoot;
        }

        if (!string.IsNullOrEmpty(profile) && !flavor.IsUncOrDevice(profile) && flavor.IsAbsolute(profile)
            && flavor.KeysEqual(folder, flavor.Standardized(profile)))
        {
            return InitRefusal.UserProfile;
        }

        return InitRefusal.None;
    }

    /// <summary><paramref name="destination"/> as a full path without a trailing separator, once it passes
    /// <see cref="InitDestinationRefusal"/> both as given and in that full form; else <see cref="IOException"/>.</summary>
    private static string InitDestination(string destination)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var refusal = InitDestinationRefusal(destination, profile, PathFlavor.Host);
        var folder = refusal == InitRefusal.None
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination))
            : destination;
        if (refusal == InitRefusal.None)
        {
            refusal = InitDestinationRefusal(folder, profile, PathFlavor.Host);
        }

        return refusal switch
        {
            InitRefusal.None => folder,
            InitRefusal.NetworkOrDevicePath => throw new IOException(
                $"{destination} cannot become a repository: network and device paths are not supported."),
            InitRefusal.NotFullPath => throw new IOException(
                $"{destination} cannot become a repository: it is not a full path."),
            InitRefusal.DriveRoot => throw new IOException(
                $"{destination} cannot become a repository: it is the root of a drive."),
            _ => throw new IOException(
                $"{destination} cannot become a repository: it is your user folder."),
        };
    }
}
