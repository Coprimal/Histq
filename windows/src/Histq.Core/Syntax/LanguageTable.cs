// The languages SyntaxScanner knows. Their keywords, delimiters and file names are data of the Rust core
// (core/histq-core/src/syntax/languages.rs). Unknown files have no language and render as plain text. The Swift side is
// HistqCore's Syntax/LanguageTable.swift.
namespace Histq.Core;

/// <summary>A language of the core. Equal when the ids are equal.</summary>
public sealed class Language : IEquatable<Language>
{
    internal Language(string id)
    {
        Id = id;
        ScanRequest = CoreMessage.Request("syntax.scan", new { language = id, rules = NativeCore.TextRules }).Json;
    }

    /// <summary>Display name, also the identity: "Swift", "C/C++/Objective-C", "Python", ...</summary>
    public string Id { get; }

    public string Name => Id;

    /// <summary>The JSON of <c>syntax.scan</c>, kept because every scan sends it.</summary>
    internal byte[] ScanRequest { get; }

    public bool Equals(Language? other) => other is not null && string.Equals(Id, other.Id, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as Language);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Id);
}

/// <summary>Finds the language of a file from its name.</summary>
public static class LanguageTable
{
    /// <summary>Lazy, so that a missing library throws its own exception and not a type initializer's.</summary>
    private static readonly Lazy<IReadOnlyList<Language>> Languages = new(() =>
        NativeCore.Call(CoreMessage.Request("syntax.languages", new { }), reply => reply.Decode<AllReply>())
            .Languages.Select(id => new Language(id)).ToList());

    /// <summary>The language of <paramref name="path"/> (only its last <c>/</c> component counts), or null for plain text.</summary>
    public static Language? LanguageForPath(string path)
    {
        var found = NativeCore.Call(
            CoreMessage.Request("syntax.language", new { path, rules = NativeCore.TextRules }),
            reply => reply.Decode<PathReply>()).Language;
        return found is null ? null : All.First(language => string.Equals(language.Id, found, StringComparison.Ordinal));
    }

    /// <summary>Every language, in display order.</summary>
    public static IReadOnlyList<Language> All => Languages.Value;

    private sealed record AllReply(string[] Languages);

    private sealed record PathReply(string? Language);
}
