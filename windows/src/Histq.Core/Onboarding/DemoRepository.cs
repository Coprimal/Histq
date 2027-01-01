// The throwaway demo repository the onboarding tour runs on: branches, a merge, a tag, a stash, a linked worktree and
// uncommitted changes. The Rust core makes it under a config of its own, and removes it only when its folder carries the
// marker, never through a link ("demo.create", "demo.remove" and "demo.sweep" of histq_core.h;
// core/histq-core/src/ops/demo.rs). The Swift side is DemoRepository.swift.
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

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

    /// <summary>How many steps have a date: the commits, the merge, the tag and the stash.</summary>
    private const int Dates = 18;

    /// <summary>
    /// Makes <c>&lt;parent&gt;/demo-&lt;8 hex&gt;/</c> holding the marker, the repository <c>histq-demo</c> and its
    /// linked worktree, with git run by <paramref name="runner"/> in <paramref name="baseEnv"/> without its git
    /// variables. <paramref name="parent"/> is a full path, made when missing. On any failure (cancellation included) the
    /// half-built folder is removed. A cancel that comes too late gives the demo, and the caller removes it.
    /// </summary>
    public static async Task<Demo> CreateAsync(
        string parent, GitRunner runner, IReadOnlyDictionary<string, string> baseEnv, CancellationToken ct = default)
    {
        // Here, because a token that is cancelled already starts no op.
        Directory.CreateDirectory(parent);
        // One hour apart, the last one about an hour before now.
        var start = DateTimeOffset.Now.AddHours(-(Dates + 1));
        var dates = Enumerable.Range(1, Dates).Select(step => GitDate(start.AddHours(step))).ToArray();
        return await CoreReads.RunAsync("demo.create", git => new { git, parent, dates }, static reply =>
        {
            var (folder, repo) = reply.Decode<Created>();
            return new Demo(folder, repo);
        }, runner, parent, baseEnv, ct, mapError: OperationErrors.Of, writes: true).ConfigureAwait(false);
    }

    private sealed record Created(string Folder, string Repo);

    /// <summary>
    /// Deletes a demo base folder (and so its worktree registration, since both folders live in it). Refuses
    /// (<see cref="RemoveError"/>, nothing deleted) unless <paramref name="base"/> is neither a drive root nor the
    /// user profile folder (or a folder holding it), sits directly inside <paramref name="parent"/> with no link on its
    /// path, is a real directory (not a reparse point) and holds the <c>.histq-demo</c> marker as a regular file (not a
    /// reparse point). Both are full paths. The delete never follows a link inside the folder. The marker goes last, so a
    /// delete that fails halfway (<see cref="IOException"/>) leaves a folder the launch sweep can still remove. Not on the
    /// UI thread: it tries again for a while when a file is in use.
    /// </summary>
    public static void Remove(string @base, string parent)
    {
        try
        {
            NativeCore.Call(
                CoreMessage.Request("demo.remove", new { folder = @base, parent, homes = Homes(parent) }),
                static _ => true);
        }
        catch (CoreException error)
        {
            throw OperationErrors.From(error);
        }
    }

    /// <summary>
    /// The launch sweep: removes every demo directly in <paramref name="parent"/> (a full path), as <see cref="Remove"/>
    /// does; a refusal or a failure is logged and skipped. A missing parent is nothing to do.
    /// </summary>
    public static void RemoveLeftovers(string parent)
    {
        try
        {
            var left = NativeCore.Call(
                CoreMessage.Request("demo.sweep", new { parent, homes = Homes(parent) }),
                static reply => reply.Decode<Swept>()).Left;
            foreach (var demo in left)
            {
                Trace.WriteLine(
                    $"Histq: leftover demo not removed: {OperationErrors.Nested(demo.Error).GetType().Name}");
            }
        }
        catch (CoreException error)
        {
            Trace.WriteLine($"Histq: leftover demos not listed: {OperationErrors.From(error).GetType().Name}");
        }
    }

    private sealed record Swept(IReadOnlyList<Left> Left);

    private sealed record Left(JsonElement? Error);

    /// <summary>The user profile folder, which is never removed. The core wants one: without it <paramref name="parent"/>,
    /// which no demo holds either.</summary>
    private static string[] Homes(string parent)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return [profile.Length > 0 ? profile : parent];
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
