// The palette's File History…, Blame… and Edit File… (and Repository › File History…, Ctrl+Shift+H): a small modal with
// one field that searches the tab's tracked files (Edit File… adds the untracked ones and leaves out what the editor
// never opens). Ported from FileSearchModal.swift at d4ecc67. The card shows in the call of the row or the key, a
// "Reading files…" placeholder in it while the files are read off the UI thread; the best matches show under the field
// as soon as something is typed, ranked as the palette's rows (PaletteModel). Up and Down move the highlight, Enter or
// a click opens the file's history or blame (as its File History and Blame menu items do) or the file editor, and
// closes the modal.
//
// Windows:
// - A Popup over the window like the palette (CommandPalette): it holds the window's DialogGate while it shows and gives
//   it back before the pick runs (leaving an unsaved editor may ask).
// - The file list's rows (one per path, its name and its path) are made on a worker; the Edit filter
//   (RepoTabSession.EditablePaths) reads the status and the submodules the tab handed out, captured in the opening's
//   call. A pick of a path that is not safe (RepoPath.IsSafe) does nothing, as the file menus' items are off for one.
// - The placeholder's spinner fades in after SpinnerDelay (PrUi.SetSpinner). A tab switch closes the modal.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Histq.App.Hosting;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Palette;

/// <summary>What a pick in <see cref="FileSearchModal"/> opens.</summary>
internal enum FileSearchMode
{
    /// <summary>File History…: the file's history from HEAD.</summary>
    History,

    /// <summary>Blame…: the file's blame at the working tree.</summary>
    Blame,

    /// <summary>Edit File…: the working tree's file in the file editor.</summary>
    Edit,
}

/// <summary>The file search over one window. Made and shown by <see cref="Show"/> in the row's or the key's call. UI
/// thread.</summary>
internal sealed partial class FileSearchModal : Grid
{
    private const double CardWidth = 520;
    private const double ListHeight = 260;
    private const double TopMargin = 48;

    private static readonly ConditionalWeakTable<MainWindow, FileSearchModal> OpenModals = new();

    private readonly MainWindow _window;
    private readonly XamlRoot _root;
    private readonly RepoTabSession _session;
    private readonly FileSearchMode _mode;
    private readonly Popup _popup;
    private readonly TextBox _search;
    private readonly Grid _results;
    private readonly PaletteList _list;
    private readonly TextBlock _message;
    private readonly StackPanel _placeholder;
    private readonly ProgressRing _spinner;
    private readonly CancellationTokenSource _cancel = new();
    private readonly FrameworkElement? _restoreFocus;
    private readonly long _openedAt = Stopwatch.GetTimestamp();

    /// <summary>The files ranked for the query; null until they are read.</summary>
    private PaletteModel? _files;
    private string? _loadError;

    /// <summary>The ranked rows the list shows now.</summary>
    private IReadOnlyList<PaletteItem>? _shownRows;
    private bool _closed;
    private bool _holdsGate;

    private FileSearchModal(MainWindow window, XamlRoot root, RepoTabSession session, FileSearchMode mode)
    {
        _window = window;
        _root = root;
        _session = session;
        _mode = mode;
        Background = new SolidColorBrush(PaletteResources.Color("ScrimColor"));
        TabFocusNavigation = KeyboardNavigationMode.Cycle;
        PointerPressed += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, this))
                Close(restoreFocus: true);
        };

        var card = new Border
        {
            Width = CardWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, PaletteResources.Double("TitleBarHeight") + PaletteResources.Double("CommandBarHeight")
                + TopMargin, 0, 0),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            BorderBrush = PaletteResources.Brush("RaisedRimBrush"),
            Background = new SolidColorBrush(PaletteResources.Color("SheetCardOpaqueColor")),
        };
        AutomationProperties.SetName(card, Title(mode));
        var layout = new StackPanel { Spacing = 10, Padding = new Thickness(16, 14, 16, 16) };

        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        header.Children.Add(new FontIcon { Glyph = Glyph(mode), FontSize = 16, VerticalAlignment = VerticalAlignment.Center });
        var heading = new TextBlock { Text = Title(mode), FontSize = 15, FontWeight = FontWeights.SemiBold };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        header.Children.Add(heading);
        layout.Children.Add(header);
        string repo = DisplayText.Sanitize(PathFlavor.Host.LastComponent(session.WorktreeRoot));
        layout.Children.Add(new TextBlock
        {
            Text = mode == FileSearchMode.Edit
                ? $"Type the name of a text file of {repo} to edit."
                : $"Type a file name of {repo}.",
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        });

        _search = CommandPalette.SearchBox("Search files", "File");
        layout.Children.Add(_search);

        _results = new Grid
        {
            Height = ListHeight,
            CornerRadius = new CornerRadius(14),
            Background = PaletteResources.Brush("SheetCardBrush"),
            BorderBrush = PaletteResources.Brush("SheetCardBorderBrush"),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
        };
        _list = new PaletteList(sections: false, Activate);
        AutomationProperties.SetName(_list.View, "Files");
        _results.Children.Add(_list.View);
        _message = CommandPalette.Message("");
        _results.Children.Add(_message);
        _spinner = PrUi.Spinner();
        AutomationProperties.SetName(_spinner, "Reading files");
        _placeholder = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _placeholder.Children.Add(_spinner);
        TextBlock reading = CommandPalette.Message("Reading files…");
        reading.Visibility = Visibility.Visible;
        _placeholder.Children.Add(reading);
        _results.Children.Add(_placeholder);
        layout.Children.Add(_results);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Button cancel = PrUi.TextButton("Cancel");
        cancel.Click += (_, _) => Close(restoreFocus: true);
        footer.Children.Add(cancel);
        layout.Children.Add(footer);
        card.Child = layout;
        Children.Add(card);

        _search.TextChanged += (_, _) =>
        {
            if (_files is { } files)
                files.Query = _search.Text;
            Draw();
        };
        _search.PreviewKeyDown += OnSearchKeyDown;
        // Escape closes it wherever the focus is in the card (a row, Cancel).
        PreviewKeyDown += (_, e) =>
        {
            if (_closed || e.Key != VirtualKey.Escape || e.KeyStatus.WasKeyDown)
                return;
            e.Handled = true;
            Close(restoreFocus: true);
        };
        Loaded += (_, _) =>
        {
            if (!_closed)
                _search.Focus(FocusState.Programmatic);
        };

        _restoreFocus = FocusManager.GetFocusedElement(root) as FrameworkElement;
        _popup = new Popup { Child = this, XamlRoot = root, IsLightDismissEnabled = false };
        _root.Changed += OnRootChanged;
        _window.SelectedSessionChanged += OnSessionChanged;
        _window.Closed += OnWindowClosed;
        Resize();
        Draw();
    }

    internal static string Title(FileSearchMode mode) => mode switch
    {
        FileSearchMode.History => "File History",
        FileSearchMode.Blame => "Blame",
        _ => "Edit File",
    };

    /// <summary>The mode's Segoe Fluent Icons glyph (History, Contact, Edit).</summary>
    internal static string Glyph(FileSearchMode mode) => mode switch
    {
        FileSearchMode.History => "",
        FileSearchMode.Blame => "",
        _ => "",
    };

    /// <summary>The modal open in <paramref name="window"/>; null when none.</summary>
    internal static FileSearchModal? Of(MainWindow window) =>
        OpenModals.TryGetValue(window, out FileSearchModal? modal) && !modal._closed ? modal : null;

    /// <summary>Opens the file search of <paramref name="session"/> (the window's shown repo tab) in
    /// <paramref name="mode"/> over <paramref name="window"/> in this call and starts reading the files; null while a
    /// dialog is up in the window.</summary>
    internal static FileSearchModal? Show(MainWindow window, RepoTabSession session, FileSearchMode mode)
    {
        if (window.Content?.XamlRoot is not { } root || !ReferenceEquals(window.SelectedSession, session)
            || Accelerators.DialogUp(root) || !DialogGate.TryEnter(root))
            return null;
        var modal = new FileSearchModal(window, root, session, mode) { _holdsGate = true };
        OpenModals.AddOrUpdate(window, modal);
        modal._popup.IsOpen = true;
        // What the Edit filter reads, as the tab handed it out (UI thread).
        WorkingStatus? status = mode == FileSearchMode.Edit ? session.ShownStatus : null;
        IReadOnlyList<Submodule>? submodules = mode == FileSearchMode.Edit ? session.Submodules : null;
        _ = modal.LoadAsync(status, submodules);
#if HISTQ_QA
        QaOpened?.Invoke(modal);
#endif
        return modal;
    }

    /// <summary>Reads the files off the UI thread, makes their rows there too, then ranks them for what is typed by
    /// then. UI thread (the awaits resume there).</summary>
    private async Task LoadAsync(WorkingStatus? status, IReadOnlyList<Submodule>? submodules)
    {
        CancellationToken ct = _cancel.Token;
        try
        {
            RepoTabSession session = _session;
            FileSearchMode mode = _mode;
            PaletteSnapshot snapshot = await Task.Run(async () =>
            {
                IReadOnlyList<string> tracked = await session.ReadTrackedFilesAsync(ct).ConfigureAwait(false);
                IReadOnlyList<string> paths = mode == FileSearchMode.Edit
                    ? RepoTabSession.EditablePaths(tracked, status, submodules)
                    : tracked;
                string glyph = "";
                var items = new List<PaletteItem>(paths.Count);
                foreach (string path in paths)
                {
                    string name = path[(path.LastIndexOf('/') + 1)..];
                    items.Add(new PaletteItem(items.Count, name, path, PaletteSection.Files, glyph, true, () => Open(path)));
                }

                return PaletteSnapshot.Of(items);
            }, ct);
            if (_closed)
                return;
            LoadMs = Stopwatch.GetElapsedTime(_openedAt).TotalMilliseconds;
            FileCount = snapshot.Items.Count;
            _files = new PaletteModel([], Task.FromResult(snapshot), _search.Text);
            _files.Changed += Draw;
            Draw();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _closed)
        {
        }
        catch (Exception error)
        {
            if (_closed)
                return;
            _loadError = error is GitError or InvalidOperationException
                ? DisplayText.Sanitize(error.Message, 300)
                : "The files could not be read.";
            if (error is not (GitError or InvalidOperationException or OperationCanceledException))
                CrashLog.Recovered("File search (files not read)", error);
            Draw();
        }
    }

    /// <summary>The ms from the opening to the files' rows made (INFO); null until then.</summary>
    internal double? LoadMs { get; private set; }

    /// <summary>The files listed; null until read.</summary>
    internal int? FileCount { get; private set; }

    /// <summary>The pick: the modal closes first (leaving the editor's unsaved text may ask), then the file's history
    /// or blame opens in the graph's place, or the file in the editor. UI thread.</summary>
    private void Open(string path)
    {
        if (!RepoPath.IsSafe(path))
            return;
        switch (_mode)
        {
            case FileSearchMode.History when _session.HasRows:
                _session.SelectTool(new RepoTool.History(path, null, Follow: false));
                break;
            case FileSearchMode.Blame when _session.HasRows:
                _session.SelectTool(new RepoTool.Blame(path, null));
                break;
            case FileSearchMode.Edit:
                _session.OpenEditorFor(path);
                break;
        }
    }

    /// <summary>Enter or a click: refuses a row left over from an older query; else the modal closes, giving the focus
    /// back (the editor or a confirmation the pick opens takes it when it shows), and the pick runs.</summary>
    private void Activate(PaletteItem item)
    {
        if (_closed || _search.Text.Length == 0 || _files?.ActionFor(item) is not { } action)
            return;
        Close(restoreFocus: true);
        try
        {
            action();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("File search pick (not opened)", error);
        }
    }

    /// <summary>The results under the field once something is typed: the placeholder until the files are read, the
    /// failure, "No matching files", or the ranked files.</summary>
    private void Draw()
    {
        if (_closed)
            return;
        bool typed = _search.Text.Length > 0;
        _results.Visibility = typed ? Visibility.Visible : Visibility.Collapsed;
        bool loading = _files is null && _loadError is null;
        _placeholder.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        PrUi.SetSpinner(_spinner, typed && loading);
        string? message = _loadError ?? (_files is { ShowsNoMatches: true } ? "No matching files" : null);
        _message.Text = message ?? "";
        _message.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        bool rows = _files is not null && message is null;
        _list.View.Visibility = rows ? Visibility.Visible : Visibility.Collapsed;
        // Only new rows are put in the list: a key whose rank is not in yet keeps the rows and the highlight.
        if (rows && !ReferenceEquals(_shownRows, _files!.Ranked))
        {
            _shownRows = _files.Ranked;
            _list.Show(_shownRows);
        }
    }

    internal void Close(bool restoreFocus)
    {
        if (_closed)
            return;
        _closed = true;
        _cancel.Cancel();
        _files?.Cancel();
        if (_files is not null)
            _files.Changed -= Draw;
        PrUi.SetSpinner(_spinner, false);
        _root.Changed -= OnRootChanged;
        _window.SelectedSessionChanged -= OnSessionChanged;
        _window.Closed -= OnWindowClosed;
        OpenModals.Remove(_window);
        _popup.IsOpen = false;
        _popup.Child = null;
        if (_holdsGate)
        {
            _holdsGate = false;
            DialogGate.Exit(_root);
        }

        if (restoreFocus && _restoreFocus is { IsLoaded: true } element && ReferenceEquals(element.XamlRoot, _root))
            element.Focus(FocusState.Programmatic);
    }

    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_closed || Accelerators.MayBeShortcut(e.Key))
            return;
        switch (e.Key)
        {
            case VirtualKey.Up:
                _list.Move(-1);
                break;
            case VirtualKey.Down:
                _list.Move(1);
                break;
            case VirtualKey.Enter:
                if (!e.KeyStatus.WasKeyDown && _list.Selected is { } item)
                    Activate(item);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OnSessionChanged(RepoTabSession? session) => Close(restoreFocus: false);

    private void OnWindowClosed(object sender, WindowEventArgs args) => Close(restoreFocus: false);

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Resize();

    private void Resize()
    {
        Width = _root.Size.Width;
        Height = _root.Size.Height;
    }

#if HISTQ_QA
    /// <summary>QA: a modal was shown (the probe follows it).</summary>
    internal static Action<FileSearchModal>? QaOpened;

    internal PaletteModel? QaFiles => _files;

    internal PaletteList QaList => _list;

    internal string? QaLoadError => _loadError;

    /// <summary>QA: the "Reading files…" placeholder is in the card now (shown once something is typed).</summary>
    internal bool QaPlaceholderPlaced => _placeholder.Visibility == Visibility.Visible;

    /// <summary>QA: <paramref name="text"/> in the field, as typing puts it there, and its query started in this call
    /// (TextChanged, raised later, then finds it current).</summary>
    internal void QaType(string text)
    {
        _search.Text = text;
        _search.SelectionStart = text.Length;
        if (_files is { } files)
            files.Query = text;
        Draw();
    }
#endif
}
