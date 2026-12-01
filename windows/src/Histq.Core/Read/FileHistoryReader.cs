// Reads the history of one file (`git log -- <path>`): the commits that changed it, newest first, each with the file's
// path at that commit. With `follow`, git follows the file across renames (`--follow`), so older commits carry the old
// path. Whole (`ReadAsync`) or streamed in pages (`PagesAsync`), so the first rows of a long history show before git
// has finished. Ported from FileHistoryReader.swift at 52c12c9.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace Histq.Core;

/// <summary>One commit of a file's history. Text fields come from the repo and are untrusted.</summary>
/// <param name="Path">The file's path at this commit (root-relative).</param>
/// <param name="OldPath">The path before this commit renamed or copied the file; null otherwise.</param>
/// <param name="Status">git's status letter for the file in this commit (<c>A</c>, <c>M</c>, <c>D</c>, <c>R</c>,
/// <c>C</c>, <c>T</c>); null when git listed none (a merge).</param>
public sealed record FileHistoryEntry(Commit Commit, string Path, string? OldPath, char? Status)
{
    public string Id => Commit.Hash;
}

public static class FileHistoryReader
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// <c>-z</c> ends every commit's format with NUL and NUL-separates the name-status fields too, so a record is
    /// <c>\x1e&lt;fields&gt;\0</c> followed by <c>\n&lt;status&gt;\0&lt;path&gt;\0</c> (two paths for a rename or copy)
    /// per file. The fields are <see cref="LogReader"/>'s without the body (no reader of the history shows it), parsed
    /// by <see cref="LogParser"/>. <c>--literal-pathspecs</c> keeps <c>*</c> in a path literal (and git's Bloom filters
    /// usable); <c>--follow</c> only when asked, since it turns them off, and <c>--no-follow</c> otherwise, so a user's
    /// <c>log.follow=true</c> does not turn it on.
    /// </summary>
    public static IReadOnlyList<string> Arguments(string path, string? revision, bool follow) =>
    [
        "--literal-pathspecs", "log", "-z", "--no-ext-diff", "--no-textconv",
        "--format=%x1e%H%x1f%P%x1f%at%x1f%ct%x1f%an%x1f%ae%x1f%cn%x1f%ce%x1f%s", "--name-status",
        follow ? "--follow" : "--no-follow", "--end-of-options", revision ?? "HEAD", "--", path,
    ];

    /// <summary>
    /// The commits of <paramref name="revision"/> (HEAD when null) that changed <paramref name="path"/>
    /// (root-relative), newest first. <paramref name="env"/> must be the read environment built by
    /// <see cref="GitInvocation.ReadEnvironmentAsync"/> for this <paramref name="cwd"/>. Throws <see cref="GitError"/>,
    /// and <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled (git is killed).
    /// </summary>
    public static async Task<IReadOnlyList<FileHistoryEntry>> ReadAsync(
        string path, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, string? revision = null,
        bool follow = false, CancellationToken ct = default) =>
        Parse((await runner.RunAsync(Arguments(path, revision, follow), cwd, env, ct: ct).ConfigureAwait(false)).Stdout,
            path);

    /// <summary>
    /// <see cref="ReadAsync"/>'s entries as git writes them, in pages: the first once <paramref name="firstPage"/>
    /// entries are parsed or <paramref name="interval"/> (100 ms when null) has passed since the start with at least
    /// one, then the entries parsed since the last page once <paramref name="interval"/> has passed since it (checked as
    /// each entry completes), the rest at the end. An empty history yields no page; each page is a new list. git starts
    /// on the first <c>MoveNextAsync</c>. The enumeration throws <see cref="GitError"/> when git fails. Ending the
    /// enumeration early stops git; cancelling <paramref name="ct"/> stops it too and throws
    /// <see cref="OperationCanceledException"/> (the last, partial page is never yielded then).
    /// </summary>
    public static async IAsyncEnumerable<IReadOnlyList<FileHistoryEntry>> PagesAsync(
        string path, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, string? revision = null,
        bool follow = false, int firstPage = 200, TimeSpan? interval = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var every = interval ?? DefaultInterval;
        var parser = new FileHistoryParser(path);
        var page = new List<FileHistoryEntry>();
        var published = false;
        var last = Stopwatch.GetTimestamp();
        var lines = runner.StreamAsync(Arguments(path, revision, follow), cwd, env, delimiter: 0, ct: ct);
        await foreach (var line in lines.ConfigureAwait(false))
        {
            if (line.Source != GitRunner.LineSource.Stdout || parser.Feed(line.Text) is not { } entry)
            {
                continue;
            }

            page.Add(entry);
            if ((!published && page.Count >= firstPage) || Stopwatch.GetElapsedTime(last) >= every)
            {
                yield return page;
                page = [];
                published = true;
                last = Stopwatch.GetTimestamp();
            }
        }

        ct.ThrowIfCancellationRequested();
        if (parser.Finish() is { } final)
        {
            page.Add(final);
        }

        if (page.Count > 0)
        {
            yield return page;
        }
    }

    /// <summary>The entries of a whole <c>git log</c> output (<see cref="FileHistoryParser"/> over its NUL-separated
    /// tokens).</summary>
    internal static IReadOnlyList<FileHistoryEntry> Parse(byte[] output, string path)
    {
        var parser = new FileHistoryParser(path);
        var entries = new List<FileHistoryEntry>();
        ReadOnlySpan<byte> rest = output;
        while (true)
        {
            var end = rest.IndexOf((byte)0);
            if (parser.Feed(Encoding.UTF8.GetString(end < 0 ? rest : rest[..end])) is { } entry)
            {
                entries.Add(entry);
            }

            if (end < 0)
            {
                break;
            }

            rest = rest[(end + 1)..];
        }

        if (parser.Finish() is { } last)
        {
            entries.Add(last);
        }

        return entries;
    }
}

/// <summary>
/// Reads <see cref="FileHistoryReader"/>'s output one NUL-separated token at a time: a token starting with
/// <c>\x1e</c> opens a commit, any other token is a status followed by one path (two for <c>R</c>/<c>C</c>). A commit's
/// entry is complete at the next commit's token (or <see cref="Finish"/>), since a directory path lists several files.
/// A commit without a status (a merge) keeps the path tracked so far: <c>path</c>, then the old path once a newer
/// commit renamed the file.
/// </summary>
internal sealed class FileHistoryParser(string path)
{
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);

    /// <summary>A status read whose paths are still coming: those read.</summary>
    private readonly List<string> _paths = [];

    /// <summary>The file's path at the next older commit.</summary>
    private string _tracked = path;

    // The open commit and what its files gave so far.
    private Commit? _commit;
    private char? _status;
    private string _current = path;
    private string? _oldPath;

    /// <summary>The open commit's file list goes on (an empty token or a failed commit ends it).</summary>
    private bool _inFiles;

    /// <summary>A status read whose paths are still coming.</summary>
    private char? _letter;

    /// <summary>Feeds one token; the previous commit's entry when this token opens the next commit.</summary>
    public FileHistoryEntry? Feed(string token)
    {
        if (_letter is char letter)
        {
            _paths.Add(token);
            if (_paths.Count == (IsPair(letter) ? 2 : 1))
            {
                EndFile();
            }

            return null;
        }

        if (token.Length > 0 && token[0] == '\u001E')
        {
            var done = Flush();
            _commit = LogParser.Parse(token.AsSpan(1), _names);
            _inFiles = _commit is not null;
            _status = null;
            _current = _tracked;
            _oldPath = null;
            return done;
        }

        var first = token.AsSpan().TrimStart('\n');
        if (!_inFiles || first.IsEmpty)
        {
            _inFiles = false;
            return null;
        }

        _letter = first[0];
        _paths.Clear();
        return null;
    }

    /// <summary>The last commit's entry, once the output ended.</summary>
    public FileHistoryEntry? Finish()
    {
        if (_letter is not null)
        {
            EndFile();
        }

        return Flush();
    }

    private static bool IsPair(char letter) => letter is 'R' or 'C';

    /// <summary>The first file of a commit gives its status and paths.</summary>
    private void EndFile()
    {
        if (_letter is not char letter)
        {
            return;
        }

        _letter = null;
        if (_status is not null || _paths.Count == 0)
        {
            return;
        }

        _status = letter;
        _current = _paths[^1];
        _oldPath = IsPair(letter) && _paths.Count == 2 ? _paths[0] : null;
    }

    private FileHistoryEntry? Flush()
    {
        if (_commit is not { } commit)
        {
            return null;
        }

        _commit = null;
        _tracked = _oldPath ?? _current;
        return new FileHistoryEntry(commit, _current, _oldPath, _status);
    }
}
