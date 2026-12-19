// What of a diff an AI request may see: a repo's `.aiignore` (a gitignore subset) keeps files out of every AI request,
// and lock or generated files are cut to their header because their contents only waste the size budget. `.aiignore`
// is privacy-grade, so the paths of a file are read from every line that names them (header, renames, `---`/`+++`),
// C-quoted paths are unquoted, and a header whose split is ambiguous is checked every way it can be read (fail closed).
// `AIPrompts.Filtered` applies both before `Budgeted`. `AIIgnore.LoadAsync` reads a worktree's `.aiignore` (throwing on
// anything but a small regular file), and `FilteredUnlessAllIgnored` reports a diff that `.aiignore` emptied, so neither
// case sends unfiltered or empty content.
//
// Ported from AIDiffFilter.swift at ee39bcc. Windows: `.aiignore` is read without following a link by checking its
// attributes first (a reparse point of any kind, a folder or a device is refused) instead of O_NOFOLLOW, and refused
// when the index tracks it as a symlink (`LoadAsync`, as `core.symlinks=false` checks one out as a plain file); a path
// written with `\` (Windows output) is also read with `/` separators, so a Windows path form never slips past a rule;
// `DroppingIgnoredLines` also reads C-quoted spans and the rules a word split cannot catch (`MayNameSpannedRule`),
// with bounded work per line; `Filtered` also reads `* Unmerged path` and `Submodule` summary entries; and
// `AIIgnore.Matches` bounds its work per path (a path too long, too deep or too costly to read counts as matched).
// After the open, `Load` checks the leaf and its folder chain for a link again and that the opened length is the one
// seen at the pre-check; the residual is a swap in the microseconds between that second check and the first read (a
// handle-based identity check would need Platform code).
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Histq.Core;

/// <summary>
/// The patterns of a <c>.aiignore</c> file: <c>#</c> comments, blank lines, <c>*</c> and <c>?</c> (never across
/// <c>/</c>), <c>**</c> (any number of folders), <c>[...]</c> classes (ranges, <c>!</c> or <c>^</c> negation), <c>\</c>
/// escapes (<c>\#</c>, <c>\!</c>, <c>\ </c> for a trailing space), a trailing <c>/</c> (folders only) and a leading or
/// inner <c>/</c> (anchored to the repo root); a pattern without a slash matches a name at any depth. Matching ignores
/// case so that it only ever over-excludes (the safe error): a class matches when any case of the character would. As in
/// gitignore, a file is matched when a pattern matches its path or any folder above it. <c>!</c> negation is not
/// supported: such lines are ignored.
/// </summary>
public sealed class AIIgnore : IEquatable<AIIgnore>
{
    internal sealed record Rule(IReadOnlyList<string> Segments, bool Anchored, bool FoldersOnly)
    {
        public bool Equals(Rule? other) =>
            other is not null && Anchored == other.Anchored && FoldersOnly == other.FoldersOnly
            && Segments.SequenceEqual(other.Segments, StringComparer.Ordinal);

        public override int GetHashCode() => HashCode.Combine(Anchored, FoldersOnly, Segments.Count);
    }

    internal IReadOnlyList<Rule> Rules { get; }

    public AIIgnore(string text)
    {
        var rules = new List<Rule>();
        foreach (var rawLine in AIPrompts.SplitLines(text))
        {
            // A BOM would otherwise stick to the first pattern and silently disable it.
            var line = AIPrompts.TrimWhitespace(rawLine, also: '\uFEFF');

            // `\ ` keeps the trailing space the trim just took.
            if (line.EndsWith('\\') && rawLine.Contains(line + " ", StringComparison.Ordinal))
                line += " ";
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith('!'))
                continue;
            var foldersOnly = line.EndsWith('/');
            if (foldersOnly)
                line = line[..^1];
            var anchored = line.Contains('/', StringComparison.Ordinal);
            var segments = line.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
                continue;
            rules.Add(new Rule(segments, anchored, foldersOnly));
        }

        Rules = rules;
        // Windows: built here, once, so concurrent readers never race on a lazy cache.
        SpannedRules = rules.Where(IsSpanned).Select(SpannedPattern).ToList();
    }

    /// <summary>True when <paramref name="path"/> (relative to the repo root, <c>/</c>-separated) or a folder above it is
    /// matched. With <paramref name="orFolder"/>, <paramref name="path"/> itself is also read as a folder (folders-only
    /// rules apply to it), for a path that may name either. Windows: a path holding <c>\</c> is also read with
    /// <c>/</c> in its place (a name never holds <c>\</c> on Windows), which can only match more.</summary>
    /// <remarks>Windows: bounded work, fail closed (the Mac has the same cost, unbounded): matching is quadratic in a
    /// path's folders (every folder it may end at, every anchored rule's segments against every folder before it), so a
    /// path over <see cref="MaxMatchCharacters"/> characters or <see cref="MaxMatchSegments"/> parts, or whose matching
    /// would cost more than <see cref="MaxMatchWork"/> (<see cref="Cost"/>), is treated as matched.</remarks>
    public bool Matches(string path, bool orFolder = false) =>
        Matches(path, orFolder, new AIPrompts.WorkBudget(MaxMatchWork));

    /// <summary><see cref="Matches(string, bool)"/> charging <paramref name="budget"/>; with a null budget, only the
    /// length and part caps apply (for a caller that charged the work itself: <see cref="AIPrompts.NamesIgnored"/>).
    /// True when the budget is used up (fail closed).</summary>
    internal bool Matches(string path, bool orFolder, AIPrompts.WorkBudget? budget)
    {
        if (path.Length > MaxMatchCharacters)
            return true;
        var segments = 1 + path.Count(character => character is '/' or '\\');
        if (segments > MaxMatchSegments || (budget is not null && !budget.Spend(Cost(1, segments, path.Length))))
            return true;
        return MatchesSlashPath(path, orFolder)
               || (path.Contains('\\', StringComparison.Ordinal)
                   && MatchesSlashPath(path.Replace('\\', '/'), orFolder));
    }

    /// <summary>Windows: the longest path <see cref="Matches(string, bool)"/> reads, in UTF-16 code units; a longer one
    /// is treated as matched.</summary>
    internal const int MaxMatchCharacters = 4096;

    /// <summary>Windows: the most parts (cut at <c>/</c> and <c>\</c>) a path <see cref="Matches(string, bool)"/> reads
    /// may have; one with more is treated as matched.</summary>
    internal const int MaxMatchSegments = 512;

    /// <summary>Windows: the work one <see cref="Matches(string, bool)"/> may spend, in the units of
    /// <see cref="AIPrompts.WorkBudget"/>.</summary>
    internal const long MaxMatchWork = 20_000_000;

    /// <summary>Windows: the rule count <see cref="Cost"/> charges at most, so the cost never overflows (a 64 KB
    /// <c>.aiignore</c> holds at most about 32 000 rules).</summary>
    internal const int MaxChargedRules = 10_000;

    /// <summary>Windows: the work of reading a path of <paramref name="segments"/> parts and
    /// <paramref name="characters"/> characters from <paramref name="starts"/> of its folders on: the rules (at most
    /// <see cref="MaxChargedRules"/>) times, for each start, its parts times its parts and characters (plus a little),
    /// saturating at <see cref="long.MaxValue"/>.</summary>
    internal long Cost(long starts, long segments, long characters)
    {
        var cost = (double)Math.Min(Rules.Count, MaxChargedRules)
                   * (starts * (double)segments * (16.0 * segments + characters) + 256);
        return cost >= long.MaxValue ? long.MaxValue : (long)cost;
    }

    private bool MatchesSlashPath(string path, bool orFolder)
    {
        var components = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var end = 0; end < components.Length; end++)
        {
            var prefix = components[..(end + 1)];
            var isFolder = orFolder || end < components.Length - 1;
            foreach (var rule in Rules)
            {
                if (!isFolder && rule.FoldersOnly)
                    continue;
                var matched = rule.Anchored
                    ? MatchSegments(rule.Segments, prefix)
                    : Glob(rule.Segments[0], prefix[^1]);
                if (matched)
                    return true;
            }
        }

        return false;
    }

    /// <summary>Pattern segments against path segments: <c>**</c> matches any number of segments (one or more when it
    /// ends the pattern, as <c>dir/**</c> matches what is inside <c>dir</c>). Dynamic programming, so many <c>**</c>
    /// never blow up.</summary>
    internal static bool MatchSegments(IReadOnlyList<string> pattern, IReadOnlyList<string> path)
    {
        // `next[j]`: pattern[(i + 1)...] matches path[j...].
        var next = new bool[path.Count + 1];
        next[path.Count] = true;
        for (var i = pattern.Count - 1; i >= 0; i--)
        {
            var row = new bool[path.Count + 1];
            for (var j = path.Count; j >= 0; j--)
            {
                if (pattern[i] == "**")
                {
                    row[j] = i == pattern.Count - 1 ? j < path.Count : next[j] || (j < path.Count && row[j + 1]);
                }
                else
                {
                    row[j] = j < path.Count && Glob(pattern[i], path[j]) && next[j + 1];
                }
            }

            next = row;
        }

        return next[0];
    }

    /// <summary>One token of a pattern segment: a run of anything, one character, a bracket class or a literal.</summary>
    internal abstract record Token
    {
        private Token()
        {
        }

        public sealed record Star : Token;

        public sealed record Any : Token;

        public sealed record Set(IReadOnlyList<(string Low, string High)> Ranges, bool Negated) : Token;

        public sealed record Literal(string Character) : Token;

        /// <summary>Literals ignore case; a class is tried with <paramref name="character"/> and its lower and upper
        /// case, and matches when any of them is inside (or, negated, outside) its ranges, so a case difference never
        /// lets a name through.</summary>
        public bool Matches(string character)
        {
            switch (this)
            {
                case Literal literal:
                    return string.Equals(literal.Character.ToLowerInvariant(), character.ToLowerInvariant(),
                        StringComparison.Ordinal);
                case Set set:
                    var variants = new[] { character, character.ToLowerInvariant(), character.ToUpperInvariant() }
                        .Where(variant => AIPrompts.CharacterCount(variant) == 1);
                    return variants.Any(variant => set.Ranges.Any(range =>
                        SwiftJson.CompareScalars(range.Low, variant) <= 0
                        && SwiftJson.CompareScalars(variant, range.High) <= 0) != set.Negated);
                default:
                    return true;
            }
        }
    }

    /// <summary>A pattern segment as tokens: <c>\x</c> is a literal x; <c>[...]</c> a class with ranges, <c>!</c> or
    /// <c>^</c> negation, a <c>]</c> first and a <c>-</c> first or last taken literally. An unterminated <c>[</c> and a
    /// trailing <c>\</c> are literals.</summary>
    internal static List<Token> Tokens(IReadOnlyList<string> pattern)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < pattern.Count)
        {
            var c = pattern[i];
            i++;
            switch (c)
            {
                case "*":
                    tokens.Add(new Token.Star());
                    break;
                case "?":
                    tokens.Add(new Token.Any());
                    break;
                case "\\" when i < pattern.Count:
                    tokens.Add(new Token.Literal(pattern[i]));
                    i++;
                    break;
                case "[":
                    if (Bracket(pattern, i) is (var set, var end))
                    {
                        tokens.Add(set);
                        i = end;
                    }
                    else
                    {
                        tokens.Add(new Token.Literal(c));
                    }

                    break;
                default:
                    tokens.Add(new Token.Literal(c));
                    break;
            }
        }

        return tokens;
    }

    /// <summary>The class opened by the <c>[</c> before <paramref name="start"/>, and the index after its <c>]</c>; null
    /// when it is not closed.</summary>
    internal static (Token Set, int End)? Bracket(IReadOnlyList<string> p, int start)
    {
        var i = start;
        var negated = i < p.Count && (p[i] == "!" || p[i] == "^");
        if (negated)
            i++;
        var items = new List<string>();
        var escaped = new List<bool>();
        while (i < p.Count && (p[i] != "]" || items.Count == 0))
        {
            if (p[i] == "\\" && i + 1 < p.Count)
            {
                i++;
                escaped.Add(true);
            }
            else
            {
                escaped.Add(false);
            }

            items.Add(p[i]);
            i++;
        }

        if (i >= p.Count)
            return null;
        var ranges = new List<(string, string)>();
        var k = 0;
        while (k < items.Count)
        {
            if (k + 2 < items.Count && items[k + 1] == "-" && !escaped[k + 1])
            {
                ranges.Add((items[k], items[k + 2]));
                k += 3;
            }
            else
            {
                ranges.Add((items[k], items[k]));
                k++;
            }
        }

        return (new Token.Set(ranges, negated), i + 1);
    }

    /// <summary>One name against one pattern segment (<c>*</c> any run, <c>?</c> one character, <c>[...]</c> a class,
    /// <c>\</c> an escape), case-insensitively as <see cref="Token.Matches"/> (over-excluding is the safe error), by
    /// Characters so a decomposed (NFD) file name still matches a composed pattern (Windows: both are composed to NFC
    /// first, as Swift compares Characters by canonical equivalence). Backtracks only to the last <c>*</c>, so it stays
    /// linear-ish.</summary>
    internal static bool Glob(string pattern, string name) => Glob(Tokens(Characters(pattern)), Characters(name));

    private static bool Glob(List<Token> p, List<string> n)
    {
        var pi = 0;
        var ni = 0;
        int? star = null;
        var starName = 0;
        while (ni < n.Count)
        {
            if (pi < p.Count && p[pi] is Token.Star)
            {
                star = pi;
                starName = ni;
                pi++;
            }
            else if (pi < p.Count && p[pi].Matches(n[ni]))
            {
                pi++;
                ni++;
            }
            else if (star is { } last)
            {
                pi = last + 1;
                starName++;
                ni = starName;
            }
            else
            {
                return false;
            }
        }

        while (pi < p.Count && p[pi] is Token.Star)
            pi++;
        return pi == p.Count;
    }

    /// <summary><paramref name="text"/>'s Characters (text elements), composed to NFC first when it is well
    /// formed.</summary>
    private static List<string> Characters(string text)
    {
        try
        {
            text = text.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // An unpaired surrogate: compared as it is.
        }

        var characters = new List<string>();
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
            characters.Add(enumerator.GetTextElement());
        return characters;
    }

    /// <summary>
    /// Windows (not on the Mac at ee39bcc): true when <paramref name="text"/> (a line of git's or a hook's output) may
    /// name a file of a rule a word split cannot catch (<see cref="IsSpanned"/>): its segments must appear in order,
    /// joined by <c>/</c> or <c>\</c> (anything between across a middle <c>**</c>), anywhere in the text, each glob as
    /// written but with every <c>*</c> also crossing separators (<see cref="SpannedPattern"/>). Any line naming a
    /// matched path holds that, so it over-excludes, the safe error. Windows: the text is also read with every run of
    /// <c>/</c> and <c>\</c> folded into one <c>/</c>, as JSON, Node and Python print a path's <c>\</c> doubled
    /// (<c>'C:\\repo\\my dir\\secret.txt'</c>); either reading matching is enough, so the fold only adds drops.
    /// </summary>
    internal bool MayNameSpannedRule(string text)
    {
        if (SpannedRules.Count == 0)
            return false;
        var characters = Characters(text);
        if (SpannedRules.Any(pattern => Glob(pattern, characters)))
            return true;
        var folded = FoldedSeparators(text);
        if (folded == text)
            return false;
        var foldedCharacters = Characters(folded);
        return SpannedRules.Any(pattern => Glob(pattern, foldedCharacters));
    }

    /// <summary>Windows: <paramref name="text"/> with every run of two or more <c>/</c> and <c>\</c> as one
    /// <c>/</c>.</summary>
    private static string FoldedSeparators(string text)
    {
        var folded = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var separator = text[index] is '/' or '\\';
            if (separator && index + 1 < text.Length && text[index + 1] is '/' or '\\')
            {
                while (index + 1 < text.Length && text[index + 1] is '/' or '\\')
                    index++;
                folded.Append('/');
                continue;
            }

            folded.Append(text[index]);
        }

        return folded.ToString();
    }

    /// <summary>The patterns, one per rule, of <see cref="MayNameSpannedRule"/> (only the rules
    /// <see cref="IsSpanned"/> keeps).</summary>
    private IReadOnlyList<List<Token>> SpannedRules { get; }

    /// <summary>Windows: how many rules <see cref="MayNameSpannedRule"/> reads a line with (its work per
    /// Character).</summary>
    internal int SpannedRuleCount => SpannedRules.Count;

    /// <summary>
    /// Windows: whether <paramref name="rule"/> can match a path that a word split of a line misses, so a line must also
    /// be read across words: a segment holds a character words split at (a space, parentheses, a quote, an escaped
    /// <c>*</c>), a <c>?</c>, a class that may hold one (negated, with a range or with such a character), or a <c>*</c>
    /// that is neither the rule's first token nor its last; or a whole <c>*</c> is not the last segment, or a whole
    /// <c>**</c> sits between two segments (both may stand for folders with spaces). A leading <c>*</c> or <c>**</c>
    /// is caught as a word is read from each of its folders on, a trailing one as the word (cut where the name has a
    /// space) still matches with that <c>*</c> shorter, or, ending in <c>/</c> or <c>\</c>, is read as a folder with
    /// content (<see cref="AIPrompts.DroppingIgnoredLines"/>): so <c>vault/**</c> never drops "vault unavailable" and
    /// <c>.env*</c> never drops <c>process.env.X</c>. A folders-only rule gets no trailing exemption (its word is read
    /// as a file: <c>backup*/</c> with <c>backup (old)/db.sql</c>).
    /// </summary>
    private static bool IsSpanned(Rule rule)
    {
        var segments = rule.Segments;
        for (var k = 0; k < segments.Count; k++)
        {
            var last = k == segments.Count - 1 && !rule.FoldersOnly;
            if (segments[k] == "**")
            {
                if (k > 0 && !last)
                    return true;
                continue;
            }

            if (segments[k] == "*")
            {
                if (!last)
                    return true;
                continue;
            }

            var tokens = Tokens(Characters(segments[k]));
            for (var t = 0; t < tokens.Count; t++)
            {
                var spans = tokens[t] switch
                {
                    Token.Literal literal => !AIPrompts.IsPathCharacter(literal.Character),
                    Token.Any => true,
                    Token.Set set => set.Negated || set.Ranges.Any(range =>
                        range.Low != range.High || !AIPrompts.IsPathCharacter(range.Low)),
                    _ => !(k == 0 && t == 0) && !(last && t == tokens.Count - 1),
                };
                if (spans)
                    return true;
            }
        }

        return false;
    }

    /// <summary>Windows: <paramref name="rule"/> as one pattern over a whole line: <c>*</c>, its segments joined by a
    /// <c>/</c>-or-<c>\</c> class, <c>*</c>. A whole <c>**</c> is a <c>*</c> with no separator after it (zero or more
    /// folders: <c>a/**/b</c> is <c>*a[/\]*b*</c>). A folders-only rule ends in a separator before the last <c>*</c>
    /// (<c>backup*/</c> is <c>*backup*[/\]*</c>), as a file inside the folder is named after one.</summary>
    private static List<Token> SpannedPattern(Rule rule)
    {
        var separator = new Token.Set([("/", "/"), ("\\", "\\")], false);
        var pattern = new List<Token> { new Token.Star() };
        var separate = false;
        foreach (var segment in rule.Segments)
        {
            if (separate)
                pattern.Add(separator);
            if (segment == "**")
            {
                pattern.Add(new Token.Star());
                separate = false;
                continue;
            }

            pattern.AddRange(Tokens(Characters(segment)));
            separate = true;
        }

        if (rule.FoldersOnly)
            pattern.Add(separator);
        pattern.Add(new Token.Star());
        return pattern;
    }

    /// <summary>Why a <c>.aiignore</c> could not be loaded: it exists but is a link, not a regular file, over 64 KB,
    /// not valid text or unreadable (Swift's <c>LoadError.unreadable</c>).</summary>
    public sealed class LoadError() : Exception("The .aiignore file could not be read.");

    /// <summary>The longest <c>.aiignore</c> read, in bytes.</summary>
    internal const int LoadLimit = 64 * 1024;

    /// <summary>
    /// The <c>.aiignore</c> of <paramref name="worktree"/> (<see cref="Load"/>), checked against the index too: throws
    /// <see cref="LoadError"/> when git tracks a <c>.aiignore</c> (in any case, at any stage) that is not a regular file,
    /// or when git fails. Windows (not on the Mac at ee39bcc, where O_NOFOLLOW refuses the link itself): with Git for
    /// Windows' default <c>core.symlinks=false</c>, a tracked symlink (mode 120000) is checked out as a regular file
    /// holding the link's target path, which would be read as the rules (fail open), so its index entry decides. git
    /// runs in <paramref name="worktree"/> with <paramref name="env"/>; <c>--icase-pathspecs</c> also finds a
    /// <c>.AIIGNORE</c> entry, which Windows opens as <c>.aiignore</c>, with <c>GIT_LITERAL_PATHSPECS=0</c> (git refuses
    /// the two together).
    /// </summary>
    public static async Task<AIIgnore?> LoadAsync(
        string worktree, GitRunner runner, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        if (Load(worktree) is not { } ignore)
            return null;
        var gitEnv = new Dictionary<string, string>(env, GitRunner.EnvironmentKeyComparer)
        {
            ["GIT_LITERAL_PATHSPECS"] = "0",
        };
        GitResult result;
        try
        {
            result = await runner.RunAsync(["--icase-pathspecs", "ls-files", "-s", "-z", "--", ".aiignore"],
                worktree, gitEnv, ct: ct).ConfigureAwait(false);
        }
        catch (GitError)
        {
            throw new LoadError();
        }

        // `<mode> <object> <stage>\t<path>` records: only a regular file (100644, or 100755) is read as written.
        foreach (var entry in result.Text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!entry.StartsWith("100644 ", StringComparison.Ordinal)
                && !entry.StartsWith("100755 ", StringComparison.Ordinal))
            {
                throw new LoadError();
            }
        }

        return ignore;
    }

    /// <summary>
    /// The <c>.aiignore</c> file of <paramref name="worktree"/>, without the index check of <see cref="LoadAsync"/>
    /// (callers use that): only a regular file of at most 64 KB, never read through a link; null when it is missing. One
    /// that exists but is anything else, too big or unreadable throws <see cref="LoadError"/>, so nothing is sent
    /// unfiltered. Windows: its attributes are read first (the entry itself, not what a link points at), and a reparse
    /// point of any kind (a symlink, a junction, a mount point), a folder or a device is refused before the file is
    /// opened (a folder or device again from the opened handle); the read is capped at 64 KB + 1 byte, and the text is
    /// decoded by its BOM (<see cref="Decoded"/>).
    /// </summary>
    internal static AIIgnore? Load(string worktree)
    {
        var path = Path.Combine(worktree, ".aiignore");
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            throw new LoadError();
        }

        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw new LoadError();

        try
        {
            var seenLength = new FileInfo(path).Length;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1);
            // Windows: the opened handle is checked too, so what was read is a regular file, never a folder or a
            // device (the open follows a link, so a link swapped in after the check above shows its target here).
            if ((File.GetAttributes(stream.SafeFileHandle)
                 & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            {
                throw new LoadError();
            }

            // After the open, the leaf and the folder chain are looked at again and the opened length must be the one
            // seen before: a link or a file swapped in between throws, as a link does at the first check.
            if (RepoPath.IsLinkEntry(path) || RepoPath.IsBelowLink(worktree, ".aiignore", leaf: true)
                || stream.Length != seenLength)
            {
                throw new LoadError();
            }

            if (stream.Length > LoadLimit)
                throw new LoadError();
            var data = new byte[LoadLimit + 1];
            var count = 0;
            while (count < data.Length && stream.Read(data, count, data.Length - count) is var read and > 0)
                count += read;
            if (count > LoadLimit)
                throw new LoadError();
            return new AIIgnore(Decoded(data.AsSpan(0, count)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
                                          or ArgumentException)
        {
            throw new LoadError();
        }
    }

    /// <summary>The text of a <c>.aiignore</c>'s bytes. Windows: Windows PowerShell 5.1 writes UTF-16LE with a BOM
    /// (<c>"secrets/" &gt; .aiignore</c>), so the encoding follows the BOM: UTF-8 (dropped), UTF-16LE or UTF-16BE; a
    /// UTF-32 BOM, invalid bytes in any of them or a NUL in the text throws <see cref="LoadError"/> (fail closed), as
    /// misread patterns would match nothing and let ignored files through. Without a BOM the bytes are strict
    /// UTF-8.</summary>
    private static string Decoded(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0x00, 0x00])
            || bytes.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xFE, 0xFF]))
        {
            throw new LoadError();
        }

        string text;
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            text = new UTF8Encoding(false, true).GetString(bytes[3..]);
        else if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
            text = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true)
                .GetString(bytes[2..]);
        else if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
            text = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true)
                .GetString(bytes[2..]);
        else
            text = new UTF8Encoding(false, true).GetString(bytes);
        if (text.Contains('\0', StringComparison.Ordinal))
            throw new LoadError();
        return text;
    }

    /// <summary>A fingerprint of the rules <paramref name="ignore"/> applies (null: no <c>.aiignore</c>), so a saved AI
    /// chat context can tell whether it was filtered with the rules in force now. Comments and blank lines do not change
    /// it. The Mac's digest of the same rules, byte for byte.</summary>
    public static string Digest(AIIgnore? ignore)
    {
        if (ignore is null)
            return "none";
        // Every part length-prefixed, so two rule lists never write the same text.
        var text = new StringBuilder();
        foreach (var rule in ignore.Rules)
        {
            text.Append(rule.Anchored ? 1 : 0).Append(rule.FoldersOnly ? 1 : 0)
                .Append(rule.Segments.Count.ToString(CultureInfo.InvariantCulture)).Append(';');
            foreach (var segment in rule.Segments)
                text.Append(AIPrompts.Utf8(segment).ToString(CultureInfo.InvariantCulture)).Append(':').Append(segment);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    public bool Equals(AIIgnore? other) => other is not null && Rules.SequenceEqual(other.Rules);

    public override bool Equals(object? obj) => Equals(obj as AIIgnore);

    public override int GetHashCode() => Rules.Count;
}

public static partial class AIPrompts
{
    /// <summary><see cref="Filtered"/>, or null when <c>.aiignore</c> left out every file (only the closing note would be
    /// sent). An empty diff is returned as it is.</summary>
    public static string? FilteredUnlessAllIgnored(string diff, AIIgnore? ignore)
    {
        var kept = Filtered(diff, ignore);
        // Windows: a kept unmerged path is a file left too.
        var hasFile = kept.Split('\n', StringSplitOptions.RemoveEmptyEntries).Any(IsEntryHeader);
        return kept == diff || hasFile ? kept : null;
    }

    /// <summary>
    /// <paramref name="text"/> (git's or a hook's output) without the lines that name a file <paramref name="ignore"/>
    /// excludes, and a closing line "(N lines naming files excluded by .aiignore left out)" when any went (the lines then
    /// end in <c>\n</c>); null <paramref name="ignore"/>, or no such line, returns <paramref name="text"/> as it is. Fails
    /// closed: a line is split into words at every character a path rarely holds (spaces, quotes, <c>:</c>, brackets,
    /// commas), and each word, as written and without its closing dots, is checked whole and from each of its folders on
    /// (so <c>/abs/repo/secrets/key</c>, <c>a/secrets/key</c> and <c>./secrets/key</c> all match <c>secrets/**</c>).
    /// Only the naming line goes: output printed under it without the path (a code frame) stays. Windows: a word's
    /// folders are cut at <c>\</c> too, so <c>C:\repo\secrets\key</c>, <c>.\secrets\key</c> and <c>..\secrets\key</c>
    /// match as well; and (not on the Mac at ee39bcc) a word ending in <c>/</c> or <c>\</c> is also read as a folder
    /// and as a folder with content (<c>secrets/(draft) key.txt</c> under <c>secrets/</c> or <c>secrets/**</c>), a line
    /// also goes when a rule a word split cannot catch may match in it (<see cref="AIIgnore.MayNameSpannedRule"/>: a
    /// name with spaces or parentheses), when a C-quoted span in it (<c>"caf\303\251/secret.txt"</c>, tried from each
    /// <c>"</c> not inside a span already read) names an ignored file whole or by its words, and when it cannot be read
    /// safely: a quoted span that is not UTF-8; an octal escape of a byte git quotes outside every span read while a
    /// <c>"</c> could open or close a name that could not be unquoted (an unclosed or cut quote: one before the escape
    /// that no span could be read from, one no span covers, or any after the escape); a line over 16 KiB, with over
    /// 256 span starts to try, or whose words need more than <see cref="MaxLineWork"/> to read (bounded work, so a
    /// line of <c>\"</c> pairs or a word of <c>a/a/a/...</c> is never slow). A Windows path with an escape-like
    /// <c>\2025</c> and no quote after it stays.
    /// </summary>
    public static string DroppingIgnoredLines(string text, AIIgnore? ignore)
    {
        if (ignore is null)
            return text;
        var dropped = 0;
        var kept = SplitLines(text, omittingEmpty: false).Where(line =>
        {
            var named = LineNamesIgnored(line, ignore);
            if (named)
                dropped++;
            return !named;
        }).ToList();
        if (dropped == 0)
            return text;
        var output = string.Join("\n", kept);
        if (output.Length > 0 && !output.EndsWith('\n'))
            output += "\n";
        return output + $"({dropped} line{(dropped == 1 ? "" : "s")} naming files excluded by .aiignore left out)";
    }

    /// <summary>Whether <paramref name="line"/> names a file <paramref name="ignore"/> excludes, or cannot be read
    /// safely (<see cref="DroppingIgnoredLines"/>).</summary>
    private static bool LineNamesIgnored(string line, AIIgnore ignore)
    {
        // Windows: the work per line is bounded; a line too long to read within it goes (fail closed).
        var bytes = Encoding.UTF8.GetBytes(line);
        var budget = new WorkBudget(MaxLineWork);
        if (bytes.Length > MaxReadLineBytes || TextNamesIgnored(line, ignore, budget))
            return true;

        // Windows: every C-quoted span, tried from each `"` (a stray one before it never hides the real one) but those
        // strictly inside a span already read (an escaped quote), is read whole and by its words.
        var covered = new bool[bytes.Length];
        var closing = -1;
        var starts = 0;
        var firstFailed = int.MaxValue;
        var uncoveredQuote = false;
        for (var start = 0; start < bytes.Length; start++)
        {
            if (bytes[start] != (byte)'"' || start < closing)
                continue;
            if (++starts > MaxQuoteStarts)
                return true;
            if (PathQuoting.Unquote(bytes.AsSpan(start)) is not (var name, var end))
            {
                // A quote no span could be read from: it may open a cut name (or close one whose start was cut).
                firstFailed = Math.Min(firstFailed, start);
                uncoveredQuote |= !covered[start];
                continue;
            }

            string content;
            try
            {
                content = StrictUtf8.GetString(name);
            }
            catch (ArgumentException)
            {
                return true;
            }

            if (CandidateNamesIgnored(content, ignore, budget) || TextNamesIgnored(content, ignore, budget))
            {
                return true;
            }

            Array.Fill(covered, true, start, end);
            closing = start + end - 1;
        }

        // Windows: an escape of a byte git quotes (a control byte or one past ASCII) that no span above read, after a
        // quote no span could be read from, in a line with a quote no span covers, or with any quote after it (a quoted
        // name cut from the left, `\303\251/x.txt" => "ok"`, whose closing quote a later span took): part of a name that
        // cannot be unquoted (an unclosed quote, a cut line), so the line goes. Without such a quote it is not git's
        // quoting (a Windows path: `C:\work\2025\a.ts`), so it stays; with a quote after it, a Windows path goes too
        // (`C:\work\2025\a.ts(1,1): cannot find "x"`), the accepted cost of failing closed.
        var lastQuote = Array.LastIndexOf(bytes, (byte)'"');
        for (var index = 0; index + 3 < bytes.Length; index++)
        {
            if (bytes[index] == (byte)'\\' && !covered[index]
                && (uncoveredQuote || firstFailed < index || lastQuote > index)
                && QuotedByteEscape(bytes.AsSpan(index + 1, 3)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Windows: the longest line <see cref="DroppingIgnoredLines"/> reads, in UTF-8 bytes; a longer one goes
    /// whole.</summary>
    internal const int MaxReadLineBytes = 16 * 1024;

    /// <summary>Windows: the most <c>"</c> a line's C-quoted spans are tried from; a line with more goes
    /// whole.</summary>
    internal const int MaxQuoteStarts = 256;

    /// <summary>Windows: the work <see cref="DroppingIgnoredLines"/> may spend on one line, in the units of
    /// <see cref="WorkBudget"/> (about 2 ns each on an M-series Mac, so a line takes at most about 150 ms there); a line
    /// that needs more goes whole. Reading a word is cubic in its folders (every folder it may start at, every folder
    /// it may end at, every rule) and grows with their length, so a 512-byte <c>a/a/a/...</c> word took 49 s
    /// unbounded.</summary>
    internal const long MaxLineWork = 80_000_000;

    /// <summary>Windows: what is left of a line's <see cref="MaxLineWork"/>: each word read costs the rules (at most
    /// <see cref="AIIgnore.MaxChargedRules"/>) times, for each of its folders it is read from, its folders times its
    /// folders and characters (plus a little, <see cref="AIIgnore.Cost"/>), each reading for rules a word split cannot
    /// catch the spanned rules times its length (measured, so a unit is about the same time in each). Spending more than
    /// is left fails and leaves it spent.</summary>
    internal sealed class WorkBudget(long units)
    {
        private long left = units;

        /// <summary>Takes <paramref name="cost"/>; false when the budget is spent (the line then goes).</summary>
        public bool Spend(long cost)
        {
            // Never below zero, so repeated large costs can't wrap the count around.
            if (cost > left)
            {
                left = -1;
                return false;
            }

            left -= cost;
            return true;
        }
    }

    /// <summary>Whether <paramref name="digits"/> is the octal escape (<c>ddd</c>) of a byte git C-quotes in a path: a
    /// control byte (under 0x20, or 0x7F) or one past ASCII.</summary>
    private static bool QuotedByteEscape(ReadOnlySpan<byte> digits)
    {
        if (digits[0] is < (byte)'0' or > (byte)'3' || digits[1] is < (byte)'0' or > (byte)'7'
            || digits[2] is < (byte)'0' or > (byte)'7')
        {
            return false;
        }

        var value = (digits[0] - '0') * 64 + (digits[1] - '0') * 8 + (digits[2] - '0');
        return value is < 0x20 or 0x7F or >= 0x80;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Whether a word of <paramref name="text"/> names an ignored file, as written and without a sentence's
    /// closing dots, or a rule spanning word separators may match in it.</summary>
    private static bool TextNamesIgnored(string text, AIIgnore ignore, WorkBudget budget) =>
        PathWords(text).Any(word =>
        {
            // As written and without a sentence's closing dots ("see certs/server.pem."); Windows: the second only
            // when it differs, so a word is not read twice.
            var end = word.Length;
            while (end > 1 && word[end - 1] == '.')
                end--;
            return CandidateNamesIgnored(word, ignore, budget)
                   || (end < word.Length && CandidateNamesIgnored(word[..end], ignore, budget));
        }) || !budget.Spend(64L * ignore.SpannedRuleCount * text.Length) || ignore.MayNameSpannedRule(text);

    /// <summary>Whether <paramref name="candidate"/> (a word, or an unquoted path) names an ignored path whole or from
    /// one of its folders on. Windows: also read with its folders cut at <c>\</c> too; and (not on the Mac at ee39bcc)
    /// one ending in <c>/</c> or <c>\</c> is read as a folder, as the name after it was cut off at a character words
    /// split at (<c>secrets/(draft) key.txt</c> under <c>secrets/</c>), and as a folder holding a file (named
    /// <c>*</c> here, which a rule's trailing <c>*</c> or <c>**</c> matches: <c>secrets/**</c>).</summary>
    private static bool CandidateNamesIgnored(string candidate, AIIgnore ignore, WorkBudget budget)
    {
        var orFolder = candidate.EndsWith('/') || candidate.EndsWith('\\');
        var slashParts = candidate.Split('/');
        var parts = candidate.Split('/', '\\');
        // Windows: the cut at `\` too only when there is one, so a word is not read twice.
        return NamesIgnored(slashParts, ignore, orFolder, budget)
               || (parts.Length != slashParts.Length && NamesIgnored(parts, ignore, orFolder, budget))
               || (orFolder && NamesIgnored([.. parts, "*"], ignore, budget: budget));
    }

    /// <summary>Whether <paramref name="parts"/> (a word cut at its folders), without its empty and all-dot parts,
    /// names an ignored path whole or from one of its folders on (with <paramref name="orFolder"/>, the last part also
    /// read as a folder). Windows: true when the work this takes (<see cref="AIIgnore.Cost"/> for each start tried) is
    /// more than is left of <paramref name="budget"/> (a fresh <see cref="MaxLineWork"/> when null; fail closed).</summary>
    internal static bool NamesIgnored(string[] parts, AIIgnore ignore, bool orFolder = false,
        WorkBudget? budget = null)
    {
        budget ??= new WorkBudget(MaxLineWork);
        var kept = parts.Where(part => part.Length > 0 && part.Any(character => character != '.')).ToList();
        // A `\` in a part is a folder too (`AIIgnore.Matches` also reads it as `/`).
        long count = kept.Count + kept.Sum(part => part.Count(character => character == '\\'));
        long characters = count + kept.Sum(part => part.Length);
        // Charged for the starts actually tried (each of `kept`), not for every folder a `\` makes.
        if (!budget.Spend(ignore.Cost(kept.Count, count, characters)))
            return true;

        // Charged above, so each start is not charged again; the length and part caps still apply.
        return Enumerable.Range(0, kept.Count)
            .Any(start => ignore.Matches(string.Join("/", kept.Skip(start)), orFolder, budget: null));
    }

    /// <summary>The words of <paramref name="line"/> for <see cref="DroppingIgnoredLines"/>: its runs of Characters
    /// that are letters, digits or <c>/ . _ - ~ @ + \</c> (C-quoted bytes).</summary>
    private static IEnumerable<string> PathWords(string line)
    {
        var word = new StringBuilder();
        var enumerator = StringInfo.GetTextElementEnumerator(line);
        while (enumerator.MoveNext())
        {
            var character = enumerator.GetTextElement();
            if (IsPathCharacter(character))
            {
                word.Append(character);
                continue;
            }

            if (word.Length > 0)
                yield return word.ToString();
            word.Clear();
        }

        if (word.Length > 0)
            yield return word.ToString();
    }

    /// <summary>A Character a word of <see cref="DroppingIgnoredLines"/> keeps: letters, digits and
    /// <c>/ . _ - ~ @ + \</c> (Swift's <c>isLetter</c> and <c>isNumber</c> read the first scalar).</summary>
    internal static bool IsPathCharacter(string character)
    {
        Rune.DecodeFromUtf16(character, out var first, out _);
        return Rune.IsLetter(first) || Rune.IsNumber(first)
               || (character.Length == 1 && "/._-~@+\\".Contains(character[0], StringComparison.Ordinal));
    }

    /// <summary>Lock and generated files, by name: their contents are left out of AI requests (the header stays).</summary>
    internal static readonly string[] SkippedNames =
    [
        "package-lock.json", "yarn.lock", "pnpm-lock.yaml", "package.resolved", "podfile.lock", "cargo.lock",
        "gemfile.lock", "composer.lock", "poetry.lock", "go.sum", "*.min.js", "*.min.css", "*.map", "*.pb.go",
        "*_generated.*", "*.g.dart", "*.designer.cs",
    ];

    /// <summary>True when the file name of <paramref name="path"/> is on the skip list (case-insensitively:
    /// <c>Form1.Designer.cs</c>).</summary>
    internal static bool IsLockOrGenerated(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var name = (parts.Length > 0 ? parts[^1] : path).ToLowerInvariant();
        return SkippedNames.Any(pattern => AIIgnore.Glob(pattern, name));
    }

    /// <summary>
    /// Every path a file of a diff (its lines from <see cref="SplitFiles"/>) may have: the old and new names from the
    /// <c>rename</c>/<c>copy</c> and <c>---</c>/<c>+++</c> lines of its extended header (before the first <c>@@</c> or
    /// binary patch), else from its <c>diff --git</c>/<c>--cc</c>/<c>--combined</c> header. An unquoted
    /// <c>diff --git</c> header with spaces cannot be split for sure, so every split is returned. Windows: a
    /// <c>* Unmerged path</c> entry gives its path as written and unquoted (git writes it raw; a quoted form is read
    /// too), and, should the path hold a line break, every line of the entry joined back (each such line is part of
    /// it). Windows (not on the Mac at ee39bcc): a <c>Submodule &lt;path&gt; ...</c> summary gives every split of its
    /// first line, and of its lines up to the indented log lines joined back, at a space (and the whole), as written
    /// and unquoted: the path is raw and may hold spaces, so every reading is checked (fail closed).
    /// </summary>
    internal static List<string> FilePaths(IReadOnlyList<string> lines)
    {
        var paths = new List<string>();
        void Add(byte[]? name)
        {
            if (name is not null)
                paths.Add(Encoding.UTF8.GetString(name));
        }

        if (lines.Count > 0 && IsUnmergedPath(lines[0]))
        {
            var written = string.Join("\n", lines)[UnmergedPathPrefix.Length..];
            foreach (var candidate in new[] { lines[0][UnmergedPathPrefix.Length..], written })
            {
                paths.Add(candidate);
                Add(PathQuoting.Name(Encoding.UTF8.GetBytes(candidate)));
            }

            return paths;
        }

        if (lines.Count > 0 && IsSubmoduleLine(lines[0]))
        {
            var summary = string.Join("\n",
                lines.TakeWhile((line, index) => index == 0 || !line.StartsWith("  ", StringComparison.Ordinal)));
            foreach (var written in new[] { lines[0][SubmodulePrefix.Length..], summary[SubmodulePrefix.Length..] })
            {
                var candidates = new List<string> { written };
                for (var index = 0; index < written.Length; index++)
                {
                    if (written[index] == ' ')
                        candidates.Add(written[..index]);
                }

                foreach (var candidate in candidates)
                {
                    paths.Add(candidate);
                    Add(PathQuoting.Name(Encoding.UTF8.GetBytes(candidate)));
                }
            }

            return paths;
        }

        foreach (var line in lines.Skip(1))
        {
            if (line.StartsWith("@@", StringComparison.Ordinal)
                || line.StartsWith("GIT binary patch", StringComparison.Ordinal))
            {
                break;
            }

            foreach (var label in new[] { "rename from ", "rename to ", "copy from ", "copy to " })
            {
                if (line.StartsWith(label, StringComparison.Ordinal))
                    Add(PathQuoting.Name(Encoding.UTF8.GetBytes(line[label.Length..])));
            }

            if (line.StartsWith("--- ", StringComparison.Ordinal))
                Add(PathQuoting.PatchName(Encoding.UTF8.GetBytes(line[4..]), "a/"));
            if (line.StartsWith("+++ ", StringComparison.Ordinal))
                Add(PathQuoting.PatchName(Encoding.UTF8.GetBytes(line[4..]), "b/"));
        }

        if (paths.Count > 0 || lines.Count == 0)
            return paths;
        var header = lines[0];
        foreach (var label in new[] { "diff --cc ", "diff --combined " })
        {
            if (!header.StartsWith(label, StringComparison.Ordinal))
                continue;
            Add(PathQuoting.Name(Encoding.UTF8.GetBytes(header[label.Length..])));
            return paths;
        }

        var rest = Encoding.UTF8.GetBytes(DropCharacters(header, "diff --git ".Length));
        if (rest.Length > 0 && rest[0] == (byte)'"' && PathQuoting.GitHeaderNames(rest) is (var a, var b))
        {
            Add(a);
            Add(b);
            return paths;
        }

        for (var index = 0; index < rest.Length; index++)
        {
            if (rest[index] != (byte)' ')
                continue;
            Add(PathQuoting.PatchName(rest.AsSpan(0, index), "a/"));
            Add(PathQuoting.PatchName(rest.AsSpan(index + 1), "b/"));
        }

        return paths;
    }

    /// <summary>Swift's <c>dropFirst(_:)</c> on a String: without its first <paramref name="count"/>
    /// Characters.</summary>
    private static string DropCharacters(string text, int count) => text[CharacterPrefix(text, count).Length..];
}
