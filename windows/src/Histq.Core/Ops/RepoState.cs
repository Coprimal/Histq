// What the repository is in the middle of (a stopped merge, rebase, cherry-pick, revert or `git am`), read from the
// marker files git keeps in the worktree's git dir. Only the part the writes and the undo journal need (M3): the
// operation alone, in one git process; the conflicted paths and the conflict editor's labels come with the conflict
// editor. Ported from RepoState.swift (8-84 and operationPaths/rebaseFolder 86-109) at fa39b0c.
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
    private static string? RebaseFolder(string merge, string apply)
    {
        if (Path.Exists(merge))
        {
            return merge;
        }

        return Path.Exists(apply) && !Path.Exists(Path.Combine(apply, "applying")) ? apply : null;
    }

    /// <summary>The first line of the file at <paramref name="path"/>, trimmed; null when it is missing, a folder or
    /// empty.</summary>
    private static string? FirstLine(string path)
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
