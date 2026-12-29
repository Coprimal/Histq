//! The ops and calls on what else git tells about a repository, and the packed layouts they use. The header has all of
//! them.

use std::collections::BTreeMap;
use std::mem;
use std::time::Duration;

use histq_core::base::paths::PathRules;
use histq_core::git_env::listings::ListingError;
use histq_core::git_env::{Platform, nullable};
use histq_core::process::{CancelToken, GitCommand};
use histq_core::read::history::{self, BlameBatch, BlameCommit, HistoryPage, HistoryQuery};
use histq_core::read::refs::{self, Head, RefsOutput};
use histq_core::read::stats;
use histq_core::read::status::{self, StatusKind};
use histq_core::read::submodules::{self, Commit, Links, Reader, State};
use serde::{Deserialize, Serialize};

use crate::log::{Packer, RANGE_SIZE, pack_commits};
use crate::model::bytes_only;
use crate::process::Git;
use crate::text::Text;
use crate::{Error, Message, Op, Span};

// MARK: - Packing

/// For records whose texts are parts of git's `output`, none of them twice: together they are never longer than that.
fn packer(texts_at: usize, output: usize) -> Result<Packer, Error> {
    Packer::new(texts_at, texts_at + output)
}

impl Packer {
    fn number(&mut self, number: i64) {
        self.put(&number.to_le_bytes());
    }

    /// No text starts at 0, so that says that there is none.
    pub fn text_or_none(&mut self, text: Option<&[u8]>) {
        match text {
            Some(text) => self.text(text),
            None => self.numbers([0, 0]),
        }
    }

    /// The range of `part`, which lies in `text`, the last one added.
    fn part(&mut self, text: &[u8], part: &[u8]) {
        self.part_of(self.bytes.len() - text.len(), text, part);
    }

    /// The same for the `text` that was added at `at`.
    pub fn part_of(&mut self, at: usize, text: &[u8], part: &[u8]) {
        let offset = part.as_ptr().addr() - text.as_ptr().addr();
        self.numbers([(at + offset) as u32, part.len() as u32]);
    }
}

/// The first one is bit 0.
pub(crate) fn flags<const N: usize>(flags: [bool; N]) -> u32 {
    let flags = flags.into_iter().rev();
    flags.fold(0, |bits, flag| bits << 1 | u32::from(flag))
}

/// Runs `read` with a function that makes its commands.
pub(crate) fn run<T, E: Into<Error>>(
    git: Git,
    op: &Op,
    request: &Message,
    read: impl FnOnce(&mut dyn FnMut() -> GitCommand, &CancelToken) -> Result<T, E>,
) -> Result<T, Error> {
    git.refuse_all_but_log_options()?;
    git.run_with(op, request, |new_git| {
        read(new_git, op.cancel()).map_err(Into::into)
    })
}

// MARK: - Status, refs, reflog and stashes

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadAll {
    git: Git,
}

impl ReadAll {
    pub fn status(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let output = run(self.git, op, request, |git, cancel| {
            status::read_status(git(), cancel)
        })?;
        pack_status(&output)
    }

    pub fn refs(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let output = run(self.git, op, request, |git, cancel| {
            refs::read_refs(git, cancel)
        })?;
        pack_refs(&output)
    }

    pub fn reflog(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let output = run(self.git, op, request, |git, cancel| {
            refs::read_reflog(git(), cancel)
        })?;
        pack_reflog(&output)
    }

    pub fn stashes(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let output = run(self.git, op, request, |git, cancel| {
            refs::read_stashes(git(), cancel)
        })?;
        pack_stashes(&output)
    }
}

/// `STATUS`.
fn pack_status(output: &[u8]) -> Result<Message, Error> {
    const HEADER: usize = 2 * 8 + 3 * RANGE_SIZE + 8;
    const ENTRY_SIZE: usize = 8 + 2 * RANGE_SIZE + 8;
    let status = status::parse_status(output);
    let (branch, entries) = (status.branch, status.entries);
    let mut out = packer(HEADER + entries.len() * ENTRY_SIZE, output.len())?;
    out.number(branch.ahead.unwrap_or(0));
    out.number(branch.behind.unwrap_or(0));
    for text in [branch.commit, branch.name, branch.upstream] {
        out.text_or_none(text);
    }
    let is_known = flags([branch.ahead.is_some(), branch.behind.is_some()]);
    out.numbers([is_known, entries.len() as u32]);
    for entry in entries {
        let kind = match entry.kind {
            StatusKind::Ordinary => 0,
            StatusKind::Renamed => 1,
            StatusKind::Copied => 2,
            StatusKind::Unmerged => 3,
            StatusKind::Untracked => 4,
            StatusKind::Ignored => 5,
        };
        out.number(entry.similarity.unwrap_or(0));
        out.text(entry.path);
        out.text_or_none(entry.original_path);
        out.put(&[kind, entry.index, entry.worktree, 0]);
        out.numbers([flags([entry.is_submodule, entry.similarity.is_some()])]);
    }
    Ok(bytes_only(out.bytes))
}

/// `REFS`.
fn pack_refs(output: &RefsOutput) -> Result<Message, Error> {
    const HEADER: usize = 16 + 2 * RANGE_SIZE;
    const LOCAL_SIZE: usize = 3 * 8 + 4 * RANGE_SIZE + 8;
    const REMOTE_SIZE: usize = 8 + 4 * RANGE_SIZE + 8;
    const TAG_SIZE: usize = 4 * RANGE_SIZE + 4;
    let refs = refs::parse_refs(output);
    let (locals, remotes, tags) = (refs.local_branches, refs.remote_branches, refs.tags);
    let records = locals.len() * LOCAL_SIZE + remotes.len() * REMOTE_SIZE + tags.len() * TAG_SIZE;
    let texts = output.refs.len() + output.head_ref.len() + output.head_commit.len();
    let mut out = packer(HEADER + records, texts)?;
    let (kind, name, commit) = match refs.head {
        Head::Branch { name, commit } => (0, Some(name), Some(commit)),
        Head::Detached { commit } => (1, None, Some(commit)),
        Head::Unborn { name } => (2, Some(name), None),
    };
    let counts = [locals.len(), remotes.len(), tags.len()];
    out.numbers(counts.map(|count| count as u32));
    out.numbers([kind]);
    out.text_or_none(name);
    out.text_or_none(commit);
    for branch in locals {
        out.number(branch.ahead);
        out.number(branch.behind);
        out.number(branch.tip_time.unwrap_or(0));
        out.text(branch.ref_name);
        out.part(branch.ref_name, branch.name);
        out.text(branch.commit);
        out.text_or_none(branch.upstream);
        let is_known = branch.tip_time.is_some();
        let flags = flags([is_known, branch.is_upstream_gone, branch.is_head]);
        out.numbers([flags, 0]);
    }
    for branch in remotes {
        out.number(branch.tip_time.unwrap_or(0));
        out.text(branch.ref_name);
        out.part(branch.ref_name, branch.name);
        out.part(branch.ref_name, branch.remote);
        out.text(branch.commit);
        out.numbers([flags([branch.tip_time.is_some()]), 0]);
    }
    for tag in tags {
        out.text(tag.ref_name);
        out.part(tag.ref_name, tag.name);
        out.text(tag.target);
        match tag.commit {
            // It is the target itself.
            Some(commit) if !tag.is_annotated => out.part(tag.target, commit),
            commit => out.text_or_none(commit),
        }
        out.numbers([tag.is_annotated.into()]);
    }
    Ok(bytes_only(out.bytes))
}

/// The count of a list and a number, of which most lists have none.
pub(crate) const LIST_HEADER: usize = 8;

/// `REFLOG`.
fn pack_reflog(output: &[u8]) -> Result<Message, Error> {
    const ENTRY_SIZE: usize = 2 * 8 + 3 * RANGE_SIZE;
    let entries = refs::parse_reflog(output);
    let mut out = packer(LIST_HEADER + entries.len() * ENTRY_SIZE, output.len())?;
    out.numbers([entries.len() as u32, 0]);
    for entry in entries {
        out.number(entry.time);
        out.number(entry.index as i64);
        out.text(entry.hash);
        out.text(entry.action);
        out.text(entry.message);
    }
    Ok(bytes_only(out.bytes))
}

/// `STASHES`.
fn pack_stashes(output: &[u8]) -> Result<Message, Error> {
    const STASH_SIZE: usize = 8 + 4 * RANGE_SIZE;
    let stashes = refs::parse_stashes(output);
    let parents_at = LIST_HEADER + stashes.len() * STASH_SIZE;
    let parents = stashes.iter().map(|stash| stash.other_parents.len());
    let parents: usize = parents.sum();
    let mut out = packer(parents_at + parents * RANGE_SIZE, output.len())?;
    out.numbers([stashes.len() as u32, 0]);
    let mut parent_at = parents_at;
    for stash in &stashes {
        let parents = stash.other_parents.len();
        out.number(stash.time);
        out.text(stash.hash);
        out.text(stash.base);
        out.text(stash.message);
        out.numbers([parent_at as u32, parents as u32]);
        parent_at += parents * RANGE_SIZE;
    }
    for parent in stashes.iter().flat_map(|stash| &stash.other_parents) {
        out.text(parent);
    }
    Ok(bytes_only(out.bytes))
}

// MARK: - Worktrees

/// By which rules a path is refused.
#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "snake_case")]
enum Refuse {
    None,
    Posix,
    Windows,
}

impl From<Refuse> for Option<PathRules> {
    fn from(refuse: Refuse) -> Self {
        match refuse {
            Refuse::None => None,
            Refuse::Posix => Some(PathRules::Posix),
            Refuse::Windows => Some(PathRules::Windows),
        }
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadWorktrees {
    git: Git,
    refuse: Refuse,
}

impl ReadWorktrees {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let output = run(self.git, op, request, |git, cancel| {
            refs::read_worktrees(git(), cancel)
        })?;
        pack_worktrees(&output, self.refuse)
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ParseWorktrees {
    refuse: Refuse,
}

impl ParseWorktrees {
    pub fn run(&self, output: &[u8]) -> Result<Message, Error> {
        pack_worktrees(output, self.refuse)
    }
}

/// `WORKTREES`.
fn pack_worktrees(output: &[u8], refuse: Refuse) -> Result<Message, Error> {
    const WORKTREE_SIZE: usize = 5 * RANGE_SIZE + 4;
    let worktrees = refs::parse_worktrees(output, refuse.into());
    let (list, refused) = (worktrees.list, worktrees.refused);
    let mut out = packer(LIST_HEADER + list.len() * WORKTREE_SIZE, output.len())?;
    out.numbers([list.len() as u32, refused as u32]);
    for worktree in list {
        out.text(worktree.path);
        for text in [
            worktree.head,
            worktree.branch,
            worktree.lock_reason,
            worktree.prunable_reason,
        ] {
            out.text_or_none(text);
        }
        let flags = [worktree.is_detached, worktree.is_bare, worktree.is_main];
        out.numbers([self::flags(flags)]);
    }
    Ok(bytes_only(out.bytes))
}

// MARK: - Commit stats

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadCommitStats {
    git: Git,
    hashes: Vec<String>,
}

impl ReadCommitStats {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let output = run(self.git, op, request, |git, cancel| {
            stats::read_commit_stats(git(), &self.hashes, cancel)
        })?;
        pack_commit_stats(&output)
    }
}

/// `COMMIT_STATS`.
pub(crate) fn pack_commit_stats(output: &[u8]) -> Result<Message, Error> {
    const COMMIT_SIZE: usize = 2 * RANGE_SIZE + 4;
    const FILE_SIZE: usize = 2 * 8 + 2 * RANGE_SIZE + 8;
    let commits = stats::parse_commit_stats(output);
    let files_at = LIST_HEADER + commits.len() * COMMIT_SIZE;
    let files: usize = commits.iter().map(|commit| commit.files.len()).sum();
    let mut out = packer(files_at + files * FILE_SIZE, output.len())?;
    out.numbers([commits.len() as u32, files as u32]);
    let mut file_at = files_at;
    for commit in &commits {
        out.text(commit.hash);
        out.numbers([file_at as u32, commit.files.len() as u32]);
        out.numbers([commit.is_merge.into()]);
        file_at += commit.files.len() * FILE_SIZE;
    }
    for file in commits.iter().flat_map(|commit| &commit.files) {
        out.number(file.added.unwrap_or(0));
        out.number(file.deleted.unwrap_or(0));
        out.text(file.path);
        out.text_or_none(file.old_path);
        out.numbers([flags([file.added.is_none(), file.deleted.is_none()]), 0]);
    }
    Ok(bytes_only(out.bytes))
}

// MARK: - Items

/// The final message of an op whose items have everything.
#[derive(Serialize)]
pub(crate) struct Done {}

/// Sends items to the host. It runs on the thread that reads git's output, so a slow host slows git down.
struct Items<'a> {
    op: &'a Op,
    failure: Option<Error>,
}

impl<'a> Items<'a> {
    fn new(op: &'a Op) -> Self {
        Self { op, failure: None }
    }

    fn send<T: Serialize>(&mut self, pack: impl FnOnce() -> Result<(T, Vec<u8>), Error>) {
        if self.failure.is_some() || self.op.cancel().is_cancelled() {
            return;
        }
        match pack() {
            Ok((json, bytes)) => self.op.item(&json, &bytes),
            Err(error) => self.failure = Some(error),
        }
    }

    fn end(self) -> Result<Message, Error> {
        let done = Message::new(&Done {}, Vec::new());
        self.failure.map_or(Ok(done), Err)
    }
}

// MARK: - File history

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadHistory {
    git: Git,
    path: String,
    revision: Option<String>,
    #[serde(default)]
    follow: bool,
    page: usize,
    first_ms: u64,
}

#[derive(Serialize)]
struct HistoryItem {
    commits: usize,
    files: Span,
}

impl ReadHistory {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let query = HistoryQuery {
            path: self.path,
            revision: self.revision,
            follow: self.follow,
        };
        let interval = Duration::from_millis(self.first_ms);
        let mut items = Items::new(op);
        run(self.git, op, request, |git, cancel| {
            let send = |page| items.send(|| pack_history(&page));
            history::read_history(git(), &query, self.page, interval, cancel, send)
        })?;
        items.end()
    }
}

/// `COMMITS`, and `HISTORY_FILES` behind them.
fn pack_history(page: &HistoryPage) -> Result<(HistoryItem, Vec<u8>), Error> {
    const FILE_SIZE: usize = 2 * RANGE_SIZE + 4;
    let (commits, files) = (&page.commits, &page.files);
    let bytes = pack_commits(&[(commits, 0..commits.len())])?;
    let files_at = bytes.len();
    let texts = files
        .iter()
        .map(|file| file.path.len() + file.old_path.as_ref().map_or(0, Vec::len));
    let mut out = Packer::behind(bytes, files.len() * FILE_SIZE, texts.sum())?;
    for file in files {
        out.text(&file.path);
        out.text_or_none(file.old_path.as_deref());
        out.numbers([file.status.unwrap_or(0).into()]);
    }
    let item = HistoryItem {
        commits: commits.len(),
        files: Span(files_at as u64, (out.bytes.len() - files_at) as u64),
    };
    Ok((item, out.bytes))
}

// MARK: - Blame

/// How long lines wait for more.
const BLAME_INTERVAL: Duration = Duration::from_millis(100);

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct BlameFile {
    git: Git,
    path: String,
    revision: Option<String>,
}

#[derive(Serialize)]
struct BlameItem {
    runs: usize,
}

impl BlameFile {
    pub fn lines(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let (path, revision) = (&self.path, self.revision.as_deref());
        let mut items = Items::new(op);
        run(self.git, op, request, |git, cancel| {
            let send = |batch| items.send(|| pack_blame_runs(&batch));
            history::read_blame_batches(git, path, revision, BLAME_INTERVAL, cancel, send)
        })?;
        items.end()
    }

    pub fn read(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let (path, revision) = (&self.path, self.revision.as_deref());
        let output = run(self.git, op, request, |git, cancel| {
            history::read_blame(git, path, revision, cancel)
        })?;
        pack_blame(&output)
    }
}

const BLAME_COMMIT_SIZE: usize = 8 + 3 * RANGE_SIZE;

fn hex_len(commit: &BlameCommit) -> usize {
    commit.hash.as_bytes().len() * 2
}

/// `BLAME_COMMIT` for each.
fn put_blame_commits(out: &mut Packer, commits: &[BlameCommit]) {
    for commit in commits {
        out.number(commit.author_time);
        out.range(hex_len(commit));
        out.hex(&commit.hash);
        out.text(&commit.author);
        out.text(&commit.summary);
    }
}

/// `BLAME_RUNS`.
fn pack_blame_runs(batch: &BlameBatch) -> Result<(BlameItem, Vec<u8>), Error> {
    const RUN_SIZE: usize = 16;
    let (commits, runs) = (&batch.commits, &batch.runs);
    let texts = commits
        .iter()
        .map(|commit| hex_len(commit) + commit.author.len() + commit.summary.len());
    let records = commits.len() * BLAME_COMMIT_SIZE + runs.len() * RUN_SIZE;
    let texts_at = LIST_HEADER + records;
    let mut out = Packer::new(texts_at, texts_at + texts.sum::<usize>())?;
    out.numbers([commits.len() as u32, runs.len() as u32]);
    put_blame_commits(&mut out, commits);
    for run in runs {
        out.numbers([run.final_line, run.original_line, run.count, run.commit]);
    }
    Ok((BlameItem { runs: runs.len() }, out.bytes))
}

/// `BLAME`.
pub(crate) fn pack_blame(output: &[u8]) -> Result<Message, Error> {
    const LINE_SIZE: usize = 3 * 4 + RANGE_SIZE;
    let blame = history::parse_blame(output);
    let (commits, lines) = (blame.commits, blame.lines);
    let records = commits.len() * BLAME_COMMIT_SIZE + lines.len() * LINE_SIZE;
    let mut out = packer(LIST_HEADER + records, output.len())?;
    out.numbers([commits.len() as u32, lines.len() as u32]);
    put_blame_commits(&mut out, &commits);
    for line in lines {
        out.numbers([line.final_line, line.original_line, line.commit]);
        out.text(line.text);
    }
    Ok(bytes_only(out.bytes))
}

// MARK: - Submodules

/// Runs `read` with a reader whose gits have the options of `git`, and its environment as the base of theirs. It also
/// gets the folder of `git`.
fn read_submodules<T>(
    mut git: Git,
    platform: &Platform,
    links: Links,
    op: &Op,
    request: &Message,
    read: impl FnOnce(&mut Reader, &str) -> Result<T, ListingError>,
) -> Result<T, Error> {
    git.refuse_all_but_log_options()?;
    let (folder, base) = (git.cwd.clone(), mem::take(&mut git.env));
    git.run_with(op, request, |new_git| {
        let mut reader = Reader {
            new_git,
            cancel: op.cancel(),
            base,
            platform,
            links,
        };
        Ok(read(&mut reader, &folder)?)
    })
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ListSubmodules {
    /// Its environment is the base, as for the other three.
    git: Git,
    platform: Platform,
    links: Links,
}

#[derive(Serialize)]
struct Submodules {
    submodules: Vec<Submodule>,
}

#[derive(Serialize)]
struct Submodule {
    name: String,
    path: String,
    url: Option<String>,
    branch: Option<String>,
    recorded: String,
    state: &'static str,
    head: Option<String>,
    head_branch: Option<String>,
    changes: usize,
}

impl From<submodules::Submodule> for Submodule {
    fn from(submodule: submodules::Submodule) -> Self {
        let (state, head, head_branch) = match submodule.state {
            State::NotInitialized => ("not_initialized", None, None),
            State::NotCheckedOut => ("not_checked_out", None, None),
            State::CheckedOut { head, branch } => ("checked_out", Some(head), branch),
        };
        Self {
            name: submodule.name,
            path: submodule.path,
            url: submodule.url,
            branch: submodule.branch,
            recorded: submodule.recorded,
            state,
            head,
            head_branch,
            changes: submodule.changes,
        }
    }
}

impl ListSubmodules {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let read = |reader: &mut Reader, folder: &str| reader.list(folder);
        let list = read_submodules(self.git, &self.platform, self.links, op, request, read)?;
        let submodules = list.into_iter().map(Into::into).collect();
        Ok(Message::new(&Submodules { submodules }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct RecordedSubmodules {
    git: Git,
    platform: Platform,
    revision: String,
}

#[derive(Serialize)]
struct Recorded {
    recorded: BTreeMap<String, String>,
}

impl RecordedSubmodules {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let read = |reader: &mut Reader, folder: &str| reader.recorded(folder, &self.revision);
        // It looks into no checkout.
        let links = Links::Refuse;
        let recorded = read_submodules(self.git, &self.platform, links, op, request, read)?;
        let recorded = recorded.into_iter().collect();
        Ok(Message::new(&Recorded { recorded }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct SubmoduleChange {
    /// Its folder is the checkout.
    git: Git,
    platform: Platform,
    links: Links,
    #[serde(deserialize_with = "nullable")]
    from: Option<String>,
    to: String,
    limit: usize,
}

#[derive(Serialize)]
struct FoundChange {
    change: Option<Change>,
}

#[derive(Serialize)]
struct Change {
    ahead: i64,
    behind: i64,
    commits: Vec<SubmoduleCommit>,
}

#[derive(Serialize)]
struct SubmoduleCommit {
    hash: String,
    subject: String,
    author: String,
    time: i64,
    refs: Vec<String>,
    is_new: bool,
}

fn sent(commits: Vec<Commit>) -> Vec<SubmoduleCommit> {
    let commits = commits.into_iter().map(|commit| SubmoduleCommit {
        hash: commit.hash,
        subject: commit.subject,
        author: commit.author,
        time: commit.time,
        refs: commit.refs,
        is_new: commit.is_new,
    });
    commits.collect()
}

impl SubmoduleChange {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let read = |reader: &mut Reader, folder: &str| {
            reader.change(folder, self.from.as_deref(), &self.to, self.limit)
        };
        let change = read_submodules(self.git, &self.platform, self.links, op, request, read)?;
        let change = change.map(|change| Change {
            ahead: change.ahead,
            behind: change.behind,
            commits: sent(change.commits),
        });
        Ok(Message::new(&FoundChange { change }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct SubmoduleCommits {
    /// Its folder is the checkout.
    git: Git,
    platform: Platform,
    links: Links,
    hashes: Vec<String>,
}

#[derive(Serialize)]
struct FoundCommits {
    commits: Vec<SubmoduleCommit>,
}

impl SubmoduleCommits {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let hashes: Vec<_> = self.hashes.iter().map(String::as_str).collect();
        let read = |reader: &mut Reader, folder: &str| reader.commits(folder, &hashes);
        let commits = read_submodules(self.git, &self.platform, self.links, op, request, read)?;
        let commits = sent(commits);
        Ok(Message::new(&FoundCommits { commits }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct IsCheckout<'a> {
    #[serde(borrow)]
    folder: Text<'a>,
    #[serde(borrow)]
    parent: Text<'a>,
    links: Links,
    path_rules: PathRules,
}

#[derive(Serialize)]
struct Checkout {
    is_checkout: bool,
}

impl IsCheckout<'_> {
    pub fn run(&self) -> Message {
        let (links, rules) = (self.links, self.path_rules);
        let is_checkout = submodules::is_checkout(&self.folder, &self.parent, links, rules);
        Message::new(&Checkout { is_checkout }, Vec::new())
    }
}
