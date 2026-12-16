// An assistant answer as the chat draws it: text parts and ``` fenced code parts (`Split`), and a text part's inline
// Markdown as plain, bold, italic and code spans (`Spans`). Pure, so the UI only maps spans to runs. Ported from
// AIChatMessageView.swift at ee39bcc (`AIChatSegment.split`, 358-405) and AIResultSheet.swift at ee39bcc (`markdown`,
// 384-391: inline-only Markdown with the whitespace kept, every link made plain text).
//
// The answer is model output steered by untrusted repository text (a commit message or a diff can ask for a link), so
// no span ever carries a URL: a link `[t](u)` keeps its text `t` and drops `u`, an image keeps its alt text, and an
// autolink `<https://…>` is plain text.
//
// Windows: Swift's `AttributedString(markdown:)` is the Mac's inline parser; here a CommonMark subset is parsed by
// hand: backslash escapes, code spans, `*` / `_` emphasis with the flanking and "multiple of 3" rules, inline links and
// images (no reference links) and autolinks. Strikethrough, entities and inline HTML stay literal text. Every scan is
// linear or bounded (code span closers found through per-length run lists, emphasis openers below a recorded floor
// never searched again, link destinations at most 32 parentheses deep), and nothing recurses on the input, so a hostile
// answer costs no more than its length. `Split` also takes CRLF line ends, and marks a fence still open at the end.
using System.Buffers;
using System.Text;

namespace Histq.Core;

/// <summary>A part of an assistant answer: Markdown text, or the body of a ``` fenced block.</summary>
public abstract record AIChatSegment
{
    private AIChatSegment()
    {
    }

    /// <summary>Markdown text, trimmed, never blank.</summary>
    public sealed record Text(string Value) : AIChatSegment;

    /// <summary>The body of a fenced block, with the first word after the fence as its language (null when none).
    /// <paramref name="Open"/>: the fence is not closed yet (the answer is still streaming).</summary>
    public sealed record Code(string? Language, string Value, bool Open) : AIChatSegment;
}

/// <summary>How an inline span is drawn; bold and italic may combine, with each other and with code.</summary>
[Flags]
public enum AIChatSpanStyle
{
    Plain = 0,
    Bold = 1,
    Italic = 2,
    Code = 4,
}

/// <summary>A run of a text part with one style. It has no link target by design.</summary>
public readonly record struct AIChatSpan(string Text, AIChatSpanStyle Style);

public static class AIChatText
{
    private const string Fence = "```";

    /// <summary>The parts of <paramref name="markdown"/> in order. A fence still open at the end (the answer is
    /// streaming) is a code part with <see cref="AIChatSegment.Code.Open"/>; blank text parts are dropped.</summary>
    public static IReadOnlyList<AIChatSegment> Split(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var segments = new List<AIChatSegment>();
        var lines = new List<string>();
        string? language = null;
        var inCode = false;

        void FlushText()
        {
            var text = string.Join('\n', lines).Trim();
            if (text.Length > 0)
                segments.Add(new AIChatSegment.Text(text));
            lines.Clear();
        }

        foreach (var line in markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var trimmed = line.Trim();
            if (inCode)
            {
                if (string.Equals(trimmed, Fence, StringComparison.Ordinal))
                {
                    segments.Add(new AIChatSegment.Code(language, string.Join('\n', lines), Open: false));
                    lines.Clear();
                    inCode = false;
                }
                else
                {
                    lines.Add(line);
                }
            }
            else if (trimmed.StartsWith(Fence, StringComparison.Ordinal))
            {
                FlushText();
                var info = trimmed[Fence.Length..].Trim();
                var space = info.IndexOf(' ', StringComparison.Ordinal);
                language = info.Length == 0 ? null : space < 0 ? info : info[..space];
                inCode = true;
            }
            else
            {
                lines.Add(line);
            }
        }

        if (inCode)
            segments.Add(new AIChatSegment.Code(language, string.Join('\n', lines), Open: true));
        else
            FlushText();
        return segments;
    }

    /// <summary>The inline Markdown of <paramref name="text"/> (a text part) as styled spans, the whitespace and line
    /// breaks kept. Links and images keep only their text, autolinks are plain text: no span carries a URL.</summary>
    public static IReadOnlyList<AIChatSpan> Spans(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new InlineParser(text).Parse();
    }

    /// <summary>One pass over a text part: pieces of text in order (a delimiter run's piece keeps the characters no
    /// emphasis used), a stack of emphasis delimiters and one of link brackets, then the styles as ranges of
    /// pieces.</summary>
    private sealed class InlineParser(string source)
    {
        /// <summary>The deepest parentheses a link destination may nest (cmark's limit).</summary>
        private const int MaxLinkParens = 32;

        /// <summary>The characters of an email autolink's name besides letters and digits.</summary>
        private const string EmailCharacters = ".!#$%&'*+/=?^_`{|}~-";

        private readonly List<Piece> _pieces = [];
        private readonly StringBuilder _plain = new();
        private readonly List<Bracket> _brackets = [];
        private readonly List<(int Start, int End, AIChatSpanStyle Style)> _ranges = [];

        /// <summary>The bottom and top of the delimiter stack (a doubly linked list).</summary>
        private Delimiter? _first;
        private Delimiter? _last;

        /// <summary>Brackets below this index are inactive (a link formed after them: no link in a link).</summary>
        private int _inactiveBelow;

        /// <summary>The backtick runs (maximal) by length, as start indexes in order, and how far each list was
        /// searched (a closer is looked for only after the current position, which only grows).</summary>
        private readonly Dictionary<int, List<int>> _runs = [];
        private readonly Dictionary<int, int> _runSearched = [];

        public List<AIChatSpan> Parse()
        {
            IndexBacktickRuns();
            var index = 0;
            while (index < source.Length)
            {
                var c = source[index];
                switch (c)
                {
                    case '\\':
                        index = Escape(index);
                        break;
                    case '`':
                        index = CodeSpan(index);
                        break;
                    case '*' or '_':
                        index = DelimiterRun(index);
                        break;
                    case '[':
                        OpenBracket("[", image: false);
                        index++;
                        break;
                    case '!' when index + 1 < source.Length && source[index + 1] == '[':
                        OpenBracket("![", image: true);
                        index += 2;
                        break;
                    case ']':
                        index = CloseBracket(index);
                        break;
                    case '<':
                        index = Autolink(index);
                        break;
                    default:
                        _plain.Append(c);
                        index++;
                        break;
                }
            }

            FlushPlain();
            ProcessEmphasis(null);
            return Build();
        }

        // MARK: Pieces

        private void FlushPlain()
        {
            if (_plain.Length == 0)
                return;
            _pieces.Add(new Piece(_plain.ToString(), code: false));
            _plain.Clear();
        }

        private int AddPiece(string text, bool code)
        {
            FlushPlain();
            _pieces.Add(new Piece(text, code));
            return _pieces.Count - 1;
        }

        /// <summary>The pieces with their styles, adjacent ones of one style joined, empty ones left out.</summary>
        private List<AIChatSpan> Build()
        {
            var bold = new int[_pieces.Count + 1];
            var italic = new int[_pieces.Count + 1];
            foreach (var (start, end, style) in _ranges)
            {
                var counts = style == AIChatSpanStyle.Bold ? bold : italic;
                counts[start]++;
                counts[end]--;
            }

            var spans = new List<AIChatSpan>();
            var text = new StringBuilder();
            AIChatSpanStyle? current = null;
            int boldDepth = 0, italicDepth = 0;
            for (var index = 0; index < _pieces.Count; index++)
            {
                boldDepth += bold[index];
                italicDepth += italic[index];
                var piece = _pieces[index];
                if (piece.Length == 0)
                    continue;
                var style = (boldDepth > 0 ? AIChatSpanStyle.Bold : AIChatSpanStyle.Plain)
                            | (italicDepth > 0 ? AIChatSpanStyle.Italic : AIChatSpanStyle.Plain)
                            | (piece.Code ? AIChatSpanStyle.Code : AIChatSpanStyle.Plain);
                if (current != style && text.Length > 0)
                {
                    spans.Add(new AIChatSpan(text.ToString(), current!.Value));
                    text.Clear();
                }

                current = style;
                text.Append(piece.Text, 0, piece.Length);
            }

            if (text.Length > 0)
                spans.Add(new AIChatSpan(text.ToString(), current!.Value));
            return spans;
        }

        // MARK: Escapes and code spans

        /// <summary>A backslash before ASCII punctuation makes it literal; before a line break it is a hard break (the
        /// break is kept); otherwise it is a backslash.</summary>
        private int Escape(int index)
        {
            if (index + 1 < source.Length && IsAsciiPunctuation(source[index + 1]))
            {
                _plain.Append(source[index + 1]);
                return index + 2;
            }

            if (index + 1 < source.Length && source[index + 1] == '\n')
            {
                _plain.Append('\n');
                return index + 2;
            }

            _plain.Append('\\');
            return index + 1;
        }

        private void IndexBacktickRuns()
        {
            var index = 0;
            while (index < source.Length)
            {
                if (source[index] != '`')
                {
                    index++;
                    continue;
                }

                var end = RunEnd(index, '`');
                if (!_runs.TryGetValue(end - index, out var list))
                    _runs[end - index] = list = [];
                list.Add(index);
                index = end;
            }
        }

        /// <summary>A backtick string opens a code span closed by the next backtick string of the same length; with
        /// none, it is literal. Line breaks in the code become spaces, and one space is taken off each end when both
        /// ends have one (CommonMark).</summary>
        private int CodeSpan(int index)
        {
            var end = RunEnd(index, '`');
            var length = end - index;
            int? closer = null;
            if (_runs.TryGetValue(length, out var list))
            {
                var searched = _runSearched.GetValueOrDefault(length);
                while (searched < list.Count && list[searched] < end)
                    searched++;
                _runSearched[length] = searched;
                if (searched < list.Count)
                    closer = list[searched];
            }

            if (closer is not { } start)
            {
                _plain.Append('`', length);
                return end;
            }

            var code = source[end..start].Replace('\n', ' ');
            if (code.Length >= 2 && code[0] == ' ' && code[^1] == ' ' && code.AsSpan().ContainsAnyExcept(' '))
                code = code[1..^1];
            AddPiece(code, code: true);
            return start + length;
        }

        // MARK: Emphasis

        /// <summary>A run of <c>*</c> or <c>_</c>: a piece of its own, and a delimiter when it can open or close
        /// emphasis (CommonMark's left- and right-flanking rules; <c>_</c> never opens or closes inside a
        /// word).</summary>
        private int DelimiterRun(int index)
        {
            var c = source[index];
            var end = RunEnd(index, c);
            var before = RuneBefore(index);
            var after = RuneAt(end);
            var beforeSpace = before is not { } b || Rune.IsWhiteSpace(b);
            var afterSpace = after is not { } a || Rune.IsWhiteSpace(a);
            var beforePunctuation = before is { } bp && IsPunctuation(bp);
            var afterPunctuation = after is { } ap && IsPunctuation(ap);
            var left = !afterSpace && (!afterPunctuation || beforeSpace || beforePunctuation);
            var right = !beforeSpace && (!beforePunctuation || afterSpace || afterPunctuation);
            var canOpen = c == '*' ? left : left && (!right || beforePunctuation);
            var canClose = c == '*' ? right : right && (!left || afterPunctuation);
            var order = AddPiece(source[index..end], code: false);
            if (canOpen || canClose)
            {
                var delimiter = new Delimiter(c, end - index, canOpen, canClose, order) { Previous = _last };
                if (_last is null)
                    _first = delimiter;
                else
                    _last.Next = delimiter;
                _last = delimiter;
            }

            return end;
        }

        /// <summary>CommonMark's "process emphasis" over the delimiters above <paramref name="bottom"/> (null: all),
        /// which are then removed. An opener is searched only down to the floor recorded for the closer's kind, so a
        /// run of closers with no opener is never searched twice.</summary>
        private void ProcessEmphasis(Delimiter? bottom)
        {
            var bottomOrder = bottom?.Order ?? -1;
            var floors = new int[12];
            Array.Fill(floors, bottomOrder);
            var current = bottom is null ? _first : bottom.Next;
            while (current is not null)
            {
                if (!current.CanClose)
                {
                    current = current.Next;
                    continue;
                }

                var slot = (current.Char == '*' ? 0 : 6) + (current.CanOpen ? 3 : 0) + current.Original % 3;
                var floor = Math.Max(bottomOrder, floors[slot]);
                var opener = current.Previous;
                while (opener is not null && opener.Order > floor && !Matches(opener, current))
                    opener = opener.Previous;
                if (opener is not null && opener.Order > floor)
                {
                    var used = opener.Count >= 2 && current.Count >= 2 ? 2 : 1;
                    opener.Count -= used;
                    current.Count -= used;
                    // Only the counts: the runs' text is cut once, in Build.
                    _pieces[opener.Order].Length = opener.Count;
                    _pieces[current.Order].Length = current.Count;
                    _ranges.Add((opener.Order + 1, current.Order,
                        used == 2 ? AIChatSpanStyle.Bold : AIChatSpanStyle.Italic));
                    // The delimiters between them are done (literal text from now on).
                    opener.Next = current;
                    current.Previous = opener;
                    if (opener.Count == 0)
                        Remove(opener);
                    if (current.Count == 0)
                    {
                        var next = current.Next;
                        Remove(current);
                        current = next;
                    }
                }
                else
                {
                    floors[slot] = current.Previous?.Order ?? -1;
                    var next = current.Next;
                    if (!current.CanOpen)
                        Remove(current);
                    current = next;
                }
            }

            // Every delimiter above the bottom is done.
            if (bottom is null)
            {
                _first = null;
                _last = null;
            }
            else
            {
                bottom.Next = null;
                _last = bottom;
            }
        }

        /// <summary><paramref name="opener"/> can close with <paramref name="closer"/>: the same character, and not
        /// the "multiple of 3" case of a run that can both open and close.</summary>
        private static bool Matches(Delimiter opener, Delimiter closer) =>
            opener.Char == closer.Char && opener.CanOpen
            && !((opener.CanClose || closer.CanOpen) && (opener.Original + closer.Original) % 3 == 0
                 && !(opener.Original % 3 == 0 && closer.Original % 3 == 0));

        private void Remove(Delimiter delimiter)
        {
            if (delimiter.Previous is null)
                _first = delimiter.Next;
            else
                delimiter.Previous.Next = delimiter.Next;
            if (delimiter.Next is null)
                _last = delimiter.Previous;
            else
                delimiter.Next.Previous = delimiter.Previous;
        }

        // MARK: Links

        private void OpenBracket(string text, bool image)
        {
            var order = AddPiece(text, code: false);
            _brackets.Add(new Bracket(order, image, _last));
        }

        /// <summary>A <c>]</c> closes the last bracket as a link (or image) when an inline destination follows: the
        /// brackets and the destination are dropped, the text stays (its emphasis resolved inside it). Otherwise the
        /// bracket is literal text.</summary>
        private int CloseBracket(int index)
        {
            if (_brackets.Count == 0)
            {
                _plain.Append(']');
                return index + 1;
            }

            var bracket = _brackets[^1];
            var active = _brackets.Count - 1 >= _inactiveBelow;
            var end = active ? InlineLinkEnd(index + 1) : -1;
            _brackets.RemoveAt(_brackets.Count - 1);
            _inactiveBelow = Math.Min(_inactiveBelow, _brackets.Count);
            if (end < 0)
            {
                _plain.Append(']');
                return index + 1;
            }

            FlushPlain();
            _pieces[bracket.Order].Length = 0;
            ProcessEmphasis(bracket.Below);
            if (!bracket.Image)
                _inactiveBelow = _brackets.Count;
            return end;
        }

        /// <summary>The index after an inline link's <c>(destination "title")</c> starting at <paramref name="index"/>;
        /// -1 when there is none. Only its end is found: the destination is never kept.</summary>
        private int InlineLinkEnd(int index)
        {
            if (index >= source.Length || source[index] != '(')
                return -1;
            var position = SkipSpaces(index + 1);
            if (position < source.Length && source[position] == '<')
            {
                position++;
                while (position < source.Length && source[position] is not ('>' or '<' or '\n'))
                    position += source[position] == '\\' && position + 1 < source.Length ? 2 : 1;
                if (position >= source.Length || source[position] != '>')
                    return -1;
                position++;
            }
            else
            {
                var depth = 0;
                while (position < source.Length)
                {
                    var c = source[position];
                    if (char.IsWhiteSpace(c) || char.IsControl(c))
                        break;
                    if (c == '\\' && position + 1 < source.Length && IsAsciiPunctuation(source[position + 1]))
                    {
                        position += 2;
                        continue;
                    }

                    if (c == '(' && ++depth > MaxLinkParens)
                        return -1;
                    if (c == ')' && depth-- == 0)
                        break;
                    position++;
                }

                if (depth > 0)
                    return -1;
            }

            var afterDestination = position;
            position = SkipSpaces(position);
            if (position > afterDestination && position < source.Length && source[position] is '"' or '\'' or '(')
            {
                var close = source[position] == '(' ? ')' : source[position];
                position++;
                while (position < source.Length && source[position] != close)
                {
                    if (close == ')' && source[position] == '(')
                        return -1;
                    position += source[position] == '\\' && position + 1 < source.Length ? 2 : 1;
                }

                if (position >= source.Length)
                    return -1;
                position = SkipSpaces(position + 1);
            }

            return position < source.Length && source[position] == ')' ? position + 1 : -1;
        }

        /// <summary>An autolink <c>&lt;scheme:…&gt;</c> or <c>&lt;name@host&gt;</c> is its text, plain; any other
        /// <c>&lt;</c> is literal.</summary>
        private int Autolink(int index)
        {
            var end = UriAutolinkEnd(index + 1);
            if (end < 0)
                end = EmailAutolinkEnd(index + 1);
            if (end < 0)
            {
                _plain.Append('<');
                return index + 1;
            }

            _plain.Append(source, index + 1, end - index - 1);
            return end + 1;
        }

        /// <summary>The index of the <c>&gt;</c> closing a URI autolink whose scheme starts at
        /// <paramref name="index"/>; -1 when there is none.</summary>
        private int UriAutolinkEnd(int index)
        {
            var position = index;
            while (position < source.Length && position - index < 32
                   && (char.IsAsciiLetter(source[position])
                       || (position > index
                           && (char.IsAsciiDigit(source[position]) || source[position] is '+' or '.' or '-'))))
                position++;
            if (position - index < 2 || position >= source.Length || source[position] != ':')
                return -1;
            position++;
            while (position < source.Length && source[position] is not ('<' or '>')
                   && !char.IsWhiteSpace(source[position]) && !char.IsControl(source[position]))
                position++;
            return position < source.Length && source[position] == '>' ? position : -1;
        }

        /// <summary>The index of the <c>&gt;</c> closing an email autolink starting at <paramref name="index"/>; -1
        /// when there is none.</summary>
        private int EmailAutolinkEnd(int index)
        {
            var position = index;
            while (position < source.Length
                   && (char.IsAsciiLetterOrDigit(source[position])
                       || EmailCharacters.Contains(source[position], StringComparison.Ordinal)))
                position++;
            if (position == index || position >= source.Length || source[position] != '@')
                return -1;
            var domainStart = ++position;
            while (position < source.Length
                   && (char.IsAsciiLetterOrDigit(source[position]) || source[position] is '-' or '.'))
                position++;
            if (position == domainStart || position >= source.Length || source[position] != '>')
                return -1;
            var domain = source.AsSpan(domainStart, position - domainStart);
            var broken = domain[0] is '.' or '-' || domain[^1] is '.' or '-'
                         || domain.Contains("..", StringComparison.Ordinal);
            return broken ? -1 : position;
        }

        // MARK: Characters

        private int RunEnd(int index, char c)
        {
            var end = index;
            while (end < source.Length && source[end] == c)
                end++;
            return end;
        }

        private int SkipSpaces(int index)
        {
            while (index < source.Length && char.IsWhiteSpace(source[index]))
                index++;
            return index;
        }

        private Rune? RuneBefore(int index) =>
            index > 0 && Rune.DecodeLastFromUtf16(source.AsSpan(0, index), out var rune, out _) == OperationStatus.Done
                ? rune
                : null;

        private Rune? RuneAt(int index) =>
            index < source.Length
            && Rune.DecodeFromUtf16(source.AsSpan(index), out var rune, out _) == OperationStatus.Done
                ? rune
                : null;

        private static bool IsAsciiPunctuation(char c) =>
            c is >= '!' and <= '/' or >= ':' and <= '@' or >= '[' and <= '`' or >= '{' and <= '~';

        /// <summary>CommonMark's Unicode punctuation: the P and S categories.</summary>
        private static bool IsPunctuation(Rune rune) => Rune.IsPunctuation(rune) || Rune.IsSymbol(rune);

        /// <summary>A piece's text; only its first <see cref="Length"/> characters are drawn (a delimiter run keeps
        /// those emphasis did not use, a link's bracket none).</summary>
        private sealed class Piece(string text, bool code)
        {
            public string Text { get; } = text;

            public int Length { get; set; } = text.Length;

            public bool Code { get; } = code;
        }

        /// <summary>An emphasis delimiter run; <see cref="Order"/> is its piece's index.</summary>
        private sealed class Delimiter(char c, int count, bool canOpen, bool canClose, int order)
        {
            public char Char { get; } = c;

            public int Original { get; } = count;

            public int Count { get; set; } = count;

            public bool CanOpen { get; } = canOpen;

            public bool CanClose { get; } = canClose;

            public int Order { get; } = order;

            public Delimiter? Previous { get; set; }

            public Delimiter? Next { get; set; }
        }

        /// <summary>A <c>[</c> or <c>![</c> waiting for its <c>]</c>; <see cref="Below"/> is the top delimiter when it
        /// was opened.</summary>
        private sealed record Bracket(int Order, bool Image, Delimiter? Below);
    }
}
