// The Add Account dialog of Settings › Integrations (task 6.2): one code host account for the profile, by signing in
// with the host (the OAuth device flow) or by pasting a personal access token; the token is checked with the host
// (GET /user), saved in Credential Manager (HostingTokens.SaveAsync) and the account (kind, host, login) added to the
// profile. Its parts are the connect group, the device code group, startDeviceFlow, savePasted, finishConnect,
// verificationURL and the error texts. Ported from IntegrationsSettings.swift at 76522de. Differences from the Swift
// view:
// - A dialog over the Settings window instead of groups below the accounts; it is the only form, so Cancel or Esc (and
//   the Settings window closing) cancels the connection in flight, device code polling included.
// - Only GitHub (github.com: device flow or token) and GitHub Enterprise Server (a token) for now; GitLab, Bitbucket and
//   Azure DevOps come with their App phases as rows of HostingAddKind.All. A build without Histq's GitHub client id
//   offers the token only (the Mac shows a hint where the sign-in button would be). The GitHub CLI import is not
//   ported.
// - When the code comes, it is copied as on the Mac, but the browser is not opened by itself: "Open github.com/login/
//   device" opens it (BrowserLaunch takes only links the user clicked). The host's verification URL is opened only when
//   it is https on the account's own host and port without userinfo, else Histq's own https://<host>/login/device is,
//   and the host's address is shown as text only.
// - Tokens: the token box is a PasswordBox without its reveal button, emptied as soon as its text is taken; no token
//   is put in a message, a log line or the dialog's state beyond the connection's own task.
using System.ComponentModel;
using System.Diagnostics;
using Histq.App.Shell.Dialogs;
using Histq.App.Shell.Tabs;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Histq.Platform.SystemServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Settings;

/// <summary>
/// An entry of Add Account (the Mac's <c>AddKind</c>): its title, the account's kind, its fixed host (null: the user
/// types it, as for GitHub Enterprise Server), and Histq's OAuth client id for the device flow (null: a token only).
/// A later phase adds its host as a row of <see cref="All"/> (with its own sign-in when it has one).
/// </summary>
internal sealed record HostingAddKind(
    string Title, HostingKind Kind, string? Host, string? SignInClientId, string HostExample, string TokenPlaceholder,
    string TokenHint)
{
    /// <summary>The entries of Add Account, in the Mac's order.</summary>
    internal static IReadOnlyList<HostingAddKind> All { get; } =
    [
        new("GitHub", HostingKind.GitHub, "github.com", HostingClientIds.GitHub, string.Empty, "ghp_…", GitHubTokenHint),
        new("GitHub Enterprise Server", HostingKind.GitHub, null, null, "github.example.com", "ghp_…", GitHubTokenHint),
    ];

    private const string GitHubTokenHint =
        "Classic: the repo scope (and workflow to push workflow files). Fine-grained: Contents read and write.";

    /// <summary>The host's product name ("GitHub").</summary>
    internal string Name => HostingStore.KindName(Kind);

    /// <summary>Whether it signs in with the device flow (a client id is set).</summary>
    internal bool CanSignIn => SignInClientId is not null;
}

/// <summary>
/// Add Account, over the Settings window, for profile <c>profileId</c>. "Sign In" asks the host for a device code (off
/// the UI thread), shows it with Copy Code and Open, and polls until the user approves; "Save" checks a pasted token.
/// A click switches the dialog to its working state in the same frame (the form is disabled, the status line shows and
/// its spinner fades in after SpinnerDelay); every request and Credential Manager call runs on a worker. Cancel, Esc and
/// the Settings window closing cancel the connection (polling stops). Once the token is checked and saved, the account
/// is added to the profile and the dialog closes. UI thread.
/// </summary>
internal sealed partial class SignInDialog : ContentDialog
{
    private const int MethodSignIn = 0;
    private const int MethodToken = 1;

    private readonly SettingsWindow _window;
    private readonly ProfileLibrary _library;
    private readonly Guid _profileId;
    private readonly HostingAddKind _kind;

    private readonly StackPanel _form;
    private readonly TextBox? _host;
    private readonly TextBlock? _hostCaption;
    private readonly Button[] _methods;
    private readonly Grid _methodRow;
    private readonly Border _methodDivider = SettingsRows.Divider();
    private readonly Grid _signInRow;
    private readonly Button _signIn = SettingsRows.Button("Sign In", prominent: true);
    private readonly Grid _tokenRow;
    private readonly PasswordBox _token;
    private readonly Button _save = SettingsRows.Button("Save");
    private readonly TextBlock _duplicate = SettingsRows.ErrorText();

    private readonly StackPanel _codeGroup;
    private readonly TextBlock _userCode = new()
    {
        FontFamily = new FontFamily(SettingsRows.MonoFont),
        FontSize = 28,
        FontWeight = FontWeights.SemiBold,
        IsTextSelectionEnabled = true,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Button _copyCode = SettingsRows.Button("Copy Code");
    private readonly Button _open = SettingsRows.Button("Open", prominent: true);
    private readonly TextBlock _offHost = SettingsRows.Caption(string.Empty);

    private readonly StackPanel _status = new() { Orientation = Orientation.Horizontal, Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly TextBlock _statusText = SettingsRows.Caption(string.Empty);
    private readonly ProgressRing _spinner;
    private readonly DispatcherQueueTimer _spinnerTimer;
    private readonly TextBlock _error = SettingsRows.ErrorText();

    private int _method;
    private bool _running;
    private bool _closed;
    private CancellationTokenSource? _connection;
    private string _userCodeText = string.Empty;
    private Uri? _openUri;

    private SignInDialog(SettingsWindow window, XamlRoot root, Guid profileId, HostingAddKind kind)
    {
        _window = window;
        _library = window.Profiles;
        _profileId = profileId;
        _kind = kind;
        XamlRoot = root;
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style) && style is Style dialogStyle)
            Style = dialogStyle;
        Title = $"Add {kind.Title} account";
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.None;
        _method = kind.CanSignIn ? MethodSignIn : MethodToken;

        _spinner = new ProgressRing
        {
            Width = PaletteResources.Double("SpinnerSize"),
            Height = PaletteResources.Double("SpinnerSize"),
            IsActive = false,
            Opacity = 0,
            OpacityTransition = new ScalarTransition { Duration = PaletteResources.TimeSpan("MotionStandardDuration") },
        };
        AutomationProperties.SetName(_spinner, "Connecting");
        _spinnerTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (_, _) =>
        {
            if (_running)
                _spinner.Opacity = 1;
        };

        if (kind.Host is null)
        {
            _host = SettingsRows.Field("Host", kind.HostExample, 240);
            _host.TextChanged += (_, _) => UpdateForm();
        }

        _token = new PasswordBox
        {
            PlaceholderText = kind.TokenPlaceholder,
            Width = 240,
            MaxLength = 4096,
            PasswordRevealMode = PasswordRevealMode.Hidden,
        };
        AutomationProperties.SetName(_token, "Token");
        _token.PasswordChanged += (_, _) => UpdateForm();
        _token.KeyDown += OnTokenKeyDown;
        _methods = [SettingsRows.Button($"Sign in with {kind.Name}"), SettingsRows.Button("Personal access token")];
        _form = Form(out _hostCaption, out _methodRow, out _signInRow, out _tokenRow);
        _codeGroup = CodeGroup();

        var content = new StackPanel { Spacing = 16, MinWidth = 480 };
        content.Children.Add(new TextBlock
        {
            Text = "Fetch, pull, push and clone over HTTPS use the token for this host; nothing else gets it. It is "
                + $"checked with {kind.Name}, then kept in Windows Credential Manager.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = SettingsRows.Secondary,
        });
        content.Children.Add(_form);
        content.Children.Add(_codeGroup);
        _spinner.VerticalAlignment = VerticalAlignment.Center;
        _statusText.VerticalAlignment = VerticalAlignment.Center;
        _status.Children.Add(_spinner);
        _status.Children.Add(_statusText);
        content.Children.Add(_status);
        _error.Visibility = Visibility.Collapsed;
        content.Children.Add(_error);
        Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        window.Closed += OnWindowClosed;
        Closed += (_, _) =>
        {
            // Cancel, Esc, a finished connection or the Settings window closing: polling and checks stop here.
            _closed = true;
            _window.Closed -= OnWindowClosed;
            _spinnerTimer.Stop();
            CancelConnection();
        };
        Opened += (_, _) =>
        {
            if (_host is not null)
                _host.Focus(FocusState.Programmatic);
            else if (_method == MethodToken)
                _token.Focus(FocusState.Programmatic);
        };
        UpdateForm();
    }

    /// <summary>Shows Add Account for <paramref name="kind"/> and profile <paramref name="profileId"/> over
    /// <paramref name="window"/>; nothing while another dialog is up there. Ends when the dialog closes.</summary>
    internal static async Task ShowAsync(SettingsWindow window, Guid profileId, HostingAddKind kind)
    {
        if (window.Content?.XamlRoot is not { } root || !DialogGate.TryEnter(root))
            return;
        try
        {
            var dialog = new SignInDialog(window, root, profileId, kind);
#if HISTQ_QA
            QaOpened?.Invoke(dialog);
#endif
            await dialog.ShowAsync();
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        CancelConnection();
        if (!_closed)
            Hide();
    }

    // Form.

    private StackPanel Form(out TextBlock? hostCaption, out Grid methodRow, out Grid signInRow, out Grid tokenRow)
    {
        StackPanel group = SettingsRows.Group(null, null, out StackPanel rows);
        hostCaption = null;
        if (_host is not null)
        {
            StackPanel label = SettingsRows.Label("Host", $"Your {_kind.Title} host.", out TextBlock caption);
            hostCaption = caption;
            rows.Children.Add(SettingsRows.Row(label, _host));
            rows.Children.Add(SettingsRows.Divider());
        }

        var segments = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        for (int index = 0; index < _methods.Length; index++)
        {
            int method = index;
            Button button = _methods[index];
            button.CornerRadius = new CornerRadius(14);
            TabStrip.StyleButton(button, new SolidColorBrush(Colors.Transparent), PaletteResources.Brush("HoverFillBrush"),
                PaletteResources.Brush("PressedFillBrush"));
            button.Click += (_, _) => SetMethod(method);
            segments.Children.Add(button);
        }

        methodRow = SettingsRows.Row("Method", null, segments);
        rows.Children.Add(methodRow);
        rows.Children.Add(_methodDivider);

        _signIn.Click += (_, _) => StartSignIn();
        signInRow = SettingsRows.Row($"Sign in with {_kind.Name}",
            $"Shows a one-time code to enter on {_kind.Name} in your browser.", _signIn);
        rows.Children.Add(signInRow);

        _save.Click += (_, _) => SavePasted();
        var tokenControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _token, _save } };
        tokenRow = SettingsRows.Row("Personal access token", _kind.TokenHint, tokenControls);
        rows.Children.Add(tokenRow);

        _duplicate.Margin = new Thickness(0, 8, 0, 0);
        _duplicate.Visibility = Visibility.Collapsed;
        rows.Children.Add(_duplicate);
        return group;
    }

    private void SetMethod(int method)
    {
        if (_running || method == _method)
            return;
        _method = method;
        _error.Visibility = Visibility.Collapsed;
        UpdateForm();
    }

    /// <summary>The host of the account being added, lowercased: the kind's own, else the typed one when it is a host
    /// name (<see cref="HostingHttp.ValidatedHost"/>); null otherwise.</summary>
    private string? DraftHost => _kind.Host ?? HostingHttp.ValidatedHost(_host?.Text.Trim() ?? string.Empty);

    /// <summary>Whether the profile already has an account on <paramref name="host"/> (one account per host).</summary>
    private bool HasAccount(string host) => _library.Store?.ProfileById(_profileId)?.AccountForHost(host) is not null;

    /// <summary><see cref="DraftHost"/> when the profile has no account there yet, else null.</summary>
    private string? ConnectableHost() => DraftHost is { } host && !HasAccount(host) ? host : null;

    /// <summary>Shows the form as the method, host and state say.</summary>
    private void UpdateForm()
    {
        if (_closed)
            return;
        string? host = DraftHost;
        bool duplicate = host is not null && HasAccount(host);
        if (_host is not null && _hostCaption is not null)
        {
            bool typed = _host.Text.Trim().Length > 0;
            SettingsRows.SetCaption(_hostCaption, $"Your {_kind.Title} host.",
                host is null && typed ? $"Enter a host name such as {_kind.HostExample}, without https://." : null);
            _host.IsEnabled = !_running;
        }

        _duplicate.Text = duplicate ? $"This profile already has an account on {DisplayText.Sanitize(host)}. Disconnect it first." : string.Empty;
        _duplicate.Visibility = duplicate ? Visibility.Visible : Visibility.Collapsed;

        bool both = _kind.CanSignIn;
        _methodRow.Visibility = both ? Visibility.Visible : Visibility.Collapsed;
        _methodDivider.Visibility = both ? Visibility.Visible : Visibility.Collapsed;
        for (int index = 0; index < _methods.Length; index++)
        {
            bool selected = index == _method;
            Button button = _methods[index];
            button.Background = selected
                ? new SolidColorBrush(PaletteResources.Color("SelectedFillColor"))
                : new SolidColorBrush(Colors.Transparent);
            button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            button.IsEnabled = !_running;
            AutomationProperties.SetItemStatus(button, selected ? "Selected" : string.Empty);
        }

        bool signIn = _method == MethodSignIn && both;
        _signInRow.Visibility = signIn ? Visibility.Visible : Visibility.Collapsed;
        _tokenRow.Visibility = signIn ? Visibility.Collapsed : Visibility.Visible;
        bool connectable = !_running && host is not null && !duplicate;
        _signIn.IsEnabled = connectable;
        _token.IsEnabled = !_running;
        _save.IsEnabled = connectable && _token.Password.Trim().Length > 0;
    }

    private void OnTokenKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
            return;
        e.Handled = true;
        SavePasted();
    }

    // Device code.

    private StackPanel CodeGroup()
    {
        StackPanel group = SettingsRows.Group($"Sign in with {_kind.Name}",
            $"The code is copied: open {_kind.Name}, paste it there and approve. Histq connects as soon as you do.",
            out StackPanel rows);
        _copyCode.Click += (_, _) =>
            _copyCode.Content = _userCodeText.Length > 0 && SettingsRows.Copy(_userCodeText) ? "Copied" : "Clipboard busy";
        _open.Click += (_, _) =>
        {
            if (_openUri is { } uri)
                BrowserLaunch.Open(uri.AbsoluteUri);
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _copyCode, _open } };
        rows.Children.Add(SettingsRows.Row(_userCode, buttons));
        _offHost.Visibility = Visibility.Collapsed;
        _offHost.Margin = new Thickness(0, 8, 0, 0);
        _offHost.IsTextSelectionEnabled = true;
        rows.Children.Add(_offHost);
        group.Visibility = Visibility.Collapsed;
        return group;
    }

    /// <summary>Shows <paramref name="code"/>: the user code (copied, as on the Mac), Open on the verification URL that
    /// is safe to open (<see cref="VerificationUrl"/>), and the host's own address as text when it is not that one.</summary>
    private void ShowCode(DeviceFlow.DeviceCode code, string host)
    {
        _userCodeText = code.UserCode;
        _userCode.Text = DisplayText.Sanitize(code.UserCode, 64);
        // Its name is the code itself, so UI Automation (a screen reader, the VM checks) reads it.
        AutomationProperties.SetName(_userCode, _userCode.Text);
        _copyCode.Content = SettingsRows.Copy(code.UserCode) ? "Copied" : "Copy Code";
        _openUri = VerificationUrl(code, host, complete: true);
        Uri shown = VerificationUrl(code, host, complete: false);
        _open.Content = $"Open {_openUri.Authority}{_openUri.AbsolutePath}";
        string? sent = code.VerificationUriComplete ?? code.VerificationUri;
        bool refused = OnHost(code.VerificationUriComplete, host) is null && OnHost(code.VerificationUri, host) is null;
        _offHost.Text = refused
            ? $"{_kind.Name} sent another sign-in address, which Histq does not open: {DisplayText.Sanitize(sent, 200)}"
            : string.Empty;
        _offHost.Visibility = refused ? Visibility.Visible : Visibility.Collapsed;
        _codeGroup.Visibility = Visibility.Visible;
        SetStatus($"Waiting for the approval at {DisplayText.Sanitize(shown.Authority + shown.AbsolutePath)}…");
    }

    private void HideCode()
    {
        _codeGroup.Visibility = Visibility.Collapsed;
        _userCodeText = string.Empty;
        _userCode.Text = string.Empty;
        AutomationProperties.SetName(_userCode, string.Empty);
        _openUri = null;
    }

    /// <summary>
    /// The flow's verification URL (with <paramref name="complete"/>, the one with the code filled in when the host sent
    /// it) when it is https on the account's <paramref name="host"/> and port, without userinfo; else
    /// <c>https://&lt;host&gt;/login/device</c>: the URL comes from the server, and the browser only ever opens the
    /// account's own host (the Mac's verificationURL).
    /// </summary>
    internal static Uri VerificationUrl(DeviceFlow.DeviceCode code, string host, bool complete)
    {
        if (complete && OnHost(code.VerificationUriComplete, host) is { } filled)
            return filled;
        // GitHub's page; GitLab's (<basePath>/oauth/device) comes with its App phase.
        return OnHost(code.VerificationUri, host) ?? new Uri($"https://{host}/login/device", UriKind.Absolute);
    }

    /// <summary><paramref name="text"/> as a URL when it is https on <paramref name="host"/> (a validated host, with an
    /// optional port: 443 without one) without userinfo; else null.</summary>
    private static Uri? OnHost(string? text, string host)
    {
        if (text is null || !Uri.TryCreate(text, UriKind.Absolute, out Uri? url) || url.Scheme != Uri.UriSchemeHttps
            || url.UserInfo.Length != 0)
            return null;
        var expected = new Uri($"https://{host}/", UriKind.Absolute);
        return string.Equals(url.Host, expected.Host, StringComparison.OrdinalIgnoreCase) && url.Port == expected.Port
            ? url
            : null;
    }

    // Connect.

    /// <summary>Sign In: the device flow on the account's host, with Histq's client id.</summary>
    private void StartSignIn()
    {
        if (_running || ConnectableHost() is not { } host || _kind.SignInClientId is not { } clientId)
            return;
        CancellationToken token = Begin($"Asking {_kind.Name} for a code…");
        _ = SignInAsync(host, clientId, token);
    }

    private async Task SignInAsync(string host, string clientId, CancellationToken cancellation)
    {
        try
        {
            var flow = new DeviceFlow(clientId, _kind.Kind, host);
            DeviceFlow.DeviceCode code = await Task.Run(() => flow.StartAsync(cancellation), cancellation);
            cancellation.ThrowIfCancellationRequested();
            ShowCode(code, host);
            DeviceFlow.Token token = await Task.Run(() => flow.WaitForTokenAsync(code, cancellation), cancellation);
            cancellation.ThrowIfCancellationRequested();
            HideCode();
            SetStatus($"Checking the token with {_kind.Name}…");
            await FinishAsync(host, token.AccessToken, token.RefreshToken, token.ExpiresIn, cancellation);
        }
        catch (Exception error)
        {
            Fail(error, cancellation);
        }
    }

    /// <summary>Save: checks the pasted token, then saves it. The box is emptied at once.</summary>
    private void SavePasted()
    {
        if (_running || ConnectableHost() is not { } host)
            return;
        string token = _token.Password.Trim();
        _token.Password = string.Empty;
        if (token.Length == 0)
            return;
        CancellationToken cancellation = Begin($"Checking the token with {_kind.Name}…");
        _ = PastedAsync(host, token, cancellation);
    }

    private async Task PastedAsync(string host, string token, CancellationToken cancellation)
    {
        try
        {
            await FinishAsync(host, token, null, null, cancellation);
        }
        catch (Exception error)
        {
            Fail(error, cancellation);
        }
    }

    /// <summary>
    /// Checks <paramref name="token"/> with GET /user on <paramref name="host"/>, saves it in Credential Manager (with a
    /// sign-in's refresh token and expiry in its <c>#oauth</c> record), then adds the account (kind, host, login) to the
    /// profile and closes the dialog. Once the save starts it runs to its end, even when the dialog closes meanwhile, so
    /// a saved token always has its account. A profile deleted meanwhile gets its new token deleted again.
    /// </summary>
    private async Task FinishAsync(
        string host, string token, string? refreshToken, int? expiresIn, CancellationToken cancellation)
    {
        HostingKind kind = _kind.Kind;
        string login = await Task.Run(() => LoginAsync(kind, host, token, cancellation), cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (_library.Store?.ProfileById(_profileId) is not { } profile)
        {
            ShowFailure("The profile was deleted.");
            return;
        }

        if (profile.AccountForHost(host) is not null)
        {
            ShowFailure($"This profile already has an account on {DisplayText.Sanitize(host)}. Disconnect it first.");
            return;
        }

        var account = new HostingAccount(kind, host, login);
        Guid id = _profileId;
        ICredentialStore store = _library.Credentials;
        await HostingTokens.SaveAsync(account, id, store, token, refreshToken, expiresIn);
        _ = _library.UpdateAsync(latest => latest.ProfileById(id) is { } current && current.AccountForHost(host) is null
            ? latest.Upsert(current.WithAccount(account))
            : latest);
        if (_library.Store?.ProfileById(id) is null)
        {
            // Deleted while the token was saved: the profile's credentials went before this one was written.
            try
            {
                await HostingTokens.DeleteAsync(account, id, store);
            }
            catch (Exception error)
            {
                Trace.WriteLine($"Histq: the token of a deleted profile was not deleted: {error.GetType().Name}");
            }
        }

        SetRunning(false);
        if (!_closed)
            Hide();
    }

    /// <summary>The login of <paramref name="token"/> on <paramref name="host"/> (GET /user). Worker thread.</summary>
    private static async Task<string> LoginAsync(HostingKind kind, string host, string token, CancellationToken cancellation)
    {
        switch (kind)
        {
            case HostingKind.GitHub:
                HostedUser user = await new GitHubClient(host, token).CurrentUserAsync(cancellation).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(user.Login))
                    throw HostingError.InvalidResponse("no login");
                return user.Login;
            default:
                // GitLab, Bitbucket and Azure DevOps check their tokens with their clients (their App phases).
                throw new NotSupportedException();
        }
    }

    /// <summary>Starts a connection: the working state in this frame, the status line with <paramref name="status"/>;
    /// its cancellation token.</summary>
    private CancellationToken Begin(string status)
    {
        CancelConnection();
        _connection = new CancellationTokenSource();
        _error.Visibility = Visibility.Collapsed;
        SetRunning(true);
        SetStatus(status);
        return _connection.Token;
    }

    private void CancelConnection()
    {
        CancellationTokenSource? connection = _connection;
        _connection = null;
        if (connection is null)
            return;
        connection.Cancel();
        connection.Dispose();
    }

    private void SetStatus(string text)
    {
        _statusText.Text = text;
        _status.Visibility = Visibility.Visible;
    }

    private void SetRunning(bool running)
    {
        _running = running;
        _spinner.IsActive = running;
        _spinner.Opacity = 0;
        _spinnerTimer.Stop();
        if (running)
            _spinnerTimer.Start();
        else
            _status.Visibility = Visibility.Collapsed;
        UpdateForm();
    }

    /// <summary>A connection that ended without an account: its message, unless it was cancelled (the dialog closed,
    /// another connection began).</summary>
    private void Fail(Exception error, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested || _closed)
            return;
        Trace.WriteLine($"Histq: {_kind.Name} connection failed: {error.GetType().Name}");
        ShowFailure(Message(error, _kind.Kind));
    }

    private void ShowFailure(string message)
    {
        HideCode();
        SetRunning(false);
        _error.Text = message;
        _error.Visibility = Visibility.Visible;
    }

    /// <summary>A failure as the dialog says it, in the host's words; never an exception's own text unless it is
    /// Histq's redacted one (HostingError, DeviceFlowError).</summary>
    internal static string Message(Exception error, HostingKind kind)
    {
        string name = HostingStore.KindName(kind);
        string text = error switch
        {
            HostingError { Kind: HostingErrorKind.Unauthorized } => $"{name} refused the token: it is wrong, expired or revoked.",
            HostingError { Kind: HostingErrorKind.InvalidToken } =>
                "That is not a token: it has spaces or other characters a token never has.",
            HostingError hosting => hosting.Description(name, kind.PullRequestNoun.ToLowerInvariant()),
            DeviceFlowError flow => flow.Description(name),
            Win32Exception win32 => $"The token could not be saved in Credential Manager (Win32 error {win32.NativeErrorCode}).",
            CredentialTooLargeException => "The token is too long to be saved in Credential Manager.",
            NotSupportedException => $"Histq cannot check {name} tokens yet.",
            OperationCanceledException => "The connection was stopped.",
            _ => $"The connection failed ({error.GetType().Name}).",
        };
        return DisplayText.Sanitize(text, 300);
    }
}
