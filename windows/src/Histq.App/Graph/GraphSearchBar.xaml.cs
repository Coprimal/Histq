using System.Globalization;
using Histq.App.Shell;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Graph;

/// <summary>What a search bar searches (FindBarModel in App/Graph/GraphSearchBar.swift at 368befe): the graph's commits
/// (<see cref="GraphSearch"/>) or the open file's lines (find in file, <c>DiffFind</c>). UI thread.</summary>
internal interface IFindModel
{
    /// <summary>The matches, the current one or the summary changed.</summary>
    event Action? Changed;

    /// <summary>"3 of 12", "No results", or nothing without a query.</summary>
    string Summary { get; }

    bool HasMatches { get; }

    /// <summary>The field's UI Automation name and its placeholder.</summary>
    string FieldName { get; }

    string Placeholder { get; }

    /// <summary>The bar opened (or, while open, was asked to again).</summary>
    void Open();

    /// <summary>The bar closed (its query was cleared first).</summary>
    void Close();

    void SetQuery(string query);

    void Next();

    void Previous();
}

/// <summary>
/// A search bar (GraphSearchBar in App/Graph/GraphSearchBar.swift at 6fa6d40; FindBar at 368befe), hidden until
/// <see cref="Open"/> (Ctrl+F). The graph's floats over the bottom of the graph card and searches its commits
/// (<see cref="GraphSearch"/>); the open file's is a card of its own above the diff's card and searches its lines (find
/// in file). Typing searches; Enter and the down button go to the next match, Shift+Enter and the up button to the
/// previous one, Esc and the close button close the bar, clear the query (and the graph's dimming, or the lines'
/// marks), keep the selection and give the keyboard back to the graph or the lines.
/// </summary>
public sealed partial class GraphSearchBar : UserControl
{
    private readonly Control _focusTarget;
    private readonly IFindModel _search;

    /// <summary>The graph's bar, floating over the bottom of its card.</summary>
    internal GraphSearchBar(GraphView graph)
    {
        _focusTarget = graph.Canvas;
        InitializeComponent();
        Visibility = Visibility.Collapsed;
        _search = new GraphSearch(graph, DispatcherQueue.GetForCurrentThread(), () => IsOpen ? ActualHeight : 0);
        Setup();
    }

    /// <summary>A bar of its own in a column of cards (find in file: the diff's), searching <paramref name="search"/>;
    /// closed, it gives the keyboard to <paramref name="focusTarget"/>.</summary>
    internal GraphSearchBar(IFindModel search, Control focusTarget)
    {
        _focusTarget = focusTarget;
        InitializeComponent();
        Visibility = Visibility.Collapsed;
        _search = search;
        // A card among the diff's cards: no floating margin, the cards' own surface, the cards' gap under it.
        BarCard.Margin = new Thickness(0, 0, 0, 8);
        BarCard.Background = PaletteResources.Brush("SheetCardBrush");
        BarCard.BorderBrush = PaletteResources.Brush("SheetCardBorderBrush");
        Setup();
    }

    /// <summary>The bar shows.</summary>
    internal bool IsOpen => Visibility == Visibility.Visible;

    /// <summary>Ctrl+F: shows the bar (or, while open, focuses it again), its query selected; the graph's search starts
    /// indexing the log so the first keystroke only searches.</summary>
    internal void Open()
    {
        Visibility = Visibility.Visible;
        _search.Open();
        // The bar is laid out on this turn: the field takes the focus on the next one.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsOpen)
                return;
            QueryBox.Focus(FocusState.Programmatic);
            QueryBox.SelectAll();
        });
    }

    /// <summary>Esc: hides the bar, clears the query and the dimming (or the marks), keeps the selection; the graph (or
    /// the lines) gets the focus unless <paramref name="focusBack"/> is false (the file closes with it).</summary>
    internal void Close(bool focusBack = true)
    {
        if (!IsOpen)
            return;
        Visibility = Visibility.Collapsed;
        QueryBox.Text = string.Empty;
        _search.Close();
        if (focusBack)
            _focusTarget.Focus(FocusState.Programmatic);
    }

    /// <summary>The graph (or the diff) is gone: no search result is applied any more.</summary>
    internal void Release() => _search.Close();

    /// <summary>Follows the model and names the field for it.</summary>
    private void Setup()
    {
        _search.Changed += ShowState;
        AutomationProperties.SetName(QueryBox, _search.FieldName);
        QueryBox.PlaceholderText = _search.Placeholder;
    }

    private void OnQueryChanged(object sender, TextChangedEventArgs e) => _search.SetQuery(QueryBox.Text);

    private void OnQueryKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Enter:
                bool shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                if (shift)
                    _search.Previous();
                else
                    _search.Next();
                break;
            case VirtualKey.Escape:
                Close();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OnPreviousClick(object sender, RoutedEventArgs e) => _search.Previous();

    private void OnNextClick(object sender, RoutedEventArgs e) => _search.Next();

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void ShowState()
    {
        SummaryText.Text = _search.Summary;
        bool any = _search.HasMatches;
        PreviousButton.IsEnabled = any;
        NextButton.IsEnabled = any;
    }
}

/// <summary>
/// A repo tab's graph search (GraphSearch in App/Graph/GraphSearchBar.swift at 6fa6d40). Each query change searches the
/// log's commits and stash messages off the UI thread (<see cref="CommitSearch"/>, on an index of the log built once per
/// snapshot) and cancels the search before it; a new snapshot searches again. A typed query goes to its first match at
/// or after the selected row (wrapping to the first); a new snapshot keeps the current match when its row is still
/// there. Going to a match selects its row as a click does and centres it when it is off screen; while a query has
/// matches the other rows' text dims. UI thread, but the searching.
/// </summary>
internal sealed class GraphSearch : IFindModel
{
    private readonly GraphView _graph;
    private readonly DispatcherQueue _dispatcher;
    private readonly Func<double> _bottomInset;

    private string _query = string.Empty;
    private bool _isOpen;

    /// <summary>The snapshot the matches were found in, and the one the index is (being) built for.</summary>
    private SnapshotKey? _searched;
    private SnapshotKey? _indexKey;
    private Task<CommitSearch.Index>? _index;
    private CancellationTokenSource? _indexCancel;
    private CancellationTokenSource? _cancel;

    /// <summary>New for each search; an older one's result is dropped.</summary>
    private int _generation;

    /// <summary>The current match, kept across a new snapshot.</summary>
    private GraphItem? _currentItem;

    /// <summary>The last search failed: there are no matches to show, and the next one builds the index again.</summary>
    private bool _failed;

    /// <summary>The typed query has not gone to a match yet: the next result, also of a new snapshot, goes to its first.</summary>
    private bool _pendingJump;

    /// <param name="bottomInset">What the open bar covers of the graph's bottom: a match under it counts as hidden.</param>
    public GraphSearch(GraphView graph, DispatcherQueue dispatcher, Func<double> bottomInset)
    {
        _graph = graph;
        _dispatcher = dispatcher;
        _bottomInset = bottomInset;
        graph.DataChanged += OnDataChanged;
    }

    /// <summary>The matches, the current one or the summary changed.</summary>
    public event Action? Changed;

    /// <summary>The rows of the matching commits and stashes in the searched snapshot, top first. There can be a million,
    /// so only a match the search goes to becomes an item, with its hash.</summary>
    public List<long> Matches { get; private set; } = [];

    /// <summary><see cref="Matches"/>' index of the current match; null until the search goes to one.</summary>
    public int? Current { get; private set; }

    /// <summary><see cref="Matches"/> belong to the current query.</summary>
    public bool IsFresh { get; private set; } = true;

    public bool HasMatches => Matches.Count > 0;

    public string FieldName => "Find commits";

    public string Placeholder => "Find commit or stash message, or hash";

    /// <summary>"3 of 12", "No results", "Search failed", or nothing without a query; with " · loading" while the log is
    /// still read.</summary>
    public string Summary
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_query))
                return string.Empty;
            string text = _failed ? "Search failed" : Matches.Count == 0
                ? (IsFresh ? "No results" : string.Empty)
                : string.Create(CultureInfo.CurrentCulture, $"{(Current ?? -1) + 1} of {Matches.Count}");
            bool loading = _graph.Data?.Snapshot.IsComplete == false;
            return loading ? (text.Length == 0 ? "loading" : text + " · loading") : text;
        }
    }

    public void Open()
    {
        _isOpen = true;
        if (_graph.Data is { } data)
            _ = Index(data.Snapshot);
    }

    public void Close()
    {
        if (!_isOpen)
            return;
        _isOpen = false;
        SetQuery(string.Empty);
        StopIndex();
    }

    public void SetQuery(string query)
    {
        if (string.Equals(query, _query, StringComparison.Ordinal))
            return;
        _query = query;
        Search(jump: true);
    }

    /// <summary>Enter: the next match, from the last to the first.</summary>
    public void Next()
    {
        // While a new query is searched, the matches are the last query's: its result goes to a match itself.
        if (!IsFresh || Matches.Count == 0)
            return;
        Go(Current is { } current ? (current + 1) % Matches.Count : FirstAtOrAfterSelection());
    }

    /// <summary>Shift+Enter: the previous match, from the first to the last.</summary>
    public void Previous()
    {
        if (!IsFresh || Matches.Count == 0)
            return;
        Go(Current is { } current ? (current - 1 + Matches.Count) % Matches.Count : FirstAtOrAfterSelection());
    }

    private void OnDataChanged(GraphData data)
    {
        if (_isOpen && new SnapshotKey(data.Snapshot) != _searched)
            Search(jump: _pendingJump);
    }

    /// <summary>The index of <paramref name="snapshot"/>'s commits, then its stashes (as commits with the stash's
    /// message): the one being built for this snapshot's rows, else a new build off the UI thread, which cancels the
    /// build for an older snapshot (only the latest is ever searched; a status-only update keeps the rows and the
    /// index). A build that failed is done again.</summary>
    private Task<CommitSearch.Index> Index(RepoSnapshot snapshot)
    {
        var key = new SnapshotKey(snapshot);
        if (key == _indexKey && _index is { IsFaulted: false } built)
            return built;
        StopIndex();
        var cancel = new CancellationTokenSource();
        CancellationToken ct = cancel.Token;
        _indexCancel = cancel;
        _indexKey = key;
        _index = Task.Run(() =>
        {
            Commit[] stashes = [.. snapshot.Stashes.Select(stash =>
                new Commit(stash.Hash, [], "", "", stash.Date, stash.Date, stash.Message, ""))];
            // Cancelled, it gives an empty index: a search on it is for an older snapshot, whose result is dropped.
            return CommitSearch.Index.CreateAsync(snapshot, stashes, ct);
        }, CancellationToken.None);
        return _index;
    }

    /// <summary>Cancels the index build in flight and drops the index: off the UI thread, once it is built, its memory in
    /// the core is freed. A search still running on it ends first, one that starts later throws
    /// (<see cref="Search"/>).</summary>
    private void StopIndex()
    {
        _indexCancel?.Cancel();
        _indexCancel?.Dispose();
        _indexCancel = null;
        _ = _index?.ContinueWith(
            static index =>
            {
                if (index.IsCompletedSuccessfully)
                    index.Result.Dispose();
                else
                    _ = index.Exception; // Seen: the search that waited for a failed build logged it.
            },
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        _index = null;
        _indexKey = null;
    }

    /// <summary>Searches the shown snapshot for the query off the UI thread, cancelling the search before it.
    /// <paramref name="jump"/>: a typed query, which goes to its first match at or after the selection.</summary>
    private void Search(bool jump)
    {
        _generation++;
        _cancel?.Cancel();
        _cancel?.Dispose();
        _cancel = null;
        _failed = false;
        string query = _query;
        bool blank = string.IsNullOrWhiteSpace(query);
        if (jump || blank)
            _pendingJump = !blank;
        if (blank || _graph.Data is not { } data)
        {
            Matches = [];
            Current = null;
            _currentItem = null;
            _searched = null;
            IsFresh = true;
            _graph.SetDimming(null);
            Changed?.Invoke();
            return;
        }

        IsFresh = false;
        int generation = _generation;
        RepoSnapshot snapshot = data.Snapshot;
        var key = new SnapshotKey(snapshot);
        Task<CommitSearch.Index> index = Index(snapshot);
        var cancel = new CancellationTokenSource();
        _cancel = cancel;
        CancellationToken ct = cancel.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                CommitSearch.Index built = await index.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                Found found = Placed(CommitSearch.Matches(built, query, ct), snapshot);
                ct.ThrowIfCancellationRequested();
                _dispatcher.TryEnqueue(() => Adopt(found, key, generation, jump));
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                // A later search or the closed bar took over: its index may be disposed by now.
            }
            catch (Exception error)
            {
                CrashLog.Recovered("GraphSearch", error);
                _dispatcher.TryEnqueue(() => Fail(generation));
            }
        }, CancellationToken.None);
        Changed?.Invoke();
    }

    /// <summary>A search's matches as the graph shows them.</summary>
    private sealed record Found(List<long> Rows, bool[] Matched, HashSet<string> Stashes);

    /// <summary>The rows of the index's matches (the commits, then the stashes), top first; a stash without a row yet (its
    /// base not read yet) is left out.</summary>
    private static Found Placed(int[] found, RepoSnapshot snapshot)
    {
        var rows = new List<long>(found.Length);
        var matched = new bool[snapshot.Commits.Count];
        var stashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (int item in found)
        {
            if (item < matched.Length)
            {
                matched[item] = true;
                rows.Add(snapshot.RowOfCommit(item));
            }
            else if (item - matched.Length < snapshot.Stashes.Count)
            {
                string hash = snapshot.Stashes[item - matched.Length].Hash;
                long row = snapshot.RowOfSynthetic(GraphSyntheticRowKind.Stash, hash);
                if (row < 0)
                    continue;
                stashes.Add(hash);
                rows.Add(row);
            }
        }

        // Commits come in row order; a stash's row is among them.
        if (stashes.Count > 0)
            rows.Sort();
        return new Found(rows, matched, stashes);
    }

    private void Adopt(Found found, SnapshotKey key, int generation, bool jump)
    {
        if (generation != _generation || !_isOpen || _graph.Data is not { } data || new SnapshotKey(data.Snapshot) != key)
            return;
        Matches = found.Rows;
        _searched = key;
        IsFresh = true;
        _graph.SetDimming(found.Rows.Count == 0
            ? null
            : new GraphDimming(key.Generation, key.Rows, found.Matched, found.Stashes));
        if (jump)
        {
            Current = null;
            _currentItem = null;
            if (found.Rows.Count == 0)
            {
                // The whole log has no match: a later snapshot (a refresh) does not move the selection on its own.
                if (data.Snapshot.IsComplete)
                    _pendingJump = false;
            }
            else
            {
                Go(FirstAtOrAfterSelection());
                return;
            }
        }
        else
        {
            int index = _currentItem is { } item ? found.Rows.BinarySearch(_graph.RowOf(item)) : -1;
            Current = index >= 0 ? index : null;
            if (Current is null)
                _currentItem = null;
        }

        Changed?.Invoke();
    }

    /// <summary>A search failed. <see cref="_searched"/> is null then, so the next update of the graph's data searches
    /// again, and so does typing; the pending jump and the current item are kept for it.</summary>
    private void Fail(int generation)
    {
        if (generation != _generation)
            return;
        StopIndex();
        Matches = [];
        Current = null;
        _searched = null;
        IsFresh = true;
        _failed = true;
        _graph.SetDimming(null);
        Changed?.Invoke();
    }

    /// <summary>The first match at or after the selected row (the WIP row is above every match), else the first.</summary>
    private int FirstAtOrAfterSelection()
    {
        long anchor = _graph.SelectedItem is { Kind: GraphItemKind.Commit or GraphItemKind.Stash } selected
            ? Math.Max(0, _graph.RowOf(selected))
            : 0;
        int first = Matches.FindIndex(row => row >= anchor);
        return first >= 0 ? first : 0;
    }

    /// <summary>Selects match <paramref name="position"/> as a click on its row does, centred when off screen.</summary>
    private void Go(int position)
    {
        if (position < 0 || position >= Matches.Count || _graph.Data is not { } data
            || new SnapshotKey(data.Snapshot) != _searched || _graph.ItemAt(Matches[position]) is not { } item)
        {
            return;
        }

        Current = position;
        _currentItem = item;
        _pendingJump = false;
        _graph.Select(item, _bottomInset());
        Changed?.Invoke();
    }

    /// <summary>What tells two snapshots' rows apart: their load, their commits and their rows (a stash whose base is
    /// not in the log gets its row only once the log is complete).</summary>
    private readonly record struct SnapshotKey(int Generation, int Count, long Rows)
    {
        public SnapshotKey(RepoSnapshot snapshot)
            : this(snapshot.Generation, snapshot.Commits.Count, snapshot.RowCount)
        {
        }
    }
}
