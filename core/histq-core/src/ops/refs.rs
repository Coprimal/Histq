//! Branches and tags, and what checks them out.

use serde::Deserialize;

use super::frame::{Autostash, journaled_git};
use super::guards::{require_checkout_inside, require_paths, require_replaces_inside};
use super::journal::record::Plan;
use super::journal::{Kind, Mode};
use super::{
    NameKind, OpsError, Repo, end_of_options, require_name, short_revision, write_to_paths,
};

// MARK: - Checkouts

/// What HEAD goes to.
#[derive(Clone, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case", deny_unknown_fields)]
pub enum Target {
    Branch(String),
    /// The new local branch `name`, which follows the remote `branch`.
    Tracking {
        branch: String,
        name: String,
    },
    /// Any revision. HEAD is on no branch then.
    Commit(String),
}

/// What becomes of the changed files in a checkout.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Changes {
    /// The caller says that there are none.
    None,
    /// They go along, and git refuses when they do not fit.
    Carry,
    /// They are stashed, with the untracked ones, and put back after it.
    Stash,
}

/// The caller has the turn in the lane, here and in all that follow.
pub fn checkout(repo: &mut Repo, target: &Target, changes: Changes) -> Result<(), OpsError> {
    let full_name;
    let (shown, revision, refs, args) = match target {
        Target::Branch(name) => {
            require_name(NameKind::Branch, name)?;
            full_name = format!("refs/heads/{name}");
            let args = [&["checkout"], end_of_options(name), &[name, "--"]].concat();
            (&**name, &full_name, vec![], args)
        }
        Target::Tracking { branch, name } => {
            require_name(NameKind::Branch, name)?;
            full_name = format!("refs/heads/{name}");
            let create = ["checkout", "--track", "-b", name];
            let args = [&create, end_of_options(branch), &[branch, "--"]].concat();
            (&**name, branch, vec![&*full_name], args)
        }
        Target::Commit(revision) => {
            let detach = ["checkout", "--detach"];
            let args = [&detach, end_of_options(revision), &[revision, "--"]].concat();
            (short_revision(revision), revision, vec![], args)
        }
    };
    let title = format!("Checkout {shown}");
    let plan = Plan {
        refs: &refs,
        ..Plan::new(Kind::Checkout, &title, Mode::Carry)
    };
    let autostash = (changes == Changes::Stash).then_some(Autostash::WithUntracked);
    let guard = |repo: &mut Repo| require_checkout_inside(repo, revision, changes);
    journaled_git(repo, &plan, autostash, guard, &args, None)
}

/// Writes `paths` as `revision` has them, into the index too, over what has changed. Not recorded.
pub fn checkout_files(repo: &mut Repo, paths: &[String], revision: &str) -> Result<(), OpsError> {
    require_paths(repo, paths)?;
    // The branch before this one. Only `checkout` reads it like that, so the guard would list something else.
    if revision == "-" || revision.starts_with("@{-") {
        return Err(OpsError::Unsupported(revision.into()));
    }
    require_replaces_inside(repo, revision, paths)?;
    let args = ["--literal-pathspecs", "checkout"];
    let rest = [end_of_options(revision), &[revision]].concat();
    write_to_paths(&mut repo.gits, &args, &rest, paths).run(repo.gits.cancel)?;
    Ok(())
}

// MARK: - Branches

pub fn create_branch(
    repo: &mut Repo,
    name: &str,
    from: &str,
    checks_out: bool,
) -> Result<(), OpsError> {
    require_name(NameKind::Branch, name)?;
    let title = format!("Create branch {name}");
    let refs = [&*format!("refs/heads/{name}")];
    if !checks_out {
        let args = ["branch", "--end-of-options", name, from];
        return change_refs(repo, Kind::CreateBranch, &title, &refs, &args, None);
    }
    let plan = Plan {
        refs: &refs,
        ..Plan::new(Kind::CreateBranch, &title, Mode::Carry)
    };
    let guard = |repo: &mut Repo| require_checkout_inside(repo, from, Changes::Carry);
    let create = ["checkout", "-b", name];
    let args = [&create, end_of_options(from), &[from, "--"]].concat();
    journaled_git(repo, &plan, None, guard, &args, None)
}

pub fn rename_branch(repo: &mut Repo, name: &str, new_name: &str) -> Result<(), OpsError> {
    require_name(NameKind::Branch, name)?;
    require_name(NameKind::Branch, new_name)?;
    let title = format!("Rename branch {name} to {new_name}");
    let refs = [name, new_name].map(|name| format!("refs/heads/{name}"));
    let refs = refs.each_ref().map(|name| &**name);
    let args = ["branch", "-m", "--end-of-options", name, new_name];
    change_refs(repo, Kind::RenameBranch, &title, &refs, &args, None)
}

/// Without `force` git refuses a branch that is not merged.
pub fn delete_branch(repo: &mut Repo, name: &str, force: bool) -> Result<(), OpsError> {
    require_name(NameKind::Branch, name)?;
    let title = format!("Delete branch {name}");
    let refs = [&*format!("refs/heads/{name}")];
    let flag = if force { "-D" } else { "-d" };
    let args = ["branch", flag, "--end-of-options", name];
    change_refs(repo, Kind::DeleteBranch, &title, &refs, &args, None)
}

// MARK: - Tags

/// An annotated tag with a `message`, else a plain one.
pub fn create_tag(
    repo: &mut Repo,
    name: &str,
    at: &str,
    message: Option<&[u8]>,
) -> Result<(), OpsError> {
    require_name(NameKind::Tag, name)?;
    let title = format!("Create tag {name}");
    let refs = [&*format!("refs/tags/{name}")];
    // With `tag.gpgSign` git asks for a message in an editor, and would wait for it here.
    let mut args = vec!["-c", "core.editor=true", "tag"];
    if message.is_some() {
        args.extend(["-a", "--file=-"]);
    }
    args.extend(["--end-of-options", name, at]);
    change_refs(repo, Kind::CreateTag, &title, &refs, &args, message)
}

pub fn delete_tag(repo: &mut Repo, name: &str) -> Result<(), OpsError> {
    require_name(NameKind::Tag, name)?;
    let title = format!("Delete tag {name}");
    let refs = [&*format!("refs/tags/{name}")];
    let args = ["tag", "-d", "--end-of-options", name];
    change_refs(repo, Kind::DeleteTag, &title, &refs, &args, None)
}

fn change_refs(
    repo: &mut Repo,
    kind: Kind,
    title: &str,
    refs: &[&str],
    args: &[&str],
    stdin: Option<&[u8]>,
) -> Result<(), OpsError> {
    let plan = Plan {
        refs,
        ..Plan::new(kind, title, Mode::Index)
    };
    journaled_git(repo, &plan, None, |_| Ok(()), args, stdin)
}
