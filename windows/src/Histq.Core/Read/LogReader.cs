// Streams the commit history for the graph: every ref but the stash and notes, children before parents (by date or
// by branch, `LogReader.Order`), parsed as git writes it and published in pages so the first rows can show before git
// has finished. The Rust core (core/histq-core/src/read/log.rs) makes git's arguments, runs it and parses its output;
// this makes `Commit`s of the result.
//
// Also holds `ReadParsing`, the Swift-compatible splitting and number parsing every reader shares (Swift's `split`
// omits empty pieces unless told not to, and its empty pieces do not count toward `maxSplits`).
using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;

namespace Histq.Core;

/// <summary>One commit of the history. Text fields come from the repo and are untrusted.</summary>
/// <param name="Parents">First parent first; empty for a root commit, two or more for a merge.</param>
public sealed record Commit(
    string Hash,
    IReadOnlyList<string> Parents,
    string AuthorName,
    string AuthorEmail,
    DateTimeOffset AuthorDate,
    DateTimeOffset CommitterDate,
    string Subject,
    string Body,
    string CommitterName = "",
    string CommitterEmail = "")
{
    public string Id => Hash;

    public bool IsMerge => Parents.Count > 1;

    public bool Equals(Commit? other) =>
        other is not null
        && string.Equals(Hash, other.Hash, StringComparison.Ordinal)
        && Parents.SequenceEqual(other.Parents, StringComparer.Ordinal)
        && string.Equals(AuthorName, other.AuthorName, StringComparison.Ordinal)
        && string.Equals(AuthorEmail, other.AuthorEmail, StringComparison.Ordinal)
        && AuthorDate == other.AuthorDate
        && CommitterDate == other.CommitterDate
        && string.Equals(Subject, other.Subject, StringComparison.Ordinal)
        && string.Equals(Body, other.Body, StringComparison.Ordinal)
        && string.Equals(CommitterName, other.CommitterName, StringComparison.Ordinal)
        && string.Equals(CommitterEmail, other.CommitterEmail, StringComparison.Ordinal);

    public override int GetHashCode() =>
        HashCode.Combine(StringComparer.Ordinal.GetHashCode(Hash), Parents.Count, AuthorDate, CommitterDate);
}

public static class LogReader
{
    public const int DefaultPageSize = 500;

    /// <summary>The most commits of a batch of the core.</summary>
    private const int BatchSize = 8192;

    /// <summary>Made on first use, and a failure is not kept: a library that does not load must fail the read, not this
    /// type.</summary>
    private static readonly Lazy<IReadOnlyList<string>> WholeHistory =
        new(() => ArgumentsFor([], []), LazyThreadSafetyMode.PublicationOnly);

    /// <summary>The order of the log's commits; both list every commit above its parents.</summary>
    public enum Order
    {
        /// <summary>
        /// <c>git log --date-order</c>: newest committer date first, every commit still above its parents, so the
        /// branches interleave.
        /// </summary>
        Date,

        /// <summary><c>git log --topo-order</c>: a line of history is listed whole before the next.</summary>
        Branch,
    }

    /// <summary>
    /// <c>--exclude</c> must come before <c>--all</c> (git applies it to the next <c>--all</c>/<c>--branches</c>/...),
    /// so stash internals (<c>stash@{n}</c> and its index and untracked commits), notes and <c>git maintenance</c>'s
    /// prefetch refs (hidden copies of the remotes) never become rows. A remote's HEAD
    /// (<c>refs/remotes/&lt;remote&gt;/HEAD</c>) is a symref to one of its branches, which <c>--all</c> reads anyway,
    /// so leaving it out changes nothing until that branch is hidden (the user cannot hide the symref itself,
    /// <see cref="RefReader"/> leaves it out), and then it cannot bring the hidden branch's commits back. <c>-z</c> ends
    /// every record with NUL, which git cannot emit inside a name or message (its formatter stops at a NUL, and the
    /// read environment pins UTF-8 output), so no commit text can start a record of its own. Fields are separated by
    /// <c>\x1f</c>, which git does not escape: the fixed-format fields come first and the body last, so a stray
    /// <c>\x1f</c> in a name or message cannot shift the hash, parents or dates (see <see cref="LogParser"/>).
    /// </summary>
    public static IReadOnlyList<string> Arguments => WholeHistory.Value;

    /// <summary>
    /// <see cref="Arguments"/> with refs hidden or branches soloed, and with the <paramref name="alsoFrom"/> hashes (see
    /// <see cref="PagesAsync"/>); with no hidden or soloed ref it is <see cref="Arguments"/> followed by those hashes.
    /// Hide puts an <c>--exclude</c> per ref before <c>--all</c>. Solo drops <c>--all</c> and ends the command with
    /// <c>--end-of-options &lt;refs&gt; HEAD &lt;hashes&gt; --</c>: HEAD keeps the WIP row's base, and the trailing
    /// <c>--</c> keeps a worktree file named <c>HEAD</c> (or a hash) from being read as a path. A ref both hidden and
    /// soloed is shown: its <c>--exclude</c> is still passed, but git applies it only to a following <c>--all</c>, which
    /// solo mode has not. Only full ref names that git would accept are passed, the rest are dropped: hidden ones under
    /// <c>refs/heads/</c>, <c>refs/remotes/</c> or <c>refs/tags/</c>, soloed ones under the first two; if no soloed ref
    /// is left, every ref is read. <see cref="Order.Date"/> puts <c>--date-order</c> in place of <c>--topo-order</c>.
    /// Only non-empty ASCII hex strings of <paramref name="alsoFrom"/> are passed.
    /// </summary>
    public static IReadOnlyList<string> ArgumentsFor(
        IReadOnlyList<string> hidden, IReadOnlyList<string> solo, IReadOnlyList<string>? alsoFrom = null,
        Order order = Order.Branch)
    {
        var request = CoreMessage.Request("log.arguments", new { query = Query(hidden, solo, alsoFrom, order) });
        return NativeCore.Call(request, reply => reply.Decode<ArgumentsReply>().Arguments);
    }

    private sealed record ArgumentsReply(IReadOnlyList<string> Arguments);

    /// <summary>The <c>QUERY</c> of histq_core.h.</summary>
    internal sealed record LogQuery(
        string Order, IReadOnlyList<string> Hidden, IReadOnlyList<string> Solo, IReadOnlyList<string> AlsoFrom);

    internal static LogQuery Query(
        IReadOnlyList<string>? hidden, IReadOnlyList<string>? solo, IReadOnlyList<string>? alsoFrom, Order order) =>
        new(order == Order.Date ? "date" : "branch", hidden ?? [], solo ?? [], alsoFrom ?? []);

    /// <summary>
    /// Streams the history of the repository at <paramref name="cwd"/> in pages of up to <paramref name="pageSize"/>
    /// commits (the last page may be shorter; an empty repository yields no page). Each page is a new list.
    /// <paramref name="env"/> must be the read environment built by <see cref="GitInvocation.ReadEnvironmentAsync"/>
    /// for this <paramref name="cwd"/>. git starts on the first <c>MoveNextAsync</c>. The enumeration throws
    /// <see cref="GitError"/> when git fails. Ending the enumeration early stops git; cancelling
    /// <paramref name="ct"/> stops it too and throws <see cref="OperationCanceledException"/> (the last, partial page
    /// is never yielded then).
    /// </summary>
    /// <param name="alsoFrom">Commit hashes whose history is read too, e.g. the stashes' bases, so a stash made on a
    /// commit no branch holds any more still has its base in the log. Anything but a hex hash is left out, so it can
    /// never be read as an option.</param>
    /// <param name="hidden">Full ref names, see <see cref="ArgumentsFor"/>.</param>
    /// <param name="solo">Full ref names, see <see cref="ArgumentsFor"/>.</param>
    /// <param name="order">The order of the commits.</param>
    public static async IAsyncEnumerable<IReadOnlyList<Commit>> PagesAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, int pageSize = DefaultPageSize,
        IReadOnlyList<string>? alsoFrom = null, IReadOnlyList<string>? hidden = null,
        IReadOnlyList<string>? solo = null, Order order = Order.Branch,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var observer = GitRunner.ProcessObserver;
        var request = CoreMessage.Request("log.commits", new
        {
            git = runner.LogRequest(cwd, env, isObserved: observer is not null),
            query = Query(hidden, solo, alsoFrom, order),
            // The first batch comes early, so it is the first page.
            firstRows = Math.Clamp(pageSize, 1, BatchSize),
        });
        var capacity = Math.Clamp(pageSize, 0, DefaultPageSize * 4);
        // Filled over the borders of the batches, so that only the last page can be short.
        var page = new List<Commit>(capacity);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        // On the core's thread: git waits meanwhile, so no batch piles up as bytes beside its commits.
        void AddBatch(CoreView item, ChannelWriter<IReadOnlyList<Commit>> pages)
        {
            if (item.Bytes.IsEmpty)
            {
                if (observer is not null)
                {
                    GitRunner.Report(item, observer);
                }

                return;
            }

            var batch = new PackedCommits(item, names);
            for (var i = 0; i < batch.Count; i++)
            {
                page.Add(batch[i]);
                if (page.Count >= pageSize)
                {
                    if (!pages.TryWrite(page))
                    {
                        // Nobody reads any more.
                        return;
                    }

                    page = new List<Commit>(capacity);
                }
            }
        }

        var full = NativeCore.StreamAsync<IReadOnlyList<Commit>>(
            request, AddBatch, ct, runner.Started, error => error is CoreException core ? GitError.From(core) : error);
        await foreach (var commits in full.ConfigureAwait(false))
        {
            yield return commits;
        }

        ct.ThrowIfCancellationRequested();
        if (page.Count > 0)
        {
            yield return page;
        }
    }

    /// <summary>
    /// The hashes of the commits of <paramref name="commits"/> that no other commit of it lists as a parent, in
    /// <paramref name="commits"/>' order: the tips a history read from them reaches every commit of
    /// <paramref name="commits"/> from. <paramref name="index"/> is <paramref name="commits"/>' index of each hash.
    /// </summary>
    public static IReadOnlyList<string> Tips(IReadOnlyList<Commit> commits, IReadOnlyDictionary<string, int> index)
    {
        // Null only for a cancelled token.
        var history = PackedHistory.Of(commits, index)!;
        return history.Ask("""{"log.tips_of":{}}"""u8, reply =>
            Array.ConvertAll(reply.Array<int>(), position => commits[position].Hash));
    }

    /// <summary>
    /// The tips of a history after <paramref name="delta"/> (the commits new since a read whose tips were
    /// <paramref name="previous"/>, <see cref="NewCommitsAsync"/>) comes on top of it, as <see cref="Tips"/> would give
    /// for the whole history: the delta commits no other delta commit lists as a parent, then the previous tips no
    /// delta commit lists as a parent. (Swift's <c>tips(adding:to:)</c>.)
    /// </summary>
    public static IReadOnlyList<string> TipsAdding(IReadOnlyList<Commit> delta, IReadOnlyList<string> previous)
    {
        var ids = new ArrayBufferWriter<byte>();
        ids.WriteNumber(previous.Count);
        foreach (var tip in previous)
        {
            ids.WriteId(tip);
        }

        ids.WriteCommits(delta, 0, delta.Count);
        // Places in the new commits followed by the previous tips.
        return NativeCore.Call("""{"log.tips_adding":{}}"""u8, ids.WrittenSpan, reply =>
            Array.ConvertAll(
                reply.Array<int>(),
                place => place < delta.Count ? delta[place].Hash : previous[place - delta.Count]));
    }

    /// <summary>
    /// The commits of a reload in <c>--date-order</c>: <paramref name="delta"/> (the commits new since
    /// <paramref name="previous"/>, <see cref="NewCommitsAsync"/> in date order) merged into <paramref name="previous"/>
    /// (a read in date order, <paramref name="index"/> its position of each hash) by committer date, newest first: a new
    /// commit comes first when the next old one is not newer (a tie included) or is a parent of a new commit not listed
    /// yet. O(n). The same commits as a fresh read, and in the same order when committer dates are unique and no commit
    /// is older than a parent; otherwise (clock skew, equal seconds) every commit is still above its parents, but the
    /// order may differ from a fresh read until the next full read. No commit of <paramref name="delta"/> may be in
    /// <paramref name="previous"/> or be an ancestor of one of its commits (the caller checks).
    /// </summary>
    public static IReadOnlyList<Commit> MergedByDate(
        IReadOnlyList<Commit> delta, IReadOnlyList<Commit> previous, IReadOnlyDictionary<string, int> index)
    {
        // For each new commit, where its parents in the old log start and where the last one's end; then the parents.
        var starts = new int[delta.Count + 1];
        var parents = new List<int>(delta.Count);
        for (var i = 0; i < delta.Count; i++)
        {
            foreach (var parent in delta[i].Parents)
            {
                if (index.TryGetValue(parent, out var position) && position >= 0 && position < previous.Count)
                {
                    parents.Add(position);
                }
            }

            starts[i + 1] = parents.Count;
        }

        // u32 new count | u32 old count | i64 time[new count] | i64 time[old count] | u32 start[...] | i32 parent[...]
        // The core only compares the times, so they are ticks: a date that did not come from git can have a fraction.
        var startsAt = checked(8 * (1 + delta.Count + previous.Count));
        var bytes = new byte[checked(startsAt + (4 * (starts.Length + parents.Count)))];
        MemoryMarshal.Write(bytes, delta.Count);
        MemoryMarshal.Write(bytes.AsSpan(4), previous.Count);
        var times = MemoryMarshal.Cast<byte, long>(bytes.AsSpan(8, startsAt - 8));
        for (var i = 0; i < delta.Count; i++)
        {
            times[i] = delta[i].CommitterDate.UtcTicks;
        }

        for (var i = 0; i < previous.Count; i++)
        {
            times[delta.Count + i] = previous[i].CommitterDate.UtcTicks;
        }

        MemoryMarshal.AsBytes(starts.AsSpan()).CopyTo(bytes.AsSpan(startsAt));
        MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(parents)).CopyTo(bytes.AsSpan(startsAt + (4 * starts.Length)));
        // For each new commit, how many old ones come before it.
        var above = NativeCore.Call("""{"log.merge_by_date":{}}"""u8, bytes, reply => reply.Array<int>());

        var merged = new List<Commit>(delta.Count + previous.Count);
        var old = 0;
        for (var i = 0; i < delta.Count; i++)
        {
            for (; old < above[i]; old++)
            {
                merged.Add(previous[old]);
            }

            merged.Add(delta[i]);
        }

        for (; old < previous.Count; old++)
        {
            merged.Add(previous[old]);
        }

        return merged;
    }

    /// <summary>
    /// The commits a history read (<see cref="PagesAsync"/>) would list now that are not in a previous read whose tips
    /// were <paramref name="previousTips"/> (<see cref="Tips"/>), in git's order (children before parents); empty when
    /// none. Null when this cannot be proven to be the whole difference, so the caller reads the whole history again: no
    /// previous tip, a previous tip that is not an ASCII hex hash, a replace ref (<c>git replace</c> can give an old
    /// commit other parents), or a commit of the previous read that the refs and <paramref name="alsoFrom"/> no longer
    /// reach (a branch deleted, a reset, a force-push, a stash dropped, a ref hidden since). <paramref name="env"/>,
    /// <paramref name="alsoFrom"/>, <paramref name="hidden"/> and <paramref name="order"/> are as in
    /// <see cref="PagesAsync"/> (the previous read must have had the same <paramref name="hidden"/> and
    /// <paramref name="order"/>; there is no solo mode here: a soloed log is read whole); anything in
    /// <paramref name="alsoFrom"/> but a hex hash is left out. Throws <see cref="GitError"/>, and
    /// <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled.
    /// <para>
    /// The new commits and the previous ones are exactly the commits a fresh read lists, children before parents (a new
    /// commit is never an ancestor of an old one). In branch order the new commits come on top of the old ones, which
    /// keep their order: not always the order of a fresh read, which after a commit on a branch other than the newest
    /// one lists that branch's whole line first. In date order they are merged by date (<see cref="MergedByDate"/>).
    /// Not valid across a change of the shallow boundary (a deepened clone gives old commits new parents): the caller
    /// reads the whole history of a shallow repo.
    /// </para>
    /// </summary>
    public static async Task<IReadOnlyList<Commit>?> NewCommitsAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, IReadOnlyList<string> previousTips,
        IReadOnlyList<string>? alsoFrom = null, IReadOnlyList<string>? hidden = null, Order order = Order.Branch,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var observer = GitRunner.ProcessObserver;
        var request = CoreMessage.Request("log.new_commits", new
        {
            git = runner.LogRequest(cwd, env, isObserved: observer is not null),
            query = Query(hidden, solo: null, alsoFrom, order),
            tips = previousTips,
        });
        var commits = new List<Commit>();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        void AddBatch(CoreView item)
        {
            if (item.Bytes.IsEmpty)
            {
                if (observer is not null)
                {
                    GitRunner.Report(item, observer);
                }

                return;
            }

            var batch = new PackedCommits(item, names);
            commits.EnsureCapacity(commits.Count + batch.Count);
            for (var i = 0; i < batch.Count; i++)
            {
                commits.Add(batch[i]);
            }
        }

        try
        {
            var reply = await NativeCore.RunAsync(request, ct, AddBatch, runner.Started).ConfigureAwait(false);
            return reply.Decode<NewCommitsReply>().Complete ? commits : null;
        }
        catch (CoreException error)
        {
            throw GitError.From(error);
        }
    }

    private sealed record NewCommitsReply(bool Complete);

    /// <summary>The <c>COMMITS</c> of histq_core.h.</summary>
    internal readonly ref struct PackedCommits
    {
        private const int HeaderSize = 16;
        private const int CommitSize = 64;

        private readonly CoreView _reply;
        private readonly int _hashLength;
        private readonly string[] _names;

        /// <param name="names">The names and emails the read has seen (<see cref="LogParser.Intern"/>), so the commits of
        /// one author share one string in all of its batches.</param>
        public PackedCommits(CoreView reply, Dictionary<string, string> names)
        {
            _reply = reply;
            Count = reply.Read<int>(0);
            _hashLength = reply.Read<int>(8);
            _names = new string[reply.Read<int>(4)];
            var ranges = HeaderSize + (Count * CommitSize);
            for (var i = 0; i < _names.Length; i++)
            {
                _names[i] = LogParser.Intern(Text(reply.Read<PackedRange>(ranges + (i * 8))), names);
            }
        }

        public int Count { get; }

        public Commit this[int index]
        {
            get
            {
                var commit = _reply.Read<PackedCommit>(HeaderSize + (index * CommitSize));
                string[] parents = commit.Parents.Count == 0 ? [] : new string[commit.Parents.Count];
                for (var i = 0; i < parents.Length; i++)
                {
                    parents[i] = _reply.Text(commit.Parents.Start + (i * _hashLength), _hashLength);
                }

                return new Commit(
                    Text(commit.Hash), parents, _names[commit.AuthorName], _names[commit.AuthorEmail],
                    ReadParsing.UnixDate(commit.AuthorTime), ReadParsing.UnixDate(commit.CommitterTime),
                    Text(commit.Subject), Text(commit.Body), _names[commit.CommitterName],
                    _names[commit.CommitterEmail]);
            }
        }

        private string Text(PackedRange range) => _reply.Text(range.Start, range.Count);
    }

    /// <summary>A commit of <c>COMMITS</c>. The names and emails are places in its list of names.</summary>
    private readonly record struct PackedCommit(
        long AuthorTime, long CommitterTime, PackedRange Hash, PackedRange Parents, PackedRange Subject, PackedRange Body,
        int AuthorName, int AuthorEmail, int CommitterName, int CommitterEmail);

    /// <summary>The <c>RANGE</c> of histq_core.h.</summary>
    internal readonly record struct PackedRange(int Start, int Count);
}

/// <summary>
/// Turns NUL-terminated records of <see cref="LogReader.Arguments"/>' format into commits, one record each. Public so
/// a log dump in that format can be parsed without git.
/// </summary>
public static class LogParser
{
    /// <summary>Strings of at most this many UTF-8 bytes are not interned.</summary>
    private const int InternMinBytes = 15;

    /// <summary>The most names <see cref="Intern"/> keeps.</summary>
    private const int InternCapacity = 10_000;

    /// <summary>
    /// The commit of one record (without its NUL), or null when it is no commit. A record needs a hash, parents and
    /// both dates. The body takes everything after the ninth <c>\x1f</c>, so a stray <c>\x1f</c> in a name, email or
    /// subject only misplaces text. <paramref name="names"/> is the stream's cache of names and emails
    /// (<see cref="Intern"/>), so the commits of one author share one string: start each stream with a new
    /// <c>Dictionary&lt;string, string&gt;(StringComparer.Ordinal)</c>.
    /// </summary>
    public static Commit? Parse(ReadOnlySpan<char> record, Dictionary<string, string> names)
    {
        Span<Range> fields = stackalloc Range[10];
        var count = ReadParsing.SplitInto(record, '\u001F', fields);
        if (count < 4 || !IsHash(record[fields[0]])
            || ReadParsing.Seconds(record[fields[2]]) is not { } authorTime
            || ReadParsing.Seconds(record[fields[3]]) is not { } commitTime)
        {
            return null;
        }

        var parentField = record[fields[1]];
        var parentRanges = ReadParsing.Split(parentField, ' ');
        foreach (var range in parentRanges)
        {
            if (!IsHash(parentField[range]))
            {
                return null;
            }
        }

        var parents = new string[parentRanges.Count];
        for (var i = 0; i < parents.Length; i++)
        {
            parents[i] = parentField[parentRanges[i]].ToString();
        }

        var body = Text(record, fields, count, 9);
        // Swift compares Characters here: `\r\n` is one Character that is not `\n`, so it stays.
        var end = body.Length;
        while (end > 0 && body[end - 1] == '\n' && !(end > 1 && body[end - 2] == '\r'))
        {
            end--;
        }

        return new Commit(
            record[fields[0]].ToString(), parents, Intern(Text(record, fields, count, 4), names),
            Intern(Text(record, fields, count, 5), names), ReadParsing.UnixDate(authorTime),
            ReadParsing.UnixDate(commitTime), Text(record, fields, count, 8).ToString(), body[..end].ToString(),
            Intern(Text(record, fields, count, 6), names), Intern(Text(record, fields, count, 7), names));
    }

    /// <summary>
    /// <paramref name="field"/> as the string <paramref name="names"/> already holds for it, so equal names and emails
    /// share one string. Fields of up to 15 UTF-8 bytes are not cached (as on the Mac, where they are stored inline);
    /// <paramref name="names"/> stops growing at 10,000 entries. Compared ordinally (byte for byte).
    /// </summary>
    internal static string Intern(ReadOnlySpan<char> field, Dictionary<string, string> names)
    {
        if (field.Length <= InternMinBytes && Encoding.UTF8.GetByteCount(field) <= InternMinBytes)
        {
            return field.ToString();
        }

        if (names.TryGetAlternateLookup<ReadOnlySpan<char>>(out var lookup))
        {
            if (lookup.TryGetValue(field, out var known))
            {
                return known;
            }
        }
        else if (names.TryGetValue(field.ToString(), out var found))
        {
            return found;
        }

        var value = field.ToString();
        if (names.Count < InternCapacity)
        {
            names[value] = value;
        }

        return value;
    }

    /// <summary>A full SHA-1 (40) or SHA-256 (64) object name in lowercase hex.</summary>
    public static bool IsHash(ReadOnlySpan<char> text)
    {
        if (text.Length != 40 && text.Length != 64)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Field <paramref name="index"/> of the record, empty when it has fewer fields.</summary>
    private static ReadOnlySpan<char> Text(ReadOnlySpan<char> record, Span<Range> fields, int count, int index) =>
        index < count ? record[fields[index]] : [];
}

/// <summary>The Swift-compatible parsing the readers share.</summary>
internal static class ReadParsing
{
    private const NumberStyles SecondsStyle =
        NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;

    private static readonly long MinTicks = (DateTimeOffset.MinValue - DateTimeOffset.UnixEpoch).Ticks;

    private static readonly long MaxTicks = (DateTimeOffset.MaxValue - DateTimeOffset.UnixEpoch).Ticks;

    /// <summary>
    /// Swift's <c>split(separator:maxSplits:omittingEmptySubsequences:)</c>: the ranges of the pieces of
    /// <paramref name="source"/> between <paramref name="separator"/>s. With <paramref name="omitEmpty"/> (Swift's
    /// default) empty pieces are dropped and do not count toward <paramref name="maxSplits"/>; after
    /// <paramref name="maxSplits"/> splits the rest is the last piece, as it is (separators at its start included).
    /// </summary>
    internal static List<Range> Split<T>(
        ReadOnlySpan<T> source, T separator, int maxSplits = int.MaxValue, bool omitEmpty = true)
        where T : IEquatable<T>
    {
        var result = new List<Range>();
        var start = 0;
        if (maxSplits == 0 || source.IsEmpty)
        {
            if (!(omitEmpty && source.IsEmpty))
            {
                result.Add(0..source.Length);
            }

            return result;
        }

        for (var end = 0; end < source.Length; end++)
        {
            if (!source[end].Equals(separator))
            {
                continue;
            }

            var appended = !(omitEmpty && start == end);
            if (appended)
            {
                result.Add(start..end);
            }

            start = end + 1;
            if (appended && result.Count == maxSplits)
            {
                break;
            }
        }

        if (start != source.Length || !omitEmpty)
        {
            result.Add(start..source.Length);
        }

        return result;
    }

    /// <summary>
    /// Swift's <c>split(separator:maxSplits:omittingEmptySubsequences: false)</c> with <c>maxSplits</c> one less than
    /// <paramref name="destination"/>'s length, into <paramref name="destination"/>: returns the number of pieces.
    /// </summary>
    internal static int SplitInto<T>(ReadOnlySpan<T> source, T separator, Span<Range> destination)
        where T : IEquatable<T>
    {
        var count = 0;
        var start = 0;
        for (var end = 0; end < source.Length && count < destination.Length - 1; end++)
        {
            if (source[end].Equals(separator))
            {
                destination[count++] = start..end;
                start = end + 1;
            }
        }

        destination[count++] = start..source.Length;
        return count;
    }

    /// <summary>Swift's <c>Split</c> on a string, the pieces as strings.</summary>
    internal static List<string> SplitText(string source, char separator, int maxSplits = int.MaxValue, bool omitEmpty = true) =>
        Split(source.AsSpan(), separator, maxSplits, omitEmpty).Select(range => source[range]).ToList();

    /// <summary>
    /// A number of seconds as git prints it (Swift's <c>TimeInterval(_:)</c> for decimal input: an optional sign, digits,
    /// a decimal point and an exponent, no spaces); null when it is no finite number.
    /// </summary>
    internal static double? Seconds(ReadOnlySpan<char> text) =>
        double.TryParse(text, SecondsStyle, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : null;

    /// <summary>
    /// The date <paramref name="seconds"/> after 1970, clamped to the dates .NET can hold (years 1 to 9999): a crafted
    /// commit's timestamp must not fail the read.
    /// </summary>
    internal static DateTimeOffset UnixDate(double seconds)
    {
        var ticks = seconds * TimeSpan.TicksPerSecond;
        if (ticks <= MinTicks)
        {
            return DateTimeOffset.MinValue;
        }

        return ticks >= MaxTicks ? DateTimeOffset.MaxValue : DateTimeOffset.UnixEpoch.AddTicks((long)ticks);
    }

    /// <summary>Swift's <c>Int(_:)</c>: an optional sign and decimal digits, nothing else; null otherwise.</summary>
    internal static int? Integer(ReadOnlySpan<char> text) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : null;
}
