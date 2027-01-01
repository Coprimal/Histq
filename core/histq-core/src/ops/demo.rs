//! The throwaway repository that the tour of the app runs on, with its linked worktree, and its removal.
//!
//! Both are in a folder of their own, `demo-<8 hex digits>`. A file there says that Histq made it: without it nothing is
//! ever removed, since that takes a whole folder tree away for good.

use std::ffi::OsString;
use std::fs;
use std::hash::{BuildHasher, RandomState};
use std::io::{self, ErrorKind};
use std::path::{Path, PathBuf};
use std::slice;
use std::time::Duration;

use serde::Serialize;

use super::OpsError;
use super::clone::Made;
use super::submodules::is_same_folder;
use super::worktrees::is_in;
use crate::base::paths::{self, PathRules, is_separator};
use crate::git_env::cache::is_variable;
use crate::git_env::guard::add_config;
use crate::git_env::listings::Gits;
use crate::git_env::signature::EntryKind;
use crate::process::GitCommand;
use crate::read::submodules::CEILING;
use crate::repo_paths::{LinkGuard, full_path, kind, remove_tree};

const MARKER: &str = ".histq-demo";
const PREFIX: &str = "demo-";
const REPO: &str = "histq-demo";
const WORKTREE: &str = "histq-demo-fix-typo";

/// For each git.
const TIMEOUT: Duration = Duration::from_secs(30);
const NULL_DEVICE: &str = if cfg!(windows) { "NUL" } else { "/dev/null" };

/// How many steps have a date: the commits, the merge, the tag and the stash.
pub const DATES: usize = 18;

// MARK: - Create

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct Demo {
    /// What `remove` takes.
    pub folder: PathBuf,
    /// The repository in it.
    pub repo: PathBuf,
}

/// Makes a demo in a new folder in `parent`, which is absolute and made when it is missing. The steps get the `dates` in
/// their order, each one that `is_date`. Git sees no config, hook or variable of the user, and the new folder as the home.
///
/// After a failure, also a cancel, the new folder is gone again. If the system does not let it go, `sweep` takes what is
/// left.
pub fn create(gits: &mut Gits, parent: &str, dates: &[String; DATES]) -> Result<Demo, OpsError> {
    let parent = PathBuf::from(full_path(parent).unwrap_or_else(|| parent.into()));
    fs::create_dir_all(&parent).map_err(|error| disk(&parent, &error))?;
    let folder = loop {
        let number = RandomState::new().hash_one(0) as u32;
        let folder = parent.join(format!("{PREFIX}{number:08x}"));
        match fs::create_dir(&folder) {
            Ok(()) => break folder,
            Err(error) if error.kind() == ErrorKind::AlreadyExists => {}
            Err(error) => return Err(disk(&folder, &error)),
        }
    };
    let made = Made::read(&text(&folder));
    let mut builder = Builder {
        gits,
        folder: &folder,
        dates: dates.iter(),
    };
    let built = builder.build();
    if built.is_err() && made.is_still(&text(&folder)) {
        let _ = remove_tree(&folder, Some(MARKER));
    }
    built?;
    let repo = folder.join(REPO);
    Ok(Demo { folder, repo })
}

/// Whether `text` is `<unix seconds> <+hhmm>`, in a form that git cannot take for another date: it reads a number of
/// less than nine digits as one, and leaves out a zone that there cannot be.
pub fn is_date(text: &str) -> bool {
    let number = |text: &str| {
        let is_number = text.bytes().all(|byte| byte.is_ascii_digit());
        text.parse::<u32>().ok().filter(|_| is_number)
    };
    let Some((seconds, zone)) = text.split_once(' ') else {
        return false;
    };
    let zone = zone.strip_prefix(['+', '-']);
    let zone = zone.filter(|zone| zone.len() == 4).and_then(number);
    number(seconds).is_some_and(|seconds| seconds >= 100_000_000)
        && zone.is_some_and(|zone| zone / 100 < 24 && zone % 100 < 60)
}

fn disk(path: &Path, error: &io::Error) -> OpsError {
    OpsError::Disk {
        path: text(path),
        error: error.to_string(),
    }
}

/// Every path here was made of text.
fn text(path: &Path) -> String {
    path.to_string_lossy().into()
}

/// Takes away all variables of git, and sets what keeps the user's config, prompts and editor out, and a repository
/// around `home`.
fn isolate(git: &mut GitCommand, home: &Path) {
    // Git compares it as text, with `/`. A `:` in it on a Mac splits it, and then it does nothing.
    let ceiling = if cfg!(windows) {
        text(home).replace('\\', "/").into()
    } else {
        home.into()
    };
    let mut own: Vec<(&str, OsString)> = vec![
        ("HOME", home.into()),
        (CEILING, ceiling),
        ("GIT_CONFIG_GLOBAL", NULL_DEVICE.into()),
        ("GIT_CONFIG_NOSYSTEM", "1".into()),
        ("GIT_TERMINAL_PROMPT", "0".into()),
        ("GIT_EDITOR", "true".into()),
        ("LC_ALL", "C".into()),
    ];
    if cfg!(windows) {
        own.push(("USERPROFILE", home.into()));
    }
    let is_git = |name: &OsString| {
        let name = name.to_string_lossy();
        name.starts_with("GIT_") || (cfg!(windows) && name.to_ascii_uppercase().starts_with("GIT_"))
    };
    git.env.retain(|(name, _)| {
        !is_git(name)
            && !is_variable(name, "XDG_CONFIG_HOME")
            && !own.iter().any(|(own, _)| is_variable(name, own))
    });
    git.env
        .extend(own.into_iter().map(|(name, value)| (name.into(), value)));
    let config = [
        ("commit.gpgsign", "false"),
        ("tag.gpgsign", "false"),
        ("core.hooksPath", NULL_DEVICE),
        ("core.autocrlf", "false"),
        ("gc.auto", "0"),
        ("maintenance.auto", "false"),
        ("advice.detachedHead", "false"),
    ];
    let config = config.map(|(key, value)| (key.into(), value.into()));
    add_config(&mut git.env, &config);
}

/// A name and an email. They are three, so that the graph shows different avatars.
type Author = (&'static str, &'static str);

const ADA: Author = ("Ada Moreno", "ada@example.invalid");
const BEN: Author = ("Ben Okafor", "ben@example.invalid");
const CHLOE: Author = ("Chloe Tran", "chloe@example.invalid");

struct Builder<'a, 'b> {
    gits: &'a mut Gits<'b>,
    folder: &'a Path,
    dates: slice::Iter<'a, String>,
}

impl Builder<'_, '_> {
    fn build(&mut self) -> Result<(), OpsError> {
        // First, so that `sweep` also takes a demo that was not finished.
        self.write("", MARKER, "")?;
        self.git("", ADA, &["init", "-q", "-b", "main", REPO])?;

        self.write(REPO, "README.md", README)?;
        self.write(REPO, "src/app.swift", &app(3))?;
        self.write(REPO, ".gitignore", ".DS_Store\n")?;
        self.commit(REPO, ADA, "Initial commit")?;
        let guide = "# Guide\n\nHow to run the demo app.\n";
        self.write(REPO, "docs/guide.md", guide)?;
        self.commit(REPO, BEN, "Add guide")?;
        let config = "struct Config {\n    var debug = false\n}\n";
        self.write(REPO, "src/config.swift", config)?;
        self.commit(REPO, CHLOE, "Add config")?;
        let greeter = "func greet(_ name: String) -> String {\n    \"Hello, \\(name)!\"\n}\n";
        self.write(REPO, "src/greeter.swift", greeter)?;
        self.commit(REPO, ADA, "Add greeter")?;

        self.git(REPO, BEN, &["switch", "-q", "-c", "feature/login"])?;
        let login = "struct LoginForm {\n    var user = \"\"\n}\n";
        self.write(REPO, "src/login.swift", login)?;
        self.commit(REPO, BEN, "Add login form")?;
        let login =
            "struct LoginForm {\n    var user = \"\"\n    var isValid: Bool { !user.isEmpty }\n}\n";
        self.write(REPO, "src/login.swift", login)?;
        self.commit(REPO, BEN, "Validate login input")?;

        self.git(REPO, ADA, &["switch", "-q", "main"])?;
        let more = "It has branches, a merge, a tag, a stash and a worktree.\n";
        self.write(REPO, "README.md", &[README, more].concat())?;
        self.commit(REPO, ADA, "Describe the demo in README")?;
        let message = "Merge branch 'feature/login'";
        let merge = ["merge", "-q", "--no-ff", "-m", message, "feature/login"];
        self.dated_git(REPO, ADA, &merge)?;
        self.dated_git(REPO, ADA, &["tag", "-a", "v1.0", "-m", "Release 1.0"])?;
        let changes = "# Changelog\n\n## 1.0\n\n- Login form\n";
        self.write(REPO, "CHANGELOG.md", changes)?;
        self.commit(REPO, CHLOE, "Add changelog")?;

        self.git(REPO, CHLOE, &["switch", "-q", "-c", "feature/search"])?;
        let search = "func search(_ query: String, in items: [String]) -> [String] {\n    items.filter { $0.contains(query) }\n}\n";
        self.write(REPO, "src/search.swift", search)?;
        self.commit(REPO, CHLOE, "Add search")?;
        let rank = "func rank(_ items: [String]) -> [String] {\n    items.sorted()\n}\n";
        self.write(REPO, "src/rank.swift", rank)?;
        self.commit(REPO, CHLOE, "Rank search results")?;

        self.git(REPO, ADA, &["switch", "-q", "main"])?;
        let config = "struct Config {\n    var debug = false\n    var verbose = true\n}\n";
        self.write(REPO, "src/config.swift", config)?;
        self.commit(REPO, BEN, "Add verbose flag")?;
        self.write(REPO, "src/app.swift", &app(5))?;
        self.commit(REPO, ADA, "Greet more people")?;
        let contributing = "# Contributing\n\nOpen a pull request against main.\n";
        self.write(REPO, "CONTRIBUTING.md", contributing)?;
        self.commit(REPO, CHLOE, "Add contributing guide")?;

        let draft = "# Guide\n\nHow to run the demo app (draft edit).\n";
        self.write(REPO, "docs/guide.md", draft)?;
        self.dated_git(REPO, BEN, &["stash", "push", "-q", "-m", "guide tweaks"])?;

        self.write(REPO, "VERSION", "1.0.1\n")?;
        self.commit(REPO, ADA, "Bump version")?;

        let worktree = text(&self.folder.join(WORKTREE));
        let add = ["worktree", "add", "-q", "-b", "fix/typo", &worktree, "main"];
        self.git(REPO, CHLOE, &add)?;
        let guide = [guide, "See README.md for the overview.\n"].concat();
        self.write(WORKTREE, "docs/guide.md", &guide)?;
        self.commit(WORKTREE, CHLOE, "Fix typo in guide")?;

        self.write(REPO, "src/app.swift", &app(8))?;
        self.write(REPO, "notes.txt", "Ideas for the next release.\n")?;
        // One is staged, so the tour shows both lists of changes and the box for the message.
        self.git(REPO, ADA, &["add", "src/app.swift"])
    }

    /// Writes `text` as it is, without the line ends of the system. Makes the folder of the file, but not the one around
    /// that: it is gone when the demo is.
    fn write(&self, folder: &str, path: &str, text: &str) -> Result<(), OpsError> {
        let file = self.folder.join(folder).join(path);
        let made = match file.parent().map_or(Ok(()), fs::create_dir) {
            Err(error) if error.kind() == ErrorKind::AlreadyExists => Ok(()),
            made => made,
        };
        let written = made.and_then(|()| fs::write(&file, text));
        written.map_err(|error| disk(&file, &error))
    }

    fn commit(&mut self, folder: &str, author: Author, message: &str) -> Result<(), OpsError> {
        self.git(folder, author, &["add", "-A"])?;
        self.dated_git(folder, author, &["commit", "-q", "-m", message])
    }

    fn git(&mut self, folder: &str, author: Author, args: &[&str]) -> Result<(), OpsError> {
        self.run(folder, author, args, None)
    }

    /// With the next date.
    fn dated_git(&mut self, folder: &str, author: Author, args: &[&str]) -> Result<(), OpsError> {
        let date = self.dates.next().expect("one for each dated step");
        self.run(folder, author, args, Some(date))
    }

    fn run(
        &mut self,
        folder: &str,
        (name, email): Author,
        args: &[&str],
        date: Option<&str>,
    ) -> Result<(), OpsError> {
        let mut git = (self.gits.new)();
        git.cwd = self.folder.join(folder);
        git.args.extend(args.iter().map(Into::into));
        git.timeout = Some(TIMEOUT);
        isolate(&mut git, self.folder);
        for who in ["AUTHOR", "COMMITTER"] {
            let values = [("NAME", Some(name)), ("EMAIL", Some(email)), ("DATE", date)];
            for (what, value) in values {
                if let Some(value) = value {
                    let variable = format!("GIT_{who}_{what}");
                    git.env.push((variable.into(), value.into()));
                }
            }
        }
        git.run(self.gits.cancel)?;
        Ok(())
    }
}

const README: &str = "# Histq demo\n\nA small repository for the Histq tour.\n";

fn app(limit: u32) -> String {
    format!(
        "import Foundation\n\nlet names = [\"Ada\", \"Ben\", \"Chloe\"]\nlet limit = {limit}\n\n\
         for name in names.prefix(limit) {{\n    print(greet(name))\n}}\n"
    )
}

// MARK: - Remove

/// Why a folder is not removed.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum NoDemo {
    /// It is no real folder, or it does not have the file of a demo.
    NotADemo,
    /// It is not directly in the folder of the demos.
    WrongParent,
    /// A root, a home, or a folder that holds one.
    ProtectedFolder,
    /// A folder on the way to it is a link, or cannot be read.
    LinkOnPath,
}

/// Removes the demo in `folder`, which is directly in `parent`. `homes` are the folders of the user. All are absolute.
///
/// A link in there goes itself, and what it leads to stays. The file that tells a demo goes last, so after a failure the
/// rest can be removed later. Only when the folder itself cannot go, it stays, empty.
pub fn remove(folder: &str, parent: &str, homes: &[&str]) -> Result<(), OpsError> {
    let folder = demo_at(folder, parent, homes)?;
    remove_tree(&folder, Some(MARKER)).map_err(|error| disk(&folder, &error))
}

/// Removes every demo in `parent`, however old it is, and gives those folders with the name of a demo that stay, each
/// with the reason. Nothing is done when there is no `parent`.
pub fn sweep(parent: &str, homes: &[&str]) -> Result<Vec<(String, OpsError)>, OpsError> {
    let Some(folder) = real_form(parent) else {
        return Err(refused(NoDemo::WrongParent, parent));
    };
    // Before a link to a server could be followed.
    if is_below_link(&folder.join(PREFIX)) {
        return Err(refused(NoDemo::LinkOnPath, parent));
    }
    let entries = match fs::read_dir(&folder) {
        Err(error) if matches!(error.kind(), ErrorKind::NotFound | ErrorKind::NotADirectory) => {
            return Ok(Vec::new());
        }
        entries => entries.map_err(|error| disk(&folder, &error))?,
    };
    let mut left = Vec::new();
    for entry in entries {
        let entry = entry.map_err(|error| disk(&folder, &error))?;
        // A name that is no text is none of ours.
        let Ok(name) = entry.file_name().into_string() else {
            continue;
        };
        if name.starts_with(PREFIX) {
            // As the host writes it.
            let path = text(&Path::new(parent).join(name));
            if let Err(error) = remove(&path, parent, homes) {
                left.push((path, error));
            }
        }
    }
    Ok(left)
}

fn refused(reason: NoDemo, path: &str) -> OpsError {
    OpsError::DemoRefused {
        reason,
        path: path.into(),
    }
}

/// The path of the demo at `folder`, without a link on the way, when it may be removed.
fn demo_at(folder: &str, parent: &str, homes: &[&str]) -> Result<PathBuf, OpsError> {
    let refused = |reason| Err(refused(reason, folder));
    let (Some(path), Some(parent)) = (real_form(folder), real_form(parent)) else {
        return refused(NoDemo::WrongParent);
    };
    let Some(above) = path.parent() else {
        return refused(NoDemo::ProtectedFolder);
    };
    // First: the others open the folder, and a link on the way can lead to a server.
    if is_below_link(&path) {
        return refused(NoDemo::LinkOnPath);
    }
    if homes.iter().any(|home| holds(&path, home)) {
        return refused(NoDemo::ProtectedFolder);
    }
    if key(above) != key(&parent) && !is_same_folder(&text(above), &text(&parent)) {
        return refused(NoDemo::WrongParent);
    }
    let marker = path.join(MARKER);
    if kind(&text(&path)) != EntryKind::Folder || kind(&text(&marker)) != EntryKind::File {
        return refused(NoDemo::NotADemo);
    }
    Ok(path)
}

/// As `full_path`. On a Mac `/etc`, `/tmp` and `/var` are links of the system that nobody can change, and Foundation
/// takes `/private` off a path in there, so here they have it.
fn real_form(path: &str) -> Option<PathBuf> {
    let path = PathBuf::from(full_path(path)?);
    let is_linked = ["/etc", "/tmp", "/var"]
        .iter()
        .any(|folder| path.starts_with(folder));
    if cfg!(target_os = "macos") && is_linked {
        return Some(Path::new("/private").join(path.strip_prefix("/").ok()?));
    }
    Some(path)
}

/// Whether `folder` is the folder `home` or holds it, as written or on the disk. In doubt it does.
fn holds(folder: &Path, home: &str) -> bool {
    let Some(home) = real_form(home) else {
        return true;
    };
    let key_of_folder = key(folder);
    (home.ancestors()).any(|above| key(above) == key_of_folder)
        || is_in(&text(&home), &text(folder))
}

/// Whether a folder on the way to the absolute `path` is a link or cannot be read.
fn is_below_link(path: &Path) -> bool {
    let path = text(path);
    let (root, rest) = paths::root(&path, PathRules::HOST);
    let rest = rest.trim_start_matches(|c| is_separator(c, PathRules::HOST));
    LinkGuard::new(&root, false, PathRules::HOST).is_below_link(rest)
}

fn key(path: &Path) -> String {
    paths::key(&text(path), PathRules::HOST)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::process::CancelToken;

    /// Git would take the others for another date, or for the zone of this computer.
    #[test]
    fn a_date_is_seconds_and_an_offset() {
        for date in ["1700000000 +0000", "100000000 -0330", "4294967295 +1400"] {
            assert!(is_date(date), "{date}");
        }
        for date in [
            "",
            "1700000000",
            "1700000000 ",
            "1700000000 0100",
            "1700000000 +100",
            "1700000000 +01000",
            "1700000000 +0060",
            "1700000000 +2400",
            "1700000000 ++100",
            "1700000000 +0100 ",
            " 1700000000 +0100",
            "1700000000  +0100",
            "1700000000\n+0100",
            "+1700000000 +0100",
            "-1700000000 +0100",
            "000000001 +0100",
            "99999999 +0100",
            "99999999999999999999 +0100",
            "2023-11-14 +0100",
            "now",
        ] {
            assert!(!is_date(date), "{date}");
        }
    }

    /// Another start of the app can sweep the demo while it is made. What came back would have no marker, and stay.
    #[test]
    fn a_file_brings_no_swept_demo_back() {
        let parent = std::env::temp_dir().join(format!("histq-swept-{}", std::process::id()));
        fs::create_dir(&parent).unwrap();
        let folder = parent.join("demo-1");
        let builder = Builder {
            gits: &mut Gits {
                new: &mut || unreachable!(),
                cancel: &CancelToken::new(),
            },
            folder: &folder,
            dates: [].iter(),
        };
        let results = [MARKER, "a/file"].map(|path| builder.write(REPO, path, ""));
        let is_back = folder.exists();
        fs::remove_dir_all(&parent).unwrap();
        assert!(results.iter().all(Result::is_err), "{results:?}");
        assert!(!is_back);
    }

    /// Only asked about: nothing is removed here.
    #[test]
    fn a_root_and_what_holds_a_home_are_no_demos() {
        let (home, rows): (_, &[&str]) = if cfg!(windows) {
            (
                r"C:\histq-none\me",
                &[
                    r"C:\",
                    "c:/",
                    r"C:\histq-none",
                    r"c:\HISTQ-NONE\me\",
                    r"C:\histq-none\me.",
                    r"C:\histq-none\x\..\me",
                ],
            )
        } else {
            (
                "/histq-none/me",
                &[
                    "/",
                    "//",
                    "/x/..",
                    "/histq-none",
                    "/histq-none/me/",
                    "/histq-none/x/../me",
                ],
            )
        };
        for folder in rows {
            let expected = Err(refused(NoDemo::ProtectedFolder, folder));
            assert_eq!(demo_at(folder, folder, &[home]), expected, "{folder}");
        }
    }
}
