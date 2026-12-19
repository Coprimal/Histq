// Conflict writes of the conflict editor: resolve a conflicted file (its content written, then staged, journaled as a
// resolve entry while an operation is stopped), "Create Conflict Chunks" (the labelled-marker output written, not
// staged) and the external merge tool (`git mergetool`, not journaled). Each takes the write lane once and is refused
// before anything is written when the path, or a file the index has below it, lies below a link (a junction Git for
// Windows takes for a plain folder).
// Ported from GitOperations.swift at d4011a0 (resolve(path:content:) and writeResolution 1452-1484) and from
// RepoSession.swift at d4011a0 (the writeConflictChunks write, 6498-6499; openMergeTool's tool name rule 5027-5045 and
// the mergeTool run 6502-6512).
namespace Histq.Core;

public sealed partial class GitOperations
{
    /// <summary>
    /// Resolves the conflicted <paramref name="path"/> (relative to <see cref="Cwd"/>): writes
    /// <paramref name="content"/> to it (<see cref="WriteResolution"/>; null deletes it) and stages it
    /// (<c>add -A</c>), in one lane. While a merge, rebase, cherry-pick, revert or <c>git am</c> is stopped and both
    /// sides have the file, undo puts the conflict back (<see cref="UndoJournal"/>'s resolve step) as long as that
    /// operation is still at the same stop; a one-sided conflict (modify/delete) resolves but is not journaled. Refused
    /// with <see cref="GitOperationErrorKind.PathInsideLink"/> or <see cref="UndoErrorKind.UnsafePath"/> when the path
    /// lies below a link.
    /// </summary>
    public Task ResolveAsync(string path, byte[]? content, CancellationToken ct = default) =>
        LaneAsync(async ops =>
        {
            await ops.RequireConflictWriteInsideAsync(path).ConfigureAwait(false);
            var start = ops.Journal is { } journal
                ? await journal.BeginResolveAsync(path, ops).ConfigureAwait(false)
                : null;
            WriteResolution(content, path, ops.Cwd);
            await ops.ExecAsync(["--literal-pathspecs", "add", "-A", "--", path]).ConfigureAwait(false);
            if (start is not null)
            {
                await ops.Journal!.FinishResolveAsync(start, $"Resolve {path}", ops).ConfigureAwait(false);
            }
        }, ct);

    /// <summary>"Create Conflict Chunks": writes <paramref name="content"/> (the output with labelled conflict markers)
    /// to the conflicted <paramref name="path"/> (relative to <see cref="Cwd"/>), in one lane; never staged, not
    /// journaled. Refused like <see cref="ResolveAsync"/>.</summary>
    public Task WriteConflictChunksAsync(string path, byte[] content, CancellationToken ct = default) =>
        LaneAsync(async ops =>
        {
            await ops.RequireConflictWriteInsideAsync(path).ConfigureAwait(false);
            WriteResolution(content, path, ops.Cwd);
        }, ct);

    /// <summary>
    /// "Open in external merge tool": <c>git --literal-pathspecs mergetool --no-prompt [--tool=&lt;tool&gt;] --
    /// &lt;path&gt;</c> on the conflicted <paramref name="path"/> (relative to <see cref="Cwd"/>), in one lane, outside
    /// the journal (no undo entry, no NotUndoable reason, as on the Mac), with the write environment (never a token) plus
    /// only <see cref="GitInvocation.MergeToolVariables"/>. The tool's own command comes from the user's or the repo's
    /// git config, as with the git CLI; git stages the file when the tool reports it resolved (and keeps
    /// <c>&lt;path&gt;.orig</c> unless <c>mergetool.keepBackup</c> is false). A null or empty <paramref name="tool"/>
    /// lets git pick its configured tool. Refused before git runs: a <paramref name="tool"/> that is not a plain name
    /// (ASCII letters, digits, <c>.</c>, <c>_</c> and <c>-</c>, starting with a letter or digit) with
    /// <see cref="GitOperationErrorKind.Unsupported"/>, and a path below a link as <see cref="ResolveAsync"/> (or whose
    /// file is itself a link: <see cref="UndoErrorKind.UnsafePath"/>).
    /// </summary>
    public Task RunMergeToolAsync(string path, string? tool, CancellationToken ct = default)
    {
        var named = !string.IsNullOrEmpty(tool);
        if (named && !IsMergeToolName(tool!))
        {
            throw new GitOperationError(
                GitOperationErrorKind.Unsupported, $"the merge tool name \"{DisplayText.Sanitize(tool)}\"");
        }

        return LaneAsync(async ops =>
        {
            await ops.RequireConflictWriteInsideAsync(path).ConfigureAwait(false);
            // The tool writes the file itself: its folders and the file must not be links (nothing is made here).
            RepoPath.SafeFileForRead(ops.Cwd, path);
            // Git's backup copy lands at `<path>.orig`: a link there would send it elsewhere.
            RepoPath.SafeFileForRead(ops.Cwd, path + ".orig");
            await ops.ExecAsync(
                    ["--literal-pathspecs", "mergetool", "--no-prompt", .. named ? new[] { $"--tool={tool}" } : [],
                     "--", path],
                    extraEnv: GitInvocation.MergeToolVariables())
                .ConfigureAwait(false);
        }, ct);
    }

    /// <summary>A merge tool name git can take as nothing but a name: ASCII letters, digits, <c>.</c>, <c>_</c> and
    /// <c>-</c>, starting with a letter or digit (Mac openMergeTool's rule).</summary>
    internal static bool IsMergeToolName(string tool) =>
        tool.Length > 0 && char.IsAsciiLetterOrDigit(tool[0])
        && tool.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    /// <summary>Inside the lane, before a conflict write: the path is not below a link by name, and no file the index
    /// has at or below it is either (a literal pathspec still matches a folder).</summary>
    private async Task RequireConflictWriteInsideAsync(string path)
    {
        RequirePaths([path], Cwd);
        await RequireWritesInsideAsync(["--literal-pathspecs", "ls-files", "-z", "--full-name", "--", path])
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a resolution into the working tree at <paramref name="path"/> (relative to <paramref name="cwd"/>; its
    /// folders checked and made by <see cref="RepoPath.SafeFileForWrite"/>, which refuses a link there or at the file):
    /// a new temp file in the file's folder, flushed to disk, which then replaces the file (File.Replace on Windows keeps
    /// its attributes; elsewhere a rename, the old mode kept, 644 for a new file), so a crash never leaves half a file.
    /// Null deletes the file. The temp file is removed on any failure.
    /// </summary>
    internal static void WriteResolution(byte[]? content, string path, string cwd)
    {
        var file = RepoPath.SafeFileForWrite(cwd, path);
        var exists = RepoPath.Lstat(file) != RepoPath.EntryKind.Missing;
        if (content is null)
        {
            if (exists)
            {
                File.Delete(file);
            }

            return;
        }

        var temp = Path.Combine(
            Path.GetDirectoryName(file)!, $".{Path.GetFileName(file)}.{Guid.NewGuid().ToString("D").ToUpperInvariant()}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(
                        stream.SafeFileHandle, exists ? File.GetUnixFileMode(file) : (UnixFileMode)0b110_100_100);
                }
            }

            if (OperatingSystem.IsWindows() && exists)
            {
                File.Replace(temp, file, destinationBackupFileName: null);
            }
            else
            {
                File.Move(temp, file, overwrite: true);
            }
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }
    }
}
