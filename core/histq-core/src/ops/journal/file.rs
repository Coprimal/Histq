//! The file of the journal: how it is read, what it may hold, and that no recording loses what it held.

use std::error;
use std::fmt;
use std::fs::{self, File};
use std::io::{self, Read};
use std::path::Path;
use std::sync::{Mutex, PoisonError};

use serde::{Deserialize, Serialize};

use super::{Entry, OperationKey, Resolves, State};
use crate::git_env::nullable;
use crate::state::{OnLink, rename, retried, save_bytes};

/// Larger files are not read, whatever the limits say.
const MAX_BYTES: u64 = 256 * 1024 * 1024;

/// How much history is kept. The host chooses; `None` is without a limit.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Limits {
    /// The bytes of the file. It holds for a save: a larger file is still read.
    #[serde(deserialize_with = "nullable")]
    pub file: Option<u64>,
    /// The bytes of a new entry.
    #[serde(deserialize_with = "nullable")]
    pub entry: Option<u64>,
    /// The paths of a discard or a stash. Who collects them must stop there: nothing in this module counts them.
    #[serde(deserialize_with = "nullable")]
    pub content_paths: Option<usize>,
    /// The entries to undo, and those to undo of the resolved files.
    pub entries: usize,
}

#[derive(Debug)]
pub enum LoadError {
    /// The file is there, but the system does not let it be read.
    Unreadable(io::Error),
    /// It is no journal of version 1, or far too big.
    Undecodable,
}

impl fmt::Display for LoadError {
    fn fmt(&self, f: &mut fmt::Formatter) -> fmt::Result {
        match self {
            Self::Unreadable(error) => write!(f, "the undo history cannot be read: {error}"),
            Self::Undecodable => f.write_str("the undo history is damaged"),
        }
    }
}

impl error::Error for LoadError {}

/// An empty history when there is no file.
pub fn load(file: &Path, limits: Limits) -> Result<State, LoadError> {
    decoded(read(file), limits)
}

/// A link is followed, though a save replaces it: both apps do so.
fn read(file: &Path) -> io::Result<Vec<u8>> {
    let mut json = Vec::new();
    // On Windows others can rename and delete the file while it is open here: this is the default.
    let file = File::open(file)?;
    file.take(MAX_BYTES + 1).read_to_end(&mut json)?;
    Ok(json)
}

fn decoded(json: io::Result<Vec<u8>>, limits: Limits) -> Result<State, LoadError> {
    let json = match json {
        Ok(json) if json.len() as u64 <= MAX_BYTES => json,
        Ok(_) => return Err(LoadError::Undecodable),
        Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(State::default()),
        Err(error) => return Err(LoadError::Unreadable(error)),
    };
    // Serde does not check the text of keys it skips. Not through a map, as `state::decode` does: that takes far more
    // memory for a large file.
    let json = str::from_utf8(&json).map_err(|_| LoadError::Undecodable)?;
    let mut state: State = serde_json::from_str(json).map_err(|_| LoadError::Undecodable)?;
    keep_last(&mut state.undo, limits.entries);
    keep_last(&mut state.redo, limits.entries);
    Ok(state)
}

fn keep_last(entries: &mut Vec<Entry>, count: usize) {
    entries.drain(..entries.len().saturating_sub(count));
}

/// Writes the history. When it is over the limit for the file, or could not be read again, it first drops the oldest
/// entries to undo, then the oldest to redo, until it fits. When that is not enough, it fails and the file stays as it
/// was. With `has_new_entry` the last entry to undo is never dropped.
pub fn save(state: &mut State, file: &Path, limits: Limits, has_new_entry: bool) -> io::Result<()> {
    let limit = limits.file.unwrap_or(MAX_BYTES).min(MAX_BYTES);
    let mut json = serde_json::to_vec(state)?;
    while json.len() as u64 > limit {
        let mut excess = json.len() as u64 - limit;
        let undo = drop_oldest(&mut state.undo, has_new_entry.into(), &mut excess)?;
        let redo = drop_oldest(&mut state.redo, 0, &mut excess)?;
        if undo + redo == 0 {
            let error = "the undo history does not fit in its file";
            return Err(io::Error::new(io::ErrorKind::FileTooLarge, error));
        }
        json = serde_json::to_vec(state)?;
    }
    save_bytes(&json, file, OnLink::Replace)
}

/// Drops about `excess` bytes, but keeps the last `kept` entries. Gives how many are gone.
fn drop_oldest(entries: &mut Vec<Entry>, kept: usize, excess: &mut u64) -> io::Result<usize> {
    let mut count = 0;
    while *excess > 0 && count + kept < entries.len() {
        // With its comma, which the last one does not have.
        *excess = excess.saturating_sub(size(&entries[count])? + 1);
        count += 1;
    }
    entries.drain(..count);
    Ok(count)
}

fn size(value: &impl Serialize) -> serde_json::Result<u64> {
    Ok(serde_json::to_vec(value)?.len() as u64)
}

/// Adds what was just done, so there is nothing to redo any more. Unless `keeps_pending`, it also ends the operation
/// that had stopped. Gives `false` and changes nothing when the entry is over its limit.
pub fn append(state: &mut State, entry: Entry, limits: Limits, keeps_pending: bool) -> bool {
    if !fits(&entry, limits) {
        return false;
    }
    state.undo.push(entry);
    keep_last(&mut state.undo, limits.entries);
    state.redo.clear();
    if !keeps_pending {
        state.pending = None;
    }
    true
}

/// Adds a resolved file of `operation`, and forgets those of any other. All else stays. Gives `false` as `append`.
pub fn append_resolve(
    state: &mut State,
    operation: OperationKey,
    entry: Entry,
    limits: Limits,
) -> bool {
    if !fits(&entry, limits) {
        return false;
    }
    let known = state.resolves.take();
    let known = known.filter(|resolves| resolves.operation == operation);
    let mut undo = known.map(|resolves| resolves.undo).unwrap_or_default();
    undo.push(entry);
    keep_last(&mut undo, limits.entries);
    state.resolves = Some(Resolves {
        operation,
        undo,
        redo: Vec::new(),
    });
    true
}

pub(super) fn fits(entry: &Entry, limits: Limits) -> bool {
    let is_within = |limit| size(entry).is_ok_and(|size| size <= limit);
    limits.entry.is_none_or(is_within)
}

/// What a recording changed.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Change {
    /// Nothing, so the file is not written.
    Nothing,
    /// The last entry to undo is new.
    NewEntry,
    Other,
}

/// Loads the history for `change` and saves it, while no other recording of this process does so. Gives whether the
/// file was written.
///
/// A file that cannot be decoded is kept beside the new one. When there is one already, the first stays: it has the
/// history from before the trouble began. A file that the system does not let be read stays as it is, and nothing is
/// recorded.
pub fn update(
    file: &Path,
    limits: Limits,
    change: impl FnOnce(&mut State) -> Change,
) -> io::Result<bool> {
    static RECORDING: Mutex<()> = Mutex::new(());
    let _recording = RECORDING.lock().unwrap_or_else(PoisonError::into_inner);

    let json = retried(
        || read(file),
        |error| error.kind() != io::ErrorKind::NotFound,
    );
    let (mut state, is_damaged) = match decoded(json, limits) {
        Ok(state) => (state, false),
        Err(LoadError::Undecodable) => (State::default(), true),
        Err(LoadError::Unreadable(error)) => return Err(error),
    };
    let change = change(&mut state);
    if change == Change::Nothing {
        return Ok(false);
    }
    if is_damaged {
        keep_aside(file)?;
    }
    save(&mut state, file, limits, change == Change::NewEntry)?;
    Ok(true)
}

fn keep_aside(file: &Path) -> io::Result<()> {
    let kept = file.with_added_extension("unreadable");
    match fs::symlink_metadata(&kept) {
        Err(error) if error.kind() == io::ErrorKind::NotFound => rename(file, &kept),
        Err(error) => Err(error),
        Ok(_) => Ok(()),
    }
}
