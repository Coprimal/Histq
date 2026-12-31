// Loads diffs into FileDiffs, and a file's bytes at a revision. The Rust core (core/histq-core/src/diff/read.rs and
// parse.rs) runs git and parses its output; this makes the values of the result.
//
// Every load is a read: `env` is the read environment of `GitInvocation.ReadEnvironmentAsync` for the same folder. No
// external diff, textconv or filter of the repo runs, and a revision or a path is never taken for an option.
using System.Globalization;
using PackedRange = Histq.Core.LogReader.PackedRange;

namespace Histq.Core;

public static class DiffReader
{
    /// <summary>The context of a full-file diff: every line of the file (RepoSession.swift's <c>fullFileContext</c>).</summary>
    public const int FullFileContext = 10_000_000;

    /// <summary>
    /// Which diff <see cref="PatchTextAsync"/> reads: the same ones as <see cref="StagedAsync"/>,
    /// <see cref="UnstagedAsync"/> and <see cref="CommitAsync"/>, plus <see cref="StagedAgainstParent"/>, the index
    /// against HEAD's parent: what an amend would commit, so the last commit's changes and the staged ones together
    /// (against the empty tree when HEAD is a root commit); and <see cref="Branch"/>, what <c>Head</c> changed since it
    /// left <c>Base</c> (<c>&lt;base&gt;...&lt;head&gt;</c>, against their merge base), as a pull request shows it.
    /// </summary>
    public abstract record PatchSource
    {
        private PatchSource()
        {
        }

        public static PatchSource Staged { get; } = new StagedSource();

        public static PatchSource Unstaged { get; } = new UnstagedSource();

        public static PatchSource StagedAgainstParent { get; } = new StagedAgainstParentSource();

        public static PatchSource Commit(string revision) => new CommitSource(revision);

        public static PatchSource Branch(string @base, string head) => new BranchSource(@base, head);

        public sealed record StagedSource : PatchSource;

        public sealed record UnstagedSource : PatchSource;

        public sealed record StagedAgainstParentSource : PatchSource;

        public sealed record CommitSource(string Revision) : PatchSource;

        public sealed record BranchSource(string Base, string Head) : PatchSource;
    }

    /// <summary>
    /// The working tree against the index (unstaged changes). <paramref name="paths"/> limits the diff (literal,
    /// root-relative); <paramref name="context"/> sets the context lines (git's default 3 when null; at least 1, since
    /// git apply misplaces a context-free hunk; <see cref="FullFileContext"/> gives the full file);
    /// <paramref name="ignoringWhitespace"/> passes <c>-w</c> (a diff that only changed whitespace prints nothing; its
    /// hunks are for reading, not for building patches). Throws <see cref="GitError"/>, or <see cref="DiffReadError"/>
    /// on a partial clone.
    /// </summary>
    public static Task<IReadOnlyList<FileDiff>> UnstagedAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, IReadOnlyList<string>? paths = null,
        int? context = null, bool ignoringWhitespace = false, CancellationToken ct = default) =>
        LoadAsync("unstaged", paths, context, ignoringWhitespace, runner, cwd, env, ct);

    /// <summary>The index against HEAD (staged changes; against the empty tree on an unborn branch).</summary>
    public static Task<IReadOnlyList<FileDiff>> StagedAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, IReadOnlyList<string>? paths = null,
        int? context = null, bool ignoringWhitespace = false, CancellationToken ct = default) =>
        LoadAsync("staged", paths, context, ignoringWhitespace, runner, cwd, env, ct);

    /// <summary>
    /// A commit against its first parent (a root commit against the empty tree). A merge commit (and a stash) is diffed
    /// against its first parent too (<c>--diff-merges=first-parent</c>), so its files match the commit's file list: a
    /// combined diff (<c>--cc</c>) would drop every file the merge took from one side without edits.
    /// </summary>
    public static Task<IReadOnlyList<FileDiff>> CommitAsync(
        string revision, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        IReadOnlyList<string>? paths = null, int? context = null, bool ignoringWhitespace = false,
        CancellationToken ct = default) =>
        LoadAsync(new { commit = revision }, paths, context, ignoringWhitespace, runner, cwd, env, ct);

    /// <summary>
    /// <paramref name="base"/> against <paramref name="head"/> (two commit-ishes), or against the working tree when
    /// <paramref name="head"/> is null. A worktree compare leaves untracked files out (<c>git diff &lt;base&gt;</c> only
    /// sees tracked ones). <paramref name="paths"/> takes a rename's both paths.
    /// </summary>
    public static Task<IReadOnlyList<FileDiff>> CompareAsync(
        string @base, string? head, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        IReadOnlyList<string>? paths = null, int? context = null, bool ignoringWhitespace = false,
        CancellationToken ct = default) =>
        LoadAsync(
            new { compare = Compared(@base, head) }, paths, context, ignoringWhitespace, runner, cwd, env, ct);

    /// <summary>
    /// The files <see cref="CompareAsync"/> diffs, as git's raw <c>--name-status -z</c> output (parsed like a commit's
    /// file list). Untracked files are not part of a worktree compare.
    /// </summary>
    public static Task<byte[]> CompareFilesAsync(
        string @base, string? head, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default) =>
        RunAsync(
            "diff.compare_files", git => new Dictionary<string, object?>(Compared(@base, head)) { ["git"] = git },
            static reply => reply.Bytes.ToArray(), runner, cwd, env, ct);

    /// <summary>
    /// The bytes of <paramref name="path"/> (root-relative) at <paramref name="revision"/>: a commit-ish such as a hash
    /// or <c>HEAD</c>, <c>""</c> for the index, or <c>":2"</c>/<c>":3"</c> for a conflict stage. Content is raw (no
    /// textconv, no filters).
    /// </summary>
    public static Task<byte[]> FileAsync(
        string revision, string path, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default) =>
        RunAsync(
            "diff.file", git => new { git, revision, path }, static reply => reply.Bytes.ToArray(), runner, cwd, env, ct);

    /// <summary>
    /// A diff as patch text, as the parsed loaders read it (never with <c>-w</c>): the AI prompts send the diff as text.
    /// Invalid UTF-8 shows as U+FFFD.
    /// </summary>
    public static Task<string> PatchTextAsync(
        PatchSource source, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default)
    {
        object diff = source switch
        {
            PatchSource.StagedSource => "staged",
            PatchSource.UnstagedSource => "unstaged",
            PatchSource.StagedAgainstParentSource => "staged_against_parent",
            PatchSource.CommitSource commit => new { commit = commit.Revision },
            PatchSource.BranchSource branch => new { branch = new { @base = branch.Base, head = branch.Head } },
            _ => throw new ArgumentOutOfRangeException(nameof(source)),
        };
        return RunAsync(
            "diff.patch_text", git => new { git, source = diff }, static reply => reply.Text(0, reply.Bytes.Length),
            runner, cwd, env, ct);
    }

    // Arguments, for git commands that the app runs itself.

    /// <summary>
    /// Pins the output format against the repo's config (<c>color.*</c>, <c>diff.noprefix</c>,
    /// <c>diff.mnemonicPrefix</c>, <c>diff.relative</c>, <c>diff.renames</c>).
    /// </summary>
    internal static IReadOnlyList<string> FormatOptions { get; } =
        ["--no-color", "--no-ext-diff", "--no-textconv", "--src-prefix=a/", "--dst-prefix=b/", "--no-relative", "-M"];

    /// <summary>No command uses it any more; it goes with <see cref="FormatOptions"/>. <paramref name="head"/> null
    /// passes <paramref name="base"/> only: git diffs it against the working tree, but not a submodule's,
    /// where the filters of its own config would run.</summary>
    public static List<string> CompareArguments(
        string @base, string? head, IReadOnlyList<string> paths, int? context, bool ignoringWhitespace = false) =>
    [
        "--literal-pathspecs", "diff", .. FormatOptions,
        .. (context is int lines ? new[] { $"-U{Math.Max(1, lines).ToString(CultureInfo.InvariantCulture)}" } : []),
        .. (ignoringWhitespace ? new[] { "-w" } : []), .. (head is null ? new[] { "--ignore-submodules=dirty" } : []),
        "--end-of-options", @base, .. (head is null ? [] : new[] { head }), "--", .. paths,
    ];

    // Running.

    /// <summary>A dictionary, because a null head must be sent.</summary>
    private static Dictionary<string, object?> Compared(string @base, string? head) =>
        new() { ["base"] = @base, ["head"] = head };

    /// <param name="source">The <c>SOURCE</c> of histq_core.h.</param>
    private static Task<IReadOnlyList<FileDiff>> LoadAsync(
        object source, IReadOnlyList<string>? paths, int? context, bool ignoresWhitespace, GitRunner runner, string cwd,
        IReadOnlyDictionary<string, string> env, CancellationToken ct) =>
        RunAsync(
            "diff.read", git => new { git, source, paths, context, ignoresWhitespace }, Unpack, runner, cwd, env, ct);

    private static Task<T> RunAsync<T>(
        string name, Func<GitRunner.GitRequest, object> request, Func<CoreView, T> unpack, GitRunner runner, string cwd,
        IReadOnlyDictionary<string, string> env, CancellationToken ct) =>
        CoreReads.RunAsync(name, request, unpack, runner, cwd, env, ct, mapError: MapError);

    /// <summary>What the readers throw for an error of the core; null for one of git.</summary>
    internal static Exception? MapError(CoreException error) =>
        error.Kind == "missing_objects" ? DiffReadError.MissingObjects(error.Fields<MissingFields>().StderrTail) : null;

    private sealed record MissingFields(string StderrTail);

    // Parsing.

    /// <summary>The files of an output of <c>git diff</c>, <c>git diff-tree -p</c> or <c>git show</c>.</summary>
    internal static IReadOnlyList<FileDiff> Parse(byte[] output, bool ignoringWhitespace = false) =>
        NativeCore.Call(
            ignoringWhitespace ? """{"diff.parse":{"ignores_whitespace":true}}"""u8 : """{"diff.parse":{}}"""u8, output,
            Unpack);

    /// <summary>The hunks of a patch that has no file header, only <c>@@</c> hunks (a code host's per-file
    /// <c>patch</c>).</summary>
    internal static IReadOnlyList<DiffHunk> ParseHunks(byte[] patch) =>
        NativeCore.Call(
            """{"diff.parse_hunks":{}}"""u8, patch,
            static reply => UnpackHunks(reply, new PackedRange(PackedHeaderSize, reply.Read<int>(0))));

    private static IReadOnlyList<FileDiff> Unpack(CoreView reply)
    {
        var files = new FileDiff[reply.Read<int>(0)];
        for (var i = 0; i < files.Length; i++)
        {
            var file = reply.Read<PackedFile>(PackedHeaderSize + (i * PackedFile.Size));
            // The changes have the order of FileDiffChange.
            files[i] = new FileDiff(
                (FileDiffChange)file.Change, PathOrNull(reply, file.OldPath), PathOrNull(reply, file.NewPath),
                reply.TextOrNull(file.OldMode), reply.TextOrNull(file.NewMode),
                (file.Flags & 1) != 0 ? file.Similarity : null, isBinary: (file.Flags & 2) != 0,
                isCombined: (file.Flags & 4) != 0, ignoresWhitespace: (file.Flags & 8) != 0,
                UnpackHunks(reply, file.Hunks), Bytes(reply, file.Header));
        }

        return files;
    }

    private static DiffHunk[] UnpackHunks(CoreView reply, PackedRange range)
    {
        var hunks = new DiffHunk[range.Count];
        for (var i = 0; i < hunks.Length; i++)
        {
            var hunk = reply.Read<PackedHunk>(range.Start + (i * PackedHunk.Size));
            hunks[i] = new DiffHunk(
                hunk.OldStart, hunk.OldCount, hunk.NewStart, hunk.NewCount, reply.Text(hunk.Section),
                UnpackLines(reply, hunk.Lines, hunk.Columns));
        }

        return hunks;
    }

    private static DiffLine[] UnpackLines(CoreView reply, PackedRange range, int columns)
    {
        var lines = new DiffLine[range.Count];
        for (var i = 0; i < lines.Length; i++)
        {
            var line = reply.Read<PackedLine>(range.Start + (i * PackedLine.Size));
            // The kinds have the order of DiffLineKind.
            lines[i] = new DiffLine(
                (DiffLineKind)line.Kind, Bytes(reply, line.Content), (line.Flags & 1) != 0 ? line.OldLine : null,
                (line.Flags & 2) != 0 ? line.NewLine : null, NoNewlineAtEnd: (line.Flags & 4) != 0,
                columns == 0 ? null : reply.Text(line.Content.Start - columns, columns));
        }

        return lines;
    }

    private static byte[] Bytes(CoreView reply, PackedRange range) => reply.Bytes.Slice(range.Start, range.Count).ToArray();

    private static byte[]? PathOrNull(CoreView reply, PackedRange range) => range.Start == 0 ? null : Bytes(reply, range);

    /// <summary>What a <c>DIFF</c> and <c>HUNKS</c> of histq_core.h start with: the count of the files or hunks that
    /// follow, and a 0.</summary>
    internal const int PackedHeaderSize = 8;

    /// <summary>The <c>FILE</c> of a <c>DIFF</c>.</summary>
    internal readonly record struct PackedFile(
        PackedRange OldPath, PackedRange NewPath, PackedRange OldMode, PackedRange NewMode, PackedRange Header,
        PackedRange Hunks, int Similarity, int Change, uint Flags)
    {
        public const int Size = 60;
    }

    internal readonly record struct PackedHunk(
        int OldStart, int OldCount, int NewStart, int NewCount, PackedRange Section, PackedRange Lines, int Columns)
    {
        public const int Size = 36;
    }

    internal readonly record struct PackedLine(
        PackedRange Content, int OldLine, int NewLine, byte Kind, byte Flags, ushort Zero)
    {
        public const int Size = 20;
    }
}
