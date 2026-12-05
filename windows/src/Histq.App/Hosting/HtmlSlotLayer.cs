// Ported from PRTimelineView.swift at 76522de (PRTimelinePage 1901-1975: native views on the page's data-slot
// elements, in the same scroll content) and GitHubHTMLView.swift at 76522de (GitHubHTMLPage.parked and .warm, 115-212).
// A host's page (HostedHtmlView) with caller-made native views placed on the slots it measured, the last pages kept
// parked for a fast revisit, and one warm-up page started early.
//
// Windows differences: the Mac draws its views in a SwiftUI overlay offset to each slot's frame; here each page is a
// Grid holding its HostedHtmlView and a Canvas of the same size on top, whose children sit at the slot rects
// (Canvas.Left/Top, Width/Height), placed again after every measurement of that page (load, width change, patch) and
// on every size change of the Canvas. The page is as tall as its content and never scrolls itself, so the page and its
// views move together inside the caller's ScrollViewer: no view follows the scroll. Only the shown page's WebView2 does
// on a page taller than WebView2 paints (HostedHtmlView.FollowsScroll: re-anchored around the visible band, the
// document shifted with it), inside the page's full-height box, so the slot rects and the views stay in page
// coordinates; a parked page keeps its anchor. The Canvas keeps a null background, so only its children take clicks;
// a click anywhere else goes to the page (its links).
//
// Parking: WebView2 may not start (EnsureCoreWebView2Async) outside a loaded tree and a Collapsed one may stop
// rendering, so a parked page stays in the tree as a sibling of the shown one, at the same width (measured and laid out
// with it, so a revisit needs no reflow), hidden by Opacity 0 and IsHitTestVisible false; a revisit only swaps those.
// Nothing is ever re-parented between the shown and the parked state. The layer's height is the shown page's alone
// (MeasureOverride), so a taller parked page never stretches the scroll. The 2 most recently left pages stay parked;
// an older one is closed (its WebView2 ends). Memory only.
//
// Warm-up: the Mac starts a blank page while a pull request loads, for the next new page to take. Here WarmUp(host)
// starts one blank HostedHtmlView (shared, static, one at a time), which starts the shared environment, the browser
// process and one renderer early; a layer also warms one up itself when it is first loaded with no page. The next new
// page of any layer in the same window takes it over once its blank load ended. Warmed up inside a layer, it already is
// that layer's child; warmed up in another panel, it sits in a zero-size Canvas there (no layout effect) and the take
// over moves it into the layer, the one re-parenting of a WebView2 this file does. UI thread; nothing here logs page
// content.
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Histq.App.Hosting;

/// <summary>A slot's native view and the slot it sits on, in the same coordinates (<see
/// cref="HtmlSlotLayer.SlotPlacements"/>), for the probe's offset check.</summary>
internal readonly record struct SlotPlacement(string Id, Rect Overlay, Rect Slot);

/// <summary>
/// A page of a host's HTML with native views on its slots (PRTimelinePage, PRTimelineView.swift at 76522de), and the
/// last <see cref="MaxParked"/> pages it showed kept parked (GitHubHTMLPage.parked, GitHubHTMLView.swift at 76522de).
/// <see cref="ShowPageAsync"/> shows a page by key; <see cref="SetSlotContent"/> puts a view on one of the shown page's
/// slots (<see cref="HostedHtmlView.SlotRects"/> ids), where it stays with that page, parked or not. Needs a finite
/// width (a vertical ScrollViewer's content). UI thread.
/// </summary>
internal sealed partial class HtmlSlotLayer : Panel
{
    /// <summary>The pages kept parked besides the shown one.</summary>
    public const int MaxParked = 2;

    /// <summary>The warm-up page (none: none started, or one was taken over).</summary>
    private static Page? s_warm;

    /// <summary>Parked pages, the oldest first.</summary>
    private readonly List<Page> _parked = [];
    private readonly Stopwatch _revisitClock = new();
    private Page? _active;

    /// <summary>A revisit's swap waits for its layout pass, then for the next frame.</summary>
    private bool _revisitPending;
    private bool _revisitLaidOut;

    public HtmlSlotLayer()
    {
        Loaded += OnLoaded;
    }

    /// <summary>The shown page's view; null before the first page.</summary>
    public HostedHtmlView? View => _active?.View;

    /// <summary>The shown page's key; null before the first page.</summary>
    public string? PageKey => _active?.Key;

    /// <summary>How many pages are parked now (at most <see cref="MaxParked"/>).</summary>
    public int ParkedCount => _parked.Count;

    /// <summary>Milliseconds from the last <see cref="TryShowParked"/> that swapped a page in to the first frame after
    /// its layout pass; null while that frame is still to come (0 when the page was shown already).</summary>
    public double? LastRevisitMs { get; private set; }

    /// <summary>After every measurement of the shown page, its views already placed.</summary>
    public event EventHandler? Measured;

#if HISTQ_QA
    /// <summary>QA (<c>-HistqHtmlRun</c>): whether the last new page took the warm-up page over.</summary>
    public bool QaLastPageTookOverWarm { get; private set; }

    /// <summary>QA (<c>-HistqHtmlRun</c>): a warm-up page is there and its blank load ended (the next new page of a
    /// layer in its window takes it over).</summary>
    public static bool QaWarmReady => s_warm is { Load.IsCompletedSuccessfully: true } warm && !warm.View.IsRuntimeMissing;
#endif

    /// <summary>
    /// Starts the warm-up page in <paramref name="hostInTree"/> (a panel in a loaded window, ideally the
    /// <see cref="HtmlSlotLayer"/> that will show the page), unless one is there: a blank page, hidden, so the shared
    /// environment, the browser process and a renderer start before the first real page. The next new page of a layer in
    /// the same window takes it over (<see cref="ShowPageAsync"/>).
    /// </summary>
    public static void WarmUp(Panel hostInTree)
    {
        if (s_warm is not null)
            return;
        var page = new Page();
        Hide(page);
        if (hostInTree is HtmlSlotLayer)
        {
            hostInTree.Children.Add(page.Root);
        }
        else
        {
            // A width, so its blank load is measured and ends; a zero-size holder, so the host's layout is untouched.
            page.Root.Width = 1;
            var holder = new Canvas { Width = 0, Height = 0, IsHitTestVisible = false };
            holder.Children.Add(page.Root);
            hostInTree.Children.Add(holder);
        }

        s_warm = page;
        page.Load = page.View.LoadAsync(string.Empty);
    }

    /// <summary>
    /// Shows the page <paramref name="pageKey"/> with <paramref name="html"/> (the body's markup) and
    /// <paramref name="stylesheet"/>: a parked page of that key is swapped in (<see cref="TryShowParked"/>) and loaded
    /// again only when its HTML or stylesheet changed; the shown page of that key is loaded again the same way;
    /// otherwise a new page (the warm-up page when it is ready) is shown at once and loaded, and the page it replaces is
    /// parked. The page is shown before the first await, so a <see cref="SetSlotContent"/> right after the call lands on
    /// it. Completes when the load does (<see cref="HostedHtmlView.LoadAsync"/>).
    /// </summary>
    public async Task ShowPageAsync(string pageKey, string html, string stylesheet = "")
    {
        Page page;
        if (_active is { } active && string.Equals(active.Key, pageKey, StringComparison.Ordinal))
        {
            page = active;
        }
        else if (TryShowParked(pageKey))
        {
            page = _active!;
        }
        else
        {
            page = NewPage(pageKey);
            Activate(page);
        }

        if (page.Html is not null && string.Equals(page.Html, html, StringComparison.Ordinal)
            && string.Equals(page.Stylesheet, stylesheet, StringComparison.Ordinal))
            return;
        page.Html = html;
        page.Stylesheet = stylesheet;
        await page.View.LoadAsync(html, stylesheet);
        // A newer load of the same page ended this wait early: that one reveals it, after its own measurement.
        if (!page.Revealed && !page.IsClosed && ReferenceEquals(page.Html, html)
            && ReferenceEquals(page.Stylesheet, stylesheet))
        {
            // A taken-over warm page: shown from its first real measurement on, never with its blank page.
            page.Revealed = true;
            if (page == _active)
                Show(page);
        }
    }

    /// <summary>
    /// Swaps in the parked page <paramref name="pageKey"/> without loading it (the shown one is parked), and times the
    /// swap to its first frame (<see cref="LastRevisitMs"/>). True when that page is shown now (already shown: true,
    /// 0 ms); false when no page of that key is parked.
    /// </summary>
    public bool TryShowParked(string pageKey)
    {
        if (_active is { } active && string.Equals(active.Key, pageKey, StringComparison.Ordinal))
        {
            LastRevisitMs = 0;
            return true;
        }

        Page? page = _parked.FindLast(p => string.Equals(p.Key, pageKey, StringComparison.Ordinal));
        if (page is null)
            return false;

        LastRevisitMs = null;
        _revisitClock.Restart();
        _revisitLaidOut = false;
        if (!_revisitPending)
        {
            _revisitPending = true;
            LayoutUpdated += OnRevisitLayoutUpdated;
            CompositionTarget.Rendering += OnRevisitRendering;
        }

        Activate(page);
        return true;
    }

    /// <summary>Puts <paramref name="element"/> on the shown page's slot <paramref name="slotId"/> (replacing the view
    /// there), placed on its measured rect, collapsed while the page has no such slot (not measured yet, hidden).</summary>
    public void SetSlotContent(string slotId, FrameworkElement element)
    {
        Page page = _active ?? throw new InvalidOperationException("No page is shown.");
        if (page.Elements.TryGetValue(slotId, out FrameworkElement? old))
        {
            if (old == element)
            {
                page.Place(slotId, element);
                return;
            }

            page.Overlay.Children.Remove(old);
        }

        page.Elements[slotId] = element;
        page.Overlay.Children.Add(element);
        page.Place(slotId, element);
    }

    /// <summary>Takes the view off the shown page's slot <paramref name="slotId"/>.</summary>
    public void RemoveSlot(string slotId)
    {
        if (_active is not { } page || !page.Elements.Remove(slotId, out FrameworkElement? element))
            return;
        page.Overlay.Children.Remove(element);
    }

    /// <summary>Takes every view off the shown page.</summary>
    public void ClearSlots()
    {
        if (_active is not { } page)
            return;
        page.Elements.Clear();
        page.Overlay.Children.Clear();
    }

    /// <summary>
    /// For the probe: each of the shown page's views on a measured slot, with its laid-out rect and its slot's rect,
    /// both in <paramref name="relativeTo"/>'s coordinates (null: the window content's), so a scroll moves both and
    /// their difference is the views' lag. Read after a layout pass (a view placed since is not arranged yet).
    /// </summary>
    public IReadOnlyList<SlotPlacement> SlotPlacements(UIElement? relativeTo = null)
    {
        if (_active is not { } page)
            return [];
        GeneralTransform view = page.View.TransformToVisual(relativeTo);
        var placements = new List<SlotPlacement>();
        foreach ((string id, FrameworkElement element) in page.Elements.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (element.Visibility != Visibility.Visible || !page.View.SlotRects.TryGetValue(id, out Rect slot))
                continue;
            Rect overlay = element.TransformToVisual(relativeTo)
                .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            placements.Add(new SlotPlacement(id, overlay, view.TransformBounds(slot)));
        }

        return placements;
    }

    /// <summary>Closes every page of this layer (the shown one, the parked ones, a warm-up page it holds): their
    /// WebView2s end. For a layer leaving for good.</summary>
    public void Close()
    {
        if (_active is { } active)
            Evict(active);
        _active = null;
        foreach (Page page in _parked)
            Evict(page);
        _parked.Clear();
        if (s_warm is { } warm && warm.Root.Parent == this)
        {
            s_warm = null;
            warm.Close();
            Children.Remove(warm.Root);
        }

        InvalidateMeasure();
    }

    /// <summary>Every page at the layer's width; the layer as tall as the shown page alone.</summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsFinite(availableSize.Width) ? availableSize.Width : 0;
        var childSize = new Size(width, double.PositiveInfinity);
        foreach (UIElement child in Children)
            child.Measure(childSize);
        return new Size(width, _active?.Root.DesiredSize.Height ?? 0);
    }

    /// <summary>Every page at the top left, at its own height.</summary>
    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (UIElement child in Children)
            child.Arrange(new Rect(0, 0, finalSize.Width, child.DesiredSize.Height));
        return finalSize;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_active is null)
            WarmUp(this);
    }

    /// <summary>The warm-up page when its blank load ended in this window, else a new one; a child of this layer.</summary>
    private Page NewPage(string key)
    {
        Page page;
        if (s_warm is { Load.IsCompletedSuccessfully: true } warm && !warm.View.IsRuntimeMissing
            && XamlRoot is not null && warm.Root.XamlRoot == XamlRoot)
        {
            s_warm = null;
            page = warm;
            // Its blank page shows once its load ended: hidden until the real page's first measurement.
            page.Revealed = false;
            if (page.Root.Parent != this)
            {
                Detach(page.Root);
                page.Root.Width = double.NaN;
                Children.Add(page.Root);
            }
        }
        else
        {
            page = new Page();
            Hide(page);
            Children.Add(page.Root);
        }

        page.Key = key;
        page.View.Measured += OnViewMeasured;
#if HISTQ_QA
        QaLastPageTookOverWarm = page.Load is not null;
#endif
        return page;
    }

    /// <summary>Takes a warm-up page out of the panel it was started in (and its zero-size holder out of that).</summary>
    private static void Detach(FrameworkElement root)
    {
        if (root.Parent is not Panel parent)
            return;
        parent.Children.Remove(root);
        if (parent is Canvas { Children.Count: 0 } holder && holder.Parent is Panel host)
            host.Children.Remove(holder);
    }

    /// <summary>Shows <paramref name="page"/> and parks the page it replaces, closing the oldest parked one beyond
    /// <see cref="MaxParked"/>.</summary>
    private void Activate(Page page)
    {
        if (_active == page)
            return;
        _parked.Remove(page);
        if (_active is { } old)
        {
            Hide(old);
            old.View.FollowsScroll = false;
            _parked.Add(old);
            while (_parked.Count > MaxParked)
            {
                Page oldest = _parked[0];
                _parked.RemoveAt(0);
                Evict(oldest);
            }
        }

        _active = page;
        page.View.FollowsScroll = true;
        if (page.Revealed)
            Show(page);
        // The layer's height is the new page's (and a revisit's timing waits for this pass).
        InvalidateMeasure();
    }

    private static void Show(Page page)
    {
        page.Root.Opacity = 1;
        page.Root.IsHitTestVisible = true;
    }

    private static void Hide(Page page)
    {
        page.Root.Opacity = 0;
        page.Root.IsHitTestVisible = false;
    }

    private void Evict(Page page)
    {
        page.View.Measured -= OnViewMeasured;
        page.Close();
        Children.Remove(page.Root);
    }

    private void OnViewMeasured(object? sender, EventArgs e)
    {
        if (_active is { } page && ReferenceEquals(sender, page.View))
            Measured?.Invoke(this, EventArgs.Empty);
    }

    private void OnRevisitLayoutUpdated(object? sender, object e) => _revisitLaidOut = true;

    /// <summary>The first frame after the swap's layout pass: the swapped page is on screen.</summary>
    private void OnRevisitRendering(object? sender, object e)
    {
        if (!_revisitLaidOut)
            return;
        LastRevisitMs = _revisitClock.Elapsed.TotalMilliseconds;
        _revisitPending = false;
        LayoutUpdated -= OnRevisitLayoutUpdated;
        CompositionTarget.Rendering -= OnRevisitRendering;
    }

    /// <summary>One page: its view and, on top at the same size, the Canvas of its slots' views.</summary>
    private sealed class Page
    {
        public Page()
        {
            View = new HostedHtmlView();
            // Background stays null: the Canvas itself is never hit, only its children; a click elsewhere reaches the
            // page. IsHitTestVisible stays true, or its children could not be clicked either.
            Overlay = new Canvas { Background = null };
            Root = new Grid();
            Root.Children.Add(View);
            Root.Children.Add(Overlay);
            View.Measured += (_, _) => PlaceAll();
            Overlay.SizeChanged += (_, _) => PlaceAll();
        }

        public HostedHtmlView View { get; }

        public Canvas Overlay { get; }

        public Grid Root { get; }

        /// <summary>The views by slot id.</summary>
        public Dictionary<string, FrameworkElement> Elements { get; } = new(StringComparer.Ordinal);

        /// <summary>The page's key; empty for the warm-up page.</summary>
        public string Key { get; set; } = string.Empty;

        /// <summary>The HTML and stylesheet last loaded (null: none yet).</summary>
        public string? Html { get; set; }

        public string? Stylesheet { get; set; }

        /// <summary>The warm-up page's blank load.</summary>
        public Task? Load { get; set; }

        /// <summary>False while a taken-over warm-up page waits for its real page (kept hidden when shown).</summary>
        public bool Revealed { get; set; } = true;

        public bool IsClosed { get; private set; }

        public void Close()
        {
            IsClosed = true;
            Elements.Clear();
            Overlay.Children.Clear();
            View.Close();
        }

        /// <summary>Every view on its slot's rect as last measured.</summary>
        public void PlaceAll()
        {
            foreach ((string id, FrameworkElement element) in Elements)
                Place(id, element);
        }

        /// <summary>The view on its slot's rect; collapsed while the page has no such slot.</summary>
        public void Place(string id, FrameworkElement element)
        {
            if (!View.SlotRects.TryGetValue(id, out Rect slot))
            {
                element.Visibility = Visibility.Collapsed;
                return;
            }

            Canvas.SetLeft(element, slot.X);
            Canvas.SetTop(element, slot.Y);
            element.Width = slot.Width;
            element.Height = slot.Height;
            element.Visibility = Visibility.Visible;
        }
    }
}
