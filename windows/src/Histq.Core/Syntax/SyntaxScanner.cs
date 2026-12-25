// A per-line tokenizer for syntax colors: the scanner of the Rust core (core/histq-core/src/syntax) with a Language from
// LanguageTable. A ScanState carries open block comments and multi-line strings from one line to the next, so a diff or
// conflict pane can scan only the lines it shows (keeping one state per side) and cache the state at each line start.
// The Swift side is HistqCore's Syntax/SyntaxScanner.swift.
using System.Runtime.InteropServices;

namespace Histq.Core;

/// <summary>What a token is, for its color. By their numbers in the core.</summary>
public enum TokenKind
{
    Keyword = 0,
    String = 1,
    Number = 2,
    Comment = 3,
    Type = 4,
    Punctuation = 5,

    /// <summary>Everything else. The scanner never emits it: the gaps between tokens are plain.</summary>
    Plain = 6,
}

/// <summary>A colored run of one line: <see cref="Start"/> and <see cref="Length"/> in UTF-16 units from the start of the
/// line. Laid out as the <c>token</c> of histq_core.h.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4, Size = 12)]
public readonly record struct SyntaxToken(int Start, int Length, TokenKind Kind);

/// <summary>
/// What is still open at the end of a line: nothing, a block comment or a multi-line string. Start a file with
/// <c>new ScanState()</c>. Laid out as the <c>state</c> of histq_core.h.
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 8)]
public readonly record struct ScanState
{
    /// <summary>The core's number for it, valid only for its language; 0: nothing is open.</summary>
    internal ulong Packed { get; init; }

    /// <summary>The line ended inside a block comment or a multi-line string.</summary>
    public bool IsInsideConstruct => Packed != 0;
}

public static class SyntaxScanner
{
    /// <summary>
    /// Tokens of one line, without its line break, in order and not overlapping. <paramref name="state"/> is the state at
    /// the end of the previous line and becomes the state at the end of this one. A null language (plain text) gives no
    /// tokens.
    /// </summary>
    public static IReadOnlyList<SyntaxToken> Scan(string line, ref ScanState state, Language? language) =>
        ScanLines([line], ref state, language)[0];

    /// <summary>
    /// <see cref="Scan"/> for each of <paramref name="lines"/> in order, in one call of the core, which is faster than one
    /// call per line. Its reply must stay below 2 GB, at most 12 bytes per UTF-16 unit: scan a long text in batches.
    /// </summary>
    public static IReadOnlyList<SyntaxToken>[] ScanLines(
        IReadOnlyList<string> lines, ref ScanState state, Language? language)
    {
        var count = lines.Count;
        var tokens = new IReadOnlyList<SyntaxToken>[count];
        if (language is null || count == 0)
        {
            Array.Fill(tokens, []);
            return tokens;
        }

        // u64 state | u32 line count | u32 length[line count] | the text of all lines
        var text = 12 + count * 4;
        var request = new byte[checked(text + lines.Sum(line => line.Length) * 2)];
        MemoryMarshal.Write(request, state);
        MemoryMarshal.Write(request.AsSpan(8), count);
        for (var i = 0; i < count; i++)
        {
            var line = MemoryMarshal.AsBytes(lines[i].AsSpan());
            MemoryMarshal.Write(request.AsSpan(12 + i * 4), lines[i].Length);
            line.CopyTo(request.AsSpan(text));
            text += line.Length;
        }

        // u64 state[line count] | u32 token count[line count] | token[...]
        state = NativeCore.Call(language.ScanRequest, request, reply =>
        {
            var counts = reply.Array<int>(count * 8, count);
            var offset = count * 12;
            for (var i = 0; i < count; i++)
            {
                tokens[i] = reply.Array<SyntaxToken>(offset, counts[i]);
                offset += counts[i] * 12;
            }

            return reply.Array<ScanState>((count - 1) * 8, 1)[0];
        });
        return tokens;
    }
}
