// An answer's streaming parse and its blocks, kept in Core so the chat view only draws them: the text before the last
// closed fence is never split again, and the pieces equal a whole parse. Moved from AIChatMessageView (M13 phase 9).
namespace Histq.Core;

/// <summary>
/// The answer's parse, kept between updates so a growing answer is parsed only from its tail, with the same result
/// as a whole parse (<see cref="AIChatText.Split"/>, then <see cref="AIChatBlock.Split(string)"/> per text part):
/// <list type="bullet">
/// <item>Parts: the text up to the end of the last closed fence (its line ended) is split once: what follows a
/// closed fence line splits the same alone as after it, so only the text after it is split again.</item>
/// <item>Blocks: in a text part that grew (its new value starts with the old one), only the lines from its
/// next-to-last block's first line are split again: a line added or completed changes at most the last block and the
/// one before it (a line that stops being a heading joins the block above), and that block's first line, complete,
/// starts a block whatever came before, so only its blank-line flag is taken from the old parse.</item>
/// </list>
/// Any other change (the text replaced) is parsed whole after <see cref="Reset"/>. Pure but for its state.
/// </summary>
public sealed class AnswerParse
{
    /// <summary>One piece of the answer: a block of a text part (<paramref name="Block"/>) or a code part
    /// (<paramref name="Code"/>); <paramref name="PartStart"/>: the first piece of its part.</summary>
    public readonly record struct Piece(AIChatBlock? Block, AIChatSegment.Code? Code, bool PartStart);

    /// <summary>The end of the text's last closed fence line (after its line break); 0 for none.</summary>
    private int _fenceCut;

    /// <summary>The parts of the text before <see cref="_fenceCut"/>, each with its blocks.</summary>
    private readonly List<Part> _stable = [];

    /// <summary>The parts after <see cref="_fenceCut"/> as last parsed.</summary>
    private List<Part> _tail = [];

    public void Reset()
    {
        _fenceCut = 0;
        _stable.Clear();
        _tail = [];
    }

    /// <summary>The pieces of <paramref name="text"/>, which starts with the text of the last update (else
    /// <see cref="Reset"/> first).</summary>
    public List<Piece> Update(string text)
    {
        string tailText = text[_fenceCut..];
        IReadOnlyList<AIChatSegment> segments = AIChatText.Split(tailText);
        var tail = new List<Part>(segments.Count);
        for (int index = 0; index < segments.Count; index++)
        {
            Part? old = index < _tail.Count ? _tail[index] : null;
            tail.Add(segments[index] switch
            {
                AIChatSegment.Text part => Part.OfText(part.Value, old),
                AIChatSegment.Code code => Part.OfCode(code),
                _ => Part.OfCode(new AIChatSegment.Code(null, "", Open: false)),
            });
        }

        _tail = tail;
        var pieces = new List<Piece>();
        foreach (Part part in _stable.Concat(_tail))
            part.AddPieces(pieces);

        // The parts up to the last closed fence line of the tail (its line ended) are final from now on.
        if (LastFenceCut(tailText) is { } cut and > 0)
        {
            int count = AIChatText.Split(tailText[..cut]).Count;
            _stable.AddRange(_tail.Take(count));
            _tail = [.. _tail.Skip(count)];
            _fenceCut += cut;
        }

        return pieces;
    }

    /// <summary>The offset after the line break of <paramref name="text"/>'s last closing fence line, scanned as
    /// <see cref="AIChatText.Split"/> scans (a line trimmed to <c>```</c> closes a fence, one starting with it opens
    /// one); null when no closed fence line has its line break yet.</summary>
    private static int? LastFenceCut(string text)
    {
        int? cut = null;
        bool inCode = false;
        int start = 0;
        while (start < text.Length)
        {
            int end = text.IndexOf('\n', start);
            if (end < 0)
                break;
            ReadOnlySpan<char> line = text.AsSpan(start, end - start).Trim();
            if (inCode)
            {
                if (line.SequenceEqual("```"))
                {
                    inCode = false;
                    cut = end + 1;
                }
            }
            else if (line.StartsWith("```", StringComparison.Ordinal))
            {
                inCode = true;
            }

            start = end + 1;
        }

        return cut;
    }

    /// <summary>A part: a text part's value with its blocks and their first lines' offsets, or a code part.</summary>
    private sealed class Part
    {
        private readonly AIChatSegment.Code? _code;
        private readonly string _value = "";
        private readonly List<AIChatBlock> _blocks = [];
        private readonly List<int> _starts = [];

        private Part(AIChatSegment.Code code) => _code = code;

        private Part(string value, List<AIChatBlock> blocks, List<int> starts)
        {
            _value = value;
            _blocks = blocks;
            _starts = starts;
        }

        internal static Part OfCode(AIChatSegment.Code code) => new(code);

        /// <summary>A text part of <paramref name="value"/>: when it grew from <paramref name="old"/>'s, its blocks
        /// before the next-to-last are kept and only the rest is split again.</summary>
        internal static Part OfText(string value, Part? old)
        {
            if (old is { _code: null, _blocks.Count: >= 2 } grown
                && value.StartsWith(grown._value, StringComparison.Ordinal))
            {
                int keep = grown._blocks.Count - 2;
                int from = grown._starts[keep];
                (List<AIChatBlock> rest, List<int> restStarts) = AIChatBlock.SplitWithStarts(value[from..]);
                if (rest.Count > 0)
                {
                    List<AIChatBlock> blocks = [.. grown._blocks.Take(keep), rest[0] with { AfterBlank = grown._blocks[keep].AfterBlank }];
                    blocks.AddRange(rest.Skip(1));
                    List<int> starts = [.. grown._starts.Take(keep), .. restStarts.Select(start => start + from)];
                    return new Part(value, blocks, starts);
                }
            }

            (List<AIChatBlock> all, List<int> allStarts) = AIChatBlock.SplitWithStarts(value);
            return new Part(value, all, allStarts);
        }

        internal void AddPieces(List<Piece> pieces)
        {
            if (_code is { } code)
            {
                pieces.Add(new Piece(null, code, PartStart: true));
                return;
            }

            for (int index = 0; index < _blocks.Count; index++)
                pieces.Add(new Piece(_blocks[index], null, PartStart: index == 0));
        }
    }
}

/// <summary>What a block of an answer's text part is.</summary>
public enum AIChatBlockKind
{
    Heading,
    Item,
    Paragraph,
}

/// <summary>A block of a text part: a heading, a list item (its marker, "•" or "1.", and nesting level) or a paragraph,
/// with the space above it. Ported from AIChatMessageView.swift at ee39bcc (<c>AIChatBlock</c>, 444-520).</summary>
public readonly record struct AIChatBlock(AIChatBlockKind Kind, string Text, string Marker, int Indent, bool AfterBlank)
{
    /// <summary>The gap above the block (none above the first).</summary>
    public double GapAbove => Kind switch
    {
        AIChatBlockKind.Heading => 14,
        AIChatBlockKind.Item => AfterBlank ? 10 : 8,
        _ => 10,
    };

    /// <summary>The blocks of <paramref name="text"/>: "## Title" or an all-bold line is a heading, "- ", "* ", "+ " or
    /// "1. " starts an item, a line right under a paragraph or an item continues it, a blank line separates.</summary>
    public static List<AIChatBlock> Split(string text) => SplitWithStarts(text).Blocks;

    /// <summary><see cref="Split(string)"/>, with the offset in <paramref name="text"/> of each block's first line
    /// (Windows: what the answer's tail parse starts again from).</summary>
    public static (List<AIChatBlock> Blocks, List<int> Starts) SplitWithStarts(string text)
    {
        var blocks = new List<AIChatBlock>();
        var starts = new List<int>();
        bool blank = false;
        int offset = 0;
        foreach (string line in text.Split('\n'))
        {
            int lineStart = offset;
            offset += line.Length + 1;
            string trimmed = line.Trim(' ', '\t', '\r');
            if (trimmed.Length == 0)
            {
                blank = true;
                continue;
            }

            AIChatBlock block;
            if (Heading(trimmed) is { } heading)
            {
                block = new AIChatBlock(AIChatBlockKind.Heading, heading, "", 0, blank);
            }
            else if (Item(trimmed) is { } item)
            {
                int spaces = line.Length - line.TrimStart(' ').Length;
                block = new AIChatBlock(AIChatBlockKind.Item, item.Body, item.Marker, spaces / 2, blank);
            }
            else if (!blank && blocks.Count > 0 && blocks[^1].Kind != AIChatBlockKind.Heading)
            {
                // A line right under a paragraph or an item continues it.
                blocks[^1] = blocks[^1] with { Text = blocks[^1].Text + "\n" + trimmed };
                continue;
            }
            else
            {
                block = new AIChatBlock(AIChatBlockKind.Paragraph, trimmed, "", 0, blank);
            }

            blank = false;
            blocks.Add(block);
            starts.Add(lineStart);
        }

        return (blocks, starts);
    }

    /// <summary>"## Title" → "Title"; a line that is all bold ("**Title**", "**Title:**") → "**Title**".</summary>
    private static string? Heading(string line)
    {
        int hashes = 0;
        while (hashes < line.Length && line[hashes] == '#')
            hashes++;
        if (hashes is >= 1 and <= 6 && hashes < line.Length && line[hashes] == ' ')
            return line[hashes..].Trim(' ', '\t');
        bool colon = line.EndsWith("**:", StringComparison.Ordinal);
        if (line.Length > 4 && line.StartsWith("**", StringComparison.Ordinal)
            && (colon || line.EndsWith("**", StringComparison.Ordinal))
            && !line[2..^(colon ? 3 : 2)].Contains("**", StringComparison.Ordinal))
            return line;
        return null;
    }

    /// <summary>"- text" / "* text" / "+ text" → ("•", "text"); "3. text" → ("3.", "text").</summary>
    private static (string Marker, string Body)? Item(string line)
    {
        if (line.Length >= 2 && line[0] is '-' or '*' or '+' && line[1] == ' ')
            return ("•", line[2..].Trim(' ', '\t'));
        int digits = 0;
        while (digits < line.Length && char.IsAsciiDigit(line[digits]))
            digits++;
        if (digits is >= 1 and <= 3 && line.Length >= digits + 2 && line[digits] == '.' && line[digits + 1] == ' ')
            return (line[..(digits + 1)], line[(digits + 2)..].Trim(' ', '\t'));
        return null;
    }
}
