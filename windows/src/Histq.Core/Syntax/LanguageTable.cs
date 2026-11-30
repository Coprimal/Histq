// The languages SyntaxScanner knows, as data: each one is the same generic scanner configured with its comment and
// string delimiters, keywords and a type heuristic. Unknown files have no language and render as plain text. Delimiters
// are UTF-16 strings, matched unit by unit. Ported from LanguageTable.swift (1-427) at fa39b0c.
namespace Histq.Core;

/// <summary>
/// A string literal form. <see cref="Close"/> is searched from just after <see cref="Open"/>; a backslash escapes the
/// next unit when <see cref="Escapes"/> is set.
/// </summary>
internal sealed record StringRule(string Open, string Close)
{
    public bool Escapes { get; init; } = true;

    /// <summary>
    /// Spans lines (Swift <c>"""</c>, Python <c>'''</c>, JS template literals): an unclosed one carries over to the next
    /// line. A single-line string that is not closed ends at the end of its line.
    /// </summary>
    public bool Multiline { get; init; }

    /// <summary>
    /// A character literal (<c>'a'</c>, <c>'\n'</c>): only taken as a string when it closes right away, so a Rust
    /// lifetime (<c>'a</c>) stays code.
    /// </summary>
    public bool IsCharacter { get; init; }
}

/// <summary>A block comment form, e.g. <c>/*</c> ... <c>*/</c>.</summary>
internal sealed record BlockCommentRule(string Open, string Close)
{
    /// <summary>Swift and Rust nest block comments.</summary>
    public bool Nests { get; init; }
}

/// <summary>The scanner configuration of one language. Equal when the ids are equal.</summary>
public sealed class Language : IEquatable<Language>
{
    private int? _maxWordLength;

    internal Language(string id)
    {
        Id = id;
    }

    /// <summary>Display name, also the identity: "Swift", "C/C++/Objective-C", "Python", ...</summary>
    public string Id { get; }

    public string Name => Id;

    internal IReadOnlyList<string> LineComments { get; init; } = [];

    internal IReadOnlyList<BlockCommentRule> BlockComments { get; init; } = [];

    /// <summary>Longest delimiters first (<c>"""</c> before <c>"</c>).</summary>
    internal IReadOnlyList<StringRule> Strings { get; init; } = [];

    internal IReadOnlySet<string> Keywords { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Built-in types that are not capitalized (<c>int</c>, <c>u32</c>, <c>str</c>).</summary>
    internal IReadOnlySet<string> Types { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Identifiers starting with an ASCII capital letter are types (<c>String</c>, <c>Greeter</c>).</summary>
    internal bool CapitalizedTypes { get; init; }

    /// <summary>Keywords are matched in lowercase (SQL); <see cref="Keywords"/> must then be lowercase.</summary>
    internal bool CaseInsensitive { get; init; }

    /// <summary>
    /// Units that start an attribute or directive (<c>@</c> of <c>@objc</c>, <c>#</c> of <c>#include</c>): the whole word
    /// is a keyword.
    /// </summary>
    internal string DirectivePrefixes { get; init; } = "";

    /// <summary>Units that may start an identifier besides letters and <c>_</c> (<c>$</c> of <c>$var</c>).</summary>
    internal string IdentifierStarts { get; init; } = "";

    /// <summary>Units allowed inside an identifier besides letters, digits and <c>_</c> (<c>-</c> of <c>font-size</c>).</summary>
    internal string IdentifierParts { get; init; } = "";

    /// <summary>An identifier right before <c>: </c> (or a final <c>:</c>) is a key, shown as a keyword (YAML).</summary>
    internal bool ColonKeys { get; init; }

    /// <summary>An identifier right after <c>&lt;</c> or <c>&lt;/</c> is a tag name, shown as a keyword (HTML/XML).</summary>
    internal bool TagKeywords { get; init; }

    /// <summary>
    /// Line comments start only at the line start or after whitespace, so <c>$#</c>, <c>${#a}</c> and
    /// <c>http://host/#x</c> stay code (Shell, YAML, CSS).
    /// </summary>
    internal bool LineCommentsAfterSpaceOnly { get; init; }

    /// <summary>A line whose first unit is this prefix is one token of that kind (Markdown <c>#</c> headings).</summary>
    internal IReadOnlyList<(string Prefix, TokenKind Kind)> LinePrefixes { get; init; } = [];

    internal bool HighlightsNumbers { get; init; } = true;

    internal bool HighlightsPunctuation { get; init; } = true;

    /// <summary>Length in UTF-16 units of the longest keyword or built-in type: longer identifiers skip the lookup.</summary>
    internal int MaxWordLength =>
        _maxWordLength ??= Keywords.Concat(Types).Select(word => word.Length).DefaultIfEmpty(0).Max();

    public bool Equals(Language? other) => other is not null && string.Equals(Id, other.Id, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as Language);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Id);
}

/// <summary>Finds the language of a file from its name.</summary>
public static class LanguageTable
{
    /// <summary>The language of <paramref name="path"/> (only its last <c>/</c> component counts), or null for plain text.</summary>
    public static Language? LanguageForPath(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        if (ByFileName.TryGetValue(name, out var language))
        {
            return language;
        }

        if (name.StartsWith("Dockerfile.", StringComparison.Ordinal)
            || name.StartsWith("Containerfile.", StringComparison.Ordinal))
        {
            return Definitions.Dockerfile;
        }

        var dot = name.LastIndexOf('.');
        if (dot <= 0)
        {
            return null;
        }

        return ByExtension.GetValueOrDefault(name[(dot + 1)..].ToLowerInvariant());
    }

    /// <summary>Every language, in display order.</summary>
    public static IReadOnlyList<Language> All { get; } =
    [
        Definitions.Swift, Definitions.CFamily, Definitions.Rust, Definitions.Go, Definitions.Python, Definitions.Ruby,
        Definitions.JavaScript, Definitions.Json, Definitions.Yaml, Definitions.Toml, Definitions.Markdown,
        Definitions.Markup, Definitions.Css, Definitions.Shell, Definitions.Sql, Definitions.Java, Definitions.Kotlin,
        Definitions.CSharp, Definitions.Php, Definitions.Dockerfile,
    ];

    private static readonly Dictionary<string, Language> ByExtension = MakeByExtension();

    private static readonly Dictionary<string, Language> ByFileName = new(StringComparer.Ordinal)
    {
        ["Dockerfile"] = Definitions.Dockerfile, ["Containerfile"] = Definitions.Dockerfile,
        ["Gemfile"] = Definitions.Ruby, ["Rakefile"] = Definitions.Ruby, ["Podfile"] = Definitions.Ruby,
        ["Fastfile"] = Definitions.Ruby, ["Brewfile"] = Definitions.Ruby,
        [".bashrc"] = Definitions.Shell, [".bash_profile"] = Definitions.Shell, [".zshrc"] = Definitions.Shell,
        [".zprofile"] = Definitions.Shell, [".profile"] = Definitions.Shell,
        ["Package.resolved"] = Definitions.Json, ["Cargo.lock"] = Definitions.Toml,
    };

    private static Dictionary<string, Language> MakeByExtension()
    {
        (Language Language, string Extensions)[] table =
        [
            (Definitions.Swift, "swift"),
            (Definitions.CFamily, "c h cc cpp cxx hh hpp hxx m mm inl"),
            (Definitions.Rust, "rs"),
            (Definitions.Go, "go"),
            (Definitions.Python, "py pyw pyi"),
            (Definitions.Ruby, "rb rake gemspec podspec"),
            (Definitions.JavaScript, "js mjs cjs jsx ts mts cts tsx"),
            (Definitions.Json, "json jsonc json5 geojson"),
            (Definitions.Yaml, "yml yaml"),
            (Definitions.Toml, "toml"),
            (Definitions.Markdown, "md markdown mdx"),
            (Definitions.Markup, "html htm xhtml xml svg plist xib storyboard entitlements vue"),
            (Definitions.Css, "css scss sass less"),
            (Definitions.Shell, "sh bash zsh fish command"),
            (Definitions.Sql, "sql"),
            (Definitions.Java, "java"),
            (Definitions.Kotlin, "kt kts"),
            (Definitions.CSharp, "cs csx"),
            (Definitions.Php, "php phtml"),
            (Definitions.Dockerfile, "dockerfile containerfile"),
        ];
        var map = new Dictionary<string, Language>(StringComparer.Ordinal);
        foreach (var (language, extensions) in table)
        {
            foreach (var extension in Words(extensions))
            {
                map[extension] = language;
            }
        }

        return map;
    }

    /// <summary>The words of <paramref name="text"/>, split on any whitespace.</summary>
    private static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static HashSet<string> WordSet(string text) => new(Words(text), StringComparer.Ordinal);

    /// <summary>The language definitions (a nested class, so they exist before the tables above read them).</summary>
    internal static class Definitions
    {
        private static readonly string[] SlashComments = ["//"];
        private static readonly BlockCommentRule CBlockComment = new("/*", "*/");
        private static readonly StringRule DoubleQuoted = new("\"", "\"");
        private static readonly StringRule SingleQuoted = new("'", "'");
        private static readonly StringRule TripleDouble = new("\"\"\"", "\"\"\"") { Multiline = true };
        private static readonly StringRule TripleSingle = new("'''", "'''") { Multiline = true };
        private static readonly StringRule CharLiteral = new("'", "'") { IsCharacter = true };

        public static readonly Language Swift = new("Swift")
        {
            LineComments = SlashComments,
            BlockComments = [new BlockCommentRule("/*", "*/") { Nests = true }],
            Strings = [TripleDouble, DoubleQuoted],
            Keywords = WordSet(
                "actor any as associatedtype async await break case catch class continue convenience default defer "
                + "deinit didSet do dynamic else enum extension fallthrough false fileprivate final for func get guard "
                + "if import in indirect infix init inout internal is isolated lazy let mutating nil nonisolated "
                + "nonmutating open operator optional override package postfix precedencegroup prefix private "
                + "protocol public repeat required rethrows return self Self set some static struct subscript super "
                + "switch throw throws true try typealias unowned var weak where while willSet consuming borrowing "
                + "sending"),
            CapitalizedTypes = true,
            DirectivePrefixes = "@#",
        };

        public static readonly Language CFamily = new("C/C++/Objective-C")
        {
            LineComments = SlashComments,
            BlockComments = [CBlockComment],
            Strings = [DoubleQuoted, CharLiteral],
            Keywords = WordSet(
                "auto break case catch class const constexpr consteval constinit continue default delete do else "
                + "enum explicit export extern false final for friend goto if inline mutable namespace new noexcept "
                + "nullptr operator override private protected public register return sizeof static static_assert "
                + "static_cast dynamic_cast reinterpret_cast const_cast struct switch template this throw true try "
                + "typedef typeid typename union using virtual volatile while NULL nil Nil YES NO self super id "
                + "instancetype nonatomic atomic strong weak assign copy readonly readwrite nullable nonnull "
                + "__block __weak __strong"),
            Types = WordSet(
                "void bool char short int long float double signed unsigned size_t ssize_t int8_t int16_t int32_t "
                + "int64_t uint8_t uint16_t uint32_t uint64_t uintptr_t intptr_t wchar_t char16_t char32_t BOOL SEL "
                + "IMP Class NSInteger NSUInteger CGFloat std string vector"),
            CapitalizedTypes = true,
            DirectivePrefixes = "@#",
        };

        public static readonly Language Rust = new("Rust")
        {
            LineComments = SlashComments,
            BlockComments = [new BlockCommentRule("/*", "*/") { Nests = true }],
            // Rust strings may span lines.
            Strings = [new StringRule("\"", "\"") { Multiline = true }, CharLiteral],
            Keywords = WordSet(
                "as async await break const continue crate dyn else enum extern false fn for if impl in let loop "
                + "match mod move mut pub ref return self Self static struct super trait true type union unsafe use "
                + "where while macro_rules"),
            Types = WordSet("i8 i16 i32 i64 i128 isize u8 u16 u32 u64 u128 usize f32 f64 bool char str"),
            CapitalizedTypes = true,
            DirectivePrefixes = "#",
        };

        public static readonly Language Go = new("Go")
        {
            LineComments = SlashComments,
            BlockComments = [CBlockComment],
            Strings = [new StringRule("`", "`") { Escapes = false, Multiline = true }, DoubleQuoted, CharLiteral],
            Keywords = WordSet(
                "break case chan const continue default defer else fallthrough for func go goto if import interface "
                + "map package range return select struct switch type var true false nil iota"),
            Types = WordSet(
                "bool byte complex64 complex128 error float32 float64 int int8 int16 int32 int64 rune string uint "
                + "uint8 uint16 uint32 uint64 uintptr any comparable"),
        };

        public static readonly Language Python = new("Python")
        {
            LineComments = ["#"],
            Strings = [TripleDouble, TripleSingle, DoubleQuoted, SingleQuoted],
            Keywords = WordSet(
                "and as assert async await break class continue def del elif else except False finally for from "
                + "global if import in is lambda None nonlocal not or pass raise return True try while with yield "
                + "match case self cls"),
            Types = WordSet("int float str bytes bool list dict set tuple object complex frozenset bytearray"),
            CapitalizedTypes = true,
            DirectivePrefixes = "@",
        };

        public static readonly Language Ruby = new("Ruby")
        {
            LineComments = ["#"],
            BlockComments = [new BlockCommentRule("=begin", "=end")],
            Strings = [DoubleQuoted, SingleQuoted, new StringRule("`", "`")],
            Keywords = WordSet(
                "alias and begin break case class def defined do else elsif end ensure false for if in module next "
                + "nil not or redo rescue retry return self super then true undef unless until when while yield "
                + "require require_relative attr_reader attr_writer attr_accessor private protected public lambda proc"),
            CapitalizedTypes = true,
            IdentifierStarts = "@$",
        };

        public static readonly Language JavaScript = new("JavaScript/TypeScript")
        {
            LineComments = SlashComments,
            BlockComments = [CBlockComment],
            Strings = [new StringRule("`", "`") { Multiline = true }, DoubleQuoted, SingleQuoted],
            Keywords = WordSet(
                "abstract as async await break case catch class const continue debugger declare default delete do "
                + "else enum export extends false finally for from function get if implements import in instanceof "
                + "interface is keyof let namespace new null of package private protected public readonly return "
                + "satisfies set static super switch this throw true try type typeof undefined var void while with "
                + "yield"),
            Types = WordSet("any boolean never number object string symbol unknown bigint"),
            CapitalizedTypes = true,
            DirectivePrefixes = "@",
            IdentifierStarts = "$",
        };

        public static readonly Language Json = new("JSON")
        {
            LineComments = SlashComments,
            BlockComments = [CBlockComment],
            Strings = [DoubleQuoted],
            Keywords = WordSet("true false null"),
        };

        public static readonly Language Yaml = new("YAML")
        {
            LineComments = ["#"],
            Strings = [DoubleQuoted, new StringRule("'", "'") { Escapes = false }],
            Keywords = WordSet("true false null yes no on off True False Null Yes No On Off TRUE FALSE NULL"),
            IdentifierParts = "-.",
            ColonKeys = true,
            LineCommentsAfterSpaceOnly = true,
        };

        public static readonly Language Toml = new("TOML")
        {
            LineComments = ["#"],
            Strings =
            [
                TripleDouble, new StringRule("'''", "'''") { Escapes = false, Multiline = true },
                DoubleQuoted, new StringRule("'", "'") { Escapes = false },
            ],
            Keywords = WordSet("true false inf nan"),
            IdentifierParts = "-",
        };

        public static readonly Language Markdown = new("Markdown")
        {
            BlockComments = [new BlockCommentRule("<!--", "-->")],
            // Fenced code blocks as strings; no `'` or `"`, which prose uses as apostrophes and quotes.
            Strings =
            [
                new StringRule("```", "```") { Escapes = false, Multiline = true },
                new StringRule("`", "`") { Escapes = false },
            ],
            LinePrefixes = [("#", TokenKind.Keyword), (">", TokenKind.Comment)],
            HighlightsNumbers = false,
            HighlightsPunctuation = false,
        };

        public static readonly Language Markup = new("HTML/XML")
        {
            BlockComments = [new BlockCommentRule("<!--", "-->"), new BlockCommentRule("<![CDATA[", "]]>")],
            // Only `"`: text content uses `'` as an apostrophe.
            Strings = [new StringRule("\"", "\"") { Escapes = false }],
            TagKeywords = true,
            IdentifierParts = "-:",
            HighlightsNumbers = false,
        };

        public static readonly Language Css = new("CSS/SCSS")
        {
            LineComments = SlashComments,
            BlockComments = [CBlockComment],
            Strings = [DoubleQuoted, SingleQuoted],
            Keywords = WordSet("!important important inherit initial unset none auto from to and not only"),
            DirectivePrefixes = "@",
            IdentifierStarts = "$",
            IdentifierParts = "-",
            // `url(http://x)` is not a comment.
            LineCommentsAfterSpaceOnly = true,
        };

        public static readonly Language Shell = new("Shell")
        {
            LineComments = ["#"],
            Strings = [DoubleQuoted, new StringRule("'", "'") { Escapes = false }, new StringRule("`", "`")],
            Keywords = WordSet(
                "if then else elif fi case esac for select while until do done in function time return exit break "
                + "continue local export readonly declare typeset unset shift source alias eval exec set trap echo "
                + "printf cd test true false"),
            LineCommentsAfterSpaceOnly = true,
            IdentifierStarts = "$",
        };

        public static readonly Language Sql = new("SQL")
        {
            LineComments = ["--"],
            BlockComments = [CBlockComment],
            Strings = [SingleQuoted, DoubleQuoted, new StringRule("`", "`") { Escapes = false }],
            Keywords = WordSet(
                "select insert update delete from where join on and or not in between like ilike is null as order "
                + "by group having limit offset union intersect except all distinct into values set returning create "
                + "alter drop table index view database schema constraint primary key foreign references unique check "
                + "default cascade restrict truncate inner left right full outer cross natural exists any some case "
                + "when then else end begin commit rollback transaction with recursive over partition window asc desc "
                + "if replace true false using grant revoke"),
            Types = WordSet(
                "integer int smallint bigint serial bigserial decimal numeric real double precision float varchar "
                + "char character text varying bytea blob boolean bool date time timestamp timestamptz interval uuid "
                + "json jsonb"),
            CaseInsensitive = true,
        };

        public static readonly Language Java = new("Java")
        {
            LineComments = SlashComments,
            BlockComments = [CBlockComment],
            Strings = [TripleDouble, DoubleQuoted, CharLiteral],
            Keywords = WordSet(
                "abstract assert break case catch class const continue default do else enum extends final finally "
                + "for goto if implements import instanceof interface native new package private protected public "
                + "record return sealed permits static strictfp super switch synchronized this throw throws transient "
                + "try var void volatile while yield true false null"),
            Types = WordSet("boolean byte char short int long float double"),
            CapitalizedTypes = true,
            DirectivePrefixes = "@",
        };

        public static readonly Language Kotlin = new("Kotlin")
        {
            LineComments = SlashComments,
            BlockComments = [new BlockCommentRule("/*", "*/") { Nests = true }],
            Strings = [TripleDouble, DoubleQuoted, CharLiteral],
            Keywords = WordSet(
                "abstract actual annotation as break by catch class companion const constructor continue crossinline "
                + "data do else enum expect external false final finally for fun get if import in infix init inline "
                + "inner interface internal is lateinit noinline null object open operator out override package "
                + "private protected public reified return sealed set super suspend this throw true try typealias "
                + "val var vararg when where while"),
            CapitalizedTypes = true,
            DirectivePrefixes = "@",
        };

        public static readonly Language CSharp = new("C#")
        {
            LineComments = SlashComments,
            BlockComments = [CBlockComment],
            Strings = [TripleDouble, DoubleQuoted, CharLiteral],
            Keywords = WordSet(
                "abstract as async await base break case catch checked class const continue default delegate do "
                + "else enum event explicit extern false finally fixed for foreach get goto if implicit in init "
                + "interface internal is lock namespace new null operator out override params partial private "
                + "protected public readonly record ref return sealed set sizeof stackalloc static struct switch this "
                + "throw true try typeof unchecked unsafe using value var virtual void volatile when where while yield"),
            Types = WordSet(
                "bool byte sbyte char decimal double float int uint long ulong short ushort object string dynamic "
                + "nint nuint"),
            CapitalizedTypes = true,
            DirectivePrefixes = "#",
        };

        public static readonly Language Php = new("PHP")
        {
            LineComments = ["//", "#"],
            BlockComments = [CBlockComment],
            Strings = [DoubleQuoted, SingleQuoted],
            Keywords = WordSet(
                "abstract and array as break callable case catch class clone const continue declare default do echo "
                + "else elseif empty enddeclare endfor endforeach endif endswitch endwhile enum extends final finally "
                + "fn for foreach function global goto if implements include include_once instanceof insteadof "
                + "interface isset list match namespace new or print private protected public readonly require "
                + "require_once return static switch throw trait try unset use var while xor yield true false null "
                + "self parent"),
            Types = WordSet("int float bool string void mixed never iterable object"),
            CapitalizedTypes = true,
            IdentifierStarts = "$",
        };

        public static readonly Language Dockerfile = new("Dockerfile")
        {
            LineComments = ["#"],
            Strings = [DoubleQuoted, SingleQuoted],
            Keywords = WordSet(
                "FROM RUN CMD LABEL MAINTAINER EXPOSE ENV ADD COPY ENTRYPOINT VOLUME USER WORKDIR ARG ONBUILD "
                + "STOPSIGNAL HEALTHCHECK SHELL AS as"),
            IdentifierStarts = "$",
        };
    }
}
