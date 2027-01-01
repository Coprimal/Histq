//! Undo and redo of every kind of operation, with a real git: all that the operation changed comes back, and goes
//! again. Then what undo and redo refuse, and that a refusal changes nothing.

mod repository;
#[cfg(unix)]
mod script;

use std::fs;

use histq_core::base::paths::PathRules;
use histq_core::ops::discard;
use histq_core::ops::files;
use histq_core::ops::frame::{Autostash, journaled};
use histq_core::ops::history::{
    self, ResetMode, Step, cherry_pick, merge, rebase, reset, revert, sequencer,
};
use histq_core::ops::index::{Signing, amend, commit, stage, unstage};
use histq_core::ops::journal::record::Plan;
use histq_core::ops::journal::step::{Direction, UndoError, load, step};
use histq_core::ops::journal::{Entry, Kind, Mode};
use histq_core::ops::patch::apply_mails;
use histq_core::ops::refs::{
    Changes, Target, checkout, create_branch, create_tag, delete_branch, delete_tag, rename_branch,
};
use histq_core::ops::repo_state::Operation as Stopped;
use histq_core::ops::stash::{Applied, apply, drop_stash, push};
use histq_core::ops::submodules::auto_update;
use histq_core::ops::{OpsError, Repo, Rules};
#[cfg(unix)]
use histq_core::process::{CancelToken, GitCommand, GitError};
use histq_core::read::log::is_ref_name;
use histq_core::read::submodules::Links;
use serde_json::{Value, json};

use repository::{
    Everything, Fixture, RULES, continuing, git_is_before, network, plan, run_all, whole_worktree,
};

fn go(fixture: &Fixture, direction: Direction) -> Result<Entry, OpsError> {
    fixture.with(|repo| step(repo, direction))
}

/// Runs `body` as the operation of `plan`.
fn operation(fixture: &Fixture, plan: &Plan, body: &[&[&str]]) -> Result<(), OpsError> {
    fixture.with(|repo| journaled(repo, plan, None, |_| Ok(()), |repo, _| run_all(repo, body)))
}

/// `side` branches off below the last commit of `main` and adds a file. There is a branch with an upstream, an
/// annotated tag and an older stash.
fn with_history(name: &str) -> Fixture {
    let fixture = Fixture::new(name);
    fixture.write("edited", "1\n");
    fixture.write("staged", "1\n");
    fixture.commit("file", "1\n", "Add");
    fixture.run(&["checkout", "-q", "-b", "side"]);
    fixture.commit("side", "1\n", "Side");
    fixture.run(&["checkout", "-q", "main"]);
    fixture.commit("main", "1\n", "Main");
    fixture.run(&["branch", "gone", "side"]);
    fixture.run(&["config", "branch.gone.remote", "origin"]);
    fixture.run(&["config", "branch.gone.merge", "refs/heads/there"]);
    fixture.run(&["tag", "-a", "v1", "-m", "One"]);
    fixture.write("edited", "older\n");
    fixture.run(&["stash", "push", "-q", "-m", "older"]);
    fixture
}

/// Changes that are staged and changes that are not.
fn change_files(fixture: &Fixture) {
    fixture.write("staged", "2\n");
    fixture.write("new", "x\n");
    fixture.run(&["add", "-A"]);
    fixture.write("edited", "2\n");
}

// MARK: - The exit test

/// Everything before the operation, after it, and after each of three steps: undo, redo, undo.
struct Steps {
    kind: Kind,
    before: Everything,
    after: Everything,
    undone: Everything,
    redone: Everything,
    undone_again: Everything,
}

/// Runs `operation`, which must be recorded as the last one, and steps.
fn steps(fixture: &Fixture, operation: impl FnOnce()) -> Steps {
    let before = fixture.everything();
    operation();
    let after = fixture.everything();
    let undone = go(fixture, Direction::Undo).unwrap();
    let states = [Some(Direction::Redo), Some(Direction::Undo), None].map(|next| {
        let now = fixture.everything();
        if let Some(next) = next {
            assert_eq!(go(fixture, next).unwrap().id, undone.id);
        }
        now
    });
    let [undone_state, redone, undone_again] = states;
    Steps {
        kind: undone.kind,
        before,
        after,
        undone: undone_state,
        redone,
        undone_again,
    }
}

#[test]
fn undo_and_redo_bring_everything_back() {
    let mut kinds = Vec::new();
    let mut check = |kind: Kind, steps: Steps| {
        assert_eq!(steps.kind, kind);
        assert_ne!(steps.before, steps.after, "{kind:?} did nothing");
        assert_eq!(steps.undone, steps.before, "undo of {kind:?}");
        assert_eq!(steps.redone, steps.after, "redo of {kind:?}");
        assert_eq!(steps.undone_again, steps.before, "second undo of {kind:?}");
        kinds.push(kind);
    };

    let fixture = with_history("exit-discard");
    change_files(&fixture);
    write_untracked(&fixture);
    fixture.run(&["rm", "-q", "--cached", "file"]);
    fixture.write("file", "forgotten\n");
    let steps_of_discard = steps(&fixture, || discard_all(&fixture, true));
    check(Kind::Discard, steps_of_discard);

    // The operations themselves. Git begins those without changed files only in a clean index.
    type Operation<'a> = &'a dyn Fn(&mut Repo) -> Result<(), OpsError>;
    let to_side = Target::Branch("side".into());
    let to_tag = Target::Commit("v1".into());
    let mail = with_history("exit-mail").run(&["format-patch", "--stdout", "-1", "side"]);
    let clean: [(Kind, Operation); 5] = [
        (Kind::Am, &|repo| apply_mails(repo, mail.as_bytes(), 1)),
        (Kind::Merge, &|repo| merge(repo, "side", None, None)),
        (Kind::Rebase, &|repo| rebase(repo, "side", false)),
        (Kind::CherryPick, &|repo| {
            cherry_pick(repo, &["side".into()], None)
        }),
        (Kind::Revert, &|repo| revert(repo, "HEAD", None)),
    ];
    let changed: [(Kind, Operation); 14] = [
        (Kind::Reset, &|repo| {
            reset(repo, "HEAD~1", ResetMode::Soft, None)
        }),
        (Kind::Reset, &|repo| {
            reset(repo, "HEAD~1", ResetMode::Mixed, None)
        }),
        (Kind::Reset, &|repo| {
            reset(repo, "HEAD~1", ResetMode::Hard, None)
        }),
        (Kind::Commit, &|repo| commit(repo, b"x", Signing::Default)),
        (Kind::Amend, &|repo| {
            amend(repo, Some(b"x"), Signing::Default)
        }),
        (Kind::Checkout, &|repo| {
            checkout(repo, &to_side, Changes::Carry)
        }),
        (Kind::Checkout, &|repo| {
            checkout(repo, &to_tag, Changes::Carry)
        }),
        (Kind::CreateBranch, &|repo| {
            create_branch(repo, "topic", "side", true)
        }),
        (Kind::DeleteBranch, &|repo| {
            delete_branch(repo, "gone", true)
        }),
        (Kind::RenameBranch, &|repo| {
            rename_branch(repo, "gone", "renamed")
        }),
        (Kind::CreateTag, &|repo| {
            create_tag(repo, "v2", "HEAD", Some(b"Two"))
        }),
        (Kind::DeleteTag, &|repo| delete_tag(repo, "v1")),
        (Kind::Stage, &|repo| stage(repo, None)),
        (Kind::Unstage, &|repo| unstage(repo, None)),
    ];
    let clean = clean.map(|row| (row, false));
    let changed = changed.map(|row| (row, true));
    for ((kind, operation), has_changes) in clean.into_iter().chain(changed) {
        let fixture = with_history("exit");
        if has_changes {
            change_files(&fixture);
        }
        let steps = steps(&fixture, || {
            assert_eq!(fixture.with(operation), Ok(()), "{kind:?}");
        });
        check(kind, steps);
    }

    // With their own recording.
    let fixture = with_history("exit-stash");
    change_files(&fixture);
    write_untracked(&fixture);
    let save: Operation = &|repo| push(repo, Some("wip \"1\""), None);
    let steps_of =
        |operation: Operation| steps(&fixture, || assert_eq!(fixture.with(operation), Ok(())));
    check(Kind::StashSave, steps_of(save));
    go(&fixture, Direction::Redo).unwrap();
    let hash = fixture.run(&["rev-parse", "refs/stash"]);
    let done = Applied {
        applied: true,
        undoable: true,
    };
    let applies = |repo: &mut Repo, is_pop| {
        assert_eq!(apply(repo, &hash, is_pop), Ok(done));
        Ok(())
    };
    check(Kind::StashApply, steps_of(&|repo| applies(repo, false)));
    check(Kind::StashPop, steps_of(&|repo| applies(repo, true)));
    check(Kind::StashDrop, steps_of(&|repo| drop_stash(repo, &hash)));

    let fixture = Fixture::with_conflict("exit-resolve");
    assert!(fixture.try_run(&["merge", "-q", "other"]).is_none());
    let mut steps = steps(&fixture, || resolve(&fixture, "both\n"));
    // Git writes the conflict again, with other names for the two sides.
    let conflict = steps.undone.files["file"].clone();
    let text = str::from_utf8(&conflict.1).unwrap();
    let parts: Vec<_> = (text.lines().filter(|line| !line.starts_with(['<', '>']))).collect();
    assert_eq!(parts, ["main", "=======", "other"]);
    steps.before.files.insert("file".into(), conflict.clone());
    check(Kind::Resolve, steps);
    let delete = || {
        let result = fixture.with(|repo| files::resolve(repo, "file", None));
        assert_eq!(result, Ok(()));
    };
    if git_is_before(43) {
        // It cannot bring back a conflict that ended without the file.
        delete();
        let gone = OpsError::UndoFailed(UndoError::ConflictGone);
        assert_eq!(go(&fixture, Direction::Undo).unwrap_err(), gone);
    } else {
        let mut steps = self::steps(&fixture, delete);
        steps.before.files.insert("file".into(), conflict);
        check(Kind::Resolve, steps);
    }

    kinds.sort_by_key(|kind| format!("{kind:?}"));
    kinds.dedup();
    assert_eq!(kinds.len(), 22, "{kinds:?}");
}

/// Of every sort: what makes one hard to bring back is in none of git's own objects.
fn write_untracked(fixture: &Fixture) {
    fs::create_dir(fixture.repo.join("folder")).unwrap();
    fixture.write("folder/file", "a\r\nb");
    #[cfg(unix)]
    {
        use std::os::unix::fs::{PermissionsExt, symlink};

        fixture.write("run", "\0\u{E9}");
        let mode = PermissionsExt::from_mode(0o755);
        fs::set_permissions(fixture.repo.join("run"), mode).unwrap();
        // As long as a name can be.
        fixture.write(&"x".repeat(255), "");
        symlink("../../nowhere", fixture.repo.join("link")).unwrap();
        symlink("/usr", fixture.repo.join("folder/absolute")).unwrap();
    }
}

fn resolve(fixture: &Fixture, text: &str) {
    let result = fixture.with(|repo| files::resolve(repo, "file", Some(text.as_bytes())));
    assert_eq!(result, Ok(()));
}

/// The changes come back between the operation and its undo.
#[test]
fn an_operation_with_an_autostash_is_undone_and_redone() {
    let fixture = with_history("exit-autostash");
    fixture.write("edited", "2\n");
    fixture.write("untracked", "x");
    let checkout = plan(Kind::Checkout, "Checkout side", Mode::Carry);
    let steps = steps(&fixture, || {
        let result = fixture.with(|repo| {
            let stash = Some(Autostash::WithUntracked);
            let body: &[&[&str]] = &[&["checkout", "-q", "side"]];
            journaled(
                repo,
                &checkout,
                stash,
                |_| Ok(()),
                |repo, _| run_all(repo, body),
            )
        });
        assert_eq!(result, Ok(()));
    });
    assert_eq!(
        (&steps.undone, &steps.redone),
        (&steps.before, &steps.after)
    );
    assert_eq!(steps.undone_again, steps.before);
}

/// A tab can be open on a folder of the worktree, but the paths of an entry start at the top.
#[test]
fn steps_from_a_folder_of_the_worktree() {
    let mut fixture = with_history("exit-folder");
    let top = fixture.repo.clone();
    let folder = top.join("folder");
    fs::create_dir(&folder).unwrap();
    fixture.commit("folder/tracked", "1\n", "Folder");
    fixture.run(&["checkout", "-q", "-b", "ahead"]);
    fixture.commit("folder/ahead", "1\n", "Ahead");
    fixture.commit("file", "ahead\n", "Ahead");
    fixture.run(&["checkout", "-q", "main"]);
    fixture.write("folder/tracked", "2\n");
    fixture.write("folder/untracked", "x");
    fixture.write("edited", "2\n");
    let before = fixture.everything();
    let operations: [&dyn Fn(&Fixture); 3] = [
        &|fixture| {
            let result = fixture.with(|repo| discard::discard_all(repo, true, true));
            assert_eq!(result, Ok(()));
        },
        &|fixture| fixture.save_stash(),
        &|fixture| {
            let checkout = plan(Kind::Checkout, "Checkout", Mode::Carry);
            let body: &[&[&str]] = &[&["checkout", "-q", "ahead"]];
            assert_eq!(operation(fixture, &checkout, body), Ok(()));
        },
    ];
    for operation in operations {
        fixture.repo.clone_from(&folder);
        operation(&fixture);
        fixture.repo.clone_from(&top);
        let after = fixture.everything();
        assert_ne!(before, after);
        for (direction, expected) in [
            (Direction::Undo, &before),
            (Direction::Redo, &after),
            (Direction::Undo, &before),
        ] {
            fixture.repo.clone_from(&folder);
            go(&fixture, direction).unwrap();
            fixture.repo.clone_from(&top);
            assert_eq!(fixture.everything(), *expected);
        }
    }
}

/// Writes `path` and makes the folders on the way. What stands there goes.
fn put(fixture: &Fixture, path: &str) {
    if let Some((folder, _)) = path.rsplit_once('/') {
        fs::create_dir_all(fixture.repo.join(folder)).unwrap();
    }
    fixture.write(path, &format!("{path}\n"));
}

fn put_away(fixture: &Fixture, path: &str) {
    let full = fixture.repo.join(path);
    if full.is_dir() {
        fs::remove_dir_all(full).unwrap();
    } else {
        fs::remove_file(full).unwrap();
    }
}

/// A discard of everything, after `d` was replaced: `old` is committed or only staged, `new` staged or untracked. Gives
/// the states before and after it too.
fn with_swap(
    name: &str,
    (old, is_committed): (&[&str], bool),
    (new, is_staged): (&[&str], bool),
) -> (Fixture, Everything, Everything) {
    let fixture = with_history(name);
    old.iter().for_each(|path| put(&fixture, path));
    fixture.run(&["add", "-A"]);
    if is_committed {
        fixture.run(&["commit", "-q", "-m", "Old"]);
    }
    put_away(&fixture, "d");
    new.iter().for_each(|path| put(&fixture, path));
    if is_staged {
        fixture.run(&["add", "-A"]);
    }
    fixture.write("edited", "2\n");
    let before = fixture.everything();
    discard_all(&fixture, true);
    let after = fixture.everything();
    (fixture, before, after)
}

const FILE: &[&str] = &["d"];
const FOLDER: &[&str] = &["d/x", "d/sub/y"];

#[test]
fn a_file_that_became_a_folder_comes_back_and_the_other_way_round() {
    for (old, new) in [
        ((FILE, true), (FOLDER, false)),
        ((FILE, false), (FOLDER, false)),
        ((FOLDER, true), (FILE, false)),
        ((FILE, true), (FOLDER, true)),
        ((FOLDER, true), (FILE, true)),
    ] {
        let (fixture, before, after) = with_swap("exit-swap", old, new);
        for (direction, expected) in [
            (Direction::Undo, &before),
            (Direction::Redo, &after),
            (Direction::Undo, &before),
        ] {
            let why = format!("{direction:?} {old:?} {new:?}");
            let result = go(&fixture, direction).map(|entry| entry.kind);
            assert_eq!(result, Ok(Kind::Discard), "{why}");
            assert_eq!(fixture.everything(), *expected, "{why}");
        }
    }
}

/// Discards all changes, with or without the untracked files.
fn discard_all(fixture: &Fixture, with_untracked: bool) {
    let result = fixture.with(|repo| discard::discard_all(repo, with_untracked, false));
    assert_eq!(result, Ok(()));
}

/// As 0.9.1 recorded it, also where the core refuses to discard. Its entries are still there after an update.
fn discard_all_as_0_9_1(fixture: &Fixture, with_untracked: bool) {
    let mut scope = whole_worktree();
    let mut body: Vec<&[&str]> = vec![&["reset", "-q", "--hard"]];
    if with_untracked {
        body.push(&["clean", "-q", "-f", "-d"]);
    } else {
        scope.untracked = None;
    }
    assert_eq!(
        operation(fixture, &repository::discard(scope), &body),
        Ok(())
    );
}

fn reset_to_the_commit_before(fixture: &Fixture) {
    let result = fixture.with(|repo| reset(repo, "HEAD~1", ResetMode::Hard, None));
    assert_eq!(result, Ok(()));
}

/// Undoes and redoes a discard or a reset. What is at `kept` stays all the time, and all else is as before or after it.
fn assert_steps_keep(fixture: &Fixture, kept: &str, before: &Everything, after: &Everything) {
    let is_kept = |path: &str| path == kept || path.starts_with(&format!("{kept}/"));
    let now = fixture.everything().files;
    let mine: Vec<_> = now.into_iter().filter(|(path, _)| is_kept(path)).collect();
    for (direction, state) in [
        (Direction::Undo, before),
        (Direction::Redo, after),
        (Direction::Undo, before),
    ] {
        let mut expected = state.clone();
        expected.files.retain(|path, _| !is_kept(path));
        expected.files.extend(mine.clone());
        assert!(go(fixture, direction).is_ok(), "{direction:?}");
        assert_eq!(fixture.everything(), expected, "{direction:?}");
    }
}

/// `git rm --cached`, and the file stays. The stash of a discard has it all the same.
#[test]
fn a_file_that_git_was_told_to_forget_is_the_users() {
    let forget = |name: &str| {
        let fixture = with_history(name);
        fixture.write("edited", "2\n");
        fixture.run(&["rm", "-q", "--cached", "file"]);
        fixture.write("file", "forgotten\n");
        let before = fixture.everything();
        (fixture, before)
    };
    let changes: [&dyn Fn(&Fixture); 3] = [
        &|_| (),
        &|fixture| fixture.write("file", "mine\n"),
        &|fixture| {
            put_away(fixture, "file");
            put(fixture, "file/mine");
        },
    ];
    for change in changes {
        let (fixture, before) = forget("exit-forget");
        let result = fixture.with(|repo| discard::discard_all(repo, false, true));
        assert_eq!(result, Ok(()));
        let after = fixture.everything();
        change(&fixture);
        assert_steps_keep(&fixture, "file", &before, &after);
    }

    // Here it is one of the files that go.
    let (fixture, before) = forget("exit-forget-all");
    discard_all(&fixture, true);
    let after = fixture.everything();
    assert_steps_keep(&fixture, "nothing", &before, &after);

    // Git writes over it, and with 0.9.1 only the stash knew what it was. A redo would do that to it again.
    let (fixture, before) = forget("exit-forget-reset");
    discard_all_as_0_9_1(&fixture, false);
    go(&fixture, Direction::Undo).unwrap();
    assert_eq!(fixture.everything(), before);
    let changed = UndoError::RepositoryChanged;
    assert_refused(&fixture, Direction::Redo, &changed, "a forgotten file");
}

/// With `git update-index --assume-unchanged`.
#[test]
fn an_edit_that_git_was_told_to_overlook_stays() {
    let fixture = with_history("exit-overlook");
    change_files(&fixture);
    let before = fixture.everything();
    discard_all(&fixture, true);
    let after = fixture.everything();
    fixture.run(&["update-index", "--assume-unchanged", "file"]);
    fixture.write("file", "mine\n");
    assert_steps_keep(&fixture, "file", &before, &after);
}

/// After `git add -N`, git shows it in no comparison with the index, so one of the stash with the index is not enough.
#[test]
fn an_edit_of_an_announced_file_that_git_was_told_to_overlook_stays() {
    for option in ["--assume-unchanged", "--skip-worktree"] {
        let fixture = with_history("exit-announced");
        fixture.commit("new", "1\n", "New");
        fixture.run(&["rm", "-q", "--cached", "new"]);
        reset_to_the_commit_before(&fixture);
        fixture.write("new", "mine\n");
        fixture.run(&["add", "-N", "new"]);
        fixture.run(&["update-index", option, "new"]);
        assert_refused(
            &fixture,
            Direction::Undo,
            &UndoError::RepositoryChanged,
            option,
        );
    }
}

/// The same, but it is git's config that hides it.
#[test]
fn an_announced_repository_that_git_was_told_to_ignore_stays() {
    let fixture = with_history("exit-announced");
    fixture.commit("new", "1\n", "New");
    fixture.run(&["rm", "-q", "--cached", "new"]);
    reset_to_the_commit_before(&fixture);
    put_away(&fixture, "new");
    make_repository(&fixture, "new");
    fixture.run(&["add", "-N", "new"]);
    fixture.run(&["config", "diff.ignoreSubmodules", "all"]);
    let why = "an ignored repository";
    assert_refused(
        &fixture,
        Direction::Undo,
        &UndoError::RepositoryChanged,
        why,
    );
}

/// What is outside of it is not on the disk, and stays so.
#[test]
fn a_sparse_checkout_is_undone_and_redone() {
    for is_reset in [true, false] {
        let fixture = with_history("exit-sparse");
        for path in ["in/file", "out/file", "out/gone"] {
            put(&fixture, path);
        }
        fixture.commit("other", "1\n", "Both");
        put_away(&fixture, "out/gone");
        put(&fixture, "out/new");
        fixture.write("out/file", "2\n");
        fixture.commit("in/file", "2\n", "Both again");
        fixture.run(&["sparse-checkout", "set", "in"]);
        assert!(!fixture.repo.join("out").exists());
        fixture.write("in/file", "3\n");
        let state = || (fixture.everything(), fixture.run(&["ls-files", "-v"]));
        let before = state();
        if is_reset {
            reset_to_the_commit_before(&fixture);
        } else {
            discard_all(&fixture, true);
        }
        let after = state();
        for (direction, expected) in [
            (Direction::Undo, &before),
            (Direction::Redo, &after),
            (Direction::Undo, &before),
        ] {
            let why = format!("{direction:?}, reset: {is_reset}");
            assert!(go(&fixture, direction).is_ok(), "{why}");
            assert_eq!(state(), *expected, "{why}");
        }
    }
}

fn make_repository(fixture: &Fixture, path: &str) {
    fs::create_dir_all(fixture.repo.join(path)).unwrap();
    fixture.run(&["-C", path, "init", "-q"]);
    fixture.run(&["-C", path, "commit", "-q", "--allow-empty", "-m", "Sub"]);
}

/// With a commit that has a submodule.
fn with_submodule(name: &str, path: &str) -> Fixture {
    let fixture = with_history(name);
    make_repository(&fixture, path);
    fixture.commit("other", "1\n", "Other");
    fixture
}

#[test]
fn a_submodule_is_undone_and_redone() {
    let staged = with_history("exit-submodule-staged");
    make_repository(&staged, "a/sub");
    staged.run(&["add", "-A"]);
    // With another commit in it.
    let moved = with_submodule("exit-submodule-moved", "a/sub");
    make_repository(&moved, "a/sub");
    let forgotten = with_submodule("exit-submodule-forgotten", "a/sub");
    forgotten.run(&["rm", "-q", "--cached", "a/sub"]);
    for (fixture, with_untracked) in [(staged, true), (moved, true), (forgotten, false)] {
        fixture.write("edited", "2\n");
        let before = fixture.everything();
        discard_all(&fixture, with_untracked);
        let after = fixture.everything();
        assert_steps_keep(&fixture, "nothing", &before, &after);
    }
}

/// A step moves only the pointer, and nothing records the update after it. So whoever steps updates again, and then the
/// checkout is back too.
#[test]
fn an_update_after_each_step_brings_the_checkout_of_a_submodule_back() {
    let fixture = with_history("exit-submodule-update");
    let network = network(&fixture);
    let lib = fixture.folder.join("lib");
    let lib = lib.to_str().unwrap();
    fixture.run(&["init", "-q", "-b", "main", lib]);
    fixture.run(&["-C", lib, "commit", "-q", "--allow-empty", "-m", "Old"]);
    let allowed = ["-c", "protocol.file.allow=always"];
    let add = ["submodule", "add", "-q", "--", lib, "sub"];
    fixture.run(&[&allowed[..], &add].concat());
    fixture.commit("other", "1\n", "Add sub");
    let sub = fixture.repo.join("sub");
    let sub = |args: &[&str]| fixture.run(&[&["-C", sub.to_str().unwrap()], args].concat());
    sub(&["checkout", "-q", "--detach"]);
    let old = sub(&["rev-parse", "HEAD"]);
    fixture.run(&["checkout", "-q", "-b", "newer"]);
    fixture.write("sub/new", "1\n");
    sub(&["add", "-A"]);
    sub(&["commit", "-q", "-m", "New"]);
    fixture.commit("other", "2\n", "Move sub");
    fixture.run(&["checkout", "-q", "main"]);
    sub(&["checkout", "-q", &old]);

    let followed = |work: &dyn Fn()| {
        let pointer = fixture.run(&["rev-parse", "HEAD:sub"]);
        work();
        let before = [("sub".to_owned(), pointer)].into();
        let updated = fixture.with(|repo| auto_update(repo, &network, &before).unwrap());
        assert_eq!(updated.updated, ["sub"]);
        fixture.everything()
    };
    let before = fixture.everything();
    let after = followed(&|| {
        let result = fixture.with(|repo| merge(repo, "newer", None, None));
        assert_eq!(result, Ok(()));
    });
    assert!(after.files.contains_key("sub/new"));
    for (direction, expected) in [
        (Direction::Undo, &before),
        (Direction::Redo, &after),
        (Direction::Undo, &before),
    ] {
        let now = followed(&|| {
            go(&fixture, direction).unwrap();
        });
        assert_eq!(&now, expected, "{direction:?}");
    }
}

/// Git would delete it without a word.
#[test]
fn what_is_in_the_place_of_a_submodule_stays() {
    let expected = UndoError::RepositoryChanged;
    for is_staged in [false, true] {
        let fixture = with_submodule("refuse-submodule", "sub");
        put_away(&fixture, "sub");
        put(&fixture, "sub");
        if is_staged {
            fixture.run(&["add", "sub"]);
        }
        fixture.write("edited", "2\n");
        let before = fixture.everything();
        if is_staged {
            discard_all(&fixture, true);
        } else {
            discard_all_as_0_9_1(&fixture, true);
        }
        let after = fixture.everything();
        assert_steps_keep(&fixture, "nothing", &before, &after);
        go(&fixture, Direction::Redo).unwrap();
        make_repository(&fixture, "sub");
        put(&fixture, "sub/mine");
        assert_refused(&fixture, Direction::Undo, &expected, "a repository");
    }

    let fixture = with_submodule("refuse-submodule", "a/sub");
    put_away(&fixture, "a");
    fixture.write("edited", "2\n");
    discard_all(&fixture, true);
    go(&fixture, Direction::Undo).unwrap();
    put(&fixture, "a");
    assert_refused(&fixture, Direction::Redo, &expected, "a file on the way");
}

#[test]
fn the_first_commit_is_undone_and_redone() {
    let fixture = Fixture::new("exit-first");
    fixture.write("file", "1\n");
    fixture.run(&["add", "-A"]);
    let commit = plan(Kind::Commit, "Commit", Mode::Index);
    let body: &[&[&str]] = &[&["commit", "-q", "-m", "x"]];
    assert_eq!(operation(&fixture, &commit, body), Ok(()));
    let after = fixture.everything();
    go(&fixture, Direction::Undo).unwrap();
    assert!(
        fixture
            .try_run(&["rev-parse", "-q", "--verify", "HEAD"])
            .is_none()
    );
    assert_eq!(fixture.run(&["status", "--porcelain"]), "A  file");
    go(&fixture, Direction::Redo).unwrap();
    assert_eq!(fixture.everything(), after);
}

/// From the version before this one, which knew only that a merge had stopped.
#[test]
fn a_merge_that_0_9_1_saw_stop_is_undone() {
    let fixture = Fixture::with_conflict("exit-0.9.1");
    let before = fixture.everything();
    let head = fixture.run(&["rev-parse", "HEAD"]);
    let journal = json!({"redo": [], "version": 1, "undo": [], "pending": {
        "kind": "merge", "operation": "merge", "mode": "carry", "title": "Merge other",
        "before": {
            "refs": [{"oid": head, "name": "refs/heads/main"}], "index": fixture.run(&["write-tree"]),
            "head": {"commit": head, "ref": "refs/heads/main"},
        },
    }});
    assert!(fixture.try_run(&["merge", "-q", "other"]).is_none());
    fs::write(fixture.journal(), journal.to_string()).unwrap();
    fixture.write("file", "both\n");
    let body: &[&[&str]] = &[&["add", "-A"], &["merge", "--continue"]];
    assert_eq!(operation(&fixture, &continuing(), body), Ok(()));
    let after = fixture.everything();

    let undone = go(&fixture, Direction::Undo).unwrap();
    assert_eq!((undone.kind, &*undone.title), (Kind::Merge, "Merge other"));
    assert_eq!(fixture.everything(), before);
    go(&fixture, Direction::Redo).unwrap();
    assert_eq!(fixture.everything(), after);
}

/// Histories that the versions before this one wrote on the Mac and on Windows, each with an operation that had stopped.
/// Their ids are of other repositories.
#[test]
fn what_0_9_1_saw_stop_is_completed_and_undone() {
    for (text, verb, operation, kind, title) in [
        (
            include_str!("fixtures/undo/swift-0.9.1.json"),
            "merge",
            Stopped::Merge,
            Kind::Merge,
            "Merge other",
        ),
        (
            include_str!("fixtures/undo/cs-0.9.1.json"),
            "cherry-pick",
            Stopped::CherryPick,
            Kind::CherryPick,
            "Cherry-pick other",
        ),
    ] {
        let fixture = Fixture::with_conflict("exit-0.9.1-files");
        let before = fixture.everything();
        let head = fixture.run(&["rev-parse", "HEAD"]);
        let mut history: Value = serde_json::from_str(text).unwrap();
        let snapshot = &mut history["pending"]["before"];
        snapshot["head"]["commit"] = head.clone().into();
        snapshot["refs"][0]["oid"] = head.into();
        snapshot["index"] = fixture.run(&["write-tree"]).into();
        assert!(fixture.try_run(&[verb, "other"]).is_none());
        fs::write(fixture.journal(), history.to_string()).unwrap();
        let entries = fixture.kinds().len();

        fixture.write("file", "both\n");
        fixture.run(&["add", "-A"]);
        let result = fixture.with(|repo| sequencer(repo, Some(operation), Step::Continue));
        assert_eq!(result, Ok(()));
        let after = fixture.everything();
        assert_eq!(fixture.state().pending, None);
        assert_eq!(fixture.kinds().len(), entries + 1);
        let undone = go(&fixture, Direction::Undo).unwrap();
        assert_eq!((undone.kind, &*undone.title), (kind, title));
        assert_eq!(fixture.everything(), before);
        go(&fixture, Direction::Redo).unwrap();
        assert_eq!(fixture.everything(), after);
    }
}

/// People stage lines and use a terminal. An undo of the commit below must not wait for what they did there.
#[test]
fn a_stage_that_the_index_moved_on_from_is_skipped() {
    let fixture = with_history("exit-stale");
    let kinds = |fixture: &Fixture| {
        let state = fixture.with(load).unwrap();
        let kinds =
            |entries: Vec<Entry>| entries.iter().map(|entry| entry.kind).collect::<Vec<_>>();
        (kinds(state.undo), kinds(state.redo))
    };
    let stage = plan(Kind::Stage, "Stage", Mode::Index);
    let commit = plan(Kind::Commit, "Commit", Mode::Index);
    change_files(&fixture);
    let body: &[&[&str]] = &[&["commit", "-q", "-m", "x"]];
    assert_eq!(operation(&fixture, &commit, body), Ok(()));
    let committed = fixture.run(&["rev-parse", "HEAD"]);
    assert_eq!(operation(&fixture, &stage, &[&["add", "-A"]]), Ok(()));
    assert_eq!(kinds(&fixture).0, [Kind::Commit, Kind::Stage]);

    fixture.write("file", "terminal\n");
    fixture.run(&["add", "-A"]);
    assert_eq!(kinds(&fixture).0, [Kind::Commit]);
    // The file has it until a step is done.
    assert_eq!(fixture.kinds(), [Kind::Commit, Kind::Stage]);
    assert_eq!(go(&fixture, Direction::Undo).unwrap().kind, Kind::Commit);
    assert_eq!(fixture.run(&["show", ":file"]), "terminal");
    assert_eq!(kinds(&fixture), (vec![], vec![Kind::Commit]));
    assert!(fixture.kinds().is_empty());
    assert_eq!(go(&fixture, Direction::Redo).unwrap().kind, Kind::Commit);
    assert_eq!(fixture.run(&["rev-parse", "HEAD"]), committed);

    fixture.write("file", "again\n");
    assert_eq!(operation(&fixture, &stage, &[&["add", "-A"]]), Ok(()));
    go(&fixture, Direction::Undo).unwrap();
    assert_eq!(kinds(&fixture).1, [Kind::Stage]);
    fixture.run(&["reset", "-q"]);
    assert_eq!(kinds(&fixture).1, []);
    let nothing = Err(UndoError::NothingToRedo.into());
    assert_eq!(go(&fixture, Direction::Redo), nothing);
}

// MARK: - Refusals

/// The step fails so, and neither the repository nor the journal has changed.
fn assert_refused(fixture: &Fixture, direction: Direction, expected: &UndoError, why: &str) {
    let before = fixture.everything();
    let journal = fs::read(fixture.journal()).unwrap();
    let result = go(fixture, direction);
    assert_eq!(result, Err(expected.clone().into()), "{why}");
    assert_eq!(fixture.everything(), before, "{why}");
    assert_eq!(fs::read(fixture.journal()).unwrap(), journal, "{why}");
}

/// After a discard of all changes.
fn with_discard(name: &str) -> Fixture {
    let fixture = with_history(name);
    change_files(&fixture);
    fixture.write("untracked", "x");
    discard_all(&fixture, true);
    fixture
}

fn with_deleted(name: &str) -> Fixture {
    let fixture = with_history(name);
    let delete = Plan {
        refs: &["refs/heads/gone", "refs/tags/v1"],
        ..plan(Kind::DeleteBranch, "Delete", Mode::Index)
    };
    let body: &[&[&str]] = &[&["branch", "-q", "-D", "gone"], &["tag", "-d", "v1"]];
    assert_eq!(operation(&fixture, &delete, body), Ok(()));
    fixture
}

fn with_saved_stash(name: &str) -> Fixture {
    let fixture = with_history(name);
    change_files(&fixture);
    fixture.write("untracked", "x");
    fixture.save_stash();
    fixture
}

#[test]
fn refuses_a_repository_that_has_changed() {
    let (undo, redo) = (Direction::Undo, Direction::Redo);
    let commit: &[&str] = &["commit", "-q", "--allow-empty", "-m", "terminal"];
    type Make = fn(&str) -> Fixture;
    type Change<'a> = &'a dyn Fn(&Fixture);
    let rows: [(&str, Make, Direction, Change); 9] = [
        ("a commit", with_discard, undo, &|fixture| {
            fixture.run(commit);
        }),
        ("a staged file", with_discard, undo, &|fixture| {
            fixture.write("file", "2\n");
            fixture.run(&["add", "-A"]);
        }),
        ("an edited file", with_discard, undo, &|fixture| {
            fixture.write("edited", "mine\n");
        }),
        ("a new untracked file", with_discard, undo, &|fixture| {
            fixture.write("untracked", "mine");
        }),
        ("a restored file", with_discard, redo, &|fixture| {
            fixture.write("edited", "mine\n");
        }),
        (
            "a restored untracked file",
            with_discard,
            redo,
            &|fixture| {
                fixture.write("untracked", "mine");
            },
        ),
        ("a branch of that name", with_deleted, undo, &|fixture| {
            fixture.run(&["branch", "gone"]);
        }),
        ("a stashed file", with_saved_stash, undo, &|fixture| {
            fixture.write("edited", "mine\n");
        }),
        ("a dropped stash", with_saved_stash, undo, &|fixture| {
            fixture.run(&["stash", "drop", "-q"]);
        }),
    ];
    for (why, make, direction, change) in rows {
        let fixture = make("refuse-changed");
        if direction == redo {
            go(&fixture, undo).unwrap();
        }
        change(&fixture);
        assert_refused(&fixture, direction, &UndoError::RepositoryChanged, why);
    }
}

/// A file makes room for a folder, or a folder for a file, only when git has all that goes.
#[test]
fn nothing_of_the_user_makes_room() {
    let (undo, redo) = (Direction::Undo, Direction::Redo);
    let changed = UndoError::RepositoryChanged;
    type Swap = (
        (&'static [&'static str], bool),
        (&'static [&'static str], bool),
    );
    let to_folder: Swap = ((FILE, true), (FOLDER, false));
    let to_file: Swap = ((FOLDER, true), (FILE, false));
    let staged_file: Swap = ((FILE, false), (FOLDER, false));
    let staged_folder: Swap = ((FOLDER, false), (FILE, false));
    let ignore = |fixture: &Fixture| {
        fs::write(fixture.repo.join(".git/info/exclude"), "mine\n").unwrap();
        fixture.write("d/mine", "mine");
    };
    type Change<'a> = &'a dyn Fn(&Fixture);
    let repository = |fixture: &Fixture| {
        fs::create_dir_all(fixture.repo.join("d/.git")).unwrap();
        fixture.write("d/.git/mine", "mine");
    };
    let overlooked = |fixture: &Fixture| {
        fixture.run(&["update-index", "--assume-unchanged", "d/x"]);
        fixture.write("d/x", "mine");
    };
    let overlooked_folder = |fixture: &Fixture| {
        fixture.run(&["update-index", "--assume-unchanged", "d"]);
        fixture.write("d/mine", "mine");
    };
    let rows: [(&str, Swap, Direction, Change, UndoError); 14] = [
        (
            "a .git in the folder",
            to_file,
            undo,
            &repository,
            changed.clone(),
        ),
        (
            "a .git in the folder that came back",
            to_folder,
            redo,
            &repository,
            changed.clone(),
        ),
        (
            "an overlooked edit in the folder",
            to_file,
            undo,
            &overlooked,
            changed.clone(),
        ),
        (
            "a new file in an overlooked folder",
            to_folder,
            redo,
            &overlooked_folder,
            changed.clone(),
        ),
        (
            "an empty folder in the folder",
            to_file,
            undo,
            &|fixture| fs::create_dir(fixture.repo.join("d/empty")).unwrap(),
            changed.clone(),
        ),
        // Git's stash has it, although it was gone.
        (
            "a staged folder",
            staged_folder,
            undo,
            &|_| (),
            UndoError::UnsafePath("d/sub/y".into()),
        ),
        (
            "an edit",
            to_folder,
            undo,
            &|fixture| fixture.write("d", "mine"),
            changed.clone(),
        ),
        (
            "an edit that git was told to overlook",
            to_folder,
            undo,
            &|fixture| {
                fixture.run(&["update-index", "--assume-unchanged", "d"]);
                fixture.write("d", "mine");
            },
            changed.clone(),
        ),
        (
            "a file that the discard left alone",
            to_folder,
            undo,
            &|fixture| tamper(fixture, "content/paths", &json!(["edited"])),
            changed.clone(),
        ),
        (
            "a new file",
            staged_file,
            undo,
            &|fixture| fixture.write("d", "mine"),
            changed.clone(),
        ),
        (
            "a new file in the folder",
            to_file,
            undo,
            &|fixture| fixture.write("d/mine", "mine"),
            changed.clone(),
        ),
        (
            "an ignored file in the folder",
            to_file,
            undo,
            &ignore,
            changed.clone(),
        ),
        (
            "an ignored file in the folder that came back",
            to_folder,
            redo,
            &ignore,
            changed.clone(),
        ),
        (
            "a deleted file beside the folder that came back",
            to_folder,
            redo,
            &|fixture| put_away(fixture, "file"),
            changed.clone(),
        ),
    ];
    for (why, (old, new), direction, change, expected) in rows {
        let (fixture, ..) = with_swap("refuse-swap", old, new);
        if direction == redo {
            go(&fixture, undo).unwrap();
        }
        change(&fixture);
        assert_refused(&fixture, direction, &expected, why);
    }
}

#[test]
fn a_discard_is_not_stepped_over_what_came_since() {
    let (undo, redo) = (Direction::Undo, Direction::Redo);
    type Change<'a> = &'a dyn Fn(&Fixture);
    let forget: Change = &|fixture| {
        fixture.run(&["rm", "-q", "-r", "main", "d"]);
    };
    let all: Change = &|fixture| discard_all(fixture, false);
    let older: Change = &reset_to_the_commit_before;
    type Row<'a> = (&'a str, Change<'a>, Change<'a>, Direction, Change<'a>);
    let rows: [Row; 10] = [
        (
            "a folder",
            &|fixture| put_away(fixture, "main"),
            all,
            redo,
            &|fixture| put(fixture, "main/mine"),
        ),
        (
            "a repository",
            &|fixture| put_away(fixture, "main"),
            all,
            redo,
            &|fixture| {
                put(fixture, "main/mine");
                fixture.run(&["-C", "main", "init", "-q"]);
                fixture.run(&["-C", "main", "commit", "-q", "--allow-empty", "-m", "x"]);
            },
        ),
        ("a file", forget, all, redo, &|fixture| {
            fixture.write("main", "mine")
        }),
        ("a file as a folder", forget, all, redo, &|fixture| {
            fixture.write("d", "mine")
        }),
        (
            "a file of an older commit",
            &|fixture| {
                fixture.run(&["rm", "-q", "main"]);
                fixture.run(&["commit", "-q", "-m", "Gone"]);
            },
            older,
            redo,
            &|fixture| fixture.write("main", "mine"),
        ),
        (
            "an overlooked edit",
            &|fixture| fixture.write("main", "2\n"),
            all,
            undo,
            &|fixture| {
                fixture.run(&["update-index", "--assume-unchanged", "main"]);
                fixture.write("main", "mine");
            },
        ),
        (
            "an edit of a file that a sparse checkout would leave away",
            &|fixture| fixture.write("main", "2\n"),
            all,
            undo,
            &|fixture| {
                fixture.run(&["update-index", "--skip-worktree", "main"]);
                fixture.write("main", "mine");
            },
        ),
        (
            "an overlooked edit after it",
            &|fixture| fixture.write("main", "2\n"),
            all,
            redo,
            &|fixture| {
                fixture.run(&["update-index", "--assume-unchanged", "main"]);
                fixture.write("main", "mine");
            },
        ),
        (
            "an overlooked edit of a staged file",
            &|fixture| {
                fixture.write("main", "2\n");
                fixture.run(&["add", "main"]);
            },
            all,
            redo,
            &|fixture| {
                fixture.run(&["update-index", "--assume-unchanged", "main"]);
                fixture.write("main", "mine");
            },
        ),
        (
            "an overlooked edit of a new file",
            &|fixture| {
                fixture.write("new", "2\n");
                fixture.run(&["add", "new"]);
            },
            all,
            redo,
            &|fixture| {
                fixture.run(&["update-index", "--assume-unchanged", "new"]);
                fixture.write("new", "mine");
            },
        ),
    ];
    for (why, prepare, operation, direction, change) in rows {
        let fixture = with_history("refuse-since");
        put(&fixture, "d/x");
        fixture.commit("other", "1\n", "Other");
        prepare(&fixture);
        fixture.write("edited", "2\n");
        operation(&fixture);
        if direction == redo {
            go(&fixture, undo).unwrap();
        }
        change(&fixture);
        assert_refused(&fixture, direction, &UndoError::RepositoryChanged, why);
    }

    // Such a discard has no stash to compare with.
    let fixture = with_history("refuse-since");
    fixture.write("untracked", "x");
    discard_all(&fixture, true);
    go(&fixture, undo).unwrap();
    fixture.write("edited", "mine");
    let expected = UndoError::RepositoryChanged;
    assert_refused(&fixture, redo, &expected, "an edit after untracked files");
}

/// The index is then where the step ends, but no step that stopped halfway leaves the files so.
#[test]
fn a_step_is_not_finished_when_the_user_moved_the_index() {
    let (undo, redo) = (Direction::Undo, Direction::Redo);
    let reset: &[&str] = &["reset", "-q"];
    let forget: &[&str] = &["rm", "-q", "--cached", "main"];
    type Row<'a> = (&'a str, &'a dyn Fn(&Fixture), Direction, &'a [&'a str]);
    let rows: [Row; 4] = [
        ("a new file", &|fixture| put(fixture, "new"), redo, reset),
        (
            "a staged edit",
            &|fixture| fixture.write("main", "2\n"),
            redo,
            reset,
        ),
        (
            "a file as a folder",
            &|fixture| put(fixture, "d"),
            redo,
            reset,
        ),
        (
            "a file that is to go",
            &|fixture| put_away(fixture, "main"),
            undo,
            forget,
        ),
    ];
    for (why, change, direction, user) in rows {
        let fixture = with_history("refuse-index");
        change(&fixture);
        fixture.run(&["add", "-A"]);
        if fixture.repo.join("d").exists() {
            put_away(&fixture, "d");
            put(&fixture, "d/x");
        }
        discard_all(&fixture, true);
        if direction == redo {
            go(&fixture, undo).unwrap();
        }
        fixture.run(user);
        if direction == undo {
            fixture.write("main", "mine\n");
        }
        assert_refused(&fixture, direction, &UndoError::RepositoryChanged, why);
    }

    // Nothing was discarded with this one, so no stash would bring the files back.
    let fixture = with_history("refuse-reset");
    let hard = |repo: &mut Repo| history::reset(repo, "HEAD~1", ResetMode::Hard, None);
    let result = fixture.with(hard);
    assert_eq!(result, Ok(()));
    fixture.run(&["reset", "-q", "ORIG_HEAD"]);
    assert_refused(&fixture, undo, &UndoError::RepositoryChanged, "a reset");

    // A reset that was stopped leaves the same. The commit has the file, so it can go.
    let fixture = with_history("exit-index");
    put_away(&fixture, "main");
    fixture.run(&["add", "-A"]);
    let before = fixture.everything();
    discard_all(&fixture, true);
    fixture.run(forget);
    go(&fixture, undo).unwrap();
    assert_eq!(fixture.everything(), before);
}

/// An entry has only the branches that the operation can move.
#[test]
fn head_goes_only_to_a_branch_that_is_where_it_was() {
    let rows: [(&[&str], bool); 3] = [
        (&["branch", "-q", "-f", "side", "main"], false),
        (&["branch", "-q", "-D", "side"], false),
        (&["branch", "-q", "elsewhere"], true),
    ];
    for (user, is_fine) in rows {
        let fixture = with_history("refuse-branch");
        let checkout = plan(Kind::Checkout, "Checkout side", Mode::Carry);
        let body: &[&[&str]] = &[&["checkout", "-q", "side"]];
        assert_eq!(operation(&fixture, &checkout, body), Ok(()));
        go(&fixture, Direction::Undo).unwrap();
        fixture.run(user);
        if is_fine {
            go(&fixture, Direction::Redo).unwrap();
            let head = fixture.run(&["symbolic-ref", "HEAD"]);
            assert_eq!(head, "refs/heads/side");
        } else {
            let changed = UndoError::RepositoryChanged;
            assert_refused(&fixture, Direction::Redo, &changed, user[2]);
        }
    }
}

/// Not a question of the system: a Mac can have either sort.
fn tells_case_apart(fixture: &Fixture) -> bool {
    let probe = fixture.folder.join("probe");
    fs::write(&probe, "").unwrap();
    let is_other = !fixture.folder.join("PROBE").exists();
    fs::remove_file(probe).unwrap();
    is_other
}

/// A commit with `Foo` and `Dir/a`, which are then staged as `foo` and `dir/a`.
fn with_renamed_case(name: &str) -> Fixture {
    let fixture = with_history(name);
    for path in ["Foo", "Dir/a", "Dir/sub/b"] {
        put(&fixture, path);
    }
    fixture.run(&["add", "-A"]);
    fixture.run(&["commit", "-q", "-m", "Upper"]);
    fixture.run(&["mv", "Foo", "foo"]);
    fixture.run(&["mv", "Dir", "other"]);
    fixture.run(&["mv", "other", "dir"]);
    fixture
}

#[test]
fn a_name_that_changed_only_in_case_comes_back() {
    for is_reset in [true, false] {
        for edited in [&[][..], &["foo", "dir/a"]] {
            let fixture = with_renamed_case("exit-case");
            if is_reset {
                fixture.run(&["commit", "-q", "-m", "Lower"]);
            }
            edited.iter().for_each(|path| fixture.write(path, "2\n"));
            let before = fixture.everything();
            assert!(before.files.contains_key("dir/sub/b"));
            if is_reset {
                reset_to_the_commit_before(&fixture);
            } else {
                discard_all(&fixture, true);
            }
            let after = fixture.everything();
            assert!(after.files.contains_key("Dir/sub/b"));
            assert_steps_keep(&fixture, "nothing", &before, &after);
        }
    }
}

/// The entry has the new name, and git has only the old one.
#[test]
fn an_untracked_file_whose_name_changed_only_in_case_comes_back() {
    for text in ["Foo\n", "2\n"] {
        let fixture = with_renamed_case("exit-case-untracked");
        fixture.run(&["rm", "-q", "--cached", "foo"]);
        fixture.write("foo", text);
        let before = fixture.everything();
        discard_all(&fixture, true);
        // Not also by the name that git has: on Windows an undo would leave the file with that one.
        let recorded = fixture.last().content.unwrap().untracked;
        let names: Vec<_> = recorded.iter().map(|file| &*file.path).collect();
        assert_eq!(names, ["foo"]);
        let after = fixture.everything();
        assert_steps_keep(&fixture, "nothing", &before, &after);
    }
}

#[test]
fn an_edit_stays_when_a_name_changes_only_in_case() {
    let overlook = |fixture: &Fixture| {
        fixture.run(&["update-index", "--assume-unchanged", "Foo"]);
        fixture.write("Foo", "mine");
    };
    type Change<'a> = &'a dyn Fn(&Fixture);
    let changes: [(&str, Change); 3] = [
        ("a file", &|fixture| fixture.write("Foo", "mine")),
        ("a file in a folder", &|fixture| {
            fixture.write("Dir/a", "mine")
        }),
        ("an overlooked file", &overlook),
    ];
    let changed = UndoError::RepositoryChanged;
    for (why, change) in changes {
        let fixture = with_renamed_case("refuse-case");
        fixture.run(&["commit", "-q", "-m", "Lower"]);
        reset_to_the_commit_before(&fixture);
        change(&fixture);
        assert_refused(&fixture, Direction::Undo, &changed, why);
    }

    let fixture = with_renamed_case("refuse-case");
    if tells_case_apart(&fixture) {
        // They are two files here.
        fixture.run(&["commit", "-q", "-m", "Lower"]);
        reset_to_the_commit_before(&fixture);
        fixture.write("foo", "Foo\n");
        assert_refused(&fixture, Direction::Undo, &changed, "another file");
        return;
    }
    // As a commit from another disk can have it: both names, which are one file here.
    let blob = fixture.run(&["rev-parse", "HEAD:Foo"]);
    fixture.run(&["reset", "-q", "--hard"]);
    let both = format!("100644,{blob},foo");
    fixture.run(&["update-index", "--add", "--cacheinfo", &both]);
    discard_all(&fixture, false);
    overlook(&fixture);
    assert_refused(&fixture, Direction::Undo, &changed, "both names");
}

/// `read-tree` writes over what git ignores.
#[test]
fn an_ignored_file_stays() {
    let ignore = |fixture: &Fixture, pattern: &str| {
        fs::write(fixture.repo.join(".git/info/exclude"), pattern).unwrap();
    };
    let changed = UndoError::RepositoryChanged;
    // The changes of each way there: staged and discarded, or gone with a commit.
    for (path, mine) in [
        ("p.log", "p.log"),
        ("p.log", "p.log/x.log"),
        ("d/p.log", "d"),
    ] {
        for is_reset in [false, true] {
            let fixture = with_history("refuse-ignored");
            ignore(&fixture, "*.log\nd\n");
            put(&fixture, path);
            fixture.run(&["add", "-f", path]);
            if is_reset {
                fixture.run(&["commit", "-q", "-m", "Log"]);
                reset_to_the_commit_before(&fixture);
            } else {
                discard_all(&fixture, true);
            }
            let _ = fs::remove_dir(fixture.repo.join("d"));
            fs::create_dir_all(fixture.repo.join(mine).parent().unwrap()).unwrap();
            fixture.write(mine, "mine");
            let why = format!("{mine}, reset: {is_reset}");
            assert_refused(&fixture, Direction::Undo, &changed, &why);
        }
    }

    // A submodule that comes back.
    let fixture = with_submodule("refuse-ignored", "sub");
    fixture.run(&["rm", "-q", "--cached", "sub"]);
    put_away(&fixture, "sub");
    discard_all(&fixture, true);
    go(&fixture, Direction::Undo).unwrap();
    ignore(&fixture, "sub\n");
    fixture.write("sub", "mine");
    assert_refused(&fixture, Direction::Redo, &changed, "a submodule");
}

#[test]
fn refuses_what_git_can_not_do() {
    let undo = Direction::Undo;
    let fixture = with_deleted("refuse-merge");
    fixture.commit("file", "main\n", "Main");
    fixture.run(&["checkout", "-q", "-b", "other", "HEAD~1"]);
    fixture.commit("file", "other\n", "Other");
    assert!(fixture.try_run(&["merge", "-q", "main"]).is_none());
    let in_progress = UndoError::OperationInProgress;
    assert_refused(&fixture, undo, &in_progress, "a merge");

    // As `git gc` does after two weeks.
    for make in [with_discard, with_saved_stash] {
        let fixture = make("refuse-gone");
        let recorded = fixture.last();
        if recorded.kind == Kind::StashSave {
            go(&fixture, undo).unwrap();
        }
        fixture.run(&["prune", "--expire=now"]);
        let direction = if recorded.kind == Kind::StashSave {
            Direction::Redo
        } else {
            undo
        };
        assert_refused(&fixture, direction, &UndoError::ObjectsMissing, "gc");
    }

    let fixture = Fixture::with_conflict("refuse-resolve");
    assert!(fixture.try_run(&["merge", "-q", "other"]).is_none());
    resolve(&fixture, "both\n");
    fixture.write("file", "edited\n");
    assert_refused(&fixture, undo, &UndoError::RepositoryChanged, "an edit");
    fixture.write("file", "both\n");
    go(&fixture, undo).unwrap();
    fixture.write("file", "edited\n");
    let changed = UndoError::RepositoryChanged;
    assert_refused(
        &fixture,
        Direction::Redo,
        &changed,
        "an edit of the conflict",
    );
    resolve(&fixture, "both\n");
    fixture.run(&["update-index", "--clear-resolve-undo"]);
    assert_refused(&fixture, undo, &UndoError::ConflictGone, "no conflict");

    let fixture = Fixture::with_conflict("refuse-empty");
    let nothing = |direction| go(&fixture, direction).unwrap_err();
    assert_eq!(nothing(undo), UndoError::NothingToUndo.into());
    assert_eq!(nothing(Direction::Redo), UndoError::NothingToRedo.into());
    fs::write(fixture.journal(), "{").unwrap();
    assert_refused(&fixture, undo, &UndoError::UnreadableJournal, "no JSON");
}

/// Changes the last entry to undo, as somebody who edits the file can.
fn tamper(fixture: &Fixture, pointer: &str, value: &Value) {
    let mut journal: Value = serde_json::from_slice(&fs::read(fixture.journal()).unwrap()).unwrap();
    let place = journal.pointer_mut(&format!("/undo/0/{pointer}"));
    *place.unwrap_or_else(|| panic!("{pointer}")) = value.clone();
    fs::write(fixture.journal(), journal.to_string()).unwrap();
}

/// The journal can hold any text, and git would read some of them as something else.
#[test]
fn a_ref_name_is_one_exactly_when_git_says_so() {
    let fixture = Fixture::new("ref-names");
    let names = [
        "main",
        "@",
        "refs",
        "refs/@",
        "@/a",
        "refs/heads",
        "refs/heads/",
        "refs//a",
        "/refs/a",
        "refs/a/",
        "/",
        "//",
        "refs/heads/main",
        "refs/heads/a/b/c",
        "refs/heads/-x",
        "refs/heads/HEAD",
        "refs/tags/v1.0",
        "refs/heads/é",
        "refs/heads/\u{85}",
        "refs/heads/\u{A0}",
        "refs/heads/\u{202E}x",
        "refs/heads/😀",
        "refs/heads/.x",
        "refs/heads/x.",
        "refs/heads/x./y",
        "refs/./x",
        "refs/heads/..",
        "refs/heads/a..b",
        "refs/heads/a.b",
        ".refs/x",
        "refs/heads/x.lock",
        "refs/x.lock/y",
        "refs/heads/.lock",
        "refs/heads/x.LOCK",
        "refs/heads/x.lock.y",
        "refs/heads/xlock",
        "refs/heads/x.lock ",
        "refs/heads/@",
        "refs/heads/@{",
        "refs/heads/a@{1}",
        "refs/heads/@a{",
        "refs/heads/a{b",
        "refs/heads/a@@{b",
        "refs/heads/a@",
        "refs/heads/a@/{b",
        "a/b",
    ];
    let names = names.into_iter().map(String::from);
    let with_each_character = ('\u{1}'..='\u{7F}').map(|c| format!("refs/heads/a{c}b"));
    for name in names.chain(with_each_character) {
        let is_fine = fixture.try_run(&["check-ref-format", &name]).is_some();
        assert_eq!(is_ref_name(&name), is_fine, "{name:?}");
    }
    assert!(!is_ref_name("") && !is_ref_name("refs/heads/a\0b"));
}

#[test]
fn refuses_an_entry_that_nobody_recorded() {
    let unsafe_path = |path: &str| UndoError::UnsafePath(path.into());
    let unreadable = UndoError::UnreadableJournal;
    let windows = Rules {
        path: PathRules::Windows,
        links: Links::Refuse,
        directory_renames: false,
        ..RULES
    };

    let mut fixture = with_discard("refuse-discard");
    let blob = fixture.run(&["rev-parse", "HEAD:file"]);
    let side = fixture.run(&["rev-parse", "side"]);
    let recorded = fs::read(fixture.journal()).unwrap();
    let mut rows = vec![
        // A branch and the HEAD on it, on two commits.
        ("before/refs/0/oid", json!(side), unreadable.clone(), RULES),
        ("after/head/commit", json!(side), unreadable.clone(), RULES),
        ("content/stash", json!("HEAD"), unreadable.clone(), RULES),
        ("content/stash", json!(blob), unreadable.clone(), RULES),
        (
            "content/untracked/0/blob",
            json!("--help"),
            unreadable.clone(),
            RULES,
        ),
        ("before/index", json!("abcd"), unreadable.clone(), RULES),
        ("before/index", json!(blob), unreadable.clone(), RULES),
        (
            "before/head/ref",
            json!("refs/tags/v1"),
            unreadable.clone(),
            RULES,
        ),
        (
            "before/head/ref",
            json!("refs/heads/HEAD"),
            unreadable.clone(),
            RULES,
        ),
    ];
    for path in [
        ".git/hooks/x",
        "a/.GIT/x",
        "../x",
        "a/../../x",
        "/x",
        "",
        "a\0b",
    ] {
        for place in ["content/paths/0", "content/untracked/0/path"] {
            rows.push((place, json!(path), unsafe_path(path), RULES));
        }
    }
    for path in [
        r"a\..\..\x",
        r"C:\x",
        r"\\server\x",
        "CON",
        "GIT~1/x",
        "a:b",
        "x.",
    ] {
        for place in ["content/paths/0", "content/untracked/0/path"] {
            rows.push((place, json!(path), unsafe_path(path), windows));
        }
    }
    for (place, value, expected, rules) in rows {
        fs::write(fixture.journal(), &recorded).unwrap();
        tamper(&fixture, place, &value);
        fixture.rules = rules;
        assert_refused(
            &fixture,
            Direction::Undo,
            &expected,
            &format!("{place} {value}"),
        );
    }

    // Until the first file is written the folder looks missing, and then it is too late to refuse.
    let file = |path: &str| json!({"path": path, "blob": blob, "kind": "regular"});
    for (upper, lower, rules) in [("d", "d/x/y", RULES), ("D/X", r"d\x/y", windows)] {
        fs::write(fixture.journal(), &recorded).unwrap();
        let files = json!([file(upper), file(lower)]);
        tamper(&fixture, "content/untracked", &files);
        fixture.rules = rules;
        assert_refused(&fixture, Direction::Undo, &unreadable, "a file as a folder");
    }

    // Only a discard has content. With another mode git would take a new file for one of its own. And a discard of some
    // files leaves the index alone.
    let fixture = with_history("refuse-mode");
    fixture.write("new", "x");
    fixture.run(&["add", "new"]);
    discard_all(&fixture, false);
    fixture.write("new", "mine");
    let recorded = fs::read(fixture.journal()).unwrap();
    for (place, value) in [
        ("mode", json!("index")),
        ("mode", json!("carry")),
        ("content", json!(null)),
        ("content/paths", json!(["file"])),
        ("content/paths", json!([])),
    ] {
        fs::write(fixture.journal(), &recorded).unwrap();
        tamper(&fixture, place, &value);
        let why = format!("{place} {value}");
        assert_refused(&fixture, Direction::Undo, &unreadable, &why);
    }

    // Another kind changes only what the entry is called.
    let fixture = with_history("refuse-kind");
    change_files(&fixture);
    let before = fixture.everything();
    discard_all(&fixture, true);
    tamper(&fixture, "kind", &json!("commit"));
    go(&fixture, Direction::Undo).unwrap();
    assert_eq!(fixture.everything(), before);

    // Another tree has other files, and where one of them has to go there is a new one.
    let fixture = with_discard("refuse-tree");
    fixture.write("side", "mine");
    let recorded = fs::read(fixture.journal()).unwrap();
    let tree = fixture.run(&["rev-parse", "side^{tree}"]);
    let changed = UndoError::RepositoryChanged;
    for place in ["before/index", "after/index"] {
        fs::write(fixture.journal(), &recorded).unwrap();
        tamper(&fixture, place, &json!(tree));
        assert_refused(&fixture, Direction::Undo, &changed, place);
    }

    let fixture = with_deleted("refuse-deleted");
    let recorded = fs::read(fixture.journal()).unwrap();
    for (place, value) in [
        ("before/refs/0/upstream/remote", "ext::sh -c touch% pwned"),
        ("before/refs/0/upstream/remote", "--upload-pack=x"),
        ("before/refs/0/upstream/remote", "../x"),
        ("before/refs/0/upstream/merge", "refs/tags/x"),
        ("before/refs/0/upstream/merge", "refs/heads/a..b"),
        ("before/refs/0/name", "refs/heads/-x"),
        ("before/refs/0/name", "refs/remotes/origin/x"),
        ("before/refs/1/name", "refs/tags/a..b"),
        ("before/refs/1/name", "refs/tags/-x"),
        (
            "before/refs/1/name",
            "refs/tags/x\nupdate refs/heads/main HEAD",
        ),
        ("before/refs/1/oid", "not-a-hash"),
        ("before/refs/1/oid", "HEAD\nupdate refs/heads/main HEAD~1"),
    ] {
        fs::write(fixture.journal(), &recorded).unwrap();
        tamper(&fixture, place, &json!(value));
        let why = format!("{place} {value}");
        assert_refused(&fixture, Direction::Undo, &unreadable, &why);
    }

    // Git would refuse it only when the index has moved.
    fs::write(fixture.journal(), &recorded).unwrap();
    for place in ["before/refs/0/name", "after/refs/0/name"] {
        tamper(&fixture, place, &json!("refs/tags/v1"));
    }
    assert_refused(&fixture, Direction::Undo, &unreadable, "a tag twice");

    let fixture = with_saved_stash("refuse-stash");
    let recorded = fs::read(fixture.journal()).unwrap();
    let path = fixture.last().paths.unwrap().remove(0);
    let blob = fixture.run(&["rev-parse", "HEAD:file"]);
    let state = |has_file: bool| match has_file {
        true => json!({"file": {"blob": blob, "kind": "regular"}}),
        false => json!({}),
    };
    let file_and_folder = |before: Value, after: Value| {
        json!([
            {"path": "d", "before": state(true), "after": state(false)},
            {"path": "d/x", "before": before, "after": after},
        ])
    };
    // The Mac app of 0.9.1 recorded one for a staged file in a folder that then became a file.
    let staged = json!({"index": {"blob": blob, "mode": "100644"}});
    for (place, value, expected) in [
        ("stash/hash", json!("stash@{0}"), &unreadable),
        ("stash/message", json!("a\nb"), &unreadable),
        ("paths/0/before/index/mode", json!("160000"), &unreadable),
        ("paths/0/before/file/blob", json!("HEAD:file"), &unreadable),
        ("paths/1", json!(path), &unreadable),
        ("paths", json!([]), &unreadable),
        (
            "paths",
            file_and_folder(state(true), state(false)),
            &unsafe_path("d/x"),
        ),
        (
            "paths",
            file_and_folder(state(false), state(true)),
            &unsafe_path("d/x"),
        ),
        (
            "paths",
            file_and_folder(staged, state(false)),
            &unsafe_path("d/x"),
        ),
        ("kind", json!("resolve"), &unreadable),
        ("paths/0/path", json!("../x"), &unsafe_path("../x")),
        (
            "paths/0/path",
            json!(".git/config"),
            &unsafe_path(".git/config"),
        ),
        ("paths/0/path", json!("a\0b"), &unsafe_path("a\0b")),
    ] {
        fs::write(fixture.journal(), &recorded).unwrap();
        tamper(&fixture, place, &value);
        let why = format!("{place} {value}");
        assert_refused(&fixture, Direction::Undo, expected, &why);
    }
}

#[cfg(unix)]
mod links {
    use std::cell::Cell;
    use std::env;
    use std::os::unix::fs::{PermissionsExt, symlink};
    use std::path::PathBuf;
    use std::process::Command;

    use histq_core::ops::Repo;
    use histq_core::ops::journal::stash::stashes;
    use histq_core::ops::repo_state;

    use super::*;
    use crate::repository::{git_program, has_failed};

    /// A copy of `commit` with a signature that nobody made.
    fn signed(fixture: &Fixture, commit: &str) -> String {
        let text = fixture.run(&["cat-file", "commit", commit]);
        let (fields, message) = text.split_once("\n\n").unwrap();
        let signature = "gpgsig -----BEGIN PGP SIGNATURE-----\n \n x\n -----END PGP SIGNATURE-----";
        let mut git = fixture.git();
        let args = ["hash-object", "-t", "commit", "-w", "--stdin"];
        git.args = args.map(Into::into).into();
        git.stdin = Some(format!("{fields}\n{signature}\n\n{message}\n").into());
        let output = git.run(&CancelToken::new()).unwrap().stdout;
        String::from_utf8(output).unwrap().trim_end().into()
    }

    /// The history and the state are read with every refresh, also in a repository that somebody else made.
    #[test]
    fn what_only_reads_runs_no_program_of_the_repository() {
        let fixture = with_history("links-programs");
        fixture.write("staged", "2\n");
        let stage = plan(Kind::Stage, "Stage", Mode::Index);
        assert_eq!(operation(&fixture, &stage, &[&["add", "staged"]]), Ok(()));
        let stash = signed(&fixture, &fixture.run(&["stash", "create"]));
        fixture.run(&["stash", "store", "-m", "signed", &stash]);
        let commit = signed(&fixture, "HEAD");
        fs::write(fixture.repo.join(".git/CHERRY_PICK_HEAD"), &commit).unwrap();

        let marker = fixture.folder.join("marker");
        let program = fixture.folder.join("program");
        script::write(&program, &format!(": >> '{}'; exit 1", marker.display()));
        let program = program.to_str().unwrap();
        let config = [
            ("log.showSignature", "true"),
            ("gpg.program", program),
            ("core.fsmonitor", program),
        ];
        for (key, value) in config {
            fixture.run(&["config", key, value]);
        }
        // The config of the environment beats that of the repository.
        let mut variables = vec![("GIT_CONFIG_COUNT".to_owned(), config.len().to_string())];
        for (number, (key, value)) in config.into_iter().enumerate() {
            variables.push((format!("GIT_CONFIG_KEY_{number}"), key.into()));
            variables.push((format!("GIT_CONFIG_VALUE_{number}"), value.into()));
        }
        for variables in [&[][..], &variables] {
            let has_run = |work: &dyn Fn(&mut Repo)| {
                let _ = fs::remove_file(&marker);
                let mut prepare = |git: &mut GitCommand| {
                    let variables = variables.iter();
                    let variables = variables.map(|(name, value)| (name.into(), value.into()));
                    git.env.extend(variables);
                };
                fixture.with_prepared(&mut prepare, |repo| work(repo));
                marker.exists()
            };
            let why = variables.len();

            let plain: [&[&str]; 3] = [
                &["log", "-1", &commit],
                &["stash", "list"],
                &["diff-index", "--cached", "HEAD"],
            ];
            for args in plain {
                let has_run = has_run(&|repo| run_all(repo, &[args]).unwrap());
                assert!(has_run, "{args:?} {why}");
            }
            let has_run_for_state = has_run(&|repo| {
                let state = repo_state::read(&mut repo.gits, repo.folder, true, true).unwrap();
                assert!(state.labels.unwrap().b.starts_with(&commit[..7]));
            });
            let has_run_for_history = has_run(&|repo| {
                let last = load(repo).unwrap().undo.pop();
                assert_eq!(last.unwrap().kind, Kind::Stage);
            });
            let has_run_for_stashes = has_run(&|repo| {
                assert_eq!(stashes(&mut repo.gits).unwrap()[0].hash, stash);
            });
            let runs = [has_run_for_state, has_run_for_history, has_run_for_stashes];
            assert_eq!(runs, [false; 3], "{why}");
        }
    }

    /// Only the umask of the user says who else may read it, as with every file that git writes.
    #[test]
    fn a_file_that_comes_back_is_not_open_to_others() {
        const NAME: &str = "links::a_file_that_comes_back_is_not_open_to_others";
        const IS_CHILD: &str = "HISTQ_TEST_UMASK";
        // All tests of a process share its umask, so this one runs again in a process of its own.
        if env::var_os(IS_CHILD).is_none() {
            let output = Command::new("/bin/sh")
                .args(["-c", r#"umask 077; exec "$0" "$@""#])
                .arg(env::current_exe().unwrap())
                .args(["--exact", NAME])
                .env(IS_CHILD, "1")
                .output()
                .unwrap();
            let text = String::from_utf8_lossy(&output.stdout);
            let has_passed = output.status.success() && text.contains("1 passed");
            assert!(has_passed, "{text}");
            return;
        }
        let fixture = with_history("links-umask");
        fixture.write("secret", "1\n");
        fixture.write("program", "1\n");
        let program = fixture.repo.join("program");
        fs::set_permissions(program, PermissionsExt::from_mode(0o700)).unwrap();
        let before = fixture.everything();
        let modes = ["secret", "program"].map(|path| before.files[path].0);
        assert_eq!(modes, [0o600, 0o700]);
        discard_all(&fixture, true);
        go(&fixture, Direction::Undo).unwrap();
        assert_eq!(fixture.everything(), before);
    }

    /// Puts a link to a folder outside, which has the same names, in the place of `folder`.
    fn swap(fixture: &Fixture, folder: &str) -> PathBuf {
        let outside = fixture.folder.join("outside");
        let _ = fs::remove_dir_all(&outside);
        fs::create_dir(&outside).unwrap();
        fs::write(outside.join("x"), "secret").unwrap();
        let _ = fs::remove_dir_all(fixture.repo.join(folder));
        symlink(&outside, fixture.repo.join(folder)).unwrap();
        outside
    }

    fn assert_untouched(outside: &PathBuf) {
        assert_eq!(fs::read_dir(outside).unwrap().count(), 1);
        assert_eq!(fs::read_to_string(outside.join("x")).unwrap(), "secret");
    }

    /// What this process writes itself never goes through a link, whatever the rules say.
    #[test]
    fn nothing_is_written_through_a_link() {
        let expected = UndoError::UnsafePath("d/x".into());
        for links in [Links::Inside, Links::Refuse] {
            let rules = Rules { links, ..RULES };
            let mut fixture = with_history("links-discard");
            fixture.rules = rules;
            fs::create_dir(fixture.repo.join("d")).unwrap();
            fixture.write("d/x", "mine");
            let result = fixture.with(|repo| discard::remove_untracked(repo, &["d".into()]));
            assert_eq!(result, Ok(()));
            let outside = swap(&fixture, "d");
            assert_refused(&fixture, Direction::Undo, &expected, "discard");
            assert_untouched(&outside);
            fs::remove_file(fixture.repo.join("d")).unwrap();
            go(&fixture, Direction::Undo).unwrap();
            let outside = swap(&fixture, "d");
            assert_refused(&fixture, Direction::Redo, &expected, "discard again");
            assert_untouched(&outside);

            let mut fixture = with_history("links-stash");
            fixture.rules = rules;
            fs::create_dir(fixture.repo.join("d")).unwrap();
            fixture.write("d/x", "mine");
            fixture.save_stash();
            let outside = swap(&fixture, "d");
            assert_refused(&fixture, Direction::Undo, &expected, "stash");
            assert_untouched(&outside);

            let mut fixture = Fixture::new("links-resolve");
            fixture.rules = rules;
            fs::create_dir(fixture.repo.join("d")).unwrap();
            fixture.commit("d/x", "base\n", "Add");
            fixture.run(&["checkout", "-q", "-b", "other"]);
            fixture.commit("d/x", "other\n", "Other");
            fixture.run(&["checkout", "-q", "main"]);
            fixture.commit("d/x", "main\n", "Main");
            assert!(fixture.try_run(&["merge", "-q", "other"]).is_none());
            let result = fixture.with(|repo| files::resolve(repo, "d/x", Some(b"both\n")));
            assert_eq!(result, Ok(()));
            let outside = swap(&fixture, "d");
            assert_refused(&fixture, Direction::Undo, &expected, "resolve");
            assert_untouched(&outside);
        }
    }

    /// Git writes these files, and with `Links::Inside` only git looks for links: it must never leave the worktree.
    #[test]
    fn git_writes_nothing_through_a_link() {
        for links in [Links::Inside, Links::Refuse] {
            // The undo of the reset writes `d/x`, that of the discard restores it.
            for kind in [Kind::Merge, Kind::Discard] {
                let mut fixture = with_history("links-git");
                fixture.rules.links = links;
                fs::create_dir(fixture.repo.join("d")).unwrap();
                fixture.commit("d/x", "1\n", "Folder");
                if kind == Kind::Merge {
                    let body: &[&[&str]] = &[&["reset", "-q", "--hard", "HEAD~1"]];
                    let plan = plan(kind, "Merge", Mode::Carry);
                    assert_eq!(operation(&fixture, &plan, body), Ok(()));
                } else {
                    fixture.write("d/x", "2\n");
                    discard_all(&fixture, false);
                }
                let outside = swap(&fixture, "d");
                let before = fixture.everything();
                let result = go(&fixture, Direction::Undo);
                let is_right = match (links, kind) {
                    (Links::Refuse, _) => result == Err(UndoError::UnsafePath("d/x".into()).into()),
                    (Links::Inside, Kind::Merge) => has_failed(&result),
                    (Links::Inside, _) => result == Err(UndoError::RepositoryChanged.into()),
                };
                assert!(is_right, "{links:?} {kind:?}: {result:?}");
                assert_untouched(&outside);
                assert_eq!(fixture.everything(), before);
            }
        }
    }

    /// Only on Windows can a link name a server.
    #[test]
    fn a_link_that_leads_out_comes_back_except_on_windows() {
        for (target, is_fine) in [
            ("a/b", true),
            ("../x", false),
            ("/etc/passwd", false),
            (r"\\server\x", false),
            (r"C:\x", false),
            ("a:b", false),
        ] {
            let mut fixture = with_history("links-target");
            symlink(target, fixture.repo.join("link")).unwrap();
            let result = fixture.with(|repo| discard::remove_untracked(repo, &["link".into()]));
            assert_eq!(result, Ok(()));
            fixture.rules.path = PathRules::Windows;
            if !is_fine {
                let expected = UndoError::UnsafePath("link".into());
                assert_refused(&fixture, Direction::Undo, &expected, target);
                fixture.rules.path = PathRules::HOST;
            }
            go(&fixture, Direction::Undo).unwrap();
            let link = fs::read_link(fixture.repo.join("link")).unwrap();
            assert_eq!(link.to_str(), Some(target));
        }
    }

    /// It goes itself, and not what it leads to.
    #[test]
    fn a_link_makes_room_for_a_folder_only_when_git_wrote_it() {
        for is_committed in [false, true] {
            let fixture = with_history("links-room");
            let outside = swap(&fixture, "d");
            fixture.run(&["add", "-A"]);
            if is_committed {
                fixture.run(&["commit", "-q", "-m", "Link"]);
            }
            fs::remove_file(fixture.repo.join("d")).unwrap();
            put(&fixture, "d/x");
            let before = fixture.everything();
            if is_committed {
                // The core refuses this one.
                discard_all_as_0_9_1(&fixture, true);
                let expected = UndoError::UnsafePath("d/x".into());
                assert_refused(&fixture, Direction::Undo, &expected, "a link");
            } else {
                discard_all(&fixture, true);
                let after = fixture.everything();
                go(&fixture, Direction::Undo).unwrap();
                assert_eq!(fixture.everything(), before);
                go(&fixture, Direction::Redo).unwrap();
                assert_eq!(fixture.everything(), after);
            }
            assert_untouched(&outside);
        }
    }

    fn stand_in(fixture: &Fixture, pattern: &str, script: &str) -> PathBuf {
        let program = fixture.folder.join("git");
        let git = git_program();
        let git = git.display();
        let script = format!(r#"case "$*" in {pattern}) {script};; *) exec '{git}' "$@";; esac"#);
        script::write(&program, &script);
        program
    }

    /// The names come from an index that somebody made by hand.
    #[test]
    fn refuses_names_of_the_index_that_lead_out() {
        for direction in [Direction::Undo, Direction::Redo] {
            let mut fixture = with_discard("links-names");
            if direction == Direction::Redo {
                go(&fixture, Direction::Undo).unwrap();
            }
            for name in [".git/hooks/x", "a/.Git/config", "../x"] {
                let fields = ":100644 100644 0 0 M";
                let listing = format!(r"printf '{fields}\0edited\0{fields}\0{name}\0'");
                fixture.program = stand_in(&fixture, "*--raw*", &listing);
                fixture.late_program = Some(git_program());
                let expected = UndoError::UnsafePath(name.into());
                assert_refused(&fixture, direction, &expected, name);
            }
        }
    }

    /// A git that finds the lock of the index held from its command `pattern` on, as when another program takes it.
    fn locked(fixture: &Fixture, pattern: &str) -> Option<PathBuf> {
        let lock = fixture.repo.join(".git/index.lock");
        let git = git_program();
        let script = format!(": > '{}'; exec '{}' \"$@\"", lock.display(), git.display());
        Some(stand_in(fixture, pattern, &script))
    }

    /// Every sort of change, then a discard of all of it. Gives the states before and after it too.
    /// With a file that git was told to forget, a redo is refused.
    fn with_every_change(name: &str, forgets: bool) -> (Fixture, Everything, Everything) {
        let fixture = with_history(name);
        make_repository(&fixture, "sub");
        fixture.write(".gitattributes", "*crlf text eol=crlf\n");
        fixture.write("crlf", "1\r\n");
        fixture.write("untracked-crlf", "1\r\n");
        for path in ["script", "gone/x", "forgotten", "locked/file"] {
            put(&fixture, path);
        }
        fixture.run(&["add", "-A"]);
        fixture.run(&["commit", "-q", "-m", "more"]);
        put(&fixture, "d");
        fixture.write("staged", "2\n");
        fixture.run(&["add", "d", "staged"]);
        if forgets {
            fixture.run(&["rm", "-q", "--cached", "forgotten"]);
            // Ignored, so only the stash has it.
            fs::write(fixture.repo.join(".git/info/exclude"), "forgotten\n").unwrap();
            fixture.write("forgotten", "2\n");
        }

        fixture.write("crlf", "2\r\n");
        // Both the stash and the entry have this one, and only the entry with its line endings.
        fixture.run(&["rm", "-q", "--cached", "untracked-crlf"]);
        fixture.write("untracked-crlf", "2\r\n3\n");
        fixture.write("edited", "2\n");
        put_away(&fixture, "main");
        // Here the index loses the file too, so only `read-tree` brings it back.
        fixture.run(&["rm", "-q", "--cached", "script"]);
        for (old, new) in [
            ("d", "d/x"),
            ("gone", "gone"),
            ("sub", "sub"),
            ("script", "script/sub/y"),
        ] {
            put_away(&fixture, old);
            put(&fixture, new);
        }
        for path in ["a", "locked/new", "z"] {
            put(&fixture, path);
        }
        symlink("nowhere", fixture.repo.join("link")).unwrap();
        let before = fixture.everything();
        // The core refuses to discard what is in the place of `sub`.
        discard_all_as_0_9_1(&fixture, true);
        let after = fixture.everything();
        (fixture, before, after)
    }

    fn set_writable(fixture: &Fixture, folder: &str, is_writable: bool) {
        let mode = if is_writable { 0o755 } else { 0o555 };
        let folder = fixture.repo.join(folder);
        fs::set_permissions(folder, PermissionsExt::from_mode(mode)).unwrap();
    }

    /// Stops the step where `pattern` starts, and lets go again.
    fn stop(fixture: &mut Fixture, direction: Direction, pattern: &str) {
        let journal = fs::read(fixture.journal()).unwrap();
        fixture.late_program = locked(fixture, pattern);
        let result = go(fixture, direction);
        assert!(has_failed(&result), "{direction:?} {pattern}: {result:?}");
        fixture.late_program = None;
        fs::remove_file(fixture.repo.join(".git/index.lock")).unwrap();
        assert_eq!(fs::read(fixture.journal()).unwrap(), journal);
    }

    /// Another program can hold the lock of the index for a moment.
    #[test]
    fn a_step_that_a_lock_stopped_is_finished_by_the_next_one() {
        let (undo, redo) = (Direction::Undo, Direction::Redo);
        let (mut fixture, before, after) = with_every_change("links-lock", false);
        for pattern in ["'read-tree '*", "*' restore '*"] {
            stop(&mut fixture, undo, pattern);
            go(&fixture, undo).unwrap();
            assert_eq!(fixture.everything(), before, "undo, {pattern}");
            stop(&mut fixture, redo, pattern);
            go(&fixture, redo).unwrap();
            assert_eq!(fixture.everything(), after, "redo, {pattern}");
        }
        // Here the first undo took a file away that only the stash has.
        let (mut forgetful, before_it, _) = with_every_change("links-lock-forgotten", true);
        stop(&mut forgetful, undo, "*' restore '*");
        assert!(!forgetful.everything().files.contains_key("forgotten"));
        go(&forgetful, undo).unwrap();
        assert_eq!(forgetful.everything(), before_it);

        // The user asked for it, so the files are gone.
        go(&fixture, undo).unwrap();
        stop(&mut fixture, redo, "'read-tree '*");
        let half = fixture.everything();
        assert_eq!(
            (half.index, &half.files["edited"]),
            (before.index.clone(), &after.files["edited"])
        );
        assert!(!half.files.contains_key("z"));
        go(&fixture, redo).unwrap();
        go(&fixture, undo).unwrap();
        assert_eq!(fixture.everything(), before);
    }

    /// The branch has moved by then, or HEAD has not.
    #[test]
    fn a_reset_that_stopped_is_finished_by_the_next_step() {
        for swap in [None, Some((FOLDER, FILE)), Some((FILE, FOLDER))] {
            assert_reset_is_finished(swap);
        }
    }

    /// With `swap`, `d` is the first one in the older commit and the second one in the newer.
    fn assert_reset_is_finished(swap: Option<(&[&str], &[&str])>) {
        let mut fixture = with_history("links-reset");
        if let Some((older, newer)) = swap {
            older.iter().for_each(|path| put(&fixture, path));
            fixture.commit("other", "1\n", "Older");
            put_away(&fixture, "d");
            newer.iter().for_each(|path| put(&fixture, path));
            fixture.commit("other", "2\n", "Newer");
        }
        // The folder of this one stays when the index moves.
        make_repository(&fixture, "sub");
        change_files(&fixture);
        let before = fixture.everything();
        reset_to_the_commit_before(&fixture);
        let after = fixture.everything();
        let (refs, files) = ("update-ref*", "*' restore '*");
        for (direction, patterns, expected) in [
            (Direction::Undo, [refs, files], &before),
            (Direction::Redo, [files, refs], &after),
        ] {
            for pattern in patterns {
                fixture.late_program = Some(stand_in(&fixture, pattern, "exit 1"));
                assert!(
                    has_failed(&go(&fixture, direction)),
                    "{direction:?} {pattern} {swap:?}"
                );
            }
            fixture.late_program = None;
            let result = go(&fixture, direction).map(|entry| entry.kind);
            assert_eq!(result, Ok(Kind::Reset), "{direction:?} {swap:?}");
            assert_eq!(fixture.everything(), *expected, "{direction:?} {swap:?}");
        }
    }

    #[test]
    fn a_step_over_a_change_of_case_is_finished_by_the_next_one() {
        let mut fixture = with_renamed_case("links-case");
        fixture.run(&["commit", "-q", "-m", "Lower"]);
        fixture.write("foo", "2\n");
        let before = fixture.everything();
        reset_to_the_commit_before(&fixture);
        let after = fixture.everything();
        for pattern in ["update-ref*", "*' restore '*"] {
            for (direction, expected) in [(Direction::Undo, &before), (Direction::Redo, &after)] {
                fixture.late_program = Some(stand_in(&fixture, pattern, "exit 1"));
                let result = go(&fixture, direction);
                assert!(has_failed(&result), "{direction:?} {pattern}: {result:?}");
                fixture.late_program = None;
                go(&fixture, direction).unwrap();
                assert_eq!(fixture.everything(), *expected, "{direction:?} {pattern}");
            }
        }

        // The first undo wrote this one, and then the user.
        let mut fixture = with_renamed_case("links-case");
        fixture.run(&["rm", "-q", "--cached", "foo"]);
        fixture.write("edited", "2\n");
        discard_all(&fixture, true);
        fixture.late_program = Some(stand_in(&fixture, "*' restore '*", "exit 1"));
        assert!(has_failed(&go(&fixture, Direction::Undo)));
        fixture.late_program = None;
        fixture.write("foo", "mine");
        let changed = UndoError::RepositoryChanged;
        assert_refused(&fixture, Direction::Undo, &changed, "an edit");
    }

    /// One file that cannot be written or deleted costs only itself.
    #[test]
    fn a_step_goes_on_after_a_file_and_is_finished_by_the_next_one() {
        let (undo, redo) = (Direction::Undo, Direction::Redo);
        let stop = |fixture: &Fixture, direction: Direction| {
            set_writable(fixture, "locked", false);
            // The second one finds all others done.
            let results = [go(fixture, direction), go(fixture, direction)];
            // Else nobody can delete the fixture.
            set_writable(fixture, "locked", true);
            for result in results {
                let is_expected =
                    matches!(&result, Err(OpsError::Disk { path, .. }) if path == "locked/new");
                assert!(is_expected, "{direction:?}: {result:?}");
            }
            fixture.everything()
        };
        for forgets in [true, false] {
            let (fixture, before, after) = with_every_change("links-unwritable", forgets);
            let mut half = stop(&fixture, undo);
            put(&fixture, "locked/new");
            half.files = fixture.everything().files;
            assert_eq!(half, before);
            put_away(&fixture, "locked/new");
            // What is back is not written again.
            set_writable(&fixture, "d", false);
            let result = go(&fixture, undo);
            set_writable(&fixture, "d", true);
            assert!(result.is_ok(), "{result:?}");
            assert_eq!(fixture.everything(), before);
            if forgets {
                continue;
            }

            // It stops before the index moves.
            let mut half = stop(&fixture, redo);
            assert_eq!(half.index, before.index);
            assert!(half.files.remove("locked/new").is_some());
            half.files.remove("staged");
            let mut expected = after.files.clone();
            expected.remove("staged");
            // Only with the index does git bring them back.
            expected.remove("untracked-crlf");
            expected.remove("script");
            half.files.remove("d");
            assert_eq!(half.files, expected);
            go(&fixture, redo).unwrap();
            assert_eq!(fixture.everything(), after);
            go(&fixture, undo).unwrap();
            assert_eq!(fixture.everything(), before);
        }
    }

    /// What the user did to one of the files meanwhile is nowhere else.
    #[test]
    fn a_step_that_stopped_is_not_finished_over_an_edit() {
        let changed = UndoError::RepositoryChanged;
        type Change<'a> = &'a dyn Fn(&Fixture);
        let (undo, redo) = (&[Direction::Undo][..], &[Direction::Redo][..]);
        let both = &[Direction::Undo, Direction::Redo][..];
        let replace = |fixture: &Fixture, old: &str, new: &str| {
            let _ = fs::remove_file(fixture.repo.join(old));
            put(fixture, new);
            fixture.write(new, "mine");
        };
        let edits: [(&str, &[Direction], Change); 9] = [
            ("a file", both, &|fixture| fixture.write("edited", "mine")),
            ("a staged file", both, &|fixture| {
                fixture.write("staged", "mine")
            }),
            ("a file that was gone", both, &|fixture| {
                fixture.write("main", "mine")
            }),
            ("a folder", redo, &|fixture| {
                replace(fixture, "main", "main/mine")
            }),
            ("a forgotten file", undo, &|fixture| {
                fixture.write("forgotten", "mine")
            }),
            ("an untracked file", both, &|fixture| {
                fixture.write("z", "mine")
            }),
            ("a file in a folder", both, &|fixture| {
                replace(fixture, "d", "d/x")
            }),
            ("a file beside it", both, &|fixture| {
                replace(fixture, "gone", "gone/mine")
            }),
            ("a submodule", both, &|fixture| {
                replace(fixture, "sub", "sub/mine")
            }),
        ];
        for (why, directions, edit) in edits {
            for &direction in directions {
                let forgets = direction == Direction::Undo;
                let (fixture, ..) = with_every_change("links-half", forgets);
                if direction == Direction::Redo {
                    go(&fixture, Direction::Undo).unwrap();
                }
                set_writable(&fixture, "locked", false);
                let result = go(&fixture, direction);
                set_writable(&fixture, "locked", true);
                assert!(result.is_err());
                edit(&fixture);
                let why = format!("{direction:?} {why}");
                assert_refused(&fixture, direction, &changed, &why);
            }
        }
    }

    /// Nobody could undo half of a step.
    #[test]
    fn a_step_that_moves_something_is_not_cancelled_and_keeps_its_entry_when_it_fails() {
        let mut fixture = with_deleted("links-late");
        let before = fixture.everything();
        let journal = fs::read(fixture.journal()).unwrap();
        fixture.late_program = Some(stand_in(&fixture, "update-ref*", "exit 1"));
        assert!(has_failed(&go(&fixture, Direction::Undo)));
        fixture.late_program = None;

        // With the last git that only looks: until then nothing has moved.
        let gits = Cell::new(0);
        let undo = |fixture: &Fixture, last: usize| {
            gits.set(0);
            let mut prepare = |git: &mut GitCommand| {
                gits.set(gits.get() + 1);
                if gits.get() == last {
                    let cancel = fixture.cancel.clone();
                    git.on_finished = Some(Box::new(move |_| cancel.cancel()));
                }
            };
            fixture.with_prepared(&mut prepare, |repo| step(repo, Direction::Undo))
        };
        let looks = {
            let other = with_deleted("links-looks");
            undo(&other, 0).unwrap();
            gits.get()
        };
        let cancelled = Err(OpsError::Git(GitError::Cancelled));
        assert_eq!(undo(&fixture, looks), cancelled);
        assert_eq!(fs::read(fixture.journal()).unwrap(), journal);
        assert_eq!(fixture.everything(), before);

        fixture.cancel = CancelToken::new();
        fixture.cancels_late = true;
        assert_eq!(undo(&fixture, 0).unwrap().kind, Kind::DeleteBranch);
        assert!(fixture.cancel.is_cancelled());
        fixture.run(&["rev-parse", "refs/heads/gone", "refs/tags/v1"]);
        assert_eq!(
            fixture.run(&["config", "branch.gone.merge"]),
            "refs/heads/there"
        );
        assert_eq!(fixture.state().redo.len(), 1);
    }
}
