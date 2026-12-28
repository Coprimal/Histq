//! The keyboard shortcut registry: key combos, the commands with their default keys, and the user's overrides with the
//! rules that refuse or flag a new key.
//!
//! The apps differ in more than the names of the keys, so everything takes a `Table`. What a stored string means must
//! never change: the overrides of the users are such strings, and one that reads differently is lost without a word.

use std::collections::BTreeMap;

use crate::TextRules;
use crate::fuzzy::{add_lowercase, characters, normalized};

/// Whose keys, names and limits count. The host chooses, not the platform the core was built for.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Table {
    MacOs,
    Windows,
    /// As Windows, but it names neither the system nor its file manager.
    Linux,
}

/// The bits of `KeyCombo::modifiers`. ⌘, or Ctrl outside macOS.
pub const COMMAND: u8 = 1;
pub const SHIFT: u8 = 2;
/// ⌥, or Alt.
pub const OPTION: u8 = 4;
/// ⌃, only on macOS.
pub const CONTROL: u8 = 8;

/// The prefixes of a stored combo, in the order in which they must come. Outside macOS `^` and `@` are both Ctrl, which
/// is written as `@`, so one form of the preferences serves all apps.
const PREFIXES: [(&str, u8); 4] = [("^", CONTROL), ("~", OPTION), ("$", SHIFT), ("@", COMMAND)];

/// The keys that are no character: the token, and what macOS and the others show. F1 to F19 are such keys, too.
const NAMED: [(&str, &str, &str); 9] = [
    ("return", "↩", "Enter"),
    ("tab", "⇥", "Tab"),
    ("delete", "⌫", "Backspace"),
    ("escape", "⎋", "Esc"),
    ("space", "Space", "Space"),
    ("up", "↑", "Up"),
    ("down", "↓", "Down"),
    ("left", "←", "Left"),
    ("right", "→", "Right"),
];

/// Outside macOS: the most combos kept for a command, and the longest stored one read, in UTF-16 units.
const MAX_COMBOS: usize = 8;
const MAX_STORED_UNITS: usize = 16;

impl Table {
    fn rules(self) -> TextRules {
        match self {
            Self::MacOs => TextRules::Canonical,
            Self::Windows | Self::Linux => TextRules::Ordinal,
        }
    }

    /// The bits a combo can have.
    pub fn modifiers(self) -> u8 {
        match self {
            Self::MacOs => COMMAND | SHIFT | OPTION | CONTROL,
            Self::Windows | Self::Linux => COMMAND | SHIFT | OPTION,
        }
    }

    /// The names of the modifiers, in the order they are shown in.
    fn modifier_names(self) -> &'static [(u8, &'static str)] {
        match self {
            Self::MacOs => &[(CONTROL, "⌃"), (OPTION, "⌥"), (SHIFT, "⇧"), (COMMAND, "⌘")],
            Self::Windows | Self::Linux => {
                &[(COMMAND, "Ctrl+"), (OPTION, "Alt+"), (SHIFT, "Shift+")]
            }
        }
    }

    /// The combos no command may take: the system's own and the text editing keys every field needs.
    pub fn reserved(self) -> Vec<KeyCombo> {
        let stored: &[&str] = match self {
            Self::MacOs => &[
                "@q", "@h", "~@h", "@m", "@x", "@c", "@v", "@a", "@z", "$@z", "@y",
            ],
            Self::Windows | Self::Linux => &[
                "@c", "@v", "@x", "@a", "@z", "@y", "$@z", "~f4", "f10", "@q",
            ],
        };
        self.combos(stored)
    }

    /// Reads stored combos and leaves out what is none.
    pub fn combos(self, stored: &[impl AsRef<str>]) -> Vec<KeyCombo> {
        let combos = stored.iter().map(|one| KeyCombo::parse(one.as_ref(), self));
        combos.flatten().collect()
    }

    fn has(self, combos: &[KeyCombo], combo: &KeyCombo) -> bool {
        combos.iter().any(|one| self.is_same(one, combo))
    }

    fn is_same(self, one: &KeyCombo, other: &KeyCombo) -> bool {
        one.modifiers == other.modifiers && is_same_text(&one.key, &other.key, self.rules())
    }
}

/// One key with its modifiers, in a canonical form, so equal keys are equal however they were read.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct KeyCombo {
    pub modifiers: u8,
    /// A single lowercase character ("k", "=", "?") or a named key ("return", "f5").
    pub key: String,
}

impl KeyCombo {
    /// `None` for a token that is no key. A character without an uppercase form never has shift: the event already
    /// reports the shifted one ("+" for shift and "="), so ⌘+ is "+" with ⌘ whether or not the keyboard needs shift.
    pub fn new(token: &str, mut modifiers: u8, table: Table) -> Option<Self> {
        let rules = table.rules();
        if !is_named(token) {
            let is_private = |one: char| matches!(one, '\u{F700}'..='\u{F8FF}');
            let is_refused = match rules {
                TextRules::Canonical => token.starts_with(is_private),
                TextRules::Ordinal => token.contains(is_private),
            };
            if characters(token, rules).len() != 1
                || !is_same_text(token, &lowercase(token, rules), rules)
                || is_refused
                || token.contains(|one: char| one.is_whitespace() || one.is_control())
            {
                return None;
            }
            if is_same_text(token, &uppercase(token, rules), rules) {
                modifiers &= !SHIFT;
            }
        }
        Some(Self {
            modifiers,
            key: token.into(),
        })
    }

    /// Reads what `stored` writes. The prefixes are also keys ("@" alone is the @ key), so one counts only with
    /// something behind it, and only in their order without repeats.
    pub fn parse(stored: &str, table: Table) -> Option<Self> {
        let rules = table.rules();
        let mut rest = stored;
        let mut modifiers = 0;
        for (prefix, modifier) in PREFIXES {
            let Some(behind) = rest.strip_prefix(prefix) else {
                continue;
            };
            // To Swift, a prefix with a mark on it is another character.
            let is_joined =
                rules == TextRules::Canonical && characters(rest, rules).first() != Some(&prefix);
            if behind.is_empty() || is_joined {
                break;
            }
            modifiers |= match table {
                Table::Windows | Table::Linux if modifier == CONTROL => COMMAND,
                _ => modifier,
            };
            rest = behind;
        }
        Self::new(rest, modifiers, table)
    }

    /// The form in the preferences: the prefixes, then the key ("$@n", "^tab").
    pub fn stored(&self) -> String {
        let prefixes = PREFIXES.iter().filter(|(_, bit)| self.modifiers & bit != 0);
        let prefixes = prefixes.map(|(prefix, _)| *prefix);
        prefixes.chain([self.key.as_str()]).collect()
    }

    /// How the key reads in menus, hints and Settings ("⇧⌘N", "Ctrl+Shift+N").
    pub fn display(&self, table: Table) -> String {
        let names = table.modifier_names().iter();
        let names = names.filter(|(bit, _)| self.modifiers & bit != 0);
        let mut text: String = names.map(|(_, name)| *name).collect();
        match NAMED.iter().find(|(token, ..)| *token == self.key) {
            Some((_, name, _)) if table == Table::MacOs => text.push_str(name),
            Some((_, _, name)) => text.push_str(name),
            None => text.push_str(&uppercase(&self.key, table.rules())),
        }
        text
    }

    /// Whether it works from any focus, so that it must be unique across the app: with ⌘, ⌃ or Ctrl, or an F-key.
    fn works_anywhere(&self) -> bool {
        self.modifiers & (COMMAND | CONTROL) != 0 || is_function_key(&self.key)
    }
}

fn is_named(token: &str) -> bool {
    NAMED.iter().any(|(name, ..)| *name == token) || is_function_key(token)
}

fn is_function_key(token: &str) -> bool {
    let number = token
        .strip_prefix('f')
        .filter(|rest| !rest.starts_with(['0', '+']));
    number.is_some_and(|number| matches!(number.parse(), Ok(1u8..=19)))
}

fn is_same_text(one: &str, other: &str, rules: TextRules) -> bool {
    one == other || normalized(one, rules) == normalized(other, rules)
}

pub(crate) fn lowercase(text: &str, rules: TextRules) -> String {
    let mut lowercase = String::with_capacity(text.len());
    text.chars()
        .for_each(|one| add_lowercase(one, &mut lowercase, rules));
    lowercase
}

fn uppercase(text: &str, rules: TextRules) -> String {
    let mut uppercase = String::with_capacity(text.len());
    for one in text.chars() {
        match rules {
            TextRules::Canonical => uppercase.extend(one.to_uppercase()),
            TextRules::Ordinal => uppercase.push(simple_uppercase(one)),
        }
    }
    uppercase
}

/// .NET's uppercase: always one character, where Unicode's full mapping may give more ("ß" stays, instead of "SS").
fn simple_uppercase(character: char) -> char {
    let mut full = character.to_uppercase();
    match character {
        // An exception of .NET's own.
        'ı' => 'ı',
        // Greek with a small iota below, which the full mapping writes behind the letter.
        '\u{1F80}'..='\u{1FAF}' if full.len() > 1 => {
            char::from_u32(character as u32 | 8).expect("a letter of the same block")
        }
        'ᾳ' => 'ᾼ',
        'ῃ' => 'ῌ',
        'ῳ' => 'ῼ',
        _ if full.len() > 1 => character,
        _ => full.next().expect("at least one"),
    }
}

// MARK: - Commands

/// The sections of the Settings page, in order.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Group {
    App,
    File,
    Edit,
    View,
    Tabs,
    Repository,
    Graph,
    Commit,
    Help,
    Context,
}

impl Group {
    pub const ALL: [Self; 10] = [
        App, File, Edit, View, Tabs, Repository, Graph, Commit, Help, Context,
    ];

    pub fn title(self) -> &'static str {
        match self {
            App => "App",
            File => "File",
            Edit => "Edit",
            View => "View",
            Tabs => "Tabs",
            Repository => "Repository",
            Graph => "Graph",
            Commit => "Commit",
            Help => "Help",
            Context => "In Context",
        }
    }
}

use Group::*;

/// Where a command's key works.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Scope {
    /// From any focus, as a menu's key.
    Global,
    /// In the focused graph or diff table.
    Table,
    /// A fixed key of one view, listed read-only.
    Context,
}

/// A command a key can trigger.
#[derive(Debug)]
pub struct Command {
    /// The overrides are stored under it, so it never changes.
    pub id: &'static str,
    title: &'static str,
    pub group: Group,
    /// The keys without an override, in the stored form: the first is the one shown, the rest are hidden alternates.
    defaults: &'static [&'static str],
}

const fn command(
    id: &'static str,
    title: &'static str,
    group: Group,
    defaults: &'static [&'static str],
) -> Command {
    Command {
        id,
        title,
        group,
        defaults,
    }
}

/// Every command, in the order of the Settings page. The defaults hold for all tables: `^` is Ctrl outside macOS.
#[rustfmt::skip]
pub static COMMANDS: [Command; 67] = [
    command("settings", "Settings…", App, &["@,"]),
    command("keyboardShortcuts", "Keyboard Shortcuts", App, &["@/"]),
    command("commandPalette", "Command Palette…", App, &["@k", "@p"]),
    command("newWindow", "New Window", File, &["$@n"]),
    command("newTab", "New Tab", File, &["@t", "@n"]),
    command("open", "Open…", File, &["@o"]),
    command("clone", "Clone…", File, &[]),
    command("applyPatch", "Apply Patch…", File, &[]),
    command("applyClipboardPatch", "Apply Patch from Clipboard", File, &[]),
    command("newWorkspace", "New Workspace", File, &[]),
    command("openWorkspace", "Open Workspace…", File, &[]),
    command("saveWorkspaceAs", "Save Workspace As…", File, &[]),
    command("closeWorkspace", "Close Workspace", File, &[]),
    command("save", "Save", File, &["@s"]),
    command("closeTab", "Close Tab", File, &["@w"]),
    command("reopenClosedTab", "Reopen Closed Tab", File, &["$@t"]),
    command("closeWindow", "Close Window", File, &["$@w"]),
    command("find", "Find…", Edit, &["@f"]),
    command("toggleTerminal", "Toggle Terminal", View, &["^`"]),
    command("toggleSidebar", "Toggle Sidebar", View, &["@j"]),
    command("toggleDetail", "Toggle Detail", View, &["~@j"]),
    command("toggleTabPosition", "Toggle Tab Position", View, &[]),
    command("layoutClassic", "Classic Layout", View, &[]),
    command("layoutStacked", "Stacked Layout", View, &[]),
    command("layoutColumns", "Columns Layout", View, &[]),
    command("layoutFocus", "Focus Layout", View, &["~@f"]),
    command("resetLayout", "Reset Layout", View, &[]),
    command("zoomIn", "Zoom In", View, &["@=", "@+"]),
    command("zoomOut", "Zoom Out", View, &["@-"]),
    command("actualSize", "Actual Size", View, &["@0"]),
    command("nextTab", "Select Next Tab", Tabs, &["^tab"]),
    command("previousTab", "Select Previous Tab", Tabs, &["^$tab"]),
    command("tab1", "Select Tab 1", Tabs, &["@1"]),
    command("tab2", "Select Tab 2", Tabs, &["@2"]),
    command("tab3", "Select Tab 3", Tabs, &["@3"]),
    command("tab4", "Select Tab 4", Tabs, &["@4"]),
    command("tab5", "Select Tab 5", Tabs, &["@5"]),
    command("tab6", "Select Tab 6", Tabs, &["@6"]),
    command("tab7", "Select Tab 7", Tabs, &["@7"]),
    command("tab8", "Select Tab 8", Tabs, &["@8"]),
    command("tab9", "Select Tab 9", Tabs, &["@9"]),
    command("fetchAll", "Fetch All", Repository, &["@l"]),
    command("pull", "Pull", Repository, &[]),
    command("push", "Push", Repository, &[]),
    command("createBranch", "Create Branch…", Repository, &["@b"]),
    command("stash", "Stash", Repository, &[]),
    command("popStash", "Pop Stash", Repository, &[]),
    command("fileHistory", "File History…", Repository, &["$@h"]),
    command("openInTerminal", "Open in Terminal", Repository, &["~@t"]),
    command("showInFinder", "Show in Finder", Repository, &["~@o"]),
    command("nextCommit", "Next Commit", Graph, &["j"]),
    command("previousCommit", "Previous Commit", Graph, &["k"]),
    command("firstCommit", "First Commit", Graph, &["@up"]),
    command("lastCommit", "Last Commit", Graph, &["@down"]),
    command("commit", "Commit", Commit, &["@return"]),
    command("stageAllAndCommit", "Stage All & Commit", Commit, &["$@return"]),
    command("stageAll", "Stage All", Commit, &["$@s"]),
    command("unstageAll", "Unstage All", Commit, &["$@u"]),
    command("focusCommitMessage", "Focus Commit Message", Commit, &["$@m"]),
    command("stageFile", "Stage File", Commit, &["s"]),
    command("unstageFile", "Unstage File", Commit, &["u"]),
    command("showOnboarding", "Show Onboarding…", Help, &[]),
    command("checkForUpdates", "Check for Updates…", Help, &[]),
    command("contextEscape", "Close or Go Back", Context, &["escape"]),
    command("contextCommentSubmit", "Send Reply / Save Comment", Context, &["@return"]),
    command("contextAmendMessage", "Update Commit Message", Context, &["@return"]),
    command("contextPreviousMatch", "Previous Match", Context, &["$return"]),
];

impl Command {
    pub fn with_id(id: &str) -> Option<&'static Self> {
        COMMANDS.iter().find(|command| command.id == id)
    }

    pub fn title(&self, table: Table) -> &'static str {
        match (self.id, table) {
            ("showInFinder", Table::Windows) => "Show in Explorer",
            ("showInFinder", Table::Linux) => "Show in File Manager",
            _ => self.title,
        }
    }

    pub fn scope(&self) -> Scope {
        match self.group {
            Graph => Scope::Table,
            Context => Scope::Context,
            _ if matches!(self.id, "stageFile" | "unstageFile") => Scope::Table,
            _ => Scope::Global,
        }
    }

    pub fn defaults(&self, table: Table) -> Vec<KeyCombo> {
        table.combos(self.defaults)
    }

    /// Outside macOS the read-only commands take no override at all.
    fn is_fixed(&self, table: Table) -> bool {
        table != Table::MacOs && self.scope() == Scope::Context
    }

    /// The combos the command may have. macOS checks them only where the user types one.
    fn allowed(&self, mut combos: Vec<KeyCombo>, table: Table) -> Vec<KeyCombo> {
        if table != Table::MacOs {
            combos.retain(|combo| self.refusal(combo, table).is_none());
            combos.truncate(MAX_COMBOS);
        }
        combos
    }

    /// The override to keep of the one in the preferences: without what is malformed or, outside macOS, not allowed.
    /// `None` when nothing is left of it, and the defaults count again; an empty one stays, since the user removed the
    /// keys.
    pub fn load(&self, stored: &[&str], table: Table) -> Option<Vec<String>> {
        let is_read = |one: &&&str| {
            table == Table::MacOs
                || one.encode_utf16().take(MAX_STORED_UNITS + 1).count() <= MAX_STORED_UNITS
        };
        let read: Vec<_> = stored.iter().filter(is_read).collect();
        let combos = self.allowed(table.combos(&read), table);
        let is_lost = combos.is_empty() && !stored.is_empty();
        (!is_lost && !self.is_fixed(table)).then(|| combos.iter().map(KeyCombo::stored).collect())
    }

    /// The override to store for new keys. `None` for none: the keys are the defaults, so later default changes reach
    /// the user, or the command takes no override.
    pub fn set(&self, combos: Vec<KeyCombo>, table: Table) -> Option<Vec<String>> {
        let combos = self.allowed(combos, table);
        let defaults = self.defaults(table);
        let is_default = combos.len() == defaults.len()
            && (combos.iter().zip(&defaults)).all(|(one, other)| table.is_same(one, other));
        (!is_default && !self.is_fixed(table))
            .then(|| combos.iter().map(KeyCombo::stored).collect())
    }

    /// Why the command can't have `combo`, or `None` when it can. A menu's key needs ⌘, ⌃ or Ctrl, or an F-key, else it
    /// would type into text fields; a table's key may be bare.
    pub fn refusal(&self, combo: &KeyCombo, table: Table) -> Option<String> {
        if self.scope() == Scope::Context {
            return Some("This key can't be changed.".into());
        }
        if table.has(&table.reserved(), combo) {
            let owner = match table {
                Table::MacOs => "macOS",
                Table::Windows => "Windows",
                Table::Linux => "the system",
            };
            return Some(format!("{} is reserved by {owner}.", combo.display(table)));
        }
        if self.scope() == Scope::Global && !combo.works_anywhere() {
            let text = match table {
                Table::MacOs => "Add ⌘ or ⌃ to this key.",
                Table::Windows | Table::Linux => "Add Ctrl to this key.",
            };
            return Some(text.into());
        }
        None
    }

    /// The other command that already has `combo`. One that works anywhere collides across all scopes, any other only
    /// among the commands of the tables. The read-only commands never collide: their keys work only inside their own
    /// view. `overrides` holds the stored combos of the command ids that have some.
    pub fn conflict(
        &self,
        combo: &KeyCombo,
        overrides: &BTreeMap<&str, Vec<&str>>,
        table: Table,
    ) -> Option<&'static Self> {
        let anywhere = combo.works_anywhere();
        if !anywhere && self.scope() != Scope::Table {
            return None;
        }
        COMMANDS.iter().find(|command| {
            let can_collide = match command.scope() {
                Scope::Global => anywhere,
                Scope::Table => true,
                Scope::Context => false,
            };
            let combos = || match overrides.get(command.id) {
                Some(stored) => table.combos(stored),
                None => command.defaults(table),
            };
            can_collide && command.id != self.id && table.has(&combos(), combo)
        })
    }
}
