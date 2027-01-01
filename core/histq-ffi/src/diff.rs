//! The ops and calls on diffs, patches and patch files, and the packed layout of a diff. The header has all of them.

use std::array;
use std::borrow::Cow;

use histq_core::base::paths::PathRules;
use histq_core::diff::parse::{parse, parse_hunks};
use histq_core::diff::patch::{self, Action, ApplyError, BuildError};
use histq_core::diff::patch_file::{self, FileSource, Part, PatchFileError};
use histq_core::diff::quoting;
use histq_core::diff::read::{self, DiffError, PatchSource, Query, Source};
use histq_core::diff::{Change, FileDiff, Hunk, Line, LineKind, LineRange};
use histq_core::git_env::nullable;
use histq_core::read::submodules::Links;
use histq_core::repo_paths::LinkGuard;
use serde::{Deserialize, Serialize};

use crate::log::{Packer, RANGE_SIZE};
use crate::model::bytes_only;
use crate::process::Git;
use crate::read::{Done, LIST_HEADER, flags, run};
use crate::text::{Reader, Text, bad_bytes};
use crate::{Error, Message, Op, Span};

impl From<DiffError> for Error {
    fn from(error: DiffError) -> Self {
        match error {
            DiffError::Git(error) => error.into(),
            DiffError::MissingObjects { stderr_tail } => {
                Self::new("missing_objects").with("stderr_tail", stderr_tail)
            }
        }
    }
}

impl From<BuildError> for Error {
    fn from(error: BuildError) -> Self {
        Self::new(match error {
            BuildError::WhitespaceFiltered => "whitespace_filtered",
            BuildError::CombinedDiff => "combined_diff",
            BuildError::BinaryFile => "binary_file",
            BuildError::HunkOutOfRange => "hunk_out_of_range",
            BuildError::EmptySelection => "empty_selection",
        })
    }
}

impl From<ApplyError> for Error {
    fn from(error: ApplyError) -> Self {
        match error {
            ApplyError::Git(error) => error.into(),
            ApplyError::PathInsideLink(path) => Self::new("path_inside_link").with("path", path),
        }
    }
}

impl From<PatchFileError> for Error {
    fn from(error: PatchFileError) -> Self {
        match error {
            PatchFileError::Git(error) => error.into(),
            PatchFileError::MergeDrivers(error) => error.into(),
            PatchFileError::TooLarge => {
                Self::new("patch_too_large").with("limit", patch_file::MAX_BYTES)
            }
            PatchFileError::NotText => Self::new("not_text"),
            PatchFileError::NoDiff => Self::new("no_diff"),
            PatchFileError::NothingToExport => Self::new("nothing_to_export"),
            PatchFileError::InvalidObjectId { index } => {
                Self::new("invalid_object_id").with("index", index)
            }
        }
    }
}

// MARK: - Packing

const FILE_SIZE: usize = 6 * RANGE_SIZE + 3 * 4;
const HUNK_SIZE: usize = 4 * 4 + 2 * RANGE_SIZE + 4;
const LINE_SIZE: usize = RANGE_SIZE + 3 * 4;

/// Packs what was read from `output`: the records, all of `output`, and then the paths that are not in it, because
/// they were quoted there.
struct DiffPacker<'a> {
    out: Packer,
    output: &'a [u8],
    output_at: usize,
}

impl<'a> DiffPacker<'a> {
    fn new(records: usize, output: &'a [u8], paths: usize) -> Result<Self, Error> {
        let mut out = Packer::new(records, records + output.len() + paths)?;
        out.bytes.extend_from_slice(output);
        Ok(Self {
            out,
            output,
            output_at: records,
        })
    }

    fn part(&mut self, part: &[u8]) {
        self.out.part_of(self.output_at, self.output, part);
    }

    fn part_or_none(&mut self, part: Option<&[u8]>) {
        match part {
            Some(part) => self.part(part),
            None => self.out.text_or_none(None),
        }
    }

    fn path(&mut self, path: Option<&Cow<'_, [u8]>>) {
        match path {
            Some(Cow::Owned(path)) => self.out.text(path),
            Some(Cow::Borrowed(path)) => self.part(path),
            None => self.out.text_or_none(None),
        }
    }

    /// `HUNK` for each, whose lines start at `lines_at`, and then all these lines.
    fn hunks<'h>(
        &mut self,
        hunks: impl Iterator<Item = &'h Hunk<'h>> + Clone,
        mut lines_at: usize,
    ) {
        for hunk in hunks.clone() {
            let numbers = [
                hunk.old.start,
                hunk.old.count,
                hunk.new.start,
                hunk.new.count,
            ];
            self.out.numbers(numbers.map(i32::cast_unsigned));
            self.part(hunk.section);
            let columns = hunk.lines.first().map_or(0, |line| line.markers.len());
            let lines = hunk.lines.len();
            self.out
                .numbers([lines_at as u32, lines as u32, columns as u32]);
            lines_at += lines * LINE_SIZE;
        }
        for line in hunks.flat_map(|hunk| &hunk.lines) {
            let kind = match line.kind {
                LineKind::Context => 0,
                LineKind::Added => 1,
                LineKind::Removed => 2,
            };
            let (old, new) = (line.old_line, line.new_line);
            let flags = flags([old.is_some(), new.is_some(), line.no_newline]);
            self.part(line.content);
            let numbers = [old, new].map(|number| number.unwrap_or(0).cast_unsigned());
            self.out.numbers(numbers);
            self.out.put(&[kind, flags as u8, 0, 0]);
        }
    }
}

fn line_count<'h>(hunks: impl Iterator<Item = &'h Hunk<'h>>) -> usize {
    hunks.map(|hunk| hunk.lines.len()).sum()
}

/// `DIFF`.
fn pack_diff(output: &[u8], ignores_whitespace: bool) -> Result<Message, Error> {
    let files = parse(output, ignores_whitespace);
    let hunks = files.iter().flat_map(|file| &file.hunks);
    let hunks_at = LIST_HEADER + files.len() * FILE_SIZE;
    let lines_at = hunks_at + hunks.clone().count() * HUNK_SIZE;
    let records = lines_at + line_count(hunks.clone()) * LINE_SIZE;
    let paths = files
        .iter()
        .flat_map(|file| [&file.old_path, &file.new_path]);
    let unquoted = paths.map(|path| match path {
        Some(Cow::Owned(path)) => path.len(),
        _ => 0,
    });
    let mut packer = DiffPacker::new(records, output, unquoted.sum())?;
    packer.out.numbers([files.len() as u32, 0]);
    let mut hunk_at = hunks_at;
    for file in &files {
        let change = match file.change {
            Change::Added => 0,
            Change::Deleted => 1,
            Change::Modified => 2,
            Change::Renamed => 3,
            Change::Copied => 4,
        };
        let flags = flags([
            file.similarity.is_some(),
            file.is_binary,
            file.is_combined,
            file.ignores_whitespace,
        ]);
        packer.path(file.old_path.as_ref());
        packer.path(file.new_path.as_ref());
        packer.part_or_none(file.old_mode);
        packer.part_or_none(file.new_mode);
        packer.part(file.header);
        packer
            .out
            .numbers([hunk_at as u32, file.hunks.len() as u32]);
        let similarity = file.similarity.unwrap_or(0).cast_unsigned();
        packer.out.numbers([similarity, change, flags]);
        hunk_at += file.hunks.len() * HUNK_SIZE;
    }
    packer.hunks(hunks, lines_at);
    Ok(bytes_only(packer.out.bytes))
}

/// `HUNKS`.
pub(crate) fn pack_hunks(patch: &[u8]) -> Result<Message, Error> {
    let hunks = parse_hunks(patch);
    let lines_at = LIST_HEADER + hunks.len() * HUNK_SIZE;
    let records = lines_at + line_count(hunks.iter()) * LINE_SIZE;
    let mut packer = DiffPacker::new(records, patch, 0)?;
    packer.out.numbers([hunks.len() as u32, 0]);
    packer.hunks(hunks.iter(), lines_at);
    Ok(bytes_only(packer.out.bytes))
}

/// A `DIFF` of a host. Every place in it is checked.
struct Packed<'a>(&'a [u8]);

fn words<const N: usize>(record: &[u8]) -> [u32; N] {
    let words = record.as_chunks().0;
    array::from_fn(|at| u32::from_le_bytes(words[at]))
}

impl<'a> Packed<'a> {
    fn records<const N: usize>(&self, at: u32, count: u32) -> Result<&'a [[u8; N]], Error> {
        let bytes = self.0.get(at as usize..).ok_or_else(bad_bytes)?;
        Reader(bytes).groups(count)
    }

    fn text(&self, at: u32, count: u32) -> Result<&'a [u8], Error> {
        Ok(self.records::<1>(at, count)?.as_flattened())
    }

    fn text_or_none(&self, at: u32, count: u32) -> Result<Option<&'a [u8]>, Error> {
        (at != 0).then(|| self.text(at, count)).transpose()
    }

    /// The only file.
    fn file(&self) -> Result<FileDiff<'a>, Error> {
        let [1, _] = words(&self.records::<LIST_HEADER>(0, 1)?[0]) else {
            return Err(bad_bytes());
        };
        let file = &self.records::<FILE_SIZE>(LIST_HEADER as u32, 1)?[0];
        let [
            old_at,
            old_len,
            new_at,
            new_len,
            old_mode,
            old_mode_len,
            new_mode,
            new_mode_len,
            header_at,
            header_len,
            hunks_at,
            hunks,
            similarity,
            change,
            flags,
        ] = words(file);
        let hunks = self.records::<HUNK_SIZE>(hunks_at, hunks)?.iter();
        // Hunks that share lines would make a lot of memory out of a small message.
        let lines = hunks.clone().map(|hunk| u64::from(words::<9>(hunk)[7]));
        if lines.sum::<u64>() > (self.0.len() / LINE_SIZE) as u64 {
            return Err(bad_bytes());
        }
        let has = |flag: u32| flags & flag != 0;
        Ok(FileDiff {
            change: match change {
                0 => Change::Added,
                1 => Change::Deleted,
                2 => Change::Modified,
                3 => Change::Renamed,
                4 => Change::Copied,
                _ => return Err(bad_bytes()),
            },
            old_path: self.text_or_none(old_at, old_len)?.map(Cow::Borrowed),
            new_path: self.text_or_none(new_at, new_len)?.map(Cow::Borrowed),
            old_mode: self.text_or_none(old_mode, old_mode_len)?,
            new_mode: self.text_or_none(new_mode, new_mode_len)?,
            similarity: has(1).then_some(similarity.cast_signed()),
            is_binary: has(2),
            is_combined: has(4),
            ignores_whitespace: has(8),
            header: self
                .text_or_none(header_at, header_len)?
                .unwrap_or_default(),
            hunks: hunks
                .map(|hunk| self.hunk(hunk))
                .collect::<Result<_, _>>()?,
        })
    }

    fn hunk(&self, hunk: &[u8]) -> Result<Hunk<'a>, Error> {
        let [
            old,
            old_count,
            new,
            new_count,
            section_at,
            section_len,
            lines_at,
            lines,
            _,
        ] = words(hunk);
        let range = |start: u32, count: u32| LineRange {
            start: start.cast_signed(),
            count: count.cast_signed(),
        };
        let lines = self.records::<LINE_SIZE>(lines_at, lines)?.iter();
        Ok(Hunk {
            old: range(old, old_count),
            new: range(new, new_count),
            section: self.text(section_at, section_len)?,
            lines: lines
                .map(|line| self.line(line))
                .collect::<Result<_, _>>()?,
        })
    }

    fn line(&self, line: &[u8]) -> Result<Line<'a>, Error> {
        let [content_at, content_len, old, new, last] = words(line);
        let [kind, flags, ..] = last.to_le_bytes();
        let number = |flag: u8, number: u32| (flags & flag != 0).then_some(number.cast_signed());
        Ok(Line {
            kind: match kind {
                0 => LineKind::Context,
                1 => LineKind::Added,
                2 => LineKind::Removed,
                _ => return Err(bad_bytes()),
            },
            content: self.text(content_at, content_len)?,
            old_line: number(1, old),
            new_line: number(2, new),
            no_newline: flags & 4 != 0,
            // Only in a combined diff, of which nobody makes a patch.
            markers: b"",
        })
    }
}

// MARK: - Diffs

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ParseDiff {
    #[serde(default)]
    ignores_whitespace: bool,
}

impl ParseDiff {
    pub fn run(&self, output: &[u8]) -> Result<Message, Error> {
        pack_diff(output, self.ignores_whitespace)
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadDiff {
    git: Git,
    source: Source,
    #[serde(default)]
    paths: Vec<String>,
    context: Option<i64>,
    #[serde(default)]
    ignores_whitespace: bool,
}

impl ReadDiff {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let query = Query {
            source: self.source,
            paths: self.paths,
            context: self.context,
            ignores_whitespace: self.ignores_whitespace,
        };
        let output = run(self.git, op, request, |git, cancel| {
            read::read_diff(git, &query, cancel)
        })?;
        pack_diff(&output, self.ignores_whitespace)
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadPatch {
    git: Git,
    source: PatchSource,
}

impl ReadPatch {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let patch = run(self.git, op, request, |git, cancel| {
            read::read_patch(git, &self.source, cancel)
        })?;
        Ok(bytes_only(patch))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadChangedFiles {
    git: Git,
    base: String,
    #[serde(deserialize_with = "nullable")]
    head: Option<String>,
}

impl ReadChangedFiles {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let files = run(self.git, op, request, |git, cancel| {
            read::read_changed_files(git, &self.base, self.head.as_deref(), cancel)
        })?;
        Ok(bytes_only(files))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadFile {
    git: Git,
    revision: String,
    path: String,
}

impl ReadFile {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let file = run(self.git, op, request, |git, cancel| {
            read::read_file(git, &self.revision, &self.path, cancel)
        })?;
        Ok(bytes_only(file))
    }
}

// MARK: - Quoted paths

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Unquote<'a> {
    #[serde(borrow)]
    prefix: Option<Text<'a>>,
}

#[derive(Serialize)]
struct Name {
    name: Option<Span>,
}

impl Unquote<'_> {
    pub fn run(&self, bytes: &[u8]) -> Message {
        let name = match &self.prefix {
            Some(prefix) => quoting::patch_name(bytes, prefix.as_bytes()),
            None => Some(quoting::name(bytes)),
        };
        let span = name.as_ref().map(|name| Span(0, name.len() as u64));
        Message::new(&Name { name: span }, name.unwrap_or_default().into())
    }
}

#[derive(Serialize)]
struct QuotedStart {
    name: Option<Span>,
    end: Option<usize>,
}

pub(crate) fn unquote_start(bytes: &[u8]) -> Message {
    let (name, end) = quoting::unquote(bytes).unzip();
    let span = name.as_ref().map(|name| Span(0, name.len() as u64));
    Message::new(&QuotedStart { name: span, end }, name.unwrap_or_default())
}

#[derive(Serialize)]
struct HeaderNames {
    names: Option<[Span; 2]>,
}

pub(crate) fn header_names(bytes: &[u8]) -> Message {
    let Some([old, new]) = quoting::header_names(bytes) else {
        return Message::new(&HeaderNames { names: None }, Vec::new());
    };
    let (old_len, new_len) = (old.len() as u64, new.len() as u64);
    let names = Some([Span(0, old_len), Span(old_len, new_len)]);
    Message::new(&HeaderNames { names }, [old, new].concat())
}

// MARK: - Patches

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct BuildPatch {
    action: Action,
    selected: Span,
}

impl BuildPatch {
    pub fn run(&self, bytes: &[u8]) -> Result<Message, Error> {
        let (places, rest) = self.selected.of(bytes)?.as_chunks::<8>();
        if !rest.is_empty() {
            return Err(bad_bytes());
        }
        let selected = places.iter().map(|place| words(place).into()).collect();
        let patch = patch::build(&Packed(bytes).file()?, &selected, self.action)?;
        Ok(bytes_only(patch))
    }
}

fn link_guard(links: Links, folder: &str, rules: PathRules) -> Option<LinkGuard<'_>> {
    (links == Links::Refuse).then(|| LinkGuard::new(folder, false, rules))
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ApplyPatch {
    git: Git,
    action: Action,
    paths: Vec<String>,
    links: Links,
    path_rules: PathRules,
}

impl ApplyPatch {
    /// The caller has the turn in the lane.
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let folder = self.git.cwd.clone();
        let links = link_guard(self.links, &folder, self.path_rules);
        let patch = request.bytes.clone();
        run(self.git, op, request, |git, cancel| {
            patch::apply(git, self.action, patch, &self.paths, links, cancel)
        })?;
        Ok(Message::new(&Done {}, Vec::new()))
    }
}

// MARK: - Patch files

#[derive(Serialize)]
struct ValidPatch {
    needs_newline: bool,
}

pub(crate) fn validate(patch: &[u8]) -> Result<Message, Error> {
    let needs_newline = patch_file::validate(patch)?;
    Ok(Message::new(&ValidPatch { needs_newline }, Vec::new()))
}

pub(crate) fn mails(patch: &[u8]) -> Message {
    Message::new(&patch_file::mails(patch), Vec::new())
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ExportCommits {
    git: Git,
    hashes: Vec<String>,
}

impl ExportCommits {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let patch = run(self.git, op, request, |git, cancel| {
            patch_file::commits(git, &self.hashes, cancel)
        })?;
        Ok(bytes_only(patch))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ExportWorkingTree {
    git: Git,
    part: Part,
    untracked: Vec<String>,
}

impl ExportWorkingTree {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let patch = run(self.git, op, request, |git, cancel| {
            patch_file::working_tree(git, self.part, &self.untracked, cancel)
        })?;
        Ok(bytes_only(patch))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ExportFile {
    git: Git,
    path: String,
    #[serde(deserialize_with = "nullable")]
    original_path: Option<String>,
    source: FileSource,
}

impl ExportFile {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let original_path = self.original_path.as_deref();
        let patch = run(self.git, op, request, |git, cancel| {
            patch_file::file(git, &self.path, original_path, &self.source, cancel)
        })?;
        Ok(bytes_only(patch))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ListPaths {
    git: Git,
}

impl ListPaths {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let paths = run(self.git, op, request, |git, cancel| {
            patch_file::paths(git, &request.bytes, &[], cancel)
        })?;
        Ok(bytes_only(paths))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct PreviewPatch {
    git: Git,
    links: Links,
    path_rules: PathRules,
}

impl PreviewPatch {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let folder = self.git.cwd.clone();
        let links = link_guard(self.links, &folder, self.path_rules);
        let preview = run(self.git, op, request, |git, cancel| {
            patch_file::preview(git, &request.bytes, links, cancel)
        })?;
        Ok(Message::new(&preview, Vec::new()))
    }
}
