//! The history of a file and the blame of its lines, handed on while git still looks for more.

use std::collections::HashMap;
use std::mem;
use std::time::{Duration, Instant};

use crate::base::ids::{Oid, is_object_id};
use crate::process::{CancelToken, FailureClass, GitCommand, GitError, LineSplitter, Source};
use crate::read::log::{CHUNK_ROWS, CHUNK_TEXT_BYTES, CommitChunk, MAX_RECORD, NameIds};
use crate::read::parse::{integer, only_line, split_once, time, words};

/// Hands on git's output in pieces that end with `delimiter`. A piece over `MAX_RECORD` comes as its start.
fn stream(
    mut git: GitCommand,
    arguments: &[&str],
    delimiter: u8,
    cancel: &CancelToken,
    mut piece: impl FnMut(&[u8]),
) -> Result<(), GitError> {
    git.args.extend(arguments.iter().map(Into::into));
    let mut pieces = LineSplitter::new(delimiter, MAX_RECORD);
    git.stream(cancel, |source, bytes| {
        if source == Source::Stdout {
            pieces.feed(source, bytes, |line| piece(line.bytes));
        }
    })?;
    pieces.finish(|line| piece(line.bytes));
    Ok(())
}

// MARK: - File history

/// Which history a read lists.
#[derive(Clone, Debug)]
pub struct HistoryQuery {
    /// From the root of the worktree; taken as it is, never as a pattern.
    pub path: String,
    /// HEAD without one.
    pub revision: Option<String>,
    /// Goes on with the old path below a rename. Slower: git cannot use its commit graph's path filters for it.
    pub follow: bool,
}

impl HistoryQuery {
    /// A commit is `\x1e<fields of the log, without the body>`; its files follow, each as `<status>` with a `\n` before
    /// the first one and `<path>`, two paths for a rename or copy. `--no-follow` keeps out the config's `log.follow`.
    fn arguments(&self) -> [&str; 14] {
        [
            "--literal-pathspecs",
            "log",
            "--no-show-signature",
            "--encoding=UTF-8",
            "-z",
            "--no-ext-diff",
            "--no-textconv",
            "--format=%x1e%H%x1f%P%x1f%at%x1f%ct%x1f%an%x1f%ae%x1f%cn%x1f%ce%x1f%s",
            "--name-status",
            if self.follow {
                "--follow"
            } else {
                "--no-follow"
            },
            "--end-of-options",
            self.revision.as_deref().unwrap_or("HEAD"),
            "--",
            &self.path,
        ]
    }
}

/// The next commits of a history, newest first.
#[derive(Default)]
pub struct HistoryPage {
    /// Without their bodies.
    pub commits: CommitChunk,
    /// For each commit, what it did to the file.
    pub files: Vec<HistoryFile>,
}

/// The file in one commit; of a folder the first file the commit changed.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct HistoryFile {
    pub path: Vec<u8>,
    /// Before this commit renamed or copied it.
    pub old_path: Option<Vec<u8>>,
    /// Git's letter, one of `AMDRCT`; `None` when git listed no file, as for a merge.
    pub status: Option<u8>,
}

/// Reads the history of a file and hands it to `publish` in pages: the first one once it has `first_page` commits or
/// `interval` has passed since the start, every other one when `interval` has passed since the one before, and what is
/// left at the end. A page has at least one commit and at most `CHUNK_ROWS`. The time is looked at as each commit is
/// complete, which is when git writes the next one.
pub fn read_history(
    git: GitCommand,
    query: &HistoryQuery,
    first_page: usize,
    interval: Duration,
    cancel: &CancelToken,
    publish: impl FnMut(HistoryPage),
) -> Result<(), GitError> {
    let mut parser = HistoryParser::new(&query.path, first_page, interval, publish);
    let arguments = query.arguments();
    stream(git, &arguments, 0, cancel, |token| parser.feed(token))?;
    parser.finish();
    Ok(())
}

/// Turns the output of `read_history`'s git into pages, one token up to a NUL at a time.
pub struct HistoryParser<F> {
    /// The most commits of the first page; `None` once that is out.
    first_page: Option<usize>,
    interval: Duration,
    /// When the last page went out, or the start.
    last: Instant,
    publish: F,
    page: HistoryPage,
    /// Of the files in `page`: a hostile path can be long, and commits without a file repeat it.
    path_bytes: usize,
    names: NameIds,
    /// The file's path in the next older commit.
    tracked: Vec<u8>,
    /// The file of the last commit in `page`, while its files can still come.
    open: Option<HistoryFile>,
    is_in_files: bool,
    /// A status whose paths are still coming, and those that came.
    status: Option<u8>,
    paths: Vec<Vec<u8>>,
}

impl<F: FnMut(HistoryPage)> HistoryParser<F> {
    /// The interval starts now.
    pub fn new(path: &str, first_page: usize, interval: Duration, publish: F) -> Self {
        Self {
            first_page: Some(first_page),
            interval,
            last: Instant::now(),
            publish,
            page: HistoryPage::default(),
            path_bytes: 0,
            names: NameIds::default(),
            tracked: path.into(),
            open: None,
            is_in_files: false,
            status: None,
            paths: Vec::new(),
        }
    }

    pub fn feed(&mut self, token: &[u8]) {
        // Before anything else: a path may start with `\x1e` too.
        if let Some(status) = self.status {
            self.paths.push(token.into());
            if self.paths.len() == if is_pair(status) { 2 } else { 1 } {
                self.end_file();
            }
        } else if let [0x1e, record @ ..] = token {
            self.end_commit();
            let before = self.page.commits.len();
            self.page.commits.push(record, &mut self.names);
            self.is_in_files = self.page.commits.len() > before;
            // A merge has no file, and keeps the path.
            self.open = self.is_in_files.then(|| HistoryFile {
                path: self.tracked.clone(),
                old_path: None,
                status: None,
            });
        } else {
            let status = token.iter().copied().find(|&byte| byte != b'\n');
            self.status = status.filter(|_| self.is_in_files);
            self.is_in_files = self.status.is_some();
        }
    }

    /// Hands on what is left once the output has ended.
    pub fn finish(mut self) {
        self.end_file();
        self.end_commit();
        if !self.page.files.is_empty() {
            self.publish_page();
        }
    }

    /// The first file of a commit gives its status and paths.
    fn end_file(&mut self) {
        let status = self.status.take();
        let mut paths = mem::take(&mut self.paths);
        if let (Some(status), Some(path)) = (status, paths.pop())
            && let Some(file) = &mut self.open
            && file.status.is_none()
        {
            *file = HistoryFile {
                path,
                old_path: paths.pop(),
                status: Some(status),
            };
        }
    }

    fn end_commit(&mut self) {
        let Some(file) = self.open.take() else {
            return;
        };
        self.tracked
            .clone_from(file.old_path.as_ref().unwrap_or(&file.path));
        self.path_bytes += file.path.len() + file.old_path.as_ref().map_or(0, Vec::len);
        self.page.files.push(file);
        let is_first_full = self
            .first_page
            .is_some_and(|rows| self.page.files.len() >= rows);
        if is_first_full
            || self.last.elapsed() >= self.interval
            || self.page.commits.is_full(CHUNK_ROWS, CHUNK_TEXT_BYTES)
            || self.path_bytes > CHUNK_TEXT_BYTES
        {
            self.publish_page();
        }
    }

    fn publish_page(&mut self) {
        self.names.clear();
        self.path_bytes = 0;
        (self.publish)(mem::take(&mut self.page));
        self.first_page = None;
        self.last = Instant::now();
    }
}

/// A rename or copy, which has two paths.
fn is_pair(status: u8) -> bool {
    matches!(status, b'R' | b'C')
}

// MARK: - Blame

/// A commit that lines come from.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct BlameCommit {
    /// All zeros for lines that are in no commit yet.
    pub hash: Oid,
    pub author: Vec<u8>,
    /// Unix seconds.
    pub author_time: i64,
    pub summary: Vec<u8>,
}

impl BlameCommit {
    fn new(hash: Oid) -> Self {
        Self {
            hash,
            author: Vec::new(),
            author_time: 0,
            summary: Vec::new(),
        }
    }

    /// Takes one of the lines git writes about a commit.
    fn read(&mut self, key: &[u8], value: &[u8]) {
        match key {
            b"author" => self.author = value.into(),
            b"author-time" => self.author_time = time(value).unwrap_or(0),
            b"summary" => self.summary = value.into(),
            _ => {}
        }
    }
}

/// Consecutive lines of the file that come from one commit. No line of a run, in the file or in the commit, has a number
/// over `i32::MAX`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct BlameRun {
    /// The number of its first line in the file, from 1.
    pub final_line: u32,
    /// The same in the commit.
    pub original_line: u32,
    pub count: u32,
    /// The place of the commit among those of all batches so far.
    pub commit: u32,
}

/// What git found since the batch before.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct BlameBatch {
    /// The commits that no run before this batch had, in the order of their first run.
    pub commits: Vec<BlameCommit>,
    /// In the order git finds them, which is not that of the lines.
    pub runs: Vec<BlameRun>,
}

/// The arguments of a blame. No `--end-of-options`: git 2.54 takes the `--` behind it for a path. `commit` is an object
/// id, so it cannot be an option.
fn blame_arguments<'a>(format: &'a str, path: &'a str, commit: Option<&'a str>) -> Vec<&'a str> {
    let mut arguments = vec!["blame", format, "--no-textconv"];
    arguments.extend(commit);
    arguments.extend(["--", path]);
    arguments
}

/// The commit that `revision` names. A failure does not say the revision, as `GitError` holds no argument.
fn resolve(git: GitCommand, revision: &str, cancel: &CancelToken) -> Result<String, GitError> {
    let revision = format!("{revision}^{{commit}}");
    let arguments = ["rev-parse", "--verify", "--end-of-options", &revision];
    let output = super::run(git, &arguments, cancel)?;
    let commit = str::from_utf8(only_line(&output)).unwrap_or_default();
    if is_object_id(commit) {
        return Ok(commit.into());
    }
    Err(GitError::Failed {
        class: FailureClass::Other,
        exit_code: 1,
        signal: None,
        stderr_tail: "Not a commit".into(),
    })
}

/// Blames the file `path`, from the root of the worktree, in `revision` or, without one, as it is in the worktree. The
/// lines go to `publish` as git finds them: each time a run is complete and `interval` has passed since the last batch or
/// the start, and what is left at the end. A batch has at least one run. `git` makes the command for each of up to two
/// git runs.
pub fn read_blame_batches(
    mut git: impl FnMut() -> GitCommand,
    path: &str,
    revision: Option<&str>,
    interval: Duration,
    cancel: &CancelToken,
    publish: impl FnMut(BlameBatch),
) -> Result<(), GitError> {
    let commit = revision.map(|revision| resolve(git(), revision, cancel));
    let commit = commit.transpose()?;
    let arguments = blame_arguments("--incremental", path, commit.as_deref());
    let mut parser = BlameParser::new(interval, publish);
    stream(git(), &arguments, b'\n', cancel, |line| parser.feed(line))?;
    parser.finish();
    Ok(())
}

/// Turns the output of `git blame --incremental` into batches, one line at a time.
pub struct BlameParser<F> {
    interval: Duration,
    /// When the last batch went out, or the start.
    last: Instant,
    publish: F,
    batch: BlameBatch,
    /// The place of every commit that has a run.
    places: HashMap<Oid, u32>,
    /// The run whose end has not come yet, and its commit.
    open: Option<(BlameRun, BlameCommit)>,
}

impl<F: FnMut(BlameBatch)> BlameParser<F> {
    /// The interval starts now.
    pub fn new(interval: Duration, publish: F) -> Self {
        Self {
            interval,
            last: Instant::now(),
            publish,
            batch: BlameBatch::default(),
            places: HashMap::new(),
            open: None,
        }
    }

    /// A run is `<hash> <original line> <final line> <count>`, then the lines about its commit, but only for the first run
    /// of that, and `filename <name>` as its end.
    pub fn feed(&mut self, line: &[u8]) {
        let Some((key, value)) = split_once(line, b' ') else {
            return;
        };
        match &mut self.open {
            // Only here, so that no text about a commit can start a run.
            None => self.open = open_run(key, value),
            Some(_) if key == b"filename" => self.end_run(),
            Some((_, commit)) => commit.read(key, value),
        }
    }

    /// Hands on what is left once the output has ended.
    pub fn finish(mut self) {
        if !self.batch.runs.is_empty() {
            self.publish_batch();
        }
    }

    fn end_run(&mut self) {
        let Some((mut run, commit)) = self.open.take() else {
            return;
        };
        let next = self.places.len() as u32;
        run.commit = *self.places.entry(commit.hash).or_insert(next);
        if run.commit == next {
            self.batch.commits.push(commit);
        }
        self.batch.runs.push(run);
        if self.last.elapsed() >= self.interval {
            self.publish_batch();
        }
    }

    fn publish_batch(&mut self) {
        (self.publish)(mem::take(&mut self.batch));
        self.last = Instant::now();
    }
}

fn open_run(hash: &[u8], numbers: &[u8]) -> Option<(BlameRun, BlameCommit)> {
    let hash = Oid::from_hex(hash)?;
    let numbers: Vec<_> = words(numbers, b' ').collect();
    let [original_line, final_line, count] = numbers[..] else {
        return None;
    };
    let run = BlameRun {
        final_line: line_number(final_line)?,
        original_line: line_number(original_line)?,
        count: line_number(count)?,
        commit: 0,
    };
    // The sum of two such numbers fits.
    let end = run.final_line.max(run.original_line) + run.count;
    (end <= MAX_LINE + 1).then(|| (run, BlameCommit::new(hash)))
}

/// Both apps keep line numbers in 32 bits.
const MAX_LINE: u32 = i32::MAX as u32;

fn line_number(text: &[u8]) -> Option<u32> {
    let number = u32::try_from(integer(text)?).ok()?;
    (number <= MAX_LINE).then_some(number)
}

/// A whole blame with the text of the lines.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Blame<'a> {
    pub commits: Vec<BlameCommit>,
    /// In the order of the file.
    pub lines: Vec<BlameLine<'a>>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct BlameLine<'a> {
    pub final_line: u32,
    pub original_line: u32,
    /// The place in `Blame::commits`.
    pub commit: u32,
    /// Without its `\n`.
    pub text: &'a [u8],
}

/// Runs `git blame --porcelain` for `parse_blame`, on the same file as `read_blame_batches`.
pub fn read_blame(
    mut git: impl FnMut() -> GitCommand,
    path: &str,
    revision: Option<&str>,
    cancel: &CancelToken,
) -> Result<Vec<u8>, GitError> {
    let commit = revision.map(|revision| resolve(git(), revision, cancel));
    let commit = commit.transpose()?;
    let arguments = blame_arguments("--porcelain", path, commit.as_deref());
    super::run(git(), &arguments, cancel)
}

/// Reads the output of `git blame --porcelain`, also one that is cut. A line is `<hash> <original line> <final line>`, the
/// lines about its commit the first time that shows up, and its text behind a tab.
pub fn parse_blame(output: &[u8]) -> Blame<'_> {
    let mut blame = Blame::default();
    let mut places = HashMap::new();
    let mut open: Option<BlameLine<'_>> = None;
    for line in words(output, b'\n') {
        if let [b'\t', text @ ..] = line {
            blame
                .lines
                .extend(open.take().map(|open| BlameLine { text, ..open }));
            continue;
        }
        let Some((key, value)) = split_once(line, b' ') else {
            continue;
        };
        if let Some(open) = open {
            blame.commits[open.commit as usize].read(key, value);
            continue;
        }
        let mut numbers = words(value, b' ').map(line_number);
        if let Some(hash) = Oid::from_hex(key)
            && let (Some(Some(original_line)), Some(Some(final_line))) =
                (numbers.next(), numbers.next())
        {
            let commit = *places.entry(hash).or_insert_with(|| {
                blame.commits.push(BlameCommit::new(hash));
                blame.commits.len() as u32 - 1
            });
            open = Some(BlameLine {
                final_line,
                original_line,
                commit,
                text: b"",
            });
        }
    }
    blame
}
