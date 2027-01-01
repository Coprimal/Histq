//! What a discard or a hard reset deletes although no stash has it. Git makes room by force for the files that it
//! writes, also for ignored files and whole repositories, and says nothing of an edit that it was told to overlook.

use std::collections::BTreeSet;
use std::ffi::OsStr;
use std::fs;
use std::path::Path;

use super::FileKind;
use super::record::{Found, Look, blobs, look};
use super::step::{Known, RAW, Side, changes, folders_of, is_link, on_the_way, refuse_links, side};
use crate::base::paths::{PathRules, is_safe_path};
use crate::base::redact;
use crate::diff::quoting::unquote;
use crate::git_env::guard::joined;
use crate::git_env::listings::{Gits, lines, records};
use crate::git_env::signature::EntryKind;
use crate::ops::guards::{escaped, listed_path, require_safe};
use crate::ops::{MALFORMED, OpsError, Rules, batches, run};
use crate::repo_paths::{checked_folders, kind};

/// An entry of the index.
pub(in crate::ops) struct Tracked {
    pub path: String,
    pub is_submodule: bool,
    /// With `git update-index --assume-unchanged`.
    is_overlooked: bool,
    mode: String,
    id: String,
}

/// The entries at `paths`, or all, from the folder of the gits. Their own paths start at the top.
pub(in crate::ops) fn tracked(gits: &mut Gits, paths: &[String]) -> Result<Vec<Tracked>, OpsError> {
    let mut tracked = Vec::new();
    for paths in batches(paths) {
        let mut args = vec![
            "--literal-pathspecs",
            "ls-files",
            "-v",
            "-s",
            "-z",
            "--full-name",
            "--",
        ];
        args.extend(paths.iter().map(|path| &**path));
        // `<letter> <mode> <id> <stage>\t<path>`
        for record in records(&run(gits, &args)?)? {
            let tab = record.iter().position(|&byte| byte == b'\t');
            let (fields, path) = record.split_at(tab.ok_or(MALFORMED)?);
            let fields = str::from_utf8(fields).map_err(|_| MALFORMED)?;
            let fields: Vec<_> = fields.split(' ').collect();
            let [letter, mode, id, stage] = fields[..] else {
                return Err(MALFORMED);
            };
            let is_overlooked = letter == "h";
            let path = match listed_path(&path[1..]) {
                Ok(path) => path,
                Err(error) if is_overlooked => return Err(error),
                // When it has changed, the listing of the changes has it too.
                Err(_) => continue,
            };
            tracked.push(Tracked {
                path,
                is_submodule: mode == "160000" && stage == "0",
                is_overlooked,
                mode: mode.into(),
                id: id.into(),
            });
        }
    }
    Ok(tracked)
}

/// A path that git is about to write or delete.
pub(in crate::ops) struct Thrown {
    path: String,
    /// What git writes there.
    to: Side,
    to_link: bool,
    index: Side,
    now: Side,
}

/// The files at `paths`, from the folder of the gits, that are not as the index has them.
pub(in crate::ops) fn unstaged(gits: &mut Gits, paths: &[String]) -> Result<Vec<Thrown>, OpsError> {
    let mut thrown = Vec::new();
    for paths in batches(paths) {
        let mut args = [&["--literal-pathspecs", "diff"], RAW].concat();
        // The config can hide a submodule with all that is in its place.
        args.extend([
            "--no-ext-diff",
            "--no-relative",
            "--ignore-submodules=dirty",
        ]);
        args.push("--");
        args.extend(paths.iter().map(|path| &**path));
        let changes = changes(&run(gits, &args)?)?.into_iter();
        thrown.extend(changes.map(|change| Thrown {
            path: change.path,
            to: change.old,
            to_link: change.was_link,
            index: change.old,
            now: change.new,
        }));
    }
    Ok(thrown)
}

/// All tracked files that are not as HEAD has them, staged or not.
pub(in crate::ops) fn changed(gits: &mut Gits) -> Result<Vec<Thrown>, OpsError> {
    let args = [
        "status",
        "--porcelain=v2",
        "-z",
        "--untracked-files=no",
        "--no-renames",
        "--ignore-submodules=dirty",
    ];
    let mut thrown = Vec::new();
    for record in records(&run(gits, &args)?)? {
        // `1 <XY> <sub> <mode> <mode> <mode> <id> <id> <path>`: HEAD, the index and the worktree. In a conflict
        // `u <XY> <sub> <mode> <mode> <mode> <mode> <id> <id> <id> <path>`: the base, ours, theirs and the worktree.
        // `# stash <count>`, with `status.showStash`.
        if record.starts_with(b"#") {
            continue;
        }
        let count = if record.starts_with(b"u") { 11 } else { 9 };
        let fields: Vec<_> = record.splitn(count, |&byte| byte == b' ').collect();
        let mode = |at: usize| str::from_utf8(fields[at]).map_err(|_| MALFORMED);
        let (to, index, now) = match (fields.len() == count, fields[0]) {
            (true, b"1") => (mode(3)?, mode(4)?, mode(5)?),
            // HEAD has ours. When that is gone, git still deletes what is there.
            (true, b"u") => {
                let (base, ours, theirs) = (mode(3)?, mode(4)?, mode(5)?);
                let mut versions = [ours, theirs, base].into_iter();
                let index = versions.find(|mode| side(mode) != Side::Missing);
                (ours, index.unwrap_or(ours), mode(6)?)
            }
            _ => return Err(MALFORMED),
        };
        thrown.push(Thrown {
            path: listed_path(fields[count - 1])?,
            to: side(to),
            to_link: is_link(to),
            index: side(index),
            now: side(now),
        });
    }
    Ok(thrown)
}

/// The files of `thrown` that are not on the disk.
pub(in crate::ops) fn gone(thrown: &[Thrown]) -> Vec<String> {
    let gone = thrown.iter().filter(|file| file.now == Side::Missing);
    gone.map(|file| file.path.clone()).collect()
}

/// The value ends the sentence of the apps: "Not supported: ...".
fn refused(what: &str, path: &str, why: &str) -> OpsError {
    let path = redact::one_line(path);
    OpsError::Unsupported(format!("discarding {what}{path}, {why}"))
}

pub(in crate::ops) fn no_way_back(path: &str) -> OpsError {
    refused("what is at ", path, "because undo could not bring it back")
}

/// Refuses a discard of `thrown` that undo could not take back. `tracked` has all entries of the index that it can
/// touch. Gives the files that git does not track and would delete to make room: they have to be recorded too.
pub(in crate::ops) fn require_way_back(
    gits: &mut Gits,
    top: &str,
    thrown: &[Thrown],
    tracked: &[Tracked],
    rules: Rules,
) -> Result<Vec<String>, OpsError> {
    let names: Vec<_> = thrown.iter().map(|file| file.path.clone()).collect();
    require_safe(&names, rules.path)?;
    refuse_links(top, names.iter().map(|path| &**path), rules)?;
    let rules = rules.path;
    let files = tracked.iter().filter(|entry| !entry.is_submodule);
    let files = Known::new(files.map(|entry| &*entry.path));
    for file in thrown {
        // A stash leaves it out, or not, as the other changes happen to be.
        if file.index == Side::Submodule && file.now == Side::File
            || file.to == Side::Submodule && !files.has(top, &file.path, rules)
        {
            require_no_file_for_submodule(top, &file.path, rules)?;
        }
        if file.index == Side::File && file.now == Side::Submodule {
            return Err(refused("", &file.path, "which is a repository now"));
        }
    }
    require_nothing_overlooked(gits, top, tracked, rules)?;
    let written = thrown
        .iter()
        .map(|file| (&*file.path, file.to, file.to_link));
    let found = in_the_way(top, written, &files, rules);
    match found.unrecordable {
        Some(path) => Err(no_way_back(&path)),
        None => Ok(found.files),
    }
}

/// Refuses to delete untracked files when a folder of a file in the index is a link now. Git for Windows takes it for that
/// folder and goes through it, but removes a link that the index does not know as one.
pub(in crate::ops) fn require_no_tracked_link(
    top: &str,
    tracked: &[Tracked],
    rules: Rules,
) -> Result<(), OpsError> {
    refuse_links(top, tracked.iter().map(|entry| &*entry.path), rules)
}

pub(in crate::ops) fn is_ignore_file(path: &str) -> bool {
    let name = path.rsplit('/').next();
    name.is_some_and(|name| name.eq_ignore_ascii_case(".gitignore"))
}

/// Whether a `.gitignore` is one of `thrown`, so that git has to delete the untracked files first. It leaves a folder in
/// the place of a staged file then, and no order of the two does what the entry says.
pub(in crate::ops) fn changes_ignored(top: &str, thrown: &[Thrown]) -> Result<bool, OpsError> {
    // The reset takes this file away, and then nothing tracked keeps the `.git` beside it.
    let uncovers = |file: &Thrown| {
        let is_git_folder = |folder| kind(&format!("{top}/{folder}/.git")) != EntryKind::Missing;
        // Then a folder in its place goes with all that is in it, and no listing of files had that.
        let goes_as_a_whole = || match file.index {
            Side::Submodule => has_something(&joined(top, &file.path)),
            _ => git_folder(Path::new(&joined(top, &file.path)), &file.path).is_some(),
        };
        file.to == Side::Missing
            && (folders_of(&file.path, PathRules::HOST).any(is_git_folder) || goes_as_a_whole())
    };
    if !(thrown.iter()).any(|file| is_ignore_file(&file.path) || uncovers(file)) {
        return Ok(false);
    }
    let is_left = |file: &&Thrown| {
        (file.to, file.index) == (Side::Missing, Side::File)
            && kind(&format!("{top}/{}", file.path)) == EntryKind::Folder
    };
    match thrown.iter().find(is_left) {
        Some(file) => Err(no_way_back(&file.path)),
        None => Ok(true),
    }
}

/// Refuses a `git clean` of `scope` that deletes a `.git` with its folder: one that is no repository, and that no
/// listing of files has. What is around it decides whether git does, so git is asked. The gits run in `top`.
pub(super) fn require_no_git_folder(
    gits: &mut Gits,
    top: &str,
    scope: &[String],
) -> Result<(), OpsError> {
    // A file goes alone.
    let is_folder = |path: &&String| kind(&joined(top, path)) == EntryKind::Folder;
    let folders: Vec<_> = scope.iter().filter(is_folder).cloned().collect();
    for folders in batches(&folders) {
        let mut args = vec!["--literal-pathspecs", "clean", "-n", "-d", "--"];
        args.extend(folders.iter().map(|path| &**path));
        // For people, but every git runs in the locale C.
        for line in lines(&run(gits, &args)?)? {
            let Some(path) = line.strip_prefix(b"Would remove ") else {
                if line.starts_with(b"Would skip repository ")
                    || line == b"Would refuse to remove current working directory"
                {
                    continue;
                }
                return Err(MALFORMED);
            };
            let unquoted = unquote(path);
            let path = unquoted.as_ref().map_or(path, |(path, _)| path);
            // Not every folder ends with one.
            let path = path.strip_suffix(b"/").unwrap_or(path);
            let shown = String::from_utf8_lossy(path);
            #[cfg(unix)]
            let name = <OsStr as std::os::unix::ffi::OsStrExt>::from_bytes(path);
            #[cfg(windows)]
            let name = OsStr::new(&*shown);
            if let Some(folder) = git_folder(&Path::new(top).join(name), &shown) {
                return Err(no_way_back(&folder));
            }
        }
    }
    Ok(())
}

fn has_something(folder: &str) -> bool {
    fs::read_dir(folder).is_ok_and(|mut names| names.next().is_some())
}

/// The first folder with a `.git` in `folder`, which can be a `.git` itself and is `shown` to the user. Not through a
/// link.
fn git_folder(folder: &Path, shown: &str) -> Option<String> {
    if !fs::symlink_metadata(folder).is_ok_and(|found| found.is_dir()) {
        return None;
    }
    let (parent, name) = shown.rsplit_once('/').unwrap_or(("", shown));
    if name.eq_ignore_ascii_case(".git") {
        return Some(parent.into());
    }
    for entry in fs::read_dir(folder).ok()?.flatten() {
        let name = entry.file_name();
        let name = name.to_string_lossy();
        if name.eq_ignore_ascii_case(".git") {
            return Some(shown.into());
        }
        if let Some(found) = git_folder(&entry.path(), &format!("{shown}/{name}")) {
            return Some(found);
        }
    }
    None
}

/// A file that stands where the submodule at `path` was.
pub(in crate::ops) fn require_no_file_for_submodule(
    top: &str,
    path: &str,
    rules: PathRules,
) -> Result<(), OpsError> {
    match look(top, path, rules) {
        Some(Look::File(_)) => Err(refused(
            "what is at ",
            path,
            "a file in the place of a submodule",
        )),
        _ => Ok(()),
    }
}

/// Git writes over an edit that it was told to overlook, but no stash and no listing of git has it.
fn require_nothing_overlooked(
    gits: &mut Gits,
    top: &str,
    tracked: &[Tracked],
    rules: PathRules,
) -> Result<(), OpsError> {
    let edited = |entry: &Tracked| {
        let why = "which git was told to overlook";
        Err(refused("the changes of ", &entry.path, why))
    };
    let (mut entries, mut files) = (Vec::new(), Vec::new());
    for entry in tracked.iter().filter(|entry| entry.is_overlooked) {
        require_safe(std::slice::from_ref(&entry.path), rules)?;
        match look(top, &entry.path, rules) {
            // The folder of a submodule stays.
            Some(Look::Missing | Look::Other) if entry.is_submodule => {}
            Some(Look::File(file))
                if has_mode(&file, &entry.mode) || is_link_as_file(&file, entry) =>
            {
                entries.push(entry);
                files.push(file);
            }
            _ => return edited(entry),
        }
    }
    // A file is unchanged when its raw or its filtered content is the staged one. With `core.autocrlf` only the raw one of
    // a file is that was committed with CRLF.
    for options in [&["--no-filters"][..], &[]] {
        let ids = gits.inside(top, |gits| blobs(gits, &files, options))?;
        let mut unlike = Vec::new();
        for ((entry, file), id) in entries.into_iter().zip(files).zip(ids) {
            if entry.id != id {
                unlike.push((entry, file));
            }
        }
        (entries, files) = unlike.into_iter().unzip();
    }
    match entries.first() {
        Some(entry) => edited(entry),
        None => Ok(()),
    }
}

/// Without links on the disk, as on Windows, git writes the text of one to a file.
fn is_link_as_file(file: &Found, entry: &Tracked) -> bool {
    file.kind != FileKind::Symlink && is_link(&entry.mode)
}

fn has_mode(file: &Found, mode: &str) -> bool {
    match file.kind {
        FileKind::Symlink => is_link(mode),
        FileKind::Executable => mode == "100755",
        // Nothing on the disk of Windows says that a file is executable.
        FileKind::Regular => mode == "100644" || cfg!(windows) && mode == "100755",
    }
}

/// What git deletes to make room, and does not track.
#[derive(Default)]
pub(super) struct InTheWay {
    pub files: Vec<String>,
    /// The first one that no entry can have, such as what is in a repository.
    pub unrecordable: Option<String>,
}

/// What is in the way of `written`: the paths that git writes, what it writes there, and whether that is a link.
/// `tracked` has the files of the index that can be.
pub(super) fn in_the_way<'a>(
    top: &str,
    written: impl Iterator<Item = (&'a str, Side, bool)>,
    tracked: &Known,
    rules: PathRules,
) -> InTheWay {
    let mut found = InTheWay::default();
    let mut files = BTreeSet::new();
    for (path, side, to_link) in written.filter(|(_, side, _)| *side != Side::Missing) {
        match on_the_way(top, path, rules) {
            Some((folder, _)) => collect(top, folder, tracked, rules, &mut files, &mut found),
            // It leaves the folder of a submodule alone. A file there is no part of an entry: undo would refuse.
            None if side == Side::Submodule => {}
            None => {
                let mut here = BTreeSet::new();
                collect(top, path, tracked, rules, &mut here, &mut found);
                match here.first() {
                    // An undo writes nothing below a link.
                    Some(first) if to_link && first != path => {
                        found.unrecordable.get_or_insert_with(|| first.clone());
                    }
                    _ => files.append(&mut here),
                }
            }
        }
    }
    found.files = files.into_iter().collect();
    found
}

/// Adds the file at `path`, or those in the folder there. Not by a git: that is silent about a `.git`.
fn collect(
    top: &str,
    path: &str,
    tracked: &Known,
    rules: PathRules,
    files: &mut BTreeSet<String>,
    found: &mut InTheWay,
) {
    let mut fail = |path: String| {
        found.unrecordable.get_or_insert(path);
    };
    let Some(full) = checked_folders(top, path, false, rules) else {
        return fail(path.into());
    };
    match kind(&full) {
        EntryKind::Missing => {}
        EntryKind::File | EntryKind::Link { .. } => {
            if !tracked.has(top, path, rules) {
                files.insert(path.into());
            }
        }
        EntryKind::Other => fail(path.into()),
        EntryKind::Folder => {
            let names = fs::read_dir(full).and_then(|names| {
                let names = names.map(|entry| Ok(entry?.file_name()));
                names.collect::<std::io::Result<Vec<_>>>()
            });
            match names {
                // Undo would put a file back in the place of an empty folder.
                Ok(names) if !names.is_empty() => {
                    for name in names {
                        let is_text = name.to_str().is_some();
                        let name = match name.to_str() {
                            Some(name) => name.into(),
                            None => escaped(name.as_encoded_bytes()),
                        };
                        let path = format!("{path}/{name}");
                        if is_text && is_safe_path(&path, rules) {
                            collect(top, &path, tracked, rules, files, found);
                        } else {
                            found.unrecordable.get_or_insert(path);
                        }
                    }
                }
                _ => fail(path.into()),
            }
        }
    }
}
