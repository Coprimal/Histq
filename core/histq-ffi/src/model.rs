//! The calls on the apps' own rules: the tab arrangement, the keyboard shortcuts, the tab icons, the co-authors and
//! coding agents. The header has their messages.

use std::collections::BTreeMap;

use histq_core::authors::{self, Limits};
use histq_core::git_env::nullable;
use histq_core::icons::{self, Problem};
use histq_core::shortcuts::{COMMANDS, Command, Group, KeyCombo, Scope, Table};
use histq_core::tabs::{self, Tab, Unit};
use serde::{Deserialize, Serialize};

use crate::text::{Reader, Rules, Text, bad_bytes};
use crate::{Error, Message};

pub(crate) fn bytes_only(bytes: Vec<u8>) -> Message {
    Message {
        json: Vec::new(),
        bytes,
    }
}

fn numbers(numbers: impl IntoIterator<Item = u32>) -> Message {
    let bytes = numbers.into_iter().flat_map(u32::to_le_bytes);
    bytes_only(bytes.collect())
}

// MARK: - Tabs

/// Instead of the number of a repo or a group.
const NONE: u32 = u32::MAX;
const PINNED: u32 = 1;
const ARCHIVED: u32 = 2;

fn optional(number: u32) -> Option<u32> {
    (number != NONE).then_some(number)
}

/// The tabs up to the end of the message.
fn read_tabs(bytes: &Reader) -> Result<Vec<Tab>, Error> {
    let (numbers, odd) = bytes.0.as_chunks::<4>();
    let (tabs, rest) = numbers.as_chunks::<4>();
    if !odd.is_empty() || !rest.is_empty() {
        return Err(bad_bytes());
    }
    let tabs = tabs.iter().zip(0..).map(|(tab, place)| {
        let [id, repo, group, flags] = tab.map(u32::from_le_bytes);
        let tab = Tab {
            place,
            id,
            repo: optional(repo),
            group: optional(group),
            is_pinned: flags & PINNED != 0,
            is_archived: flags & ARCHIVED != 0,
        };
        (flags <= PINNED | ARCHIVED).then_some(tab)
    });
    tabs.collect::<Option<_>>().ok_or_else(bad_bytes)
}

fn order(tabs: &[Tab]) -> Message {
    numbers(tabs.iter().flat_map(|tab| {
        [
            tab.place,
            tab.group.unwrap_or(NONE),
            u32::from(tab.is_pinned),
        ]
    }))
}

/// The unit and the group a drag moves it to.
fn read_drag(bytes: &mut Reader) -> Result<(Unit, Option<u32>), Error> {
    let (kind, number) = (bytes.number()?, bytes.number()?);
    let unit = match kind {
        0 => Unit::Tab(number),
        1 => Unit::Box(number),
        2 => Unit::Group(number),
        _ => return Err(bad_bytes()),
    };
    Ok((unit, optional(bytes.number()?)))
}

pub(crate) fn normalized(bytes: &[u8]) -> Result<Message, Error> {
    let tabs = read_tabs(&Reader(bytes))?;
    Ok(order(&tabs::normalized(&tabs)))
}

pub(crate) fn segments(bytes: &[u8]) -> Result<Message, Error> {
    let tabs = read_tabs(&Reader(bytes))?;
    let segments = tabs::segments(&tabs).into_iter();
    Ok(numbers(segments.flat_map(|segment| {
        [segment.group.unwrap_or(NONE), segment.tabs]
    })))
}

pub(crate) fn destinations(bytes: &[u8]) -> Result<Message, Error> {
    let mut bytes = Reader(bytes);
    let (unit, group) = read_drag(&mut bytes)?;
    let tabs = read_tabs(&bytes)?;
    Ok(numbers(tabs::destinations(unit, group, &tabs)))
}

pub(crate) fn moved(bytes: &[u8]) -> Result<Message, Error> {
    let mut bytes = Reader(bytes);
    let (unit, group) = read_drag(&mut bytes)?;
    let index = i64::from_le_bytes(bytes.groups(1)?[0]);
    let tabs = read_tabs(&bytes)?;
    Ok(order(&tabs::moved(unit, index, group, &tabs)))
}

pub(crate) fn archive(bytes: &[u8]) -> Result<Message, Error> {
    let tabs = read_tabs(&Reader(bytes))?;
    let ids = tabs::archive_ids(&tabs);
    let archive = tabs.iter().filter(|tab| ids.contains(&tab.id));
    Ok(numbers(archive.map(|tab| tab.place)))
}

// MARK: - Shortcuts

#[derive(Clone, Copy, Deserialize)]
enum TableName {
    #[serde(rename = "macos")]
    MacOs,
    #[serde(rename = "windows")]
    Windows,
    #[serde(rename = "linux")]
    Linux,
}

impl From<TableName> for Table {
    fn from(table: TableName) -> Self {
        match table {
            TableName::MacOs => Self::MacOs,
            TableName::Windows => Self::Windows,
            TableName::Linux => Self::Linux,
        }
    }
}

/// A combo with everything a host asks of it, so that it asks once.
#[derive(Serialize)]
struct Combo {
    modifiers: u8,
    stored: String,
    display: String,
    key: String,
}

impl Combo {
    fn new(combo: KeyCombo, table: Table) -> Self {
        Self {
            modifiers: combo.modifiers,
            stored: combo.stored(),
            display: combo.display(table),
            key: combo.key,
        }
    }

    fn list(combos: Vec<KeyCombo>, table: Table) -> Vec<Self> {
        let combos = combos.into_iter();
        combos.map(|combo| Self::new(combo, table)).collect()
    }
}

#[derive(Serialize)]
struct FoundCombo {
    combo: Option<Combo>,
}

impl FoundCombo {
    fn message(combo: Option<KeyCombo>, table: Table) -> Message {
        let combo = combo.map(|combo| Combo::new(combo, table));
        Message::new(&Self { combo }, Vec::new())
    }
}

/// A combo of a request, which came from the core before.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct GivenCombo<'a> {
    modifiers: u8,
    #[serde(borrow)]
    key: Text<'a>,
}

impl GivenCombo<'_> {
    fn combo(&self, table: Table) -> Result<Option<KeyCombo>, Error> {
        if self.modifiers & !table.modifiers() != 0 {
            return Err(Error::invalid_field("modifiers"));
        }
        Ok(KeyCombo::new(&self.key, self.modifiers, table))
    }

    fn read(&self, table: Table) -> Result<KeyCombo, Error> {
        let combo = self.combo(table)?;
        combo.ok_or_else(|| Error::invalid_field("key"))
    }
}

fn command(id: &str) -> Result<&'static Command, Error> {
    Command::with_id(id).ok_or_else(|| Error::invalid_field("command"))
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Catalog {
    table: TableName,
}

#[derive(Serialize)]
struct FoundCatalog {
    groups: Vec<CatalogGroup>,
    commands: Vec<CatalogCommand>,
    reserved: Vec<Combo>,
}

#[derive(Serialize)]
struct CatalogGroup {
    id: &'static str,
    title: &'static str,
}

#[derive(Serialize)]
struct CatalogCommand {
    id: &'static str,
    title: &'static str,
    group: &'static str,
    scope: &'static str,
    defaults: Vec<Combo>,
}

fn group_id(group: Group) -> &'static str {
    match group {
        Group::App => "app",
        Group::File => "file",
        Group::Edit => "edit",
        Group::View => "view",
        Group::Tabs => "tabs",
        Group::Repository => "repository",
        Group::Graph => "graph",
        Group::Commit => "commit",
        Group::Help => "help",
        Group::Context => "context",
    }
}

impl Catalog {
    pub fn run(&self) -> Message {
        let table = self.table.into();
        let groups = Group::ALL.map(|group| CatalogGroup {
            id: group_id(group),
            title: group.title(),
        });
        let commands = COMMANDS.iter().map(|command| CatalogCommand {
            id: command.id,
            title: command.title(table),
            group: group_id(command.group),
            scope: match command.scope() {
                Scope::Global => "global",
                Scope::Table => "table",
                Scope::Context => "context",
            },
            defaults: Combo::list(command.defaults(table), table),
        });
        let catalog = FoundCatalog {
            groups: groups.into(),
            commands: commands.collect(),
            reserved: Combo::list(table.reserved(), table),
        };
        Message::new(&catalog, Vec::new())
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ParseCombo<'a> {
    table: TableName,
    #[serde(borrow)]
    stored: Text<'a>,
}

impl ParseCombo<'_> {
    pub fn run(&self) -> Message {
        let table = self.table.into();
        FoundCombo::message(KeyCombo::parse(&self.stored, table), table)
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct MakeCombo<'a> {
    table: TableName,
    #[serde(borrow)]
    combo: GivenCombo<'a>,
}

impl MakeCombo<'_> {
    pub fn run(&self) -> Result<Message, Error> {
        let table = self.table.into();
        Ok(FoundCombo::message(self.combo.combo(table)?, table))
    }
}

/// An override as the preferences keep it, and the keys it stands for.
#[derive(Serialize)]
struct Override {
    stored: Vec<String>,
    combos: Vec<Combo>,
}

impl Override {
    fn new(stored: Vec<String>, table: Table) -> Self {
        let combos = Combo::list(table.combos(&stored), table);
        Self { stored, combos }
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Load<'a> {
    table: TableName,
    /// C#'s preferences can hold a null anywhere.
    #[serde(borrow)]
    overrides: BTreeMap<Text<'a>, Option<Vec<Option<Text<'a>>>>>,
}

#[derive(Serialize)]
struct Loaded {
    overrides: BTreeMap<&'static str, Override>,
}

impl Load<'_> {
    pub fn run(&self) -> Message {
        let table = self.table.into();
        let overrides = self.overrides.iter().filter_map(|(id, stored)| {
            let command = Command::with_id(id)?;
            // An empty one is malformed, too.
            let stored = stored.as_ref()?.iter().map(|one| one.as_deref());
            let stored: Vec<_> = stored.map(Option::unwrap_or_default).collect();
            let kept = command.load(&stored, table)?;
            Some((command.id, Override::new(kept, table)))
        });
        let overrides = overrides.collect();
        Message::new(&Loaded { overrides }, Vec::new())
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Set<'a> {
    table: TableName,
    #[serde(borrow)]
    command: Text<'a>,
    #[serde(borrow)]
    combos: Vec<GivenCombo<'a>>,
}

#[derive(Serialize)]
struct NewOverride {
    #[serde(rename = "override")]
    kept: Option<Override>,
}

impl Set<'_> {
    pub fn run(&self) -> Result<Message, Error> {
        let table = self.table.into();
        let combos = self.combos.iter().map(|combo| combo.read(table));
        let kept = command(&self.command)?.set(combos.collect::<Result<_, _>>()?, table);
        let kept = kept.map(|stored| Override::new(stored, table));
        Ok(Message::new(&NewOverride { kept }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Refusal<'a> {
    table: TableName,
    #[serde(borrow)]
    command: Text<'a>,
    #[serde(borrow)]
    combo: GivenCombo<'a>,
}

#[derive(Serialize)]
struct FoundRefusal {
    refusal: Option<String>,
}

impl Refusal<'_> {
    pub fn run(&self) -> Result<Message, Error> {
        let table = self.table.into();
        let refusal = command(&self.command)?.refusal(&self.combo.read(table)?, table);
        Ok(Message::new(&FoundRefusal { refusal }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Conflict<'a> {
    table: TableName,
    #[serde(borrow)]
    command: Text<'a>,
    #[serde(borrow)]
    combo: GivenCombo<'a>,
    #[serde(borrow)]
    overrides: BTreeMap<Text<'a>, Vec<Text<'a>>>,
}

#[derive(Serialize)]
struct FoundConflict {
    command: Option<&'static str>,
}

impl Conflict<'_> {
    pub fn run(&self) -> Result<Message, Error> {
        let table = self.table.into();
        let overrides = self.overrides.iter().map(|(id, stored)| {
            let stored = stored.iter().map(AsRef::as_ref);
            (id.as_ref(), stored.collect())
        });
        let combo = self.combo.read(table)?;
        let other = command(&self.command)?.conflict(&combo, &overrides.collect(), table);
        let command = other.map(|command| command.id);
        Ok(Message::new(&FoundConflict { command }, Vec::new()))
    }
}

// MARK: - Icons

#[derive(Serialize)]
struct IconRules {
    max_bytes: u64,
    min_side: u32,
    max_side: u32,
    prefix: &'static str,
    bitmap_extensions: [&'static str; 3],
    svg_extension: &'static str,
}

pub(crate) fn icon_rules() -> Message {
    let rules = IconRules {
        max_bytes: icons::MAX_BYTES,
        min_side: icons::MIN_SIDE,
        max_side: icons::MAX_SIDE,
        prefix: icons::PREFIX,
        bitmap_extensions: icons::BITMAP_EXTENSIONS,
        svg_extension: icons::SVG_EXTENSION,
    };
    Message::new(&rules, Vec::new())
}

/// A tab asks this in every draw, so its text goes without JSON. A reference that is no UTF-8 is just no valid one.
pub(crate) fn icon_file_name(bytes: &[u8]) -> Message {
    let name = str::from_utf8(bytes).ok().and_then(icons::file_name);
    bytes_only(name.unwrap_or_default().into())
}

/// In the answer to `icons.sniff`, and what `icons.message` gets.
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "snake_case", deny_unknown_fields)]
pub(crate) enum IconProblem {
    TooLarge { bytes: u64 },
    UnsupportedType,
    SizeOutOfRange { width: u64, height: u64 },
    Unreadable,
}

impl From<Problem> for IconProblem {
    fn from(problem: Problem) -> Self {
        match problem {
            Problem::TooLarge { bytes } => Self::TooLarge { bytes },
            Problem::UnsupportedType => Self::UnsupportedType,
            Problem::SizeOutOfRange { width, height } => Self::SizeOutOfRange { width, height },
            Problem::Unreadable => Self::Unreadable,
        }
    }
}

#[derive(Serialize)]
struct ProblemText {
    message: String,
}

impl IconProblem {
    pub fn message(self) -> Message {
        let problem = match self {
            Self::TooLarge { bytes } => Problem::TooLarge { bytes },
            Self::UnsupportedType => Problem::UnsupportedType,
            Self::SizeOutOfRange { width, height } => Problem::SizeOutOfRange { width, height },
            Self::Unreadable => Problem::Unreadable,
        };
        let message = problem.message();
        Message::new(&ProblemText { message }, Vec::new())
    }
}

#[derive(Serialize)]
struct Sniffed {
    bitmap: Option<Bitmap>,
    problem: Option<IconProblem>,
}

#[derive(Serialize)]
struct Bitmap {
    extension: &'static str,
    width: u32,
    height: u32,
}

pub(crate) fn sniff_icon(bytes: &[u8]) -> Message {
    let (bitmap, problem) = match icons::sniff(bytes) {
        Ok(bitmap) => (Some(bitmap), bitmap.size_problem()),
        Err(problem) => (None, Some(problem)),
    };
    let bitmap = bitmap.map(|bitmap| Bitmap {
        extension: bitmap.extension,
        width: bitmap.width,
        height: bitmap.height,
    });
    let problem = problem.map(IconProblem::from);
    Message::new(&Sniffed { bitmap, problem }, Vec::new())
}

// MARK: - Authors

#[derive(Serialize)]
struct Agents {
    addresses: BTreeMap<&'static str, &'static str>,
    github_suffix: &'static str,
    github_logins: BTreeMap<&'static str, &'static str>,
}

pub(crate) fn agents() -> Message {
    let agents = Agents {
        addresses: authors::AGENT_ADDRESSES.into(),
        github_suffix: authors::GITHUB_SUFFIX,
        github_logins: authors::AGENT_LOGINS.into(),
    };
    Message::new(&agents, Vec::new())
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CoAuthors<'a> {
    #[serde(borrow)]
    author_email: Text<'a>,
    rules: Rules,
    #[serde(deserialize_with = "nullable")]
    max_lines: Option<usize>,
    #[serde(deserialize_with = "nullable")]
    max_line_length: Option<usize>,
}

#[derive(Serialize)]
struct FoundCoAuthors<'a> {
    co_authors: Vec<CoAuthor<'a>>,
}

#[derive(Serialize)]
struct CoAuthor<'a> {
    name: &'a str,
    email: &'a str,
}

impl CoAuthors<'_> {
    pub fn run(&self, body: &[u8]) -> Result<Message, Error> {
        let body = str::from_utf8(body).map_err(|_| bad_bytes())?;
        let limits = Limits {
            lines: self.max_lines,
            line_length: self.max_line_length,
        };
        let found = authors::co_authors(body, &self.author_email, self.rules.into(), limits);
        let co_authors = found.into_iter().map(|co_author| CoAuthor {
            name: co_author.name,
            email: co_author.email,
        });
        let co_authors = co_authors.collect();
        Ok(Message::new(&FoundCoAuthors { co_authors }, Vec::new()))
    }
}
