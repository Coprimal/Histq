// A per-line tokenizer for syntax colors: one generic scanner driven by a Language from LanguageTable. Lines are scanned
// one at a time and a ScanState carries open block comments and multi-line strings from one line to the next, so a diff
// or conflict pane can scan only the lines it shows (keeping one state per side) and cache the state at each line
// start. Ported from SyntaxScanner.swift (1-302) at fa39b0c.
namespace Histq.Core;

/// <summary>What a token is, for its color.</summary>
public enum TokenKind
{
    Keyword,
    String,
    Number,
    Comment,
    Type,
    Punctuation,

    /// <summary>Everything else. The scanner never emits it: the gaps between tokens are plain.</summary>
    Plain,
}

/// <summary>A colored run of one line: <see cref="Start"/> and <see cref="Length"/> in UTF-16 units from the start of the line.</summary>
public readonly record struct SyntaxToken(int Start, int Length, TokenKind Kind);

/// <summary>
/// What is still open at the end of a line: nothing, a block comment or a multi-line string. Start a file with
/// <c>new ScanState()</c>.
/// </summary>
public readonly record struct ScanState
{
    internal enum ModeKind
    {
        Code,

        /// <summary><see cref="Rule"/> indexes <see cref="Language.BlockComments"/>; <see cref="Depth"/> counts nested openings.</summary>
        BlockComment,

        /// <summary><see cref="Rule"/> indexes <see cref="Language.Strings"/>.</summary>
        String,
    }

    internal ModeKind Mode { get; init; }

    internal int Rule { get; init; }

    internal int Depth { get; init; }

    internal static ScanState Code => default;

    internal static ScanState InBlockComment(int rule, int depth) =>
        new() { Mode = ModeKind.BlockComment, Rule = rule, Depth = depth };

    internal static ScanState InString(int rule) => new() { Mode = ModeKind.String, Rule = rule };

    /// <summary>The line ended inside a block comment or a multi-line string.</summary>
    public bool IsInsideConstruct => Mode != ModeKind.Code;
}

public static class SyntaxScanner
{
    /// <summary>
    /// Tokens of one line, without its line break, in order and not overlapping. <paramref name="state"/> is the state at
    /// the end of the previous line and becomes the state at the end of this one. A null language (plain text) gives no
    /// tokens.
    /// </summary>
    public static IReadOnlyList<SyntaxToken> Scan(string line, ref ScanState state, Language? language)
    {
        if (language is null)
        {
            return [];
        }

        var scanner = new LineScanner(line, language);
        scanner.Run(ref state);
        return scanner.Tokens;
    }

    private static class Ascii
    {
        public static bool IsDigit(char c) => c is >= '0' and <= '9';

        public static bool IsUpper(char c) => c is >= 'A' and <= 'Z';

        public static bool IsLetter(char c) => IsUpper(c) || c is >= 'a' and <= 'z';

        public static bool IsSpace(char c) => c is ' ' or '\t' or '\r' or '\f' or '\v';

        /// <summary>Non-ASCII units (accented letters, CJK, surrogates) count as identifier characters.</summary>
        public static bool IsWord(char c) => IsLetter(c) || IsDigit(c) || c == '_' || c >= 0x80;

        public static bool IsPunctuation(char c) =>
            c is (>= (char)0x21 and <= (char)0x2F) or (>= (char)0x3A and <= (char)0x40)
                or (>= (char)0x5B and <= (char)0x5E) or (char)0x60 or (>= (char)0x7B and <= (char)0x7E);

        public static char Lowercased(char c) => IsUpper(c) ? (char)(c + 0x20) : c;
    }

    private sealed class LineScanner(string text, Language language)
    {
        public List<SyntaxToken> Tokens { get; } = [];

        public void Run(ref ScanState state)
        {
            var i = 0;
            switch (state.Mode)
            {
                case ScanState.ModeKind.Code:
                    if (LinePrefixKind() is { } kind)
                    {
                        Emit(0, text.Length, kind);
                        return;
                    }

                    break;
                case ScanState.ModeKind.BlockComment:
                    i = BlockComment(0, 0, state.Rule, state.Depth, ref state);
                    break;
                case ScanState.ModeKind.String:
                    i = StringBody(0, 0, state.Rule, ref state);
                    break;
            }

            while (i < text.Length)
            {
                i = Step(i, ref state);
            }
        }

        /// <summary>Scans one construct starting at <paramref name="i"/> (which is in code) and returns where the next one starts, always past it.</summary>
        private int Step(int i, ref ScanState state)
        {
            var c = text[i];
            if (Ascii.IsSpace(c))
            {
                return i + 1;
            }

            foreach (var delimiter in language.LineComments)
            {
                if (Matches(delimiter, i) && LineCommentMayStart(i))
                {
                    Emit(i, text.Length, TokenKind.Comment);
                    return text.Length;
                }
            }

            for (var rule = 0; rule < language.BlockComments.Count; rule++)
            {
                var comment = language.BlockComments[rule];
                if (Matches(comment.Open, i))
                {
                    return BlockComment(i + comment.Open.Length, i, rule, 1, ref state);
                }
            }

            for (var rule = 0; rule < language.Strings.Count; rule++)
            {
                var literal = language.Strings[rule];
                if (!Matches(literal.Open, i))
                {
                    continue;
                }

                if (literal.IsCharacter)
                {
                    if (CharacterEnd(i + 1, literal.Close) is not { } end)
                    {
                        continue;
                    }

                    Emit(i, end, TokenKind.String);
                    return end;
                }

                return StringBody(i + literal.Open.Length, i, rule, ref state);
            }

            if (Ascii.IsDigit(c))
            {
                return Number(i);
            }

            if ((Ascii.IsLetter(c) || c == '_' || c >= 0x80
                 || language.IdentifierStarts.Contains(c, StringComparison.Ordinal)
                 || language.DirectivePrefixes.Contains(c, StringComparison.Ordinal))
                && Word(i) is { } wordEnd)
            {
                return wordEnd;
            }

            if (Ascii.IsPunctuation(c))
            {
                var end = i + 1;
                while (end < text.Length && Ascii.IsPunctuation(text[end]) && !StartsConstruct(end))
                {
                    end++;
                }

                if (language.HighlightsPunctuation)
                {
                    Emit(i, end, TokenKind.Punctuation);
                }

                return end;
            }

            return i + 1;
        }

        // Constructs.

        /// <summary>Scans a block comment body from <paramref name="i"/> to its close (or the line end) and emits it from <paramref name="start"/>.</summary>
        private int BlockComment(int i, int start, int rule, int depth, ref ScanState state)
        {
            var comment = language.BlockComments[rule];
            var j = i;
            while (j < text.Length)
            {
                if (Matches(comment.Close, j))
                {
                    j += comment.Close.Length;
                    depth--;
                    if (depth == 0)
                    {
                        state = ScanState.Code;
                        Emit(start, j, TokenKind.Comment);
                        return j;
                    }
                }
                else if (comment.Nests && Matches(comment.Open, j))
                {
                    j += comment.Open.Length;
                    depth++;
                }
                else
                {
                    j++;
                }
            }

            state = ScanState.InBlockComment(rule, depth);
            Emit(start, text.Length, TokenKind.Comment);
            return text.Length;
        }

        /// <summary>
        /// Scans a string body from <paramref name="i"/> to its close and emits it from <paramref name="start"/>. An
        /// unclosed multi-line string stays open into the next line; an unclosed single-line one ends here.
        /// </summary>
        private int StringBody(int i, int start, int rule, ref ScanState state)
        {
            var literal = language.Strings[rule];
            var j = i;
            while (j < text.Length)
            {
                if (literal.Escapes && text[j] == '\\')
                {
                    j += 2;
                }
                else if (Matches(literal.Close, j))
                {
                    j += literal.Close.Length;
                    state = ScanState.Code;
                    Emit(start, j, TokenKind.String);
                    return j;
                }
                else
                {
                    j++;
                }
            }

            state = literal.Multiline ? ScanState.InString(rule) : ScanState.Code;
            Emit(start, text.Length, TokenKind.String);
            return text.Length;
        }

        /// <summary>
        /// The end of a character literal whose body starts at <paramref name="i"/>: one character or one escape
        /// sequence, then <paramref name="close"/>. Null when it does not close that way (a Rust lifetime <c>'a</c>).
        /// </summary>
        private int? CharacterEnd(int i, string close)
        {
            if (i >= text.Length)
            {
                return null;
            }

            if (text[i] == '\\')
            {
                // `\n`, `\x41`, `\u{1F600}`: close within a short distance.
                for (var j = i + 2; j < text.Length && j <= i + 12; j++)
                {
                    if (Matches(close, j))
                    {
                        return j + close.Length;
                    }
                }

                return null;
            }

            var width = char.IsHighSurrogate(text[i]) ? 2 : 1;
            return Matches(close, i + width) ? i + width + close.Length : null;
        }

        /// <summary>
        /// <c>42</c>, <c>2.5</c>, <c>0x1F</c>, <c>0b1010</c>, <c>1_000</c>, <c>10px</c>, <c>1e9</c>: digits, letters and
        /// <c>_</c>, plus one <c>.</c> when a digit follows (so <c>1..5</c> keeps its range operator).
        /// </summary>
        private int Number(int i)
        {
            var j = i + 1;
            var sawDot = false;
            while (j < text.Length)
            {
                var c = text[j];
                if (Ascii.IsLetter(c) || Ascii.IsDigit(c) || c == '_')
                {
                    j++;
                }
                else if (c == '.' && !sawDot && j + 1 < text.Length && Ascii.IsDigit(text[j + 1]))
                {
                    sawDot = true;
                    j++;
                }
                else
                {
                    break;
                }
            }

            if (language.HighlightsNumbers)
            {
                Emit(i, j, TokenKind.Number);
            }

            return j;
        }

        /// <summary>
        /// An identifier, keyword, type or directive at <paramref name="i"/>; null when a prefix unit is not followed by
        /// a word (a lone <c>@</c> or <c>$</c>), so the caller treats it as punctuation.
        /// </summary>
        private int? Word(int i)
        {
            var first = text[i];
            var isDirective = language.DirectivePrefixes.Contains(first, StringComparison.Ordinal);
            var isPrefixed = isDirective || language.IdentifierStarts.Contains(first, StringComparison.Ordinal);
            var j = i + 1;
            while (j < text.Length
                   && (Ascii.IsWord(text[j]) || language.IdentifierParts.Contains(text[j], StringComparison.Ordinal)))
            {
                j++;
            }

            if (isPrefixed && j == i + 1)
            {
                return null;
            }

            if (WordKind(i, j, isDirective) is { } kind)
            {
                Emit(i, j, kind);
            }

            return j;
        }

        private TokenKind? WordKind(int start, int end, bool directive)
        {
            if (end - start <= language.MaxWordLength)
            {
                var word = text[start..end];
                if (language.CaseInsensitive)
                {
                    word = string.Create(word.Length, word, (span, source) =>
                    {
                        for (var k = 0; k < source.Length; k++)
                        {
                            span[k] = Ascii.Lowercased(source[k]);
                        }
                    });
                }

                if (language.Keywords.Contains(word))
                {
                    return TokenKind.Keyword;
                }

                if (language.Types.Contains(word))
                {
                    return TokenKind.Type;
                }
            }

            if (directive)
            {
                return TokenKind.Keyword;
            }

            if (language.ColonKeys && end < text.Length && text[end] == ':'
                && (end + 1 == text.Length || Ascii.IsSpace(text[end + 1])))
            {
                return TokenKind.Keyword;
            }

            if (language.TagKeywords && start > 0
                && (text[start - 1] == '<' || (start > 1 && text[start - 1] == '/' && text[start - 2] == '<')))
            {
                return TokenKind.Keyword;
            }

            if (language.CapitalizedTypes && Ascii.IsUpper(text[start]))
            {
                return TokenKind.Type;
            }

            return null;
        }

        // Helpers.

        private bool LineCommentMayStart(int i) =>
            !language.LineCommentsAfterSpaceOnly || i == 0 || Ascii.IsSpace(text[i - 1]);

        private TokenKind? LinePrefixKind()
        {
            foreach (var (prefix, kind) in language.LinePrefixes)
            {
                if (Matches(prefix, 0))
                {
                    return kind;
                }
            }

            return null;
        }

        /// <summary>Punctuation runs stop where a comment or string starts (<c>);//</c>, <c>=("</c>).</summary>
        private bool StartsConstruct(int i) =>
            language.LineComments.Any(delimiter => Matches(delimiter, i) && LineCommentMayStart(i))
            || language.BlockComments.Any(comment => Matches(comment.Open, i))
            || language.Strings.Any(literal => Matches(literal.Open, i));

        private bool Matches(string delimiter, int i) =>
            i + delimiter.Length <= text.Length && string.CompareOrdinal(text, i, delimiter, 0, delimiter.Length) == 0;

        private void Emit(int start, int end, TokenKind kind)
        {
            end = Math.Min(end, text.Length);
            if (end > start && kind != TokenKind.Plain)
            {
                Tokens.Add(new SyntaxToken(start, end - start, kind));
            }
        }
    }
}
