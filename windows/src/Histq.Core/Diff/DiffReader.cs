// Loads diffs (`git diff`, `git diff --cached`, `git diff-tree`) into FileDiffs, and a file's bytes at a revision
// (`git show`).
//
// Output is parsed as bytes. Hunk bodies are consumed by their `@@` line counts, so a removed line that reads `-- a/x`
// can never pass for a file header. The output format is pinned on the command line (no color, `a/` and `b/` prefixes,
// no relative paths, rename detection, literal pathspecs) because the repo's config could change it, and every loader
// passes `--no-ext-diff --no-textconv`, so a repo-configured `diff.external` or `diff.<driver>.textconv` never runs (the
// read environment disables them too and a read without these flags fails closed). Revisions go after
// `--end-of-options` and paths after `--`, so a revision or path that starts with `-` is never an option. Every load is
// a read: `env` is the read environment of `GitInvocation.ReadEnvironmentAsync` for the same folder. Ported from
// DiffModel.swift (162-606, the DiffReader enum) at fa39b0c.
using System.Text;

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
        LoadAsync(UnstagedArguments(paths ?? [], context, ignoringWhitespace), runner, cwd, env, ignoringWhitespace, ct);

    /// <summary>The index against HEAD (staged changes; against the empty tree on an unborn branch).</summary>
    public static Task<IReadOnlyList<FileDiff>> StagedAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, IReadOnlyList<string>? paths = null,
        int? context = null, bool ignoringWhitespace = false, CancellationToken ct = default) =>
        LoadAsync(StagedArguments(paths ?? [], context, ignoringWhitespace: ignoringWhitespace), runner, cwd, env,
            ignoringWhitespace, ct);

    /// <summary>
    /// A commit against its first parent (a root commit against the empty tree). A merge commit (and a stash) is diffed
    /// against its first parent too (<c>--diff-merges=first-parent</c>), so its files match the commit's file list: a
    /// combined diff (<c>--cc</c>) would drop every file the merge took from one side without edits.
    /// </summary>
    public static Task<IReadOnlyList<FileDiff>> CommitAsync(
        string revision, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        IReadOnlyList<string>? paths = null, int? context = null, bool ignoringWhitespace = false,
        CancellationToken ct = default) =>
        LoadAsync(CommitArguments(revision, paths ?? [], context, ignoringWhitespace), runner, cwd, env,
            ignoringWhitespace, ct);

    /// <summary>
    /// <paramref name="base"/> against <paramref name="head"/> (two commit-ishes), or against the working tree when
    /// <paramref name="head"/> is null. A worktree compare leaves untracked files out (<c>git diff &lt;base&gt;</c> only
    /// sees tracked ones). <paramref name="paths"/> takes a rename's both paths.
    /// </summary>
    public static Task<IReadOnlyList<FileDiff>> CompareAsync(
        string @base, string? head, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        IReadOnlyList<string>? paths = null, int? context = null, bool ignoringWhitespace = false,
        CancellationToken ct = default) =>
        LoadAsync(CompareArguments(@base, head, paths ?? [], context, ignoringWhitespace), runner, cwd, env,
            ignoringWhitespace, ct);

    /// <summary>
    /// The files <see cref="CompareAsync"/> diffs, as git's raw <c>--name-status -z</c> output (parsed like a commit's
    /// file list). Untracked files are not part of a worktree compare.
    /// </summary>
    public static async Task<byte[]> CompareFilesAsync(
        string @base, string? head, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default) =>
        (await RunAsync(CompareFilesArguments(@base, head), runner, cwd, env, ct).ConfigureAwait(false)).Stdout;

    /// <summary>
    /// The bytes of <paramref name="path"/> (root-relative) at <paramref name="revision"/>: a commit-ish such as a hash
    /// or <c>HEAD</c>, <c>""</c> for the index, or <c>":2"</c>/<c>":3"</c> for a conflict stage. Content is raw (no
    /// textconv, no filters).
    /// </summary>
    public static async Task<byte[]> FileAsync(
        string revision, string path, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default) =>
        (await RunAsync(FileArguments(revision, path), runner, cwd, env, ct).ConfigureAwait(false)).Stdout;

    /// <summary>
    /// A diff as patch text, with the same arguments as the parsed loaders (so the same hardening, and never <c>-w</c>):
    /// the AI prompts send the diff as text. Invalid UTF-8 shows as U+FFFD.
    /// </summary>
    public static async Task<string> PatchTextAsync(
        PatchSource source, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default)
    {
        var args = source switch
        {
            PatchSource.StagedSource => StagedArguments([], null),
            PatchSource.UnstagedSource => UnstagedArguments([], null),
            PatchSource.CommitSource commit => CommitArguments(commit.Revision, [], null),
            PatchSource.StagedAgainstParentSource =>
                StagedArguments([], null, await AmendBaseAsync(runner, cwd, env, ct).ConfigureAwait(false)),
            PatchSource.BranchSource branch => BranchArguments(branch.Base, branch.Head),
            _ => throw new ArgumentOutOfRangeException(nameof(source)),
        };
        return (await RunAsync(args, runner, cwd, env, ct).ConfigureAwait(false)).Text;
    }

    /// <summary>
    /// HEAD's parent as an object id, or the empty tree when HEAD has none (a root commit, or an unborn branch). The
    /// empty tree is hashed by git (empty stdin, no <c>-w</c>, so nothing is written) rather than hard-coded: its id
    /// differs in a SHA-256 repo.
    /// </summary>
    private static async Task<string> AmendBaseAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var parent = await runner.RunAsync(
            ["rev-parse", "-q", "--verify", "HEAD^^{commit}"], cwd, env, allowedExitCodes: [0, 1], ct: ct)
            .ConfigureAwait(false);
        var id = parent.ExitCode == 0
            ? parent.Text
            : (await runner.RunAsync(["hash-object", "-t", "tree", "--stdin"], cwd, env, ct: ct).ConfigureAwait(false))
            .Text;
        return id.Trim();
    }

    // Arguments.

    /// <summary>
    /// Pins the output format against the repo's config (<c>color.*</c>, <c>diff.noprefix</c>,
    /// <c>diff.mnemonicPrefix</c>, <c>diff.relative</c>, <c>diff.renames</c>).
    /// </summary>
    internal static IReadOnlyList<string> FormatOptions { get; } =
        ["--no-color", "--no-ext-diff", "--no-textconv", "--src-prefix=a/", "--dst-prefix=b/", "--no-relative", "-M"];

    internal static List<string> UnstagedArguments(
        IReadOnlyList<string> paths, int? context, bool ignoringWhitespace = false) =>
    [
        "--literal-pathspecs", "diff", .. FormatOptions, .. ContextOption(context),
        .. WhitespaceOption(ignoringWhitespace), "--ignore-submodules=dirty", "--", .. paths,
    ];

    /// <param name="base">The commit or tree to diff the index against (HEAD when null).</param>
    internal static List<string> StagedArguments(
        IReadOnlyList<string> paths, int? context, string? @base = null, bool ignoringWhitespace = false) =>
    [
        "--literal-pathspecs", "diff", "--cached", .. FormatOptions, .. ContextOption(context),
        .. WhitespaceOption(ignoringWhitespace), "--ignore-submodules=dirty",
        .. (@base is null ? [] : new[] { "--end-of-options", @base }), "--", .. paths,
    ];

    internal static List<string> CommitArguments(
        string revision, IReadOnlyList<string> paths, int? context, bool ignoringWhitespace = false) =>
    [
        // `-m --first-parent` would not do: diff-tree ignores `--first-parent` and prints every parent's diff.
        "--literal-pathspecs", "diff-tree", "-r", "-p", "--root", "--diff-merges=first-parent", "--no-commit-id",
        .. FormatOptions, .. ContextOption(context), .. WhitespaceOption(ignoringWhitespace),
        "--end-of-options", revision, "--", .. paths,
    ];

    /// <summary><paramref name="head"/> null passes <paramref name="base"/> only: git diffs it against the working tree.</summary>
    public static List<string> CompareArguments(
        string @base, string? head, IReadOnlyList<string> paths, int? context, bool ignoringWhitespace = false) =>
    [
        "--literal-pathspecs", "diff", .. FormatOptions, .. ContextOption(context),
        .. WhitespaceOption(ignoringWhitespace), "--end-of-options", @base, .. (head is null ? [] : new[] { head }),
        "--", .. paths,
    ];

    /// <summary><c>--no-relative</c> so the listed paths match <see cref="CompareAsync"/>'s paths when the repo sets <c>diff.relative</c>.</summary>
    public static List<string> CompareFilesArguments(string @base, string? head) =>
    [
        "diff", "--no-color", "--no-ext-diff", "--no-textconv", "--no-relative", "--name-status", "-z", "-M",
        "--end-of-options", @base, .. (head is null ? [] : new[] { head }), "--",
    ];

    /// <summary>Three dots: <paramref name="head"/> against its merge base with <paramref name="base"/>, so commits made on <paramref name="base"/> since do not show.</summary>
    internal static List<string> BranchArguments(string @base, string head) =>
    [
        "--literal-pathspecs", "diff", .. FormatOptions, "--ignore-submodules=dirty", "--end-of-options",
        $"{@base}...{head}", "--",
    ];

    internal static List<string> FileArguments(string revision, string path) =>
    [
        // `:0:<path>` for the index: `:<path>` would read a file named `2:notes.txt` as stage 2 of `notes.txt`.
        "show", "--no-ext-diff", "--no-textconv", "--end-of-options", $"{(revision.Length == 0 ? ":0" : revision)}:{path}",
    ];

    private static string[] ContextOption(int? context) =>
        context is int lines ? [$"-U{Math.Max(1, lines).ToString(System.Globalization.CultureInfo.InvariantCulture)}"] : [];

    /// <summary><c>-w</c>: every whitespace change ignored, inside a line and at its ends.</summary>
    private static string[] WhitespaceOption(bool ignoring) => ignoring ? ["-w"] : [];

    // Running.

    /// <summary><paramref name="ignoringWhitespace"/>: <paramref name="args"/> pass <c>-w</c>; the parsed files are marked so PatchBuilder refuses them.</summary>
    private static async Task<IReadOnlyList<FileDiff>> LoadAsync(
        IReadOnlyList<string> args, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        bool ignoringWhitespace, CancellationToken ct) =>
        Parse((await RunAsync(args, runner, cwd, env, ct).ConfigureAwait(false)).Stdout, ignoringWhitespace);

    /// <summary>Runs a read and turns a missing-object failure on a partial clone into <see cref="DiffReadError"/>.</summary>
    private static async Task<GitResult> RunAsync(
        IReadOnlyList<string> args, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct)
    {
        try
        {
            return await runner.RunAsync(args, cwd, env, ct: ct).ConfigureAwait(false);
        }
        catch (GitError error)
        {
            var tail = error.StderrTail;
            var lower = tail.ToLowerInvariant();
            if (lower.Contains("lazy fetching disabled", StringComparison.Ordinal)
                || lower.Contains("promisor remote", StringComparison.Ordinal))
            {
                throw DiffReadError.MissingObjects(tail);
            }

            // `git show` under GIT_NO_LAZY_FETCH only says `bad object <rev>:<path>`; a fetch can only help when the
            // repo has a promisor remote (otherwise it is corrupt, not partial).
            if ((lower.Contains("bad object", StringComparison.Ordinal)
                 || lower.Contains("missing blob", StringComparison.Ordinal)
                 || lower.Contains("unable to read", StringComparison.Ordinal))
                && await IsPartialCloneAsync(runner, cwd, env, ct).ConfigureAwait(false))
            {
                throw DiffReadError.MissingObjects(tail);
            }

            throw;
        }
    }

    /// <summary>Whether the repo is a partial clone; false when that cannot be told.</summary>
    private static async Task<bool> IsPartialCloneAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        try
        {
            var result = await runner.RunAsync(
                ["config", "--name-only", "--get-regexp", @"^(remote\..+\.promisor|extensions\.partialclone)$"], cwd, env,
                timeout: TimeSpan.FromSeconds(10), allowedExitCodes: [0, 1], ct: ct).ConfigureAwait(false);
            return result.ExitCode == 0;
        }
        catch (GitError)
        {
            return false;
        }
    }

    // Parsing.

    private static ReadOnlySpan<byte> DiffGit => "diff --git "u8;

    private static ReadOnlySpan<byte> DiffCC => "diff --cc "u8;

    private static ReadOnlySpan<byte> DiffCombined => "diff --combined "u8;

    private static ReadOnlySpan<byte> HunkMarker => "@@"u8;

    private static ReadOnlySpan<byte> BinaryFiles => "Binary files "u8;

    private static ReadOnlySpan<byte> BinaryPatch => "GIT binary patch"u8;

    private static ReadOnlySpan<byte> DiffWord => "diff "u8;

    /// <summary>Parses <c>git diff</c>/<c>git diff-tree -p</c>/<c>--cc</c> output.</summary>
    internal static IReadOnlyList<FileDiff> Parse(byte[] output, bool ignoringWhitespace = false)
    {
        var lines = Lines(output);
        var files = new List<FileDiff>();
        var index = 0;
        while (index < lines.Count)
        {
            var line = lines[index].Span;
            if (line.StartsWith(DiffGit) || line.StartsWith(DiffCC) || line.StartsWith(DiffCombined))
            {
                files.Add(ParseFile(lines, ref index, ignoringWhitespace));
            }
            else
            {
                index++;
            }
        }

        return files;
    }

    /// <summary>
    /// The hunks of a patch that has no file header, only <c>@@</c> hunks (a code host's per-file <c>patch</c>); lines
    /// before the first hunk header are skipped.
    /// </summary>
    internal static IReadOnlyList<DiffHunk> ParseHunks(byte[] patch)
    {
        var lines = Lines(patch);
        var hunks = new List<DiffHunk>();
        var index = 0;
        while (index < lines.Count)
        {
            if (!lines[index].Span.StartsWith(HunkMarker))
            {
                index++;
                continue;
            }

            var start = index;
            if (ParseHunk(lines, ref index) is not { } hunk)
            {
                break;
            }

            hunks.Add(hunk);
            // A header line that parsed to nothing would not move the index.
            if (index == start)
            {
                index++;
            }
        }

        return hunks;
    }

    /// <summary>The <c>\n</c>-separated lines of <paramref name="output"/> (empty ones kept), without a final empty one.</summary>
    private static List<ReadOnlyMemory<byte>> Lines(byte[] output)
    {
        var ranges = ReadParsing.Split(output.AsSpan(), (byte)'\n', omitEmpty: false);
        var lines = ranges.Select(range => (ReadOnlyMemory<byte>)output.AsMemory(range)).ToList();
        if (lines.Count > 0 && lines[^1].IsEmpty)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    /// <summary>Parses one file starting at its <c>diff ...</c> line and leaves <paramref name="index"/> on the line after it.</summary>
    private static FileDiff ParseFile(List<ReadOnlyMemory<byte>> lines, ref int index, bool ignoringWhitespace)
    {
        var first = lines[index].Span;
        var isCombined = !first.StartsWith(DiffGit);
        var header = new List<byte[]> { first.ToArray() };
        index++;

        byte[]? headerOld = null;
        byte[]? headerNew = null;
        if (isCombined)
        {
            var prefix = first.StartsWith(DiffCC) ? DiffCC.Length : DiffCombined.Length;
            headerNew = PathQuoting.Name(first[prefix..]);
            headerOld = headerNew;
        }
        else if (PathQuoting.GitHeaderNames(first[DiffGit.Length..]) is (byte[] oldName, byte[] newName))
        {
            (headerOld, headerNew) = (oldName, newName);
        }

        var change = FileDiffChange.Modified;
        string? oldMode = null;
        string? newMode = null;
        int? similarity = null;
        byte[]? minusName = null;
        byte[]? plusName = null;
        byte[]? renameFrom = null;
        byte[]? renameTo = null;
        var isBinary = false;

        while (index < lines.Count)
        {
            var line = lines[index].Span;
            if (line.StartsWith(HunkMarker) || line.StartsWith(DiffWord))
            {
                break;
            }

            if (line.StartsWith(BinaryFiles) || line.StartsWith(BinaryPatch))
            {
                isBinary = true;
                index++;
                // Skip a binary patch's base85 body up to the next file.
                while (index < lines.Count && !lines[index].Span.StartsWith(DiffWord))
                {
                    index++;
                }

                break;
            }

            header.Add(line.ToArray());
            index++;
            if (Rest(line, "old mode "u8, out var value))
            {
                oldMode = Encoding.UTF8.GetString(value);
            }
            else if (Rest(line, "new mode "u8, out value))
            {
                newMode = Encoding.UTF8.GetString(value);
            }
            else if (Rest(line, "new file mode "u8, out value))
            {
                change = FileDiffChange.Added;
                newMode = Encoding.UTF8.GetString(value);
            }
            else if (Rest(line, "deleted file mode "u8, out value))
            {
                change = FileDiffChange.Deleted;
                oldMode = Encoding.UTF8.GetString(value);
            }
            else if (Rest(line, "rename from "u8, out value) || Rest(line, "copy from "u8, out value))
            {
                change = line.StartsWith("rename"u8) ? FileDiffChange.Renamed : FileDiffChange.Copied;
                renameFrom = PathQuoting.Name(value);
            }
            else if (Rest(line, "rename to "u8, out value) || Rest(line, "copy to "u8, out value))
            {
                renameTo = PathQuoting.Name(value);
            }
            else if (Rest(line, "similarity index "u8, out value))
            {
                similarity = int.TryParse(
                    Encoding.UTF8.GetString(value).Trim('%'), System.Globalization.NumberStyles.AllowLeadingSign,
                    System.Globalization.CultureInfo.InvariantCulture, out var score)
                    ? score
                    : null;
            }
            else if (Rest(line, "--- "u8, out value))
            {
                minusName = PathQuoting.PatchName(value, "a/");
            }
            else if (Rest(line, "+++ "u8, out value))
            {
                plusName = PathQuoting.PatchName(value, "b/");
            }
        }

        var hunks = new List<DiffHunk>();
        while (!isBinary && index < lines.Count && lines[index].Span.StartsWith(HunkMarker))
        {
            var parsed = isCombined ? ParseCombinedHunk(lines, ref index) : ParseHunk(lines, ref index);
            if (parsed is null)
            {
                break;
            }

            hunks.Add(parsed);
        }

        // Paths: rename/copy lines, then `---`/`+++`, then the `diff` line (mode-only, binary, empty files).
        var oldPath = renameFrom ?? minusName ?? headerOld;
        var newPath = renameTo ?? plusName ?? headerNew;
        if (isCombined)
        {
            oldPath = headerOld;
            newPath = headerNew;
        }

        if (change == FileDiffChange.Added)
        {
            oldPath = null;
        }

        if (change == FileDiffChange.Deleted)
        {
            newPath = null;
        }

        return new FileDiff(
            change, oldPath, newPath, oldMode, newMode, similarity, isBinary, isCombined, ignoringWhitespace, hunks,
            header);
    }

    /// <summary><paramref name="line"/> after <paramref name="key"/> when it starts with it.</summary>
    private static bool Rest(ReadOnlySpan<byte> line, ReadOnlySpan<byte> key, out ReadOnlySpan<byte> rest)
    {
        rest = line.StartsWith(key) ? line[key.Length..] : default;
        return line.StartsWith(key);
    }

    /// <summary>
    /// A two-way hunk, read by its line counts. An empty line inside the body is a blank context line
    /// (<c>diff.suppressBlankEmpty</c>); <c>\</c> lines mark the previous line as having no final newline.
    /// </summary>
    private static DiffHunk? ParseHunk(List<ReadOnlyMemory<byte>> lines, ref int index)
    {
        if (HunkHeader.Parse(lines[index].Span, parents: 1) is not { } head)
        {
            return null;
        }

        index++;
        var old = head.Ranges[0];
        var @new = head.Ranges[1];
        var remainingOld = old.Count;
        var remainingNew = @new.Count;
        var oldLine = old.Start;
        var newLine = @new.Start;
        var body = new List<DiffLine>();
        while (index < lines.Count)
        {
            var line = lines[index].Span;
            if (!line.IsEmpty && line[0] == (byte)'\\')
            {
                MarkNoNewline(body);
                index++;
                continue;
            }

            if (remainingOld <= 0 && remainingNew <= 0)
            {
                break;
            }

            var content = line.IsEmpty ? [] : line[1..].ToArray();
            var prefix = line.IsEmpty ? (byte)' ' : line[0];
            if (prefix == (byte)' ')
            {
                if (remainingOld <= 0 || remainingNew <= 0)
                {
                    break;
                }

                body.Add(new DiffLine(DiffLineKind.Context, content, oldLine, newLine));
                oldLine++;
                newLine++;
                remainingOld--;
                remainingNew--;
            }
            else if (prefix == (byte)'-')
            {
                if (remainingOld <= 0)
                {
                    break;
                }

                body.Add(new DiffLine(DiffLineKind.Removed, content, oldLine, null));
                oldLine++;
                remainingOld--;
            }
            else if (prefix == (byte)'+')
            {
                if (remainingNew <= 0)
                {
                    break;
                }

                body.Add(new DiffLine(DiffLineKind.Added, content, null, newLine));
                newLine++;
                remainingNew--;
            }
            else
            {
                break;
            }

            index++;
        }

        return new DiffHunk(old.Start, old.Count, @new.Start, @new.Count, head.Section, body);
    }

    /// <summary>
    /// A combined hunk (<c>@@@ -a,b -c,d +e,f @@@</c>): one prefix column per parent. The body ends at the first line that
    /// does not start with a prefix column (the next hunk or file, whose lines start with <c>@</c> or <c>d</c>). The kind
    /// is removed when any column is <c>-</c>, added when any is <c>+</c>.
    /// </summary>
    private static DiffHunk? ParseCombinedHunk(List<ReadOnlyMemory<byte>> lines, ref int index)
    {
        var headLine = lines[index].Span;
        var atCount = 0;
        while (atCount < headLine.Length && headLine[atCount] == (byte)'@')
        {
            atCount++;
        }

        if (atCount < 3 || HunkHeader.Parse(headLine, parents: atCount - 1) is not { } head)
        {
            return null;
        }

        index++;
        var parents = atCount - 1;
        var oldLine = head.Ranges[0].Start;
        var newLine = head.Ranges[parents].Start;
        var body = new List<DiffLine>();
        while (index < lines.Count)
        {
            var line = lines[index].Span;
            if (!line.IsEmpty && line[0] == (byte)'\\')
            {
                MarkNoNewline(body);
                index++;
                continue;
            }

            if (line.Length < parents || line[..parents].IndexOfAnyExcept(" +-"u8) >= 0)
            {
                break;
            }

            var markers = line[..parents];
            var content = line[parents..].ToArray();
            var removed = markers.Contains((byte)'-');
            var kind = removed ? DiffLineKind.Removed
                : markers.Contains((byte)'+') ? DiffLineKind.Added : DiffLineKind.Context;
            // In the first parent: a `-` in its column, or a line of the result its column does not add.
            var inFirstParent = markers[0] == (byte)'-' || (!removed && markers[0] == (byte)' ');
            body.Add(new DiffLine(
                kind, content, inFirstParent ? oldLine : null, removed ? null : newLine,
                CombinedMarkers: Encoding.UTF8.GetString(markers)));
            if (inFirstParent)
            {
                oldLine++;
            }

            if (!removed)
            {
                newLine++;
            }

            index++;
        }

        var old = head.Ranges[0];
        var @new = head.Ranges[parents];
        return new DiffHunk(old.Start, old.Count, @new.Start, @new.Count, head.Section, body);
    }

    private static void MarkNoNewline(List<DiffLine> body)
    {
        if (body.Count > 0)
        {
            body[^1] = body[^1] with { NoNewlineAtEnd = true };
        }
    }
}
