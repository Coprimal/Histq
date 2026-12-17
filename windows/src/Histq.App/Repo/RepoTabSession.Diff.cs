using Histq.App.Support;
using Histq.Core;

namespace Histq.App.Repo;

/// <summary>A file of a commit, a stash, a compare or the working tree a files card's click picked (RepoSession.swift's
/// FileTarget, sources <c>.commit</c>, <c>.compare</c> and <c>.wip</c>).</summary>
/// <param name="Commit">The commit's or the stash's full SHA; a compare's head (its base for the working tree); empty
/// for a working tree file.</param>
/// <param name="Compare">The compare the file is of; null for a commit's or a stash's file.</param>
/// <param name="Wip">A working tree file's side, its WIP card's: <see cref="DiffSide.Unstaged"/> (the working tree
/// against the index), <see cref="DiffSide.Staged"/> (the index against HEAD) or <see cref="DiffSide.Untracked"/> (the
/// file read from disk); null for a commit's, a stash's or a compare's file.</param>
internal sealed record FileTarget(string Commit, FileChange File, CompareTarget? Compare = null, DiffSide? Wip = null)
{
    /// <summary>A working tree file with unmerged index entries (FileTarget.isConflict at d4011a0): it opens the
    /// conflict editor, not a diff. A conflicted submodule keeps its diff (its stages are commits, not file
    /// contents).</summary>
    public bool IsConflict => Wip is not null && File.Kind == FileChangeKind.Conflicted && !File.IsSubmodule;
}

/// <summary>
/// A compare (RepoSession.Selection.compare): <paramref name="Base"/> against <paramref name="Head"/>, or against the
/// working tree when it is null; both full object ids (a branch is compared at the commit the refs last read gave it),
/// with the labels the compare card shows (raw: a short SHA, or the branch's name).
/// </summary>
internal sealed record CompareTarget(string Base, string BaseLabel, string? Head, string? HeadLabel)
{
    /// <summary>Head against base; the working tree is never the base, so a compare with it stays as it is.</summary>
    public CompareTarget Swapped => Head is { } head ? new CompareTarget(head, HeadLabel ?? Short(head), Base, BaseLabel) : this;

    /// <summary>Two commits (graph rows) or a commit and the working tree, labelled by their short SHAs.</summary>
    public static CompareTarget Of(string @base, string? head) =>
        new(@base, Short(@base), head, head is null ? null : Short(head));

    /// <summary>A full SHA's first 7 characters.</summary>
    public static string Short(string hash) => hash[..Math.Min(7, hash.Length)];
}

/// <summary>A commit's or a stash's files as read (within <see cref="RawFileList"/>'s limits), how many more there
/// were (past a limit, or with a path too long to read), and the path characters the files hold.</summary>
internal sealed record CommitFiles(IReadOnlyList<FileChange> Files, int Omitted, long PathChars);

/// <summary>What an open file's diff shows (FileDiffDetail.Content in App/Diff/DiffView.swift at fa39b0c).</summary>
internal enum FileDiffContent
{
    /// <summary>One card per side with changes (<see cref="FileDiffDetail.Sections"/>).</summary>
    Sections,

    /// <summary>git printed a binary diff: "Histq does not show the contents of binary files."</summary>
    Binary,

    /// <summary>An image's versions before and after the change (<see cref="FileDiffDetail.Images"/>).</summary>
    Images,

    /// <summary>An image Histq does not decode (HEIC, past its byte or pixel caps, or not decodable): no preview.</summary>
    NoPreview,

    /// <summary>A side is over <see cref="RepoTabSession.FileSizeLimit"/> (<see cref="FileDiffDetail.Size"/>).</summary>
    TooLarge,

    /// <summary>git printed no diff for the file.</summary>
    Unchanged,

    /// <summary>A submodule's pointer change (its card: a later phase).</summary>
    Submodule,

    /// <summary>A side's size could not be told (not a file, or unreadable): the diff is not read.</summary>
    SizeUnknown,
}

/// <summary>One side of an image's diff (ImageDiffSide in App/Diff/DiffView.swift at fa39b0c): the image before and
/// after the change, decoded off the UI thread; null where that side has no file (an added or deleted image) or where it
/// does not decode.</summary>
internal sealed record ImageDiffSide(DiffSide Side, DecodedImage? Before, DecodedImage? After);

/// <summary>A loaded file diff: its content, its sections (rows for every mode, made off the UI thread), the largest
/// side's size for <see cref="FileDiffContent.TooLarge"/>, whether it was read with whitespace ignored, and an image's
/// sides for <see cref="FileDiffContent.Images"/>.</summary>
internal sealed record FileDiffDetail(
    FileDiffContent Content, IReadOnlyList<DiffSection> Sections, long Size, bool IgnoresWhitespace,
    IReadOnlyList<ImageDiffSide>? Images = null)
{
    public int Additions => Sections.Sum(section => section.Additions);

    public int Deletions => Sections.Sum(section => section.Deletions);

    /// <summary>The sections with changes; none is <see cref="FileDiffContent.Unchanged"/>, a binary side makes the whole
    /// file <see cref="FileDiffContent.Binary"/>.</summary>
    public static FileDiffDetail Of(IReadOnlyList<DiffSection> sections, bool ignoresWhitespace) => new(
        sections.Count == 0 ? FileDiffContent.Unchanged
        : sections.Any(section => section.IsBinary) ? FileDiffContent.Binary
        : FileDiffContent.Sections,
        sections, 0, ignoresWhitespace);
}

/// <summary>
/// The detail panel's reads (ported from readFileChanges, readCompareFiles, selectFile, readLineDiff, largestSize,
/// imageSides and untrackedContent in App/Repo/RepoSession.swift at fa39b0c): a commit's or a stash's changed files and a
/// compare's, read off the UI thread with the read environment, the file a click opened (the repo layout shows its diff
/// in the graph's place) and that file's diff, an image's versions decoded in its place (readFileDiff and imageSides);
/// a working tree file's unstaged or staged diff, or an untracked file's lines (<see cref="ReadWipDiffAsync"/>).
/// </summary>
internal sealed partial class RepoTabSession
{
    /// <summary>A file whose any side is larger shows a notice instead of its diff (RepoSession.fileSizeLimit).</summary>
    internal const long FileSizeLimit = 2 * 1024 * 1024;

    /// <summary>The file a files card's click opened last (its row drawn selected); null for none. UI thread.</summary>
    internal FileTarget? OpenFile { get; private set; }

    /// <summary>A file was opened (a files card's click) or closed (null), in the click's call. UI thread.</summary>
    internal event Action<FileTarget?>? FileSelected;

    /// <summary>The worktree's top folder (resolved for the watcher), else the tab's folder: git's file paths are
    /// relative to it. Any thread.</summary>
    internal string WorktreeRoot => _directories?.Worktree ?? _path;

    /// <summary>Records <paramref name="target"/> as the open file (null: none) and tells <see cref="FileSelected"/>,
    /// whose handler shows its diff's placeholder (a conflicted file's: the conflict editor's) in the same call.
    /// Leaving the editor's unsaved text, or the conflict editor's unsaved ticks and edits, asks first: the switch then
    /// waits for Save or Don't Save and is dropped by Cancel (<see cref="LeaveKept"/>). The open conflict's row again
    /// keeps its ticks and edits. UI thread.</summary>
    internal void SelectFile(FileTarget? target)
    {
        // The open conflict's row again keeps its ticks (a load again would drop them).
        if (target is { IsConflict: true } && IsConflictDirty && Equals(target, OpenFile))
            return;

        // Leaving the open conflict's unsaved ticks or edits (another file, none: the close button, Esc, a graph row)
        // asks first: the switch waits for Save or Don't Save, Cancel drops it (LeaveKept).
        if (OpenFile is { IsConflict: true } && !Equals(target, OpenFile))
            FlushConflictEdits?.Invoke();
        if (IsConflictDirty && !Equals(target, OpenFile))
        {
            LeaveConflictThen(() => SelectFile(target));
            return;
        }

        // The editor belongs to its path in the working tree: any other file (its conflict too, or none) drops it.
        if (Editor is not null && (target is null || target.IsConflict || !IsEditedFile(target)))
        {
            if (LeaveAsks)
            {
                LeaveThen(() => SelectFile(target));
                return;
            }

            DropEditor();
        }

        OpenFile = target;
        FollowConflictSelect(target);
        FileSelected?.Invoke(target);
    }

    /// <summary>
    /// The diff of <paramref name="target"/> (readLineDiff): a commit's or a stash's file against the first parent (a
    /// stash's untracked file in its untracked-files commit), or a compare's file, each read twice, with git's context
    /// (Diff and Split) and with the whole file as context (Full file, and the syntax state of every line), and made
    /// into rows for every mode here, off the UI thread. A side over <see cref="FileSizeLimit"/>, or whose size cannot
    /// be told, is not read (a working tree file is checked, then read: one that grows in between is read whole); a
    /// submodule has no lines. An image (by its extension) git calls binary, or whose diff has no lines, shows its
    /// versions instead (<see cref="ImageSidesAsync"/>), decoded here; one that does not decode, or is over
    /// <see cref="FileSizeLimit"/>, has no preview. Read from the worktree's top folder with the read environment (no
    /// textconv, no external diff, no filters); <paramref name="ignoresWhitespace"/> passes <c>-w</c>. Throws
    /// <see cref="ArgumentException"/> for a revision that is not a full SHA, <see cref="GitError"/> or
    /// <see cref="DiffReadError"/> when git fails, and <see cref="OperationCanceledException"/> when
    /// <paramref name="ct"/> is cancelled or the session is disposed (git is then killed). Any thread; only after the
    /// first rows. <paramref name="ignoresSizeLimit"/> (Load Anyway; RepoSession.loadFileAnyway at d4ecc67) reads a text
    /// file past the limit; an image's cap and an unknown size still hold.
    /// </summary>
    internal async Task<FileDiffDetail> ReadFileDiffAsync(
        FileTarget target, bool ignoresWhitespace, CancellationToken ct, bool ignoresSizeLimit = false)
    {
        if (target.Wip is { } side)
            return await ReadWipDiffAsync(target.File, side, ignoresWhitespace, ct, ignoresSizeLimit).ConfigureAwait(false);
        CompareTarget? compare = target.Compare;
        if (!GitOperations.IsObjectID(target.Commit)
            || (compare is not null && (!GitOperations.IsObjectID(compare.Base)
                || (compare.Head is { } head && !GitOperations.IsObjectID(head)))))
        {
            throw new ArgumentException($"{target.Commit} is not a commit.", nameof(target));
        }

        GitRunner runner = _runner ?? throw new InvalidOperationException("git is not resolved yet");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
        CancellationToken token = linked.Token;
        string root = WorktreeRoot;
        Dictionary<string, string> env = await ReadEnvironmentAsync(root, token).ConfigureAwait(false);
        FileChange file = target.File;
        if (file.IsSubmodule)
            return new FileDiffDetail(FileDiffContent.Submodule, [], 0, ignoresWhitespace);
        if (compare is null && file.Kind == FileChangeKind.Unchanged)
        {
            return await ReadUnchangedAsync(runner, root, env, target.Commit, file.Path, ignoresWhitespace, token,
                ignoresSizeLimit).ConfigureAwait(false);
        }

        // An unknown size is never read (a folder named by a literal pathspec would diff every file under it).
        long? size = await LargestSizeAsync(runner, root, env, target, token).ConfigureAwait(false);
        if (size is not { } bytes)
            return new FileDiffDetail(FileDiffContent.SizeUnknown, [], 0, ignoresWhitespace);
        if (bytes > FileSizeLimit && !(ignoresSizeLimit && !ImageSniff.IsImagePath(file.Path)))
        {
            // An image over the cap is never read nor decoded: no preview.
            return new FileDiffDetail(
                ImageSniff.IsImagePath(file.Path) ? FileDiffContent.NoPreview : FileDiffContent.TooLarge, [], bytes,
                ignoresWhitespace);
        }

        List<string> paths = file.OriginalPath is { } original ? [original, file.Path] : [file.Path];
        Task<IReadOnlyList<FileDiff>> diff;
        Task<IReadOnlyList<FileDiff>> full;
        if (compare is not null)
        {
            diff = DiffReader.CompareAsync(compare.Base, compare.Head, runner, root, env, paths, null, ignoresWhitespace, token);
            full = DiffReader.CompareAsync(
                compare.Base, compare.Head, runner, root, env, paths, DiffReader.FullFileContext, ignoresWhitespace, token);
        }
        else
        {
            // A stash's untracked file is only in its untracked-files commit (a root commit: every line added).
            string revision = file.Kind == FileChangeKind.Untracked ? target.Commit + "^3" : target.Commit;
            diff = DiffReader.CommitAsync(revision, runner, root, env, paths, null, ignoresWhitespace, token);
            full = DiffReader.CommitAsync(
                revision, runner, root, env, paths, DiffReader.FullFileContext, ignoresWhitespace, token);
        }

        IReadOnlyList<FileDiff>[] read = await Task.WhenAll(diff, full).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        DiffSection? section = DiffSection.Make(
            DiffSide.Commit, Pick(read[0], file), Pick(read[1], file), LanguageTable.LanguageForPath(file.Path));
        FileDiffDetail detail = FileDiffDetail.Of(section is null ? [] : [section], ignoresWhitespace);
        bool noLines = detail.Content == FileDiffContent.Binary
            || (detail.Content == FileDiffContent.Sections && detail.Sections.All(shown => shown.Rows.Count == 0));
        if (!noLines || !ImageSniff.IsImagePath(file.Path))
            return detail;
        IReadOnlyList<ImageDiffSide> sides = await ImageSidesAsync(runner, root, env, target, token).ConfigureAwait(false);
        return sides.Count > 0
            ? new FileDiffDetail(FileDiffContent.Images, [], 0, ignoresWhitespace, sides)
            : new FileDiffDetail(FileDiffContent.NoPreview, [], 0, ignoresWhitespace);
    }

    /// <summary>
    /// A file commit <paramref name="commit"/> did not change, listed by the Files card's "View all files"
    /// (<see cref="ReadAllFilesAsync"/>; readLineDiff's <c>.commit</c> source of an unchanged file, RepoSession.swift
    /// 4613-4617 at d4ecc67): its blob at that commit, every line as context on <see cref="DiffSide.File"/>, never a
    /// diff. Its size is told first (<c>cat-file --batch-check</c>): over <see cref="FileSizeLimit"/> it is
    /// <see cref="FileDiffContent.TooLarge"/> unless <paramref name="ignoresSizeLimit"/> (Load Anyway; an image past the
    /// cap has no preview), an untold size is never read. A NUL in its first 8,000 bytes makes it binary; an image (by
    /// its extension) shows decoded, as the after side of <see cref="DiffSide.File"/>.
    /// </summary>
    private static async Task<FileDiffDetail> ReadUnchangedAsync(
        GitRunner runner, string root, Dictionary<string, string> env, string commit, string path,
        bool ignoresWhitespace, CancellationToken ct, bool ignoresSizeLimit)
    {
        bool image = ImageSniff.IsImagePath(path);
        IReadOnlyList<string> objects = DiffSizeCheck.Objects(commit, null, path, null);
        if (DiffSizeCheck.Input(objects) is not { } input)
            return new FileDiffDetail(FileDiffContent.SizeUnknown, [], 0, ignoresWhitespace);
        long? size;
        try
        {
            string output = (await runner.RunAsync(
                ["cat-file", "--batch-check=%(objecttype) %(objectsize)"], root, env, stdin: input, ct: ct)
                .ConfigureAwait(false)).Text;
            size = DiffSizeCheck.Largest(objects, output);
        }
        catch (GitError)
        {
            size = null;
        }

        if (size is not { } bytes)
            return new FileDiffDetail(FileDiffContent.SizeUnknown, [], 0, ignoresWhitespace);
        bool pastLimit = ignoresSizeLimit && !image;
        if (bytes > FileSizeLimit && !pastLimit)
        {
            return new FileDiffDetail(
                image ? FileDiffContent.NoPreview : FileDiffContent.TooLarge, [], bytes, ignoresWhitespace);
        }

        byte[]? data = await BlobAsync(runner, root, env, commit, path, ct, pastLimit ? Array.MaxLength : FileSizeLimit)
            .ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (data is null)
            return new FileDiffDetail(FileDiffContent.SizeUnknown, [], 0, ignoresWhitespace);
        // git's own test: a NUL in the first 8,000 bytes makes a file binary.
        if (Array.IndexOf(data, (byte)0, 0, Math.Min(data.Length, 8000)) < 0)
        {
            DiffSection section = DiffSection.Unchanged(path, data, LanguageTable.LanguageForPath(path));
            return new FileDiffDetail(FileDiffContent.Sections, [section], 0, ignoresWhitespace);
        }

        if (!image)
            return new FileDiffDetail(FileDiffContent.Binary, [], 0, ignoresWhitespace);
        DecodedImage? decoded = await ImageDecode.DecodeAsync(data, (int)FileSizeLimit, ct).ConfigureAwait(false);
        return decoded is null
            ? new FileDiffDetail(FileDiffContent.NoPreview, [], 0, ignoresWhitespace)
            : new FileDiffDetail(FileDiffContent.Images, [], 0, ignoresWhitespace,
                [new ImageDiffSide(DiffSide.File, null, decoded)]);
    }

    /// <summary>
    /// A working tree file's diff on <paramref name="side"/> (readLineDiff's <c>.wip</c> source, one side per WIP card:
    /// the diff view shows one section): <see cref="DiffSide.Unstaged"/> is the working tree against the index,
    /// <see cref="DiffSide.Staged"/> the index against HEAD (a rename by both paths), each read with git's context and
    /// with the whole file as context; <see cref="DiffSide.Untracked"/> is the file read from disk inside the worktree
    /// (<see cref="RepoPath.SafeFileForRead"/>, nothing below a linked folder; a link leaf reads as its target's text,
    /// what git would stage), every line added, binary when a NUL is in its first 8,000 bytes. The size gate is the
    /// commit's: the working tree entry, its index version and HEAD's (<c>:0:&lt;path&gt;</c>, <c>HEAD:&lt;old
    /// path&gt;</c>), none over <see cref="FileSizeLimit"/> and every size told, before anything is read. An image with
    /// no lines shows its two versions of that side. Throws like <see cref="ReadFileDiffAsync"/>. Any thread.
    /// </summary>
    private async Task<FileDiffDetail> ReadWipDiffAsync(
        FileChange file, DiffSide side, bool ignoresWhitespace, CancellationToken ct, bool ignoresSizeLimit)
    {
        GitRunner runner = _runner ?? throw new InvalidOperationException("git is not resolved yet");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
        CancellationToken token = linked.Token;
        string root = WorktreeRoot;
        Dictionary<string, string> env = await ReadEnvironmentAsync(root, token).ConfigureAwait(false);
        if (file.IsSubmodule)
            return new FileDiffDetail(FileDiffContent.Submodule, [], 0, ignoresWhitespace);
        if (await WipSizeAsync(runner, root, env, file, side, token).ConfigureAwait(false) is not { } bytes)
            return new FileDiffDetail(FileDiffContent.SizeUnknown, [], 0, ignoresWhitespace);
        bool image = ImageSniff.IsImagePath(file.Path);
        bool pastLimit = ignoresSizeLimit && !image;
        if (bytes > FileSizeLimit && !pastLimit)
            return new FileDiffDetail(image ? FileDiffContent.NoPreview : FileDiffContent.TooLarge, [], bytes, ignoresWhitespace);

        Language? language = LanguageTable.LanguageForPath(file.Path);
        if (side == DiffSide.Untracked)
        {
            byte[]? data = UntrackedBytes(root, file.Path, pastLimit ? Array.MaxLength : FileSizeLimit);
            token.ThrowIfCancellationRequested();
            if (data is null)
                return new FileDiffDetail(FileDiffContent.Unchanged, [], 0, ignoresWhitespace);
            // git's own test: a NUL in the first 8,000 bytes makes a file binary.
            if (Array.IndexOf(data, (byte)0, 0, Math.Min(data.Length, 8000)) < 0)
                return FileDiffDetail.Of([DiffSection.Untracked(file.Path, data, language)], ignoresWhitespace);
            if (!image)
                return new FileDiffDetail(FileDiffContent.Binary, [], 0, ignoresWhitespace);
            DecodedImage? decoded = await ImageDecode.DecodeAsync(data, (int)FileSizeLimit, token).ConfigureAwait(false);
            return decoded is null
                ? new FileDiffDetail(FileDiffContent.NoPreview, [], 0, ignoresWhitespace)
                : new FileDiffDetail(FileDiffContent.Images, [], 0, ignoresWhitespace,
                    [new ImageDiffSide(DiffSide.Untracked, null, decoded)]);
        }

        bool staged = side == DiffSide.Staged;
        List<string> paths = staged && file.OriginalPath is { } original ? [original, file.Path] : [file.Path];
        Task<IReadOnlyList<FileDiff>> diff = staged
            ? DiffReader.StagedAsync(runner, root, env, paths, null, ignoresWhitespace, token)
            : DiffReader.UnstagedAsync(runner, root, env, paths, null, ignoresWhitespace, token);
        Task<IReadOnlyList<FileDiff>> full = staged
            ? DiffReader.StagedAsync(runner, root, env, paths, DiffReader.FullFileContext, ignoresWhitespace, token)
            : DiffReader.UnstagedAsync(runner, root, env, paths, DiffReader.FullFileContext, ignoresWhitespace, token);
        IReadOnlyList<FileDiff>[] read = await Task.WhenAll(diff, full).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        DiffSection? section = DiffSection.Make(side, Pick(read[0], file), Pick(read[1], file), language);
        FileDiffDetail detail = FileDiffDetail.Of(section is null ? [] : [section], ignoresWhitespace);
        bool noLines = detail.Content == FileDiffContent.Binary
            || (detail.Content == FileDiffContent.Sections && detail.Sections.All(shown => shown.Rows.Count == 0));
        if (!noLines || !image)
            return detail;
        // Unstaged: the index's version, then the working tree's; staged: HEAD's (a rename's old path), then the index's.
        byte[]? before = staged
            ? await BlobAsync(runner, root, env, "HEAD", file.OriginalPath ?? file.Path, token).ConfigureAwait(false)
            : await BlobAsync(runner, root, env, ":0", file.Path, token).ConfigureAwait(false);
        byte[]? after = staged
            ? await BlobAsync(runner, root, env, ":0", file.Path, token).ConfigureAwait(false)
            : WorktreeBytes(root, file.Path);
        DecodedImage? beforeImage = await ImageDecode.DecodeAsync(before, (int)FileSizeLimit, token).ConfigureAwait(false);
        DecodedImage? afterImage = await ImageDecode.DecodeAsync(after, (int)FileSizeLimit, token).ConfigureAwait(false);
        return beforeImage is null && afterImage is null
            ? new FileDiffDetail(FileDiffContent.NoPreview, [], 0, ignoresWhitespace)
            : new FileDiffDetail(FileDiffContent.Images, [], 0, ignoresWhitespace, [new ImageDiffSide(side, beforeImage, afterImage)]);
    }

    /// <summary>
    /// The largest size of a working tree file on any side its diff reads (largestSize's <c>.wip</c> source, made
    /// stricter by <see cref="DiffSizeCheck"/>): the working tree entry (<see cref="WorktreeSize"/>: never a link's
    /// target, nothing below a linked folder), and for a tracked file its index version (<c>:0:&lt;path&gt;</c>) and
    /// HEAD's (<c>HEAD:&lt;path&gt;</c>, a rename's old path too); a side that does not exist counts as 0. An untracked
    /// folder (git lists a nested repo or, without <c>-uall</c>, a folder as <c>&lt;dir&gt;/</c>) counts as 0: it has no
    /// lines, and shows that there are no changes to show. Null when a size cannot be told: the diff is then not read.
    /// </summary>
    private static async Task<long?> WipSizeAsync(
        GitRunner runner, string root, Dictionary<string, string> env, FileChange file, DiffSide side, CancellationToken ct)
    {
        if (side == DiffSide.Untracked && IsUntrackedFolder(root, file.Path))
            return 0;
        if (WorktreeSize(root, file.Path) is not { } size)
            return null;
        if (side == DiffSide.Untracked)
            return size;
        var objects = new List<string> { ":0:" + file.Path, "HEAD:" + file.Path };
        if (file.OriginalPath is { } original)
            objects.Add("HEAD:" + original);
        if (DiffSizeCheck.Input(objects) is not { } input)
            return null;
        string output;
#if HISTQ_QA
        // Gate B1: only a blame read's flow is bound (QaToolStages.BindArmed); a diff's size check stamps nothing.
        QaToolStages.Stamp(QaToolStage.SizeCheckStart);
#endif
        try
        {
            output = (await runner.RunAsync(
                ["cat-file", "--batch-check=%(objecttype) %(objectsize)"], root, env, stdin: input, ct: ct)
                .ConfigureAwait(false)).Text;
        }
        catch (GitError)
        {
            return null;
        }
#if HISTQ_QA
        finally
        {
            QaToolStages.Stamp(QaToolStage.SizeCheckEnd);
        }
#endif

        return DiffSizeCheck.Largest(objects, output) is { } largest ? Math.Max(size, largest) : null;
    }

    /// <summary>An untracked entry that is a folder: listed with a final <c>/</c>, or a plain folder (not a link, nothing
    /// below a linked folder) inside the worktree.</summary>
    private static bool IsUntrackedFolder(string root, string relative)
    {
        if (relative.EndsWith('/'))
            return true;
        try
        {
            if (!RepoPath.IsSafe(relative) || RepoPath.IsBelowLink(root, relative))
                return false;
            var folder = new DirectoryInfo(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            return folder.Exists && folder.LinkTarget is null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or UndoError
                                          or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>An untracked file's bytes for its lines: a link leaf's target text (what git would stage, as on the
    /// Mac), else <see cref="WorktreeBytes"/>; null when it is missing, a folder, below a linked folder, not safe to
    /// read, over <paramref name="limit"/> bytes or unreadable.</summary>
    private static byte[]? UntrackedBytes(string root, string relative, long limit)
    {
        try
        {
            if (!RepoPath.IsSafe(relative) || RepoPath.IsBelowLink(root, relative))
                return null;
            string leaf = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (new FileInfo(leaf).LinkTarget is { } link)
                return System.Text.Encoding.UTF8.GetBytes(link);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or UndoError
                                          or ArgumentException or NotSupportedException)
        {
            return null;
        }

        return WorktreeBytes(root, relative, limit);
    }

    /// <summary>
    /// The versions of <paramref name="target"/>'s image, decoded (imageSides): a commit's change against its first
    /// parent (a rename's before at its old path; an added image has no before, a deleted one no after; a stash's
    /// untracked file only its untracked-files commit's), or a compare's base against its head or the working tree. A
    /// side without the file (a root commit, say) or that does not decode has no image; empty when neither has one.
    /// Each blob is read with the read environment, capped at <see cref="FileSizeLimit"/>
    /// (<see cref="BlobAsync"/>); the working tree's file through <see cref="WorktreeBytes"/>.
    /// </summary>
    private static async Task<IReadOnlyList<ImageDiffSide>> ImageSidesAsync(
        GitRunner runner, string root, Dictionary<string, string> env, FileTarget target, CancellationToken ct)
    {
        FileChange file = target.File;
        string oldPath = file.OriginalPath ?? file.Path;
        string? beforeRevision;
        string? afterRevision;
        bool afterWorktree = false;
        if (target.Compare is { } compare)
        {
            beforeRevision = file.Kind == FileChangeKind.Added ? null : compare.Base;
            afterRevision = file.Kind == FileChangeKind.Deleted ? null : compare.Head;
            afterWorktree = file.Kind != FileChangeKind.Deleted && compare.Head is null;
        }
        else if (file.Kind == FileChangeKind.Untracked)
        {
            beforeRevision = null;
            afterRevision = target.Commit + "^3";
        }
        else
        {
            beforeRevision = file.Kind == FileChangeKind.Added ? null : target.Commit + "^";
            afterRevision = file.Kind == FileChangeKind.Deleted ? null : target.Commit;
        }

        byte[]? before = beforeRevision is null
            ? null
            : await BlobAsync(runner, root, env, beforeRevision, oldPath, ct).ConfigureAwait(false);
        byte[]? after = afterWorktree
            ? WorktreeBytes(root, file.Path)
            : afterRevision is null
                ? null
                : await BlobAsync(runner, root, env, afterRevision, file.Path, ct).ConfigureAwait(false);
        DecodedImage? beforeImage = await ImageDecode.DecodeAsync(before, (int)FileSizeLimit, ct).ConfigureAwait(false);
        DecodedImage? afterImage = await ImageDecode.DecodeAsync(after, (int)FileSizeLimit, ct).ConfigureAwait(false);
        return beforeImage is null && afterImage is null ? [] : [new ImageDiffSide(DiffSide.Commit, beforeImage, afterImage)];
    }

    /// <summary>
    /// The bytes of <paramref name="path"/> at <paramref name="revision"/>, read with the read environment and never
    /// more than <see cref="FileSizeLimit"/>: <c>cat-file --batch-check</c> names the blob and its size first (anything
    /// but a blob, a size over the cap, or a name with a line break reads as none), then <c>cat-file blob</c> reads that
    /// object id (its content cannot change in between) with stdout capped at the same size, git killed past it. Null
    /// for no such object on that side, or when git fails. <paramref name="limit"/> raises the cap (Load Anyway of an
    /// unchanged file, <see cref="ReadUnchangedAsync"/>).
    /// </summary>
    private static async Task<byte[]?> BlobAsync(
        GitRunner runner, string root, Dictionary<string, string> env, string revision, string path, CancellationToken ct,
        long limit = FileSizeLimit)
    {
        if (DiffSizeCheck.Input([revision + ":" + path]) is not { } input)
            return null;
        try
        {
            string line = (await runner.RunAsync(
                ["cat-file", "--batch-check=%(objectname) %(objecttype) %(objectsize)"], root, env, stdin: input, ct: ct)
                .ConfigureAwait(false)).Text.TrimEnd('\n');
            string[] fields = line.Split(' ');
            if (fields.Length != 3 || fields[0].Length is not (40 or 64) || !GitOperations.IsObjectID(fields[0])
                || !string.Equals(fields[1], "blob", StringComparison.Ordinal)
                || !long.TryParse(fields[2], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out long size)
                || size > Math.Min(limit, Array.MaxLength))
            {
                return null;
            }

            byte[] data = (await runner.RunAsync(
                ["cat-file", "blob", fields[0]], root, env, maxStdoutBytes: (int)Math.Min(limit, Array.MaxLength), ct: ct)
                .ConfigureAwait(false)).Stdout;
            return data.Length == size ? data : null;
        }
        catch (GitError)
        {
            return null;
        }
    }

    /// <summary>The working tree file's bytes, read inside the worktree without following a link (none below a linked
    /// folder, a link leaf has no image) and never more than <paramref name="limit"/> bytes (default
    /// <see cref="FileSizeLimit"/>); null for anything else (missing, a folder, over the cap, not safe to read,
    /// unreadable).</summary>
    private static byte[]? WorktreeBytes(string root, string relative, long limit = FileSizeLimit)
    {
        try
        {
            if (!RepoPath.IsSafe(relative) || RepoPath.IsBelowLink(root, relative))
                return null;
            string leaf = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (new FileInfo(leaf).LinkTarget is not null)
                return null;
            string full = RepoPath.SafeFileForRead(root, relative);
            if (!File.Exists(full))
                return null;
            using var stream = new FileStream(
                full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            if (!stream.CanSeek || stream.Length > Math.Min(limit, Array.MaxLength))
                return null;
            // At most its length when opened (a file that grows meanwhile is cut there, and does not decode).
            var buffer = new byte[(int)stream.Length];
            int total = 0;
            int read;
            while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0)
                total += read;
            return total == buffer.Length ? buffer : buffer[..total];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or UndoError
                                          or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The diff of <paramref name="file"/> among <paramref name="diffs"/> (by its path or a rename's old
    /// path), else the first; null for none.</summary>
    private static FileDiff? Pick(IReadOnlyList<FileDiff> diffs, FileChange file) =>
        diffs.FirstOrDefault(diff => string.Equals(diff.Path, file.Path, StringComparison.Ordinal)
            || string.Equals(diff.OldPath, file.Path, StringComparison.Ordinal))
        ?? diffs.FirstOrDefault();

    /// <summary>
    /// The largest size of <paramref name="target"/>'s file on any side its diff reads (largestSize, made stricter by
    /// <see cref="DiffSizeCheck"/>): the diff reads both paths of a rename on both sides, so each path is checked at the
    /// commit and its first parent (a stash's untracked file: its untracked-files commit), or at a compare's head and
    /// base, or in the working tree (the entry itself, never a link's target) and at the base. A side that does not exist
    /// counts as 0. Null when a side's size cannot be told (git fails, an answer does not read as one, a side is not a
    /// file, such as a folder whose files the literal pathspec would also diff, a working tree path that is not safe to
    /// read, or a name with a line break): the diff is then not read. One <c>cat-file --batch-check</c> for every
    /// revision side. The working tree is checked, then read by git: a file that grows in between is read whole.
    /// </summary>
    private static async Task<long?> LargestSizeAsync(
        GitRunner runner, string root, Dictionary<string, string> env, FileTarget target, CancellationToken ct)
    {
        FileChange file = target.File;
        long size = 0;
        IReadOnlyList<string> objects;
        if (target.Compare is { } compare)
        {
            if (compare.Head is null)
            {
                foreach (string path in file.OriginalPath is { } original ? [file.Path, original] : new[] { file.Path })
                {
                    if (WorktreeSize(root, path) is not { } worktree)
                        return null;
                    size = Math.Max(size, worktree);
                }
            }

            objects = DiffSizeCheck.Objects(compare.Head, compare.Base, file.Path, file.OriginalPath);
        }
        else
        {
            objects = file.Kind == FileChangeKind.Untracked
                ? DiffSizeCheck.Objects(target.Commit + "^3", null, file.Path, null)
                : DiffSizeCheck.Objects(target.Commit, target.Commit + "^", file.Path, file.OriginalPath);
        }

        if (DiffSizeCheck.Input(objects) is not { } input)
            return null;
        string output;
        try
        {
            output = (await runner.RunAsync(
                ["cat-file", "--batch-check=%(objecttype) %(objectsize)"], root, env, stdin: input, ct: ct)
                .ConfigureAwait(false)).Text;
        }
        catch (GitError)
        {
            return null;
        }

        return DiffSizeCheck.Largest(objects, output) is { } largest ? Math.Max(size, largest) : null;
    }

    /// <summary>The working tree entry's size, read inside the worktree without following a link: a file's length
    /// (through <see cref="RepoPath.SafeFileForRead"/>), a symlink's target text length (git diffs the link itself, as
    /// on the Mac), 0 when it is missing; null when it is a folder, below a linked folder, not safe to read, or cannot
    /// be read.</summary>
    private static long? WorktreeSize(string root, string relative)
    {
        try
        {
            if (!RepoPath.IsSafe(relative) || RepoPath.IsBelowLink(root, relative))
                return null;
            string leaf = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (new FileInfo(leaf).LinkTarget is { } link)
                return System.Text.Encoding.UTF8.GetByteCount(link);
            string full = RepoPath.SafeFileForRead(root, relative);
            if (Directory.Exists(full))
                return null;
            var info = new FileInfo(full);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or UndoError
                                          or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// The files of commit <paramref name="hash"/> against its first parent (<c>diff-tree --raw</c>, whose modes tell a
    /// submodule; a root commit against the empty tree, a merge against its first parent). A stash also lists the files
    /// of its untracked-files commit (<paramref name="untracked"/>, <c>stash^3</c>) it does not already change, as
    /// untracked. Read as git writes it, field by field, bounded (<see cref="RawFileList"/>: its file, field and path
    /// character limits for both reads together, the files past them counted). Throws <see cref="ArgumentException"/>
    /// for a SHA that is not one, <see cref="GitError"/> when git fails, and <see cref="OperationCanceledException"/>
    /// when <paramref name="ct"/> is cancelled or the session is disposed (git is then killed). Any thread; only after
    /// the first rows (git is resolved by then).
    /// </summary>
    internal async Task<CommitFiles> ReadCommitFilesAsync(
        string hash, string? parent, string? untracked, CancellationToken ct)
    {
        if (!GitOperations.IsObjectID(hash) || (parent is not null && !GitOperations.IsObjectID(parent))
            || (untracked is not null && !GitOperations.IsObjectID(untracked)))
        {
            throw new ArgumentException($"{hash} is not a commit.", nameof(hash));
        }

        GitRunner runner = _runner ?? throw new InvalidOperationException("git is not resolved yet");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
        CancellationToken token = linked.Token;
        Dictionary<string, string> env = await ReadEnvironmentAsync(_path, token).ConfigureAwait(false);
        var list = new RawFileList();
        await ReadRawAsync(runner, CommitFilesArguments(hash, parent), env, list, token).ConfigureAwait(false);
        if (untracked is not null)
        {
            // The same list, so the stash's untracked files share its limits.
            list.StartUntracked();
            await ReadRawAsync(runner, CommitFilesArguments(untracked, null), env, list, token).ConfigureAwait(false);
        }

        return new CommitFiles(list.Files, list.Omitted, list.PathChars);
    }

    /// <summary>
    /// Every file of commit (or stash) <paramref name="hash"/>'s tree, the Files card's "View all files" (ported from
    /// readAllFiles and readTreeFiles, RepoSession.swift 6286-6311 at d4ecc67): <c>ls-tree -r -z --full-tree</c>, path
    /// order (ordinal); the files of <paramref name="changed"/> (the card's changed list) as they are there, a deleted one
    /// too, every other blob <see cref="FileChangeKind.Unchanged"/>. A submodule (no blob to show) is left out unless
    /// changed. Bounded as <see cref="RawFileList"/> is: a record read at most <see cref="RawFileList.MaxFieldBytes"/>
    /// long (a cut one is counted, never listed), at most <see cref="RawFileList.MaxFiles"/> files and
    /// <see cref="RawFileList.MaxPathChars"/> path characters in all; the files left out are counted in
    /// <see cref="CommitFiles.Omitted"/> with the changed list's own. Nothing is cached. Throws as
    /// <see cref="ReadCommitFilesAsync"/> does. Any thread; only after the first rows.
    /// </summary>
    internal async Task<CommitFiles> ReadAllFilesAsync(string hash, CommitFiles changed, CancellationToken ct)
    {
        if (!GitOperations.IsObjectID(hash))
            throw new ArgumentException($"{hash} is not a commit.", nameof(hash));
        GitRunner runner = _runner ?? throw new InvalidOperationException("git is not resolved yet");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
        CancellationToken token = linked.Token;
        Dictionary<string, string> env = await ReadEnvironmentAsync(_path, token).ConfigureAwait(false);
        var byPath = new Dictionary<string, FileChange>(StringComparer.Ordinal);
        foreach (FileChange file in changed.Files)
            byPath.TryAdd(file.Path, file);
        long chars = changed.PathChars;
        int omitted = changed.Omitted;
        bool full = false;
        // ls-tree takes no "--": after its tree every word is a path.
        await foreach (GitRunner.Line line in runner.StreamAsync(
            ["ls-tree", "-r", "-z", "--full-tree", "--end-of-options", hash], _path, env, delimiter: 0,
            maxLineBytes: RawFileList.MaxFieldBytes, ct: token).ConfigureAwait(false))
        {
            if (line.Source != GitRunner.LineSource.Stdout || line.Text.Length == 0)
                continue;
            // `<mode> SP <type> SP <object> TAB <path>`: a cut record's path is not the file's, so it is only counted.
            int tab = line.Text.IndexOf('\t', StringComparison.Ordinal);
            if (tab < 0 || line.Truncated)
            {
                omitted++;
                continue;
            }

            string[] fields = line.Text[..tab].Split(' ');
            string path = line.Text[(tab + 1)..];
            if (fields.Length < 2 || !string.Equals(fields[1], "blob", StringComparison.Ordinal) || byPath.ContainsKey(path))
                continue;
            full |= byPath.Count >= RawFileList.MaxFiles || chars + path.Length > RawFileList.MaxPathChars;
            if (full)
            {
                omitted++;
                continue;
            }

            chars += path.Length;
            byPath.Add(path, new FileChange(FileChangeKind.Unchanged, path));
        }

        token.ThrowIfCancellationRequested();
        List<FileChange> files = [.. byPath.Values];
        files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return new CommitFiles(files, omitted, chars);
    }

    /// <summary>
    /// The files that differ between <paramref name="compare"/>'s base and head (<c>diff-tree --raw</c>, renames found),
    /// or between its base and the working tree (<c>diff --raw</c>: untracked files are not part of it, and a submodule's
    /// own working tree is never looked into, as in the status read). Read as <see cref="ReadCommitFilesAsync"/> reads a
    /// commit's, with the same limits. Throws <see cref="ArgumentException"/> for a revision that is not a full SHA,
    /// <see cref="GitError"/> when git fails, and <see cref="OperationCanceledException"/> when <paramref name="ct"/> is
    /// cancelled or the session is disposed. Any thread; only after the first rows.
    /// </summary>
    internal async Task<CommitFiles> ReadCompareFilesAsync(CompareTarget compare, CancellationToken ct)
    {
        if (!GitOperations.IsObjectID(compare.Base) || (compare.Head is { } head && !GitOperations.IsObjectID(head)))
            throw new ArgumentException($"{compare.Base} is not a commit.", nameof(compare));

        GitRunner runner = _runner ?? throw new InvalidOperationException("git is not resolved yet");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
        CancellationToken token = linked.Token;
        Dictionary<string, string> env = await ReadEnvironmentAsync(_path, token).ConfigureAwait(false);
        var list = new RawFileList();
        List<string> args = compare.Head is { } other
            ? CommitFilesArguments(other, compare.Base)
            : WorkingTreeCompareArguments(compare.Base);
        await ReadRawAsync(runner, args, env, list, token).ConfigureAwait(false);
        return new CommitFiles(list.Files, list.Omitted, list.PathChars);
    }

    /// <summary>Reads git's <c>--raw -z</c> output into <paramref name="list"/> as it comes (no whole copy of it), each
    /// field cut at <see cref="RawFileList.MaxFieldBytes"/>. git's stderr (a warning such as diff.renameLimit's) is not
    /// part of the list; a failing git throws its <see cref="GitError"/> (with its stderr) when the stream ends.</summary>
    private async Task ReadRawAsync(
        GitRunner runner, List<string> args, Dictionary<string, string> env, RawFileList list, CancellationToken ct)
    {
        await foreach (GitRunner.Line line in runner.StreamAsync(
            args, _path, env, delimiter: 0, maxLineBytes: RawFileList.MaxFieldBytes, ct: ct).ConfigureAwait(false))
        {
            // Stdout only; an empty field (none between two NULs in this format) is skipped.
            if (line.Source != GitRunner.LineSource.Stdout || line.Text.Length == 0)
                continue;
            // Output that stops reading as a file list ends the read (git is killed).
            if (!list.Add(line.Text, line.Truncated))
                break;
        }
    }

    /// <summary>
    /// <c>diff-tree</c> of <paramref name="hash"/> against <paramref name="parent"/> (against the empty tree when null),
    /// recursive, NUL-separated, renames found. The format is pinned against the repo's config (no external diff, no
    /// textconv, root-relative paths), and the revisions go after <c>--end-of-options</c>. <c>--ignore-submodules=dirty</c>
    /// keeps git from reading a submodule's ignore rule in <c>.gitmodules</c>, so a broken one never fails a commit that
    /// moves a gitlink (its row and its pointer card stay readable).
    /// </summary>
    private static List<string> CommitFilesArguments(string hash, string? parent) =>
    [
        "diff-tree", "-r", "-z", "--raw", "-M", "--no-ext-diff", "--no-textconv", "--no-relative", "--no-commit-id",
        "--ignore-submodules=dirty",
        .. parent is null ? new[] { "--root", "--end-of-options", hash } : ["--end-of-options", parent, hash],
        "--",
    ];

    /// <summary>
    /// <c>diff</c> of the working tree against <paramref name="base"/> (untracked files are never part of it),
    /// recursive, NUL-separated, renames found, pinned as <see cref="CommitFilesArguments"/> is; a submodule's dirty
    /// working tree is not looked into. The revision goes after <c>--end-of-options</c>.
    /// </summary>
    private static List<string> WorkingTreeCompareArguments(string @base) =>
    [
        "diff", "-z", "--raw", "-M", "--no-color", "--no-ext-diff", "--no-textconv", "--no-relative",
        "--ignore-submodules=dirty", "--end-of-options", @base, "--",
    ];
}
