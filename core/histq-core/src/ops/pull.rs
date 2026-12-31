//! Pulls, into the current branch and into one that is not checked out, and the other fetches that are for one branch.
//!
//! NOTHING IS RECORDED. A pull also fetched, and no undo takes that back.
//!
//! ONLY THE FETCH CAN HAVE A TOKEN. The merge or the rebase behind it runs hooks and filters of the repository, so it is
//! another git, with the environment of a write. It works with the commits that were checked: by then another program
//! may have written something else into `FETCH_HEAD`.

use std::fs;
use std::path::Path;

use serde::Deserialize;

use super::autostash::{stash_top, stashes_now};
use super::frame::AUTOSTASHES;
use super::guards::{
    is_commit, rebases_with_patches, require_merge_inside, require_rebase_inside,
    require_rebased_patches_inside,
};
use super::history::{head_name, is_ancestor};
use super::index::Signing;
use super::network::{
    Asked, Network, fetch_target, refuse_loop, run_decided, run_gated, time_left,
};
use super::remotes::{require_listed, require_remote};
use super::repo_state::git_paths;
use super::{
    MALFORMED, MAX_PATHS, NameKind, OpsError, Repo, command, failure, is_full_id, is_set, only_id,
    only_text, require_full_id, require_name, run, run_allowing, write_command,
};
use crate::diff::command as command_with;
use crate::diff::read::between_commits;
use crate::git_env::gate::{Decision, Target};
use crate::git_env::listings::Gits;
use crate::process::{FailureClass, GitError};
use crate::read::log::is_ref_name;
use crate::read::refs::{WORKTREE_ARGUMENTS, parse_worktrees};
use crate::read::submodules::Links;
use crate::toolchain::GitVersion;

/// How a pull may end. This counts whatever the config says.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum PullMode {
    /// With a merge commit when it must.
    FastForward,
    FastForwardOnly,
    /// The own commits go onto those of the remote.
    Rebase,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Pulled {
    Done,
    /// The merge or the rebase stopped, and git holds the changes until it goes on or is taken back.
    AutostashPending,
}

// MARK: - Into the current branch

/// Pulls what the current branch follows. With `autostash` git stashes the changes of tracked files and puts them back.
///
/// `is_plain` asks for one `git pull` where git needs no token. That also works with what `git remote` does not list. It
/// is a fetch and then a merge or a rebase all the same when something must be looked at between them.
///
/// Fails with `AutostashKept` when the changes stay in a stash. The caller has the turn in the lane, here and in all
/// that follow.
pub fn run_pull(
    repo: &mut Repo,
    network: &Network,
    mode: PullMode,
    autostash: bool,
    is_plain: bool,
) -> Result<Pulled, OpsError> {
    if !autostash {
        return pull(repo, network, mode, false, is_plain).map(|()| Pulled::Done);
    }
    let top = stash_top(&mut repo.gits)?;
    let files = git_paths(&mut repo.gits, repo.folder, &AUTOSTASHES)?;
    let is_pending = || files.iter().any(|file| Path::new(file).exists());
    // One that is there already is of an earlier pull.
    let was_pending = is_pending();
    let result = pull(repo, network, mode, true, is_plain);
    // Git ends well also when the changes did not fit any more.
    let now = stashes_now(repo, stash_top)?;
    if now.is_some() && now != top {
        return Err(OpsError::AutostashKept(now));
    }
    if result.is_err() && !was_pending && is_pending() {
        return Ok(Pulled::AutostashPending);
    }
    result.map(|()| Pulled::Done)
}

fn pull(
    repo: &mut Repo,
    network: &Network,
    mode: PullMode,
    autostash: bool,
    is_plain: bool,
) -> Result<(), OpsError> {
    let deadline = network.deadline();
    // A branch without a commit has nothing to rebase, and becomes what was fetched.
    let is_rebase = mode == PullMode::Rebase && is_commit(&mut repo.gits, "HEAD")?;
    let is_plain = is_plain
        && repo.rules.links == Links::Inside
        && !(is_rebase && rebases_with_patches(&mut repo.gits)?);
    // Then `git pull` fetches each remote by its name, and so each group with such a name.
    if is_plain && is_set(&mut repo.gits, "fetch.all")? {
        refuse_loop(repo, None)?;
    }
    // Then nobody asks the gate either.
    let has_account = !network.credentials.is_empty();
    let upstream = match is_plain {
        true if !has_account => None,
        true => match Upstream::read(&mut repo.gits) {
            Err(error) if error == GitError::Cancelled.into() => return Err(error),
            upstream => upstream.ok(),
        },
        false => Some(Upstream::read(&mut repo.gits)?),
    };
    let at_once = |repo: &mut Repo, decision| {
        let mode: &[_] = match mode {
            PullMode::FastForward => &["--no-rebase", "--ff", "--no-edit"],
            PullMode::FastForwardOnly => &["--no-rebase", "--ff-only"],
            PullMode::Rebase => &["--rebase"],
        };
        let args = [&config(repo)[..], &["pull"], mode, stashing(autostash)].concat();
        run_decided(
            repo,
            network,
            &args,
            None,
            decision,
            Asked::ByUser,
            deadline,
        )
        .map(drop)
    };
    let Some(Upstream { branch, remote }) = upstream else {
        time_left(deadline, repo.gits.cancel)?;
        return at_once(repo, Decision::LookupFailed {});
    };
    require_listed(repo, &remote)?;
    // Refuses a git folder on a server, before anything is written there.
    let file = git_paths(&mut repo.gits, repo.folder, &["FETCH_HEAD"])?;
    if !is_plain {
        refuse_loop(repo, Some(std::slice::from_ref(&remote)))?;
    }
    // The fetch moves what this looks at.
    let fork_point = if is_rebase {
        fork_point(&mut repo.gits, "@{upstream}", "HEAD")?
    } else {
        None
    };
    let target = fetch_target(&remote);
    time_left(deadline, repo.gits.cancel)?;
    let decision = network.decide(repo, &target)?;
    if is_plain && !matches!(decision, Decision::Attach(_)) {
        return at_once(repo, decision);
    }
    let args = ["fetch", "--end-of-options", &remote];
    let target = Some(&target);
    run_decided(
        repo,
        network,
        &args,
        target,
        decision,
        Asked::ByUser,
        deadline,
    )?;

    let fetch_head = fs::read(&file[0]).unwrap_or_default();
    let fetched = for_merge(&fetch_head);
    if fetched.is_empty() {
        let text = "Your configuration specifies a branch to merge from the remote, but no such ref was fetched.";
        return Err(failure(FailureClass::Other, text));
    }
    if !is_rebase {
        return merge(repo, &branch, mode, autostash, (&fetch_head, &fetched));
    }
    let [onto] = fetched[..] else {
        let text = "Cannot rebase onto multiple branches.";
        return Err(failure(FailureClass::Other, text));
    };
    let from = fork_point.as_deref();
    let stashes = autostash || repo.rules.autostash_config;
    require_rebase_inside(repo, onto, from, stashes)?;
    let from = from.unwrap_or(onto);
    require_rebased_patches_inside(repo, from)?;
    let args = [
        &config(repo)[..],
        &["rebase"],
        stashing(autostash),
        &["--onto", onto, "--end-of-options", from],
    ];
    write_command(&mut repo.gits, &args.concat()).run(repo.gits.cancel)?;
    Ok(())
}

/// Merges the commits `fetched`, which `fetch_head` names, into the current `branch`, as `git merge FETCH_HEAD` does.
fn merge(
    repo: &mut Repo,
    branch: &str,
    mode: PullMode,
    autostash: bool,
    (fetch_head, fetched): (&[u8], &[&str]),
) -> Result<(), OpsError> {
    let stashes = autostash || repo.rules.autostash_config;
    require_merge_inside(repo, fetched, stashes)?;
    let is_ff_only = mode == PullMode::FastForwardOnly;
    let message = if is_ff_only || is_behind(repo, fetched)? {
        None
    } else {
        Some(merge_message(repo, branch, fetch_head)?)
    };
    let mode: &[_] = if is_ff_only {
        &["--ff-only"]
    } else {
        &["--ff", "--no-edit"]
    };
    let mut args = [
        &config(repo)[..],
        &["merge"],
        stashing(autostash),
        mode,
        &[],
    ]
    .concat();
    if let Some(message) = &message {
        // The message has the list of commits already, if there is to be one.
        args.extend(["--no-log", "-m", message]);
    }
    args.push("--end-of-options");
    args.extend(fetched);
    write_command(&mut repo.gits, &args).run(repo.gits.cancel)?;
    Ok(())
}

/// Whether the branch only has to move, so that git writes no message.
fn is_behind(repo: &mut Repo, fetched: &[&str]) -> Result<bool, OpsError> {
    let [fetched] = fetched else {
        return Ok(false);
    };
    match is_ancestor(&mut repo.gits, "HEAD", fetched) {
        // Without a commit in HEAD.
        Err(OpsError::Git(GitError::Failed { .. })) => Ok(true),
        answer => answer,
    }
}

/// What `git merge FETCH_HEAD` would say. For the ids alone it names no branch and no remote.
fn merge_message(repo: &mut Repo, branch: &str, fetch_head: &[u8]) -> Result<String, OpsError> {
    let name = format!("branch.{branch}.mergeOptions");
    let options = run_allowing(&mut repo.gits, &["config", "--get", &name], &[0, 1])?;
    let options = String::from_utf8_lossy(&options);
    let mut args = vec!["fmt-merge-msg"];
    // It knows the config for the list of commits, but not these options.
    let is_log = |word: &&str| *word == "--no-log" || word.starts_with("--log");
    args.extend(options.split_whitespace().filter(is_log));
    let mut git = command(&mut repo.gits, &args, &[0]);
    git.stdin = Some(fetch_head.into());
    let message = git.run(repo.gits.cancel)?.stdout;
    let message = without_credits(&String::from_utf8_lossy(&message));
    if message.len() > MAX_PATHS {
        // No command line holds all of the list.
        return Ok(message.lines().next().unwrap_or_default().into());
    }
    Ok(message)
}

/// Without the lines `# By <authors>` and `# Via <committers>` before each list of commits. They are for an editor, and a
/// merge without one does not write them. Git can begin them with something else than `#`.
fn without_credits(message: &str) -> String {
    let is_credit = |line: &str| {
        let text = line.split_once(' ').map_or("", |(_, text)| text);
        text.starts_with("By ") || text.starts_with("Via ")
    };
    let mut kept: Vec<&str> = Vec::new();
    for line in message.split_inclusive('\n') {
        if line.starts_with("* ") {
            // At most one of each.
            for _ in 0..2 {
                kept.pop_if(|line| is_credit(line));
            }
        }
        kept.push(line);
    }
    kept.concat()
}

fn config(repo: &Repo) -> Vec<&'static str> {
    [repo.rules.own_autostash_config(), repo.rules.merge_config()].concat()
}

fn stashing(autostash: bool) -> &'static [&'static str] {
    if autostash { &["--autostash"] } else { &[] }
}

/// The current branch, and the remote that it follows.
struct Upstream {
    branch: String,
    remote: String,
}

impl Upstream {
    /// Without one git's own words are the error.
    fn read(gits: &mut Gits) -> Result<Self, OpsError> {
        let head = head_name(gits)?;
        let Some(branch) = head.strip_prefix("refs/heads/") else {
            let text = "You are not currently on a branch.";
            return Err(failure(FailureClass::Other, text));
        };
        let name = format!("branch.{branch}.remote");
        let remote = run_allowing(gits, &["config", "--get", &name], &[0, 1])?;
        let remote = only_text(&remote)?.ok_or_else(|| {
            let text = "There is no tracking information for the current branch.";
            failure(FailureClass::Other, text)
        })?;
        let branch = branch.into();
        Ok(Self { branch, remote })
    }
}

/// The ids that a fetch marked in `FETCH_HEAD` for a merge.
fn for_merge(fetch_head: &[u8]) -> Vec<&str> {
    // `<id> TAB <nothing or not-for-merge> TAB <description>`
    let lines = fetch_head.split(|&byte| byte == b'\n');
    let ids = lines.filter_map(|line| {
        let mut fields = line.split(|&byte| byte == b'\t');
        let (id, mark) = (fields.next()?, fields.next()?);
        let id = str::from_utf8(id).ok().filter(|id| is_full_id(id))?;
        mark.is_empty().then_some(id)
    });
    ids.collect()
}

/// Where the commits of `branch` begin that `upstream` never had, as `git pull --rebase` finds it. `None` when git
/// cannot say.
fn fork_point(gits: &mut Gits, upstream: &str, branch: &str) -> Result<Option<String>, OpsError> {
    let args = ["merge-base", "--fork-point", upstream, branch];
    match run_allowing(gits, &args, &[0, 1, 128]) {
        Ok(output) => Ok(only_id(&output).unwrap_or(None)),
        Err(GitError::Cancelled) => Err(GitError::Cancelled.into()),
        Err(_) => Ok(None),
    }
}

// MARK: - Into another branch

/// Pulls `remote_branch` of `remote` into the local `branch`, which no worktree has checked out. Merges and rebases in
/// memory, so no hook runs and no file is written. The branch moves last. `version` is that of git; without it git is
/// asked.
pub fn pull_branch(
    repo: &mut Repo,
    network: &Network,
    branch: &str,
    remote: &str,
    remote_branch: &str,
    mode: PullMode,
    version: Option<GitVersion>,
) -> Result<(), OpsError> {
    require_remote_name(repo, remote)?;
    require_name(NameKind::Branch, branch)?;
    require_name(NameKind::Branch, remote_branch)?;
    let name = format!("refs/heads/{branch}");
    let worktrees = run(&mut repo.gits, &WORKTREE_ARGUMENTS)?;
    let mut worktrees = parse_worktrees(&worktrees, None).list.into_iter();
    if let Some(worktree) = worktrees.find(|worktree| worktree.branch == Some(name.as_bytes())) {
        let path = String::from_utf8_lossy(worktree.path);
        let text = format!("{branch} is checked out in {path}. Pull it there.");
        return Err(failure(FailureClass::Other, text));
    }
    let fork_point = if mode == PullMode::Rebase {
        // The fetch moves what this looks at.
        fork_point(&mut repo.gits, &format!("{branch}@{{upstream}}"), &name)?
    } else {
        None
    };
    let source = format!("refs/heads/{remote_branch}");
    let args = ["fetch", "--end-of-options", remote, &source];
    let target = fetch_target(remote);
    run_gated(repo, network, &args, Some(&target), network.deadline())?;
    let gits = &mut repo.gits;
    let fetched = commit_id(gits, "FETCH_HEAD")?;
    let local = commit_id(gits, &name)?;
    if is_ancestor(gits, &fetched, &local)? {
        return Ok(());
    }
    let tracking = format!("{remote}/{remote_branch}");
    let (new, log) = if is_ancestor(gits, &local, &fetched)? {
        (fetched, "pull: fast-forward".into())
    } else {
        let needs_git = |can: &str, version: GitVersion, minor: i32| {
            let GitVersion {
                major,
                minor: is,
                patch,
            } = version;
            let reason = format!(
                "git {major}.{is}.{patch} cannot {can} without a checkout (2.{minor} or later can)"
            );
            let too_old = (major, is) < (2, minor);
            too_old
                .then(|| needs_checkout(branch, reason))
                .map_or(Ok(()), Err)
        };
        match mode {
            PullMode::FastForwardOnly => {
                let text = format!(
                    "{branch} and {tracking} have diverged, so {branch} cannot be fast-forwarded."
                );
                return Err(failure(FailureClass::NonFastForward, text));
            }
            PullMode::FastForward => {
                needs_git("merge", version_of(gits, version)?, 38)?;
                let new = merge_in_memory(repo, branch, &local, &fetched, &tracking)?;
                (new, format!("pull: merge {tracking}"))
            }
            PullMode::Rebase => {
                needs_git("rebase", version_of(gits, version)?, 44)?;
                let from = fork_point.as_ref().unwrap_or(&fetched);
                let new = rebase_in_memory(gits, branch, &fetched, from)?;
                (new, format!("pull: rebase onto {tracking}"))
            }
        }
    };
    // Fails when the branch has moved meanwhile.
    let args = ["update-ref", "-m", &log, &name, &new, &local];
    write_command(&mut repo.gits, &args).run(repo.gits.cancel)?;
    Ok(())
}

fn version_of(gits: &mut Gits, known: Option<GitVersion>) -> Result<GitVersion, OpsError> {
    if let Some(version) = known {
        return Ok(version);
    }
    let output = run(gits, &["version"])?;
    // One that nobody can read counts as an old one.
    let unknown = GitVersion {
        major: 0,
        minor: 0,
        patch: 0,
    };
    Ok(GitVersion::parse(&String::from_utf8_lossy(&output)).unwrap_or(unknown))
}

fn needs_checkout(branch: &str, reason: impl Into<String>) -> OpsError {
    OpsError::PullNeedsCheckout {
        branch: branch.into(),
        reason: reason.into(),
    }
}

/// The merge commit of `fetched` into `branch`, which is at `local`.
fn merge_in_memory(
    repo: &mut Repo,
    branch: &str,
    local: &str,
    fetched: &str,
    tracking: &str,
) -> Result<String, OpsError> {
    let gits = &mut repo.gits;
    let args = [
        "merge-tree",
        "--write-tree",
        "--name-only",
        "-z",
        local,
        fetched,
    ];
    let merged = command(gits, &args, &[0, 1]).run(gits.cancel)?;
    // The tree, the paths in conflict, nothing, and then messages.
    let mut fields = merged.stdout.split(|&byte| byte == 0);
    let tree = fields.next().unwrap_or_default();
    if merged.exit_code != 0 {
        let mut paths: Vec<String> = Vec::new();
        for path in fields.take_while(|path| !path.is_empty()) {
            let path = String::from_utf8_lossy(path).into();
            if !paths.contains(&path) {
                paths.push(path);
            }
        }
        return Err(OpsError::PullWouldConflict {
            branch: branch.into(),
            paths,
        });
    }
    let tree = only_id(tree).unwrap_or(None).ok_or_else(|| {
        let text = "git merge-tree did not write a tree.";
        failure(FailureClass::Other, text)
    })?;

    let file = git_paths(gits, repo.folder, &["FETCH_HEAD"])?;
    let fetch_head = fs::read(&file[0]).unwrap_or_default();
    let mut message = Vec::new();
    // Not when another fetch has written it by now.
    if fetch_head.starts_with(fetched.as_bytes()) {
        let args = ["fmt-merge-msg", "--into-name", branch];
        let mut git = command(gits, &args, &[0]);
        git.stdin = Some(fetch_head);
        message = match git.run(gits.cancel) {
            Ok(output) => without_credits(&String::from_utf8_lossy(&output.stdout)).into(),
            Err(GitError::Cancelled) => return Err(GitError::Cancelled.into()),
            Err(_) => message,
        };
    }
    if message.trim_ascii().is_empty() {
        message = format!("Merge remote-tracking branch '{tracking}' into {branch}\n").into();
    }
    // `commit-tree` does not look at the config.
    let signing = if is_set(gits, "commit.gpgSign")? {
        Signing::Sign
    } else {
        Signing::Default
    };
    let args = [
        &["commit-tree"],
        signing.flags(),
        &["-p", local, "-p", fetched, "-F", "-", &tree],
    ];
    let mut git = write_command(gits, &args.concat());
    git.stdin = Some(message);
    only_id(&git.run(gits.cancel)?.stdout)?.ok_or(MALFORMED)
}

/// The last one of the commits of `branch` after `from`, once they are on `fetched`.
fn rebase_in_memory(
    gits: &mut Gits,
    branch: &str,
    fetched: &str,
    from: &str,
) -> Result<String, OpsError> {
    if is_set(gits, "commit.gpgSign")? {
        let reason = "commits are signed here, and only a checked-out rebase signs them";
        return Err(needs_checkout(branch, reason));
    }
    let name = format!("refs/heads/{branch}");
    let range = format!("{from}..{name}");
    // Git only says where the branch would go. An older one can do nothing else.
    let print = "replay.refAction=print";
    let args = ["-c", print, "replay", "--onto", fetched, &range];
    let every_code: Vec<_> = (0..=255).collect();
    let replayed = command(gits, &args, &every_code).run(gits.cancel)?;
    match replayed.exit_code {
        0 => {}
        1 => {
            return Err(OpsError::PullWouldConflict {
                branch: branch.into(),
                paths: Vec::new(),
            });
        }
        _ => {
            let reason = replayed.stderr_tail.trim().replace("fatal: ", "");
            return Err(needs_checkout(
                branch,
                if reason.is_empty() {
                    "git replay failed".into()
                } else {
                    reason
                },
            ));
        }
    }
    let output = String::from_utf8_lossy(&replayed.stdout);
    let new = output.lines().find_map(|line| {
        // `update <ref> <new> <old>`
        let words: Vec<_> = line.split_whitespace().collect();
        let [verb, updated, new, _] = words[..] else {
            return None;
        };
        (verb == "update" && updated == name && is_full_id(new)).then(|| new.into())
    });
    new.ok_or_else(|| needs_checkout(branch, format!("git replay did not rebase {branch}")))
}

fn commit_id(gits: &mut Gits, revision: &str) -> Result<String, OpsError> {
    let commit = format!("{revision}^{{commit}}");
    let args = ["rev-parse", "--verify", "--end-of-options", &commit];
    only_id(&run(gits, &args)?)?.ok_or(MALFORMED)
}

/// A remote that git lists when the rules say so, or else what could be the name of one.
fn require_remote_name(repo: &mut Repo, remote: &str) -> Result<(), OpsError> {
    if repo.rules.listed_remotes {
        return require_remote(repo, remote);
    }
    require_name(NameKind::Remote, remote)
}

// MARK: - One ref

/// Fetches one ref of `remote` into a local branch, such as `pull/12/head:pr/12`. One that is there already only moves
/// forward.
pub fn fetch_refspec(
    repo: &mut Repo,
    network: &Network,
    remote: &str,
    refspec: &str,
) -> Result<(), OpsError> {
    require_name(NameKind::Refspec, refspec)?;
    let (source, branch) = source_and_branch(refspec).ok_or(MALFORMED)?;
    require_remote_name(repo, remote)?;
    require_name(NameKind::Branch, branch)?;
    let refspec = format!("{source}:refs/heads/{branch}");
    let args = ["fetch", "--end-of-options", remote, &refspec];
    let target = fetch_target(remote);
    run_gated(repo, network, &args, Some(&target), network.deadline()).map(drop)
}

/// The full name of the ref in `refspec`, and the branch, of which nobody has looked at the name.
pub(super) fn source_and_branch(refspec: &str) -> Option<(String, &str)> {
    let (source, branch) = refspec.split_once(':')?;
    let is_plain = !source.starts_with(['-', '+'])
        && !branch.starts_with('+')
        && !branch.contains(':')
        && !refspec.contains(char::is_whitespace);
    let source = if source.starts_with("refs/") {
        source.into()
    } else {
        format!("refs/{source}")
    };
    (is_plain && is_ref_name(&source)).then_some((source, branch))
}

/// Deletes what is known here of the branch `branch` of `remote`, when the remote does not have it any more. Gives
/// whether it did.
pub fn prune_branch(
    repo: &mut Repo,
    network: &Network,
    remote: &str,
    branch: &str,
) -> Result<bool, OpsError> {
    require_remote(repo, remote)?;
    require_name(NameKind::Branch, branch)?;
    let name = format!("refs/heads/{branch}");
    let args = ["ls-remote", "--end-of-options", remote, &name];
    let listed = run_unasked(repo, network, &args, remote)?;
    // Git also lists others that end with this name.
    let line_end = format!("\t{name}");
    let mut lines = listed.split(|&byte| byte == b'\n');
    if lines.any(|line| line.ends_with(line_end.as_bytes())) {
        return Ok(false);
    }
    let tracking = format!("refs/remotes/{remote}/{branch}");
    let args = [
        "rev-parse",
        "--verify",
        "--quiet",
        "--end-of-options",
        &tracking,
    ];
    if run_allowing(&mut repo.gits, &args, &[0, 1])?.is_empty() {
        return Ok(false);
    }
    let args = ["update-ref", "-d", "--end-of-options", &tracking];
    write_command(&mut repo.gits, &args).run(repo.gits.cancel)?;
    Ok(true)
}

/// Runs a git that goes to `remote` for something that the user did not ask for in this moment.
fn run_unasked(
    repo: &mut Repo,
    network: &Network,
    args: &[&str],
    remote: &str,
) -> Result<Vec<u8>, OpsError> {
    let deadline = network.deadline();
    let target: Target = fetch_target(remote);
    time_left(deadline, repo.gits.cancel)?;
    let decision = network.decide(repo, &target)?;
    let asked = Asked::ByNobody;
    run_decided(
        repo,
        network,
        args,
        Some(&target),
        decision,
        asked,
        deadline,
    )
}

// MARK: - The files of a pull request

/// A pull request as its host has it.
#[derive(Clone, Copy)]
pub struct PullRequest<'a> {
    pub source_branch: &'a str,
    pub target_branch: &'a str,
    pub source_commit: &'a str,
    pub target_commit: &'a str,
}

/// What the pull request changes since it left its target, as git prints a diff. Fetches its branches from `remote`, but
/// neither a ref nor `FETCH_HEAD` changes.
pub fn pull_request_diff(
    repo: &mut Repo,
    network: &Network,
    remote: &str,
    request: &PullRequest,
) -> Result<Vec<u8>, OpsError> {
    let commits = [request.source_commit, request.target_commit];
    for commit in commits {
        require_full_id(commit)?;
    }
    require_remote(repo, remote)?;
    require_name(NameKind::Branch, request.source_branch)?;
    require_name(NameKind::Branch, request.target_branch)?;
    let [source, target] = [request.source_branch, request.target_branch];
    let [source, target] = [source, target].map(|branch| format!("refs/heads/{branch}"));
    let args = [
        "fetch",
        "--refmap=",
        "--no-tags",
        "--no-write-fetch-head",
        "--no-recurse-submodules",
        "--end-of-options",
        remote,
        &source,
        &target,
    ];
    run_unasked(repo, network, &args, remote)?;
    let gits = &mut repo.gits;
    for commit in commits {
        if !is_commit(gits, commit)? {
            return Err(OpsError::PullRequestChanged);
        }
    }
    let args = [
        "merge-base",
        "--end-of-options",
        request.target_commit,
        request.source_commit,
    ];
    let base = only_id(&run_allowing(gits, &args, &[0, 1])?)?;
    let base = base.ok_or(OpsError::NoCommonHistory)?;
    let args = between_commits(&base, &request.source_commit.into());
    Ok(command_with(gits.new, &args, &[0]).run(gits.cancel)?.stdout)
}
