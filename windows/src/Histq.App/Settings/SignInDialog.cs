// The Add Account dialog of Settings › Integrations (task 6.2): one code host account for the profile, by signing in
// with the host (the OAuth device flow) or by pasting a personal access token; the token is checked with the host
// (GET /user), saved in Credential Manager (HostingTokens.SaveAsync) and the account (kind, host, login) added to the
// profile. Its parts are the connect group, the device code group, startDeviceFlow, savePasted, finishConnect,
// verificationURL and the error texts. Ported from IntegrationsSettings.swift at 76522de. Differences from the Swift
// view:
// - A dialog over the Settings window instead of groups below the accounts; it is the only form, so Cancel or Esc (and
//   the Settings window closing) cancels the connection in flight, device code polling included.
// - GitHub (github.com: device flow or token), GitHub Enterprise Server (a token), GitLab (gitlab.com: device flow with
//   Histq's application, or token), GitLab Self-Managed (host, optional base path and optional Application ID: the
//   device flow with that application on that host, or a token), Bitbucket (bitbucket.org: an Atlassian API token
//   only, with a button that opens Atlassian's API token page on click, a Windows addition) and Bitbucket Data Center
//   (host, optional context path, an HTTP access token) and Azure DevOps (dev.azure.com: "Sign in with Microsoft"
//   only, as on the Mac, which offers no token there; a build without Histq's Entra client id says so in place of the
//   button). A build without Histq's GitHub client id offers the token only (the Mac shows a hint where the sign-in
//   button would be); GitLab offers the sign-in only with an application ID, as on the Mac. No "Sign in with
//   Bitbucket" (the authorization code flow) on Windows: as a Mac build without Histq's client secret. The GitHub CLI
//   import is not ported.
// - "Sign in with Microsoft" (the Mac's startCodeFlow, Azure DevOps): Histq's Entra app, authorization code + PKCE over
//   a loopback redirect http://localhost:<random port> (OAuthCodeFlow.AzureDevOps; LoopbackRedirect listens on
//   127.0.0.1 only, checks the state, answers 404 to anything else, gives up after 5 minutes). The browser opens on
//   Microsoft's authorize page once the listener runs, as on the Mac (the user's Sign In click opened it). Windows
//   addition: a bind refused for another reason than "in use" (a port Windows reserved) tries another random port, at
//   most twice. The code, the state and the callback's request never reach a status line, a log or an error text.
// - When the code comes, it is copied as on the Mac, but the browser is not opened by itself: "Open github.com/login/
//   device" (GitLab: "Open <host>[/<base path>]/oauth/device") opens it (BrowserLaunch takes only links the user
//   clicked). The host's verification URL is opened only when it is https on the account's own host and port without
//   userinfo, else Histq's own https://<host>/login/device (GitLab: https://<host>[/<base path>]/oauth/device) is, and
//   the host's address is shown as text only.
// - A Self-Managed sign-in keeps its Application ID on the account (HostingAccount.OAuthClientID: its token renews
//   with it, HostingTokens); gitlab.com and pasted tokens keep none, as on the Mac.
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
/// types it, as for GitHub Enterprise Server), and Histq's OAuth client id for the device flow (null: a token only,
/// unless <see cref="TypedClientId"/>). <see cref="HasBasePath"/>: the host takes a base path (GitLab Self-Managed);
/// <see cref="TypedClientId"/>: the user types the Application ID of the host's own OAuth application, which the
/// device flow then uses (GitLab Self-Managed). A later phase adds its host as a row of <see cref="All"/> (with its own
/// sign-in when it has one).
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
        new("GitLab", HostingKind.GitLab, "gitlab.com", HostingClientIds.GitLab, string.Empty, "glpat-…",
            GitLabTokenHint),
        new("GitLab Self-Managed", HostingKind.GitLab, null, null, "gitlab.example.com", "glpat-…", GitLabTokenHint)
        {
            HasBasePath = true,
            TypedClientId = true,
        },
        // No "Sign in with Bitbucket" on Windows (an API token only, as a Mac build without Histq's client secret).
        new("Bitbucket", HostingKind.BitbucketCloud, BitbucketCloudClient.Host, null, string.Empty, "API token",
            BitbucketTokenHint)
        {
            TokenPage = "https://id.atlassian.com/manage-profile/security/api-tokens",
        },
        new("Bitbucket Data Center", HostingKind.BitbucketDataCenter, null, null, "bitbucket.example.com",
            "HTTP access token", BitbucketDCTokenHint)
        {
            HasBasePath = true,
        },
        // Sign in with Microsoft only: the Mac offers no token (Azure DevOps personal access tokens are retiring).
        new("Azure DevOps", HostingKind.AzureDevOps, AzureDevOpsClient.Host, HostingClientIds.Azure, string.Empty,
            "Access token", "Azure DevOps connects with Sign in with Microsoft.")
        {
            SignInOnly = true,
        },
    ];

    private const string GitHubTokenHint =
        "Classic: the repo scope (and workflow to push workflow files). Fine-grained: Contents read and write.";

    private const string GitLabTokenHint =
        "Scopes api, read_user, read_repository and write_repository. A fine-grained token with the same access "
        + "works too.";

    private const string BitbucketTokenHint =
        "An Atlassian API token for Bitbucket with the scopes read:user, read:workspace, read:repository, "
        + "write:repository, read:pullrequest and write:pullrequest (each :bitbucket).";

    private const string BitbucketDCTokenHint =
        "Create one in Bitbucket: your avatar › Manage account › HTTP access tokens, with Project read and Repository "
        + "write.";

    /// <summary>Whether the host takes a base path (GitLab Self-Managed's relative URL root, Bitbucket Data Center's
    /// context path).</summary>
    internal bool HasBasePath { get; init; }

    /// <summary>The page where the host's tokens are made, opened on click (Windows addition); null: none.</summary>
    internal string? TokenPage { get; init; }

    /// <summary>The token method's name (the Mac's ConnectMethod.token title).</summary>
    internal string TokenTitle => Kind switch
    {
        HostingKind.BitbucketCloud => "API token",
        HostingKind.BitbucketDataCenter => "HTTP access token",
        _ => "Personal access token",
    };

    /// <summary>The base path row's label: Bitbucket Data Center's "Context path", GitLab's "Base path".</summary>
    internal string BasePathLabel => Kind == HostingKind.BitbucketDataCenter ? "Context path" : "Base path";

    /// <summary>The example path segment: <c>bitbucket</c> or <c>gitlab</c> (the field's placeholder).</summary>
    internal string BasePathExample => Kind == HostingKind.BitbucketDataCenter ? "bitbucket" : "gitlab";

    /// <summary>The base path row's hint (the Mac's basePathRow).</summary>
    internal string BasePathHint =>
        $"Optional: only when {(Kind == HostingKind.BitbucketDataCenter ? "Bitbucket" : "GitLab")} lives under a "
        + $"path, such as {BasePathExample} for https://example.com/{BasePathExample}.";

    /// <summary>The base path row's caption for a path that is not plain.</summary>
    internal string BasePathProblem =>
        $"Enter only the path, such as {BasePathExample} or tools/{BasePathExample}: letters, digits, -, _, . and ~.";

    /// <summary>Whether the device flow uses an Application ID the user types (GitLab Self-Managed).</summary>
    internal bool TypedClientId { get; init; }

    /// <summary>Whether the host connects only by signing in (Azure DevOps, the Mac's <c>[.signIn]</c>): no token row
    /// and no method switch; without a client id the sign-in row says the build has none.</summary>
    internal bool SignInOnly { get; init; }

    /// <summary>The sign-in method's name: "Sign in with Microsoft" for Azure DevOps, else "Sign in with
    /// &lt;host&gt;".</summary>
    internal string SignInTitle => Kind == HostingKind.AzureDevOps ? "Sign in with Microsoft" : $"Sign in with {Name}";

    /// <summary>The sign-in row's hint (the Mac's signInRow).</summary>
    internal string SignInHint => Kind switch
    {
        HostingKind.AzureDevOps when !CanSignIn => "This build has no Azure DevOps sign-in.",
        HostingKind.AzureDevOps =>
            "Opens Microsoft's sign-in in your browser: use the work or school account of your Azure DevOps "
            + "organizations.",
        _ => $"Shows a one-time code to enter on {Name} in your browser.",
    };

    /// <summary>The host's product name ("GitHub").</summary>
    internal string Name => HostingStore.KindName(Kind);

    /// <summary>Whether it signs in with Histq's own client (a client id is set). An entry with
    /// <see cref="TypedClientId"/> signs in once an Application ID is typed (the dialog's own check).</summary>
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

    private readonly ProfileLibrary _library;
    private readonly CancellationTokenRegistration _hostClosed;
    private readonly Guid _profileId;
    private readonly HostingAddKind _kind;

    private readonly StackPanel _form;
    private readonly TextBox? _host;
    private readonly TextBlock? _hostCaption;
    private readonly TextBox? _basePath;
    private readonly TextBlock? _basePathCaption;
    private readonly TextBox? _applicationId;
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

    private SignInDialog(
        XamlRoot root, ProfileLibrary library, CancellationToken closed, Guid profileId, HostingAddKind kind)
    {
        _library = library;
        _profileId = profileId;
        _kind = kind;
        XamlRoot = root;
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style) && style is Style dialogStyle)
            Style = dialogStyle;
        Title = $"Add {kind.Title} account";
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.None;
        _method = kind.CanSignIn || kind.SignInOnly ? MethodSignIn : MethodToken;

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

        if (kind.HasBasePath)
        {
            _basePath = SettingsRows.Field(kind.BasePathLabel, kind.BasePathExample, 240);
            _basePath.TextChanged += (_, _) => UpdateForm();
        }

        if (kind.TypedClientId)
        {
            _applicationId = SettingsRows.Field("Application ID", string.Empty, 240);
            _applicationId.TextChanged += (_, _) => UpdateForm();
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
        _methods = [SettingsRows.Button(kind.SignInTitle), SettingsRows.Button(kind.TokenTitle)];
        _form = Form(out _hostCaption, out _basePathCaption, out _methodRow, out _signInRow, out _tokenRow);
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

        _hostClosed = closed.Register(OnWindowClosed);
        Closed += (_, _) =>
        {
            // Cancel, Esc, a finished connection or the host window closing: polling and checks stop here.
            _closed = true;
            _hostClosed.Dispose();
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
        if (window.Content?.XamlRoot is not { } root)
            return;
        using var closed = new CancellationTokenSource();
        void OnClosed(object sender, WindowEventArgs args) => closed.Cancel();
        window.Closed += OnClosed;
        try
        {
            await ShowAsync(root, window.Profiles, closed.Token, profileId, kind);
        }
        finally
        {
            window.Closed -= OnClosed;
        }
    }

    /// <summary>Shows Add Account for <paramref name="kind"/> and profile <paramref name="profileId"/> of
    /// <paramref name="library"/> in <paramref name="root"/> (any window: Settings, or the main window's onboarding);
    /// nothing while another dialog is up there (DialogGate keyed on <paramref name="root"/>) or once
    /// <paramref name="closed"/> is cancelled. <paramref name="closed"/> is cancelled on the UI thread when the host
    /// window closes: the connection in flight stops and the dialog hides. Ends when the dialog closes.</summary>
    internal static async Task ShowAsync(
        XamlRoot root, ProfileLibrary library, CancellationToken closed, Guid profileId, HostingAddKind kind)
    {
        if (closed.IsCancellationRequested || !DialogGate.TryEnter(root))
            return;
        try
        {
            var dialog = new SignInDialog(root, library, closed, profileId, kind);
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

    private void OnWindowClosed()
    {
        CancelConnection();
        if (!_closed)
            Hide();
    }

    // Form.

    private StackPanel Form(
        out TextBlock? hostCaption, out TextBlock? basePathCaption, out Grid methodRow, out Grid signInRow,
        out Grid tokenRow)
    {
        StackPanel group = SettingsRows.Group(null, null, out StackPanel rows);
        hostCaption = null;
        basePathCaption = null;
        if (_host is not null)
        {
            StackPanel label = SettingsRows.Label("Host", $"Your {_kind.Title} host.", out TextBlock caption);
            hostCaption = caption;
            rows.Children.Add(SettingsRows.Row(label, _host));
            rows.Children.Add(SettingsRows.Divider());
        }

        if (_basePath is not null)
        {
            StackPanel label = SettingsRows.Label(_kind.BasePathLabel, _kind.BasePathHint, out TextBlock caption);
            basePathCaption = caption;
            rows.Children.Add(SettingsRows.Row(label, _basePath));
            rows.Children.Add(SettingsRows.Divider());
        }

        if (_applicationId is not null)
        {
            rows.Children.Add(SettingsRows.Row("Application ID",
                "Optional: for Sign in with GitLab, the ID of an application on this GitLab that is not confidential, "
                + "has the device authorization grant on and the scopes api, read_user, read_repository and "
                + "write_repository.", _applicationId));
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
        // Without Histq's client a sign-in-only host has no button, only the hint that says so.
        if (_kind.SignInOnly && !_kind.CanSignIn)
            _signIn.Visibility = Visibility.Collapsed;
        signInRow = SettingsRows.Row(_kind.SignInTitle, _kind.SignInHint, _signIn);
        rows.Children.Add(signInRow);

        _save.Click += (_, _) => SavePasted();
        var tokenControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _token, _save } };
        tokenRow = SettingsRows.Row(_kind.TokenTitle, _kind.TokenHint, tokenControls);
        rows.Children.Add(tokenRow);
        if (_kind.TokenPage is { } page)
        {
            // Opened only on this click (BrowserLaunch takes only links the user clicked).
            Button open = SettingsRows.Button($"Open {new Uri(page).Host}");
            open.Click += (_, _) => BrowserLaunch.Open(page);
            rows.Children.Add(SettingsRows.Divider());
            rows.Children.Add(SettingsRows.Row($"Create an {_kind.TokenTitle}",
                "Opens your Atlassian account's API tokens page in your browser: create one with scopes, for "
                + "Bitbucket.",
                open));
        }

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

    /// <summary>The typed base path (GitLab) or context path (Bitbucket Data Center) as their clients read it (both
    /// with GitLab's rule: outer <c>/</c> trimmed, segments joined with
    /// <c>/</c>, "" at the root); "" for a kind without one, null when the typed text is not a plain path (the Mac's
    /// draftBasePath, checked by the client itself).</summary>
    private string? DraftBasePath
    {
        get
        {
            if (_basePath is null)
                return string.Empty;
            try
            {
                return string.Join("/", new GitLabClient(
                    static (_, _) => Task.FromResult(string.Empty), "gitlab.com", _basePath.Text.Trim()).BasePath);
            }
            catch (HostingError)
            {
                return null;
            }
        }
    }

    /// <summary>The OAuth client id "Sign in with" uses: Histq's for the kind, or the typed Application ID (trimmed)
    /// for GitLab Self-Managed; null when there is none (the Mac's signInClientID).</summary>
    private string? SignInClientId()
    {
        if (_applicationId is null)
            return _kind.SignInClientId;
        string typed = _applicationId.Text.Trim();
        return typed.Length == 0 ? null : typed;
    }

    /// <summary>Whether the profile already has an account on <paramref name="host"/> (one account per host).</summary>
    private bool HasAccount(string host) => _library.Store?.ProfileById(_profileId)?.AccountForHost(host) is not null;

    /// <summary><see cref="DraftHost"/> when the profile has no account there yet and the base path is plain, else
    /// null.</summary>
    private string? ConnectableHost() =>
        DraftHost is { } host && DraftBasePath is not null && !HasAccount(host) ? host : null;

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

        string? basePath = DraftBasePath;
        if (_basePath is not null && _basePathCaption is not null)
        {
            SettingsRows.SetCaption(_basePathCaption, _kind.BasePathHint, basePath is null ? _kind.BasePathProblem : null);
            _basePath.IsEnabled = !_running;
        }

        if (_applicationId is not null)
            _applicationId.IsEnabled = !_running;

        _duplicate.Text = duplicate ? $"This profile already has an account on {DisplayText.Sanitize(host)}. Disconnect it first." : string.Empty;
        _duplicate.Visibility = duplicate ? Visibility.Visible : Visibility.Collapsed;

        // GitLab Self-Managed offers the sign-in once an Application ID is typed, the token again when it is cleared;
        // a sign-in-only host (Azure DevOps) shows its sign-in row alone.
        bool hasClient = SignInClientId() is not null;
        bool both = hasClient && !_kind.SignInOnly;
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

        bool signIn = _kind.SignInOnly || (_method == MethodSignIn && both);
        _signInRow.Visibility = signIn ? Visibility.Visible : Visibility.Collapsed;
        _tokenRow.Visibility = signIn ? Visibility.Collapsed : Visibility.Visible;
        bool connectable = !_running && host is not null && basePath is not null && !duplicate;
        _signIn.IsEnabled = connectable && hasClient;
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
    private void ShowCode(DeviceFlow.DeviceCode code, string host, string? basePath)
    {
        _userCodeText = code.UserCode;
        _userCode.Text = DisplayText.Sanitize(code.UserCode, 64);
        // Its name is the code itself, so UI Automation (a screen reader, the VM checks) reads it.
        AutomationProperties.SetName(_userCode, _userCode.Text);
        _copyCode.Content = SettingsRows.Copy(code.UserCode) ? "Copied" : "Copy Code";
        _openUri = VerificationUrl(code, _kind.Kind, host, basePath, complete: true);
        Uri shown = VerificationUrl(code, _kind.Kind, host, basePath, complete: false);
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
    /// <c>https://&lt;host&gt;/login/device</c> on GitHub and
    /// <c>https://&lt;host&gt;[/&lt;basePath&gt;]/oauth/device</c> on GitLab (<paramref name="basePath"/>: the flow's
    /// validated segments joined with <c>/</c>, null or "" at the root): the URL comes from the server, and the browser
    /// only ever opens the account's own host (the Mac's verificationURL).
    /// </summary>
    internal static Uri VerificationUrl(
        DeviceFlow.DeviceCode code, HostingKind kind, string host, string? basePath, bool complete)
    {
        if (complete && OnHost(code.VerificationUriComplete, host) is { } filled)
            return filled;
        string path = kind == HostingKind.GitLab
            ? (basePath is { Length: > 0 } root ? "/" + root : string.Empty) + "/oauth/device"
            : "/login/device";
        return OnHost(code.VerificationUri, host) ?? new Uri($"https://{host}{path}", UriKind.Absolute);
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

    /// <summary>Sign In: the device flow on the account's host (and base path), with Histq's client id, or the typed
    /// Application ID on GitLab Self-Managed, which the account then keeps (its token renews with it); on github.com
    /// and gitlab.com the account keeps none.</summary>
    private void StartSignIn()
    {
        if (_running || ConnectableHost() is not { } host || DraftBasePath is not { } basePath
            || SignInClientId() is not { } clientId)
            return;
        if (_kind.Kind == HostingKind.AzureDevOps)
        {
            _ = MicrosoftSignInAsync(host, clientId, Begin(MicrosoftWaiting));
            return;
        }

        string? ownClientId = _kind.TypedClientId ? clientId : null;
        CancellationToken token = Begin($"Asking {_kind.Name} for a code…");
        _ = SignInAsync(host, basePath.Length == 0 ? null : basePath, clientId, ownClientId, token);
    }

    private const string MicrosoftWaiting = "Waiting for you to sign in with Microsoft in your browser…";

    /// <summary>How many random ports a Microsoft sign-in tries when Windows refuses a bind for another reason than
    /// "in use" (a port in a reserved range).</summary>
    private const int MicrosoftBinds = 3;

    /// <summary>
    /// "Sign in with Microsoft" (the Mac's startCodeFlow for Azure DevOps): Microsoft's authorize page in the browser,
    /// which sends the code back to the loopback listener; the code is exchanged with the PKCE verifier, the token
    /// checked with Azure DevOps and saved with its refresh token and expiry (the <c>#oauth</c> record; Histq's Entra
    /// app renews it, so the account keeps no client id). Requests and the listener run on workers; the listener's
    /// callbacks come back to the UI thread.
    /// </summary>
    private async Task MicrosoftSignInAsync(string host, string clientId, CancellationToken cancellation)
    {
        try
        {
            DispatcherQueue queue = DispatcherQueue;
            OAuthCodeFlow flow;
            OAuthCodeFlow.Attempt attempt;
            string target;
            for (int bind = 1; ; bind++)
            {
                OAuthCodeFlow each = OAuthCodeFlow.AzureDevOps(clientId);
                OAuthCodeFlow.Attempt started = each.Start();
                ushort port = (ushort)each.RedirectUri.Port;
                int listened = 0;
                try
                {
                    target = await Task.Run(() => LoopbackRedirect.CallbackAsync(
                        each, started,
                        portBusy: () => queue.TryEnqueue(() =>
                        {
                            if (!cancellation.IsCancellationRequested && !_closed)
                                SetStatus($"Port {port} is busy (the last sign-in may still hold it): waiting for it to "
                                    + "free up…");
                        }),
                        listening: _ =>
                        {
                            Volatile.Write(ref listened, 1);
                            queue.TryEnqueue(() => OpenAuthorizePage(started, cancellation));
                        },
                        cancellationToken: cancellation), cancellation);
                    flow = each;
                    attempt = started;
                    break;
                }
                catch (LoopbackRedirectFailure failure) when (failure.Kind == LoopbackRedirectFailureKind.ListenerFailed
                    && Volatile.Read(ref listened) == 0 && bind < MicrosoftBinds)
                {
                    // Not listening yet: most likely a port Windows reserves; another random one.
                    Trace.WriteLine("Histq: the Microsoft sign-in's port could not be bound; trying another one");
                }
            }

            cancellation.ThrowIfCancellationRequested();
            string code = MicrosoftCode(flow, target, attempt);
            SetStatus("Getting the token from Microsoft…");
            DeviceFlow.Token token = await Task.Run(() => flow.ExchangeAsync(code, attempt, cancellation), cancellation);
            cancellation.ThrowIfCancellationRequested();
            SetStatus($"Checking the token with {_kind.Name}…");
            await FinishAsync(host, null, token.AccessToken, token.RefreshToken, token.ExpiresIn, null, cancellation);
        }
        catch (Exception error)
        {
            Fail(error, cancellation);
        }
    }

    /// <summary>Once the listener runs: the waiting line, and Microsoft's authorize page in the browser (the Mac opens
    /// it then too), unless the sign-in was stopped meanwhile. UI thread.</summary>
    private void OpenAuthorizePage(OAuthCodeFlow.Attempt attempt, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested || _closed)
            return;
        SetStatus(MicrosoftWaiting);
        BrowserLaunch.Open(attempt.Url.AbsoluteUri);
#if HISTQ_QA
        // QA, Azure DevOps's stub only (task 16.3): the stub's authorize step answers the URL just recorded, delivering a
        // code and the state to the listener (no browser, no request to Microsoft).
        AzureDevOpsStub.AuthorizeRecorded();
#endif
    }

    /// <summary>
    /// The code of the callback <paramref name="target"/>. An error keeps Entra's <c>error_description</c> as the
    /// tenant wrote it (a form-encoded <c>+</c> read as a space; CodeFromCallback keeps a <c>+</c>): Entra also answers
    /// <c>access_denied</c> when the tenant refuses the sign-in (conditional access, an account it does not take). The
    /// Mac's code(_:callback:for:kind:).
    /// </summary>
    private static string MicrosoftCode(OAuthCodeFlow flow, string target, OAuthCodeFlow.Attempt attempt)
    {
        try
        {
            return flow.CodeFromCallback(target, attempt);
        }
        catch (CodeFlowError error) when (error.Kind is CodeFlowErrorKind.AccessDenied or CodeFlowErrorKind.Failed)
        {
            string code = error.Kind == CodeFlowErrorKind.AccessDenied ? "access_denied" : error.Code ?? string.Empty;
            if (QueryValue(target, "error_description") is not { Length: > 0 } description)
                throw;
            throw CodeFlowError.Failed(code, description);
        }
    }

    /// <summary>The first query item <paramref name="name"/> of the request target <paramref name="target"/> (already
    /// checked by CodeFromCallback: RFC 3986 characters, well-formed escapes), <c>+</c> read as a space, then
    /// percent-decoded; null when there is none.</summary>
    private static string? QueryValue(string target, string name)
    {
        int hash = target.IndexOf('#', StringComparison.Ordinal);
        string beforeFragment = hash < 0 ? target : target[..hash];
        int question = beforeFragment.IndexOf('?', StringComparison.Ordinal);
        if (question < 0)
            return null;
        foreach (string item in beforeFragment[(question + 1)..].Split('&'))
        {
            string[] pair = item.Split('=', 2);
            if (string.Equals(pair[0], name, StringComparison.Ordinal))
                return pair.Length == 2 ? Uri.UnescapeDataString(pair[1].Replace("+", "%20", StringComparison.Ordinal)) : null;
        }

        return null;
    }

    private async Task SignInAsync(
        string host, string? basePath, string clientId, string? ownClientId, CancellationToken cancellation)
    {
        try
        {
            var flow = new DeviceFlow(clientId, _kind.Kind, host, basePath);
            DeviceFlow.DeviceCode code;
            try
            {
                code = await Task.Run(() => flow.StartAsync(cancellation), cancellation);
            }
            catch (Exception error) when (_kind.Kind == HostingKind.GitLab && LacksDeviceGrant(error))
            {
                throw new NoDeviceGrantException();
            }

            cancellation.ThrowIfCancellationRequested();
            ShowCode(code, host, basePath);
            DeviceFlow.Token token = await Task.Run(() => flow.WaitForTokenAsync(code, cancellation), cancellation);
            cancellation.ThrowIfCancellationRequested();
            HideCode();
            SetStatus($"Checking the token with {_kind.Name}…");
            await FinishAsync(
                host, basePath, token.AccessToken, token.RefreshToken, token.ExpiresIn, ownClientId, cancellation);
        }
        catch (Exception error)
        {
            Fail(error, cancellation);
        }
    }

    /// <summary>A GitLab whose device-code request failed because it has no device authorization grant.</summary>
    private sealed class NoDeviceGrantException : Exception;

    /// <summary>Whether a GitLab device-code request failed for want of the device authorization grant: a 404 (no such
    /// endpoint), <c>unsupported_grant_type</c>, or <c>invalid_request</c> about the device grant (the Mac's
    /// lacksDeviceGrant).</summary>
    private static bool LacksDeviceGrant(Exception error) => error switch
    {
        HostingError { Kind: HostingErrorKind.NotFound } => true,
        DeviceFlowError { Kind: DeviceFlowErrorKind.Failed, Code: "unsupported_grant_type" } => true,
        DeviceFlowError
        {
            Kind: DeviceFlowErrorKind.Failed, Code: "invalid_request", ErrorDescription: { } description,
        } => description.Contains("device", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    /// <summary>Save: checks the pasted token, then saves it. The box is emptied at once.</summary>
    private void SavePasted()
    {
        if (_running || _kind.SignInOnly || ConnectableHost() is not { } host || DraftBasePath is not { } basePath)
            return;
        string token = _token.Password.Trim();
        _token.Password = string.Empty;
        if (token.Length == 0)
            return;
        CancellationToken cancellation = Begin($"Checking the token with {_kind.Name}…");
        _ = PastedAsync(host, basePath.Length == 0 ? null : basePath, token, cancellation);
    }

    private async Task PastedAsync(string host, string? basePath, string token, CancellationToken cancellation)
    {
        try
        {
            await FinishAsync(host, basePath, token, null, null, null, cancellation);
        }
        catch (Exception error)
        {
            Fail(error, cancellation);
        }
    }

    /// <summary>
    /// Checks <paramref name="token"/> with GET /user on <paramref name="host"/> (under <paramref name="basePath"/>),
    /// saves it in Credential Manager (with a sign-in's refresh token and expiry in its <c>#oauth</c> record), then
    /// adds the account (kind, host, base path, login and a Self-Managed sign-in's <paramref name="oauthClientId"/>) to
    /// the profile and closes the dialog. Once the save starts it runs to its end, even when the dialog closes
    /// meanwhile, so a saved token always has its account. A profile deleted meanwhile gets its new token deleted
    /// again.
    /// </summary>
    private async Task FinishAsync(
        string host, string? basePath, string token, string? refreshToken, int? expiresIn, string? oauthClientId,
        CancellationToken cancellation)
    {
        HostingKind kind = _kind.Kind;
        string login = await Task.Run(() => LoginAsync(kind, host, basePath, token, cancellation), cancellation);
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

        var account = new HostingAccount(kind, host, login, BasePath: basePath, OAuthClientID: oauthClientId);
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

    /// <summary>The login of <paramref name="token"/> on <paramref name="host"/> (under GitLab's or Bitbucket Data
    /// Center's <paramref name="basePath"/>), as the host's client reads the token's user (GET /user; Bitbucket Data
    /// Center's application-properties). Worker thread.</summary>
    private static async Task<string> LoginAsync(
        HostingKind kind, string host, string? basePath, string token, CancellationToken cancellation)
    {
        HostedUser user;
        switch (kind)
        {
            case HostingKind.GitHub:
                user = await new GitHubClient(host, token).CurrentUserAsync(cancellation).ConfigureAwait(false);
                break;
            case HostingKind.GitLab:
                // GitHubClient checks this itself; GitLabClient takes a provider, so the text is checked here.
                if (!HostingHttp.IsUsableToken(token))
                    throw HostingError.InvalidToken();
                user = await new GitLabClient((_, _) => Task.FromResult(token), host, basePath)
                    .CurrentUserAsync(cancellation).ConfigureAwait(false);
                break;
            case HostingKind.BitbucketCloud:
                // As GitLab's: the client takes a provider, so the text is checked here.
                if (!HostingHttp.IsUsableToken(token))
                    throw HostingError.InvalidToken();
                if (!string.Equals(host, BitbucketCloudClient.Host, StringComparison.OrdinalIgnoreCase))
                    throw HostingError.InvalidHost(host);
                user = await new BitbucketCloudClient((_, _) => Task.FromResult(token))
                    .CurrentUserAsync(cancellation).ConfigureAwait(false);
                break;
            case HostingKind.BitbucketDataCenter:
                // The account takes the token's own user (X-AUSERNAME); the client refuses an unusable token unsent.
                user = await new BitbucketDCClient((_, _) => Task.FromResult(token), host, basePath)
                    .CurrentUserAsync(cancellation).ConfigureAwait(false);
                break;
            case HostingKind.AzureDevOps:
                // As GitLab's: the client takes a provider, so the token is checked here. GET
                // app.vssps.visualstudio.com/_apis/profile/profiles/me; the login is the email address.
                if (!HostingHttp.IsUsableToken(token))
                    throw HostingError.InvalidToken();
                if (!string.Equals(host, AzureDevOpsClient.Host, StringComparison.OrdinalIgnoreCase))
                    throw HostingError.InvalidHost(host);
                user = await new AzureDevOpsClient((_, _) => Task.FromResult(token))
                    .CurrentUserAsync(cancellation).ConfigureAwait(false);
                break;
            default:
                throw new NotSupportedException();
        }

        if (string.IsNullOrWhiteSpace(user.Login))
            throw HostingError.InvalidResponse("no login");
        return user.Login;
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
        string text = error is HostingError host && HostMessage(host, kind) is { } own ? own : error switch
        {
            HostingError { Kind: HostingErrorKind.Unauthorized } => $"{name} refused the token: it is wrong, expired or revoked.",
            HostingError { Kind: HostingErrorKind.InvalidToken } =>
                "That is not a token: it has spaces or other characters a token never has.",
            HostingError hosting => hosting.Description(name, kind.PullRequestNoun.ToLowerInvariant()),
            DeviceFlowError flow => flow.Description(name),
            CodeFlowError flow => flow.Description(kind == HostingKind.AzureDevOps ? "Microsoft" : name),
            LoopbackRedirectFailure loopback => loopback.Message,
            Win32Exception win32 => $"The token could not be saved in Credential Manager (Win32 error {win32.NativeErrorCode}).",
            CredentialTooLargeException => "The token is too long to be saved in Credential Manager.",
            NotSupportedException => $"Histq cannot check {name} tokens yet.",
            NoDeviceGrantException => "This GitLab does not support device sign-in; use a token.",
            OperationCanceledException => "The connection was stopped.",
            _ => $"The connection failed ({error.GetType().Name}).",
        };
        string shown = DisplayText.Sanitize(text, 300);
        // After the cut, so a long tenant text never drops it (the Mac's microsoftMessage).
        return kind == HostingKind.AzureDevOps && IsPersonalAccountRefusal(error)
            ? shown + "\nAzure DevOps sign-in needs a work or school account."
            : shown;
    }

    /// <summary>A Microsoft sign-in refused for an account or tenant that does not take it (<c>AADSTS50020</c> an
    /// account from elsewhere, <c>AADSTS65001</c> no consent, <c>AADSTS53003</c> conditional access): a personal
    /// Microsoft account cannot be used.</summary>
    private static bool IsPersonalAccountRefusal(Exception error) =>
        error is CodeFlowError { Kind: CodeFlowErrorKind.Failed, ErrorDescription: { } description }
        && new[] { "AADSTS50020", "AADSTS65001", "AADSTS53003" }
            .Any(code => description.Contains(code, StringComparison.Ordinal));

    /// <summary>GitLab's (and the later hosts') wording of the errors a token check can get (HostingError's own copy
    /// names GitHub's cases); null for GitHub and for the cases the common wording covers. A 403 shows the server's
    /// (redacted) text: a GitLab group or instance that requires fine-grained tokens says so there. The Mac's
    /// hostMessage.</summary>
    private static string? HostMessage(HostingError error, HostingKind kind)
    {
        if (kind == HostingKind.GitHub)
            return null;
        string name = HostingStore.KindName(kind);
        string text = error.Text ?? string.Empty;
        return error.Kind switch
        {
            HostingErrorKind.Unauthorized => $"{name} refused the token: it is wrong, expired or revoked.",
            HostingErrorKind.Forbidden =>
                $"{name} refused the token: " + (text.Length == 0 ? "access denied (403)." : text),
            HostingErrorKind.NotFound => kind switch
            {
                HostingKind.GitLab => "GitLab's API was not found there: check the host and the base path.",
                HostingKind.BitbucketDataCenter =>
                    $"{name}'s API was not found there: check the host and the context path.",
                _ => $"{name}'s API was not found.",
            },
            HostingErrorKind.RateLimited or HostingErrorKind.SecondaryRateLimited =>
                $"{name} asks to slow down: try again in a minute.",
            HostingErrorKind.Http => $"{name} answered {error.Status}" + (text.Length == 0 ? "." : $": {text}"),
            HostingErrorKind.InvalidResponse => $"Unexpected answer from {name}: {text}",
            HostingErrorKind.Transport => $"Could not reach {name}: {text}",
            HostingErrorKind.InvalidHost => kind switch
            {
                HostingKind.GitLab => $"Not a valid GitLab host or base path: {text}",
                HostingKind.BitbucketDataCenter => $"Not a valid {name} host or context path: {text}",
                _ => $"Not a {name} host: {text}",
            },
            _ => null,
        };
    }
}
