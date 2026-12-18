using Histq.App.Repo;
using Histq.App.Sidebar;
using Histq.App.Welcome;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Shell;

/// <summary>
/// The selected tab's area in the sheet (ported from TabContent, App/MainView.swift at 6fa6d40): the layout of a repo
/// tab (<see cref="RepoLayoutView"/>), "Repo not found" for a repo that is gone (<see cref="RepoNotFoundView"/>:
/// restored so, or gone while open, when its layout unmounts and so disposes its session), or the Welcome page of a new
/// tab. The layouts of the repo tabs shown last (<see cref="WindowTabs.RecentlyShown"/>, at most
/// <see cref="WindowTabs.KeptLayouts"/>), and every one with unsaved editor text, stay mounted, Collapsed and not
/// hit-testable while another tab shows, so a switch back shows the tab as it was without building it again (its log is
/// not read again). "Repo not found" and
/// Welcome (<see cref="WelcomePage"/>) are made per tab and only while selected; a Welcome page shows its tab's
/// <see cref="WelcomeState"/> (<see cref="MainWindow.WelcomeFor"/>), whose clone runs on while another tab shows. A
/// layout unmounted (its tab gone or no
/// longer kept, the window closed) stops its load. In a workspace window a tab on a UNC or device path shows "Repo not
/// found" whatever its folder check says, so no git ever runs in a received network folder.
/// </summary>
public sealed partial class TabContentHost : Grid
{
    private readonly Dictionary<Guid, Mounted> _mounted = [];

    private MainWindow _window = null!;

    private RepoTabSession? _selectedSession;

#if HISTQ_QA
    private FrameworkElement? _qaContent;
#endif

    private enum ContentKind
    {
        Welcome,
        Repo,
        Missing,
        Checking,
    }

    /// <summary>A tab's mounted content, with what it was made for: a Welcome tab filled in place, or a missing repo
    /// found again, keeps its id but gets new content.</summary>
    private sealed record Mounted(ContentKind Kind, string? Path, FrameworkElement Element);

    /// <summary>The window whose tabs it shows; call it before the first <see cref="Sync"/>. Its close stops every
    /// mounted repo layout's load.</summary>
    internal void Attach(MainWindow window)
    {
        _window = window;
        // The tree goes with the window: only the loads (and a Welcome page's git check) are stopped; the window stops
        // the Welcome tabs' clones.
        window.Closed += (_, _) =>
        {
            foreach (Mounted mounted in _mounted.Values)
                Stop(mounted.Element);
        };
    }

    /// <summary>The selected tab's mounted repo session; null for a Welcome, "Repo not found" or not yet checked tab.
    /// UI thread.</summary>
    internal RepoTabSession? SelectedSession => _selectedSession;

    /// <summary>Tab <paramref name="id"/>'s mounted repo session; null when its repo layout is not mounted. UI
    /// thread.</summary>
    internal RepoTabSession? SessionOf(Guid id) =>
        _mounted.TryGetValue(id, out Mounted? mounted) && mounted.Element is IRepoMenuHost host ? host.Session : null;

    /// <summary>Tab <paramref name="id"/>'s mounted repo layout as its menus' host (the command bar's Submodules
    /// submenu); null when its repo layout is not mounted. UI thread.</summary>
    internal IRepoMenuHost? MenuHostOf(Guid id) =>
        _mounted.TryGetValue(id, out Mounted? mounted) ? mounted.Element as IRepoMenuHost : null;

    /// <summary><see cref="SelectedSession"/> changed (another tab selected, its layout mounted or unmounted), raised
    /// by <see cref="Sync"/>. UI thread.</summary>
    internal event Action<RepoTabSession?>? SelectedSessionChanged;

    /// <summary>The recent repos changed: the mounted Welcome page lists them again.</summary>
    internal void ShowRecentRepos()
    {
        foreach (Mounted mounted in _mounted.Values)
        {
            if (mounted.Element is WelcomePage page)
                page.ShowRecent();
        }
    }

    /// <summary>
    /// Brings the host in line with <paramref name="tabs"/>; call it after every <see cref="WindowTabs"/> call. The
    /// content of a tab that is gone (closed, archived, moved: <see cref="WindowTabs"/> raises no removal event) or no
    /// longer kept is unmounted; the selected tab's content is made in this call, so it shows in the same frame as the
    /// selection.
    /// </summary>
    public void Sync(WindowTabs tabs)
    {
        Guid? selected = tabs.SelectedTabId;
        var recent = new HashSet<Guid>(tabs.RecentlyShown);
        // In tab order: a switch never moves a kept layout in the stack. A layout with unsaved editor text stays past
        // the kept ones, so its text is never lost and the close prompts always see it.
        var wanted = tabs.Tabs
            .Where(tab => tab.Id == selected || (KindOf(tab) == ContentKind.Repo
                && (recent.Contains(tab.Id) || SessionOf(tab.Id) is { LeaveAsks: true })))
            .ToList();
        var byId = wanted.ToDictionary(tab => tab.Id);

        foreach (var (id, mounted) in _mounted.ToList())
        {
            if (!byId.TryGetValue(id, out var tab) || mounted.Kind != KindOf(tab)
                || !string.Equals(mounted.Path, tab.Path, StringComparison.Ordinal))
            {
                Unmount(id);
            }
        }

        foreach (var tab in wanted)
        {
            if (!_mounted.TryGetValue(tab.Id, out var mounted))
            {
                var kind = KindOf(tab);
                mounted = new Mounted(kind, tab.Path, Make(kind, tab));
                _mounted[tab.Id] = mounted;
                Children.Add(mounted.Element);
            }

            bool isShown = tab.Id == selected && !ShowsQaContent;
            mounted.Element.Visibility = isShown ? Visibility.Visible : Visibility.Collapsed;
            mounted.Element.IsHitTestVisible = isShown;
        }

        // The tab model's ids, not the mounted layouts: a layout unmounted to keep fewer alive keeps its tab's shell.
        var paths = tabs.Tabs.ToDictionary(tab => tab.Id, tab => tab.Path);
        _window.Terminals.Reconcile(
            paths.Keys, ShowsQaContent ? null : selected, id => paths.GetValueOrDefault(id));

        RepoTabSession? session = selected is { } shown ? SessionOf(shown) : null;
        if (ReferenceEquals(session, _selectedSession))
            return;
        _selectedSession = session;
        SelectedSessionChanged?.Invoke(session);
    }

#if HISTQ_QA
    /// <summary>
    /// QA builds: shows <paramref name="content"/> (the spike harness's graph) in place of every tab's content, which
    /// stays mounted but Collapsed. Returns it.
    /// </summary>
    internal T ShowQaContent<T>(T content)
        where T : FrameworkElement
    {
        _qaContent = content;
        Children.Add(content);
        foreach (var mounted in _mounted.Values)
        {
            mounted.Element.Visibility = Visibility.Collapsed;
            mounted.Element.IsHitTestVisible = false;
        }

        return content;
    }

    private bool ShowsQaContent => _qaContent is not null;
#else
    private static bool ShowsQaContent => false;
#endif

    /// <summary>A tab's kind of content. A received UNC or device folder (a workspace window's) is never read: it shows
    /// as missing (a string check, nothing probed). A received tab whose folder check has not returned
    /// (<see cref="WindowTabs.Tab.IsChecking"/>) shows a placeholder, and its repo layout mounts only once it is found.</summary>
    private ContentKind KindOf(WindowTabs.Tab tab)
    {
        if (tab.Path is not { } path)
            return ContentKind.Welcome;
        bool received = _window.Workspace is not null && PathFlavor.Host.IsUncOrDevice(path);
        if (tab.IsMissing || received)
            return ContentKind.Missing;
        return tab.IsChecking ? ContentKind.Checking : ContentKind.Repo;
    }

    /// <summary>A tab's content: the Welcome page, the repo layout (its log load starts here, off the UI thread) or
    /// "Repo not found".</summary>
    private FrameworkElement Make(ContentKind kind, WindowTabs.Tab tab) => kind switch
    {
        ContentKind.Welcome => new WelcomePage(_window, _window.WelcomeFor(tab.Id)),
        ContentKind.Repo => new RepoLayoutView(_window, tab.Path!),
        // Empty, in the same frame as the selection: the check takes milliseconds, so no spinner.
        ContentKind.Checking => new Grid(),
        _ => new RepoNotFoundView(_window, tab.Id, tab.Path ?? ""),
    };

    /// <summary>Unmounts tab <paramref name="id"/>'s Welcome page, if one is mounted: the next <see cref="Sync"/> makes
    /// it again on the tab's state as it is now (a running clone handed over: <see cref="MainWindow.AdoptWelcomeClone"/>).
    /// UI thread.</summary>
    internal void UnmountWelcome(Guid id)
    {
        if (_mounted.TryGetValue(id, out Mounted? mounted) && mounted.Element is WelcomePage)
            Unmount(id);
    }

    /// <summary>Removes a tab's content; a repo layout stops its load, a Welcome page its git check (its clone runs on
    /// in the tab's <see cref="WelcomeState"/>).</summary>
    private void Unmount(Guid id)
    {
        if (!_mounted.Remove(id, out Mounted? mounted))
            return;
        Children.Remove(mounted.Element);
        Stop(mounted.Element);
    }

    /// <summary>Stops what a content runs: a repo layout's load, a Welcome page's spinner and git check (a page taken
    /// out before it loaded gets no Unloaded); a Welcome page gives its clone form back to its tab's state and leaves
    /// its clone running (the tab's close or the window's stops it: <see cref="MainWindow"/>).</summary>
    private static void Stop(FrameworkElement element)
    {
        if (element is RepoLayoutView layout)
            layout.Close();
        else if (element is WelcomePage page)
            page.Close();
    }
}
