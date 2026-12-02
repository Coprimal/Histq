// Settings › Profiles (task 7.2), ported from App/Settings/ProfilesSettings.swift at 24127bc: the profile list (add,
// delete, the default), then the selected profile's name, color, default switch and accounts, its commit identity and
// its signing, each in its own card. Every change goes through ProfileLibrary.UpdateAsync and is saved at once. Not
// ported: Duplicate, "Add from Global Git Config" in the list and the hover Set Default button (the Default profile
// switch sets it).
using Histq.App.Shell.Dialogs;
using Histq.App.Shell.Tabs;
using Histq.App.Theme;
using Histq.App.Repo;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Histq.App.Settings;

internal static partial class SettingsPanes
{
    static partial void CreateProfiles(SettingsWindow window, ref UIElement? pane) => pane = new ProfilesPane(window);
}

/// <summary>
/// The pieces of a settings pane (SettingsGroup, SettingsRowStyle and SettingsDivider of App/GlassStyle.swift at
/// 24127bc): a titled card of rows, each row a title and a hint leading and its control trailing. UI thread.
/// </summary>
internal static class SettingsRows
{
    /// <summary>A row's caption size (the Mac's settingsCaption), below the 13 epx row title.</summary>
    internal const double CaptionSize = 12;

    internal const string MonoFont = "Cascadia Mono, Consolas";

    /// <summary>A group: its title (and description) over a card holding <paramref name="rows"/>.</summary>
    internal static StackPanel Group(string? title, string? description, out StackPanel rows)
    {
        var group = new StackPanel { Spacing = 8 };
        if (title is not null)
        {
            var heading = new TextBlock
            {
                Text = title,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(12, 0, 12, 0),
            };
            AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
            group.Children.Add(heading);
        }

        if (description is not null)
        {
            group.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 13,
                Foreground = Secondary,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(12, 0, 12, 4),
            });
        }

        rows = new StackPanel();
        group.Children.Add(SettingsWindow.Card(rows));
        return group;
    }

    /// <summary>A row: <paramref name="title"/> and <paramref name="hint"/> leading, <paramref name="control"/>
    /// trailing.</summary>
    internal static Grid Row(string title, string? hint, UIElement? control) => Row(Label(title, hint, out _), control);

    /// <summary>A row of <paramref name="label"/> (a <see cref="Label"/>) leading and <paramref name="control"/>
    /// trailing.</summary>
    internal static Grid Row(FrameworkElement label, UIElement? control)
    {
        var row = new Grid { ColumnSpacing = 12, MinHeight = 28 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        label.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(label);
        if (control is FrameworkElement element)
        {
            element.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(element, 1);
            row.Children.Add(element);
        }

        return row;
    }

    /// <summary>A row's label: the title, then a caption (<paramref name="caption"/>) that shows the hint, or an error
    /// in red (<see cref="SetCaption"/>).</summary>
    internal static StackPanel Label(string title, string? hint, out TextBlock caption)
    {
        var label = new StackPanel { Spacing = 4 };
        label.Children.Add(new TextBlock { Text = title, FontSize = 13, TextWrapping = TextWrapping.Wrap });
        caption = Caption(hint ?? string.Empty);
        caption.Visibility = hint is null ? Visibility.Collapsed : Visibility.Visible;
        label.Children.Add(caption);
        return label;
    }

    /// <summary>Shows <paramref name="error"/> in red in <paramref name="caption"/>, else <paramref name="hint"/>
    /// (collapsed when both are null). Both are shown as given: callers sanitize what they did not write.</summary>
    internal static void SetCaption(TextBlock caption, string? hint, string? error)
    {
        caption.Text = error ?? hint ?? string.Empty;
        caption.Foreground = error is null ? Secondary : Error;
        caption.Visibility = caption.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal static TextBlock Caption(string text) =>
        new() { Text = text, FontSize = CaptionSize, Foreground = Secondary, TextWrapping = TextWrapping.Wrap };

    internal static TextBlock ErrorText(string text = "") =>
        new() { Text = text, FontSize = CaptionSize, Foreground = Error, TextWrapping = TextWrapping.Wrap };

    /// <summary>The line between two rows, with the rows' 10 epx padding around it.</summary>
    internal static Border Divider() =>
        new() { Height = 1, Margin = new Thickness(0, 10, 0, 10), Background = PaletteResources.Brush("GraphSeparatorBrush") };

    /// <summary>A single-line field of a row (the Mac's settings text field, at most 220 wide).</summary>
    internal static TextBox Field(string name, string placeholder, double width = 220) =>
        Named(new TextBox
        {
            PlaceholderText = placeholder,
            Width = width,
            MaxLength = 1024,
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false,
        }, name);

    /// <summary>A row's text button (the Mac's RowTextButtonStyle), the accent one when <paramref name="prominent"/>.</summary>
    internal static Button Button(string text, bool prominent = false)
    {
        var button = new Button { Content = text, MinHeight = 28, Padding = new Thickness(12, 2, 12, 3) };
        if (prominent && Application.Current.Resources.TryGetValue("AccentButtonStyle", out object? accent)
            && accent is Style style)
            button.Style = style;
        return button;
    }

    /// <summary>A switch with no On/Off text, the row's title as its name.</summary>
    internal static ToggleSwitch Switch(string name) =>
        Named(new ToggleSwitch { OnContent = string.Empty, OffContent = string.Empty, MinWidth = 0 }, name);

    /// <summary>A profile's color dot.</summary>
    internal static Ellipse Dot(double size = 10) => new() { Width = size, Height = size };

    /// <summary>A loading card: capsule bars as tall as <paramref name="rows"/> rows.</summary>
    internal static Border SkeletonCard(int rows)
    {
        Brush fill = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor"));
        var bars = new StackPanel { Spacing = 14 };
        for (int index = 0; index < rows; index++)
        {
            bars.Children.Add(new Border
            {
                Width = 360 * (index % 2 == 0 ? 0.55 : 0.8),
                Height = 11,
                CornerRadius = new CornerRadius(5.5),
                Background = fill,
                HorizontalAlignment = HorizontalAlignment.Left,
            });
        }

        Border card = SettingsWindow.Card(bars);
        card.IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(card, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        return card;
    }

    /// <summary>The profile store could not be read (ProfileStoreFailedCard): its message and Try Again. Nothing is
    /// editable, so nothing overwrites the file.</summary>
    internal static StackPanel FailedGroup(ProfileLibrary library, out TextBlock message)
    {
        StackPanel group = Group("Profiles", null, out StackPanel rows);
        StackPanel label = Label("Profiles are unavailable", null, out TextBlock caption);
        message = caption;
        Button retry = Button("Try Again");
        retry.Click += (_, _) => library.Reload();
        rows.Children.Add(Row(label, retry));
        return group;
    }

    /// <summary>Puts <paramref name="text"/> on the clipboard; false when another app holds it.</summary>
    internal static bool Copy(string text)
    {
        try
        {
            var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
            data.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
            Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>A profile's name as shown: sanitized, "Unnamed" when empty.</summary>
    internal static string ProfileName(Profile profile)
    {
        string name = DisplayText.Sanitize(profile.Name);
        return name.Length == 0 ? "Unnamed" : name;
    }

    /// <summary>Sets <paramref name="box"/> to <paramref name="value"/> as shown (sanitized) unless it shows it already,
    /// or the user is typing in it and <paramref name="force"/> (another profile shown) is false.</summary>
    internal static void Fill(TextBox box, string value, bool force)
    {
        string shown = DisplayText.Sanitize(value);
        if (string.Equals(box.Text, shown, StringComparison.Ordinal))
            return;
        if (!force && box.FocusState != FocusState.Unfocused)
            return;
        box.Text = shown;
    }

    internal static Brush Secondary => PaletteResources.Brush("GraphSecondaryTextBrush");

    internal static Brush Error => PaletteResources.Brush("DiffRemovedSignBrush");

    private static T Named<T>(T element, string name)
        where T : UIElement
    {
        AutomationProperties.SetName(element, name);
        return element;
    }
}

/// <summary>
/// Settings › Profiles. Built once (the shell keeps it), it updates its controls in place on
/// <see cref="ProfileLibrary.Changed"/> and <see cref="SettingsWindow.ProfileIdChanged"/>, so a field keeps its focus and
/// caret while each keystroke is saved. It shows the profile of <see cref="SettingsWindow.ProfileId"/> (the first when
/// none, or a deleted one). A click on a profile selects it at once: everything it shows is in memory. Importing the
/// global identity runs git off the UI thread. UI thread.
/// </summary>
internal sealed partial class ProfilesPane : StackPanel
{
    private const string NoKeyMessage = "Enter a key: without one this profile signs nothing.";

    private readonly SettingsWindow _window;
    private readonly ProfileLibrary _library;

    private readonly StackPanel _skeleton = new() { Spacing = SettingsWindow.CardSpacing };
    private readonly StackPanel _failed;
    private readonly TextBlock _loadError;
    private readonly StackPanel _content = new() { Spacing = SettingsWindow.CardSpacing };

    // List.
    private readonly StackPanel _list = new() { Spacing = 4 };
    private readonly TextBlock _empty = new() { Text = "No profiles yet.", FontSize = 13, MinHeight = 28 };
    private readonly List<ProfileRow> _rows = [];
    private readonly Button _delete;

    // Profile.
    private readonly StackPanel _profileGroup;
    private readonly TextBox _name = SettingsRows.Field("Name", "Work");
    private readonly StackPanel _swatches = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly List<(string Hex, Button Swatch, Border Ring)> _swatchRings = [];
    private readonly ToggleSwitch _default = SettingsRows.Switch("Default profile");
    private readonly StackPanel _accounts = new() { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };

    // Identity.
    private readonly StackPanel _identityGroup;
    private readonly TextBox _identityName = SettingsRows.Field("Commit name", "Jane Doe");
    private readonly TextBox _identityEmail = SettingsRows.Field("Commit email", "jane@example.com");
    private readonly TextBlock _identityMissing = SettingsRows.Caption(
        "No commit name/email: git uses your own git config (user.name, user.email).");
    private readonly Button _import = SettingsRows.Button("Import");
    private readonly TextBlock _importCaption;

    // Signing.
    private readonly StackPanel _signingGroup;
    private readonly Button[] _methods;
    private readonly Border _gpgDivider = SettingsRows.Divider();
    private readonly Grid _gpgRow;
    private readonly TextBox _gpgKey = SettingsRows.Field("GPG key", "Key ID or fingerprint");
    private readonly TextBlock _gpgCaption;
    private readonly Border _sshDivider = SettingsRows.Divider();
    private readonly KeyPathRow _sshKey;
    private readonly ToggleSwitch _signByDefault = SettingsRows.Switch("Sign commits by default");

    private readonly TextBlock _saveError = SettingsRows.ErrorText();

    /// <summary>The profile the fields show; another one refills them even while focused.</summary>
    private Guid? _shownId;

    private bool _importing;
    private string? _importError;
    private bool _closed;

    internal ProfilesPane(SettingsWindow window)
    {
        _window = window;
        _library = window.Profiles;
        Spacing = SettingsWindow.CardSpacing;

        foreach (int rows in new[] { 3, 2, 3 })
            _skeleton.Children.Add(SettingsRows.SkeletonCard(rows));
        _failed = SettingsRows.FailedGroup(_library, out _loadError);

        _delete = SettingsRows.Button("Delete");
        _content.Children.Add(ListGroup());
        _profileGroup = ProfileGroup();
        _content.Children.Add(_profileGroup);
        _identityGroup = IdentityGroup(out _importCaption);
        _content.Children.Add(_identityGroup);
        _methods = [SettingsRows.Button("None"), SettingsRows.Button("GPG"), SettingsRows.Button("SSH")];
        _sshKey = new KeyPathRow(window, "SSH signing key", "A public key (.pub), or a private key ssh-agent holds.",
            NoKeyMessage, (id, path) => Modify(id, profile => profile with { Signing = new ProfileSigning.Ssh(path) }));
        _signingGroup = SigningGroup(out _gpgRow, out _gpgCaption);
        _content.Children.Add(_signingGroup);
        _saveError.Margin = new Thickness(12, 0, 12, 0);
        _content.Children.Add(_saveError);

        Children.Add(_skeleton);
        Children.Add(_failed);
        Children.Add(_content);

        _library.Changed += OnLibraryChanged;
        window.ProfileIdChanged += OnProfileIdChanged;
        window.Closed += (_, _) =>
        {
            _closed = true;
            _library.Changed -= OnLibraryChanged;
            window.ProfileIdChanged -= OnProfileIdChanged;
        };
        _library.LoadIfNeeded();
        Refresh();
    }

    private void OnLibraryChanged(object? sender, EventArgs e) => Refresh();

    private void OnProfileIdChanged(object? sender, EventArgs e) => Refresh();

    /// <summary>Shows the library's state: the skeleton while reading, the failed card, or the profiles.</summary>
    private void Refresh()
    {
        if (_closed)
            return;
        ProfileLibraryState state = _library.State;
        ProfileStore? store = _library.Store;
        bool loaded = state == ProfileLibraryState.Loaded && store is not null;
        _skeleton.Visibility = state is ProfileLibraryState.Idle or ProfileLibraryState.Loading ? Visibility.Visible : Visibility.Collapsed;
        _failed.Visibility = state == ProfileLibraryState.Failed ? Visibility.Visible : Visibility.Collapsed;
        _content.Visibility = loaded ? Visibility.Visible : Visibility.Collapsed;
        SettingsRows.SetCaption(_loadError, null, DisplayText.Sanitize(_library.LoadError ?? "The profiles file could not be read."));
        if (!loaded)
            return;

        Profile? current = Current(store!, _window.ProfileId);
        FillList(store!, current);
        Visibility shown = current is null ? Visibility.Collapsed : Visibility.Visible;
        _profileGroup.Visibility = shown;
        _identityGroup.Visibility = shown;
        _signingGroup.Visibility = shown;
        _delete.IsEnabled = current is not null;
        if (current is not null)
            FillProfile(current, store!.DefaultProfileId == current.Id);
        else
            _shownId = null;

        string? saveError = _library.SaveError;
        _saveError.Text = DisplayText.Sanitize(saveError);
        _saveError.Visibility = saveError is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>The profile <paramref name="id"/> picks, else the first; null without profiles.</summary>
    internal static Profile? Current(ProfileStore store, Guid? id) =>
        (id is { } value ? store.ProfileById(value) : null) ?? store.Profiles.FirstOrDefault();

    /// <summary>Changes profile <paramref name="id"/> as it is in the store when the change applies (never a copy this
    /// pane showed earlier), then saves. Nothing when it was deleted meanwhile.</summary>
    private void Modify(Guid id, Func<Profile, Profile> change) =>
        _ = _library.UpdateAsync(store => store.ProfileById(id) is { } profile ? store.Upsert(change(profile)) : store);

    // List.

    private StackPanel ListGroup()
    {
        StackPanel group = SettingsRows.Group("Profiles",
            "Who Histq commits as in a tab, how it signs and which SSH key it uses. Each repo remembers its last "
            + "profile. Without a profile, git uses your own config.", out StackPanel rows);
        rows.Children.Add(_empty);
        rows.Children.Add(_list);
        rows.Children.Add(SettingsRows.Divider());
        Button add = SettingsRows.Button("Add");
        add.Click += (_, _) => Add();
        _delete.Click += (_, _) => _ = ConfirmDeleteAsync();
        rows.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { add, _delete } });
        return group;
    }

    private void FillList(ProfileStore store, Profile? current)
    {
        _empty.Visibility = store.Profiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool same = _rows.Count == store.Profiles.Count
                    && _rows.Zip(store.Profiles).All(pair => pair.First.Id == pair.Second.Id);
        if (!same)
        {
            _rows.Clear();
            _list.Children.Clear();
            foreach (Profile profile in store.Profiles)
            {
                Guid id = profile.Id;
                var row = new ProfileRow(id, () => _window.ProfileId = id);
                _rows.Add(row);
                _list.Children.Add(row.Root);
            }
        }

        for (int index = 0; index < _rows.Count; index++)
        {
            Profile profile = store.Profiles[index];
            _rows[index].Update(profile, store.DefaultProfileId == profile.Id, profile.Id == current?.Id);
        }
    }

    /// <summary>Adds a profile with the next free color, and shows it.</summary>
    private void Add()
    {
        if (_library.Store is not { } store)
            return;
        IReadOnlyList<string> colors = ProfileColors.Hexes;
        var used = store.Profiles.Select(profile => profile.Color).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string color = colors.FirstOrDefault(hex => !used.Contains(hex)) ?? colors[0];
        var profile = new Profile($"Profile {store.Profiles.Count + 1}", color, new ProfileIdentity(string.Empty, string.Empty));
        _ = _library.UpdateAsync(latest => latest.Upsert(profile));
        _window.ProfileId = profile.Id;
    }

    /// <summary>Delete: asks first (the name as inline code); the library then deletes the profile and, once that is
    /// saved, its account sign-ins.</summary>
    private async Task ConfirmDeleteAsync()
    {
        if (_library.Store is not { } store || Current(store, _window.ProfileId) is not { } profile
            || _window.Content?.XamlRoot is not { } root)
            return;
        string name = SettingsRows.ProfileName(profile);
        bool confirmed = await ConfirmDialog.AskAsync(root,
            new DialogText("Delete the profile ").Code(name).Text("?"),
            "Untitled-window tabs that used it switch to the default profile; workspace tabs show it as missing. Its "
            + "SSH key files stay on disk; its account sign-ins are removed.", "Delete Profile");
        if (confirmed && !_closed)
            _ = _library.DeleteAsync(profile.Id);
    }

    // Profile.

    private StackPanel ProfileGroup()
    {
        StackPanel group = SettingsRows.Group("Profile", null, out StackPanel rows);
        _name.TextChanged += (_, _) => EditText(_name, profile => profile.Name, (profile, text) => profile with { Name = text });
        rows.Children.Add(SettingsRows.Row("Name", "Shown in the tab's profile menu.", _name));
        rows.Children.Add(SettingsRows.Divider());

        foreach (string hex in ProfileColors.Hexes)
        {
            var dot = SettingsRows.Dot(16);
            dot.Fill = TabColors.Brush(TabStrip.ProfileColor(hex));
            var ring = new Border
            {
                Child = dot,
                Padding = new Thickness(2),
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(12),
                BorderBrush = new SolidColorBrush(Colors.Transparent),
            };
            var swatch = new Button
            {
                Content = ring,
                Padding = new Thickness(0),
                MinWidth = 0,
                MinHeight = 0,
                CornerRadius = new CornerRadius(12),
            };
            TabStrip.StyleButton(swatch, new SolidColorBrush(Colors.Transparent), PaletteResources.Brush("HoverFillBrush"),
                PaletteResources.Brush("PressedFillBrush"));
            AutomationProperties.SetName(swatch, hex);
            swatch.Click += (_, _) =>
            {
                if (_shownId is { } id)
                    Modify(id, profile => profile with { Color = hex });
            };
            _swatchRings.Add((hex, swatch, ring));
            _swatches.Children.Add(swatch);
        }

        rows.Children.Add(SettingsRows.Row("Color", "Marks the tabs that use this profile.", _swatches));
        rows.Children.Add(SettingsRows.Divider());

        _default.Toggled += (_, _) => SetDefault(_default.IsOn);
        rows.Children.Add(SettingsRows.Row("Default profile", "New tabs whose repo has no remembered profile use it.", _default));
        rows.Children.Add(SettingsRows.Divider());

        rows.Children.Add(SettingsRows.Row("Accounts", "Code host accounts, one per host.", _accounts));
        return group;
    }

    private void SetDefault(bool on)
    {
        if (_shownId is not { } id || _library.Store is not { } store || (store.DefaultProfileId == id) == on)
            return;
        _ = _library.UpdateAsync(latest => on
            ? latest with { DefaultProfileId = id }
            : latest.DefaultProfileId == id ? latest with { DefaultProfileId = null } : latest);
    }

    // Identity.

    private StackPanel IdentityGroup(out TextBlock importCaption)
    {
        StackPanel group = SettingsRows.Group("Commit identity", null, out StackPanel rows);
        _identityName.TextChanged += (_, _) => EditText(_identityName, profile => profile.Identity.Name,
            (profile, text) => profile with { Identity = profile.Identity with { Name = text } });
        _identityEmail.TextChanged += (_, _) => EditText(_identityEmail, profile => profile.Identity.Email,
            (profile, text) => profile with { Identity = profile.Identity with { Email = text } });
        rows.Children.Add(SettingsRows.Row("Name", "user.name of the commits made in its tabs.", _identityName));
        rows.Children.Add(SettingsRows.Divider());
        StackPanel email = SettingsRows.Label("Email", "user.email; also the comment of a key generated for it.", out _);
        email.Children.Add(_identityMissing);
        rows.Children.Add(SettingsRows.Row(email, _identityEmail));
        rows.Children.Add(SettingsRows.Divider());
        StackPanel global = SettingsRows.Label("Global git config", null, out importCaption);
        _import.Click += (_, _) => _ = ImportGlobalAsync();
        rows.Children.Add(SettingsRows.Row(global, _import));
        return group;
    }

    /// <summary>
    /// Reads <c>git config --global user.name/user.email</c> off the UI thread with the app's git, then fills the shown
    /// profile with it; an unset key leaves its field as it was.
    /// </summary>
    private async Task ImportGlobalAsync()
    {
        if (_importing || _shownId is not { } id)
            return;
        _importing = true;
        _importError = null;
        ShowImport();
        string? gitPath = _window.Manager.Preferences.Get<string>(PrefKey.GitPath);
        try
        {
            ProfileIdentity identity = await Task.Run(() => GlobalIdentityAsync(gitPath));
            if (_closed)
                return;
            if (identity.Name.Length == 0 && identity.Email.Length == 0)
            {
                _importError = "Your global git config sets no user.name or user.email.";
                return;
            }

            Modify(id, profile => profile with
            {
                Identity = new ProfileIdentity(
                    identity.Name.Length == 0 ? profile.Identity.Name : identity.Name,
                    identity.Email.Length == 0 ? profile.Identity.Email : identity.Email),
            });
        }
        catch (Exception error)
        {
            _importError = "git config could not be read: " + DisplayText.Sanitize(error.Message, 300);
        }
        finally
        {
            _importing = false;
            if (!_closed)
                ShowImport();
        }
    }

    /// <summary>The user's global <c>user.name</c> and <c>user.email</c> (empty when unset), read with the read
    /// environment from a folder that is no repo, so no repo's config is involved. Worker thread.</summary>
    private static async Task<ProfileIdentity> GlobalIdentityAsync(string? gitPath)
    {
        GitExecutable git = await GitWarmup.GitAsync(gitPath).ConfigureAwait(false);
        var runner = new GitRunner(git.ExecutablePath);
        Dictionary<string, string> env = GitInvocation.Environment(
            null, GitInvocation.BaseEnvironment(gitExecutable: git.ExecutablePath), GitInvocation.Access.Read([]));
        string cwd = Environment.SystemDirectory is { Length: > 0 } system ? system : System.IO.Path.GetTempPath();
        async Task<string> Read(string key)
        {
            // Exit 1: the key is not set.
            GitResult result = await runner.RunAsync(["config", "--global", "--get", key], cwd, env,
                timeout: TimeSpan.FromSeconds(10), allowedExitCodes: [0, 1]).ConfigureAwait(false);
            return result.ExitCode == 0 ? result.Text.Trim() : string.Empty;
        }

        return new ProfileIdentity(await Read("user.name").ConfigureAwait(false), await Read("user.email").ConfigureAwait(false));
    }

    private void ShowImport()
    {
        _import.Content = _importing ? "Reading…" : "Import";
        _import.IsEnabled = !_importing;
        SettingsRows.SetCaption(_importCaption, "Copies user.name and user.email from git config --global.", _importError);
    }

    // Signing.

    private StackPanel SigningGroup(out Grid gpgRow, out TextBlock gpgCaption)
    {
        StackPanel group = SettingsRows.Group("Commit signing", null, out StackPanel rows);
        var segments = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        for (int index = 0; index < _methods.Length; index++)
        {
            int method = index;
            Button button = _methods[index];
            button.CornerRadius = new CornerRadius(14);
            // Styled once; FillProfile sets the selected one's Background.
            TabStrip.StyleButton(button, new SolidColorBrush(Colors.Transparent), PaletteResources.Brush("HoverFillBrush"),
                PaletteResources.Brush("PressedFillBrush"));
            button.Click += (_, _) => SetSigning(method);
            segments.Children.Add(button);
        }

        rows.Children.Add(SettingsRows.Row("Sign with",
            "Passed to git for this profile's tabs only; your git config is not changed.", segments));

        _gpgKey.TextChanged += (_, _) => EditText(_gpgKey,
            profile => profile.Signing is ProfileSigning.Gpg gpg ? gpg.KeyID : string.Empty,
            (profile, text) => profile.Signing is ProfileSigning.Gpg ? profile with { Signing = new ProfileSigning.Gpg(text) } : profile);
        StackPanel gpgLabel = SettingsRows.Label("GPG key", null, out gpgCaption);
        gpgRow = SettingsRows.Row(gpgLabel, _gpgKey);
        rows.Children.Add(_gpgDivider);
        rows.Children.Add(gpgRow);
        rows.Children.Add(_sshDivider);
        rows.Children.Add(_sshKey.Root);
        rows.Children.Add(SettingsRows.Divider());

        _signByDefault.Toggled += (_, _) =>
        {
            if (_shownId is not { } id || _library.Store?.ProfileById(id) is not { } profile)
                return;
            bool on = _signByDefault.IsOn;
            if (on == (profile.SignByDefault && profile.Signing.IsUsable))
                return;
            Modify(id, latest => latest with { SignByDefault = on });
        };
        rows.Children.Add(SettingsRows.Row("Sign commits by default", "Every commit made in its tabs is signed.", _signByDefault));
        return group;
    }

    /// <summary>A new method starts from what the profile already has: an SSH signing key defaults to its SSH key's
    /// <c>.pub</c>. 0 none, 1 GPG, 2 SSH.</summary>
    private void SetSigning(int method)
    {
        if (_shownId is not { } id)
            return;
        Modify(id, profile => method switch
        {
            1 when profile.Signing is ProfileSigning.Gpg => profile,
            1 => profile with { Signing = new ProfileSigning.Gpg(string.Empty) },
            2 when profile.Signing is ProfileSigning.Ssh => profile,
            2 => profile with
            {
                Signing = new ProfileSigning.Ssh(profile.Ssh is ProfileSshKey.KeyFile file ? file.Path + ".pub" : string.Empty),
            },
            _ => profile with { Signing = new ProfileSigning.None() },
        });
    }

    // Filling.

    private void FillProfile(Profile profile, bool isDefault)
    {
        bool switched = _shownId != profile.Id;
        _shownId = profile.Id;

        SettingsRows.Fill(_name, profile.Name, switched);
        foreach ((string hex, Button swatch, Border ring) in _swatchRings)
        {
            bool selected = string.Equals(hex, profile.Color, StringComparison.OrdinalIgnoreCase);
            ring.BorderBrush = selected ? new SolidColorBrush(Colors.White) : new SolidColorBrush(Colors.Transparent);
            AutomationProperties.SetItemStatus(swatch, selected ? "Selected" : string.Empty);
        }

        _default.IsOn = isDefault;
        _accounts.Children.Clear();
        if (profile.Accounts.Count == 0)
            _accounts.Children.Add(new TextBlock { Text = "None", FontSize = 13, Foreground = SettingsRows.Secondary });
        foreach (HostingAccount account in profile.Accounts)
        {
            _accounts.Children.Add(new TextBlock
            {
                Text = AccountTitle(account),
                FontSize = 13,
                MaxWidth = 320,
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Right,
            });
        }

        SettingsRows.Fill(_identityName, profile.Identity.Name, switched);
        SettingsRows.Fill(_identityEmail, profile.Identity.Email, switched);
        _identityMissing.Visibility = string.IsNullOrWhiteSpace(profile.Identity.Name) || string.IsNullOrWhiteSpace(profile.Identity.Email)
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (switched)
            _importError = null;
        ShowImport();

        int method = profile.Signing switch
        {
            ProfileSigning.Gpg => 1,
            ProfileSigning.Ssh => 2,
            _ => 0,
        };
        for (int index = 0; index < _methods.Length; index++)
        {
            bool selected = index == method;
            Button button = _methods[index];
            button.Background = selected
                ? new SolidColorBrush(PaletteResources.Color("SelectedFillColor"))
                : new SolidColorBrush(Colors.Transparent);
            button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            AutomationProperties.SetItemStatus(button, selected ? "Selected" : string.Empty);
        }

        bool gpg = profile.Signing is ProfileSigning.Gpg;
        _gpgDivider.Visibility = gpg ? Visibility.Visible : Visibility.Collapsed;
        _gpgRow.Visibility = gpg ? Visibility.Visible : Visibility.Collapsed;
        if (profile.Signing is ProfileSigning.Gpg key)
        {
            SettingsRows.Fill(_gpgKey, key.KeyID, switched);
            SettingsRows.SetCaption(_gpgCaption,
                "Signing needs gpg and a pinentry program; git never asks for the passphrase here.",
                key.IsUsable ? null : NoKeyMessage);
        }

        bool ssh = profile.Signing is ProfileSigning.Ssh;
        _sshDivider.Visibility = ssh ? Visibility.Visible : Visibility.Collapsed;
        _sshKey.Root.Visibility = ssh ? Visibility.Visible : Visibility.Collapsed;
        _sshKey.Show(profile.Id, profile.Signing is ProfileSigning.Ssh signing ? signing.KeyPath : string.Empty);

        _signByDefault.IsOn = profile.SignByDefault && profile.Signing.IsUsable;
        _signByDefault.IsEnabled = profile.Signing.IsUsable;
    }

    /// <summary>A field's edit: saved into the shown profile unless the field only shows the stored value (a fill, or
    /// the sanitized form of it).</summary>
    private void EditText(TextBox box, Func<Profile, string> get, Func<Profile, string, Profile> set)
    {
        if (_shownId is not { } id || _library.Store?.ProfileById(id) is not { } profile)
            return;
        string text = box.Text;
        if (string.Equals(text, DisplayText.Sanitize(get(profile)), StringComparison.Ordinal))
            return;
        Modify(id, latest => set(latest, text));
    }

    /// <summary>"GitHub · login" on the kind's public site, "&lt;provider&gt; · login @ host[/base path]" elsewhere
    /// (the Mac's accountTitle), sanitized.</summary>
    private static string AccountTitle(HostingAccount account)
    {
        string host = account.Host.ToLowerInvariant();
        bool publicSite = account.Kind switch
        {
            HostingKind.GitHub => host == "github.com",
            HostingKind.GitLab => host == "gitlab.com",
            HostingKind.BitbucketCloud => host == "bitbucket.org",
            HostingKind.AzureDevOps => host == "dev.azure.com",
            _ => false,
        };
        string provider = account.Kind switch
        {
            HostingKind.GitHub => publicSite ? "GitHub" : "GitHub Enterprise Server",
            HostingKind.GitLab => publicSite ? "GitLab" : "GitLab Self-Managed",
            HostingKind.BitbucketCloud => "Bitbucket",
            HostingKind.BitbucketDataCenter => "Bitbucket Data Center",
            HostingKind.AzureDevOps => "Azure DevOps",
            _ => "Account",
        };
        string address = account.BasePath is { Length: > 0 } path ? $"{account.Host}/{path}" : account.Host;
        return DisplayText.Sanitize(publicSite ? $"{provider} · {account.Login}" : $"{provider} · {account.Login} @ {address}");
    }

    /// <summary>A profile in the list (ProfileRow): its color dot, name and email, and a Default badge; a click selects
    /// it.</summary>
    private sealed class ProfileRow
    {
        private readonly Ellipse _dot = SettingsRows.Dot();
        private readonly TextBlock _name = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _email = new()
        {
            FontSize = 13,
            Opacity = 0.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        private readonly Border _badge;
        private readonly Border _capsule;
        private readonly Button _button;

        internal ProfileRow(Guid id, Action select)
        {
            Id = id;
            _badge = new Border
            {
                Background = PaletteResources.Brush("BrandAccentBrush"),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(8, 1, 8, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "Default",
                    FontSize = SettingsRows.CaptionSize,
                    FontWeight = FontWeights.Medium,
                    Foreground = new SolidColorBrush(PaletteResources.Color("OnAccentColor")),
                },
            };
            _dot.VerticalAlignment = VerticalAlignment.Center;
            var line = new Grid { ColumnSpacing = 8 };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_name, 1);
            Grid.SetColumn(_email, 2);
            Grid.SetColumn(_badge, 3);
            line.Children.Add(_dot);
            line.Children.Add(_name);
            line.Children.Add(_email);
            line.Children.Add(_badge);

            _button = new Button
            {
                Content = line,
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(14),
            };
            TabStrip.StyleButton(_button, new SolidColorBrush(Colors.Transparent), PaletteResources.Brush("HoverFillBrush"),
                PaletteResources.Brush("PressedFillBrush"));
            _button.Click += (_, _) => select();
            _capsule = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                IsHitTestVisible = false,
            };
            Root = new Grid { Children = { _capsule, _button } };
        }

        internal Guid Id { get; }

        internal Grid Root { get; }

        internal void Update(Profile profile, bool isDefault, bool selected)
        {
            _dot.Fill = TabColors.Brush(TabStrip.ProfileColor(profile.Color));
            string name = SettingsRows.ProfileName(profile);
            _name.Text = name;
            _email.Text = DisplayText.Sanitize(profile.Identity.Email);
            _badge.Visibility = isDefault ? Visibility.Visible : Visibility.Collapsed;
            _capsule.Background = selected
                ? new SolidColorBrush(PaletteResources.Color("SelectedFillColor"))
                : new SolidColorBrush(Colors.Transparent);
            _capsule.BorderBrush = selected
                ? new SolidColorBrush(PaletteResources.Color("SelectedBorderColor"))
                : new SolidColorBrush(Colors.Transparent);
            AutomationProperties.SetName(_button, isDefault ? $"{name}, default" : name);
            AutomationProperties.SetItemStatus(_button, selected ? "Selected" : string.Empty);
        }
    }
}

/// <summary>The colors a profile can take: the graph's lane colors, stored as <c>#RRGGBB</c> (ProfileColors at
/// 24127bc). UI thread (they come from the palette).</summary>
internal static class ProfileColors
{
    private static IReadOnlyList<string>? _hexes;

    internal static IReadOnlyList<string> Hexes => _hexes ??= Enumerable.Range(0, TabColors.LaneCount)
        .Select(index => TabColors.Lane(index))
        .Select(color => $"#{color.R:X2}{color.G:X2}{color.B:X2}")
        .ToList();
}
