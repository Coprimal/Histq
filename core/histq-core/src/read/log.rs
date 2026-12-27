//! The commit log: git's arguments, the commits in chunks, and what is new since an earlier read.

use std::borrow::Cow;
use std::collections::{HashMap, HashSet};

use unicode_segmentation::GraphemeCursor;

use crate::base::ids::Oid;
use crate::graph::reach::History;
use crate::process::{CancelToken, GitCommand, GitError, Source};

/// The most commits in a chunk. Also keeps its name ids (at most four per commit) within a `u16`.
pub const CHUNK_ROWS: usize = 8192;
/// A chunk with this much text ends early, so its `u32` offsets cannot overflow with a record of `MAX_RECORD` on top
/// (which grows to three times its size when every byte is invalid UTF-8).
const CHUNK_TEXT_BYTES: usize = 64 << 20;
/// A longer record is no commit to show; it is dropped.
const MAX_RECORD: usize = 1 << 30;

/// The order of the log's commits; both list every commit above its parents.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LogOrder {
    /// Newest committer date first, so the branches interleave.
    Date,
    /// A line of history is listed whole before the next.
    Branch,
}

/// Which history a read lists.
#[derive(Clone, Debug)]
pub struct LogQuery {
    /// Full names of the branches, remote branches and tags whose own commits are left out.
    pub hidden: Vec<String>,
    /// Full names of branches and remote branches. With one, only these and HEAD are read.
    pub solo: Vec<String>,
    /// Hashes whose history is read too, e.g. the bases of stashes, which no branch may hold any more.
    pub also_from: Vec<String>,
    pub order: LogOrder,
}

impl LogQuery {
    /// The `git log` command, without the caller's own arguments. `--exclude` comes before `--all`, which it applies to:
    /// stash internals, notes, prefetched refs and a remote's HEAD never become rows (that HEAD would bring a hidden
    /// branch back). `-z` ends every record with NUL, which git cannot emit inside a name or message in UTF-8, so no
    /// commit text can start a record. The fields are separated by `\x1f`, which git does not escape: the fixed-format
    /// fields come first and the body last, so a stray `\x1f` cannot shift the hash, parents or dates.
    ///
    /// Two options keep a repository's own config out, whatever environment the caller sends: `log.showSignature` would
    /// run its `gpg.program`, and an `i18n.logOutputEncoding` such as UTF-16 would put NULs inside the records.
    ///
    /// What is no full ref name or no hash is left out. A soloed ref takes the place of `--all`; HEAD comes with it, for
    /// the base of the WIP row, and the last `--` keeps a file named HEAD from being read as a path.
    pub fn arguments(&self) -> Vec<String> {
        let mut arguments: Vec<String> = [
            "log",
            "--no-show-signature",
            "--encoding=UTF-8",
            "-z",
            "--exclude=refs/stash",
            "--exclude=refs/notes/*",
            "--exclude=refs/prefetch/*",
            "--exclude=refs/remotes/*/HEAD",
        ]
        .map(Into::into)
        .into();
        let prefixes = ["refs/heads/", "refs/remotes/", "refs/tags/"];
        let hidden = self.hidden.iter().filter(|name| is_ref(name, &prefixes));
        arguments.extend(hidden.map(|name| format!("--exclude={name}")));
        let solo = self.solo.iter().filter(|name| is_ref(name, &prefixes[..2]));
        let solo: Vec<_> = solo.cloned().collect();
        if solo.is_empty() {
            arguments.push("--all".into());
        }
        let order = match self.order {
            LogOrder::Date => "--date-order",
            LogOrder::Branch => "--topo-order",
        };
        let format = "--format=%H%x1f%P%x1f%at%x1f%ct%x1f%an%x1f%ae%x1f%cn%x1f%ce%x1f%s%x1f%b";
        arguments.extend([order, format].map(Into::into));
        let revisions = self.also_from.iter().filter(|hash| is_hex(hash)).cloned();
        if solo.is_empty() {
            arguments.extend(revisions);
        } else {
            arguments.push("--end-of-options".into());
            arguments.extend(solo);
            arguments.push("HEAD".into());
            arguments.extend(revisions);
            arguments.push("--".into());
        }
        arguments
    }
}

fn is_hex(text: &str) -> bool {
    !text.is_empty() && text.bytes().all(|byte| byte.is_ascii_hexdigit())
}

/// `name` starts with one of `prefixes` and git accepts it (`git check-ref-format`); a remote's branch has the remote
/// before it, and the name after the prefix is no option.
fn is_ref(name: &str, prefixes: &[&str]) -> bool {
    let Some(prefix) = prefixes.iter().find(|prefix| name.starts_with(**prefix)) else {
        return false;
    };
    // As in Swift, a combining character makes another character of the prefix's `/`.
    let mut end = GraphemeCursor::new(prefix.len(), name.len(), true);
    if end.is_boundary(name, 0) != Ok(true) {
        return false;
    }
    let rest = &name[prefix.len()..];
    let is_forbidden = |byte: u8| byte < 0x20 || byte == 0x7f || b" ~^:?*[\\".contains(&byte);
    !rest.starts_with('-')
        && !rest.ends_with('.')
        && !rest.bytes().any(is_forbidden)
        && !rest.contains("..")
        && !rest.contains("@{")
        && (*prefix != "refs/remotes/" || rest.contains('/'))
        && rest
            .split('/')
            .all(|part| !part.is_empty() && !part.starts_with('.') && !part.ends_with(".lock"))
}

/// One commit. The texts come from the repository and are untrusted.
#[derive(Clone, Copy)]
pub struct Commit<'a> {
    commits: &'a CommitChunk,
    at: usize,
}

impl<'a> Commit<'a> {
    pub fn hash(&self) -> Oid {
        self.commits.hash(self.at)
    }

    /// First parent first; more than one for a merge.
    pub fn parents(&self) -> impl ExactSizeIterator<Item = Oid> + use<'a> {
        self.commits.parents(self.at)
    }

    /// Unix seconds.
    pub fn author_time(&self) -> i64 {
        self.commits.times[self.at][0]
    }

    /// Unix seconds.
    pub fn committer_time(&self) -> i64 {
        self.commits.times[self.at][1]
    }

    pub fn author_name(&self) -> &'a str {
        self.commits.name(self.at, 0)
    }

    pub fn author_email(&self) -> &'a str {
        self.commits.name(self.at, 1)
    }

    pub fn committer_name(&self) -> &'a str {
        self.commits.name(self.at, 2)
    }

    pub fn committer_email(&self) -> &'a str {
        self.commits.name(self.at, 3)
    }

    pub fn subject(&self) -> &'a str {
        let [subject, _] = self.commits.text_ends[self.at];
        &self.commits.text[self.commits.text_start(self.at)..subject as usize]
    }

    /// Without its final newlines.
    pub fn body(&self) -> &'a str {
        let [subject, body] = self.commits.text_ends[self.at];
        &self.commits.text[subject as usize..body as usize]
    }

    /// Author name and email, committer name and email, as indices into `CommitChunk::names`.
    pub fn people(&self) -> [u16; 4] {
        self.commits.people[self.at]
    }

    /// At least what it adds to `CommitChunk::text_bytes`.
    fn text_bytes(&self) -> usize {
        let names = (0..4).map(|field| self.commits.name(self.at, field).len());
        let parents = self.parents().len() * self.commits.hash_len;
        self.subject().len() + self.body().len() + parents + names.sum::<usize>()
    }
}

// MARK: - Chunks

/// The commits of consecutive rows, one entry per commit in each list.
#[derive(Default)]
pub struct CommitChunk {
    /// Bytes per hash: 20 or 32.
    hash_len: usize,
    hashes: Vec<u8>,
    /// The parents' hashes of all commits, and where each commit's end in it, in hashes.
    parents: Vec<u8>,
    parent_ends: Vec<u32>,
    /// Author and committer, Unix seconds.
    times: Vec<[i64; 2]>,
    /// Author name and email, committer name and email, as indices into `name_ends`.
    people: Vec<[u16; 4]>,
    /// The different names and emails of this chunk, one after another, and where each ends.
    names: String,
    name_ends: Vec<u32>,
    /// Every subject followed by its body, and where each of the two ends.
    text: String,
    text_ends: Vec<[u32; 2]>,
}

/// Where a list with one end per entry has entry `at`.
fn start(ends: &[u32], at: usize) -> usize {
    if at == 0 { 0 } else { ends[at - 1] as usize }
}

impl CommitChunk {
    pub fn len(&self) -> usize {
        self.times.len()
    }

    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    pub fn commits(&self) -> impl ExactSizeIterator<Item = Commit<'_>> {
        (0..self.len()).map(|at| self.commit(at))
    }

    /// The different names and emails of these commits; `Commit::people` has their indices.
    pub fn names(&self) -> impl ExactSizeIterator<Item = &str> {
        (0..self.name_ends.len()).map(|id| self.name_at(id as u16))
    }

    pub(crate) fn commit(&self, at: usize) -> Commit<'_> {
        Commit { commits: self, at }
    }

    pub(crate) fn hash(&self, at: usize) -> Oid {
        Oid::from_raw(&self.hashes[at * self.hash_len..][..self.hash_len])
    }

    pub(crate) fn parents(&self, at: usize) -> impl ExactSizeIterator<Item = Oid> + use<'_> {
        let from = start(&self.parent_ends, at) * self.hash_len;
        let to = self.parent_ends[at] as usize * self.hash_len;
        // `max`: a chunk without commits has no hash length.
        self.parents[from..to]
            .chunks_exact(self.hash_len.max(1))
            .map(Oid::from_raw)
    }

    /// The number of parents of all commits.
    pub(crate) fn parent_count(&self) -> usize {
        self.parent_ends.last().map_or(0, |&end| end as usize)
    }

    fn name(&self, at: usize, field: usize) -> &str {
        self.name_at(self.people[at][field])
    }

    fn name_at(&self, id: u16) -> &str {
        let id = usize::from(id);
        &self.names[start(&self.name_ends, id)..self.name_ends[id] as usize]
    }

    fn text_start(&self, at: usize) -> usize {
        if at == 0 {
            0
        } else {
            self.text_ends[at - 1][1] as usize
        }
    }

    /// Adds the commit of a record; a record without a hash, parents and both dates is none. The body takes everything
    /// after the ninth separator, so a stray one in a name, email or subject only misplaces text.
    fn push(&mut self, record: &[u8], names: &mut NameIds) {
        if record.len() > MAX_RECORD {
            return;
        }
        let record: Cow<str> = String::from_utf8_lossy(record);
        let mut fields = record.splitn(10, '\u{1f}');
        let mut field = || fields.next();
        let (Some(hash), Some(parents), Some(author_time), Some(committer_time)) =
            (field(), field(), field(), field())
        else {
            return;
        };
        let (Some(hash), Some(author_time), Some(committer_time)) = (
            Oid::from_hex(hash.as_bytes()),
            parse_time(author_time),
            parse_time(committer_time),
        ) else {
            return;
        };
        if self.is_empty() {
            self.hash_len = hash.as_bytes().len();
        }
        // A repository has hashes of one length.
        if hash.as_bytes().len() != self.hash_len {
            return;
        }
        let parents_before = self.parents.len();
        for parent in parents.split(' ').filter(|parent| !parent.is_empty()) {
            match Oid::from_hex(parent.as_bytes()) {
                Some(parent) if parent.as_bytes().len() == self.hash_len => {
                    self.parents.extend_from_slice(parent.as_bytes());
                }
                _ => {
                    self.parents.truncate(parents_before);
                    return;
                }
            }
        }
        self.hashes.extend_from_slice(hash.as_bytes());
        self.parent_ends
            .push((self.parents.len() / self.hash_len) as u32);
        self.times.push([author_time, committer_time]);
        let people = [(); 4].map(|()| field().unwrap_or(""));
        let subject = field().unwrap_or("");
        self.push_text(people, subject, trim_body(field().unwrap_or("")), names);
    }

    /// Adds a commit of another chunk of the same repository.
    fn push_commit(&mut self, commit: Commit<'_>, names: &mut NameIds) {
        self.hash_len = commit.commits.hash_len;
        self.hashes.extend_from_slice(commit.hash().as_bytes());
        for parent in commit.parents() {
            self.parents.extend_from_slice(parent.as_bytes());
        }
        self.parent_ends
            .push((self.parents.len() / self.hash_len) as u32);
        self.times.push(commit.commits.times[commit.at]);
        let people = [0, 1, 2, 3].map(|field| commit.commits.name(commit.at, field));
        self.push_text(people, commit.subject(), commit.body(), names);
    }

    fn push_text(&mut self, people: [&str; 4], subject: &str, body: &str, names: &mut NameIds) {
        let mut ids = [0; 4];
        for (column, name) in people.into_iter().enumerate() {
            // Most commits have the author as committer, or the people of the commit before.
            let before = self.people.last().map(|before| before[column]);
            let same = (column >= 2).then(|| ids[column - 2]);
            ids[column] = same
                .into_iter()
                .chain(before)
                .find(|&id| self.name_at(id) == name)
                .unwrap_or_else(|| self.name_id(name, names));
        }
        self.people.push(ids);
        self.text.push_str(subject);
        let subject_end = self.text.len() as u32;
        self.text.push_str(body);
        self.text_ends.push([subject_end, self.text.len() as u32]);
    }

    fn name_id(&mut self, name: &str, ids: &mut NameIds) -> u16 {
        if let Some(&id) = ids.get(name) {
            return id;
        }
        let id = self.name_ends.len() as u16;
        self.names.push_str(name);
        self.name_ends.push(self.names.len() as u32);
        ids.insert(name.into(), id);
        id
    }

    fn is_full(&self, rows: usize, text_bytes: usize) -> bool {
        self.len() >= rows || self.text_bytes() > text_bytes
    }

    fn text_bytes(&self) -> usize {
        self.text.len() + self.names.len() + self.parents.len()
    }

    fn shrink(&mut self) {
        self.hashes.shrink_to_fit();
        self.parents.shrink_to_fit();
        self.parent_ends.shrink_to_fit();
        self.times.shrink_to_fit();
        self.people.shrink_to_fit();
        self.names.shrink_to_fit();
        self.name_ends.shrink_to_fit();
        self.text.shrink_to_fit();
        self.text_ends.shrink_to_fit();
    }
}

/// The ids of a chunk's names while it is filled.
type NameIds = HashMap<Box<str>, u16>;

/// A Unix time as git prints it. One that does not fit is cut to the range, never an error.
fn parse_time(text: &str) -> Option<i64> {
    let (sign, digits) = match text.strip_prefix('-') {
        Some(digits) => (-1, digits),
        None => (1, text),
    };
    if digits.is_empty() || !digits.bytes().all(|digit| digit.is_ascii_digit()) {
        return None;
    }
    Some(sign * digits.parse().unwrap_or(i64::MAX))
}

/// Without the final newlines, up to a CRLF: Swift, whose rule this is, reads that as one character.
fn trim_body(mut body: &str) -> &str {
    while let Some(rest) = body.strip_suffix('\n') {
        if rest.ends_with('\r') {
            break;
        }
        body = rest;
    }
    body
}

// MARK: - Reading

/// Runs `git log` for `query` (the `args` of `git` come first, e.g. `-c` options) and hands its commits to `publish` as
/// git writes them: the first `first_rows` early, then up to `CHUNK_ROWS` at a time. For a caller that keeps the commits
/// itself: they are not indexed or laid out.
pub fn read_commits(
    git: GitCommand,
    query: &LogQuery,
    first_rows: usize,
    cancel: &CancelToken,
    mut publish: impl FnMut(CommitChunk),
) -> Result<(), GitError> {
    let last = parse_log(git, query.arguments(), first_rows, cancel, &mut publish)?;
    if !last.is_empty() {
        publish(last);
    }
    Ok(())
}

/// Hands every full chunk to `full` while git runs, and returns the last one, which may be empty.
pub(crate) fn parse_log(
    mut git: GitCommand,
    arguments: Vec<String>,
    first_rows: usize,
    cancel: &CancelToken,
    full: impl FnMut(CommitChunk),
) -> Result<CommitChunk, GitError> {
    git.args.extend(arguments.into_iter().map(Into::into));
    let mut parser = Parser {
        pending: Vec::new(),
        chunk: CommitChunk::default(),
        names: NameIds::default(),
        chunk_rows: first_rows.clamp(1, CHUNK_ROWS),
        full,
    };
    git.stream(cancel, |source, bytes| {
        if source == Source::Stdout {
            parser.feed(bytes);
        }
    })?;
    Ok(parser.finish())
}

/// Turns git's output into chunks of commits.
struct Parser<F> {
    /// The start of a record whose end has not come yet.
    pending: Vec<u8>,
    /// The chunk being filled, and its names.
    chunk: CommitChunk,
    names: NameIds,
    /// The most rows of the chunk being filled.
    chunk_rows: usize,
    full: F,
}

impl<F: FnMut(CommitChunk)> Parser<F> {
    fn feed(&mut self, mut bytes: &[u8]) {
        while let Some(end) = bytes.iter().position(|&byte| byte == 0) {
            if self.pending.is_empty() {
                self.record(&bytes[..end]);
            } else {
                let mut record = std::mem::take(&mut self.pending);
                record.extend_from_slice(&bytes[..end]);
                self.record(&record);
                record.clear();
                self.pending = record;
            }
            bytes = &bytes[end + 1..];
        }
        // A record that is too long is dropped, so its rest need not be kept.
        if self.pending.len() <= MAX_RECORD {
            self.pending.extend_from_slice(bytes);
        }
    }

    fn record(&mut self, record: &[u8]) {
        self.chunk.push(record, &mut self.names);
        if self.chunk.is_full(self.chunk_rows, CHUNK_TEXT_BYTES) {
            self.chunk_rows = CHUNK_ROWS;
            let chunk = self.take_chunk();
            (self.full)(chunk);
        }
    }

    fn take_chunk(&mut self) -> CommitChunk {
        let mut chunk = std::mem::take(&mut self.chunk);
        self.names.clear();
        chunk.shrink();
        chunk
    }

    fn finish(mut self) -> CommitChunk {
        let last = std::mem::take(&mut self.pending);
        self.chunk.push(&last, &mut self.names);
        self.take_chunk()
    }
}

/// Copies commits of one repository into as few chunks as they need, all of about the same length: one that grows by a few
/// commits again and again is then split rarely, and never into a full and a tiny one.
pub(crate) fn chunks_of(commits: &[Commit<'_>]) -> Vec<CommitChunk> {
    let text_bytes: usize = commits.iter().map(Commit::text_bytes).sum();
    let count = commits.len().div_ceil(CHUNK_ROWS);
    let count = count.max(text_bytes.div_ceil(CHUNK_TEXT_BYTES)).max(1);
    let (rows, text_bytes) = (commits.len().div_ceil(count), text_bytes.div_ceil(count));
    let mut chunks = Vec::with_capacity(count);
    let (mut chunk, mut names) = (CommitChunk::default(), NameIds::default());
    for &commit in commits {
        chunk.push_commit(commit, &mut names);
        if chunk.is_full(rows, text_bytes) {
            names.clear();
            chunk.shrink();
            chunks.push(std::mem::take(&mut chunk));
        }
    }
    if !chunk.is_empty() {
        chunk.shrink();
        chunks.push(chunk);
    }
    chunks
}

// MARK: - New commits

/// The commits a read of `query` would list now that a read whose tips were `previous_tips` did not, in git's order,
/// children before parents. False when nothing proves that they are the whole difference, so that the caller reads the
/// whole log; then nothing was published. That is so without a tip or with one that is no hash, for a soloed read, with a
/// replace ref (it can give an old commit other parents), or when the refs and `also_from` no longer reach an old commit
/// (a branch deleted, a reset, a stash dropped, a ref hidden since).
///
/// `git` makes the command for each of up to three git runs, with the arguments to come first. The previous read must
/// have had the same `hidden` and `order`. A shallow repository or one with a graft file is the caller's to check: old
/// commits can have got other parents there.
pub fn new_commits(
    mut git: impl FnMut() -> GitCommand,
    query: &LogQuery,
    previous_tips: &[String],
    cancel: &CancelToken,
    mut publish: impl FnMut(CommitChunk),
) -> Result<bool, GitError> {
    let is_known = !previous_tips.is_empty() && previous_tips.iter().all(|tip| is_hex(tip));
    if !is_known || !query.solo.is_empty() {
        return Ok(false);
    }
    let mut run = |arguments: Vec<String>, stdin: Option<Vec<u8>>| -> Result<String, GitError> {
        let mut git = git();
        git.args.extend(arguments.into_iter().map(Into::into));
        git.stdin = stdin;
        let output = git.run(cancel)?;
        Ok(String::from_utf8_lossy(&output.stdout).trim().into())
    };
    let revisions = |mark: &str| -> Vec<u8> {
        let lines = previous_tips.iter().map(|tip| format!("{mark}{tip}\n"));
        lines.collect::<String>().into()
    };

    let replaced = "for-each-ref --count=1 --format=%(refname) refs/replace/";
    if !run(replaced.split(' ').map(Into::into).collect(), None)?.is_empty() {
        return Ok(false);
    }
    // Git reads the revisions on stdin as given, whatever `--not` says: the old tips count, the refs do not.
    let mut unreachable: Vec<String> = ["rev-list", "--count", "--stdin", "--not"]
        .map(Into::into)
        .into();
    let log = query.arguments();
    let excludes = log
        .iter()
        .filter(|argument| argument.starts_with("--exclude="));
    unreachable.extend(excludes.cloned());
    unreachable.push("--all".into());
    unreachable.extend(query.also_from.iter().filter(|hash| is_hex(hash)).cloned());
    if run(unreachable, Some(revisions("")))? != "0" {
        return Ok(false);
    }
    let mut git = git();
    git.stdin = Some(revisions("^"));
    let mut log = log;
    log.push("--stdin".into());
    let last = parse_log(git, log, CHUNK_ROWS, cancel, &mut publish)?;
    if !last.is_empty() {
        publish(last);
    }
    Ok(true)
}

/// The commits that no other one has as a parent, in their order: a read from them reaches every commit.
pub fn tips(history: &impl History) -> Vec<usize> {
    let mut is_parent = vec![false; history.count()];
    for at in 0..history.count() {
        for parent in history.parents(at).flatten() {
            if let Some(is_parent) = is_parent.get_mut(parent) {
                *is_parent = true;
            }
        }
    }
    (0..history.count()).filter(|&at| !is_parent[at]).collect()
}

/// The tips once the `delta` commits, which name `parents`, have joined a log with the `previous` tips: their places in
/// `delta` followed by `previous`. The same ones as `tips` gives for the whole log.
pub fn tips_adding(
    delta: &[Oid],
    parents: impl IntoIterator<Item = Oid>,
    previous: &[Oid],
) -> Vec<usize> {
    let parents: HashSet<_> = parents.into_iter().collect();
    let all = delta.iter().chain(previous).enumerate();
    all.filter(|(_, hash)| !parents.contains(hash))
        .map(|(at, _)| at)
        .collect()
}

/// Merges the new commits of a log in date order (`new_commits`) into the old ones by committer time, newest first: for
/// each new commit, in order, how many old ones come before it. A new one comes first when the next old one is not newer
/// or is a parent of a new one still to come. `delta_parents` gives the places in the old log of a new commit's parents
/// there.
///
/// That is the order of a fresh read when the times are unique and no commit is older than a parent. Otherwise the order
/// may differ from it, but every commit is still above its parents.
pub fn merge_by_date<P: Iterator<Item = usize>>(
    delta_times: &[i64],
    delta_parents: impl Fn(usize) -> P,
    old_count: usize,
    old_times: impl Iterator<Item = i64>,
) -> Vec<usize> {
    // Per old commit, how many new ones still to come name it as a parent: it waits for them.
    let mut children = vec![0u32; old_count];
    let parents = |at| delta_parents(at).filter(|&parent| parent < old_count);
    for at in 0..delta_times.len() {
        parents(at).for_each(|parent| children[parent] += 1);
    }
    let mut old = old_times.take(old_count).enumerate().peekable();
    let mut above = 0;
    let places = delta_times.iter().enumerate().map(|(at, &time)| {
        while old
            .next_if(|&(row, old_time)| children[row] == 0 && old_time > time)
            .is_some()
        {
            above += 1;
        }
        parents(at).for_each(|parent| children[parent] -= 1);
        above
    });
    places.collect()
}
