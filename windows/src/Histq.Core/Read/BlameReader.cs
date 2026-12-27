// Reads `git blame --porcelain` of one file, at a commit or of the working tree, as runs of consecutive lines that come
// from the same commit; or streams `git blame --incremental` (no text) onto the file's own lines (`BlameMap`), so the
// first lines show before git has finished. The Rust core (core/histq-core/src/read/history.rs) runs git and parses its
// output; this makes the groups of the result.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using PackedRange = Histq.Core.LogReader.PackedRange;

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
    /// <summary>How long the core keeps groups before it sends them.</summary>
    private static readonly TimeSpan CoreInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>What the core says of a revision that names no commit; it puts no argument into an error.</summary>
    private static readonly GitError NotACommit = GitError.Other(1, "Not a commit");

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
    /// <see cref="ReadAsync"/>'s blame as <c>git blame --incremental</c> finds it, in batches: the groups found since
    /// the last batch once <paramref name="interval"/> (100 ms when null) has passed since it (or since the start), the
    /// rest at the end; each batch is a new list. The core sends groups every 100 ms, so a shorter interval brings none
    /// of them sooner, but with zero each group is a batch of its own. Same <paramref name="env"/> rules and errors as
    /// <see cref="ReadAsync"/>; the enumeration throws <see cref="GitError"/> when git fails. Ending the enumeration
    /// early stops git; cancelling <paramref name="ct"/> stops it too and throws
    /// <see cref="OperationCanceledException"/> (the last batch is never yielded then).
    /// </summary>
    public static async IAsyncEnumerable<IReadOnlyList<BlameChunk>> BatchesAsync(
        string path, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, string? revision = null,
        TimeSpan? interval = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var every = interval ?? CoreInterval;
        // Those of all items so far: a run names its commit by the place here.
        var commits = new List<BlameMap.Commit>();
        var batch = new List<BlameChunk>();
        var last = Stopwatch.GetTimestamp();
        // On the core's thread, one item at a time.
        void AddRuns(CoreView item, ChannelWriter<IReadOnlyList<BlameChunk>> batches)
        {
            void Publish()
            {
                batches.TryWrite(batch);
                batch = [];
                last = Stopwatch.GetTimestamp();
            }

            var runsAt = UnpackCommits(item, commits);
            var count = item.Read<int>(4);
            for (var i = 0; i < count; i++)
            {
                var run = item.Read<PackedRun>(runsAt + (i * PackedRun.Size));
                var commit = commits[run.Commit];
                batch.Add(new BlameChunk(
                    commit.Hash, commit.AuthorName, commit.AuthorDate, commit.Summary, run.OriginalLine, run.FinalLine,
                    run.Count));
                if (every <= TimeSpan.Zero)
                {
                    Publish();
                }
            }

            // Up to the core's own interval by its clock alone: another one could keep the item until the next.
            if (batch.Count > 0 && (every <= CoreInterval || Stopwatch.GetElapsedTime(last) >= every))
            {
                Publish();
            }
        }

        var full = CoreReads.StreamAsync<IReadOnlyList<BlameChunk>>(
            "blame.lines", git => new { git, path, revision }, AddRuns, runner, cwd, env, ct,
            error => WithRevision(error, revision));
        await foreach (var chunks in full.ConfigureAwait(false))
        {
            yield return chunks;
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
        try
        {
            return await CoreReads.RunAsync(
                "blame.read", git => new { git, path, revision }, Unpack, runner, cwd, env, ct).ConfigureAwait(false);
        }
        catch (GitError error) when (error.Equals(NotACommit))
        {
            throw WithRevision(error, revision);
        }
    }

    private static GitError WithRevision(GitError error, string? revision) =>
        error.Equals(NotACommit) ? GitError.Other(1, $"Not a commit: {revision}") : error;

    /// <summary>The blame of an output of <c>git blame --porcelain</c>, also of one that was cut.</summary>
    internal static IReadOnlyList<BlameGroup> Parse(byte[] output) =>
        NativeCore.Call("""{"blame.parse":{}}"""u8, output, Unpack);

    private static IReadOnlyList<BlameGroup> Unpack(CoreView reply)
    {
        var commits = new List<BlameMap.Commit>();
        var linesAt = UnpackCommits(reply, commits);
        var count = reply.Read<int>(4);
        var groups = new List<BlameGroup>();
        var next = 0;
        while (next < count)
        {
            var place = reply.Read<PackedLine>(linesAt + (next * PackedLine.Size)).Commit;
            var lines = new List<BlameGroup.Line>();
            for (; next < count; next++)
            {
                var line = reply.Read<PackedLine>(linesAt + (next * PackedLine.Size));
                if (line.Commit != place)
                {
                    break;
                }

                lines.Add(new BlameGroup.Line(line.OriginalLine, line.FinalLine, reply.Text(line.Text)));
            }

            var commit = commits[place];
            groups.Add(new BlameGroup(commit.Hash, commit.AuthorName, commit.AuthorDate, commit.Summary, lines));
        }

        return groups;
    }

    /// <summary>Adds the commits of a <c>BLAME</c> or <c>BLAME_RUNS</c> to <paramref name="commits"/>; where its other
    /// records start.</summary>
    private static int UnpackCommits(CoreView reply, List<BlameMap.Commit> commits)
    {
        const int headerSize = 8;
        const int commitSize = 32;
        var count = reply.Read<int>(0);
        for (var i = 0; i < count; i++)
        {
            var commit = reply.Read<PackedCommit>(headerSize + (i * commitSize));
            commits.Add(new BlameMap.Commit(
                reply.Text(commit.Hash), reply.Text(commit.Author), ReadParsing.UnixDate(commit.AuthorTime),
                reply.Text(commit.Summary)));
        }

        return headerSize + (count * commitSize);
    }

    /// <summary>The <c>BLAME_COMMIT</c> of histq_core.h.</summary>
    private readonly record struct PackedCommit(
        long AuthorTime, PackedRange Hash, PackedRange Author, PackedRange Summary);

    /// <summary>A run of <c>BLAME_RUNS</c>.</summary>
    private readonly record struct PackedRun(int FinalLine, int OriginalLine, int Count, int Commit)
    {
        public const int Size = 16;
    }

    /// <summary>A line of <c>BLAME</c>.</summary>
    private readonly record struct PackedLine(int FinalLine, int OriginalLine, int Commit, PackedRange Text)
    {
        public const int Size = 20;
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
