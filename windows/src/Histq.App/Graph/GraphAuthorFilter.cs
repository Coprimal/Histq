// The graph's author filter (ported from App/Graph/GraphAuthorFilter.swift at 52c12c9, commit 69b99c9): a commit's
// Filter by This Author and the footer's author picker. While an author is set, the other authors' rows dim and the
// lines, nodes and badges of the branches without a commit of theirs fade, as under a search (GraphDimming). No
// filtering: the lanes stay whole.
using System.Globalization;
using Histq.Core;
using Microsoft.UI.Dispatching;

namespace Histq.App.Graph;

/// <summary>An author of the log's commits: one per <see cref="AvatarRenderer.Identity"/>, whatever names its commits
/// use (GraphAuthor in App/Graph/GraphAuthorFilter.swift at 52c12c9).</summary>
/// <param name="Name">The name the author's commits use most (raw).</param>
/// <param name="Count">The author's commits in the log, to sort the list by; 0 for an author filtered before the list
/// was built.</param>
/// <param name="Title">The picker's row: "Name &lt;email&gt;" (the name alone without an email), safe to show.</param>
internal sealed record GraphAuthor(string Id, string Name, string Email, int Count, string Title)
{
    public static GraphAuthor Of(string id, string name, string email, int count) =>
        new(id, name, email, count, DisplayText.Sanitize(email.Length == 0 ? name : name + " <" + email + ">"));
}

/// <summary>
/// A graph's author filter. Setting an author shows it at once (<see cref="Changed"/>), then marks its commits off the UI
/// thread and cancels the marking before it (<see cref="DimmingChanged"/>); a new snapshot of the same load keeps the
/// current marks (its commits only grow) until its own are in. The author list is built off the UI thread when the
/// picker asks for it, once per snapshot. UI thread.
/// </summary>
internal sealed class GraphAuthorFilter(DispatcherQueue dispatcher)
{
    private static readonly IReadOnlySet<string> NoStashes = System.Collections.Frozen.FrozenSet<string>.Empty;

    private RepoSnapshot? _snapshot;

    /// <summary>The snapshot <see cref="Dimming"/> was (or is being) marked for, and that marking's cancellation.</summary>
    private LogKey? _marked;
    private CancellationTokenSource? _markCancel;

    /// <summary>New for each marking; a result of an older one is dropped.</summary>
    private int _generation;

    /// <summary>The snapshot <see cref="Authors"/> were (or are being) built for, and that build's cancellation.</summary>
    private LogKey? _listed;
    private CancellationTokenSource? _listCancel;
    private bool _released;

    /// <summary>The author, the list or the picker's state changed.</summary>
    public event Action? Changed;

    /// <summary><see cref="Dimming"/> changed.</summary>
    public event Action? DimmingChanged;

    /// <summary>The filtered author; null while every row shows.</summary>
    public GraphAuthor? Author { get; private set; }

    /// <summary>The log's authors, most commits first; null until built, and while being built.</summary>
    public IReadOnlyList<GraphAuthor>? Authors { get; private set; }

    /// <summary>The footer's author picker is open (the footer stays while it is).</summary>
    public bool IsPickerOpen { get; private set; }

    /// <summary>What the graph dims: every commit not by <see cref="Author"/>, every stash, WIP and worktree row (with
    /// no commit by the author, every row); null while nothing dims.</summary>
    public GraphDimming? Dimming { get; private set; }

    /// <summary>Filters by the author of <paramref name="email"/> and <paramref name="name"/> (a commit's): shown at
    /// once, its rows dim once marked.</summary>
    public void Set(string email, string name)
    {
        string id = AvatarRenderer.Identity(email, name);
        if (string.Equals(id, Author?.Id, StringComparison.Ordinal))
            return;
        int count = Authors?.FirstOrDefault(author => string.Equals(author.Id, id, StringComparison.Ordinal))?.Count ?? 0;
        Author = GraphAuthor.Of(id, name, email, count);
        Changed?.Invoke();
        Mark();
    }

    /// <summary>Clears the filter when it is this author's, else filters by it.</summary>
    public void Toggle(string email, string name)
    {
        if (IsFiltered(email, name))
            Clear();
        else
            Set(email, name);
    }

    /// <summary>The graph is filtered by the author of <paramref name="email"/> and <paramref name="name"/>.</summary>
    public bool IsFiltered(string email, string name) =>
        Author is { } author && string.Equals(author.Id, AvatarRenderer.Identity(email, name), StringComparison.Ordinal);

    /// <summary>Shows every row again.</summary>
    public void Clear()
    {
        if (Author is null)
            return;
        Author = null;
        StopMarking();
        Dimming = null;
        DimmingChanged?.Invoke();
        Changed?.Invoke();
    }

    /// <summary>The picker's choice: an author of the list, or null for every author.</summary>
    public void Select(GraphAuthor? picked)
    {
        if (picked is null)
            Clear();
        else
            Set(picked.Email, picked.Name);
    }

    /// <summary>The footer's picker opened (its list is built) or closed.</summary>
    public void SetPickerOpen(bool open)
    {
        if (open == IsPickerOpen)
            return;
        IsPickerOpen = open;
        if (open)
            LoadAuthors();
        Changed?.Invoke();
    }

    /// <summary>A new snapshot is shown: the author list is dropped (built again while the picker is open), and the
    /// author's commits are marked again; a snapshot of the same load keeps the marks it has meanwhile.</summary>
    public void LogDidChange(RepoSnapshot snapshot)
    {
        if (_released)
            return;
        _snapshot = snapshot;
        var key = new LogKey(snapshot);
        if (key != _listed)
        {
            if (_listed is not null)
            {
                StopListing();
                Authors = null;
                Changed?.Invoke();
            }

            if (IsPickerOpen)
                LoadAuthors();
        }

        if (Author is null)
            return;
        // The same load's commits only grow (a later page, a new status): the marks so far still hold for them.
        if (Dimming is { } dimming && dimming.Generation == snapshot.Generation && dimming.RowCount != snapshot.RowCount)
        {
            Dimming = dimming with { RowCount = snapshot.RowCount };
            DimmingChanged?.Invoke();
        }

        if (key != _marked)
            Mark();
    }

    /// <summary>The graph is gone: no build runs or lands any more.</summary>
    public void Release()
    {
        _released = true;
        StopMarking();
        StopListing();
    }

    /// <summary>Builds the log's author list off the UI thread, unless it is built or being built for this
    /// snapshot.</summary>
    private void LoadAuthors()
    {
        if (_released || _snapshot is not { } snapshot)
            return;
        var key = new LogKey(snapshot);
        if (key == _listed)
            return;
        StopListing();
        Authors = null;
        _listed = key;
        var cancel = new CancellationTokenSource();
        CancellationToken ct = cancel.Token;
        _listCancel = cancel;
        IReadOnlyList<Commit> commits = snapshot.Commits;
        _ = Task.Run(() =>
        {
            try
            {
                if (List(commits, ct) is { } list)
                    dispatcher.TryEnqueue(() => AdoptList(list, key));
            }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine($"GraphAuthorFilter: author list failed: {error.Message}");
            }
        }, CancellationToken.None);
    }

    private void AdoptList(List<GraphAuthor> list, LogKey key)
    {
        if (_released || key != _listed || _snapshot is not { } snapshot || new LogKey(snapshot) != key)
            return;
        _listCancel?.Dispose();
        _listCancel = null;
        Authors = list;
        Changed?.Invoke();
    }

    /// <summary>Marks the author's commits in the shown snapshot off the UI thread, cancelling the marking before it.
    /// The current dimming stays until the new one lands.</summary>
    private void Mark()
    {
        StopMarking();
        if (_released || Author is not { } author || _snapshot is not { } snapshot)
            return;
        int generation = _generation;
        var key = new LogKey(snapshot);
        _marked = key;
        var cancel = new CancellationTokenSource();
        CancellationToken ct = cancel.Token;
        _markCancel = cancel;
        IReadOnlyList<Commit> commits = snapshot.Commits;
        string id = author.Id;
        _ = Task.Run(() =>
        {
            try
            {
                if (Matched(commits, id, ct) is { } matched)
                    dispatcher.TryEnqueue(() => AdoptMarks(matched, key, generation));
            }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine($"GraphAuthorFilter: marking failed: {error.Message}");
            }
        }, CancellationToken.None);
    }

    private void AdoptMarks(bool[] matched, LogKey key, int generation)
    {
        if (_released || generation != _generation || Author is null || _snapshot is not { } snapshot
            || new LogKey(snapshot) != key)
        {
            return;
        }

        _markCancel?.Dispose();
        _markCancel = null;
        // No commit by the author: still a bitmap, so every row dims.
        Dimming = new GraphDimming(snapshot.Generation, snapshot.RowCount, matched, NoStashes);
        DimmingChanged?.Invoke();
    }

    /// <summary>Cancels the marking in flight; its result, if it lands, is dropped.</summary>
    private void StopMarking()
    {
        _generation++;
        _markCancel?.Cancel();
        _markCancel?.Dispose();
        _markCancel = null;
        _marked = null;
    }

    private void StopListing()
    {
        _listCancel?.Cancel();
        _listCancel?.Dispose();
        _listCancel = null;
        _listed = null;
    }

    // Building (off the UI thread)

    /// <summary><c>matched[i]</c>: <c>commits[i]</c> is by the author <paramref name="id"/>; null when cancelled.</summary>
    private static bool[]? Matched(IReadOnlyList<Commit> commits, string id, CancellationToken ct)
    {
        var identities = new Dictionary<string, string>(StringComparer.Ordinal);
        var matched = new bool[commits.Count];
        for (int i = 0; i < matched.Length; i++)
        {
            if ((i & 0xFFFF) == 0 && ct.IsCancellationRequested)
                return null;
            matched[i] = string.Equals(IdentityOf(commits[i], identities), id, StringComparison.Ordinal);
        }

        return matched;
    }

    /// <summary>The commits' authors, most commits first, then by name, each with the name its commits use most; null
    /// when cancelled.</summary>
    private static List<GraphAuthor>? List(IReadOnlyList<Commit> commits, CancellationToken ct)
    {
        var identities = new Dictionary<string, string>(StringComparer.Ordinal);
        var tallies = new Dictionary<string, (string Email, int Count, Dictionary<string, int> Names)>(StringComparer.Ordinal);
        for (int i = 0; i < commits.Count; i++)
        {
            if ((i & 0xFFFF) == 0 && ct.IsCancellationRequested)
                return null;
            Commit commit = commits[i];
            string id = IdentityOf(commit, identities);
            if (!tallies.TryGetValue(id, out var tally))
                tally = (commit.AuthorEmail, 0, new Dictionary<string, int>(StringComparer.Ordinal));
            tally.Names[commit.AuthorName] = tally.Names.GetValueOrDefault(commit.AuthorName) + 1;
            tallies[id] = (tally.Email, tally.Count + 1, tally.Names);
        }

        if (ct.IsCancellationRequested)
            return null;
        var list = new List<GraphAuthor>(tallies.Count);
        foreach ((string id, var tally) in tallies)
        {
            // The most used name; of names used as often, the first in ordinal order.
            string name = "";
            int most = 0;
            foreach ((string candidate, int uses) in tally.Names)
            {
                if (uses > most || (uses == most && string.CompareOrdinal(candidate, name) < 0))
                    (name, most) = (candidate, uses);
            }

            list.Add(GraphAuthor.Of(id, name, tally.Email, tally.Count));
        }

        CompareInfo compare = CultureInfo.CurrentCulture.CompareInfo;
        list.Sort((a, b) =>
        {
            if (a.Count != b.Count)
                return b.Count.CompareTo(a.Count);
            // localizedStandardCompare: the current culture, case-insensitive, digits by value.
            int order = compare.Compare(a.Name, b.Name, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
            return order != 0 ? order : string.CompareOrdinal(a.Id, b.Id);
        });
        return list;
    }

    /// <summary><see cref="AvatarRenderer.Identity"/> of the commit's author, made once per email.</summary>
    private static string IdentityOf(Commit commit, Dictionary<string, string> identities)
    {
        string email = commit.AuthorEmail;
        if (string.IsNullOrWhiteSpace(email))
            return AvatarRenderer.Identity(email, commit.AuthorName);
        if (!identities.TryGetValue(email, out string? id))
        {
            id = AvatarRenderer.Identity(email, commit.AuthorName);
            identities[email] = id;
        }

        return id;
    }

    /// <summary>A snapshot as far as its commits go: its load and how many it has (the marks and the list do not depend
    /// on the rows).</summary>
    private readonly record struct LogKey(int Generation, int Count)
    {
        public LogKey(RepoSnapshot snapshot)
            : this(snapshot.Generation, snapshot.Commits.Count)
        {
        }
    }
}
