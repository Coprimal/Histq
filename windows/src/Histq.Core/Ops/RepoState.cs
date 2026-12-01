// What the repository is in the middle of (a stopped merge, rebase, cherry-pick, revert or `git am`), read from the
// marker files git keeps in the worktree's git dir, and its conflicted paths: the operation alone, in one git process,
// for the writes and the undo journal; the operation and the conflicted paths (Snapshot, two processes) for the operation
// banner. The conflict editor's labels come with the conflict editor (M7). Ported from RepoState.swift at 52c12c9
// (RepoState 8-29 without labels, readOperation 66-76, operationMarkers/operationPaths/rebaseFolder 78-107,
// conflictedPaths 120-131).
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

    /// <summary>The operation in progress and the conflicted paths.</summary>
    /// <param name="Operation">What is in progress (<see cref="Operation.None"/>: nothing).</param>
    /// <param name="ConflictedPaths">Top-level relative paths with unmerged index entries, in index order, raw (sanitize
    /// them for display); also set after a conflicting <c>stash pop</c>/<c>apply</c>, with no operation.</param>
    public sealed record Snapshot(Operation Operation, IReadOnlyList<string> ConflictedPaths)
    {
        public bool IsOperationInProgress => Operation != Operation.None;
    }

    /// <summary>The operation in progress and the conflicted paths of the worktree at <paramref name="cwd"/> (two git
    /// processes). Throws like <see cref="ReadOperationAsync"/>.</summary>
    public static async Task<Snapshot> ReadAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        var operation = await ReadOperationAsync(runner, cwd, env, ct).ConfigureAwait(false);
        var paths = await ConflictedPathsAsync(runner, cwd, env, ct).ConfigureAwait(false);
        return new Snapshot(operation, paths);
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
    /// The operation in progress in the worktree at <paramref name="cwd"/>, from one <c>rev-parse</c>. A rebase is
    /// checked first (it may leave other heads next to its folder), then <c>git am</c>, merge, cherry-pick and revert.
    /// Throws <see cref="GitError"/> when git fails or prints something else than the paths asked for (a UNC or device
    /// path among them: the marker files are never probed there).
    /// </summary>
    public static async Task<Operation> ReadOperationAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        var paths = await OperationPathsAsync(runner, cwd, env, ct).ConfigureAwait(false);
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
