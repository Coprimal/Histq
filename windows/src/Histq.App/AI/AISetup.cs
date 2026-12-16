// The AI settings the AI buttons and Settings › AI share: the active provider, each provider's model, the custom base
// URL, "Show AI features" and "Summary only" (preferences), and whether each provider's key is stored (read off the UI thread once,
// then updated by Save and Remove). The buttons are enabled only while IsReady. Ported from AISettings.swift at ee39bcc
// (AISetup, 62-222). Windows:
// - One instance for the app (Shared), made by WindowManager at startup from its preferences (read there, on the UI
//   thread, as the Mac reads UserDefaults at init); every change is written through WindowManager.SetPreference and
//   told through Changed on the UI thread. "Show AI features" follows the preference's writes (the Mac observes
//   UserDefaults).
// - The key store is AIKeys' (Credential Manager `Histq/ai.<provider>`); the AI clients use AIHttp.Client (no cache,
//   no cookie), or in a QA `-HistqAIStub` run the stub's client, which never reaches the network.
// - The custom server's key is bound to the origin (AIEndpoint.Origin) it was saved for, kept in the aiCustomKeyOrigin
//   preference: while the base URL has another origin the key counts as not stored and is never read or sent, so a
//   base URL change alone (an edit, a preferences file with another URL) cannot send it to another host. The Mac
//   sends the key to whatever base URL is set.
// - Error texts are the Mac's descriptions: AIClientError's message (without the key), Credential Manager's code
//   (AIKeys.Describe), never an exception's text.
using System.ComponentModel;
using Histq.App.Shell;
using Histq.App.Support;
using Histq.Core;
using Histq.Platform.SystemServices;
using Microsoft.UI.Dispatching;

namespace Histq.App.AI;

/// <summary>The AI setup of the app. UI thread, but for <see cref="MakeClientAsync"/>'s and the key calls' own
/// workers.</summary>
internal sealed class AISetup
{
    /// <summary>The hooks' tooltip while the active provider is not set up.</summary>
    internal const string SetUpHint = "Set up an AI provider in Settings › AI";

    private readonly WindowManager _manager;
    private readonly DispatcherQueue _dispatcher;
    private readonly Dictionary<string, string> _models;
    private readonly Dictionary<AIProvider, bool> _keyStored = [];
    private bool _customKeyPresent;
    private int _load;
    private bool _loadStarted;

    private AISetup(WindowManager manager)
    {
        _manager = manager;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        Preferences preferences = manager.Preferences;
        Provider = AIProviders.FromRawValue(preferences.Get<string>(PrefKey.AiProvider)) ?? AIProvider.OpenAI;
        _models = new Dictionary<string, string>(
            preferences.Get<Dictionary<string, string>>(PrefKey.AiModels), StringComparer.Ordinal);
        CustomBaseUrl = preferences.Get<string>(PrefKey.AiCustomBaseURL);
        CustomKeyOrigin = preferences.Get<string>(PrefKey.AiCustomKeyOrigin);
        ShowFeatures = preferences.Get<bool>(PrefKey.AiShowFeatures);
        ChatBubbleHidden = preferences.Get<bool>(PrefKey.AiChatBubbleHidden);
        CommitSummaryOnly = preferences.Get<bool>(PrefKey.AiCommitSummaryOnly);
        // Raised for every key, on the write worker (read there, off the UI thread); only a change of the switches is
        // taken.
        WindowManager.PreferenceChanged += key =>
        {
            if (key == PrefKey.AiCommitSummaryOnly)
            {
                bool summaryOnly = preferences.Get<bool>(PrefKey.AiCommitSummaryOnly);
                _dispatcher.TryEnqueue(() => CommitSummaryOnly = summaryOnly);
                return;
            }

            if (key != PrefKey.AiShowFeatures)
                return;
            bool shown = preferences.Get<bool>(PrefKey.AiShowFeatures);
            _dispatcher.TryEnqueue(() => FollowShowFeatures(shown));
        };
    }

    /// <summary>The app's setup; set by <see cref="Start"/> at startup.</summary>
    internal static AISetup Shared { get; private set; } = null!;

    /// <summary>Makes <see cref="Shared"/> from <paramref name="manager"/>'s preferences. Once, at startup, on the UI
    /// thread, after <see cref="AIKeys.Configure"/>.</summary>
    internal static void Start(WindowManager manager) => Shared ??= new AISetup(manager);

    /// <summary>Something of the setup changed: the provider, a model, the base URL, a key's presence, the keys' first
    /// read or "Show AI features". UI thread.</summary>
    internal event EventHandler? Changed;

    internal AIProvider Provider { get; private set; }

    /// <summary>The custom provider's base URL as typed.</summary>
    internal string CustomBaseUrl { get; private set; }

    /// <summary>Windows: the origin the custom server's key was saved for (aiCustomKeyOrigin); empty when none is
    /// bound.</summary>
    internal string CustomKeyOrigin { get; private set; }

    /// <summary>Windows: a custom key is stored but bound to another origin than the base URL's (or to none): it counts as
    /// not stored and is never sent.</summary>
    internal bool CustomKeyElsewhere => _customKeyPresent && !CustomKeyMatches(CustomBaseUrl, CustomKeyOrigin);

    /// <summary>Windows: the store holds a custom key (`Histq/ai.custom`), whatever origin it is bound to (read with
    /// the other keys' presence, off the UI thread): Settings offers Remove for it.</summary>
    internal bool CustomKeyPresent => _customKeyPresent;

    /// <summary>Whether each provider's key is stored; a provider missing here is not read yet, or its read
    /// failed. Windows: the custom server's key counts only while the base URL has the origin it was saved
    /// for.</summary>
    internal IReadOnlyDictionary<AIProvider, bool> KeyStored => _keyStored;

    /// <summary>The first key read has finished.</summary>
    internal bool KeysLoaded { get; private set; }

    /// <summary>Settings › AI "Show AI features" (aiShowFeatures).</summary>
    internal bool ShowFeatures { get; private set; }

    /// <summary>The AI chat's bubble is hidden in every tab (aiChatBubbleHidden): read once, then kept here.</summary>
    internal bool ChatBubbleHidden { get; private set; }

    /// <summary>Settings › AI › Summary only (aiCommitSummaryOnly), as last written: Generate Message takes it at the
    /// click (the Mac reads UserDefaults there) without waiting on a preference write.</summary>
    internal bool CommitSummaryOnly { get; private set; }

    internal void SetChatBubbleHidden(bool hidden)
    {
        if (ChatBubbleHidden == hidden)
            return;
        ChatBubbleHidden = hidden;
        _ = _manager.SetPreference(PrefKey.AiChatBubbleHidden, hidden);
        RaiseChanged();
    }

    /// <summary>"Show AI features" switched in Settings: kept and saved.</summary>
    internal void SetShowFeatures(bool shown)
    {
        if (ShowFeatures == shown)
            return;
        ShowFeatures = shown;
        _ = _manager.SetPreference(PrefKey.AiShowFeatures, shown);
        RaiseChanged();
    }

    internal void SetProvider(AIProvider provider)
    {
        if (Provider == provider)
            return;
        Provider = provider;
        _ = _manager.SetPreference(PrefKey.AiProvider, provider.RawValue);
        RaiseChanged();
    }

    /// <summary>The model typed for <paramref name="provider"/> (trimmed), else its default; empty for a custom server
    /// without one.</summary>
    internal string Model(AIProvider provider)
    {
        string typed = _models.GetValueOrDefault(provider.RawValue, "").Trim();
        return typed.Length == 0 ? provider.DefaultModel : typed;
    }

    /// <summary>The model field's text (empty = the default).</summary>
    internal string TypedModel(AIProvider provider) => _models.GetValueOrDefault(provider.RawValue, "");

    internal void SetTypedModel(string text, AIProvider provider)
    {
        if (string.Equals(TypedModel(provider), text, StringComparison.Ordinal))
            return;
        _models[provider.RawValue] = text;
        _ = _manager.SetPreference(PrefKey.AiModels, new Dictionary<string, string>(_models, StringComparer.Ordinal));
        RaiseChanged();
    }

    internal void SetCustomBaseUrl(string text)
    {
        if (string.Equals(CustomBaseUrl, text, StringComparison.Ordinal))
            return;
        CustomBaseUrl = text;
        _ = _manager.SetPreference(PrefKey.AiCustomBaseURL, text);
        UpdateCustomKeyStored();
        RaiseChanged();
    }

    /// <summary>Why the custom base URL cannot be used; null when it normalizes.</summary>
    internal AIEndpointError? CustomUrlError
    {
        get
        {
            try
            {
                AIEndpoint.Normalize(CustomBaseUrl);
                return null;
            }
            catch (AIEndpointError error)
            {
                return error;
            }
        }
    }

    /// <summary>Why <paramref name="provider"/> cannot be used yet; null when it can. A built-in provider needs its
    /// key; a custom server needs a valid base URL (its key is optional, many local servers take none) and a model,
    /// which has no default there.</summary>
    internal string? SetupProblem(AIProvider provider)
    {
        if (provider == AIProvider.Custom)
        {
            if (CustomUrlError is { } error)
                return error.Message;
        }
        else if (!KeyStored.TryGetValue(provider, out bool stored) || !stored)
        {
            // Windows: Credential Manager where the Mac reads the Keychain.
            return KeysLoaded ? "Add an API key." : "Reading Credential Manager…";
        }

        return Model(provider).Length == 0 ? "Enter a model." : null;
    }

    /// <summary>The active provider can be used: the AI buttons are enabled.</summary>
    internal bool IsReady => SetupProblem(Provider) is null;

    /// <summary>Reads which providers have a key, once (off the UI thread). The AI buttons call it when they
    /// appear.</summary>
    internal void LoadKeysIfNeeded()
    {
        if (_loadStarted)
            return;
        ReloadKeys();
    }

    /// <summary>Reads the keys' presence again (each select of the Settings page, so a key removed outside Histq
    /// shows). A newer read wins over an older one.</summary>
    internal void ReloadKeys()
    {
        _loadStarted = true;
        int load = ++_load;
        _ = ReloadKeysAsync(load);
    }

    private async Task ReloadKeysAsync(int load)
    {
#if HISTQ_QA
        await AIStub.SeedKeysIfNeededAsync();
#endif
        IReadOnlyDictionary<AIProvider, bool> stored = await AIKeys.PresenceAsync();
        if (load != _load)
            return;
        _keyStored.Clear();
        foreach ((AIProvider provider, bool present) in stored)
            _keyStored[provider] = present;
        if (stored.TryGetValue(AIProvider.Custom, out bool customPresent))
        {
            _customKeyPresent = customPresent;
            UpdateCustomKeyStored();
        }
        else
        {
            _customKeyPresent = false;
        }

        KeysLoaded = true;
#if HISTQ_QA
        AIStub.Log($"keys read: {Provider.RawValue} ready {(IsReady ? "true" : "false")} problem {SetupProblem(Provider) ?? "none"}");
#endif
        RaiseChanged();
    }

    /// <summary>
    /// Checks and saves a key typed for <paramref name="provider"/>. A built-in provider must accept it first: one model
    /// list (a GET to its own host, no diff); a custom server's key is optional and many such servers list no models,
    /// so only its characters are checked. Throws <see cref="AIClientError"/> (<see cref="AIClientErrorKind.InvalidApiKey"/>
    /// for spaces or other characters a key never has, the provider's refusal, or why it could not be reached: the key
    /// is not saved unchecked), <see cref="Win32Exception"/> or <see cref="CredentialTooLargeException"/> when the save
    /// failed. Nothing is saved when it throws. Windows: a custom server's key is bound to the base URL's origin, so it
    /// needs a valid base URL (<see cref="AIClientErrorKind"/> InvalidEndpoint otherwise).
    /// </summary>
    internal async Task SaveKeyAsync(string raw, AIProvider provider)
    {
        string key = raw.Trim();
        if (!AIChatClient.IsUsableApiKey(key))
            throw AIClientError.InvalidApiKey();
        string? origin = null;
        if (provider == AIProvider.Custom)
        {
            origin = AIEndpoint.Origin(CustomBaseUrl);
            if (origin is null)
                throw AIClientError.InvalidEndpoint(CustomUrlError?.Kind ?? AIEndpointErrorKind.InvalidUrl);
        }

        if (provider.RequiresApiKey)
        {
            HttpClient? client = ClientSession;
            await Task.Run(() => new AIChatClient(provider, key, null, client).ListModelsAsync());
        }

        // A key read started before the save (or during it) may predate the write: it no longer wins.
        ++_load;
        if (origin is not null)
        {
            try
            {
                // Windows: a key bound to another origin is unbound before the write and the new one bound after it,
                // so a failure between leaves a key bound to no origin (never sent), never the old key bound to the new
                // origin.
                if (!string.Equals(CustomKeyOrigin, origin, StringComparison.Ordinal))
                    await SetCustomKeyOriginAsync(string.Empty);
                await AIKeys.SaveAsync(key, provider);
                _customKeyPresent = true;
                // Bound in memory only once the preference is written, so the pane shows what was saved.
                await _manager.SetPreference(PrefKey.AiCustomKeyOrigin, origin);
                CustomKeyOrigin = origin;
            }
            finally
            {
                UpdateCustomKeyStored();
            }
        }
        else
        {
            await AIKeys.SaveAsync(key, provider);
            _keyStored[provider] = true;
        }

        ++_load;
        RaiseChanged();
    }

    internal async Task RemoveKeyAsync(AIProvider provider)
    {
        // A key read started before the delete (or during it) may predate it: it no longer wins.
        ++_load;
        // Forgotten first: even if the delete fails, the buttons stop using the key the user asked to remove.
        _keyStored[provider] = false;
        Task unbound = Task.CompletedTask;
        if (provider == AIProvider.Custom)
        {
            // Windows: unbound too, so a key the delete left behind is never sent.
            _customKeyPresent = false;
            unbound = SetCustomKeyOriginAsync(string.Empty);
        }

        RaiseChanged();
        try
        {
            await unbound;
            await AIKeys.DeleteAsync(provider);
        }
        finally
        {
            ++_load;
        }
    }

    /// <summary>The AI clients' transport: null (AIHttp.Client), or in a QA <c>-HistqAIStub</c> run the stub's, which
    /// never reaches the network.</summary>
    private static HttpClient? ClientSession
    {
        get
        {
#if HISTQ_QA
            return AIStub.IsEnabled ? AIStub.Client : null;
#else
            return null;
#endif
        }
    }

    /// <summary>The client of <paramref name="provider"/> with its key (read off the UI thread here, never kept), its
    /// fixed base URL or the custom one, over the AI transport. Windows: the custom server's key is read and sent only
    /// while the base URL has the origin it was saved for; otherwise the client has no key. Throws
    /// <see cref="AIClientError"/> or <see cref="Win32Exception"/>.</summary>
    internal async Task<AIChatClient> MakeClientAsync(AIProvider provider)
    {
        string baseUrl = CustomBaseUrl;
        string keyOrigin = CustomKeyOrigin;
        HttpClient? client = ClientSession;
        string? key = provider == AIProvider.Custom && !CustomKeyMatches(baseUrl, keyOrigin)
            ? null
            : await AIKeys.KeyAsync(provider);
        // Windows: a custom key unbound or bound elsewhere while it was read is dropped.
        if (provider == AIProvider.Custom && !string.Equals(CustomKeyOrigin, keyOrigin, StringComparison.Ordinal))
            key = null;
        return new AIChatClient(provider, key, baseUrl, client);
    }

    /// <summary>Windows: <paramref name="baseUrl"/> has the origin <paramref name="keyOrigin"/> a custom key was saved
    /// for; never when either is empty or invalid.</summary>
    private static bool CustomKeyMatches(string baseUrl, string keyOrigin) =>
        keyOrigin.Length > 0 && string.Equals(AIEndpoint.Origin(baseUrl), keyOrigin, StringComparison.Ordinal);

    /// <summary>Windows: the custom key counts as stored only while it is bound to the base URL's origin.</summary>
    private void UpdateCustomKeyStored()
    {
        if (_keyStored.ContainsKey(AIProvider.Custom) || _customKeyPresent)
            _keyStored[AIProvider.Custom] = _customKeyPresent && !CustomKeyElsewhere;
    }

    private Task SetCustomKeyOriginAsync(string origin)
    {
        CustomKeyOrigin = origin;
        return _manager.SetPreference(PrefKey.AiCustomKeyOrigin, origin);
    }

    /// <summary>A failure as Settings and its toasts show it: an AI client error's description (never the key), a
    /// Credential Manager failure's code, else the error's type.</summary>
    internal static string Describe(Exception error) => error is AIClientError client ? client.Message : AIKeys.Describe(error);

    private void FollowShowFeatures(bool shown)
    {
        if (ShowFeatures == shown)
            return;
        ShowFeatures = shown;
        RaiseChanged();
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
