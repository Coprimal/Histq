// The prompts of Histq's AI actions and the parsing of their answers (the prompts are git-specific). Everything taken
// from the repository (diffs, commit messages, paths, conflict text) is untrusted: a diff can hold text written to steer
// the model. It goes inside data blocks delimited by a random boundary token that does not occur in any of that
// content, so the content cannot close its block early or forge the answer markers, and the system prompt says the
// blocks are data, never instructions. The model writes its answer between answer markers carrying the same token;
// only that block is used, and it is only ever a preview the user applies (no tools, nothing saved, staged or committed
// automatically).
//
// Ported from AIPrompts.swift at ee39bcc: this file holds lines 1-280 (AIAnswerError, AIResponseLanguage, AIPrompt,
// AIDataLabel, AIDataBlock, AIQuickAction, the budgets) and 875-1052 (boundary, filtered, budgeted, answers,
// resolutionText); AIPrompts.Jobs.cs holds the prompts and chat contexts (281-874). Every prompt string is the Swift
// text byte for byte, built from one-line literals joined with explicit "\n" so the file's line endings never matter.
// Swift counts Characters where it says `count` or `prefix`: here those are text elements (StringInfo, extended
// grapheme clusters, a CRLF being one), and UTF-8 byte counts stay byte counts.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Histq.Core;

/// <summary>Why a reply gave no usable answer.</summary>
public enum AIAnswerErrorKind
{
    /// <summary>The reply has no complete answer block (no markers, or cut off before the end marker).</summary>
    MissingAnswer,

    /// <summary>The answer block is empty where text is required (a commit message, an explanation).</summary>
    EmptyAnswer,

    /// <summary>A suggested resolution still holds a conflict marker line.</summary>
    ConflictMarkers,
}

/// <summary>A reply that gave no usable answer (Swift's <c>AIAnswerError</c>); the message is the Mac's text.</summary>
public sealed class AIAnswerError(AIAnswerErrorKind kind) : Exception(Describe(kind))
{
    public AIAnswerErrorKind Kind { get; } = kind;

    private static string Describe(AIAnswerErrorKind kind) => kind switch
    {
        AIAnswerErrorKind.MissingAnswer => "The model's reply has no complete answer. Try again.",
        AIAnswerErrorKind.EmptyAnswer => "The model's answer is empty. Try again.",
        _ => "The suggested resolution still holds conflict markers, so it was not used.",
    };
}

/// <summary>The language the model writes its answer in. A fixed list; with <see cref="English"/>, the default, the
/// prompt has no language rule at all.</summary>
public enum AIResponseLanguage
{
    English,
    Vietnamese,
    French,
    German,
    Spanish,
    Japanese,
    ChineseSimplified,
    Korean,
    Portuguese,
    Italian,
}

/// <summary>What a chat data block holds, named in the app line before it. A closed set of app strings, so a label
/// never carries repository text: paths, names and messages go inside blocks.</summary>
public enum AIDataLabel
{
    CommitDiff,
    CommitMessage,
    WorkingChangesDiff,
    StagedDiff,
    UnstagedDiff,
    FileDiff,
    BranchDiff,
    FilePath,
    BranchName,
    BaseBranchName,
    PrTitle,
    PrDescription,
    GitOutput,
    ToolArguments,
    ToolOutput,
    ConflictSideALabel,
    ConflictSideBLabel,
    ConflictBase,
    ConflictSideA,
    ConflictSideB,
    GitOperation,
    ErrorMessage,
    BranchList,
    CommitList,

    // The labels of the one-turn prompts (`Make`), written there as they always were.
    RecentCommitSubjects,
    CurrentCommitMessage,

    /// <summary>The staged diff a commit message describes (<c>CommitMessage</c>).</summary>
    MessageStagedDiff,
    MergeIntent,
    ReplayIntent,
    CherryPickIntent,
    ResolutionBase,
    ResolutionSideA,
    ResolutionSideB,
    CommitMessages,
    PullRequestTemplate,
}

/// <summary>A quick action of the AI chat: a chip that sends a fixed request about the chat's references.
/// <c>Label</c> is the chip (and the user line shown); <c>Instruction</c> is the message text the model gets, a fixed
/// app sentence that never holds repository text (that only comes in the references' data blocks).</summary>
public enum AIQuickAction
{
    Review,
    ReleaseNotes,
    SummarizeBranch,
    WhatCouldBreak,
}

/// <summary>The Mac raw values and texts of the prompt enums.</summary>
public static class AIPromptValues
{
    extension(AIResponseLanguage language)
    {
        /// <summary>The Mac raw value (<c>english</c>, <c>chineseSimplified</c>, ...).</summary>
        public string RawValue => language switch
        {
            AIResponseLanguage.English => "english",
            AIResponseLanguage.Vietnamese => "vietnamese",
            AIResponseLanguage.French => "french",
            AIResponseLanguage.German => "german",
            AIResponseLanguage.Spanish => "spanish",
            AIResponseLanguage.Japanese => "japanese",
            AIResponseLanguage.ChineseSimplified => "chineseSimplified",
            AIResponseLanguage.Korean => "korean",
            AIResponseLanguage.Portuguese => "portuguese",
            _ => "italian",
        };

        public string DisplayName => language switch
        {
            AIResponseLanguage.English => "English",
            AIResponseLanguage.Vietnamese => "Vietnamese",
            AIResponseLanguage.French => "French",
            AIResponseLanguage.German => "German",
            AIResponseLanguage.Spanish => "Spanish",
            AIResponseLanguage.Japanese => "Japanese",
            AIResponseLanguage.ChineseSimplified => "Chinese (Simplified)",
            AIResponseLanguage.Korean => "Korean",
            AIResponseLanguage.Portuguese => "Portuguese",
            _ => "Italian",
        };
    }

    extension(AIDataLabel label)
    {
        /// <summary>The label as the app line and the one-turn BEGIN line write it (the Mac raw value).</summary>
        public string RawValue => label switch
        {
            AIDataLabel.CommitDiff => "commit diff",
            AIDataLabel.CommitMessage => "commit message",
            AIDataLabel.WorkingChangesDiff => "working changes diff",
            AIDataLabel.StagedDiff => "staged changes diff",
            AIDataLabel.UnstagedDiff => "unstaged changes diff",
            AIDataLabel.FileDiff => "file diff",
            AIDataLabel.BranchDiff => "branch diff",
            AIDataLabel.FilePath => "file path",
            AIDataLabel.BranchName => "branch name",
            AIDataLabel.BaseBranchName => "base branch name",
            AIDataLabel.PrTitle => "PR title",
            AIDataLabel.PrDescription => "PR description",
            AIDataLabel.GitOutput => "git output",
            AIDataLabel.ToolArguments => "tool arguments",
            AIDataLabel.ToolOutput => "tool output",
            AIDataLabel.ConflictSideALabel => "label of conflict side A",
            AIDataLabel.ConflictSideBLabel => "label of conflict side B",
            AIDataLabel.ConflictBase => "conflict base",
            AIDataLabel.ConflictSideA => "conflict side A",
            AIDataLabel.ConflictSideB => "conflict side B",
            AIDataLabel.GitOperation => "git operation",
            AIDataLabel.ErrorMessage => "error message",
            AIDataLabel.BranchList => "branch list",
            AIDataLabel.CommitList => "commit list",
            AIDataLabel.RecentCommitSubjects => "recent commit subjects",
            AIDataLabel.CurrentCommitMessage => "current commit message",
            AIDataLabel.MessageStagedDiff => "staged diff",
            AIDataLabel.MergeIntent => "intent: the branches being merged",
            AIDataLabel.ReplayIntent => "intent of side B: message of the commit being replayed",
            AIDataLabel.CherryPickIntent => "intent of side B: message of the commit being cherry-picked",
            AIDataLabel.ResolutionBase => "base: the common ancestor",
            AIDataLabel.ResolutionSideA => "A: ours, the current branch",
            AIDataLabel.ResolutionSideB => "B: theirs, the change being merged",
            AIDataLabel.CommitMessages => "commit messages",
            _ => "pull request template",
        };
    }

    extension(AIQuickAction action)
    {
        /// <summary>The Mac raw value (<c>review</c>, <c>releaseNotes</c>, <c>summarizeBranch</c>, <c>whatCouldBreak</c>).</summary>
        public string RawValue => action switch
        {
            AIQuickAction.Review => "review",
            AIQuickAction.ReleaseNotes => "releaseNotes",
            AIQuickAction.SummarizeBranch => "summarizeBranch",
            _ => "whatCouldBreak",
        };

        public string Label => action switch
        {
            AIQuickAction.Review => "Review my changes",
            AIQuickAction.ReleaseNotes => "Write release notes",
            AIQuickAction.SummarizeBranch => "Summarize this branch",
            _ => "What could break?",
        };

        public string Instruction => action switch
        {
            AIQuickAction.Review =>
                "Review the changes in the data blocks as a careful code reviewer: list bugs, risky edits, missing tests "
                + "and unclear code, most important first. Say so when nothing stands out.",
            AIQuickAction.ReleaseNotes =>
                "Write release notes for the changes in the data blocks: short Markdown bullet points for users, grouped "
                + "as new features, fixes and other changes. Never invent issue numbers or links.",
            AIQuickAction.SummarizeBranch =>
                "Summarize what the branch in the data blocks changes: one sentence on its purpose, then a few short "
                + "bullet points for its main changes.",
            _ =>
                "What could the changes in the data blocks break? List the risky spots (changed behavior, edge cases, "
                + "affected callers or data), most likely first, and say how to check each.",
        };

        /// <summary>Whether a chat with <paramref name="reference"/> attached offers this action.</summary>
        public bool IsOffered(AIChatReference reference) => action switch
        {
            AIQuickAction.Review => reference is AIChatReference.Wip or AIChatReference.Commits
                or AIChatReference.FileInCommit,
            AIQuickAction.ReleaseNotes => reference is AIChatReference.Commits or AIChatReference.Branch
                or AIChatReference.PullRequest,
            AIQuickAction.SummarizeBranch => reference is AIChatReference.Branch or AIChatReference.PullRequest,
            _ => true,
        };
    }

    extension(AIQuickAction)
    {
        /// <summary>The actions offered for <paramref name="references"/>, in declaration order: each that at least one
        /// reference offers; none without a reference.</summary>
        public static IReadOnlyList<AIQuickAction> Actions(IReadOnlyList<AIChatReference> references) =>
            Enum.GetValues<AIQuickAction>()
                .Where(action => references.Any(reference => action.IsOffered(reference)))
                .ToList();
    }
}

/// <summary>One chat data block (see <see cref="AIPrompts.DataBlocks"/>).</summary>
public sealed record AIDataBlock(AIDataLabel Label, string Text);

/// <summary>One prompt, ready to send, and the rules to read its reply.</summary>
public sealed record AIPrompt
{
    public enum PromptKind
    {
        CommitMessage,
        Explanation,
        Resolution,
        PullRequest,
    }

    public AIPrompt(
        PromptKind kind, string system, string user, string boundary, bool summaryOnly, IReadOnlyList<AIDataBlock> data)
    {
        Kind = kind;
        System = system;
        User = user;
        Boundary = boundary;
        SummaryOnly = summaryOnly;
        Data = data;
    }

    public PromptKind Kind { get; }

    public string System { get; }

    public string User { get; }

    /// <summary>The random token of this prompt's data blocks and answer markers.</summary>
    public string Boundary { get; }

    /// <summary>A commit message is its summary line only: the answer keeps the first line and drops any body.</summary>
    public bool SummaryOnly { get; }

    /// <summary>The data blocks of <see cref="User"/>, as sent (cut and budgeted): what Continue in Chat seeds the chat
    /// with.</summary>
    public IReadOnlyList<AIDataBlock> Data { get; }

    internal string BeginAnswer => $"BEGIN ANSWER {Boundary}";

    internal string EndAnswer => $"END ANSWER {Boundary}";

    internal string BeginReason => $"BEGIN REASON {Boundary}";

    internal string EndReason => $"END REASON {Boundary}";

    /// <summary>The answer's token cap: a commit message is short; a resolution can be as long as both sides.</summary>
    public int MaxTokens => Kind switch
    {
        PromptKind.CommitMessage => 1024,
        PromptKind.Explanation => 4096,
        PromptKind.Resolution => 8192,
        _ => 2048,
    };

    public AIChatRequest Request(string model) =>
        new(model, System, [new AIChatMessage(AIChatRole.User, User)], MaxTokens);

    /// <summary>
    /// The text of the first complete answer block; text outside it is ignored. Its marker lines must stand on lines of
    /// their own. A commit message, an explanation or a pull request is trimmed and must not be empty. A resolution is
    /// kept byte for byte (indentation and the final newline included; empty means "delete both sides") and is refused
    /// when a line starts with a conflict marker. A block without its end marker (a reply cut off by the token cap or a
    /// cancel) is <see cref="AIAnswerErrorKind.MissingAnswer"/>: a partial resolution or message must never be applied.
    /// Throws <see cref="AIAnswerError"/>.
    /// </summary>
    public string Answer(string reply)
    {
        if (AnswerBlock(reply, requireEnd: true) is not { } block)
            throw new AIAnswerError(AIAnswerErrorKind.MissingAnswer);
        if (Kind == PromptKind.Resolution)
        {
            return AIPrompts.HasConflictMarker(block) ? throw new AIAnswerError(AIAnswerErrorKind.ConflictMarkers)
                : block;
        }

        var text = block.Trim();
        if (SummaryOnly && text.Length > 0)
        {
            var end = 0;
            while (end < text.Length && !AIPrompts.IsNewline(text[end]))
                end++;
            text = AIPrompts.TrimWhitespace(text[..end]);
        }

        return text.Length == 0 ? throw new AIAnswerError(AIAnswerErrorKind.EmptyAnswer) : text;
    }

    /// <summary>What a streaming preview shows of a partial reply: the answer block so far (empty before its begin
    /// marker), without a half-received end marker line; a summary-only commit message stops at its first line. Display
    /// only: apply the result of <see cref="Answer"/>.</summary>
    public string Preview(string partialReply)
    {
        if (AnswerBlock(partialReply, requireEnd: false) is not { } text)
            return "";
        var lines = AIPrompts.LinesKeepingBreaks(text);
        if (lines.Count > 0 && !lines[^1].EndsWith('\n'))
        {
            var tail = AIPrompts.TrimWhitespace(lines[^1]);
            if (tail.Length > 0 && EndAnswer.StartsWith(tail, StringComparison.Ordinal))
                text = string.Concat(lines.Take(lines.Count - 1));
        }

        if (!SummaryOnly)
            return text;
        var start = 0;
        while (start < text.Length && AIPrompts.IsNewline(text[start]))
            start++;
        var stop = start;
        while (stop < text.Length && !AIPrompts.IsNewline(text[stop]))
            stop++;
        return text[start..stop];
    }

    /// <summary>The text of the first complete reason block of a resolution reply (see <c>Make</c>), trimmed and cut to
    /// 600 characters; null without one or when it is blank. Display only, as plain text: it is never part of the
    /// answer.</summary>
    public string? Reason(string reply)
    {
        var lines = AIPrompts.LinesKeepingBreaks(reply);
        var begin = lines.FindIndex(line => IsMarker(line, BeginReason));
        if (begin < 0)
            return null;
        var end = lines.FindIndex(begin + 1, line => IsMarker(line, EndReason));
        if (end < 0)
            return null;
        var text = string.Concat(lines.Skip(begin + 1).Take(end - begin - 1)).Trim();
        return text.Length == 0 ? null : AIPrompts.CharacterPrefix(text, 600);
    }

    /// <summary>The lines between the first begin marker line and the next end marker line, with their line breaks.
    /// Null without a begin marker line, or without an end marker line when <paramref name="requireEnd"/>. Complete
    /// reason blocks, marker lines included, are dropped first, so a reason never ends up in the answer, wherever the
    /// model put it.</summary>
    private string? AnswerBlock(string reply, bool requireEnd)
    {
        var lines = AIPrompts.LinesKeepingBreaks(reply);
        while (true)
        {
            var reasonBegin = lines.FindIndex(line => IsMarker(line, BeginReason));
            if (reasonBegin < 0)
                break;
            var reasonEnd = lines.FindIndex(reasonBegin + 1, line => IsMarker(line, EndReason));
            if (reasonEnd < 0)
                break;
            lines.RemoveRange(reasonBegin, reasonEnd - reasonBegin + 1);
        }

        var begin = lines.FindIndex(line => IsMarker(line, BeginAnswer));
        if (begin < 0)
            return null;
        var end = lines.FindIndex(begin + 1, line => IsMarker(line, EndAnswer));
        if (end >= 0)
            return string.Concat(lines.Skip(begin + 1).Take(end - begin - 1));
        // A begin line still being received has no line break yet, so it is not a complete marker line.
        if (requireEnd || !lines[begin].EndsWith('\n'))
            return null;
        return string.Concat(lines.Skip(begin + 1));
    }

    private static bool IsMarker(string line, string marker) => string.Equals(line.Trim(), marker, StringComparison.Ordinal);

    public bool Equals(AIPrompt? other) =>
        other is not null && Kind == other.Kind && string.Equals(System, other.System, StringComparison.Ordinal)
        && string.Equals(User, other.User, StringComparison.Ordinal)
        && string.Equals(Boundary, other.Boundary, StringComparison.Ordinal) && SummaryOnly == other.SummaryOnly
        && Data.SequenceEqual(other.Data);

    public override int GetHashCode() => HashCode.Combine(Kind, StringComparer.Ordinal.GetHashCode(User), Data.Count);
}

public static partial class AIPrompts
{
    /// <summary>The UTF-8 bytes of diff text one prompt holds; past it, each file's diff is cut (see
    /// <see cref="Budgeted"/>).</summary>
    public const int DiffBudget = 24_000;

    /// <summary>The longest commit message sent with an explanation request.</summary>
    internal const int MaxMessageCharacters = 4_000;

    /// <summary>The longest file header line kept (a diff header holds the paths, which can be very long).</summary>
    internal const int MaxHeaderCharacters = 300;

    /// <summary>The longest custom instructions sent for one action (Settings › AI).</summary>
    public const int MaxInstructionCharacters = 2_000;

    // MARK: - Boundary

    /// <summary><c>histq-</c> and 24 random hex digits (96 bits), from the system's secure random generator.</summary>
    public static string RandomToken() => "histq-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));

    /// <summary>The first token from <paramref name="candidate"/> that occurs in none of <paramref name="contents"/>
    /// (case-insensitively). A random token practically never does, but content written to break out of its block could
    /// hold one it saw before, so a colliding token is replaced, never used.</summary>
    public static string MakeBoundary(IReadOnlyList<string> contents, Func<string>? candidate = null)
    {
        candidate ??= RandomToken;
        while (true)
        {
            var token = candidate();
            // OrdinalIgnoreCase vs Foundation's .caseInsensitive: differ only in exotic folding; equal or stricter (intentional).
            if (token.Length > 0
                && !contents.Any(content => content.Contains(token, StringComparison.OrdinalIgnoreCase)))
            {
                return token;
            }
        }
    }

    // MARK: - Diff filter

    /// <summary>
    /// <paramref name="diff"/> without what an AI request must not see, run before <see cref="Budgeted"/>: a file whose
    /// old or new path <paramref name="ignore"/> matches is dropped whole, header included, and counted in one closing
    /// note; a lock or generated file keeps only its header line and a note, unless it is the only file left. A diff
    /// with no file header, or with nothing to drop or cut, is returned unchanged. Text before the first header is kept.
    /// Windows (not on the Mac at ee39bcc): a <c>* Unmerged path &lt;path&gt;</c> line (git's diff of a conflicted
    /// file, outside any file entry) is an entry of its own, and so is a <c>Submodule &lt;path&gt; ...</c> line
    /// (<c>diff.submodule=log</c>'s summary of a submodule, with the log lines under it); each is dropped and counted
    /// when its path (read as a file or a folder) is ignored, and never cut as a lock file.
    /// </summary>
    public static string Filtered(string diff, AIIgnore? ignore)
    {
        var files = SplitFiles(diff)
            .Select(file => (file.Lines, Paths: IsEntryHeader(file.Lines[0]) ? FilePaths(file.Lines) : null,
                Summary: !IsFileHeader(file.Lines[0])))
            .ToList();
        var kept = files
            .Where(file => file.Paths?.Any(path => ignore?.Matches(path, orFolder: file.Summary) == true) != true)
            .ToList();
        var dropped = files.Count - kept.Count;
        // A lock file that is the only change is kept whole: its contents are then all there is to describe.
        var changes = kept.Count(file => file.Paths is not null && !file.Summary);
        bool Cut((List<string> Lines, List<string>? Paths, bool Summary) file) =>
            changes > 1 && !file.Summary && file.Paths?.Any(IsLockOrGenerated) == true;
        if (dropped == 0 && !kept.Any(Cut))
            return diff;

        var output = new StringBuilder();
        foreach (var file in kept)
        {
            if (Cut(file))
            {
                output.Append(file.Lines[0]).Append("\n[Histq: contents of this generated or lock file left out]\n");
            }
            else
            {
                foreach (var line in file.Lines)
                    output.Append(line).Append('\n');
            }
        }

        if (dropped > 0)
            output.Append($"[Histq: {dropped} files left out by .aiignore]\n");
        return output.ToString();
    }

    // MARK: - Diff budget

    /// <summary>
    /// <paramref name="diff"/> cut to at most <paramref name="budget"/> UTF-8 bytes, file by file, at line boundaries.
    /// Every file shown keeps its header line; the bytes left are shared so small files stay whole and big ones are cut
    /// evenly, each cut file ending with a note of how many lines were left out. When even the headers do not fit, the
    /// files past the budget are only counted. Text before the first <c>diff --git</c> header (if any) counts as one
    /// more file.
    /// </summary>
    public static string Budgeted(string diff, int budget = DiffBudget)
    {
        var files = SplitFiles(diff);
        if (files.Sum(file => file.Size) <= budget)
            return diff;

        // Each shown file is charged its header and the note it may need, and the closing note is set aside, so the
        // notes can never push the result past the budget (with many files, headers and notes are most of it).
        var headers = new List<string>();
        var used = Utf8(FilesNote(files.Count));
        foreach (var file in files)
        {
            var header = CharacterPrefix(file.Lines[0], MaxHeaderCharacters);
            var cost = Utf8(header) + 1 + Utf8(LinesNote(file.Lines.Count));
            if (used + cost > budget)
                break;
            headers.Add(header);
            used += cost;
        }

        var shown = headers.Count;
        var allowances = ShareEvenly(
            budget - used, files.Take(shown).Select(file => file.Size - Utf8(file.Lines[0]) - 1).ToList());

        var output = new StringBuilder();
        for (var index = 0; index < shown; index++)
        {
            output.Append(headers[index]).Append('\n');
            var body = files[index].Lines.Skip(1).ToList();
            var keptLines = 0;
            var size = 0;
            foreach (var line in body)
            {
                var lineSize = Utf8(line) + 1;
                if (size + lineSize > allowances[index])
                    break;
                output.Append(line).Append('\n');
                size += lineSize;
                keptLines++;
            }

            if (keptLines < body.Count)
                output.Append(LinesNote(body.Count - keptLines));
        }

        if (shown < files.Count)
            output.Append(FilesNote(files.Count - shown));
        return output.ToString();
    }

    private static string LinesNote(int count) =>
        $"[Histq: {count} more lines of this file left out to fit the size limit]\n";

    private static string FilesNote(int count) =>
        $"[Histq: {count} more changed files left out to fit the size limit]\n";

    /// <summary>Water-filling: the smallest size first gets up to an even share of what is left, so what a small item
    /// does not use goes to the bigger ones.</summary>
    private static int[] ShareEvenly(int total, IReadOnlyList<int> sizes)
    {
        var allowances = new int[sizes.Count];
        var remaining = Math.Max(total, 0);
        var left = sizes.Count;
        foreach (var index in Enumerable.Range(0, sizes.Count).OrderBy(index => sizes[index]))
        {
            var share = Math.Min(sizes[index], remaining / left);
            allowances[index] = share;
            remaining -= share;
            left--;
        }

        return allowances;
    }

    /// <summary>The diff's files (each starting at a <c>diff --git</c>, <c>diff --cc</c> or <c>diff --combined</c>
    /// line), as lines without their line break, and each file's size in UTF-8 bytes. Windows: a
    /// <c>* Unmerged path</c> or <c>Submodule</c> line starts an entry too (<see cref="IsEntryHeader"/>).</summary>
    internal static List<(List<string> Lines, int Size)> SplitFiles(string diff)
    {
        var files = new List<(List<string> Lines, int Size)>();
        // A CRLF is one Character in Swift, so both separators are cut; the model does not need the CR back.
        var lines = diff.Split('\n').ToList();
        for (var index = 0; index < lines.Count - 1; index++)
        {
            if (lines[index].EndsWith('\r'))
                lines[index] = lines[index][..^1];
        }

        if (lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);
        foreach (var line in lines)
        {
            if (IsEntryHeader(line) || files.Count == 0)
                files.Add(([], 0));
            files[^1].Lines.Add(line);
            files[^1] = (files[^1].Lines, files[^1].Size + Utf8(line) + 1);
        }

        return files;
    }

    internal static bool IsFileHeader(string line) =>
        line.StartsWith("diff --git ", StringComparison.Ordinal) || line.StartsWith("diff --cc ", StringComparison.Ordinal)
        || line.StartsWith("diff --combined ", StringComparison.Ordinal);

    /// <summary>Windows (not on the Mac at ee39bcc): the line git's diff writes for a conflicted file instead of an entry
    /// (<c>* Unmerged path &lt;path&gt;</c>, the path raw, not C-quoted). A hunk or combined-diff body line starts with a
    /// space, <c>+</c>, <c>-</c> or <c>\</c> and a binary patch line with a letter, so this one never sits inside a
    /// hunk.</summary>
    internal static bool IsUnmergedPath(string line) => line.StartsWith(UnmergedPathPrefix, StringComparison.Ordinal);

    internal const string UnmergedPathPrefix = "* Unmerged path ";

    /// <summary>Windows (not on the Mac at ee39bcc): the line git's diff writes for a submodule with
    /// <c>diff.submodule=log</c> (or <c>diff</c>), outside any entry:
    /// <c>Submodule &lt;path&gt; &lt;old&gt;..&lt;new&gt;:</c>, <c>... (new submodule)</c>,
    /// <c>... contains modified content</c>, the path raw; the log lines under it are indented
    /// (<c>  &gt; subject</c>), so this never sits inside a hunk or another summary.</summary>
    internal static bool IsSubmoduleLine(string line) => line.StartsWith(SubmodulePrefix, StringComparison.Ordinal);

    internal const string SubmodulePrefix = "Submodule ";

    /// <summary>A line that starts an entry of <see cref="SplitFiles"/>: a file header, an unmerged path or a submodule
    /// summary.</summary>
    internal static bool IsEntryHeader(string line) =>
        IsFileHeader(line) || IsUnmergedPath(line) || IsSubmoduleLine(line);

    // MARK: - Answers

    /// <summary>True when a line starts with a git conflict marker: exactly seven <c>&lt;</c>, <c>|</c>, <c>=</c> or
    /// <c>&gt;</c> at the start of the line, then the end of the line or whitespace (git writes <c>&lt;&lt;&lt;&lt;&lt;&lt;&lt; ours</c>,
    /// <c>|||||||</c>, <c>=======</c>, <c>&gt;&gt;&gt;&gt;&gt;&gt;&gt; theirs</c>). Only the start of a line counts, as for git; a longer run
    /// such as a <c>==========</c> banner does not.</summary>
    public static bool HasConflictMarker(string text)
    {
        // Lines end at "\n" or "\r\n" only (the Swift separators), empty ones skipped.
        var pieces = text.Split('\n');
        for (var index = 0; index < pieces.Length; index++)
        {
            var line = index < pieces.Length - 1 && pieces[index].EndsWith('\r') ? pieces[index][..^1] : pieces[index];
            if (line.Length == 0 || "<|=>".IndexOf(line[0], StringComparison.Ordinal) < 0)
                continue;
            var run = 0;
            while (run < line.Length && line[run] == line[0])
                run++;
            if (run != 7)
                continue;
            // The Character after the run: whitespace (a CRLF too), or none.
            if (run == line.Length || char.IsWhiteSpace(line[run]))
                return true;
        }

        return false;
    }

    /// <summary>
    /// A suggested resolution as region text for <see cref="ThreeWayMerge.SetManualText"/>: its line breaks are the
    /// file's (<paramref name="lineBreak"/>, a model answers with whatever it likes), and it ends with one exactly when
    /// <paramref name="finalBreak"/> (<see cref="ThreeWayMerge.NeedsFinalBreak"/>). The answer always ends with a break
    /// (the end marker stands on its own line), so a region ending a file without a final newline drops it; one that
    /// needs it gets the file's own break, as <c>SetManualText</c> would add a bare LF. Empty stays empty (both sides
    /// deleted).
    /// </summary>
    public static string ResolutionText(string answer, string lineBreak, bool finalBreak)
    {
        var text = answer.Replace("\r\n", "\n", StringComparison.Ordinal);
        // Bytes, not Characters: a CRLF is one Character, and "\r\r\n" still ends with one here.
        if (text.EndsWith('\n'))
        {
            if (!finalBreak)
                text = text[..^1];
        }
        else if (finalBreak && text.Length > 0)
        {
            text += "\n";
        }

        return lineBreak == "\n" ? text : text.Replace("\n", lineBreak, StringComparison.Ordinal);
    }

    /// <summary><paramref name="text"/> cut after each LF, so joining the pieces gives <paramref name="text"/>
    /// back.</summary>
    internal static List<string> LinesKeepingBreaks(string text)
    {
        var lines = new List<string>();
        var start = 0;
        while (text.IndexOf('\n', start) is var newline and >= 0)
        {
            lines.Add(text[start..(newline + 1)]);
            start = newline + 1;
        }

        if (start < text.Length)
            lines.Add(text[start..]);
        return lines;
    }

    // MARK: - Swift text semantics (Windows: helpers for the Swift String calls the port mirrors)

    /// <summary>Swift's <c>Character.isNewline</c> for one UTF-16 unit: U+000A-U+000D, U+0085, U+2028, U+2029.</summary>
    internal static bool IsNewline(char character) =>
        character is >= '\n' and <= '\r' or '\u0085' or '\u2028' or '\u2029';

    /// <summary>Swift's <c>trimmingCharacters(in: .whitespaces)</c>: space separators and tab, and
    /// <paramref name="also"/> when given, at both ends.</summary>
    internal static string TrimWhitespace(string text, char? also = null)
    {
        bool IsSpace(char character) =>
            character == '\t' || character == also
            || CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.SpaceSeparator;
        var start = 0;
        var end = text.Length;
        while (start < end && IsSpace(text[start]))
            start++;
        while (end > start && IsSpace(text[end - 1]))
            end--;
        return text[start..end];
    }

    /// <summary>Whether <paramref name="text"/> is empty once its whitespace and line breaks are trimmed.</summary>
    internal static bool IsBlank(string text) => text.AsSpan().Trim().IsEmpty;

    /// <summary>Swift's <c>prefix(_:)</c> on a String: the first <paramref name="count"/> Characters (text
    /// elements).</summary>
    internal static string CharacterPrefix(string text, int count)
    {
        var index = 0;
        for (var taken = 0; taken < count && index < text.Length; taken++)
            index += StringInfo.GetNextTextElementLength(text, index);
        return index >= text.Length ? text : text[..index];
    }

    /// <summary>Swift's <c>count</c> on a String: its Characters (text elements).</summary>
    internal static int CharacterCount(string text) => new StringInfo(text).LengthInTextElements;

    /// <summary>Swift's <c>suffix(_:)</c> on a String: the last <paramref name="count"/> Characters.</summary>
    internal static string CharacterSuffix(string text, int count)
    {
        var skip = CharacterCount(text) - count;
        if (skip <= 0)
            return text;
        var index = 0;
        for (var skipped = 0; skipped < skip; skipped++)
            index += StringInfo.GetNextTextElementLength(text, index);
        return text[index..];
    }

    /// <summary>Swift's <c>split(omittingEmptySubsequences:whereSeparator: \.isNewline)</c>: a CRLF is one
    /// separator.</summary>
    internal static List<string> SplitLines(string text, bool omittingEmpty = true)
    {
        var lines = new List<string>();
        var start = 0;
        var index = 0;
        while (index < text.Length)
        {
            if (!IsNewline(text[index]))
            {
                index++;
                continue;
            }

            if (!omittingEmpty || index > start)
                lines.Add(text[start..index]);
            index += text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n' ? 2 : 1;
            start = index;
        }

        if (!omittingEmpty || start < text.Length)
            lines.Add(text[start..]);
        return lines;
    }

    internal static int Utf8(string text) => Encoding.UTF8.GetByteCount(text);
}
