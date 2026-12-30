// The remotes of a repository (add, remove, rename, set URL), a branch's upstream, and the clone of a URL into a new
// folder. All but the clone are ops of the Rust core (OPERATIONS in histq_core.h; core/histq-core/src/ops/remotes.rs),
// each in one turn of the write lane. None of them talks to a remote, and none is journaled (they change config, not
// refs or files). The core checks the names and the URL, and keeps a refused URL's user and password out of the error.
//
// The clone still runs here. It is static (there is no repository yet) and takes the lane of the runner it is given
// once, for its one git. Its URL passes ValidateRemoteUrl, and it and the folder go after `--`; the folder must not exist
// (nor be a link) and its parent must, both checked before git runs. Its environment is
// GitInvocation.CloneEnvironmentAsync: the token only when the gate attaches it, never in an argument, the URL or a
// config file. Progress lines are git's stderr as is (a URL in them may carry userinfo): they are handed to the caller
// only, never logged here, and the UI redacts each before showing it. It is a network command, so unlike a local write
// it stops: after its timeout, and when the token cancels (the token is passed to git's stream, which kills git's
// process tree).
//
// Ported from GitOperations.swift at 888c259 (clone 1724-1746, validateRemoteURL 1792-1808). Deviations: the clone
// refuses a folder that exists or a missing parent before git runs (the Mac leaves that to the caller, and git takes an
// empty folder); its timeout is null for the 1 h default and Timeout.InfiniteTimeSpan for no limit (the Mac's nil); a
// cancelled clone throws OperationCanceledException (the Mac's stream finishes and checkCancellation throws).
using System.Globalization;
using System.Text;

namespace Histq.Core;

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
    /// arrive. <paramref name="env"/> is <see cref="GitInvocation.CloneEnvironmentAsync"/>. The destination must be a
    /// full path that does not exist (nor is a link) and whose parent folder exists, else <see cref="IOException"/>
    /// before git runs; a URL that fails <see cref="ValidateRemoteUrl"/> is refused with
    /// <see cref="GitOperationErrorKind.InvalidRemoteURL"/>.
    /// </summary>
    /// <param name="timeout">Git is stopped after it (<see cref="GitErrorKind.Timeout"/>); null =
    /// <see cref="DefaultCloneTimeout"/>, <see cref="Timeout.InfiniteTimeSpan"/> = no limit (huge repos).</param>
    /// <param name="ct">Cancels the clone while it waits in the lane and while git runs (git's process tree is killed;
    /// <see cref="OperationCanceledException"/>). A killed git cannot remove its unfinished folder, so a clone stopped
    /// by the token or the timeout leaves <paramref name="destination"/> behind.</param>
    public static async Task CloneAsync(
        string url, string destination, GitRunner runner, IReadOnlyDictionary<string, string> env,
        Action<string> progress, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        ValidateRemoteUrl(url);
        var folder = CloneDestination(destination);
        var parent = Path.GetDirectoryName(folder)!;
        var limit = timeout ?? DefaultCloneTimeout;
        TimeSpan? gitTimeout = limit == Timeout.InfiniteTimeSpan ? null : limit;
        // A zero time limit means no time at all (never "no limit"), as in ExecAsync.
        if (gitTimeout <= TimeSpan.Zero)
        {
            throw GitError.Timeout();
        }

        await runner.MutateAsync(async token =>
        {
            await foreach (var line in runner.StreamAsync(
                ["clone", "--progress", "--", url, folder], parent, env, timeout: gitTimeout, ct: token)
                .ConfigureAwait(false))
            {
                if (line.Source == GitRunner.LineSource.Stderr)
                {
                    progress(line.Text);
                }
            }

            token.ThrowIfCancellationRequested();
        }, ct).ConfigureAwait(false);
    }

    /// <summary><paramref name="destination"/> without a trailing separator, once it is a full path that does not exist
    /// (nor is a link, dangling or not) and whose parent folder exists; else <see cref="IOException"/> naming the path
    /// (raw: sanitize to show it).</summary>
    private static string CloneDestination(string destination)
    {
        var folder = Path.TrimEndingDirectorySeparator(destination);
        var parent = Path.IsPathFullyQualified(folder) ? Path.GetDirectoryName(folder) : null;
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
        {
            throw new IOException($"{destination} cannot be cloned into: its parent folder must exist.");
        }

        if (Path.Exists(folder) || new FileInfo(folder).LinkTarget is not null)
        {
            throw new IOException($"{destination} already exists, so nothing was cloned into it.");
        }

        return folder;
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
