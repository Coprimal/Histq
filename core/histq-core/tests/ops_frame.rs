//! The frame of an operation, with a real git: whatever ends it, and wherever, it is recorded as it should be, and the
//! user's changes are back or their stash is named. Scripts stand in for a git that fails, hangs or is cancelled at a
//! certain point.

mod repository;
#[cfg(unix)]
mod script;

use std::cell::Cell;

use histq_core::ops::OpsError;
use histq_core::ops::frame::{Autostash, journaled};
use histq_core::ops::journal::{Kind, Mode};

use repository::{Fixture, continuing, has_failed, plan, run_all};

/// `other` adds a file and changes `file`. On `main` there are changes of every sort: staged, unstaged and untracked,
/// and an older stash that nobody may touch.
fn with_changes(name: &str) -> Fixture {
    let fixture = Fixture::new(name);
    fixture.write("staged", "1\n");
    fixture.write("edited", "1\n");
    fixture.commit("file", "base\n", "Add");
    fixture.run(&["checkout", "-q", "-b", "other"]);
    fixture.write("added", "x\n");
    fixture.commit("file", "other\n", "Other");
    fixture.run(&["checkout", "-q", "main"]);
    fixture.write("edited", "older\n");
    fixture.run(&["stash", "push", "-q", "-m", "older"]);
    fixture.write("staged", "2\n");
    fixture.run(&["add", "-A"]);
    fixture.write("edited", "2\n");
    fixture.write("untracked", "x\n");
    fixture
}

const CHECKOUT: &[&[&str]] = &[&["checkout", "-q", "other"]];

fn checkout(fixture: &Fixture, body: &[&[&str]]) -> Result<(), OpsError> {
    let plan = plan(Kind::Checkout, "Checkout other", Mode::Carry);
    fixture.with(|repo| {
        let stash = Some(Autostash::WithUntracked);
        journaled(
            repo,
            &plan,
            stash,
            |_| Ok(()),
            |repo, _| run_all(repo, body),
        )
    })
}

#[test]
fn stashed_changes_come_back_after_a_success_and_after_an_error() {
    let fixture = with_changes("frame-back");
    let before = fixture.everything();
    // Nothing is read for an operation that the guard refuses.
    let gits = Cell::new(0);
    let refused = Err(OpsError::UnsafePath("x".into()));
    let result = fixture.with_prepared(&mut |_| gits.set(gits.get() + 1), |repo| {
        let plan = plan(Kind::Checkout, "Checkout", Mode::Carry);
        let stash = Some(Autostash::WithUntracked);
        journaled(repo, &plan, stash, |_| refused.clone(), |_, _| panic!())
    });
    assert_eq!((result, gits.get()), (refused, 0));

    assert!(has_failed(&checkout(
        &fixture,
        &[&["checkout", "-q", "none"]]
    )));
    assert_eq!(fixture.everything(), before);
    assert!(fixture.kinds().is_empty());

    assert_eq!(checkout(&fixture, CHECKOUT), Ok(()));
    let after = fixture.everything();
    assert!(after.head.ends_with("refs/heads/other"));
    assert_eq!(after.stashes, before.stashes);
    let status = " M edited\nM  staged\n?? untracked";
    assert_eq!(fixture.run(&["status", "--porcelain"]), status);
    // The stash is none of the user's.
    assert_eq!(fixture.kinds(), [Kind::Checkout]);

    // Without changes there is no stash, so the older one stays where it is.
    fixture.run(&["reset", "-q", "--hard"]);
    fixture.run(&["clean", "-q", "-f"]);
    assert_eq!(checkout(&fixture, &[&["checkout", "-q", "main"]]), Ok(()));
    let now = fixture.everything();
    assert_eq!(
        (now.stashes, now.files.contains_key("untracked")),
        (before.stashes, false)
    );
}

#[test]
fn changes_that_do_not_fit_stay_in_their_stash() {
    // A conflict, with nothing else to come back.
    let fixture = Fixture::with_conflict("frame-conflict");
    fixture.write("file", "local\n");
    let kept = |fixture: &Fixture, result: Result<(), OpsError>| {
        let top = fixture.run(&["rev-parse", "refs/stash"]);
        assert_eq!(result, Err(OpsError::AutostashKept(Some(top.clone()))));
        top
    };
    let hash = kept(&fixture, checkout(&fixture, CHECKOUT));
    assert_eq!(fixture.run(&["show", &format!("{hash}:file")]), "local");
    assert!(!fixture.run(&["ls-files", "-u"]).is_empty());
    assert_eq!(fixture.kinds(), [Kind::Checkout]);

    // Git refuses what is staged, so the rest comes back, and what was staged is in the stash alone.
    let fixture = Fixture::new("frame-staged");
    let lines = |first: &str, second: &str, last: &str| {
        let rest: String = (3..11).map(|number| format!("{number}\n")).collect();
        format!("{first}\n{second}\n{rest}{last}\n")
    };
    fixture.commit("file", &lines("1", "2", "11"), "Add");
    fixture.run(&["checkout", "-q", "-b", "other"]);
    fixture.commit("file", &lines("other", "2", "11"), "Other");
    fixture.run(&["checkout", "-q", "main"]);
    fixture.write("file", &lines("1", "staged", "11"));
    fixture.run(&["add", "-A"]);
    fixture.write("file", &lines("1", "2", "local"));
    let hash = kept(&fixture, checkout(&fixture, CHECKOUT));
    let staged = fixture.run(&["show", &format!("{hash}^2:file")]);
    assert!(staged.contains("staged"));
    let file = &fixture.everything().files["file"].1;
    assert_eq!(str::from_utf8(file), Ok(&*lines("other", "2", "local")));
    assert_eq!(fixture.run(&["diff", "--cached"]), "");

    // Nothing goes into the middle of a merge, nor where the body could not clean up.
    let fixture = Fixture::with_conflict("frame-merge");
    fixture.write("new", "x");
    kept(&fixture, checkout(&fixture, &[&["merge", "-q", "other"]]));
    assert_eq!(fixture.state().pending.unwrap().operation, "merge");
    assert!(!fixture.repo.join("new").exists());
    fixture.run(&["merge", "--abort"]);
    // They would fit into this one, but its abort would throw them away.
    let clean = with_changes("frame-merge-clean");
    let merge: &[&[&str]] = &[
        &["merge", "-q", "--no-commit", "--no-ff", "other"],
        &["checkout", "-q", "none"],
    ];
    kept(&clean, checkout(&clean, merge));
    assert!(!clean.repo.join("untracked").exists());
    fixture.run(&["stash", "pop", "-q"]);
    let result = fixture.with(|repo| {
        let plan = plan(Kind::Rebase, "Rebase", Mode::Carry);
        journaled(
            repo,
            &plan,
            Some(Autostash::WithUntracked),
            |_| Ok(()),
            |_, stash| Err(OpsError::AutostashKept(stash.map(Into::into))),
        )
    });
    kept(&fixture, result);
    assert!(!fixture.repo.join("new").exists());
}

/// Those are in `MERGE_AUTOSTASH`. What ends the merge puts them back, or into a stash without a word.
#[test]
fn changes_that_git_held_for_a_stopped_merge_are_named_too() {
    let end: &[&[&str]] = &[&["reset", "-q", "--hard"]];
    let end_and_fail: &[&[&str]] = &[&["reset", "-q", "--hard"], &["checkout", "-q", "none"]];
    let go_on: &[&[&str]] = &[&["add", "-A"], &["merge", "--continue"]];
    for (body, is_kept) in [(end, true), (end_and_fail, true), (go_on, false)] {
        let fixture = Fixture::with_conflict("frame-held");
        fixture.commit("kept", "1\n", "Kept");
        fixture.write("kept", "local\n");
        assert!(
            fixture
                .try_run(&["merge", "-q", "--autostash", "other"])
                .is_none()
        );
        fixture.write("file", "both\n");
        let result = fixture.with(|repo| {
            journaled(
                repo,
                &continuing(),
                None,
                |_| Ok(()),
                |repo, _| run_all(repo, body),
            )
        });
        let stash = fixture.try_run(&["rev-parse", "-q", "--verify", "refs/stash"]);
        let expected = stash.map_or(Ok(()), |stash| Err(OpsError::AutostashKept(Some(stash))));
        assert_eq!((result.is_err(), &result), (is_kept, &expected));
        let is_back = fixture.everything().files["kept"].1 == b"local\n";
        assert_eq!(is_back, !is_kept);
    }
}

/// Git stores the changes of now first, and then on top of them those that it held for the merge, which the push ends.
#[test]
fn a_push_that_ends_a_merge_names_the_changes_of_now() {
    for command in ["merge", "rebase"] {
        let fixture = Fixture::with_conflict("frame-two");
        fixture.commit("kept", "1\n", "Kept");
        fixture.write("kept", "older\n");
        fixture.run(&["stash", "push", "-q", "-m", "older"]);
        let older = fixture.everything().stashes;
        fixture.write("kept", "held\n");
        assert!(
            fixture
                .try_run(&[command, "-q", "--autostash", "other"])
                .is_none()
        );
        fixture.write("file", "both\n");
        fixture.run(&["add", "-A"]);
        let has_run = Cell::new(false);
        let result = fixture.with(|repo| {
            journaled(
                repo,
                &continuing(),
                Some(Autostash::WithUntracked),
                |_| Ok(()),
                |_, _| {
                    has_run.set(true);
                    Ok(())
                },
            )
        });
        let stashes = fixture.everything().stashes;
        if command == "rebase" {
            // The push does not end that one, so its stash is the only new one, and goes again.
            assert_eq!((result, has_run.get()), (Ok(()), true));
            assert_eq!(stashes, older);
            assert_eq!(fixture.run(&["show", ":file"]), "both");
            continue;
        }
        assert!(!has_run.get());
        let lines: Vec<_> = stashes.lines().collect();
        assert_eq!((lines.len(), lines[2]), (3, &*older));
        let [held, now] = [0, 1].map(|place| lines[place].split_once(' ').unwrap().0);
        assert_eq!(fixture.run(&["show", &format!("{held}:kept")]), "held");
        assert_eq!(fixture.run(&["show", &format!("{now}:file")]), "both");
        assert_eq!(result, Err(OpsError::AutostashKept(Some(now.into()))));
    }
}

/// The user waits for each git.
#[test]
fn a_simple_operation_starts_no_more_gits_than_before() {
    let fixture = Fixture::with_conflict("frame-gits");
    let gits = Cell::new(0);
    let commit = plan(Kind::Commit, "Commit", Mode::Index);
    let body: &[&[&str]] = &[&["commit", "-q", "--allow-empty", "-m", "x"]];
    let result = fixture.with_prepared(&mut |_| gits.set(gits.get() + 1), |repo| {
        journaled(
            repo,
            &commit,
            None,
            |_| Ok(()),
            |repo, _| run_all(repo, body),
        )
    });
    assert_eq!(result, Ok(()));
    // The files of all operations, HEAD, the branch, the index and the commit; then the first four again.
    assert_eq!((gits.get(), fixture.late_gits.get()), (5, 4));
}

// MARK: - Errors, timeouts and cancels at a certain point

#[cfg(unix)]
mod stopped {
    use std::path::{Path, PathBuf};
    use std::thread;
    use std::time::Duration;

    use histq_core::ops::Repo;
    use histq_core::process::GitError;

    use super::*;
    use crate::repository::git_program;

    #[derive(Clone, Copy, Debug, PartialEq, Eq)]
    enum End {
        Error,
        Timeout,
        Cancel,
    }

    impl End {
        const ALL: [Self; 3] = [Self::Error, Self::Timeout, Self::Cancel];

        fn is(self, result: &Result<(), OpsError>) -> bool {
            match self {
                Self::Error => has_failed(result),
                Self::Timeout => *result == Err(OpsError::Git(GitError::Timeout)),
                Self::Cancel => *result == Err(OpsError::Git(GitError::Cancelled)),
            }
        }
    }

    /// A git that for the arguments `pattern` only runs `script`, in which `"$git"` is the real one.
    fn stand_in(program: &Path, pattern: &str, script: &str) {
        let git = git_program();
        let git = git.display();
        let script = format!(
            r#"git='{git}'
case "$*" in {pattern}) {script};; esac
exec "$git" "$@""#
        );
        script::write(program, &script);
    }

    /// A checkout with an auto-stash. The git for `pattern` runs `script`, then `end` comes.
    fn checkout_until(
        fixture: &mut Fixture,
        pattern: &str,
        script: &str,
        end: End,
    ) -> Result<(), OpsError> {
        let ready = fixture.folder.join("ready");
        let stop = match end {
            End::Error => "exit 1".into(),
            End::Timeout => "exec sleep 60".into(),
            End::Cancel => format!(": > '{}'; exec sleep 60", ready.display()),
        };
        fixture.late_program = Some(git_program());
        fixture.program = fixture.folder.join("git");
        stand_in(&fixture.program, pattern, &format!("{script}; {stop}"));
        let cancel = fixture.cancel.clone();
        if end == End::Cancel {
            thread::spawn(move || {
                while !ready.exists() {
                    thread::sleep(Duration::from_millis(5));
                }
                cancel.cancel();
            });
        }
        let plan = plan(Kind::Checkout, "Checkout other", Mode::Carry);
        fixture.with_prepared(
            &mut |git| {
                if end == End::Timeout {
                    // Long enough for every git that does not hang.
                    git.timeout = Some(Duration::from_secs(4));
                }
            },
            |repo| {
                let stash = Some(Autostash::WithUntracked);
                journaled(
                    repo,
                    &plan,
                    stash,
                    |_| Ok(()),
                    |repo, _| run_all(repo, CHECKOUT),
                )
            },
        )
    }

    fn assert_kept(
        fixture: &Fixture,
        result: &Result<(), OpsError>,
        before: &repository::Everything,
    ) {
        let hash = assert_stashed(fixture, before);
        assert_eq!(*result, Err(OpsError::AutostashKept(Some(hash))));
    }

    /// The changes are in a new stash, and nothing is recorded. Gives the hash.
    fn assert_stashed(fixture: &Fixture, before: &repository::Everything) -> String {
        let after = fixture.everything();
        let (hash, _) = after.stashes.split_once(' ').unwrap();
        assert!(after.stashes.ends_with(&before.stashes) && after.stashes != before.stashes);
        let untracked = fixture.run(&["show", &format!("{hash}^3:untracked")]);
        let staged = fixture.run(&["show", &format!("{hash}^2:staged")]);
        assert_eq!((&*untracked, &*staged), ("x", "2"));
        assert!(fixture.kinds().is_empty());
        hash.into()
    }

    /// A git that cannot tell the newest stash, each time or only the first time.
    fn without_stash_top(fixture: &Fixture, fails_again: bool) -> PathBuf {
        let program = fixture.folder.join("late");
        let failed = fixture.folder.join("failed");
        let failed = failed.display();
        let script = if fails_again {
            "exit 128".into()
        } else {
            format!("[ -e '{failed}' ] || {{ : > '{failed}'; exit 128; }}")
        };
        stand_in(&program, "'rev-parse -q --verify refs/stash'", &script);
        program
    }

    #[test]
    fn a_stash_push_that_stops_changes_nothing_or_names_the_stash() {
        for end in End::ALL {
            let mut fixture = with_changes("frame-push");
            let before = fixture.everything();
            let result = checkout_until(&mut fixture, "'stash push'*", ":", end);
            assert!(end.is(&result), "{end:?}: {result:?}");
            assert_eq!(fixture.everything(), before);

            // It has the changes, but nobody knows whether it was done with the worktree.
            let mut fixture = with_changes("frame-push-done");
            let before = fixture.everything();
            let result = checkout_until(&mut fixture, "'stash push'*", r#""$git" "$@""#, end);
            assert_kept(&fixture, &result, &before);
        }
    }

    #[test]
    fn a_stash_that_git_does_not_name_is_not_kept_secret() {
        // The push fails only after it has stashed the changes.
        for (push_fails, fails_again) in [(false, false), (false, true), (true, true)] {
            let mut fixture = with_changes("frame-unread");
            let before = fixture.everything();
            fixture.late_program = Some(without_stash_top(&fixture, fails_again));
            fixture.program = fixture.folder.join("git");
            let push = format!(r#""$git" "$@"; exit {}"#, i32::from(push_fails));
            stand_in(&fixture.program, "'stash push'*", &push);
            let result = checkout(&fixture, CHECKOUT);
            if fails_again {
                assert_eq!(result, Err(OpsError::AutostashKept(None)));
                assert_stashed(&fixture, &before);
                assert_eq!(fixture.everything().head, before.head);
            } else {
                assert!(fixture.folder.join("failed").exists());
                assert_eq!(result, Ok(()));
                let after = fixture.everything();
                assert!(after.files.contains_key("untracked"));
                assert_eq!(after.stashes, before.stashes);
                assert_eq!(fixture.kinds(), [Kind::Checkout]);
            }
        }

        // Without a push there is nothing to name.
        let mut fixture = with_changes("frame-unread-launch");
        let before = fixture.everything();
        fixture.late_program = Some(without_stash_top(&fixture, true));
        let gits = Cell::new(0);
        let plan = plan(Kind::Checkout, "Checkout other", Mode::Carry);
        let result = fixture.with_prepared(
            &mut |git| {
                gits.set(gits.get() + 1);
                // Behind the files of all operations and the newest stash.
                if gits.get() == 3 {
                    git.program = "/nowhere/git".into();
                }
            },
            |repo| {
                let stash = Some(Autostash::Tracked);
                journaled(repo, &plan, stash, |_| Ok(()), |_, _| panic!())
            },
        );
        let is_right = matches!(result, Err(OpsError::Git(GitError::LaunchFailed(_))));
        assert!(is_right, "{result:?}");
        assert_eq!((gits.get(), fixture.everything()), (3, before));

        // The changes that git held for a merge.
        for body in [
            &[&["reset", "-q", "--hard"][..]][..],
            &[&["reset", "-q", "--hard"], &["checkout", "-q", "none"]],
        ] {
            let mut fixture = Fixture::with_conflict("frame-unread-held");
            fixture.commit("kept", "1\n", "Kept");
            fixture.write("kept", "local\n");
            let merge = fixture.try_run(&["merge", "-q", "--autostash", "other"]);
            assert!(merge.is_none());
            fixture.late_program = Some(without_stash_top(&fixture, true));
            let result = fixture.with(|repo| {
                let body = |repo: &mut Repo, _: Option<&str>| run_all(repo, body);
                journaled(repo, &continuing(), None, |_| Ok(()), body)
            });
            assert_eq!(result, Err(OpsError::AutostashKept(None)));
            assert_eq!(fixture.run(&["show", "stash@{0}:kept"]), "local");
        }
    }

    /// All worktrees share the stashes, so somebody can push one in a terminal at any time.
    #[test]
    fn a_stash_that_comes_while_the_changes_go_back_stays() {
        for comes_first in [false, true] {
            let mut fixture = with_changes("frame-theirs");
            let before = fixture.everything();
            let theirs = fixture.run(&["stash", "create", "theirs"]);
            let late = fixture.folder.join("late");
            let push = format!(r#""$git" stash store -m theirs {theirs}"#);
            let script = if comes_first {
                push
            } else {
                format!(r#""$git" "$@" && exec {push}"#)
            };
            stand_in(&late, "'stash apply'*", &script);
            fixture.late_program = Some(late);
            assert_eq!(checkout(&fixture, CHECKOUT), Ok(()));
            let stashes = format!("{theirs} theirs\n{}", before.stashes);
            assert_eq!(fixture.everything().stashes, stashes);
            let status = " M edited\nM  staged\n?? untracked";
            assert_eq!(fixture.run(&["status", "--porcelain"]), status);
        }
    }

    #[test]
    fn a_body_that_stops_leaves_everything_as_it_was() {
        for end in End::ALL {
            let mut fixture = with_changes("frame-body");
            let before = fixture.everything();
            let result = checkout_until(&mut fixture, "'checkout '*", ":", end);
            assert!(end.is(&result), "{end:?}: {result:?}");
            assert_eq!(fixture.everything(), before);
            assert!(fixture.kinds().is_empty());
        }
    }

    /// Right behind the stash push, before the operation itself.
    #[test]
    fn a_cancel_between_two_gits_brings_the_changes_back() {
        let fixture = with_changes("frame-between");
        let before = fixture.everything();
        let plan = plan(Kind::Checkout, "Checkout other", Mode::Carry);
        let stashed = Cell::new(false);
        let result = fixture.with_prepared(
            &mut |_| {
                // `begin` starts the next git.
                if stashed.get() {
                    fixture.cancel.cancel();
                }
                let stashes = fixture.run(&["stash", "list"]);
                stashed.set(stashes.lines().count() > 1);
            },
            |repo| {
                let stash = Some(Autostash::WithUntracked);
                journaled(
                    repo,
                    &plan,
                    stash,
                    |_| Ok(()),
                    |repo, _| run_all(repo, CHECKOUT),
                )
            },
        );
        assert!(End::Cancel.is(&result), "{result:?}");
        assert!(stashed.get());
        assert_eq!(fixture.everything(), before);
        assert!(fixture.kinds().is_empty());
    }

    #[test]
    fn a_cancelled_git_that_left_a_lock_loses_no_changes() {
        let mut fixture = with_changes("frame-lock");
        let before = fixture.everything();
        let lock = ": > .git/index.lock";
        let result = checkout_until(&mut fixture, "'checkout '*", lock, End::Cancel);
        assert!(fixture.repo.join(".git/index.lock").exists());
        assert_kept(&fixture, &result, &before);
        assert!(fixture.state().pending.is_none());
    }

    #[test]
    fn a_cancelled_operation_that_stopped_halfway_is_known() {
        let mut fixture = Fixture::with_conflict("frame-halfway");
        fixture.write("untracked", "x");
        let before = fixture.run(&["rev-parse", "HEAD"]);
        let merge = r#""$git" merge -q other"#;
        let result = checkout_until(&mut fixture, "'checkout '*", merge, End::Cancel);
        let stash = fixture.run(&["rev-parse", "refs/stash"]);
        assert_eq!(result, Err(OpsError::AutostashKept(Some(stash))));
        let pending = fixture.state().pending.unwrap();
        assert_eq!(pending.operation, "merge");
        assert_eq!(pending.before.head.commit, Some(before));
    }

    #[test]
    fn a_put_back_is_not_cancelled_and_names_the_stash_when_it_fails() {
        for fails in [false, true] {
            let mut fixture = with_changes("frame-after");
            let before = fixture.everything();
            let late = fixture.folder.join("late");
            stand_in(&late, "'stash apply'*", if fails { "exit 1" } else { ":" });
            fixture.late_program = fails.then_some(late);
            let plan = plan(Kind::Checkout, "Checkout other", Mode::Carry);
            let result = fixture.with(|repo| {
                let stash = Some(Autostash::WithUntracked);
                journaled(
                    repo,
                    &plan,
                    stash,
                    |_| Ok(()),
                    |repo, _| {
                        run_all(repo, CHECKOUT)?;
                        fixture.cancel.cancel();
                        Ok(())
                    },
                )
            });
            let after = fixture.everything();
            if fails {
                let (hash, _) = after.stashes.split_once(' ').unwrap();
                assert_eq!(result, Err(OpsError::AutostashKept(Some(hash.into()))));
                assert!(after.stashes.ends_with(&before.stashes));
            } else {
                assert_eq!((result, after.stashes), (Ok(()), before.stashes));
                assert!(after.files.contains_key("untracked"));
            }
            assert_eq!(fixture.kinds(), [Kind::Checkout]);
        }
    }
}
