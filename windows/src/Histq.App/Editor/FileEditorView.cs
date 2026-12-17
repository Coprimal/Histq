using System.Diagnostics;
using System.Globalization;
using Histq.App.Diff;
using Histq.App.Graph;
using Histq.App.Shell;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using VirtualKey = Windows.System.VirtualKey;
using Windows.UI.Core;

namespace Histq.App.Editor;

/// <summary>
/// The file editor's text (EditorTextHost, EditorTextController, EditorTextView/EditorScrollView and EditorLineRuler in
/// FileEditorView.swift at 52c12c9): a RichEditBox used as a plain-text editor (paste as plain text, no spelling, no
/// text prediction, no formatting keys, the code font at codeFontSize, Wrap Lines from diffWrapLines), the line
/// numbers beside it in step with its scroll viewer, the find bar above it (<see cref="OpenFind"/>: Find's key, from
/// the window's root; Esc closes the bar first and otherwise goes on to the parent), syntax colours
/// (<see cref="EditorColours"/>) and its own undo history. Find and Save run from their live keys at the window's root
/// (<see cref="Accelerators"/>), before the control sees them, so a rebound key never fires from its old one.
/// <para>
/// Text in and out: <see cref="SetText"/> takes LF text, <see cref="GetLfText"/> reads the control's text back. The
/// RichEditBox stores every line break as CR and ends its text with a paragraph mark of its own: LF goes in as CR, and
/// the read drops exactly one trailing CR (that mark) and turns every other CR into LF (<see cref="LfText"/>), so
/// <c>GetLfText()</c> after <c>SetText(x)</c> is x for any x without CR. A text with a CR does not come back as it went
/// in (the caller refuses such files).
/// </para>
/// <para>
/// Undo: colours are character formats, which the RichEditBox would undo one by one. Its own undo is off
/// (<c>UndoLimit</c> 0) and the view keeps the text's: when typing pauses (150 ms, the colours' delay) or before an
/// undo, a find or a read, the control's text is read once and compared with the last read; the changed span is one
/// undo step (Ctrl+Z; Ctrl+Y and Ctrl+Shift+Z redo), the edit the colours rescan from and the line count's change. A
/// load clears the history. Formats never reach it: only content changes count, and an empty comparison is no edit.
/// </para>
/// UI thread.
/// </summary>
internal sealed partial class FileEditorView : Grid
{
    /// <summary>The diff's code font (DiffLineRenderer).</summary>
    private const string CodeFont = "Consolas";

    /// <summary>The = and + key (VK_OEM_PLUS): Ctrl+= subscript, Ctrl+Shift+= superscript in the control.</summary>
    private const VirtualKey EqualsKey = (VirtualKey)187;

    /// <summary>The text control's theme brushes made transparent: the card shows through, focused or not.</summary>
    private static readonly string[] ClearBrushes =
    [
        "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused",
        "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused",
    ];

    private readonly RichEditBox _box;
    private readonly Canvas _ruler;
    private readonly GraphSearchBar _findBar;
    private readonly EditorFind _find;
    private readonly EditorColours _colours;

    /// <summary>The live keys (<see cref="SaveRequested"/>'s fallback).</summary>
    private readonly ShortcutStore _shortcuts;

    /// <summary>Typing paused: the edits since the last read become an undo step and the colours' rescan.</summary>
    private readonly DispatcherQueueTimer _pause;

    private readonly List<TextEdit> _undo = [];
    private readonly List<TextEdit> _redo = [];
    private readonly FontFamily _codeFont = new(CodeFont);
    private readonly Brush _numberBrush = new SolidColorBrush(DiffPalette.Current.LineNumber);
    private double _fontSize;

    private ScrollViewer? _scroll;

    /// <summary>The control's text as last read (LF breaks), and its line count.</summary>
    private string _text = string.Empty;
    private int _lineCount = 1;

    /// <summary>The view changes the text itself (load, undo): not a user edit.</summary>
    private bool _syncing;

    /// <summary>The text changed since the last read.</summary>
    private bool _pending;

    /// <summary>An input method is composing: no read, no colours until it ends.</summary>
    private bool _composing;

    private bool _rulerQueued;
    private bool _released;

    /// <summary>The document offsets of the first and the last line on screen (the last ruler pass).</summary>
    private int _visibleStart;
    private int _visibleEnd;

    /// <param name="path">The file's repo path: its language and the text's UI Automation name.</param>
    internal FileEditorView(string path, WindowManager manager)
    {
        _fontSize = manager.Preferences.Get<double>(PrefKey.CodeFontSize);
        _shortcuts = manager.Shortcuts;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _box = new RichEditBox
        {
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false,
            DisabledFormattingAccelerators = DisabledFormattingAccelerators.All,
            ClipboardCopyFormat = RichEditClipboardFormat.PlainText,
            SelectionFlyout = null,
            AcceptsReturn = true,
            // No drops: a drop from another app would bring its formats and line breaks in past the plain paste.
            AllowDrop = false,
            FontFamily = _codeFont,
            FontSize = _fontSize,
            Foreground = new SolidColorBrush(DiffPalette.Current.Text),
            Background = new SolidColorBrush(Colors.Transparent),
            SelectionHighlightColorWhenNotFocused = new SolidColorBrush(DiffPalette.Current.FindCurrent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 0, 6, 0),
            MinHeight = 0,
        };
        foreach (string key in ClearBrushes)
            _box.Resources[key] = new SolidColorBrush(Colors.Transparent);
        AutomationProperties.SetName(_box, "Text of " + DisplayText.Sanitize(path));
        _box.Document.UndoLimit = 0;
        Wraps = manager.Preferences.Get<bool>(PrefKey.DiffWrapLines);

        _ruler = new Canvas { IsHitTestVisible = false };
        _ruler.SizeChanged += (_, e) =>
            _ruler.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
        var text = new Grid();
        Grid.SetRow(text, 1);
        text.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        text.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_box, 1);
        text.Children.Add(_ruler);
        text.Children.Add(_box);

        _find = new EditorFind(this, DispatcherQueue.GetForCurrentThread());
        _findBar = new GraphSearchBar(_find, _box);
        Children.Add(_findBar);
        Children.Add(text);

        _colours = new EditorColours(_box.Document, path, () => (_visibleStart, _visibleEnd));
        _colours.Applied += () => ColoursApplied?.Invoke();
        _pause = DispatcherQueue.CreateTimer();
        _pause.Interval = TimeSpan.FromMilliseconds(150);
        _pause.IsRepeating = false;
        _pause.Tick += (_, _) =>
        {
            if (!_composing)
                Flush(always: false);
        };

        _box.TextChanging += OnTextChanging;
        _box.Paste += OnPaste;
        _box.PreviewKeyDown += OnPreviewKeyDown;
        _box.TextCompositionStarted += (_, _) =>
        {
            _composing = true;
            _pause.Stop();
            _colours.Pause();
        };
        _box.TextCompositionEnded += (_, _) =>
        {
            // Read once the composition ends, changed or not: the read commits it or lets the paused colours go on.
            _composing = false;
            _pending = true;
            RestartPause();
        };
        _box.Loaded += OnBoxLoaded;
        _box.SizeChanged += (_, _) => QueueRuler();
        ShowRulerWidth();
    }

    /// <summary>A user edit (typing, paste, cut, undo, redo, an input method), raised as it happens, before the text is
    /// read; never a load or a colour.</summary>
    internal event Action? TextEdited;

    /// <summary>The colours of the visible lines were applied after a load or an edit (QA: keyToColours).</summary>
    internal event Action? ColoursApplied;

    /// <summary>Save's live key reached the text (a fallback: the window's root takes it first): the file is
    /// saved.</summary>
    internal event Action? SaveRequested;

    /// <summary>When the last key reached the text (<see cref="Stopwatch.GetTimestamp"/>; QA: keyToPaint and
    /// keyToColours start).</summary>
    internal long LastKeyTimestamp { get; private set; }

    /// <summary>The text control (its focus).</summary>
    internal RichEditBox Text => _box;

    /// <summary>Ctrl+Z has something to undo.</summary>
    internal bool CanUndoText => _pending || _undo.Count > 0;

    /// <summary>The undo steps, the edit not read yet counted as one (QA: a recolour adds none). Reads nothing, so the
    /// colours' delay is kept.</summary>
    internal int UndoDepth => _undo.Count + (_pending ? 1 : 0);

    internal bool IsFindOpen => _findBar.IsOpen;

    /// <summary>An input method is composing: its text is not read for the dirty compare.</summary>
    internal bool IsComposing => _composing;

    /// <summary>The text read last (the find bar's search), without reading the control.</summary>
    internal string CurrentText => _text;

    /// <summary>Wrap Lines (diffWrapLines): long lines wrap at the view's width, else it scrolls sideways.</summary>
    internal bool Wraps
    {
        get => _box.TextWrapping == TextWrapping.Wrap;
        set
        {
            _box.TextWrapping = value ? TextWrapping.Wrap : TextWrapping.NoWrap;
            ScrollViewer.SetHorizontalScrollBarVisibility(
                _box, value ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
            QueueRuler();
        }
    }

    /// <summary>
    /// Puts a load's text in (open, a reload after a change on disk): no edit, the undo history cleared, the caret and
    /// the scroll kept where they were (within the new text), every line plain until its colours come.
    /// <paramref name="lfText"/> has LF breaks (no CR).
    /// </summary>
    internal void SetText(string lfText)
    {
        _pause.Stop();
        _pending = false;
        RichEditTextDocument document = _box.Document;
        int caret = document.Selection.StartPosition;
        if (_scroll is { } scroll && (scroll.VerticalOffset > 0 || scroll.HorizontalOffset > 0))
        {
            // Back after the new text's layout (setting the text scrolls to its top).
            double left = scroll.HorizontalOffset, top = scroll.VerticalOffset;
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (!_released)
                    scroll.ChangeView(left, top, null, disableAnimation: true);
            });
        }

        _syncing = true;
        try
        {
            document.SetText(TextSetOptions.None, lfText.Replace('\n', '\r'));
            document.GetRange(0, TextConstants.MaxUnitCount).CharacterFormat.ForegroundColor = DiffPalette.Current.Text;
            int at = Math.Min(caret, lfText.Length);
            document.Selection.SetRange(at, at);
            document.ClearUndoRedoHistory();
        }
        finally
        {
            _syncing = false;
        }

        _undo.Clear();
        _redo.Clear();
        _text = ReadLf();
        _lineCount = _text.AsSpan().Count('\n') + 1;
        _colours.Load(_text);
        _find.TextChanged();
        ShowRulerWidth();
        QueueRuler();
    }

    /// <summary>The control's text now, read from it (LF breaks; see the class notes); edits not read yet become an
    /// undo step first.</summary>
    internal string GetLfText()
    {
        Flush(always: true);
        return _text;
    }

    /// <summary>Edits not read yet are read now (the find bar searches the text as it is).</summary>
    internal void FlushEdits() => Flush(always: false);

    /// <summary>Ctrl+Z: the last undo step, back to the text before it.</summary>
    internal void UndoText() => Step(_undo, _redo);

    /// <summary>Ctrl+Y, Ctrl+Shift+Z: the last undone step again.</summary>
    internal void RedoText() => Step(_redo, _undo);

    /// <summary>Types <paramref name="text"/> at the selection as a key does (the QA probe's insert).</summary>
    internal void TypeText(string text)
    {
        LastKeyTimestamp = Stopwatch.GetTimestamp();
        _box.Document.Selection.TypeText(text);
    }

    /// <summary>Find (its live key, from the window's root): shows the find bar (or, while open, focuses it
    /// again).</summary>
    internal void OpenFind() => _findBar.Open();

    internal void CloseFind() => _findBar.Close();

    /// <summary>Selects a find match and scrolls it into view.</summary>
    internal void SelectMatch(int start, int length)
    {
        ITextSelection selection = _box.Document.Selection;
        selection.SetRange(start, start + length);
        selection.ScrollIntoView(PointOptions.None);
    }

    /// <summary>The code font size (codeFontSize): the text, the line numbers and the ruler's width follow at once
    /// (View › Zoom; M11 task 8.5). UI thread.</summary>
    internal double CodeFontSize
    {
        get => _fontSize;
        set
        {
            if (!double.IsFinite(value) || value == _fontSize || _released)
                return;
            _fontSize = value;
            _box.FontSize = value;
            foreach (UIElement child in _ruler.Children)
            {
                if (child is TextBlock label)
                    label.FontSize = value;
            }

            ShowRulerWidth();
            QueueRuler();
        }
    }

    /// <summary>The view is dropped: no read, colour or search runs any more.</summary>
    internal void Release()
    {
        _released = true;
        _pause.Stop();
        _colours.Release();
        _findBar.Release();
        if (_scroll is not null)
            _scroll.ViewChanged -= OnViewChanged;
    }

    /// <summary>The control's text (<paramref name="raw"/>, from <c>GetText(None)</c>) as LF text: one trailing CR
    /// (the control's own end of text) dropped, every other CR an LF.</summary>
    internal static string LfText(string raw) => (raw.EndsWith('\r') ? raw[..^1] : raw).Replace('\r', '\n');

    private string ReadLf()
    {
        _box.Document.GetText(TextGetOptions.None, out string raw);
        return LfText(raw);
    }

    // MARK: Edits and undo

    private void OnTextChanging(RichEditBox sender, RichEditBoxTextChangingEventArgs args)
    {
        if (!args.IsContentChanging || _syncing || _released)
            return;
        _pending = true;
        _colours.Pause();
        QueueRuler();
        RestartPause();
        TextEdited?.Invoke();
    }

    private void RestartPause()
    {
        _pause.Stop();
        _pause.Start();
    }

    /// <summary>Reads the control's text when it changed since the last read (or <paramref name="always"/>): what
    /// changed is an undo step and goes to the colours.</summary>
    private void Flush(bool always)
    {
        _pause.Stop();
        if (_released || (!_pending && !always))
            return;
        bool pending = _pending;
        _pending = false;
        if (Commit(ReadLf()) is { } edit)
        {
            _undo.Add(edit);
            _redo.Clear();
        }
        else if (pending)
        {
            // A change event without a change (a late one of the view's own): the colours it stopped run again.
            _colours.Resume();
        }
    }

    /// <summary>Makes <paramref name="now"/> the text read last: the span it changed (null: none) goes to the
    /// colours, the line count and the find bar.</summary>
    private TextEdit? Commit(string now)
    {
        string old = _text;
        int prefix = old.AsSpan().CommonPrefixLength(now);
        if (prefix == old.Length && prefix == now.Length)
            return null;
        int suffix = CommonSuffixLength(old.AsSpan(prefix), now.AsSpan(prefix));
        var edit = new TextEdit(
            prefix, old.Substring(prefix, old.Length - prefix - suffix), now.Substring(prefix, now.Length - prefix - suffix));
        _text = now;
        _lineCount += edit.Inserted.AsSpan().Count('\n') - edit.Removed.AsSpan().Count('\n');
        _colours.Edited(old, now, prefix, edit.Removed.Length, edit.Inserted.Length);
        _find.TextChanged();
        ShowRulerWidth();
        QueueRuler();
        return edit;
    }

    /// <summary>Undoes the last step of <paramref name="from"/> in the control and records what that did in
    /// <paramref name="to"/>.</summary>
    private void Step(List<TextEdit> from, List<TextEdit> to)
    {
        Flush(always: false);
        if (from.Count == 0)
            return;
        TextEdit edit = from[^1];
        from.RemoveAt(from.Count - 1);
        RichEditTextDocument document = _box.Document;
        _syncing = true;
        try
        {
            document.GetRange(edit.At, edit.At + edit.Inserted.Length)
                .SetText(TextSetOptions.None, edit.Removed.Replace('\n', '\r'));
            int caret = edit.At + edit.Removed.Length;
            document.Selection.SetRange(caret, caret);
            document.Selection.ScrollIntoView(PointOptions.None);
        }
        finally
        {
            _syncing = false;
        }

        // Read back, not assumed: the step recorded is what the control did.
        if (Commit(ReadLf()) is { } done)
            to.Add(done);
        TextEdited?.Invoke();
    }

    private static int CommonSuffixLength(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        const int Block = 1024;
        int max = Math.Min(a.Length, b.Length), count = 0;
        while (count + Block <= max
               && a.Slice(a.Length - count - Block, Block).SequenceEqual(b.Slice(b.Length - count - Block, Block)))
            count += Block;
        while (count < max && a[a.Length - 1 - count] == b[b.Length - 1 - count])
            count++;
        return count;
    }

    // MARK: Keys and paste

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool control = IsDown(VirtualKey.Control), shift = IsDown(VirtualKey.Shift);
        bool other = IsDown(VirtualKey.Menu) || IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows);

        // Shift+Enter and Ctrl+Enter would put a line or page break of the control's own (VT, FF) in: a plain one.
        if (e.Key == VirtualKey.Enter && (control || shift) && !other && !_composing)
        {
            TypeText("\r");
            e.Handled = true;
            return;
        }

        if (control && !other && !_composing)
        {
            // Save's key as bound now. The window's root (Accelerators) takes it first, as Find (the shown repo
            // layout's Find opens this find bar): a fallback only, never the old key once Save is rebound.
            if (Accelerators.ComboOf(e.Key) is { } combo && _shortcuts.Combos(ShortcutCommand.Save).Contains(combo))
            {
                SaveRequested?.Invoke();
                e.Handled = true;
                return;
            }

            switch (e.Key)
            {
                // The control's paragraph and script formats (alignment, bullets, subscript, superscript), which
                // DisabledFormattingAccelerators does not cover: nothing in a plain-text editor.
                case VirtualKey.E:
                case VirtualKey.L:
                case VirtualKey.R:
                case VirtualKey.J:
                case EqualsKey:
                    e.Handled = true;
                    return;
                case VirtualKey.Z when shift:
                case VirtualKey.Y when !shift:
                    RedoText();
                    e.Handled = true;
                    return;
                case VirtualKey.Z:
                    UndoText();
                    e.Handled = true;
                    return;
            }
        }

        // Esc closes the find bar first; with the bar closed it goes on to the parent (which closes the editor).
        if (e.Key == VirtualKey.Escape && !control && !shift && !other && !_composing && _findBar.IsOpen)
        {
            _findBar.Close();
            e.Handled = true;
            return;
        }

        LastKeyTimestamp = Stopwatch.GetTimestamp();
    }

    /// <summary>Paste as plain text: the clipboard's text (its line breaks as the control's) at the selection.</summary>
    private async void OnPaste(object sender, TextControlPasteEventArgs e)
    {
        e.Handled = true;
        try
        {
            DataPackageView content = Clipboard.GetContent();
            if (!content.Contains(StandardDataFormats.Text))
                return;
            string text = await content.GetTextAsync();
            if (_released)
                return;
            LastKeyTimestamp = Stopwatch.GetTimestamp();
            ITextSelection selection = _box.Document.Selection;
            selection.SetText(TextSetOptions.None, ControlBreaks(text));
            selection.Collapse(false);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Editor paste (not pasted)", error);
        }
    }

    /// <summary><paramref name="text"/> with every line break the control's CR: CRLF, LF, VT, FF, NEL and the Unicode
    /// line and paragraph separators (each a break of its own, which the read would not turn into LF).</summary>
    private static string ControlBreaks(string text) =>
        text.Replace("\r\n", "\r", StringComparison.Ordinal).Replace('\n', '\r').Replace('\v', '\r').Replace('\f', '\r')
            .Replace('\u0085', '\r').Replace('\u2028', '\r').Replace('\u2029', '\r');

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    // MARK: Line numbers

    private void OnBoxLoaded(object sender, RoutedEventArgs e)
    {
        if (_scroll is not null || _released)
            return;
        _scroll = FindScrollViewer(_box);
        if (_scroll is null)
            return;
        _scroll.ViewChanged += OnViewChanged;
        QueueRuler();
    }

    private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        UpdateRuler();
        _colours.Scrolled();
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer scroll)
                return scroll;
            if (FindScrollViewer(child) is { } found)
                return found;
        }

        return null;
    }

    private void QueueRuler()
    {
        if (_rulerQueued || _released)
            return;
        _rulerQueued = true;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            UpdateRuler();
            _colours.Scrolled();
        });
    }

    /// <summary>The ruler's width: the digits of the line count.</summary>
    private void ShowRulerWidth()
    {
        int digits = Math.Max(2, _lineCount.ToString(CultureInfo.InvariantCulture).Length);
        _ruler.Width = Math.Ceiling(digits * _fontSize * 0.6) + 14;
    }

    /// <summary>
    /// Numbers the lines on screen (the first row of each; none on the rows a wrapped line goes on to, as the Mac
    /// ruler with Wrap Lines) at their rows' heights, and notes the offsets of the first and the last line on screen
    /// for the colours. Rows come from the document (<c>GetRect</c>: text coordinates, the scroll offset taken off), the
    /// first line from the point at the view's top, moved up to a line starting at or above it.
    /// </summary>
    private void UpdateRuler()
    {
        _rulerQueued = false;
        // Off the live tree the transforms throw: nothing to number.
        if (_released || _scroll is not { } scroll || !_box.IsLoaded)
            return;
        try
        {
            NumberLines(scroll);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Editor line numbers (not drawn)", error);
        }
    }

    private void NumberLines(ScrollViewer scroll)
    {
        double top = scroll.VerticalOffset, height = scroll.ViewportHeight;
        // The text's origin in the ruler: the scroll viewer's top and the box's padding inside it, scrolled.
        double origin = scroll.TransformToVisual(_ruler).TransformPoint(default).Y + _box.Padding.Top - top;
        RichEditTextDocument document = _box.Document;
        ITextRange line = document.GetRangeFromPoint(
            new Point(_box.Padding.Left + 1, _box.Padding.Top + 1), PointOptions.ClientCoordinates);
        line.StartOf(TextRangeUnit.Paragraph, false);
        ITextRange row = document.GetRange(0, 0);
        for (int step = 0; step < 64 && RowOf(line, row).Y > top && line.Move(TextRangeUnit.Paragraph, -1) != 0; step++)
        {
        }

        int number = line.GetIndex(TextRangeUnit.Paragraph);
        int shown = 0;
        _visibleStart = _visibleEnd = line.StartPosition;
        for (int step = 0; step < 1000; step++)
        {
            Rect rect = RowOf(line, row);
            if (rect.Y - top >= height)
                break;
            _visibleEnd = line.StartPosition;
            if (rect.Y + rect.Height > top)
                Place(shown++, number, origin + rect.Y);
            if (line.Move(TextRangeUnit.Paragraph, 1) == 0)
                break;
            number++;
        }

        for (int i = shown; i < _ruler.Children.Count; i++)
            _ruler.Children[i].Visibility = Visibility.Collapsed;
    }

    /// <summary>The first row of the line starting at <paramref name="line"/>, in text coordinates (its first
    /// character's, through the reused <paramref name="row"/>).</summary>
    private static Rect RowOf(ITextRange line, ITextRange row)
    {
        row.SetRange(line.StartPosition, line.StartPosition + 1);
        row.GetRect(PointOptions.None, out Rect rect, out _);
        return rect;
    }

    private void Place(int index, int number, double y)
    {
        TextBlock label;
        if (index < _ruler.Children.Count)
        {
            label = (TextBlock)_ruler.Children[index];
        }
        else
        {
            label = new TextBlock
            {
                FontFamily = _codeFont,
                FontSize = _fontSize,
                Foreground = _numberBrush,
                TextAlignment = TextAlignment.Right,
            };
            _ruler.Children.Add(label);
        }

        label.Text = number.ToString(CultureInfo.InvariantCulture);
        label.Width = _ruler.Width - 8;
        label.Visibility = Visibility.Visible;
        Canvas.SetTop(label, y);
    }

    /// <summary>One undo step: <see cref="Removed"/> at <see cref="At"/> was replaced by <see cref="Inserted"/>.</summary>
    private readonly record struct TextEdit(int At, string Removed, string Inserted);
}

/// <summary>
/// The editor's find bar model (the Mac text view's find bar), for its <see cref="GraphSearchBar"/>: each query change
/// searches the text (ignoring case, at most <see cref="DiffSearch.Limit"/> matches) off the UI thread and drops the
/// search before it; an edit searches again. A typed query selects its first match at or after the caret; Enter and the
/// buttons step through them. UI thread, but the searching.
/// </summary>
internal sealed class EditorFind : IFindModel
{
    private readonly FileEditorView _view;
    private readonly DispatcherQueue _dispatcher;

    private string _query = string.Empty;
    private bool _isOpen;
    private int[] _matches = [];
    private bool _capped;
    private int? _current;

    /// <summary>The matches belong to the current query and text.</summary>
    private bool _fresh = true;

    private CancellationTokenSource? _cancel;
    private int _generation;

    internal EditorFind(FileEditorView view, DispatcherQueue dispatcher)
    {
        _view = view;
        _dispatcher = dispatcher;
    }

    public event Action? Changed;

    public string Summary => DiffSearch.Summary(_query, _matches.Length, _current, _capped, _fresh);

    public bool HasMatches => _matches.Length > 0;

    public string FieldName => "Find in file";

    public string Placeholder => "Find in file";

    public void Open()
    {
        _isOpen = true;
        Changed?.Invoke();
    }

    public void Close()
    {
        if (!_isOpen)
            return;
        _isOpen = false;
        _query = string.Empty;
        Stop();
        Adopt([], false);
        Changed?.Invoke();
    }

    public void SetQuery(string query)
    {
        if (string.Equals(query, _query, StringComparison.Ordinal))
            return;
        _query = query;
        _view.FlushEdits();
        Search(jump: true);
    }

    public void Next()
    {
        _view.FlushEdits();
        if (_fresh && _matches.Length > 0)
            Go(DiffSearch.Next(_current, _matches.Length));
    }

    public void Previous()
    {
        _view.FlushEdits();
        if (_fresh && _matches.Length > 0)
            Go(DiffSearch.Previous(_current, _matches.Length));
    }

    /// <summary>The text was read again after an edit or a load: its matches are searched again.</summary>
    internal void TextChanged()
    {
        if (_isOpen && _query.Length > 0)
            Search(jump: false);
    }

    private void Search(bool jump)
    {
        Stop();
        string query = _query;
        if (query.Length == 0)
        {
            Adopt([], false);
            Changed?.Invoke();
            return;
        }

        _fresh = false;
        int generation = _generation;
        var cancel = new CancellationTokenSource();
        _cancel = cancel;
        CancellationToken ct = cancel.Token;
        string text = _view.CurrentText;
        _ = Task.Run(() =>
        {
            try
            {
                var found = new List<int>();
                bool capped = false;
                for (int at = 0; !ct.IsCancellationRequested;)
                {
                    int hit = text.AsSpan(at).IndexOf(query, StringComparison.OrdinalIgnoreCase);
                    if (hit < 0)
                        break;
                    if (found.Count == DiffSearch.Limit)
                    {
                        capped = true;
                        break;
                    }

                    found.Add(at + hit);
                    at += hit + query.Length;
                }

                int[] matches = [.. found];
                if (!ct.IsCancellationRequested)
                    _dispatcher.TryEnqueue(() => Result(matches, capped, generation, jump));
            }
            catch (Exception error)
            {
                CrashLog.Recovered("Editor find (not searched)", error);
            }
        }, CancellationToken.None);
        Changed?.Invoke();
    }

    private void Result(int[] matches, bool capped, int generation, bool jump)
    {
        if (generation != _generation || !_isOpen)
            return;
        Adopt(matches, capped);
        if (jump && matches.Length > 0)
        {
            int caret = _view.Text.Document.Selection.StartPosition;
            int first = Array.FindIndex(matches, start => start >= caret);
            Go(first < 0 ? 0 : first);
            return;
        }

        if (jump || _current >= matches.Length)
            _current = null;
        Changed?.Invoke();
    }

    private void Adopt(int[] matches, bool capped)
    {
        _matches = matches;
        _capped = capped;
        _fresh = true;
        if (matches.Length == 0)
            _current = null;
    }

    private void Go(int position)
    {
        _current = position;
        _view.SelectMatch(_matches[position], _query.Length);
        Changed?.Invoke();
    }

    private void Stop()
    {
        _generation++;
        _cancel?.Cancel();
        _cancel = null;
    }
}
