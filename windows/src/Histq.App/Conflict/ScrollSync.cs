// Keeps the conflict editor's three panes (A, B and Output) on the same part of the file: scrolling one scrolls the
// other two to the line the merge's line map gives (the same offset inside the same region). Ported from
// ScrollSync.swift at d4011a0 (10-80), where every pane has fixed 18 pt lines so a clip view's offset is a line; here
// each view speaks lines itself (IConflictScrollView), so A, B and Output (all Win2D, fixed rows) are linked by line,
// never by pixels.
using Histq.Core;

namespace Histq.App.Conflict;

/// <summary>
/// What <see cref="ScrollSync"/> needs of a pane: where its top is and how to move it, in lines. A line is a 0-based
/// line of the pane's text (A's, B's or Output's lines, as <see cref="ThreeWayMerge"/> counts them); the fraction is how
/// far that line's top is scrolled off (2.5: line 2 half scrolled off the top). UI thread.
/// </summary>
internal interface IConflictScrollView
{
    /// <summary>The line at the top, with its fraction.</summary>
    double TopLine { get; }

    /// <summary>
    /// Moves <paramref name="line"/> (with its fraction) to the top, clamped to what the view can show (the end of its
    /// text), without animation; the sideways offset stays. Returns the top line the view settles on. A view should
    /// not raise <see cref="TopLineChanged"/> for this move; one that cannot tell (a ScrollViewer reports later) may,
    /// and <see cref="ScrollSync"/> drops a report of the line it returned.
    /// </summary>
    double ScrollToLine(double line);

    /// <summary>The top line changed (the user scrolled; a resize clamped it). Not raised for a sideways scroll.</summary>
    event Action<IConflictScrollView>? TopLineChanged;
}

/// <summary>
/// The scroll link between the conflict panes. Each pane registers as A, B or Output; the editor hands it the current
/// merge (Output's regions move as ticks and edits change it), and a scroll of one pane moves the others to the mapped
/// line (<see cref="ThreeWayMerge.MapLine"/>) with the same fraction. A guard keeps the moves it makes from echoing
/// back: a view that reports synchronously is ignored while the sync runs, and a view that reports later is ignored
/// while it reports the line the last move settled it on (until it reports another line: the user scrolled). UI
/// thread.
/// </summary>
internal sealed class ScrollSync
{
    /// <summary>Lines kept above a conflict a jump shows (ScrollSync.jump at d4011a0).</summary>
    internal const int JumpContext = 3;

    /// <summary>A report this close (in lines) to the line a move settled a view on is that move's echo: over a device
    /// pixel at any scale, under a wheel step (three lines).</summary>
    private const double EchoTolerance = 0.25;

    private readonly Dictionary<ThreeWayMerge.Pane, Entry> _panes = [];

    /// <summary>True while this object scrolls the other panes, so their own reports are not synced back.</summary>
    private bool _syncing;

    /// <summary>The merge whose line map links the panes; null until it loads (scrolls then stay unlinked).</summary>
    internal ThreeWayMerge? Merge { get; set; }

    /// <summary>Starts following <paramref name="view"/> as <paramref name="pane"/>. Registering a pane again replaces
    /// the old view.</summary>
    internal void Register(IConflictScrollView view, ThreeWayMerge.Pane pane)
    {
        ArgumentNullException.ThrowIfNull(view);
        Unregister(pane);
        _panes[pane] = new Entry(view);
        view.TopLineChanged += OnTopLineChanged;
    }

    /// <summary>Stops following <paramref name="pane"/>'s view (none registered: nothing).</summary>
    internal void Unregister(ThreeWayMerge.Pane pane)
    {
        if (_panes.Remove(pane, out Entry? old))
            old.View.TopLineChanged -= OnTopLineChanged;
    }

    /// <summary>Stops following every view (the editor closed).</summary>
    internal void Clear()
    {
        foreach (Entry entry in _panes.Values)
            entry.View.TopLineChanged -= OnTopLineChanged;
        _panes.Clear();
        Merge = null;
    }

    /// <summary>The previous and next conflict buttons: every pane shows conflict <paramref name="conflict"/> (0-based,
    /// into <see cref="ThreeWayMerge.ConflictRegions"/>) <see cref="JumpContext"/> lines below its top. Out of range:
    /// nothing.</summary>
    internal void JumpToConflict(int conflict)
    {
        if (Merge is not { } merge || conflict < 0 || conflict >= merge.ConflictRegions.Count)
            return;
        _syncing = true;
        try
        {
            foreach ((ThreeWayMerge.Pane pane, Entry entry) in _panes)
                Move(entry, Math.Max(0, merge.ConflictStart(conflict, pane) - JumpContext));
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>A pane scrolled: the others go to its top line mapped into theirs, with the same fraction (an echo of a
    /// move made here is dropped).</summary>
    private void OnTopLineChanged(IConflictScrollView view)
    {
        if (_syncing || Merge is not { } merge)
            return;
        ThreeWayMerge.Pane? source = null;
        foreach ((ThreeWayMerge.Pane pane, Entry entry) in _panes)
        {
            if (ReferenceEquals(entry.View, view))
            {
                source = pane;
                break;
            }
        }

        if (source is not { } from)
            return;
        Entry origin = _panes[from];
        double position = view.TopLine;
        if (!double.IsFinite(position) || Math.Abs(position - origin.Expected) < EchoTolerance)
            return;
        origin.Expected = double.NaN;

        position = Math.Max(0, position);
        int line = (int)Math.Floor(position);
        double fraction = position - line;
        _syncing = true;
        try
        {
            foreach ((ThreeWayMerge.Pane pane, Entry entry) in _panes)
            {
                if (pane != from)
                    Move(entry, merge.MapLine(line, from, pane) + fraction);
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>Moves <paramref name="entry"/>'s view to <paramref name="line"/>; the line it settles on is what its
    /// late reports (if any) give, which are echoes.</summary>
    private static void Move(Entry entry, double line) => entry.Expected = entry.View.ScrollToLine(line);

    /// <summary>A registered view and the top line the last move settled it on (NaN: the user has scrolled it
    /// since).</summary>
    private sealed class Entry(IConflictScrollView view)
    {
        public IConflictScrollView View { get; } = view;

        public double Expected { get; set; } = double.NaN;
    }
}
