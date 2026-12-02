// The Generate Key dialog (task 7.2), ported from GenerateKeyModal in App/Settings/SSHSettings.swift at 24127bc: the
// new key's path and comment, Generate, then the public key to copy and the passphrase hint. The key has no passphrase
// (one given to ssh-keygen would show in its arguments); the hint says how to add one.
using Histq.App.Shell.Dialogs;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Settings;

/// <summary>
/// Generate SSH Key, over the Settings window. Generate validates the path and comment (SshKeyGenerator's rules) on the
/// UI thread, then runs ssh-keygen on a worker: the form is disabled at once and its spinner fades in after
/// SpinnerDelay. Once generated, the profile's SSH key is set to the new file (through ProfileLibrary.UpdateAsync) and
/// the public key shows with Copy. It cannot be closed while ssh-keygen runs. UI thread.
/// </summary>
internal sealed partial class GenerateKeyDialog : ContentDialog
{
    private readonly SettingsWindow _window;
    private readonly Guid _profileId;
    private readonly TextBox _path = SettingsRows.Field("Private key", @"~\.ssh\id_ed25519_work", 280);
    private readonly TextBox _comment = SettingsRows.Field("Comment", "jane@example.com", 280);
    private readonly StackPanel _form;
    private readonly TextBlock _error = SettingsRows.ErrorText();
    private readonly ProgressRing _spinner;
    private readonly DispatcherQueueTimer _spinnerTimer;
    private readonly StackPanel _result = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly TextBlock _publicKey = new()
    {
        FontFamily = new FontFamily(SettingsRows.MonoFont),
        FontSize = 13,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true,
    };
    private readonly TextBlock _commands = new()
    {
        FontFamily = new FontFamily(SettingsRows.MonoFont),
        FontSize = SettingsRows.CaptionSize,
        Foreground = SettingsRows.Secondary,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true,
    };
    private readonly Button _copy = SettingsRows.Button("Copy Public Key", prominent: true);

    private bool _running;
    private bool _done;
    private bool _closed;
    private string _generatedKey = string.Empty;

    private GenerateKeyDialog(SettingsWindow window, XamlRoot root, Guid profileId)
    {
        _window = window;
        _profileId = profileId;
        XamlRoot = root;
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style) && style is Style dialogStyle)
            Style = dialogStyle;
        Title = "Generate SSH Key";
        PrimaryButtonText = "Generate";
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.Primary;

        _spinner = new ProgressRing
        {
            Width = PaletteResources.Double("SpinnerSize"),
            Height = PaletteResources.Double("SpinnerSize"),
            IsActive = false,
            Opacity = 0,
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Left,
            OpacityTransition = new ScalarTransition { Duration = PaletteResources.TimeSpan("MotionStandardDuration") },
        };
        AutomationProperties.SetName(_spinner, "Generating");
        _spinnerTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (_, _) =>
        {
            if (_running)
                _spinner.Opacity = 1;
        };

        _form = Form();
        var content = new StackPanel { Spacing = 16, MinWidth = 480 };
        content.Children.Add(new TextBlock
        {
            Text = "An ed25519 key pair for this profile, written next to your other keys.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = SettingsRows.Secondary,
        });
        content.Children.Add(_form);
        content.Children.Add(Result());
        Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        _path.TextChanged += (_, _) => IsPrimaryButtonEnabled = !_running && _path.Text.Trim().Length > 0;
        FillDefaults();
        PrimaryButtonClick += OnGenerateClick;
        Closing += (_, args) =>
        {
            // ssh-keygen runs: the dialog stays until it ends (at most its 30 s timeout).
            if (_running)
                args.Cancel = true;
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _spinnerTimer.Stop();
        };
        Opened += (_, _) =>
        {
            _path.Focus(FocusState.Programmatic);
            _path.SelectAll();
        };
    }

    /// <summary>Shows the dialog for profile <paramref name="profileId"/> over <paramref name="window"/>; nothing while
    /// another dialog is up there.</summary>
    internal static async Task ShowAsync(SettingsWindow window, Guid profileId)
    {
        if (window.Content?.XamlRoot is not { } root || !DialogGate.TryEnter(root))
            return;
        try
        {
            await new GenerateKeyDialog(window, root, profileId).ShowAsync();
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }

    private StackPanel Form()
    {
        StackPanel group = SettingsRows.Group(null, null, out StackPanel rows);
        rows.Children.Add(SettingsRows.Row("Private key", "The public key is written next to it, with .pub.", _path));
        rows.Children.Add(SettingsRows.Divider());
        rows.Children.Add(SettingsRows.Row("Comment", "Ends the public key line; usually your email.", _comment));
        _error.Margin = new Thickness(0, 8, 0, 0);
        _error.Visibility = Visibility.Collapsed;
        rows.Children.Add(_error);
        _spinner.Margin = new Thickness(0, 8, 0, 0);
        rows.Children.Add(_spinner);
        return group;
    }

    private StackPanel Result()
    {
        StackPanel group = SettingsRows.Group("Public key",
            "The profile now uses this key. Add the public key to your Git host (on GitHub: Settings › SSH and GPG keys).",
            out StackPanel rows);
        rows.Children.Add(_publicKey);
        rows.Children.Add(SettingsRows.Divider());
        StackPanel label = SettingsRows.Label("Passphrase",
            "The key has none. To add one, then keep it in ssh-agent, run in PowerShell:", out _);
        label.Children.Add(_commands);
        _copy.Click += (_, _) => _copy.Content = SettingsRows.Copy(_generatedKey) ? "Copied" : "Clipboard busy";
        rows.Children.Add(SettingsRows.Row(label, _copy));
        _result.Children.Add(group);
        return _result;
    }

    /// <summary><c>~\.ssh\id_ed25519_&lt;profile name&gt;</c>, and the profile's email as the comment.</summary>
    private void FillDefaults()
    {
        if (_window.Profiles.Store?.ProfileById(_profileId) is not { } profile)
            return;
        string slug = new string(profile.Name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');
        _path.Text = @"~\.ssh\id_ed25519" + (slug.Length == 0 ? string.Empty : "_" + slug);
        _comment.Text = DisplayText.Sanitize(profile.Identity.Email);
    }

    private void OnGenerateClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // The dialog stays open: it shows the outcome.
        args.Cancel = true;
        if (_running || _done)
            return;
        string? absolute = KeyPaths.Absolute(_path.Text);
        if (absolute is null || KeyPaths.IsRefused(absolute))
        {
            ShowError(absolute is null ? KeyPaths.FullPathMessage : KeyPaths.RefusedMessage);
            return;
        }

        string comment = _comment.Text.Trim();
        try
        {
            SshKeyGenerator.ValidatePath(absolute);
            SshKeyGenerator.ValidateComment(comment);
        }
        catch (SshKeyGeneratorError error)
        {
            ShowError(Message(error));
            return;
        }

        _ = GenerateAsync(absolute, comment);
    }

    /// <summary>Runs ssh-keygen on a worker (its tool lookup and disk checks too), then sets the profile's SSH key to the
    /// new file, even when the window closed meanwhile (the key exists either way).</summary>
    private async Task GenerateAsync(string path, string comment)
    {
        SetRunning(true);
        string publicKey;
        try
        {
            publicKey = await Task.Run(() =>
                new SshKeyGenerator(GitInvocation.BaseEnvironment()).GenerateAsync(path, comment));
        }
        catch (Exception error)
        {
            if (!_closed)
            {
                SetRunning(false);
                ShowError(error is SshKeyGeneratorError generator ? Message(generator) : DisplayText.Sanitize(error.Message));
            }

            return;
        }

        Guid id = _profileId;
        _ = _window.Profiles.UpdateAsync(store => store.ProfileById(id) is { } profile
            ? store.Upsert(profile with { Ssh = new ProfileSshKey.KeyFile(path) })
            : store);
        if (_closed)
            return;
        SetRunning(false);
        ShowDone(path, publicKey);
    }

    private void SetRunning(bool running)
    {
        _running = running;
        _form.IsHitTestVisible = !running;
        _path.IsEnabled = !running;
        _comment.IsEnabled = !running;
        IsPrimaryButtonEnabled = !running && _path.Text.Trim().Length > 0;
        _spinner.IsActive = running;
        _spinner.Opacity = 0;
        _spinner.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        _spinnerTimer.Stop();
        if (running)
        {
            _error.Visibility = Visibility.Collapsed;
            _spinnerTimer.Start();
        }
    }

    private void ShowError(string message)
    {
        _error.Text = message;
        _error.Visibility = Visibility.Visible;
    }

    private void ShowDone(string path, string publicKey)
    {
        _done = true;
        _generatedKey = publicKey;
        _path.IsEnabled = false;
        _comment.IsEnabled = false;
        _publicKey.Text = DisplayText.Sanitize(publicKey);
        AutomationProperties.SetName(_publicKey, _publicKey.Text);
        string shown = DisplayText.Sanitize(path);
        _commands.Text = $"ssh-keygen -p -f \"{shown}\"\nssh-add \"{shown}\"";
        _result.Visibility = Visibility.Visible;
        PrimaryButtonText = string.Empty;
        CloseButtonText = "Done";
        DefaultButton = ContentDialogButton.Close;
        _copy.Focus(FocusState.Programmatic);
    }

    /// <summary>A refusal or failure as the dialog says it; names and ssh-keygen's text sanitized.</summary>
    private static string Message(SshKeyGeneratorError error) => error.Kind switch
    {
        SshKeyGeneratorErrorKind.InvalidComment => "The comment cannot start with - or hold a line break.",
        SshKeyGeneratorErrorKind.InvalidPath =>
            "That path cannot be used: it must be a full file path on this PC whose name does not start with -.",
        SshKeyGeneratorErrorKind.KeyExists => $"{KeyPaths.Shown(error.Value)} already exists. Histq never replaces a key.",
        SshKeyGeneratorErrorKind.ReparsePoint =>
            $"{KeyPaths.Shown(error.Value)} is a link (a symlink or junction): no key is written there.",
        SshKeyGeneratorErrorKind.ToolNotFound => $"{DisplayText.Sanitize(error.Value)} was not found.",
        SshKeyGeneratorErrorKind.Failed => "ssh-keygen failed: " + DisplayText.Sanitize(error.Value, 300),
        _ => DisplayText.Sanitize(error.Message),
    };
}
