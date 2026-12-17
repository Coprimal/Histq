// Settings › Appearance (M11 task 5.2), ported from App/Settings/AppearanceSettings.swift at d4ecc67: where the tabs
// show and their default icon and icon color ("Tabs"), the layout preset and the card borders ("Panels"), the commit
// avatars ("Avatars", from General, where Windows had it since M8), the commit list's date format, row height, text
// size, commit order, lane colors and the other worktrees' fading ("Commit list"), the graph's text columns ("Graph
// columns"), the file lists' layout and file sizes ("File lists"), the WIP panel's order ("WIP panel"), and the diffs'
// default view, whitespace, code font size and wrapping ("Diff"). No theme choice: Histq is dark only.
// Windows: the values an open window holds are written through its WindowManager setter: the layout
// (SetLayoutPreset, only a change, as the Mac's LayoutPreset.choose), the tab position (SetTabPosition), the row
// height (SetRowDensity), the lane colors (SetLaneColors), the avatars (SetAvatarMode) and the graph columns
// (SetGraphColumns), which every window follows at once, and the date format (SetDateFormat) and the other worktrees'
// fading (SetFadeOtherWorktrees), which the tabs, panels and dialogs made afterwards take; the others through WindowManager.SetPreference, read where they are used. The default tab icon
// takes one emoji typed in its field (Windows' emoji panel, Win+., puts one there); an uploaded image is not offered
// here (a default image set elsewhere stays until an emoji replaces it). Not ported yet: Author emojis and the Sidebar
// group (its sections are read at launch only). Its rows are tagged with the AI chat's catalog ids for
// SettingsWindow.Reveal, and follow their preference while the window is open.
using System.Diagnostics;
using System.Globalization;
using Histq.App.AI.Chat;
using Histq.App.Graph;
using Histq.App.Shell;
using Histq.App.Shell.Tabs;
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
    private readonly FontIcon _avatarNoteIcon = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Top };
    private readonly DispatcherQueue _ui = DispatcherQueue.GetForCurrentThread();
    private readonly Dictionary<string, FrameworkElement> _revealRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FrameworkElement> _revealGroups = new(StringComparer.Ordinal);
    private ComboBox? _iconColor;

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
        window.Closed += (_, _) =>
        {
            _closed = true;
            WindowManager.PreferenceChanged -= follow;
        };

        _skeletons.Children.Add(SettingsRows.SkeletonCard(3));
        _skeletons.Children.Add(SettingsRows.SkeletonCard(2));
        _skeletons.Children.Add(SettingsRows.SkeletonCard(4));
        foreach (StackPanel group in (StackPanel[])[tabs, panels, avatars, commitList, columns, fileLists, wip, diff])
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
        Add(rows, "default_tab_icon", SettingsRows.Row("Default tab icon",
            "Shown instead of the book on tabs without their own icon or icon color. Empty: the book. Applies to tabs "
            + "opened afterwards.", _emoji));
        _bindings.Add(new Binding(PrefKey.DefaultTabEmoji, preferences => preferences.Get<string>(PrefKey.DefaultTabEmoji),
            null, value =>
            {
                _tabEmoji = (string)value;
                string shown = CustomIcon.IsRef(_tabEmoji) ? string.Empty : _tabEmoji;
                _emojiShown = shown;
                if (!string.Equals(_emoji.Text, shown, StringComparison.Ordinal))
                    _emoji.Text = shown;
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
            Save(PrefKey.DefaultTabEmoji, kept);
        });
    }

    /// <summary>Saves a change made here (not one being shown).</summary>
    private void Save<T>(PrefKey key, T value)
    {
        if (!_showing && !_closed)
            _ = _manager.SetPreference(key, value);
    }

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
