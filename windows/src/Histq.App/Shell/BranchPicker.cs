// The command bar's branch capsule and its picker (ported from HeaderToolbar.swift's branchItem and branchTitle and
// GraphMenus.swift's branchPicker at 52c12c9).
using System.Globalization;
using Histq.App.Repo;
using Histq.App.Shell.Tabs;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Path = Microsoft.UI.Xaml.Shapes.Path;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Shell;

/// <summary>
/// The Branch capsule of the command bar: the followed session's current branch (an unborn one too), "abc1234
/// detached" on a detached HEAD, "…" until its refs are read; collapsed without a repo session (a Welcome tab), disabled
/// while the refs are not read. Its tooltip ("&lt;name&gt;: check out another branch") sits on a hit-testable wrapper, so
/// a greyed capsule still shows it. Its dropdown lists the local branches (the checked-out one marked), then the remote
/// ones under "Remote Branches", with a filter box above (case-insensitive substring of the shown names); a click, or
/// Enter on the picked row (the first match after typing; none once the row picked with the arrows left the list on a
/// refs change, until the user moves or types), hides the dropdown and raises
/// <see cref="BranchPicked"/> with the row's full ref name in the same frame; the command bar checks it out
/// (<see cref="Sidebar.CheckoutFlow"/>: the checked-out branch again does nothing, as on the Mac). Esc closes it. The
/// list shows at most <see cref="MaxRows"/> branches, the rest behind a "filter to find them" line. While a checkout runs
/// (<see cref="RepoTabSession.CheckingOut"/>, from anywhere, until its refs are handed out) the capsule shows its target,
/// greyed, with "Checking out X…" (HeaderToolbar.swift 489-497 at 52c12c9). Every name shown is sanitized.
/// </summary>
internal sealed class BranchPicker
{
    /// <summary>The most branches the list shows: a repo can have thousands of remote branches.</summary>
    private const int MaxRows = 200;

    internal const string RemoteHeader = "Remote Branches";

    // Segoe Fluent Icons: CheckMark.
    private const string CheckGlyph = "\uE73E";

    private readonly DropDownButton _button;
    private readonly TextBlock _title;
    private readonly Border _tip;
    private readonly Path _icon;
    private readonly Flyout _flyout;
    private readonly TextBox _filter;
    private readonly ListView _list;
    private readonly TextBlock _status;

    private RepoTabSession? _session;

    /// <summary>The refs the open list was built from, and its branches (sanitized names, full ref names).</summary>
    private Refs? _listed;
    private List<Entry> _entries = [];

    /// <summary>The picked row was chosen with the arrows (not set by a new filter text or the list's opening).</summary>
    private bool _arrowPicked;

    public BranchPicker(DropDownButton button, TextBlock title, Border tip, Path icon)
    {
        _button = button;
        _title = title;
        _tip = tip;
        _icon = icon;
        icon.Data = WorktreeHeadView.BranchGlyph(icon.Width);

        _filter = new TextBox
        {
            PlaceholderText = "Filter branches",
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false,
        };
        AutomationProperties.SetName(_filter, "Filter branches");
        _filter.TextChanged += (_, _) => Fill(keepPick: false);
        _filter.PreviewKeyDown += OnFilterKeyDown;
        _list = new ListView
        {
            MaxHeight = 360,
            SelectionMode = ListViewSelectionMode.Single,
            IsItemClickEnabled = true,
        };
        AutomationProperties.SetName(_list, "Branches");
        // The clicked item may be the row or its content (a row added as its own container): both carry the ref.
        _list.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is FrameworkElement { Tag: string refName })
                Pick(refName);
        };
        _status = new TextBlock { Opacity = 0.6, Margin = new Thickness(12, 0, 12, 0), Visibility = Visibility.Collapsed };
        var content = new StackPanel { Width = 300, Spacing = 8 };
        content.Children.Add(_filter);
        content.Children.Add(_status);
        content.Children.Add(_list);
        _flyout = new Flyout { Content = content, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        _flyout.Opening += (_, _) =>
        {
            _filter.Text = string.Empty;
            Rebuild();
        };
        _flyout.Opened += (_, _) => _filter.Focus(FocusState.Programmatic);
        _flyout.Closed += (_, _) =>
        {
            _listed = null;
            _entries = [];
            _list.Items.Clear();
        };
        button.Flyout = _flyout;
    }

    /// <summary>A branch was picked: its full ref name (<c>refs/heads/x</c> or <c>refs/remotes/origin/x</c>). Raised on
    /// the UI thread in the click's (or Enter's) frame, after the dropdown hid.</summary>
    internal event Action<string>? BranchPicked;

    /// <summary>
    /// The capsule follows <paramref name="session"/>'s refs (<see cref="RepoTabSession.ShownRefs"/>): visible with a
    /// session, its title, tooltip and enabled state; an open list is built again when the refs changed (another
    /// session hides it). Called by the command bar on each of its updates. UI thread.
    /// </summary>
    internal void Update(RepoTabSession? session)
    {
        if (!ReferenceEquals(session, _session) && _flyout.IsOpen)
            _flyout.Hide();
        _session = session;
        Visibility visibility = session is null ? Visibility.Collapsed : Visibility.Visible;
        if (_tip.Visibility != visibility)
            _tip.Visibility = visibility;
        if (session is null)
            return;

        Refs? refs = session.ShownRefs;
        // While a checkout runs, its target at once, the capsule greyed; the refs' head again once it ends (failed too).
        string? target = session.CheckingOut;
        bool busy = target is not null || session.IsBusy(new WriteKey(WriteAction.Checkout));
        string title = target is null ? Title(refs?.Head) : DisplayText.Sanitize(target);
        if (!string.Equals(_title.Text, title, StringComparison.Ordinal))
            _title.Text = title;
        bool enabled = refs is not null && !busy;
        _button.IsEnabled = enabled;
        // The drawn glyph does not take the greyed text color: it dims as an icon of a greyed button does.
        _icon.Opacity = enabled ? 1 : 0.4;
        CommandBar.SetTip(_button, _tip,
            busy ? target is null ? "Checking out…" : $"Checking out {title}…"
            : refs is null ? "Branch" : $"{title}: check out another branch");
        if (busy && _flyout.IsOpen)
            _flyout.Hide();
        else if (_flyout.IsOpen && !ReferenceEquals(refs, _listed))
            Rebuild(keepPick: true);
    }

    /// <summary>The capsule's title for <paramref name="head"/> (HeaderToolbar.branchTitle): the branch's name, the
    /// short hash and "detached", "…" before the refs are read. Sanitized.</summary>
    private static string Title(Head? head) => head switch
    {
        Head.Branch branch => DisplayText.Sanitize(branch.Name),
        Head.Unborn unborn => DisplayText.Sanitize(unborn.Name),
        Head.Detached { Commit: { } commit } => $"{commit[..Math.Min(7, commit.Length)]} detached",
        _ => "…",
    };

    /// <summary>The list's branches from the session's refs as they are now, then its rows for the filter.</summary>
    private void Rebuild(bool keepPick = false)
    {
        Refs? refs = _session?.ShownRefs;
        _listed = refs;
        var entries = new List<Entry>();
        if (refs is not null)
        {
            foreach (LocalBranch branch in refs.LocalBranches)
                entries.Add(new Entry(DisplayText.Sanitize(branch.Name), branch.RefName, branch.IsHead, false));
            foreach (RemoteBranch branch in refs.RemoteBranches)
                entries.Add(new Entry(DisplayText.Sanitize(branch.Name), branch.RefName, false, true));
        }

        _entries = entries;
        Fill(keepPick);
    }

    /// <summary>
    /// The rows for the filter's text: the matching local branches, then "Remote Branches" (a greyed header the arrows
    /// skip) and the matching remote ones, at most <see cref="MaxRows"/> branches. A new filter text picks the first row,
    /// so Enter takes the top match; with <paramref name="keepPick"/> (new refs while open) the row picked before stays
    /// picked when it still shows, and a row picked with the arrows that is gone leaves none picked (Enter does nothing
    /// until the user moves or types); with no filter text the checked-out branch is picked.
    /// </summary>
    private void Fill(bool keepPick)
    {
        if (!keepPick)
            _arrowPicked = false;
        string query = _filter.Text.Trim();
        string? picked = keepPick ? (_list.SelectedItem as ListViewItem)?.Tag as string : null;
        _list.Items.Clear();
        int shown = 0, matches = 0;
        bool header = false;
        ListViewItem? keep = null, current = null;
        foreach (Entry entry in _entries)
        {
            // The name as shown (sanitized), so hidden characters cannot make a match the user does not see.
            if (query.Length > 0 && !entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            matches++;
            if (shown == MaxRows)
                continue;
            if (entry.IsRemote && !header)
            {
                header = true;
                var title = new ListViewItem { Content = RemoteHeader, IsEnabled = false, IsTabStop = false };
                AutomationProperties.SetName(title, RemoteHeader);
                _list.Items.Add(title);
            }

            ListViewItem row = Row(entry);
            _list.Items.Add(row);
            shown++;
            if (string.Equals(entry.RefName, picked, StringComparison.Ordinal))
                keep = row;
            if (entry.IsCurrent)
                current = row;
        }

        string status = _entries.Count == 0 ? "No branches"
            : matches == 0 ? "No matching branches"
            : matches > shown ? string.Create(CultureInfo.CurrentCulture,
                $"{matches - shown} more branches, filter to find them")
            : string.Empty;
        _status.Text = status;
        _status.Visibility = status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _list.SelectedItem = keepPick && _arrowPicked
            ? keep
            : keep ?? (query.Length == 0 ? current : null) ?? FirstPickable(0, 1);
        if (_list.SelectedItem is { } selected)
            _list.ScrollIntoView(selected);
    }

    /// <summary>A branch's row: a check mark on the checked-out branch, its name cut with an ellipsis (the full name as
    /// tooltip); its ref name rides on the row, so a pick never reads it back from the text.</summary>
    private static ListViewItem Row(Entry entry)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        line.Children.Add(new FontIcon
        {
            Glyph = CheckGlyph,
            FontSize = 12,
            Width = 12,
            Opacity = entry.IsCurrent ? 1 : 0,
            VerticalAlignment = VerticalAlignment.Center,
        });
        line.Children.Add(new TextBlock
        {
            Text = entry.Name,
            MaxWidth = 240,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        });
        line.Tag = entry.RefName;
        var row = new ListViewItem { Content = line, Tag = entry.RefName };
        ToolTipService.SetToolTip(row, entry.Name);
        AutomationProperties.SetName(row, entry.IsCurrent ? entry.Name + ", checked out" : entry.Name);
        return row;
    }

    /// <summary>Keys in the filter box: Down and Up move the picked row (past the header), Enter checks out the picked
    /// row (the list follows the text typed first; nothing when none is picked), Esc closes.</summary>
    private void OnFilterKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Down or VirtualKey.Up:
                e.Handled = true;
                int step = e.Key == VirtualKey.Down ? 1 : -1;
                if (FirstPickable(_list.SelectedIndex + step, step) is { } next)
                {
                    _list.SelectedItem = next;
                    _list.ScrollIntoView(next);
                    _arrowPicked = true;
                }

                break;
            case VirtualKey.Enter:
                e.Handled = true;
                if (_list.SelectedItem is ListViewItem { Tag: string refName })
                    Pick(refName);
                break;
            case VirtualKey.Escape:
                e.Handled = true;
                _flyout.Hide();
                break;
        }
    }

    /// <summary>The first branch row from <paramref name="index"/> on in <paramref name="step"/>'s direction (the header
    /// skipped); null past either end.</summary>
    private ListViewItem? FirstPickable(int index, int step)
    {
        for (int i = index; i >= 0 && i < _list.Items.Count; i += step)
        {
            if (_list.Items[i] is ListViewItem { Tag: string } row)
                return row;
        }

        return null;
    }

    /// <summary>Hides the dropdown and raises <see cref="BranchPicked"/>, in the same frame.</summary>
    private void Pick(string refName)
    {
        _flyout.Hide();
        BranchPicked?.Invoke(refName);
    }

    /// <summary>A branch of the list: its shown (sanitized) name, its full ref name, whether it is checked out, and
    /// whether it is a remote branch.</summary>
    private sealed record Entry(string Name, string RefName, bool IsCurrent, bool IsRemote);
}
