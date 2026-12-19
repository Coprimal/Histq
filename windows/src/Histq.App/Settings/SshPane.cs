// Settings › SSH (task 7.2), ported from App/Settings/SSHSettings.swift at 24127bc: per profile, ssh-agent or one key
// file, the public key to copy, Generate Key, and the BatchMode note. Histq runs ssh with BatchMode=yes, so it never
// asks for a passphrase: a passphrase key must be in ssh-agent. Also the key path helpers both panes share (the Mac's
// ProfileLibrary absolutePath/abbreviated/keyFiles/chooseFile, and its KeyPathRow). Not ported: the DEBUG
// -HistqGenerateKey hook.
using System.Diagnostics;
using Histq.App.Shell.Tabs;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace Histq.App.Settings;

internal static partial class SettingsPanes
{
    static partial void CreateSsh(SettingsWindow window, ref UIElement? pane) => pane = new SshPane(window);
}

/// <summary>Key paths as the panes take and show them. Pure string work unless said.</summary>
internal static class KeyPaths
{
    internal const string FullPathMessage = "Enter a full path (starting with a drive letter or ~).";

    internal const string RefusedMessage = "A network (UNC) or device path is never used for a key: choose a file on this PC.";

    internal const string LinkMessage =
        "A link (a symlink or junction) is never used for a key, its .pub or its folder: choose the file itself.";

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>
    /// <paramref name="text"/> as an absolute path: trimmed, a leading <c>~</c> expanded to the user's folder,
    /// normalized. Null for an empty or relative path: key paths are stored absolute, because ssh and git run with the
    /// repo as their folder. A UNC or device path comes back as is: check <see cref="IsRefused"/> before using it.
    /// </summary>
    internal static string? Absolute(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.Length == 0)
            return null;
        if (IsRefused(trimmed))
            return trimmed;
        if (trimmed[0] == '~' && (trimmed.Length == 1 || trimmed[1] is '\\' or '/'))
            trimmed = System.IO.Path.Join(Home, trimmed[1..].TrimStart('\\', '/'));
        if (!System.IO.Path.IsPathFullyQualified(trimmed))
            return null;
        try
        {
            return System.IO.Path.GetFullPath(trimmed);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or System.IO.PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>A UNC or device path (<see cref="SshKeyGenerator.IsUncOrDevicePath"/>): never opened, never stored.</summary>
    internal static bool IsRefused(string path) => SshKeyGenerator.IsUncOrDevicePath(path);

    /// <summary>
    /// Whether the folder of absolute <paramref name="path"/>, the key itself or its <c>.pub</c> is a reparse point (a
    /// symlink or junction, which could lead ssh or git to a share), read without following any: the folder first, so a
    /// linked folder is never gone through. A missing entry is no link; one whose attributes cannot be read is not
    /// refused here (the key check says it cannot be read). Call it only after <see cref="IsRefused"/> said no. Disk:
    /// worker thread; never throws.
    /// </summary>
    internal static bool IsLink(string path)
    {
        string? folder = System.IO.Path.GetDirectoryName(path);
        if (folder is not null && (IsReparsePoint(folder) || AncestorIsLink(folder)))
            return true;
        return IsReparsePoint(path) || IsReparsePoint(path + ".pub");
    }

    /// <summary>Whether a folder above <paramref name="folder"/> is a reparse point: every ancestor up to the drive
    /// root, or, for a key below the user's profile folder, only those below it (the profile folder itself and what is
    /// above it, such as a OneDrive-redirected profile, are not judged). Never throws.</summary>
    private static bool AncestorIsLink(string folder)
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/');
        bool below = profile.Length > 0 && folder.Length > profile.Length
            && folder.StartsWith(profile, StringComparison.OrdinalIgnoreCase) && folder[profile.Length] is '\\' or '/';
        for (string? ancestor = System.IO.Path.GetDirectoryName(folder); ancestor is not null;
            ancestor = System.IO.Path.GetDirectoryName(ancestor))
        {
            if (below && ancestor.Length <= profile.Length)
                return false;
            if (IsReparsePoint(ancestor))
                return true;
        }

        return false;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(System.IO.FileAttributes.ReparsePoint);
        }
        catch (Exception error)
        {
            if (error is not (FileNotFoundException or DirectoryNotFoundException))
                Trace.WriteLine($"Histq: key path attributes not read: {error.GetType().Name}");
            return false;
        }
    }

    /// <summary><paramref name="path"/> with the user's folder shown as <c>~</c>, for display (not sanitized).</summary>
    internal static string Abbreviated(string path)
    {
        string home = Home.TrimEnd('\\', '/');
        if (home.Length > 0 && path.Length > home.Length && path.StartsWith(home, StringComparison.OrdinalIgnoreCase)
            && path[home.Length] is '\\' or '/')
        {
            return "~" + path[home.Length..];
        }

        return path;
    }

    /// <summary><see cref="Abbreviated"/>, sanitized: a path as a pane shows it.</summary>
    internal static string Shown(string path) => DisplayText.Sanitize(Abbreviated(path));
}

/// <summary>What is at a key path.</summary>
internal enum KeyFileState
{
    Ok,
    Missing,

    /// <summary>A reparse point (a symlink or junction).</summary>
    Link,

    /// <summary>A folder.</summary>
    NotAFile,
    Unreadable,

    /// <summary>A UNC or device path: not looked at.</summary>
    Refused,
}

/// <summary>What is on disk at a private key path and its <c>.pub</c> (ProfileLibrary.KeyFiles).</summary>
/// <param name="PublicKey">The public key line; null unless <c>&lt;path&gt;.pub</c> is a readable small text file.</param>
internal sealed record KeyFiles(KeyFileState Private, KeyFileState Public, string? PublicKey)
{
    /// <summary>A public key line is well under 16 KB; anything bigger is not one.</summary>
    private const int MaxPublicKeyBytes = 16 * 1024;

    /// <summary>Looks at <paramref name="path"/> and its <c>.pub</c>: each exists, is no reparse point nor folder, and
    /// opens for reading. A UNC or device path is refused before anything touches it. Worker thread; never throws.</summary>
    internal static KeyFiles Check(string path)
    {
        if (KeyPaths.IsRefused(path))
            return new KeyFiles(KeyFileState.Refused, KeyFileState.Refused, null);
        KeyFileState privateState = Probe(path, null);
        string? publicKey = null;
        KeyFileState publicState = Probe(path + ".pub", stream => publicKey = ReadLine(stream));
        return new KeyFiles(privateState, publicState, publicKey);
    }

    private static KeyFileState Probe(string path, Action<FileStream>? read)
    {
        try
        {
            System.IO.FileAttributes attributes = File.GetAttributes(path);
            if (attributes.HasFlag(System.IO.FileAttributes.ReparsePoint))
                return KeyFileState.Link;
            if (attributes.HasFlag(System.IO.FileAttributes.Directory))
                return KeyFileState.NotAFile;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            read?.Invoke(stream);
            return KeyFileState.Ok;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return KeyFileState.Missing;
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: key file not read: {error.GetType().Name}");
            return KeyFileState.Unreadable;
        }
    }

    private static string? ReadLine(FileStream stream)
    {
        var buffer = new byte[MaxPublicKeyBytes];
        int length = 0;
        int read;
        while (length < buffer.Length && (read = stream.Read(buffer, length, buffer.Length - length)) > 0)
            length += read;
        if (length >= MaxPublicKeyBytes)
            return null;
        string line = System.Text.Encoding.UTF8.GetString(buffer, 0, length).Trim();
        return line.Length == 0 ? null : line;
    }
}

/// <summary>
/// A key path row (KeyPathRow): the path in a field (saved on Enter or when the field loses the focus, <c>~</c>
/// expanded, absolute only, never a UNC or device path nor a link: <see cref="KeyPaths.IsLink"/>, checked off the UI
/// thread before saving) and a Choose button (a file picker owned by the Settings window). It edits the profile
/// <see cref="Show"/> gave; a draft is saved into that profile only. UI thread.
/// </summary>
internal sealed class KeyPathRow
{
    /// <summary>A file picker is open (one at a time).</summary>
    private static bool _picking;

    private readonly SettingsWindow _window;
    private readonly string _hint;
    private readonly string? _emptyError;
    private readonly Action<Guid, string> _onChange;
    private readonly TextBox _field;
    private readonly TextBlock _caption;

    private Guid _profileId;
    private string _path = string.Empty;
    private string? _error;
    private bool _closed;

    /// <summary>The number of the last path to save (typed or picked): an older one's link check ends unsaved.</summary>
    private int _saving;

    /// <param name="emptyError">Shown in red instead of the hint while no path is saved (a required key).</param>
    /// <param name="onChange">The profile and its new absolute path, or "" when the field was cleared.</param>
    internal KeyPathRow(SettingsWindow window, string title, string hint, string? emptyError, Action<Guid, string> onChange)
    {
        _window = window;
        _hint = hint;
        _emptyError = emptyError;
        _onChange = onChange;
        window.Closed += (_, _) => _closed = true;
        _field = SettingsRows.Field(title, @"~\.ssh\id_ed25519", 260);
        _field.KeyDown += OnFieldKeyDown;
        _field.LostFocus += (_, _) => Commit();
        Button choose = SettingsRows.Button("Choose");
        AutomationProperties.SetName(choose, $"Choose {title}");
        choose.Click += (_, _) => _ = ChooseAsync();
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _field, choose } };
        Root = SettingsRows.Row(SettingsRows.Label(title, hint, out _caption), controls);
    }

    internal Grid Root { get; }

    /// <summary>Shows <paramref name="path"/> of profile <paramref name="profileId"/>. Another profile drops the draft
    /// and the error; the same one keeps a draft being typed.</summary>
    internal void Show(Guid profileId, string path)
    {
        bool switched = profileId != _profileId;
        _profileId = profileId;
        _path = path;
        if (switched)
            _error = null;
        string shown = path.Length == 0 ? string.Empty : KeyPaths.Shown(path);
        if (switched || _field.FocusState == FocusState.Unfocused)
        {
            if (!string.Equals(_field.Text, shown, StringComparison.Ordinal))
                _field.Text = shown;
        }

        ShowCaption();
    }

    private void ShowCaption() =>
        SettingsRows.SetCaption(_caption, _hint, _error ?? (_path.Length == 0 ? _emptyError : null));

    private void OnFieldKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
            return;
        e.Handled = true;
        Commit();
    }

    private void Commit()
    {
        _saving++;
        string text = _field.Text.Trim();
        // Unchanged: the field shows the saved path (abbreviated and sanitized, so never parsed back).
        if (string.Equals(text, _path.Length == 0 ? string.Empty : KeyPaths.Shown(_path), StringComparison.Ordinal))
        {
            _error = null;
            ShowCaption();
            return;
        }

        if (text.Length == 0)
        {
            _error = null;
            if (_path.Length != 0)
                _onChange(_profileId, string.Empty);
            ShowCaption();
            return;
        }

        string? absolute = KeyPaths.Absolute(text);
        if (absolute is null || KeyPaths.IsRefused(absolute))
        {
            _error = absolute is null ? KeyPaths.FullPathMessage : KeyPaths.RefusedMessage;
            ShowCaption();
            return;
        }

        _ = SaveAsync(absolute);
    }

    /// <summary>Saves <paramref name="path"/> (absolute, not refused) into the shown profile once the link check
    /// (<see cref="KeyPaths.IsLink"/>, off the UI thread) said no; a link shows <see cref="KeyPaths.LinkMessage"/>.
    /// Nothing when the window closed, another profile is shown or a newer path was given meanwhile.</summary>
    /// <param name="shown">The field's new text (a picked path), set once the path is taken.</param>
    private async Task SaveAsync(string path, string? shown = null)
    {
        int saving = _saving;
        Guid profileId = _profileId;
        bool link;
        try
        {
            link = await Task.Run(() => KeyPaths.IsLink(path));
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: key path not checked: {error.GetType().Name}");
            return;
        }

        if (_closed || saving != _saving || profileId != _profileId)
            return;
        if (link)
        {
            _error = KeyPaths.LinkMessage;
            ShowCaption();
            return;
        }

        if (shown is not null)
            _field.Text = shown;
        _error = null;
        ShowCaption();
        if (!string.Equals(path, _path, StringComparison.Ordinal))
            _onChange(_profileId, path);
    }

    /// <summary>Choose: a file picker owned by the Settings window (any file: keys have no extension); the picked path is
    /// saved as if typed.</summary>
    private async Task ChooseAsync()
    {
        if (_picking)
            return;
        _picking = true;
        Guid profileId = _profileId;
        string? path;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            // An unpackaged app's picker needs its owner window.
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_window));
            StorageFile? file = await picker.PickSingleFileAsync();
            path = file?.Path;
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: key picker failed: {error.Message}");
            return;
        }
        finally
        {
            _picking = false;
        }

        if (_closed || string.IsNullOrEmpty(path) || profileId != _profileId)
            return;
        _saving++;
        if (KeyPaths.IsRefused(path))
        {
            _error = KeyPaths.RefusedMessage;
            ShowCaption();
            return;
        }

        await SaveAsync(path, KeyPaths.Shown(path));
    }
}

/// <summary>
/// Settings › SSH: the shared profile's SSH key (ssh-agent or one key file), the key check (off the UI thread, a
/// skeleton line until it ends), Generate Key and the passphrase note. Built once; updated in place as the Profiles
/// pane is. UI thread.
/// </summary>
internal sealed partial class SshPane : StackPanel
{
    private readonly SettingsWindow _window;
    private readonly ProfileLibrary _library;

    private readonly StackPanel _skeleton = new() { Spacing = SettingsWindow.CardSpacing };
    private readonly StackPanel _failed;
    private readonly TextBlock _loadError;
    private readonly StackPanel _noProfiles;
    private readonly StackPanel _content = new() { Spacing = SettingsWindow.CardSpacing };

    // Profile.
    private readonly Ellipse _dot = SettingsRows.Dot();
    private readonly DropDownButton _picker = new() { MinHeight = 28 };
    private readonly MenuFlyout _pickerMenu = new();

    // Key.
    private readonly ToggleSwitch _agent = SettingsRows.Switch("Use ssh-agent");
    private readonly Border _keyDivider = SettingsRows.Divider();
    private readonly KeyPathRow _keyPath;
    private readonly Border _publicDivider = SettingsRows.Divider();
    private readonly Grid _publicRow;
    private readonly TextBlock _publicKey = new()
    {
        FontSize = SettingsRows.CaptionSize,
        FontFamily = new FontFamily(SettingsRows.MonoFont),
        Foreground = SettingsRows.Secondary,
        TextTrimming = TextTrimming.CharacterEllipsis,
        IsTextSelectionEnabled = true,
        MaxWidth = 420,
    };
    private readonly TextBlock _publicProblem = SettingsRows.ErrorText();
    private readonly Border _publicSkeleton = new()
    {
        Width = 220,
        Height = 11,
        CornerRadius = new CornerRadius(5.5),
        HorizontalAlignment = HorizontalAlignment.Left,
    };
    private readonly Button _copy = SettingsRows.Button("Copy Public Key");

    private readonly TextBlock _saveError = SettingsRows.ErrorText();

    /// <summary>The profile shown; another one resets "agent off picked".</summary>
    private Guid? _shownId;

    /// <summary>"Use ssh-agent" turned off while no key path is saved yet: the path row shows, the agent is still used.</summary>
    private bool _agentOffPicked;

    /// <summary>The key path checked last (null: none), and the check's number, so an older check never shows.</summary>
    private string? _checkedPath;
    private bool _checked;
    private int _check;
    private KeyFiles? _keyFiles;
    private bool _closed;

    internal SshPane(SettingsWindow window)
    {
        _window = window;
        _library = window.Profiles;
        Spacing = SettingsWindow.CardSpacing;
        _publicSkeleton.Background = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor"));

        foreach (int rows in new[] { 1, 3, 1 })
            _skeleton.Children.Add(SettingsRows.SkeletonCard(rows));
        _failed = SettingsRows.FailedGroup(_library, out _loadError);
        _noProfiles = NoProfilesGroup();

        _keyPath = new KeyPathRow(window, "Private key", "Its public key is the same path with .pub.", null,
            (id, path) => Modify(id, profile => profile with
            {
                Ssh = path.Length == 0 ? new ProfileSshKey.Agent() : new ProfileSshKey.KeyFile(path),
            }));
        _content.Children.Add(ProfileGroup());
        _content.Children.Add(KeyGroup(out _publicRow));
        _content.Children.Add(NewKeyGroup());
        _saveError.Margin = new Thickness(12, 0, 12, 0);
        _content.Children.Add(_saveError);

        Children.Add(_skeleton);
        Children.Add(_failed);
        Children.Add(_noProfiles);
        Children.Add(_content);
        Children.Add(PassphraseGroup());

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

    private void Modify(Guid id, Func<Profile, Profile> change) =>
        _ = _library.UpdateAsync(store => store.ProfileById(id) is { } profile ? store.Upsert(change(profile)) : store);

    private void Refresh()
    {
        if (_closed)
            return;
        ProfileLibraryState state = _library.State;
        ProfileStore? store = _library.Store;
        bool loaded = state == ProfileLibraryState.Loaded && store is not null;
        Profile? current = loaded ? ProfilesPane.Current(store!, _window.ProfileId) : null;
        _skeleton.Visibility = state is ProfileLibraryState.Idle or ProfileLibraryState.Loading ? Visibility.Visible : Visibility.Collapsed;
        _failed.Visibility = state == ProfileLibraryState.Failed ? Visibility.Visible : Visibility.Collapsed;
        _noProfiles.Visibility = loaded && current is null ? Visibility.Visible : Visibility.Collapsed;
        _content.Visibility = current is null ? Visibility.Collapsed : Visibility.Visible;
        SettingsRows.SetCaption(_loadError, null, DisplayText.Sanitize(_library.LoadError ?? "The profiles file could not be read."));
        if (current is null)
        {
            _shownId = null;
            CheckKey(null);
            return;
        }

        if (_shownId != current.Id)
            _agentOffPicked = false;
        _shownId = current.Id;
        FillPicker(store!, current);

        string? path = current.Ssh is ProfileSshKey.KeyFile file ? file.Path : null;
        bool usesAgent = path is null && !_agentOffPicked;
        _agent.IsOn = usesAgent;
        _keyDivider.Visibility = usesAgent ? Visibility.Collapsed : Visibility.Visible;
        _keyPath.Root.Visibility = usesAgent ? Visibility.Collapsed : Visibility.Visible;
        _keyPath.Show(current.Id, path ?? string.Empty);
        _publicDivider.Visibility = path is null ? Visibility.Collapsed : Visibility.Visible;
        _publicRow.Visibility = path is null ? Visibility.Collapsed : Visibility.Visible;
        CheckKey(path);

        string? saveError = _library.SaveError;
        _saveError.Text = DisplayText.Sanitize(saveError);
        _saveError.Visibility = saveError is null ? Visibility.Collapsed : Visibility.Visible;
    }

    // Profile.

    private StackPanel ProfileGroup()
    {
        StackPanel group = SettingsRows.Group("Profile", null, out StackPanel rows);
        _picker.Flyout = _pickerMenu;
        AutomationProperties.SetName(_picker, "Profile");
        StackPanel label = SettingsRows.Label("SSH settings of", "Each profile has its own key, used by fetch, pull and push in its tabs.", out _);
        var title = (TextBlock)label.Children[0];
        label.Children.RemoveAt(0);
        _dot.VerticalAlignment = VerticalAlignment.Center;
        label.Children.Insert(0, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _dot, title } });
        rows.Children.Add(SettingsRows.Row(label, _picker));
        return group;
    }

    private void FillPicker(ProfileStore store, Profile current)
    {
        _dot.Fill = TabColors.Brush(TabStrip.ProfileColor(current.Color));
        _picker.Content = SettingsRows.ProfileName(current);
        _pickerMenu.Items.Clear();
        foreach (Profile profile in store.Profiles)
        {
            Guid id = profile.Id;
            var item = new ToggleMenuFlyoutItem { Text = SettingsRows.ProfileName(profile), IsChecked = id == current.Id };
            item.Click += (_, _) => _window.ProfileId = id;
            _pickerMenu.Items.Add(item);
        }
    }

    private StackPanel NoProfilesGroup()
    {
        StackPanel group = SettingsRows.Group("SSH", null, out StackPanel rows);
        Button open = SettingsRows.Button("Open Profiles");
        open.Click += (_, _) => _window.Select("profiles");
        rows.Children.Add(SettingsRows.Row("No profiles yet",
            "SSH keys are set per profile. Without a profile, ssh uses ssh-agent and ~/.ssh/config.", open));
        return group;
    }

    // Key.

    private StackPanel KeyGroup(out Grid publicRow)
    {
        StackPanel group = SettingsRows.Group("Key", null, out StackPanel rows);
        _agent.Toggled += (_, _) => SetAgent(_agent.IsOn);
        rows.Children.Add(SettingsRows.Row("Use ssh-agent",
            "On: the keys ssh-agent and ~/.ssh/config offer. Off: only the key file below.", _agent));
        rows.Children.Add(_keyDivider);
        rows.Children.Add(_keyPath.Root);
        rows.Children.Add(_publicDivider);

        var label = new StackPanel { Spacing = 4 };
        label.Children.Add(new TextBlock { Text = "Public key", FontSize = 13 });
        label.Children.Add(_publicSkeleton);
        label.Children.Add(_publicKey);
        label.Children.Add(_publicProblem);
        _copy.Click += (_, _) => CopyPublicKey();
        publicRow = SettingsRows.Row(label, _copy);
        rows.Children.Add(publicRow);
        return group;
    }

    private void SetAgent(bool on)
    {
        if (_shownId is not { } id || _library.Store?.ProfileById(id) is not { } profile)
            return;
        bool usesAgent = profile.Ssh is ProfileSshKey.Agent && !_agentOffPicked;
        if (on == usesAgent)
            return;
        _agentOffPicked = !on;
        if (on)
            Modify(id, latest => latest with { Ssh = new ProfileSshKey.Agent() });
        Refresh();
    }

    /// <summary>Checks <paramref name="path"/> off the UI thread when it is not the one checked last; the public key row
    /// shows its skeleton until then.</summary>
    private void CheckKey(string? path)
    {
        if (_checked && string.Equals(path, _checkedPath, StringComparison.Ordinal))
        {
            ShowKeyFiles();
            return;
        }

        _checked = true;
        _checkedPath = path;
        int check = ++_check;
        _keyFiles = null;
        _copy.Content = "Copy Public Key";
        ShowKeyFiles();
        if (path is not null)
            _ = CheckAsync(path, check);
    }

    private async Task CheckAsync(string path, int check)
    {
        KeyFiles files = await Task.Run(() => KeyFiles.Check(path));
        if (_closed || check != _check)
            return;
        _keyFiles = files;
        ShowKeyFiles();
    }

    private void ShowKeyFiles()
    {
        bool loading = _keyFiles is null;
        _publicSkeleton.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        _copy.IsEnabled = _keyFiles?.PublicKey is not null;
        string? problem = _keyFiles is { } files && _checkedPath is { } path ? Problem(files, path) : null;
        string key = problem is null ? DisplayText.Sanitize(_keyFiles?.PublicKey) : string.Empty;
        _publicKey.Text = key;
        _publicKey.Visibility = key.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(_publicKey, key);
        _publicProblem.Text = problem ?? string.Empty;
        _publicProblem.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Why the key at <paramref name="path"/> cannot be used or shown; null when its public key reads.</summary>
    private static string? Problem(KeyFiles files, string path)
    {
        string shown = KeyPaths.Shown(path);
        return files.Private switch
        {
            KeyFileState.Refused => KeyPaths.RefusedMessage,
            KeyFileState.Missing => $"No key at {shown}.",
            KeyFileState.Link => $"{shown} is a link (a symlink or junction).",
            KeyFileState.NotAFile => $"{shown} is a folder, not a key file.",
            KeyFileState.Unreadable => $"{shown} cannot be read.",
            _ => files.Public switch
            {
                KeyFileState.Ok when files.PublicKey is not null => null,
                KeyFileState.Missing => $"No {shown}.pub next to the key.",
                KeyFileState.Link => $"{shown}.pub is a link (a symlink or junction).",
                _ => $"{shown}.pub is not a readable public key.",
            },
        };
    }

    private void CopyPublicKey()
    {
        if (_keyFiles?.PublicKey is not { } key)
            return;
        _copy.Content = SettingsRows.Copy(key) ? "Copied" : "Clipboard busy";
    }

    // New key.

    private StackPanel NewKeyGroup()
    {
        StackPanel group = SettingsRows.Group("New key", null, out StackPanel rows);
        Button generate = SettingsRows.Button("Generate Key");
        generate.Click += (_, _) => _ = GenerateAsync();
        rows.Children.Add(SettingsRows.Row("Generate an ed25519 key",
            "Creates a key pair without a passphrase and uses it for this profile. It never replaces an existing file.",
            generate));
        return group;
    }

    /// <summary>Generate Key, then the key checked again: a key generated at the path the profile had already leaves
    /// the store as it was, so no change would check it.</summary>
    private async Task GenerateAsync()
    {
        if (_shownId is not { } id)
            return;
        await GenerateKeyDialog.ShowAsync(_window, id);
        if (_closed)
            return;
        _checked = false;
        Refresh();
    }

    // Note.

    private static StackPanel PassphraseGroup()
    {
        StackPanel group = SettingsRows.Group("Passphrases", null, out StackPanel rows);
        rows.Spacing = 6;
        rows.Children.Add(new TextBlock
        {
            Text = "Histq runs ssh with BatchMode=yes and never asks for a passphrase. Keep a passphrase key in "
                + "ssh-agent (the OpenSSH Authentication Agent service) once, from PowerShell:",
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
        });
        rows.Children.Add(new TextBlock
        {
            Text = @"ssh-add $HOME\.ssh\<key>",
            FontSize = 13,
            FontFamily = new FontFamily(SettingsRows.MonoFont),
            Foreground = SettingsRows.Secondary,
            IsTextSelectionEnabled = true,
        });
        return group;
    }
}
