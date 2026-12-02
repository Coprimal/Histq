// The command bar's profile chip and the picker it opens, also the tab menu's Profile ›: what the chip shows, what the
// picker lists and what a pick does. Ported from App/Window/ProfilePicker.swift at 24127bc (the chip itself:
// HeaderToolbar.swift's profileItem, 44-45 and 510-514).
using System.Diagnostics;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Shell.Tabs;
using Histq.Core;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Histq.App.Shell;

/// <summary>What the command bar's profile chip shows for a tab: its title (sanitized, cut), tooltip, the profile's
/// <c>#RRGGBB</c> color (null: a hollow ring) and whether it is a missing workspace profile (the warning instead of the
/// dot).</summary>
internal readonly record struct ProfileChip(string Title, string ToolTip, string? Hex, bool IsMissing);

/// <summary>
/// The profile chip's text and the picker's entries. The chip and the picker read the tab's saved choice in the window
/// model with the loaded library (<see cref="TabStrip.ProfileOf"/>, as the tab's dot), so a pick shows in the same frame;
/// the session swaps the same choice in for its writes (<see cref="RepoTabSession.SetProfileAsync(SavedProfile)"/>).
/// UI thread; reads no disk.
/// </summary>
internal static class ProfilePicker
{
    /// <summary>What the chip and the picker call no profile: git then uses the user's own config.</summary>
    internal const string NoneTitle = "No Profile";

    /// <summary>The chip shows at most this many characters of the name (an ellipsis included).</summary>
    private const int ChipLimit = 24;

    private const string WarningGlyph = "";

    /// <summary>The chip for <paramref name="tab"/>; null where it hides (a Welcome or missing tab, as the Mac hides it
    /// without a repo session).</summary>
    internal static ProfileChip? ChipOf(WindowTabs.Tab tab, MainWindow window)
    {
        if (tab.Path is null || tab.IsMissing)
            return null;
        if (MissingName(tab, window) is { } missing)
        {
            // Only the name, as wide as a normal chip; "Profile missing" is in the tooltip and the picker.
            return new ProfileChip(DisplayText.Sanitize(missing, ChipLimit),
                "Profile missing. " + MissingToolTip(missing, Embedded(tab, window) is not null), null, true);
        }

        if (tab.Profile is { ProfileId: not null } && !IsRead(window.Manager.ProfileLibrary))
            return new ProfileChip("Profile", "Loading profiles…", null, false);
        Profile? profile = TabStrip.ProfileOf(tab, window);
        return new ProfileChip(Title(profile, ChipLimit), ToolTip(profile), profile?.Color, false);
    }

    /// <summary>
    /// The picker for tab <paramref name="tabId"/> (ProfilePicker.entries): "Profile missing: name" first when the tab's
    /// workspace profile is not on this machine (with "Import name…" when the workspace file defines it: the import
    /// offer, <see cref="WindowManager.OfferProfileImport"/>), then every profile with its dot (the tab's checked), No
    /// Profile, then Manage Profiles… (Settings › Profiles). A pick runs through <paramref name="run"/> (the tab menu
    /// runs it once the menu closed) and switches the tab at once (<see cref="Choose"/>). Shown by the chip (the
    /// selected tab) and the tab menu's Profile › (that tab, selected or not).
    /// </summary>
    internal static List<MenuFlyoutItemBase> Entries(MainWindow window, Guid tabId, Action<Action> run)
    {
        var entries = new List<MenuFlyoutItemBase>();
        if (window.Tabs.Tabs.FirstOrDefault(tab => tab.Id == tabId) is not { } tab)
            return entries;
        ProfileLibrary library = window.Manager.ProfileLibrary;
        string? missing = MissingName(tab, window);
        if (missing is not null)
        {
            var header = new MenuFlyoutItem
            {
                Text = "Profile missing: " + DisplayText.Sanitize(missing),
                IsEnabled = false,
                Icon = new FontIcon { Glyph = WarningGlyph, Foreground = TabColors.Brush(TabColors.Lane(1)) },
            };
            Profile? embedded = Embedded(tab, window);
            ToolTipService.SetToolTip(header, MissingToolTip(missing, embedded is not null));
            entries.Add(header);
            if (embedded is not null)
            {
                // Opens the import offer; only its Import adds the profile.
                Guid id = embedded.Id;
                var import = new MenuFlyoutItem
                {
                    Text = $"Import {DisplayText.Sanitize(missing)}…",
                    IsEnabled = library.Store is not null,
                };
                import.Click += (_, _) => run(() => window.Manager.OfferProfileImport(window, id));
                entries.Add(import);
            }

            entries.Add(new MenuFlyoutSeparator());
        }

        Guid? current = TabStrip.ProfileOf(tab, window)?.Id;
        switch (library.State)
        {
            case ProfileLibraryState.Loaded:
                foreach (Profile profile in library.Profiles)
                {
                    var choice = new SavedProfile(profile.Id);
                    ToggleMenuFlyoutItem item = Toggle(Title(profile), profile.Id == current,
                        () => Choose(window, tabId, choice), run);
                    item.Icon = Dot(profile.Color);
                    entries.Add(item);
                }

                break;
            case ProfileLibraryState.Failed:
                entries.Add(new MenuFlyoutItem { Text = "Profiles could not be read", IsEnabled = false });
                break;
            default:
                entries.Add(new MenuFlyoutItem { Text = "Loading profiles…", IsEnabled = false });
                break;
        }

        // No separator first in a library without profiles (or right after the missing header's).
        if (entries.Count > 0 && entries[^1] is not MenuFlyoutSeparator)
            entries.Add(new MenuFlyoutSeparator());
        entries.Add(Toggle(NoneTitle, current is null && missing is null && IsRead(library),
            () => Choose(window, tabId, SavedProfile.None), run));
        entries.Add(new MenuFlyoutSeparator());
        var manage = new MenuFlyoutItem { Text = "Manage Profiles…" };
        manage.Click += (_, _) => run(() => window.Manager.OpenSettings("profiles"));
        entries.Add(manage);
        return entries;
    }

    /// <summary>
    /// A pick (WindowModel.setProfile): the session swaps <paramref name="choice"/> in for its next write (done when
    /// this returns once the library is read; a session not bound yet takes the tab's choice when it binds), the tab
    /// saves it and shows it in this frame, and the repo remembers it off the UI thread once the library is read
    /// (<see cref="ProfileStore.Remember"/> reads the disk; None forgets the repo's profile, as on the Mac). Nothing
    /// for a tab that is gone, a Welcome or a missing tab. UI thread.
    /// </summary>
    internal static void Choose(MainWindow window, Guid tabId, SavedProfile choice)
    {
        if (window.Tabs.Tabs.FirstOrDefault(tab => tab.Id == tabId) is not { Path: { } path, IsMissing: false })
            return;
        if (window.SessionOf(tabId) is { } session)
        {
            try
            {
                _ = session.SetProfileAsync(choice);
            }
            catch (InvalidOperationException)
            {
                // Not bound yet: its bind reads the tab's choice, saved just below.
            }
        }

        window.Apply(model => model.SetProfile(tabId, choice));
        ProfileLibrary library = window.Manager.ProfileLibrary;
        _ = Task.Run(async () =>
        {
            try
            {
                if (await library.LoadedAsync().ConfigureAwait(false) is not null)
                    await library.UpdateAsync(store => store.Remember(choice.ProfileId, path)).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                // Remember reads the disk (the repo's key): the tab keeps its choice, the repo only does not remember it.
                Trace.WriteLine($"Histq: the repo's profile not remembered: {error.GetType().Name}");
            }
        });
    }

    /// <summary>The name of the tab's profile when it is a missing workspace profile (raw: sanitize it to show it), as
    /// the session finds it (<see cref="RepoTabSession.MissingProfileName"/>): a workspace window's tab whose saved id
    /// the read library lacks, or the library could not be read. Null otherwise, and while the library is read.</summary>
    internal static string? MissingName(WindowTabs.Tab tab, MainWindow window)
    {
        if (tab.Path is null || tab.IsMissing || tab.Profile is not { ProfileId: { } id }
            || window.Workspace is not { } workspace)
        {
            return null;
        }

        ProfileLibrary library = window.Manager.ProfileLibrary;
        if (!IsRead(library) || library.Store?.ProfileById(id) is not null)
            return null;
        return RepoTabSession.MissingName(id, workspace.Profiles);
    }

    /// <summary>The definition <paramref name="tab"/>'s workspace file embeds for its saved profile; null without a
    /// workspace, a saved profile or a definition.</summary>
    private static Profile? Embedded(WindowTabs.Tab tab, MainWindow window) =>
        tab.Profile is { ProfileId: { } id } && window.Workspace is { } workspace
            ? workspace.Profiles.Find(profile => profile.Id == id)
            : null;

    /// <summary>The library's read ended (loaded, or failed: the tabs then have no profile, or a missing one).</summary>
    private static bool IsRead(ProfileLibrary library) =>
        library.State is ProfileLibraryState.Loaded or ProfileLibraryState.Failed;

    /// <summary>A profile's title, sanitized and cut to <paramref name="maxLength"/>: its name, "Unnamed Profile" for
    /// one blank once sanitized, or <see cref="NoneTitle"/>.</summary>
    private static string Title(Profile? profile, int maxLength = DisplayText.MaxLength)
    {
        if (profile is null)
            return NoneTitle;
        string name = DisplayText.Sanitize(profile.Name.Trim(), maxLength).Trim();
        return name.Length == 0 ? "Unnamed Profile" : name;
    }

    /// <summary>The chip's tooltip: who the tab's commits are made as (sanitized).</summary>
    private static string ToolTip(Profile? profile)
    {
        if (profile is null)
            return "Commits use your own git config. Click to pick a profile.";
        string email = profile.Identity.Email.Length == 0
            ? string.Empty
            : $" <{DisplayText.Sanitize(profile.Identity.Email)}>";
        return $"Commits in this tab are made as {DisplayText.Sanitize(profile.Identity.Name)}{email}. "
            + "Click to switch profiles.";
    }

    /// <summary>The chip's and the picker header's tooltip for a missing workspace profile (sanitized);
    /// <paramref name="importable"/>: the workspace file defines it.</summary>
    private static string MissingToolTip(string name, bool importable) =>
        $"This workspace tab's profile {DisplayText.Sanitize(name)} is not in Settings › Profiles: commits and remote "
            + $"actions are blocked until you {(importable ? "import or pick" : "pick")} a profile.";

    /// <summary>A checkable entry whose click runs <paramref name="action"/> through <paramref name="run"/>.</summary>
    private static ToggleMenuFlyoutItem Toggle(string text, bool isChecked, Action action, Action<Action> run)
    {
        var item = new ToggleMenuFlyoutItem { Text = text, IsChecked = isChecked };
        item.Click += (_, _) => run(action);
        return item;
    }

    /// <summary>A 16 epx menu icon: a filled dot in the profile's color.</summary>
    private static PathIcon Dot(string hex) =>
        new()
        {
            Data = new EllipseGeometry { Center = new Point(8, 8), RadiusX = 5, RadiusY = 5 },
            Foreground = TabColors.Brush(TabStrip.ProfileColor(hex)),
        };
}
