// Settings › Integrations (task 6.2): per profile, its code host accounts (one per host), each with its token's state
// read from Credential Manager, Disconnect, and Add Account (SignInDialog). Its parts are the profile group,
// accountsGroup, accountRow, tokenStatus, organizationAccessRow, addAccountRow and disconnect. Ported from
// IntegrationsSettings.swift at 76522de. Differences from the Swift view:
// - Add Account opens SignInDialog (the Mac shows its connect groups below the accounts); its menu lists GitHub,
//   GitHub Enterprise Server, GitLab, GitLab Self-Managed, Bitbucket, Bitbucket Data Center and Azure DevOps
//   (HostingAddKind.All). Rows show every kind profiles.json holds, and Disconnect works for each.
// - "Reconnect needed" also covers a refused token: after the token reads, a GitHub, GitLab, Bitbucket or Bitbucket
//   Data Center account's token is checked with the host's current-user read (GET /user; Data Center's
//   application-properties, under the account's context path) (Windows addition; only a 401 or an unusable token says
//   so, offline, a rate limit or a 404 says nothing; a 401 on GitLab, Bitbucket and Azure DevOps is first retried once
//   with the token read again, renewed through the refresher for an OAuth sign-in); an OAuth sign-in the refresher
//   cannot renew says so as on the Mac (isSignInExpired). An Azure DevOps account's check is the Mac's organizations
//   read (its profile, then its organizations: two requests), which also gives the row's "Organizations:" line.
// - The tokens are read again when the profile or its accounts change (the Mac also reads them at each select of the
//   page); the DEBUG fake-login flags are not ported.
// - Disconnect deletes the token with its #n parts and its #oauth record (HostingTokens.DeleteAsync, this account's
//   target only), then removes the account from the profile; a token that cannot be deleted keeps the account and
//   says so.
using System.ComponentModel;
using System.Diagnostics;
using Histq.App.Shell.Dialogs;
using Histq.App.Shell.Tabs;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Histq.Platform.SystemServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Histq.App.Settings;

internal static partial class SettingsPanes
{
    static partial void CreateIntegrations(SettingsWindow window, ref UIElement? pane) => pane = new IntegrationsPane(window);
}

/// <summary>What Credential Manager (and, for GitHub, the host) says of an account's token.</summary>
internal enum TokenState
{
    /// <summary>Not read yet: the row shows a skeleton line.</summary>
    Loading,

    Stored,
    Missing,

    /// <summary>The host refused the token, or the OAuth sign-in cannot be renewed.</summary>
    Reconnect,

    /// <summary>Credential Manager could not be read.</summary>
    Unreadable,

    /// <summary>The account's host is not a host name: no record can be kept for it.</summary>
    InvalidHost,
}

/// <summary>
/// Settings › Integrations: the shared profile's accounts, their token states (read off the UI thread, a skeleton line
/// until then), Disconnect (asks first, then deletes off the UI thread; the row says "Disconnecting…" in the click's
/// frame) and Add Account. Built once; updated in place on <see cref="ProfileLibrary.Changed"/> and
/// <see cref="SettingsWindow.ProfileIdChanged"/>. The token checks stop when the Settings window closes. UI thread.
/// </summary>
internal sealed partial class IntegrationsPane : StackPanel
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

    // Accounts.
    private readonly StackPanel _accounts = new();
    private readonly TextBlock _addTitle = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap };
    private readonly DropDownButton _add = new() { Content = "Add Account", MinHeight = 28 };
    private readonly MenuFlyout _addMenu = new();
    private readonly TextBlock _error = SettingsRows.ErrorText();

    private readonly TextBlock _saveError = SettingsRows.ErrorText();
    private readonly Brush _success = new SolidColorBrush(PaletteResources.Color("SuccessColor"));

    /// <summary>The profile and accounts the token states are for (null: none read yet), and the check's number, so
    /// an older check never shows.</summary>
    private string? _checkedKey;
    private int _check;
    private CancellationTokenSource? _checking;
    private readonly Dictionary<string, TokenState> _tokens = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Each Azure DevOps account's organizations (by host), read after the tokens; none when the read
    /// failed.</summary>
    private readonly Dictionary<string, IReadOnlyList<string>> _organizations = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The hosts whose Disconnect runs.</summary>
    private readonly HashSet<string> _disconnecting = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The profile shown; another one drops the error line.</summary>
    private Guid? _shownId;
    private bool _closed;

    internal IntegrationsPane(SettingsWindow window)
    {
        _window = window;
        _library = window.Profiles;
        Spacing = SettingsWindow.CardSpacing;

        foreach (int rows in new[] { 1, 2 })
            _skeleton.Children.Add(SettingsRows.SkeletonCard(rows));
        _failed = SettingsRows.FailedGroup(_library, out _loadError);
        _noProfiles = NoProfilesGroup();

        _content.Children.Add(ProfileGroup());
        _content.Children.Add(AccountsGroup());
        _saveError.Margin = new Thickness(12, 0, 12, 0);
        _content.Children.Add(_saveError);

        Children.Add(_skeleton);
        Children.Add(_failed);
        Children.Add(_noProfiles);
        Children.Add(_content);

        _library.Changed += OnLibraryChanged;
        window.ProfileIdChanged += OnProfileIdChanged;
        window.Closed += (_, _) =>
        {
            _closed = true;
            _library.Changed -= OnLibraryChanged;
            window.ProfileIdChanged -= OnProfileIdChanged;
            StopChecks();
        };
        _library.LoadIfNeeded();
        Refresh();
#if HISTQ_QA
        QaCreated?.Invoke(this);
#endif
    }

    private void OnLibraryChanged(object? sender, EventArgs e) => Refresh();

    private void OnProfileIdChanged(object? sender, EventArgs e) => Refresh();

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
            StopChecks();
            _checkedKey = null;
            return;
        }

        if (_shownId != current.Id)
            ShowError(null);
        _shownId = current.Id;
        FillPicker(store!, current);
        CheckTokens(current);
        FillAccounts(current);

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
        StackPanel label = SettingsRows.Label("Integrations of",
            "Each profile has its own accounts, one per host, used over HTTPS by fetch, pull, push and clone in its tabs.",
            out _);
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
        StackPanel group = SettingsRows.Group("Accounts", null, out StackPanel rows);
        Button open = SettingsRows.Button("Open Profiles");
        open.Click += (_, _) => _window.Select("profiles");
        rows.Children.Add(SettingsRows.Row("No profiles yet",
            "Accounts belong to a profile. Without one, git uses your own credential helper.", open));
        return group;
    }

    // Accounts.

    private StackPanel AccountsGroup()
    {
        StackPanel group = SettingsRows.Group("Accounts", null, out StackPanel rows);
        rows.Children.Add(_accounts);
        foreach (HostingAddKind kind in HostingAddKind.All)
        {
            HostingAddKind picked = kind;
            var item = new MenuFlyoutItem { Text = kind.Title };
            item.Click += (_, _) => Add(picked);
            _addMenu.Items.Add(item);
        }

        _add.Flyout = _addMenu;
        AutomationProperties.SetName(_add, "Add Account");
        var label = new StackPanel { Spacing = 4 };
        label.Children.Add(_addTitle);
        label.Children.Add(SettingsRows.Caption(
            "GitHub, GitLab, Bitbucket or Azure DevOps, on their own sites or on your own host: one account per host."));
        rows.Children.Add(SettingsRows.Row(label, _add));
        _error.Margin = new Thickness(0, 8, 0, 0);
        _error.Visibility = Visibility.Collapsed;
        rows.Children.Add(_error);
        return group;
    }

    /// <summary>The account rows of <paramref name="profile"/>, each followed by a divider, then the Add Account
    /// row's title.</summary>
    private void FillAccounts(Profile profile)
    {
        _accounts.Children.Clear();
        foreach (HostingAccount account in profile.Accounts)
        {
            _accounts.Children.Add(AccountRow(profile.Id, account));
            if (string.Equals(account.Host, "github.com", StringComparison.OrdinalIgnoreCase)
                && account.Kind == HostingKind.GitHub && HostingClientIds.GitHub is { } clientId)
            {
                _accounts.Children.Add(SettingsRows.Divider());
                _accounts.Children.Add(OrganizationAccessRow(clientId));
            }

            _accounts.Children.Add(SettingsRows.Divider());
        }

        _addTitle.Text = profile.Accounts.Count == 0 ? "No accounts yet" : "Add account";
    }

    private Grid AccountRow(Guid profileId, HostingAccount account)
    {
        string provider = HostingStore.ProviderName(account);
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        heading.Children.Add(new TextBlock { Text = provider, FontSize = 13, FontWeight = FontWeights.SemiBold });
        heading.Children.Add(new TextBlock
        {
            Text = DisplayText.Sanitize(account.Login),
            FontSize = 13,
            Foreground = SettingsRows.Secondary,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var label = new StackPanel { Spacing = 4 };
        label.Children.Add(heading);
        TextBlock connected = SettingsRows.Caption($"Connected to {DisplayText.Sanitize(Address(account))}");
        connected.Foreground = _success;
        label.Children.Add(connected);
        label.Children.Add(Status(_tokens.GetValueOrDefault(account.Host, TokenState.Loading), provider));
        if (account.Kind == HostingKind.AzureDevOps && _organizations.TryGetValue(account.Host, out var organizations))
        {
            label.Children.Add(SettingsRows.Caption(organizations.Count == 0
                ? "No organizations found for this account."
                : "Organizations: " + string.Join(", ", organizations.Select(name => DisplayText.Sanitize(name)))));
        }
        if (UnsafeGitUsername(account) is { } note)
            label.Children.Add(note);

        bool disconnecting = _disconnecting.Contains(account.Host);
        Button disconnect = SettingsRows.Button(disconnecting ? "Disconnecting…" : "Disconnect");
        disconnect.IsEnabled = !disconnecting;
        AutomationProperties.SetName(disconnect, $"Disconnect {DisplayText.Sanitize(account.Login)} on {DisplayText.Sanitize(account.Host)}");
        disconnect.Click += (_, _) => _ = ConfirmDisconnectAsync(profileId, account);
        return SettingsRows.Row(label, disconnect);
    }

    /// <summary>The row's token line: a skeleton line while reading, else what the read said.</summary>
    private static FrameworkElement Status(TokenState state, string provider)
    {
        if (state == TokenState.Loading)
        {
            var line = new Border
            {
                Width = 200,
                Height = 11,
                CornerRadius = new CornerRadius(5.5),
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor")),
            };
            AutomationProperties.SetAccessibilityView(line, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            return line;
        }

        if (state == TokenState.Stored)
            return SettingsRows.Caption("The token is in Windows Credential Manager.");
        return SettingsRows.ErrorText(state switch
        {
            TokenState.Reconnect =>
                $"Reconnect needed: {provider} refused the token, or the sign-in expired and could not be renewed. "
                + "Disconnect, then connect again.",
            TokenState.Missing => "The token is missing from Credential Manager. Disconnect, then connect again.",
            TokenState.InvalidHost => "The host is not a valid host name, so no token can be kept for it. Disconnect it.",
            _ => "Credential Manager could not be read. Disconnect, then connect again if it stays so.",
        });
    }

    /// <summary>A Bitbucket Data Center token goes to git with the account's own username, which Core drops when the
    /// helper cannot pass it safely (<see cref="GitCredential.IsSafeUsername"/>, e.g. an email-style
    /// <c>jdoe@corp.com</c>): the row says so (the Mac's unsafeGitUsername). Null for any other account.</summary>
    private static TextBlock? UnsafeGitUsername(HostingAccount account)
    {
        if (account.Kind != HostingKind.BitbucketDataCenter)
            return null;
        string username = account.GitUsername ?? account.Login;
        return GitCredential.IsSafeUsername(username)
            ? null
            : SettingsRows.ErrorText("Git over HTTPS won't use this token: Histq can't pass the username "
                + $"\"{DisplayText.Sanitize(username)}\" to git. Use an SSH remote for fetch and push.");
    }

    /// <summary>Histq's OAuth App exists on github.com only: an organization that restricts OAuth Apps hides its
    /// repositories until an owner grants Histq access there.</summary>
    private static Grid OrganizationAccessRow(string clientId)
    {
        Button manage = SettingsRows.Button("Manage on GitHub");
        string url = "https://github.com/settings/connections/applications/" + Uri.EscapeDataString(clientId);
        manage.Click += (_, _) => BrowserLaunch.Open(url);
        return SettingsRows.Row("Organization access",
            "Signed in with GitHub: grant Histq access to an organization, or request it from its owners, then reload "
            + "the repositories. A personal access token gets its access from that token's own settings.", manage);
    }

    /// <summary>The host, with the base path when there is one (<c>example.com/gitlab</c>).</summary>
    private static string Address(HostingAccount account) =>
        account.BasePath is { Length: > 0 } path ? $"{account.Host}/{path}" : account.Host;

    private void ShowError(string? message)
    {
        _error.Text = message ?? string.Empty;
        _error.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    // Add.

    private void Add(HostingAddKind kind)
    {
        if (_shownId is not { } id)
            return;
        ShowError(null);
        _ = SignInDialog.ShowAsync(_window, id, kind);
    }

    // Disconnect.

    private async Task ConfirmDisconnectAsync(Guid profileId, HostingAccount account)
    {
        if (_window.Content?.XamlRoot is not { } root || _disconnecting.Contains(account.Host))
            return;
        string login = DisplayText.Sanitize(account.Login);
        string host = DisplayText.Sanitize(account.Host);
        string provider = HostingStore.ProviderName(account);
        bool confirmed = await ConfirmDialog.AskAsync(root,
            new DialogText("Disconnect ").Code(login).Text("?"),
            $"Deletes the profile's token for {host} from Windows Credential Manager. Git then uses your own credential "
            + $"helper for {host}. The token stays valid on {provider} until you revoke it there.", "Disconnect");
        if (!confirmed || _closed)
            return;
        await DisconnectAsync(profileId, account);
    }

    /// <summary>Deletes only this account's records (token, its parts and its #oauth record) off the UI thread, then
    /// removes the account from the profile. A host that is not a host name has no record to delete.</summary>
    private async Task DisconnectAsync(Guid profileId, HostingAccount account)
    {
        _disconnecting.Add(account.Host);
        ShowError(null);
        Refresh();
        ICredentialStore store = _library.Credentials;
        string? failure = null;
        try
        {
            await HostingTokens.DeleteAsync(account, profileId, store);
        }
        catch (ArgumentException)
        {
            // Not a valid host: no target can name it, so nothing is stored for it.
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: a token was not deleted: {error.GetType().Name}");
            failure = error is Win32Exception win32
                ? $"The token could not be deleted from Credential Manager (Win32 error {win32.NativeErrorCode})."
                : $"The token could not be deleted ({error.GetType().Name}).";
        }

        _disconnecting.Remove(account.Host);
        if (failure is null)
        {
            _tokens.Remove(account.Host);
            _organizations.Remove(account.Host);
            _ = _library.UpdateAsync(latest => latest.ProfileById(profileId) is { } profile
                ? latest.Upsert(profile.WithoutAccount(account.Host))
                : latest);
        }

        if (_closed)
            return;
        Refresh();
        if (failure is not null && _shownId == profileId)
            ShowError(failure);
    }

    // Token checks.

    /// <summary>Reads the token state of each account of <paramref name="profile"/> off the UI thread when the profile
    /// or its accounts changed since the last check; the rows show a skeleton line until theirs is read.</summary>
    private void CheckTokens(Profile profile)
    {
        string key = profile.Id + "|" + string.Join(",", profile.Accounts.Select(account => $"{account.Kind}:{account.Host}"));
        if (string.Equals(key, _checkedKey, StringComparison.OrdinalIgnoreCase))
            return;
        StopChecks();
        _checkedKey = key;
        _tokens.Clear();
        _organizations.Clear();
        int check = ++_check;
        _checking = new CancellationTokenSource();
        _ = CheckAsync(profile.Id, profile.Accounts, _library.Credentials, check, _checking.Token);
    }

    private void StopChecks()
    {
        _check++;
        CancellationTokenSource? checking = _checking;
        _checking = null;
        if (checking is null)
            return;
        checking.Cancel();
        checking.Dispose();
    }

    /// <summary>Each account's token from Credential Manager first (every row), then the host's check of each GitHub,
    /// GitLab, Bitbucket, Bitbucket Data Center and Azure DevOps token that reads (Azure DevOps: its organizations).
    /// Nothing shows once another check began or the window closed.</summary>
    private async Task CheckAsync(
        Guid profileId, IReadOnlyList<HostingAccount> accounts, ICredentialStore store, int check, CancellationToken cancellation)
    {
        try
        {
            foreach (HostingAccount account in accounts)
            {
                TokenState state = await Task.Run(() => ReadAsync(account, profileId, store), cancellation);
                if (!Shows(check))
                    return;
                _tokens[account.Host] = state;
                Refresh();
            }

            foreach (HostingAccount account in accounts)
            {
                if (_tokens.GetValueOrDefault(account.Host) != TokenState.Stored)
                    continue;
                HostCheck answer = await Task.Run(() => CheckHostAsync(account, profileId, store, cancellation), cancellation);
                if (!Shows(check))
                    return;
                if (answer.Refused)
                {
                    _tokens[account.Host] = TokenState.Reconnect;
                    Refresh();
                }
                else if (answer.Organizations is { } organizations)
                {
                    _organizations[account.Host] = organizations;
                    Refresh();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Another check began, or the window closed.
        }
    }

    private bool Shows(int check) => !_closed && check == _check;

    /// <summary>The token state of <paramref name="account"/> in Credential Manager; an OAuth sign-in is asked of the
    /// refresher (which renews it when it is about to expire). Worker thread; never throws.</summary>
    private static async Task<TokenState> ReadAsync(HostingAccount account, Guid profileId, ICredentialStore store)
    {
        CredentialTarget target;
        try
        {
            target = HostingTokens.Target(account, profileId);
        }
        catch (ArgumentException)
        {
            return TokenState.InvalidHost;
        }

        try
        {
            if (store.Read(target) is null)
                return TokenState.Missing;
            if (store.ReadOAuth(target) is null)
                return TokenState.Stored;
            return await HostingTokens.AccessTokenAsync(account, profileId, store).ConfigureAwait(false) is null
                ? TokenState.Missing
                : TokenState.Stored;
        }
        catch (RefresherError error) when (error.Kind == RefresherErrorKind.ReconnectNeeded)
        {
            return TokenState.Reconnect;
        }
        catch (Win32Exception error)
        {
            Trace.WriteLine($"Histq: a token was not read: Win32 error {error.NativeErrorCode}");
            return TokenState.Unreadable;
        }
        catch (Exception error)
        {
            // A renewal that failed for now (offline) says nothing about the sign-in.
            Trace.WriteLine($"Histq: a sign-in was not checked: {error.GetType().Name}");
            return TokenState.Stored;
        }
    }

    /// <summary>What the host said of an account's token: <see cref="Refused"/>, and an Azure DevOps account's
    /// organizations (null: not read).</summary>
    private readonly record struct HostCheck(bool Refused, IReadOnlyList<string>? Organizations = null);

    /// <summary>Whether the host refuses the token of <paramref name="account"/> (its current-user read answers 401,
    /// Bitbucket Data Center's without the token's user, or the stored text cannot be a token), and an Azure DevOps
    /// account's organizations (the Mac's organizations(of:), through the client the tabs use: its profile, then its
    /// organizations). The GitLab, Bitbucket and Azure DevOps clients ask again after a 401: an OAuth sign-in's token
    /// is renewed once through the refresher (a pasted one is read again). Bitbucket Data Center reads under the
    /// account's context path; a Bitbucket account off bitbucket.org and an Azure DevOps account off dev.azure.com are
    /// not checked (their clients only talk to their own hosts). Any other failure (offline, a rate limit, a 404, a
    /// host that is not valid) is no answer: not refused, no organizations. Worker thread; throws only
    /// <see cref="OperationCanceledException"/>.</summary>
    private static async Task<HostCheck> CheckHostAsync(
        HostingAccount account, Guid profileId, ICredentialStore store, CancellationToken cancellation)
    {
        try
        {
            if (await HostingTokens.AccessTokenAsync(account, profileId, store).ConfigureAwait(false) is not { } token)
                return new HostCheck(false);
            if (account.Kind == HostingKind.GitHub)
            {
                await new GitHubClient(account.Host, token).CurrentUserAsync(cancellation).ConfigureAwait(false);
                return new HostCheck(false);
            }

            // GitHubClient checks the text itself; the others take a provider, so it is checked here.
            if (!HostingHttp.IsUsableToken(token))
                return new HostCheck(true);
            HostingTokenProvider tokens = (rejected, inner) => rejected is null
                ? Task.FromResult(token)
                : HostingStore.TokenProvider(
                    (each, id, refused, wait) =>
                        HostingTokens.AccessTokenAsync(each, id, store, refused).WaitAsync(wait),
                    account, profileId)(rejected, inner);
            switch (account.Kind)
            {
                case HostingKind.GitLab:
                    await new GitLabClient(tokens, account.Host, account.BasePath).CurrentUserAsync(cancellation)
                        .ConfigureAwait(false);
                    break;
                case HostingKind.BitbucketCloud
                    when string.Equals(account.Host, BitbucketCloudClient.Host, StringComparison.OrdinalIgnoreCase):
                    await new BitbucketCloudClient(tokens).CurrentUserAsync(cancellation).ConfigureAwait(false);
                    break;
                case HostingKind.BitbucketDataCenter:
                    await new BitbucketDCClient(tokens, account.Host, account.BasePath).CurrentUserAsync(cancellation)
                        .ConfigureAwait(false);
                    break;
                case HostingKind.AzureDevOps
                    when string.Equals(account.Host, AzureDevOpsClient.Host, StringComparison.OrdinalIgnoreCase):
                    return new HostCheck(false, await new AzureDevOpsClient(tokens).OrganizationsAsync(cancellation)
                        .ConfigureAwait(false));
            }

            return new HostCheck(false);
        }
        catch (HostingError error) when (error.Kind is HostingErrorKind.Unauthorized or HostingErrorKind.InvalidToken)
        {
            return new HostCheck(true);
        }
        catch (RefresherError error) when (error.Kind == RefresherErrorKind.ReconnectNeeded)
        {
            return new HostCheck(true);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: a token was not checked with the host: {error.GetType().Name}");
            return new HostCheck(false);
        }
    }
}
