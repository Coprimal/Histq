// Settings › Appearance (M11 task 5.2), ported from App/Settings/AppearanceSettings.swift at d4ecc67: where the tabs
// show and their default icon and icon color ("Tabs"), the layout preset and the card borders ("Panels"), the commit
// avatars ("Avatars", from General, where Windows had it since M8), the commit list's date format, row height, text
// size, commit order, lane colors and the other worktrees' fading ("Commit list"), the graph's text columns ("Graph
// columns"), the file lists' layout and file sizes ("File lists"), the WIP panel's order ("WIP panel"), and the diffs'
// default view, whitespace, code font size and wrapping ("Diff"), and the sidebar's sections ("Sidebar": each section's
// switch and, inside its tab, Move Up / Move Down, followed by every open sidebar at once through
// WindowManager.SetSidebarSections). No theme choice: Histq is dark only.
// Windows: the values an open window holds are written through its WindowManager setter: the layout
// (SetLayoutPreset, only a change, as the Mac's LayoutPreset.choose), the tab position (SetTabPosition), the row
// height (SetRowDensity), the lane colors (SetLaneColors), the avatars (SetAvatarMode) and the graph columns
// (SetGraphColumns), which every window follows at once, and the date format (SetDateFormat) and the other worktrees'
// fading (SetFadeOtherWorktrees), which the tabs, panels and dialogs made afterwards take; the others through WindowManager.SetPreference, read where they are used. The default tab icon
// takes one emoji typed in its field (Windows' emoji panel, Win+., puts one there) or an uploaded image picked from
// the icon library under it (the Mac's IconLibraryPicker); the last one set wins. "Author emojis" (Avatars) lists the
// emojis kept for authors, each edited through Set Author Emoji…'s dialog (AuthorEmojiDialog), and adds one for an
// email. Its rows are tagged with the AI chat's catalog ids for
// SettingsWindow.Reveal, and follow their preference while the window is open.
using System.Diagnostics;
using System.Globalization;
using Histq.App.AI.Chat;
using Histq.App.Graph;
using Histq.App.Shell;
using Histq.App.Shell.Tabs;
using Histq.App.Sidebar;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Settings;

internal static partial class SettingsPanes
{
    static partial void CreateAppearance(SettingsWindow window, ref UIElement? pane) =>
        pane = new AppearancePane(window);
}

/// <summary>
/// Settings › Appearance. The stored values are read off the UI thread (a read may wait for a preference write), the
/// values an open window holds (tab position, layout, avatars, the graphs' look, graph columns) on it: skeleton
/// cards show until they are, then the groups with their controls set, and only then are the controls followed, so
/// showing a value never writes it back. A stored value the app reads as another one (an unknown row height is
/// Regular) shows as that one and is left as it is; a date format or code font size set by hand selects nothing. A
/// value written elsewhere (the View menu, a graph's column menu, the AI chat's Apply) shows while the window is open:
/// read on the preference write worker, then set on the UI thread without being written back. UI thread.
/// </summary>
internal sealed class AppearancePane : StackPanel, ISettingsRevealPane
{
    internal static readonly IReadOnlyList<(string Value, string Title)> TabPositionOptions =
        [("top", "Top"), ("left", "Left")];

    internal static readonly IReadOnlyList<(string Value, string Title)> Layouts =
        [("classic", "Classic"), ("stacked", "Stacked"), ("columns", "Columns"), ("focus", "Focus")];

    /// <summary>"default" (-1, the tab's text color), then the lane colors by name, stored as their index.</summary>
    internal static readonly IReadOnlyList<(string Value, string Title)> IconColors =
    [
        ("default", "Default"),
        .. Enumerable.Range(0, TabColors.LaneCount)
            .Select(index => (TabColors.LaneName(index).ToLowerInvariant(), TabColors.LaneName(index))),
    ];

    /// <summary>The date formats offered, the shortest (the default, 24 h) first
    /// (AppearanceSettings.dateFormats).</summary>
    internal static readonly IReadOnlyList<string> DateFormats =
    [
        "MM/dd/yy @ HH:mm", "MM/dd/yyyy @ h:mm a", "dd/MM/yyyy HH:mm", "yyyy-MM-dd HH:mm", "MMM d, yyyy h:mm a",
        "d MMM yyyy HH:mm",
    ];

    internal static readonly IReadOnlyList<(string Value, string Title)> RowDensities =
        [("compact", "Compact"), ("regular", "Regular"), ("comfortable", "Comfortable")];

    internal static readonly IReadOnlyList<(string Value, string Title)> TextSizes =
        [("small", "Small"), ("regular", "Regular"), ("large", "Large")];

    internal static readonly IReadOnlyList<(string Value, string Title)> CommitOrders =
        [("date", "By date"), ("branch", "By branch")];

    internal static readonly IReadOnlyList<(string Value, string Title)> LaneColorOptions =
        [("vivid", "Vivid"), ("gradient", "Gradient")];

    internal static readonly IReadOnlyList<(string Value, string Title)> FileListModes =
        [("tree", "Tree"), ("path", "Flat")];

    internal static readonly IReadOnlyList<(string Value, string Title)> CommitBoxPositions =
        [("top", "Top"), ("bottom", "Bottom")];

    internal static readonly IReadOnlyList<(string Value, string Title)> StagedPositions =
        [("above", "Above"), ("below", "Below")];

    internal static readonly IReadOnlyList<(string Value, string Title)> DiffViews =
        [.. Enum.GetValues<DiffMode>().Select(mode => (DiffModes.Name(mode), DiffModes.Title(mode)))];

    /// <summary>The code font sizes offered, in points (AppearanceSettings.codeFontSizes).</summary>
    internal static readonly IReadOnlyList<double> CodeFontSizes = [11, 12, 13, 14, 16];

    /// <summary>A row bound to one preference: its value read from the preferences off the UI thread
    /// (<paramref name="Read"/>) or, for a value an open window holds, from the WindowManager on the UI thread
    /// (<paramref name="Live"/>), and shown (UI thread).</summary>
    private sealed record Binding(
        PrefKey Key, Func<Preferences, object>? Read, Func<object>? Live, Action<object> Show);

    private readonly WindowManager _manager;
    private readonly StackPanel _skeletons = new() { Spacing = SettingsWindow.CardSpacing };
    private readonly StackPanel _content =
        new() { Spacing = SettingsWindow.CardSpacing, Visibility = Visibility.Collapsed };
    private readonly List<Binding> _bindings = [];
    private readonly List<Action> _follow = [];
    private readonly TextBox _emoji = SettingsRows.Field("Default tab icon", "None", 64);
    private readonly IconLibraryPicker _picker = new();
    private readonly StackPanel _sidebarRows = new();
    private readonly StackPanel _authorRows = new();
    private readonly TextBox _authorEmail = SettingsRows.Field("Author email", "name@example.com", 200);
    private readonly Button _authorAdd = SettingsRows.Button("Add…");
    private readonly FontIcon _avatarNoteIcon = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Top };
    private readonly DispatcherQueue _ui = DispatcherQueue.GetForCurrentThread();
    private readonly Dictionary<string, FrameworkElement> _revealRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FrameworkElement> _revealGroups = new(StringComparer.Ordinal);
    private ComboBox? _iconColor;

    /// <summary>The sections the Sidebar rows were last built for, and the author emojis the list shows.</summary>
    private SidebarSections? _sidebarShown;
    private IReadOnlyDictionary<string, string>? _authorsShown;

    /// <summary>The default tab icon as stored (an emoji, an image's reference or "").</summary>
    private string _tabEmoji = string.Empty;

    /// <summary>The default tab icon field's text as last set here: TextChanged comes after the set, so this text is not
    /// a change of the user's.</summary>
    private string _emojiShown = string.Empty;

    /// <summary>A control is being set from its preference: its change handler writes nothing.</summary>
    private bool _showing;
    private bool _loaded;
    private bool _closed;

    internal AppearancePane(SettingsWindow window)
    {
        _manager = window.Manager;
        Spacing = SettingsWindow.CardSpacing;
        WindowManager manager = _manager;

        StackPanel tabs = Group("Tabs", out StackPanel rows);
        Choice(rows, "tab_position", "Tab position", "Top: a strip in the title bar. Left: a column beside the panels.",
            PrefKey.TabPosition, TabPositionOptions, null,
            value => manager.SetTabPosition(value == "left" ? TabPosition.Left : TabPosition.Top),
            live: () => manager.CurrentTabPosition == TabPosition.Left ? "left" : "top");
        DefaultTabIcon(rows);
        _iconColor = Choice(rows, "default_icon_color", "Default icon color",
            "The book's color on tabs without their own. Default: the tab's text color. Applies to tabs opened "
            + "afterwards.", PrefKey.DefaultTabIconColor,
            IconColors, preferences => IconColorName(preferences.Get<int>(PrefKey.DefaultTabIconColor)),
            value => Save(PrefKey.DefaultTabIconColor, IconColorIndex(value)));

        StackPanel panels = Group("Panels", out rows);
        Choice(rows, "panel_layout", "Layout",
            "Stacked: a file opens under the graph. Columns: a file opens in a 4th column. Focus: the sidebar and "
            + "detail panel hide.", PrefKey.LayoutPreset, Layouts, null,
            value =>
            {
                LayoutPreset preset = LayoutPreset.Resolve(value);
                if (preset != manager.CurrentLayoutPreset)
                    manager.SetLayoutPreset(preset);
            },
            live: () => manager.CurrentLayoutPreset.RawValue);
        Toggle(rows, "card_borders", "Card borders", "A thin light edge around each card.", PrefKey.CardBorders);

        StackPanel avatars = Group("Avatars", out rows);
        Choice(rows, "commit_avatars", "Commit avatars",
            "Generated: a pattern from each author's email, drawn on this computer. Colored: the initials on a soft color "
            + "of each author's own.", PrefKey.AvatarMode,
            [.. AvatarModes.Offered.Select(mode => (AvatarModes.Name(mode), AvatarTitle(mode)))], null,
            value => manager.SetAvatarMode(value), shown: value => ShowAvatarNote(AvatarModes.Parse(value)),
            live: () => AvatarModes.Name(AvatarModes.Parse(manager.GraphLook.AvatarMode)));
        rows.Children.Add(SettingsRows.Divider());
        rows.Children.Add(AvatarNote());
        AuthorEmojis(rows);

        StackPanel commitList = Group("Commit list", out rows);
        Choice(rows, "date_format", "Date format", "The commit list's Date column.", PrefKey.DateFormat,
            [.. DateFormats.Select(format => (format, DateSample(format)))],
            null, value => manager.SetDateFormat(value), fallback: -1, live: () => manager.GraphLook.DateFormat);
        Choice(rows, "row_height", "Row height", "Compact fits more commits on screen.", PrefKey.RowDensity,
            RowDensities, null, value => manager.SetRowDensity(value), fallback: 1,
            live: () => manager.GraphLook.RowDensity);
        Choice(rows, "text_size", "Text size", "The graph, sidebar and file lists. Separate from row height.",
            PrefKey.TextSize, TextSizes, preferences => preferences.Get<string>(PrefKey.TextSize),
            value => Save(PrefKey.TextSize, value), fallback: 1);
        Choice(rows, "commit_order", "Commit order",
            "By date: newest first across branches. By branch: each branch's commits stay together. Applies to tabs "
            + "opened afterwards.", PrefKey.CommitOrder,
            CommitOrders, preferences => preferences.Get<string>(PrefKey.CommitOrder),
            value => Save(PrefKey.CommitOrder, value));
        Choice(rows, "lane_colors", "Lane colors",
            "Vivid: each branch keeps a color far from its neighbours'. Gradient: the lanes run through the rainbow, "
            + "column by column.", PrefKey.LaneColors, LaneColorOptions, null, value => manager.SetLaneColors(value),
            live: () => manager.GraphLook.Gradient ? "gradient" : "vivid");
        Switch(rows, "fade_other_worktrees", "Fade other worktrees",
            "Their branches fade from where they fork off this tab's history. Selecting one of their commits or WIP rows "
            + "lights that worktree and fades the others, this one too.", PrefKey.GraphFadeOtherWorktrees, null,
            () => manager.GraphLook.FadeOtherWorktrees, manager.SetFadeOtherWorktrees);

        StackPanel sidebar = Group("Sidebar", out rows, "A tab with no section left goes away, except Branches.");
        // The reveal lands on this small caption: the list below it (rebuilt on a change) is taller than a window.
        TextBlock sidebarCaption = SettingsRows.Caption("Order and visibility");
        sidebarCaption.Margin = new Thickness(0, 0, 0, 6);
        _revealRows["sidebar_section_order"] = sidebarCaption;
        _revealRows["hidden_sidebar_sections"] = sidebarCaption;
        rows.Children.Add(sidebarCaption);
        rows.Children.Add(_sidebarRows);
        ShowSidebarRows();

        StackPanel columns = Group("Graph columns", out rows, "Branch / Tag and Graph always show.");
        Column(rows, "commit_message_column", "Commit message", PrefKey.GraphShowMessage, GraphColumn.Message);
        Column(rows, "author_column", "Author", PrefKey.GraphShowAuthor, GraphColumn.Author);
        Column(rows, "time_column", "Time", PrefKey.GraphShowDate, GraphColumn.Date);

        StackPanel fileLists = Group("File lists", out rows);
        Choice(rows, "file_list_layout", "Layout",
            "Tree: files under their folders. Flat: one row per file. For every list; each list's header switches only "
            + "that list.", PrefKey.FileListMode, FileListModes,
            preferences => preferences.Get<string>(PrefKey.FileListMode), value => Save(PrefKey.FileListMode, value));
        Toggle(rows, "file_sizes", "File sizes", "In the Unstaged card: yellow from 1 MB, red from 10 MB.",
            PrefKey.ShowFileSizes);

        StackPanel wip = Group("WIP panel", out rows);
        Choice(rows, "commit_box", "Commit box", "Above or under the file cards.", PrefKey.CommitBoxPosition,
            CommitBoxPositions, preferences => preferences.Get<string>(PrefKey.CommitBoxPosition),
            value => Save(PrefKey.CommitBoxPosition, value), fallback: 1);
        Choice(rows, "staged_card", "Staged",
            "The Staged card, above or below Unstaged; also in another worktree's changes.", PrefKey.StagedPosition,
            StagedPositions, preferences => preferences.Get<string>(PrefKey.StagedPosition),
            value => Save(PrefKey.StagedPosition, value), fallback: 1);

        StackPanel diff = Group("Diff", out rows);
        Choice(rows, "diff_default_view", "Default view",
            "Where a newly opened repository's diffs start. Split: old and new side by side.", PrefKey.DiffDefaultMode,
            DiffViews, preferences => DiffModes.Name(DiffModes.Parse(preferences.Get<string>(PrefKey.DiffDefaultMode))),
            value => Save(PrefKey.DiffDefaultMode, value));
        Toggle(rows, "ignore_whitespace", "Ignore whitespace", "Line staging is off while whitespace is ignored.",
            PrefKey.DiffIgnoreWhitespace);
        Choice(rows, "code_font_size", "Code font size", "The diff, the file editor, Blame and the conflict editor.",
            PrefKey.CodeFontSize, [.. CodeFontSizes.Select(size => (Number(size), Number(size) + " pt"))],
            preferences => Number(preferences.Get<double>(PrefKey.CodeFontSize)),
            value => Save(PrefKey.CodeFontSize, double.Parse(value, CultureInfo.InvariantCulture)), fallback: -1);
        Toggle(rows, "wrap_long_lines", "Wrap long lines", null, PrefKey.DiffWrapLines);

        AssertTagged();

        // Values written elsewhere (the View menu, a graph's column menu, the AI chat's Apply), followed until the
        // window closes.
        Preferences preferences = _manager.Preferences;
        Action<PrefKey> follow = key => OnPreferenceChanged(preferences, key);
        WindowManager.PreferenceChanged += follow;
        // The sections and the author emojis change only here (and Set Author Emoji…): their lists follow the manager.
        EventHandler sections = (_, _) => ShowSidebarRows();
        EventHandler authors = (_, _) => ShowAuthorRows();
        _manager.SidebarSectionsChanged += sections;
        _manager.GraphLookChanged += authors;
        window.Closed += (_, _) =>
        {
            _closed = true;
            WindowManager.PreferenceChanged -= follow;
            _manager.SidebarSectionsChanged -= sections;
            _manager.GraphLookChanged -= authors;
            _picker.Detach();
        };

        _skeletons.Children.Add(SettingsRows.SkeletonCard(3));
        _skeletons.Children.Add(SettingsRows.SkeletonCard(2));
        _skeletons.Children.Add(SettingsRows.SkeletonCard(4));
        foreach (StackPanel group in (StackPanel[])[tabs, panels, avatars, commitList, sidebar, columns, fileLists, wip, diff])
            _content.Children.Add(group);
        Children.Add(_skeletons);
        Children.Add(_content);
        _ = LoadAsync();
    }

    /// <summary>Reads every row's value off the UI thread, shows them, then follows the controls. Never throws.</summary>
    private async Task LoadAsync()
    {
        Preferences preferences = _manager.Preferences;
        object?[]? values = null;
        try
        {
            values = await Task.Run(() => _bindings.Select(binding => binding.Read?.Invoke(preferences)).ToArray());
        }
        catch (Exception error)
        {
            CrashLog.Recovered("AppearancePane (values not read)", error);
        }

        if (_closed)
            return;
        if (values is not null)
        {
            Show(() =>
            {
                for (int at = 0; at < values.Length; at++)
                {
                    if ((_bindings[at].Live?.Invoke() ?? values[at]) is { } value)
                        _bindings[at].Show(value);
                }
            });
        }

        foreach (Action follow in _follow)
            follow();
        _skeletons.Visibility = Visibility.Collapsed;
        _content.Visibility = Visibility.Visible;
        _loaded = true;
        ContentShown?.Invoke(this, EventArgs.Empty);
    }

    // MARK: Rows

    /// <summary>A group titled <paramref name="title"/>, known to the reveal.</summary>
    private StackPanel Group(string title, out StackPanel rows, string? description = null)
    {
        StackPanel group = SettingsRows.Group(title, description, out rows);
        _revealGroups[title] = group;
        return group;
    }

    /// <summary>Adds <paramref name="row"/> to <paramref name="rows"/> (after a divider when it is not the first),
    /// tagged with the catalog id <paramref name="id"/>.</summary>
    private void Add(StackPanel rows, string id, Grid row)
    {
        if (rows.Children.Count > 0)
            rows.Children.Add(SettingsRows.Divider());
        _revealRows[id] = row;
        rows.Children.Add(row);
    }

    /// <summary>A choice of <paramref name="options"/>: <paramref name="read"/> gives the stored value (off the UI
    /// thread), or <paramref name="live"/> the value an open window holds (UI thread); an unknown one shows as the
    /// option at <paramref name="fallback"/> (-1: none). A pick runs <paramref name="write"/>, then
    /// <paramref name="shown"/>, which also runs whenever a value shows.</summary>
    private ComboBox Choice(StackPanel rows, string id, string title, string? hint, PrefKey key,
        IReadOnlyList<(string Value, string Title)> options, Func<Preferences, string?>? read, Action<string> write,
        int fallback = 0, Action<string>? shown = null, Func<string>? live = null)
    {
        var box = new ComboBox { MinWidth = 120 };
        AutomationProperties.SetName(box, title);
        foreach ((string _, string optionTitle) in options)
            box.Items.Add(optionTitle);
        Add(rows, id, SettingsRows.Row(title, hint, box));
        Func<Preferences, object>? stored = read is null ? null : preferences => read(preferences) ?? string.Empty;
        _bindings.Add(new Binding(key, stored, live, value =>
        {
            box.SelectedIndex = GeneralFetchPane.IndexOf(options, (string)value, fallback);
            shown?.Invoke((string)value);
        }));
        _follow.Add(() => box.SelectionChanged += (_, _) =>
        {
            if (_showing || _closed || box.SelectedIndex is not (int index and >= 0) || index >= options.Count)
                return;
            write(options[index].Value);
            shown?.Invoke(options[index].Value);
        });
        return box;
    }

    /// <summary>A switch stored as a bool under <paramref name="key"/>, read and written as is.</summary>
    private void Toggle(StackPanel rows, string id, string title, string? hint, PrefKey key) =>
        Switch(rows, id, title, hint, key, preferences => preferences.Get<bool>(key), null, on => Save(key, on));

    /// <summary>A graph column's switch: read from and written through the windows' graph columns, so every graph
    /// shows or hides it at once.</summary>
    private void Column(StackPanel rows, string id, string title, PrefKey key, GraphColumn column)
    {
        WindowManager manager = _manager;
        Switch(rows, id, title, null, key, null, () => column switch
        {
            GraphColumn.Message => manager.GraphColumns.ShowMessage,
            GraphColumn.Author => manager.GraphColumns.ShowAuthor,
            _ => manager.GraphColumns.ShowDate,
        }, on => manager.SetGraphColumns(manager.GraphColumns.Showing(column, on)));
    }

    /// <summary>A switch: <paramref name="read"/> off the UI thread, or <paramref name="live"/> on it (as
    /// <see cref="Choice"/>).</summary>
    private void Switch(StackPanel rows, string id, string title, string? hint, PrefKey key,
        Func<Preferences, bool>? read, Func<bool>? live, Action<bool> write)
    {
        ToggleSwitch toggle = SettingsRows.Switch(title);
        Add(rows, id, SettingsRows.Row(title, hint, toggle));
        _bindings.Add(new Binding(key, read is null ? null : preferences => read(preferences),
            live is null ? null : () => live(), value => toggle.IsOn = (bool)value));
        _follow.Add(() => toggle.Toggled += (_, _) =>
        {
            if (!_showing && !_closed)
                write(toggle.IsOn);
        });
    }

    /// <summary>The default tab icon: one emoji, kept as typed (TabEmoji.Normalized: the last emoji of the text);
    /// text without one clears it, unless the default is an uploaded image, which stays.</summary>
    private void DefaultTabIcon(StackPanel rows)
    {
        if (_manager.Windows.FirstOrDefault() is { } front)
            _picker.Attach(front);
        _picker.MaxWidth = 260;
        var control = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        control.Children.Add(_emoji);
        control.Children.Add(_picker);
        Add(rows, "default_tab_icon", SettingsRows.Row("Default tab icon",
            "Shown instead of the book on tabs without their own icon or icon color: an emoji, or an image from the "
            + "library. Empty: the book. Applies to tabs opened afterwards.", control));
        _bindings.Add(new Binding(PrefKey.DefaultTabEmoji, preferences => preferences.Get<string>(PrefKey.DefaultTabEmoji),
            null, value =>
            {
                _tabEmoji = (string)value;
                string shown = CustomIcon.IsRef(_tabEmoji) ? string.Empty : _tabEmoji;
                _emojiShown = shown;
                if (!string.Equals(_emoji.Text, shown, StringComparison.Ordinal))
                    _emoji.Text = shown;
                _picker.Selection = CustomIcon.IsRef(_tabEmoji) ? _tabEmoji : null;
                if (_iconColor is not null)
                    _iconColor.IsEnabled = _tabEmoji.Length == 0;
            }));
        _follow.Add(() => _emoji.TextChanged += (_, _) =>
        {
            if (_showing || _closed || string.Equals(_emoji.Text, _emojiShown, StringComparison.Ordinal))
                return;
            string kept = TabEmoji.Normalized(_emoji.Text) ?? string.Empty;
            if (kept.Length == 0 && CustomIcon.IsRef(_tabEmoji))
                return;
            _emojiShown = kept;
            if (!string.Equals(kept, _emoji.Text, StringComparison.Ordinal))
                Show(() => _emoji.Text = kept);
            if (string.Equals(kept, _tabEmoji, StringComparison.Ordinal))
                return;
            _tabEmoji = kept;
            if (_iconColor is not null)
                _iconColor.IsEnabled = kept.Length == 0;
            Show(() => _picker.Selection = null);
            Save(PrefKey.DefaultTabEmoji, kept);
        });
        _follow.Add(() => _picker.SelectionChanged += (_, _) =>
        {
            if (_showing || _closed)
                return;
            // Deselecting clears only an image, never an emoji.
            string? image = _picker.Selection;
            if (image is null && !CustomIcon.IsRef(_tabEmoji))
                return;
            string kept = image ?? string.Empty;
            _tabEmoji = kept;
            _emojiShown = string.Empty;
            Show(() => _emoji.Text = string.Empty);
            if (_iconColor is not null)
                _iconColor.IsEnabled = kept.Length == 0;
            Save(PrefKey.DefaultTabEmoji, kept);
        });
    }

    /// <summary>Saves a change made here (not one being shown).</summary>
    private void Save<T>(PrefKey key, T value)
    {
        if (!_showing && !_closed)
            _ = _manager.SetPreference(key, value);
    }

    // MARK: Sidebar

    /// <summary>Builds the Sidebar rows from the manager's sections (AppearanceSettings's Sidebar group): per tab, a
    /// caption, then each of its sections in the user's order, hidden ones too, with Move Up / Move Down (none for a tab
    /// of one section) and its switch. Only a change of order builds them again (a switch already shows its state, and
    /// keeps its focus). UI thread.</summary>
    private void ShowSidebarRows()
    {
        SidebarSections sections = _manager.SidebarSections;
        if (_sidebarShown is { } shown && shown.Ordered.SequenceEqual(sections.Ordered))
        {
            _sidebarShown = sections;
            return;
        }

        _sidebarShown = sections;
        _sidebarRows.Children.Clear();
        foreach (SidebarTab tab in Enum.GetValues<SidebarTab>())
        {
            if (tab != SidebarTab.Branches)
                _sidebarRows.Children.Add(SettingsRows.Divider());
            TextBlock caption = SettingsRows.Caption(TabTitle(tab));
            caption.Margin = new Thickness(0, 0, 0, 6);
            _sidebarRows.Children.Add(caption);
            List<SidebarSectionId> ids = [.. sections.Ordered.Where(id => id.Tab() == tab)];
            foreach (SidebarSectionId id in ids)
            {
                if (id != ids[0])
                    _sidebarRows.Children.Add(SettingsRows.Divider());
                _sidebarRows.Children.Add(SidebarRow(id, ids, sections.Hidden.Contains(id)));
            }
        }
    }

    /// <summary>A section's row: Move Up and Move Down (inside its tab), then its switch.</summary>
    private Grid SidebarRow(SidebarSectionId id, IReadOnlyList<SidebarSectionId> ids, bool hidden)
    {
        string title = SectionTitle(id);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (ids.Count > 1)
        {
            controls.Children.Add(MoveButton("\uE70E", $"Move {title} up", id, up: true, enabled: id != ids[0]));
            controls.Children.Add(MoveButton("\uE70D", $"Move {title} down", id, up: false, enabled: id != ids[^1]));
        }

        ToggleSwitch toggle = SettingsRows.Switch(title);
        toggle.IsOn = !hidden;
        toggle.Toggled += (_, _) =>
        {
            SidebarSections sections = _manager.SidebarSections;
            _manager.SetSidebarSections(sections.OrderText, sections.HiddenWith(id, !toggle.IsOn));
        };
        controls.Children.Add(toggle);
        string? hint = id == SidebarSectionId.AllOpen
            ? "Still loads when hidden: it feeds the graph's pull request badges."
            : id == SidebarSectionId.Submodules ? "Only in a repository that has submodules." : null;
        return SettingsRows.Row(title, hint, controls);
    }

    private Button MoveButton(string glyph, string name, SidebarSectionId id, bool up, bool enabled)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 11 },
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            IsEnabled = enabled,
        };
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, up ? "Move Up" : "Move Down");
        button.Click += (_, _) =>
        {
            SidebarSections sections = _manager.SidebarSections;
            if (sections.MovedOrder(id, up) is { } order)
                _manager.SetSidebarSections(order, sections.HiddenText);
        };
        return button;
    }

    private static string TabTitle(SidebarTab tab) => tab switch
    {
        SidebarTab.Branches => "Branches",
        SidebarTab.Tags => "Tags",
        _ => "Pull requests & Issues",
    };

    private static string SectionTitle(SidebarSectionId id) => id.Tab() == SidebarTab.Prs
        ? HostingLists.All.First(list => list.RawValue == id.Name()).Title
        : id.ToString();

    // MARK: Author emojis

    /// <summary>The "Author emojis" rows of the Avatars group: the heading, a row per emoji kept (Edit… opens Set Author
    /// Emoji…'s dialog, Remove deletes it), and a row that adds one for an email (AuthorEmojiList).</summary>
    private void AuthorEmojis(StackPanel rows)
    {
        Add(rows, "author_emojis", SettingsRows.Row("Author emojis",
            "Shown instead of an author's avatar in every repository on this computer. They stay on this computer. "
            + "Right-click a commit › Set Author Emoji… adds one.", null));
        rows.Children.Add(_authorRows);
        rows.Children.Add(SettingsRows.Divider());
        var add = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        add.Children.Add(_authorEmail);
        add.Children.Add(_authorAdd);
        rows.Children.Add(SettingsRows.Row("Add an author", null, add));
        _authorAdd.IsEnabled = false;
        _authorEmail.TextChanged += (_, _) => _authorAdd.IsEnabled = CanAddAuthor();
        _authorAdd.Click += async (_, _) => await AddAuthorAsync();
        ShowAuthorRows();
    }

    private string AuthorIdentity() => AvatarRenderer.Identity(_authorEmail.Text, string.Empty);

    private bool CanAddAuthor() =>
        _authorEmail.Text.Trim().Length > 0 && AuthorEmojiDialog.CanSave(_manager.GraphLook.AuthorEmojis, AuthorIdentity());

    private async Task AddAuthorAsync()
    {
        if (!CanAddAuthor() || XamlRoot is not { } root)
            return;
        string identity = AuthorIdentity();
        AuthorEmojiChoice? choice = await AuthorEmojiDialog.AskAsync(root, _authorEmail.Text.Trim(), string.Empty,
            _manager.GraphLook.AuthorEmojis.GetValueOrDefault(identity));
        if (choice?.Emoji is not { } emoji || _closed)
            return;
        _manager.SetAuthorEmoji(identity, emoji);
        _authorEmail.Text = string.Empty;
    }

    private async Task EditAuthorAsync(string identity)
    {
        if (XamlRoot is not { } root)
            return;
        AuthorEmojiChoice? choice = await AuthorEmojiDialog.AskAsync(root, identity, string.Empty,
            _manager.GraphLook.AuthorEmojis.GetValueOrDefault(identity));
        if (choice is not null && !_closed)
            _manager.SetAuthorEmoji(identity, choice.Emoji);
    }

    /// <summary>Lists the emojis the manager holds, by email, when they changed (the graph's look changes for other
    /// reasons too). UI thread.</summary>
    private void ShowAuthorRows()
    {
        IReadOnlyDictionary<string, string> emojis = _manager.GraphLook.AuthorEmojis;
        if (ReferenceEquals(emojis, _authorsShown))
            return;
        _authorsShown = emojis;
        _authorRows.Children.Clear();
        foreach (string identity in emojis.Keys.Order(StringComparer.Ordinal))
        {
            _authorRows.Children.Add(SettingsRows.Divider());
            var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            controls.Children.Add(new TextBlock { Text = DisplayText.Sanitize(emojis[identity], 1), FontSize = 16 });
            Button edit = SettingsRows.Button("Edit…");
            AutomationProperties.SetName(edit, $"Edit the emoji of {DisplayText.Sanitize(identity)}");
            edit.Click += async (_, _) => await EditAuthorAsync(identity);
            Button remove = SettingsRows.Button("Remove");
            AutomationProperties.SetName(remove, $"Remove the emoji of {DisplayText.Sanitize(identity)}");
            remove.Click += (_, _) => _manager.SetAuthorEmoji(identity, null);
            controls.Children.Add(edit);
            controls.Children.Add(remove);
            Grid row = SettingsRows.Row(DisplayText.Sanitize(identity), null, controls);
            if (row.Children[0] is FrameworkElement label)
                label.HorizontalAlignment = HorizontalAlignment.Left;
            _authorRows.Children.Add(row);
        }
    }

#if HISTQ_QA
    /// <summary>QA: the first control of type <typeparamref name="T"/> named <paramref name="name"/> on the page.</summary>
    internal T? QaFind<T>(string name) where T : FrameworkElement => Find<T>(this, name);

    private static T? Find<T>(DependencyObject parent, string name) where T : FrameworkElement
    {
        for (int index = 0; index < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            DependencyObject child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, index);
            if (child is T found && string.Equals(AutomationProperties.GetName(found), name, StringComparison.Ordinal))
                return found;
            if (Find<T>(child, name) is { } deeper)
                return deeper;
        }

        return null;
    }

    /// <summary>QA: an image picked in the icon library under the default tab icon (a thumbnail's click path).</summary>
    internal void QaPickDefaultImage(string? reference) => _picker.Selection = reference;

    /// <summary>QA: the emoji rows the Author emojis list shows.</summary>
    internal int QaAuthorRows => _authorRows.Children.Count / 2;
#endif

    // MARK: Reveal

    public bool IsContentShown => _loaded;

    public event EventHandler? ContentShown;

    public FrameworkElement? RevealRow(string rowId) => _revealRows.GetValueOrDefault(rowId);

    public FrameworkElement? RevealGroup(string title) => _revealGroups.GetValueOrDefault(title);

    /// <summary>Every Appearance row of the AI chat's catalog has its tag here.</summary>
    [Conditional("DEBUG")]
    private void AssertTagged()
    {
        foreach (string id in AISettingsCatalog.Ids)
        {
            if (AISettingsCatalog.LocationOf(id) is { PaneId: "appearance", RowId: { } rowId })
                Debug.Assert(_revealRows.ContainsKey(rowId), $"AppearancePane: no row tagged {rowId}");
        }
    }

    // MARK: Values written elsewhere

    /// <summary>A preference was written (the write worker): the rows bound to it read the new value (a stored one here,
    /// one a window holds on the UI thread), then show it on the UI thread.</summary>
    private void OnPreferenceChanged(Preferences preferences, PrefKey key)
    {
        if (_closed)
            return;
        try
        {
            foreach (Binding binding in _bindings)
            {
                if (binding.Key != key)
                    continue;
                // A value a window holds is read on the UI thread; a stored one here, on the write worker.
                object? value = binding.Read?.Invoke(preferences);
                _ui.TryEnqueue(() =>
                {
                    if (_loaded && (binding.Live?.Invoke() ?? value) is { } shown)
                        Show(() => binding.Show(shown));
                });
            }
        }
        catch (Exception error)
        {
            CrashLog.Recovered("AppearancePane (a changed preference not shown)", error);
        }
    }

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

    // MARK: Values and titles

    /// <summary>The Mac's mode titles (AppearanceSettings.avatarTitle).</summary>
    internal static string AvatarTitle(AvatarMode mode) => mode switch
    {
        AvatarMode.Real => "Real",
        AvatarMode.Initials => "Initials",
        AvatarMode.Colored => "Colored",
        _ => "Generated",
    };

    /// <summary>A stored icon color index by name: a lane's ("blue"), else "default".</summary>
    internal static string IconColorName(int index) =>
        index >= 0 && index < TabColors.LaneCount ? IconColors[index + 1].Value : "default";

    /// <summary>The index stored for a color name; -1 for "default" or an unknown name.</summary>
    internal static int IconColorIndex(string name)
    {
        for (int at = 1; at < IconColors.Count; at++)
        {
            if (string.Equals(IconColors[at].Value, name, StringComparison.Ordinal))
                return at - 1;
        }

        return -1;
    }

    /// <summary>Now in <paramref name="format"/>, as the commit list shows it.</summary>
    internal static string DateSample(string format) => new GraphDateFormatter(format).Format(DateTimeOffset.Now);

    /// <summary>"12" for 12.0, "12.5" for 12.5: culture-free, so a read matches its option.</summary>
    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>What real avatars send, and where avatars come from (the Mac's note, without its remote owners' logos,
    /// which Windows does not load): an info icon, a warning one while Real is picked.</summary>
    private StackPanel AvatarNote()
    {
        var note = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _avatarNoteIcon.Foreground = SettingsRows.Secondary;
        _avatarNoteIcon.Glyph = "";
        note.Children.Add(_avatarNoteIcon);
        TextBlock text = SettingsRows.Caption(
            "Real avatars send each author's email hash to gravatar.com and GitHub logins to GitHub to download their "
            + "pictures. GitHub's bots always show theirs. On the PRs tab and the pull request and issue pages, GitHub, "
            + "GitLab and Bitbucket Cloud accounts always show their avatars. Avatars come over https only, from "
            + "gravatar.com and these hosts: GitHub (github.com, GitHub Enterprise Server), GitLab (gitlab.com, your "
            + "GitLab Self-Managed host), Bitbucket (bitbucket.org, your Bitbucket Data Center host) and Azure DevOps "
            + "(dev.azure.com).");
        text.MaxWidth = 560;
        note.Children.Add(text);
        return note;
    }

    /// <summary>The note's icon: a warning while Real is picked, else an info mark (Segoe Fluent Icons).</summary>
    private void ShowAvatarNote(AvatarMode mode) =>
        _avatarNoteIcon.Glyph = mode == AvatarMode.Real ? "" : "";
}
