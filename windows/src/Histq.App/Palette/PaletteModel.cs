// The command palette's rows and their ranking (ported from CommandPaletteModel.swift at d4ecc67, with c6b60ad): the
// rows copied when it opens, the query, and the rows ranked for it off the UI thread (Core FuzzyRank), one rank task per
// keystroke, the older one cancelled. Also the file search modal's list (FileSearchModal.swift at d4ecc67).
//
// Windows:
// - The rows come in two steps (PaletteCommands): the first Limit rows, built in the opening's call so they show in its
//   first frame (c6b60ad), and the whole snapshot, built on a worker from the same captured state (the first rows are
//   its prefix, so a row keeps its id). A query typed before the whole snapshot is in waits for it; the shown rows stay
//   until the new rank lands.
// - Each row's search texts are lowercased once, with the snapshot, not per keystroke.
using Histq.App.Shell;
using Histq.Core;
using Microsoft.UI.Dispatching;

namespace Histq.App.Palette;

/// <summary>The palette's groups, in the snapshot's order (the order of an empty query and of equal scores).</summary>
internal enum PaletteSection
{
    Repository,
    Checkout,
    Tabs,
    App,
    Settings,
    Operations,

    /// <summary>The file search modal's rows (<see cref="FileSearchModal"/>), not the palette's.</summary>
    Files,
}

/// <summary>
/// One row: what the list shows and searches, and its action (run on the UI thread). <paramref name="Id"/> is its index
/// in the snapshot; <paramref name="Detail"/> what it acts on or where it comes from ("Local branch", "Settings ›
/// General"), shown after the title and searched too; <paramref name="Glyph"/> a Segoe Fluent Icons glyph. Texts are
/// raw: the view sanitizes what it draws. A disabled row shows dimmed and never runs.
/// </summary>
internal sealed record PaletteItem(
    int Id, string Title, string Detail, PaletteSection Section, string Glyph, bool IsEnabled, Action Run)
{
    /// <summary>The section's heading, as the Mac names it.</summary>
    internal static string Heading(PaletteSection section) => section switch
    {
        PaletteSection.App => "Histq",
        _ => section.ToString(),
    };
}

/// <summary>A whole snapshot: its rows and each row's lowercased search texts (title first, the ranking's
/// tie-break).</summary>
internal sealed record PaletteSnapshot(IReadOnlyList<PaletteItem> Items, IReadOnlyList<IReadOnlyList<string>> Keys)
{
    internal static PaletteSnapshot Of(IReadOnlyList<PaletteItem> items) =>
        new(items, [.. items.Select(item => (IReadOnlyList<string>)[item.Title.ToLowerInvariant(), item.Detail.ToLowerInvariant()])]);
}

/// <summary>
/// The rows of one opening and the query's ranked rows (<see cref="Ranked"/>, at most <see cref="Limit"/>, best first).
/// <see cref="Changed"/> is raised on the UI thread when <see cref="Ranked"/> or its freshness changes. UI thread, but
/// for the rank, which runs on a worker.
/// </summary>
internal sealed class PaletteModel
{
    /// <summary>The most rows a query shows.</summary>
    internal const int Limit = 50;

    private readonly DispatcherQueue _dispatcher;
    private readonly IReadOnlyList<PaletteItem> _head;
    private readonly Task<PaletteSnapshot> _full;
    private PaletteSnapshot? _snapshot;
    private CancellationTokenSource? _rank;
    private string _query;

    /// <summary>Bumped on each query; <see cref="Ranked"/> belongs to the query of <see cref="_rankedGeneration"/>.</summary>
    private int _generation;
    private int _rankedGeneration = -1;

    /// <param name="head">The snapshot's first rows, at most <see cref="Limit"/> (shown for an empty query until the
    /// whole snapshot is in).</param>
    /// <param name="full">The whole snapshot, built on a worker; <paramref name="head"/> is its prefix.</param>
    /// <param name="query">The query typed so far.</param>
    internal PaletteModel(IReadOnlyList<PaletteItem> head, Task<PaletteSnapshot> full, string query = "")
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _head = head;
        _full = full;
        _query = query;
        if (full.IsCompletedSuccessfully)
            _snapshot = full.Result;
        else
            _ = AdoptSnapshotAsync(full);
        Schedule();
    }

    /// <summary><see cref="Ranked"/> or <see cref="IsRankFresh"/> changed. UI thread.</summary>
    internal event Action? Changed;

    /// <summary>The rows that match the query, best first, at most <see cref="Limit"/>. They stay until the next
    /// query's rank lands.</summary>
    internal IReadOnlyList<PaletteItem> Ranked { get; private set; } = [];

    /// <summary><see cref="Ranked"/> belongs to the current query.</summary>
    internal bool IsRankFresh => _rankedGeneration == _generation;

    /// <summary>The current query's rows are in, and there are none.</summary>
    internal bool ShowsNoMatches => IsRankFresh && Ranked.Count == 0;

    /// <summary>The whole snapshot's row count; null until it is built.</summary>
    internal int? Count => _snapshot?.Items.Count;

    internal string Query
    {
        get => _query;
        set
        {
            if (string.Equals(value, _query, StringComparison.Ordinal))
                return;
            _query = value;
            Schedule();
        }
    }

    /// <summary>The row's action, when Enter or a click may run it: an enabled row of the current query's results (never
    /// one left over from an older query).</summary>
    internal Action? ActionFor(PaletteItem item) =>
        item.IsEnabled && IsRankFresh && Ranked.Contains(item) ? item.Run : null;

    /// <summary>Stops the rank in flight (the palette closed).</summary>
    internal void Cancel()
    {
        _rank?.Cancel();
        _rank = null;
    }

    /// <summary>An empty query takes the first rows in this call (so they show in the opening's first frame); a query
    /// ranks off the UI thread, cancelling the older rank. The shown rows stay; the new generation marks them stale for
    /// Enter.</summary>
    private void Schedule()
    {
        int generation = ++_generation;
        _rank?.Cancel();
        _rank = null;
        if (FuzzyRank.Keywords(_query).Count == 0 && (_snapshot is not null || _head.Count > 0 || _full.IsCompleted))
        {
            Adopt(_snapshot is { } snapshot ? [.. snapshot.Items.Take(Limit)] : _head, generation);
            return;
        }

        var cancel = new CancellationTokenSource();
        _rank = cancel;
        CancellationToken ct = cancel.Token;
        string query = _query;
        Task<PaletteSnapshot> full = _full;
        _ = Task.Run(async () =>
        {
            try
            {
                PaletteSnapshot snapshot = await full.ConfigureAwait(false);
                IReadOnlyList<int> indices = FuzzyRank.Rank(snapshot.Keys, query, Limit, ct);
                if (ct.IsCancellationRequested)
                    return;
                List<PaletteItem> ranked = [.. indices.Select(index => snapshot.Items[index])];
                _dispatcher.TryEnqueue(() => Adopt(ranked, generation));
            }
            catch (Exception error)
            {
                // A snapshot that failed to build: no rows, said once the rank is current.
                CrashLog.Recovered("Palette rank (no rows)", error);
                _dispatcher.TryEnqueue(() => Adopt([], generation));
            }
        }, CancellationToken.None);
    }

    private async Task AdoptSnapshotAsync(Task<PaletteSnapshot> full)
    {
        try
        {
            // Resumes on the UI thread.
            _snapshot = await full;
        }
        catch (Exception)
        {
            // Told by the rank of a query (above); an empty query keeps the first rows.
        }
    }

    /// <summary>Takes <paramref name="ranked"/> when it is the current query's (a cancelled or older rank is dropped,
    /// so it never flashes "No matching"). UI thread.</summary>
    private void Adopt(IReadOnlyList<PaletteItem> ranked, int generation)
    {
        if (generation != _generation)
            return;
        Ranked = ranked;
        _rankedGeneration = generation;
        Changed?.Invoke();
    }
}
