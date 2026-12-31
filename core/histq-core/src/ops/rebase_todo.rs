//! The interactive rebase without an editor: the rows that the user arranges, and the run. Git gets its list, and each
//! new message, in a file, so no message ever goes through a command line or an editor.

use std::fs;
use std::io::{self, Write};
use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};

use super::autostash::{stash_top, stashes_now};
use super::frame::{AUTOSTASHES, journaled};
use super::guards::require_todo_inside;
use super::history::WITHOUT_EDITOR;
use super::journal::record::Plan;
use super::journal::step::UndoError;
use super::journal::{Kind, Mode};
use super::repo_state::{git_paths, operation};
use super::{
    MALFORMED, OpsError, Repo, command, only_id, require_full_id, run, run_allowing, write_command,
};
use crate::base::ids::is_object_id;
use crate::base::paths::PathRules;
use crate::git_env::cache::is_variable;
use crate::git_env::listings::{Gits, lines, records};
use crate::git_env::quoted_path;
use crate::git_env::signature::EntryKind;
use crate::process::{FailureClass, GitError};
use crate::repo_paths::kind;

const EDITOR: &str = "GIT_SEQUENCE_EDITOR";

/// Each with the text that it is about.
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case", tag = "reason", content = "value")]
pub enum TodoError {
    /// Not 4 to 64 hex digits.
    InvalidObjectId(String),
    NotACommit(String),
    /// Not on the line of the first parents of HEAD.
    NotAncestorOfHead(String),
    /// Git would flatten it.
    MergeCommit(String),
    /// There are others between the commits to squash.
    NonContiguousSelection,
    /// There is nothing to squash.
    SelectionTooSmall,
    /// No kept commit comes before this one, which would be folded into it.
    NothingToFoldInto(String),
    /// The new message of this commit has no text.
    EmptyMessage(String),
    /// The rows are not the commits that the rebase goes over by now. One without a row would be lost.
    CommitsChanged,
    /// No line for git can hold this path.
    UnsafePath(String),
    /// HEAD has nothing that the branch of this name lacks.
    NothingToReplay(String),
}

/// Which commits the rebase is about.
#[derive(Clone, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case", deny_unknown_fields)]
pub enum Source {
    /// This one and all after it.
    From(String),
    /// Those that `commit` lacks, which is what the branch `name` is on.
    Onto { commit: String, name: String },
    /// Those after the oldest of these, which become one.
    Squash(Vec<String>),
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Action {
    Pick,
    Reword,
    Edit,
    Squash,
    Fixup,
    Drop,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct Row {
    pub commit: String,
    pub subject: String,
    pub message: String,
    pub action: Action,
    /// Of the commit that this one ends up in. `None` for what git makes of it.
    pub new_message: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct Todo {
    /// What the commits go onto. `None` when the first one has no parent.
    pub base: Option<String>,
    /// For the undo history.
    pub title: String,
    /// The oldest first.
    pub rows: Vec<Row>,
}

// MARK: - Rows

/// The rows for `source`. Only reads, so it needs no turn in the lane.
pub fn todo(gits: &mut Gits, source: &Source) -> Result<Todo, OpsError> {
    match source {
        Source::From(commit) => from(gits, commit),
        Source::Onto { commit, name } => {
            let base = resolve(gits, commit)?;
            // Git leaves out those too whose change is there already: picked again they would stop it.
            let range = format!("{base}...HEAD");
            let rows = rows(gits, &["--cherry-pick", "--right-only"], &range)?;
            if rows.is_empty() {
                return Err(TodoError::NothingToReplay(name.clone()).into());
            }
            Ok(Todo {
                base: Some(base),
                title: format!("Interactive rebase onto {name}"),
                rows,
            })
        }
        Source::Squash(commits) => squash(gits, commits),
    }
}

fn from(gits: &mut Gits, commit: &str) -> Result<Todo, OpsError> {
    let id = resolve(gits, commit)?;
    let head = ["rev-parse", "-q", "--verify", "HEAD"];
    let before_head = ["merge-base", "--is-ancestor", &id, "HEAD"];
    for args in [&head[..], &before_head] {
        if command(gits, args, &[0, 1]).run(gits.cancel)?.exit_code != 0 {
            return Err(TodoError::NotAncestorOfHead(id.clone()).into());
        }
    }
    let line = run(gits, &["rev-list", "--parents", "-n", "1", &id])?;
    let line = str::from_utf8(&line).map_err(|_| MALFORMED)?;
    let mut parents = line.split_ascii_whitespace().skip(1).map(str::to_owned);
    let base = parents.next();
    if parents.next().is_some() {
        return Err(TodoError::MergeCommit(id).into());
    }
    let range = (base.as_ref()).map_or_else(|| "HEAD".into(), |base| format!("{base}..HEAD"));
    let rows = rows(gits, &[], &range)?;
    // It can be on another line than the first parents.
    if rows.first().is_none_or(|row| row.commit != id) {
        return Err(TodoError::NotAncestorOfHead(id).into());
    }
    Ok(Todo {
        base,
        title: "Interactive rebase".into(),
        rows,
    })
}

fn squash(gits: &mut Gits, commits: &[String]) -> Result<Todo, OpsError> {
    let mut selected = Vec::new();
    for commit in commits {
        let id = resolve(gits, commit)?;
        if !selected.contains(&id) {
            selected.push(id);
        }
    }
    let count = selected.len();
    if count < 2 {
        return Err(TodoError::SelectionTooSmall.into());
    }
    let line = run(gits, &["rev-list", "--first-parent", "HEAD"])?;
    let line = lines(&line)?;
    let places = selected.into_iter().map(|id| {
        let place = line.iter().position(|&other| other == id.as_bytes());
        place.ok_or(TodoError::NotAncestorOfHead(id))
    });
    let mut places = places.collect::<Result<Vec<_>, _>>()?;
    places.sort_unstable();
    let oldest = places[count - 1];
    if oldest - places[0] + 1 != count {
        return Err(TodoError::NonContiguousSelection.into());
    }
    let oldest = str::from_utf8(line[oldest]).map_err(|_| MALFORMED)?;
    let mut todo = from(gits, oldest)?;
    // On the line of the first parents each has its row, one after the other.
    let rows = todo.rows.get_mut(..count).ok_or(MALFORMED)?;
    let messages = rows.iter().map(|row| row.message.trim());
    let messages: Vec<_> = messages.filter(|message| !message.is_empty()).collect();
    rows[0].new_message = Some(messages.join("\n\n"));
    for row in &mut rows[1..] {
        row.action = Action::Squash;
    }
    todo.title = format!("Squash {count} commits");
    Ok(todo)
}

/// The id of the commit that `id`, which can be short, stands for.
fn resolve(gits: &mut Gits, id: &str) -> Result<String, OpsError> {
    if !is_object_id(id) {
        return Err(TodoError::InvalidObjectId(id.into()).into());
    }
    let commit = format!("{id}^{{commit}}");
    let args = ["rev-parse", "-q", "--verify", "--end-of-options", &commit];
    let found = only_id(&run_allowing(gits, &args, &[0, 1])?)?;
    found.ok_or_else(|| TodoError::NotACommit(id.into()).into())
}

fn rows(gits: &mut Gits, options: &[&str], range: &str) -> Result<Vec<Row>, OpsError> {
    let log = [
        "log",
        "-z",
        "--reverse",
        "--topo-order",
        "--no-show-signature",
        "--encoding=UTF-8",
        "--format=%H%x1f%P%x1f%B",
    ];
    let log = run(
        gits,
        &[&log, options, &["--end-of-options", range]].concat(),
    )?;
    let rows = records(&log)?.into_iter().map(|record| {
        let record = String::from_utf8_lossy(record);
        let mut fields = record.splitn(3, '\u{1f}');
        let (Some(commit), Some(parents), Some(message)) =
            (fields.next(), fields.next(), fields.next())
        else {
            return Err(MALFORMED);
        };
        if parents.contains(' ') {
            return Err(TodoError::MergeCommit(commit.into()).into());
        }
        let subject = message.split('\n').find(|line| !line.is_empty());
        Ok(Row {
            commit: commit.into(),
            subject: subject.unwrap_or_default().trim_end_matches('\r').into(),
            message: message.into(),
            action: Action::Pick,
            new_message: None,
        })
    });
    rows.collect()
}

// MARK: - The run

/// What is to be done with a commit.
#[derive(Clone, Debug, PartialEq, Eq, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Step {
    pub commit: String,
    pub action: Action,
    /// As in `Row`. For one that is folded into another it replaces what an earlier row gave for that.
    #[serde(deserialize_with = "crate::git_env::nullable")]
    pub new_message: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Eq, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Request {
    #[serde(deserialize_with = "crate::git_env::nullable")]
    pub base: Option<String>,
    pub title: String,
    /// An empty folder of the caller. It has to stay until no rebase is in progress: git reads the messages when it
    /// comes to them.
    pub folder: PathBuf,
    pub rows: Vec<Step>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Outcome {
    /// It went through, or it stopped at a row with `Edit`. There were no changes to hold.
    Done,
    /// It stopped, and git holds the user's changes until it ends.
    AutostashPending,
}

/// Rebases the current branch as the rows say. The caller has the turn in the lane.
///
/// Git stashes the changes for it, and puts them back at the end. Fails with `AutostashKept` when it could not.
pub fn rebase(repo: &mut Repo, request: &Request) -> Result<Outcome, OpsError> {
    let plan = Plan::new(Kind::Rebase, &request.title, Mode::Carry);
    let base = request.base.as_deref();
    let list = request.folder.join("git-rebase-todo");
    let editor = format!("cp {}", shell_word(&list)?);
    let guard = |repo: &mut Repo| {
        require_range(repo, base, &request.rows)?;
        let git = (repo.gits.new)().program;
        let (messages, text) = files(&request.rows, &request.folder, &git)?;
        require_todo_inside(repo, base)?;
        write(&request.folder, &messages, &list, &text)
    };
    let mut args = [repo.rules.merge_config(), &WITHOUT_EDITOR].concat();
    args.extend(["rebase", "-i", "--autostash"]);
    match base {
        Some(base) => args.extend(["--end-of-options", base]),
        None => args.push("--root"),
    }
    let mut top = None;
    let result = journaled(repo, &plan, None, guard, |repo, _| {
        let top = top.insert(stash_top(&mut repo.gits)?);
        run_todo(repo, &args, &editor, top.as_deref())
    });
    let done = |()| Outcome::Done;
    // Without it the rebase never began.
    let Some(top) = top else {
        return result.map(done);
    };
    let may_be_held = match &result {
        Ok(()) => true,
        Err(OpsError::AutostashKept(_)) => return result.map(done),
        Err(OpsError::Git(error)) => match error {
            GitError::Cancelled | GitError::Timeout => true,
            GitError::Failed { class, .. } => *class == FailureClass::Conflict,
            _ => false,
        },
        Err(_) => false,
    };
    let now = stashes_now(repo, stash_top)?;
    if now.is_some() && now != top {
        return Err(OpsError::AutostashKept(now));
    }
    let folder = repo.folder;
    if may_be_held && repo.without_cancel(|gits| holds_changes(gits, folder)) {
        return Ok(Outcome::AutostashPending);
    }
    result.map(done)
}

fn holds_changes(gits: &mut Gits, folder: &str) -> bool {
    let files = git_paths(gits, folder, &AUTOSTASHES);
    files.is_ok_and(|files| files.iter().any(|file| Path::new(file).exists()))
}

/// `top` is the newest stash before it.
fn run_todo(
    repo: &mut Repo,
    args: &[&str],
    editor: &str,
    top: Option<&str>,
) -> Result<(), OpsError> {
    let tree = head_tree(&mut repo.gits);
    let index = run(&mut repo.gits, &["write-tree"]);
    let index = index.ok().and_then(|id| only_id(&id).ok()?);
    let mut git = write_command(&mut repo.gits, args);
    git.env.retain(|(name, _)| !is_variable(name, EDITOR));
    git.env.push((EDITOR.into(), editor.into()));
    let ended = git.run(repo.gits.cancel);
    let folder = repo.folder;
    repo.without_cancel(|gits| {
        if ended.is_err() {
            return save_held(gits, folder);
        }
        // Git puts the changes back without what was staged. On the same files as before the index can be as it was.
        if let Some(index) = index.filter(|index| Some(index) != tree.as_ref())
            && !holds_changes(gits, folder)
            && stash_top(gits).is_ok_and(|now| now.as_deref() == top)
            && head_tree(gits) == tree
        {
            // Without `--reset` it forgets which files a sparse checkout leaves out, and `-m` refuses changed files.
            let args = ["read-tree", "--reset", "--end-of-options", &index];
            let _ = write_command(gits, &args).run(gits.cancel);
        }
    });
    ended?;
    Ok(())
}

/// A rebase that was stopped while it stashed the changes can neither go on nor be taken back. Its end puts them into
/// `refs/stash`.
fn save_held(gits: &mut Gits, folder: &str) {
    let files = ["rebase-merge/autostash", "rebase-merge/head-name"];
    let Ok(files) = git_paths(gits, folder, &files) else {
        return;
    };
    let is_there = |file: &String| Path::new(file).exists();
    if is_there(&files[0]) && !is_there(&files[1]) {
        let _ = write_command(gits, &["rebase", "--quit"]).run(gits.cancel);
    }
}

fn head_tree(gits: &mut Gits) -> Option<String> {
    let tree = run(gits, &["rev-parse", "--verify", "HEAD^{tree}"]).ok()?;
    only_id(&tree).ok()?
}

/// Refuses when the commits of `rows` are not those that the rebase goes over. Git would drop one that has no row,
/// without a word.
fn require_range(repo: &mut Repo, base: Option<&str>, rows: &[Step]) -> Result<(), OpsError> {
    if operation(&mut repo.gits, repo.folder)?.is_some() {
        return Err(UndoError::OperationInProgress.into());
    }
    let range = if let Some(base) = base {
        require_full_id(base)?;
        format!("{base}...HEAD")
    } else {
        "HEAD".into()
    };
    // As the rows were read.
    let sides: &[&str] = match base {
        Some(_) => &["--cherry-pick", "--right-only"],
        None => &[],
    };
    let args = [&["rev-list"], sides, &["--end-of-options", &range]].concat();
    let found = run(&mut repo.gits, &args)?;
    let mut found = lines(&found)?;
    let mut given: Vec<_> = rows.iter().map(|row| row.commit.as_bytes()).collect();
    found.sort_unstable();
    given.sort_unstable();
    if found != given {
        return Err(TodoError::CommitsChanged.into());
    }
    Ok(())
}

// MARK: - Files

/// Each file with the message that goes into it.
type Messages<'a> = Vec<(PathBuf, &'a str)>;

/// The files in `folder` with their messages, and the list for git, in which `git` changes the message of a commit once
/// all is folded into it.
fn files<'a>(
    rows: &'a [Step],
    folder: &Path,
    git: &Path,
) -> Result<(Messages<'a>, String), TodoError> {
    let git = shell_word(git)?;
    let mut messages = Vec::new();
    let mut list = String::new();
    let mut end_group = |list: &mut String, message: Option<(&'a str, &str)>| {
        let Some((text, commit)) = message else {
            return Ok(());
        };
        if text.trim().is_empty() {
            return Err(TodoError::EmptyMessage(commit.into()));
        }
        let file = folder.join(format!("message-{}.txt", messages.len() + 1));
        let word = shell_word(&file)?;
        messages.push((file, text));
        // Git keeps a commit that was empty before, and would go on without its message when it cannot amend it.
        *list += &format!(
            "exec {git} -c i18n.commitEncoding=UTF-8 commit --amend --only --allow-empty -F {word}\n"
        );
        Ok(())
    };
    let mut has_kept = false;
    let mut message = None;
    for row in rows {
        let commit = &row.commit;
        let new_message = row.new_message.as_deref().map(|text| (text, &**commit));
        let verb = match row.action {
            Action::Drop => "drop",
            Action::Squash | Action::Fixup if !has_kept => {
                return Err(TodoError::NothingToFoldInto(commit.clone()));
            }
            Action::Squash | Action::Fixup => {
                message = new_message.or(message);
                if row.action == Action::Squash {
                    "squash"
                } else {
                    "fixup"
                }
            }
            Action::Pick | Action::Reword | Action::Edit => {
                end_group(&mut list, message)?;
                message = new_message;
                has_kept = true;
                if row.action == Action::Edit {
                    "edit"
                } else {
                    "pick"
                }
            }
        };
        list += &format!("{verb} {commit}\n");
    }
    end_group(&mut list, message)?;
    Ok((messages, list))
}

/// `path` as one word for the shell that git starts. A line break would end the line of the list.
fn shell_word(path: &Path) -> Result<String, TodoError> {
    match path.to_str() {
        Some(text) if !text.contains(['\n', '\r', '\0']) => Ok(quoted_path(text, PathRules::HOST)),
        _ => Err(TodoError::UnsafePath(path.to_string_lossy().into())),
    }
}

fn write(
    folder: &Path,
    messages: &[(PathBuf, &str)],
    list: &Path,
    text: &str,
) -> Result<(), OpsError> {
    let failed = |path: &Path, error: &io::Error| OpsError::Disk {
        path: path.to_string_lossy().into(),
        error: error.to_string(),
    };
    // Whoever made a link of it could have others write there.
    let is_folder = |folder| kind(folder) == EntryKind::Folder;
    if !folder.to_str().is_some_and(is_folder) {
        return Err(failed(folder, &io::ErrorKind::NotADirectory.into()));
    }
    let messages = messages.iter().map(|(path, message)| (&**path, *message));
    for (path, text) in messages.chain([(list, text)]) {
        let file = fs::File::options().write(true).create_new(true).open(path);
        let written = file.and_then(|mut file| file.write_all(text.as_bytes()));
        written.map_err(|error| failed(path, &error))?;
    }
    Ok(())
}
