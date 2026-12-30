// What the repository is in the middle of (a stopped merge, rebase, cherry-pick, revert or `git am`), its conflicted
// paths and the names of the conflict editor's A and B panes, read by the Rust core: the operation alone, in one git
// process, for the writes and the undo journal; all three (Snapshot, three or more processes) for the operation banner
// and the conflict editor. During a rebase git replays the branch's commits on top of the upstream, so stage :2
// ("ours", pane A) is the upstream and stage :3 ("theirs", pane B) is the commit being replayed: the labels follow the
// stages, not the checked-out branch. The Swift side is RepoState.swift.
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
        var state = await ReadAsync(all: true, runner, cwd, env, ct).ConfigureAwait(false);
        return new Snapshot(state.InProgress, state.ConflictedPaths, state.Labels!);
    }

    /// <summary><paramref name="all"/>: with the conflicted paths and the labels, else the operation alone.</summary>
    private static Task<State> ReadAsync(
        bool all, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct) =>
        new GitOperations(runner, cwd, env).RunOpAsync(
            "repo_state.read", new() { ["conflicts"] = all, ["labels"] = all }, reply => reply.Decode<State>(), ct: ct);

    private sealed record State(string? Operation, IReadOnlyList<string> ConflictedPaths, ConflictLabels? Labels)
    {
        /// <summary>The names are those of <see cref="Describe"/>.</summary>
        public Operation InProgress =>
            Operation is null ? RepoState.Operation.None : Enum.Parse<Operation>(Operation, ignoreCase: true);
    }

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
    /// The operation in progress in the worktree at <paramref name="cwd"/>, with one git. Throws <see cref="GitError"/>
    /// when git fails or prints something else than the paths asked for (a UNC or device path among them: the marker
    /// files are never probed there), and <see cref="GitOperationError"/> for one that is not UTF-8.
    /// </summary>
    public static async Task<Operation> ReadOperationAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default) =>
        (await ReadAsync(all: false, runner, cwd, env, ct).ConfigureAwait(false)).InProgress;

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
