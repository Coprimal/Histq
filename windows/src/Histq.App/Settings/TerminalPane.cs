// Settings › Terminal (M10 task 5.2), ported from App/Settings/TerminalSettings.swift at ee39bcc: the integrated
// terminal's font, size, cursor, scrollback and bold text ("Display"), its shell ("Shell") and whether a new repo tab
// opens it ("New tabs"). Each change is saved at once (WindowManager.SetPreference); open terminals follow the display
// options at once (TerminalDrawer), the shell applies to terminals started afterwards.
// Windows: the preferences are read off the UI thread behind skeleton cards (M11 task 5.2; a read may wait for a
// preference write); the installed fonts (MonospaceFonts) and the login shell's name fill in when read off the UI
// thread too. "Login shell" is PowerShell 7, else Windows PowerShell (TerminalShell.Resolve); a custom shell is an
// absolute .exe path, saved only when TerminalShell.Validate passes (the Mac's isUsableShell). Bold off also changes
// text already on screen (xterm.js's fontWeightBold, no SGRBoldFilter), and the hint says so. Its rows are tagged with
// the AI chat's catalog ids for SettingsWindow.Reveal, and the rows a chat's Apply can change follow their preference
// while the window is open.
using System.Diagnostics;
using System.Globalization;
using Histq.App.AI.Chat;
using Histq.App.Shell;
using Histq.App.Terminal;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Settings;

internal static partial class SettingsPanes
{
    static partial void CreateTerminal(SettingsWindow window, ref UIElement? pane) => pane = new TerminalPane(window);
}

/// <summary>
/// Settings › Terminal. Skeleton cards show until its values are read, then the groups: the font list holds the default
/// and the saved name until the installed fonts are listed, then those too (a saved name not installed stays listed
/// under its own name, and the terminal draws Cascadia Mono for it). A size or scrollback set by hand is listed beside
/// the offered ones; an unknown cursor shows as Block (what the terminal draws). A value written elsewhere (the AI
/// chat's Apply) shows while the window is open: read on the preference write worker, then set on the UI thread
/// without being written back. UI thread.
/// </summary>
internal sealed class TerminalPane : StackPanel, ISettingsRevealPane
{
    /// <summary>The font sizes offered, in points (TerminalSettings.offeredSizes).</summary>
    internal static readonly IReadOnlyList<double> OfferedSizes = [10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20];

    /// <summary>The scrollback line counts offered (TerminalSettings.offeredScrollbacks).</summary>
    internal static readonly IReadOnlyList<int> OfferedScrollbacks = [1_000, 5_000, 10_000, 50_000];

    /// <summary>The cursors, as stored, and their titles.</summary>
    internal static readonly IReadOnlyList<(string Value, string Title)> Cursors =
        [("block", "Block"), ("underline", "Underline"), ("bar", "Bar")];

    /// <summary>The font row's title for "" (the terminal's own default).</summary>
    internal const string DefaultFontTitle = "Cascadia Mono (default)";

    private const string ShellHintTail = "New terminals use the change; a running shell keeps the one it started with.";
    private const string PathHint = "Press Enter to use the path typed here.";

    private readonly SettingsWindow _window;
    private readonly WindowManager _manager;
    private readonly DispatcherQueue _ui = DispatcherQueue.GetForCurrentThread();
    private readonly Dictionary<string, FrameworkElement> _revealRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FrameworkElement> _revealGroups = new(StringComparer.Ordinal);
    private readonly StackPanel _skeletons = new() { Spacing = SettingsWindow.CardSpacing };
    private readonly StackPanel _content =
        new() { Spacing = SettingsWindow.CardSpacing, Visibility = Visibility.Collapsed };
    private readonly StackPanel _display;
    private readonly ComboBox _font = new() { MinWidth = 200, MaxWidth = 260 };
    private readonly List<string> _fontValues = [];
    private readonly ComboBox _size = new() { MinWidth = 120 };
    private readonly List<double> _sizeValues = [];
    private readonly ComboBox _cursor = new() { MinWidth = 120 };
    private readonly ComboBox _scrollback = new() { MinWidth = 120 };
    private readonly List<int> _scrollbackValues = [];
    private readonly ToggleSwitch _bold = SettingsRows.Switch("Bold text");
    private readonly ComboBox _shellMode = new() { MinWidth = 120 };
    private readonly Border _pathDivider = SettingsRows.Divider();
    private readonly Grid _pathRow;
    private readonly TextBox _path = SettingsRows.Field("Shell path", @"C:\Program Files\Git\bin\bash.exe", 260);
    private readonly Button _choose = SettingsRows.Button("Choose…");
    private readonly TextBlock _shellCaption;
    private readonly TextBlock _pathCaption;
    private readonly ToggleSwitch _openWithNewTab = SettingsRows.Switch("Open terminal with each new tab");

    /// <summary>The installed monospaced families; null until listed.</summary>
    private IReadOnlyList<string>? _installed;
    private string _fontName = (string)PrefKey.TerminalFontName.Default;
    private double _fontSize = (double)PrefKey.TerminalFontSize.Default;
    private int _scrollbackLines = (int)PrefKey.TerminalScrollback.Default;
    private string _shell = (string)PrefKey.TerminalShell.Default;

    /// <summary>"Custom" picked while no custom shell is saved yet: the path row shows, the login shell is still
    /// used.</summary>
    private bool _customPicked;

    /// <summary>Why the last custom path was refused (not saved).</summary>
    private string? _shellError;

    /// <summary>Counts path checks, so only the latest one's answer shows.</summary>
    private int _shellCheck;
    private bool _picking;

    /// <summary>A control is being set from its preference: its change handler writes nothing.</summary>
    private bool _showing;
    private bool _loaded;
    private bool _closed;

    internal TerminalPane(SettingsWindow window)
    {
        _window = window;
        _manager = window.Manager;
        Spacing = SettingsWindow.CardSpacing;
        AutomationProperties.SetName(_font, "Font");
        AutomationProperties.SetName(_size, "Font size");
        AutomationProperties.SetName(_cursor, "Cursor");
        AutomationProperties.SetName(_scrollback, "Scrollback");
        AutomationProperties.SetName(_shellMode, "Shell");
        AutomationProperties.SetName(_choose, "Choose a shell");
        foreach ((string _, string title) in Cursors)
            _cursor.Items.Add(title);
        _shellMode.Items.Add("Login shell");
        _shellMode.Items.Add("Custom");

        _display = SettingsRows.Group("Display", "Open terminals change at once.", out StackPanel rows);
        rows.Children.Add(Tagged("terminal_font", SettingsRows.Row("Font",
            "The monospaced fonts installed on this computer.", _font)));
        rows.Children.Add(SettingsRows.Divider());
        rows.Children.Add(Tagged("terminal_font_size", SettingsRows.Row("Font size", null, _size)));
        rows.Children.Add(SettingsRows.Divider());
        rows.Children.Add(Tagged("terminal_cursor", SettingsRows.Row("Cursor",
            "A program in the shell (vim) may set its own until this changes.", _cursor)));
        rows.Children.Add(SettingsRows.Divider());
        rows.Children.Add(Tagged("terminal_scrollback", SettingsRows.Row("Scrollback",
            "Lines kept above the screen. A smaller value drops the oldest at once.", _scrollback)));
        rows.Children.Add(SettingsRows.Divider());
        rows.Children.Add(Tagged("terminal_bold_text", SettingsRows.Row("Bold text",
            "Off shows bold output in the normal weight, also for text already on screen.", _bold)));

        StackPanel shellGroup = SettingsRows.Group("Shell", null, out StackPanel shellRows);
        shellRows.Children.Add(Tagged("terminal_shell",
            SettingsRows.Row(SettingsRows.Label("Shell", ShellHint(null), out _shellCaption), _shellMode)));
        var pathControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        pathControls.Children.Add(_path);
        pathControls.Children.Add(_choose);
        _pathRow = SettingsRows.Row(SettingsRows.Label("Path", PathHint, out _pathCaption), pathControls);
        shellRows.Children.Add(_pathDivider);
        shellRows.Children.Add(_pathRow);

        StackPanel newTabs = SettingsRows.Group("New tabs", null, out StackPanel newTabRows);
        newTabRows.Children.Add(Tagged("open_terminal_with_each_new_tab", SettingsRows.Row(
            "Open terminal with each new tab",
            "Opens the drawer for each new tab; the shell starts when you click into it, because shell prompts run git "
            + "in the repository. Tabs restored at launch keep theirs closed.", _openWithNewTab)));

        _revealGroups["Display"] = _display;
        _revealGroups["Shell"] = shellGroup;
        _revealGroups["New tabs"] = newTabs;
        AssertTagged();

        _font.SelectionChanged += OnFontChanged;
        _size.SelectionChanged += OnSizeChanged;
        _cursor.SelectionChanged += OnCursorChanged;
        _scrollback.SelectionChanged += OnScrollbackChanged;
        _bold.Toggled += (_, _) => Save(PrefKey.TerminalBoldText, _bold.IsOn);
        _openWithNewTab.Toggled += (_, _) => Save(PrefKey.TerminalOpenWithNewTab, _openWithNewTab.IsOn);
        _shellMode.SelectionChanged += OnShellModeChanged;
        _path.KeyDown += OnPathKeyDown;
        _choose.Click += (_, _) => _ = ChooseAsync();

        // Values written elsewhere (the AI chat's Apply), followed until the window closes.
        Preferences preferences = _manager.Preferences;
        Action<PrefKey> follow = key => OnPreferenceChanged(preferences, key);
        WindowManager.PreferenceChanged += follow;
        window.Closed += (_, _) =>
        {
            _closed = true;
            WindowManager.PreferenceChanged -= follow;
        };

        _skeletons.Children.Add(SettingsRows.SkeletonCard(5));
        _skeletons.Children.Add(SettingsRows.SkeletonCard(1));
        _content.Children.Add(_display);
        _content.Children.Add(shellGroup);
        _content.Children.Add(newTabs);
        Children.Add(_skeletons);
        Children.Add(_content);
        _ = LoadAsync();
        _ = LoadFontsAsync();
        _ = ShowLoginShellAsync();
#if HISTQ_QA
        QaCreated?.Invoke(this);
#endif
    }

    /// <summary>The preferences read off the UI thread.</summary>
    private sealed record Values(
        string Font, double Size, int Scrollback, string Shell, string Cursor, bool Bold, bool OpenWithNewTab);

    /// <summary>Reads the preferences off the UI thread, then shows the groups with their values. Never throws.</summary>
    private async Task LoadAsync()
    {
        Preferences preferences = _manager.Preferences;
        Values values;
        try
        {
            values = await Task.Run(() => new Values(
                preferences.Get<string>(PrefKey.TerminalFontName), preferences.Get<double>(PrefKey.TerminalFontSize),
                preferences.Get<int>(PrefKey.TerminalScrollback), preferences.Get<string>(PrefKey.TerminalShell),
                preferences.Get<string>(PrefKey.TerminalCursor), preferences.Get<bool>(PrefKey.TerminalBoldText),
                preferences.Get<bool>(PrefKey.TerminalOpenWithNewTab)));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("TerminalPane (defaults shown)", error);
            values = new Values(_fontName, _fontSize, _scrollbackLines, _shell, (string)PrefKey.TerminalCursor.Default,
                (bool)PrefKey.TerminalBoldText.Default, (bool)PrefKey.TerminalOpenWithNewTab.Default);
        }

        if (_closed)
            return;
        (_fontName, _fontSize, _scrollbackLines, _shell) = (values.Font, values.Size, values.Scrollback, values.Shell);
        Show(() =>
        {
            FillFonts();
            FillSizes();
            FillScrollbacks();
            _cursor.SelectedIndex = CursorIndex(values.Cursor);
            _bold.IsOn = values.Bold;
            _openWithNewTab.IsOn = values.OpenWithNewTab;
            _path.Text = _shell;
            ShowShell();
        });
        _skeletons.Visibility = Visibility.Collapsed;
        _content.Visibility = Visibility.Visible;
        _loaded = true;
        ContentShown?.Invoke(this, EventArgs.Empty);
    }

    // MARK: Reveal

    public bool IsContentShown => _loaded;

    public event EventHandler? ContentShown;

    public FrameworkElement? RevealRow(string rowId) => _revealRows.GetValueOrDefault(rowId);

    public FrameworkElement? RevealGroup(string title) => _revealGroups.GetValueOrDefault(title);

    /// <summary><paramref name="row"/>, tagged with the catalog id <paramref name="id"/>.</summary>
    private Grid Tagged(string id, Grid row)
    {
        _revealRows[id] = row;
        return row;
    }

    /// <summary>Every Terminal row of the AI chat's catalog has its tag here.</summary>
    [Conditional("DEBUG")]
    private void AssertTagged()
    {
        foreach (string id in AISettingsCatalog.Ids)
        {
            if (AISettingsCatalog.LocationOf(id) is { PaneId: "terminal", RowId: { } rowId })
                Debug.Assert(_revealRows.ContainsKey(rowId), $"TerminalPane: no row tagged {rowId}");
        }
    }

    // MARK: Lists

    /// <summary>The default, the installed fonts, and the saved name when it is not one of them.</summary>
    private void FillFonts()
    {
        List<string> fonts = ["", .. _installed ?? []];
        if (_fontName.Length > 0 && !fonts.Contains(_fontName))
            fonts.Add(_fontName);
        Fill(_font, _fontValues, fonts, _fontName, name => name.Length == 0 ? DefaultFontTitle : name);
    }

    /// <summary>The offered sizes, plus a size set by hand.</summary>
    private void FillSizes()
    {
        IEnumerable<double> sizes = OfferedSizes.Contains(_fontSize) ? OfferedSizes : OfferedSizes.Append(_fontSize).Order();
        Fill(_size, _sizeValues, sizes, _fontSize, size => size.ToString("0.#", CultureInfo.CurrentCulture) + " pt");
    }

    /// <summary>The offered line counts, plus a count set by hand.</summary>
    private void FillScrollbacks()
    {
        IEnumerable<int> counts = OfferedScrollbacks.Contains(_scrollbackLines)
            ? OfferedScrollbacks
            : OfferedScrollbacks.Append(_scrollbackLines).Order();
        Fill(_scrollback, _scrollbackValues, counts, _scrollbackLines,
            count => count.ToString("N0", CultureInfo.CurrentCulture));
    }

    /// <summary>Lists <paramref name="wanted"/> in <paramref name="box"/> (only when the list changed) and selects
    /// <paramref name="selected"/>. Called inside <see cref="Show"/>.</summary>
    private static void Fill<T>(ComboBox box, List<T> values, IEnumerable<T> wanted, T selected, Func<T, string> title)
    {
        List<T> next = [.. wanted];
        if (!next.SequenceEqual(values))
        {
            values.Clear();
            values.AddRange(next);
            box.Items.Clear();
            foreach (T value in next)
                box.Items.Add(title(value));
        }

        box.SelectedIndex = values.IndexOf(selected);
    }

    private static int CursorIndex(string? cursor)
    {
        for (int at = 0; at < Cursors.Count; at++)
        {
            if (string.Equals(Cursors[at].Value, cursor, StringComparison.Ordinal))
                return at;
        }

        return 0;
    }

    /// <summary>The installed fonts, listed off the UI thread, join the font list.</summary>
    private async Task LoadFontsAsync()
    {
        IReadOnlyList<string> fonts = await MonospaceFonts.ListAsync();
        if (_closed)
            return;
        _installed = fonts;
        // Before the values are read, LoadAsync lists them with the saved font.
        if (_loaded)
            Show(FillFonts);
    }

    // MARK: Changes

    private void OnFontChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_showing || _font.SelectedIndex is not (int index and >= 0) || index >= _fontValues.Count)
            return;
        _fontName = _fontValues[index];
        Save(PrefKey.TerminalFontName, _fontName);
    }

    private void OnSizeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_showing || _size.SelectedIndex is not (int index and >= 0) || index >= _sizeValues.Count)
            return;
        _fontSize = _sizeValues[index];
        Save(PrefKey.TerminalFontSize, _fontSize);
    }

    private void OnCursorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_showing && _cursor.SelectedIndex is int index && index >= 0 && index < Cursors.Count)
            Save(PrefKey.TerminalCursor, Cursors[index].Value);
    }

    private void OnScrollbackChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_showing || _scrollback.SelectedIndex is not (int index and >= 0) || index >= _scrollbackValues.Count)
            return;
        _scrollbackLines = _scrollbackValues[index];
        Save(PrefKey.TerminalScrollback, _scrollbackLines);
    }

    /// <summary>Saves a change made here (not one being shown).</summary>
    private void Save<T>(PrefKey key, T value)
    {
        if (!_showing && !_closed)
            _ = _manager.SetPreference(key, value);
    }

    // MARK: Shell

    private bool IsCustom => _shell.Length > 0 || _customPicked;

    /// <summary>The mode, and the path row with its hint or the last refusal, for the custom shell.</summary>
    private void ShowShell()
    {
        Show(() => _shellMode.SelectedIndex = IsCustom ? 1 : 0);
        Visibility pathShown = IsCustom ? Visibility.Visible : Visibility.Collapsed;
        _pathDivider.Visibility = pathShown;
        _pathRow.Visibility = pathShown;
        SettingsRows.SetCaption(_pathCaption, PathHint, _shellError);
    }

    /// <summary>Login shell forgets the custom path (TerminalSettings.setCustom); Custom shows the path row.</summary>
    private void OnShellModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_showing || _shellMode.SelectedIndex is not (int index and >= 0))
            return;
        bool custom = index == 1;
        _shellError = null;
        _shellCheck++;
        _customPicked = custom;
        if (!custom)
        {
            _shell = string.Empty;
            Save(PrefKey.TerminalShell, string.Empty);
        }

        ShowShell();
    }

    private void OnPathKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
            return;
        e.Handled = true;
        _ = UseShellAsync(_path.Text);
    }

    /// <summary>Choose…: a file picker for an <c>.exe</c>, owned by the Settings window; the picked path is used as if
    /// typed.</summary>
    private async Task ChooseAsync()
    {
        if (_picking)
            return;
        _picking = true;
        string? path;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add(".exe");
            // An unpackaged app's picker needs its owner window.
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_window));
            StorageFile? file = await picker.PickSingleFileAsync();
            path = file?.Path;
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: shell picker failed: {error.Message}");
            return;
        }
        finally
        {
            _picking = false;
        }

        if (_closed || string.IsNullOrEmpty(path))
            return;
        _path.Text = path;
        await UseShellAsync(path);
    }

    /// <summary>Saves <paramref name="text"/> (trimmed) only when <see cref="TerminalShell.Validate"/> passes (checked off
    /// the UI thread), so a typo never leaves new terminals on a shell that cannot start; else shows its error and
    /// keeps the saved shell.</summary>
    private async Task UseShellAsync(string text)
    {
        int check = ++_shellCheck;
        string path = text.Trim();
        string? error = await Task.Run(() => TerminalShell.Validate(path, File.Exists));
        if (_closed || check != _shellCheck)
            return;
        _shellError = error is null ? null : DisplayText.Sanitize(error);
        if (error is null)
        {
            _shell = path;
            _path.Text = path;
            Save(PrefKey.TerminalShell, path);
        }

        ShowShell();
    }

    /// <summary>The Shell row's hint, naming the login shell once it is resolved.</summary>
    private static string ShellHint(string? loginShell) =>
        loginShell is null ? ShellHintTail : $"Login shell: {loginShell}. {ShellHintTail}";

    /// <summary>The login shell Resolve picks without a custom path (its file checks off the UI thread), named in the
    /// Shell row's hint.</summary>
    private async Task ShowLoginShellAsync()
    {
        string? name = null;
        try
        {
            name = await Task.Run(() => TerminalShell.Resolve(
                string.Empty, File.Exists, Environment.GetEnvironmentVariable("PATH"),
                Environment.GetEnvironmentVariable("SystemRoot") ?? string.Empty,
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)).Shell?.DisplayName);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("TerminalPane (login shell not named)", error);
        }

        if (!_closed && name is not null)
            _shellCaption.Text = ShellHint(name);
    }

    // MARK: Values written elsewhere

    /// <summary>A preference was written (the write worker): a row's new value is read here, then shown on the UI
    /// thread. The shell is not followed (only this pane writes it; the AI chat cannot).</summary>
    private void OnPreferenceChanged(Preferences preferences, PrefKey key)
    {
        if (_closed)
            return;
        try
        {
            Follow(preferences, key);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("TerminalPane (a changed preference not shown)", error);
        }
    }

    private void Follow(Preferences preferences, PrefKey key)
    {
        switch (key)
        {
            case PrefKey.TerminalFontName:
                string font = preferences.Get<string>(key);
                ShowLater(() =>
                {
                    _fontName = font;
                    FillFonts();
                });
                break;
            case PrefKey.TerminalFontSize:
                double size = preferences.Get<double>(key);
                ShowLater(() =>
                {
                    _fontSize = size;
                    FillSizes();
                });
                break;
            case PrefKey.TerminalCursor:
                string cursor = preferences.Get<string>(key);
                ShowLater(() => _cursor.SelectedIndex = CursorIndex(cursor));
                break;
            case PrefKey.TerminalScrollback:
                int lines = preferences.Get<int>(key);
                ShowLater(() =>
                {
                    _scrollbackLines = lines;
                    FillScrollbacks();
                });
                break;
            case PrefKey.TerminalBoldText:
                bool bold = preferences.Get<bool>(key);
                ShowLater(() => _bold.IsOn = bold);
                break;
            case PrefKey.TerminalOpenWithNewTab:
                bool open = preferences.Get<bool>(key);
                ShowLater(() => _openWithNewTab.IsOn = open);
                break;
        }
    }

    /// <summary>Runs <see cref="Show"/> on the UI thread; ignored until the page is loaded (its load shows the stored
    /// values), as Appearance does.</summary>
    private void ShowLater(Action set) => _ui.TryEnqueue(() =>
    {
        if (_loaded)
            Show(set);
    });

    /// <summary>Sets a control from its preference without its handler writing it back. UI thread.</summary>
    private void Show(Action set)
    {
        if (_closed)
            return;
        bool was = _showing;
        _showing = true;
        try
        {
            set();
        }
        finally
        {
            _showing = was;
        }
    }

#if HISTQ_QA
    /// <summary>QA: a pane was built (UI thread), before it is in the window.</summary>
    internal static event Action<TerminalPane>? QaCreated;

    /// <summary>QA: the installed fonts listed (null until <see cref="MonospaceFonts.ListAsync"/> answered).</summary>
    internal IReadOnlyList<string>? QaFonts => _installed;

    /// <summary>QA: the rows show with their values (the groups visible, each choice selected).</summary>
    internal bool QaRowsShown =>
        _loaded && _content.Visibility == Visibility.Visible && _font.SelectedIndex >= 0 && _size.SelectedIndex >= 0
        && _cursor.SelectedIndex >= 0 && _scrollback.SelectedIndex >= 0 && _shellMode.SelectedIndex >= 0;
#endif
}
