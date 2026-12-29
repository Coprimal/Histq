//! The calls on the paths of a worktree. The header has their messages.

use histq_core::base::paths::{PathRules, is_safe_path};
use histq_core::git_env::signature::{Entry, reparse_target};
use histq_core::repo_paths::{self, LinkGuard};
use serde::{Deserialize, Serialize};

use crate::text::Text;
use crate::{Error, Message, Op};

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct KindOf<'a> {
    #[serde(borrow)]
    path: Text<'a>,
}

impl KindOf<'_> {
    pub fn run(&self) -> Message {
        Message::new(&repo_paths::kind(&self.path), Vec::new())
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct IsSafe<'a> {
    #[serde(borrow)]
    path: Text<'a>,
    rules: PathRules,
}

#[derive(Serialize)]
struct Safe {
    safe: bool,
}

impl IsSafe<'_> {
    pub fn run(&self) -> Message {
        let safe = is_safe_path(&self.path, self.rules);
        Message::new(&Safe { safe }, Vec::new())
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct BelowLink<'a> {
    #[serde(borrow)]
    cwd: Text<'a>,
    #[serde(borrow)]
    paths: Vec<Text<'a>>,
    leaf: bool,
    rules: PathRules,
}

#[derive(Serialize)]
struct AreBelowLink {
    below_link: Vec<bool>,
}

impl BelowLink<'_> {
    pub fn run(&self) -> Message {
        let mut guard = LinkGuard::new(&self.cwd, self.leaf, self.rules);
        let below_link = self.paths.iter().map(|path| guard.is_below_link(path));
        let below_link = below_link.collect();
        Message::new(&AreBelowLink { below_link }, Vec::new())
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CheckedFolders<'a> {
    #[serde(borrow)]
    cwd: Text<'a>,
    #[serde(borrow)]
    path: Text<'a>,
    create: bool,
    rules: PathRules,
}

#[derive(Serialize)]
struct FullPath {
    path: String,
}

impl CheckedFolders<'_> {
    pub fn run(&self) -> Result<Message, Error> {
        let path = repo_paths::checked_folders(&self.cwd, &self.path, self.create, self.rules);
        let path = path.ok_or_else(|| Error::new("unsafe_path"))?;
        Ok(Message::new(&FullPath { path }, Vec::new()))
    }
}

#[derive(Serialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
enum ReparsePoint {
    Plain,
    Link { target: String },
    Refused,
}

pub(crate) fn reparse(data: &[u8]) -> Message {
    let point = match reparse_target(data) {
        Entry::Plain => ReparsePoint::Plain,
        Entry::Link(target) => ReparsePoint::Link { target },
        Entry::Missing | Entry::InDoubt => ReparsePoint::Refused,
    };
    Message::new(&point, Vec::new())
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct FirstLinkIn {
    folder: String,
    allow_true_symlinks: bool,
}

#[derive(Serialize)]
struct FirstLink {
    link: Option<String>,
}

impl FirstLinkIn {
    pub fn run(&self, op: &Op) -> Result<Message, Error> {
        let allow = self.allow_true_symlinks;
        let link = repo_paths::first_link_in(&self.folder, allow, op.cancel())?;
        Ok(Message::new(&FirstLink { link }, Vec::new()))
    }
}
