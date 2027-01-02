//! Changes of submodules: update, sync, add, remove, and the URL and the branch of one. Nothing is recorded: the undo
//! journal leaves submodules out.
//!
//! WHO WROTE IT. The names, paths, URLs, branches and update modes in `.gitmodules` come with the repository, so nobody
//! trusts them. A path reaches git behind a `--`, as a literal pathspec. A URL is looked at before git copies it to a
//! config, and again before git goes there. A name makes the keys of the config and the folder `modules/<name>` in git's
//! folder, which must lie in there and not in the git folder of another submodule. No `protocol.*.allow` is set here, and
//! no fetch or clone of a submodule counts as one that the user asked for (`network::run_decided`).
//!
//! WHOSE REPOSITORY. Git goes up to the next repository when there is none in the folder of a submodule. So the folders
//! above are barred, and git itself must say that the checkout has a repository of its own (`Level::open`), before the
//! gate or a fetch looks at it.
//!
//! WHOSE GIT FOLDER. The name in `.gitmodules` says which folder in `modules` belongs to a path, and another commit can
//! say it differently. So what the disk says counts too: where the `.git` of each checkout leads, by the folder itself
//! and not by its name. An update takes no git folder that another submodule of the index uses, and `remove` deletes none
//! that anybody else can use.
//!
//! ONE LEVEL AT A TIME. No git goes into nested submodules by itself: each level is read once the checkout or the sync
//! above it is done, and the gate is asked for each submodule alone. The token is in the fetch or the clone and
//! never in what follows: a checkout runs the filters and hooks of the submodule, and it fetches nothing.

use std::collections::{BTreeMap, BTreeSet};
use std::ffi::OsString;
use std::fs::{self, DirEntry};
use std::io;
use std::path::{MAIN_SEPARATOR, Path, PathBuf};
use std::time::Instant;

use serde::{Deserialize, Serialize};

use super::guards::{escaped, listed_path, require_no_links};
use super::network::{Asked, Network, run_decided, time_left};
use super::repo_state::local_git_path;
use super::{
    MALFORMED, NameKind, OpsError, Repo, batches, command, is_control_or_format, is_full_id,
    only_id, require_name, run, run_allowing, write_command, write_to_paths,
};
use crate::base::paths::{self, PathRules, is_safe_path};
use crate::base::redact;
use crate::git_env::cache::{include_target, named_folder};
use crate::git_env::gate::{Decision, Target};
use crate::git_env::guard::{OWN_WORK_TREE, has_near_repository, joined};
use crate::git_env::listings::{Gits, ListingError, Submodules, entry, lines, records};
use crate::git_env::signature::{EntryKind, disk_path, is_same_file, real_path};
use crate::process::{CancelToken, FailureClass, GitCommand, GitError};
use crate::read::submodules::{CEILING, Links, MAX_DEPTH, Reader, State, ceiling, is_checkout};
use crate::repo_paths::{first_link_in, first_link_or, kind, remove_tree};

/// What is wrong with a submodule, or with what the user gives it.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Invalid {
    Url,
    Path,
    /// Its folder in `modules` would lie outside, behind a link, or in the git folder of another submodule or around it.
    Name,
    /// `.gitmodules` has none at this path, or more than one.
    NotASubmodule,
    /// What is in its folder is no repository, or that of the repository around it.
    NotOwnRepository,
}

fn invalid(what: Invalid, value: &str) -> OpsError {
    let value = match what {
        // Nobody has looked at its characters.
        Invalid::Name => redact::one_line(value),
        _ => value.into(),
    };
    OpsError::InvalidSubmodule { what, value }
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct Failure {
    /// From the top of the first repository, as all paths here; empty for that repository itself.
    pub path: String,
    /// For the user: what git says when git failed.
    pub message: String,
}

/// One that was left alone, because the config or `.gitmodules` wants something else than a checkout.
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct Skipped {
    pub path: String,
    /// `rebase`, `merge`, `none` or `!<command>`.
    pub mode: String,
}

// MARK: - Update

#[derive(Clone, Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Update {
    /// All when there is none.
    pub paths: Vec<String>,
    /// Whether one that is not in the config is put there first. Else it is left alone.
    pub initialize: bool,
    /// Whether the submodules in each one follow.
    pub recursive: bool,
    /// For a discard: the update mode does not count, and one that is not in the config is a failure when it is on
    /// another commit.
    pub restoring: bool,
}

#[derive(Default)]
struct Report {
    failures: Vec<Failure>,
    skipped: Vec<Skipped>,
}

impl Report {
    fn finish(self) -> Result<Vec<Skipped>, OpsError> {
        let Self { failures, skipped } = self;
        if failures.is_empty() {
            Ok(skipped)
        } else {
            Err(OpsError::SubmodulesFailed { failures, skipped })
        }
    }
}

/// Checks out the commits that the index has. One that fails does not stop the others, but a link does when
/// `Rules::links` refuses it. The caller has the turn in the lane, here and in all that follow.
pub fn update(
    repo: &mut Repo,
    network: &Network,
    request: &Update,
) -> Result<Vec<Skipped>, OpsError> {
    for path in &request.paths {
        require_path(repo, path)?;
    }
    if !has_gitmodules(repo) && request.paths.is_empty() {
        return Ok(Vec::new());
    }
    let mut report = Report::default();
    Level::top(repo, network)?.update(request, &request.paths, &mut report)?;
    report.finish()
}

/// For a discard: puts the submodules at `paths`, which have a `.git`, back on the commits that the index has. The paths
/// start at `top`, that of the worktree. One whose path is refused is a failure like any other.
pub(super) fn restore(
    repo: &mut Repo,
    network: &Network,
    top: &str,
    paths: &[String],
) -> Result<(), OpsError> {
    if paths.is_empty() {
        return Ok(());
    }
    let request = Update {
        paths: Vec::new(),
        initialize: false,
        recursive: false,
        restoring: true,
    };
    let mut report = Report::default();
    in_folder(repo, top, &[], |repo| {
        Level::top(repo, network)?.update(&request, paths, &mut report)
    })?;
    report.finish().map(drop)
}

/// Why a submodule was left alone after its pointer moved.
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(tag = "reason", rename_all = "snake_case")]
pub enum Reason {
    /// There was none before.
    NotRecordedBefore,
    /// As in `Skipped`.
    UpdateMode {
        mode: String,
    },
    /// It was not on the commit from before.
    Moved,
    OnBranch {
        branch: String,
    },
    /// It has changes or untracked files.
    Dirty,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct LeftAlone {
    pub path: String,
    #[serde(flatten)]
    pub reason: Reason,
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize)]
pub struct AutoUpdate {
    pub updated: Vec<String>,
    pub skipped: Vec<LeftAlone>,
    pub failed: Vec<Failure>,
}

/// After something moved the pointers of submodules away from `before`, the commits by path: checks out the new commit
/// in each one that nobody has touched, and in those in it. One that is not in the config or not checked out is not
/// even named. Only a cancel is an error.
pub fn auto_update(
    repo: &mut Repo,
    network: &Network,
    before: &BTreeMap<String, String>,
) -> Result<AutoUpdate, OpsError> {
    let mut report = AutoUpdate::default();
    if !has_gitmodules(repo) {
        return Ok(report);
    }
    let result = Level::top(repo, network).and_then(|mut top| top.auto_update(before, &mut report));
    if let Err(error) = result {
        report.failed.push(failure(String::new(), error)?);
    }
    Ok(report)
}

/// The failure of the submodule at `path`. A cancel is none.
fn failure(path: String, error: OpsError) -> Result<Failure, OpsError> {
    if is_cancel(&error) {
        return Err(error);
    }
    let message = message(&error);
    Ok(Failure { path, message })
}

fn is_cancel(error: &OpsError) -> bool {
    matches!(error, OpsError::Git(GitError::Cancelled))
}

/// The report has nothing else about an error, so each has a sentence, that of the apps. Paths and names in it can come
/// from the repository.
fn message(error: &OpsError) -> String {
    let shown = redact::one_line;
    match error {
        OpsError::Git(error) | OpsError::Listing(ListingError::Git(error)) => git_message(error),
        OpsError::Listing(ListingError::Malformed) => "git wrote something unexpected.".into(),
        OpsError::Listing(
            ListingError::FilterDriverNotUtf8
            | ListingError::DiffDriverNotUtf8
            | ListingError::CredentialHelperNotUtf8,
        ) => "A name in the git config is not valid UTF-8.".into(),
        OpsError::Listing(ListingError::RepoSetsNetworkConfig { keys }) => {
            let keys = shown(&keys.join(", "));
            format!("The repository sets its own http or proxy config ({keys}).")
        }
        OpsError::TokenWithheld { error, .. } => message(error),
        OpsError::InvalidSubmodule { what, value } => {
            let value = shown(value);
            match what {
                Invalid::Url => format!(
                    "\"{value}\" is not a submodule URL Histq accepts (https, ssh or a relative path)."
                ),
                Invalid::Path => format!("\"{value}\" is not a valid submodule folder."),
                Invalid::Name => format!("The submodule name \"{value}\" is not safe to use."),
                Invalid::NotASubmodule => format!("{value} is not a submodule of this repository."),
                Invalid::NotOwnRepository => {
                    format!("{value} has no usable repository of its own.")
                }
            }
        }
        OpsError::PathInsideLink(path) | OpsError::UnsafePath(path) => format!(
            "\"{}\" could lead outside the repository (through a link to another folder, such as a symbolic link \
             or junction, or through \"..\"), so Histq does not change it.",
            shown(path)
        ),
        OpsError::UnreadablePath(path) => {
            format!("{} is not a name Histq can read (not UTF-8).", shown(path))
        }
        OpsError::GitDirOnShare(path) => {
            let path = shown(path);
            format!("The git folder {path} is on a server Histq does not connect to.")
        }
        OpsError::Disk { path, error } => {
            let (path, error) = (shown(path), shown(error));
            format!("{path} could not be written or deleted: {error}.")
        }
        OpsError::Unsupported(what) => format!("Histq does not support {}.", shown(what)),
        OpsError::AskPassMissing => {
            "histq-askpass.exe is missing next to Histq, so git network commands do not run.".into()
        }
        // None of these comes from an update.
        OpsError::AutostashKept(_)
        | OpsError::UndoFailed(_)
        | OpsError::InvalidName { .. }
        | OpsError::NoPaths
        | OpsError::RebaseWouldConflict { .. }
        | OpsError::HeadMoved(_)
        | OpsError::StashNotFound(_)
        | OpsError::Patch(_)
        | OpsError::Todo(_)
        | OpsError::NoOperation
        | OpsError::PullWouldConflict { .. }
        | OpsError::PullNeedsCheckout { .. }
        | OpsError::PullRequestChanged
        | OpsError::NoCommonHistory
        | OpsError::FolderExists(_)
        | OpsError::CloneLeft { .. }
        | OpsError::DemoRefused { .. }
        | OpsError::InitRefused { .. }
        | OpsError::NotAWorktree(_)
        | OpsError::MainWorktree(_)
        | OpsError::CurrentWorktree(_)
        | OpsError::WorktreeInside(_)
        | OpsError::RemotesFailed { .. }
        | OpsError::RemoteGroupLoop(_)
        | OpsError::SubmodulesFailed { .. } => "git failed.".into(),
    }
}

fn git_message(error: &GitError) -> String {
    let shown = redact::one_line;
    match error {
        GitError::Failed { stderr_tail, .. } if !stderr_tail.is_empty() => stderr_tail.clone(),
        GitError::Failed { .. } => "git failed.".into(),
        GitError::Cancelled => "git was cancelled.".into(),
        GitError::Timeout => "git timed out.".into(),
        GitError::LaunchFailed(reason) | GitError::HostFailed(reason) => {
            format!("The program could not be run: {}.", shown(reason))
        }
        GitError::RefusedPlace { file, .. } if file == "arguments" => {
            "The remote may be a folder on another computer. Git was not started.".into()
        }
        GitError::RefusedPlace { file, place } => {
            let file = shown(file);
            let names = place.as_deref().map_or_else(
                || "may name a place on another computer".into(),
                |place| {
                    let place = shown(place);
                    format!("names a place that may be on another computer ({place})")
                },
            );
            format!("{file} {names}. Git was not started.")
        }
        GitError::TooMuchOutput { limit, .. } => format!("git wrote more than {limit} bytes."),
    }
}

/// A submodule of `.gitmodules` that the index has a commit for.
struct Entry {
    name: String,
    path: String,
    commit: String,
}

/// A repository on the way through the submodules: the one that the operation runs in, or a submodule.
struct Level<'a, 'b, N> {
    /// Its folder, or the git folder of a submodule that is not checked out.
    repo: &'a mut Repo<'b>,
    /// `&Network`, or `()` for what goes to no remote.
    network: N,
    /// What goes before the paths of its submodules.
    prefix: String,
    folders: GitFolders,
    /// The shared git folders of the repositories around it.
    around: Vec<String>,
    /// The paths of all submodules in the index, once somebody asked for them.
    gitlinks: Option<Vec<Vec<u8>>>,
}

/// Where git keeps a repository.
struct GitFolders {
    /// That of the worktree, which has the folder `modules`.
    own: String,
    /// Of all worktrees.
    common: String,
}

impl GitFolders {
    /// With the answer to `question`, one line.
    fn read(gits: &mut Gits, folder: &str, question: &str) -> Result<(Vec<u8>, Self), OpsError> {
        let args = [
            "rev-parse",
            question,
            "--path-format=absolute",
            "--git-dir",
            "--git-common-dir",
        ];
        let output = run(gits, &args)?;
        // A path with a line feed gives more.
        let [answer, own, common] = lines(&output)?[..] else {
            return Err(MALFORMED);
        };
        let local = |path| local_git_path(&listed_path(path)?, folder);
        let folders = Self {
            own: local(own)?,
            common: local(common)?,
        };
        Ok((answer.into(), folders))
    }

    fn of(repo: &mut Repo) -> Result<Self, OpsError> {
        let (_, folders) = Self::read(&mut repo.gits, repo.folder, "--is-bare-repository")?;
        Ok(folders)
    }
}

pub(super) fn is_same_folder(one: &str, other: &str) -> bool {
    one == other
        || real_path(one).is_some_and(|one| real_path(other) == Some(one))
        || is_same_file(one, other)
}

/// A submodule whose own repository git has found.
struct Place {
    path: String,
    /// Where its gits run: the checkout, or the git folder without one.
    folder: String,
    ceiling: String,
    is_git_folder: bool,
    folders: GitFolders,
}

/// What the gits in a folder need: they look for no repository in `ceiling` or above it, and those in a git folder for
/// no worktree elsewhere.
fn variables(ceiling: &str, is_git_folder: bool) -> Vec<(&str, &str)> {
    let mut variables = vec![(CEILING, ceiling)];
    variables.extend(is_git_folder.then_some(OWN_WORK_TREE));
    variables
}

impl<'a, 'b, N> Level<'a, 'b, N> {
    fn top(repo: &'a mut Repo<'b>, network: N) -> Result<Self, OpsError> {
        let folders = GitFolders::of(repo)?;
        Ok(Self {
            repo,
            network,
            prefix: String::new(),
            folders,
            around: Vec::new(),
            gitlinks: None,
        })
    }

    fn shown(&self, path: &str) -> String {
        format!("{}{path}", self.prefix)
    }

    /// The submodule at `path`, for gits in its worktree or in its `git_folder`. An error when git finds no repository
    /// there, or one around it.
    fn open(&mut self, path: &str, git_folder: Option<&str>) -> Result<Place, OpsError> {
        let result = self.find(path, git_folder);
        let is_unfit = matches!(
            result,
            Err(OpsError::Git(GitError::Failed { .. })
                | OpsError::InvalidSubmodule {
                    what: Invalid::NotOwnRepository,
                    ..
                })
        );
        if is_unfit && git_folder.is_none() && self.reconnect(path)? {
            return self.find(path, None);
        }
        result
    }

    /// Git leaves the folder of a submodule that has another path on another branch, and `core.worktree` names only the
    /// last one of both. No git works in the other one then, but an update of git itself corrects that. So this does it
    /// too, when the checkout at `path` is certainly that of its own git folder, and no other one in the index is.
    /// Whether something has changed.
    fn reconnect(&mut self, path: &str) -> Result<bool, OpsError> {
        let Some(name) = self.names()?.remove(path) else {
            return Ok(false);
        };
        let Ok(git_folder) = modules_folder(self.repo, &self.folders.own, &name) else {
            return Ok(false);
        };
        let checkout = joined(self.repo.folder, path);
        if !is_git_folder(&git_folder)
            || !leads_to(&checkout, &git_folder)
            || self.user_of(&git_folder, path)?.is_some()
        {
            return Ok(false);
        }
        match WorkTree::of(self.repo, &git_folder) {
            Ok(Some(old)) => old.correct(self.repo, &git_folder, &checkout),
            Err(error) if ends_all(&error) => Err(error),
            Ok(None) | Err(_) => Ok(false),
        }
    }

    /// The other submodule of the index whose checkout leads to `git_folder`.
    fn user_of(&mut self, git_folder: &str, path: &str) -> Result<Option<String>, OpsError> {
        if self.gitlinks.is_none() {
            self.gitlinks = Some(gitlinks(self.repo, &[])?);
        }
        let others = self.gitlinks.iter().flatten();
        let mut others = others.filter_map(|other| str::from_utf8(other).ok());
        let user = others.find(|&other| {
            other != path
                && self.is_checkout(other)
                && leads_to(&joined(self.repo.folder, other), git_folder)
        });
        Ok(user.map(Into::into))
    }

    fn find(&mut self, path: &str, git_folder: Option<&str>) -> Result<Place, OpsError> {
        let shown = self.shown(path);
        let not_own = || invalid(Invalid::NotOwnRepository, &shown);
        if self.around.len() >= MAX_DEPTH {
            let what = format!("submodules more than {MAX_DEPTH} levels deep");
            return Err(OpsError::Unsupported(what));
        }
        let folder = git_folder.map_or_else(|| joined(self.repo.folder, path), Into::into);
        let rules = self.repo.rules;
        let ceiling = ceiling(&folder, rules.links, rules.path).ok_or_else(not_own)?;
        // The way up to the top of the worktree. For a git folder, the folder itself.
        let (question, expected): (_, &[u8]) = match git_folder {
            None => ("--show-cdup", b""),
            Some(_) => ("--git-dir", b"."),
        };
        let is_git_folder = git_folder.is_some();
        let variables = variables(&ceiling, is_git_folder);
        let Gits { new, cancel } = &mut self.repo.gits;
        let mut new = || moved(new(), &folder, &variables, rules.path);
        let mut gits = Gits {
            new: &mut new,
            cancel,
        };
        let (answer, folders) = GitFolders::read(&mut gits, &folder, question)?;
        // The `.git` of a submodule can be a file that names a repository around it.
        let mut around = self.around.iter().chain([&self.folders.common]);
        if answer != expected || around.any(|other| is_same_folder(other, &folders.common)) {
            return Err(not_own());
        }
        Ok(Place {
            path: path.into(),
            folder,
            ceiling,
            is_git_folder,
            folders,
        })
    }

    /// Runs `work` in the submodule at `place`, with the `network` for there.
    fn at<M, T>(
        &mut self,
        place: Place,
        network: M,
        work: impl FnOnce(&mut Level<M>) -> Result<T, OpsError>,
    ) -> Result<T, OpsError> {
        let Place {
            path,
            folder,
            ceiling,
            is_git_folder,
            folders,
        } = place;
        let variables = variables(&ceiling, is_git_folder);
        let mut around = self.around.clone();
        around.push(self.folders.common.clone());
        let prefix = format!("{}{path}/", self.prefix);
        in_folder(self.repo, &folder, &variables, |repo| {
            work(&mut Level {
                repo,
                network,
                prefix,
                folders,
                around,
                gitlinks: None,
            })
        })
    }

    fn is_checkout(&self, path: &str) -> bool {
        let folder = joined(self.repo.folder, path);
        let rules = self.repo.rules;
        is_checkout(&folder, self.repo.folder, rules.links, rules.path)
    }

    /// The submodules of `.gitmodules` by path, but for those that nobody can tell apart, or whose path is not fit.
    fn names(&mut self) -> Result<BTreeMap<String, String>, OpsError> {
        let mut names = names_by_path(&in_gitmodules(self.repo, "path")?);
        names.retain(|path, _| is_submodule_path(path, self.repo.rules.path));
        Ok(names)
    }

    /// Those paths of `names` that are submodules in the index, in its order, each with its commit. One in conflict comes
    /// without a commit, once for each side.
    fn links(
        &mut self,
        names: &BTreeMap<String, String>,
    ) -> Result<Vec<(String, Option<String>)>, OpsError> {
        let paths: Vec<_> = names.keys().cloned().collect();
        let mut links = Vec::new();
        for paths in batches(&paths) {
            let mut args = vec!["--literal-pathspecs", "ls-files", "-s", "-z", "--"];
            args.extend(paths.iter().map(|path| &**path));
            let listing = run(&mut self.repo.gits, &args)?;
            for record in records(&listing)? {
                // `<mode> <id> <stage>\t<path>`. What is not UTF-8 is none of `names`.
                let Ok(record) = str::from_utf8(record) else {
                    continue;
                };
                let (fields, path) = record.split_once('\t').ok_or(MALFORMED)?;
                let fields: Vec<_> = fields.split(' ').collect();
                let ["160000", commit, stage] = fields[..] else {
                    continue;
                };
                // Git lists all in a folder too.
                if names.contains_key(path) {
                    links.push((path.into(), (stage == "0").then(|| commit.into())));
                }
            }
        }
        Ok(links)
    }
}

impl Level<'_, '_, &Network> {
    /// Whether `error` ends the whole update, and not only that of one submodule.
    fn stops(&self, error: &OpsError) -> bool {
        let is_refusal = matches!(
            error,
            OpsError::PathInsideLink(_) | OpsError::UnreadablePath(_) | OpsError::GitDirOnShare(_)
        );
        is_cancel(error) || (is_refusal && self.repo.rules.links == Links::Refuse)
    }

    /// The submodules at `paths`, or all, then those in each that was updated.
    fn update(
        &mut self,
        request: &Update,
        paths: &[String],
        report: &mut Report,
    ) -> Result<(), OpsError> {
        let entries = self.entries()?;
        let mut targets = Vec::new();
        if paths.is_empty() {
            targets.extend(&entries);
        }
        for path in paths {
            match entries.iter().find(|entry| entry.path == *path) {
                Some(entry) => targets.push(entry),
                None => report.failures.push(Failure {
                    path: self.shown(path),
                    message: format!("No submodule at {path}."),
                }),
            }
        }
        let mut updated = Vec::new();
        for target in targets {
            let result = self.update_target(target, request, report);
            if self.keep_failure(&target.path, result, report)? == Some(true) {
                updated.push(&target.path);
            }
        }
        for path in updated.into_iter().filter(|_| request.recursive) {
            if self.is_checkout(path) {
                let result = self.enter(path, None, |inner| inner.update(request, &[], report));
                self.keep_failure(path, result, report)?;
            }
        }
        Ok(())
    }

    /// Puts the error for the submodule at `path` into the report, unless it stops the update.
    fn keep_failure<T>(
        &self,
        path: &str,
        result: Result<T, OpsError>,
        report: &mut Report,
    ) -> Result<Option<T>, OpsError> {
        match result {
            Ok(value) => Ok(Some(value)),
            Err(error) if self.stops(&error) => Err(error),
            Err(error) => {
                report.failures.push(failure(self.shown(path), error)?);
                Ok(None)
            }
        }
    }

    /// Whether it was updated, and not left alone.
    fn update_target(
        &mut self,
        target: &Entry,
        request: &Update,
        report: &mut Report,
    ) -> Result<bool, OpsError> {
        let path = &*target.path;
        if request.restoring {
            require_folder(self.repo, &self.prefix, path, false)?;
            // Git names no submodule in its message.
            if leads_nowhere(self.repo, path) {
                return Err(invalid(Invalid::NotOwnRepository, path));
            }
        } else if let Some(mode) = self.other_mode(&target.name)? {
            let path = self.shown(path);
            report.skipped.push(Skipped { path, mode });
            return Ok(false);
        }
        let stored = Submodules::read(&mut self.repo.gits)?;
        let is_initialized = has_url(&stored, &target.name);
        if request.initialize || is_initialized {
            require_usual_place(&stored, &target.name)?;
        }
        if request.initialize {
            if !is_initialized {
                self.require_urls_to_copy(&target.name)?;
            }
            let init = ["--literal-pathspecs", "submodule", "init", "-q", "--", path];
            write_command(&mut self.repo.gits, &init).run(self.repo.gits.cancel)?;
        } else if !is_initialized {
            if request.restoring && self.head_of(path)?.as_ref() != Some(&target.commit) {
                report.failures.push(Failure {
                    path: self.shown(path),
                    message: format!("The submodule at {path} is not initialized."),
                });
            }
            return Ok(false);
        }
        self.update_one(target)?;
        Ok(true)
    }

    fn auto_update(
        &mut self,
        before: &BTreeMap<String, String>,
        report: &mut AutoUpdate,
    ) -> Result<(), OpsError> {
        for target in self.entries()? {
            let old = before.get(&target.path);
            if old == Some(&target.commit) {
                continue;
            }
            if let Err(error) = self.auto_update_one(&target, old, report) {
                report
                    .failed
                    .push(failure(self.shown(&target.path), error)?);
            }
        }
        Ok(())
    }

    fn auto_update_one(
        &mut self,
        target: &Entry,
        old: Option<&String>,
        report: &mut AutoUpdate,
    ) -> Result<(), OpsError> {
        let path = &*target.path;
        if !self.is_checkout(path) || is_damaged(self.repo, path) {
            return Ok(());
        }
        let stored = Submodules::read(&mut self.repo.gits)?;
        if !has_url(&stored, &target.name) {
            return Ok(());
        }
        let state = self.enter(path, None, |inner| {
            let folder = inner.repo.folder;
            Ok(inner.reader().state(folder)?)
        });
        let Some((State::CheckedOut { head, branch }, changes)) = state? else {
            return Ok(());
        };
        if head == target.commit {
            return Ok(());
        }
        let reason = if old.is_none() {
            Some(Reason::NotRecordedBefore)
        } else if let Some(mode) = self.other_mode(&target.name)? {
            Some(Reason::UpdateMode { mode })
        } else if old != Some(&head) {
            Some(Reason::Moved)
        } else if let Some(branch) = branch {
            let branch = redact::one_line(&branch);
            Some(Reason::OnBranch { branch })
        } else {
            (changes > 0).then_some(Reason::Dirty)
        };
        if let Some(reason) = reason {
            let path = self.shown(path);
            report.skipped.push(LeftAlone { path, reason });
            return Ok(());
        }
        require_usual_place(&stored, &target.name)?;
        self.update_one(target)?;
        report.updated.push(self.shown(path));
        self.enter(path, None, |inner| {
            let folder = inner.repo.folder;
            let before = inner.reader().recorded(folder, &head)?;
            inner.auto_update(&before.into_iter().collect(), report)
        })
    }

    // MARK: - One submodule

    /// Checks out the commit of `target`, and gets it first when it is missing.
    fn update_one(&mut self, target: &Entry) -> Result<(), OpsError> {
        self.check_out(target)?;
        let Entry { name, path, commit } = target;
        if self.head_of(path)?.as_ref() == Some(commit) {
            return Ok(());
        }
        // Git ends with 0 when it skips one.
        let (name, path) = (redact::one_line(name), redact::one_line(path));
        let text = format!(
            "git did not check out {commit} in {path}. Look at submodule.{name}.active in the config."
        );
        Err(super::failure(FailureClass::Other, text))
    }

    fn check_out(&mut self, target: &Entry) -> Result<(), OpsError> {
        let path = &*target.path;
        require_folder(self.repo, &self.prefix, path, false)?;
        let is_checkout = self.is_checkout(path);
        let mut git_folder = None;
        if !is_checkout || self.repo.rules.links == Links::Refuse {
            let modules = modules_folder(self.repo, &self.folders.own, &target.name)?;
            git_folder = (!is_checkout).then_some(modules);
        }
        let folder = joined(self.repo.folder, path);
        let not_own = || invalid(Invalid::NotOwnRepository, path);
        let not_empty = || {
            let path = redact::one_line(path);
            super::failure(
                FailureClass::Other,
                format!("The folder {path} is not empty."),
            )
        };
        if let Some(modules) = &git_folder {
            if kind(&joined(&folder, ".git")) != EntryKind::Missing {
                return Err(not_own());
            }
            if !Path::new(modules).is_dir() {
                return self.clone_one(target);
            }
            if !is_git_folder(modules) {
                return Err(not_own());
            }
            if !is_empty(&folder) {
                return Err(not_empty());
            }
            // Else one `HEAD` would be that of both. A folder that only another branch lists does not count: git takes
            // the git folder from there too.
            if let Some(other) = self.user_of(modules, path)? {
                let shown = [&*target.name, &*other, path].map(redact::one_line);
                let [name, other, path] = shown;
                let text = format!(
                    "The git folder \"modules/{name}\" is in use by {other}, so {path} was not checked out."
                );
                return Err(super::failure(FailureClass::Other, text));
            }
        }
        let git_folder = git_folder.as_deref();
        let commit = &*target.commit;
        let deadline = self.network.deadline();
        let has_commit = self.enter(path, git_folder, |inner| {
            let has_commit = inner.has_commit(commit)?;
            if !has_commit {
                inner.require_remotes()?;
            }
            Ok(has_commit)
        })?;
        if !has_commit {
            // Git takes one remote then, and no group, whatever the config says.
            let args = ["fetch", "--no-recurse-submodules", "--no-all"];
            self.fetch_in(path, git_folder, &args, deadline)?;
            let remote = self.enter(path, git_folder, |inner| {
                if inner.has_commit(commit)? {
                    return Ok(None);
                }
                inner.require_remotes()?;
                let remotes = inner.repo.gits.run(&["remote"])?;
                Ok(Some(match lines(&remotes)?[..] {
                    [only] => String::from_utf8_lossy(only).into_owned(),
                    _ => "origin".into(),
                }))
            })?;
            // It is on no branch there. Git too asks for it by its id then.
            if let Some(remote) = remote {
                let args = [
                    "fetch",
                    "--no-recurse-submodules",
                    "--end-of-options",
                    &remote,
                    commit,
                ];
                self.fetch_in(path, git_folder, &args, deadline)?;
            }
        }
        require_folder(self.repo, &self.prefix, path, true)?;
        if git_folder.is_some() && !is_empty(&folder) {
            // Git forces this checkout: there was none, so it expects no changes.
            return Err(not_empty());
        }
        let checkout = [
            "--literal-pathspecs",
            "submodule",
            "update",
            "--checkout",
            "--no-fetch",
            "--",
            path,
        ];
        write_command(&mut self.repo.gits, &checkout).run(self.repo.gits.cancel)?;
        Ok(())
    }

    /// Clones what is not here yet. The checkout is part of it: the new repository has no config of its own, and no hook
    /// runs, so nothing of the submodule sees the token.
    fn clone_one(&mut self, target: &Entry) -> Result<(), OpsError> {
        let path = &*target.path;
        require_folder(self.repo, &self.prefix, path, true)?;
        let key = format!("submodule.{}.url", target.name);
        require_stored(self.repo, &["--get-all", &key], false)?;
        let args = [
            "--literal-pathspecs",
            "submodule",
            "update",
            "--checkout",
            "--",
            path,
        ];
        let deadline = self.network.deadline();
        let (target, decision) = self.decide(path, deadline)?;
        run_for_submodule(self.repo, self.network, &args, &target, decision, deadline)
    }

    /// Runs the fetch `args` in the submodule at `path`, in the time until `deadline`.
    fn fetch_in(
        &mut self,
        path: &str,
        git_folder: Option<&str>,
        args: &[&str],
        deadline: Instant,
    ) -> Result<(), OpsError> {
        let place = self.open(path, git_folder)?;
        let (target, decision) = self.decide(path, deadline)?;
        self.at_with_network(place, |inner| {
            run_for_submodule(inner.repo, inner.network, args, &target, decision, deadline)
        })
    }

    /// What the gate says for the submodule at `path`, right before the git that goes to its remote. Only the repository
    /// around it knows the submodule.
    fn decide(&mut self, path: &str, deadline: Instant) -> Result<(Target, Decision), OpsError> {
        time_left(deadline, self.repo.gits.cancel)?;
        let target = Target::Submodule { path: path.into() };
        let decision = self.network.decide(self.repo, &target)?;
        Ok((target, decision))
    }

    /// Runs `work` in the submodule at `path`.
    fn enter<T>(
        &mut self,
        path: &str,
        git_folder: Option<&str>,
        work: impl FnOnce(&mut Level<&Network>) -> Result<T, OpsError>,
    ) -> Result<T, OpsError> {
        let place = self.open(path, git_folder)?;
        self.at_with_network(place, work)
    }

    fn at_with_network<T>(
        &mut self,
        place: Place,
        work: impl FnOnce(&mut Level<&Network>) -> Result<T, OpsError>,
    ) -> Result<T, OpsError> {
        let variables = variables(&place.ceiling, place.is_git_folder);
        let network = self.network.with(&variables);
        self.at(place, &network, work)
    }

    // MARK: - What it reads

    fn reader(&mut self) -> Reader<'_> {
        Reader {
            new_git: &mut *self.repo.gits.new,
            cancel: self.repo.gits.cancel,
            base: self.network.base.clone(),
            platform: &self.network.platform,
            links: self.repo.rules.links,
        }
    }

    /// In the order of the index. One in conflict is left out, and so is one that `names` leaves out.
    fn entries(&mut self) -> Result<Vec<Entry>, OpsError> {
        let mut names = self.names()?;
        let links = self.links(&names)?;
        let entries = links.into_iter().filter_map(|(path, commit)| {
            let commit = commit.filter(|commit| is_full_id(commit))?;
            let name = names.remove(&path)?;
            Some(Entry { name, path, commit })
        });
        Ok(entries.collect())
    }

    /// The update mode of the config, else that of `.gitmodules`, for one line. `None` for a checkout.
    fn other_mode(&mut self, name: &str) -> Result<Option<String>, OpsError> {
        let key = format!("submodule.{name}.update");
        let mode = match config(self.repo, &["--get", &key])? {
            None => config(self.repo, &[&IN_GITMODULES[..], &["--get", &key]].concat())?,
            mode => mode,
        };
        let mode = mode.filter(|mode| mode != "checkout");
        Ok(mode.map(|mode| redact::one_line(&mode)))
    }

    /// Before git copies the URL of `name` from `.gitmodules` to the config.
    fn require_urls_to_copy(&mut self, name: &str) -> Result<(), OpsError> {
        let key = format!("submodule.{name}.url");
        let args = [&IN_GITMODULES[..], &["--get-all", &key]].concat();
        require_stored(self.repo, &args, true)
    }

    /// Before a fetch in here: the URLs of all remotes.
    fn require_remotes(&mut self) -> Result<(), OpsError> {
        require_stored(self.repo, &["--get-regexp", r"^remote\..*\.url$"], false)
    }

    /// Without asking a remote for it.
    fn has_commit(&mut self, commit: &str) -> Result<bool, OpsError> {
        let commit = format!("{commit}^{{commit}}");
        let args = ["cat-file", "-e", &commit];
        let mut git = command(&mut self.repo.gits, &args, &[0, 1, 128]);
        git.env.push(("GIT_NO_LAZY_FETCH".into(), "1".into()));
        Ok(git.run(self.repo.gits.cancel)?.exit_code == 0)
    }

    /// The commit that is checked out at `path`.
    fn head_of(&mut self, path: &str) -> Result<Option<String>, OpsError> {
        if !self.is_checkout(path) {
            return Ok(None);
        }
        self.enter(path, None, |inner| {
            let args = ["rev-parse", "--verify", "-q", "HEAD"];
            only_id(&run_allowing(&mut inner.repo.gits, &args, &[0, 1])?)
        })
    }
}

/// Runs `work` with the gits of `repo` in `folder`, as `moved` has them, and without a journal.
fn in_folder<T>(
    repo: &mut Repo,
    folder: &str,
    variables: &[(&str, &str)],
    work: impl FnOnce(&mut Repo) -> T,
) -> T {
    let Repo {
        gits,
        uncancelled,
        limits,
        rules,
        ..
    } = repo;
    let rules = *rules;
    let mut new = || moved((gits.new)(), folder, variables, rules.path);
    let mut new_late = || moved((uncancelled.new)(), folder, variables, rules.path);
    work(&mut Repo {
        gits: Gits {
            new: &mut new,
            cancel: gits.cancel,
        },
        uncancelled: Gits {
            new: &mut new_late,
            cancel: uncancelled.cancel,
        },
        folder,
        journal: None,
        limits: *limits,
        rules,
    })
}

/// `git` in the `folder` of a submodule, with these `variables` and no other value for one of them.
fn moved(
    mut git: GitCommand,
    folder: &str,
    variables: &[(&str, &str)],
    rules: PathRules,
) -> GitCommand {
    git.cwd = folder.into();
    let ignores_case = rules == PathRules::Windows;
    for (name, value) in variables {
        let is_same =
            |other: &str| other == *name || (ignores_case && other.eq_ignore_ascii_case(name));
        git.env
            .retain(|(other, _)| !other.to_str().is_some_and(is_same));
        git.env.push((name.into(), OsString::from(value)));
    }
    git
}

/// Runs the fetch or the clone of a submodule after the gate has said its `decision` for it.
fn run_for_submodule(
    repo: &mut Repo,
    network: &Network,
    args: &[&str],
    target: &Target,
    decision: Decision,
    deadline: Instant,
) -> Result<(), OpsError> {
    let (target, asked) = (Some(target), Asked::ByNobody);
    run_decided(repo, network, args, target, decision, asked, deadline).map(drop)
}

// MARK: - The config

/// Reads `.gitmodules` in the worktree alone: its includes could name any file.
const IN_GITMODULES: [&str; 3] = ["--no-includes", "--file", ".gitmodules"];

/// Whether there is a `.gitmodules` that git reads. It follows no link there.
fn has_gitmodules(repo: &Repo) -> bool {
    kind(&joined(repo.folder, ".gitmodules")) == EntryKind::File
}

/// Before git writes `.gitmodules`: through a link it would write any file.
fn require_no_linked_gitmodules(repo: &Repo) -> Result<(), OpsError> {
    let file = ".gitmodules";
    match kind(&joined(repo.folder, file)) {
        EntryKind::Missing | EntryKind::File => Ok(()),
        _ => Err(OpsError::PathInsideLink(file.into())),
    }
}

/// The value that `git config` prints for `args`; `None` without one.
fn config(repo: &mut Repo, args: &[&str]) -> Result<Option<String>, OpsError> {
    let args = [&["config", "-z"], args].concat();
    let output = command(&mut repo.gits, &args, &[0, 1]).run(repo.gits.cancel)?;
    let value = String::from_utf8_lossy(&output.stdout);
    Ok((output.exit_code == 0).then(|| value.trim_end_matches('\0').into()))
}

fn has_url(stored: &Submodules, name: &str) -> bool {
    let mut names = stored.urls.iter().map(|(name, _)| name);
    names.any(|other| other == name.as_bytes())
}

/// An error when git takes another git folder for the submodule `name` than `modules_folder`. Nobody looks at that one.
fn require_usual_place(stored: &Submodules, name: &str) -> Result<(), OpsError> {
    if !stored.places(name) {
        return Ok(());
    }
    let what = "submodules whose git folder the config places (submodule.<name>.gitdir or \
                extensions.submodulePathConfig)";
    Err(OpsError::Unsupported(what.into()))
}

/// A name and a value of `.gitmodules`.
type Setting = (Vec<u8>, Vec<u8>);

/// All `submodule.<name>.<variable>` in `.gitmodules`, also those that come again.
fn in_gitmodules(repo: &mut Repo, variable: &str) -> Result<Vec<Setting>, OpsError> {
    if !has_gitmodules(repo) {
        return Ok(Vec::new());
    }
    let pattern = format!(r"^submodule\..*\.{variable}$");
    let lookup = ["--get-regexp", &pattern];
    let args = [&["config", "-z"], &IN_GITMODULES[..], &lookup].concat();
    let listing = run_allowing(&mut repo.gits, &args, &[0, 1])?;
    let end = format!(".{variable}");
    let values = records(&listing)?.into_iter().filter_map(|record| {
        let (key, value) = entry(record);
        let name = key.strip_prefix(b"submodule.")?;
        let name = name.strip_suffix(end.as_bytes())?;
        (!name.is_empty()).then_some((name.to_vec(), value?.to_vec()))
    });
    Ok(values.collect())
}

/// The names by path, for each path that comes only once and whose name has no other one. Git takes the last path of a
/// name in the worktree's file, and the first one in that of a commit: `modules/<name>` can be the git folder of either.
/// What is not UTF-8 is left out.
fn names_by_path(paths: &[Setting]) -> BTreeMap<String, String> {
    let mut names: BTreeMap<_, Vec<_>> = BTreeMap::new();
    let mut counts: BTreeMap<_, usize> = BTreeMap::new();
    for (name, path) in paths {
        names.entry(path).or_default().push(name);
        *counts.entry(name).or_default() += 1;
    }
    let names = names.into_iter().filter_map(|(path, names)| {
        let [name] = names[..] else {
            return None;
        };
        if counts[name] > 1 {
            return None;
        }
        let text = |bytes: &[u8]| str::from_utf8(bytes).ok().map(String::from);
        Some((text(path)?, text(name)?))
    });
    names.collect()
}

/// Every value that `git config` lists for `lookup` must be a URL that git may get. With `--get-regexp` a key comes
/// before each.
fn require_stored(repo: &mut Repo, lookup: &[&str], in_file: bool) -> Result<(), OpsError> {
    let has_keys = lookup.contains(&"--get-regexp");
    let args = [&["config", "-z"], lookup].concat();
    let listing = run_allowing(&mut repo.gits, &args, &[0, 1])?;
    for record in records(&listing)? {
        let url = if has_keys {
            entry(record).1.unwrap_or_default()
        } else {
            record
        };
        require_stored_url(repo, url, in_file)?;
    }
    Ok(())
}

fn require_stored_url(repo: &Repo, url: &[u8], in_file: bool) -> Result<(), OpsError> {
    let text = str::from_utf8(url);
    if text.is_ok_and(|url| is_stored_url(url, in_file, repo.rules.path)) {
        return Ok(());
    }
    let shown = text.map_or_else(|_| escaped(url), redact::one_line);
    Err(invalid(Invalid::Url, &shown))
}

// MARK: - Folders

/// Before git reads or writes in the folder of the submodule at `path`; before it writes, also for all that is in there
/// with `goes_deep`. When links are refused there may be none on the way, at the folder, at its `.git` and in it. Else
/// they must not lead out of the worktree.
fn require_folder(repo: &Repo, prefix: &str, path: &str, goes_deep: bool) -> Result<(), OpsError> {
    let refused = |path: &str| OpsError::PathInsideLink(format!("{prefix}{path}"));
    let folder = joined(repo.folder, path);
    if repo.rules.links == Links::Inside {
        let is_open = is_inside(&folder, repo.folder);
        return is_open.then_some(()).ok_or_else(|| refused(path));
    }
    require_no_links(repo.folder, [path].into_iter(), repo.rules.path)
        .map_err(|_| refused(path))?;
    match kind(&folder) {
        // Git itself refuses a file.
        EntryKind::Missing | EntryKind::File => return Ok(()),
        EntryKind::Folder => {}
        EntryKind::Link { .. } | EntryKind::Other => return Err(refused(path)),
    }
    let git = kind(&joined(&folder, ".git"));
    if matches!(git, EntryKind::Link { .. } | EntryKind::Other) {
        return Err(refused(&format!("{path}/.git")));
    }
    if goes_deep {
        let link = first_link_in(&folder, false, repo.gits.cancel);
        if let Some(link) = link.map_err(|_| GitError::Cancelled)? {
            let way = paths::relative(repo.folder, &link, PathRules::HOST);
            return Err(refused(&way.map_or(link, |(way, _)| way)));
        }
    }
    Ok(())
}

/// Whether `path` is below `folder` once all links on the way are followed.
fn is_inside(path: &str, folder: &str) -> bool {
    let places = resolved(path).zip(real_path(folder));
    places.is_some_and(|(path, folder)| path != Path::new(&folder) && path.starts_with(folder))
}

/// `path` without the links on the way. What is missing counts by its name.
fn resolved(path: &str) -> Option<PathBuf> {
    resolved_by(real_path, path)
}

/// The same by the names that the disk has, to compare what git writes with what the caller does: on Windows a folder has
/// more than one name.
fn place_on_disk(path: &str) -> Option<PathBuf> {
    resolved_by(disk_path, path)
}

/// Whether two places can be one folder. Of a missing one nobody knows whether its name is a short one of Windows, or
/// whether the disk tells case apart.
fn may_be_same(one: &Option<PathBuf>, other: &Option<PathBuf>) -> bool {
    let (Some(one), Some(other)) = (one, other) else {
        return true;
    };
    let [one, other] = [one, other].map(|place| place.to_string_lossy());
    let may_be_short =
        |place: &str| cfg!(windows) && place.contains('~') && kind(place) == EntryKind::Missing;
    // In capitals first: some disks take "ß" for "ss".
    let folded = |place: &str| folded_folder(&place.to_uppercase());
    folded(&one) == folded(&other) || may_be_short(&one) || may_be_short(&other)
}

fn resolved_by(real: fn(&str) -> Option<String>, path: &str) -> Option<PathBuf> {
    let path = Path::new(path);
    let is_there = |path: &&Path| {
        let path = path.to_str();
        path.is_none_or(|path| kind(path) != EntryKind::Missing)
    };
    let there = path.ancestors().find(is_there)?;
    let rest = path.strip_prefix(there).ok()?;
    // None also for a link that leads nowhere.
    Some(Path::new(&real(there.to_str()?)?).join(rest))
}

/// Whether nothing would be written over in `folder`. The Finder leaves a file wherever it looks.
fn is_empty(folder: &str) -> bool {
    let is_nothing = |entry: io::Result<DirEntry>| {
        entry.is_ok_and(|entry| {
            let is_file = entry.file_type().is_ok_and(|kind| kind.is_file());
            is_file && entry.file_name() == ".DS_Store"
        })
    };
    match kind(folder) {
        EntryKind::Missing => true,
        EntryKind::Folder => fs::read_dir(folder).is_ok_and(|mut entries| entries.all(is_nothing)),
        EntryKind::File | EntryKind::Link { .. } | EntryKind::Other => false,
    }
}

/// Before a git that writes to the config of the submodule at `path`: a `.git` there can name the repository around it,
/// whose remote would get the URL then. Without one git goes nowhere.
fn require_own_repository(repo: &mut Repo, path: &str) -> Result<(), OpsError> {
    if has_dot_git(repo, path) {
        Level::top(repo, ())?.open(path, None)?;
    }
    Ok(())
}

fn has_dot_git(repo: &Repo, path: &str) -> bool {
    kind(&joined(&joined(repo.folder, path), ".git")) != EntryKind::Missing
}

/// Whether the `.git` of the submodule at `path` is a folder without a repository. To git nothing is checked out there.
fn is_damaged(repo: &Repo, path: &str) -> bool {
    let dot_git = joined(&joined(repo.folder, path), ".git");
    kind(&dot_git) == EntryKind::Folder && !is_git_folder(&dot_git)
}

/// Whether the `.git` of the submodule at `path` is there, but certainly no repository.
fn leads_nowhere(repo: &Repo, path: &str) -> bool {
    match git_folder_of(&joined(repo.folder, path)) {
        Ok(Some(named)) => {
            is_damaged(repo, path) || kind(&joined(&named, "HEAD")) == EntryKind::Missing
        }
        Ok(None) => false,
        Err(()) => true,
    }
}

/// The git folder of the submodule `name`, in the `git_folder` of the worktree around it. It can be missing.
fn modules_folder(repo: &Repo, git_folder: &str, name: &str) -> Result<String, OpsError> {
    let rules = repo.rules.path;
    if repo.rules.links == Links::Refuse {
        return strict_modules_folder(git_folder, name, rules);
    }
    let modules = joined(git_folder, "modules");
    let folder = joined(&modules, name);
    let is_name = !name.is_empty()
        && !paths::is_absolute(name, rules)
        && name.split('/').all(|part| part != "..");
    // `modules` can be a link itself.
    let is_open = || {
        let places = resolved(&folder).zip(real_path(git_folder));
        places.is_some_and(|(folder, git_folder)| {
            let modules = Path::new(&git_folder).join("modules");
            folder != modules && folder.starts_with(modules)
        })
    };
    if is_name && is_open() && !is_in_git_folder(&modules, name) {
        return Ok(folder);
    }
    Err(invalid(Invalid::Name, name))
}

/// As `modules_folder`, with no link on the way and none in its place.
fn strict_modules_folder(
    git_folder: &str,
    name: &str,
    rules: PathRules,
) -> Result<String, OpsError> {
    let has_other_separator = rules == PathRules::Windows && name.contains('\\');
    let way = format!("modules/{name}");
    let modules = joined(git_folder, "modules");
    let folder = joined(&modules, name);
    if has_other_separator
        || !is_safe_path(name, rules)
        || require_no_links(git_folder, [&*way].into_iter(), rules).is_err()
        || matches!(kind(&folder), EntryKind::Link { .. } | EntryKind::Other)
        || is_in_git_folder(&modules, name)
    {
        return Err(invalid(Invalid::Name, name));
    }
    Ok(folder)
}

/// Whether the folder `name` in `modules` would be in the git folder of another submodule. Git also refuses that, but only
/// when it clones.
fn is_in_git_folder(modules: &str, name: &str) -> bool {
    let mut around = name.match_indices('/').map(|(end, _)| &name[..end]);
    around.any(|name| is_git_folder(&joined(modules, name)))
}

fn is_git_folder(folder: &str) -> bool {
    ["HEAD", "objects"]
        .iter()
        .all(|name| kind(&joined(folder, name)) != EntryKind::Missing)
}

/// The paths of the submodules in the index, of all without `paths`, also of those that `.gitmodules` does not have.
/// One in conflict comes once for each side.
fn gitlinks(repo: &mut Repo, paths: &[&str]) -> Result<Vec<Vec<u8>>, OpsError> {
    let args = [
        &["--literal-pathspecs", "ls-files", "-s", "-z", "--"],
        paths,
    ];
    let listing = run(&mut repo.gits, &args.concat())?;
    let links = records(&listing)?.into_iter().filter_map(|record| {
        let tab = record.iter().position(|&byte| byte == b'\t')?;
        record
            .starts_with(b"160000 ")
            .then(|| record[tab + 1..].into())
    });
    Ok(links.collect())
}

/// An error unless there is a submodule at `path` in the index. Git takes the path of a folder for all in it.
fn require_gitlink(repo: &mut Repo, path: &str) -> Result<(), OpsError> {
    if gitlinks(repo, &[path])?
        .iter()
        .any(|link| link == path.as_bytes())
    {
        return Ok(());
    }
    Err(invalid(Invalid::NotASubmodule, path))
}

fn require_path(repo: &Repo, path: &str) -> Result<(), OpsError> {
    if is_submodule_path(path, repo.rules.path) {
        return Ok(());
    }
    Err(invalid(Invalid::Path, path))
}

fn require_url(repo: &Repo, url: &str) -> Result<(), OpsError> {
    if is_submodule_url(url, repo.rules.path) {
        return Ok(());
    }
    Err(invalid(Invalid::Url, &redact::url_credentials(url)))
}

// MARK: - Who uses a git folder

/// The git folder that the `.git` in the folder `checkout` leads to; `None` without a `.git`. An error when it cannot be
/// read or could lead to a server: that is not looked at.
fn git_folder_of(checkout: &str) -> Result<Option<String>, ()> {
    let path = joined(checkout, ".git");
    if kind(&path) == EntryKind::Missing {
        return Ok(None);
    }
    if cfg!(windows) && !has_near_repository(checkout) {
        return Err(());
    }
    if Path::new(&path).is_dir() {
        return Ok(Some(path));
    }
    named_folder(&path, "gitdir: ").map(Some).ok_or(())
}

/// Whether the repository of `checkout` is certainly the one in `git_folder`.
fn leads_to(checkout: &str, git_folder: &str) -> bool {
    let named = git_folder_of(checkout);
    named.is_ok_and(|named| named.is_some_and(|named| is_same_folder(&named, git_folder)))
}

/// Whether the repository of `checkout` can be the one in `git_folder`, that of the submodule `name`, or one in there, as
/// that of a linked worktree. One that leads nowhere can when it names such a folder: a submodule that was renamed finds
/// it again when it is back.
fn may_lead_into(checkout: &str, git_folder: &str, name: &str) -> bool {
    git_folder_of(checkout).map_or(true, |named| {
        named.is_some_and(|named| {
            let Some(named) = real_path(&named) else {
                return folded_folder(&named)
                    .contains(&format!("/modules/{}", folded_folder(name)));
            };
            let mut around = Path::new(&named).ancestors().filter_map(Path::to_str);
            around.any(|around| is_same_folder(around, git_folder))
        })
    })
}

/// The `core.worktree` that counts in a git folder.
struct WorkTree {
    /// Which config has it, as an option of `git config`. `None` for one outside of the repository.
    holder: Option<&'static str>,
    value: String,
}

impl WorkTree {
    fn of(repo: &mut Repo, git_folder: &str) -> Result<Option<Self>, OpsError> {
        let rules = repo.rules;
        let ceiling = ceiling(git_folder, rules.links, rules.path).ok_or(MALFORMED)?;
        let args = ["config", "-z", "--show-scope", "--get", "core.worktree"];
        let git = command(&mut repo.gits, &args, &[0, 1]);
        let git = moved(git, git_folder, &variables(&ceiling, true), rules.path);
        let output = git.run(repo.gits.cancel)?.stdout;
        let records = records(&output)?;
        let [scope, value] = records[..] else {
            return Ok(None);
        };
        let holder = match scope {
            b"local" => Some("--local"),
            // Git itself writes only to the other one, and then this one still counts.
            b"worktree" => Some("--worktree"),
            _ => None,
        };
        let value = str::from_utf8(value).map_err(|_| MALFORMED)?.into();
        Ok(Some(Self { holder, value }))
    }

    /// The folder that it names. `None` when nobody can say, or for one on a server.
    fn folder(&self, git_folder: &str) -> Option<String> {
        let config = joined(git_folder, "config");
        let folder = include_target(&self.value, Some(&config), None, PathRules::HOST)?;
        (!paths::is_unc_or_device(&folder, PathRules::HOST)).then_some(folder)
    }

    /// Makes it name `checkout`, as git writes that. Whether it did not before.
    fn correct(&self, repo: &mut Repo, git_folder: &str, checkout: &str) -> Result<bool, OpsError> {
        let is_right = self
            .folder(git_folder)
            .is_some_and(|folder| is_same_folder(&folder, checkout));
        let both = |place: fn(&str) -> Option<String>| place(git_folder).zip(place(checkout));
        // As git writes it. Some drives do not tell that.
        let places = both(disk_path).or_else(|| both(real_path));
        let (Some(holder), Some((from, to)), false) = (self.holder, places, is_right) else {
            return Ok(false);
        };
        let way = paths::relative(&from, &to, PathRules::HOST);
        // On another drive there is no way.
        let value = way.map_or_else(|| to.replace(MAIN_SEPARATOR, "/"), |(way, _)| way);
        let rules = repo.rules;
        let ceiling = ceiling(git_folder, rules.links, rules.path).ok_or(MALFORMED)?;
        let args = ["config", holder, "core.worktree", &value];
        let git = write_command(&mut repo.gits, &args);
        let git = moved(git, git_folder, &variables(&ceiling, true), rules.path);
        git.run(repo.gits.cancel)?;
        Ok(true)
    }
}

/// Whether nothing that comes after `error` can be better.
fn ends_all(error: &OpsError) -> bool {
    matches!(
        error,
        OpsError::Git(GitError::Cancelled | GitError::Timeout)
    )
}

/// Who else can use the git folder of a submodule. In doubt somebody does.
struct Others {
    /// Folders that can be checkouts.
    checkouts: Vec<String>,
    /// Of submodules.
    names: Vec<Vec<u8>>,
    /// Whether that is all.
    is_certain: bool,
}

impl Others {
    /// With all `paths` and `names` but `path` and `name` themselves.
    fn new(
        repo: &Repo,
        (path, paths): (&str, Vec<Vec<u8>>),
        (name, mut names): (&str, Vec<Vec<u8>>),
    ) -> Self {
        names.retain(|other| other != name.as_bytes());
        let mut others = Self {
            checkouts: Vec::new(),
            names,
            is_certain: true,
        };
        for other in paths.iter().filter(|other| *other != path.as_bytes()) {
            others.add_path(repo, other);
        }
        others
    }

    fn add_path(&mut self, repo: &Repo, path: &[u8]) {
        let path = str::from_utf8(path).ok();
        let path = path.filter(|path| is_safe_path(path, repo.rules.path));
        // Through a link it can be anywhere.
        let is_near = |path: &&str| {
            let inner = format!("{path}/.git");
            let ways = [&*inner].into_iter();
            repo.rules.links == Links::Inside
                || require_no_links(repo.folder, ways, repo.rules.path).is_ok()
        };
        match path.filter(is_near) {
            Some(path) => self.checkouts.push(joined(repo.folder, path)),
            None => self.is_certain = false,
        }
    }

    /// Adds every folder of the worktree with a `.git` in it but `path`, also those that git ignores, as far as git
    /// looks: it does not go into another repository. Git leaves the folder of a submodule behind when that gets another path,
    /// and the user can rename one. The disk still knows it when `core.worktree` names another one by now.
    fn add_left_behind(&mut self, repo: &mut Repo, path: &str) -> Result<(), OpsError> {
        let args = ["ls-files", "--cached", "--others", "-z"];
        let listing = match run(&mut repo.gits, &args) {
            Ok(listing) => listing,
            Err(GitError::Cancelled) => return Err(GitError::Cancelled.into()),
            Err(_) => {
                self.is_certain = false;
                return Ok(());
            }
        };
        // Git lists a repository as `lib/`, but not when the index has something in that folder.
        let mut folders = BTreeSet::new();
        for mut rest in records(&listing)? {
            while let Some(end) = rest.iter().rposition(|&byte| byte == b'/') {
                rest = &rest[..end];
                if !folders.insert(rest) {
                    break;
                }
            }
        }
        folders.remove(path.as_bytes());
        for folder in folders {
            let is_plain = str::from_utf8(folder).is_ok_and(|folder| !has_dot_git(repo, folder));
            if !is_plain {
                self.add_path(repo, folder);
            }
        }
        Ok(())
    }

    /// Adds the folder that `core.worktree` of `git_folder` names, when it is not `checkout`. Nothing else may know that
    /// one: git leaves a folder behind when a submodule gets another path. The one of a submodule that is not there now
    /// still tells whose repository it is.
    fn add_work_tree(&mut self, work_tree: &WorkTree, git_folder: &str, checkout: &str) {
        let Some(folder) = work_tree.folder(git_folder) else {
            self.is_certain = false;
            return;
        };
        let place = place_on_disk(&folder);
        // First, since two paths of the index can be one folder on the disk.
        let may_be_listed = |other: &String| may_be_same(&place, &place_on_disk(other));
        if place.is_none() || self.checkouts.iter().any(may_be_listed) {
            self.is_certain = false;
        }
        if place != place_on_disk(checkout) {
            self.checkouts.push(folder);
        }
    }

    /// Whether one can use the folder `name` in `modules`. Only what the disk says.
    fn may_use(&self, modules: &str, name: &str, rules: PathRules) -> bool {
        let git_folder = joined(modules, name);
        let is_user = |other: &String| may_lead_into(other, &git_folder, name);
        // Disks do not agree on which names are one.
        let shares = |other: &Vec<u8>| {
            let other = str::from_utf8(other).ok();
            let other = other.filter(|other| {
                is_safe_path(other, rules)
                    && require_no_links(modules, [*other].into_iter(), rules).is_ok()
            });
            other.is_none_or(|other| {
                ways(other).any(|way| is_same_folder(&joined(modules, way), &git_folder))
                    || ways(name)
                        .any(|way| is_same_folder(&joined(modules, way), &joined(modules, other)))
            })
        };
        !self.is_certain || self.checkouts.iter().any(is_user) || self.names.iter().any(shares)
    }
}

/// `name` and all folders on the way to it.
fn ways(name: &str) -> impl Iterator<Item = &str> {
    let ends = name.match_indices('/').map(|(end, _)| end);
    ends.chain([name.len()]).map(|end| &name[..end])
}

/// Whether `entry`, in the folder `worktrees` of a git folder, is that of a linked worktree which is still there, or can
/// come back.
fn is_live_worktree(entry: &str) -> bool {
    if kind(&joined(entry, "locked")) != EntryKind::Missing {
        return true;
    }
    let file = joined(entry, "gitdir");
    if kind(&file) == EntryKind::Missing {
        return false;
    }
    named_folder(&file, "").is_none_or(|path| {
        paths::is_unc_or_device(&path, PathRules::HOST) || kind(&path) != EntryKind::Missing
    })
}

// MARK: - Sync, URL and branch

/// Copies the URLs of `.gitmodules` to the config and to the remote of each submodule at `paths`, or of all, and of
/// those in them. Without a `.gitmodules` there is nothing to do. It goes level by level, and the first thing that is
/// refused stops it: the levels above are done by then.
pub fn sync(repo: &mut Repo, paths: &[String]) -> Result<(), OpsError> {
    for path in paths {
        require_path(repo, path)?;
    }
    if !has_gitmodules(repo) {
        return Ok(());
    }
    Level::top(repo, ())?.sync(paths)
}

impl Level<'_, '_, ()> {
    /// Git gets only paths that were looked at. With none it would take all, with that of a folder all submodules in it,
    /// and with `--recursive` those in each one too.
    fn sync(&mut self, paths: &[String]) -> Result<(), OpsError> {
        if !has_gitmodules(self.repo) {
            // Git would take that of the index.
            return Ok(());
        }
        let mut names = self.names()?;
        // One that the index does not have would stop git. One in conflict does not.
        let links = self.links(&names)?.into_iter();
        let links: BTreeSet<_> = links.map(|(path, _)| path).collect();
        if let Some(unknown) = paths.iter().find(|path| !links.contains(*path)) {
            return Err(invalid(Invalid::NotASubmodule, unknown));
        }
        names.retain(|path, _| links.contains(path) && (paths.is_empty() || paths.contains(path)));
        for path in names.keys() {
            require_folder(self.repo, &self.prefix, path, true)?;
        }
        let known: BTreeSet<_> = names.values().map(String::as_bytes).collect();
        for (name, url) in in_gitmodules(self.repo, "url")? {
            if known.contains(&*name) {
                require_stored_url(self.repo, &url, true)?;
            }
        }
        // Git writes to the config of each of these too.
        let mut places = Vec::new();
        for path in names.keys() {
            if has_dot_git(self.repo, path) && !is_damaged(self.repo, path) {
                places.push(self.open(path, None)?);
            }
        }
        let paths: Vec<_> = names.into_keys().collect();
        for paths in batches(&paths) {
            let mut args = vec!["--literal-pathspecs", "submodule", "sync", "--"];
            args.extend(paths.iter().map(|path| &**path));
            write_command(&mut self.repo.gits, &args).run(self.repo.gits.cancel)?;
        }
        for place in places {
            self.at(place, (), |inner| inner.sync(&[]))?;
        }
        Ok(())
    }
}

/// Sets the URL in `.gitmodules`, in the config and for the remote of the submodule.
pub fn set_url(repo: &mut Repo, path: &str, url: &str) -> Result<(), OpsError> {
    require_path(repo, path)?;
    require_url(repo, url)?;
    require_no_linked_gitmodules(repo)?;
    require_gitlink(repo, path)?;
    require_folder(repo, "", path, true)?;
    require_own_repository(repo, path)?;
    let args = [
        "--literal-pathspecs",
        "submodule",
        "set-url",
        "--",
        path,
        url,
    ];
    write_command(&mut repo.gits, &args).run(repo.gits.cancel)?;
    Ok(())
}

/// Sets the branch in `.gitmodules`; `None` for the default one of the remote.
pub fn set_branch(repo: &mut Repo, path: &str, branch: Option<&str>) -> Result<(), OpsError> {
    require_path(repo, path)?;
    let mut args = vec!["--literal-pathspecs", "submodule", "set-branch"];
    if let Some(branch) = branch {
        require_name(NameKind::Branch, branch)?;
        args.extend(["-b", branch]);
    } else {
        args.push("-d");
    }
    require_no_linked_gitmodules(repo)?;
    require_gitlink(repo, path)?;
    args.extend(["--", path]);
    write_command(&mut repo.gits, &args).run(repo.gits.cancel)?;
    Ok(())
}

// MARK: - Add and remove

/// Adds `url` as a submodule at `path` and stages that. It follows `branch`, or the default one of the remote, but is on
/// no branch, as after an update. With `recursive` those in it are cloned too. When a git after the first one fails the
/// submodule stays added.
///
/// It gets no token: git also stages the pointer here, and that runs the filters of this repository.
pub fn add(
    repo: &mut Repo,
    network: &Network,
    url: &str,
    path: &str,
    branch: Option<&str>,
    recursive: bool,
) -> Result<(), OpsError> {
    require_url(repo, url)?;
    require_path(repo, path)?;
    if let Some(branch) = branch {
        require_name(NameKind::Branch, branch)?;
    }
    require_no_linked_gitmodules(repo)?;
    require_folder(repo, "", path, true)?;
    let mut level = Level::top(repo, network)?;
    if has_dot_git(level.repo, path) {
        // Git would stage a commit of the repository around it.
        level.open(path, None)?;
    }
    // Git names it after its path.
    require_usual_place(&Submodules::read(&mut level.repo.gits)?, path)?;
    modules_folder(level.repo, &level.folders.own, path)?;
    let mut args = vec!["submodule", "add"];
    args.extend(branch.into_iter().flat_map(|branch| ["-b", branch]));
    args.extend(["--", url, path]);
    let target = Target::Submodule { path: path.into() };
    let decision = Decision::NoToken {};
    let deadline = network.deadline();
    run_for_submodule(level.repo, network, &args, &target, decision, deadline)?;
    level.enter(path, None, |inner| {
        let args = ["checkout", "-q", "--detach"];
        write_command(&mut inner.repo.gits, &args).run(inner.repo.gits.cancel)?;
        Ok(())
    })?;
    let request = Update {
        paths: vec![path.into()],
        initialize: true,
        recursive,
        restoring: false,
    };
    let mut report = Report::default();
    level.update(&request, &request.paths, &mut report)?;
    report.finish().map(drop)
}

/// Removes the submodule at `path`, stages that, and deletes its git folder with all commits that are only there.
/// Without `force` git refuses one with changes. What git refuses it refuses before the submodule has changed, also
/// changes of `.gitmodules` that are not staged; a repository in the submodule itself can be in `modules` by then, and
/// `core.worktree` can name this checkout again. Only when git fails later, as when another one holds the index, the
/// submodule is no longer checked out.
///
/// The git folder stays when somebody else can use it: when the checkout leads elsewhere, when another one in the
/// worktree leads there, when the disk takes the name of another submodule for it, or when it has a linked worktree that
/// is still there. That is no error, and git itself always keeps it. A folder that may hold more than this submodule is
/// refused. Once the submodule is gone from the index no cancel stops the rest.
pub fn remove(repo: &mut Repo, path: &str, force: bool) -> Result<(), OpsError> {
    require_path(repo, path)?;
    require_no_linked_gitmodules(repo)?;
    let listed = in_gitmodules(repo, "path")?;
    let name = names_by_path(&listed).remove(path);
    let name = name.ok_or_else(|| invalid(Invalid::NotASubmodule, path))?;
    let mut paths = gitlinks(repo, &[])?;
    if !paths.iter().any(|link| link == path.as_bytes()) {
        return Err(invalid(Invalid::NotASubmodule, path));
    }
    let git_folder = GitFolders::of(repo)?.own;
    let stored = Submodules::read(&mut repo.gits)?;
    require_usual_place(&stored, &name)?;
    paths.extend(listed.iter().map(|(_, path)| path.clone()));
    let names = listed.into_iter().chain(stored.urls);
    let names: Vec<_> = names.map(|(name, _)| name).collect();
    require_unshared(&name, &names)?;
    require_folder(repo, "", path, true)?;
    let found = git_folder_to_delete(repo, &git_folder, &name)?;
    // Git takes away what says who uses the folder, so this comes before the first one that writes.
    let others = Others::new(repo, (path, paths), (&name, names));
    let (mut others, may_delete) = others_of(repo, path, found.as_ref(), others)?;
    if found.is_some() {
        others.add_left_behind(repo, path)?;
    }
    let modules = joined(&git_folder, "modules");
    let may_delete = may_delete && !others.may_use(&modules, &name, repo.rules.path);

    let is_there = kind(&joined(repo.folder, path)) == EntryKind::Folder;
    let force = force.then_some("-f");
    if force.is_some() || !is_there {
        // Else a deinit asks this itself, and says it in words that the Mac app looks for.
        let mut args = vec!["--literal-pathspecs", "rm", "-n", "-q"];
        args.extend(force);
        args.extend(["--", path]);
        run(&mut repo.gits, &args)?;
        // It has moved a repository in the submodule itself to `modules` by now, also as a dry run.
        git_folder_to_delete(repo, &git_folder, &name)?;
    }
    let mut args = vec!["--literal-pathspecs", "submodule", "deinit", "-q"];
    args.extend(force);
    args.extend(["--", path]);
    write_command(&mut repo.gits, &args).run(repo.gits.cancel)?;

    // Both can be other ones by now.
    require_folder(repo, "", path, true)?;
    git_folder_to_delete(repo, &git_folder, &name)?;
    if repo.gits.cancel.is_cancelled() {
        return Err(GitError::Cancelled.into());
    }
    let mut args = vec!["--literal-pathspecs", "rm", "-q"];
    args.extend(force);
    // Without the rest the git folder would be in the way of the next submodule with this name.
    let paths = [path.to_owned()];
    repo.without_cancel(|gits| write_to_paths(gits, &args, &[], &paths).run(gits.cancel))?;
    let Some(found) = git_folder_to_delete(repo, &git_folder, &name)? else {
        return Ok(());
    };
    if !may_delete || found.has_worktree || others.may_use(&modules, &name, repo.rules.path) {
        return Ok(());
    }
    let folder = found.folder;
    remove_tree(Path::new(&folder), None).map_err(|error| OpsError::Disk {
        path: folder,
        error: error.to_string(),
    })
}

/// `others` with the checkout that the git folder names, and whether the submodule at `path` is the one that `found`
/// belongs to. When the git folder names the wrong checkout it is corrected, as in an update: git could not look at the
/// submodule.
fn others_of(
    repo: &mut Repo,
    path: &str,
    found: Option<&GitFolder>,
    mut others: Others,
) -> Result<(Others, bool), OpsError> {
    let checkout = joined(repo.folder, path);
    let dot_git = kind(&joined(&checkout, ".git"));
    // A repository in the submodule itself goes to `modules`, and git fails when there is one already.
    let is_plain = matches!(dot_git, EntryKind::Missing | EntryKind::Folder);
    let Some(GitFolder { folder, .. }) = found else {
        return Ok((others, is_plain));
    };
    let is_own = leads_to(&checkout, folder);
    match WorkTree::of(repo, folder) {
        Ok(None) => {}
        Ok(Some(work_tree)) => {
            let is_alone = !others.checkouts.iter().any(|other| leads_to(other, folder));
            others.add_work_tree(&work_tree, folder, &checkout);
            if is_own && is_alone {
                work_tree.correct(repo, folder, &checkout)?;
            }
        }
        Err(error) if ends_all(&error) => return Err(error),
        Err(_) => others.is_certain = false,
    }
    Ok((others, is_plain || is_own))
}

struct GitFolder {
    folder: String,
    /// Whether a linked worktree uses it, or a repository in it.
    has_worktree: bool,
}

/// The git folder of the submodule `name` when there is one, with no link on the way and none in it, whatever
/// `Rules::links` says: Histq itself deletes it.
fn git_folder_to_delete(
    repo: &Repo,
    git_folder: &str,
    name: &str,
) -> Result<Option<GitFolder>, OpsError> {
    let folder = strict_modules_folder(git_folder, name, repo.rules.path)?;
    if !is_spelled(git_folder, &format!("modules/{name}")) {
        return Err(invalid(Invalid::Name, name));
    }
    if !is_git_folder(&folder) {
        // It can hold those of submodules that other branches have.
        return Ok(None);
    }
    let own = ["modules", "worktrees"].map(|name| joined(&folder, name));
    let (mut has_other, mut has_worktree) = (false, false);
    let found = first_link_or(&folder, false, &CancelToken::new(), &mut |inner| {
        let is_own = own.iter().any(|own| Path::new(inner).starts_with(own));
        // Those in it have worktrees too.
        let is_entry = Path::new(inner).parent().is_some_and(|parent| {
            let around = parent.parent().and_then(Path::to_str);
            parent.ends_with("worktrees") && around.is_some_and(is_git_folder)
        });
        has_worktree |= is_entry && is_live_worktree(inner);
        // The branches of a remote have a `HEAD` beside them too, and one can be named `objects/x`.
        let has_refs = || kind(&joined(inner, "refs")) != EntryKind::Missing;
        has_other = !is_own && is_git_folder(inner) && has_refs();
        has_other
    });
    match found {
        Ok(None) => Ok(Some(GitFolder {
            folder,
            has_worktree,
        })),
        // Of a submodule that only other branches have.
        Ok(Some(_)) if has_other => Err(invalid(Invalid::Name, name)),
        Ok(Some(link)) => Err(OpsError::PathInsideLink(link)),
        Err(_) => Err(GitError::Cancelled.into()),
    }
}

/// Whether each name on the `way` below `folder` is the very one that the disk lists there, up to one that is missing.
/// A disk finds a folder by other names too, such as "ss" for "ß" or the short ones of Windows, and that folder can be
/// the one of another submodule.
fn is_spelled(folder: &str, way: &str) -> bool {
    let mut folder = folder.to_owned();
    for name in way.split('/') {
        let next = joined(&folder, name);
        if kind(&next) == EntryKind::Missing {
            break;
        }
        let mut entries = fs::read_dir(&folder).into_iter().flatten().flatten();
        if !entries.any(|entry| entry.file_name() == name) {
            return false;
        }
        folder = next;
    }
    true
}

/// The path of a folder with a "/" at its end, the same for all that a disk can take for one: many do for paths that differ
/// only in case.
fn folded_folder(path: &str) -> String {
    let path = path.replace('\\', "/").to_lowercase();
    paths::key(&path, PathRules::MacOs) + "/"
}

/// The git folder of the submodule `name` is not that of another one, in it or around it. `others` are the names in
/// `.gitmodules` and in the config, which has those that only other branches have.
fn require_unshared(name: &str, others: &[Vec<u8>]) -> Result<(), OpsError> {
    let own = folded_folder(name);
    let shares = |other: &Vec<u8>| {
        let other = folded_folder(&String::from_utf8_lossy(other));
        other.starts_with(&own) || own.starts_with(&other)
    };
    let mut others = others.iter().filter(|other| *other != name.as_bytes());
    if others.any(shares) {
        return Err(invalid(Invalid::Name, name));
    }
    Ok(())
}

// MARK: - What is accepted

/// Whether the user may give a submodule this URL: `https://`, `ssh://`, `[user@]host:path`, or `./` and `../`, which
/// start at the remote of the repository. No other scheme, no local path, and nothing that git or ssh could run or take
/// for an option.
pub fn is_submodule_url(url: &str, rules: PathRules) -> bool {
    let is_windows = rules == PathRules::Windows;
    if url.is_empty() || !is_harmless(url) {
        return false;
    }
    if url.starts_with("https://") || url.starts_with("ssh://") {
        // Git for Windows can take a `\` for a `/`, and end the host there.
        return !is_windows || !url.contains('\\');
    }
    if url.starts_with("./") || url.starts_with("../") {
        return true;
    }
    let Some((address, _)) = url.split_once(':') else {
        return false;
    };
    let host = address.rsplit('@').next().unwrap_or_default();
    // With a `/` before the colon git takes it for a path.
    let is_address = !url.contains("://") && !url.starts_with('~') && !address.contains('/');
    is_address
        && !host.is_empty()
        && (!is_windows || (address.len() > 1 && !address.contains('\\')))
}

/// Whether git gets a URL that the repository brings along, from `.gitmodules` or from the config of a repository. What
/// is only a place, such as a path or `http://`, is left to what git allows, but for these on Windows: a path on a
/// server or a device, and in `.gitmodules` one with a drive. In the config git itself writes one for a relative URL.
fn is_stored_url(url: &str, in_gitmodules: bool, rules: PathRules) -> bool {
    is_harmless(url)
        && match local_form(url) {
            _ if rules != PathRules::Windows => true,
            LocalForm::Other => true,
            LocalForm::Drive => !in_gitmodules,
            LocalForm::Host => false,
        }
}

/// Whether nothing in `url` is an option of git or ssh, or names a program: git runs `git-remote-<name>` for
/// `<name>::`.
fn is_harmless(url: &str) -> bool {
    let is_name = |byte: u8| byte.is_ascii_alphanumeric() || b"+.-".contains(&byte);
    let names_program = (url.split_once("::")).is_some_and(|(name, _)| name.bytes().all(is_name));
    let authority = if let Some((_, rest)) = url.split_once("://") {
        rest.split('/').next()
    } else {
        // Git takes it for a path when a `/` comes first.
        let address = url.split_once(':').map(|(address, _)| address);
        address.filter(|address| !address.contains('/'))
    };
    let authority = authority.unwrap_or_default();
    let host = authority.rsplit('@').next().unwrap_or_default();
    !url.starts_with('-')
        && !url.contains(is_control_or_format)
        && !names_program
        && !authority.starts_with('-')
        && !host.trim_start_matches('[').starts_with('-')
}

/// How Windows reads a URL that is a path.
#[derive(Debug, PartialEq, Eq)]
enum LocalForm {
    /// It is relative, or none.
    Other,
    /// `C:\x`, `C:x`, `/C:/x`, `file:///C:/x`.
    Drive,
    /// On another machine or a device: `\\host\share`, `//host/share`, `\\?\`, `\??\`, `file://host/share`.
    Host,
}

fn local_form(url: &str) -> LocalForm {
    let blank = [' ', '\t'];
    let url = url.trim_start_matches(blank);
    let rest = match url.split_at_checked(5) {
        Some((scheme, rest)) if scheme.eq_ignore_ascii_case("file:") => {
            rest.trim_start_matches(blank)
        }
        _ => url,
    };
    let bytes = rest.as_bytes();
    let is_separator = |byte: &u8| matches!(byte, b'/' | b'\\');
    if let [first, b'?', b'?', last, ..] = bytes
        && is_separator(first)
        && is_separator(last)
    {
        return LocalForm::Host;
    }
    let separators = bytes.iter().take_while(|&byte| is_separator(byte)).count();
    match bytes[separators..] {
        [letter, b':', ..] if separators <= 3 && letter.is_ascii_alphabetic() => LocalForm::Drive,
        _ if separators >= 2 => LocalForm::Host,
        _ => LocalForm::Other,
    }
}

/// Whether a submodule may be at `path`, from the top of the worktree, always with `/`.
pub fn is_submodule_path(path: &str, rules: PathRules) -> bool {
    // On Windows it would be a second way to write the same path, which git does not list.
    let has_other_separator = rules == PathRules::Windows && path.contains('\\');
    !path.starts_with('-')
        && !path.contains(is_control_or_format)
        && !has_other_separator
        && is_safe_path(path, rules)
}

#[cfg(test)]
mod tests {
    use super::*;

    const BOTH: [PathRules; 2] = [PathRules::MacOs, PathRules::Windows];

    /// A path or a name of the repository can have a mark for the direction, and a reason a password.
    #[test]
    fn each_error_of_an_update_has_its_sentence() {
        let bad = || "a\u{202E}b".to_owned();
        let failed = |text: &str| super::super::failure(FailureClass::Other, text);
        let refused = |file: &str, place: Option<&str>| {
            let (file, place) = (file.into(), place.map(Into::into));
            OpsError::Git(GitError::RefusedPlace { file, place })
        };
        let launch = "https://u:secret@h/x is no program";
        let too_much = GitError::TooMuchOutput {
            limit: 7,
            exit_code: 1,
        };
        let keys = vec!["http.proxy".into(), bad()];
        let rows = [
            (failed("fatal: x\n"), "fatal: x\n"),
            (failed(""), "git failed."),
            (GitError::Cancelled.into(), "git was cancelled."),
            (GitError::Timeout.into(), "git timed out."),
            (
                GitError::LaunchFailed(launch.into()).into(),
                "The program could not be run: https://h/x is no program.",
            ),
            (
                GitError::HostFailed(bad()).into(),
                "The program could not be run: a\u{FFFD}b.",
            ),
            (too_much.into(), "git wrote more than 7 bytes."),
            (
                refused("arguments", None),
                "The remote may be a folder on another computer. Git was not started.",
            ),
            (
                refused("GIT_DIR", None),
                "GIT_DIR may name a place on another computer. Git was not started.",
            ),
            (
                refused(&bad(), Some("//u:secret@h/x\u{200F}")),
                "a\u{FFFD}b names a place that may be on another computer (//h/x\u{FFFD}). Git was not started.",
            ),
            (MALFORMED, "git wrote something unexpected."),
            (
                OpsError::Listing(ListingError::DiffDriverNotUtf8),
                "A name in the git config is not valid UTF-8.",
            ),
            (
                OpsError::Listing(ListingError::RepoSetsNetworkConfig { keys }),
                "The repository sets its own http or proxy config (http.proxy, a\u{FFFD}b).",
            ),
            (
                OpsError::TokenWithheld {
                    reason: super::super::network::Withheld::RemoteGroup { name: bad() },
                    error: Box::new(failed("fatal: no login")),
                },
                "fatal: no login",
            ),
            (
                invalid(Invalid::Url, "ext::x"),
                "\"ext::x\" is not a submodule URL Histq accepts (https, ssh or a relative path).",
            ),
            (
                invalid(Invalid::Path, &bad()),
                "\"a\u{FFFD}b\" is not a valid submodule folder.",
            ),
            (
                invalid(Invalid::Name, &bad()),
                "The submodule name \"a\u{FFFD}b\" is not safe to use.",
            ),
            (
                invalid(Invalid::NotASubmodule, "a"),
                "a is not a submodule of this repository.",
            ),
            (
                invalid(Invalid::NotOwnRepository, "a"),
                "a has no usable repository of its own.",
            ),
            (
                OpsError::PathInsideLink(bad()),
                "\"a\u{FFFD}b\" could lead outside the repository (through a link to another folder, such as a \
                 symbolic link or junction, or through \"..\"), so Histq does not change it.",
            ),
            (
                OpsError::UnreadablePath(r"a\206".into()),
                r"a\206 is not a name Histq can read (not UTF-8).",
            ),
            (
                OpsError::GitDirOnShare(bad()),
                "The git folder a\u{FFFD}b is on a server Histq does not connect to.",
            ),
            (
                OpsError::Disk {
                    path: bad(),
                    error: "denied".into(),
                },
                "a\u{FFFD}b could not be written or deleted: denied.",
            ),
            (
                OpsError::Unsupported("this".into()),
                "Histq does not support this.",
            ),
            (
                OpsError::AskPassMissing,
                "histq-askpass.exe is missing next to Histq, so git network commands do not run.",
            ),
            (OpsError::NoPaths, "git failed."),
        ];
        for (error, expected) in rows {
            assert_eq!(message(&error), expected, "{error:?}");
        }
    }

    #[test]
    fn a_typed_url_is_https_ssh_or_relative() {
        for (url, on_mac, on_windows) in [
            ("https://github.com/octo/lib.git", true, true),
            ("ssh://git@github.com/octo/lib.git", true, true),
            ("ssh://git@host-1.example/-p", true, true),
            ("git@github.com:octo/lib.git", true, true),
            ("github.com:octo/lib", true, true),
            ("./lib", true, true),
            ("../lib.git", true, true),
            ("", false, false),
            ("-oProxyCommand=touch% /tmp/x", false, false),
            ("https://github.com/octo/lib\n", false, false),
            ("https://git\u{1}hub.com/octo/lib", false, false),
            ("https://github.com/octo/\u{202E}lib", false, false),
            ("ext::sh -c touch% /tmp/x", false, false),
            ("fd::3", false, false),
            ("::lib", false, false),
            ("file:///tmp/lib", false, false),
            ("/tmp/lib", false, false),
            ("~/lib", false, false),
            ("http://github.com/octo/lib", false, false),
            ("git://github.com/octo/lib", false, false),
            ("ftp://github.com/octo/lib", false, false),
            ("lib", false, false),
            ("dir/lib:x", false, false),
            ("git@-oProxyCommand=x:lib", false, false),
            ("git@:lib", false, false),
            ("ssh://-oProxyCommand=x/p", false, false),
            ("ssh://user@-x/p", false, false),
            ("ssh://[-x]/p", false, false),
            ("https://-x/p", false, false),
            ("C:/lib", true, false),
            ("C:lib", true, false),
            (r"host\x:lib", true, false),
            (r"https://evil.example\@github.com/lib", true, false),
            (r"ssh://git@host/octo\lib", true, false),
        ] {
            let valid = BOTH.map(|rules| is_submodule_url(url, rules));
            assert_eq!(valid, [on_mac, on_windows], "{url:?}");
        }
    }

    #[test]
    fn a_path_stays_in_the_worktree_and_is_no_option() {
        for (path, on_mac, on_windows) in [
            ("lib", true, true),
            ("libs/sub", true, true),
            ("libs/a.git", true, true),
            (":(glob)*", true, false),
            (r"libs\sub", true, false),
            (r"libs\..\..\x", true, false),
            ("nul", true, false),
            ("", false, false),
            ("/tmp/lib", false, false),
            ("-lib", false, false),
            (".", false, false),
            ("a/./b", false, false),
            ("..", false, false),
            ("../lib", false, false),
            ("libs/..", false, false),
            (".git", false, false),
            (".git/modules/x", false, false),
            ("libs/.GIT/x", false, false),
            ("a//b", false, false),
            ("lib/", false, false),
            ("li\nb", false, false),
            ("li\tb", false, false),
        ] {
            let valid = BOTH.map(|rules| is_submodule_path(path, rules));
            assert_eq!(valid, [on_mac, on_windows], "{path:?}");
        }
    }

    /// Whether it may be in `.gitmodules`, by the rules of the Mac and those of Windows, and in the config.
    #[test]
    fn a_stored_url_is_no_command_and_no_option() {
        for (url, on_mac, in_gitmodules, in_config) in [
            ("https://github.com/octo/lib.git", true, true, true),
            ("git@github.com:octo/lib.git", true, true, true),
            ("../lib", true, true, true),
            // What git allows of these it decides itself.
            ("http://github.com/octo/lib", true, true, true),
            ("git://github.com/octo/lib", true, true, true),
            ("/tmp/lib", true, true, true),
            ("file:///C:/lib", true, false, true),
            ("C:/lib", true, false, true),
            ("file:///tmp/lib", true, false, false),
            (r"\\host\share", true, false, false),
            ("-x", false, false, false),
            ("ext::sh -c x", false, false, false),
            ("::x", false, false, false),
            ("https://h/x\ny", false, false, false),
            ("ssh://-oProxyCommand=x/p", false, false, false),
            ("ssh://user@-x/p", false, false, false),
            ("git://-x/p", false, false, false),
            ("-oProxyCommand=x:p", false, false, false),
            ("git@-oProxyCommand=x:p", false, false, false),
            ("[-x]:p", false, false, false),
        ] {
            let valid = [
                is_stored_url(url, true, PathRules::MacOs),
                is_stored_url(url, true, PathRules::Windows),
                is_stored_url(url, false, PathRules::Windows),
            ];
            assert_eq!(valid, [on_mac, in_gitmodules, in_config], "{url:?}");
        }
    }

    #[test]
    fn the_local_forms_of_windows_are_told_apart_by_rule() {
        use LocalForm::{Drive, Host, Other};
        for (url, form) in [
            (r"C:\x", Drive),
            ("C:/x", Drive),
            ("C:x", Drive),
            ("z:", Drive),
            ("/C:/x", Drive),
            (r"\C:\x", Drive),
            ("//C:/x", Drive),
            ("file:/C:/x", Drive),
            ("file:///C:/x", Drive),
            (r"FILE:C:\x", Drive),
            ("h:x", Drive),
            (r"file: C:\x", Drive),
            (r"  C:\x", Drive),
            (r"\\host\share", Host),
            ("//host/share", Host),
            (r"\/host/share", Host),
            (r"/\host\share", Host),
            (r"\\?\C:\x", Host),
            (r"\\.\pipe\x", Host),
            ("////C:/x", Host),
            ("file://host/share", Host),
            ("File://host/share", Host),
            ("file:////host/share", Host),
            (r"file:///\\host\share", Host),
            (r"file:\\host\share", Host),
            // Two separators and no drive.
            ("file:///tmp/x", Host),
            (r"\??\UNC\host\share\x", Host),
            ("/??/UNC/host/share", Host),
            (r"\??/unc\host\s", Host),
            (r"file:\??\UNC\host\s", Host),
            (r"\??\C:\x", Host),
            (r" \\host\share", Host),
            (r"file: \\host\share", Host),
            ("file:  //host/share", Host),
            ("FILE:\t\\\\host", Host),
            ("file:\t//host/x", Host),
            ("file://%5C%5Chost/x", Host),
            ("file:///%5C%5Chost", Host),
            ("./sub", Other),
            ("../x", Other),
            ("https://h/x", Other),
            ("ssh://git@h/x", Other),
            ("git@h:x", Other),
            ("/tmp/x", Other),
            (r"\x", Other),
            ("file:/tmp/x", Other),
            ("1:x", Other),
            ("\u{E9}:x", Other),
            ("", Other),
        ] {
            assert_eq!(local_form(url), form, "{url:?}");
        }
    }
}
