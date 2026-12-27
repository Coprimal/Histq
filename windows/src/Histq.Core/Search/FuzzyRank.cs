// Fuzzy ranking of a list's rows, in the Rust core (core/histq-core/src/fuzzy.rs): each whitespace-separated keyword must
// hit one of a row's texts, as the whole text, a prefix, a word start, anywhere, or as an in-order abbreviation ("chk" in
// "checkout"); a row's score is the sum of its keywords' best hits. Synchronous, so the app runs it off the UI thread.
// Used by Settings › AI's loaded-models filter, the clone dialog and the command palette. The Swift side is HistqCore's
// Search/FuzzyRank.swift.
using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

namespace Histq.Core;

public static class FuzzyRank
{
    /// <summary>The query's whitespace-separated terms, lowercased. An empty query has none and matches every
    /// row.</summary>
    public static IReadOnlyList<string> Keywords(string query) =>
        NativeCore.Call(
            CoreMessage.Request("fuzzy.keywords", new { query, rules = NativeCore.TextRules }),
            reply => reply.Decode<KeywordsReply>()).Keywords;

    /// <summary>The indices of the rows whose texts every keyword of <paramref name="query"/> hits, best total score
    /// first, at most <paramref name="limit"/>. On equal scores the shorter first text (the title) wins, as the tighter
    /// match ("Checkout develop" before "Checkout origin/develop"), then the rows' order. <paramref name="rows"/> holds
    /// each row's search texts, already lowercased. An empty query returns the first <paramref name="limit"/> rows. A
    /// cancelled <paramref name="ct"/> gets an empty list.</summary>
    public static IReadOnlyList<int> Rank(
        IReadOnlyList<IReadOnlyList<string>> rows, string query, int limit, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return [];
        // Each row: its number of texts, and for each text its length and UTF-8.
        var bytes = new ArrayBufferWriter<byte>();
        void Add(int number)
        {
            MemoryMarshal.Write(bytes.GetSpan(4), number);
            bytes.Advance(4);
        }

        foreach (var row in rows)
        {
            Add(row.Count);
            foreach (var text in row)
            {
                Add(Encoding.UTF8.GetByteCount(text));
                Encoding.UTF8.GetBytes(text, bytes);
            }
        }

        // The core cannot be cancelled within the call.
        if (ct.IsCancellationRequested)
            return [];
        var request = CoreMessage.Request(
            "fuzzy.rank", new { query, limit = Math.Max(limit, 0), rules = NativeCore.TextRules });
        var ranked = NativeCore.Call(
            request.Json, bytes.WrittenSpan, reply => reply.Array<int>(0, reply.Bytes.Length / 4));
        return ct.IsCancellationRequested ? [] : ranked;
    }

    /// <summary>The rank of one keyword in one text, both lowercased, higher for a stronger hit; null for no hit. Callers
    /// compare scores; the gaps are not a contract.</summary>
    public static int? Score(string needle, string haystack) =>
        NativeCore.Call(
            CoreMessage.Request("fuzzy.score", new { word = needle, text = haystack, rules = NativeCore.TextRules }),
            reply => reply.Decode<ScoreReply>()).Score;

    private sealed record KeywordsReply(string[] Keywords);

    private sealed record ScoreReply(int? Score);
}
