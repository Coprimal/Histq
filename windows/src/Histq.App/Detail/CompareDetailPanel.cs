using Histq.App.Repo;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Detail;

/// <summary>
/// A compare in the detail panel (ported from CompareDetailPanel in App/Detail/CompareDetailPanel.swift at fa39b0c): a
/// "Compare" card with "A ↔ B" (the working tree as "Working Tree", with the note that untracked files are not
/// included) and the swap button (disabled for the working tree, which can't be the base), then the files that differ
/// in a Files card (<see cref="FilesCard"/>, "No differences" for none). <see cref="Show"/> puts both cards in place in
/// the call's frame, the files as skeleton rows until they are read off the UI thread
/// (<see cref="RepoTabSession.ReadCompareFilesAsync"/>, cancelled by the next compare or selection). A file click
/// selects its row and records the session's open file (the diff view opens it from phase 9). The labels are raw and
/// sanitized here, where they are drawn. Code only, no XAML.
/// </summary>
internal sealed partial class CompareDetailPanel : Grid
{
    private const string CompareGlyph = "";
    private const string SwapGlyph = "";
    private const string FilesGlyph = "";

    private readonly RepoTabSession _session;
    private readonly TextBlock _label;
    private readonly TextBlock _note;
    private readonly Button _swap;
    private readonly FilesCard _files;
    private CompareTarget? _compare;

    /// <param name="session">The tab's session: it reads the files and records the open file.</param>
    /// <param name="tree">The rows show as a tree (fileListMode), else as paths.</param>
    public CompareDetailPanel(RepoTabSession session, bool tree)
    {
        _session = session;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(RepoLayoutMetrics.Gap) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var compare = new Grid();
        compare.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        compare.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid header = FilesCard.Header(CompareGlyph, "Compare", 4);
        _swap = FilesCard.HeaderButton(SwapGlyph, "Swap base and head", 3);
        header.Children.Add(_swap);
        compare.Children.Add(header);
        var body = new StackPanel { Spacing = 4, Padding = new Thickness(12, 0, 12, 10) };
        _label = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            IsTextSelectionEnabled = true,
        };
        _note = new TextBlock
        {
            Text = "Untracked files are not included.",
            FontSize = 12,
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            Visibility = Visibility.Collapsed,
        };
        body.Children.Add(_label);
        body.Children.Add(_note);
        Grid.SetRow(body, 1);
        compare.Children.Add(body);
        Border compareCard = FilesCard.Card(compare);
        AutomationProperties.SetName(compareCard, "Compare");
        Children.Add(compareCard);

        _files = new FilesCard("Files", FilesGlyph, tree, () => session.WorktreeRoot) { NoFilesText = "No differences" };
        Border filesCard = FilesCard.Card(_files);
        AutomationProperties.SetName(filesCard, "Files");
        Grid.SetRow(filesCard, 2);
        Children.Add(filesCard);

        _swap.Click += (_, _) =>
        {
            if (_compare is { Head: not null } shown)
                SwapRequested?.Invoke(shown.Swapped);
        };
        _files.CopyRequested += (text, what) => CopyRequested?.Invoke(text, what);
        _files.RevealRequested += relative => RevealRequested?.Invoke(relative);
        _files.TreeModeChanged += mode => TreeModeChanged?.Invoke(mode);
        // The head's history (HEAD's for a compare with the working tree), as on the Mac (blameRev).
        _files.HistoryRevision = () => _compare?.Head;
        _files.FileClicked += file =>
        {
            if (_compare is { } shown)
                _session.SelectFile(new FileTarget(shown.Head ?? shown.Base, file, shown));
        };
    }

    /// <summary>A file's Copy item: the raw text, and what it is.</summary>
    internal event Action<string, string>? CopyRequested;

    /// <summary>A file's or a folder's Reveal in Explorer: its root-relative path (raw).</summary>
    internal event Action<string>? RevealRequested;

    /// <summary>The paths / tree switch was clicked: the new mode (true for the tree), for the preference.</summary>
    internal event Action<bool>? TreeModeChanged;

    /// <summary>The swap button: the compare with base and head swapped.</summary>
    internal event Action<CompareTarget>? SwapRequested;

    /// <summary>The compare shown; null before the first.</summary>
    internal CompareTarget? Compare => _compare;

    /// <summary>Shows <paramref name="compare"/>: its card and the files' skeleton now, the files once read. UI thread.</summary>
    internal void Show(CompareTarget compare)
    {
        _compare = compare;
        string head = compare.Head is null ? "Working Tree" : DisplayText.Sanitize(compare.HeadLabel ?? compare.Head);
        _label.Text = DisplayText.Sanitize(compare.BaseLabel) + " ↔ " + head;
        AutomationProperties.SetName(_label, DisplayText.ForAutomation(compare.BaseLabel + " compared with " +
            (compare.Head is null ? "the working tree" : compare.HeadLabel ?? compare.Head)));
        _note.Visibility = compare.Head is null ? Visibility.Visible : Visibility.Collapsed;
        _swap.IsEnabled = compare.Head is not null;
        string tip = compare.Head is null ? "The working tree can't be the base" : "Swap Base and Head";
        ToolTipService.SetToolTip(_swap, tip);
        RepoTabSession session = _session;
        _files.Load(ct => session.ReadCompareFilesAsync(compare, ct), OpenPath);
    }

    /// <summary>Shows the rows as a tree or as paths (another card's switch). UI thread.</summary>
    internal void SetTree(bool tree) => _files.SetTree(tree);

    /// <summary>Draws the session's open file as selected when it is one of the shown files (none otherwise): the
    /// open file changed (opened, or closed with its diff). UI thread.</summary>
    internal void ShowOpenFile() => _files.Select(OpenPath());

    /// <summary>Shift+F10 or the Menu key in the open file's diff with no line selected: its row's menu, when this
    /// panel shows it (false otherwise). UI thread.</summary>
    internal bool ShowOpenFileMenu() => _files.ShowSelectedMenu();

    /// <summary>Nothing is shown any more: the read in flight is cancelled. UI thread.</summary>
    internal void Cancel() => _files.Cancel();

    /// <summary>The view is gone: no read is shown any more and the timers stop.</summary>
    internal void Release() => _files.Release();

    /// <summary>The open file's path when it is one of this compare's files; null otherwise.</summary>
    private string? OpenPath() =>
        _session.OpenFile is { Compare: { } compare } target && compare == _compare ? target.File.Path : null;
}
