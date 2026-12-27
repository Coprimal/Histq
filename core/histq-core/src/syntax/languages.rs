//! The languages as data: each one configures the same scanner with its comment and string delimiters, its keywords and
//! a guess at its types. A file of an unknown language is plain text.

use std::sync::LazyLock;

use unicode_segmentation::UnicodeSegmentation;

use super::{KELVIN, TokenKind, is_upper, matches_at};
use crate::TextRules;

/// A form of string. `close` is searched from just behind `open`. All delimiters are ASCII.
#[derive(Clone, Copy)]
pub(super) struct StringRule {
    pub open: &'static str,
    pub close: &'static str,
    /// A backslash escapes the next unit.
    pub escapes: bool,
    /// An unclosed one goes on in the next line; otherwise it ends with its line.
    pub multiline: bool,
    /// A character literal (`'a'`, `'\n'`): a string only when it closes right away, so a Rust lifetime (`'a`) stays code.
    pub is_character: bool,
}

const fn quotes(quotes: &'static str) -> StringRule {
    StringRule {
        open: quotes,
        close: quotes,
        escapes: true,
        multiline: false,
        is_character: false,
    }
}

impl StringRule {
    const fn raw(mut self) -> Self {
        self.escapes = false;
        self
    }

    const fn multiline(mut self) -> Self {
        self.multiline = true;
        self
    }
}

const DOUBLE_QUOTED: StringRule = quotes("\"");
const SINGLE_QUOTED: StringRule = quotes("'");
const BACKTICK: StringRule = quotes("`");
const TRIPLE_DOUBLE: StringRule = quotes("\"\"\"").multiline();
const TRIPLE_SINGLE: StringRule = quotes("'''").multiline();
const CHARACTER: StringRule = StringRule {
    is_character: true,
    ..SINGLE_QUOTED
};

pub(super) struct CommentRule {
    pub open: &'static str,
    pub close: &'static str,
    /// Swift, Rust and Kotlin nest block comments.
    pub nests: bool,
}

const fn comment(open: &'static str, close: &'static str) -> CommentRule {
    CommentRule {
        open,
        close,
        nests: false,
    }
}

const CODE_COMMENT: CommentRule = comment("/*", "*/");
const NESTED_COMMENT: CommentRule = CommentRule {
    nests: true,
    ..CODE_COMMENT
};

/// The configuration of the scanner for one language.
pub struct Language {
    /// Also its id in the messages of the C interface.
    pub name: &'static str,
    pub(super) line_comments: &'static [&'static str],
    pub(super) block_comments: Vec<CommentRule>,
    /// The longest delimiters first (`"""` before `"`), a character literal last.
    pub(super) strings: Vec<StringRule>,
    /// An identifier that starts with an ASCII capital letter is a type.
    pub(super) capitalized_types: bool,
    /// Keywords match in any case, and are lowercase in the list.
    case_insensitive: bool,
    /// Units that start an attribute or directive (`@objc`, `#include`): the whole word is a keyword.
    directive_prefixes: &'static str,
    /// Units that may start an identifier besides letters and `_` (`$var`).
    identifier_starts: &'static str,
    /// Units allowed inside an identifier besides letters, digits and `_` (`font-size`).
    identifier_parts: &'static str,
    /// An identifier right before `: `, or before a `:` at the line's end, is a key, shown as a keyword.
    pub(super) colon_keys: bool,
    /// An identifier right behind `<` or `</` is a tag, shown as a keyword.
    pub(super) tag_keywords: bool,
    /// A line comment starts only at the line's start or behind a space, so `$#` and `http://host/#x` stay code.
    pub(super) line_comments_after_space_only: bool,
    /// A line that starts with one of them is one token (a Markdown heading).
    line_prefixes: &'static [(&'static str, TokenKind)],
    pub(super) highlights_numbers: bool,
    pub(super) highlights_punctuation: bool,
    /// Lowercase, separated by spaces, as the file names.
    extensions: &'static str,
    file_names: &'static str,
    /// The `OPENS`, `DIRECTIVE`, `STARTS` and `CONTINUES` of each ASCII unit.
    roles: [u8; 128],
    /// The keywords and the types that are not capitalized (`int`, `u32`), by `slot`.
    words: Vec<Vec<(&'static str, TokenKind)>>,
}

const PLAIN: Language = Language {
    name: "",
    line_comments: &[],
    block_comments: Vec::new(),
    strings: Vec::new(),
    capitalized_types: false,
    case_insensitive: false,
    directive_prefixes: "",
    identifier_starts: "",
    identifier_parts: "",
    colon_keys: false,
    tag_keywords: false,
    line_comments_after_space_only: false,
    line_prefixes: &[],
    highlights_numbers: true,
    highlights_punctuation: true,
    extensions: "",
    file_names: "",
    roles: [0; 128],
    words: Vec::new(),
};

/// A comment or string may begin with this unit.
const OPENS: u8 = 1;
const DIRECTIVE: u8 = 2;
const STARTS: u8 = 4;
const CONTINUES: u8 = 8;

/// The places of `separator`. To Swift, one with a mark behind it is another character.
fn separators(
    text: &str,
    separator: char,
    rules: TextRules,
) -> impl DoubleEndedIterator<Item = usize> {
    let is_alone = move |at: &usize| {
        let mut characters = text.grapheme_indices(true);
        rules == TextRules::Ordinal
            || characters.any(|(start, character)| start == *at && character.len() == 1)
    };
    let places = text.match_indices(separator).map(|(at, _)| at);
    places.filter(is_alone)
}

const SLOTS: usize = 256;

/// Where to find a word: a lookup compares it with one or two others instead of a hundred.
fn slot(first: u16, last: u16, length: usize) -> usize {
    (usize::from(first) + usize::from(last) * 7 + length * 13) % SLOTS
}

impl Language {
    /// A word in both lists is a keyword.
    fn with_words(mut self, keywords: &'static str, types: &'static str) -> Self {
        self.words = vec![Vec::new(); SLOTS];
        for (list, kind) in [(keywords, TokenKind::Keyword), (types, TokenKind::Type)] {
            for word in list.split_ascii_whitespace() {
                let bytes = word.as_bytes();
                let slot = slot(bytes[0].into(), bytes[bytes.len() - 1].into(), bytes.len());
                self.words[slot].push((word, kind));
            }
        }
        let comments = self.block_comments.iter().map(|rule| rule.open);
        let strings = self.strings.iter().map(|rule| rule.open);
        let opens = self
            .line_comments
            .iter()
            .copied()
            .chain(comments)
            .chain(strings);
        for open in opens {
            self.roles[usize::from(open.as_bytes()[0])] |= OPENS;
        }
        for (units, role) in [
            (self.directive_prefixes, DIRECTIVE),
            (self.identifier_starts, STARTS),
            (self.identifier_parts, CONTINUES),
        ] {
            for unit in units.bytes() {
                self.roles[usize::from(unit)] |= role;
            }
        }
        self
    }

    /// Every language, in display order.
    pub fn all() -> &'static [Self] {
        &LANGUAGES
    }

    pub fn named(name: &str) -> Option<&'static Self> {
        Self::all().iter().find(|language| language.name == name)
    }

    /// The language of a file, by the last component of its path.
    pub fn for_path(path: &str, rules: TextRules) -> Option<&'static Self> {
        let start = separators(path, '/', rules).next_back();
        let name = start.map_or(path, |at| &path[at + 1..]);
        let find = |list: fn(&Self) -> &str, name: &str| {
            let mut languages = Self::all().iter();
            // An empty list splits into one empty name.
            languages.find(|language| {
                !name.is_empty() && list(language).split(' ').any(|known| known == name)
            })
        };
        if let Some(language) = find(|language| language.file_names, name) {
            return Some(language);
        }
        let is_dockerfile = ["Dockerfile", "Containerfile"].iter().any(|prefix| {
            name.starts_with(prefix) && separators(name, '.', rules).next() == Some(prefix.len())
        });
        if is_dockerfile {
            return Self::named("Dockerfile");
        }
        let dot = separators(name, '.', rules).next_back();
        let dot = dot.filter(|&dot| dot > 0)?;
        let extension = name[dot + 1..].chars().flat_map(char::to_lowercase);
        find(
            |language| language.extensions,
            &extension.collect::<String>(),
        )
    }

    fn has_role(&self, unit: u16, role: u8) -> bool {
        self.roles
            .get(usize::from(unit))
            .is_some_and(|roles| roles & role != 0)
    }

    pub(super) fn may_open(&self, unit: u16) -> bool {
        self.has_role(unit, OPENS)
    }

    pub(super) fn is_directive(&self, unit: u16) -> bool {
        self.has_role(unit, DIRECTIVE)
    }

    pub(super) fn starts_identifier(&self, unit: u16) -> bool {
        self.has_role(unit, STARTS)
    }

    pub(super) fn continues_identifier(&self, unit: u16) -> bool {
        self.has_role(unit, CONTINUES)
    }

    pub(super) fn line_prefix_kind(&self, line: &[u16]) -> Option<TokenKind> {
        let mut prefixes = self.line_prefixes.iter();
        let (_, kind) = prefixes.find(|(prefix, _)| matches_at(line, 0, prefix))?;
        Some(*kind)
    }

    /// The kind of a word of the lists.
    pub(super) fn word_kind(&self, word: &[u16], rules: TextRules) -> Option<TokenKind> {
        let unit = |unit: u16| match unit {
            KELVIN if rules == TextRules::Canonical => b'K'.into(),
            _ if self.case_insensitive && is_upper(unit) => unit + 0x20,
            _ => unit,
        };
        let slot = slot(unit(*word.first()?), unit(*word.last()?), word.len());
        let is_word = |known: &str| {
            let units = word.iter().map(|&one| unit(one));
            known.len() == word.len() && known.bytes().map(u16::from).eq(units)
        };
        let mut known = self.words[slot].iter();
        known
            .find(|(known, _)| is_word(known))
            .map(|(_, kind)| *kind)
    }
}

static LANGUAGES: LazyLock<Vec<Language>> = LazyLock::new(|| {
    vec![
        Language {
            name: "Swift",
            line_comments: &["//"],
            block_comments: vec![NESTED_COMMENT],
            strings: vec![TRIPLE_DOUBLE, DOUBLE_QUOTED],
            capitalized_types: true,
            directive_prefixes: "@#",
            extensions: "swift",
            ..PLAIN
        }
        .with_words(
            "actor any as associatedtype async await break case catch class continue convenience default \
             defer deinit didSet do dynamic else enum extension fallthrough false fileprivate final for func \
             get guard if import in indirect infix init inout internal is isolated lazy let mutating nil \
             nonisolated nonmutating open operator optional override package postfix precedencegroup prefix \
             private protocol public repeat required rethrows return self Self set some static struct \
             subscript super switch throw throws true try typealias unowned var weak where while willSet \
             consuming borrowing sending",
            "",
        ),
        Language {
            name: "C/C++/Objective-C",
            line_comments: &["//"],
            block_comments: vec![CODE_COMMENT],
            strings: vec![DOUBLE_QUOTED, CHARACTER],
            capitalized_types: true,
            directive_prefixes: "@#",
            extensions: "c h cc cpp cxx hh hpp hxx m mm inl",
            ..PLAIN
        }
        .with_words(
            "auto break case catch class const constexpr consteval constinit continue default delete do else \
             enum explicit export extern false final for friend goto if inline mutable namespace new noexcept \
             nullptr operator override private protected public register return sizeof static static_assert \
             static_cast dynamic_cast reinterpret_cast const_cast struct switch template this throw true try \
             typedef typeid typename union using virtual volatile while NULL nil Nil YES NO self super id \
             instancetype nonatomic atomic strong weak assign copy readonly readwrite nullable nonnull \
             __block __weak __strong",
            "void bool char short int long float double signed unsigned size_t ssize_t int8_t int16_t int32_t \
             int64_t uint8_t uint16_t uint32_t uint64_t uintptr_t intptr_t wchar_t char16_t char32_t BOOL SEL \
             IMP Class NSInteger NSUInteger CGFloat std string vector",
        ),
        Language {
            name: "Rust",
            line_comments: &["//"],
            block_comments: vec![NESTED_COMMENT],
            strings: vec![DOUBLE_QUOTED.multiline(), CHARACTER],
            capitalized_types: true,
            directive_prefixes: "#",
            extensions: "rs",
            ..PLAIN
        }
        .with_words(
            "as async await break const continue crate dyn else enum extern false fn for if impl in let loop \
             match mod move mut pub ref return self Self static struct super trait true type union unsafe use \
             where while macro_rules",
            "i8 i16 i32 i64 i128 isize u8 u16 u32 u64 u128 usize f32 f64 bool char str",
        ),
        Language {
            name: "Go",
            line_comments: &["//"],
            block_comments: vec![CODE_COMMENT],
            strings: vec![BACKTICK.raw().multiline(), DOUBLE_QUOTED, CHARACTER],
            extensions: "go",
            ..PLAIN
        }
        .with_words(
            "break case chan const continue default defer else fallthrough for func go goto if import \
             interface map package range return select struct switch type var true false nil iota",
            "bool byte complex64 complex128 error float32 float64 int int8 int16 int32 int64 rune string uint \
             uint8 uint16 uint32 uint64 uintptr any comparable",
        ),
        Language {
            name: "Python",
            line_comments: &["#"],
            strings: vec![TRIPLE_DOUBLE, TRIPLE_SINGLE, DOUBLE_QUOTED, SINGLE_QUOTED],
            capitalized_types: true,
            directive_prefixes: "@",
            extensions: "py pyw pyi",
            ..PLAIN
        }
        .with_words(
            "and as assert async await break class continue def del elif else except False finally for from \
             global if import in is lambda None nonlocal not or pass raise return True try while with yield \
             match case self cls",
            "int float str bytes bool list dict set tuple object complex frozenset bytearray",
        ),
        Language {
            name: "Ruby",
            line_comments: &["#"],
            block_comments: vec![comment("=begin", "=end")],
            strings: vec![DOUBLE_QUOTED, SINGLE_QUOTED, BACKTICK],
            capitalized_types: true,
            identifier_starts: "@$",
            extensions: "rb rake gemspec podspec",
            file_names: "Gemfile Rakefile Podfile Fastfile Brewfile",
            ..PLAIN
        }
        .with_words(
            "alias and begin break case class def defined do else elsif end ensure false for if in module \
             next nil not or redo rescue retry return self super then true undef unless until when while \
             yield require require_relative attr_reader attr_writer attr_accessor private protected public \
             lambda proc",
            "",
        ),
        Language {
            name: "JavaScript/TypeScript",
            line_comments: &["//"],
            block_comments: vec![CODE_COMMENT],
            strings: vec![BACKTICK.multiline(), DOUBLE_QUOTED, SINGLE_QUOTED],
            capitalized_types: true,
            directive_prefixes: "@",
            identifier_starts: "$",
            extensions: "js mjs cjs jsx ts mts cts tsx",
            ..PLAIN
        }
        .with_words(
            "abstract as async await break case catch class const continue debugger declare default delete do \
             else enum export extends false finally for from function get if implements import in instanceof \
             interface is keyof let namespace new null of package private protected public readonly return \
             satisfies set static super switch this throw true try type typeof undefined var void while with \
             yield",
            "any boolean never number object string symbol unknown bigint",
        ),
        Language {
            name: "JSON",
            line_comments: &["//"],
            block_comments: vec![CODE_COMMENT],
            strings: vec![DOUBLE_QUOTED],
            extensions: "json jsonc json5 geojson",
            file_names: "Package.resolved",
            ..PLAIN
        }
        .with_words(
            "true false null",
            "",
        ),
        Language {
            name: "YAML",
            line_comments: &["#"],
            strings: vec![DOUBLE_QUOTED, SINGLE_QUOTED.raw()],
            identifier_parts: "-.",
            colon_keys: true,
            line_comments_after_space_only: true,
            extensions: "yml yaml",
            ..PLAIN
        }
        .with_words(
            "true false null yes no on off True False Null Yes No On Off TRUE FALSE NULL",
            "",
        ),
        Language {
            name: "TOML",
            line_comments: &["#"],
            strings: vec![TRIPLE_DOUBLE, TRIPLE_SINGLE.raw(), DOUBLE_QUOTED, SINGLE_QUOTED.raw()],
            identifier_parts: "-",
            extensions: "toml",
            file_names: "Cargo.lock",
            ..PLAIN
        }
        .with_words(
            "true false inf nan",
            "",
        ),
        Language {
            name: "Markdown",
            block_comments: vec![comment("<!--", "-->")],
            // Fenced code blocks. No `'` or `"`, which prose uses as apostrophes and quotes.
            strings: vec![quotes("```").raw().multiline(), BACKTICK.raw()],
            line_prefixes: &[("#", TokenKind::Keyword), (">", TokenKind::Comment)],
            highlights_numbers: false,
            highlights_punctuation: false,
            extensions: "md markdown mdx",
            ..PLAIN
        }
        .with_words(
            "",
            "",
        ),
        Language {
            name: "HTML/XML",
            block_comments: vec![comment("<!--", "-->"), comment("<![CDATA[", "]]>")],
            // Only `"`: text content uses `'` as an apostrophe.
            strings: vec![DOUBLE_QUOTED.raw()],
            identifier_parts: "-:",
            tag_keywords: true,
            highlights_numbers: false,
            extensions: "html htm xhtml xml svg plist xib storyboard entitlements vue",
            ..PLAIN
        }
        .with_words(
            "",
            "",
        ),
        Language {
            name: "CSS/SCSS",
            line_comments: &["//"],
            block_comments: vec![CODE_COMMENT],
            strings: vec![DOUBLE_QUOTED, SINGLE_QUOTED],
            directive_prefixes: "@",
            identifier_starts: "$",
            identifier_parts: "-",
            // `url(http://x)` is no comment.
            line_comments_after_space_only: true,
            extensions: "css scss sass less",
            ..PLAIN
        }
        .with_words(
            "!important important inherit initial unset none auto from to and not only",
            "",
        ),
        Language {
            name: "Shell",
            line_comments: &["#"],
            strings: vec![DOUBLE_QUOTED, SINGLE_QUOTED.raw(), BACKTICK],
            identifier_starts: "$",
            line_comments_after_space_only: true,
            extensions: "sh bash zsh fish command",
            file_names: ".bashrc .bash_profile .zshrc .zprofile .profile",
            ..PLAIN
        }
        .with_words(
            "if then else elif fi case esac for select while until do done in function time return exit break \
             continue local export readonly declare typeset unset shift source alias eval exec set trap echo \
             printf cd test true false",
            "",
        ),
        Language {
            name: "SQL",
            line_comments: &["--"],
            block_comments: vec![CODE_COMMENT],
            strings: vec![SINGLE_QUOTED, DOUBLE_QUOTED, BACKTICK.raw()],
            case_insensitive: true,
            extensions: "sql",
            ..PLAIN
        }
        .with_words(
            "select insert update delete from where join on and or not in between like ilike is null as order \
             by group having limit offset union intersect except all distinct into values set returning \
             create alter drop table index view database schema constraint primary key foreign references \
             unique check default cascade restrict truncate inner left right full outer cross natural exists \
             any some case when then else end begin commit rollback transaction with recursive over partition \
             window asc desc if replace true false using grant revoke",
            "integer int smallint bigint serial bigserial decimal numeric real double precision float varchar \
             char character text varying bytea blob boolean bool date time timestamp timestamptz interval \
             uuid json jsonb",
        ),
        Language {
            name: "Java",
            line_comments: &["//"],
            block_comments: vec![CODE_COMMENT],
            strings: vec![TRIPLE_DOUBLE, DOUBLE_QUOTED, CHARACTER],
            capitalized_types: true,
            directive_prefixes: "@",
            extensions: "java",
            ..PLAIN
        }
        .with_words(
            "abstract assert break case catch class const continue default do else enum extends final finally \
             for goto if implements import instanceof interface native new package private protected public \
             record return sealed permits static strictfp super switch synchronized this throw throws \
             transient try var void volatile while yield true false null",
            "boolean byte char short int long float double",
        ),
        Language {
            name: "Kotlin",
            line_comments: &["//"],
            block_comments: vec![NESTED_COMMENT],
            strings: vec![TRIPLE_DOUBLE, DOUBLE_QUOTED, CHARACTER],
            capitalized_types: true,
            directive_prefixes: "@",
            extensions: "kt kts",
            ..PLAIN
        }
        .with_words(
            "abstract actual annotation as break by catch class companion const constructor continue \
             crossinline data do else enum expect external false final finally for fun get if import in infix \
             init inline inner interface internal is lateinit noinline null object open operator out override \
             package private protected public reified return sealed set super suspend this throw true try \
             typealias val var vararg when where while",
            "",
        ),
        Language {
            name: "C#",
            line_comments: &["//"],
            block_comments: vec![CODE_COMMENT],
            strings: vec![TRIPLE_DOUBLE, DOUBLE_QUOTED, CHARACTER],
            capitalized_types: true,
            directive_prefixes: "#",
            extensions: "cs csx",
            ..PLAIN
        }
        .with_words(
            "abstract as async await base break case catch checked class const continue default delegate do \
             else enum event explicit extern false finally fixed for foreach get goto if implicit in init \
             interface internal is lock namespace new null operator out override params partial private \
             protected public readonly record ref return sealed set sizeof stackalloc static struct switch \
             this throw true try typeof unchecked unsafe using value var virtual void volatile when where \
             while yield",
            "bool byte sbyte char decimal double float int uint long ulong short ushort object string dynamic \
             nint nuint",
        ),
        Language {
            name: "PHP",
            line_comments: &["//", "#"],
            block_comments: vec![CODE_COMMENT],
            strings: vec![DOUBLE_QUOTED, SINGLE_QUOTED],
            capitalized_types: true,
            identifier_starts: "$",
            extensions: "php phtml",
            ..PLAIN
        }
        .with_words(
            "abstract and array as break callable case catch class clone const continue declare default do \
             echo else elseif empty enddeclare endfor endforeach endif endswitch endwhile enum extends final \
             finally fn for foreach function global goto if implements include include_once instanceof \
             insteadof interface isset list match namespace new or print private protected public readonly \
             require require_once return static switch throw trait try unset use var while xor yield true \
             false null self parent",
            "int float bool string void mixed never iterable object",
        ),
        Language {
            name: "Dockerfile",
            line_comments: &["#"],
            strings: vec![DOUBLE_QUOTED, SINGLE_QUOTED],
            identifier_starts: "$",
            extensions: "dockerfile containerfile",
            file_names: "Dockerfile Containerfile",
            ..PLAIN
        }
        .with_words(
            "FROM RUN CMD LABEL MAINTAINER EXPOSE ENV ADD COPY ENTRYPOINT VOLUME USER WORKDIR ARG ONBUILD \
             STOPSIGNAL HEALTHCHECK SHELL AS as",
            "",
        ),
    ]
});
