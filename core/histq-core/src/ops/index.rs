//! What changes the index and the last commit.

use serde::Deserialize;

use super::frame::{journaled, journaled_git};
use super::guards::{require_autostash_inside, require_paths};
use super::journal::record::Plan;
use super::journal::{Kind, Mode};
use super::{
    MALFORMED, NameKind, OpsError, Repo, only_id, require_name, run, run_allowing, store_as_utf8,
    subject, write_command, write_to_paths,
};
use crate::git_env::cache::is_variable;
use crate::git_env::listings::Gits;

/// Whether a commit is signed.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Signing {
    /// As the config says.
    Default,
    Sign,
    NoSign,
}

impl Signing {
    fn flags(self) -> &'static [&'static str] {
        match self {
            Self::Default => &[],
            Self::Sign => &["--gpg-sign"],
            Self::NoSign => &["--no-gpg-sign"],
        }
    }
}

// MARK: - Stage

/// Stages the files at `paths`, or all, also those that are gone. The caller has the turn in the lane, here and in all
/// that follow.
pub fn stage(repo: &mut Repo, paths: Option<&[String]>) -> Result<(), OpsError> {
    let titles = ["Stage changes", "Stage all changes"];
    change_index(repo, Kind::Stage, titles, &["add", "-A"], paths)
}

/// Puts the files at `paths`, or all, back to HEAD in the index. Works on a branch without a commit too.
pub fn unstage(repo: &mut Repo, paths: Option<&[String]>) -> Result<(), OpsError> {
    let titles = ["Unstage changes", "Unstage all changes"];
    change_index(repo, Kind::Unstage, titles, &["reset", "-q"], paths)
}

fn change_index(
    repo: &mut Repo,
    kind: Kind,
    [some, all]: [&str; 2],
    args: &[&str],
    paths: Option<&[String]>,
) -> Result<(), OpsError> {
    let Some(paths) = paths else {
        let plan = Plan::new(kind, all, Mode::Index);
        return journaled_git(repo, &plan, None, |_| Ok(()), args, None);
    };
    let plan = Plan::new(kind, some, Mode::Index);
    let guard = |repo: &mut Repo| require_paths(repo, paths);
    journaled(repo, &plan, None, guard, |repo, _| {
        let args = [&["--literal-pathspecs"], args].concat();
        write_to_paths(&mut repo.gits, &args, &[], paths).run(repo.gits.cancel)?;
        Ok(())
    })
}

// MARK: - Commits

/// Commits what is staged.
pub fn commit(repo: &mut Repo, message: &[u8], signing: Signing) -> Result<(), OpsError> {
    let subject = subject(&String::from_utf8_lossy(message));
    let title = format!("Commit \"{subject}\"");
    let plan = Plan {
        completes: true,
        ..Plan::new(Kind::Commit, &title, Mode::Index)
    };
    let config = repo.rules.merge_config();
    let args = [config, &["commit", "--file=-"], signing.flags()].concat();
    write_commit(repo, &plan, &args, Some(message))
}

/// Adds what is staged to the last commit. Without a `message` it keeps its own.
pub fn amend(repo: &mut Repo, message: Option<&[u8]>, signing: Signing) -> Result<(), OpsError> {
    let plan = Plan::new(Kind::Amend, "Amend last commit", Mode::Index);
    let config = repo.rules.merge_config();
    let source = message.map_or("--no-edit", |_| "--file=-");
    let commit = ["commit", "--amend"];
    let args = [config, &commit, signing.flags(), &[source]].concat();
    write_commit(repo, &plan, &args, message)
}

fn write_commit(
    repo: &mut Repo,
    plan: &Plan,
    args: &[&str],
    message: Option<&[u8]>,
) -> Result<(), OpsError> {
    journaled(repo, plan, None, require_autostash_inside, |repo, _| {
        let mut git = write_command(&mut repo.gits, args);
        git.stdin = message.map(Into::into);
        // Also for the message that an amend keeps, which git stores again.
        store_as_utf8(&mut git);
        git.run(repo.gits.cancel)?;
        Ok(())
    })
}

/// Gives the last commit, which must still be `commit`, another `message`. Its files, parents and author stay, and so
/// does what is staged, which `commit --amend` would add. No hook runs.
pub fn edit_message(
    repo: &mut Repo,
    commit: &str,
    message: &[u8],
    signing: Signing,
) -> Result<(), OpsError> {
    require_name(NameKind::ObjectId, commit)?;
    let text = String::from_utf8_lossy(message);
    if text.trim().is_empty() {
        return Err(OpsError::Unsupported("an empty commit message".into()));
    }
    let subject = subject(&text);
    let title = format!("Edit message of \"{subject}\"");
    let mut message = message.to_vec();
    if !message.ends_with(b"\n") {
        message.push(b'\n');
    }
    let plan = Plan::new(Kind::Amend, &title, Mode::Index);
    let nothing = |_: &mut Repo| Ok(());
    journaled(repo, &plan, None, nothing, |repo, _| {
        let gits = &mut repo.gits;
        let new = commit_like(gits, commit, message, signing)?;
        let log = format!("commit (amend): {subject}");
        // Fails when HEAD is on another commit by now.
        let args = ["update-ref", "-m", &log, "HEAD", &new, commit];
        write_command(gits, &args).run(gits.cancel)?;
        Ok(())
    })
}

/// Makes a commit that has all but the message of `commit`, and gives its hash.
fn commit_like(
    gits: &mut Gits,
    commit: &str,
    message: Vec<u8>,
    signing: Signing,
) -> Result<String, OpsError> {
    let info = [
        "log",
        "-1",
        "--no-show-signature",
        // Else the name of the author comes in the encoding that the config wants.
        "--encoding=UTF-8",
        "--format=%P%x00%an%x00%ae%x00%ad",
        "--date=raw",
        "--end-of-options",
        commit,
        "--",
    ];
    let info = String::from_utf8_lossy(&run(gits, &info)?).into_owned();
    let fields: Vec<_> = info.trim_end_matches('\n').split('\0').collect();
    let [parents, name, email, date] = fields[..] else {
        return Err(MALFORMED);
    };
    let signing = match signing {
        // `commit-tree` does not look at the config.
        Signing::Default if signs_commits(gits)? => Signing::Sign,
        signing => signing,
    };
    let mut args = vec!["commit-tree"];
    args.extend(signing.flags());
    args.extend(parents.split_whitespace().flat_map(|hash| ["-p", hash]));
    let tree = format!("{commit}^{{tree}}");
    args.extend(["-F", "-", &tree]);
    let mut git = write_command(gits, &args);
    git.stdin = Some(message);
    store_as_utf8(&mut git);
    for (variable, value) in [
        ("GIT_AUTHOR_NAME", name),
        ("GIT_AUTHOR_EMAIL", email),
        ("GIT_AUTHOR_DATE", &format!("@{date}")),
    ] {
        git.env.retain(|(name, _)| !is_variable(name, variable));
        git.env.push((variable.into(), value.into()));
    }
    only_id(&git.run(gits.cancel)?.stdout)?.ok_or(MALFORMED)
}

fn signs_commits(gits: &mut Gits) -> Result<bool, OpsError> {
    let args = ["config", "--type=bool", "--get", "commit.gpgSign"];
    Ok(run_allowing(gits, &args, &[0, 1])?.trim_ascii() == b"true")
}
