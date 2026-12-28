//! The submodules of a worktree, the state of each checkout, and the commits between two pointers of one.
//!
//! `.gitmodules`, the index and the checkouts are the repository's, so they are untrusted. A path reaches git only
//! behind `--`, as a literal pathspec, and a file is looked at only below a path that `is_safe_path` lets through. A
//! checkout is read with its own read environment, since its config can name other drivers. It must have its own
//! `.git`, and git never looks for a repository above it: else the one around it would be read as the submodule. That
//! `.git` can name any other folder, and its config any work tree, so git must take the checkout itself for the work
//! tree before its status is read.

use std::collections::{HashMap, HashSet};
use std::path::{MAIN_SEPARATOR, MAIN_SEPARATOR_STR, Path};

use serde::Deserialize;

use crate::base::ids::Oid;
use crate::base::paths::{self, PathRules, is_safe_path, is_separator, is_unc_or_device};
use crate::git_env::cache::{include_target, named_folder, read_small};
use crate::git_env::listings::{
    DRIVERS, Drivers, Gits, ListingError, NO_MATCH, drivers, entry, records,
};
use crate::git_env::signature::{Kind, is_certain_name, kind_at, look, real_path};
use crate::git_env::{Access, Platform, Variables, build};
use crate::process::{CancelToken, GitCommand, GitError, run_together};
use crate::read::parse::{integer, only_line, split_once, time, words};
use crate::read::status::{parse_status, read_status};

/// More are left out, also those in submodules.
const MAX_SUBMODULES: usize = 10_000;
/// The levels of submodules in submodules. Links can make a tree of checkouts that has no end in practice.
const MAX_DEPTH: usize = 16;
/// Of one git.
const MAX_OUTPUT: usize = 64 << 20;
/// Of a `git status`, which writes about 100 bytes for each changed or untracked file: some millions of them.
const MAX_STATUS: usize = 512 << 20;

const CEILING: &str = "GIT_CEILING_DIRECTORIES";

/// What happens to links between a worktree and the checkout of a submodule.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Links {
    /// They are followed when the checkout is still inside the worktree.
    Inside,
    /// Every one is refused, also a junction, which git takes for a folder. `.git` must be none either.
    Refuse,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum State {
    /// The config of the repository has no URL for it.
    NotInitialized,
    NotCheckedOut,
    /// `branch` is the short name, `None` for a detached HEAD.
    CheckedOut {
        head: String,
        branch: Option<String>,
    },
}

/// Names, URLs and branches are git's own text with U+FFFD for what is not UTF-8. A path is always git's own.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Submodule {
    pub name: String,
    /// From the root of the worktree; that of a nested one starts with the paths of those around it.
    pub path: String,
    pub url: Option<String>,
    /// As `.gitmodules` has it.
    pub branch: Option<String>,
    /// What the index of the repository around it points to.
    pub recorded: String,
    pub state: State,
    /// The entries of its status, 0 when it is not checked out.
    pub changes: usize,
}

/// The commits between two pointers.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Change {
    /// Those only the new one has.
    pub ahead: i64,
    /// Those only the old one has.
    pub behind: i64,
    /// Of both, the newest first.
    pub commits: Vec<Commit>,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Commit {
    pub hash: String,
    pub subject: String,
    pub author: String,
    pub time: i64,
    /// The refs on it in git's words, such as `HEAD -> main` and `tag: v1`.
    pub refs: Vec<String>,
    /// Not one that the pointer went back past.
    pub is_new: bool,
}

/// Runs the gits of one read.
pub struct Reader<'a> {
    /// Makes a git that lacks its folder, its environment, its arguments and the exit codes it may end with.
    pub new_git: &'a mut dyn FnMut() -> GitCommand,
    pub cancel: &'a CancelToken,
    /// What the read environments are made of.
    pub base: Variables,
    pub platform: &'a Platform,
    pub links: Links,
}

impl Reader<'_> {
    /// The submodules of the worktree at `folder` that `.gitmodules` and the index have, each before those in it, in
    /// the order of the index. One whose link is in conflict is left out. Without `.gitmodules` no git runs.
    ///
    /// A checkout that git cannot read counts as none. A timeout is an error, and so is a driver that cannot be turned
    /// off.
    pub fn list(&mut self, folder: &str) -> Result<Vec<Submodule>, ListingError> {
        let env = self.read_env(self.base.clone(), None);
        let mut found = Vec::new();
        self.list_level(folder, &env, "", 0, &mut found)?;
        Ok(found)
    }

    /// The commit that `revision` has for each submodule of `.gitmodules`, by path.
    pub fn recorded(
        &mut self,
        folder: &str,
        revision: &str,
    ) -> Result<Vec<(String, String)>, ListingError> {
        let env = self.read_env(self.base.clone(), None);
        let Some(modules) = self.modules(folder, &env)? else {
            return Ok(Vec::new());
        };
        let command = ["ls-tree", "-z", "--end-of-options", revision];
        let links = self.links_of(folder, &env, &command, modules)?;
        let links = links.into_iter().map(|link| (link.module.path, link.hash));
        Ok(links.collect())
    }

    /// The commits between `from` and `to` in the checkout at `folder`, at most `limit` of them. Without `from` all of
    /// `to` are new. `None` when a revision is no full hash, or the checkout is none or lacks one of them.
    pub fn change(
        &mut self,
        folder: &str,
        from: Option<&str>,
        to: &str,
        limit: usize,
    ) -> Result<Option<Change>, ListingError> {
        let revisions: Vec<_> = from.into_iter().chain([to]).collect();
        let Some(env) = self.env_for(folder, &revisions)? else {
            return Ok(None);
        };
        let mut check = self.git(folder, &env, &["cat-file", "--batch-check"]);
        let asked = revisions.iter().map(|hash| format!("{hash}^{{commit}}\n"));
        check.stdin = Some(asked.collect::<String>().into());
        let answers = check.run(self.cancel)?.stdout;
        // <hash> commit <size>
        let is_commit = |line: &&[u8]| words(line, b' ').nth(1) == Some(b"commit");
        if words(&answers, b'\n').filter(is_commit).count() != revisions.len() {
            return Ok(None);
        }

        let both = from.map(|from| format!("{from}...{to}"));
        let range = both
            .as_ref()
            .map_or(vec![to], |both| vec!["--left-right", both]);
        let count = [&["rev-list", "--count"], &range[..], &["--"]].concat();
        let counts = self.git(folder, &env, &count).run(self.cancel)?.stdout;
        let counts = words(only_line(&counts), b'\t').map(|count| integer(count).unwrap_or(0));
        let (ahead, behind) = match counts.collect::<Vec<_>>()[..] {
            [behind, ahead] => (ahead, behind),
            [ahead] => (ahead, 0),
            _ => (0, 0),
        };
        let limit = format!("--max-count={limit}");
        let format = "--format=%m%x1f%H%x1f%at%x1f%D%x1f%an%x1f%s";
        let log = [&["log", "-z", &limit, format], &range[..], &["--"]].concat();
        let log = self.git(folder, &env, &log).run(self.cancel)?.stdout;
        Ok(Some(Change {
            ahead,
            behind,
            commits: commits(&log),
        }))
    }

    /// The commits `hashes` of the checkout at `folder` in that order, without their refs. One that it lacks is left
    /// out. None when one of them is no full hash, or the checkout is none.
    pub fn commits(&mut self, folder: &str, hashes: &[&str]) -> Result<Vec<Commit>, ListingError> {
        if hashes.is_empty() {
            return Ok(Vec::new());
        }
        let Some(env) = self.env_for(folder, hashes)? else {
            return Ok(Vec::new());
        };
        let log = [
            "log",
            "-z",
            "--no-walk=unsorted",
            "--ignore-missing",
            "--format=%m%x1f%H%x1f%at%x1f%x1f%an%x1f%s",
            "--end-of-options",
        ];
        let log = [&log, hashes, &["--"]].concat();
        let log = self.git(folder, &env, &log).run(self.cancel)?.stdout;
        Ok(commits(&log))
    }

    // MARK: - Gits

    fn git(&mut self, folder: &str, env: &Variables, args: &[&str]) -> GitCommand {
        let mut git = (self.new_git)();
        git.cwd = folder.into();
        git.env = env
            .iter()
            .map(|(name, value)| (name.into(), value.into()))
            .collect();
        git.args.extend(args.iter().map(Into::into));
        // Never the caller's: a failure that counts as a success would look like an empty answer.
        git.allowed_exit_codes = vec![0];
        git.max_stdout_bytes = Some(MAX_OUTPUT);
        git
    }

    /// The read environment without a driver, for a git that uses none, or with `drivers` turned off.
    fn read_env(&self, base: Variables, drivers: Option<Drivers>) -> Variables {
        let (filter_drivers, diff_drivers) = drivers
            .map(|drivers| (drivers.filter_drivers, drivers.diff_drivers))
            .unwrap_or_default();
        let access = Access::Read {
            filter_drivers,
            diff_drivers,
        };
        let Ok(built) = build(None, base, &access, &[], self.platform) else {
            unreachable!("only a network access needs an askpass program");
        };
        built.env
    }

    /// The read environment of the checkout at `folder`, which the caller names. `None` when one of `hashes` is no full
    /// hash.
    fn env_for(
        &mut self,
        folder: &str,
        hashes: &[&str],
    ) -> Result<Option<Variables>, ListingError> {
        let are_hashes = hashes
            .iter()
            .all(|hash| Oid::from_hex(hash.as_bytes()).is_some());
        if !are_hashes || !has_own_git(folder, self.links, self.platform.path_rules) {
            return Ok(None);
        }
        Ok(self.open(folder)?.map(|(env, _)| env))
    }

    /// The read environment of the checkout at `folder`, in which git takes no repository above it, and its HEAD,
    /// empty without a commit. `None` when `folder` is not the top of the work tree that git finds.
    fn open(&mut self, folder: &str) -> Result<Option<(Variables, Vec<u8>)>, ListingError> {
        let Some(ceiling) = ceiling(folder, self.links, self.platform.path_rules) else {
            return Ok(None);
        };
        let mut base = self.base.clone();
        if self.platform.ignore_env_case {
            base.retain(|name, _| !name.eq_ignore_ascii_case(CEILING));
        }
        base.insert(CEILING.into(), ceiling);

        let env = self.read_env(base.clone(), None);
        let cancel = self.cancel;
        let mut new = || self.git(folder, &env, &[]);
        let mut gits = Gits {
            new: &mut new,
            cancel,
        };
        let mut listing = gits.command(&DRIVERS);
        // First comes the way up to the top of the work tree, which must be empty. It is not when `core.worktree` names
        // another folder, nor when git went on above a `.git` folder that is no repository. The ceiling does not always
        // stop that: git splits it at `:` or `;` and compares it letter by letter.
        let args = ["rev-parse", "--show-cdup", "--verify", "-q", "HEAD"];
        let mut head = self.git(folder, &env, &args);
        for git in [&mut listing, &mut head] {
            git.allowed_exit_codes = NO_MATCH.into();
        }
        let [listing, head] = run_both(
            cancel,
            |cancel| Ok(listing.run(cancel)?.stdout),
            |cancel| Ok(head.run(cancel)?.stdout),
        )?;
        let Some(head) = head.strip_prefix(b"\n") else {
            return Ok(None);
        };
        let env = self.read_env(base, Some(drivers(&records(&listing)?)?));
        Ok(Some((env, only_line(head).into())))
    }

    // MARK: - The list

    /// Adds the submodules of the worktree at `folder` to `found`; `prefix` goes before their paths.
    fn list_level(
        &mut self,
        folder: &str,
        env: &Variables,
        prefix: &str,
        depth: usize,
        found: &mut Vec<Submodule>,
    ) -> Result<(), ListingError> {
        let Some(modules) = self.modules(folder, env)? else {
            return Ok(());
        };
        let links = self.links_of(folder, env, &["ls-files", "-s", "-z"], modules)?;
        let args = ["config", "-z", "--get-regexp", r"^submodule\..*\.url$"];
        let mut urls = self.git(folder, env, &args);
        urls.allowed_exit_codes = NO_MATCH.into();
        let urls = urls.run(self.cancel)?.stdout;
        let initialized: HashSet<_> = variables(&urls).map(|(name, ..)| name).collect();

        // One after the other, so that many submodules do not start dozens of gits.
        for Link { module, hash } in links {
            if found.len() >= MAX_SUBMODULES {
                break;
            }
            let state = if initialized.contains(&*module.name) {
                State::NotCheckedOut
            } else {
                State::NotInitialized
            };
            let place = found.len();
            found.push(Submodule {
                name: text(&module.name),
                path: format!("{prefix}{}", module.path),
                url: module.url,
                branch: module.branch,
                recorded: hash,
                state,
                changes: 0,
            });
            if !is_checkout_in(folder, &module.path, self.links, self.platform.path_rules) {
                continue;
            }
            let checkout = joined(folder, &module.path);
            let Some(Some(read)) = unless_broken(self.checkout(&checkout))? else {
                continue;
            };
            let submodule = &mut found[place];
            submodule.state = read.state;
            submodule.changes = read.changes;
            let prefix = format!("{}/", submodule.path);
            if depth < MAX_DEPTH {
                let nested = self.list_level(&checkout, &read.env, &prefix, depth + 1, found);
                if unless_broken(nested)?.is_none() {
                    found.truncate(place + 1);
                }
            }
        }
        Ok(())
    }

    /// The state of the checkout at `folder`; `None` without a commit.
    fn checkout(&mut self, folder: &str) -> Result<Option<Checkout>, ListingError> {
        let Some((env, head)) = self.open(folder)? else {
            return Ok(None);
        };
        let mut branch = self.git(folder, &env, &["symbolic-ref", "-q", "--short", "HEAD"]);
        branch.allowed_exit_codes = NO_MATCH.into();
        let mut status = self.git(folder, &env, &[]);
        status.max_stdout_bytes = Some(MAX_STATUS);
        let [branch, status] = run_both(
            self.cancel,
            |cancel| Ok(branch.run(cancel)?.stdout),
            |cancel| read_status(status, cancel),
        )?;
        let (head, branch) = (&*head, only_line(&branch));
        Ok(Oid::from_hex(head).map(|_| Checkout {
            state: State::CheckedOut {
                head: text(head),
                branch: (!branch.is_empty()).then(|| text(branch)),
            },
            changes: parse_status(&status).entries.len(),
            env,
        }))
    }

    /// The entries of `.gitmodules` that have a path; `None` without any. The first value of a variable counts, as for
    /// git, and so does the first entry of a path.
    fn modules(
        &mut self,
        folder: &str,
        env: &Variables,
    ) -> Result<Option<Vec<Module>>, ListingError> {
        if kind_at(&joined(folder, ".gitmodules")) != Some(Kind::File) {
            return Ok(None);
        }
        let args = [
            "config",
            "-z",
            // Its includes could name any file.
            "--no-includes",
            "--file",
            ".gitmodules",
            "--get-regexp",
            r"^submodule\..*\.(path|url|branch)$",
        ];
        let mut listing = self.git(folder, env, &args);
        listing.allowed_exit_codes = NO_MATCH.into();
        let listing = listing.run(self.cancel)?.stdout;
        let modules = modules(&listing, self.platform.path_rules);
        Ok((!modules.is_empty()).then_some(modules))
    }

    /// The links to commits that `command` lists for the paths of `modules`.
    fn links_of(
        &mut self,
        folder: &str,
        env: &Variables,
        command: &[&str],
        modules: Vec<Module>,
    ) -> Result<Vec<Link>, ListingError> {
        let paths: Vec<_> = modules.iter().map(|module| &*module.path).collect();
        let args = [&["--literal-pathspecs"], command, &["--"], &paths].concat();
        let listing = self.git(folder, env, &args).run(self.cancel)?.stdout;
        Ok(links(&listing, modules))
    }
}

/// Runs two gits at once. Each has an error of its own: that of one must not stop the other, which may be about to time
/// out, and that counts more.
fn run_both(
    cancel: &CancelToken,
    first: impl FnOnce(&CancelToken) -> Result<Vec<u8>, GitError>,
    second: impl FnOnce(&CancelToken) -> Result<Vec<u8>, GitError> + Send,
) -> Result<[Vec<u8>; 2], GitError> {
    let (first, second, ()) = run_together(
        cancel,
        |cancel| Ok(first(cancel)),
        |cancel| Ok(second(cancel)),
        |_| Ok(()),
    )?;
    let results = [first, second];
    for worst in [GitError::Cancelled, GitError::Timeout] {
        if results.contains(&Err(worst.clone())) {
            return Err(worst);
        }
    }
    let [first, second] = results;
    Ok([first?, second?])
}

struct Checkout {
    state: State,
    changes: usize,
    env: Variables,
}

/// `None` when git could not read the repository. A git that was stopped says nothing about it, and a driver that
/// cannot be turned off is no reason to read on.
fn unless_broken<T>(read: Result<T, ListingError>) -> Result<Option<T>, ListingError> {
    match read {
        Ok(read) => Ok(Some(read)),
        Err(ListingError::Git(error))
            if !matches!(error, GitError::Cancelled | GitError::Timeout) =>
        {
            Ok(None)
        }
        Err(error) => Err(error),
    }
}

// MARK: - Git's output

struct Module {
    /// As git wrote it.
    name: Vec<u8>,
    path: String,
    url: Option<String>,
    branch: Option<String>,
}

struct Link {
    module: Module,
    hash: String,
}

fn text(bytes: &[u8]) -> String {
    String::from_utf8_lossy(bytes).into_owned()
}

/// The name, the variable and the value of each `submodule.<name>.<variable>` that has a value. The name may have dots.
fn variables(listing: &[u8]) -> impl Iterator<Item = (&[u8], &[u8], &[u8])> {
    words(listing, 0).filter_map(|record| {
        let (key, value) = entry(record);
        let rest = key.strip_prefix(b"submodule.")?;
        let dot = rest.iter().rposition(|&byte| byte == b'.')?;
        let (name, variable) = (&rest[..dot], &rest[dot + 1..]);
        (!name.is_empty()).then_some((name, variable, value?))
    })
}

fn modules(listing: &[u8], rules: PathRules) -> Vec<Module> {
    let mut names = Vec::new();
    let mut values = HashMap::new();
    for (name, variable, value) in variables(listing) {
        names.push(name);
        values.entry((name, variable)).or_insert(value);
    }
    let mut paths = HashSet::new();
    let modules = names.into_iter().filter_map(|name| {
        let value = |variable: &'static [u8]| values.get(&(name, variable)).copied();
        // It must name what git names.
        let path = str::from_utf8(value(b"path")?).ok()?;
        // A name that comes again has the same path again.
        (is_safe_path(path, rules) && paths.insert(path)).then(|| Module {
            name: name.into(),
            path: path.into(),
            url: value(b"url").map(text),
            branch: value(b"branch").map(text),
        })
    });
    modules.take(MAX_SUBMODULES).collect()
}

/// `<mode> <hash> <stage>\t<path>` of `ls-files` or `<mode> commit <hash>\t<path>` of `ls-tree`, in git's order.
fn links(listing: &[u8], modules: Vec<Module>) -> Vec<Link> {
    let modules = modules.into_iter();
    let mut modules: HashMap<_, _> = modules
        .map(|module| (module.path.clone().into_bytes(), module))
        .collect();
    let links = words(listing, 0).filter_map(|record| {
        let (fields, path) = split_once(record, b'\t')?;
        let fields: Vec<_> = words(fields, b' ').collect();
        let hash = match fields[..] {
            [b"160000", b"commit", hash] | [b"160000", hash, b"0"] => hash,
            _ => return None,
        };
        Oid::from_hex(hash)?;
        // Taken out: only the first link of a path counts.
        let module = modules.remove(path)?;
        Some(Link {
            module,
            hash: text(hash),
        })
    });
    links.collect()
}

/// Records of `%m %H %at %D %an %s` with \x1f between them. The subject comes last, so it may hold anything.
fn commits(log: &[u8]) -> Vec<Commit> {
    let commits = words(log, 0).filter_map(|record| {
        let fields: Vec<_> = record.splitn(6, |&byte| byte == 0x1f).collect();
        let [mark, hash, at, refs, author, subject] = fields[..] else {
            return None;
        };
        Oid::from_hex(hash)?;
        let refs = text(refs);
        let refs = refs.split(", ").filter(|name| !name.is_empty());
        Some(Commit {
            hash: text(hash),
            subject: text(subject),
            author: text(author),
            time: time(at)?,
            refs: refs.map(Into::into).collect(),
            is_new: mark != b"<",
        })
    });
    commits.collect()
}

// MARK: - Folders

/// Whether git may read `folder` as a submodule's checkout in the worktree `parent`: it is below that, with no `.git`
/// on the way and by `rules` nothing that leads elsewhere, `links` lets the way through, and it has its own `.git`.
/// Without one git would read the repository around it.
pub fn is_checkout(folder: &str, parent: &str, links: Links, rules: PathRules) -> bool {
    let path = paths::relative(parent, folder, rules);
    path.is_some_and(|(path, _)| is_checkout_in(parent, &path, links, rules))
}

fn is_checkout_in(parent: &str, path: &str, links: Links, rules: PathRules) -> bool {
    // On Windows also before anything is touched: a name there can lead to a share or a device.
    if !is_safe_path(path, rules) {
        return false;
    }
    let folder = joined(parent, path);
    let is_way_open = match links {
        Links::Inside => {
            let places = real_path(&folder).zip(real_path(parent));
            places.is_some_and(|(folder, parent)| {
                folder != parent && Path::new(&folder).starts_with(parent)
            })
        }
        Links::Refuse => {
            let ends = path.match_indices(|c| is_separator(c, rules));
            let mut ends = ends.map(|(end, _)| end);
            ends.all(|end| kind_at(&joined(parent, &path[..end])) == Some(Kind::Folder))
        }
    };
    is_way_open && has_own_git(&folder, links, rules)
}

fn has_own_git(folder: &str, links: Links, rules: PathRules) -> bool {
    let git = joined(folder, ".git");
    let is_there = match links {
        Links::Inside => real_path(&git).is_some(),
        Links::Refuse => {
            kind_at(trimmed(folder)) == Some(Kind::Folder)
                && matches!(kind_at(&git), Some(Kind::File | Kind::Folder))
        }
    };
    is_there && (rules != PathRules::Windows || is_near(folder, &git).is_some())
}

/// `None` when git would go to a server to open the repository of the checkout at `folder`, whose `.git` is `git`: on
/// Windows even a look at one can send the user's credentials there. The folders of the repository must exist; only
/// its config may name a work tree that is gone. A `.git` that is itself a link counts as one that would.
fn is_near(folder: &str, git: &str) -> Option<()> {
    let is_folder = |path: &String| kind_near(folder, path) == Some(Kind::Folder);
    let git_folder = match kind_at(git)? {
        Kind::Folder => git.into(),
        Kind::File => named_folder(git, "gitdir: ").filter(is_folder)?,
        _ => return None,
    };
    let common_file = joined(&git_folder, "commondir");
    let common_folder = match kind_at(&common_file)? {
        Kind::Missing => git_folder.clone(),
        Kind::File => named_folder(&common_file, "").filter(is_folder)?,
        _ => return None,
    };
    for config in [
        joined(&common_folder, "config"),
        joined(&git_folder, "config.worktree"),
    ] {
        match kind_at(&config)? {
            Kind::Missing => {}
            Kind::File => {
                let content = read_small(&config)?;
                let paths = work_trees(&content);
                // Git writes one. Each costs a look that cannot be stopped.
                if paths.len() > 4 {
                    return None;
                }
                for path in paths {
                    let path = include_target(path?, Some(&config), None, PathRules::Windows)?;
                    kind_near(folder, &path)?;
                }
            }
            _ => return None,
        }
    }
    Some(())
}

/// What stands at the absolute `path` when that is on a drive of this computer, or else on the drive or share of the
/// checkout at `folder`, which the user opened; there no link counts. `None` for any other place, which is not touched.
fn kind_near(folder: &str, path: &str) -> Option<Kind> {
    const RULES: PathRules = PathRules::Windows;
    if !is_unc_or_device(path, RULES)
        && let Some(found) = look(path)
    {
        return Some(found.kind);
    }
    // The first part of these is no server.
    let (root, _) = paths::root(path, RULES);
    if root.starts_with(r"\\?\") || root.starts_with(r"\\.\") {
        return None;
    }
    let (way, _) = paths::relative(folder, path, RULES)?;
    let mut current = trimmed(folder).to_owned();
    for name in way.split('/').filter(|name| *name != ".") {
        if name == ".." {
            current.truncate(current.rfind(|c| is_separator(c, RULES))?);
            continue;
        }
        current = joined(&current, name);
        match kind_at(&current).filter(|_| is_certain_name(name, RULES))? {
            Kind::Folder => {}
            other => return Some(other),
        }
    }
    Some(Kind::Folder)
}

/// The value of each `worktree` in a config, whatever its section; `None` for one that is not written as git itself
/// writes the path of a submodule. Git follows no include for it.
fn work_trees(config: &[u8]) -> Vec<Option<&str>> {
    const KEY: &[u8] = b"worktree";
    let mut found = Vec::new();
    for line in config.split(|&byte| byte == b'\n') {
        for (at, key) in line.windows(KEY.len()).enumerate() {
            let before = line[..at].last();
            let is_longer =
                before.is_some_and(|byte| byte.is_ascii_alphanumeric() || *byte == b'-');
            let rest = line[at + KEY.len()..].trim_ascii_start();
            let Some(value) = rest.strip_prefix(b"=") else {
                continue;
            };
            if is_longer || !key.eq_ignore_ascii_case(KEY) {
                continue;
            }
            let value = value.trim_ascii();
            let quoted = value.strip_prefix(b"\"");
            let quoted = quoted.and_then(|value| value.strip_suffix(b"\""));
            // Without quotes these start a comment.
            let special: &[u8] = if quoted.is_some() { b"\"\\" } else { b"\"\\#;" };
            let value = quoted.unwrap_or(value);
            let is_plain = !value.iter().any(|byte| special.contains(byte));
            found.push(str::from_utf8(value).ok().filter(|_| is_plain));
        }
    }
    found
}

/// The folder above the checkout, in which git looks for no repository. On Windows it has `/` for `\`.
fn ceiling(folder: &str, links: Links, rules: PathRules) -> Option<String> {
    // What a link leads to can lie in another checkout.
    let folder = match links {
        Links::Inside => real_path(folder)?,
        Links::Refuse => trimmed(folder).into(),
    };
    let ceiling = Path::new(&folder).parent()?.to_str()?;
    Some(match rules {
        PathRules::Windows => ceiling.replace('\\', "/"),
        PathRules::Posix | PathRules::MacOs => ceiling.into(),
    })
}

/// Without the separators at its end, where a look would follow a link.
fn trimmed(folder: &str) -> &str {
    let trimmed = folder.trim_end_matches(|c| is_separator(c, PathRules::HOST));
    if trimmed.is_empty() { folder } else { trimmed }
}

fn joined(folder: &str, path: &str) -> String {
    let folder = folder.trim_end_matches(|c| is_separator(c, PathRules::HOST));
    let path = path.replace('/', MAIN_SEPARATOR_STR);
    format!("{folder}{MAIN_SEPARATOR}{path}")
}
