// Fuzzy ranking of a list's rows (ported from Dblore's `SidebarEntityFilter` and `CommandPaletteRanking`, without its
// one-typo tier): each whitespace-separated keyword must hit one of a row's texts, as the whole text, a prefix, a word
// start, anywhere, or as an in-order abbreviation ("chk" in "checkout"); a row's score is the sum of its keywords' best
// hits. Pure and synchronous, so the app runs it off the UI thread. Ported from FuzzyRank.swift at ee39bcc. Used by
// Settings › AI's loaded-models filter (9d9b210) and the command palette.
//
// Windows: Swift works on Characters, so positions, spans and lengths here count text elements (grapheme clusters),
// compared ordinally. A Character "is a letter" when its first scalar is a letter or a letter number (Swift's
// `isAlphabetic` also takes the Other_Alphabetic marks, which .NET does not expose). Keywords are lowercased with the
// invariant culture (simple case mapping), where Swift's `lowercased()` uses the full mapping.
using System.Buffers;
using System.Globalization;
using System.Text;

namespace Histq.Core;

public static class FuzzyRank
{
    // Higher is a stronger hit. Callers compare scores; the gaps are not a contract.
    private const int Subsequence = 2;
    private const int Contains = 3;
    private const int WordBoundary = 4;
    private const int Prefix = 5;
    private const int Exact = 6;

    /// <summary>The query's whitespace-separated terms, lowercased. An empty query has none and matches every
    /// row.</summary>
    public static IReadOnlyList<string> Keywords(string query) =>
        query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(keyword => keyword.ToLowerInvariant()).ToList();

    /// <summary>The indices of the rows whose texts every keyword of <paramref name="query"/> hits, best total score
    /// first, at most <paramref name="limit"/>. On equal scores the shorter first text (the title) wins, as the tighter
    /// match ("Checkout develop" before "Checkout origin/develop"), then the rows' order. <paramref name="rows"/> holds
    /// each row's search texts, already lowercased. An empty query returns the first <paramref name="limit"/> rows. A
    /// cancelled <paramref name="ct"/> gets an empty list.</summary>
    public static IReadOnlyList<int> Rank(
        IReadOnlyList<IReadOnlyList<string>> rows, string query, int limit, CancellationToken ct = default)
    {
        var keywords = Keywords(query).Select(Elements).ToList();
        if (keywords.Count == 0)
            return Enumerable.Range(0, Math.Min(Math.Max(limit, 0), rows.Count)).ToList();
        var scored = new List<(int Index, int Score, int Length)>();
        for (var index = 0; index < rows.Count; index++)
        {
            if (index % 32 == 0 && ct.IsCancellationRequested)
                return [];
            var texts = rows[index];
            if (Score(texts, keywords) is { } score)
                scored.Add((index, score, texts.Count > 0 ? AIPrompts.CharacterCount(texts[0]) : 0));
        }

        return scored.OrderByDescending(hit => hit.Score).ThenBy(hit => hit.Length).ThenBy(hit => hit.Index)
            .Take(Math.Max(limit, 0)).Select(hit => hit.Index).ToList();
    }

    /// <summary>The rank of one keyword in one text, both lowercased; null for no hit.</summary>
    public static int? Score(string needle, string haystack) => Score(Elements(needle), Elements(haystack));

    /// <summary>The sum of each keyword's best hit in <paramref name="texts"/>; null when a keyword hits none of
    /// them.</summary>
    private static int? Score(IReadOnlyList<string> texts, List<string[]> keywords)
    {
        var haystacks = texts.Select(Elements).ToList();
        var total = 0;
        foreach (var keyword in keywords)
        {
            int? best = null;
            foreach (var haystack in haystacks)
            {
                if (Score(keyword, haystack) is { } score && (best is null || score > best))
                    best = score;
            }

            if (best is null)
                return null;
            total += best.Value;
        }

        return total;
    }

    private static int? Score(string[] needle, string[] haystack)
    {
        if (needle.Length == 0)
            return Exact;
        if (ContiguousRank(needle, haystack) is { } contiguous)
            return contiguous;
        // Two-letter terms stay contiguous ("id" still means id); longer ones may skip letters within a short span.
        var maxSpan = needle.Length <= 2 ? needle.Length : needle.Length * 3;
        return HasSubsequence(haystack, needle, maxSpan) ? Subsequence : null;
    }

    /// <summary>The best contiguous hit: the whole text is exact, a hit at index 0 a prefix, a later hit after a
    /// character that is not a letter (space, <c>/</c>, <c>-</c>, a digit) a word start, anything else a plain
    /// contains.</summary>
    private static int? ContiguousRank(string[] needle, string[] haystack)
    {
        if (haystack.AsSpan().SequenceEqual(needle))
            return Exact;
        int? best = null;
        var start = 0;
        while (start < haystack.Length && IndexOf(haystack, needle, start) is var found and >= 0)
        {
            var rank = found == 0 ? Prefix : IsLetter(haystack[found - 1]) ? Contains : WordBoundary;
            best = Math.Max(best ?? rank, rank);
            if (rank >= WordBoundary)
                break;
            start = found + 1;
        }

        return best;
    }

    /// <summary>The needle's characters appear in order within <paramref name="maxSpan"/> characters, so abbreviations
    /// match ("chk" in "checkout") without scattered letters of a long title counting as a hit.</summary>
    private static bool HasSubsequence(string[] haystack, string[] needle, int maxSpan)
    {
        if (needle.Length < 2 || haystack.Length < needle.Length)
            return false;
        var start = 0;
        while (start <= haystack.Length - needle.Length)
        {
            var first = Array.IndexOf(haystack, needle[0], start);
            if (first < 0)
                return false;
            var end = first;
            var matched = true;
            foreach (var character in needle.Skip(1))
            {
                var next = end + 1 < haystack.Length ? Array.IndexOf(haystack, character, end + 1) : -1;
                if (next < 0)
                {
                    matched = false;
                    break;
                }

                end = next;
            }

            if (matched && end - first + 1 <= maxSpan)
                return true;
            start = first + 1;
        }

        return false;
    }

    /// <summary>The first index at or after <paramref name="start"/> where <paramref name="needle"/> starts in
    /// <paramref name="haystack"/>; -1 when none.</summary>
    private static int IndexOf(string[] haystack, string[] needle, int start)
    {
        for (var index = start; index + needle.Length <= haystack.Length; index++)
        {
            if (haystack.AsSpan(index, needle.Length).SequenceEqual(needle))
                return index;
        }

        return -1;
    }

    /// <summary><paramref name="text"/>'s Characters (text elements).</summary>
    private static string[] Elements(string text)
    {
        var elements = new List<string>(text.Length);
        for (var index = 0; index < text.Length;)
        {
            var length = StringInfo.GetNextTextElementLength(text, index);
            elements.Add(text.Substring(index, length));
            index += length;
        }

        return [.. elements];
    }

    private static bool IsLetter(string character) =>
        Rune.DecodeFromUtf16(character, out var rune, out _) == OperationStatus.Done
        && (Rune.IsLetter(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.LetterNumber);
}
