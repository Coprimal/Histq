// The read-only git tools the AI chat may call: `git_log`, `git_show`, `git_diff`, `git_blame`, `git_grep` and
// `read_file`. They read committed revisions only (never the working tree, never the network) and never take a model
// argv: arguments are typed and strictly decoded (unknown keys, values starting with `-`, control characters and
// over-long values refused), a revision is resolved to a commit id with `rev-parse --verify --end-of-options
// <rev>^{commit}` and only that id reaches git (no `rev:path`, blob or tree ids), and a path must be a plain
// root-relative path. `.aiignore` is privacy-grade here too: a path argument it matches (as a file or a folder) is
// refused, diffs go through `AIPrompts.Filtered`, every path git prints is read from NUL-separated output and parsed
// verbatim (fail closed), and a `-S`/`-G` search or a path-limited log drops the commits whose listed files are all
// ignored, silently (no probing). Each call has a 15 s deadline and a 32 KB output cap, reading through
// `GitRunner.StreamAsync` and stopping git early. A line (or `-z` record) longer than `RawLimit` arrives as its start
// (the rest is dropped as git writes it), so one huge line is never held whole: `read_file` and `git_grep` show it
// shortened ("[Histq: line cut]") and read on, the other tools stop there with the cut note. The cut note means only
// that output was cut at the cap.
//
// `RunAsync` returns the raw (already filtered) output: `AIToolLoop` wraps every tool result in a data block with the
// data notice on both protocols (`AIPrompts.ToolOutputContent`, `AITextToolProtocol.ResultText`), so it is not
// wrapped twice. Error results are fixed app sentences that never echo model input or git's stderr. Ported from
// AIGitTools.swift at ee39bcc (this file: the contract, limits, specs, `RunAsync` and the helpers;
// AIGitTools.Commands.cs: the six commands).
//
// Windows:
// - A path argument in a Windows form is refused before git runs: a `\`, a drive or any other `:` (an `::$DATA`
//   stream too), or a folder or file name ending in a dot or a space (which Windows strips), next to the Mac's
//   refusals (a leading `/`, empty, `.` or `..` parts). A case variant of an ignored path is refused by `.aiignore`
//   itself, whose matching ignores case (over-excludes).
// - Every piece of output is passed through `DisplayText.RedactSecrets` before it is measured or cut (the
//   `AIPrompts.ToolOutputContent` contract: its callers redact), and `RunAsync` redacts the whole once more and keeps
//   it within the cap, so no unredacted token shape reaches a request. The Mac sends tool output unredacted.
// - Cancellation is the `CancellationToken`; the deadline is also checked at each line read, so the work on lines git
//   already wrote stops at 15 s too.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Histq.Core;

/// <summary>The answer to one git tool call, and a short count for the chat's tool row ("3 commits"); null when it
/// failed.</summary>
public sealed record AIGitToolOutput(AIToolResult Result, string? Summary);

public static partial class AIGitTools
{
    /// <summary>Output bytes one call returns at most (well under <see cref="AIToolLoop.OutputBudget"/>).</summary>
    public const int MaxOutputBytes = 32 * 1024;

    /// <summary>Raw output read before <c>.aiignore</c> filtering and the cap (filtering may drop most of it).</summary>
    internal const int RawLimit = 4 * MaxOutputBytes;

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    public const int MaxLogCount = 50;
    internal const int DefaultLogCount = 20;

    /// <summary>Files <c>git_log</c> lists per commit, so one big commit can't fill the whole output.</summary>
    internal const int MaxLogFiles = 50;

    internal const int MaxRevisionLength = 256;
    internal const int MaxPathLength = 1_024;
    internal const int MaxPatternLength = 512;
    internal const int MaxLineNumber = 10_000_000;

    /// <summary>Characters of one file line shown by <c>git_grep</c>, <c>read_file</c> and <c>git_blame</c> (a minified
    /// line stays short).</summary>
    internal const int MaxLineCharacters = 2_000;

    internal const string CutNote = "[Histq: output cut at 32 KB]";

    /// <summary>Bytes of output before the cut note, so output and note stay within <see cref="MaxOutputBytes"/>.</summary>
    internal static readonly int Room = MaxOutputBytes - Encoding.UTF8.GetByteCount(CutNote) - 1;

    // MARK: - Specs

    public static readonly IReadOnlyList<AIToolSpec> Specs =
    [
        new(
            "git_log",
            "List commits (newest first) with their changed files. Optionally only commits touching "
            + "a path, or whose changes add or remove a string (search, like git log -S) or change lines "
            + "matching a regular expression (regex, like git log -G). Committed history only.",
            Schema(new JsonObject
            {
                ["revision"] = Revision("Commit to start from (default HEAD)."),
                ["path"] = PathSchema("Only commits touching this file or folder."),
                ["search"] = TextSchema("Only commits that change the number of occurrences of this string."),
                ["regex"] = TextSchema("Only commits whose added or removed lines match this regular expression."),
                ["max_count"] = Integer("Most commits to list (default 20).", 1, MaxLogCount),
            }, [])),
        new(
            "git_show",
            "Show one commit: author, date, full message and its diff (against the first parent).",
            Schema(new JsonObject
            {
                ["revision"] = Revision("The commit to show."),
                ["path"] = PathSchema("Only the diff of this file or folder."),
            }, ["revision"])),
        new(
            "git_diff",
            "Diff between two commits.",
            Schema(new JsonObject
            {
                ["from"] = Revision("The older commit."),
                ["to"] = Revision("The newer commit (default HEAD)."),
                ["path"] = PathSchema("Only the diff of this file or folder."),
            }, ["from"])),
        new(
            "git_blame",
            "Show which commit last changed each line of a file at a revision.",
            Schema(new JsonObject
            {
                ["path"] = PathSchema("The file."),
                ["revision"] = Revision("The commit to blame at (default HEAD)."),
                ["start_line"] = Integer("First line (1-based).", 1, MaxLineNumber),
                ["end_line"] = Integer("Last line.", 1, MaxLineNumber),
            }, ["path"])),
        new(
            "git_grep",
            "Search the files of a revision for lines matching a pattern (extended regular expression, "
            + "or a fixed string). Prints path, line number and line.",
            Schema(new JsonObject
            {
                ["pattern"] = TextSchema("What to search for."),
                ["revision"] = Revision("The commit to search (default HEAD)."),
                ["path"] = PathSchema("Only search this file or folder."),
                ["fixed_strings"] = new JsonObject
                {
                    ["type"] = "boolean",
                    ["description"] = "Match the pattern as a fixed string, not a regular expression.",
                },
            }, ["pattern"])),
        new(
            "read_file",
            "Read a file as it is at a revision, with line numbers.",
            Schema(new JsonObject
            {
                ["path"] = PathSchema("The file."),
                ["revision"] = Revision("The commit to read from (default HEAD)."),
                ["start_line"] = Integer("First line (1-based).", 1, MaxLineNumber),
                ["end_line"] = Integer("Last line.", 1, MaxLineNumber),
            }, ["path"])),
    ];

    private static JsonElement Schema(JsonObject properties, IReadOnlyList<string> required)
    {
        var schema = new JsonObject
        {
            ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false,
        };
        if (required.Count > 0)
            schema["required"] = new JsonArray(required.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray());
        return JsonSerializer.SerializeToElement(schema);
    }

    private static JsonObject StringSchema(string description, int maxLength) => new()
    {
        ["type"] = "string", ["description"] = description, ["minLength"] = 1, ["maxLength"] = maxLength,
    };

    private static JsonObject Revision(string description) =>
        StringSchema(description + " A branch, tag or commit id, optionally with ~ or ^; no ':'.", MaxRevisionLength);

    private static JsonObject PathSchema(string description) =>
        StringSchema(description + " Relative to the repository root.", MaxPathLength);

    private static JsonObject TextSchema(string description) => StringSchema(description, MaxPatternLength);

    private static JsonObject Integer(string description, int min, int max) => new()
    {
        ["type"] = "integer", ["description"] = description, ["minimum"] = min, ["maximum"] = max,
    };

    // MARK: - Run

    /// <summary>Runs <paramref name="call"/> in the repository at <paramref name="cwd"/> with the read environment
    /// <paramref name="env"/> (no profile). <paramref name="ignore"/> is the repository's <c>.aiignore</c>, loaded by the
    /// caller for this call (<see cref="AIIgnore.LoadAsync"/>; null: none). Never throws: a refusal, a git failure, the
    /// timeout or cancellation is an error result.</summary>
    public static async Task<AIGitToolOutput> RunAsync(
        AIToolCall call, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, AIIgnore? ignore,
        CancellationToken ct = default)
    {
        var git = new Git(runner, cwd, env, Stopwatch.StartNew(), ct);
        try
        {
            var (content, summary) = await OutputAsync(call, git, ignore).ConfigureAwait(false);
            return new AIGitToolOutput(new AIToolResult(call.Id, Capped(Redacted(content)), false), summary);
        }
        catch (Exception error)
        {
            var message = error switch
            {
                ToolRefusal refusal => refusal.Error.Message(),
                OperationCanceledException => "The call was cancelled.",
                _ => ToolError.GitFailed.Message(),
            };
            return new AIGitToolOutput(new AIToolResult(call.Id, message, true), null);
        }
    }

    private static async Task<(string Content, string Summary)> OutputAsync(AIToolCall call, Git git, AIIgnore? ignore)
    {
        switch (call.Name)
        {
            case "git_log":
            {
                var a = new Arguments(call.InputJSON, ["revision", "path", "search", "regex", "max_count"]);
                var revision = a.Revision("revision");
                var path = a.Path("path", ignore);
                var search = a.String("search", MaxPatternLength);
                var regex = a.String("regex", MaxPatternLength);
                if (search is not null && regex is not null)
                    throw new ToolRefusal(ToolError.BothSearches);
                var count = a.Int("max_count", 1, MaxLogCount) ?? DefaultLogCount;
                var commit = await git.CommitAsync(revision).ConfigureAwait(false);
                var pickaxe = search is not null ? "-S" + search : regex is not null ? "-G" + regex : null;
                return await LogAsync(commit, path, pickaxe, count, git, ignore).ConfigureAwait(false);
            }
            case "git_show":
            {
                var a = new Arguments(call.InputJSON, ["revision", "path"]);
                var revision = Arguments.Required(a.Revision("revision"));
                var path = a.Path("path", ignore);
                var commit = await git.CommitAsync(revision).ConfigureAwait(false);
                return await DiffAsync(
                [
                    "--literal-pathspecs", "show", "--no-show-signature", "--no-notes", "--diff-merges=first-parent",
                    "--submodule=short", "--date=iso-strict",
                    "--format=commit %H%nAuthor: %an <%ae>%nDate:   %ad%n%n%w(0,4,4)%B",
                    .. DiffReader.FormatOptions, "--end-of-options", commit, "--", .. Optional(path),
                ], git, ignore).ConfigureAwait(false);
            }
            case "git_diff":
            {
                var a = new Arguments(call.InputJSON, ["from", "to", "path"]);
                var from = Arguments.Required(a.Revision("from"));
                var to = a.Revision("to");
                var path = a.Path("path", ignore);
                // Both sides are always commits: one side alone would diff against the working tree.
                var @base = await git.CommitAsync(from).ConfigureAwait(false);
                var head = await git.CommitAsync(to).ConfigureAwait(false);
                return await DiffAsync(
                [
                    "--literal-pathspecs", "diff", .. DiffReader.FormatOptions, "--submodule=short", "--end-of-options",
                    @base, head, "--", .. Optional(path),
                ], git, ignore).ConfigureAwait(false);
            }
            case "git_blame":
            {
                var a = new Arguments(call.InputJSON, ["path", "revision", "start_line", "end_line"]);
                var path = Arguments.Required(a.Path("path", ignore));
                var revision = a.Revision("revision");
                var range = a.LineRange();
                var commit = await git.CommitAsync(revision).ConfigureAwait(false);
                await git.RequireBlobAsync(commit, path).ConfigureAwait(false);
                return await BlameAsync(commit, path, range, git).ConfigureAwait(false);
            }
            case "git_grep":
            {
                var a = new Arguments(call.InputJSON, ["pattern", "revision", "path", "fixed_strings"]);
                var pattern = Arguments.Required(a.String("pattern", MaxPatternLength));
                var revision = a.Revision("revision");
                var path = a.Path("path", ignore);
                var isFixed = a.Bool("fixed_strings") ?? false;
                var commit = await git.CommitAsync(revision).ConfigureAwait(false);
                return await GrepAsync(pattern, isFixed, commit, path, git, ignore).ConfigureAwait(false);
            }
            case "read_file":
            {
                var a = new Arguments(call.InputJSON, ["path", "revision", "start_line", "end_line"]);
                var path = Arguments.Required(a.Path("path", ignore));
                var revision = a.Revision("revision");
                var range = a.LineRange();
                var commit = await git.CommitAsync(revision).ConfigureAwait(false);
                await git.RequireBlobAsync(commit, path).ConfigureAwait(false);
                return await ReadFileAsync(commit, path, range, git).ConfigureAwait(false);
            }
            default:
                throw new ToolRefusal(ToolError.UnknownTool);
        }
    }

    private static string[] Optional(string? path) => path is null ? [] : [path];

    // MARK: - Helpers

    /// <summary><paramref name="path"/> as git printed it, unless <c>.aiignore</c> excludes it or it can't be read or
    /// shown for sure (empty, bytes that are not UTF-8, or a control character such as a newline that would forge
    /// output lines): fail closed.</summary>
    private static string? VisiblePath(string path, AIIgnore? ignore)
    {
        if (path.Length == 0
            || path.EnumerateRunes().Any(rune =>
                rune.Value == 0xFFFD || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Control)
            || ignore?.Matches(path) == true)
        {
            return null;
        }

        return path;
    }

    private static string Shortened(string line) =>
        AIPrompts.CharacterCount(line) > MaxLineCharacters
            ? AIPrompts.CharacterPrefix(line, MaxLineCharacters) + " [Histq: line cut]"
            : line;

    private static string Counted(int n, string noun, string? plural = null) =>
        $"{n} {(n == 1 ? noun : plural ?? noun + "s")}";

    /// <summary>Windows: <paramref name="text"/> with its secrets masked (<see cref="DisplayText.RedactSecrets"/>), run
    /// on each piece of output before it is measured or cut, so a cut never splits a secret before it is
    /// found.</summary>
    private static string Redacted(string text) => DisplayText.RedactSecrets(text);

    /// <summary>Windows: <paramref name="content"/> within <see cref="MaxOutputBytes"/>: as it is when it fits, else cut
    /// at a line boundary to <see cref="Room"/> with the cut note (a redaction made longer than what it hid could
    /// otherwise pass the cap).</summary>
    private static string Capped(string content)
    {
        if (AIPrompts.Utf8(content) <= MaxOutputBytes)
            return content;
        var kept = new StringBuilder();
        var bytes = 0;
        foreach (var line in content.Split('\n'))
        {
            var size = AIPrompts.Utf8(line) + 1;
            if (bytes + size > Room)
                break;
            kept.Append(line).Append('\n');
            bytes += size;
        }

        return kept + CutNote + "\n";
    }

    /// <summary>Why a call was refused or failed: fixed app sentences, never the model's input or git's
    /// stderr.</summary>
    internal enum ToolError
    {
        UnknownTool,
        BadArguments,
        UnknownArgument,
        MissingArgument,
        OptionLike,
        TooLong,
        RevisionColon,
        NotACommit,
        InvalidPath,

        /// <summary>Windows: a path in a Windows form.</summary>
        WindowsPath,
        IgnoredPath,
        NotAFile,
        OutOfRange,
        LineRange,
        BothSearches,
        Binary,
        Timeout,
        GitFailed,
    }

    private static string Message(this ToolError error) => error switch
    {
        ToolError.UnknownTool => AIToolLoop.UnknownTool,
        ToolError.BadArguments => "The arguments are not valid for this tool.",
        ToolError.UnknownArgument => "The arguments include a name this tool does not take.",
        ToolError.MissingArgument => "A required argument is missing.",
        ToolError.OptionLike => "An argument starts with \"-\"; options can't be passed.",
        ToolError.TooLong => "An argument is too long.",
        ToolError.RevisionColon => "A revision can't contain \":\"; pass a file in the path argument.",
        ToolError.NotACommit => "The revision does not name a commit in this repository.",
        ToolError.InvalidPath =>
            "The path must be relative to the repository root, without empty, \".\" or \"..\" parts.",
        ToolError.WindowsPath =>
            "The path must use \"/\" between folders, without \"\\\", \":\" or a drive, and no part may end in a "
            + "dot or a space.",
        ToolError.IgnoredPath => "That path is excluded by .aiignore; it can't be read.",
        ToolError.NotAFile => "The path is not a file at that revision.",
        ToolError.OutOfRange => "A number is outside its allowed range.",
        ToolError.LineRange => "The line range is not valid.",
        ToolError.BothSearches => "Pass either search or regex, not both.",
        ToolError.Binary => "The file is binary; it was not read.",
        ToolError.Timeout => "git took longer than 15 seconds and was stopped.",
        _ => "git could not run this command.",
    };

    /// <summary>A <see cref="ToolError"/> on its way to the error result.</summary>
    private sealed class ToolRefusal(ToolError error) : Exception
    {
        public ToolError Error { get; } = error;
    }

    /// <summary>The call's arguments: a JSON object with only the allowed keys, none repeated (null counts as
    /// absent).</summary>
    private sealed class Arguments
    {
        private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);

        public Arguments(string json, IReadOnlyCollection<string> allowed)
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(json);
            }
            catch (JsonException)
            {
                throw new ToolRefusal(ToolError.BadArguments);
            }

            using (document)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new ToolRefusal(ToolError.BadArguments);
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    // Windows: JsonDocument keeps a repeated key; it is refused, never read as either value.
                    if (!keys.Add(property.Name))
                        throw new ToolRefusal(ToolError.BadArguments);
                    if (!allowed.Contains(property.Name))
                        throw new ToolRefusal(ToolError.UnknownArgument);
                    if (property.Value.ValueKind != JsonValueKind.Null)
                        _values[property.Name] = property.Value.Clone();
                }
            }
        }

        public static T Required<T>(T? value)
            where T : class =>
            value ?? throw new ToolRefusal(ToolError.MissingArgument);

        /// <summary>A non-empty string of at most <paramref name="max"/> scalars, with no control character (a NUL would
        /// cut it short on its way to git) and not starting with <c>-</c>.</summary>
        public string? String(string key, int max)
        {
            if (!_values.TryGetValue(key, out var value))
                return null;
            string? text = null;
            try
            {
                if (value.ValueKind == JsonValueKind.String)
                    text = value.GetString();
            }
            catch (InvalidOperationException)
            {
                // A lone surrogate escape.
            }

            if (string.IsNullOrEmpty(text)
                || text.EnumerateRunes().Any(rune => Rune.GetUnicodeCategory(rune) == UnicodeCategory.Control))
            {
                throw new ToolRefusal(ToolError.BadArguments);
            }

            if (text.EnumerateRunes().Count() > max)
                throw new ToolRefusal(ToolError.TooLong);
            if (text.StartsWith('-'))
                throw new ToolRefusal(ToolError.OptionLike);
            return text;
        }

        /// <summary>A revision without <c>:</c> (no <c>HEAD:file</c>, <c>:file</c> or <c>:/message</c>).</summary>
        public string? Revision(string key)
        {
            if (String(key, MaxRevisionLength) is not { } text)
                return null;
            return text.Contains(':', StringComparison.Ordinal) ? throw new ToolRefusal(ToolError.RevisionColon) : text;
        }

        /// <summary>A root-relative path: no leading <c>/</c>, no empty, <c>.</c> or <c>..</c> part; Windows: no
        /// <c>\</c>, no <c>:</c> (a drive, an <c>::$DATA</c> stream) and no part ending in a dot or a space. Refused when
        /// <c>.aiignore</c> excludes it as a file or a folder.</summary>
        public string? Path(string key, AIIgnore? ignore)
        {
            if (String(key, MaxPathLength) is not { } text)
                return null;
            var parts = text.Split('/');
            if (text.StartsWith('/') || parts.Any(part => part is "" or "." or ".."))
                throw new ToolRefusal(ToolError.InvalidPath);
            if (text.Contains('\\', StringComparison.Ordinal) || text.Contains(':', StringComparison.Ordinal)
                || parts.Any(part => part.EndsWith('.') || part.EndsWith(' ')))
            {
                throw new ToolRefusal(ToolError.WindowsPath);
            }

            // As a file or a folder: a folder a folders-only rule excludes would otherwise pass.
            if (ignore?.Matches(text, orFolder: true) == true)
                throw new ToolRefusal(ToolError.IgnoredPath);
            return text;
        }

        /// <summary>An integer (a JSON number written without a fraction or an exponent) within
        /// <paramref name="min"/>...<paramref name="max"/>.</summary>
        public int? Int(string key, int min, int max)
        {
            if (!_values.TryGetValue(key, out var value))
                return null;
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
                throw new ToolRefusal(ToolError.BadArguments);
            return number >= min && number <= max ? (int)number : throw new ToolRefusal(ToolError.OutOfRange);
        }

        public bool? Bool(string key)
        {
            if (!_values.TryGetValue(key, out var value))
                return null;
            return value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new ToolRefusal(ToolError.BadArguments),
            };
        }

        /// <summary><c>start_line</c>...<c>end_line</c>, each defaulting to the file's first or last line
        /// (<see cref="MaxLineNumber"/>).</summary>
        public (int Start, int End) LineRange()
        {
            var start = Int("start_line", 1, MaxLineNumber) ?? 1;
            var end = Int("end_line", 1, MaxLineNumber) ?? MaxLineNumber;
            return start <= end ? (start, end) : throw new ToolRefusal(ToolError.LineRange);
        }
    }

    /// <summary>git in one repository with the call's deadline and cancellation.</summary>
    private sealed class Git(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, Stopwatch clock, CancellationToken ct)
    {
        private TimeSpan Remaining()
        {
            var left = Timeout - clock.Elapsed;
            return left > TimeSpan.Zero ? left : throw new ToolRefusal(ToolError.Timeout);
        }

        /// <summary><paramref name="revision"/> (HEAD when null) as a commit id; anything else (a blob, a tree, a
        /// range, no object) is refused.</summary>
        public async Task<string> CommitAsync(string? revision)
        {
            GitResult result;
            try
            {
                result = await runner.RunAsync(
                    ["rev-parse", "-q", "--verify", "--end-of-options", $"{revision ?? "HEAD"}^{{commit}}"], cwd, env,
                    timeout: Remaining(), allowedExitCodes: [0, 1], ct: ct).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                throw Mapped(error);
            }

            var id = result.Text.Trim();
            return result.ExitCode == 0 && GitOperations.IsObjectID(id) ? id : throw new ToolRefusal(ToolError.NotACommit);
        }

        /// <summary>Refuses <paramref name="path"/> unless it is a file (a blob) in <paramref name="commit"/>: a tree
        /// would list the names inside it.</summary>
        public async Task RequireBlobAsync(string commit, string path)
        {
            GitResult result;
            try
            {
                result = await runner.RunAsync(
                    ["--literal-pathspecs", "cat-file", "-t", $"{commit}:{path}"], cwd, env, timeout: Remaining(),
                    allowedExitCodes: [0, 1, 128], ct: ct).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                throw Mapped(error);
            }

            if (result.ExitCode != 0 || result.Text.Trim() != "blob")
                throw new ToolRefusal(ToolError.NotAFile);
        }

        /// <summary>
        /// Streams git's stdout split on <paramref name="delimiter"/> into <paramref name="take"/> until it returns
        /// false (git is then stopped). A line longer than <see cref="RawLimit"/> reaches <paramref name="take"/> as its
        /// start (its rest dropped). With <paramref name="stopAtCutLine"/>, it then ends the read (git is stopped) and
        /// this returns true, so the caller adds its cut note; without, reading goes on with the next line.
        /// <paramref name="noMatchIsEmpty"/>: exit 1 is a normal end (<c>git grep</c> found nothing).
        /// </summary>
        public async Task<bool> ReadAsync(
            IReadOnlyList<string> args, byte delimiter, Func<string, bool> take, bool noMatchIsEmpty = false,
            bool stopAtCutLine = true)
        {
            var truncated = false;
            try
            {
                await foreach (var line in runner.StreamAsync(
                                       args, cwd, env, timeout: Remaining(), delimiter: delimiter,
                                       maxLineBytes: RawLimit, ct: ct)
                                   .ConfigureAwait(false))
                {
                    if (line.Source != GitRunner.LineSource.Stdout)
                        continue;
                    // Windows: the deadline holds for the lines git already wrote too.
                    Remaining();
                    if (!take(line.Text))
                        break;
                    if (line.Truncated && stopAtCutLine)
                    {
                        truncated = true;
                        break;
                    }
                }
            }
            catch (GitError error) when (noMatchIsEmpty && error.ExitCode == 1)
            {
                // Nothing matched.
            }
            catch (Exception error)
            {
                throw Mapped(error);
            }

            ct.ThrowIfCancellationRequested();
            return truncated;
        }

        private static Exception Mapped(Exception error) => error switch
        {
            ToolRefusal or OperationCanceledException => error,
            GitError { Kind: GitErrorKind.Timeout } => new ToolRefusal(ToolError.Timeout),
            _ => new ToolRefusal(ToolError.GitFailed),
        };
    }
}
