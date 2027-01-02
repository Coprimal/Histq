//! The undo journal: what each operation changed in a worktree, so that undo and redo can bring it back. It names git's
//! objects and holds no content.
//!
//! These types are its file in version 1, which the Swift and the C# apps read and write too, so no name here may
//! change. A field that is absent is left out and never null. Of a journal that is read only the form is right: its
//! texts, such as ids and paths, are untrusted.

pub mod file;
pub mod lost;
pub mod record;
pub mod stash;
pub mod step;

use std::fmt;
use std::hash::{BuildHasher, RandomState};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use serde::de::Error as _;
use serde::{Deserialize, Deserializer, Serialize, Serializer};

use crate::state::Uuid;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum Kind {
    Commit,
    Amend,
    Checkout,
    Reset,
    Merge,
    Rebase,
    CherryPick,
    Revert,
    Am,
    CreateBranch,
    DeleteBranch,
    RenameBranch,
    Discard,
    CreateTag,
    DeleteTag,
    Stage,
    Unstage,
    StashSave,
    StashDrop,
    StashApply,
    StashPop,
    Resolve,
}

/// How an operation moved the index and the files, which says how they go back.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum Mode {
    /// Only the index.
    Index,
    /// Both together, with the local changes carried along.
    Carry,
    /// As `Carry`, and it threw away the entry's `Content`.
    Discard,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum FileKind {
    Regular,
    Executable,
    Symlink,
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct Head {
    /// The full name of its branch; `None` when it is detached.
    #[serde(rename = "ref", skip_serializing_if = "Option::is_none")]
    pub reference: Option<String>,
    /// `None` on a branch without a commit.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub commit: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Upstream {
    pub remote: String,
    pub merge: String,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct RefValue {
    /// The full name of a local branch or a tag.
    pub name: String,
    /// `None` when there is no such ref. For an annotated tag its own id, not that of its commit.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub oid: Option<String>,
    /// Only of a branch that the operation creates, deletes or renames.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub upstream: Option<Upstream>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Snapshot {
    pub head: Head,
    /// Those the operation touches.
    pub refs: Vec<RefValue>,
    /// The index as a tree.
    pub index: String,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct UntrackedFile {
    pub path: String,
    pub blob: String,
    pub kind: FileKind,
    /// A link that leads to a folder, which Windows makes in another way. Only the Windows app writes it.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub directory: Option<bool>,
}

/// The files a discard threw away. All paths start at the top of the worktree.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Content {
    /// A stash commit of the tracked changes; `None` when there were none.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub stash: Option<String>,
    pub paths: Vec<String>,
    pub untracked: Vec<UntrackedFile>,
    /// The untracked files went too, and go again with a redo.
    pub removes_untracked: bool,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct StashRef {
    pub hash: String,
    /// As the stash list has it.
    pub message: String,
}

/// A path in the index and on the disk; `None` where it is not.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct PathState {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub index: Option<IndexEntry>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub file: Option<File>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct IndexEntry {
    pub mode: String,
    pub blob: String,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct File {
    /// Its bytes as they are on the disk; of a link, its target.
    pub blob: String,
    pub kind: FileKind,
    /// As in `UntrackedFile`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub directory: Option<bool>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct StashedPath {
    /// From the top of the worktree.
    pub path: String,
    pub before: PathState,
    pub after: PathState,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Entry {
    pub id: Uuid,
    pub kind: Kind,
    /// What the menu says after "Undo", for example `Commit "Fix login"`.
    pub title: String,
    pub date: Date,
    pub mode: Mode,
    /// Says nothing in an entry of a stash or a resolved file, as `after`: `paths` does.
    pub before: Snapshot,
    pub after: Snapshot,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub content: Option<Content>,
    /// The stash that was saved, dropped, applied or popped.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub stash: Option<StashRef>,
    /// Those that a stash touched, or the one that was resolved.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub paths: Option<Vec<StashedPath>>,
    /// Whether a pop dropped its stash.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub dropped: Option<bool>,
}

impl Entry {
    /// A new one of now, without its optional fields.
    fn new(kind: Kind, title: &str, mode: Mode, before: Snapshot, after: Snapshot) -> Self {
        Self {
            id: random_id(),
            kind,
            title: title.into(),
            date: Date::now(),
            mode,
            before,
            after,
            content: None,
            stash: None,
            paths: None,
            dropped: None,
        }
    }
}

/// No secret: it only has to be another one each time.
pub(super) fn random_id() -> Uuid {
    let [high, low] = [0; 2].map(|_| RandomState::new().hash_one(0));
    let mut bytes = (u128::from(high) << 64 | u128::from(low)).to_be_bytes();
    // Version 4, variant 1.
    bytes[6] = bytes[6] & 0x0F | 0x40;
    bytes[8] = bytes[8] & 0x3F | 0x80;
    Uuid(bytes)
}

/// An operation that stopped, for example at conflicts. It becomes an entry once it is done.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Pending {
    pub kind: Kind,
    pub title: String,
    pub mode: Mode,
    pub before: Snapshot,
    /// The operation that git had in progress then.
    pub operation: String,
}

/// Tells one stop of an operation from its next one, and from a later operation of the same kind.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct OperationKey {
    pub operation: String,
    /// The commit it stopped at; for `git am` the number of the patch.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub stop: Option<String>,
    /// The commit of HEAD.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub head: Option<String>,
}

/// The files that were resolved at one stop of an operation. Both lists are as in `State`.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Resolves {
    pub operation: OperationKey,
    pub undo: Vec<Entry>,
    pub redo: Vec<Entry>,
}

/// All that the file holds.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct State {
    pub version: Version,
    /// The last one is undone next.
    pub undo: Vec<Entry>,
    /// The last one is redone next.
    pub redo: Vec<Entry>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub pending: Option<Pending>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub resolves: Option<Resolves>,
}

/// The number 1. No other version is read.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(try_from = "i64", into = "i64")]
pub struct Version;

impl TryFrom<i64> for Version {
    type Error = &'static str;

    fn try_from(number: i64) -> Result<Self, Self::Error> {
        (number == 1).then_some(Self).ok_or("another version")
    }
}

impl From<Version> for i64 {
    fn from(_: Version) -> Self {
        1
    }
}

/// Whole seconds since 1970, of the years 1 to 9999. Written as `2026-12-29T10:11:12Z`, and read also with an offset
/// such as `+01:00`.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub struct Date(i64);

impl Date {
    const DAY: i64 = 24 * 60 * 60;
    const FIRST: i64 = -62_135_596_800;
    const LAST: i64 = 253_402_300_799;
    /// The largest offset, in minutes.
    const MAX_OFFSET: i64 = 14 * 60;

    /// What the clock says, cut to those years.
    pub fn now() -> Self {
        let seconds = |time: Duration| i64::try_from(time.as_secs()).unwrap_or(i64::MAX);
        let now = SystemTime::now().duration_since(UNIX_EPOCH);
        let now = now.map_or_else(|error| -seconds(error.duration()), seconds);
        Self(now.clamp(Self::FIRST, Self::LAST))
    }

    pub(crate) fn from_seconds(seconds: i64) -> Option<Self> {
        (Self::FIRST..=Self::LAST)
            .contains(&seconds)
            .then_some(Self(seconds))
    }

    pub(crate) fn parse(text: &str) -> Option<Self> {
        let (local, zone) = text.split_at_checked("2026-12-29T10:11:12".len())?;
        let number = |start, end| local.get(start..end)?.parse::<i64>().ok();
        let days = days_since_1970(number(0, 4)?, number(5, 7)?, number(8, 10)?);
        let minutes = number(11, 13)? * 60 + number(14, 16)?;
        let seconds = days * Self::DAY + minutes * 60 + number(17, 19)?;
        // Only a date that exists, in the right form, is written the same again.
        if Self(seconds).to_string().strip_suffix('Z') != Some(local) {
            return None;
        }
        Self::from_seconds(seconds - offset(zone)? * 60)
    }
}

/// In minutes.
fn offset(zone: &str) -> Option<i64> {
    if zone == "Z" {
        return Some(0);
    }
    let sign = zone.get(..1)?;
    let hours: i64 = zone.get(1..3)?.parse().ok()?;
    let minutes: i64 = zone.get(4..6)?.parse().ok()?;
    let offset = hours * 60 + minutes;
    let is_valid = (0..60).contains(&minutes)
        && (0..=Date::MAX_OFFSET).contains(&offset)
        && zone == format!("{sign}{hours:02}:{minutes:02}");
    match sign {
        "+" if is_valid => Some(offset),
        "-" if is_valid => Some(-offset),
        _ => None,
    }
}

/// Of a day in the calendar of today, also before it was in use. Years begin in March here, so that a leap day is the
/// last one, and an era has 400 of them.
fn days_since_1970(year: i64, month: i64, day: i64) -> i64 {
    let year = if month <= 2 { year - 1 } else { year };
    let (era, year) = (year.div_euclid(400), year.rem_euclid(400));
    let day_of_year = (153 * ((month + 9) % 12) + 2) / 5 + day - 1;
    era * DAYS_OF_ERA + year * 365 + year / 4 - year / 100 + day_of_year - DAYS_BEFORE_1970
}

/// The other way round: year, month and day.
fn date_of(days: i64) -> (i64, i64, i64) {
    let days = days + DAYS_BEFORE_1970;
    let (era, day) = (days.div_euclid(DAYS_OF_ERA), days.rem_euclid(DAYS_OF_ERA));
    let year = (day - day / 1460 + day / 36_524 - day / 146_096) / 365;
    let day = day - (year * 365 + year / 4 - year / 100);
    let month = (5 * day + 2) / 153;
    let day = day - (153 * month + 2) / 5 + 1;
    let month = if month < 10 { month + 3 } else { month - 9 };
    let year = era * 400 + year + i64::from(month <= 2);
    (year, month, day)
}

const DAYS_OF_ERA: i64 = 146_097;
/// Since March 1st of the year 0.
const DAYS_BEFORE_1970: i64 = 719_468;

impl fmt::Display for Date {
    fn fmt(&self, f: &mut fmt::Formatter) -> fmt::Result {
        let (year, month, day) = date_of(self.0.div_euclid(Self::DAY));
        let time = self.0.rem_euclid(Self::DAY);
        let (hour, minute, second) = (time / 3600, time / 60 % 60, time % 60);
        write!(
            f,
            "{year:04}-{month:02}-{day:02}T{hour:02}:{minute:02}:{second:02}Z"
        )
    }
}

impl Serialize for Date {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.collect_str(self)
    }
}

impl<'de> Deserialize<'de> for Date {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let text = String::deserialize(deserializer)?;
        Self::parse(&text).ok_or_else(|| D::Error::custom("not a date"))
    }
}
