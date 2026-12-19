// A new repository in a folder the user picks (the Welcome page's Init): `git init -q -- <folder>`, run in the folder's
// parent in the runner's write lane, as a local write (no timeout, never killed). The folder is created when missing
// (its parent must exist); a folder that already holds files is fine, the Mac's main use ("make my existing project a
// repo"): git only adds `.git` and leaves the files untracked.
//
// Safety: the folder goes after `--`. Before git runs, the path is refused (IOException naming it, nothing created)
// when it is a UNC or device path (`\\server\share`, `//server/share`, `\\?\`, `\\.\`, `\??\`; checked as a string, so
// nothing reaches the network), not a full path (relative, `\x`, drive-relative `C:x`), a drive root, the user profile
// folder itself, a protected Windows folder (%WINDIR% and anything below it, the Program Files folders and below,
// ProgramData, the %APPDATA% and %LOCALAPPDATA% roots), or when its parent folder is missing. The checks run on the
// path as given and again on its full form (Path.GetFullPath, which folds `..` and the trailing dots and spaces
// Windows drops), so `C:\x\..` or `C:\Users\me.` cannot slip past them, and once more with its deepest existing
// folder resolved through links (a junction `x` that points at `C:\Windows` is refused like it).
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

        /// <summary>A protected Windows folder (<see cref="ProtectedFolders"/>).</summary>
        ProtectedFolder,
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

    /// <summary>The folders no repository may be made in, from the environment (Windows only; empty elsewhere): the
    /// Windows folder and the Program Files folders hold everything below them, ProgramData and the roaming and local
    /// app-data roots only themselves (a subfolder there is an app's own).</summary>
    internal static (IReadOnlyList<string> Roots, IReadOnlyList<string> Exact) ProtectedFolders()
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

    /// <summary>
    /// Why <paramref name="destination"/> cannot take a new repository by <paramref name="flavor"/>'s rules, as a pure
    /// string check (nothing on disk is read): <see cref="InitRefusal.None"/> when it can. <paramref name="profile"/>
    /// is the user profile folder (empty or relative: not checked). <paramref name="protectedFolders"/>
    /// (<see cref="ProtectedFolders"/>; none by default): a destination equal to one of its <c>Exact</c> folders, or
    /// equal to or below one of its <c>Roots</c>, is <see cref="InitRefusal.ProtectedFolder"/>.
    /// </summary>
    internal static InitRefusal InitDestinationRefusal(
        string destination, string? profile, PathFlavor flavor,
        (IReadOnlyList<string> Roots, IReadOnlyList<string> Exact)? protectedFolders = null)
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

        if (protectedFolders is var (roots, exact)
            && (exact.Any(path => IsFullPath(flavor, path) && flavor.KeysEqual(folder, flavor.Standardized(path)))
                || roots.Any(path => IsFullPath(flavor, path) && IsAtOrBelow(flavor, folder, flavor.Standardized(path)))))
        {
            return InitRefusal.ProtectedFolder;
        }

        return InitRefusal.None;
    }

    private static bool IsFullPath(PathFlavor flavor, string path) =>
        !flavor.IsUncOrDevice(path) && flavor.IsAbsolute(path);

    /// <summary>Whether <paramref name="folder"/> is <paramref name="root"/> or below it (both standardized).</summary>
    private static bool IsAtOrBelow(PathFlavor flavor, string folder, string root)
    {
        for (var current = folder; ; current = flavor.Parent(current))
        {
            if (flavor.KeysEqual(current, root))
            {
                return true;
            }

            if (flavor.KeysEqual(flavor.Parent(current), current))
            {
                return false;
            }
        }
    }

    /// <summary>
    /// <see cref="InitDestinationRefusal"/> of <paramref name="folder"/> (a full path) with its deepest existing folder
    /// resolved through every link on the way (the folders not yet made stay as written), so a junction named
    /// <c>x</c> that points at <c>C:\Windows</c> is refused like <c>C:\Windows</c>. Reads the disk (links only);
    /// <see cref="InitRefusal.None"/> when nothing is a link, or the real path cannot be had (a link to a share, a
    /// dangling one: left as before). The profile folder is compared as given and in its real form.
    /// </summary>
    internal static InitRefusal ResolvedDestinationRefusal(
        string folder, string? profile, PathFlavor flavor,
        (IReadOnlyList<string> Roots, IReadOnlyList<string> Exact)? protectedFolders = null)
    {
        var missing = new List<string>();
        var existing = folder;
        while (!Path.Exists(existing))
        {
            var parent = flavor.Parent(existing);
            if (flavor.KeysEqual(parent, existing))
            {
                return InitRefusal.None;
            }

            missing.Insert(0, flavor.LastComponent(existing));
            existing = parent;
        }

        if (WorkspaceDisk.Host.RealPath(existing) is not { } real)
        {
            return InitRefusal.None;
        }

        var resolved = missing.Aggregate(Path.TrimEndingDirectorySeparator(real), Path.Combine);
        if (flavor.KeysEqual(flavor.Standardized(resolved), flavor.Standardized(folder)))
        {
            return InitRefusal.None;
        }

        var refusal = InitDestinationRefusal(resolved, profile, flavor, protectedFolders);
        if (refusal == InitRefusal.None && !string.IsNullOrEmpty(profile)
            && WorkspaceDisk.Host.RealPath(profile) is { } realProfile)
        {
            refusal = InitDestinationRefusal(resolved, realProfile, flavor, protectedFolders);
        }

        return refusal;
    }

    /// <summary><paramref name="destination"/> as a full path without a trailing separator, once it passes
    /// <see cref="InitDestinationRefusal"/> both as given and in that full form; else <see cref="IOException"/>.</summary>
    private static string InitDestination(string destination)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var protectedFolders = ProtectedFolders();
        var refusal = InitDestinationRefusal(destination, profile, PathFlavor.Host, protectedFolders);
        var folder = refusal == InitRefusal.None
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination))
            : destination;
        if (refusal == InitRefusal.None)
        {
            refusal = InitDestinationRefusal(folder, profile, PathFlavor.Host, protectedFolders);
        }

        if (refusal == InitRefusal.None)
        {
            refusal = ResolvedDestinationRefusal(folder, profile, PathFlavor.Host, protectedFolders);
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
            InitRefusal.ProtectedFolder => throw new IOException(
                $"{destination} cannot become a repository: it is a protected system folder."),
            _ => throw new IOException(
                $"{destination} cannot become a repository: it is your user folder."),
        };
    }
}
