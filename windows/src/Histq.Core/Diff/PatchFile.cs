// Patch files: exports (one or several commits as a mail series, the working tree's changes, one file) and the read
// side of applying one (input validation and a preview of what it touches and whether it applies). The Rust core
// (core/histq-core/src/diff/patch_file.rs) checks the patches and runs git.
//
// Every command is a read: `env` is the read environment of `cwd`, and `cwd` must be the worktree's top level (`git
// apply` run from a subfolder silently skips the paths outside it). A patch is bytes end to end (LF kept, never decoded
// and re-encoded), and one to preview is untrusted input: Validate first.
using System.Globalization;
using System.Text.Json;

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
        try
        {
            var needsNewline = NativeCore.Call(
                """{"patch_file.validate":{}}"""u8, data, static reply => reply.Decode<ValidReply>().NeedsNewline);
            return needsNewline ? [.. data, (byte)'\n'] : data;
        }
        catch (CoreException error) when (ErrorOf(error) is { } refusal)
        {
            throw refusal;
        }
    }

    private sealed record ValidReply(bool NeedsNewline);

    /// <summary>The patch is a mail series (<c>format-patch</c> output): its first line is
    /// <c>From &lt;object id&gt; </c>.</summary>
    public static bool IsMailbox(byte[] data) => Mails(data).IsMailbox;

    /// <summary>The number of mails in a series (lines <c>From &lt;object id&gt; </c>).</summary>
    public static int MailCount(byte[] data) => Mails(data).MailCount;

    private static MailsReply Mails(byte[] data) =>
        NativeCore.Call("""{"patch_file.mails":{}}"""u8, data, static reply => reply.Decode<MailsReply>());

    private sealed record MailsReply(bool IsMailbox, int MailCount);

    // Exports.

    /// <summary>
    /// <paramref name="hashes"/> (in graph order, newest first) as a mail series, the oldest first as
    /// <c>[PATCH i/N]</c>, whether or not they follow each other. Merge commits are left out by git (the caller refuses
    /// them). Throws <see cref="GitOperationErrorKind.InvalidObjectID"/> for a hash that is not an object id.
    /// </summary>
    public static Task<byte[]> CommitsAsync(
        IReadOnlyList<string> hashes, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default) =>
        ExportAsync("patch_file.commits", git => new { git, hashes }, runner, cwd, env, ct, hashes);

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
    public static Task<byte[]> WorkingTreeAsync(
        WorkingTreePart part, IReadOnlyList<string> untracked, GitRunner runner, string cwd,
        IReadOnlyDictionary<string, string> env, CancellationToken ct = default) =>
        ExportAsync(
            "patch_file.working_tree", git => new { git, part = part.ToString().ToLowerInvariant(), untracked }, runner,
            cwd, env, ct);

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
    public static Task<byte[]> FileAsync(
        string path, string? originalPath, FileSource source, GitRunner runner, string cwd,
        IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        var hash = (source as FileSource.Commit)?.Hash;
        object change = source switch
        {
            FileSource.Unstaged => "unstaged",
            FileSource.Staged => "staged",
            FileSource.Untracked => "untracked",
            FileSource.Commit => new { commit = hash },
            _ => throw new ArgumentOutOfRangeException(nameof(source)),
        };
        // A dictionary, because a null must be sent.
        return ExportAsync(
            "patch_file.file", git => new Dictionary<string, object?>
            {
                ["git"] = git, ["path"] = path, ["original_path"] = originalPath, ["source"] = change,
            }, runner, cwd, env, ct, hash is null ? [] : [hash]);
    }

    /// <summary><paramref name="hashes"/>: those of the request, for the error that names one by its place.</summary>
    private static Task<byte[]> ExportAsync(
        string name, Func<GitRunner.GitRequest, object> request, GitRunner runner, string cwd,
        IReadOnlyDictionary<string, string> env, CancellationToken ct, IReadOnlyList<string>? hashes = null) =>
        CoreReads.RunAsync(
            name, request, static reply => reply.Bytes.ToArray(), runner, cwd, env, ct,
            mapError: error => error.Kind == "invalid_object_id"
                ? new GitOperationError(
                    GitOperationErrorKind.InvalidObjectID, hashes![error.Fields<InvalidFields>().Index])
                : ErrorOf(error));

    private sealed record InvalidFields(int Index);

    /// <summary>The core's error as one of this file; null for one of git.</summary>
    private static Exception? ErrorOf(CoreException error) => error.Kind switch
    {
        "patch_too_large" => new InputError(InputErrorKind.TooLarge),
        "not_text" => new InputError(InputErrorKind.NotText),
        "no_diff" => new InputError(InputErrorKind.NoDiff),
        "nothing_to_export" => new InputError(InputErrorKind.NothingToExport),
        // The merge drivers of the config, which a preview turns off.
        "listing_malformed" => new GitInvocation.ReadSafetyError(GitInvocation.ReadSafetyErrorKind.ConfigListingMalformed),
        _ => null,
    };

    // Preview.

    /// <summary>What <paramref name="data"/> (a validated patch) touches and whether it applies to the working tree. A
    /// path git could leave the worktree through (<see cref="RepoPath.IsBelowLink"/>) makes it
    /// <see cref="PatchPreview.Verdict.Fails"/>: git would look there before it refuses the path, and a look at a server
    /// sends the user's credentials to it. No merge driver of the config runs: a file that has one counts as a
    /// conflict.</summary>
    public static Task<PatchPreview> PreviewAsync(
        byte[] data, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default) =>
        CoreReads.RunAsync(
            "patch_file.preview",
            git => new { git, links = "refuse", pathRules = RepoPath.Rules(PathFlavor.Host) }, Unpack, runner, cwd, env,
            ct, bytes: data, mapError: ErrorOf);

    private static PatchPreview Unpack(CoreView reply)
    {
        var preview = reply.Decode<PreviewReply>();
        PatchPreview.Verdict verdict = preview.Verdict.ValueKind == JsonValueKind.Object
            ? new PatchPreview.Verdict.Fails(preview.Verdict.GetProperty("fails").GetString()!)
            : preview.Verdict.ValueEquals("clean") ? new PatchPreview.Verdict.Clean()
            : new PatchPreview.Verdict.ThreeWay();
        return new PatchPreview(preview.Files, verdict, preview.IsMailbox, preview.MailCount);
    }

    private sealed record PreviewReply(
        IReadOnlyList<PatchPreview.File> Files, JsonElement Verdict, bool IsMailbox, int MailCount);

    // Link guards.

    /// <summary>Every path <paramref name="patch"/> names, read as <c>git apply</c> reads it from the top level: each
    /// file's new path and then the old ones (a rename's or copy's source, a deleted file), raw, an empty one too, which
    /// the link guards refuse. Git looks at none of them. Decoded strictly: a path that is not UTF-8 (a quoted
    /// <c>"x\206/y"</c> in the patch) throws <see cref="GitOperationErrorKind.UnreadablePath"/>
    /// (<see cref="RepoPath.DecodeListed"/>).</summary>
    internal static async Task<List<string>> PathsAsync(
        byte[] patch, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env)
    {
        var listing = await CoreReads.RunAsync(
            "patch_file.paths", static git => new { git }, static reply => reply.Bytes.ToArray(), runner, cwd, env,
            CancellationToken.None, bytes: patch).ConfigureAwait(false);
        var paths = new List<string>();
        for (var rest = listing.AsMemory(); rest.Length > 0;)
        {
            var end = rest.Span.IndexOf((byte)0);
            paths.Add(RepoPath.DecodeListed(rest.Span[..end]));
            rest = rest[(end + 1)..];
        }

        return paths;
    }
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
