// Builds the throwaway demo repository the onboarding tour runs on: branches, a merge, a tag, a stash, a linked
// worktree and uncommitted changes, made with git under an isolated config (no global or system config, no signing,
// no hooks), and removes it again only when the folder carries the generator's marker.
// Ported from DemoRepository.swift at dc864cb, with the Windows rules added: the environment drops inherited git
// variables case-insensitively and sets USERPROFILE too; removal refuses a base or marker that is a reparse point (a
// junction or a symlink), a link on the base's path (RepoPath.IsBelowLink) and the drive root, and deletes the tree
// without ever following a link inside it (a junction or symlink is unlinked, never entered), clearing read-only
// attributes (git's packs) and retrying a few times (a watcher or an indexer may hold a file for a moment). The launch
// sweep (HistqApp.swift removeLeftoverDemos) is RemoveLeftovers.
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Histq.Core;

public static class DemoRepository
{
    /// <summary>Why <see cref="Remove"/> refused to delete a folder.</summary>
    public enum RemoveErrorKind
    {
        /// <summary>No <c>.histq-demo</c> marker as a regular file, or the folder is not a real directory (a link).</summary>
        NotADemo,

        /// <summary>The folder does not sit directly inside the expected parent.</summary>
        WrongParent,

        /// <summary>A drive root, the user profile folder or a folder holding it.</summary>
        ProtectedFolder,

        /// <summary>A folder on the path to it is a link (a junction, a symlink, a mount point). Windows addition.</summary>
        LinkOnPath,
    }

    /// <summary>Thrown by <see cref="Remove"/> when it refuses; nothing was deleted.</summary>
    public sealed class RemoveError(RemoveErrorKind kind, string path)
        : Exception($"Not removed ({kind}): {path}")
    {
        public RemoveErrorKind Kind { get; } = kind;

        public string Path { get; } = path;
    }

    /// <summary>A demo made by <see cref="CreateAsync"/>.</summary>
    /// <param name="Base">The <c>demo-&lt;id&gt;</c> folder holding the marker, the repository and its worktree.</param>
    /// <param name="Repo">The main repository, <c>&lt;Base&gt;/histq-demo</c>.</param>
    public sealed record Demo(string Base, string Repo);

    /// <summary>The marker file at the top of a demo base folder.</summary>
    public const string Marker = ".histq-demo";

    /// <summary>The main repository's folder name inside the base folder.</summary>
    public const string RepoName = "histq-demo";

    /// <summary>The linked worktree's folder name, next to the main repository.</summary>
    public const string WorktreeName = "histq-demo-fix-typo";

    /// <summary>The prefix of every demo base folder's name.</summary>
    public const string BasePrefix = "demo-";

    private const int RemoveTries = 5;

    /// <summary>The null device: <c>NUL</c> on Windows, else <c>/dev/null</c>.</summary>
    private static string NullDevice => OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Makes <c>&lt;parent&gt;/demo-&lt;8 hex&gt;/</c> holding the marker, the repository <c>histq-demo</c> and its
    /// linked worktree, with git run by <paramref name="runner"/> in an environment isolated from
    /// <paramref name="baseEnv"/> (<see cref="IsolatedEnvironment"/>). On any failure (cancellation included) the
    /// half-built folder is removed.
    /// </summary>
    public static async Task<Demo> CreateAsync(
        string parent, GitRunner runner, IReadOnlyDictionary<string, string> baseEnv, CancellationToken ct = default)
    {
        Directory.CreateDirectory(parent);
        string @base;
        do
        {
            @base = Path.Combine(parent, BasePrefix + Guid.NewGuid().ToString("N")[..8]);
        }
        while (Path.Exists(@base));

        Directory.CreateDirectory(@base);
        try
        {
            File.WriteAllBytes(Path.Combine(@base, Marker), []);
            var repo = Path.Combine(@base, RepoName);
            var builder = new Builder(runner, IsolatedEnvironment(baseEnv, @base), repo, ct);
            await builder.BuildAsync(@base).ConfigureAwait(false);
            return new Demo(@base, repo);
        }
        catch
        {
            try
            {
                // The marker goes last (as in Remove), so a half-failed delete leaves a folder the launch sweep removes.
                var folder = Full(@base);
                DeleteWithRetries(folder, keep: Path.Combine(folder, Marker));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"Histq: the unfinished demo was not removed: {error.GetType().Name}");
            }

            throw;
        }
    }

    /// <summary>
    /// Deletes a demo base folder (and so its worktree registration, since both folders live in it). Refuses
    /// (<see cref="RemoveError"/>, nothing deleted) unless <paramref name="base"/> is neither a drive root nor the
    /// user profile folder (or a folder holding it), sits directly inside <paramref name="parent"/> (full paths,
    /// case-insensitive on Windows) with no link on its path, is a real directory (not a reparse point) and holds the
    /// <c>.histq-demo</c> marker as a regular file (not a reparse point). The delete never follows a link inside the
    /// folder: a junction or symlink is unlinked, never entered. The marker goes last, so a delete that fails halfway
    /// leaves a folder the launch sweep can still remove.
    /// </summary>
    public static void Remove(string @base, string parent)
    {
        var folder = Full(@base);
        if (IsProtected(folder))
        {
            throw new RemoveError(RemoveErrorKind.ProtectedFolder, folder);
        }

        if (Path.GetDirectoryName(folder) is not { } above
            || !string.Equals(above, Full(parent), PathComparison))
        {
            throw new RemoveError(RemoveErrorKind.WrongParent, folder);
        }

        var root = Path.GetPathRoot(folder)!;
        if (RepoPath.IsBelowLink(root, folder[root.Length..]))
        {
            throw new RemoveError(RemoveErrorKind.LinkOnPath, folder);
        }

        var marker = Path.Combine(folder, Marker);
        if (!IsRealDirectory(folder) || !IsRegularFile(marker))
        {
            throw new RemoveError(RemoveErrorKind.NotADemo, folder);
        }

        DeleteWithRetries(folder, keep: marker);
    }

    /// <summary>
    /// The launch sweep: every direct entry of <paramref name="parent"/> named <c>demo-*</c> goes through
    /// <see cref="Remove"/>; a refusal or a failure is logged and skipped. A missing parent is nothing to do.
    /// </summary>
    public static void RemoveLeftovers(string parent)
    {
        List<string> names;
        try
        {
            if (!Directory.Exists(parent))
            {
                return;
            }

            names = Directory.EnumerateFileSystemEntries(parent)
                .Select(entry => Path.GetFileName(entry))
                .Where(name => name.StartsWith(BasePrefix, StringComparison.Ordinal))
                .ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            Trace.WriteLine($"Histq: leftover demos not listed: {error.GetType().Name}");
            return;
        }

        foreach (var name in names)
        {
            try
            {
                Remove(Path.Combine(parent, name), parent);
            }
            catch (Exception error) when (error is RemoveError or IOException or UnauthorizedAccessException
                                              or ArgumentException or NotSupportedException)
            {
                Trace.WriteLine($"Histq: leftover demo not removed: {error.GetType().Name}");
            }
        }
    }

    /// <summary>
    /// <paramref name="base"/> without any inherited git variable or <c>XDG_CONFIG_HOME</c> (names compared
    /// case-insensitively on Windows), plus the isolation the demo needs: no global or system config, HOME (and on
    /// Windows USERPROFILE) in the demo folder, no prompt, no editor. Signing, hooks, line endings and background
    /// maintenance are turned off per command (<see cref="Builder"/>'s config).
    /// </summary>
    internal static Dictionary<string, string> IsolatedEnvironment(IReadOnlyDictionary<string, string> @base, string home)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var env = new Dictionary<string, string>(GitRunner.EnvironmentKeyComparer);
        foreach (var (key, value) in @base)
        {
            if (!key.StartsWith("GIT_", comparison) && !string.Equals(key, "XDG_CONFIG_HOME", comparison))
            {
                env[key] = value;
            }
        }

        env["HOME"] = home;
        if (OperatingSystem.IsWindows())
        {
            env["USERPROFILE"] = home;
        }

        env["GIT_CONFIG_GLOBAL"] = NullDevice;
        env["GIT_CONFIG_NOSYSTEM"] = "1";
        env["GIT_TERMINAL_PROMPT"] = "0";
        env["GIT_EDITOR"] = "true";
        env["LC_ALL"] = "C";
        return env;
    }

    // Removal helpers.

    private static string Full(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>A drive root, the user profile folder or a folder that holds it.</summary>
    private static bool IsProtected(string folder)
    {
        if (string.Equals(folder, Full(Path.GetPathRoot(folder)!), PathComparison))
        {
            return true;
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length == 0)
        {
            return false;
        }

        profile = Full(profile);
        return string.Equals(folder, profile, PathComparison)
            || profile.StartsWith(folder + Path.DirectorySeparatorChar, PathComparison);
    }

    private static FileAttributes? Attributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsRealDirectory(string path) =>
        Attributes(path) is { } attributes
        && attributes.HasFlag(FileAttributes.Directory) && !attributes.HasFlag(FileAttributes.ReparsePoint);

    private static bool IsRegularFile(string path) =>
        Attributes(path) is { } attributes
        && (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;

    /// <summary><see cref="DeleteTree"/> of <paramref name="folder"/>, retried a few times on an I/O failure; the folder
    /// is checked again before each try (a real directory, never a link).</summary>
    private static void DeleteWithRetries(string folder, string? keep)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Attributes(folder) is null)
                {
                    return;
                }

                if (!IsRealDirectory(folder))
                {
                    throw new IOException("The demo folder became a link.");
                }

                DeleteTree(folder, keep);
                return;
            }
            catch (Exception error) when (attempt < RemoveTries && error is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(200 * attempt));
            }
        }
    }

    /// <summary>
    /// Deletes <paramref name="folder"/> bottom-up with non-recursive deletes only: a reparse point inside (a junction,
    /// a symlink) is unlinked, never entered; a read-only flag is cleared first. <paramref name="keep"/> (the marker)
    /// is deleted after everything else in <paramref name="folder"/>.
    /// </summary>
    private static void DeleteTree(string folder, string? keep)
    {
        // Checked again here, just before the folder is entered: it may have been swapped for a link since it was listed.
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException("A demo folder became a link.");
        }

        var options = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
        };
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options))
        {
            // Read again just before the delete: a link put in the entry's place since the listing is unlinked, not entered.
            entry.Refresh();
            var attributes = entry.Attributes;
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                Unlink(entry.FullName, attributes);
            }
            else if (attributes.HasFlag(FileAttributes.Directory))
            {
                DeleteTree(entry.FullName, keep: null);
            }
            else if (keep is null || !string.Equals(entry.FullName, keep, PathComparison))
            {
                if (attributes.HasFlag(FileAttributes.ReadOnly))
                {
                    entry.Attributes = attributes & ~FileAttributes.ReadOnly;
                }

                entry.Delete();
            }
        }

        if (keep is not null && File.Exists(keep))
        {
            File.SetAttributes(keep, FileAttributes.Normal);
            File.Delete(keep);
        }

        var self = File.GetAttributes(folder);
        if (self.HasFlag(FileAttributes.ReadOnly))
        {
            File.SetAttributes(folder, self & ~FileAttributes.ReadOnly);
        }

        Directory.Delete(folder, recursive: false);
    }

    /// <summary>Removes the link at <paramref name="path"/> itself, never what it points at: a Windows folder link (a
    /// junction, a folder symlink) with RemoveDirectory, any other link with unlink / DeleteFile.</summary>
    private static void Unlink(string path, FileAttributes attributes)
    {
        if (OperatingSystem.IsWindows() && attributes.HasFlag(FileAttributes.Directory))
        {
            Directory.Delete(path, recursive: false);
        }
        else
        {
            File.Delete(path);
        }
    }

    // The demo content.

    /// <summary>The demo authors, so avatars and initials differ in the graph.</summary>
    private sealed record Author(string Name, string Email);

    private static readonly Author Ada = new("Ada Moreno", "ada@example.invalid");
    private static readonly Author Ben = new("Ben Okafor", "ben@example.invalid");
    private static readonly Author Chloe = new("Chloe Tran", "chloe@example.invalid");

    /// <summary>Runs the git steps in order, one hour apart, the last one about an hour before now.</summary>
    private sealed class Builder(
        GitRunner runner, IReadOnlyDictionary<string, string> env, string repo, CancellationToken ct)
    {
        /// <summary>The dated steps in <see cref="BuildAsync"/> (commits, the merge, the tag, the stash).</summary>
        private const int Ticks = 18;

        private static readonly string[] Config =
        [
            "-c", "commit.gpgsign=false", "-c", "tag.gpgsign=false", "-c", $"core.hooksPath={NullDevice}",
            "-c", "core.autocrlf=false", "-c", "gc.auto=0", "-c", "maintenance.auto=false",
            "-c", "advice.detachedHead=false",
        ];

        private readonly DateTimeOffset _start = DateTimeOffset.Now.AddHours(-(Ticks + 1));
        private int _tick;

        public async Task BuildAsync(string @base)
        {
            var worktree = Path.Combine(@base, WorktreeName);
            await GitAsync(["init", "-q", "-b", "main", RepoName], Ada, dated: false, folder: @base)
                .ConfigureAwait(false);

            Write("README.md", Content.Readme(edited: false));
            Write("src/app.swift", Content.App(3));
            Write(".gitignore", ".DS_Store\n");
            await CommitAsync("Initial commit", Ada).ConfigureAwait(false);
            Write("docs/guide.md", "# Guide\n\nHow to run the demo app.\n");
            await CommitAsync("Add guide", Ben).ConfigureAwait(false);
            Write("src/config.swift", "struct Config {\n    var debug = false\n}\n");
            await CommitAsync("Add config", Chloe).ConfigureAwait(false);
            Write("src/greeter.swift", "func greet(_ name: String) -> String {\n    \"Hello, \\(name)!\"\n}\n");
            await CommitAsync("Add greeter", Ada).ConfigureAwait(false);

            await GitAsync(["switch", "-q", "-c", "feature/login"], Ben, dated: false).ConfigureAwait(false);
            Write("src/login.swift", "struct LoginForm {\n    var user = \"\"\n}\n");
            await CommitAsync("Add login form", Ben).ConfigureAwait(false);
            Write("src/login.swift",
                "struct LoginForm {\n    var user = \"\"\n    var isValid: Bool { !user.isEmpty }\n}\n");
            await CommitAsync("Validate login input", Ben).ConfigureAwait(false);

            await GitAsync(["switch", "-q", "main"], Ada, dated: false).ConfigureAwait(false);
            Write("README.md", Content.Readme(edited: true));
            await CommitAsync("Describe the demo in README", Ada).ConfigureAwait(false);
            await GitAsync(["merge", "-q", "--no-ff", "-m", "Merge branch 'feature/login'", "feature/login"], Ada)
                .ConfigureAwait(false);
            await GitAsync(["tag", "-a", "v1.0", "-m", "Release 1.0"], Ada).ConfigureAwait(false);
            Write("CHANGELOG.md", "# Changelog\n\n## 1.0\n\n- Login form\n");
            await CommitAsync("Add changelog", Chloe).ConfigureAwait(false);

            await GitAsync(["switch", "-q", "-c", "feature/search"], Chloe, dated: false).ConfigureAwait(false);
            Write("src/search.swift",
                "func search(_ query: String, in items: [String]) -> [String] {\n    items.filter { $0.contains(query) }\n}\n");
            await CommitAsync("Add search", Chloe).ConfigureAwait(false);
            Write("src/rank.swift", "func rank(_ items: [String]) -> [String] {\n    items.sorted()\n}\n");
            await CommitAsync("Rank search results", Chloe).ConfigureAwait(false);

            await GitAsync(["switch", "-q", "main"], Ada, dated: false).ConfigureAwait(false);
            Write("src/config.swift", "struct Config {\n    var debug = false\n    var verbose = true\n}\n");
            await CommitAsync("Add verbose flag", Ben).ConfigureAwait(false);
            Write("src/app.swift", Content.App(5));
            await CommitAsync("Greet more people", Ada).ConfigureAwait(false);
            Write("CONTRIBUTING.md", "# Contributing\n\nOpen a pull request against main.\n");
            await CommitAsync("Add contributing guide", Chloe).ConfigureAwait(false);

            Write("docs/guide.md", "# Guide\n\nHow to run the demo app (draft edit).\n");
            await GitAsync(["stash", "push", "-q", "-m", "guide tweaks"], Ben).ConfigureAwait(false);

            Write("VERSION", "1.0.1\n");
            await CommitAsync("Bump version", Ada).ConfigureAwait(false);

            await GitAsync(["worktree", "add", "-q", "-b", "fix/typo", worktree, "main"], Chloe, dated: false)
                .ConfigureAwait(false);
            Write("docs/guide.md", "# Guide\n\nHow to run the demo app.\nSee README.md for the overview.\n", worktree);
            await CommitAsync("Fix typo in guide", Chloe, worktree).ConfigureAwait(false);

            Write("src/app.swift", Content.App(8));
            Write("notes.txt", "Ideas for the next release.\n");
            // One staged file, so the tour's WIP panel shows both cards and the commit box.
            await GitAsync(["add", "src/app.swift"], Ada, dated: false).ConfigureAwait(false);
        }

        /// <summary>Writes <paramref name="text"/> (UTF-8, no BOM, bytes as given) at <paramref name="path"/> in
        /// <paramref name="folder"/> (the main repository by default).</summary>
        private void Write(string path, string text, string? folder = null)
        {
            var file = Path.Combine(folder ?? repo, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, Encoding.UTF8.GetBytes(text));
        }

        private async Task CommitAsync(string message, Author author, string? folder = null)
        {
            await GitAsync(["add", "-A"], author, dated: false, folder).ConfigureAwait(false);
            await GitAsync(["commit", "-q", "-m", message], author, dated: true, folder).ConfigureAwait(false);
        }

        /// <summary>Runs git with the demo's config in <paramref name="folder"/> (the main repository by default) as
        /// <paramref name="author"/>; a dated step takes the next hour.</summary>
        private async Task GitAsync(string[] args, Author author, bool dated = true, string? folder = null)
        {
            var stepEnv = new Dictionary<string, string>(env, GitRunner.EnvironmentKeyComparer)
            {
                ["GIT_AUTHOR_NAME"] = author.Name,
                ["GIT_AUTHOR_EMAIL"] = author.Email,
                ["GIT_COMMITTER_NAME"] = author.Name,
                ["GIT_COMMITTER_EMAIL"] = author.Email,
            };
            if (dated)
            {
                _tick += 1;
                var date = GitDate(_start.AddHours(_tick));
                stepEnv["GIT_AUTHOR_DATE"] = date;
                stepEnv["GIT_COMMITTER_DATE"] = date;
            }

            await runner.RunAsync([.. Config, .. args], folder ?? repo, stepEnv, timeout: TimeSpan.FromSeconds(30),
                ct: ct).ConfigureAwait(false);
        }

        /// <summary><c>&lt;unix seconds&gt; &lt;±hhmm&gt;</c> in the local time zone.</summary>
        private static string GitDate(DateTimeOffset date)
        {
            var offset = TimeZoneInfo.Local.GetUtcOffset(date.UtcDateTime);
            var minutes = (int)Math.Abs(offset.TotalMinutes);
            var sign = offset < TimeSpan.Zero ? "-" : "+";
            return string.Create(CultureInfo.InvariantCulture,
                $"{date.ToUnixTimeSeconds()} {sign}{minutes / 60:00}{minutes % 60:00}");
        }
    }

    /// <summary>File contents for the demo.</summary>
    private static class Content
    {
        public static string Readme(bool edited) =>
            "# Histq demo\n\nA small repository for the Histq tour.\n"
            + (edited ? "It has branches, a merge, a tag, a stash and a worktree.\n" : "");

        public static string App(int count) =>
            "import Foundation\n\nlet names = [\"Ada\", \"Ben\", \"Chloe\"]\nlet limit = "
            + count.ToString(CultureInfo.InvariantCulture)
            + "\n\nfor name in names.prefix(limit) {\n    print(greet(name))\n}\n";
    }
}
