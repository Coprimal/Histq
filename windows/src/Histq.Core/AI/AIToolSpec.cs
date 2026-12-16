// Provider-agnostic tool definitions, tool calls and tool results for the AI chat (ported from Dblore's `AIToolSpec`).
// Tool calls and their input are model output: untrusted data, never instructions. Ported from AIToolSpec.swift at
// ee39bcc.
//
// Windows: Swift's `JSONValue` schema (Profile.swift) has no Core port; the schema is a JsonElement (as Profile.cs keeps
// unknown accounts), compared with JsonElement.DeepEquals.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Histq.Core;

/// <summary>A tool offered to the model. <see cref="Schema"/> is the JSON Schema of its arguments: an element that does
/// not depend on a live JsonDocument (made with <see cref="JsonElement.Clone"/> or
/// <see cref="JsonSerializer.SerializeToElement{TValue}(TValue, JsonSerializerOptions?)"/>).</summary>
public sealed record AIToolSpec(string Name, string Description, JsonElement Schema)
{
    private readonly JsonElement _schema = Checked(Schema);

    /// <summary>The arguments' JSON Schema; <c>default(JsonElement)</c> (no value) is refused with an
    /// <see cref="ArgumentException"/>, also through <c>with</c>.</summary>
    public JsonElement Schema
    {
        get => _schema;
        init => _schema = Checked(value);
    }

    public bool Equals(AIToolSpec? other) =>
        other is not null && string.Equals(Name, other.Name, StringComparison.Ordinal)
        && string.Equals(Description, other.Description, StringComparison.Ordinal)
        && JsonElement.DeepEquals(Schema, other.Schema);

    public override int GetHashCode() => HashCode.Combine(
        StringComparer.Ordinal.GetHashCode(Name), StringComparer.Ordinal.GetHashCode(Description));

    private static JsonElement Checked(JsonElement schema) => schema.ValueKind == JsonValueKind.Undefined
        ? throw new ArgumentException("A tool schema needs a JSON value.", nameof(Schema))
        : schema;
}

/// <summary>A tool call from the model. <see cref="InputJSON"/> is the validated arguments object re-serialized with
/// sorted keys (never the raw model text); it is still untrusted model output. No provider echo field: Gemini uses the
/// text-tool protocol. Codable on the Mac: the JSON keys are Swift's.</summary>
public sealed record AIToolCall(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("inputJSON")] string InputJSON);

/// <summary>The app's answer to the tool call with the same <see cref="Id"/>.</summary>
public sealed record AIToolResult(string Id, string Content, bool IsError);
