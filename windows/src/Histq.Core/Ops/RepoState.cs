// What the repository is in the middle of (a stopped merge, rebase, cherry-pick, revert or `git am`), read from the
// marker files git keeps in the worktree's git dir, its conflicted paths and the names of the conflict editor's A and B
// panes: the operation alone, in one git process, for the writes and the undo journal; the operation, the conflicted
// paths and the labels (Snapshot, three or more processes) for the operation banner and the conflict editor. During a
// rebase git replays the branch's commits on top of the upstream, so stage :2 ("ours", pane A) is the upstream and stage
// :3 ("theirs", pane B) is the commit being replayed: the labels follow the stages, not the checked-out branch.
// Ported from RepoState.swift at 52c12c9 (RepoState 8-29 without labels, readOperation 66-76,
// operationMarkers/operationPaths/rebaseFolder 78-107, conflictedPaths 120-131) and at d4011a0 (labels 1-183: read
// 33-66, amLabel/headLabel/refLabel/commitLabel 88-125).
namespace Histq.Core;

public static class RepoState
{
    public enum Operation
    {
        None,
        Merge,
        Rebase,
        CherryPick,
        Revert,
        Am,
    }

    /// <summary>The operation in progress, the conflicted paths and the conflict editor's labels.</summary>
    /// <param name="Operation">What is in progress (<see cref="Operation.None"/>: nothing).</param>
    /// <param name="ConflictedPaths">Top-level relative paths with unmerged index entries, in index order, raw (sanitize
    /// them for display); also set after a conflicting <c>stash pop</c>/<c>apply</c>, with no operation.</param>
    /// <param name="Labels">Pane A = stage :2, pane B = stage :3, raw (sanitize them for display). Merge: the current
    /// branch / the merged ref. Rebase: the upstream (<c>onto</c>) / the commit being replayed. Cherry-pick and revert:
    /// the current branch / the picked (reverted) commit. Am: the current branch / "Patch N/M: &lt;subject&gt;". No
    /// operation: the current branch / "Incoming".</param>
    public sealed record Snapshot(Operation Operation, IReadOnlyList<string> ConflictedPaths, ConflictLabels Labels)
    {
        public bool IsOperationInProgress => Operation != Operation.None;
    }

    /// <summary>The operation in progress, the conflicted paths and the labels of the worktree at
    /// <paramref name="cwd"/> (three git processes, more for the labels of a detached HEAD or an operation). Throws like
    /// <see cref="ReadOperationAsync"/>.</summary>
    public static async Task<Snapshot> ReadAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        var paths = await OperationPathsAsync(runner, cwd, env, ct).ConfigureAwait(false);
        var operation = OperationOf(paths);
        var conflicted = await ConflictedPathsAsync(runner, cwd, env, ct).ConfigureAwait(false);
        var labels = await LabelsAsync(operation, paths, runner, cwd, env, ct).ConfigureAwait(false);
        return new Snapshot(operation, conflicted, labels);
    }

    /// <summary>The A/B labels of <paramref name="operation"/>, read from its marker files in
    /// <paramref name="paths"/> (<see cref="OperationPathsAsync"/>) and git.</summary>
    private static async Task<ConflictLabels> LabelsAsync(
        Operation operation, string[] paths, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct)
    {
        if (operation == Operation.Rebase)
        {
            // Null when the rebase ended since OperationOf looked: the fallback labels then.
            var folder = RebaseFolder(paths[1], paths[2]);
            var onto = folder is null ? null : FirstLine(Path.Combine(folder, "onto"));
            var replayed = folder is null
                ? null
                : FirstLine(Path.Combine(folder, "stopped-sha"))
                  ?? (Path.GetDirectoryName(folder) is { } gitDir ? FirstLine(Path.Combine(gitDir, "REBASE_HEAD")) : null);
            var upstream = await RefLabelAsync(onto, runner, cwd, env, ct).ConfigureAwait(false) ?? "upstream";
            var commit = await CommitLabelAsync(replayed, runner, cwd, env, ct: ct).ConfigureAwait(false)
                         ?? "commit being replayed";
            return new ConflictLabels(upstream, commit);
        }

        var head = await HeadLabelAsync(runner, cwd, env, ct).ConfigureAwait(false);
        return operation switch
        {
            Operation.Am => new ConflictLabels(head, AmLabel(paths[2])),
            Operation.Merge => new ConflictLabels(
                head, await RefLabelAsync(FirstLine(paths[0]), runner, cwd, env, ct).ConfigureAwait(false) ?? "MERGE_HEAD"),
            Operation.CherryPick => new ConflictLabels(
                head,
                await CommitLabelAsync(FirstLine(paths[3]), runner, cwd, env, ct: ct).ConfigureAwait(false)
                ?? "CHERRY_PICK_HEAD"),
            Operation.Revert => new ConflictLabels(
                head,
                await CommitLabelAsync(FirstLine(paths[4]), runner, cwd, env, ct: ct).ConfigureAwait(false) is { } reverted
                    ? $"Revert {reverted}"
                    : "REVERT_HEAD"),
            _ => new ConflictLabels(head, "Incoming"),
        };
    }

    /// <summary>"Patch N/M: &lt;subject&gt;" of the patch <c>git am</c> stopped at, from its <c>next</c>, <c>last</c>
    /// and <c>final-commit</c> files in <paramref name="folder"/> (rebase-apply); "Patch N/M" without a message, "Patch"
    /// without the counters.</summary>
    private static string AmLabel(string folder)
    {
        var label = "Patch";
        if (FirstLine(Path.Combine(folder, "next")) is { } next && FirstLine(Path.Combine(folder, "last")) is { } last)
        {
            label += $" {next}/{last}";
        }

        return FirstLine(Path.Combine(folder, "final-commit")) is { } subject ? $"{label}: {subject}" : label;
    }

    /// <summary>The current branch name, else the short hash of a detached HEAD, else "HEAD" (unborn and detached cannot
    /// both fail).</summary>
    internal static async Task<string> HeadLabelAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        var branch = await runner.RunAsync(
            ["symbolic-ref", "-q", "--short", "HEAD"], cwd, env, allowedExitCodes: [0, 1], ct: ct).ConfigureAwait(false);
        if (branch.ExitCode == 0 && Trimmed(branch.Text) is { } name)
        {
            return name;
        }

        var hash = await runner.RunAsync(
            ["rev-parse", "-q", "--short", "--verify", "HEAD"], cwd, env, allowedExitCodes: [0, 1], ct: ct)
            .ConfigureAwait(false);
        return Trimmed(hash.Text) ?? "HEAD";
    }

    /// <summary>A ref pointing at <paramref name="hash"/> (local branch, then remote branch, then tag), else its short
    /// hash; null when <paramref name="hash"/> is not an object id.</summary>
    internal static async Task<string?> RefLabelAsync(
        string? hash, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        if (hash is null || !GitOperations.IsObjectID(hash))
        {
            return null;
        }

        var refs = (await runner.RunAsync(
                ["for-each-ref", "--points-at", hash, "--format=%(refname)", "refs/heads", "refs/remotes", "refs/tags"],
                cwd, env, ct: ct).ConfigureAwait(false))
            .Text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (var prefix in new[] { "refs/heads/", "refs/remotes/", "refs/tags/" })
        {
            if (refs.FirstOrDefault(each => each.StartsWith(prefix, StringComparison.Ordinal)
                                            && !(each.StartsWith("refs/remotes/", StringComparison.Ordinal)
                                                 && each.EndsWith("/HEAD", StringComparison.Ordinal))) is { } found)
            {
                return found[prefix.Length..];
            }
        }

        return await CommitLabelAsync(hash, runner, cwd, env, subject: false, ct).ConfigureAwait(false);
    }

    /// <summary>"&lt;short hash&gt; &lt;subject&gt;" (or the short hash alone) of the commit <paramref name="hash"/>;
    /// the first 7 characters of the hash when git can't read it; null when it is not an object id.</summary>
    internal static async Task<string?> CommitLabelAsync(
        string? hash, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, bool subject = true,
        CancellationToken ct = default)
    {
        if (hash is null || !GitOperations.IsObjectID(hash))
        {
            return null;
        }

        var result = await runner.RunAsync(
            ["log", "-1", "--no-walk", subject ? "--format=%h %s" : "--format=%h", "--end-of-options", hash], cwd, env,
            allowedExitCodes: [0, 128], ct: ct).ConfigureAwait(false);
        return result.ExitCode == 0 ? Trimmed(result.Text) : hash[..Math.Min(7, hash.Length)];
    }

    private static string? Trimmed(string text) => text.Trim() is { Length: > 0 } value ? value : null;

    /// <summary>The unique paths of the unmerged index entries of the whole worktree (<c>ls-files -u -z --full-name --
    /// :/</c>, top-level relative also when <paramref name="cwd"/> is a subfolder), in index order.</summary>
    public static async Task<IReadOnlyList<string>> ConflictedPathsAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        // `:/` is pathspec magic, so no `--literal-pathspecs`.
        var result = await runner.RunAsync(["ls-files", "-u", "-z", "--full-name", "--", ":/"], cwd, env, ct: ct)
            .ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var paths = new List<string>();
        // `<mode> <object> <stage>\t<path>` records.
        foreach (var record in result.Text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = record.IndexOf('\t', StringComparison.Ordinal);
            if (tab >= 0 && seen.Add(record[(tab + 1)..]))
            {
                paths.Add(record[(tab + 1)..]);
            }
        }

        return paths;
    }

    /// <summary>
    /// The files and folders whose presence <see cref="ReadOperationAsync"/> reads as an operation in progress
    /// (<c>rebase-apply/applying</c>, a <c>git am</c>, lives inside <c>rebase-apply</c>): none of them present means none
    /// is in progress.
    /// </summary>
    internal static readonly string[] OperationMarkers =
        ["MERGE_HEAD", "rebase-merge", "rebase-apply", "CHERRY_PICK_HEAD", "REVERT_HEAD"];

    /// <summary>
    /// The operation in progress in the worktree at <paramref name="cwd"/>, from one <c>rev-parse</c>. A rebase is
    /// checked first (it may leave other heads next to its folder), then <c>git am</c>, merge, cherry-pick and revert.
    /// Throws <see cref="GitError"/> when git fails or prints something else than the paths asked for (a UNC or device
    /// path among them: the marker files are never probed there).
    /// </summary>
    public static async Task<Operation> ReadOperationAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        var paths = await OperationPathsAsync(runner, cwd, env, ct).ConfigureAwait(false);
        return OperationOf(paths);
    }

    /// <summary>The operation the marker <paramref name="paths"/> (<see cref="OperationPathsAsync"/>) show.</summary>
    private static Operation OperationOf(string[] paths)
    {
        if (RebaseFolder(paths[1], paths[2]) is not null)
        {
            return Operation.Rebase;
        }

        if (Path.Exists(paths[5]))
        {
            return Operation.Am;
        }

        if (FirstLine(paths[0]) is not null)
        {
            return Operation.Merge;
        }

        if (FirstLine(paths[3]) is not null)
        {
            return Operation.CherryPick;
        }

        return FirstLine(paths[4]) is not null ? Operation.Revert : Operation.None;
    }

    /// <summary>The name the Mac's journal stores for <paramref name="operation"/> (Swift's <c>String(describing:)</c>):
    /// <c>none</c>, <c>merge</c>, <c>rebase</c>, <c>cherryPick</c>, <c>revert</c>, <c>am</c>.</summary>
    internal static string Describe(Operation operation) => operation switch
    {
        Operation.Merge => "merge",
        Operation.Rebase => "rebase",
        Operation.CherryPick => "cherryPick",
        Operation.Revert => "revert",
        Operation.Am => "am",
        _ => "none",
    };

    /// <summary>
    /// MERGE_HEAD, rebase-merge, rebase-apply, CHERRY_PICK_HEAD, REVERT_HEAD and rebase-apply/applying: per-worktree
    /// paths (<c>.git</c> is a file in a linked worktree), absolute and native.
    /// </summary>
    private static async Task<string[]> OperationPathsAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        string[] names = [.. OperationMarkers, "rebase-apply/applying"];
        var result = await runner.RunAsync(
            ["rev-parse", "--path-format=absolute", .. names.SelectMany(name => new[] { "--git-path", name })], cwd,
            env, ct: ct).ConfigureAwait(false);
        var paths = result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(path => GitOperations.LocalPath(path, cwd)).ToList();
        if (paths.Count != names.Length || paths.Any(path => path is null))
        {
            throw GitError.Other(0, "unexpected rev-parse --git-path output");
        }

        return paths.Select(path => path!).ToArray();
    }

    /// <summary>The folder of a rebase in progress; null when there is none.</summary>
    internal static string? RebaseFolder(string merge, string apply)
    {
        if (Path.Exists(merge))
        {
            return merge;
        }

        return Path.Exists(apply) && !Path.Exists(Path.Combine(apply, "applying")) ? apply : null;
    }

    /// <summary>The first line of the file at <paramref name="path"/>, trimmed; null when it is missing, a folder or
    /// empty.</summary>
    internal static string? FirstLine(string path)
    {
        try
        {
            var text = File.ReadAllText(path);
            var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            return string.IsNullOrEmpty(line) ? null : line;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
