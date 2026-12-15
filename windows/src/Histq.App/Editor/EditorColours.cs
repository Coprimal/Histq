using System.Diagnostics;
using Histq.App.Diff;
using Histq.App.Shell;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Windows.UI;

namespace Histq.App.Editor;

/// <summary>
/// The editor's syntax colours (EditorColours and EditorTextController's scheduleColours/applyChanged/applyAll in
/// FileEditorView.swift at 52c12c9), as RichEditBox character formats. The text is scanned off the UI thread: whole on
/// load, after an edit with <see cref="SyntaxLineScan.Rescan"/> from the edited line to the first line after it that
/// ends in the state the last scan had there. Only the lines on screen and <see cref="Margin"/> lines around them are
/// coloured (the visible ones first), each from the scanner's state at its start, in slices of at most 8 ms per UI turn;
/// a line keeps its colours until an edit or a rescan touches it (formats move with the text), so a key recolours its
/// own line only. Colouring is formatting, never an edit: the view ignores the format changes it raises. UI thread, but
/// the scanning.
/// </summary>
internal sealed class EditorColours
{
    /// <summary>Lines coloured above and below the ones on screen.</summary>
    private const int Margin = 100;

    /// <summary>The UI thread's time per colour slice (Mac colourSlice).</summary>
    private static readonly long SliceTicks = Stopwatch.Frequency * 8 / 1000;

    private readonly RichEditTextDocument _document;
    private readonly DispatcherQueue _dispatcher;
    private readonly Language? _language;

    /// <summary>The document's offsets on screen, start and end (the view's last ruler pass).</summary>
    private readonly Func<(int Start, int End)> _visible;

    private readonly Color[] _tokens = DiffPalette.Current.Tokens;

    /// <summary>The text as the view last read it (LF breaks; offsets are the document's).</summary>
    private string _text = string.Empty;

    /// <summary>The lines of the text last scanned (null: none yet) and what changed in it since (null: nothing).</summary>
    private SyntaxLines? _lines;
    private SyntaxChange? _change;

    /// <summary>Per line of <see cref="_text"/>: its colours are right.</summary>
    private List<bool> _coloured = [false];

    /// <summary>Bumped by every scan and pause: an older scan's result is dropped.</summary>
    private int _generation;

    /// <summary>A key came since the last load or edit: the document may not be <see cref="_text"/> (no colour pass
    /// until the view reads it again).</summary>
    private bool _stale;

    private CancellationTokenSource? _cancel;
    private bool _passQueued;

    /// <summary>The next pass that colours the visible lines raises <see cref="Applied"/> (a scan's).</summary>
    private bool _notify;

    private bool _released;

    internal EditorColours(RichEditTextDocument document, string path, Func<(int Start, int End)> visible)
    {
        _document = document;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _language = LanguageTable.LanguageForPath(path);
        _visible = visible;
    }

    /// <summary>The visible lines got their colours after a load or an edit (also when there was nothing to colour,
    /// and for plain text right away): the QA probe's keyToColours end.</summary>
    internal event Action? Applied;

    /// <summary>A new text (load, Reload): every line is uncoloured and the text is scanned whole.</summary>
    internal void Load(string text)
    {
        _stale = false;
        _text = text;
        _lines = null;
        _change = null;
        _coloured = new List<bool>(new bool[text.AsSpan().Count('\n') + 1]);
        Scan();
    }

    /// <summary>
    /// The text changed from <paramref name="old"/> to <paramref name="text"/>: <paramref name="removed"/> units at
    /// <paramref name="at"/> were replaced by <paramref name="inserted"/> units. The edited lines lose their colours
    /// and the text is rescanned from the first of them.
    /// </summary>
    internal void Edited(string old, string text, int at, int removed, int inserted)
    {
        _stale = false;
        _text = text;
        _change = SyntaxChange.Adding(_change, at, removed, inserted, old.Length);
        int line = old.AsSpan(0, at).Count('\n');
        int removedBreaks = old.AsSpan(at, removed).Count('\n');
        int insertedBreaks = text.AsSpan(at, inserted).Count('\n');
        _coloured[line] = false;
        _coloured.RemoveRange(line + 1, removedBreaks);
        _coloured.InsertRange(line + 1, new bool[insertedBreaks]);
        Scan();
    }

    /// <summary>A key or a composition is under way: the scan and the colour pass in flight stop (their text is
    /// old).</summary>
    internal void Pause()
    {
        _stale = true;
        CancelScan();
    }

    /// <summary>The text did not change after a <see cref="Pause"/>: what was stopped runs again.</summary>
    internal void Resume()
    {
        _stale = false;
        if (_lines is null || _change is not null)
        {
            Scan();
            return;
        }

        _notify = true;
        QueuePass();
    }

    /// <summary>The view scrolled or resized: lines that came on screen uncoloured get their colours.</summary>
    internal void Scrolled() => QueuePass();

    internal void Release()
    {
        _released = true;
        CancelScan();
    }

    private void CancelScan()
    {
        _generation++;
        _cancel?.Cancel();
        _cancel = null;
    }

    private void Scan()
    {
        CancelScan();
        if (_language is not { } language)
        {
            Applied?.Invoke();
            return;
        }

        int generation = _generation;
        var cancel = new CancellationTokenSource();
        _cancel = cancel;
        CancellationToken ct = cancel.Token;
        string text = _text;
        SyntaxLines? lines = _lines;
        SyntaxChange change = _change ?? new SyntaxChange(text.Length, 0);
        _ = Task.Run(() =>
        {
            try
            {
                SyntaxRescan? scan = lines is null
                    ? SyntaxLineScan.Scan(text, language, ct)
                    : SyntaxLineScan.Rescan(text, language, change, lines, ct: ct);
                if (scan is not null && !ct.IsCancellationRequested)
                    _dispatcher.TryEnqueue(() => Scanned(scan, generation));
            }
            catch (Exception error)
            {
                CrashLog.Recovered("Editor colours (not scanned)", error);
            }
        }, CancellationToken.None);
    }

    /// <summary>A scan of the current text: its lines are the text's from now on; the lines it scanned lose their
    /// colours (their runs may have changed) and the visible ones are coloured again.</summary>
    private void Scanned(SyntaxRescan scan, int generation)
    {
        if (_released || generation != _generation || scan.Lines.Length != _text.Length)
            return;
        _lines = scan.Lines;
        _change = null;
        int from = LineAt(scan.Lines.Starts, scan.From);
        int to = scan.ReachesEnd ? _coloured.Count : LineAt(scan.Lines.Starts, scan.To);
        for (int line = from; line < to && line < _coloured.Count; line++)
            _coloured[line] = false;
        _notify = true;
        QueuePass();
    }

    private void QueuePass()
    {
        if (_passQueued || _released)
            return;
        _passQueued = true;
        _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, Pass);
    }

    /// <summary>
    /// One slice: the uncoloured lines on screen, then the margin below and above, until the slice's time is up (the
    /// rest in the next turn). Nothing while a scan is pending (the lines are not the text's yet).
    /// </summary>
    private void Pass()
    {
        _passQueued = false;
        if (_released || _stale || _lines is not { } lines || _change is not null
            || lines.Length != _text.Length || lines.Starts.Count != _coloured.Count)
            return;
        (int start, int end) = _visible();
        IReadOnlyList<int> starts = lines.Starts;
        int first = LineAt(starts, Math.Clamp(start, 0, _text.Length));
        int last = Math.Max(first, LineAt(starts, Math.Clamp(end, 0, _text.Length)));
        long deadline = Stopwatch.GetTimestamp() + SliceTicks;
        ITextRange? range = null;
        bool done = Colour(lines, first, last, deadline, ref range);
        bool visibleDone = done;
        if (done)
            done = Colour(lines, last + 1, Math.Min(last + Margin, starts.Count - 1), deadline, ref range)
                && Colour(lines, Math.Max(0, first - Margin), first - 1, deadline, ref range);
        if (range is not null)
            _document.ApplyDisplayUpdates();
        if (visibleDone && _notify)
        {
            _notify = false;
            Applied?.Invoke();
        }

        if (!done)
            QueuePass();
    }

    /// <summary>Colours the uncoloured lines <paramref name="from"/>..<paramref name="to"/>; false when the slice's
    /// time ran out first. The first line coloured starts the batch of display updates.</summary>
    private bool Colour(SyntaxLines lines, int from, int to, long deadline, ref ITextRange? range)
    {
        IReadOnlyList<int> starts = lines.Starts;
        for (int line = from; line <= to; line++)
        {
            if (_coloured[line])
                continue;
            if (Stopwatch.GetTimestamp() > deadline)
                return false;
            if (range is null)
            {
                _document.BatchDisplayUpdates();
                range = _document.GetRange(0, 0);
            }

            int start = starts[line];
            int end = line + 1 < starts.Count ? starts[line + 1] - 1 : lines.Length;
            if (end > start)
            {
                ScanState state = line == 0 ? new ScanState() : lines.States[line - 1];
                IReadOnlyList<SyntaxToken> tokens =
                    SyntaxScanner.Scan(_text.Substring(start, end - start), ref state, _language);
                Set(range, start, end, TokenKind.Plain);
                foreach (SyntaxToken token in tokens)
                {
                    if (token.Kind != TokenKind.Plain)
                        Set(range, start + token.Start, start + token.Start + token.Length, token.Kind);
                }
            }

            _coloured[line] = true;
        }

        return true;
    }

    private void Set(ITextRange range, int start, int end, TokenKind kind)
    {
        range.SetRange(start, end);
        range.CharacterFormat.ForegroundColor = _tokens[(int)kind];
    }

    /// <summary>The index of the line holding <paramref name="offset"/> in <paramref name="starts"/> (sorted line
    /// starts, the first 0).</summary>
    private static int LineAt(IReadOnlyList<int> starts, int offset)
    {
        int low = 0, high = starts.Count;
        while (high - low > 1)
        {
            int middle = (low + high) / 2;
            if (starts[middle] <= offset)
                low = middle;
            else
                high = middle;
        }

        return low;
    }
}
