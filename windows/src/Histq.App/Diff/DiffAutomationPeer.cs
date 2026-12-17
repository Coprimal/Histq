using System.Globalization;
using Histq.Core;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Windows.Foundation;

namespace Histq.App.Diff;

/// <summary>
/// <see cref="DiffTableCanvas"/> in UI Automation (the Mac's line cells' accessibility labels): a List whose items are
/// the rows on screen, named after their text ("Added: …", "Removed: …", a context line's text, a hunk header's range;
/// a Split pair "Removed: …, Added: …"), item status "hunk" for a hunk header, position in set = the row index + 1, so
/// vmpal_tree can read the diff. Rows off screen have no peer. Every name goes through
/// <see cref="DisplayText.ForAutomation"/> (no control or bidi character, capped on a text-element boundary): a line's
/// text is the repository's, untrusted.
/// <para>
/// The list has the Scroll pattern (vertical only), mapped to the canvas's drawn scroll bar; it is read on request only,
/// no property change event is raised per scroll step.
/// </para>
/// <para>
/// The line selection is the Selection pattern (several lines at once, none required): a line row is a SelectionItem
/// (Select, AddToSelection, RemoveFromSelection act as a click, a Ctrl+click), and a hunk header row holds its buttons
/// ("Stage Hunk", "Discard 2 Lines") as Button children with Invoke, which acts as their click. All read on request.
/// </para>
/// <para>
/// What is selected (lines, or text a drag selected in the lines; M11 task 8.3) is the list's item status ("3 lines
/// selected", "12 characters selected") and its read-only Value pattern holds what Copy would copy, through
/// <see cref="DisplayText.ForAutomation"/>; a row holding selected text has the item status "text selected".
/// </para>
/// </summary>
public sealed partial class DiffAutomationPeer
    : FrameworkElementAutomationPeer, IScrollProvider, ISelectionProvider, IValueProvider
{
    private readonly DiffTableCanvas _canvas;

    /// <summary>The visible rows' peers, kept while their row stays on screen so UI Automation sees the same element.</summary>
    private readonly Dictionary<int, DiffRowAutomationPeer> _rowPeers = [];

    private readonly List<int> _gone = [];

    public DiffAutomationPeer(DiffTableCanvas owner)
        : base(owner) => _canvas = owner;

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.List;

    protected override string GetClassNameCore() => nameof(DiffTableCanvas);

    protected override bool IsControlElementCore() => true;

    protected override string GetNameCore() => DisplayText.ForAutomation(base.GetNameCore());

    protected override string GetItemStatusCore() => _canvas.SelectionStatus;

    public bool IsReadOnly => true;

    /// <summary>What Copy would copy (the selected text, else the selected lines), sanitized and capped; empty for
    /// none.</summary>
    public string Value => _canvas.CopyText is { } text ? DisplayText.ForAutomation(text) : "";

    /// <summary>The lines are read-only here.</summary>
    public void SetValue(string value) =>
        throw new InvalidOperationException("The diff's lines can't be set through UI Automation.");

    public bool HorizontallyScrollable => false;

    public double HorizontalScrollPercent => ScrollPatternIdentifiers.NoScroll;

    public double HorizontalViewSize => 100;

    public bool VerticallyScrollable => _canvas.CanScroll;

    public double VerticalScrollPercent =>
        _canvas.CanScroll ? _canvas.ScrollFraction * 100 : ScrollPatternIdentifiers.NoScroll;

    public double VerticalViewSize => _canvas.CanScroll ? _canvas.ViewFraction * 100 : 100;

    /// <summary>Scrolls by a line or a page; an undefined amount throws <see cref="ArgumentException"/>.</summary>
    public void Scroll(ScrollAmount horizontalAmount, ScrollAmount verticalAmount)
    {
        if (!Enum.IsDefined(horizontalAmount))
            throw new ArgumentException("Undefined scroll amount.", nameof(horizontalAmount));
        if (!Enum.IsDefined(verticalAmount))
            throw new ArgumentException("Undefined scroll amount.", nameof(verticalAmount));
        if (horizontalAmount != ScrollAmount.NoAmount)
            throw new InvalidOperationException("The diff does not scroll horizontally through UI Automation.");

        switch (verticalAmount)
        {
            case ScrollAmount.LargeDecrement:
                _canvas.ScrollByPage(-1);
                break;
            case ScrollAmount.LargeIncrement:
                _canvas.ScrollByPage(1);
                break;
            case ScrollAmount.SmallDecrement:
                _canvas.ScrollByPixels(-_canvas.LineHeight);
                break;
            case ScrollAmount.SmallIncrement:
                _canvas.ScrollByPixels(_canvas.LineHeight);
                break;
        }
    }

    /// <summary>Sets the vertical position in percent (0 = the top, 100 = the last row at the bottom).</summary>
    public void SetScrollPercent(double horizontalPercent, double verticalPercent)
    {
        if (horizontalPercent != ScrollPatternIdentifiers.NoScroll)
            throw new InvalidOperationException("The diff does not scroll horizontally through UI Automation.");
        if (verticalPercent == ScrollPatternIdentifiers.NoScroll)
            return;
        if (verticalPercent is not (>= 0 and <= 100))
            throw new ArgumentOutOfRangeException(nameof(verticalPercent), verticalPercent, "must be 0 to 100");
        _canvas.ScrollToFraction(verticalPercent / 100);
    }

    public bool CanSelectMultiple => true;

    public bool IsSelectionRequired => false;

    /// <summary>The selected lines on screen (rows off screen have no element).</summary>
    public IRawElementProviderSimple[] GetSelection()
    {
        var selected = new List<IRawElementProviderSimple>();
        foreach (DiffRowAutomationPeer peer in _rowPeers.Values)
        {
            if (_canvas.IsRowSelected(peer.Row))
                selected.Add(ProviderFromPeer(peer));
        }

        return [.. selected];
    }

    protected override object GetPatternCore(PatternInterface patternInterface) => patternInterface switch
    {
        PatternInterface.Scroll or PatternInterface.Selection or PatternInterface.Value => this,
        _ => base.GetPatternCore(patternInterface),
    };

    protected override IList<AutomationPeer> GetChildrenCore()
    {
#if HISTQ_QA
        _canvas.QaAutomationEventsCount++;
#endif
        int first = _canvas.FirstVisibleRow;
        int last = _canvas.LastVisibleRow;
        foreach (int row in _rowPeers.Keys)
        {
            if (row < first || row > last)
                _gone.Add(row);
        }

        foreach (int row in _gone)
            _rowPeers.Remove(row);
        _gone.Clear();

        var children = new List<AutomationPeer>();
        if (first < 0)
            return children;
        for (int row = first; row <= last; row++)
        {
            if (!_rowPeers.TryGetValue(row, out DiffRowAutomationPeer? peer))
            {
                peer = new DiffRowAutomationPeer(this, _canvas, row);
#if HISTQ_QA
                _canvas.QaAutomationRowPeersCreated++;
#endif
                _rowPeers[row] = peer;
            }

            children.Add(peer);
        }

        return children;
    }
}

/// <summary>One visible diff row in UI Automation: a ListItem named after its text, with its bounds on screen; a line is
/// selectable, a hunk header holds its buttons.</summary>
internal sealed partial class DiffRowAutomationPeer : AutomationPeer, ISelectionItemProvider
{
    private readonly DiffAutomationPeer _list;
    private readonly DiffTableCanvas _canvas;

    /// <summary>The hunk buttons' peers, kept while their labels stay the same.</summary>
    private readonly List<DiffHunkButtonAutomationPeer> _buttons = [];

    public DiffRowAutomationPeer(DiffAutomationPeer list, DiffTableCanvas canvas, int row)
    {
        _list = list;
        _canvas = canvas;
        Row = row;
        SetParent(list);
    }

    /// <summary>The row index in the table, 0 = the top row.</summary>
    public int Row { get; }

    protected override string GetNameCore() => DisplayText.ForAutomation(_canvas.NameOf(Row));

    protected override string GetItemStatusCore() =>
        _canvas.IsHunkHeader(Row) ? "hunk" : _canvas.HasSelectedText(Row) ? "text selected" : "";

    protected override string GetAutomationIdCore() => "DiffRow" + Row.ToString(CultureInfo.InvariantCulture);

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;

    protected override string GetClassNameCore() => "DiffRow";

    protected override bool IsControlElementCore() => true;

    protected override bool IsContentElementCore() => true;

    protected override bool IsKeyboardFocusableCore() => false;

    protected override bool IsOffscreenCore() => Row < _canvas.FirstVisibleRow || Row > _canvas.LastVisibleRow;

    protected override int GetPositionInSetCore() => Row + 1;

    protected override int GetSizeOfSetCore() => _canvas.RowCount;

    public bool IsSelected => _canvas.IsRowSelected(Row);

    public IRawElementProviderSimple SelectionContainer => ProviderFromPeer(_list);

    public void Select() => _canvas.SetRowSelected(Row, selected: true, add: false);

    public void AddToSelection() => _canvas.SetRowSelected(Row, selected: true, add: true);

    public void RemoveFromSelection() => _canvas.SetRowSelected(Row, selected: false, add: true);

    protected override object GetPatternCore(PatternInterface patternInterface) =>
        patternInterface == PatternInterface.SelectionItem && _canvas.IsSelectableRow(Row)
            ? this
            : base.GetPatternCore(patternInterface);

    /// <summary>A hunk header's buttons (none for a line, or a read-only diff).</summary>
    protected override IList<AutomationPeer> GetChildrenCore()
    {
        int count = _canvas.HunkButtonCount(Row);
        if (_buttons.Count > count)
            _buttons.RemoveRange(count, _buttons.Count - count);
        for (int i = _buttons.Count; i < count; i++)
            _buttons.Add(new DiffHunkButtonAutomationPeer(this, _canvas, Row, i));
        return [.. _buttons];
    }

    /// <summary>The row's part of the list's bounds (<see cref="ToScreen"/> of its rectangle in the viewport).</summary>
    protected override Rect GetBoundingRectangleCore()
    {
        double top = Math.Max(0, _canvas.TopOfRow(Row));
        double bottom = Math.Min(_canvas.ViewportHeight, _canvas.TopOfRow(Row) + _canvas.HeightOfRow(Row));
        return bottom <= top ? default : ToScreen(new Rect(0, top, _canvas.ViewportWidth, bottom - top));
    }

    /// <summary><paramref name="rect"/> (canvas epx, viewport coordinates) in the list's units, scaled from the canvas's
    /// epx; empty when the list has no size.</summary>
    internal Rect ToScreen(Rect rect)
    {
        Rect list = _list.GetBoundingRectangle();
        if (_canvas.ActualWidth <= 0 || list.Width <= 0 || rect.IsEmpty)
            return default;
        double scale = list.Width / _canvas.ActualWidth;
        return new Rect(list.X + rect.X * scale, list.Y + rect.Y * scale, rect.Width * scale, rect.Height * scale);
    }
}

/// <summary>A hunk header's button in UI Automation: a Button named after its label ("Stage Hunk", "Discard 2 Lines"),
/// with Invoke, which acts as its click (it returns at once; Discard and Revert then ask in a dialog).</summary>
internal sealed partial class DiffHunkButtonAutomationPeer : AutomationPeer, IInvokeProvider
{
    private readonly DiffRowAutomationPeer _row;
    private readonly DiffTableCanvas _canvas;
    private readonly int _rowIndex;
    private readonly int _index;

    public DiffHunkButtonAutomationPeer(DiffRowAutomationPeer row, DiffTableCanvas canvas, int rowIndex, int index)
    {
        _row = row;
        _canvas = canvas;
        _rowIndex = rowIndex;
        _index = index;
        SetParent(row);
    }

    public void Invoke()
    {
        if (!_canvas.IsApplying)
            _canvas.InvokeHunkButton(_rowIndex, _index);
    }

    protected override object GetPatternCore(PatternInterface patternInterface) =>
        patternInterface == PatternInterface.Invoke ? this : base.GetPatternCore(patternInterface);

    protected override string GetNameCore() => DisplayText.ForAutomation(_canvas.HunkButtonLabel(_rowIndex, _index));

    protected override string GetAutomationIdCore() =>
        "DiffHunkButton" + _rowIndex.ToString(CultureInfo.InvariantCulture) + "-"
        + _index.ToString(CultureInfo.InvariantCulture);

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;

    protected override string GetClassNameCore() => "DiffHunkButton";

    protected override bool IsControlElementCore() => true;

    protected override bool IsContentElementCore() => true;

    protected override bool IsEnabledCore() => !_canvas.IsApplying;

    protected override bool IsKeyboardFocusableCore() => false;

    protected override bool IsOffscreenCore() => _canvas.HunkButtonBounds(_rowIndex, _index).IsEmpty
        || _rowIndex < _canvas.FirstVisibleRow || _rowIndex > _canvas.LastVisibleRow;

    protected override Rect GetBoundingRectangleCore() => _row.ToScreen(_canvas.HunkButtonBounds(_rowIndex, _index));
}
