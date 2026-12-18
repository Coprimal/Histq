// Settings › AI: the provider the AI buttons use (Generate Message, Explain, Suggest Resolution), its API key, model and,
// for a custom OpenAI-compatible server, its base URL, plus "Test connection". The key goes only into Credential Manager
// (`Histq/ai.<provider>`, AIKeys), once the provider accepted it: Save lists the provider's models with it, and a key
// it refuses (another provider's, revoked, mistyped) is not saved and shows in a failure toast. The field is cleared as
// soon as Save is clicked and the page then shows "••• saved", never the key. Nothing is sent to a provider until the
// user clicks Save, Test connection, Load models or an AI button.
// Ported from AISettings.swift at ee39bcc (AISettings, 224-798: the provider groups first (cecb605) 334-373, the
// provider's details 374-554 with the loaded models' fuzzy filter (9d9b210, FuzzyRank), language 555-576, commit
// messages 577-591, explanations, chat, conflict resolution and pull request instructions 592-685, actions 686-798).
// Windows:
// - Every key read, Save, Remove, Test connection and Load models runs on a worker; a click shows its running state in
//   the same frame (the row's spinner fades in after SpinnerDelay). The key box is a PasswordBox, never logged, cleared
//   as Save starts.
// - "Kept in Windows Credential Manager" where the Mac says the login Keychain; "this computer" where it says "this
//   Mac". A refused key also shows on the key row (the Settings window can cover the main window's toast).
// - The instruction editors take at most 2,000 characters. The language and Catch Up rows, the switches and the
//   instructions are read off the UI thread (a skeleton shows until they and the keys are read).
// - The loaded models' picker is a drop-down with a filter box (ranked by FuzzyRank off the UI thread, best first) and
//   the ids; the model in use is the selected row.
// - The DEBUG `-HistqAI test|load-models|save-key` seams are driven by QaAIRun (Debug/QaAIRun.cs) through this pane's
//   own handlers.
// - Its rows are tagged with the AI chat's catalog ids for SettingsWindow.Reveal (task 12.3), and the rows a chat's
//   Apply can change (languages, summary only, Catch Up warning; Show AI features through AISetup) follow their
//   preference while the window is open.
using System.Diagnostics;
using Histq.App.AI;
using Histq.App.AI.Chat;
using Histq.App.Hosting;
using Histq.App.Shell;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Histq.Platform.SystemServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Settings;

internal static partial class SettingsPanes
{
    static partial void CreateAI(SettingsWindow window, ref UIElement? pane) => pane = new AIPane(window);
}

/// <summary>Test connection's state.</summary>
internal enum AITestState
{
    Idle,
    Running,
    Succeeded,
    Failed,
}

/// <summary>Load models' state: the provider's model ids, for this page's visit and provider only.</summary>
internal enum AIModelListState
{
    Idle,
    Loading,
    Loaded,
    Failed,
}

/// <summary>
/// Settings › AI. Built once; follows <see cref="AISetup.Changed"/>. The keys' presence is read again each time the
/// pane is selected (a key removed outside Histq shows). Test connection and Load models stop, and the key box is
/// cleared, when the provider changes, another pane is selected or the window closes. A value written elsewhere (the AI
/// chat's Apply) shows while the window is open, set without being written back. UI thread.
/// </summary>
internal sealed partial class AIPane : StackPanel, ISettingsRevealPane
{
    /// <summary>The Catch Up warning thresholds, in estimated tokens (offeredCatchUpWarnTokens).</summary>
    internal static readonly IReadOnlyList<int> OfferedCatchUpWarnTokens = [10_000, 20_000, 30_000, 40_000];

    /// <summary>The base URL row's hint (an error shows in its place).</summary>
    private const string BaseUrlHint = "An OpenAI-compatible server (chat completions). https, or http for this computer only.";

    /// <summary>The longest custom instructions, in characters.</summary>
    internal const int MaxInstructions = 2_000;

    private readonly SettingsWindow _window;
    private readonly WindowManager _manager;
    private readonly AISetup _setup;
    private readonly StackPanel _skeleton = new() { Spacing = SettingsWindow.CardSpacing };
    private readonly StackPanel _content = new() { Spacing = SettingsWindow.CardSpacing };
    private readonly Brush _success = new SolidColorBrush(PaletteResources.Color("SuccessColor"));

    // Provider.
    private readonly ComboBox _provider = new() { MinWidth = 220 };
    private readonly FontIcon _statusIcon = new() { FontSize = 13 };
    private readonly TextBlock _statusText = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxWidth = 320 };
    private readonly TextBlock _statusHint;

    // The provider's details.
    private readonly TextBlock _detailsTitle;
    private readonly Grid _baseUrlRow;
    private readonly Border _baseUrlDivider;
    private readonly TextBox _baseUrl = SettingsRows.Field("Base URL", "https://example.com/v1", 280);
    private readonly TextBlock _baseUrlCaption;
    private readonly DelayedSpinner _keySpinner = new("Saving the API key");
    private readonly TextBlock _keySaved = new() { Text = "••• saved", FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _removeKey = SettingsRows.Button("Remove");
    private readonly PasswordBox _keyBox = new() { PlaceholderText = "sk-…", Width = 240, MaxLength = CredentialStore.MaxSecretBytes };
    private readonly Button _saveKey = SettingsRows.Button("Save");
    private readonly TextBlock _keyCaption;
    private readonly TextBox _model = SettingsRows.Field("Model", "model id", 240);
    private readonly Button _loadModels = SettingsRows.Button("Load models");
    private readonly TextBlock _loadModelsTitle = new() { Text = "Load models" };
    private readonly DelayedSpinner _loadSpinner = new("Loading the models");
    private readonly DropDownButton _modelsButton = new() { MinHeight = 28 };
    private readonly Popup _modelsPopup = new() { IsLightDismissEnabled = false };
    private readonly Grid _modelsLayer = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly Border _modelsCard = new()
    {
        Padding = new Thickness(12),
        CornerRadius = new CornerRadius(8),
        BorderThickness = new Thickness(1),
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
        TabFocusNavigation = KeyboardNavigationMode.Cycle,
    };
    private readonly TextBox _modelFilter = new() { PlaceholderText = "Filter", IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
    private readonly ListView _modelRows = new() { SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true, MaxHeight = 300 };
    private readonly TextBlock _noMatch = SettingsRows.Caption("No match");
    private readonly TextBlock _modelCaption;
    private readonly DelayedSpinner _testSpinner = new("Testing the connection");
    private readonly Button _test = SettingsRows.Button("Test Connection");
    private readonly Button _cancelTest = SettingsRows.Button("Cancel");
    private readonly TextBlock _testCaption;

    // Show AI features, language, the instructions and chat.
    private readonly ToggleSwitch _showFeatures = SettingsRows.Switch("Show AI features");
    private readonly ComboBox _responseLanguage = new() { MinWidth = 180 };
    private readonly ComboBox _commitLanguage = new() { MinWidth = 180 };
    private readonly ToggleSwitch _summaryOnly = SettingsRows.Switch("Summary only");
    private readonly ToggleSwitch _chatReadsRepository = SettingsRows.Switch("Let the chat read the repository");
    private readonly List<(int Tokens, ToggleButton Tab)> _warnTabs = [];
    private readonly List<(PrefKey Key, TextBox Box, Button Reset)> _instructions = [];
    private readonly Dictionary<string, FrameworkElement> _revealRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FrameworkElement> _revealGroups = new(StringComparer.Ordinal);
    private readonly StackPanel _detailsGroup;
    private readonly DispatcherQueue _ui = DispatcherQueue.GetForCurrentThread();

    /// <summary>A control is being set from its preference: its change handler writes nothing.</summary>
    private bool _showing;

    private string _keyError = string.Empty;
    private bool _keyBusy;
    private AITestState _testState = AITestState.Idle;
    private string _testText = string.Empty;
    private CancellationTokenSource? _testRun;
    private AIModelListState _modelList = AIModelListState.Idle;
    private IReadOnlyList<string> _modelIds = [];
    private string _modelListError = string.Empty;
    private CancellationTokenSource? _modelRun;
    private int _filterVersion;
    private AIProvider _shownProvider;
    private string _shownBaseUrl;
    private bool _preferencesLoaded;
    private bool _closed;

    internal AIPane(SettingsWindow window)
    {
        _window = window;
        _manager = window.Manager;
        _setup = AISetup.Shared;
        _shownProvider = _setup.Provider;
        _shownBaseUrl = _setup.CustomBaseUrl;
        Spacing = SettingsWindow.CardSpacing;

        foreach (int rows in new[] { 2, 4, 1, 2, 2 })
            _skeleton.Children.Add(SettingsRows.SkeletonCard(rows));

        _statusHint = SettingsRows.Caption(string.Empty);
        _content.Children.Add(ProviderGroup());
        _detailsGroup = DetailsGroup(out _detailsTitle, out _baseUrlRow, out _baseUrlDivider, out _baseUrlCaption,
            out _keyCaption, out _modelCaption, out _testCaption);
        _content.Children.Add(_detailsGroup);
        _content.Children.Add(ShowFeaturesGroup());
        _content.Children.Add(LanguageGroup());
        _content.Children.Add(CommitMessageGroup());
        _content.Children.Add(InstructionsGroup("Explanations", "explanations_instructions", PrefKey.AiExplainInstructions,
            "Added to Histq's prompt for Explain, for a commit and for your changes. Sent to the provider with the diff.",
            "Point out changes to the public API first"));
        _content.Children.Add(ChatGroup());
        _content.Children.Add(InstructionsGroup("Conflict resolution", "conflict_resolution_instructions",
            PrefKey.AiConflictInstructions,
            "Added to Histq's prompt for Suggest Resolution. Sent to the provider with the conflict region.",
            "Prefer the current branch's naming"));
        _content.Children.Add(InstructionsGroup("Pull requests", "pull_requests_instructions",
            PrefKey.AiPullRequestInstructions,
            "Added to Histq's prompt for Generate in Create Pull Request. Sent to the provider with the branch's "
            + "commits, diff and template.",
            "Keep the description to a few short bullet points"));
        _content.Visibility = Visibility.Collapsed;

        Children.Add(_skeleton);
        Children.Add(_content);
        AssertTagged();

        // Values written elsewhere (the AI chat's Apply), followed until the window closes.
        Preferences preferences = _manager.Preferences;
        Action<PrefKey> follow = key => OnPreferenceChanged(preferences, key);
        WindowManager.PreferenceChanged += follow;
        _setup.Changed += OnSetupChanged;
        window.PaneShown += OnPaneShown;
        window.Closed += (_, _) =>
        {
            _closed = true;
            WindowManager.PreferenceChanged -= follow;
            _setup.Changed -= OnSetupChanged;
            window.PaneShown -= OnPaneShown;
            CancelTest();
            ResetModelList();
            _keyBox.Password = string.Empty;
        };
        // The pane is built on its first select: read the keys now, and again on each later select.
        _setup.ReloadKeys();
        Refresh();
        _ = LoadPreferencesAsync();
        QaCreatedHook();
    }

    /// <summary>The provider shown (its details, key and model rows).</summary>
    private AIProvider Provider => _setup.Provider;

    /// <summary>The page selected again reads the keys again; another page selected stops Test connection and Load
    /// models and clears the key box (the Mac's onDisappear).</summary>
    private void OnPaneShown(object? sender, string id)
    {
        if (_closed)
            return;
        if (string.Equals(id, "ai", StringComparison.Ordinal))
        {
            _setup.ReloadKeys();
            return;
        }

        CancelTest();
        ResetModelList();
        _keyBox.Password = string.Empty;
        Refresh();
    }

    /// <summary>The Mac's onChange(of: provider) and onChange(of: customBaseURL), then the rows.</summary>
    private void OnSetupChanged(object? sender, EventArgs e)
    {
        if (_closed)
            return;
        if (_setup.Provider != _shownProvider)
        {
            _shownProvider = _setup.Provider;
            CancelTest();
            ResetModelList();
            _keyBox.Password = string.Empty;
            _keyError = string.Empty;
            SettingsRows.Fill(_model, _setup.TypedModel(Provider), force: true);
        }

        if (!string.Equals(_setup.CustomBaseUrl, _shownBaseUrl, StringComparison.Ordinal))
        {
            _shownBaseUrl = _setup.CustomBaseUrl;
            if (Provider == AIProvider.Custom)
                ResetModelList();
        }

        Refresh();
    }

    // Groups.

    private StackPanel ProviderGroup()
    {
        StackPanel group = SettingsRows.Group("Provider",
            "Histq sends a diff, a commit or one conflict to the provider only when you click Generate Message, Explain, "
            + "Suggest Resolution or Test Connection. Nothing is saved, staged or committed until you apply it.",
            out StackPanel rows);
        _revealGroups["Provider"] = group;
        foreach (AIProvider provider in AIProviders.All)
            _provider.Items.Add(provider.DisplayName);
        AutomationProperties.SetName(_provider, "AI provider");
        _provider.SelectedIndex = IndexOf(Provider);
        _provider.SelectionChanged += (_, _) =>
        {
            if (_provider.SelectedIndex is int index and >= 0 && index < AIProviders.All.Count)
                _setup.SetProvider(AIProviders.All[index]);
        };
        rows.Children.Add(Tagged("active_provider", SettingsRows.Row("Active provider",
            "The AI buttons in the commit box, the commit details and the conflict editor use it.", _provider)));
        rows.Children.Add(SettingsRows.Divider());
        var label = new StackPanel { Spacing = 4 };
        label.Children.Add(new TextBlock { Text = "Status", FontSize = 13 });
        label.Children.Add(_statusHint);
        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        _statusIcon.VerticalAlignment = VerticalAlignment.Center;
        status.Children.Add(_statusIcon);
        status.Children.Add(_statusText);
        AutomationProperties.SetName(status, "Status");
        rows.Children.Add(SettingsRows.Row(label, status));
        return group;
    }

    private StackPanel DetailsGroup(
        out TextBlock title, out Grid baseUrlRow, out Border baseUrlDivider, out TextBlock baseUrlCaption,
        out TextBlock keyCaption, out TextBlock modelCaption, out TextBlock testCaption)
    {
        StackPanel group = SettingsRows.Group(Provider.DisplayName, null, out StackPanel rows);
        title = (TextBlock)group.Children[0];

        // Base URL (custom only).
        StackPanel baseUrlLabel = SettingsRows.Label("Base URL", null, out baseUrlCaption);
        _baseUrl.Text = _setup.CustomBaseUrl;
        _baseUrl.TextChanged += (_, _) => _setup.SetCustomBaseUrl(_baseUrl.Text);
        baseUrlRow = Tagged("base_url", SettingsRows.Row(baseUrlLabel, _baseUrl));
        rows.Children.Add(baseUrlRow);
        baseUrlDivider = SettingsRows.Divider();
        rows.Children.Add(baseUrlDivider);

        // API key.
        StackPanel keyLabel = SettingsRows.Label("API key", null, out keyCaption);
        keyCaption.IsTextSelectionEnabled = true;
        AutomationProperties.SetName(_keyBox, "API key");
        AutomationProperties.SetName(_keySaved, "API key saved");
        _keyBox.PasswordChanged += (_, _) => RefreshKeyButtons();
        _keyBox.KeyDown += OnKeyBoxKeyDown;
        _saveKey.Click += (_, _) => SaveKey(Provider);
        _removeKey.Click += (_, _) => RemoveKey(Provider);
        var keyControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        keyControls.Children.Add(_keySpinner.Ring);
        keyControls.Children.Add(_keySaved);
        keyControls.Children.Add(_removeKey);
        keyControls.Children.Add(_keyBox);
        keyControls.Children.Add(_saveKey);
        rows.Children.Add(Tagged("api_key", SettingsRows.Row(keyLabel, keyControls)));
        rows.Children.Add(SettingsRows.Divider());

        // Model.
        StackPanel modelLabel = SettingsRows.Label("Model", null, out modelCaption);
        modelCaption.IsTextSelectionEnabled = true;
        modelCaption.MaxLines = 2;
        _model.Text = _setup.TypedModel(Provider);
        _model.TextChanged += (_, _) =>
        {
            if (!_closed)
                _setup.SetTypedModel(_model.Text, Provider);
        };
        // The spinner sits over the hidden title, so the button keeps its width while the list loads.
        var loadContent = new Grid();
        loadContent.Children.Add(_loadModelsTitle);
        _loadSpinner.Ring.HorizontalAlignment = HorizontalAlignment.Center;
        loadContent.Children.Add(_loadSpinner.Ring);
        _loadModels.Content = loadContent;
        AutomationProperties.SetName(_loadModels, "Load models");
        _loadModels.Click += (_, _) => LoadModels(Provider);
        BuildModelsPicker();
        var modelControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        modelControls.Children.Add(_model);
        modelControls.Children.Add(_modelsButton);
        modelControls.Children.Add(_loadModels);
        rows.Children.Add(Tagged("model", SettingsRows.Row(modelLabel, modelControls)));
        rows.Children.Add(SettingsRows.Divider());

        // Test connection.
        StackPanel testLabel = SettingsRows.Label("Test connection", null, out testCaption);
        testCaption.IsTextSelectionEnabled = true;
        _test.Click += (_, _) => RunTest(Provider);
        _cancelTest.Click += (_, _) => CancelTest();
        var testControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        testControls.Children.Add(_testSpinner.Ring);
        testControls.Children.Add(_cancelTest);
        testControls.Children.Add(_test);
        rows.Children.Add(SettingsRows.Row(testLabel, testControls));
        return group;
    }

    /// <summary>"N models": a drop-down with a fuzzy filter over the ids (OpenRouter lists hundreds); picking one fills
    /// the model field. The model in use is the selected row. Windows: the card shows in an in-window Popup (a
    /// transparent layer over the Settings window, the card under the button), not in a Flyout: the Flyout's filter
    /// box and rows were missing from the UI Automation tree at M9 (windowed) and again at the M11 exit with
    /// ShouldConstrainToRootBounds = true, while a ContentDialog was listed there (M3) and the Catch Up sheet, an
    /// in-window Popup, was driven by vmpal_act (M9): expected to be read the same way (M12 task 4.4; the VM
    /// decides). A click on the layer, Esc, a pick, the window's deactivation or the button leaving the tree closes
    /// it, as the Flyout did.</summary>
    private void BuildModelsPicker()
    {
        AutomationProperties.SetName(_modelsButton, "Loaded models");
        AutomationProperties.SetName(_modelFilter, "Filter models");
        AutomationProperties.SetName(_modelRows, "Models");
        var panel = new StackPanel { Spacing = 6, Width = 300 };
        AutomationProperties.SetName(panel, "Loaded models");
        panel.Children.Add(_modelFilter);
        panel.Children.Add(_modelRows);
        _noMatch.Visibility = Visibility.Collapsed;
        panel.Children.Add(_noMatch);
        _modelsCard.Background = new SolidColorBrush(PaletteResources.Color("SheetCardOpaqueColor"));
        _modelsCard.BorderBrush = PaletteResources.Brush("RaisedRimBrush");
        _modelsCard.Child = panel;
        _modelsCard.SizeChanged += (_, _) => PlaceModels();
        _modelsLayer.Children.Add(_modelsCard);
        _modelsLayer.PointerPressed += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, _modelsLayer))
                return;
            e.Handled = true;
            CloseModels(restoreFocus: true);
        };
        _modelsLayer.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Escape)
                return;
            e.Handled = true;
            CloseModels(restoreFocus: true);
        };
        _modelsPopup.Opened += (_, _) => _modelFilter.Focus(FocusState.Programmatic);
        _modelsPopup.Child = _modelsLayer;
        _modelsButton.Click += (_, _) => OpenModels();
        _modelsButton.Unloaded += (_, _) => CloseModels(restoreFocus: false);
        _window.Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated)
                CloseModels(restoreFocus: false);
        };
        _modelFilter.TextChanged += (_, _) => _ = FilterAsync(_modelFilter.Text);
        _modelRows.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is not string id)
                return;
            _setup.SetTypedModel(id, Provider);
            SettingsRows.Fill(_model, id, force: true);
            CloseModels(restoreFocus: true);
        };
    }

    private void OpenModels()
    {
        if (_closed || _modelsPopup.IsOpen || _modelsButton.XamlRoot is not { } root)
            return;
        _modelFilter.Text = string.Empty;
        ShowModelRows(_modelIds);
        _modelsPopup.XamlRoot ??= root;
        root.Changed += OnModelsRootChanged;
        PlaceModels();
        _modelsPopup.IsOpen = true;
    }

    private void CloseModels(bool restoreFocus)
    {
        if (!_modelsPopup.IsOpen)
            return;
        _modelsPopup.IsOpen = false;
        if (_modelsPopup.XamlRoot is { } root)
            root.Changed -= OnModelsRootChanged;
        if (restoreFocus && !_closed)
            _modelsButton.Focus(FocusState.Programmatic);
    }

    private void OnModelsRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => PlaceModels();

    /// <summary>The layer covers the window; the card sits under the button (left edges aligned), above it when it
    /// does not fit below, kept 8 epx inside the window.</summary>
    private void PlaceModels()
    {
        if (_modelsPopup.XamlRoot is not { } root)
            return;
        const double edge = 8;
        Windows.Foundation.Size size = root.Size;
        _modelsLayer.Width = size.Width;
        _modelsLayer.Height = size.Height;
        Windows.Foundation.Point at = _modelsButton.TransformToVisual(null).TransformPoint(default);
        double width = _modelsCard.ActualWidth;
        double height = _modelsCard.ActualHeight;
        double x = Math.Max(edge, Math.Min(at.X, size.Width - width - edge));
        double below = at.Y + _modelsButton.ActualHeight + 4;
        double above = at.Y - 4 - height;
        double y = below + height <= size.Height - edge ? below
            : above >= edge ? above
            : Math.Max(edge, size.Height - edge - height);
        _modelsCard.Margin = new Thickness(x, y, 0, 0);
    }

    private StackPanel ShowFeaturesGroup()
    {
        StackPanel group = SettingsRows.Group(null, null, out StackPanel rows);
        _showFeatures.IsOn = _setup.ShowFeatures;
        _showFeatures.Toggled += (_, _) => _setup.SetShowFeatures(_showFeatures.IsOn);
        rows.Children.Add(Tagged("show_ai_features", SettingsRows.Row("Show AI features",
            "Off hides every AI button. Nothing is sent until you click one.", _showFeatures)));
        return group;
    }

    private StackPanel LanguageGroup()
    {
        StackPanel group = SettingsRows.Group("Language", null, out StackPanel rows);
        AutomationProperties.SetName(_responseLanguage, "Explanations language");
        AutomationProperties.SetName(_commitLanguage, "Commit messages language");
        foreach (AIResponseLanguage language in Enum.GetValues<AIResponseLanguage>())
        {
            _responseLanguage.Items.Add(language.DisplayName);
            _commitLanguage.Items.Add(language.DisplayName);
        }

        rows.Children.Add(Tagged("explanations_language",
            SettingsRows.Row("Explanations", "Explain, for a commit and for your changes.", _responseLanguage)));
        rows.Children.Add(SettingsRows.Divider());
        rows.Children.Add(Tagged("commit_messages_language", SettingsRows.Row("Commit messages",
            "Generate Message. Suggest Resolution keeps the code as it is.", _commitLanguage)));
        _revealGroups["Language"] = group;
        return group;
    }

    private StackPanel CommitMessageGroup()
    {
        StackPanel group = SettingsRows.Group("Commit messages", null, out StackPanel rows);
        rows.Children.Add(Tagged("summary_only", SettingsRows.Row("Summary only",
            "Generate Message writes the summary line only and keeps your description.", _summaryOnly)));
        rows.Children.Add(SettingsRows.Divider());
        _revealGroups["Commit messages"] = group;
        rows.Children.Add(InstructionsEditor("commit_messages_instructions", PrefKey.AiCommitInstructions,
            "Added to Histq's prompt for Generate Message and followed over its default style. Sent to the provider "
            + "with the staged diff.",
            "Use Conventional Commits: type(scope): summary"));
        return group;
    }

    private StackPanel ChatGroup()
    {
        StackPanel group = SettingsRows.Group("Chat", null, out StackPanel rows);
        rows.Children.Add(Tagged("read_repository", SettingsRows.Row("Let the chat read the repository",
            "Read-only git commands: log, show, diff, blame, grep and files at a commit. Files in .aiignore are never "
            + "read.", _chatReadsRepository)));
        rows.Children.Add(SettingsRows.Divider());
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (int tokens in OfferedCatchUpWarnTokens)
        {
            ToggleButton tab = PrUi.CapsuleTab($"{tokens / 1_000}k", small: true);
            int picked = tokens;
            tab.Click += (_, _) => PickWarnTokens(picked);
            _warnTabs.Add((tokens, tab));
            tabs.Children.Add(tab);
        }

        Border track = PrUi.CapsuleTrack(tabs, small: true);
        AutomationProperties.SetName(track, "Catch Up warning above");
        rows.Children.Add(Tagged("catch_up_warning", SettingsRows.Row("Catch Up warning above",
            "The Catch Up sheet asks before sending a list above this many estimated tokens.", track)));
        _revealGroups["Chat"] = group;
        return group;
    }

    /// <param name="id">The catalog id its editor is tagged with.</param>
    private StackPanel InstructionsGroup(string title, string id, PrefKey key, string hint, string placeholder)
    {
        StackPanel group = SettingsRows.Group(title, null, out StackPanel rows);
        rows.Children.Add(InstructionsEditor(id, key, hint, placeholder));
        _revealGroups[title] = group;
        return group;
    }

    /// <summary>A "Custom instructions" box (one per AI action) with Reset to Default, which empties it (Histq's prompt
    /// alone).</summary>
    private StackPanel InstructionsEditor(string id, PrefKey key, string hint, string placeholder)
    {
        var editor = Tagged(id, new StackPanel { Spacing = 8 });
        Button reset = SettingsRows.Button("Reset to Default");
        editor.Children.Add(SettingsRows.Row("Custom instructions", hint, reset));
        var box = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 88,
            MaxLength = MaxInstructions,
            PlaceholderText = placeholder,
            IsSpellCheckEnabled = false,
        };
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(box, "Custom instructions");
        reset.IsEnabled = false;
        reset.Click += (_, _) => box.Text = string.Empty;
        editor.Children.Add(box);
        _instructions.Add((key, box, reset));
        return editor;
    }

    // Preferences.

    /// <summary>Reads the language, switch, Catch Up and instruction preferences off the UI thread, shows them, then
    /// follows the controls (showing a value never writes it back). Never throws.</summary>
    private async Task LoadPreferencesAsync()
    {
        Preferences preferences = _manager.Preferences;
        PrefKey[] instructionKeys = [.. _instructions.Select(item => item.Key)];
        (string Response, string Commit, bool Summary, bool Reads, int Warn, string[] Instructions) read;
        try
        {
            read = await Task.Run(() => (
                preferences.Get<string>(PrefKey.AiResponseLanguage), preferences.Get<string>(PrefKey.AiCommitLanguage),
                preferences.Get<bool>(PrefKey.AiCommitSummaryOnly), preferences.Get<bool>(PrefKey.AiChatReadsRepository),
                preferences.Get<int>(PrefKey.AiCatchUpWarnTokens),
                instructionKeys.Select(key => preferences.Get<string>(key)).ToArray()));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("AIPane (defaults shown)", error);
            read = ((string)PrefKey.AiResponseLanguage.Default, (string)PrefKey.AiCommitLanguage.Default,
                (bool)PrefKey.AiCommitSummaryOnly.Default, (bool)PrefKey.AiChatReadsRepository.Default,
                (int)PrefKey.AiCatchUpWarnTokens.Default, [.. instructionKeys.Select(_ => string.Empty)]);
        }

        if (_closed)
            return;
        _responseLanguage.SelectedIndex = LanguageIndex(read.Response);
        _commitLanguage.SelectedIndex = LanguageIndex(read.Commit);
        _summaryOnly.IsOn = read.Summary;
        _chatReadsRepository.IsOn = read.Reads;
        ShowWarnTokens(read.Warn);
        for (int index = 0; index < _instructions.Count; index++)
        {
            (PrefKey key, TextBox box, Button reset) = _instructions[index];
            box.Text = read.Instructions[index];
            reset.IsEnabled = box.Text.Length > 0;
            string saved = box.Text;
            box.TextChanged += (_, _) =>
            {
                reset.IsEnabled = box.Text.Length > 0;
                // The fill above raises TextChanged later too: only a change is written.
                if (string.Equals(saved, box.Text, StringComparison.Ordinal))
                    return;
                saved = box.Text;
                _ = _manager.SetPreference(key, saved);
            };
        }

        _responseLanguage.SelectionChanged += (_, _) => SaveLanguage(_responseLanguage, PrefKey.AiResponseLanguage);
        _commitLanguage.SelectionChanged += (_, _) => SaveLanguage(_commitLanguage, PrefKey.AiCommitLanguage);
        _summaryOnly.Toggled += (_, _) =>
        {
            if (!_showing)
                _ = _manager.SetPreference(PrefKey.AiCommitSummaryOnly, _summaryOnly.IsOn);
        };
        _chatReadsRepository.Toggled += (_, _) =>
            _ = _manager.SetPreference(PrefKey.AiChatReadsRepository, _chatReadsRepository.IsOn);
        _preferencesLoaded = true;
        Refresh();
    }

    /// <summary>The fixed language list's index of a stored value; an unknown one shows as English.</summary>
    private static int LanguageIndex(string? raw)
    {
        AIResponseLanguage[] all = Enum.GetValues<AIResponseLanguage>();
        int index = Array.FindIndex(all, language => string.Equals(language.RawValue, raw, StringComparison.Ordinal));
        return index >= 0 ? index : Array.IndexOf(all, AIResponseLanguage.English);
    }

    private void SaveLanguage(ComboBox box, PrefKey key)
    {
        AIResponseLanguage[] all = Enum.GetValues<AIResponseLanguage>();
        if (!_showing && box.SelectedIndex is int index and >= 0 && index < all.Length)
            _ = _manager.SetPreference(key, all[index].RawValue);
    }

    private void PickWarnTokens(int tokens)
    {
        ShowWarnTokens(tokens);
        _ = _manager.SetPreference(PrefKey.AiCatchUpWarnTokens, tokens);
    }

    /// <summary>The tab of <paramref name="tokens"/> checked; none for a value not offered (left as stored).</summary>
    private void ShowWarnTokens(int tokens)
    {
        foreach ((int each, ToggleButton tab) in _warnTabs)
            tab.IsChecked = each == tokens;
    }

    /// <summary>A preference was written (the write worker): a row the AI chat's Apply can change reads its new value
    /// here, then shows it on the UI thread. The instruction boxes are not followed (no Apply writes them; typing would
    /// race their own writes).</summary>
    private void OnPreferenceChanged(Preferences preferences, PrefKey key)
    {
        if (_closed)
            return;
        try
        {
            Follow(preferences, key);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("AIPane (a changed preference not shown)", error);
        }
    }

    /// <summary>Reads the row's new value (the write worker) and shows it on the UI thread.</summary>
    private void Follow(Preferences preferences, PrefKey key)
    {
        switch (key)
        {
            case PrefKey.AiResponseLanguage:
                int response = LanguageIndex(preferences.Get<string>(key));
                _ui.TryEnqueue(() => Show(() => _responseLanguage.SelectedIndex = response));
                break;
            case PrefKey.AiCommitLanguage:
                int commit = LanguageIndex(preferences.Get<string>(key));
                _ui.TryEnqueue(() => Show(() => _commitLanguage.SelectedIndex = commit));
                break;
            case PrefKey.AiCommitSummaryOnly:
                bool summary = preferences.Get<bool>(key);
                _ui.TryEnqueue(() => Show(() => _summaryOnly.IsOn = summary));
                break;
            case PrefKey.AiCatchUpWarnTokens:
                int tokens = preferences.Get<int>(key);
                _ui.TryEnqueue(() => Show(() => ShowWarnTokens(tokens)));
                break;
        }
    }

    /// <summary>Sets a control from its preference without its handler writing it back. UI thread.</summary>
    private void Show(Action set)
    {
        if (_closed)
            return;
        _showing = true;
        try
        {
            set();
        }
        finally
        {
            _showing = false;
        }
    }

    // Reveal.

    public bool IsContentShown => _content.Visibility == Visibility.Visible;

    public event EventHandler? ContentShown;

    public FrameworkElement? RevealRow(string rowId) => _revealRows.GetValueOrDefault(rowId);

    /// <summary>The provider's group goes by the active provider's name, as the page titles it.</summary>
    public FrameworkElement? RevealGroup(string title) =>
        string.Equals(title, _detailsTitle.Text, StringComparison.Ordinal)
            ? _detailsGroup
            : _revealGroups.GetValueOrDefault(title);

    /// <summary><paramref name="row"/>, tagged with the catalog id <paramref name="id"/>.</summary>
    private T Tagged<T>(string id, T row)
        where T : FrameworkElement
    {
        _revealRows[id] = row;
        return row;
    }

    /// <summary>Every AI row of the AI chat's catalog has its tag here (Base URL's too: the custom server's).</summary>
    [Conditional("DEBUG")]
    private void AssertTagged()
    {
        foreach (string id in AISettingsCatalog.Ids)
        {
            if (AISettingsCatalog.LocationOf(id) is { PaneId: "ai", RowId: { } rowId })
                Debug.Assert(_revealRows.ContainsKey(rowId), $"AIPane: no row tagged {rowId}");
        }

        Debug.Assert(_revealRows.ContainsKey("base_url"), "AIPane: no row tagged base_url");
    }

    // State.

    /// <summary>Every row from the setup and the pane's state. UI thread.</summary>
    private void Refresh()
    {
        if (_closed)
            return;
        bool loaded = _setup.KeysLoaded && _preferencesLoaded;
        bool wasShown = IsContentShown;
        _skeleton.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;
        _content.Visibility = loaded ? Visibility.Visible : Visibility.Collapsed;

        AIProvider provider = Provider;
        if (_provider.SelectedIndex != IndexOf(provider))
            _provider.SelectedIndex = IndexOf(provider);
        if (_showFeatures.IsOn != _setup.ShowFeatures)
            _showFeatures.IsOn = _setup.ShowFeatures;

        // Status.
        string modelName = _setup.Model(provider) is { Length: > 0 } name ? name : "no model yet";
        _statusHint.Text = $"{provider.DisplayName} with {DisplayText.Sanitize(modelName)}";
        if (_setup.SetupProblem(provider) is { } problem)
        {
            _statusIcon.Glyph = "";
            _statusIcon.Foreground = SettingsRows.Secondary;
            _statusText.Text = problem;
            _statusText.Foreground = SettingsRows.Secondary;
        }
        else
        {
            _statusIcon.Glyph = "";
            _statusIcon.Foreground = _success;
            _statusText.Text = "Ready";
            _statusText.Foreground = _success;
        }

        // Details.
        _detailsTitle.Text = provider.DisplayName;
        bool custom = provider == AIProvider.Custom;
        _baseUrlRow.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        _baseUrlDivider.Visibility = _baseUrlRow.Visibility;
        SettingsRows.Fill(_baseUrl, _setup.CustomBaseUrl, force: false);
        string? urlError = _setup.CustomBaseUrl.Length > 0 ? _setup.CustomUrlError?.Message : null;
        SettingsRows.SetCaption(_baseUrlCaption, BaseUrlHint, urlError);

        RefreshKeyButtons();
        SettingsRows.SetCaption(_keyCaption,
            provider.RequiresApiKey
                ? $"Kept in Windows Credential Manager; only sent to {HostName(provider)}."
                : CustomKeyNote() ?? "Optional (many local servers take none). Kept in Windows Credential Manager.",
            _keyError.Length > 0 ? _keyError : null);

        _model.PlaceholderText = provider.DefaultModel.Length == 0 ? "model id" : provider.DefaultModel;
        RefreshModelRow(provider);
        RefreshTestRow(provider);
        if (loaded && !wasShown)
            ContentShown?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshKeyButtons()
    {
        AIProvider provider = Provider;
        bool stored = _setup.KeyStored.TryGetValue(provider, out bool present) && present;
        // Windows: a custom key bound to another origin (or none) is still offered for Remove, beside the key box.
        bool removable = stored || (provider == AIProvider.Custom && _setup.CustomKeyPresent);
        _keySaved.Visibility = stored ? Visibility.Visible : Visibility.Collapsed;
        _removeKey.Visibility = removable ? Visibility.Visible : Visibility.Collapsed;
        _removeKey.IsEnabled = !_keyBusy;
        _keyBox.Visibility = stored ? Visibility.Collapsed : Visibility.Visible;
        _saveKey.Visibility = _keyBox.Visibility;
        _saveKey.IsEnabled = !_keyBusy && _keyBox.Password.Trim().Length > 0;
        _keySpinner.Set(_keyBusy);
    }

    private void RefreshModelRow(AIProvider provider)
    {
        bool loadedIds = _modelList == AIModelListState.Loaded && _modelIds.Count > 0;
        _modelsButton.Visibility = loadedIds ? Visibility.Visible : Visibility.Collapsed;
        _modelsButton.Content = _modelIds.Count == 1 ? "1 model" : $"{_modelIds.Count} models";
        bool keyStored = _setup.KeyStored.TryGetValue(provider, out bool present) && present;
        _loadModels.Visibility = !loadedIds && (!provider.RequiresApiKey || keyStored) ? Visibility.Visible : Visibility.Collapsed;
        bool loading = _modelList == AIModelListState.Loading;
        bool canLoad = CanLoadModels(provider);
        _loadModels.IsEnabled = !loading && canLoad;
        _loadModelsTitle.Opacity = loading ? 0 : 1;
        _loadSpinner.Set(loading);
        ToolTipService.SetToolTip(_loadModels,
            canLoad ? $"Lists the models of {provider.DisplayName}" : _setup.CustomUrlError?.Message);
        switch (_modelList)
        {
            case AIModelListState.Failed:
                SettingsRows.SetCaption(_modelCaption, null, DisplayText.Sanitize(_modelListError));
                break;
            case AIModelListState.Loaded when _modelIds.Count == 0:
                SettingsRows.SetCaption(_modelCaption, "No models listed; type the model id.", null);
                break;
            default:
                SettingsRows.SetCaption(_modelCaption, provider.DefaultModel.Length == 0
                    ? "The model id your server serves."
                    : $"Empty uses {provider.DefaultModel}. Any model id of the provider works.", null);
                break;
        }
    }

    private void RefreshTestRow(AIProvider provider)
    {
        bool running = _testState == AITestState.Running;
        _testSpinner.Set(running);
        _cancelTest.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        _test.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        string? problem = _setup.SetupProblem(provider);
        _test.IsEnabled = problem is null;
        ToolTipService.SetToolTip(_test, problem ?? $"Sends a one-line prompt to {provider.DisplayName}");
        switch (_testState)
        {
            case AITestState.Succeeded:
                SettingsRows.SetCaption(_testCaption, _testText, null);
                _testCaption.Foreground = _success;
                break;
            case AITestState.Failed:
                SettingsRows.SetCaption(_testCaption, null, DisplayText.Sanitize(_testText));
                break;
            default:
                SettingsRows.SetCaption(_testCaption,
                    "Sends a one-line prompt and waits for the first words of the answer.", null);
                break;
        }
    }

    private static int IndexOf(AIProvider provider)
    {
        for (int index = 0; index < AIProviders.All.Count; index++)
        {
            if (AIProviders.All[index] == provider)
                return index;
        }

        return 0;
    }

    /// <summary>Windows: why the key row shows the key box (and Remove) while a custom key is stored for another origin
    /// than the base URL's (the key is not sent); null otherwise, or while the base URL shows its own error.</summary>
    private string? CustomKeyNote()
    {
        if (!_setup.CustomKeyElsewhere || _setup.CustomUrlError is not null)
            return null;
        string origin = DisplayText.Sanitize(_setup.CustomKeyOrigin, 200);
        return origin.Length > 0
            ? $"The key was saved for {origin}; enter it again for this base URL, or remove it."
            : "The saved key is not tied to this base URL; enter it again, or remove it.";
    }

    private static string HostName(AIProvider provider) =>
        Uri.TryCreate(provider.DefaultBaseUrl, UriKind.Absolute, out Uri? url) ? url.Host : provider.DisplayName;

    /// <summary>Load models can run: a built-in provider has its key saved; a custom server has a valid base URL (its
    /// key is optional and it may have no model yet).</summary>
    private bool CanLoadModels(AIProvider provider) =>
        provider.RequiresApiKey
            ? _setup.KeyStored.TryGetValue(provider, out bool stored) && stored
            : _setup.CustomUrlError is null;

    // Actions.

    private void OnKeyBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter)
            return;
        e.Handled = true;
        SaveKey(Provider);
    }

    /// <summary>Save: the key leaves the box (and the pane's state) at once, the row shows its spinner in the click's
    /// frame, and the check and the save run on workers. A refused key shows in a failure toast and on the row.</summary>
    private void SaveKey(AIProvider provider)
    {
        string draft = _keyBox.Password;
        if (draft.Trim().Length == 0 || _keyBusy)
            return;
        // The key stays in the pane no longer than the save, a failed one included.
        _keyBox.Password = string.Empty;
        _keyBusy = true;
        _keyError = string.Empty;
        QaSaveStarted();
        Refresh();
        _ = SaveKeyAsync(draft, provider);
    }

    private async Task SaveKeyAsync(string draft, AIProvider provider)
    {
        string? failure = null;
        try
        {
            await _setup.SaveKeyAsync(draft, provider);
#if HISTQ_QA
            AIStub.Log($"key saved {provider.RawValue}");
#endif
        }
        catch (Exception error)
        {
            failure = DisplayText.Sanitize(AISetup.Describe(error));
            _manager.Windows.FirstOrDefault()?.ShowToast(
                ToastKind.Failure, $"{provider.DisplayName} API key not saved", failure, null);
#if HISTQ_QA
            AIStub.Log($"key not saved {provider.RawValue}: {failure}");
#endif
        }

        _keyBusy = false;
        if (failure is not null && Provider == provider)
            _keyError = $"{provider.DisplayName} API key not saved: {failure}";
        QaSaveEnded(failure);
        Refresh();
    }

    private void RemoveKey(AIProvider provider)
    {
        if (_keyBusy)
            return;
        CancelTest();
        ResetModelList();
        _keyBusy = true;
        _keyError = string.Empty;
        Refresh();
        _ = RemoveKeyAsync(provider);
    }

    private async Task RemoveKeyAsync(AIProvider provider)
    {
        try
        {
            await _setup.RemoveKeyAsync(provider);
        }
        catch (Exception error)
        {
            _keyError = $"The key could not be removed: {AIKeys.Describe(error)}";
        }

        _keyBusy = false;
        Refresh();
    }

    /// <summary>A tiny prompt; success needs at least one text piece, since a 200 answer that is not a stream ends with
    /// no text and no error. Running shows in the click's frame; the stream is read on a worker.</summary>
    private void RunTest(AIProvider provider)
    {
        _testRun?.Cancel();
        var run = new CancellationTokenSource();
        _testRun = run;
        _testState = AITestState.Running;
        string modelName = _setup.Model(provider);
        Refresh();
        _ = TestAsync(provider, modelName, run);
    }

    private async Task TestAsync(AIProvider provider, string modelName, CancellationTokenSource run)
    {
        CancellationToken cancellation = run.Token;
        try
        {
            AIChatClient client = await _setup.MakeClientAsync(provider);
            var request = new AIChatRequest(modelName, "You are a connection check. Answer briefly.",
                [new AIChatMessage(AIChatRole.User, "Reply with the single word OK.")], maxTokens: 16);
            int pieces = await Task.Run(async () =>
            {
                int count = 0;
                await foreach (string piece in client.Stream(request, cancellation).ConfigureAwait(false))
                {
                    if (piece.Length == 0)
                        continue;
                    // The first words prove the connection; the rest is not needed.
                    if (++count >= 4)
                        break;
                }

                return count;
            }, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_testRun, run))
                return;
            if (pieces == 0)
            {
                _testState = AITestState.Failed;
                _testText = $"{provider.DisplayName} answered without any text. Check the model and the base URL.";
                return;
            }

            _testState = AITestState.Succeeded;
            _testText = $"{provider.DisplayName} answered with {DisplayText.Sanitize(modelName)}.";
#if HISTQ_QA
            AIStub.Log($"test-connection ok {provider.RawValue} pieces {pieces}");
#endif
        }
        catch (Exception error)
        {
            if (error is OperationCanceledException || cancellation.IsCancellationRequested || !ReferenceEquals(_testRun, run))
                return;
            _testState = AITestState.Failed;
            _testText = AISetup.Describe(error);
#if HISTQ_QA
            AIStub.Log($"test-connection failed {provider.RawValue}: {_testText}");
#endif
        }
        finally
        {
            if (ReferenceEquals(_testRun, run))
            {
                _testRun = null;
                run.Dispose();
                Refresh();
            }
        }
    }

    private void CancelTest()
    {
        CancellationTokenSource? run = _testRun;
        _testRun = null;
        run?.Cancel();
        if (_testState == AITestState.Running)
            _testState = AITestState.Idle;
        if (!_closed)
            Refresh();
    }

    /// <summary>Lists <paramref name="provider"/>'s models (one GET with its key) on a worker; the errors are already
    /// without the key.</summary>
    private void LoadModels(AIProvider provider)
    {
        _modelRun?.Cancel();
        var run = new CancellationTokenSource();
        _modelRun = run;
        _modelList = AIModelListState.Loading;
        Refresh();
        _ = LoadModelsAsync(provider, run);
    }

    private async Task LoadModelsAsync(AIProvider provider, CancellationTokenSource run)
    {
        CancellationToken cancellation = run.Token;
        try
        {
            AIChatClient client = await _setup.MakeClientAsync(provider);
            IReadOnlyList<string> ids = await Task.Run(() => client.ListModelsAsync(cancellation), cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_modelRun, run))
                return;
            _modelIds = ids;
            _modelList = AIModelListState.Loaded;
#if HISTQ_QA
            AIStub.Log($"models loaded {provider.RawValue} {ids.Count}: {string.Join(",", ids)}");
#endif
        }
        catch (Exception error)
        {
            if (error is OperationCanceledException || cancellation.IsCancellationRequested || !ReferenceEquals(_modelRun, run))
                return;
            _modelListError = AISetup.Describe(error);
            _modelList = AIModelListState.Failed;
#if HISTQ_QA
            AIStub.Log($"models failed {provider.RawValue}: {_modelListError}");
#endif
        }
        finally
        {
            if (ReferenceEquals(_modelRun, run))
            {
                _modelRun = null;
                run.Dispose();
                Refresh();
            }
        }
    }

    private void ResetModelList()
    {
        CancellationTokenSource? run = _modelRun;
        _modelRun = null;
        run?.Cancel();
        _modelList = AIModelListState.Idle;
        _modelIds = [];
        _modelListError = string.Empty;
        CloseModels(restoreFocus: false);
    }

    // The loaded models' filter.

    /// <summary>The ids every word of <paramref name="query"/> hits by <see cref="FuzzyRank"/>, best first; all for an
    /// empty query. Pure: runs on a worker.</summary>
    internal static IReadOnlyList<string> FilterModels(IReadOnlyList<string> ids, string query, CancellationToken ct = default)
    {
        if (FuzzyRank.Keywords(query).Count == 0)
            return ids;
        IReadOnlyList<IReadOnlyList<string>> texts = [.. ids.Select(id => (IReadOnlyList<string>)[id.ToLowerInvariant()])];
        return [.. FuzzyRank.Rank(texts, query, ids.Count, ct).Select(index => ids[index])];
    }

    /// <summary>Ranks the ids for the typed filter on a worker; only the latest typing's result shows.</summary>
    private async Task FilterAsync(string query)
    {
        int version = ++_filterVersion;
        IReadOnlyList<string> ids = _modelIds;
        IReadOnlyList<string> shown = await Task.Run(() => FilterModels(ids, query));
        if (version != _filterVersion || _closed)
            return;
        ShowModelRows(shown);
        QaFiltered(query, shown);
    }

    private void ShowModelRows(IReadOnlyList<string> ids)
    {
        _modelRows.ItemsSource = ids;
        string current = _setup.Model(Provider);
        _modelRows.SelectedItem = ids.FirstOrDefault(id => string.Equals(id, current, StringComparison.Ordinal));
        _noMatch.Visibility = ids.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // QA hooks (Debug/QaAIRun.cs implements them in QA builds; compiled away otherwise).

    partial void QaCreatedHook();

    partial void QaFiltered(string query, IReadOnlyList<string> ids);

    partial void QaSaveStarted();

    partial void QaSaveEnded(string? failure);

    /// <summary>A row's progress ring that fades in only after SpinnerDelay, so a fast answer never flashes it.</summary>
    private sealed class DelayedSpinner
    {
        private readonly DispatcherQueueTimer _timer;
        private bool _on;

        internal DelayedSpinner(string name)
        {
            Ring = new ProgressRing
            {
                Width = PaletteResources.Double("SpinnerSize"),
                Height = PaletteResources.Double("SpinnerSize"),
                IsActive = false,
                Opacity = 0,
                Visibility = Visibility.Collapsed,
                VerticalAlignment = VerticalAlignment.Center,
                OpacityTransition = new ScalarTransition { Duration = PaletteResources.TimeSpan("MotionStandardDuration") },
            };
            AutomationProperties.SetName(Ring, name);
            _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _timer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
            _timer.IsRepeating = false;
            _timer.Tick += (_, _) =>
            {
                if (_on)
                    Ring.Opacity = 1;
            };
        }

        internal ProgressRing Ring { get; }

        /// <summary>On: the ring takes its place at once, visible after the delay; off: gone at once.</summary>
        internal void Set(bool on)
        {
            if (_on == on)
                return;
            _on = on;
            Ring.IsActive = on;
            Ring.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            Ring.Opacity = 0;
            if (on)
                _timer.Start();
            else
                _timer.Stop();
        }
    }
}
