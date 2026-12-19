// The Trust Host dialog (task 9.2), ported from HostKeySheet in App/Repo/RepoActionBar.swift at 24127bc (473-560) and
// the session's checkHostKey and trustHost (App/Repo/RepoSession.swift 6960-7000 at 24127bc): the host, its scanned
// SHA256 fingerprints to compare, and Trust Host, which appends them to known_hosts. The Mac's sheet also warns about a
// changed key ssh reported; here the session never offers that one (its toast says so), and the dialog only meets a
// changed key when known_hosts already has another key for the host as Trust writes.
using Histq.App.Settings;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Shell.Dialogs;

/// <summary>
/// A failed fetch's "Trust Host…": the host as inline code once resolved, its keys read at once off the UI thread
/// ("Reading the host's keys…" from the first frame, its spinner fading in after SpinnerDelay), then each key's type and
/// SHA256 fingerprint (sanitized, as code). Cancel is the default; Trust Host is off until the scan succeeded, then
/// writes known_hosts off the UI thread and closes the dialog. A scan that fails, a host Histq cannot tell, or a
/// known_hosts that already has another key for the host shows why, and nothing is written. Closing the dialog cancels
/// the scan; it cannot be closed while known_hosts is written. UI thread.
/// </summary>
internal sealed partial class TrustHostDialog : ContentDialog
{
    /// <summary>The most text elements of a message shown (git's or ssh-keyscan's words, an error's).</summary>
    private const int MessageLength = 300;

    /// <summary>The most text elements of a key type.</summary>
    private const int KeyTypeLength = 40;

    private const string KnownHostsPath = @"%USERPROFILE%\.ssh\known_hosts";

    private const string ChangedText = "known_hosts already has another key for this host. This can mean someone is "
        + "intercepting the connection. Histq will not replace the key: confirm the new key with the host's "
        + "administrator, then remove the old line from " + KnownHostsPath + " yourself.";

    private readonly HostKeyTrust.Resolver _resolve;
    private readonly Func<HostKeyTrust.Host, CancellationToken, Task<HostKeyTrust.Scan>> _scan;
    private readonly Func<HostKeyTrust.Scan, Task> _trust;
    private readonly CancellationTokenSource _cancel = new();
    private readonly StackPanel _hostLine = new() { Visibility = Visibility.Collapsed };
    private readonly StackPanel _status = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly ProgressRing _spinner;
    private readonly DispatcherQueueTimer _spinnerTimer;
    private readonly TextBlock _intro = new()
    {
        Text = "Compare these fingerprints with the ones the host publishes (for GitHub: its \"SSH key fingerprints\" "
            + "page). Trusting adds these keys to " + KnownHostsPath + ".",
        TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed,
    };
    private readonly RadioButtons _choices = new() { Visibility = Visibility.Collapsed };
    private readonly StackPanel _keys = new() { Spacing = 6, Visibility = Visibility.Collapsed };
    private readonly TextBlock _error = new()
    {
        Foreground = SettingsRows.Error,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true,
        Visibility = Visibility.Collapsed,
    };

    private HostKeyTrust.Scan? _scanned;
    private bool _reading;
    private bool _trusting;
    private bool _trusted;
    private bool _closed;

    private TrustHostDialog(
        XamlRoot root, HostKeyTrust.Resolver resolve,
        Func<HostKeyTrust.Host, CancellationToken, Task<HostKeyTrust.Scan>> scan, Func<HostKeyTrust.Scan, Task> trust)
    {
        _resolve = resolve;
        _scan = scan;
        _trust = trust;
        XamlRoot = root;
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style) && style is Style dialogStyle)
            Style = dialogStyle;
        Title = "Unknown host";
        PrimaryButtonText = "Trust Host";
        IsPrimaryButtonEnabled = false;
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.Close;

        _spinner = new ProgressRing
        {
            Width = PaletteResources.Double("SpinnerSize"),
            Height = PaletteResources.Double("SpinnerSize"),
            IsActive = true,
            Opacity = 0,
            OpacityTransition = new ScalarTransition { Duration = PaletteResources.TimeSpan("MotionStandardDuration") },
        };
        AutomationProperties.SetName(_spinner, "Reading the host's keys");
        _spinnerTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (_, _) =>
        {
            if (_reading)
                _spinner.Opacity = 1;
        };
        _status.Children.Add(_spinner);
        _status.Children.Add(new TextBlock { Text = "Reading the host's keys…", Foreground = SettingsRows.Secondary });
        AutomationProperties.SetLiveSetting(_error, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);

        var content = new StackPanel { Spacing = 10, MinWidth = 440 };
        content.Children.Add(_hostLine);
        content.Children.Add(_choices);
        content.Children.Add(_status);
        content.Children.Add(_intro);
        content.Children.Add(_keys);
        content.Children.Add(_error);
        Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        PrimaryButtonClick += OnTrustClick;
        Closing += (_, args) =>
        {
            // known_hosts is being written: the dialog closes by itself once it is.
            if (_trusting)
                args.Cancel = true;
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _spinnerTimer.Stop();
            _cancel.Cancel();
        };
        AutomationProperties.SetName(_choices, "Remote");
        Opened += (_, _) => _ = ReadAsync();
        SetReading(true);
    }

    /// <summary>
    /// Shows the dialog over <paramref name="root"/>'s window: <paramref name="host"/> resolves the host (null: Histq
    /// cannot tell which it is), <paramref name="scan"/> reads its keys and <paramref name="trust"/> writes them, each off
    /// the UI thread. True when the host was trusted (known_hosts written); false when cancelled, refused, or while
    /// another dialog is up there.
    /// </summary>
    public static async Task<bool> AskAsync(
        XamlRoot root, HostKeyTrust.Resolver host,
        Func<HostKeyTrust.Host, CancellationToken, Task<HostKeyTrust.Scan>> scan, Func<HostKeyTrust.Scan, Task> trust)
    {
        if (!DialogGate.TryEnter(root))
            return false;
        try
        {
            var dialog = new TrustHostDialog(root, host, scan, trust);
            await dialog.ShowAsync();
            return dialog._trusted;
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }

    /// <summary>Resolves the host, then scans it; the outcome shows unless the dialog closed meanwhile (which cancels
    /// both). Several hosts (ssh named none and several remotes have an ssh URL) are no guess: the remotes are listed by
    /// name and the chosen one is scanned; nothing is chosen by default.</summary>
    private async Task ReadAsync()
    {
        CancellationToken ct = _cancel.Token;
        try
        {
            IReadOnlyList<HostKeyTrust.RemoteHost> hosts = await _resolve(ct);
            if (_closed)
                return;
            if (hosts.Count == 0)
            {
                ShowError("Histq could not tell which host this is.");
                return;
            }

            if (hosts.Count > 1)
            {
                ShowChoices(hosts);
                return;
            }

            await ScanAsync(hosts[0], ct);
        }
        catch (OperationCanceledException) when (_closed)
        {
        }
        catch (Exception error)
        {
            if (!_closed)
                ShowError(Message(error));
        }
        finally
        {
            if (!_closed)
                SetReading(false);
        }
    }

    /// <summary>Scans <paramref name="found"/>'s host and shows its keys; Trust Host is on once they show.</summary>
    private async Task ScanAsync(HostKeyTrust.RemoteHost found, CancellationToken ct)
    {
        ShowHost(found);
        HostKeyTrust.Scan scan = await _scan(found.Host, ct);
        if (_closed)
            return;
        _scanned = scan;
        ShowKeys(scan);
        IsPrimaryButtonEnabled = true;
    }

    /// <summary>The remotes to pick from, none selected; picking one scans its host.</summary>
    private void ShowChoices(IReadOnlyList<HostKeyTrust.RemoteHost> hosts)
    {
        _hostLine.Children.Clear();
        _hostLine.Children.Add(new TextBlock
        {
            Text = "Histq cannot tell which remote failed. Choose the host to trust.",
            TextWrapping = TextWrapping.Wrap,
        });
        _hostLine.Visibility = Visibility.Visible;
        foreach (HostKeyTrust.RemoteHost each in hosts)
            _choices.Items.Add(DisplayText.Sanitize($"Remote {each.Remote}: {each.Host.KnownHostsName}", MessageLength));
        _choices.SelectionChanged += async (_, _) =>
        {
            int index = _choices.SelectedIndex;
            if (index < 0 || index >= hosts.Count || _closed)
                return;
            _choices.IsEnabled = false;
            SetReading(true);
            try
            {
                await ScanAsync(hosts[index], _cancel.Token);
            }
            catch (OperationCanceledException) when (_closed)
            {
            }
            catch (Exception error)
            {
                if (!_closed)
                    ShowError(Message(error));
            }
            finally
            {
                if (!_closed)
                {
                    SetReading(false);
                    // A failed scan can be tried again with another choice.
                    _choices.IsEnabled = _scanned is null;
                    if (_scanned is null)
                        _choices.SelectedIndex = -1;
                }
            }
        };
        _choices.Visibility = Visibility.Visible;
    }

    private void OnTrustClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // The dialog closes once known_hosts is written; a refusal shows in it.
        args.Cancel = true;
        if (_trusting || _trusted || _scanned is not { } scan)
            return;
        _ = TrustAsync(scan);
    }

    /// <summary>Writes <paramref name="scan"/> to known_hosts off the UI thread, then closes the dialog. A refusal (a
    /// changed key, a link) keeps Trust Host off; another failure (the file in use) lets it be tried again.</summary>
    private async Task TrustAsync(HostKeyTrust.Scan scan)
    {
        _trusting = true;
        IsPrimaryButtonEnabled = false;
        _error.Visibility = Visibility.Collapsed;
        try
        {
            await _trust(scan);
            _trusted = true;
            _trusting = false;
            if (!_closed)
                Hide();
        }
        catch (Exception error)
        {
            _trusting = false;
            if (error is HostKeyTrustError)
            {
                // Refused: nothing to trust any more, so the fingerprints and "Trusting adds…" go.
                _scanned = null;
                _intro.Visibility = Visibility.Collapsed;
                _keys.Visibility = Visibility.Collapsed;
            }
            if (!_closed)
            {
                ShowError(Message(error));
                IsPrimaryButtonEnabled = _scanned is not null;
            }
        }
    }

    private void SetReading(bool reading)
    {
        _reading = reading;
        _spinnerTimer.Stop();
        _spinner.Opacity = 0;
        _spinner.IsActive = reading;
        _status.Visibility = reading ? Visibility.Visible : Visibility.Collapsed;
        if (reading)
            _spinnerTimer.Start();
    }

    private void ShowHost(HostKeyTrust.RemoteHost found)
    {
        var text = new DialogText();
        if (found.Remote is not null)
            text.Text("Remote ").Code(DisplayText.Sanitize(found.Remote, KeyTypeLength)).Text(": ");
        TextBlock line = text.Code(found.Host.KnownHostsName).MessageBlock();
        line.IsTextSelectionEnabled = true;
        _hostLine.Children.Clear();
        _hostLine.Children.Add(line);
        _hostLine.Visibility = Visibility.Visible;
    }

    /// <summary>Each key's type over its fingerprint, both sanitized; the fingerprint as code.</summary>
    private void ShowKeys(HostKeyTrust.Scan scan)
    {
        _keys.Children.Clear();
        foreach (HostKeyTrust.Key key in scan.Keys)
        {
            var row = new StackPanel { Spacing = 1 };
            row.Children.Add(new TextBlock
            {
                Text = DisplayText.Sanitize(key.Type, KeyTypeLength),
                FontSize = SettingsRows.CaptionSize,
                Foreground = SettingsRows.Secondary,
            });
            TextBlock fingerprint = new DialogText().Code(key.Fingerprint).MessageBlock();
            fingerprint.IsTextSelectionEnabled = true;
            row.Children.Add(fingerprint);
            _keys.Children.Add(row);
        }

        _intro.Visibility = Visibility.Visible;
        _keys.Visibility = Visibility.Visible;
    }

    private void ShowError(string message)
    {
        _error.Text = message;
        AutomationProperties.SetName(_error, message);
        _error.Visibility = Visibility.Visible;
    }

    /// <summary>Why a scan or a trust failed, as the dialog says it: names and git's or ssh-keyscan's words with any URL
    /// credentials removed, sanitized and capped.</summary>
    private static string Message(Exception error) => error switch
    {
        HostKeyTrustError { Kind: HostKeyTrustErrorKind.KeyChanged } => ChangedText,
        HostKeyTrustError { Kind: HostKeyTrustErrorKind.ReparsePoint } =>
            KnownHostsPath + " is a link (a symlink or junction): Histq writes nothing there.",
        HostKeyTrustError { Kind: HostKeyTrustErrorKind.ToolNotFound } =>
            "ssh-keyscan was not found. Install the OpenSSH Client (Windows Settings › System › Optional features) or "
            + "Git for Windows.",
        HostKeyTrustError trust => Shown(trust.Message),
        GitError git => "ssh-keyscan failed: " + Shown(git.Message),
        _ => Shown(error.Message),
    };

    private static string Shown(string text) => DisplayText.Sanitize(DisplayText.RedactUrlCredentials(text), MessageLength);
}
