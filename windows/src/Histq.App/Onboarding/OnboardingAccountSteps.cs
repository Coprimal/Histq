// The onboarding's GitHub, clone and AI step bodies, plugged into OnboardingCard through SetupStepBody
// (OnboardingSetupSteps.cs routes these three cases here). GitHub: the GitHub step's profile (the default one, else the
// first: OnboardingModel.GitHubProfile) and its accounts as profiles.json holds them, Add GitHub Account through M8's
// SignInDialog (its host close cancelled when the onboarding ends or the window closes), and with no profile yet a way
// back to the profile step. Clone (shown only while that profile has an account): the Welcome page's clone form
// (CloneFormView, owned by the model so a clone goes on across steps), preset to the account; a clone that went through
// opens when the onboarding ends. AI: Show AI features, the provider and its key, saved through AISetup.SaveKeyAsync,
// the store and code path Settings › AI uses (Credential Manager; the memory keychain in a QA `-HistqKeychain memory`
// run), never shown, kept or logged. Ported from OnboardingGitHubStep, OnboardingCloneStep and OnboardingAIStep in
// App/Onboarding/OnboardingSetupSteps.swift at dc864cb.
//
// Windows:
// - The Mac embeds Settings › Integrations' section (every host, Disconnect, token states). Here the accounts are listed
//   from the profile store only (no Credential Manager read, no host check: nothing is sent from the card), Add offers
//   GitHub (github.com) and Other Hosts… opens Settings › Integrations for the others and for Disconnect.
// - The form has no buttons of its own: Clone and Cancel are the step's (as on the Welcome page); Clone stays off while
//   the git step found no git.
// - "Kept in Windows Credential Manager" where the Mac says the login Keychain. A custom server's base URL stays in
//   Settings › AI (a key for it needs that URL first: it is bound to its origin).
using Histq.App.AI;
using Histq.App.AI.Chat;
using Histq.App.Hosting;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Histq.Platform.SystemServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Onboarding;

internal sealed partial class OnboardingCard
{
    /// <summary>Segoe Fluent Icons: Permissions (a key).</summary>
    private const string KeyGlyph = "";

    // The GitHub step.

    /// <summary>The GitHub step's profile and its accounts, Add GitHub Account and Other Hosts…; reading, a store that
    /// could not be read (Try Again), or no profile yet (back to the profile step). Follows the profiles through
    /// <see cref="OnboardingModel.Changed"/>.</summary>
    private UIElement GitHubStepBody()
    {
        ProfileLibrary library = _window.Manager.ProfileLibrary;
        var panel = new StackPanel { Spacing = 12, Padding = new Thickness(16) };
        panel.Children.Add(Wrapped(
            "Connect GitHub to fetch, pull, push and clone over HTTPS, and to pick a repository to clone from your "
            + "account. You can skip it: git then uses your own credentials."));

        StackPanel loading = LoadingLine("Reading your profile…", out ProgressRing spinner);
        panel.Children.Add(loading);

        var failed = new StackPanel { Spacing = 8 };
        TextBlock failure = SettingsRows.ErrorText();
        failed.Children.Add(failure);
        var retry = new StackPanel { Orientation = Orientation.Horizontal };
        BodyButton(retry, "Try Again", library.Reload);
        failed.Children.Add(retry);
        panel.Children.Add(failed);

        var noProfile = new StackPanel { Spacing = 8 };
        noProfile.Children.Add(new TextBlock { Text = "No profile yet", FontWeight = FontWeights.SemiBold });
        noProfile.Children.Add(SettingsRows.Caption(
            "An account belongs to a profile, which keeps your commit name and email."));
        var create = new StackPanel { Orientation = Orientation.Horizontal };
        BodyButton(create, "Create a profile first", () => _model.Back());
        noProfile.Children.Add(create);
        panel.Children.Add(noProfile);

        var connected = new StackPanel { Spacing = 10 };
        var accounts = new StackPanel { Spacing = 10 };
        connected.Children.Add(accounts);
        TextBlock none = SettingsRows.Caption("No account yet.");
        connected.Children.Add(none);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        BodyButton(actions, "Add GitHub Account", AddGitHubAccount, prominent: true);
        BodyButton(actions, "Other Hosts…", () => _window.Manager.OpenSettings("integrations"));
        connected.Children.Add(actions);
        connected.Children.Add(SettingsRows.Caption(
            "GitLab, Bitbucket, Azure DevOps and your own hosts, and Disconnect, are in Settings › Integrations."));
        panel.Children.Add(connected);

        IReadOnlyList<HostingAccount>? shown = null;
        void Refresh()
        {
            ProfileLibraryState state = library.State;
            ProfileStore? store = library.Store;
            bool reading = state is ProfileLibraryState.Idle or ProfileLibraryState.Loading;
            loading.Visibility = reading ? Visibility.Visible : Visibility.Collapsed;
            PrUi.SetSpinner(spinner, reading);
            failed.Visibility = state == ProfileLibraryState.Failed ? Visibility.Visible : Visibility.Collapsed;
            failure.Text = DisplayText.Sanitize(library.LoadError ?? "The profiles file could not be read.");
            Profile? profile = state == ProfileLibraryState.Loaded && store is not null
                ? OnboardingModel.GitHubProfile(store)
                : null;
            bool loaded = state == ProfileLibraryState.Loaded && store is not null;
            noProfile.Visibility = loaded && profile is null ? Visibility.Visible : Visibility.Collapsed;
            connected.Visibility = profile is null ? Visibility.Collapsed : Visibility.Visible;
            if (profile is null)
                return;
            none.Visibility = profile.Accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            // Rebuilt only when the accounts changed (each change of the model refreshes the body).
            if (shown is not null && shown.SequenceEqual(profile.Accounts))
                return;
            shown = profile.Accounts;
            accounts.Children.Clear();
            foreach (HostingAccount account in profile.Accounts)
                accounts.Children.Add(AccountRow(account));
        }

        _refreshBody = Refresh;
        library.LoadIfNeeded();
        return panel;
    }

    /// <summary>An account as Settings › Integrations names it: its provider and login, and its host (sanitized).
    /// </summary>
    private static StackPanel AccountRow(HostingAccount account)
    {
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        heading.Children.Add(new TextBlock
        {
            Text = HostingStore.ProviderName(account),
            FontWeight = FontWeights.SemiBold,
        });
        heading.Children.Add(new TextBlock
        {
            Text = DisplayText.Sanitize(account.Login),
            Foreground = SettingsRows.Secondary,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var row = new StackPanel { Spacing = 2 };
        row.Children.Add(heading);
        string address = account.BasePath is { Length: > 0 } path ? $"{account.Host}/{path}" : account.Host;
        TextBlock where = SettingsRows.Caption($"Connected to {DisplayText.Sanitize(address)}");
        where.Foreground = new SolidColorBrush(PaletteResources.Color("SuccessColor"));
        row.Children.Add(where);
        AutomationProperties.SetName(row,
            $"{HostingStore.ProviderName(account)} {DisplayText.Sanitize(account.Login)}, connected");
        return row;
    }

    /// <summary>Add GitHub Account: M8's sign-in for github.com and the GitHub step's profile (as it is at the click),
    /// over this window; its host close is the onboarding's (<see cref="OnboardingModel.SignInClosed"/>). Nothing while
    /// another dialog is up.</summary>
    private void AddGitHubAccount()
    {
        if (_detached || _model.IsEnded || XamlRoot is not { } root)
            return;
        ProfileLibrary library = _window.Manager.ProfileLibrary;
        if (library.Store is not { } store || OnboardingModel.GitHubProfile(store) is not { } profile)
            return;
        HostingAddKind kind = HostingAddKind.All.First(each => each.Kind == HostingKind.GitHub
            && string.Equals(each.Host, "github.com", StringComparison.OrdinalIgnoreCase));
        _ = ShowSignInAsync(root, library, profile.Id, kind);
    }

    private async Task ShowSignInAsync(XamlRoot root, ProfileLibrary library, Guid profileId, HostingAddKind kind)
    {
        try
        {
            await SignInDialog.ShowAsync(root, library, _model.SignInClosed, profileId, kind);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Onboarding Add GitHub Account", error);
        }
    }

    // The clone step.

    /// <summary>The clone form (<see cref="OnboardingModel.CloneForm"/>) with Clone, or Cancel while it runs, and which
    /// clones wait for the end of the onboarding. A form that ended is replaced by the model's next one on its
    /// <see cref="OnboardingModel.Changed"/>.</summary>
    private UIElement CloneStepBody()
    {
        var panel = new StackPanel { Spacing = 12, Padding = new Thickness(16) };
        panel.Children.Add(Wrapped("Clone a repository now if you like. It opens when you finish."));

        // Above the form, in view: once a clone ends the form is empty again, and this line says where it went.
        var note = new Grid { ColumnSpacing = 8 };
        note.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        note.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var success = new SolidColorBrush(PaletteResources.Color("SuccessColor"));
        var noteIcon = new FontIcon { Glyph = CheckGlyph, FontSize = 14, Foreground = success };
        AutomationProperties.SetAccessibilityView(noteIcon, AccessibilityView.Raw);
        note.Children.Add(noteIcon);
        var noteText = new TextBlock { Foreground = success, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(noteText, 1);
        note.Children.Add(noteText);
        panel.Children.Add(note);

        var host = new Border();
        panel.Children.Add(host);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        Button clone = BodyButton(buttons, "Clone", () => { }, prominent: true);
        Button cancel = BodyButton(buttons, "Cancel", () => { });
        panel.Children.Add(buttons);

        CloneFormView? hosted = null;
        void ShowButtons()
        {
            bool busy = hosted?.IsBusy == true;
            clone.IsEnabled = hosted?.CanStart == true && !_model.GitMissing;
            clone.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
            cancel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        }

        void OnCanStartChanged(bool canStart) => ShowButtons();
        void OnRunning(bool running) => ShowButtons();
        void Unhost()
        {
            if (hosted is { } form)
            {
                form.CanStartChanged -= OnCanStartChanged;
                form.Running -= OnRunning;
                if (ReferenceEquals(host.Child, form.Root))
                    host.Child = null;
            }

            hosted = null;
        }

        void Host(CloneFormView form)
        {
            Unhost();
            // A form shown by an earlier body of this step (Back, then Next before its Unloaded) leaves that body.
            OnboardingModel.Unparent(form.Root);
            host.Child = form.Root;
            hosted = form;
            form.CanStartChanged += OnCanStartChanged;
            form.Running += OnRunning;
        }

        clone.Click += (_, _) => _ = hosted?.StartAsync();
        cancel.Click += (_, _) => hosted?.Stop();

        void Refresh()
        {
            if (_detached || _model.IsEnded)
                return;
            CloneFormView form = _model.CloneForm();
            if (!ReferenceEquals(form, hosted))
                Host(form);
            // The folders' names come from the repositories' URLs or the form's folder name: plain text.
            List<string> names = [.. _model.PendingClones.Select(folder =>
                DisplayText.Sanitize(Path.GetFileName(folder.TrimEnd('\\', '/'))))];
            noteText.Text = names.Count switch
            {
                0 => string.Empty,
                1 => $"{names[0]} is cloned. It opens when you finish.",
                _ => $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]} are cloned. They open when "
                     + "you finish.",
            };
            note.Visibility = names.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            ShowButtons();
        }

        _refreshBody = Refresh;
        // The clone goes on (the model holds the form); only this body stops following it.
        panel.Unloaded += (_, _) =>
        {
            Unhost();
            // A git check this body started is dropped when it leaves the card (the git step's rule).
            if (ReferenceEquals(_gitCheckOwner, panel))
            {
                _gitCheckOwner = null;
                _gitCheckRun++;
                _gitChecking = false;
                _gitCheckCancel?.Cancel();
            }
        };
        // A launch straight on this step skipped the git step: Clone turns off if git is missing (the Mac's
        // checkGitIfNeeded on appear). Once: a result already there is kept.
        if (_gitChecking)
            _gitCheckOwner = panel;
        else if (_gitCheck is null)
            CheckGit(panel, Task.CompletedTask);
        return panel;
    }

    // The AI step.

    /// <summary>What the AI buttons do, that the provider bills the user's own key, and Show AI features; when on, the
    /// provider (<see cref="AISetup.SetProvider"/>, as Settings › AI) and its key, checked by the provider and saved by
    /// <see cref="AISetup.SaveKeyAsync"/> (Settings › AI's path). The key box is emptied as Save starts, on a provider
    /// change and when the body leaves the card; the key is never shown or logged.</summary>
    private UIElement AIStepBody()
    {
        AISetup setup = AISetup.Shared;
        var panel = new StackPanel { Spacing = 12, Padding = new Thickness(16) };
        panel.Children.Add(Wrapped("AI helps in a few places, only when you click its button:"));
        var bullets = new StackPanel { Spacing = 6 };
        bullets.Children.Add(Bullet("Write a commit message for your staged changes, or improve one in a rebase."));
        bullets.Children.Add(Bullet("Explain a commit, or your uncommitted changes, in plain words."));
        bullets.Children.Add(Bullet("Suggest how to resolve a conflict, and write a pull request's description."));
        panel.Children.Add(bullets);
        panel.Children.Add(BillingNote());

        ToggleSwitch showFeatures = SettingsRows.Switch("Show AI features");
        panel.Children.Add(SettingsRows.Row("Show AI features",
            "Off hides every AI button in the app. Nothing is sent until you click one.", showFeatures));

        var details = new StackPanel();
        // Provider.
        var provider = new ComboBox { MinWidth = 200 };
        AutomationProperties.SetName(provider, "AI provider");
        foreach (AIProvider each in AIProviders.All)
            provider.Items.Add(each.DisplayName);
        details.Children.Add(SettingsRows.Row("Provider",
            "The AI buttons use it. Change it any time in Settings › AI.", provider));
        // A custom server's base URL (and model) are set in Settings › AI.
        Button server = SettingsRows.Button("Set the Base URL in Settings › AI");
        server.Click += (_, _) => _window.Manager.OpenSettings("ai");
        Border serverDivider = SettingsRows.Divider();
        Grid serverRow = SettingsRows.Row("Server", "An OpenAI-compatible server and its model.", server);
        details.Children.Add(serverDivider);
        details.Children.Add(serverRow);
        details.Children.Add(SettingsRows.Divider());
        // The key.
        StackPanel keyLabel = SettingsRows.Label("API key", null, out TextBlock keyCaption);
        StackPanel reading = LoadingLine("Reading Credential Manager…", out ProgressRing readingSpinner);
        var saved = new TextBlock
        {
            Text = "••• saved",
            Foreground = SettingsRows.Secondary,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(saved, "API key saved");
        var keyBox = new PasswordBox { PlaceholderText = "sk-…", Width = 220, MaxLength = CredentialStore.MaxSecretBytes };
        AutomationProperties.SetName(keyBox, "API key");
        ProgressRing saving = PrUi.Spinner();
        saving.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(saving, "Saving the key");
        Button save = SettingsRows.Button("Save");
        var keyControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        keyControls.Children.Add(reading);
        keyControls.Children.Add(saved);
        keyControls.Children.Add(saving);
        keyControls.Children.Add(keyBox);
        keyControls.Children.Add(save);
        details.Children.Add(SettingsRows.Row(keyLabel, keyControls));
        panel.Children.Add(details);

        AIProvider shownProvider = setup.Provider;
        bool busy = false;
        bool updating = false;
        // The last Save's outcome for the provider shown (cleared when it changes): saved, and its text.
        (bool Saved, string Text)? result = null;

        void Refresh()
        {
            if (setup.Provider != shownProvider)
            {
                shownProvider = setup.Provider;
                keyBox.Password = string.Empty;
                result = null;
            }

            AIProvider current = shownProvider;
            updating = true;
            try
            {
                if (showFeatures.IsOn != setup.ShowFeatures)
                    showFeatures.IsOn = setup.ShowFeatures;
                int index = IndexOfProvider(current);
                if (provider.SelectedIndex != index)
                    provider.SelectedIndex = index;
            }
            finally
            {
                updating = false;
            }

            details.Visibility = setup.ShowFeatures ? Visibility.Visible : Visibility.Collapsed;
            bool custom = current == AIProvider.Custom;
            serverDivider.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
            serverRow.Visibility = serverDivider.Visibility;

            bool loaded = setup.KeysLoaded;
            bool stored = loaded && setup.KeyStored.TryGetValue(current, out bool present) && present;
            reading.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;
            PrUi.SetSpinner(readingSpinner, !loaded);
            saved.Visibility = stored ? Visibility.Visible : Visibility.Collapsed;
            bool typing = loaded && !stored;
            keyBox.Visibility = typing ? Visibility.Visible : Visibility.Collapsed;
            save.Visibility = keyBox.Visibility;
            keyBox.IsEnabled = !busy;
            save.IsEnabled = !busy && keyBox.Password.Trim().Length > 0;
            PrUi.SetSpinner(saving, typing && busy);

            switch (result)
            {
                case { Saved: true } done:
                    keyCaption.Text = done.Text;
                    keyCaption.Foreground = new SolidColorBrush(PaletteResources.Color("SuccessColor"));
                    keyCaption.Visibility = Visibility.Visible;
                    break;
                case { Saved: false } refused:
                    // The provider's or Credential Manager's words (sanitized), never the key.
                    SettingsRows.SetCaption(keyCaption, null, refused.Text);
                    break;
                default:
                    SettingsRows.SetCaption(keyCaption, KeyHint(current, stored), null);
                    break;
            }
        }

        void Save()
        {
            AIProvider current = shownProvider;
            string draft = keyBox.Password;
            if (draft.Trim().Length == 0 || busy)
                return;
            // The key stays in the box no longer than the save, a failed one included.
            keyBox.Password = string.Empty;
            busy = true;
            result = null;
            Refresh();
            _ = SaveKeyAsync(draft, current);
        }

        async Task SaveKeyAsync(string draft, AIProvider current)
        {
            string? failure = null;
            try
            {
                await setup.SaveKeyAsync(draft, current);
            }
            catch (Exception error)
            {
                failure = DisplayText.Sanitize(AISetup.Describe(error));
            }

            // Resumed on the UI thread; the provider may have changed meanwhile.
            busy = false;
            if (setup.Provider == current)
            {
                result = failure is null
                    ? (true, current.RequiresApiKey
                        ? $"{current.DisplayName} accepted the key. It is saved."
                        : "The key is saved.")
                    : (false, $"Not saved: {failure}");
            }

            if (!_detached)
                Refresh();
        }

        showFeatures.Toggled += (_, _) =>
        {
            if (!updating)
                setup.SetShowFeatures(showFeatures.IsOn);
        };
        provider.SelectionChanged += (_, _) =>
        {
            int index = provider.SelectedIndex;
            if (!updating && index >= 0 && index < AIProviders.All.Count)
                setup.SetProvider(AIProviders.All[index]);
        };
        keyBox.PasswordChanged += (_, _) => save.IsEnabled = !busy && keyBox.Password.Trim().Length > 0;
        keyBox.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter)
                return;
            e.Handled = true;
            Save();
        };
        save.Click += (_, _) => Save();

        // The model follows AISetup (its Changed refreshes this body); the box is emptied when the body leaves.
        panel.Unloaded += (_, _) => keyBox.Password = string.Empty;
        _refreshBody = Refresh;
        // Which providers have a key, read off the UI thread, so a key saved before shows as saved.
        setup.LoadKeysIfNeeded();
        return panel;
    }

    private static int IndexOfProvider(AIProvider provider)
    {
        for (int index = 0; index < AIProviders.All.Count; index++)
        {
            if (AIProviders.All[index] == provider)
                return index;
        }

        return -1;
    }

    /// <summary>The key row's hint (the Mac's keyHint, with Credential Manager for the Keychain).</summary>
    private static string KeyHint(AIProvider provider, bool stored)
    {
        if (stored)
            return "Kept in Windows Credential Manager. Change or remove it in Settings › AI.";
        if (!provider.RequiresApiKey)
            return "Optional (many local servers take none). Kept in Windows Credential Manager.";
        string host = Uri.TryCreate(provider.DefaultBaseUrl, UriKind.Absolute, out Uri? url)
            ? url.Host
            : provider.DisplayName;
        return $"From your {provider.DisplayName} account. Kept in Windows Credential Manager; only sent to {host}.";
    }

    private static FrameworkElement Bullet(string text)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        FrameworkElement icon = AIChatBubble.Sparkles(14, PaletteResources.Brush("BrandAccentBrush"));
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 3, 0, 0);
        row.Children.Add(icon);
        TextBlock label = Wrapped(text);
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        return row;
    }

    /// <summary>Histq bills nothing: the provider does, on the user's own key.</summary>
    private static Border BillingNote()
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = new FontIcon
        {
            Glyph = KeyGlyph,
            FontSize = 14,
            Foreground = PaletteResources.Brush("BrandAccentBrush"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        row.Children.Add(icon);
        TextBlock text = Wrapped(
            "Histq has no AI account of its own: you use your own API key from the provider and they bill you.");
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        return new Border
        {
            Child = row,
            Padding = new Thickness(10),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = PaletteResources.Brush("BrandAccentBrush"),
        };
    }

    // Shared.

    private static TextBlock Wrapped(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    /// <summary>A "loading" line: <paramref name="text"/> at once, its spinner (named by the text) after
    /// SpinnerDelay.</summary>
    private static StackPanel LoadingLine(string text, out ProgressRing spinner)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        spinner = PrUi.Spinner();
        spinner.Width = 16;
        spinner.Height = 16;
        spinner.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(spinner, text.TrimEnd('…'));
        line.Children.Add(spinner);
        line.Children.Add(new TextBlock
        {
            Text = text,
            Foreground = SettingsRows.Secondary,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return line;
    }
}
