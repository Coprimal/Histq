// Conflict writes of the conflict editor: resolve a conflicted file (its content written, then staged, journaled as a
// resolve entry while an operation is stopped), "Create Conflict Chunks" (the labelled-marker output written, not
// staged) and the external merge tool (`git mergetool`, not journaled). All of these run in the Rust core (OPERATIONS in
// histq_core.h; core/histq-core/src/ops/files.rs). Each takes the write lane once and is refused before anything is
// written when the path, or a file the index has below it, lies below a link (a junction Git for Windows takes for a
// plain folder).
namespace Histq.Core;

public sealed partial class GitOperations
{
    /// <summary>
    /// Resolves the conflicted <paramref name="path"/> (relative to <see cref="Cwd"/>): writes
    /// <paramref name="content"/> to it (null deletes it) and stages it, in one lane. While a merge, rebase, cherry-pick,
    /// revert or <c>git am</c> is stopped and both sides have the file, undo puts the conflict back as long as that
    /// operation is still at the same stop; a one-sided conflict (modify/delete) resolves but is not journaled. Refused
    /// with <see cref="GitOperationErrorKind.PathInsideLink"/> when the path lies below a link, and with
    /// <see cref="UndoErrorKind.UnsafePath"/> when it leaves the worktree or its file is a link itself; an
    /// <see cref="IOException"/> when the file cannot be written or is a folder.
    /// </summary>
    public Task ResolveAsync(string path, byte[]? content, CancellationToken ct = default) =>
        WriteOpAsync(
            "ops.resolve", new() { ["path"] = RequireText([path])[0], ["delete"] = content is null }, ct, content);

    /// <summary>"Create Conflict Chunks": writes <paramref name="content"/> (the output with labelled conflict markers)
    /// to the conflicted <paramref name="path"/> (relative to <see cref="Cwd"/>), in one lane; never staged, not
    /// journaled. Refused like <see cref="ResolveAsync"/>. Not on the UI thread: with a free lane it writes before it
    /// returns.</summary>
    public Task WriteConflictChunksAsync(string path, byte[] content, CancellationToken ct = default)
    {
        var request = CoreMessage.Request(
            "ops.write_conflict", new { cwd = Cwd, path = RequireText([path])[0], rules = RepoRules }, content);
        return LaneAsync(_ =>
        {
            try
            {
                NativeCore.Call(request, static _ => true);
                return Task.CompletedTask;
            }
            catch (CoreException error)
            {
                throw OperationErrors.From(error);
            }
        }, ct);
    }

    /// <summary>
    /// "Open in external merge tool": <c>git mergetool</c> on the conflicted <paramref name="path"/> (relative to
    /// <see cref="Cwd"/>), in one lane, outside the journal (no undo entry, no NotUndoable reason, as on the Mac), with
    /// the write environment (never a token) plus only <see cref="GitInvocation.MergeToolVariables"/>. The tool's own
    /// command comes from the user's or the repo's git config, as with the git CLI; git stages the file when the tool
    /// reports it resolved (and keeps <c>&lt;path&gt;.orig</c> unless <c>mergetool.keepBackup</c> is false). A null or
    /// empty <paramref name="tool"/> lets git pick its configured tool. Refused before git runs: a
    /// <paramref name="tool"/> that is not a plain name (ASCII letters, digits, <c>.</c>, <c>_</c> and <c>-</c>, starting
    /// with a letter or digit) with <see cref="GitOperationErrorKind.Unsupported"/>, and a path as
    /// <see cref="ResolveAsync"/> refuses it (also one whose <c>.orig</c> is a link).
    /// </summary>
    public Task RunMergeToolAsync(string path, string? tool, CancellationToken ct = default)
    {
        var env = new Dictionary<string, string>(Env, GitRunner.EnvironmentKeyComparer);
        foreach (var (key, value) in GitInvocation.MergeToolVariables())
        {
            env[key] = value;
        }

        return new GitOperations(Runner, Cwd, env, Journal).WriteOpAsync(
            "ops.merge_tool", new() { ["path"] = RequireText([path])[0], ["tool"] = tool }, ct);
    }
}
