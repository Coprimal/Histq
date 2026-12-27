//! The commit graph: reads a repo's log through the core and shows it in a `Canvas`.

mod draw;

use std::path::{Path, PathBuf};
use std::time::Duration;

use gtk::gio;
use histq_core::graph::LaneColoring;
use histq_core::log_store::{LayoutInput, LogStore};
use histq_core::process::CancelToken;
use histq_core::read::log::{LogOrder, LogQuery};

pub use draw::GraphRows;

use crate::git;

/// The whole log of `repo`, and how long the core took. It is read on a thread of its own.
pub async fn load(repo: PathBuf) -> Result<(LogStore, Duration), String> {
    let read = gio::spawn_blocking(move || read(&repo));
    read.await.map_err(|_| "the reader panicked".to_owned())?
}

fn read(repo: &Path) -> Result<(LogStore, Duration), String> {
    let query = LogQuery {
        hidden: Vec::new(),
        solo: Vec::new(),
        also_from: Vec::new(),
        order: LogOrder::Date,
    };
    let layout = || {
        Ok::<_, ()>(LayoutInput {
            coloring: LaneColoring::Branch,
            pinned: Vec::new(),
            max_lanes: None,
            top: Vec::new(),
            hung: Vec::new(),
        })
    };
    let mut last = None;
    let publish = |store| last = Some(store);
    let git = git::command(repo, &[]);
    let timings = LogStore::read(git, &query, layout, &CancelToken::new(), publish)
        .map_err(|error| format!("{error:?}"))?;
    Ok((last.ok_or("no log")?, timings.total))
}
