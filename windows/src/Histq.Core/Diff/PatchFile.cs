// Patch files: exports (one or several commits as a mail series, the working tree's changes, one file) and the read
// side of applying one (input validation and a preview of what it touches and whether it applies).
//
// Every command is a read: `env` is the read environment of `cwd`, and `cwd` must be the worktree's top level (`git
// apply` run from a subfolder silently skips the paths outside it). Exports pin the output format with
// DiffReader.FormatOptions (no external diff, no textconv, no color, `a/`/`b/` prefixes, no relative paths) and pass
// `--binary`, so binary changes apply too; mail exports also override the user's `format.*` config (no cover letter,
// base, sign-off, threading, attachment or signature). Revisions go after `--end-of-options`, paths after `--` with
// `--literal-pathspecs`. A patch is bytes end to end (LF kept, never decoded and re-encoded). A patch to preview is
// untrusted input: Validate first, then it only ever goes to git on stdin, never with `--unsafe-paths`, `--directory`
// or `--reject`.
//
// Ported from PatchFile.swift at 888c259 (whole). Deviation: NumstatPaths (every path of `apply --numstat -z`, decoded
// strictly) is new here, for the link guards of GitOperations.Patch.cs.
using System.Globalization;
using System.Text;

namespace Histq.Core;

public static class PatchFile
{
    /// <summary>The largest patch accepted (20 MB). The app checks a file's size against it before reading it.</summary>
    public const int MaxBytes = 20 * 1024 * 1024;

    /// <summary>Why a patch was refused or not made.</summary>
    public enum InputErrorKind
    {
        /// <summary>Larger than <see cref="MaxBytes"/>.</summary>
        TooLarge,

        /// <summary>Holds NUL bytes, so it is not a text patch.</summary>
        NotText,

        /// <summary>Has no <c>diff --git</c> line and no <c>---</c>/<c>+++</c> pair.</summary>
        NoDiff,

        /// <summary>The export came out empty (no changes, or a merge commit, which <c>format-patch</c> skips).</summary>
        NothingToExport,
    }

    /// <summary>A patch refused or not made; the message is a sentence for the UI. Equal when the kinds are.</summary>
    public sealed class InputError(InputErrorKind kind) : Exception(MessageFor(kind)), IEquatable<InputError>
    {
        public InputErrorKind Kind { get; } = kind;

        public bool Equals(InputError? other) => other is not null && Kind == other.Kind;

        public override bool Equals(object? obj) => Equals(obj as InputError);

        public override int GetHashCode() => Kind.GetHashCode();

        private static string MessageFor(InputErrorKind kind) => kind switch
        {
            InputErrorKind.TooLarge =>
                string.Create(CultureInfo.InvariantCulture, $"The patch is larger than {MaxBytes / 1024 / 1024} MB."),
            InputErrorKind.NotText => "This is not a text patch.",
            InputErrorKind.NoDiff => "This text has no diff in it.",
            _ => "There are no changes to put in a patch.",
        };
    }

    // Input.

    /// <summary>
    /// <paramref name="data"/> checked as a patch to apply: at most <see cref="MaxBytes"/>, no NUL byte, a
    /// <c>diff --git</c> line or a <c>---</c> line followed by a <c>+++</c> line. Returned with a final newline added
    /// when it lacks one (git reads a patch without it as corrupt). Throws <see cref="InputError"/>.
    /// </summary>
    public static byte[] Validate(byte[] data)
    {
        if (data.Length > MaxBytes)
        {
            throw new InputError(InputErrorKind.TooLarge);
        }

        if (Array.IndexOf(data, (byte)0) >= 0)
        {
            throw new InputError(InputErrorKind.NotText);
        }

        if (!HasDiffHeader(data))
        {
            throw new InputError(InputErrorKind.NoDiff);
        }

        return data.Length > 0 && data[^1] == Newline ? data : [.. data, Newline];
    }

    /// <summary>The patch is a mail series (<c>format-patch</c> output): its first line is
    /// <c>From &lt;object id&gt; </c>.</summary>
    public static bool IsMailbox(byte[] data) => IsMailStart(Lines(data).FirstOrDefault());

    /// <summary>The number of mails in a series (lines <c>From &lt;object id&gt; </c>).</summary>
    public static int MailCount(byte[] data) => Lines(data).Count(IsMailStart);

    // Exports.

    /// <summary>
    /// <paramref name="hashes"/> as a mail series. One commit is <c>format-patch -1</c>; several go in the order given
    /// (graph order, newest first) with <c>--no-walk=unsorted</c>, which outputs them oldest first as
    /// <c>[PATCH i/N]</c>, whether or not they follow each other. Merge commits are left out by git (the caller refuses
    /// them). Throws <see cref="GitOperationErrorKind.InvalidObjectID"/> for a hash that is not an object id.
    /// </summary>
    public static async Task<byte[]> CommitsAsync(
        IReadOnlyList<string> hashes, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default)
    {
        if (hashes.Count == 0)
        {
            throw new InputError(InputErrorKind.NothingToExport);
        }

        if (hashes.FirstOrDefault(hash => !GitOperations.IsObjectID(hash)) is { } invalid)
        {
            throw new GitOperationError(GitOperationErrorKind.InvalidObjectID, invalid);
        }

        // A single revision without `-1` would read as `<rev>..HEAD`.
        string[] range = hashes.Count == 1 ? ["-1"] : ["--no-walk=unsorted"];
        string[] args =
        [
            "format-patch", "--stdout", "--binary", .. MailOptions, .. DiffReader.FormatOptions, .. range,
            "--end-of-options", .. hashes,
        ];
        return NonEmpty((await runner.RunAsync(args, cwd, env, ct: ct).ConfigureAwait(false)).Stdout);
    }

    /// <summary>Which working tree changes <see cref="WorkingTreeAsync"/> exports.</summary>
    public enum WorkingTreePart
    {
        /// <summary>The working tree against the index, plus the untracked files.</summary>
        Unstaged,

        /// <summary>The index against HEAD.</summary>
        Staged,

        /// <summary>The working tree against HEAD (against the empty tree on an unborn branch), plus the untracked
        /// files.</summary>
        All,
    }

    /// <summary>The working tree's <paramref name="part"/> as a patch. <paramref name="untracked"/> (top-level relative
    /// paths) are added as new files for <see cref="WorkingTreePart.Unstaged"/> and <see cref="WorkingTreePart.All"/>.</summary>
    public static async Task<byte[]> WorkingTreeAsync(
        WorkingTreePart part, IReadOnlyList<string> untracked, GitRunner runner, string cwd,
        IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        string[] side = part switch
        {
            WorkingTreePart.Staged => ["--cached"],
            WorkingTreePart.All => ["--end-of-options", await HeadOrEmptyTreeAsync(runner, cwd, env, ct).ConfigureAwait(false)],
            _ => [],
        };
        var patch = new List<byte>(
            (await runner.RunAsync([.. DiffArguments, .. side, "--"], cwd, env, ct: ct).ConfigureAwait(false)).Stdout);
        if (part != WorkingTreePart.Staged)
        {
            foreach (var path in untracked)
            {
                patch.AddRange(await UntrackedDiffAsync(path, runner, cwd, env, ct).ConfigureAwait(false));
            }
        }

        return NonEmpty([.. patch]);
    }

    /// <summary>Where <see cref="FileAsync"/> takes a file's change from.</summary>
    public abstract record FileSource
    {
        private FileSource()
        {
        }

        public sealed record Unstaged : FileSource;

        public sealed record Staged : FileSource;

        public sealed record Untracked : FileSource;

        /// <summary>The change the commit <paramref name="Hash"/> made, as a mail with its message.</summary>
        public sealed record Commit(string Hash) : FileSource;
    }

    /// <summary>One file's change as a patch; <paramref name="originalPath"/> is a rename's old path (both are
    /// top-level relative).</summary>
    public static async Task<byte[]> FileAsync(
        string path, string? originalPath, FileSource source, GitRunner runner, string cwd,
        IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        string[] paths = originalPath is null ? [path] : [originalPath, path];
        string[] args;
        switch (source)
        {
            case FileSource.Unstaged:
                args = [.. DiffArguments, "--", .. paths];
                break;
            case FileSource.Staged:
                args = [.. DiffArguments, "--cached", "--", .. paths];
                break;
            case FileSource.Untracked:
                return await UntrackedDiffAsync(path, runner, cwd, env, ct).ConfigureAwait(false);
            case FileSource.Commit commit:
                if (!GitOperations.IsObjectID(commit.Hash))
                {
                    throw new GitOperationError(GitOperationErrorKind.InvalidObjectID, commit.Hash);
                }

                // `--no-walk`: with a path, `-1` alone walks back to the last commit that touched it.
                args =
                [
                    "--literal-pathspecs", "format-patch", "-1", "--no-walk", "--stdout", "--binary", .. MailOptions,
                    .. DiffReader.FormatOptions, "--end-of-options", commit.Hash, "--", .. paths,
                ];
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(source));
        }

        return NonEmpty((await runner.RunAsync(args, cwd, env, ct: ct).ConfigureAwait(false)).Stdout);
    }

    // Preview.

    /// <summary>What <paramref name="data"/> (a validated patch) touches and whether it applies to the working
    /// tree.</summary>
    public static async Task<PatchPreview> PreviewAsync(
        byte[] data, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        var numstat = await runner.RunAsync(["apply", "--numstat", "-z"], cwd, env, data, ct: ct).ConfigureAwait(false);
        // `--whitespace=nowarn` as GitOperations.ApplyPatchToWorkingTreeAsync, so a repo's `apply.whitespace` gives the
        // same verdict as the real apply. A plain check alone decides "clean": `--3way --check` passes even when the
        // real apply conflicts.
        string[] check = ["apply", "--check", "--whitespace=nowarn"];
        var plain = await runner.RunAsync(check, cwd, env, data, allowedExitCodes: [0, 1], ct: ct).ConfigureAwait(false);
        PatchPreview.Verdict verdict;
        if (plain.ExitCode == 0)
        {
            verdict = new PatchPreview.Verdict.Clean();
        }
        else
        {
            var threeWay = await runner.RunAsync([.. check, "--3way"], cwd, env, data, allowedExitCodes: [0, 1], ct: ct)
                .ConfigureAwait(false);
            // The plain check's reason first: the 3-way one often starts with "lacks the necessary blob" and "Falling
            // back to direct application" before the real error.
            var tail = plain.StderrTail.Trim();
            verdict = threeWay.ExitCode == 0
                ? new PatchPreview.Verdict.ThreeWay()
                : new PatchPreview.Verdict.Fails(tail.Length == 0 ? threeWay.StderrTail.Trim() : tail);
        }

        return new PatchPreview(Files(numstat.Stdout), verdict, IsMailbox(data), MailCount(data));
    }

    // Helpers.

    private const byte Newline = (byte)'\n';

    /// <summary>Overrides <c>format.coverLetter</c>, <c>format.useAutoBase</c>, <c>format.signOff</c>,
    /// <c>format.thread</c>, <c>format.attach</c> and <c>format.signature</c>: a cover letter would count as a mail and
    /// stop <c>am</c>, an auto base fails with no upstream.</summary>
    private static readonly string[] MailOptions =
        ["--no-cover-letter", "--no-base", "--no-signoff", "--no-thread", "--no-attach", "--no-signature"];

    private static readonly string[] DiffArguments =
        ["--literal-pathspecs", "diff", .. DiffReader.FormatOptions, "--binary", "--ignore-submodules=dirty"];

    /// <summary>The lines of <paramref name="data"/> split at LF (a CR stays on its line).</summary>
    private static IEnumerable<ArraySegment<byte>> Lines(byte[] data)
    {
        var start = 0;
        for (var index = 0; index <= data.Length; index++)
        {
            if (index == data.Length || data[index] == Newline)
            {
                yield return new ArraySegment<byte>(data, start, index - start);
                start = index + 1;
            }
        }
    }

    private static bool StartsWith(ArraySegment<byte> line, ReadOnlySpan<byte> prefix) =>
        line.Count >= prefix.Length && line.AsSpan(0, prefix.Length).SequenceEqual(prefix);

    private static bool HasDiffHeader(byte[] data)
    {
        var previous = default(ArraySegment<byte>);
        foreach (var line in Lines(data))
        {
            if (StartsWith(line, "diff --git "u8) || (StartsWith(line, "+++ "u8) && StartsWith(previous, "--- "u8)))
            {
                return true;
            }

            previous = line;
        }

        return false;
    }

    /// <summary><c>From </c> then 40 to 64 lowercase hex digits (an object id) then a space.</summary>
    private static bool IsMailStart(ArraySegment<byte> line)
    {
        if (!StartsWith(line, "From "u8))
        {
            return false;
        }

        var rest = line.AsSpan(5);
        var hex = 0;
        while (hex < rest.Length && rest[hex] is >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f')
        {
            hex++;
        }

        return hex is >= 40 and <= 64 && hex < rest.Length && rest[hex] == (byte)' ';
    }

    private static byte[] NonEmpty(byte[] patch) =>
        patch.Length > 0 ? patch : throw new InputError(InputErrorKind.NothingToExport);

    /// <summary>HEAD's commit, or the empty tree on an unborn branch (hashed by git, so it fits a SHA-256 repo).</summary>
    private static async Task<string> HeadOrEmptyTreeAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var head = await runner.RunAsync(
            ["rev-parse", "-q", "--verify", "HEAD^{commit}"], cwd, env, allowedExitCodes: [0, 1], ct: ct)
            .ConfigureAwait(false);
        var id = head.ExitCode == 0
            ? head.Text
            : (await runner.RunAsync(["hash-object", "-t", "tree", "--stdin"], cwd, env, [], ct: ct).ConfigureAwait(false)).Text;
        return id.Trim();
    }

    /// <summary>An untracked file as a new-file patch (<c>diff --no-index</c> against <c>/dev/null</c>, which Git for
    /// Windows takes too; run from the top level, its headers carry the top-level relative path). Exit 1 means
    /// "differs", and also "cannot read the path" with no output, which throws.</summary>
    private static async Task<byte[]> UntrackedDiffAsync(
        string path, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var result = await runner.RunAsync(
            ["diff", "--no-index", .. DiffReader.FormatOptions, "--binary", "--", "/dev/null", path], cwd, env,
            allowedExitCodes: [0, 1], ct: ct).ConfigureAwait(false);
        return result.Stdout.Length > 0 ? result.Stdout : throw GitError.Other(result.ExitCode, result.StderrTail);
    }

    /// <summary>
    /// <c>apply --numstat -z</c> records (<c>added\tdeleted\tpath\0</c>, <c>-\t-\t</c> for a binary file; the form
    /// with an empty path field followed by <c>old\0new\0</c> is read too), one per file and patch, summed by path in
    /// first-seen order.
    /// </summary>
    internal static IReadOnlyList<PatchPreview.File> Files(byte[] numstat)
    {
        var files = new List<PatchPreview.File>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (added, deleted, path) in Records(numstat))
        {
            var file = new PatchPreview.File(path, added ?? 0, deleted ?? 0, added is null || deleted is null);
            if (index.TryGetValue(path, out var at))
            {
                var seen = files[at];
                files[at] = seen with
                {
                    Additions = seen.Additions + file.Additions,
                    Deletions = seen.Deletions + file.Deletions,
                    IsBinary = seen.IsBinary || file.IsBinary,
                };
            }
            else
            {
                index[path] = files.Count;
                files.Add(file);
            }
        }

        return files;
    }

    /// <summary>The path field of every <c>apply --numstat -z</c> record (raw, top-level relative, an empty one too, which
    /// the link guards refuse): what the link guards check. <c>apply</c> prints one path per file, a rename's new one,
    /// so its old one comes from the same listing of <c>apply -R</c>. Decoded strictly: a path that is not UTF-8 (a
    /// quoted <c>"x\206/y"</c> in the patch) throws <see cref="GitOperationErrorKind.UnreadablePath"/>
    /// (<see cref="RepoPath.DecodeListed"/>).</summary>
    internal static List<string> NumstatPaths(byte[] numstat)
    {
        var paths = new List<string>();
        ReadOnlySpan<byte> rest = numstat;
        while (rest.Length > 0)
        {
            var end = rest.IndexOf((byte)0);
            var record = end < 0 ? rest : rest[..end];
            rest = end < 0 ? [] : rest[(end + 1)..];
            // `<added>\t<deleted>\t<path>`: the path is the rest, decoded strictly (a guard must read the name git writes).
            var first = record.IndexOf((byte)'\t');
            var second = first < 0 ? -1 : record[(first + 1)..].IndexOf((byte)'\t');
            if (second >= 0)
            {
                paths.Add(RepoPath.DecodeListed(record[(first + second + 2)..]));
            }
        }

        return paths;
    }

    private static IEnumerable<(int? Added, int? Deleted, string Path)> Records(byte[] numstat)
    {
        var fields = new Queue<string>(Encoding.UTF8.GetString(numstat).Split('\0'));
        while (fields.TryDequeue(out var record))
        {
            var parts = record.Split('\t', 3);
            if (parts.Length != 3)
            {
                continue;
            }

            var name = parts[2];
            if (name.Length == 0)
            {
                _ = fields.TryDequeue(out _);
                name = fields.TryDequeue(out var renamed) ? renamed : "";
            }

            yield return (Count(parts[0]), Count(parts[1]), name);
        }
    }

    private static int? Count(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
}

/// <summary>What a patch would do: the files it touches and whether it applies to the working tree.</summary>
/// <param name="Files">In patch order, each file once (summed over a series).</param>
/// <param name="Result">Whether it applies (the Mac's <c>verdict</c>).</param>
/// <param name="IsMailbox">A mail series (<c>format-patch</c> output), which can also be applied as commits.</param>
/// <param name="MailCount">The number of mails (0 for a plain diff).</param>
public sealed record PatchPreview(
    IReadOnlyList<PatchPreview.File> Files, PatchPreview.Verdict Result, bool IsMailbox, int MailCount)
{
    /// <summary>One file of the patch.</summary>
    /// <param name="Path">Top-level relative, raw; a rename's new path.</param>
    public sealed record File(string Path, int Additions, int Deletions, bool IsBinary);

    /// <summary>Whether the patch applies to the working tree.</summary>
    public abstract record Verdict
    {
        private Verdict()
        {
        }

        /// <summary><c>git apply</c> applies it as it is.</summary>
        public sealed record Clean : Verdict;

        /// <summary>Only a 3-way merge applies it (the result may still conflict).</summary>
        public sealed record ThreeWay : Verdict;

        /// <summary>It does not apply; git's message (redacted, raw otherwise: sanitize it to show it).</summary>
        public sealed record Fails(string Message) : Verdict;
    }

    public bool Equals(PatchPreview? other) =>
        other is not null && Files.SequenceEqual(other.Files) && Result == other.Result && IsMailbox == other.IsMailbox
        && MailCount == other.MailCount;

    public override int GetHashCode() => HashCode.Combine(Files.Count, Result, IsMailbox, MailCount);
}
