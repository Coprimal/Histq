// The remotes of a repository (add, remove, rename, set URL), a branch's upstream, and the clone of a URL into a new
// folder. All are ops of the Rust core (OPERATIONS in histq_core.h; core/histq-core/src/ops/remotes.rs and clone.rs),
// each in one turn of the write lane. Only the clone talks to a remote, and none is journaled (they change config, not
// refs or files). The core checks the names and the URL, and keeps a refused URL's user and password out of the error.
//
// The clone is static (there is no repository yet) and takes the lane of the runner it is given. Its environment is
// GitInvocation.CloneEnvironmentAsync: the token only when the gate attaches it, never in an argument, the URL or a
// config file. Progress lines are git's stderr as is (a URL in them may carry userinfo): they are handed to the caller
// only, never logged here, and the UI redacts each before showing it. Unlike a local write it stops when the token
// cancels.
//
// The Swift side is GitOperations.swift. There git takes an empty folder, and the clone's unfinished folder stays.
using System.Globalization;
using System.Text;

namespace Histq.Core;

/// <summary>A clone that failed or was stopped, and its unfinished folder is still there. The message says which one and
/// why (raw: sanitize to show it), and nothing of what git said.</summary>
public sealed class CloneLeftError(string path, string why, Exception error)
    : Exception($"The unfinished folder {path} was not removed ({why}). Delete it before cloning there again.", error)
{
    /// <summary>What ended the clone, <see cref="OperationCanceledException"/> for a cancel.</summary>
    public Exception Error { get; } = error;
}

public sealed partial class GitOperations
{
    /// <summary>The time limit of <see cref="CloneAsync"/> when none is given.</summary>
    public static readonly TimeSpan DefaultCloneTimeout = TimeSpan.FromHours(1);

    /// <summary>Sets the upstream of <paramref name="branch"/> to <paramref name="upstream"/> (e.g. <c>origin/main</c>).
    /// The branch is checked as <see cref="ValidateBranchNameAsync"/> checks it.</summary>
    public Task SetUpstreamAsync(string branch, string upstream, CancellationToken ct = default) =>
        WriteOpAsync("ops.set_upstream", new() { ["branch"] = branch, ["upstream"] = upstream }, ct);

    // Remotes.

    /// <summary>Adds the remote <paramref name="name"/> at <paramref name="url"/>. The name is checked as
    /// <see cref="ValidateRemoteNameAsync"/> checks it, the URL as <see cref="ValidateRemoteUrl"/> does.</summary>
    public Task AddRemoteAsync(string name, string url, CancellationToken ct = default) =>
        WriteOpAsync("remote.add", new() { ["name"] = name, ["url"] = url }, ct);

    /// <summary>Removes the remote <paramref name="name"/> (and its remote-tracking branches). The name must be one
    /// <c>git remote</c> lists, else <see cref="GitOperationErrorKind.InvalidRemoteName"/>.</summary>
    public Task RemoveRemoteAsync(string name, CancellationToken ct = default) =>
        WriteOpAsync("remote.remove", new() { ["name"] = name }, ct);

    /// <summary>Renames the remote <paramref name="name"/> (one <c>git remote</c> lists) to <paramref name="newName"/>
    /// (checked as <see cref="ValidateRemoteNameAsync"/> checks it).</summary>
    public Task RenameRemoteAsync(string name, string newName, CancellationToken ct = default) =>
        WriteOpAsync("remote.rename", new() { ["name"] = name, ["new_name"] = newName }, ct);

    /// <summary>Sets the URL of the remote <paramref name="name"/> (one <c>git remote</c> lists) to
    /// <paramref name="url"/> (checked as <see cref="ValidateRemoteUrl"/> does).</summary>
    public Task SetRemoteUrlAsync(string name, string url, CancellationToken ct = default) =>
        WriteOpAsync("remote.set_url", new() { ["name"] = name, ["url"] = url }, ct);

    // Clone.

    /// <summary>
    /// Clones <paramref name="url"/> into <paramref name="destination"/> (<c>clone --progress -- &lt;url&gt;
    /// &lt;destination&gt;</c>, run in its parent) in <paramref name="runner"/>'s write lane, handing git's
    /// <c>--progress</c> lines (stderr, split on <c>\r</c> and <c>\n</c>, raw) to <paramref name="progress"/> as they
    /// arrive, on a thread of the core. <paramref name="env"/> is <see cref="GitInvocation.CloneEnvironmentAsync"/>. The
    /// destination must be a full path that does not exist (nor is a link) and whose parent folder exists, else
    /// <see cref="IOException"/> before git runs; a URL that fails <see cref="ValidateRemoteUrl"/> is refused with
    /// <see cref="GitOperationErrorKind.InvalidRemoteURL"/>. What a clone that failed or was stopped has made is removed,
    /// when it is surely that one; else <see cref="CloneLeftError"/> says what is still there.
    /// </summary>
    /// <param name="timeout">Git is stopped after it (<see cref="GitErrorKind.Timeout"/>); null =
    /// <see cref="DefaultCloneTimeout"/>, <see cref="Timeout.InfiniteTimeSpan"/> = no limit (huge repos).</param>
    /// <param name="ct">Cancels the clone while it waits in the lane and while git runs (git's process tree is killed;
    /// <see cref="OperationCanceledException"/>). A clone that was done already when the cancel came is done.</param>
    public static async Task CloneAsync(
        string url, string destination, GitRunner runner, IReadOnlyDictionary<string, string> env,
        Action<string> progress, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        ValidateRemoteUrl(url);
        // git runs in the parent, so that one must be there.
        var folder = Path.TrimEndingDirectorySeparator(destination);
        var parent = Path.IsPathFullyQualified(folder) ? Path.GetDirectoryName(folder) : null;
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
        {
            throw new IOException($"{destination} cannot be cloned into: its parent folder must exist.");
        }

        await runner.MutateAsync(token => CoreReads.RunAsync(
            "clone.run", git => new Dictionary<string, object?>
            {
                ["git"] = git,
                ["url"] = url,
                ["folder"] = folder,
                ["refuse_existing"] = true,
                ["timeout_ms"] = GitRunner.Milliseconds(timeout ?? DefaultCloneTimeout),
            }, static _ => true, runner, parent, env, token, item => GitRunner.ReadLines(item.Bytes, line =>
            {
                if (line.Source == GitRunner.LineSource.Stderr)
                {
                    progress(line.Text);
                }

                return true;
            }), mapError: OperationErrors.Of, writes: true), ct).ConfigureAwait(false);
    }

    // Validation.

    /// <summary>A new remote name: <c>[A-Za-z0-9._-]+</c>, no leading <c>-</c>, and
    /// <c>refs/remotes/&lt;name&gt;/x</c> is one that <c>git check-ref-format</c> takes (no <c>..</c>, no leading
    /// <c>.</c>, no <c>.lock</c> suffix); else <see cref="GitOperationErrorKind.InvalidRemoteName"/>. Runs no
    /// git.</summary>
    public async Task ValidateRemoteNameAsync(string name)
    {
        if (!await IsValidNameAsync("remote", name).ConfigureAwait(false))
        {
            throw new GitOperationError(GitOperationErrorKind.InvalidRemoteName, name);
        }
    }

    /// <summary>A remote URL or path: not empty, no leading <c>-</c> (ssh or transport option injection), no control
    /// characters (Unicode categories Cc and Cf, as Foundation's <c>controlCharacters</c>); else
    /// <see cref="GitOperationErrorKind.InvalidRemoteURL"/>.</summary>
    public static void ValidateRemoteUrl(string url)
    {
        if (url.Length == 0 || url.StartsWith('-')
            || url.EnumerateRunes().Any(rune =>
                Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format))
        {
            throw new GitOperationError(GitOperationErrorKind.InvalidRemoteURL, url);
        }
    }
}
