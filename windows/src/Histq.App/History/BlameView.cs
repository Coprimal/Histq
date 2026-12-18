using Histq.App.Detail;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.History;

/// <summary>
/// A file's blame in the graph's place (ported from BlameView.swift at 52c12c9): the header (the Blame badge, the
/// file's path, the blamed revision or "Working Tree", Wrap Lines (blameWrapLines) and close), then the lines
/// (<see cref="BlameCanvas"/>): skeleton rows until the file's lines are in, then each line's text at once and its
/// gutter as git's groups arrive. A file over the size limit, a binary file, a path Histq does not read, an empty file
/// and git's failure show a notice instead. A click on a committed line's gutter raises <see cref="CommitClicked"/> (the
/// layout selects that commit in the graph and keeps the blame open); Esc goes on to the layout, which closes it. The
/// lines follow the code font size live (View › Zoom; M11 task 8.5) until <see cref="Release"/>.
/// </summary>
internal sealed partial class BlameView : Grid
{
    private const string BlameGlyph = "";
    private const string WrapGlyph = "";
    private const string CloseGlyph = "";

    private readonly WindowManager _manager;
    private readonly BlameCanvas _canvas;
    private readonly TextBlock _notice;
    private readonly Button _wrap;
    private readonly Brush _selectedFill = new SolidColorBrush(PaletteResources.Color("SelectedFillColor"));
    private readonly Brush _none = new SolidColorBrush(Colors.Transparent);

    /// <summary>The lines took the keyboard once (so the arrow keys scroll and Esc closes without a click).</summary>
    private bool _focused;

    /// <summary>The code font size followed live (<see cref="WindowManager.PreferenceChanged"/>, on the write
    /// worker), until <see cref="Release"/>.</summary>
    private readonly Action<PrefKey> _onPreference;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;
    private bool _released;

    internal BlameView(RepoTool.Blame tool, WindowManager manager, GraphDateFormatter dates)
    {
        _manager = manager;
        _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Grid header = FilesCard.Header(BlameGlyph, "Blame", 6);
        Brush secondary = PaletteResources.Brush("GraphSecondaryTextBrush");
        var path = new TextBlock
        {
            Text = DisplayText.Sanitize(tool.Path),
            FontSize = 13,
            Foreground = secondary,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        ToolTipService.SetToolTip(path, path.Text);
        AutomationProperties.SetName(path, "Blame of " + path.Text);
        Grid.SetColumn(path, 2);
        header.Children.Add(path);
        var revision = new TextBlock
        {
            Text = tool.Revision is { } rev
                ? GitOperations.IsObjectID(rev) ? CompareTarget.Short(rev) : DisplayText.Sanitize(rev)
                : "Working Tree",
            FontSize = 12,
            Foreground = secondary,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            MaxWidth = 200,
        };
        if (tool.Revision is { } full)
        {
            revision.FontFamily = new FontFamily("Cascadia Mono, Consolas");
            ToolTipService.SetToolTip(revision, DisplayText.Sanitize(full));
        }

        Grid.SetColumn(revision, 3);
        header.Children.Add(revision);
        _wrap = FilesCard.HeaderButton(WrapGlyph, "Wrap Lines", 4);
        header.Children.Add(_wrap);
        Button close = FilesCard.HeaderButton(CloseGlyph, "Back to the graph", 5);
        ToolTipService.SetToolTip(close, "Back to the Graph (Esc)");
        close.Click += (_, _) => CloseRequested?.Invoke();
        header.Children.Add(close);
        Children.Add(header);

        var body = new Grid { Padding = new Thickness(6, 0, 6, 6) };
        Grid.SetRow(body, 1);
        _canvas = new BlameCanvas(tool.Path, dates)
        {
            CodeFontSize = manager.Preferences.Get<double>(PrefKey.CodeFontSize),
            Wraps = manager.Preferences.Get<bool>(PrefKey.BlameWrapLines),
        };
        _wrap.Click += (_, _) => SetWraps(!_canvas.Wraps);
        _canvas.CommitClicked += hash => CommitClicked?.Invoke(hash);
        _canvas.FirstRowsDrawn += () =>
        {
#if HISTQ_QA
            QaToolStages.StampArmed(QaToolStage.FirstDraw);
#endif
            FirstRowsDrawn?.Invoke();
        };
        _notice = new TextBlock
        {
            FontSize = 13,
            Opacity = 0.6,
            Margin = new Thickness(10, 4, 10, 4),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        body.Children.Add(_canvas);
        body.Children.Add(_notice);
        Children.Add(body);
        ShowWrap();
        _onPreference = OnPreferenceChanged;
        WindowManager.PreferenceChanged += _onPreference;
        Loaded += (_, _) =>
        {
            if (_focused || _canvas.Visibility != Visibility.Visible)
                return;
            _focused = _canvas.Focus(FocusState.Programmatic);
        };
    }

    /// <summary>The lines' canvas (its focus).</summary>
    internal BlameCanvas Lines => _canvas;

    /// <summary>A committed line's gutter was clicked: its commit's full hash (raw).</summary>
    internal event Action<string>? CommitClicked;

    /// <summary>The close button: the layout closes the tool.</summary>
    internal event Action? CloseRequested;

    /// <summary>The blame's first text rows were drawn (once per map; the QA probe's first rows).</summary>
    internal event Action? FirstRowsDrawn;

    /// <summary>
    /// Shows <paramref name="state"/>: the skeleton while loading, the lines once the file's are in (a later batch of
    /// the same blame only fills gutters), or a notice: an empty file, a file over the size limit (its size), a binary
    /// file, a path Histq does not read, git's failure (sanitized). UI thread.
    /// </summary>
    internal void Show(ToolContent? state)
    {
        switch (state)
        {
            case ToolContent.Blame { Map.Text.Count: 0, Done: true }:
                ShowNotice("Empty file.");
                break;
            case ToolContent.Blame blame:
#if HISTQ_QA
                if (blame.Map.Text.Count > 0)
                    QaToolStages.StampArmed(QaToolStage.ContentShown);
#endif
                // An unreadable file's empty map shows the skeleton until git ends.
                ShowLines(blame.Map.Text.Count > 0 ? blame.Map : null);
                break;
            case ToolContent.Failed failed:
                ShowNotice(DisplayText.Sanitize(failed.Message));
                break;
            case ToolContent.Refused { Kind: ToolRefusal.TooLarge } refused:
                ShowNotice("This file is " + FileListView.FormatSize(refused.Size) + ", over the "
                    + FileListView.FormatLimit(RepoTabSession.FileSizeLimit) + " Histq blames.");
                break;
            case ToolContent.Refused { Kind: ToolRefusal.Binary }:
                ShowNotice("Histq does not show the contents of binary files.");
                break;
            case ToolContent.Refused:
                ShowNotice("Histq doesn't read this path: it is outside the worktree or below a linked folder.");
                break;
            default:
                ShowLines(null);
                break;
        }
    }

    /// <summary>The view is dropped (another tool, the close, the tab): the rows' build stops and the canvas goes. UI
    /// thread.</summary>
    internal void Release()
    {
        _released = true;
        WindowManager.PreferenceChanged -= _onPreference;
        _canvas.Release();
    }

    /// <summary>The code font size changed (write worker): the lines take it on the UI thread.</summary>
    private void OnPreferenceChanged(PrefKey key)
    {
        if (_released || key != PrefKey.CodeFontSize)
            return;
        double size = _manager.Preferences.Get<double>(PrefKey.CodeFontSize);
        _dispatcher.TryEnqueue(() =>
        {
            if (!_released)
                _canvas.CodeFontSize = size;
        });
    }

    private void ShowLines(BlameMap? map)
    {
        _canvas.Show(map);
        _notice.Visibility = Visibility.Collapsed;
        _canvas.Visibility = Visibility.Visible;
    }

    private void ShowNotice(string message)
    {
        _canvas.Show(null);
        _canvas.Visibility = Visibility.Collapsed;
        _notice.Text = message;
        _notice.Visibility = Visibility.Visible;
    }

    /// <summary>Wrap Lines: saved (blameWrapLines), and the rows laid out again at once.</summary>
    private void SetWraps(bool wraps)
    {
        _canvas.Wraps = wraps;
        _ = _manager.SetPreference(PrefKey.BlameWrapLines, wraps);
        ShowWrap();
    }

    /// <summary>The switch on shows the selected fill and the accent colour; its name says what a click does.</summary>
    private void ShowWrap()
    {
        bool on = _canvas.Wraps;
        string name = on ? "Don't Wrap Lines" : "Wrap Lines";
        _wrap.Background = on ? _selectedFill : _none;
        _wrap.Foreground = on ? PaletteResources.Brush("BrandAccentBrush") : PaletteResources.Brush("TabTitleBrush");
        AutomationProperties.SetName(_wrap, name);
        ToolTipService.SetToolTip(_wrap, name);
    }
}
