// S8 and S11: many short calls.
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Histq.Core;

namespace CoreSpike;

internal static class CallExperiments
{
    // S8

    private readonly record struct ScannedLine(IReadOnlyList<SyntaxToken> Tokens, ulong State);

    public static Metrics S8(Side side, string file)
    {
        var language = LanguageTable.LanguageForPath(file) ?? throw new HarnessException($"no language for {file}");
        // The app has the text of a line anyway: a diff's, without its line break.
        var lines = File.ReadAllText(file).Split('\n').Select(line => line.EndsWith('\r') ? line[..^1] : line).ToList();
        if (lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);

        var time = 0.0;
        var proof = "";
        // The first pass is not timed, on both sides: .NET compiles the code again while it runs.
        for (var pass = 0; pass < 2; pass++)
            (time, proof) = Scan();
        // One pass is not enough for .NET to finish that, and the native side has more code of that kind. Not judged:
        // the time once both have settled.
        var later = Enumerable.Range(0, 20).Select(_ => Scan().Item1).ToArray();
        return new Metrics
        {
            ["lines"] = lines.Count, ["scan_ms"] = time, ["settled_ms"] = later[10..].Order().ElementAt(5), ["result_hash"] = proof,
        };

        (double, string) Scan() => side == Side.Rust ? CoreScan(lines, language) : NativeScan(lines, language);
    }

    private static (double, string) NativeScan(List<string> lines, Language language)
    {
        var result = new List<(IReadOnlyList<SyntaxToken> Tokens, ScanState State)>(lines.Count);
        var state = new ScanState();
        var start = Stopwatch.GetTimestamp();
        foreach (var line in lines)
        {
            var tokens = SyntaxScanner.Scan(line, ref state, language);
            result.Add((tokens, state));
        }

        var time = Measure.MsSince(start);
        return (time, Prove(result.Select(line => new ScannedLine(line.Tokens, Packed(line.State)))));
    }

    private static (double, string) CoreScan(List<string> lines, Language language)
    {
        if (language.Id != "Swift")
            throw new HarnessException("the core scans only Swift");
        var result = new List<ScannedLine>(lines.Count);
        var scanner = new CoreScanner();
        var start = Stopwatch.GetTimestamp();
        foreach (var line in lines)
        {
            var tokens = scanner.Scan(line);
            result.Add(new ScannedLine(tokens, scanner.State));
        }

        var time = Measure.MsSince(start);
        return (time, Prove(result));
    }

    /// <summary><c>SyntaxScanner</c> with the core behind it.</summary>
    private sealed class CoreScanner
    {
        /// <summary>The state in front of the line, then the line, in UTF-16.</summary>
        private byte[] _bytes = new byte[1024];

        /// <summary>The end of the last line, as the core packs it. 0 starts a file.</summary>
        public ulong State { get; private set; }

        public IReadOnlyList<SyntaxToken> Scan(string line)
        {
            var text = MemoryMarshal.AsBytes(line.AsSpan());
            var length = sizeof(ulong) + text.Length;
            if (_bytes.Length < length)
                _bytes = new byte[length * 2];
            MemoryMarshal.Write(_bytes, State);
            text.CopyTo(_bytes.AsSpan(sizeof(ulong)));
            var (tokens, state) = Core.Call("""{"syntax.line":{"language":"swift"}}"""u8, _bytes.AsSpan(0, length), Read);
            State = state;
            return tokens;
        }

        /// <summary>The <c>scan</c> layout of core/spike/rust/src/lib.rs, with one line.</summary>
        private static (SyntaxToken[] Tokens, ulong State) Read(CoreView view)
        {
            var bytes = view.Bytes;
            var counts = MemoryMarshal.Cast<byte, uint>(bytes[..8]);
            if (counts[0] != 1)
                throw new HarnessException($"{counts[0]} lines for one");
            var tokens = counts[1] == 0 ? [] : new SyntaxToken[counts[1]];
            var values = MemoryMarshal.Cast<byte, uint>(bytes.Slice(24, tokens.Length * 12));
            for (var index = 0; index < tokens.Length; index++)
            {
                var kind = values[index * 3 + 2] switch
                {
                    0 => TokenKind.Keyword,
                    1 => TokenKind.String,
                    2 => TokenKind.Number,
                    3 => TokenKind.Comment,
                    4 => TokenKind.Type,
                    5 => TokenKind.Punctuation,
                    _ => throw new HarnessException("unknown token kind"),
                };
                tokens[index] = new SyntaxToken((int)values[index * 3], (int)values[index * 3 + 1], kind);
            }

            return (tokens, MemoryMarshal.Read<ulong>(bytes[8..]));
        }
    }

    private static string Prove(IEnumerable<ScannedLine> lines)
    {
        var proof = new Proof();
        foreach (var line in lines)
        {
            proof.Add((long)line.State);
            proof.Add(line.Tokens.Count);
            foreach (var token in line.Tokens)
            {
                proof.Add(token.Start);
                proof.Add(token.Length);
                proof.Add(token.Kind.ToString().ToLowerInvariant());
            }
        }

        return proof.Hex();
    }

    /// <summary><c>ScanState</c> as <c>ScanState::pack</c> of core/spike/rust/src/scan.rs. Its members are internal.</summary>
    private static ulong Packed(ScanState state)
    {
        ulong Member(string name) => Convert.ToUInt64(
            typeof(ScanState).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(state),
            CultureInfo.InvariantCulture);
        return !state.IsInsideConstruct ? 0 : Member("Mode") | Member("Rule") << 8 | Member("Depth") << 32;
    }

    // S11

    public static Metrics S11(int count, int size)
    {
        var empty = Request("").Json.Length;
        if (size < empty + 10)
            throw new HarnessException($"a request has at least {empty + 10} bytes");
        var times = new List<long>(count);
        var padding = new string('x', size - empty - 10);
        for (var number = -1000; number < count; number++)
        {
            // Another text each time.
            var text = (2_000_000_000 + number).ToString(CultureInfo.InvariantCulture) + padding;
            var start = Stopwatch.GetTimestamp();
            var request = Request(text);
            var reply = Core.Call(request.Json.Span, [], static view => view.Decode(CoreJson.Default.Echo));
            var time = Stopwatch.GetTimestamp() - start;
            if (reply.Text != text || request.Json.Length != size)
                throw new HarnessException("not the text that was sent");
            if (number >= 0)
                times.Add(time);
        }

        var (p95, median, max) = Measure.Spread(times);
        return new Metrics
        {
            ["calls"] = times.Count, ["message_bytes"] = size, ["p95_us"] = p95 * 1000, ["median_us"] = median * 1000,
            ["max_us"] = max * 1000,
        };
    }

    public static CoreMessage Request(string text, ReadOnlyMemory<byte> bytes = default) =>
        new CoreRequest { Echo = new Echo(text) }.Message(bytes);
}
