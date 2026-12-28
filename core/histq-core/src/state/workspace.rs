//! A workspace file (`*.histqws`): windows with their tabs, the profiles these use, and the view of each repository.
//!
//! A repository is stored twice, as `path` relative to the file's folder and as `home` (`~/x`), so the file still opens on
//! another machine or after a move. The app works with absolute paths: `resolve` maps the file to them, `build` maps them
//! back with the stored texts of every path the file already had, so an unchanged workspace is written unchanged.
//!
//! A file may be received from someone, so nothing in it is trusted. This code looks at the disk only for the Mac's rule on
//! `/private` (`paths::standardized`): what else it must know, it asks the host (`Needs`), which calls again with all
//! answers so far. Everything that can be asked is asked at once, so the rounds are few: one per link the file itself is
//! behind, then `path`, then `home` where `path` was no repository. A question is never asked again, whatever happens to
//! the disk meanwhile.

use std::collections::{BTreeMap, BTreeSet, HashMap, HashSet};
use std::error;
use std::fmt;

use serde::{Deserialize, Serialize};
use serde_json::Value;
use sha1::{Digest, Sha1};

use super::profile::Profile;
use super::session::{ClosedTabGroup, RepoViewState, SavedTab, TabProfile};
use super::{Uuid, parsed};
use crate::base::paths::{self, PathRules};

/// The only version this build reads and writes.
const VERSION: i64 = 1;

/// How many links the file itself may be behind.
const MAX_LINKS: usize = 16;

/// How deep a file may nest what this build keeps of it. Messages hold it two levels deeper, and .NET reads 64.
const MAX_DEPTH: usize = 60;

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct WorkspaceFile {
    pub version: i64,
    pub windows: Vec<Window<Tab>>,
    pub repos: Vec<Repo>,
    pub profiles: Vec<Profile>,
}

/// A window of the file, whose tabs are `Tab`, or of the app, whose tabs are `SavedTab`s with absolute paths.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Window<Tab> {
    pub id: Uuid,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub tab_groups: Option<Vec<TabGroup>>,
    /// The archived ones last.
    pub tabs: Vec<Tab>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub closed_tab_groups: Option<Vec<ClosedTabGroup<Tab>>>,
}

/// A manual tab group. Whether it is collapsed is in the `WorkspaceLayout`.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct TabGroup {
    pub id: Uuid,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub name: Option<String>,
    /// As in `SavedTabGroup`.
    pub color: i64,
}

/// A `SavedTab` as the file stores it. A Welcome tab has neither `path` nor `home`.
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Tab {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub home: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub profile: Option<TabProfile>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub alias: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub emoji: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub icon: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub pinned: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub icon_color: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub archived: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub group: Option<Uuid>,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct Repo {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub home: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub view: Option<RepoViewState>,
}

impl Repo {
    /// To sort by: the bytes of UTF-8 are in the order of the characters.
    fn texts(&self) -> [&str; 2] {
        [&self.path, &self.home].map(|text| text.as_deref().unwrap_or_default())
    }
}

/// The texts a tab or repository was stored with.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Original {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub home: Option<String>,
}

/// Where the workspace is, and by which rules its paths are read. Both paths are absolute.
#[derive(Clone, Copy, Debug)]
pub struct Place<'a> {
    pub file: &'a str,
    /// The folder that `~` stands for.
    pub home: &'a str,
    pub rules: PathRules,
}

/// What must be known of the disk to go on.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize)]
pub struct Needs {
    pub is_repository: BTreeSet<String>,
    pub real_path: BTreeSet<String>,
    pub link_target: BTreeSet<String>,
}

/// All answers so far, by the path that was asked for.
#[derive(Clone, Debug, Default, PartialEq, Eq, Deserialize)]
#[serde(default, deny_unknown_fields)]
pub struct Answers {
    pub is_repository: BTreeMap<String, bool>,
    /// The path with all links followed; `None` when there is no such file.
    pub real_path: BTreeMap<String, Option<String>>,
    /// What the link holds; `None` for what is no link.
    pub link_target: BTreeMap<String, Option<String>>,
    /// Nothing more is asked: what has no answer here is no repository, no file or no link.
    pub is_last: bool,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct ReadFile {
    pub file: WorkspaceFile,
    /// False when the file has something this build does not keep, as a newer one may write: the app then never saves it.
    pub lossless: bool,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ReadError {
    Undecodable,
    /// The nearest `i64` when it is none.
    UnsupportedVersion(i64),
}

impl fmt::Display for ReadError {
    fn fmt(&self, f: &mut fmt::Formatter) -> fmt::Result {
        match self {
            Self::Undecodable => f.write_str("the file is no workspace"),
            Self::UnsupportedVersion(version) => {
                write!(f, "a workspace of the unknown version {version}")
            }
        }
    }
}

impl error::Error for ReadError {}

/// A workspace in absolute paths. Two paths that are one key (`paths::key`) are one entry, under the first spelling.
#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Resolved {
    pub windows: Vec<Window<SavedTab>>,
    /// Of the repositories that were found.
    pub views: BTreeMap<String, RepoViewState>,
    /// The paths of the tabs whose repository was not found.
    pub missing: BTreeSet<String>,
    /// The entries of `repos` that were not found, to be written back as they are.
    pub carried: BTreeMap<String, Repo>,
    pub originals: BTreeMap<String, Original>,
    /// The paths of `repos` in the order of the file.
    pub repo_order: Vec<String>,
    pub profile_order: Vec<Uuid>,
}

/// What the app holds of a workspace, in absolute paths. All but the profiles began as a `Resolved`.
#[derive(Clone, Debug, PartialEq, Deserialize)]
pub struct Live {
    pub windows: Vec<Window<SavedTab>>,
    pub views: BTreeMap<String, RepoViewState>,
    pub profiles: Vec<Profile>,
    pub carried: BTreeMap<String, Repo>,
    pub originals: BTreeMap<String, Original>,
    pub repo_order: Vec<String>,
    pub profile_order: Vec<Uuid>,
}

/// What `rebased` changes, with the texts for the file's new place.
#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Unresolved {
    pub originals: BTreeMap<String, Original>,
    pub carried: BTreeMap<String, Repo>,
}

impl WorkspaceFile {
    pub fn read(json: &[u8]) -> Result<ReadFile, ReadError> {
        let original = parsed(json).map_err(|_| ReadError::Undecodable)?;
        match version(&original).ok_or(ReadError::Undecodable)? {
            VERSION => {}
            other => return Err(ReadError::UnsupportedVersion(other)),
        }
        let file = Self::deserialize(&original).map_err(|_| ReadError::Undecodable)?;
        let encoded = serde_json::to_value(&file).expect("only string keys");
        if !is_nested_within(&encoded, MAX_DEPTH) {
            return Err(ReadError::Undecodable);
        }
        Ok(ReadFile {
            lossless: keeps(&original, &encoded),
            file: file.normalized(),
        })
    }

    /// Without the ids that come twice: the first profile of each, the first tab group and closed group of each in a
    /// window, and a new id for a window with that of an earlier one.
    fn normalized(mut self) -> Self {
        let mut ids = HashSet::new();
        self.profiles.retain(|profile| ids.insert(profile.id));

        let mut used: HashSet<_> = self.windows.iter().map(|window| window.id).collect();
        let mut ids = HashSet::new();
        for (index, window) in self.windows.iter_mut().enumerate() {
            if !ids.insert(window.id) {
                while !used.insert(window.id) {
                    window.id = derived(window.id, index);
                }
            }
            let mut ids = HashSet::new();
            if let Some(groups) = &mut window.tab_groups {
                groups.retain(|group| ids.insert(group.id));
            }
            let mut ids = HashSet::new();
            if let Some(groups) = &mut window.closed_tab_groups {
                groups.retain(|group| ids.insert(group.id));
            }
        }
        self
    }

    /// The file at `place` in absolute paths. A tab or repository is at its `path` when that is a repository, else at its
    /// `home`; when neither is, it is missing, under its `home` if it has one.
    pub fn resolve(self, place: &Place, answers: &Answers) -> Result<Resolved, Needs> {
        let file = self.normalized();
        let rules = place.rules;
        let mut paths = Paths::new(place, answers);
        let mut originals = Entries::new(rules);
        let mut missing = Entries::new(rules);

        let mut find = |path: &Option<String>, home: &Option<String>| {
            let found = paths.find(path.as_deref(), home.as_deref());
            if let Some((found, _)) = &found {
                let (path, home) = (path.clone(), home.clone());
                originals.add(found, Original { path, home });
            }
            found
        };
        let mut live = |tab: Tab| {
            let found = find(&tab.path, &tab.home);
            if let Some((path, false)) = &found {
                missing.add(path, ());
            }
            SavedTab {
                path: found.map(|(path, _)| path),
                profile: tab.profile,
                alias: tab.alias,
                emoji: tab.emoji,
                icon: tab.icon,
                pinned: tab.pinned,
                icon_color: tab.icon_color,
                archived: tab.archived,
                tab_group: tab.group,
            }
        };
        let windows = file.windows.into_iter();
        let windows = windows.map(|window| window.map(&mut live)).collect();

        let mut repos = Entries::new(rules);
        let mut repo_order = Vec::new();
        for repo in file.repos {
            if let Some((path, is_found)) = find(&repo.path, &repo.home)
                && repos.add(&path, (repo, is_found))
            {
                repo_order.push(path);
            }
        }
        let mut views = BTreeMap::new();
        let mut carried = BTreeMap::new();
        for (path, (repo, is_found)) in repos.entries {
            if is_found {
                views.insert(path, repo.view.unwrap_or_default());
            } else {
                carried.insert(path, repo);
            }
        }

        let resolved = Resolved {
            windows,
            views,
            missing: missing.entries.into_keys().collect(),
            carried,
            originals: originals.entries,
            repo_order,
            profile_order: file.profiles.iter().map(|profile| profile.id).collect(),
        };
        paths.finish(resolved)
    }

    /// The file to write at `place`. A path that has an original keeps its texts, any other gets new ones. There is one
    /// repository for each of `views` and `carried` (a view wins), in `repo_order`, new ones after them by their texts; the
    /// profiles are in `profile_order`, new ones after them by their ids.
    pub fn build(live: Live, place: &Place, answers: &Answers) -> Result<Self, Needs> {
        let rules = place.rules;
        let mut paths = Paths::new(place, answers);
        let mut originals = HashMap::new();
        for (path, original) in live.originals {
            let key = paths::key(&path, rules);
            originals.entry(key).or_insert(original);
        }
        let mut stored = |path: &str| {
            let path = paths::standardized(path, rules);
            let original = originals.get(&paths::key(&path, rules));
            original.cloned().unwrap_or_else(|| Original {
                path: paths.relative(&path),
                home: Some(paths::tilde(&paths.home, &path, rules)),
            })
        };

        let mut to_file = |tab: SavedTab| {
            let texts = tab.path.map(|path| stored(&path));
            let (path, home) = texts.map_or((None, None), |texts| (texts.path, texts.home));
            Tab {
                path,
                home,
                profile: tab.profile,
                alias: tab.alias,
                emoji: tab.emoji,
                icon: tab.icon,
                pinned: tab.pinned,
                icon_color: tab.icon_color,
                archived: tab.archived,
                group: tab.tab_group,
            }
        };
        let windows = live.windows.into_iter().map(|window| {
            let mut window = window.map(&mut to_file);
            window.tab_groups = window.tab_groups.filter(|groups| !groups.is_empty());
            window.closed_tab_groups =
                (window.closed_tab_groups).filter(|groups| !groups.is_empty());
            window
        });
        let windows = windows.collect();

        let key = |path: &str| paths::key(&paths::standardized(path, rules), rules);
        let carried = live.carried.into_iter();
        let mut repos: BTreeMap<_, _> = carried.map(|(path, repo)| (key(&path), repo)).collect();
        for (path, view) in live.views {
            let Original { path: text, home } = stored(&path);
            let view = Some(view);
            let repo = Repo {
                path: text,
                home,
                view,
            };
            repos.insert(key(&path), repo);
        }
        let order = live.repo_order.iter();
        let mut ordered: Vec<_> = order.filter_map(|path| repos.remove(&key(path))).collect();
        let mut new: Vec<_> = repos.into_values().collect();
        new.sort_by(|one, other| one.texts().cmp(&other.texts()));
        ordered.append(&mut new);

        let mut profiles = BTreeMap::new();
        for profile in live.profiles {
            profiles.entry(profile.id).or_insert(profile);
        }
        let order = live.profile_order.iter();
        let mut in_order: Vec<_> = order.filter_map(|id| profiles.remove(id)).collect();
        in_order.extend(profiles.into_values());

        paths.finish(Self {
            version: VERSION,
            windows,
            repos: ordered,
            profiles: in_order,
        })
    }
}

/// The texts for a workspace that is saved at a new place. What was found gets new ones there, so only the originals of
/// the paths in `missing` stay. These and the carried repositories keep their `home`, and get a `path` for the new place.
pub fn rebased(
    old: Unresolved,
    missing: &BTreeSet<String>,
    place: &Place,
    answers: &Answers,
) -> Result<Unresolved, Needs> {
    let mut paths = Paths::new(place, answers);
    let key = |path: &str| paths::key(path, place.rules);
    let missing: HashSet<_> = missing.iter().map(|path| key(path)).collect();
    let Unresolved {
        mut originals,
        mut carried,
    } = old;
    originals.retain(|path, _| missing.contains(&key(path)));
    for (path, original) in &mut originals {
        original.path = paths.relative(path);
    }
    for (path, repo) in &mut carried {
        repo.path = paths.relative(path);
    }
    paths.finish(Unresolved { originals, carried })
}

impl<Tab> Window<Tab> {
    fn map<Other>(self, mut change: impl FnMut(Tab) -> Other) -> Window<Other> {
        let tabs = self.tabs.into_iter().map(&mut change).collect();
        let mut close = |group: ClosedTabGroup<Tab>| ClosedTabGroup {
            id: group.id,
            name: group.name,
            color: group.color,
            tabs: group.tabs.into_iter().map(&mut change).collect(),
        };
        let closed = self.closed_tab_groups;
        Window {
            id: self.id,
            tab_groups: self.tab_groups,
            tabs,
            closed_tab_groups: closed.map(|groups| groups.into_iter().map(&mut close).collect()),
        }
    }
}

/// An integer of any size. Serde has no integers beyond 64 bits, and reads one as the nearest float.
fn version(file: &Value) -> Option<i64> {
    let version = file.get("version")?;
    let float = version.as_f64().filter(|number| number.fract() == 0.0);
    version.as_i64().or(float.map(|number| number as i64))
}

/// Whether `encoded` has every key of `original`, but for those that are null.
fn keeps(original: &Value, encoded: &Value) -> bool {
    match (original, encoded) {
        (Value::Object(original), Value::Object(encoded)) => {
            original.iter().all(|(name, value)| {
                value.is_null() || encoded.get(name).is_some_and(|one| keeps(value, one))
            })
        }
        (Value::Array(original), Value::Array(encoded)) => {
            original.len() == encoded.len()
                && original
                    .iter()
                    .zip(encoded)
                    .all(|(one, other)| keeps(one, other))
        }
        (Value::Object(_) | Value::Array(_), _) => false,
        _ => true,
    }
}

fn is_nested_within(value: &Value, levels: usize) -> bool {
    let is_inside = |value| is_nested_within(value, levels - 1);
    match value {
        Value::Array(list) => levels > 0 && list.iter().all(is_inside),
        Value::Object(map) => levels > 0 && map.values().all(is_inside),
        _ => true,
    }
}

/// An id for the window at `index`, always the same one: `resolve` runs again after each round.
fn derived(id: Uuid, index: usize) -> Uuid {
    let hash = Sha1::new()
        .chain_update(id.0)
        .chain_update((index as u64).to_be_bytes());
    let mut bytes = [0; 16];
    bytes.copy_from_slice(&hash.finalize()[..16]);
    // The version, 5, and the variant.
    bytes[6] = bytes[6] & 0x0F | 0x50;
    bytes[8] = bytes[8] & 0x3F | 0x80;
    Uuid(bytes)
}

/// Values by path, one for each key.
struct Entries<T> {
    rules: PathRules,
    keys: HashSet<String>,
    entries: BTreeMap<String, T>,
}

impl<T> Entries<T> {
    fn new(rules: PathRules) -> Self {
        Self {
            rules,
            keys: HashSet::new(),
            entries: BTreeMap::new(),
        }
    }

    /// False when there is one for this key.
    fn add(&mut self, path: &str, value: T) -> bool {
        let is_new = self.keys.insert(paths::key(path, self.rules));
        if is_new {
            self.entries.insert(path.into(), value);
        }
        is_new
    }
}

/// One kind of question. Two paths that are one key are one question, as the host's dictionaries may see them as one.
struct Question<'a, T> {
    rules: PathRules,
    answers: HashMap<String, &'a T>,
    /// For all others, when nothing more is asked.
    last: Option<&'a T>,
    open: BTreeMap<String, String>,
}

impl<'a, T> Question<'a, T> {
    fn new(answers: &'a BTreeMap<String, T>, last: Option<&'a T>, rules: PathRules) -> Self {
        let answers = answers.iter();
        Self {
            rules,
            answers: answers
                .map(|(path, answer)| (paths::key(path, rules), answer))
                .collect(),
            last,
            open: BTreeMap::new(),
        }
    }

    /// `None` while there is no answer.
    fn ask(&mut self, path: &str) -> Option<&'a T> {
        let key = paths::key(path, self.rules);
        let answer = self.answers.get(&key).copied().or(self.last);
        if answer.is_none() {
            self.open.entry(key).or_insert_with(|| path.into());
        }
        answer
    }
}

/// Maps the stored texts to absolute paths and back. While a question is open the results are of no use, but the caller
/// goes on, to have all other questions asked in the same round; `finish` then drops what it made.
struct Paths<'a> {
    rules: PathRules,
    /// The folder of the file, behind the links of the file itself, but not behind those of the folders above: so all
    /// paths look as those the user knows. `None` while a question about these links is open.
    folder: Option<String>,
    home: String,
    is_repository: Question<'a, bool>,
    real_path: Question<'a, Option<String>>,
    link_target: Question<'a, Option<String>>,
}

impl<'a> Paths<'a> {
    fn new(place: &Place, answers: &'a Answers) -> Self {
        let rules = place.rules;
        let is_last = answers.is_last;
        let mut paths = Self {
            rules,
            folder: None,
            home: paths::standardized(place.home, rules),
            is_repository: Question::new(&answers.is_repository, is_last.then_some(&false), rules),
            real_path: Question::new(&answers.real_path, is_last.then_some(&None), rules),
            link_target: Question::new(&answers.link_target, is_last.then_some(&None), rules),
        };
        paths.folder = paths.folder_of(place.file);
        paths
    }

    fn folder_of(&mut self, file: &str) -> Option<String> {
        let mut file = paths::standardized(file, self.rules);
        for _ in 0..MAX_LINKS {
            if self.is_off_limits(&file) {
                break;
            }
            let Some(target) = self.link_target.ask(&file)? else {
                break;
            };
            file = paths::resolve(&paths::parent(&file, self.rules), target, self.rules);
        }
        Some(paths::standardized(
            &paths::parent(&file, self.rules),
            self.rules,
        ))
    }

    /// What the host is never asked about: a path that may reach a server; a relative one, which would be looked up
    /// wherever the app runs; and one with a NUL, where a C string ends, so another file would be found.
    fn is_off_limits(&self, path: &str) -> bool {
        paths::is_unc_or_device(path, self.rules)
            || !paths::is_absolute(path, self.rules)
            || path.contains('\0')
    }

    /// The absolute path of a stored pair, and whether it is a repository. `None` when the pair names no path, or while a
    /// question is open.
    fn find(&mut self, path: Option<&str>, home: Option<&str>) -> Option<(String, bool)> {
        let mut missing = None;
        if let Some(path) = path {
            let full = match self.absolute(path) {
                Some(full) => full,
                None => paths::resolve(self.folder.as_ref()?, path, self.rules),
            };
            if self.is_repository(path, &full)? {
                return Some((full, true));
            }
            missing = Some(full);
        }
        if let Some(home) = home
            && let Some(full) = self.absolute(home)
        {
            if self.is_repository(home, &full)? {
                return Some((full, true));
            }
            missing = Some(full);
        }
        missing.map(|path| (path, false))
    }

    /// `None` for a text that is relative to the file's folder, which `home` may not be.
    fn absolute(&self, stored: &str) -> Option<String> {
        let is_absolute = paths::is_absolute(stored, self.rules);
        paths::expand_home(&self.home, stored, self.rules)
            .or_else(|| is_absolute.then(|| paths::standardized(stored, self.rules)))
    }

    /// `stored` is looked at, too: under the folder, `\??\C:\x` no longer looks like the device path it is.
    fn is_repository(&mut self, stored: &str, full: &str) -> Option<bool> {
        if paths::is_unc_or_device(stored, self.rules) || self.is_off_limits(full) {
            return Some(false);
        }
        self.is_repository.ask(full).copied()
    }

    /// The `path` to store for an absolute one; the absolute one itself when it is on another drive. The paths are compared
    /// as they are written, so a link inside a shared folder stays. Only when they have nothing but the root in common, as
    /// when one is behind a link and the other is not, their real paths are tried.
    fn relative(&mut self, path: &str) -> Option<String> {
        let folder = self.folder.clone()?;
        let path = paths::standardized(path, self.rules);
        let written = paths::relative(&folder, &path, self.rules);
        if written.as_ref().is_none_or(|(_, common)| *common <= 1)
            && !self.is_off_limits(&folder)
            && !self.is_off_limits(&path)
        {
            let real_folder = self.real_path.ask(&folder);
            // Not worth a question once the folder has none.
            if real_folder != Some(&None)
                && let Some(Some(real)) = self.real_path.ask(&path)
                && let Some(Some(real_folder)) = real_folder
                && let Some((relative, common)) = paths::relative(real_folder, real, self.rules)
                && common > 1
            {
                return Some(relative);
            }
        }
        Some(written.map_or(path, |(relative, _)| relative))
    }

    fn finish<T>(self, result: T) -> Result<T, Needs> {
        let needs = Needs {
            is_repository: self.is_repository.open.into_values().collect(),
            real_path: self.real_path.open.into_values().collect(),
            link_target: self.link_target.open.into_values().collect(),
        };
        if needs == Needs::default() {
            Ok(result)
        } else {
            Err(needs)
        }
    }
}
