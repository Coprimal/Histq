//! The calls on the paths of a worktree. The header has their messages.

use std::borrow::Cow;

use histq_core::base::paths::{PathRules, is_safe_path};
use histq_core::editable::{self, Codec, LineEnding, Refusal};
use histq_core::git_env::nullable;
use histq_core::git_env::signature::{Entry, reparse_target};
use histq_core::repo_paths::{self, LinkGuard};
use serde::{Deserialize, Serialize};

use crate::model::bytes_only;
use crate::text::{Text, bad_bytes};
use crate::{Error, Message, Op, Span};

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

// MARK: - Editable files

impl From<Refusal> for Error {
    fn from(refusal: Refusal) -> Self {
        match refusal {
            Refusal::UnsafePath => Self::new("unsafe_path"),
            Refusal::Missing => Self::new("missing"),
            Refusal::Symlink => Self::new("symlink"),
            Refusal::NotRegular => Self::new("not_regular"),
            Refusal::TooLarge { size } => Self::new("too_large").with("size", size),
            Refusal::Binary => Self::new("binary"),
            Refusal::NotUtf8 => Self::new("not_utf8"),
            Refusal::Unreadable { code } => Self::new("unreadable").with("code", code),
            Refusal::Modified => Self::new("modified"),
            Refusal::Deleted => Self::new("deleted"),
        }
    }
}

#[derive(Serialize)]
struct Editable {
    #[serde(skip_serializing_if = "Option::is_none")]
    data: Option<Span>,
    text: Option<Span>,
    #[serde(flatten)]
    codec: Codec,
}

/// The text of `file`, which ends with it unless it was changed for the editor.
fn decoded(file: &str) -> (Codec, Span, Option<String>) {
    let codec = Codec::of(file);
    match codec.decode(file) {
        Cow::Borrowed(text) => {
            let at = file.len() - text.len();
            (codec, Span(at as u64, text.len() as u64), None)
        }
        Cow::Owned(text) => {
            let span = Span(file.len() as u64, text.len() as u64);
            (codec, span, Some(text))
        }
    }
}

pub(crate) fn decode(file: &[u8]) -> Message {
    let Ok(file) = str::from_utf8(file) else {
        let none = Editable {
            data: None,
            text: None,
            codec: Codec::default(),
        };
        return Message::new(&none, Vec::new());
    };
    let codec = Codec::of(file);
    let text = codec.decode(file);
    let reply = Editable {
        data: None,
        text: Some(Span(0, text.len() as u64)),
        codec,
    };
    Message::new(&reply, text.into_owned().into())
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Encode {
    has_bom: bool,
    line_ending: LineEnding,
}

impl Encode {
    pub fn run(&self, text: &[u8]) -> Result<Message, Error> {
        let codec = Codec {
            has_bom: self.has_bom,
            line_ending: self.line_ending,
        };
        let text = str::from_utf8(text).map_err(|_| bad_bytes())?;
        Ok(bytes_only(codec.encode(text)))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadEditable<'a> {
    #[serde(borrow)]
    cwd: Text<'a>,
    #[serde(borrow)]
    path: Text<'a>,
    path_rules: PathRules,
    limit: u64,
}

impl ReadEditable<'_> {
    pub fn run(&self) -> Result<Message, Error> {
        let file = editable::read(&self.cwd, &self.path, self.path_rules, self.limit)?;
        let (codec, text, behind) = decoded(&file);
        let reply = Editable {
            data: Some(Span(0, file.len() as u64)),
            text: Some(text),
            codec,
        };
        Ok(Message::new(
            &reply,
            (file + &behind.unwrap_or_default()).into(),
        ))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct WriteEditable<'a> {
    #[serde(borrow)]
    cwd: Text<'a>,
    #[serde(borrow)]
    path: Text<'a>,
    path_rules: PathRules,
    has_bom: bool,
    line_ending: LineEnding,
    #[serde(deserialize_with = "nullable")]
    base: Option<usize>,
}

impl WriteEditable<'_> {
    pub fn run(&self, bytes: &[u8]) -> Result<Message, Error> {
        let codec = Codec {
            has_bom: self.has_bom,
            line_ending: self.line_ending,
        };
        let parts = bytes.split_at_checked(self.base.unwrap_or(0));
        let (base, text) = parts.ok_or_else(|| Error::invalid_field("base"))?;
        let base = self.base.map(|_| base);
        let text = str::from_utf8(text).map_err(|_| bad_bytes())?;
        let written = editable::write(&self.cwd, &self.path, self.path_rules, codec, base, text)?;
        Ok(bytes_only(written))
    }
}
