// Applying a patch: to the working tree (`git apply`, not journaled), or a mail series as commits (`git am --3way`,
// journaled as `am`). Each takes the write lane once and runs from the worktree's top level (`git apply` run from a
// subfolder silently skips the paths outside it). A patch is untrusted input: it is checked with PatchFile.Validate
// (no NUL byte, at most PatchFile.MaxBytes, a diff header; a final newline added), then only ever goes to git on stdin
// as bytes (LF kept), never with `--unsafe-paths`, `--directory` or `--reject`; both run with the write environment.
//
// Junctions (security): Git for Windows takes a junction for a plain folder, so a patch for `j/x` would write the file
// the junction `j` points at. Before git writes, every path the patch names is checked with RepoPath.IsBelowLink (a
// PathInsideLink refusal): `apply --numstat -z` lists each file's new path and `apply -R --numstat -z` its old one (a
// rename's or copy's source, a deletion), from the top level. A plain apply and `apply --3way` (a per-file merge, no
// rename detection) write nothing else. For am the listing reads what am applies, not the raw bytes: the series is
// split with `git mailsplit` and each mail's patch taken out with `git mailinfo`, as am does (a base64 or
// quoted-printable body is decoded there, invisible to a listing of the raw mailbox), into a temp folder outside the
// repo, and am gets `--patch-format=mbox` so it parses the input the same way. Am's 3-way fallback is a tree merge
// whose base holds only the patch's files, so a rename on HEAD's side lands a patch at a file HEAD tracks (a patch for
// `old/f` written to `new/f` when HEAD renamed it): every file of HEAD is listed too (an unborn HEAD has none; later
// patches add only patch paths), so am is refused while any tracked file lies below a link, and directory rename
// detection is off (NoDirectoryRenames, as every write that runs git's merge machinery). Neither command auto-stashes,
// so NoAutostash is not needed. A stopped am's continue and skip (GitOperations.History.cs) apply the mails am split
// into `rebase-apply/` on start, from `next` to `last`: they are listed the same way, with HEAD's and the index's files
// (a continue commits the index), and an am whose `apply-opt` holds options (`-p`, `--directory`: begun outside
// Histq) is refused, as those move the paths it writes. The fallback's merge replaces whatever is at a file's path, so
// for HEAD's and the index's files a path that is itself a folder link, or a real folder holding one, is refused too
// (GitOperations.RequireReplacesInsideAsync; a submodule's folder is never replaced, so a gitlink is not walked).
// Every listing is decoded strictly (RepoPath.ListedPaths, RepoPath.ListedEntries, PatchFile.NumstatPaths): Git for
// Windows writes a path that is not UTF-8 under another name than a lossy decode gives, so such a path is refused
// (UnreadablePath, git-quoted).
//
// Ported from GitOperations.swift at 888c259 (PatchApplyOutcome, applyPatchToWorkingTree, applyMailbox 1376-1434).
// Deviations: Validate inside both operations, `--patch-format=mbox`, the link guards above.
namespace Histq.Core;

public sealed partial class GitOperations
{
    /// <summary>What <see cref="ApplyPatchToWorkingTreeAsync"/> did.</summary>
    public enum PatchApplyOutcome
    {
        /// <summary>Plain <c>git apply</c>: the changes are unstaged, new files untracked.</summary>
        Applied,

        /// <summary><c>git apply --3way</c> merged it cleanly: the result is staged.</summary>
        Merged,

        /// <summary><c>git apply --3way</c> left conflicted files (unmerged stages) to resolve.</summary>
        Conflicts,
    }

    /// <summary>
    /// Applies <paramref name="patch"/> (a diff or a mail series, on stdin) to the working tree from the worktree's top
    /// level, not journaled: plain <c>apply</c> when <c>apply --check</c> passes, else <c>apply --3way</c>. Its exit 1
    /// means conflicts or a refusal (nothing written), so the outcome comes from the unmerged paths before and after; a
    /// refusal throws <see cref="GitError"/> with the tree unchanged. Throws <see cref="PatchFile.InputError"/> as
    /// <see cref="PatchFile.Validate"/> does, and <see cref="GitOperationErrorKind.PathInsideLink"/> when a path of the
    /// patch lies below a link.
    /// </summary>
    public Task<PatchApplyOutcome> ApplyPatchToWorkingTreeAsync(byte[] patch, CancellationToken ct = default)
    {
        var data = PatchFile.Validate(patch);
        return LaneAsync(async cwdOps =>
        {
            var ops = (await UndoJournal.TopLevelAsync(cwdOps).ConfigureAwait(false)).Ops;
            RequireInside(ops.Cwd, await ops.PatchPathsAsync(data).ConfigureAwait(false));
            var unmergedBefore = await ops.UnmergedSetAsync().ConfigureAwait(false);
            var check = await ops.ExecAsync(["apply", "--check", "--whitespace=nowarn"], data, allowedExitCodes: [0, 1])
                .ConfigureAwait(false);
            if (check.ExitCode == 0)
            {
                await ops.ExecAsync(["apply", "--whitespace=nowarn"], data).ConfigureAwait(false);
                return PatchApplyOutcome.Applied;
            }

            var result = await ops.ExecAsync(["apply", "--3way", "--whitespace=nowarn"], data, allowedExitCodes: [0, 1])
                .ConfigureAwait(false);
            if (!(await ops.UnmergedSetAsync().ConfigureAwait(false)).IsSubsetOf(unmergedBefore))
            {
                return PatchApplyOutcome.Conflicts;
            }

            return result.ExitCode == 0 ? PatchApplyOutcome.Merged : throw GitError.Other(result.ExitCode, result.StderrTail);
        }, ct);
    }

    /// <summary>
    /// Applies the mail series <paramref name="patch"/> (<paramref name="count"/> patches, on stdin) as commits with
    /// <c>git am --3way</c> from the worktree's top level, journaled as <see cref="UndoJournal.Kind.Am"/> (carry: the
    /// local changes stay). A conflict throws (<see cref="GitErrorKind.Conflict"/>) and leaves the am session for
    /// continue, skip or abort, pending in the journal like a stopped cherry-pick. A stop without conflicts (a patch
    /// that does not apply) is aborted before the error is rethrown, only when no operation was in progress before, am
    /// is in progress now and nothing is unmerged, so an am started elsewhere is never thrown away (<c>am --abort</c>
    /// keeps unrelated local changes). Throws <see cref="PatchFile.InputError"/> as <see cref="PatchFile.Validate"/>
    /// does, <see cref="GitOperationErrorKind.PathInsideLink"/> when a path of a patch, or a file of HEAD (where the
    /// 3-way fallback follows a rename), lies below a link, or when such a file's path is itself a folder link or a
    /// real folder holding one, and <see cref="GitOperationErrorKind.UnreadablePath"/> when a listed path is not
    /// UTF-8.
    /// </summary>
    public Task ApplyMailboxAsync(byte[] patch, int count, CancellationToken ct = default)
    {
        var data = PatchFile.Validate(patch);
        var title = count == 1 ? "Apply patch" : $"Apply {count} patches";
        return JournaledAsync(UndoJournal.Kind.Am, title, UndoJournal.Mode.Carry,
            async cwdOps =>
            {
                var ops = (await UndoJournal.TopLevelAsync(cwdOps).ConfigureAwait(false)).Ops;
                var before = await RepoState.ReadOperationAsync(ops.Runner, ops.Cwd, ops.Env).ConfigureAwait(false);
                try
                {
                    await ops.ExecAsync([.. NoDirectoryRenames, "am", "--3way", "--patch-format=mbox"], data)
                        .ConfigureAwait(false);
                }
                catch (GitError)
                {
                    if (before == RepoState.Operation.None
                        && await ops.OperationOrNoneAsync().ConfigureAwait(false) == RepoState.Operation.Am
                        && await ops.NothingUnmergedAsync().ConfigureAwait(false))
                    {
                        try
                        {
                            await ops.ExecAsync(SequencerArguments(RepoState.Operation.Am, "--abort")).ConfigureAwait(false);
                        }
                        catch (GitError)
                        {
                            // The stop's own error is the one to show.
                        }
                    }

                    throw;
                }
            },
            guard: ops => ops.RequireMailboxInsideAsync(data), ct: ct);
    }

    // Helpers (inside the lane: only ExecAsync).

    /// <summary>Every path <paramref name="patch"/> names, read as <c>git apply</c> reads it from this folder (the top
    /// level): each file's new path (<c>apply --numstat -z</c>) and old one (the same with <c>-R</c>: a rename's or
    /// copy's source, a deleted file).</summary>
    private async Task<List<string>> PatchPathsAsync(byte[] patch)
    {
        var forward = await ExecAsync(["apply", "--numstat", "-z"], patch).ConfigureAwait(false);
        var reverse = await ExecAsync(["apply", "-R", "--numstat", "-z"], patch).ConfigureAwait(false);
        return [.. PatchFile.NumstatPaths(forward.Stdout), .. PatchFile.NumstatPaths(reverse.Stdout)];
    }

    /// <summary>
    /// What <c>am</c> of <paramref name="mailbox"/> can write, refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when a path lies below a link: the paths of each mail's patch
    /// as am reads it, split with <c>git mailsplit</c> as am splits it (<see cref="RequireMailsInsideAsync"/>).
    /// </summary>
    private Task RequireMailboxInsideAsync(byte[] mailbox) =>
        RequireMailsInsideAsync(async (top, folder) =>
        {
            var split = Directory.CreateDirectory(Path.Combine(folder, "split")).FullName;
            // `-b`: input that does not start with a `From ` line is one mail, as am splits it.
            await top.ExecAsync(["mailsplit", "-o" + split, "-b", "--"], mailbox).ConfigureAwait(false);
            return Directory.GetFiles(split).Order(StringComparer.Ordinal).ToList();
        });

    /// <summary>
    /// What <c>am --continue</c> or <c>am --skip</c> can write after its stop, refused as
    /// <see cref="RequireMailboxInsideAsync"/> refuses: the paths of every mail the am session has left
    /// (<c>rebase-apply/NNNN</c> from <c>next</c> to <c>last</c>, the stopped one too; am split them on start), then
    /// every file of HEAD and of the index. Refused with <see cref="GitOperationErrorKind.Unsupported"/> when the
    /// session cannot be read (<c>next</c>, <c>last</c>, <c>apply-opt</c> or a mail missing, a counter that is not one)
    /// or holds apply options: an am begun elsewhere with <c>-p</c>, <c>--directory</c>, <c>--include</c> or
    /// <c>--exclude</c> replays them on resume and writes at paths no listing here reads. Refused with
    /// <see cref="GitOperationErrorKind.NoOperationInProgress"/> when there is no am session.
    /// </summary>
    private async Task RequireAmRestInsideAsync()
    {
        var folder = (await GitPathsAsync(["rebase-apply"]).ConfigureAwait(false))[0];
        if (!Directory.Exists(folder))
        {
            throw new GitOperationError(GitOperationErrorKind.NoOperationInProgress);
        }

        string options;
        try
        {
            options = File.ReadAllText(Path.Combine(folder, "apply-opt"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new GitOperationError(GitOperationErrorKind.Unsupported, "a git am without its options");
        }

        if (options.Trim().Length > 0)
        {
            throw new GitOperationError(GitOperationErrorKind.Unsupported, "a git am begun with apply options");
        }

        var next = AmCounter(folder, "next");
        var last = AmCounter(folder, "last");
        if (next > last)
        {
            throw new GitOperationError(GitOperationErrorKind.Unsupported, "a git am Histq cannot read");
        }

        var mails = new List<string>();
        for (var number = next; number <= last; number++)
        {
            // Named as am names them (`%0*d`, 4 digits at least).
            var mail = Path.Combine(folder, number.ToString("D4", System.Globalization.CultureInfo.InvariantCulture));
            mails.Add(File.Exists(mail)
                ? mail
                : throw new GitOperationError(GitOperationErrorKind.Unsupported, "a git am without its patches"));
        }

        await RequireMailsInsideAsync((_, _) => Task.FromResult(mails)).ConfigureAwait(false);
        // A continue commits the index (resolves, any file added during the stop): its files are HEAD's for the
        // fallback of the patches after it.
        await (await UndoJournal.TopLevelAsync(this).ConfigureAwait(false)).Ops
            .RequireReplacesInsideAsync(["--literal-pathspecs", "ls-files", "-s", "-z", "--full-name"])
            .ConfigureAwait(false);
    }

    /// <summary>The counter in the file <paramref name="name"/> of the am session folder <paramref name="folder"/>
    /// (<c>next</c>, <c>last</c>): a whole number from 1; refused (<see cref="GitOperationErrorKind.Unsupported"/>)
    /// when it is missing or holds something else.</summary>
    private static int AmCounter(string folder, string name) =>
        RepoState.FirstLine(Path.Combine(folder, name)) is { } line
        && int.TryParse(line, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
            out var number)
        && number >= 1
            ? number
            : throw new GitOperationError(GitOperationErrorKind.Unsupported, "a git am Histq cannot read");

    /// <summary>
    /// The am guard, refused with <see cref="GitOperationErrorKind.PathInsideLink"/> when a path lies below a link: the
    /// paths of each mail's patch (the raw mails <paramref name="mails"/> returns, given the top level's operations and
    /// a temp folder outside the repo) as am reads it (<see cref="MailPatchPathsAsync"/>), first, so a refusal names
    /// the patch's file; then every file of HEAD, where the 3-way fallback follows a rename on HEAD's side (a file whose
    /// path is itself a folder link, or a real folder holding one, refused too: the merge replaces it;
    /// <see cref="RequireReplacesInsideAsync"/>).
    /// </summary>
    private async Task RequireMailsInsideAsync(Func<GitOperations, string, Task<List<string>>> mails)
    {
        var top = (await UndoJournal.TopLevelAsync(this).ConfigureAwait(false)).Ops;
        var folder = Directory.CreateTempSubdirectory("HistqAm-").FullName;
        try
        {
            var paths = await top.MailPatchPathsAsync(await mails(top, folder).ConfigureAwait(false), folder)
                .ConfigureAwait(false);
            RequireInside(top.Cwd, paths);
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Left in %TEMP%: it holds only a patch being applied.
            }
        }

        if (await top.ResolvesAsync("HEAD").ConfigureAwait(false))
        {
            await top.RequireReplacesInsideAsync(
                ["--literal-pathspecs", "ls-tree", "-r", "-z", "--full-name", "--end-of-options", "HEAD"])
                .ConfigureAwait(false);
        }
    }

    /// <summary>The paths of the patches in the raw mails <paramref name="mails"/> (files, such as <c>mailsplit</c>
    /// writes them), each taken out with <c>git mailinfo -u</c> as am does (transfer encodings decoded) into
    /// <paramref name="scratch"/> (a folder outside the repo), then listed by <see cref="PatchPathsAsync"/>; a mail
    /// with no patch names none. Run from the top level.</summary>
    private async Task<List<string>> MailPatchPathsAsync(IReadOnlyList<string> mails, string scratch)
    {
        var message = Path.Combine(scratch, "msg");
        var extracted = Path.Combine(scratch, "patch");
        var paths = new List<string>();
        foreach (var mail in mails)
        {
            await ExecAsync(["mailinfo", "-u", message, extracted], await File.ReadAllBytesAsync(mail).ConfigureAwait(false))
                .ConfigureAwait(false);
            var patch = await File.ReadAllBytesAsync(extracted).ConfigureAwait(false);
            if (patch.Length > 0)
            {
                paths.AddRange(await PatchPathsAsync(patch).ConfigureAwait(false));
            }
        }

        return paths;
    }

    /// <summary>The unmerged paths of the worktree as a set.</summary>
    private async Task<HashSet<string>> UnmergedSetAsync() =>
        new(await RepoState.ConflictedPathsAsync(Runner, Cwd, Env).ConfigureAwait(false), StringComparer.Ordinal);

    /// <summary>Whether nothing is unmerged; false when git cannot tell.</summary>
    private async Task<bool> NothingUnmergedAsync()
    {
        try
        {
            return (await RepoState.ConflictedPathsAsync(Runner, Cwd, Env).ConfigureAwait(false)).Count == 0;
        }
        catch (GitError)
        {
            return false;
        }
    }
}
