//! What the last run had open (`session.json`), and the view of each repository's graph.

use std::collections::HashSet;
use std::fs::File;
use std::io::{self, Read};
use std::path::Path;

use serde::{Deserialize, Deserializer, Serialize};

use super::{Undecodable, Uuid, decode};
use crate::base::paths::{PathRules, key};

/// One entry per document window, the front group first.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct SavedSession {
    /// The app ignores a file with a version other than 1.
    pub version: i64,
    /// Those in no workspace.
    pub windows: Vec<SavedWindow>,
    /// The layouts of open and recently closed workspaces, one per file.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub workspaces: Option<Vec<WorkspaceLayout>>,
}

impl SavedSession {
    /// With only the first layout of each path, and no empty list of them.
    pub fn normalized(mut self, rules: PathRules) -> Self {
        let mut paths = HashSet::new();
        if let Some(layouts) = &mut self.workspaces {
            layouts.retain(|layout| paths.insert(key(&layout.path, rules)));
        }
        self.workspaces = self.workspaces.filter(|layouts| !layouts.is_empty());
        self
    }
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SavedWindow {
    /// The frame, in points or pixels of the system.
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
    /// Windows with the same group are native tabs of one window. Front to back.
    pub group: i64,
    /// Its place among the native tabs.
    pub tab_index: i64,
    /// Its group shows this window.
    pub is_selected_in_group: bool,
    pub tabs: Vec<SavedTab>,
    /// The place of the selected app tab.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub selected_tab: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub manual_tab_groups: Option<Vec<SavedTabGroup>>,
    /// The last closed one first.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub closed_tab_groups: Option<Vec<ClosedTabGroup<SavedTab>>>,
}

/// An app tab.
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SavedTab {
    /// The repository's folder; `None` for a Welcome tab.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub path: Option<String>,
    /// `None` while the user has chosen none: the repository then has its own.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub profile: Option<TabProfile>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub alias: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub emoji: Option<String>,
    /// The file name of an uploaded image, set instead of `emoji`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub icon: Option<String>,
    /// Never written as `false`, as `archived`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub pinned: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub icon_color: Option<i64>,
    /// Archived tabs come after all others.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub archived: Option<bool>,
    /// The manual group it is in.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub tab_group: Option<Uuid>,
}

/// The profile chosen for a tab, saved as its id or "none".
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(from = "String", into = "String")]
pub enum TabProfile {
    /// Git uses the user's own config.
    None,
    Id(Uuid),
}

impl From<String> for TabProfile {
    fn from(text: String) -> Self {
        Uuid::parse(&text).map_or(Self::None, Self::Id)
    }
}

impl From<TabProfile> for String {
    fn from(profile: TabProfile) -> Self {
        match profile {
            TabProfile::None => "none".into(),
            TabProfile::Id(id) => id.to_string(),
        }
    }
}

/// A manual tab group.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct SavedTabGroup {
    pub id: Uuid,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub name: Option<String>,
    /// 0 is grey, 1 to 8 a lane color.
    pub color: i64,
    /// Never written as `false`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub collapsed: Option<bool>,
}

/// A manual tab group that was closed with its tabs, until it opens again. `Tab` is a `SavedTab`, or a tab of a
/// workspace file.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct ClosedTabGroup<Tab> {
    pub id: Uuid,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub name: Option<String>,
    /// As in `SavedTabGroup`.
    pub color: i64,
    pub tabs: Vec<Tab>,
}

/// How this machine shows a workspace, kept out of its file, which others share.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct WorkspaceLayout {
    /// The identity key of the workspace file.
    pub path: String,
    /// It was open when the app quit, so the next start opens it.
    pub open: bool,
    pub windows: Vec<LayoutWindow>,
}

/// The fields are as in `SavedWindow`.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LayoutWindow {
    /// The window's id in the workspace file.
    pub id: Uuid,
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
    pub group: i64,
    pub tab_index: i64,
    pub is_selected_in_group: bool,
    /// The repository of the selected tab.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub selected_path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub collapsed_groups: Option<Vec<Uuid>>,
}

/// What the graph of a worktree shows: full names of refs, and in `hidden` also tags. A field that is missing or null has
/// its default.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct RepoViewState {
    #[serde(deserialize_with = "null_is_default")]
    pub hidden: Vec<String>,
    #[serde(deserialize_with = "null_is_default")]
    pub solo: Vec<String>,
    #[serde(deserialize_with = "null_is_default")]
    pub pinned: Vec<String>,
    /// Hides stale branches.
    #[serde(deserialize_with = "null_is_default")]
    pub hide_stale: bool,
}

fn null_is_default<'de, T, D>(deserializer: D) -> Result<T, D::Error>
where
    T: Default + Deserialize<'de>,
    D: Deserializer<'de>,
{
    Ok(Option::deserialize(deserializer)?.unwrap_or_default())
}

impl RepoViewState {
    /// No saved view comes near this size.
    const MAX_BYTES: u64 = 1024 * 1024;

    /// The default view when the file is missing, damaged or too big.
    pub fn load(file: &Path) -> Self {
        let read = || -> io::Result<Vec<u8>> {
            let mut json = Vec::new();
            let file = File::open(file)?;
            file.take(Self::MAX_BYTES + 1).read_to_end(&mut json)?;
            Ok(json)
        };
        let json = read().ok();
        let json = json.filter(|json| json.len() as u64 <= Self::MAX_BYTES);
        json.ok_or(Undecodable)
            .and_then(|json| decode(&json))
            .unwrap_or_default()
    }
}
