// Reads `git blame --porcelain` of one file, at a commit or of the working tree, as runs of consecutive lines that come
// from the same commit; or streams `git blame --incremental` (no text) onto the file's own lines (`BlameMap`), so the
// first lines show before git has finished. Ported from BlameReader.swift at 52c12c9.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace Histq.Core;

/// <summary>A run of consecutive lines that come from one commit. Text fields come from the repo and are untrusted.</summary>
/// <param name="Hash">The commit; all zeros for lines not committed yet (a working tree blame).</param>
public sealed record BlameGroup(
    string Hash, string AuthorName, DateTimeOffset AuthorDate, string Summary, IReadOnlyList<BlameGroup.Line> Lines)
{
    /// <param name="OriginalLine">The line's number in the commit that added it (1-based).</param>
    /// <param name="FinalLine">The line's number in the blamed file (1-based).</param>
    /// <param name="Text">The line without its newline (invalid UTF-8 shows as U+FFFD).</param>
    public sealed record Line(int OriginalLine, int FinalLine, string Text);

    /// <summary>False for "Not Committed Yet" lines.</summary>
    public bool IsCommitted => Hash.Any(c => c != '0');

    public bool Equals(BlameGroup? other) =>
        other is not null
        && string.Equals(Hash, other.Hash, StringComparison.Ordinal)
        && string.Equals(AuthorName, other.AuthorName, StringComparison.Ordinal)
        && AuthorDate == other.AuthorDate
        && string.Equals(Summary, other.Summary, StringComparison.Ordinal)
        && Lines.SequenceEqual(other.Lines);

    public override int GetHashCode() => HashCode.Combine(StringComparer.Ordinal.GetHashCode(Hash), Lines.Count);
}

public static class BlameReader
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(100);

    public static IReadOnlyList<string> ResolveArguments(string revision) =>
        ["rev-parse", "--verify", "--end-of-options", revision + "^{commit}"];

    /// <summary>
    /// No <c>--end-of-options</c>: after it, git 2.54 blame reads <c>--</c> as a path (<c>fatal: bad revision</c>).
    /// <paramref name="commit"/> is always an object ID <see cref="ResolveArguments"/> checked, so it can never be read as
    /// an option.
    /// </summary>
    public static IReadOnlyList<string> BlameArguments(string path, string? commit) =>
        ["blame", "--porcelain", "--no-textconv", .. commit is null ? [] : new[] { commit }, "--", path];

    /// <summary><see cref="BlameArguments"/> with <c>--incremental</c>: groups as git finds them, without the lines'
    /// text.</summary>
    public static IReadOnlyList<string> IncrementalArguments(string path, string? commit) =>
        ["blame", "--incremental", "--no-textconv", .. commit is null ? [] : new[] { commit }, "--", path];

    /// <summary>
    /// The lines of a file's bytes as blame numbers them: split on <c>\n</c> only (a <c>\r</c> stays in its line), empty
    /// lines kept, none after a final newline; invalid UTF-8 shows as U+FFFD.
    /// </summary>
    public static IReadOnlyList<string> Lines(ReadOnlySpan<byte> data)
    {
        var lines = new List<string>();
        var rest = data;
        while (rest.IndexOf((byte)'\n') is var end and >= 0)
        {
            lines.Add(Encoding.UTF8.GetString(rest[..end]));
            rest = rest[(end + 1)..];
        }

        if (!rest.IsEmpty)
        {
            lines.Add(Encoding.UTF8.GetString(rest));
        }

        return lines;
    }

    /// <summary>
    /// <see cref="ReadAsync"/>'s blame as <c>git blame --incremental</c> finds it, in batches: the groups parsed since
    /// the last batch once <paramref name="interval"/> (100 ms when null) has passed since it (or since the start,
    /// checked as each group completes), the rest at the end; each batch is a new list. Same <paramref name="env"/>
    /// rules and errors as <see cref="ReadAsync"/>; the enumeration throws <see cref="GitError"/> when git fails. Ending
    /// the enumeration early stops git; cancelling <paramref name="ct"/> stops it too and throws
    /// <see cref="OperationCanceledException"/> (the last batch is never yielded then).
    /// </summary>
    public static async IAsyncEnumerable<IReadOnlyList<BlameChunk>> BatchesAsync(
        string path, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, string? revision = null,
        TimeSpan? interval = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var every = interval ?? DefaultInterval;
        var commit = revision is null ? null : await ResolveAsync(revision, runner, cwd, env, ct).ConfigureAwait(false);
        var parser = new BlameIncrementalParser();
        var batch = new List<BlameChunk>();
        var last = Stopwatch.GetTimestamp();
        var lines = runner.StreamAsync(IncrementalArguments(path, commit), cwd, env, ct: ct);
        await foreach (var line in lines.ConfigureAwait(false))
        {
            if (line.Source != GitRunner.LineSource.Stdout || parser.Feed(line.Text) is not { } chunk)
            {
                continue;
            }

            batch.Add(chunk);
            if (Stopwatch.GetElapsedTime(last) >= every)
            {
                yield return batch;
                batch = [];
                last = Stopwatch.GetTimestamp();
            }
        }

        ct.ThrowIfCancellationRequested();
        if (batch.Count > 0)
        {
            yield return batch;
        }
    }

    /// <summary>
    /// The blame of <paramref name="path"/> (root-relative) at <paramref name="revision"/> (any commit-ish), or of the
    /// working tree when null, so uncommitted lines show as "Not Committed Yet". <paramref name="env"/> must be the read
    /// environment built by <see cref="GitInvocation.ReadEnvironmentAsync"/> for this <paramref name="cwd"/>, which
    /// blanks the repo's filter and textconv commands, so a working tree blame never runs a filter. Throws
    /// <see cref="GitError"/>; a failure is never retried with another environment. Cancelling <paramref name="ct"/>
    /// kills git and throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public static async Task<IReadOnlyList<BlameGroup>> ReadAsync(
        string path, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, string? revision = null,
        CancellationToken ct = default)
    {
        var commit = revision is null ? null : await ResolveAsync(revision, runner, cwd, env, ct).ConfigureAwait(false);
        return Parse((await runner.RunAsync(BlameArguments(path, commit), cwd, env, ct: ct).ConfigureAwait(false)).Stdout);
    }

    private static async Task<string> ResolveAsync(
        string revision, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var oid = (await runner.RunAsync(ResolveArguments(revision), cwd, env, ct: ct).ConfigureAwait(false)).Text
            .Trim('\n', '\r');
        return GitOperations.IsObjectID(oid) ? oid : throw GitError.Other(1, $"Not a commit: {revision}");
    }

    /// <summary>
    /// Porcelain gives each line a <c>&lt;hash&gt; &lt;original&gt; &lt;final&gt;[ &lt;count&gt;]</c> header, the
    /// commit's <c>key value</c> lines only the first time the commit shows up, then the line's text after a TAB.
    /// </summary>
    internal static IReadOnlyList<BlameGroup> Parse(byte[] output)
    {
        var infos = new Dictionary<string, BlameInfo>(StringComparer.Ordinal);
        var runs = new List<(string Hash, List<BlameGroup.Line> Lines)>();
        string? hash = null;
        var original = 0;
        var final = 0;
        ReadOnlySpan<byte> data = output;
        foreach (var range in ReadParsing.Split(data, (byte)'\n'))
        {
            var raw = data[range];
            if (raw[0] == (byte)'\t')
            {
                if (hash is null)
                {
                    continue;
                }

                var line = new BlameGroup.Line(original, final, Encoding.UTF8.GetString(raw[1..]));
                if (runs.Count > 0 && runs[^1].Hash == hash)
                {
                    runs[^1].Lines.Add(line);
                }
                else
                {
                    runs.Add((hash, [line]));
                }

                hash = null;
                continue;
            }

            var text = Encoding.UTF8.GetString(raw);
            var space = text.IndexOf(' ', StringComparison.Ordinal);
            if (space < 0)
            {
                continue;
            }

            var key = text[..space];
            var value = text[(space + 1)..];
            if (hash is null)
            {
                var numbers = ReadParsing.SplitText(value, ' ');
                if (LogParser.IsHash(key) && numbers.Count >= 2
                    && ReadParsing.Integer(numbers[0]) is { } originalLine
                    && ReadParsing.Integer(numbers[1]) is { } finalLine)
                {
                    hash = key;
                    original = originalLine;
                    final = finalLine;
                }

                continue;
            }

            BlameInfo.Take(infos, hash, key, value);
        }

        return runs.Select(run =>
        {
            var info = infos.GetValueOrDefault(run.Hash) ?? new BlameInfo();
            return new BlameGroup(run.Hash, info.Author, ReadParsing.UnixDate(info.Time), info.Summary, run.Lines);
        }).ToList();
    }
}

/// <summary>A commit's <c>author</c>, <c>author-time</c> and <c>summary</c> lines of a blame output.</summary>
internal sealed class BlameInfo
{
    public string Author { get; private set; } = "";

    public double Time { get; private set; }

    public string Summary { get; private set; } = "";

    /// <summary>Stores <paramref name="key"/>'s <paramref name="value"/> in <paramref name="hash"/>'s info when it is one
    /// of the three; the rest are ignored.</summary>
    public static void Take(Dictionary<string, BlameInfo> infos, string hash, string key, string value)
    {
        if (key is not ("author" or "author-time" or "summary"))
        {
            return;
        }

        if (!infos.TryGetValue(hash, out var info))
        {
            info = new BlameInfo();
            infos[hash] = info;
        }

        switch (key)
        {
            case "author":
                info.Author = value;
                break;
            case "author-time":
                info.Time = ReadParsing.Seconds(value) ?? 0;
                break;
            default:
                info.Summary = value;
                break;
        }
    }
}

/// <summary>
/// One <c>git blame --incremental</c> group: <paramref name="Count"/> lines of the blamed file from
/// <paramref name="FinalLine"/> on (1-based) came from <paramref name="Hash"/>, where they start at
/// <paramref name="OriginalLine"/>. Text fields come from the repo and are untrusted.
/// </summary>
public sealed record BlameChunk(
    string Hash, string AuthorName, DateTimeOffset AuthorDate, string Summary, int OriginalLine, int FinalLine,
    int Count);

/// <summary>
/// Reads <c>git blame --incremental</c> a line at a time: a <c>&lt;hash&gt; &lt;original&gt; &lt;final&gt;
/// &lt;count&gt;</c> header opens a group, the commit's <c>key value</c> lines follow only the first time the commit
/// shows up (later groups of it reuse them), and a <c>filename</c> line closes the group.
/// </summary>
internal sealed class BlameIncrementalParser
{
    private readonly Dictionary<string, BlameInfo> _infos = new(StringComparer.Ordinal);
    private (string Hash, int Original, int Final, int Count)? _open;

    /// <summary>Feeds one line; the group it closes, if any.</summary>
    public BlameChunk? Feed(string line)
    {
        var space = line.IndexOf(' ', StringComparison.Ordinal);
        if (space < 0)
        {
            return null;
        }

        var key = line[..space];
        var value = line[(space + 1)..];
        if (_open is not { } group)
        {
            // Only a header opens a group, so a commit's `summary` can never be read as one.
            var numbers = ReadParsing.SplitText(value, ' ');
            if (LogParser.IsHash(key) && numbers.Count == 3 && ReadParsing.Integer(numbers[0]) is { } original
                && ReadParsing.Integer(numbers[1]) is { } final && ReadParsing.Integer(numbers[2]) is { } count)
            {
                _open = (key, original, final, count);
            }

            return null;
        }

        if (key != "filename")
        {
            BlameInfo.Take(_infos, group.Hash, key, value);
            return null;
        }

        _open = null;
        var info = _infos.GetValueOrDefault(group.Hash) ?? new BlameInfo();
        return new BlameChunk(group.Hash, info.Author, ReadParsing.UnixDate(info.Time), info.Summary, group.Original,
            group.Final, group.Count);
    }
}

/// <summary>
/// A file's lines and, as blame groups arrive in any order, the commit of each: <see cref="Commits"/> in first-seen
/// order, <c>Owners[i]</c> the index of line i's commit (-1 until blamed). A group past the lines (a working file
/// changed between its read and blame's) is cut at the last line.
/// </summary>
public sealed class BlameMap
{
    private readonly List<Commit> _commits = [];
    private readonly int[] _owners;
    private readonly int[] _originalLines;
    private readonly Dictionary<string, int> _indices = new(StringComparer.Ordinal);

    public BlameMap(IReadOnlyList<string> text)
    {
        Text = text;
        _owners = new int[text.Count];
        Array.Fill(_owners, -1);
        _originalLines = new int[text.Count];
    }

    /// <summary>One commit of the map. Text fields come from the repo and are untrusted.</summary>
    public sealed record Commit(string Hash, string AuthorName, DateTimeOffset AuthorDate, string Summary)
    {
        /// <summary>False for "Not Committed Yet" lines.</summary>
        public bool IsCommitted => Hash.Any(c => c != '0');
    }

    public IReadOnlyList<string> Text { get; }

    public IReadOnlyList<Commit> Commits => _commits;

    public IReadOnlyList<int> Owners => _owners;

    /// <summary>Each line's number in its commit (0 until blamed).</summary>
    public IReadOnlyList<int> OriginalLines => _originalLines;

    /// <summary>The lines blamed so far.</summary>
    public int Blamed { get; private set; }

    /// <summary>The blamed lines as <see cref="BlameReader.ReadAsync"/> gives them: runs of consecutive lines from the
    /// same commit.</summary>
    public IReadOnlyList<BlameGroup> Groups
    {
        get
        {
            var groups = new List<BlameGroup>();
            var index = 0;
            while (index < Text.Count)
            {
                var owner = _owners[index];
                var lines = new List<BlameGroup.Line>();
                while (index < Text.Count && _owners[index] == owner)
                {
                    lines.Add(new BlameGroup.Line(_originalLines[index], index + 1, Text[index]));
                    index++;
                }

                if (owner < 0)
                {
                    continue;
                }

                var commit = _commits[owner];
                groups.Add(new BlameGroup(commit.Hash, commit.AuthorName, commit.AuthorDate, commit.Summary, lines));
            }

            return groups;
        }
    }

    /// <summary>The commit of line <paramref name="index"/> (0-based), null until blamed.</summary>
    public Commit? CommitAt(int index) => _owners[index] is var owner and >= 0 ? _commits[owner] : null;

    /// <summary>Blames the lines of <paramref name="chunks"/>.</summary>
    public void Apply(IEnumerable<BlameChunk> chunks)
    {
        foreach (var chunk in chunks)
        {
            if (!_indices.TryGetValue(chunk.Hash, out var owner))
            {
                owner = _commits.Count;
                _indices[chunk.Hash] = owner;
                _commits.Add(new Commit(chunk.Hash, chunk.AuthorName, chunk.AuthorDate, chunk.Summary));
            }

            var first = Math.Max(0, chunk.FinalLine - 1);
            var end = Math.Min(Text.Count, chunk.FinalLine - 1 + chunk.Count);
            for (var index = first; index < end; index++)
            {
                if (_owners[index] < 0)
                {
                    Blamed++;
                }

                _owners[index] = owner;
                _originalLines[index] = chunk.OriginalLine + index - (chunk.FinalLine - 1);
            }
        }
    }
}
