// The cloud AI providers Histq can call (ported from Dblore's `AIProviderKind`, cut down to text-only streaming chat
// over an API key: no OAuth, no local models). The spec's "codex" is `OpenAI`: OpenAI and Codex models through an
// OpenAI API key. Gemini is reached through its OpenAI-compatible endpoint, so every provider but Anthropic speaks the
// chat-completions wire. Ported from AIProvider.swift at ee39bcc. Swift's computed properties are extension members
// (AIProviders), so they read `provider.Wire`, `provider.DefaultBaseUrl`, ... as on the Mac.
using System.Text.Json.Serialization;

namespace Histq.Core;

/// <summary>A cloud AI provider. The raw value is saved in settings and is the key's credential name: never change
/// it.</summary>
[JsonConverter(typeof(SwiftRawEnumConverter<AIProvider>))]
public enum AIProvider
{
    [JsonStringEnumMemberName("openAI")]
    OpenAI,

    [JsonStringEnumMemberName("anthropic")]
    Anthropic,

    [JsonStringEnumMemberName("gemini")]
    Gemini,

    [JsonStringEnumMemberName("xAI")]
    XAI,

    [JsonStringEnumMemberName("custom")]
    Custom,
}

/// <summary>The providers' flagship model ids at the time of writing, in one place so they are easy to update. They are
/// only defaults: the user can type any model id in Settings, and ids change as providers ship new models.</summary>
public static class AIDefaultModels
{
    public static IReadOnlyDictionary<AIProvider, string> Table { get; } = new Dictionary<AIProvider, string>
    {
        [AIProvider.OpenAI] = "gpt-5.1",
        [AIProvider.Anthropic] = "claude-sonnet-5-5",
        [AIProvider.Gemini] = "gemini-2.5-pro",
        [AIProvider.XAI] = "grok-4",
    };
}

/// <summary>The members of <see cref="AIProvider"/> (Swift's computed properties and <c>allCases</c>).</summary>
public static class AIProviders
{
    /// <summary>Every provider, in the Mac's order (<c>allCases</c>).</summary>
    public static IReadOnlyList<AIProvider> All { get; } =
        [AIProvider.OpenAI, AIProvider.Anthropic, AIProvider.Gemini, AIProvider.XAI, AIProvider.Custom];

    /// <summary>The provider whose raw value is <paramref name="raw"/> (matched exactly), or null.</summary>
    public static AIProvider? FromRawValue(string? raw) => All.Cast<AIProvider?>()
        .FirstOrDefault(provider => string.Equals(provider!.Value.RawValue, raw, StringComparison.Ordinal));

    extension(AIProvider provider)
    {
        /// <summary><c>openAI</c>, <c>anthropic</c>, <c>gemini</c>, <c>xAI</c> or <c>custom</c>.</summary>
        public string RawValue => provider switch
        {
            AIProvider.OpenAI => "openAI",
            AIProvider.Anthropic => "anthropic",
            AIProvider.Gemini => "gemini",
            AIProvider.XAI => "xAI",
            _ => "custom",
        };

        public string DisplayName => provider switch
        {
            AIProvider.OpenAI => "OpenAI",
            AIProvider.Anthropic => "Anthropic",
            AIProvider.Gemini => "Google Gemini",
            AIProvider.XAI => "xAI (Grok)",
            _ => "Custom (OpenAI-compatible)",
        };

        public AIWire Wire => provider == AIProvider.Anthropic ? AIWire.AnthropicMessages : AIWire.ChatCompletions;

        /// <summary>The base URL a built-in provider always uses; empty for <see cref="AIProvider.Custom"/>, whose URL
        /// the user enters. A built-in provider never takes a user URL, so its key can only ever reach its own
        /// host.</summary>
        public string DefaultBaseUrl => provider switch
        {
            AIProvider.OpenAI => "https://api.openai.com/v1",
            AIProvider.Anthropic => "https://api.anthropic.com/v1",
            AIProvider.Gemini => "https://generativelanguage.googleapis.com/v1beta/openai",
            AIProvider.XAI => "https://api.x.ai/v1",
            _ => "",
        };

        /// <summary>True when the chat calls tools natively on the provider's wire; false uses the text-tool protocol. A
        /// custom endpoint may not support tools, and Gemini's streamed tool calls need a thought signature echoed back
        /// whose streamed shape is undocumented.</summary>
        public bool SupportsNativeTools => provider is not AIProvider.Custom and not AIProvider.Gemini;

        /// <summary>A custom endpoint is often a local server that takes no key; every built-in provider needs
        /// one.</summary>
        public bool RequiresApiKey => provider != AIProvider.Custom;

        /// <summary>The editable default model of the provider (<see cref="AIDefaultModels"/>); empty for
        /// <see cref="AIProvider.Custom"/>.</summary>
        public string DefaultModel => AIDefaultModels.Table.TryGetValue(provider, out var model) ? model : "";
    }
}
