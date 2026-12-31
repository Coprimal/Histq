//! Guards between what git lists and what an operation then reads or writes there.

use std::collections::{HashMap, HashSet};
use std::fs::{self, DirBuilder};
use std::io::{self, Read};
use std::path::{Path, PathBuf};

use super::frame::AUTOSTASHES;
use super::history::head_name;
use super::journal::random_id;
use super::journal::stash::touched;
use super::refs::Changes;
use super::repo_state::{Operation, first_line, git_paths};
use super::{
    MALFORMED, NameKind, OpsError, Repo, Rules, batches, command, only_id, require_name, run,
    run_allowing,
};
use crate::base::ids::is_object_id;
use crate::base::paths::{self, PathRules, is_safe_path, is_unc_or_device};
use crate::diff::patch_file;
use crate::git_env::listings::{Gits, lines, records};
use crate::git_env::signature::{EntryKind, connected_shares};
use crate::process::{CancelToken, GitError};
use crate::read::log::is_ref_name;
use crate::read::submodules::Links;
use crate::repo_paths::{LinkGuard, first_link_in, kind};

// MARK: - Listings

/// The paths of a git that got `-z`.
pub fn listed_paths(listing: &[u8]) -> Result<Vec<String>, OpsError> {
    records(listing)?.into_iter().map(listed_path).collect()
}

/// Git for Windows writes a name that is not UTF-8 under another one, so no other text will do.
pub(super) fn listed_path(path: &[u8]) -> Result<String, OpsError> {
    let text = str::from_utf8(path).map(Into::into);
    text.map_err(|_| OpsError::UnreadablePath(escaped(path)))
}

/// `\ooo` for all but printable ASCII.
pub(super) fn escaped(path: &[u8]) -> String {
    let escaped = path.iter().map(|&byte| match byte {
        b'\\' => r"\\".into(),
        b' '..=b'~' => char::from(byte).to_string(),
        _ => format!(r"\{byte:03o}"),
    });
    escaped.collect()
}

/// Refuses a path of the index that leads out of the worktree or into a `.git`: a repository made by hand can have one.
pub fn require_safe(paths: &[String], rules: PathRules) -> Result<(), OpsError> {
    let mut paths = paths.iter();
    let unsafe_path = paths.find(|path| !is_safe_path(path, rules));
    unsafe_path.map_or(Ok(()), |path| Err(OpsError::UnsafePath(path.clone())))
}

/// Before git writes the files that the git `listing` names with `-z`, from the `top` of the worktree: none of them may
/// be below a link. With `Links::Inside` nothing is listed, because git looks for links itself.
pub fn require_writes_inside(
    gits: &mut Gits,
    top: &str,
    listing: &[&str],
    rules: Rules,
) -> Result<(), OpsError> {
    if rules.links == Links::Inside {
        return Ok(());
    }
    let paths = listed_paths(&run(gits, listing)?)?;
    require_no_links(top, paths.iter().map(|path| &**path), rules.path)
}

/// None of `paths`, from the `top` of the worktree, may be below a link.
pub(super) fn require_no_links<'a>(
    top: &str,
    mut paths: impl Iterator<Item = &'a str>,
    rules: PathRules,
) -> Result<(), OpsError> {
    let mut links = LinkGuard::new(top, false, rules);
    let linked = paths.find(|path| links.is_below_link(path));
    linked.map_or(Ok(()), |path| Err(OpsError::PathInsideLink(path.into())))
}

// MARK: - Before an operation

/// Lists what is changed against HEAD, staged or not.
const CHANGED: [&str; 9] = [
    "--literal-pathspecs",
    "diff",
    "--name-only",
    "-z",
    "--no-renames",
    "--no-ext-diff",
    "--no-relative",
    "HEAD",
    "--",
];

/// Lists the files of the tree that is named behind it. Without a `--`, which `ls-tree` would take for a path.
const FILES: [&str; 7] = [
    "--literal-pathspecs",
    "ls-tree",
    "-r",
    "--name-only",
    "-z",
    "--full-name",
    "--end-of-options",
];

/// Lists what each commit changes that is named behind it, against all of its parents, or what the changes in a stash
/// were made to: what git had, and what was staged.
const CHANGED_IN: [&str; 10] = [
    "diff-tree",
    "-r",
    "-m",
    "--root",
    "--no-commit-id",
    "--name-only",
    "-z",
    "--no-renames",
    "--no-ext-diff",
    "--no-relative",
];

/// Runs `check` from the top of the worktree, which it gets too, unless git looks for links itself.
fn at_top(
    repo: &mut Repo,
    check: impl FnOnce(&mut Gits, &str, Rules) -> Result<(), OpsError>,
) -> Result<(), OpsError> {
    let rules = repo.rules;
    if rules.links == Links::Inside {
        return Ok(());
    }
    let (top, _) = top_level(&mut repo.gits, repo.folder)?;
    repo.gits.inside(&top, |gits| check(gits, &top, rules))
}

/// For what git writes to get from the commit `from` to `to`: where the two differ, or all of `to` when `from` is no
/// commit, such as an unborn HEAD. Gives whether it is one.
fn require_diff_inside(
    gits: &mut Gits,
    top: &str,
    from: &str,
    to: &str,
    rules: Rules,
) -> Result<bool, OpsError> {
    let has_from = is_commit(gits, from)?;
    let differing = [
        "--literal-pathspecs",
        "diff-tree",
        "-r",
        "--name-only",
        "-z",
        "--no-renames",
        "--no-ext-diff",
        "--no-relative",
        "--end-of-options",
        from,
        to,
        "--",
    ];
    let all = [&FILES[..], &[to]].concat();
    let listing = if has_from { &differing[..] } else { &all };
    require_writes_inside(gits, top, listing, rules)?;
    Ok(has_from)
}

/// There must be some `paths`, from the folder of the gits, and none below a link unless git looks for links itself.
pub(super) fn require_paths(repo: &Repo, paths: &[String]) -> Result<(), OpsError> {
    if paths.is_empty() {
        return Err(OpsError::NoPaths);
    }
    if repo.rules.links == Links::Inside {
        return Ok(());
    }
    // As the disk here reads them: git refuses other names itself.
    let paths = paths.iter().map(|path| &**path);
    require_no_links(repo.folder, paths, PathRules::HOST)
}

/// Before a commit, which puts back what git stashed for a merge that stopped.
pub(super) fn require_autostash_inside(repo: &mut Repo) -> Result<(), OpsError> {
    if repo.rules.links == Links::Inside {
        return Ok(());
    }
    let mut files = git_paths(&mut repo.gits, repo.folder, &AUTOSTASHES)?;
    files.retain(|file| Path::new(file).try_exists().unwrap_or(true));
    if files.is_empty() {
        return Ok(());
    }
    let rules = repo.rules;
    let (top, _) = top_level(&mut repo.gits, repo.folder)?;
    repo.gits.inside(&top, |gits| {
        for file in files {
            let stash = id_in(Path::new(&file))?;
            let of_stash = [&CHANGED_IN[..], &["--end-of-options", &stash]].concat();
            require_writes_inside(gits, &top, &of_stash, rules)?;
            let untracked = format!("{stash}^3");
            if is_commit(gits, &untracked)? {
                let listing = [&FILES[..], &[&untracked]].concat();
                require_writes_inside(gits, &top, &listing, rules)?;
            }
        }
        Ok(())
    })
}

/// Before all changes are stashed, also the untracked files.
fn require_all_inside(gits: &mut Gits, top: &str, rules: Rules) -> Result<(), OpsError> {
    let untracked = [
        "ls-files",
        "--others",
        "--exclude-standard",
        "-z",
        "--full-name",
        "--",
        ":/",
    ];
    require_writes_inside(gits, top, &untracked, rules)?;
    require_writes_inside(gits, top, &CHANGED, rules)
}

/// Before the changes of `paths`, from the folder of the gits, or all changes are stashed.
pub(super) fn require_push_inside(
    repo: &mut Repo,
    paths: Option<&[String]>,
) -> Result<(), OpsError> {
    let Some(paths) = paths else {
        return at_top(repo, require_all_inside);
    };
    require_paths(repo, paths)?;
    let rules = repo.rules;
    if rules.links == Links::Inside {
        return Ok(());
    }
    let gits = &mut repo.gits;
    let (top, _) = top_level(gits, repo.folder)?;
    let untracked = [
        "--literal-pathspecs",
        "ls-files",
        "--others",
        "--exclude-standard",
        "-z",
        "--full-name",
        "--",
    ];
    for paths in batches(paths) {
        let paths: Vec<_> = paths.iter().map(|path| &**path).collect();
        for listing in [&untracked[..], &CHANGED] {
            require_writes_inside(gits, &top, &[listing, &paths].concat(), rules)?;
        }
    }
    Ok(())
}

/// Before the stash `hash`, which git listed, is applied to the worktree.
pub(super) fn require_apply_inside(repo: &mut Repo, hash: &str) -> Result<(), OpsError> {
    at_top(repo, |gits, top, rules| {
        let paths = touched(gits, hash, false)?;
        require_no_links(top, paths.iter().map(|path| &**path), rules.path)?;
        // An edit follows a file that the index has under another name by now, to where the stash names none.
        let base = format!("{hash}^1");
        let moved = [
            "diff",
            "--cached",
            "--name-only",
            "-z",
            "--no-renames",
            "--no-ext-diff",
            "--no-relative",
            &base,
            "--",
        ];
        require_writes_inside(gits, top, &moved, rules)
    })
}

/// Before `restore` writes `path` as the commit `source` has it, and removes what that does not have.
pub(super) fn require_restore_inside(
    repo: &mut Repo,
    source: &str,
    path: &String,
) -> Result<(), OpsError> {
    require_paths(repo, std::slice::from_ref(path))?;
    if repo.rules.links == Links::Inside {
        return Ok(());
    }
    require_files_inside(repo, source, std::slice::from_ref(path))?;
    require_tracked_inside(repo, path)
}

/// Before something writes the files at `path` that the index has.
pub(super) fn require_tracked_inside(repo: &mut Repo, path: &str) -> Result<(), OpsError> {
    let rules = repo.rules;
    let (top, _) = top_level(&mut repo.gits, repo.folder)?;
    let tracked = [
        "--literal-pathspecs",
        "ls-files",
        "-z",
        "--full-name",
        "--",
        path,
    ];
    require_writes_inside(&mut repo.gits, &top, &tracked, rules)
}

/// Before a checkout of `target`: what it writes, what goes along, and what is stashed first.
pub(super) fn require_checkout_inside(
    repo: &mut Repo,
    target: &str,
    changes: Changes,
) -> Result<(), OpsError> {
    at_top(repo, |gits, top, rules| {
        if changes == Changes::Stash {
            require_all_inside(gits, top, rules)?;
        }
        let target = as_checkout_reads(gits, target)?;
        let has_commit = require_diff_inside(gits, top, "HEAD", &target, rules)?;
        if changes != Changes::Carry {
            return Ok(());
        }
        let staged = ["ls-files", "-z", "--full-name", "--", ":/"];
        let changed = if has_commit { &CHANGED[..] } else { &staged };
        require_writes_inside(gits, top, changed, rules)
    })
}

/// Before a checkout of `paths` as `revision` has them, which replaces whatever stands there. In the place of a file
/// git deletes a folder with all in it, so neither that nor anything in it may be a link.
pub(super) fn require_replaces_inside(
    repo: &mut Repo,
    revision: &str,
    paths: &[String],
) -> Result<(), OpsError> {
    if repo.rules.links == Links::Inside {
        return Ok(());
    }
    let revision = as_checkout_reads(&mut repo.gits, revision)?;
    require_files_inside(repo, &revision, paths)
}

/// For the files that `revision` has at `paths`.
fn require_files_inside(repo: &mut Repo, revision: &str, paths: &[String]) -> Result<(), OpsError> {
    let gits = &mut repo.gits;
    let (top, _) = top_level(gits, repo.folder)?;
    let mut replaced = Replaced::new(&top, repo.rules.path);
    for paths in batches(paths) {
        let mut args = vec![
            "--literal-pathspecs",
            "ls-tree",
            "-r",
            "-z",
            "--full-name",
            "--end-of-options",
            revision,
        ];
        args.extend(paths.iter().map(|path| &**path));
        replaced.require_inside(&run(gits, &args)?, gits.cancel)?;
    }
    Ok(())
}

/// Before git puts files in the place of whatever stands there.
struct Replaced<'a> {
    top: &'a str,
    on_the_way: LinkGuard<'a>,
    or_there: LinkGuard<'a>,
}

impl<'a> Replaced<'a> {
    fn new(top: &'a str, rules: PathRules) -> Self {
        Self {
            top,
            on_the_way: LinkGuard::new(top, false, rules),
            or_there: LinkGuard::new(top, true, rules),
        }
    }

    /// For the files that an `ls-tree` or an `ls-files -s` lists with `-z`, from the top of the worktree.
    fn require_inside(&mut self, listing: &[u8], cancel: &CancelToken) -> Result<(), OpsError> {
        for record in records(listing)? {
            let tab = record.iter().position(|&byte| byte == b'\t');
            let (entry, path) = record.split_at(tab.ok_or(MALFORMED)?);
            let path = listed_path(&path[1..])?;
            // Git never puts a file in the place of a submodule.
            let is_submodule = entry.starts_with(b"160000 ");
            let guard = if is_submodule {
                &mut self.on_the_way
            } else {
                &mut self.or_there
            };
            if guard.is_below_link(&path) {
                return Err(OpsError::PathInsideLink(path));
            }
            let full = Path::new(self.top).join(&path);
            let full = full.to_str().ok_or(MALFORMED)?;
            if is_submodule || kind(full) != EntryKind::Folder {
                continue;
            }
            let link = first_link_in(full, true, cancel).map_err(|_| GitError::Cancelled)?;
            if let Some(link) = link {
                let from_top = paths::relative(self.top, &link, PathRules::HOST);
                let path = from_top.map_or(link, |(path, _)| path);
                return Err(OpsError::PathInsideLink(path));
            }
        }
        Ok(())
    }
}

/// `revision` as `checkout` reads it: a branch comes before a tag of the same name there.
fn as_checkout_reads(gits: &mut Gits, revision: &str) -> Result<String, OpsError> {
    if revision.starts_with("refs/") {
        return Ok(revision.into());
    }
    let branch = format!("refs/heads/{revision}");
    let args = ["show-ref", "--verify", "--quiet", &branch];
    let found = command(gits, &args, &[0, 1]).run(gits.cancel)?;
    Ok(if found.exit_code == 0 {
        branch
    } else {
        revision.into()
    })
}

pub(super) fn is_commit(gits: &mut Gits, revision: &str) -> Result<bool, OpsError> {
    let commit = format!("{revision}^{{commit}}");
    let args = ["rev-parse", "-q", "--verify", "--end-of-options", &commit];
    Ok(!run_allowing(gits, &args, &[0, 1])?.is_empty())
}

// MARK: - Before a merge, a rebase and the like

/// Before a merge to `target`, which moves files only where the two differ.
pub(super) fn require_target_inside(repo: &mut Repo, target: &str) -> Result<(), OpsError> {
    at_top(repo, |gits, top, rules| {
        require_diff_inside(gits, top, "HEAD", target, rules).map(drop)
    })
}

/// Before a merge of `targets`, and before git stashes the changes for it with `stashes_changes`. Both sides of a rename
/// are in the listing, and `Rules::merge_config` keeps git from a place that is not.
pub(super) fn require_merge_inside(
    repo: &mut Repo,
    targets: &[&str],
    stashes_changes: bool,
) -> Result<(), OpsError> {
    at_top(repo, |gits, top, rules| {
        require_plain_merge(gits, targets.len() > 1)?;
        for target in targets {
            require_diff_inside(gits, top, "HEAD", target, rules)?;
        }
        if stashes_changes {
            require_changes_inside(gits, top, rules)?;
        }
        Ok(())
    })
}

/// Before a hard reset to `target`, which throws the changes away.
pub(super) fn require_reset_inside(repo: &mut Repo, target: &str) -> Result<(), OpsError> {
    at_top(repo, |gits, top, rules| {
        require_diff_inside(gits, top, "HEAD", target, rules)?;
        require_changes_inside(gits, top, rules)
    })
}

/// Before each of `commits` is picked or reverted, `mainline` being the parent that a merge is compared with.
pub(super) fn require_picks_inside(
    repo: &mut Repo,
    commits: &[String],
    mainline: Option<&str>,
) -> Result<(), OpsError> {
    at_top(repo, |gits, top, rules| {
        require_plain_default(gits)?;
        for commit in commits {
            let parent = format!("{commit}^{}", mainline.unwrap_or("1"));
            require_diff_inside(gits, top, &parent, commit, rules)?;
            // A file that HEAD has under another name is written there, and only this one lists that name.
            require_diff_inside(gits, top, "HEAD", commit, rules)?;
        }
        Ok(())
    })
}

/// All files that git has. A patch that does not fit is merged with HEAD, and git may take any file there for one that
/// was renamed.
const STAGED: [&str; 4] = ["--literal-pathspecs", "ls-files", "-z", "--full-name"];

/// Before a rebase onto `onto` of the commits after `from`, or else of those that `onto` does not have, and before the
/// changes are stashed for it with `stashes_changes`.
pub(super) fn require_rebase_inside(
    repo: &mut Repo,
    onto: &str,
    from: Option<&str>,
    stashes_changes: bool,
) -> Result<(), OpsError> {
    at_top(repo, |gits, top, rules| {
        require_plain_default(gits)?;
        let commit = format!("{onto}^{{commit}}");
        let target = ["rev-parse", "--verify", "--end-of-options", &commit];
        let target = only_id(&run(gits, &target)?)?.ok_or(MALFORMED)?;
        let base = run_allowing(gits, &["merge-base", "HEAD", &target], &[0, 1])?;
        let base = only_id(&base)?;
        for from in [base.as_deref()].into_iter().chain(from.map(Some)) {
            let commits = commits_between(gits, from, "HEAD")?;
            require_commits_inside(gits, top, commits, rules)?;
        }
        require_diff_inside(gits, top, "HEAD", &target, rules)?;
        if stashes_changes {
            require_writes_inside(gits, top, &CHANGED, rules)?;
        }
        Ok(())
    })
}

/// Whether the config makes a rebase work with patches. Then git does not look for links itself where it writes. To
/// choose the other backend for the user is no way out: that one does not follow `apply.whitespace`, and keeps empty
/// commits.
pub(super) fn rebases_with_patches(gits: &mut Gits) -> Result<bool, OpsError> {
    let args = ["config", "-z", "--get", "rebase.backend"];
    Ok(run_allowing(gits, &args, &[0, 1])? == b"apply\0")
}

/// Before a rebase of the commits after `from`, when it works with patches: for what else it could write then.
pub(super) fn require_rebased_patches_inside(repo: &mut Repo, from: &str) -> Result<(), OpsError> {
    if !rebases_with_patches(&mut repo.gits)? {
        return Ok(());
    }
    if repo.rules.links == Links::Refuse {
        return at_top(repo, |gits, top, rules| {
            require_writes_inside(gits, top, &STAGED, rules)
        });
    }
    let commits = commits_between(&mut repo.gits, Some(from), "HEAD")?;
    require_no_foreign_links(repo, commits)
}

/// Before git applies what each of `commits` changes, a line each, as a patch. It sees the links that it has itself, and
/// a commit may put one in the place of a folder.
fn require_no_foreign_links(repo: &mut Repo, commits: Vec<u8>) -> Result<(), OpsError> {
    let rules = repo.rules.path;
    let (top, _) = top_level(&mut repo.gits, repo.folder)?;
    repo.gits.inside(&top, |gits| {
        let paths = changed_in(gits, commits)?;
        let mut links = LinkGuard::new(&top, false, rules);
        let below: Vec<_> = (paths.iter())
            .filter(|path| links.is_below_link(path))
            .collect();
        if below.is_empty() {
            return Ok(());
        }
        let tracked = run(gits, &["ls-files", "-s", "-v", "-z", "--full-name"])?;
        // Other flags than `H` are for a file that git was told to overlook.
        let tracked = records(&tracked)?.into_iter().filter_map(|record| {
            let (entry, path) = record.split_at(record.iter().position(|&byte| byte == b'\t')?);
            (entry.starts_with(b"H 120000 ") && entry.ends_with(b" 0")).then_some(&path[1..])
        });
        let tracked: HashSet<_> = tracked.collect();
        let is_foreign = |path: &str| {
            let mut folders = path.match_indices('/').map(|(end, _)| &path[..end]);
            let link = folders.find(|folder| kind(&format!("{top}/{folder}")) != EntryKind::Folder);
            link.is_none_or(|link| !tracked.contains(link.as_bytes()))
        };
        let foreign = below.into_iter().find(|path| is_foreign(path));
        foreign.map_or(Ok(()), |path| Err(OpsError::PathInsideLink(path.clone())))
    })
}

/// Before the commits up to HEAD are replayed onto `onto`, or all of them on nothing, while git stashes the changes.
pub(super) fn require_todo_inside(repo: &mut Repo, onto: Option<&str>) -> Result<(), OpsError> {
    if let Some(onto) = onto {
        return require_rebase_inside(repo, onto, None, true);
    }
    at_top(repo, |gits, top, rules| {
        require_plain_default(gits)?;
        let commits = commits_between(gits, None, "HEAD")?;
        require_commits_inside(gits, top, commits, rules)?;
        require_writes_inside(gits, top, &CHANGED, rules)
    })
}

/// The ids of the commits after `from` up to `to`, a line each. All of them without a `from`.
fn commits_between(gits: &mut Gits, from: Option<&str>, to: &str) -> Result<Vec<u8>, OpsError> {
    let range = from.map_or_else(|| to.into(), |from| format!("{from}..{to}"));
    Ok(run(gits, &["rev-list", "--end-of-options", &range])?)
}

/// For what each of `commits` changes, a line each: its id, or also the ids of what it is compared with instead of its
/// parents. A replay also writes a file that one adds and a later one removes, so what the two ends of it differ in is
/// not enough.
fn require_commits_inside(
    gits: &mut Gits,
    top: &str,
    commits: Vec<u8>,
    rules: Rules,
) -> Result<(), OpsError> {
    let paths = changed_in(gits, commits)?;
    require_no_links(top, paths.iter().map(|path| &**path), rules.path)
}

fn changed_in(gits: &mut Gits, commits: Vec<u8>) -> Result<Vec<String>, OpsError> {
    if commits.is_empty() {
        return Ok(Vec::new());
    }
    let mut git = command(gits, &[&CHANGED_IN[..], &["--stdin"]].concat(), &[0]);
    git.stdin = Some(commits);
    listed_paths(&git.run(gits.cancel)?.stdout)
}

/// For all that has changed in tracked files. Also without a commit in HEAD.
fn require_changes_inside(gits: &mut Gits, top: &str, rules: Rules) -> Result<(), OpsError> {
    let status = [
        "status",
        "--porcelain=v1",
        "-z",
        "--untracked-files=no",
        "--no-renames",
    ];
    let status = run(gits, &status)?;
    let paths = records(&status)?.into_iter().map(|record| {
        // `XY <path>`
        listed_path(record.get(3..).ok_or(MALFORMED)?)
    });
    let paths = paths.collect::<Result<Vec<_>, _>>()?;
    require_no_links(top, paths.iter().map(|path| &**path), rules.path)
}

// MARK: - Before an operation that stopped goes on

/// Where git keeps a stopped `git am`, and a rebase that works with patches.
const REBASE_APPLY: &str = "rebase-apply";
/// How much is read of a file with a few options there, and of a mail.
const MAX_OPTIONS: u64 = 64 << 10;
const MAX_MAIL: u64 = 256 << 20;

/// Before the rest of `stopped`, whose changed files are reset first when it `skips` a commit. One that stopped on its
/// only commit writes nothing more.
pub(super) fn require_rest_inside(
    repo: &mut Repo,
    stopped: Operation,
    skips: bool,
) -> Result<(), OpsError> {
    if repo.rules.links == Links::Inside {
        // Of all that goes on here, only patches lead git through a link.
        return match stopped {
            Operation::Am => require_patches_inside(repo),
            Operation::Rebase => require_patches_left_inside(repo),
            _ => Ok(()),
        };
    }
    if skips {
        at_top(repo, require_changes_inside)?;
    }
    match stopped {
        Operation::Merge => require_autostash_inside(repo),
        Operation::Rebase => {
            require_autostash_inside(repo)?;
            let folder = rebase_folder(repo)?;
            require_replay_inside(repo, &folder)
        }
        Operation::CherryPick | Operation::Revert => {
            let files = ["sequencer/head", "sequencer/todo", "sequencer/opts"];
            let files = git_paths(&mut repo.gits, repo.folder, &files)?;
            // Git goes on with the list, also when it does not know any more where that began.
            if !files[..2].iter().any(|file| may_exist(file)) {
                return Ok(());
            }
            let mainline = mainline_in(&mut repo.gits, &files[2])?;
            let commits = commits_to_do(&files[1])?;
            require_picks_inside(repo, &commits, mainline.as_deref())
        }
        Operation::Am => require_patches_inside(repo),
    }
}

/// Before a stopped rebase goes on where git looks for links itself, for one that works with patches.
fn require_patches_left_inside(repo: &mut Repo) -> Result<(), OpsError> {
    let folder = git_paths(&mut repo.gits, repo.folder, &[REBASE_APPLY])?;
    let folder = Path::new(&folder[0]);
    if !folder.is_dir() {
        return Ok(());
    }
    let commits = commits_in_mails(folder)?.commits;
    let commits: String = (commits.iter().map(|id| format!("{id}^{{commit}}\n"))).collect();
    // The ids in full. It fails when one is no commit.
    let mut git = command(&mut repo.gits, &["rev-list", "--no-walk", "--stdin"], &[0]);
    git.stdin = Some(commits.into());
    let commits = git.run(repo.gits.cancel)?.stdout;
    require_no_foreign_links(repo, commits)
}

/// Before `stopped` is taken back.
pub(super) fn require_abort_inside(repo: &mut Repo, stopped: Operation) -> Result<(), OpsError> {
    if repo.rules.links == Links::Inside {
        return Ok(());
    }
    at_top(repo, require_changes_inside)?;
    if matches!(stopped, Operation::Merge | Operation::Rebase) {
        require_autostash_inside(repo)?;
    }
    let original = match stopped {
        Operation::Merge | Operation::Am => {
            if is_commit(&mut repo.gits, "ORIG_HEAD")? {
                "ORIG_HEAD".into()
            } else if stopped == Operation::Am && is_commit(&mut repo.gits, "HEAD")? {
                // Git would take it for one that began without a commit, and delete the branch with all its files.
                let what = "aborting git am without ORIG_HEAD";
                return Err(OpsError::Unsupported(what.into()));
            } else {
                return Ok(());
            }
        }
        Operation::CherryPick | Operation::Revert => {
            // Without it git goes back to HEAD, and only throws the changes away.
            let file = git_paths(&mut repo.gits, repo.folder, &["sequencer/head"])?;
            if !may_exist(&file[0]) {
                return Ok(());
            }
            id_in(Path::new(&file[0]))?
        }
        Operation::Rebase => {
            let folder = rebase_folder(repo)?;
            id_in(&folder.join("orig-head"))?
        }
    };
    require_target_inside(repo, &original)
}

/// The folder that git goes on with. When both are there it takes the first one.
fn rebase_folder(repo: &mut Repo) -> Result<PathBuf, OpsError> {
    let folders = [REBASE_APPLY, "rebase-merge"];
    let folders = git_paths(&mut repo.gits, repo.folder, &folders)?;
    let mut folders = folders.into_iter().map(PathBuf::from);
    folders
        .find(|folder| folder.is_dir())
        .ok_or(OpsError::NoOperation)
}

/// Before the rest of the stopped rebase in `folder`.
fn require_replay_inside(repo: &mut Repo, folder: &Path) -> Result<(), OpsError> {
    let onto = id_in(&folder.join("onto"))?;
    let original = id_in(&folder.join("orig-head"))?;
    let is_apply = folder.ends_with(REBASE_APPLY);
    let to_do = if is_apply {
        commits_in_mails(folder)?
    } else {
        rebase_to_do(&mut repo.gits, folder)?
    };
    at_top(repo, |gits, top, rules| {
        require_diff_inside(gits, top, "HEAD", &original, rules)?;
        let mut commits = commits_between(gits, Some(&onto), &original)?;
        commits.extend(to_do.others(gits, &commits)?.into_bytes());
        require_commits_inside(gits, top, commits, rules)?;
        if to_do.begins_anew {
            require_writes_inside(gits, top, &[&FILES[..], &["HEAD"]].concat(), rules)?;
        }
        if is_apply {
            // What is staged is in HEAD by then.
            require_writes_inside(gits, top, &STAGED, rules)?;
        }
        Ok(())
    })
}

/// What a stopped rebase still has to do.
#[derive(Default)]
struct ToDo {
    /// Commits to replay. Their ids can be short.
    commits: Vec<String>,
    /// What it goes to or merges, each as the label and as the other revision that its name can stand for.
    targets: Vec<String>,
    /// Whether it goes on without any file.
    begins_anew: bool,
}

impl ToDo {
    /// Adds a line of the to-do list. `None` when it is not one that git writes.
    fn add(&mut self, line: &str) -> Option<()> {
        let blank = [' ', '\t'];
        let (command, rest) = line.split_once(blank).unwrap_or((line, ""));
        let mut rest = rest.trim_start_matches(blank);
        // The message comes from there.
        let message = ["-C", "-c"]
            .iter()
            .find_map(|&flag| rest.strip_prefix(flag));
        if matches!(command, "fixup" | "f" | "merge" | "m")
            && let Some(message) = message
        {
            rest = message.trim_start_matches(blank);
        }
        let mut words = rest.split(blank).filter(|word| !word.is_empty());
        match command {
            // They write no file. What `exec` runs is a command of the user, which can do anything.
            "exec" | "x" | "break" | "b" | "label" | "l" | "update-ref" | "u" | "noop" | "drop"
            | "d" => {}
            "pick" | "p" | "reword" | "r" | "edit" | "e" | "squash" | "s" | "fixup" | "f" => {
                self.commits.push(commit_id(words.next()?)?);
            }
            "merge" | "m" => {
                if message.is_some() {
                    self.commits.push(commit_id(words.next()?)?);
                }
                // The subject comes after a `#`.
                for word in words.take_while(|&word| word != "#") {
                    self.add_target(word)?;
                }
            }
            "reset" | "t" if rest.trim_end_matches(blank) == "[new root]" => {
                self.begins_anew = true;
            }
            "reset" | "t" => self.add_target(words.next()?)?,
            _ => return None,
        }
        Some(())
    }

    fn add_target(&mut self, name: &str) -> Option<()> {
        // Git writes a plain label or a short id there. All else can be another commit by the time that git comes to
        // it, or end in another place for git. Where case does not count `orig_head` is a file of git too. A label of
        // git such as `fix-HEAD` is none: git has no such file, and writes no `_` into a label.
        let last = name.rsplit(['/', '_']).next()?;
        let moves = last.eq_ignore_ascii_case("HEAD");
        let is_plain = !name.starts_with('-') && !name.contains(['@', '{', '}', '\u{FFFD}']);
        let label = format!("refs/rewritten/{name}");
        if moves || !is_plain || !is_ref_name(&label) {
            return None;
        }
        self.targets.extend([label, name.into()]);
        Some(())
    }

    /// The lines for `require_commits_inside` of all that is not among the lines of `known`. A file that HEAD has under
    /// another name is written there, and only a comparison with HEAD lists that name.
    fn others(&self, gits: &mut Gits, known: &[u8]) -> Result<String, OpsError> {
        let known: HashSet<_> = lines(known)?.into_iter().collect();
        let commits = self.commits.iter();
        let commits: Vec<_> = commits
            .filter(|commit| !known.contains(commit.as_bytes()))
            .collect();
        if commits.is_empty() && self.targets.is_empty() {
            return Ok(String::new());
        }
        let head = "HEAD".to_owned();
        let names = [&head].into_iter().chain(commits.iter().copied());
        let names: String = (names.chain(&self.targets))
            .map(|name| format!("{name}^{{commit}}\n"))
            .collect();
        let mut git = command(gits, &["cat-file", "--batch-check"], &[0]);
        git.stdin = Some(names.into());
        let found = git.run(gits.cancel)?.stdout;
        let found = lines(&found)?.into_iter().map(|line| {
            // `<id> commit <size>`, or the name and why there is none.
            let mut words = str::from_utf8(line).ok()?.split(' ');
            let id = words.next().filter(|id| is_object_id(id))?;
            (words.next() == Some("commit")).then_some(id)
        });
        let found: Vec<_> = found.collect();
        if found.len() != 1 + commits.len() + self.targets.len() {
            return Err(MALFORMED);
        }
        let head = found[0].ok_or(MALFORMED)?;
        let (replayed, targets) = found[1..].split_at(commits.len());
        let mut others = String::new();
        for id in replayed {
            let id = id.ok_or_else(unreadable_line)?;
            others += &format!("{id}\n{id} {head}\n");
        }
        // One that is not there yet stops the rebase, unless a line before makes it from what is listed here too.
        for id in targets.iter().flatten() {
            others += &format!("{id} {head}\n");
        }
        Ok(others)
    }
}

fn commit_id(word: &str) -> Option<String> {
    is_object_id(word).then(|| word.to_ascii_lowercase())
}

fn unreadable_line() -> OpsError {
    OpsError::Unsupported("a rebase to-do line Histq cannot read".into())
}

/// The to-do list in the `folder` of a stopped rebase. It has none after its last line, and when the file is not there
/// git refuses to go on.
fn rebase_to_do(gits: &mut Gits, folder: &Path) -> Result<ToDo, OpsError> {
    let read = |name| {
        let text = fs::read(folder.join(name)).map(|text| String::from_utf8_lossy(&text).into());
        match text {
            Err(error) if error.kind() != io::ErrorKind::NotFound => Err(unreadable_rebase()),
            text => Ok(text.ok()),
        }
    };
    let strategy: Option<String> = read("strategy")?;
    if strategy.is_none() {
        require_plain_default(gits)?;
    }
    let options = read("strategy_opts")?.unwrap_or_default();
    require_plain_strategy(
        strategy
            .as_deref()
            .map(|name| name.trim_end_matches(['\r', '\n'])),
        &options,
    )?;
    let list = read("git-rebase-todo")?.unwrap_or_default();
    // Git stops reading there.
    if list.contains('\0') {
        return Err(unreadable_line());
    }
    let mut to_do = ToDo::default();
    let mut comment = None;
    for line in list.lines() {
        let line = line.trim_start_matches([' ', '\t']);
        if line.is_empty() || line.starts_with('#') || to_do.add(line).is_some() {
            continue;
        }
        if comment.is_none() {
            comment = Some(comment_mark(gits)?);
        }
        let is_comment = (comment.as_ref()).is_some_and(|mark| line.starts_with(mark.as_str()));
        if !is_comment {
            return Err(unreadable_line());
        }
    }
    if to_do.begins_anew
        && let Some(id) = read("squash-onto")?
    {
        // Git begins with this commit then. The one that it makes itself has no files.
        let id = commit_id(id.trim_end()).ok_or_else(unreadable_rebase)?;
        to_do.commits.push(id);
    }
    Ok(to_do)
}

fn unreadable_rebase() -> OpsError {
    OpsError::Unsupported("a rebase Histq cannot read".into())
}

/// What begins a comment when the user does not want a `#` for that.
fn comment_mark(gits: &mut Gits) -> Result<String, OpsError> {
    let args = [
        "config",
        "-z",
        "--get-regexp",
        "^core\\.comment(char|string)$",
    ];
    let found = run_allowing(gits, &args, &[0, 1])?;
    // The last one counts, whichever of the two names it has.
    let mark = settings(&found)?.pop().map(|(_, mark)| mark);
    let mark = mark.filter(|mark| !mark.is_empty() && !mark.eq_ignore_ascii_case("auto"));
    Ok(mark.unwrap_or_else(|| "#".into()))
}

/// The names and values of a `config -z --get-regexp`.
fn settings(listing: &[u8]) -> Result<Vec<(String, String)>, OpsError> {
    let records = records(listing)?.into_iter().map(|record| {
        let record = String::from_utf8_lossy(record);
        let (name, value) = record.split_once('\n').unwrap_or((&record, ""));
        (name.to_owned(), value.to_owned())
    });
    Ok(records.collect())
}

/// Others can put files in places that no listing here has: `subtree` moves all of them into a folder, and a strategy
/// can be any program.
fn require_plain_strategy(strategy: Option<&str>, options: &str) -> Result<(), OpsError> {
    let refused = |what: &str| Err(OpsError::Unsupported(what.into()));
    if strategy.is_some_and(|name| !["ort", "recursive", "resolve"].contains(&name)) {
        return refused("a merge strategy other than ort, recursive or resolve");
    }
    // They can be in quotes.
    if options.replace(['"', '\'', '\\'], "").contains("subtree") {
        return refused("the merge strategy option subtree");
    }
    Ok(())
}

/// For the strategy of the config, which a rebase, a cherry-pick and a revert follow. They take the first
/// `pull.twohead` that git reads, so `-c` cannot replace that of the user as it does in a merge.
fn require_plain_default(gits: &mut Gits) -> Result<(), OpsError> {
    let args = ["config", "-z", "--get-all", "pull.twohead"];
    let found = run_allowing(gits, &args, &[0, 1])?;
    let Some(names) = records(&found)?.first().copied() else {
        return Ok(());
    };
    // The names of more than one can be in it.
    let name = String::from_utf8_lossy(names);
    require_plain_strategy(name.split(' ').next(), "")
}

/// The options of `git merge` that change neither which files it writes nor whether it stashes any. They have a
/// `--no-` form too.
const HARMLESS: [&str; 19] = [
    "ff",
    "ff-only",
    "log",
    "stat",
    "summary",
    "compact-summary",
    "squash",
    "commit",
    "edit",
    "verify",
    "verify-signatures",
    "rerere-autoupdate",
    "allow-unrelated-histories",
    "overwrite-ignore",
    "progress",
    "signoff",
    "gpg-sign",
    "quiet",
    "verbose",
];

/// For the options that `branch.<name>.mergeOptions` gives each merge into the branch: those in the arguments do not
/// replace a strategy there, they add to it. The strategies of `pull.octopus` count only for more than one target.
fn require_plain_merge(gits: &mut Gits, is_octopus: bool) -> Result<(), OpsError> {
    let names = "^(branch\\..*\\.mergeoptions|pull\\.octopus)$";
    let args = ["config", "-z", "--get-regexp", names];
    let found = settings(&run_allowing(gits, &args, &[0, 1])?)?;
    // The last value of a name counts.
    let found: HashMap<_, _> = found.into_iter().collect();
    let octopus = found.get("pull.octopus").filter(|_| is_octopus).into_iter();
    for name in octopus.flat_map(|names| names.split(' ')) {
        // Without the config it is this one.
        require_plain_strategy(Some(name).filter(|&name| name != "octopus"), "")?;
    }
    let mut elsewhere = (found.iter())
        .filter(|(name, value)| *name != "pull.octopus" && !stays_plain(value))
        .peekable();
    if elsewhere.peek().is_none() {
        return Ok(());
    }
    // On no branch git takes the options of one with the name `HEAD`.
    let head = head_name(gits)?;
    let own = head.strip_prefix("refs/heads/").unwrap_or(&head);
    let own = format!("branch.{own}.mergeoptions");
    if elsewhere.any(|(name, _)| *name == own) {
        let what = "branch.<name>.mergeOptions with an option that Histq does not know as harmless";
        return Err(OpsError::Unsupported(what.into()));
    }
    Ok(())
}

/// Whether a merge with these `options` still writes only what a listing has. Each word is looked at alone: in quotes,
/// cut short, or together with others it could be another one for git than for Histq.
fn stays_plain(options: &str) -> bool {
    if options.contains(['"', '\'', '\\']) {
        return false;
    }
    // As git splits them.
    let mut words = options
        .split([' ', '\t', '\n', '\r'])
        .filter(|word| !word.is_empty());
    while let Some(word) = words.next() {
        let strategy = match word {
            "-s" | "--strategy" => words.next(),
            _ => (word.strip_prefix("--strategy=")).or_else(|| word.strip_prefix("-s")),
        };
        let is_plain = if strategy.is_some() {
            require_plain_strategy(strategy, "").is_ok()
        } else if let Some(option) = word.strip_prefix("--") {
            let (name, _) = option.split_once('=').unwrap_or((option, ""));
            let positive = name.strip_prefix("no-").unwrap_or(name);
            HARMLESS.contains(&positive)
                || option == "no-autostash"
                || option.starts_with("cleanup=")
        } else {
            matches!(word, "-n" | "-e" | "-q" | "-v") || word.starts_with("-S")
        };
        if !is_plain {
            return false;
        }
    }
    true
}

/// Those that a `git rebase --apply` still has to do. Git takes only the id of a commit from each mail.
fn commits_in_mails(folder: &Path) -> Result<ToDo, OpsError> {
    // Without this file it would take the patches from the mails.
    if !folder.join("rebasing").exists() {
        return Err(unreadable_rebase());
    }
    let options = apply_options(folder).map_err(|_| unreadable_rebase())?;
    if !options.is_some_and(|options| options.iter().all(|option| stays_in_place(option))) {
        let what = "a rebase begun with apply options Histq does not know";
        return Err(OpsError::Unsupported(what.into()));
    }
    let mails = mails_left(folder).ok_or_else(unreadable_rebase)?;
    let commits = mails.map(|mail| {
        let mail = read_up_to(&mail, MAX_MAIL).ok()?;
        let line = mail.split(|&byte| byte == b'\n').next()?;
        let line = str::from_utf8(line).ok()?.strip_prefix("From ")?;
        commit_id(line.split(' ').next()?)
    });
    let commits = commits.collect::<Option<_>>();
    Ok(ToDo {
        commits: commits.ok_or_else(unreadable_rebase)?,
        ..ToDo::default()
    })
}

/// The options for `git apply` that git keeps in `folder`. `None` when git did not write them.
fn apply_options(folder: &Path) -> io::Result<Option<Vec<String>>> {
    let options = read_up_to(&folder.join("apply-opt"), MAX_OPTIONS)?;
    Ok(str::from_utf8(&options).ok().and_then(unquoted))
}

/// Whether a patch goes to the same files with this option.
fn stays_in_place(option: &str) -> bool {
    let context = option.strip_prefix("-C");
    let action = option.strip_prefix("--whitespace=");
    ["--ignore-whitespace", "--ignore-space-change"].contains(&option)
        || context.is_some_and(|lines| lines.bytes().all(|byte| byte.is_ascii_digit()))
        || action.is_some_and(|name| name.bytes().all(|b| b.is_ascii_lowercase() || b == b'-'))
}

/// The words of a line in which git has quoted each for a shell.
fn unquoted(line: &str) -> Option<Vec<String>> {
    let mut words = Vec::new();
    let mut rest = line.trim_ascii();
    while !rest.is_empty() {
        let mut word = String::new();
        rest = rest.strip_prefix('\'')?;
        loop {
            let (part, after) = rest.split_once('\'')?;
            word += part;
            // Git leaves the quotes for these two.
            let special = ['\'', '!'].into_iter().find_map(|special| {
                let after = after.strip_prefix('\\')?.strip_prefix(special)?;
                Some((special, after.strip_prefix('\'')?))
            });
            let Some((special, after)) = special else {
                rest = after;
                break;
            };
            word.push(special);
            rest = after;
        }
        words.push(word);
        if !rest.is_empty() && !rest.starts_with(|c: char| c.is_ascii_whitespace()) {
            return None;
        }
        rest = rest.trim_ascii_start();
    }
    Some(words)
}

/// All of a `file` in git's folder. Fails when it is larger than `limit`.
fn read_up_to(file: &Path, limit: u64) -> io::Result<Vec<u8>> {
    let mut bytes = Vec::new();
    let length = fs::File::open(file)?
        .take(limit + 1)
        .read_to_end(&mut bytes)?;
    if length as u64 > limit {
        return Err(io::ErrorKind::FileTooLarge.into());
    }
    Ok(bytes)
}

/// The files of the mails that git goes on with in `folder`, with the one that it stopped on.
fn mails_left(folder: &Path) -> Option<impl Iterator<Item = PathBuf>> {
    let count = |name| {
        let count = first_line(folder.join(name)).filter(|count| !count.starts_with('+'));
        let count = count.and_then(|count| count.parse::<i32>().ok());
        count.filter(|&count| count > 0)
    };
    let (next, last) = (count("next")?, count("last")?);
    (next <= last).then(|| (next..=last).map(|number| folder.join(format!("{number:04}"))))
}

/// The id in the first line of a `file` in git's folder.
fn id_in(file: &Path) -> Result<String, OpsError> {
    let id = first_line(file).filter(|id| is_object_id(id));
    id.ok_or_else(|| OpsError::InvalidName {
        what: NameKind::ObjectId,
        value: (file.file_name().unwrap_or_default().to_string_lossy()).into(),
    })
}

fn may_exist(file: &str) -> bool {
    Path::new(file).try_exists().unwrap_or(true)
}

/// The mainline that is kept with a sequence of picks. Refuses a merge strategy that could lead git elsewhere.
fn mainline_in(gits: &mut Gits, options: &str) -> Result<Option<String>, OpsError> {
    if !may_exist(options) {
        return Ok(None);
    }
    let names = "^options\\.(mainline|strategy|strategy-option)$";
    let args = ["config", "--file", options, "-z", "--get-regexp", names];
    let (mut mainline, mut strategy) = (None, None);
    let mut merge_options = String::new();
    for (name, value) in settings(&run_allowing(gits, &args, &[0, 1])?)? {
        match &*name {
            "options.mainline" => mainline = Some(value),
            "options.strategy" => strategy = Some(value),
            _ => merge_options += &(value + "\n"),
        }
    }
    require_plain_strategy(strategy.as_deref(), &merge_options)?;
    if let Some(mainline) = &mainline {
        require_name(NameKind::Mainline, mainline)?;
    }
    Ok(mainline)
}

/// Those in the to-do list of a sequence of picks or reverts. What it cannot read it refuses, so that no commit goes
/// unseen.
fn commits_to_do(file: &str) -> Result<Vec<String>, OpsError> {
    let refused = |what: &str| OpsError::Unsupported(what.into());
    let list =
        fs::read(file).map_err(|_| refused("a cherry-pick or revert without its to-do list"))?;
    let list = String::from_utf8_lossy(&list);
    let lines = list.lines().map(str::trim);
    let lines = lines.filter(|line| !line.is_empty() && !line.starts_with('#'));
    let commits = lines.map(|line| {
        let mut words = line.split_whitespace();
        let (Some("pick" | "p" | "revert"), Some(commit)) = (words.next(), words.next()) else {
            return Err(refused(
                "a cherry-pick or revert to-do line Histq cannot read",
            ));
        };
        require_name(NameKind::ObjectId, commit)?;
        Ok(commit.into())
    });
    commits.collect()
}

// MARK: - Patches in mails

/// Before `patch` is applied, from the `top` of the worktree where the gits run: git writes a new file through a link,
/// also where it sees that the link is one. `options` as for `patch_file::paths`.
pub(super) fn require_patch_inside(
    gits: &mut Gits,
    top: &str,
    patch: &[u8],
    options: &[String],
    rules: PathRules,
) -> Result<(), OpsError> {
    let paths = listed_paths(&patch_file::paths(gits.new, patch, options, gits.cancel)?)?;
    require_no_links(top, paths.iter().map(|path| &**path), rules)
}

/// Before `git am` applies all mails in `mailbox`. `keeps_cr` as `git am` gets it.
pub(super) fn require_mailbox_inside(
    repo: &mut Repo,
    mailbox: &[u8],
    keeps_cr: bool,
) -> Result<(), OpsError> {
    let rules = repo.rules;
    let (top, _) = top_level(&mut repo.gits, repo.folder)?;
    repo.gits.inside(&top, |gits| {
        if rules.links == Links::Refuse {
            require_plain_default(gits)?;
        }
        in_private_folder(|folder| {
            let mails = folder.join("mails");
            fs::create_dir(&mails).map_err(|error| failed(&mails, &error))?;
            let to = format!("-o{}", mails.to_str().ok_or(MALFORMED)?);
            // As am splits it. With `-b` a text that is no mailbox is one mail.
            let mut args = vec!["mailsplit", &to, "-b"];
            args.extend(keeps_cr.then_some("--keep-cr"));
            args.push("--");
            let mut git = command(gits, &args, &[0]);
            git.stdin = Some(mailbox.into());
            git.run(gits.cancel)?;
            let files = fs::read_dir(&mails).and_then(|files| {
                let files = files.map(|file| Ok(file?.path()));
                files.collect::<io::Result<Vec<_>>>()
            });
            let mut files = files.map_err(|error| failed(&mails, &error))?;
            files.sort_unstable();
            require_mails_inside(gits, &top, folder, files.into_iter(), &[], rules)
        })?;
        require_head_inside(gits, &top, rules)
    })
}

/// Before what is left of a stopped `git am`: its patches, and what it merges them with when they do not fit.
fn require_patches_inside(repo: &mut Repo) -> Result<(), OpsError> {
    let refused = |what: &str| OpsError::Unsupported(what.into());
    let rules = repo.rules;
    let folder = git_paths(&mut repo.gits, repo.folder, &[REBASE_APPLY])?;
    let folder = Path::new(&folder[0]);
    if !folder.is_dir() {
        // Git refuses to go on too.
        return match rules.links {
            Links::Inside => Ok(()),
            Links::Refuse => Err(OpsError::NoOperation),
        };
    }
    let options = apply_options(folder).map_err(|_| refused("a git am without its options"))?;
    let begun_with = || refused("a git am begun with apply options");
    let mut options = options.ok_or_else(begun_with)?;
    options.retain(|option| !stays_in_place(option));
    // The first two lead the patches to other places than their paths say, and the others leave something out.
    let leads = |option: &String| option.starts_with("-p") || option.starts_with("--directory=");
    let leaves_out = |option: &String| {
        let filters = ["--include=", "--exclude="];
        option == "--reject" || filters.iter().any(|name| option.starts_with(name))
    };
    let is_known = |option| rules.links == Links::Inside && (leads(option) || leaves_out(option));
    if !options.iter().all(is_known) {
        return Err(begun_with());
    }
    options.retain(leads);
    let mails = mails_left(folder);
    // With this file git takes the ids of commits from the mails, and not the patches.
    let mails = mails.filter(|_| !folder.join("rebasing").exists());
    let mails = mails.ok_or_else(|| refused("a git am Histq cannot read"))?;
    let (top, _) = top_level(&mut repo.gits, repo.folder)?;
    repo.gits.inside(&top, |gits| {
        in_private_folder(|folder| {
            require_mails_inside(gits, &top, folder, mails, &options, rules)
        })?;
        require_head_inside(gits, &top, rules)?;
        if rules.links == Links::Inside {
            return Ok(());
        }
        let staged = ["--literal-pathspecs", "ls-files", "-s", "-z", "--full-name"];
        // The first patch is committed with whatever is staged, and the others are merged with that.
        Replaced::new(&top, rules.path).require_inside(&run(gits, &staged)?, gits.cancel)
    })
}

/// Before `git am` applies the `mails`, one file each. `folder` is an own one for what is taken out of them.
fn require_mails_inside(
    gits: &mut Gits,
    top: &str,
    folder: &Path,
    mut mails: impl Iterator<Item = PathBuf>,
    options: &[String],
    rules: Rules,
) -> Result<(), OpsError> {
    let [message, patch] = ["message", "patch"].map(|name| folder.join(name));
    let files = [&message, &patch].map(|file| file.to_str().ok_or(MALFORMED));
    let [Ok(message), Ok(patch_file)] = files else {
        return Err(MALFORMED);
    };
    mails.try_for_each(|mail| {
        let mail = read_up_to(&mail, MAX_MAIL)
            .map_err(|_| OpsError::Unsupported("a git am without its patches".into()))?;
        // As am takes the patch out of a mail, for one from base64.
        let mut git = command(gits, &["mailinfo", "-u", message, patch_file], &[0]);
        git.stdin = Some(mail);
        git.run(gits.cancel)?;
        let text = fs::read(&patch).map_err(|error| failed(&patch, &error))?;
        if text.is_empty() {
            return Ok(());
        }
        require_patch_inside(gits, top, &text, options, rules.path)
    })
}

/// Before a patch that does not fit is merged with HEAD, which writes to the places where HEAD has its files.
fn require_head_inside(gits: &mut Gits, top: &str, rules: Rules) -> Result<(), OpsError> {
    if rules.links == Links::Inside || !is_commit(gits, "HEAD")? {
        return Ok(());
    }
    let files = [
        "--literal-pathspecs",
        "ls-tree",
        "-r",
        "-z",
        "--full-name",
        "--end-of-options",
        "HEAD",
    ];
    Replaced::new(top, rules.path).require_inside(&run(gits, &files)?, gits.cancel)
}

fn failed(path: &Path, error: &io::Error) -> OpsError {
    OpsError::Disk {
        path: path.to_string_lossy().into(),
        error: error.to_string(),
    }
}

/// Runs `work` with a new folder that is gone afterwards. It holds nothing but patches.
fn in_private_folder<T>(work: impl FnOnce(&Path) -> Result<T, OpsError>) -> Result<T, OpsError> {
    let folder = std::env::temp_dir().join(format!("HistqAm-{}", random_id()));
    make_private_folder(&folder).map_err(|error| failed(&folder, &error))?;
    let result = work(&folder);
    let _ = fs::remove_dir_all(&folder);
    result
}

fn make_private_folder(folder: &Path) -> io::Result<()> {
    #[cfg_attr(not(unix), expect(unused_mut))]
    let mut builder = DirBuilder::new();
    #[cfg(unix)]
    {
        use std::os::unix::fs::DirBuilderExt;
        builder.mode(0o700);
    }
    builder.create(folder)
}

// MARK: - Paths that git prints

/// The top of the worktree that has `folder`, and the way from there to `folder`: empty, or with a `/` at its end.
pub fn top_level(gits: &mut Gits, folder: &str) -> Result<(String, String), OpsError> {
    let output = run(gits, &["rev-parse", "--show-toplevel", "--show-prefix"])?;
    // A path with a line feed gives more lines, and nobody could tell which of them is what.
    let [top, prefix] = lines(&output)?[..] else {
        return Err(MALFORMED);
    };
    Ok((local_top(top, folder)?, listed_path(prefix)?))
}

/// The top that git `printed` for the worktree that has `folder`.
pub(super) fn local_top(printed: &[u8], folder: &str) -> Result<String, OpsError> {
    local_path(&listed_path(printed)?, folder).ok_or(MALFORMED)
}

/// The absolute path that git `printed` for the worktree at `folder`, to open it. `None` for one on a server when
/// `folder` is not there too: a `.git` file or `core.worktree` can name any server, which would then get the user's
/// credentials.
pub(super) fn local_path(printed: &str, folder: &str) -> Option<String> {
    if cfg!(windows) {
        windows_path(printed, folder, connected_shares)
    } else {
        printed.starts_with('/').then(|| printed.into())
    }
}

/// On a drive that is connected to a share git prints the share, so such a path goes back to the drive of `folder`.
fn windows_path(
    printed: &str,
    folder: &str,
    shares: impl FnOnce() -> Vec<(char, String)>,
) -> Option<String> {
    const RULES: PathRules = PathRules::Windows;
    if !paths::is_absolute(printed, RULES) {
        return None;
    }
    let path = paths::standardized(printed, RULES);
    if !is_unc_or_device(&path, RULES) || is_unc_or_device(folder, RULES) {
        return Some(path);
    }
    let (letter, _) = folder.split_once(':')?;
    let shares = shares().into_iter();
    let mut shares = shares.filter(|(other, _)| letter.eq_ignore_ascii_case(&other.to_string()));
    let (way, _) = paths::relative(&shares.next()?.1, &path, RULES)?;
    let is_on_drive = way.split('/').next() != Some("..");
    is_on_drive.then(|| paths::resolve(&format!(r"{letter}:\"), &way, RULES))
}

#[cfg(test)]
mod tests {
    use super::windows_path;

    #[test]
    fn a_path_on_a_server_is_opened_only_through_the_drive_of_the_worktree() {
        let shares = [('Z', r"\\nas\t"), ('T', r"\\nas\t\team")];
        let shares = shares.map(|(letter, share)| (letter, share.to_owned()));
        for (printed, folder, expected) in [
            ("C:/x/.git", r"C:\x", Some(r"C:\x\.git")),
            // The repository of a linked worktree may be on another drive.
            ("D:/x/.git", r"C:\x", Some(r"D:\x\.git")),
            ("//nas/t/x/.git", r"Z:\x", Some(r"Z:\x\.git")),
            ("//NAS/T/x/.git", r"z:\x", Some(r"Z:\x\.git")),
            ("//nas/t", r"Z:\", Some(r"Z:\")),
            ("//nas/t/team/x", r"T:\x", Some(r"T:\x")),
            ("//nas/t/x", r"\\nas\t\x", Some(r"\\nas\t\x")),
            // Not on the drive of the worktree.
            ("//nas/t/other", r"T:\x", None),
            ("//nas/t/x", r"C:\x", None),
            ("//evil/t/x", r"Z:\x", None),
            ("//nas/t2/x", r"Z:\x", None),
            ("//nas/t/../../../evil/x", r"C:\x", None),
            // Nobody knows what is behind it.
            ("//nas/t/x", r"Q:\x", None),
            (r"\\?\UNC\nas\t\x", r"Z:\x", None),
            (r"\??\C:\x", r"C:\x", None),
            ("x/.git", r"C:\x", None),
            ("", r"C:\x", None),
        ] {
            let found = windows_path(printed, folder, || shares.to_vec());
            assert_eq!(found.as_deref(), expected, "{printed} in {folder}");
        }
    }
}
