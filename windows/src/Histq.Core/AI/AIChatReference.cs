// What a chat message can point at (commits, working changes, a file of a commit, a branch, a pull request) and the
// hidden context it resolves to. The chip label is UI only; the resolved text is data blocks with fixed app labels
// (`AIPrompts.DataBlocks`) and fixed app notes, so paths, branch names, commit messages and PR text only ever sit inside
// a block. Nothing is read when a reference is attached: `ResolveAsync` runs at send, with the read environment.
// Ported from AIChatReference.swift at ee39bcc. Its JSON is the Mac's: a flat object with a "kind" key and the case's
// fields (`hashes`, `staged`, `hash`, `path`, `name`, `base`, `number`, `title`, `body`, `head`).
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Histq.Core;

[JsonConverter(typeof(AIChatReferenceJsonConverter))]
public abstract record AIChatReference
{
    private AIChatReference()
    {
    }

    /// <summary>Commits by object id, in the order given.</summary>
    public sealed record Commits(IReadOnlyList<string> Hashes) : AIChatReference
    {
        public bool Equals(Commits? other) =>
            other is not null && Hashes.SequenceEqual(other.Hashes, StringComparer.Ordinal);

        public override int GetHashCode() => Hashes.Count;
    }

    /// <summary>The staged changes, or the unstaged ones.</summary>
    public sealed record Wip(bool Staged) : AIChatReference;

    /// <summary>One file's changes in one commit (<paramref name="Path"/> root-relative).</summary>
    public sealed record FileInCommit(string Hash, string Path) : AIChatReference;

    /// <summary>What branch <paramref name="Name"/> changed since it left <paramref name="Base"/> (both commit-ishes the
    /// app chose, such as <c>refs/heads/feature-x</c> and <c>refs/remotes/origin/main</c>), as a pull request shows
    /// it.</summary>
    public sealed record Branch(string Name, string Base) : AIChatReference;

    /// <summary>A pull request: its title and description from the hosting model at click; <paramref name="Base"/> and
    /// <paramref name="Head"/> are local ref names the app chose (the core does not know the remote). Nothing is fetched:
    /// when either ref is missing, only the description is sent, with a note.</summary>
    public sealed record PullRequest(int Number, string Title, string Body, string Base, string Head) : AIChatReference;

    /// <summary>The chip shown in the chat (UI only, never sent).</summary>
    public string Label => this switch
    {
        Commits commits => commits.Hashes.Count == 1
            ? "Commit " + AIPrompts.CharacterPrefix(commits.Hashes[0], 7)
            : $"{commits.Hashes.Count} commits",
        Wip wip => wip.Staged ? "Staged changes" : "Unstaged changes",
        FileInCommit file => AIPrompts.CharacterPrefix(file.Hash, 7) + " · "
                             + (file.Path.Split('/', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } parts
                                 ? parts[^1]
                                 : file.Path),
        Branch branch => $"{ShortName(branch.Name)} vs {ShortName(branch.Base)}",
        PullRequest pull => $"PR #{pull.Number}",
        _ => throw new InvalidOperationException(),
    };

    /// <summary><paramref name="reference"/> without <c>refs/heads/</c> or <c>refs/remotes/</c> (the app passes full ref
    /// names, so a tag of the same name never wins): <c>refs/remotes/origin/main</c> shows as <c>origin/main</c>.</summary>
    private static string ShortName(string reference)
    {
        foreach (var prefix in new[] { "refs/heads/", "refs/remotes/" })
        {
            if (reference.StartsWith(prefix, StringComparison.Ordinal))
                return reference[prefix.Length..];
        }

        return reference;
    }

    // MARK: - Resolving

    /// <summary>The bytes a diff block needs besides its text (app line, BEGIN and END lines, separator), with room to
    /// spare.</summary>
    internal const int BlockReserve = 256;

    /// <summary>A diff gets at least this many bytes, else it is left out with a note.</summary>
    internal const int MinDiffShare = 512;

    /// <summary>A reference is read only when at least this many bytes of the total are left.</summary>
    internal const int MinRoom = 1_024;

    /// <summary>Kept free of the total for the closing note of <see cref="ResolveAsync"/>.</summary>
    internal const int NoteReserve = 128;

    /// <summary>
    /// The hidden context of <paramref name="references"/>: data blocks only (the caller adds any task rules before it).
    /// Diffs are read with <see cref="DiffReader.PatchTextAsync"/> in <paramref name="cwd"/> with <paramref name="env"/>
    /// (the read environment, no profile), filtered with <paramref name="ignore"/> (<see cref="AIPrompts.Filtered"/>),
    /// each reference's diffs cut to <paramref name="budget"/> together (<see cref="AIPrompts.Budgeted"/>), and the whole
    /// text is at most 2 × <paramref name="budget"/> UTF-8 bytes: a reference that no longer fits is left out and counted
    /// in a closing note. <c>HasData</c> is false when no reference read gave a diff or a commit message, PR title or PR
    /// description (only notes and names, such as empty diffs or a branch with nothing past its base), so the caller
    /// sends nothing; <c>AllIgnored</c> is true when <c>.aiignore</c> left out every file of some diff read (the caller
    /// then says so instead of "no changes"). Throws <see cref="AIChatReferenceError"/> for a hash that is not an object
    /// id, and <see cref="GitError"/> when git fails. <paramref name="ignore"/> is the <c>.aiignore</c> whose
    /// <see cref="AIIgnore.Digest"/> the caller stores with it.
    /// </summary>
    public static async Task<(string Text, bool HasData, bool AllIgnored)> ResolveAsync(
        IReadOnlyList<AIChatReference> references, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        AIIgnore? ignore, int budget = AIPrompts.DiffBudget, Func<string>? token = null, CancellationToken ct = default)
    {
        var total = 2 * budget - NoteReserve;
        var output = new List<string>();
        var used = 0;
        var leftOut = 0;
        var hasData = false;
        var allIgnored = false;
        foreach (var reference in references)
        {
            var room = total - used;
            if (room < MinRoom)
            {
                leftOut++;
                continue;
            }

            var parts = await reference.PartsAsync(runner, cwd, env, ignore, Math.Min(room, budget), ct)
                .ConfigureAwait(false);
            var text = Render(parts, room, budget, token);
            if (text.Length == 0)
                continue;
            output.Add(text);
            used += AIPrompts.Utf8(text) + 1;
            hasData = hasData || parts.Any(part => part.HasData);
            allIgnored = allIgnored || parts.Any(part => part is Part.Ignored);
        }

        if (leftOut > 0)
            output.Add($"[Histq: {leftOut} more references left out to fit the size limit]\n");
        return (string.Join("\n", output), hasData, allIgnored);
    }

    /// <summary>One piece of a resolved reference: a data block, a diff (budgeted at render), a fixed app note, or the
    /// fixed note that <c>.aiignore</c> left out every file of a diff.</summary>
    internal abstract record Part
    {
        private Part()
        {
        }

        public sealed record Block(AIDataLabel Label, string Text) : Part;

        public sealed record Diff(AIDataLabel Label, string Text) : Part;

        public sealed record Note(string Text) : Part;

        public sealed record Ignored(string Text) : Part;

        /// <summary>A diff, or a non-empty commit message, PR title or PR description: names and paths alone are no
        /// data.</summary>
        public bool HasData => this switch
        {
            Diff => true,
            Block block => block.Label is AIDataLabel.CommitMessage or AIDataLabel.PrTitle or AIDataLabel.PrDescription
                           && !AIPrompts.IsBlank(block.Text),
            _ => false,
        };
    }

    private async Task<List<Part>> PartsAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, AIIgnore? ignore, int limit,
        CancellationToken ct)
    {
        Task<string> Patch(DiffReader.PatchSource source) => DiffReader.PatchTextAsync(source, runner, cwd, env, ct);
        switch (this)
        {
            case Commits commits:
            {
                if (!commits.Hashes.All(GitOperations.IsObjectID))
                    throw new AIChatReferenceError();
                if (commits.Hashes.Count == 0)
                    return [];
                // Each commit read needs room for its message, two block wrappers and some diff, so a long selection
                // stops early.
                var count = Math.Min(commits.Hashes.Count, Math.Max(1, limit / (4 * MinDiffShare)));
                var messageBytes = limit / (2 * count);
                var parts = new List<Part>();
                foreach (var hash in commits.Hashes.Take(count))
                {
                    var message = (await runner.RunAsync(
                        ["log", "-1", "--no-show-signature", "--format=%B", "--end-of-options", hash, "--"], cwd, env,
                        ct: ct).ConfigureAwait(false)).Text;
                    parts.Add(new Part.Block(AIDataLabel.CommitMessage, PrefixBytes(
                        AIPrompts.CharacterPrefix(message, AIPrompts.MaxMessageCharacters), messageBytes)));
                    parts.Add(DiffPart(AIDataLabel.CommitDiff,
                        await Patch(DiffReader.PatchSource.Commit(hash)).ConfigureAwait(false), ignore));
                }

                if (commits.Hashes.Count > count)
                {
                    parts.Add(new Part.Note(
                        $"[Histq: {commits.Hashes.Count - count} more commits left out to fit the size limit]"));
                }

                return parts;
            }
            case Wip wip:
                return
                [
                    DiffPart(wip.Staged ? AIDataLabel.StagedDiff : AIDataLabel.UnstagedDiff,
                        await Patch(wip.Staged ? DiffReader.PatchSource.Staged : DiffReader.PatchSource.Unstaged)
                            .ConfigureAwait(false), ignore),
                ];
            case FileInCommit file:
            {
                if (!GitOperations.IsObjectID(file.Hash))
                    throw new AIChatReferenceError();
                // The path itself is left out too, as `Filtered` drops an ignored file's header. Windows: so is a
                // path git never writes (`\`, `./`, `/`, `.` or `..` folders, a drive), and one an ignored folder
                // name matches from any of its folders on, as `DroppingIgnoredLines` reads one, with the same bounded
                // work: a path too costly to read that way is left out too (fail closed).
                var leftOut = new Part.Ignored("[Histq: this file is left out by .aiignore]");
                if (ignore is not null
                    && (ignore.Matches(file.Path) || !IsGitPath(file.Path)
                        || AIPrompts.NamesIgnored(file.Path.Split('/', '\\'), ignore,
                            budget: new AIPrompts.WorkBudget(AIPrompts.MaxLineWork))))
                {
                    return [leftOut];
                }

                var patch = await Patch(DiffReader.PatchSource.Commit(file.Hash)).ConfigureAwait(false);
                var diff = new StringBuilder();
                foreach (var (lines, _) in AIPrompts.SplitFiles(patch))
                {
                    var paths = AIPrompts.FilePaths(lines);
                    if (!paths.Contains(file.Path, StringComparer.Ordinal))
                        continue;
                    // A rename from an ignored path: not even the new path is sent.
                    if (ignore is not null && paths.Any(path => ignore.Matches(path)))
                        return [leftOut];
                    foreach (var line in lines)
                        diff.Append(line).Append('\n');
                }

                return
                [
                    new Part.Block(AIDataLabel.FilePath, AIPrompts.CharacterPrefix(file.Path, AIPrompts.MaxHeaderCharacters)),
                    diff.Length == 0
                        ? new Part.Note("[Histq: this file has no changes in this commit]")
                        : DiffPart(AIDataLabel.FileDiff, diff.ToString(), ignore),
                ];
            }
            case Branch branch:
            {
                var parts = new List<Part>
                {
                    new Part.Block(AIDataLabel.BranchName,
                        AIPrompts.CharacterPrefix(branch.Name, AIPrompts.MaxHeaderCharacters)),
                    new Part.Block(AIDataLabel.BaseBranchName,
                        AIPrompts.CharacterPrefix(branch.Base, AIPrompts.MaxHeaderCharacters)),
                };
                if (await CommitIdAsync(branch.Name, runner, cwd, env, ct).ConfigureAwait(false) is { } head
                    && await CommitIdAsync(branch.Base, runner, cwd, env, ct).ConfigureAwait(false) is { } baseId)
                {
                    parts.Add(DiffPart(AIDataLabel.BranchDiff,
                        await Patch(DiffReader.PatchSource.Branch(baseId, head)).ConfigureAwait(false), ignore));
                }
                else
                {
                    parts.Add(new Part.Note(
                        "[Histq: the branch or its base is not in this repository, so its diff is left out]"));
                }

                return parts;
            }
            case PullRequest pull:
            {
                var parts = new List<Part>
                {
                    new Part.Block(AIDataLabel.PrTitle, AIPrompts.CharacterPrefix(pull.Title, AIPrompts.MaxHeaderCharacters)),
                    new Part.Block(AIDataLabel.PrDescription, PrefixBytes(
                        AIPrompts.CharacterPrefix(pull.Body, AIPrompts.MaxMessageCharacters), limit / 4)),
                    new Part.Block(AIDataLabel.BranchName,
                        AIPrompts.CharacterPrefix(pull.Head, AIPrompts.MaxHeaderCharacters)),
                    new Part.Block(AIDataLabel.BaseBranchName,
                        AIPrompts.CharacterPrefix(pull.Base, AIPrompts.MaxHeaderCharacters)),
                };
                if (await CommitIdAsync(pull.Head, runner, cwd, env, ct).ConfigureAwait(false) is { } headId
                    && await CommitIdAsync(pull.Base, runner, cwd, env, ct).ConfigureAwait(false) is { } baseId)
                {
                    parts.Add(DiffPart(AIDataLabel.BranchDiff,
                        await Patch(DiffReader.PatchSource.Branch(baseId, headId)).ConfigureAwait(false), ignore));
                }
                else
                {
                    parts.Add(new Part.Note(
                        "[Histq: the pull request's branches are not in this repository, so only its description is sent]"));
                }

                return parts;
            }
            default:
                throw new InvalidOperationException();
        }
    }

    /// <summary>Whether <paramref name="path"/> is written as git writes a repo path: <c>/</c>-separated, relative,
    /// without <c>\</c>, a drive or <c>.</c> and <c>..</c> folders.</summary>
    private static bool IsGitPath(string path) =>
        !path.Contains('\\', StringComparison.Ordinal) && !path.StartsWith('/')
        && !(path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0]))
        && path.Split('/').All(part => part is not ("." or ".."));

    /// <summary><paramref name="diff"/> filtered with <paramref name="ignore"/>; an empty diff becomes a note, and so does
    /// one whose every file <paramref name="ignore"/> leaves out (<see cref="Part.Ignored"/>).</summary>
    private static Part DiffPart(AIDataLabel label, string diff, AIIgnore? ignore)
    {
        if (diff.Length == 0)
            return new Part.Note("[Histq: no changes]");
        return AIPrompts.FilteredUnlessAllIgnored(diff, ignore) is { } kept
            ? new Part.Diff(label, kept)
            : new Part.Ignored("[Histq: every changed file is left out by .aiignore]");
    }

    /// <summary><paramref name="reference"/> as a commit id, or null when it names no commit.
    /// <c>--end-of-options</c> keeps a name starting with <c>-</c> from being read as an option; <c>^{commit}</c> refuses
    /// anything that is not a commit (a <c>rev:path</c> blob).</summary>
    private static async Task<string?> CommitIdAsync(
        string reference, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        if (reference.Length == 0)
            return null;
        var result = await runner.RunAsync(
            ["rev-parse", "-q", "--verify", "--end-of-options", reference + "^{commit}"], cwd, env,
            allowedExitCodes: [0, 1], ct: ct).ConfigureAwait(false);
        var id = result.Text.Trim();
        return result.ExitCode == 0 && GitOperations.IsObjectID(id) ? id : null;
    }

    /// <summary><paramref name="parts"/> rendered: data blocks and notes, a blank line between them. The diffs share what
    /// the other parts leave of <paramref name="room"/>, each at most <paramref name="budget"/> together; a share under
    /// <see cref="MinDiffShare"/> leaves the diff out with a note. The result is cut to <paramref name="room"/> bytes
    /// (<see cref="AIChatHistory.Cut"/>, which never leaves a block open).</summary>
    internal static string Render(IReadOnlyList<Part> parts, int room, int budget, Func<string>? token)
    {
        var rendered = parts.Select(part => part switch
        {
            Part.Block block => AIPrompts.DataBlocks([new AIDataBlock(block.Label, block.Text)], token),
            Part.Note note => note.Text + "\n",
            Part.Ignored ignored => ignored.Text + "\n",
            _ => null,
        }).ToList();
        var fixedBytes = rendered.Sum(text => (text is null ? 0 : AIPrompts.Utf8(text)) + 1);
        var diffs = parts.Count(part => part is Part.Diff);
        var share = diffs == 0 ? 0 : Math.Min(budget, room - fixedBytes - diffs * BlockReserve) / diffs;
        for (var index = 0; index < parts.Count; index++)
        {
            if (parts[index] is not Part.Diff diff)
                continue;
            rendered[index] = share < MinDiffShare
                ? "[Histq: this diff was left out to fit the size limit]\n"
                : AIPrompts.DataBlocks([new AIDataBlock(diff.Label, AIPrompts.Budgeted(diff.Text, share))], token);
        }

        return AIChatHistory.Cut(string.Join("\n", rendered.OfType<string>()), room);
    }

    /// <summary>The start of <paramref name="text"/> in at most <paramref name="bytes"/> UTF-8 bytes, cut between
    /// characters.</summary>
    private static string PrefixBytes(string text, int bytes)
    {
        var used = 0;
        var end = 0;
        while (end < text.Length)
        {
            var length = System.Globalization.StringInfo.GetNextTextElementLength(text, end);
            var size = Encoding.UTF8.GetByteCount(text.AsSpan(end, length));
            if (used + size > bytes)
                break;
            used += size;
            end += length;
        }

        return text[..end];
    }
}

/// <summary>A commit reference whose hash is not an object id.</summary>
public sealed class AIChatReferenceError() : Exception("A referenced commit is not valid.");

/// <summary>Reads and writes an <see cref="AIChatReference"/> as the Mac's JSON: a flat object with a <c>kind</c> key.
/// An unknown kind (from a later build), a missing field or a wrong type throws, so the caller decodes a list of
/// references leniently, element by element, and drops just that one.</summary>
internal sealed class AIChatReferenceJsonConverter : JsonConverter<AIChatReference>
{
    public override AIChatReference Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var json = JsonElement.ParseValue(ref reader);
        if (json.ValueKind != JsonValueKind.Object)
            throw new JsonException("A chat reference is an object.");
        return String(json, "kind") switch
        {
            "commits" => new AIChatReference.Commits(Hashes(json)),
            "wip" => new AIChatReference.Wip(Field(json, "staged").ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new JsonException("A chat reference's staged is not a Bool."),
            }),
            "fileInCommit" => new AIChatReference.FileInCommit(String(json, "hash"), String(json, "path")),
            "branch" => new AIChatReference.Branch(String(json, "name"), String(json, "base")),
            "pullRequest" => new AIChatReference.PullRequest(
                Field(json, "number") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var value)
                    ? value
                    : throw new JsonException("A chat reference's number is not an Int."),
                String(json, "title"), String(json, "body"), String(json, "base"), String(json, "head")),
            var kind => throw new JsonException($"Unknown chat reference kind: {kind}"),
        };
    }

    public override void Write(Utf8JsonWriter writer, AIChatReference value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        switch (value)
        {
            case AIChatReference.Commits commits:
                writer.WriteString("kind", "commits");
                writer.WriteStartArray("hashes");
                foreach (var hash in commits.Hashes)
                    writer.WriteStringValue(hash);
                writer.WriteEndArray();
                break;
            case AIChatReference.Wip wip:
                writer.WriteString("kind", "wip");
                writer.WriteBoolean("staged", wip.Staged);
                break;
            case AIChatReference.FileInCommit file:
                writer.WriteString("kind", "fileInCommit");
                writer.WriteString("hash", file.Hash);
                writer.WriteString("path", file.Path);
                break;
            case AIChatReference.Branch branch:
                writer.WriteString("kind", "branch");
                writer.WriteString("name", branch.Name);
                writer.WriteString("base", branch.Base);
                break;
            case AIChatReference.PullRequest pull:
                writer.WriteString("kind", "pullRequest");
                writer.WriteNumber("number", pull.Number);
                writer.WriteString("title", pull.Title);
                writer.WriteString("body", pull.Body);
                writer.WriteString("base", pull.Base);
                writer.WriteString("head", pull.Head);
                break;
        }

        writer.WriteEndObject();
    }

    private static JsonElement Field(JsonElement json, string key) =>
        json.TryGetProperty(key, out var field) ? field : throw new JsonException($"A chat reference has no {key}.");

    private static string String(JsonElement json, string key) =>
        Field(json, key) is { ValueKind: JsonValueKind.String } field
            ? field.GetString()!
            : throw new JsonException($"A chat reference's {key} is not a String.");

    private static List<string> Hashes(JsonElement json) =>
        Field(json, "hashes") is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray().Select(hash => hash.ValueKind == JsonValueKind.String
                ? hash.GetString()!
                : throw new JsonException("A chat reference's hashes hold a non-String.")).ToList()
            : throw new JsonException("A chat reference's hashes are not an Array.");
}

/// <summary>The messages sent for a chat's next turn. Ported from AIConversation.swift at ee39bcc (AIChatHistory:
/// <c>restOmitted</c>, <c>blockCutNote</c>, <c>cut</c>, <c>prefix</c>, <c>parts</c>, <c>lines</c>, <c>content</c>):
/// the part the references and the conflict seed need now; the rest of AIChatHistory comes with AIConversation.cs (M9
/// task 5.1).</summary>
public static partial class AIChatHistory
{
    internal const string RestOmitted = "(rest of the context omitted)";

    internal const string BlockCutNote = "[Histq: the rest of this data was left out to fit the size budget]\n";

    /// <summary>A piece of a context: text, or a closed data block.</summary>
    private abstract record Part
    {
        private Part()
        {
        }

        public sealed record Text(string Value) : Part;

        /// <summary>The app line naming the token and the BEGIN line; the data; the END line.</summary>
        public sealed record Block(string Header, string Inner, string End) : Part;

        public string Rendered => this switch
        {
            Text text => text.Value,
            Block block => block.Header + block.Inner + block.End,
            _ => "",
        };
    }

    /// <summary><paramref name="context"/> cut to at most <paramref name="limit"/> UTF-8 bytes: its parts in order while
    /// they fit whole; then the first data block that does not fit keeps the start of its text (at a line end when there
    /// is one) and a note, and its END line; then a closing note. Text outside a closed block is kept whole or not at
    /// all, so the result never opens a block it does not close.</summary>
    internal static string Cut(string context, int limit)
    {
        if (AIPrompts.Utf8(context) <= limit)
            return context;
        // One byte more for the line end the kept text may need before the closing note.
        var budget = limit - AIPrompts.Utf8(RestOmitted) - 1;
        if (budget < 0)
            return "";
        var output = new StringBuilder();
        var used = 0;
        foreach (var part in Parts(context))
        {
            var whole = part.Rendered;
            var size = AIPrompts.Utf8(whole);
            if (used + size <= budget)
            {
                output.Append(whole);
                used += size;
                continue;
            }

            if (part is Part.Block block)
            {
                // One byte more for the line end the cut text may need before the note.
                var room = budget - used - AIPrompts.Utf8(block.Header) - AIPrompts.Utf8(block.End)
                           - AIPrompts.Utf8(BlockCutNote) - 1;
                if (room > 0)
                {
                    var kept = Prefix(block.Inner, room);
                    if (kept.Length > 0 && !kept.EndsWith('\n'))
                        kept += "\n";
                    output.Append(block.Header).Append(kept).Append(BlockCutNote).Append(block.End);
                }
            }

            break;
        }

        if (output.Length > 0 && output[^1] != '\n')
            output.Append('\n');
        return output.Append(RestOmitted).ToString();
    }

    /// <summary>The start of <paramref name="text"/> in at most <paramref name="bytes"/> UTF-8 bytes, cut after its last
    /// line end when it has one.</summary>
    internal static string Prefix(string text, int bytes)
    {
        var used = 0;
        var end = 0;
        while (end < text.Length)
        {
            var length = System.Globalization.StringInfo.GetNextTextElementLength(text, end);
            var size = Encoding.UTF8.GetByteCount(text.AsSpan(end, length));
            if (used + size > bytes)
                break;
            used += size;
            end += length;
        }

        var newline = text.AsSpan(0, end).LastIndexOf('\n');
        return newline >= 0 ? text[..(newline + 1)] : text[..end];
    }

    /// <summary><paramref name="context"/> split into text and closed data blocks. A block starts at a
    /// "BEGIN DATA &lt;token&gt;" line and ends at the first line that is exactly "END DATA &lt;token&gt;" with the same
    /// token, so a forged line inside the data changes nothing; the app line right before the BEGIN line that names the
    /// token belongs to the block. A BEGIN line with no matching END stays text.</summary>
    private static List<Part> Parts(string context)
    {
        var lines = AIPrompts.LinesKeepingBreaks(context);
        var parts = new List<Part>();
        var pending = new List<string>();
        var index = 0;
        while (index < lines.Count)
        {
            var line = Content(lines[index]);
            var endIndex = -1;
            string token = "";
            if (line.StartsWith("BEGIN DATA ", StringComparison.Ordinal))
            {
                token = line["BEGIN DATA ".Length..];
                if (token.Length > 0)
                {
                    var end = "END DATA " + token;
                    endIndex = lines.FindIndex(index + 1, candidate => string.Equals(Content(candidate), end,
                        StringComparison.Ordinal));
                }
            }

            if (endIndex < 0)
            {
                pending.Add(lines[index]);
                index++;
                continue;
            }

            var header = "";
            if (pending.Count > 0 && pending[^1].Contains("BEGIN DATA " + token, StringComparison.Ordinal))
            {
                header = pending[^1];
                pending.RemoveAt(pending.Count - 1);
            }

            if (pending.Count > 0)
                parts.Add(new Part.Text(string.Concat(pending)));
            pending.Clear();
            header += lines[index];
            parts.Add(new Part.Block(
                header, string.Concat(lines.Skip(index + 1).Take(endIndex - index - 1)), lines[endIndex]));
            index = endIndex + 1;
        }

        if (pending.Count > 0)
            parts.Add(new Part.Text(string.Concat(pending)));
        return parts;
    }

    /// <summary>A line without its line end ("\n" or "\r\n").</summary>
    private static string Content(string line)
    {
        if (!line.EndsWith('\n'))
            return line;
        return line.EndsWith("\r\n", StringComparison.Ordinal) ? line[..^2] : line[..^1];
    }
}
