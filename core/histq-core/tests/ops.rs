//! The operations on the index, commits, branches and tags, with a real git: what each does and records, what it
//! refuses, and that a name or a path is never an option or a pattern.

mod repository;
#[cfg(unix)]
mod script;

use std::cell::{Cell, RefCell};
use std::fs;
use std::path::{MAIN_SEPARATOR, MAIN_SEPARATOR_STR};
use std::sync::{Mutex, MutexGuard, PoisonError};

use histq_core::base::paths::PathRules;
use histq_core::diff::patch_file::PatchFileError;
use histq_core::ops::files::{
    IgnoreFile, Ignored, ignore, ignore_pattern, merge_tool, optimize, resolve, write_conflict,
};
use histq_core::ops::frame::journaled;
use histq_core::ops::history::{
    MergeMode, ResetMode, Step, cherry_pick, fast_forward, is_ancestor, merge, rebase, reset,
    revert, sequencer,
};
use histq_core::ops::index::{Signing, amend, commit, edit_message, stage, unstage};
use histq_core::ops::journal::stash::stashes;
use histq_core::ops::journal::step::{Direction, UndoError, step};
use histq_core::ops::journal::{Entry, Kind, Mode};
use histq_core::ops::patch::{self, Outcome};
use histq_core::ops::rebase_todo::{self, Action, Request, Row, Source, Todo, TodoError};
use histq_core::ops::refs::{
    Changes, Target, checkout, checkout_files, create_branch, create_tag, delete_branch,
    delete_tag, rename_branch,
};
use histq_core::ops::repo_state::{self, Operation as Stopped};
use histq_core::ops::stash::{Applied, apply, drop_stash, push, restore_file};
use histq_core::ops::worktrees::{self, is_worktree_path};
use histq_core::ops::{NameKind, OpsError, Repo, is_valid_name, remotes};
#[cfg(unix)]
use histq_core::process::StopMode;
use histq_core::process::{CancelToken, FailureClass, GitError};
use histq_core::read::submodules::Links;

#[cfg(windows)]
use repository::short_path;
use repository::{Everything, Fixture, has_failed, run_all};

type Operation<'a> = &'a dyn Fn(&mut Repo) -> Result<(), OpsError>;
/// The same for a constant.
type Start = fn(&mut Repo) -> Result<(), OpsError>;

fn owned(paths: &[&str]) -> Vec<String> {
    paths.iter().map(|&path| path.into()).collect()
}

/// The kind, the title and the mode of the last entry.
fn recorded(fixture: &Fixture) -> (Kind, String, Mode) {
    let Entry {
        kind, title, mode, ..
    } = fixture.last();
    (kind, title, mode)
}

fn status(fixture: &Fixture) -> String {
    fixture.run(&["-c", "core.quotePath=false", "status", "--porcelain"])
}

/// Nothing has changed, and nothing is recorded.
fn assert_refused(fixture: &Fixture, expected: &OpsError, operation: Operation) {
    let before = fixture.everything();
    let entries = fixture.kinds().len();
    let result = fixture.with(operation);
    assert_eq!(result.as_ref(), Err(expected));
    assert_eq!(fixture.everything(), before, "{expected:?}");
    assert_eq!(fixture.kinds().len(), entries, "{expected:?}");
}

/// The same for what git refuses.
#[track_caller]
fn assert_fails(fixture: &Fixture, operation: Operation) {
    let before = fixture.everything();
    let entries = fixture.kinds().len();
    let result = fixture.with(operation);
    assert!(has_failed(&result), "{result:?}");
    assert_eq!(fixture.everything(), before);
    assert_eq!(fixture.kinds().len(), entries);
}

fn invalid(what: NameKind, value: &str) -> OpsError {
    let value = value.into();
    OpsError::InvalidName { what, value }
}

fn branch(name: &str) -> Target {
    Target::Branch(name.into())
}

/// `side` adds a file. There are changes of every sort on `main`: staged, unstaged and untracked.
fn with_changes(name: &str) -> Fixture {
    let fixture = Fixture::new(name);
    fixture.write("staged", "1\n");
    fixture.commit("edited", "1\n", "Add");
    fixture.run(&["checkout", "-q", "-b", "side"]);
    fixture.commit("side", "1\n", "Side");
    fixture.run(&["checkout", "-q", "main"]);
    fixture.write("staged", "2\n");
    fixture.run(&["add", "-A"]);
    fixture.write("edited", "2\n");
    fixture.write("untracked", "x\n");
    fixture
}

// MARK: - Stage

#[test]
fn files_are_staged_and_unstaged() {
    let fixture = with_changes("ops-stage");
    fs::remove_file(fixture.repo.join("staged")).unwrap();
    let some = owned(&["staged", "untracked"]);
    assert_eq!(fixture.with(|repo| stage(repo, Some(&some))), Ok(()));
    assert_eq!(status(&fixture), " M edited\nD  staged\nA  untracked");
    let title = "Stage changes".into();
    assert_eq!(recorded(&fixture), (Kind::Stage, title, Mode::Index));

    assert_eq!(fixture.with(|repo| unstage(repo, Some(&some))), Ok(()));
    assert_eq!(status(&fixture), " M edited\n D staged\n?? untracked");
    let title = "Unstage changes".into();
    assert_eq!(recorded(&fixture), (Kind::Unstage, title, Mode::Index));

    assert_eq!(fixture.with(|repo| stage(repo, None)), Ok(()));
    assert_eq!(status(&fixture), "M  edited\nD  staged\nA  untracked");
    let title = "Stage all changes".into();
    assert_eq!(recorded(&fixture), (Kind::Stage, title, Mode::Index));

    assert_eq!(fixture.with(|repo| unstage(repo, None)), Ok(()));
    assert_eq!(status(&fixture), " M edited\n D staged\n?? untracked");
    let title = "Unstage all changes".into();
    assert_eq!(recorded(&fixture), (Kind::Unstage, title, Mode::Index));

    // Git would take an empty list for everything.
    assert_refused(&fixture, &OpsError::NoPaths, &|repo| stage(repo, Some(&[])));
    assert_refused(&fixture, &OpsError::NoPaths, &|repo| {
        unstage(repo, Some(&[]))
    });
    let both = owned(&["edited", "missing"]);
    assert_fails(&fixture, &|repo| stage(repo, Some(&both)));
}

#[test]
fn files_are_staged_and_unstaged_before_the_first_commit() {
    let fixture = Fixture::new("ops-unborn");
    fixture.write("a", "1\n");
    fixture.write("b", "1\n");
    let a = owned(&["a"]);
    assert_eq!(fixture.with(|repo| stage(repo, None)), Ok(()));
    assert_eq!(fixture.with(|repo| unstage(repo, Some(&a))), Ok(()));
    assert_eq!(fixture.run(&["ls-files"]), "b");
    assert_eq!(fixture.with(|repo| unstage(repo, None)), Ok(()));
    assert_eq!(fixture.run(&["ls-files"]), "");
    assert_eq!(fixture.with(|repo| stage(repo, Some(&a))), Ok(()));
    assert_eq!(fixture.run(&["ls-files"]), "a");
}

/// Where a tab is open on a folder, the paths start there, and all means the whole worktree for both.
#[test]
fn paths_start_at_the_folder_of_the_tab() {
    let mut fixture = Fixture::new("ops-folder");
    let folder = fixture.repo.join("folder");
    fs::create_dir(&folder).unwrap();
    fixture.write("folder/file", "1\n");
    fixture.write("file", "1\n");
    let top = std::mem::replace(&mut fixture.repo, folder);
    let file = owned(&["file"]);
    assert_eq!(fixture.with(|repo| stage(repo, Some(&file))), Ok(()));
    let all = |fixture: &Fixture| fixture.run(&["ls-files", "--full-name", ":/"]);
    assert_eq!(all(&fixture), "folder/file");
    assert_eq!(fixture.with(|repo| stage(repo, None)), Ok(()));
    assert_eq!(all(&fixture), "file\nfolder/file");
    assert_eq!(fixture.with(|repo| unstage(repo, None)), Ok(()));
    assert_eq!(all(&fixture), "");
    fixture.repo = top;
}

/// Each name is that file, and not what git could read in it. The last ones cannot be on a Windows disk.
#[test]
fn a_path_is_never_an_option_or_a_pattern() {
    let mut names = vec!["-n", "--all", "a file", "caf\u{E9}", "[ab]", "!x", "#x"];
    if cfg!(unix) {
        names.extend(["*.md", ":(glob)*", "a\nb", "a\tb", "\"x\"", "a\\b"]);
    }
    let fixture = Fixture::new("ops-names");
    // Those that a pattern would take too.
    for other in ["a", "b", "x", "a.md"] {
        fixture.write(other, "1\n");
    }
    names.iter().for_each(|name| fixture.write(name, "1\n"));
    fixture.run(&["add", "-A"]);
    fixture.run(&["commit", "-q", "-m", "Add"]);
    let files = fixture.run(&["ls-files", "-z"]);
    for file in files.split_terminator('\0') {
        fixture.write(file, "2\n");
    }
    let staged = || fixture.run(&["diff", "--cached", "--name-only", "-z"]);
    let changed = || fixture.run(&["diff", "--name-only", "-z"]);
    let all = changed();
    for name in names {
        let paths = owned(&[name]);
        assert_eq!(fixture.with(|repo| stage(repo, Some(&paths))), Ok(()));
        assert_eq!(staged(), format!("{name}\0"));
        assert_eq!(fixture.with(|repo| unstage(repo, Some(&paths))), Ok(()));
        assert_eq!((staged(), changed()), (String::new(), all.clone()));
        let result = fixture.with(|repo| checkout_files(repo, &paths, "HEAD"));
        assert_eq!(result, Ok(()));
        assert_eq!(changed(), all.replacen(&format!("{name}\0"), "", 1));
        fixture.write(name, "2\n");
    }
}

/// More than the command line of any system holds. Git gets such a list in another way, so here too each name is that
/// file. The same files come again and again: on Windows neither a path nor the time for more files is long.
#[test]
fn a_list_of_paths_can_have_any_length() {
    let mut fixture = Fixture::new("ops-long");
    let folder = "folder".repeat(10);
    fs::create_dir(fixture.repo.join(&folder)).unwrap();
    let mut names: Vec<_> = (0..200)
        .map(|number| format!("{folder}/{number}"))
        .collect();
    names.extend(owned(&["[ab].md", "-n", "a file", "caf\u{E9}"]));
    if cfg!(unix) {
        names.extend(owned(&["*.md", ":(glob)*", "a\nb", "\"x\""]));
    }
    names.sort_unstable();
    let paths = vec![names.clone(); 100].concat();
    assert!(paths.iter().map(String::len).sum::<usize>() > 1 << 20);
    names.iter().for_each(|name| fixture.write(name, "1\n"));
    // What a pattern would take too.
    for other in ["a.md", "b"] {
        fixture.write(other, "1\n");
    }
    let listed = |fixture: &Fixture, args: &[&str]| -> Vec<String> {
        let files = fixture.run(args);
        files.split_terminator('\0').map(Into::into).collect()
    };
    let all = ["ls-files", "-z"];
    let untracked = ["ls-files", "-z", "--others"];
    assert_eq!(fixture.with(|repo| stage(repo, Some(&paths))), Ok(()));
    assert_eq!(listed(&fixture, &all), names);
    assert_eq!(listed(&fixture, &untracked), ["a.md", "b"]);
    assert_eq!(fixture.with(|repo| unstage(repo, Some(&paths))), Ok(()));
    assert!(listed(&fixture, &all).is_empty());

    fixture.run(&["add", "-A"]);
    fixture.run(&["commit", "-q", "-m", "Add"]);
    for name in listed(&fixture, &all) {
        fixture.write(&name, "2\n");
    }
    // The guard has to list them too.
    fixture.rules.links = Links::Refuse;
    let result = fixture.with(|repo| checkout_files(repo, &paths, "HEAD"));
    assert_eq!(result, Ok(()));
    let changed = ["diff", "--name-only", "-z"];
    assert_eq!(listed(&fixture, &changed), ["a.md", "b"]);
}

// MARK: - Commits

fn message_of(fixture: &Fixture, revision: &str) -> String {
    fixture.run(&["log", "-1", "--format=%B", revision])
}

#[test]
fn a_commit_has_its_message_as_it_is() {
    let fixture = with_changes("ops-commit");
    let message = "\nCaf\u{E9} \"x\"\r\n\n# No comment\n-m other\n";
    let run =
        |message: &str| fixture.with(|repo| commit(repo, message.as_bytes(), Signing::Default));
    assert_eq!(run(message), Ok(()));
    let kept = "Caf\u{E9} \"x\"\n\n# No comment\n-m other";
    assert_eq!(message_of(&fixture, "HEAD").replace('\r', ""), kept);
    assert_eq!(status(&fixture), " M edited\n?? untracked");
    let title = "Commit \"Caf\u{E9} \"x\"\"".into();
    assert_eq!(recorded(&fixture), (Kind::Commit, title, Mode::Index));

    // Nothing is staged now.
    assert_fails(&fixture, &|repo| commit(repo, b"Nothing", Signing::Default));
    fixture.run(&["add", "-A"]);
    assert_fails(&fixture, &|repo| commit(repo, b"\n", Signing::Default));
}

/// As a menu shows it, in characters as a reader counts them.
#[test]
fn a_long_subject_is_cut_in_the_title() {
    let fixture = Fixture::new("ops-title");
    // A letter with an accent of its own, and a family.
    let letter = "e\u{301}";
    let family = "\u{1F468}\u{200D}\u{1F469}\u{200D}\u{1F467}";
    let cut = format!("{}\u{2026}", letter.repeat(49));
    for (number, (subject, shown)) in [
        ("x".repeat(50), "x".repeat(50)),
        (letter.repeat(50), letter.repeat(50)),
        (letter.repeat(51), cut),
        (family.repeat(50), family.repeat(50)),
        ("\n\r\nLater".into(), String::new()),
    ]
    .into_iter()
    .enumerate()
    {
        fixture.write("file", &number.to_string());
        fixture.run(&["add", "-A"]);
        let message = format!("{subject}\n\nBody");
        let result = fixture.with(|repo| commit(repo, message.as_bytes(), Signing::Default));
        assert_eq!(result, Ok(()));
        assert_eq!(fixture.last().title, format!("Commit \"{shown}\""));
    }
}

#[test]
fn the_last_commit_is_amended() {
    let fixture = with_changes("ops-amend");
    let parent = fixture.run(&["rev-list", "--max-parents=0", "HEAD"]);
    let run = |message: Option<&[u8]>| fixture.with(|repo| amend(repo, message, Signing::Default));
    assert_eq!(run(None), Ok(()));
    assert_eq!(message_of(&fixture, "HEAD"), "Add");
    assert_eq!(fixture.run(&["show", "HEAD:staged"]), "2");
    assert_ne!(fixture.run(&["rev-parse", "HEAD"]), parent);
    let title = "Amend last commit".into();
    assert_eq!(recorded(&fixture), (Kind::Amend, title, Mode::Index));
    assert_eq!(run(Some(b"Other\n\n# Kept")), Ok(()));
    assert_eq!(message_of(&fixture, "HEAD"), "Other\n\n# Kept");
    // An empty one is not the old one.
    assert_fails(&fixture, &|repo| amend(repo, Some(b""), Signing::Default));

    let unborn = Fixture::new("ops-amend-unborn");
    let result = unborn.with(|repo| amend(repo, None, Signing::Default));
    assert!(has_failed(&result) && unborn.kinds().is_empty());
}

#[test]
fn only_the_message_of_the_last_commit_is_edited() {
    let fixture = with_changes("ops-edit");
    fixture.run(&["stash", "push", "-q", "-u"]);
    let author = "--author=\u{17D}ofie <z@histq.invalid>";
    let date = "--date=2001-02-03T04:05:06+0700";
    fixture.commit("main", "1\n", "Main");
    fixture.run(&["merge", "-q", "--no-ff", "-m", "Merge", "side"]);
    fixture.run(&[
        "commit",
        "-q",
        "--amend",
        "--no-edit",
        "--reset-author",
        date,
    ]);
    fixture.run(&["commit", "-q", "--amend", "--no-edit", author, date]);
    fixture.run(&["stash", "pop", "-q", "--index"]);
    // Neither how names are shown nor stored may change them.
    fixture.run(&["config", "i18n.logOutputEncoding", "ISO-8859-2"]);
    fixture.run(&["config", "i18n.commitEncoding", "ISO-8859-2"]);
    let log = |format: &str| {
        let format = format!("--format={format}");
        fixture.run(&["log", "-1", "--encoding=UTF-8", "--date=iso", &format])
    };
    let kept = || log("%T %P %an %ae %ad");
    let (before, all) = (kept(), fixture.everything());
    assert!(before.contains("\u{17D}ofie") && before.contains("04:05:06 +0700"));
    let head = fixture.run(&["rev-parse", "HEAD"]);
    let edit =
        |message: &[u8]| fixture.with(|repo| edit_message(repo, &head, message, Signing::Default));
    assert_eq!(edit("Edited\n\n# Gi\u{1EEF}".as_bytes()), Ok(()));
    assert_eq!(kept(), before);
    assert_eq!(log("%B"), "Edited\n\n# Gi\u{1EEF}");
    let after = fixture.everything();
    assert_eq!((&after.index, &after.files), (&all.index, &all.files));
    let title = "Edit message of \"Edited\"".into();
    assert_eq!(recorded(&fixture), (Kind::Amend, title, Mode::Index));
    let reflog = fixture.run(&["reflog", "-1", "--format=%gs"]);
    assert_eq!(reflog, "commit (amend): Edited");

    // The commit of before is not the last one any more.
    assert_fails(&fixture, &|repo| {
        edit_message(repo, &head, b"Again", Signing::Default)
    });
    let blank = OpsError::Unsupported("an empty commit message".into());
    assert_refused(&fixture, &blank, &|repo| {
        edit_message(repo, &head, b" \n\t\n", Signing::Default)
    });
    for revision in ["HEAD", "-x", "", &head[..3]] {
        let expected = invalid(NameKind::ObjectId, revision);
        assert_refused(&fixture, &expected, &|repo| {
            edit_message(repo, revision, b"x", Signing::Default)
        });
    }
}

/// The apps give all messages in UTF-8.
#[test]
fn a_message_stays_as_it_is_with_another_encoding() {
    let fixture = with_changes("ops-encoding");
    fixture.run(&["config", "i18n.commitEncoding", "ISO-8859-2"]);
    let text = || fixture.run(&["log", "-1", "--encoding=UTF-8", "--format=%an %B"]);
    let author = "--author=\u{17D}ofie <z@histq.invalid>";
    let message = "Gi\u{1EEF}".as_bytes();
    let result = fixture.with(|repo| commit(repo, message, Signing::Default));
    assert_eq!((result, text()), (Ok(()), "Ada Gi\u{1EEF}".into()));
    let config = "i18n.commitEncoding=UTF-8";
    let amended = ["-c", config, "commit", "-q", "--amend", "--no-edit", author];
    fixture.run(&amended);
    for message in [Some(message), None] {
        let result = fixture.with(|repo| amend(repo, message, Signing::Default));
        assert_eq!((result, text()), (Ok(()), "\u{17D}ofie Gi\u{1EEF}".into()));
    }
}

/// A program that refuses to sign stands in for GPG, so a commit that asks for a signature fails.
#[cfg(unix)]
#[test]
fn a_commit_is_signed_as_the_caller_says() {
    let fixture = with_changes("ops-sign");
    let program = fixture.folder.join("gpg");
    script::write(&program, "exit 1");
    fixture.run(&["config", "gpg.program", program.to_str().unwrap()]);
    fixture.run(&["config", "user.signingKey", "x"]);
    let head = || fixture.run(&["rev-parse", "HEAD"]);
    for by_config in ["false", "true"] {
        fixture.run(&["config", "commit.gpgSign", by_config]);
        for (signing, is_signed) in [
            (Signing::Default, by_config == "true"),
            (Signing::Sign, true),
            (Signing::NoSign, false),
        ] {
            fixture.write("staged", &format!("{by_config} {signing:?}"));
            fixture.run(&["add", "-A"]);
            let of_now = head();
            let results = [
                fixture.with(|repo| edit_message(repo, &of_now, b"Edited", signing)),
                fixture.with(|repo| amend(repo, None, signing)),
                fixture.with(|repo| commit(repo, b"x", signing)),
            ];
            // The commit has nothing to do after an amend that worked.
            assert_eq!(results[0].is_err(), is_signed, "{by_config} {signing:?}");
            assert_eq!(results[1].is_err(), is_signed, "{by_config} {signing:?}");
            assert!(results[2].is_err());
            assert_eq!(head() == of_now, is_signed);
            fixture.write("staged", &format!("{by_config} {signing:?} 2"));
            fixture.run(&["add", "-A"]);
            let result = fixture.with(|repo| commit(repo, b"x", signing));
            assert_eq!(result.is_err(), is_signed, "{by_config} {signing:?}");
        }
    }
}

/// A commit runs the hooks, but another message alone does not.
#[cfg(unix)]
#[test]
fn hooks_run_for_commits() {
    let fixture = with_changes("ops-hooks");
    let hooks = fixture.repo.join(".git/hooks");
    fs::create_dir_all(&hooks).unwrap();
    script::write(&hooks.join("commit-msg"), "echo no >&2; exit 1");
    assert_fails(&fixture, &|repo| commit(repo, b"x", Signing::Default));
    assert_fails(&fixture, &|repo| amend(repo, None, Signing::Default));
    let head = fixture.run(&["rev-parse", "HEAD"]);
    let result = fixture.with(|repo| edit_message(repo, &head, b"x", Signing::Default));
    assert_eq!(result, Ok(()));
}

/// The commit is the end of the merge, so its undo goes back to before the merge.
#[test]
fn a_commit_ends_a_merge_that_stopped() {
    let fixture = Fixture::with_conflict("ops-merge");
    let before = fixture.everything();
    let merge = repository::plan(Kind::Merge, "Merge other", Mode::Carry);
    let result = fixture.with(|repo| {
        let body: &[&[&str]] = &[&["merge", "-q", "other"]];
        journaled(
            repo,
            &merge,
            None,
            |_| Ok(()),
            |repo, _| run_all(repo, body),
        )
    });
    assert!(has_failed(&result) && fixture.kinds().is_empty());
    fixture.write("file", "both\n");
    assert_eq!(fixture.with(|repo| stage(repo, None)), Ok(()));
    let result = fixture.with(|repo| commit(repo, b"Both", Signing::Default));
    assert_eq!(result, Ok(()));
    assert_eq!(fixture.run(&["show", "-s", "--format=%P"]).len(), 81);
    fixture.with(|repo| step(repo, Direction::Undo)).unwrap();
    assert_eq!(fixture.everything(), before);
}

/// Git puts the changes back that it stashed for a merge, and could follow a renamed folder then.
#[cfg(unix)]
#[test]
fn a_commit_can_be_told_to_follow_no_renamed_folder() {
    let mut fixture = with_changes("ops-renames");
    let (program, log) = (fixture.folder.join("git"), fixture.folder.join("log"));
    let git = repository::git_program();
    let text = format!(
        "echo \"$*\" >> '{}'; exec '{}' \"$@\"",
        log.display(),
        git.display()
    );
    script::write(&program, &text);
    fixture.program = program;
    let mut run = |follows| {
        fixture.rules.directory_renames = follows;
        let _ = fs::remove_file(&log);
        fixture
            .with(|repo| {
                commit(repo, b"x", Signing::Default)?;
                amend(repo, None, Signing::Default)
            })
            .unwrap();
        fixture.write("staged", "3\n");
        fixture.run(&["add", "-A"]);
        let log = fs::read_to_string(&log).unwrap();
        ["commit --file=-", "commit --amend --no-edit"].map(|git| {
            let line = log.lines().find(|line| line.ends_with(git)).unwrap();
            line.contains("-c merge.directoryRenames=false commit")
        })
    };
    assert_eq!((run(true), run(false)), ([false; 2], [true; 2]));
}

// MARK: - Checkouts

#[test]
fn a_checkout_goes_to_a_branch_or_a_commit() {
    let fixture = with_changes("ops-checkout");
    let changes = status(&fixture);
    // A file of the same name is not meant, and a tag neither.
    fixture.run(&["branch", "edited", "side"]);
    fixture.run(&["tag", "side", "main"]);
    fixture.run(&["update-ref", "refs/remotes/origin/topic", "refs/heads/side"]);
    fixture.run(&["config", "remote.origin.url", "nowhere"]);
    fixture.run(&[
        "config",
        "remote.origin.fetch",
        "+refs/heads/*:refs/remotes/origin/*",
    ]);
    let side = fixture.run(&["rev-parse", "refs/heads/side"]);
    let short = &side[..7];
    let tracking = Target::Tracking {
        branch: "origin/topic".into(),
        name: "topic".into(),
    };
    let commit = |revision: &str| Target::Commit(revision.into());
    for (target, title, head, on) in [
        (branch("edited"), "edited", "side", Some("edited")),
        (branch("main"), "main", "main", Some("main")),
        (branch("side"), "side", "side", Some("side")),
        (branch("main"), "main", "main", Some("main")),
        (tracking, "topic", "side", Some("topic")),
        (commit("main"), "main", "main", None),
        (commit(&side), short, "side", None),
        (
            commit("refs/heads/side~1"),
            "refs/heads/side~1",
            "main",
            None,
        ),
    ] {
        let result = fixture.with(|repo| checkout(repo, &target, Changes::Carry));
        assert_eq!(result, Ok(()), "{target:?}");
        let head = fixture.run(&["rev-parse", &format!("refs/heads/{head}")]);
        assert_eq!(fixture.run(&["rev-parse", "HEAD"]), head, "{target:?}");
        let now = fixture.try_run(&["symbolic-ref", "-q", "--short", "HEAD"]);
        assert_eq!(
            now.as_deref(),
            on.map(|name| if name == "side" { "heads/side" } else { name })
        );
        assert_eq!(status(&fixture), changes, "{target:?}");
        let title = format!("Checkout {title}");
        assert_eq!(recorded(&fixture), (Kind::Checkout, title, Mode::Carry));
    }
    let upstream = ["rev-parse", "--abbrev-ref", "topic@{upstream}"];
    assert_eq!(fixture.run(&upstream), "origin/topic");
    // The undo of the new branch takes it away.
    assert!(
        fixture.state().undo[4]
            .after
            .refs
            .iter()
            .any(|one| one.name == "refs/heads/topic")
    );

    for name in ["-", "-f", "--detach", "HEAD", "@{-1}", "a..b", ""] {
        assert_refused(&fixture, &invalid(NameKind::Branch, name), &|repo| {
            checkout(repo, &branch(name), Changes::Carry)
        });
    }
    let taken = Target::Tracking {
        branch: "origin/topic".into(),
        name: "side".into(),
    };
    // Without such a branch, the changed file of that name is not meant: git would throw its changes away.
    for target in [
        branch("none"),
        branch("staged"),
        commit("staged"),
        commit("--orphan"),
        commit("none"),
        taken,
    ] {
        assert_fails(&fixture, &|repo| checkout(repo, &target, Changes::Carry));
        assert_fails(&fixture, &|repo| checkout(repo, &target, Changes::Stash));
    }
}

#[test]
fn a_checkout_works_before_the_first_commit() {
    let fixture = Fixture::with_conflict("ops-checkout-unborn");
    fixture.run(&["checkout", "-q", "--orphan", "new"]);
    fixture.run(&["rm", "-q", "-r", "-f", "."]);
    fixture.write("untracked", "x\n");
    let result = fixture.with(|repo| checkout(repo, &branch("other"), Changes::Carry));
    assert_eq!(result, Ok(()));
    let files = fixture.everything().files;
    assert_eq!(files["file"].1, b"other\n");
    assert!(files.contains_key("untracked"));
}

#[test]
fn a_checkout_takes_care_of_the_changes() {
    // Those that do not fit: git refuses, or they stay in a stash that is named.
    let fixture = Fixture::with_conflict("ops-carry");
    fixture.write("file", "local\n");
    let run = |changes| fixture.with(|repo| checkout(repo, &branch("other"), changes));
    for changes in [Changes::None, Changes::Carry] {
        assert_fails(&fixture, &|repo| checkout(repo, &branch("other"), changes));
    }
    let result = run(Changes::Stash);
    let stash = fixture.run(&["rev-parse", "refs/stash"]);
    assert_eq!(result, Err(OpsError::AutostashKept(Some(stash.clone()))));
    assert_eq!(fixture.run(&["show", &format!("{stash}:file")]), "local");
    assert_eq!(fixture.run(&["symbolic-ref", "--short", "HEAD"]), "other");
    assert_eq!(fixture.kinds(), [Kind::Checkout]);

    // Those that do.
    let fixture = with_changes("ops-stash");
    let changes = status(&fixture);
    let result = fixture.with(|repo| checkout(repo, &branch("side"), Changes::Stash));
    assert_eq!((result, status(&fixture)), (Ok(()), changes));
    assert_eq!(fixture.run(&["stash", "list"]), "");
    // An untracked file in the way goes into the stash too.
    let fixture = with_changes("ops-in-the-way");
    fixture.write("side", "local\n");
    assert_fails(&fixture, &|repo| {
        checkout(repo, &branch("side"), Changes::Carry)
    });
    let result = fixture.with(|repo| checkout(repo, &branch("side"), Changes::Stash));
    let stash = fixture.run(&["rev-parse", "refs/stash"]);
    assert_eq!(result, Err(OpsError::AutostashKept(Some(stash.clone()))));
    assert_eq!(fixture.run(&["show", &format!("{stash}^3:side")]), "local");
}

/// The changes are in the worktree then, or in a stash that the error names.
#[test]
fn a_checkout_cancelled_at_any_git_loses_nothing() {
    let (mut stopped, mut finished) = (0, 0);
    for last in 1.. {
        let fixture = with_changes("ops-cancel");
        let (before, changes) = (fixture.everything(), status(&fixture));
        let gits = Cell::new(0);
        let mut prepare = |_: &mut _| {
            gits.set(gits.get() + 1);
            if gits.get() == last {
                fixture.cancel.cancel();
            }
        };
        let result = fixture.with_prepared(&mut prepare, |repo| {
            checkout(repo, &branch("side"), Changes::Stash)
        });
        match result {
            Ok(()) => {
                assert_eq!(status(&fixture), changes, "{last}");
                assert_eq!(fixture.run(&["stash", "list"]), "", "{last}");
                assert!(fixture.everything().head.ends_with("refs/heads/side"));
                finished += 1;
            }
            Err(OpsError::AutostashKept(Some(stash))) => {
                for (file, text) in [(":staged", "2"), (":edited", "2"), ("^3:untracked", "x")] {
                    assert_eq!(fixture.run(&["show", &format!("{stash}{file}")]), text);
                }
            }
            Err(error) => {
                assert_eq!(error, histq_core::process::GitError::Cancelled.into());
                assert_eq!(fixture.everything(), before, "{last}");
                assert!(fixture.kinds().is_empty(), "{last}");
                stopped += 1;
            }
        }
        if gits.get() < last {
            break;
        }
    }
    assert!(stopped > 5 && finished > 0, "{stopped} {finished}");
}

/// As when a large file cannot be downloaded. The files of both branches are mixed then, and the changes of the user on
/// top of them could not be told apart any more.
#[test]
fn a_checkout_that_stops_halfway_names_the_stash() {
    for stays in [false, true] {
        let fixture = with_changes("ops-halfway");
        fixture.run(&["stash", "push", "-q", "-u"]);
        fixture.run(&["checkout", "-q", "side"]);
        fixture.write("a", "side\n");
        fixture.commit("m", "side\n", "Middle");
        fixture.commit("z", "side\n", "Last");
        fixture.run(&["checkout", "-q", "main"]);
        fixture.run(&["stash", "pop", "-q", "--index"]);
        if stays {
            // These stay when all else is stashed.
            fixture.run(&["init", "-q", "nested"]);
            fixture.write(".gitignore", "ignored\n");
            fixture.write("ignored", "x\n");
        }
        let changes = status(&fixture);
        fixture.run(&["config", "filter.broken.smudge", "exit 1"]);
        fixture.run(&["config", "filter.broken.required", "true"]);
        let attributes = fixture.repo.join(".git/info/attributes");
        fs::create_dir_all(attributes.parent().unwrap()).unwrap();
        fs::write(&attributes, "z filter=broken\n").unwrap();
        let run = |target: &str| {
            let target = branch(target);
            fixture.with(|repo| checkout(repo, &target, Changes::Stash))
        };

        // One that did not begin leaves the files alone, so the changes come back. Without the changed `.gitignore`
        // git lists a file that it ignored before.
        let result = run("none");
        assert!(has_failed(&result), "{result:?}");
        assert_eq!(status(&fixture), changes);
        assert_eq!(fixture.run(&["stash", "list"]), "");

        let result = run("side");
        let stash = fixture.run(&["rev-parse", "refs/stash"]);
        assert_eq!(result, Err(OpsError::AutostashKept(Some(stash.clone()))));
        for (file, text) in [(":staged", "2"), (":edited", "2"), ("^3:untracked", "x")] {
            assert_eq!(fixture.run(&["show", &format!("{stash}{file}")]), text);
        }
        assert!(!fixture.repo.join("untracked").exists());
    }
}

#[test]
fn files_of_a_revision_replace_those_of_now() {
    let fixture = Fixture::with_conflict("ops-files");
    fixture.commit("gone", "1\n", "Gone");
    fixture.run(&["rm", "-q", "gone"]);
    fixture.run(&["commit", "-q", "-m", "Remove"]);
    fixture.write("file", "staged\n");
    fixture.run(&["add", "-A"]);
    fixture.write("file", "local\n");
    let run = |paths: &[&str], revision: &str| {
        fixture.with(|repo| checkout_files(repo, &owned(paths), revision))
    };
    assert_eq!(run(&["file", "gone"], "HEAD~1"), Ok(()));
    assert_eq!(status(&fixture), "A  gone");
    // The branch, and not the tag. All in the folder of the tab.
    fixture.run(&["tag", "other", "main"]);
    assert_eq!(run(&["."], "other"), Ok(()));
    assert_eq!(fixture.run(&["show", ":file"]), "other");
    assert_eq!(fixture.everything().files["file"].1, b"other\n");
    assert_eq!(fixture.run(&["symbolic-ref", "--short", "HEAD"]), "main");
    assert!(fixture.kinds().is_empty());

    assert_refused(&fixture, &OpsError::NoPaths, &|repo| {
        checkout_files(repo, &[], "HEAD")
    });
    fixture.run(&["checkout", "-q", "-f", "other", "--"]);
    fixture.write("file", "local\n");
    let file = owned(&["file"]);
    // There is a branch before this one.
    for revision in ["-", "@{-1}", "@{-1}~1"] {
        let expected = OpsError::Unsupported(revision.into());
        assert_refused(&fixture, &expected, &|repo| {
            checkout_files(repo, &file, revision)
        });
    }
    for revision in ["none", "--detach", ""] {
        assert_fails(&fixture, &|repo| checkout_files(repo, &file, revision));
    }
    let both = owned(&["file", "none"]);
    assert_fails(&fixture, &|repo| checkout_files(repo, &both, "HEAD"));
}

// MARK: - Branches and tags

const BAD_NAMES: [&str; 6] = ["-", "-f", "a b", "a..b", "a.lock", ""];

#[test]
fn branches_are_created_renamed_and_deleted() {
    let fixture = with_changes("ops-branches");
    let of = |name: &str| fixture.try_run(&["rev-parse", "-q", "--verify", name]);
    let (main, side) = (of("refs/heads/main"), of("refs/heads/side"));
    let create =
        |name: &str, checks_out| fixture.with(|repo| create_branch(repo, name, "side", checks_out));
    assert_eq!(create("topic", false), Ok(()));
    assert_eq!((of("refs/heads/topic"), of("HEAD")), (side.clone(), main));
    let title = || "Create branch topic".into();
    let kind = Kind::CreateBranch;
    assert_eq!(recorded(&fixture), (kind, title(), Mode::Index));
    let changes = status(&fixture);
    assert_eq!(create("a/b", true), Ok(()));
    assert_eq!((of("HEAD"), status(&fixture)), (side.clone(), changes));
    let title = "Create branch a/b".into();
    assert_eq!(recorded(&fixture), (kind, title, Mode::Carry));
    for checks_out in [false, true] {
        assert_fails(&fixture, &|repo| {
            create_branch(repo, "main", "side", checks_out)
        });
        for from in ["none", "--force"] {
            assert_fails(&fixture, &|repo| {
                create_branch(repo, "new", from, checks_out)
            });
        }
    }

    let rename = |old: &str, new: &str| fixture.with(|repo| rename_branch(repo, old, new));
    assert_eq!(rename("topic", "renamed"), Ok(()));
    assert_eq!(
        (of("refs/heads/topic"), of("refs/heads/renamed")),
        (None, side)
    );
    let title = "Rename branch topic to renamed".into();
    assert_eq!(recorded(&fixture), (Kind::RenameBranch, title, Mode::Index));
    assert_fails(&fixture, &|repo| rename_branch(repo, "renamed", "main"));

    fixture.run(&["checkout", "-q", "main"]);
    // It has a commit that is nowhere else once the others are gone.
    for name in ["a/b", "side"] {
        fixture.run(&["branch", "-q", "-D", name]);
    }
    assert_fails(&fixture, &|repo| delete_branch(repo, "renamed", false));
    let delete = |name: &str, force| fixture.with(|repo| delete_branch(repo, name, force));
    assert_eq!(delete("renamed", true), Ok(()));
    assert_eq!(of("refs/heads/renamed"), None);
    let title = "Delete branch renamed".into();
    assert_eq!(recorded(&fixture), (Kind::DeleteBranch, title, Mode::Index));
    fixture.run(&["branch", "merged"]);
    assert_eq!(delete("merged", false), Ok(()));
    for force in [false, true] {
        assert_fails(&fixture, &|repo| delete_branch(repo, "main", force));
    }

    for name in BAD_NAMES.into_iter().chain(["HEAD"]) {
        let expected = invalid(NameKind::Branch, name);
        let operations: [Operation; 6] = [
            &|repo| create_branch(repo, name, "main", false),
            &|repo| create_branch(repo, name, "main", true),
            &|repo| rename_branch(repo, name, "new"),
            &|repo| rename_branch(repo, "main", name),
            &|repo| delete_branch(repo, name, false),
            &|repo| delete_branch(repo, name, true),
        ];
        for operation in operations {
            assert_refused(&fixture, &expected, operation);
        }
    }
}

#[test]
fn tags_are_created_and_deleted() {
    let fixture = with_changes("ops-tags");
    let create = |name: &str, message: Option<&[u8]>| {
        fixture.with(|repo| create_tag(repo, name, "side", message))
    };
    let kind_of = |name: &str| fixture.run(&["cat-file", "-t", &format!("refs/tags/{name}")]);
    assert_eq!(create("v1", None), Ok(()));
    assert_eq!(kind_of("v1"), "commit");
    let title = "Create tag v1".into();
    assert_eq!(recorded(&fixture), (Kind::CreateTag, title, Mode::Index));
    assert_eq!(create("v2", Some(b"Two\n\n# Gone\n-f")), Ok(()));
    assert_eq!(kind_of("v2"), "tag");
    let text = fixture.run(&["for-each-ref", "--format=%(contents)", "refs/tags/v2"]);
    // Git takes such a line for a comment here, but not in a commit.
    assert_eq!(text, "Two\n\n-f");
    let side = fixture.run(&["rev-parse", "side"]);
    for name in ["v1^{}", "v2^{}"] {
        assert_eq!(fixture.run(&["rev-parse", name]), side);
    }
    assert_fails(&fixture, &|repo| create_tag(repo, "v1", "main", None));
    for at in ["none", "--force"] {
        assert_fails(&fixture, &|repo| create_tag(repo, "v3", at, None));
    }

    assert_eq!(fixture.with(|repo| delete_tag(repo, "v1")), Ok(()));
    assert_eq!(fixture.run(&["tag"]), "v2");
    let title = "Delete tag v1".into();
    assert_eq!(recorded(&fixture), (Kind::DeleteTag, title, Mode::Index));
    assert_fails(&fixture, &|repo| delete_tag(repo, "v1"));
    for name in BAD_NAMES {
        let expected = invalid(NameKind::Tag, name);
        assert_refused(&fixture, &expected, &|repo| {
            create_tag(repo, name, "main", None)
        });
        assert_refused(&fixture, &expected, &|repo| delete_tag(repo, name));
    }
}

/// With `tag.gpgSign` git wants a message for a plain tag. An editor would leave the operation hanging.
#[cfg(unix)]
#[test]
fn a_plain_tag_opens_no_editor() {
    let fixture = with_changes("ops-tag-editor");
    let (editor, opened) = (fixture.folder.join("editor"), fixture.folder.join("opened"));
    script::write(&editor, &format!("touch '{}'", opened.display()));
    fixture.run(&["config", "tag.gpgSign", "true"]);
    fixture.run(&["config", "core.editor", editor.to_str().unwrap()]);
    // The fixture's own editor would come first.
    let mut prepare = |git: &mut histq_core::process::GitCommand| {
        let variables = &mut git.env;
        variables.retain(|(name, _)| name != "GIT_EDITOR");
    };
    let result = fixture.with_prepared(&mut prepare, |repo| create_tag(repo, "v1", "main", None));
    assert!(has_failed(&result), "{result:?}");
    assert!(!opened.exists());
}

#[test]
fn names_are_checked_as_git_does() {
    let fixture = Fixture::new("ops-names-of-refs");
    let is_ref = |name: &str| fixture.try_run(&["check-ref-format", name]).is_some();
    let names = [
        "main",
        "a/b",
        "caf\u{E9}",
        "a.b",
        "a@b",
        "@",
        "a-",
        "HEAD",
        "HEAD/a",
        "-",
        "-a",
        "",
        ".a",
        "a.",
        "a/",
        "/a",
        "a//b",
        "a/.b",
        "a..b",
        "a.lock",
        "a.lock/b",
        "a b",
        "a~b",
        "a^b",
        "a:b",
        "a?",
        "a*",
        "a[b",
        "a\\b",
        "a@{b",
        "a\u{7F}",
        "a\nb",
        "a\tb",
    ];
    for name in names {
        let is_free = !name.starts_with('-');
        let is_branch = is_free && name != "HEAD" && is_ref(&format!("refs/heads/{name}"));
        assert_eq!(is_valid_name(NameKind::Branch, name), is_branch, "{name:?}");
        let is_tag = is_free && is_ref(&format!("refs/tags/{name}"));
        assert_eq!(is_valid_name(NameKind::Tag, name), is_tag, "{name:?}");
    }
    for (name, is_valid) in [
        ("origin", true),
        ("a.b_c-1", true),
        ("-a", false),
        ("a/b", false),
        ("a b", false),
        ("caf\u{E9}", false),
        ("..", false),
        ("a.lock", false),
        ("", false),
    ] {
        assert_eq!(is_valid_name(NameKind::Remote, name), is_valid, "{name:?}");
    }
}

// MARK: - Merge, cherry-pick, revert and reset

fn head(fixture: &Fixture) -> String {
    fixture.run(&["rev-parse", "HEAD"])
}

/// What git is in the middle of.
fn stopped(fixture: &Fixture) -> Option<Stopped> {
    let state = fixture.with(|repo| {
        let folder = repo.folder;
        repo.without_cancel(|gits| repo_state::operation(gits, folder))
    });
    state.unwrap()
}

fn has_class<T>(result: &Result<T, OpsError>, expected: FailureClass) -> bool {
    matches!(result, Err(OpsError::Git(GitError::Failed { class, .. })) if *class == expected)
}

/// Nothing is recorded yet of an operation that `operation` starts and that stops on a conflict.
fn stop(fixture: &Fixture, operation: Operation) {
    let entries = fixture.kinds().len();
    let result = fixture.with(operation);
    assert!(has_class(&result, FailureClass::Conflict), "{result:?}");
    assert_eq!(fixture.kinds().len(), entries);
}

fn go_on(fixture: &Fixture, operation: Stopped, step: Step) -> Result<(), OpsError> {
    fixture.with(|repo| sequencer(repo, Some(operation), step))
}

/// `main` and `other` each have a commit of their own, which fit.
fn with_branches(name: &str) -> Fixture {
    let fixture = Fixture::new(name);
    fixture.commit("file", "1\n", "Add");
    fixture.run(&["checkout", "-q", "-b", "other"]);
    fixture.commit("other", "1\n", "Other");
    fixture.run(&["checkout", "-q", "main"]);
    fixture.commit("main", "1\n", "Main");
    fixture
}

#[test]
fn an_ancestor_is_told_from_other_commits() {
    let fixture = with_branches("ops-ancestor");
    let before = fixture.everything();
    let run = |ancestor: &str, descendant: &str| {
        fixture.with(|repo| is_ancestor(&mut repo.gits, ancestor, descendant))
    };
    for (ancestor, descendant, expected) in [
        ("main~1", "main", true),
        ("main", "HEAD", true),
        ("main", "main~1", false),
        ("main", "other", false),
    ] {
        assert_eq!(run(ancestor, descendant), Ok(expected), "{ancestor}");
    }
    for (ancestor, descendant) in [("nothing", "main"), ("main", "nothing"), ("--all", "main")] {
        let result = run(ancestor, descendant);
        assert!(has_failed(&result), "{result:?}");
    }
    assert_eq!(fixture.everything(), before);
    assert!(fixture.kinds().is_empty());
}

#[test]
fn a_merge_ends_as_its_mode_says() {
    let fixture = with_branches("ops-merge-modes");
    let run = |revision: &str, mode| fixture.with(|repo| merge(repo, revision, mode, None));
    let only = Some(MergeMode::FastForwardOnly);
    let result = run("other", only);
    assert!(
        has_class(&result, FailureClass::NonFastForward),
        "{result:?}"
    );
    // The config says what goes without a mode.
    fixture.run(&["config", "merge.ff", "only"]);
    assert!(has_failed(&run("other", None)));
    fixture.run(&["config", "--unset", "merge.ff"]);
    assert_eq!(run("other", None), Ok(()));
    // Git leaves this out for `main`.
    assert_eq!(
        message_of(&fixture, "HEAD"),
        "Merge branch 'other' into main"
    );
    let title = "Merge other".into();
    assert_eq!(recorded(&fixture), (Kind::Merge, title, Mode::Carry));
    assert_eq!(fixture.kinds().len(), 1);

    fixture.run(&["checkout", "-q", "-b", "next"]);
    fixture.run(&["checkout", "-q", "other"]);
    let parents = |fixture: &Fixture| fixture.run(&["show", "-s", "--format=%P"]);
    let next = fixture.run(&["rev-parse", "next"]);
    assert_eq!(run(&next, Some(MergeMode::NoFastForward)), Ok(()));
    assert_eq!(parents(&fixture).split(' ').next_back(), Some(&*next));
    assert_eq!(fixture.last().title, format!("Merge {}", &next[..7]));
    for mode in [only, Some(MergeMode::FastForward), None] {
        fixture.run(&["reset", "-q", "--hard", "HEAD^1"]);
        assert_eq!(run("next", mode), Ok(()));
        assert_eq!(head(&fixture), next);
        fixture.run(&["reset", "-q", "--hard", "HEAD^2"]);
    }
}

/// A name or an id is never an option, and what cannot be done changes nothing.
#[test]
fn what_moves_the_branch_is_refused_before_it_changes_anything() {
    let fixture = with_branches("ops-history-refused");
    let some = owned(&["other"]);
    let reset = |repo: &mut Repo, to: &str| reset(repo, to, ResetMode::Hard, None);
    for name in ["none", "--abort", "--help", "-x", "--root", ""] {
        let operations: [Operation; 7] = [
            &|repo| merge(repo, name, None, None),
            &|repo| rebase(repo, name, false),
            &|repo| rebase(repo, name, true),
            &|repo| cherry_pick(repo, &owned(&[name]), None),
            &|repo| cherry_pick(repo, &owned(&["other", name]), None),
            &|repo| revert(repo, name, None),
            &|repo| reset(repo, name),
        ];
        for operation in operations {
            assert_fails(&fixture, operation);
        }
    }
    let none = OpsError::Unsupported("cherry-pick without commits".into());
    // It says that there is no commit before it looks at the mainline.
    assert_refused(&fixture, &none, &|repo| cherry_pick(repo, &[], Some(0)));
    for mainline in [0, -1, i64::MIN, 1 << 31] {
        let expected = invalid(NameKind::Mainline, &mainline.to_string());
        assert_refused(&fixture, &expected, &|repo| {
            cherry_pick(repo, &some, Some(mainline))
        });
        assert_refused(&fixture, &expected, &|repo| {
            revert(repo, "HEAD", Some(mainline))
        });
    }
    // The commit has only one parent.
    assert_fails(&fixture, &|repo| cherry_pick(repo, &some, Some(2)));
    assert_fails(&fixture, &|repo| revert(repo, "HEAD", Some(2)));
    // The changes would be lost.
    fixture.write("other", "mine\n");
    fixture.write("main", "mine\n");
    assert_fails(&fixture, &|repo| merge(repo, "other", None, None));
    assert_fails(&fixture, &|repo| cherry_pick(repo, &some, None));
    assert_fails(&fixture, &|repo| revert(repo, "HEAD", None));
    assert_fails(&fixture, &|repo| rebase(repo, "other", false));
}

/// The user chose it for another branch, or for a HEAD without one.
#[test]
fn a_head_that_has_moved_is_left_alone() {
    let fixture = with_branches("ops-moved");
    for (here, others) in [
        ("refs/heads/main", ["refs/heads/other", "HEAD", "main", ""]),
        ("HEAD", ["refs/heads/main", "refs/heads/HEAD", "main", ""]),
    ] {
        if here == "HEAD" {
            fixture.run(&["checkout", "-q", "--detach", "main"]);
        }
        for expected in others {
            let error = OpsError::HeadMoved(expected.into());
            assert_refused(&fixture, &error, &|repo| {
                merge(repo, "other", None, Some(expected))
            });
            assert_refused(&fixture, &error, &|repo| {
                reset(repo, "other", ResetMode::Hard, Some(expected))
            });
        }
        let result = fixture.with(|repo| merge(repo, "other", None, Some(here)));
        assert_eq!(result, Ok(()));
        let result = fixture.with(|repo| reset(repo, "HEAD~1", ResetMode::Hard, Some(here)));
        assert_eq!(result, Ok(()));
    }
}

#[test]
fn a_branch_moves_forward_without_a_merge() {
    let fixture = with_branches("ops-forward");
    fixture.run(&["branch", "behind", "main~1"]);
    fixture.write("untracked", "x\n");
    let run = |branch: &str, source: &str| fixture.with(|repo| fast_forward(repo, branch, source));
    let commit = |name: &str| fixture.run(&["rev-parse", name]);
    let files = || fixture.everything().files;
    let before = files();
    // One that is not checked out, whose files are nowhere.
    assert_eq!(run("behind", "refs/heads/other"), Ok(()));
    assert_eq!(commit("behind"), commit("other"));
    assert_eq!(files(), before);
    fixture.run(&["checkout", "-q", "-b", "here", "main~1"]);
    assert_eq!(run("here", "refs/heads/main"), Ok(()));
    assert_eq!(commit("HEAD"), commit("main"));
    assert_eq!(files(), before);
    // Commits would be lost.
    for branch in ["here", "behind"] {
        let source = if branch == "here" { "other" } else { "main" };
        let source = format!("refs/heads/{source}");
        let before = fixture.everything();
        let result = run(branch, &source);
        assert!(
            has_class(&result, FailureClass::NonFastForward),
            "{result:?}"
        );
        assert_eq!(fixture.everything(), before);
    }
    for (branch, source, value) in [
        ("-x", "refs/heads/main", "-x"),
        ("HEAD", "refs/heads/main", "HEAD"),
        ("here", "main", "main"),
        ("here", "--upload-pack=x", "--upload-pack=x"),
        ("here", "refs/heads/a..b", "refs/heads/a..b"),
        (
            "here",
            "refs/heads/a:refs/heads/b",
            "refs/heads/a:refs/heads/b",
        ),
        ("here", "+refs/heads/main", "+refs/heads/main"),
    ] {
        let expected = invalid(NameKind::Branch, value);
        assert_refused(&fixture, &expected, &|repo| {
            fast_forward(repo, branch, source)
        });
    }
    assert!(fixture.kinds().is_empty(), "It is not recorded.");
    assert!(!fixture.repo.join(".git/FETCH_HEAD").exists());
}

#[test]
fn the_config_stashes_changes_only_when_the_rules_say_so() {
    let operations: [Operation; 3] = [
        &|repo| merge(repo, "ahead", None, None),
        &|repo| fast_forward(repo, "main", "refs/heads/ahead"),
        &|repo| rebase(repo, "ahead", false),
    ];
    for operation in operations {
        let mut fixture = Fixture::new("ops-own-autostash");
        fixture.run(&["config", "merge.autoStash", "true"]);
        fixture.run(&["config", "rebase.autoStash", "true"]);
        fixture.commit("file", "1\n2\n3\n4\n5\n6\n7\n8\n", "Add");
        fixture.run(&["checkout", "-q", "-b", "ahead"]);
        fixture.commit("file", "first\n2\n3\n4\n5\n6\n7\n8\n", "Ahead");
        fixture.run(&["checkout", "-q", "main"]);
        fixture.write("file", "1\n2\n3\n4\n5\n6\n7\nlast\n");
        fixture.rules.autostash_config = false;
        assert_fails(&fixture, operation);
        fixture.rules.autostash_config = true;
        assert_eq!(fixture.with(|repo| operation(repo)), Ok(()));
        let file = fs::read(fixture.repo.join("file")).unwrap();
        assert_eq!(file, b"first\n2\n3\n4\n5\n6\n7\nlast\n");
    }
}

/// `Edit` changes `file`, and the merge of `side` brings `side` along.
fn with_merge(name: &str) -> Fixture {
    let fixture = Fixture::new(name);
    fixture.commit("file", "1\n", "Add");
    fixture.run(&["checkout", "-q", "-b", "side"]);
    fixture.commit("side", "1\n", "Side");
    fixture.run(&["checkout", "-q", "main"]);
    fixture.commit("file", "2\n", "Edit");
    fixture.run(&["merge", "-q", "--no-ff", "-m", "Merge", "side"]);
    fixture
}

#[test]
fn commits_are_picked_and_reverted() {
    let fixture = with_merge("ops-pick");
    let subjects = || fixture.run(&["log", "--first-parent", "--format=%s"]);
    let edit = fixture.run(&["rev-parse", "main~1"]);
    fixture.run(&["checkout", "-q", "-b", "picks", "main~2"]);
    let pick = |commits: &[&str], mainline| {
        fixture.with(|repo| cherry_pick(repo, &owned(commits), mainline))
    };
    assert_eq!(pick(&[&edit], None), Ok(()));
    let title = format!("Cherry-pick {}", &edit[..7]);
    assert_eq!(recorded(&fixture), (Kind::CherryPick, title, Mode::Carry));
    // In this order, and as one entry.
    fixture.run(&["reset", "-q", "--hard", "main~2"]);
    assert_eq!(pick(&["side", &edit], None), Ok(()));
    assert_eq!(subjects(), "Edit\nSide\nAdd");
    let title = "Cherry-pick 2 commits".into();
    assert_eq!(recorded(&fixture), (Kind::CherryPick, title, Mode::Carry));
    assert_eq!(fixture.kinds().len(), 2);
    // A merge can be compared with each of its parents.
    assert_fails(&fixture, &|repo| cherry_pick(repo, &owned(&["main"]), None));
    for (mainline, file) in [(1, "side"), (2, "file")] {
        fixture.run(&["reset", "-q", "--hard", "main~2"]);
        assert_eq!(pick(&["main"], Some(mainline)), Ok(()));
        let changed = fixture.run(&["show", "--format=", "--name-only", "HEAD"]);
        assert_eq!(changed, file);
    }
    assert_fails(&fixture, &|repo| {
        cherry_pick(repo, &owned(&["main"]), Some(3))
    });

    let run = |mainline| fixture.with(|repo| revert(repo, "main", mainline));
    assert_fails(&fixture, &|repo| revert(repo, "main", None));
    for (mainline, file, text) in [(1, "side", None), (2, "file", Some("1\n"))] {
        fixture.run(&["reset", "-q", "--hard", "main"]);
        assert_eq!(run(Some(mainline)), Ok(()));
        let left = fs::read_to_string(fixture.repo.join(file)).ok();
        assert_eq!(left.as_deref(), text);
        assert!(message_of(&fixture, "HEAD").starts_with("Revert \"Merge\""));
        let title = "Revert main".into();
        assert_eq!(recorded(&fixture), (Kind::Revert, title, Mode::Carry));
    }
}

#[test]
fn a_reset_keeps_what_its_mode_says() {
    for (mode, left, recorded_as) in [
        (
            ResetMode::Soft,
            "MM edited\nM  staged\n?? untracked",
            Mode::Index,
        ),
        (
            ResetMode::Mixed,
            " M edited\n M staged\n?? untracked",
            Mode::Index,
        ),
        (ResetMode::Hard, "?? untracked", Mode::Discard),
    ] {
        let fixture = with_changes("ops-reset");
        fixture.run(&["commit", "-q", "--allow-empty", "-m", "Kept", "--only"]);
        fixture.run(&["commit", "-q", "-m", "Staged"]);
        fixture.write("edited", "3\n");
        fixture.run(&["add", "edited"]);
        fixture.write("edited", "4\n");
        let before = fixture.everything();
        // Not the branch before this one, which only some gits read in it, and no path.
        let result = fixture.with(|repo| reset(repo, "side~1", mode, None));
        assert_eq!(result, Ok(()));
        assert_eq!(head(&fixture), fixture.run(&["rev-parse", "side~1"]));
        assert_eq!(status(&fixture), left, "{mode:?}");
        let title = "Reset to side~1".into();
        assert_eq!(recorded(&fixture), (Kind::Reset, title, recorded_as));
        fixture.with(|repo| step(repo, Direction::Undo)).unwrap();
        assert_eq!(fixture.everything(), before, "{mode:?}");
    }
}

/// Git deletes it without a word, also an ignored one and a whole folder. Then undo brings it back.
#[test]
fn what_is_in_the_way_of_a_hard_reset_comes_back() {
    let with_target = |name: &str| {
        let fixture = Fixture::new(name);
        fixture.commit("file", "1\n", "Add");
        fixture.run(&["checkout", "-q", "-b", "target"]);
        fs::create_dir(fixture.repo.join("d")).unwrap();
        fixture.write("d/x", "TARGET\n");
        fixture.write("f", "TARGET\n");
        fixture.commit("in-the-way", "TARGET\n", "Target");
        fixture.run(&["checkout", "-q", "main"]);
        fs::write(fixture.repo.join(".git/info/exclude"), "*.log\nd\n").unwrap();
        fixture.write("file", "2\n");
        fixture.write("untracked", "x\n");
        fixture
    };
    let folder = |fixture: &Fixture, path: &str| {
        fs::create_dir_all(fixture.repo.join(path)).unwrap();
    };
    let changes: [&dyn Fn(&Fixture); 5] = [
        &|_| (),
        &|fixture| fixture.write("in-the-way", "a\r\nb"),
        // The target has files in a folder here.
        &|fixture| fixture.write("d", "MINE\n"),
        // And here a file.
        &|fixture| {
            folder(fixture, "f/in");
            fixture.write("f/in/mine", "MINE\n");
            fixture.write("f/mine.log", "MINE\n");
        },
        // The index has this one, but no longer.
        &|fixture| {
            fixture.write("in-the-way", "MINE\n");
            fixture.run(&["add", "in-the-way"]);
            fixture.run(&["rm", "-q", "--cached", "in-the-way"]);
        },
    ];
    for (number, change) in changes.into_iter().enumerate() {
        for is_in_folder in [false, true] {
            let mut fixture = with_target("ops-reset-in-the-way");
            change(&fixture);
            #[cfg(unix)]
            if number == 1 {
                use std::os::unix::fs::PermissionsExt;

                let file = fixture.repo.join("in-the-way");
                fs::set_permissions(file, PermissionsExt::from_mode(0o755)).unwrap();
            }
            let before = fixture.everything();
            let top = fixture.repo.clone();
            if is_in_folder {
                folder(&fixture, "below");
                fixture.repo.push("below");
            }
            let result = fixture.with(|repo| reset(repo, "target", ResetMode::Hard, None));
            fixture.repo = top;
            assert_eq!(result, Ok(()));
            let after = fixture.everything();
            for path in ["in-the-way", "d/x", "f"] {
                assert_eq!(after.files[path].1, b"TARGET\n", "{number}");
            }
            assert_eq!(after.files["untracked"], before.files["untracked"]);
            // Only what was in the way.
            let content = fixture.last().content.unwrap();
            let expected = [0, 1, 1, 2, 1][number];
            assert_eq!(content.untracked.len(), expected, "{number}");
            for (direction, expected) in [
                (Direction::Undo, &before),
                (Direction::Redo, &after),
                (Direction::Undo, &before),
            ] {
                let result = fixture.with(|repo| step(repo, direction));
                assert!(result.is_ok(), "{number} {direction:?} {result:?}");
                assert_eq!(&fixture.everything(), expected, "{number} {direction:?}");
            }
        }
    }

    // What no entry can have goes, as with git, and the rest of the entry is there.
    let size = Cell::new(0);
    let limited: [&dyn Fn(&mut Fixture); 3] = [
        &|fixture| fixture.limits.content_paths = Some(1),
        &|fixture| fixture.limits.entry = Some(size.get() + 50),
        &|fixture| {
            fs::remove_file(fixture.repo.join("f/1")).unwrap();
            fs::remove_file(fixture.repo.join("f/2")).unwrap();
            fixture.run(&["init", "-q", "f"]);
        },
    ];
    for (number, limit) in limited.into_iter().enumerate() {
        let mut fixture = with_target("ops-reset-limit");
        folder(&fixture, "f");
        for name in ["1", "2"] {
            fixture.write(&format!("f/{name}"), "MINE\n");
        }
        limit(&mut fixture);
        let mut before = fixture.everything();
        let result = fixture.with(|repo| reset(repo, "target", ResetMode::Hard, None));
        assert_eq!(result, Ok(()), "{number}");
        let entry = serde_json::to_vec(&fixture.last()).unwrap();
        size.set(entry.len().try_into().unwrap());
        let undone = fixture.with(|repo| step(repo, Direction::Undo));
        assert!(undone.is_ok(), "{number} {undone:?}");
        before.files.retain(|path, _| !path.starts_with("f/"));
        assert_eq!(fixture.everything(), before, "{number}");
    }

    // An undo writes nothing below a link, so these are left out too.
    #[cfg(unix)]
    {
        let fixture = with_target("ops-reset-link");
        fixture.run(&["checkout", "-q", "-f", "target"]);
        std::os::unix::fs::symlink("nowhere", fixture.repo.join("link")).unwrap();
        fixture.commit("other", "1\n", "Link");
        fixture.run(&["checkout", "-q", "main"]);
        fixture.write("file", "2\n");
        folder(&fixture, "link");
        fixture.write("link/mine", "MINE\n");
        fixture.write("in-the-way", "MINE\n");
        let mut before = fixture.everything();
        let result = fixture.with(|repo| reset(repo, "target", ResetMode::Hard, None));
        assert_eq!(result, Ok(()));
        let undone = fixture.with(|repo| step(repo, Direction::Undo));
        assert!(undone.is_ok(), "{undone:?}");
        before.files.remove("link/mine");
        assert_eq!(fixture.everything(), before);
    }

    // It is no part of the entry, because undo would refuse that one.
    let fixture = with_target("ops-reset-submodule");
    fixture.run(&["checkout", "-q", "-f", "target"]);
    let id = fixture.run(&["rev-parse", "HEAD"]);
    let entry = format!("160000,{id},sub");
    fixture.run(&["update-index", "--add", "--cacheinfo", &entry]);
    fixture.run(&["commit", "-q", "-m", "Sub"]);
    fixture.run(&["checkout", "-q", "main"]);
    let _ = fs::remove_dir(fixture.repo.join("sub"));
    fixture.write("file", "2\n");
    fixture.write("sub", "MINE\n");
    let mut before = fixture.everything();
    let result = fixture.with(|repo| reset(repo, "target", ResetMode::Hard, None));
    assert_eq!(result, Ok(()));
    let undone = fixture.with(|repo| step(repo, Direction::Undo));
    assert!(undone.is_ok(), "{undone:?}");
    before.files.remove("sub");
    assert_eq!(fixture.everything(), before);
}

/// Each of them has nothing to work with, or makes the first commit.
#[test]
fn history_begins_before_the_first_commit() {
    let fixture = with_branches("ops-history-unborn");
    fixture.run(&["checkout", "-q", "--orphan", "new"]);
    fixture.run(&["rm", "-q", "-r", "-f", "."]);
    fixture.write("untracked", "x\n");
    let run = |operation: Operation| fixture.with(operation);
    let picked = run(&|repo| cherry_pick(repo, &owned(&["other"]), None));
    assert!(has_failed(&picked) || picked.is_ok(), "{picked:?}");
    fixture.run(&["checkout", "-q", "-f", "--orphan", "newer"]);
    fixture.run(&["rm", "-q", "-r", "-f", "--ignore-unmatch", "."]);
    for operation in [
        &(|repo: &mut Repo| revert(repo, "other", None)) as Operation,
        &|repo| rebase(repo, "other", true),
    ] {
        let result = run(operation);
        assert!(has_failed(&result), "{result:?}");
        assert_eq!(
            fixture.try_run(&["rev-parse", "-q", "--verify", "HEAD"]),
            None
        );
        assert_eq!(status(&fixture), "?? untracked");
    }
    let here = Some("refs/heads/newer");
    assert_eq!(run(&|repo| merge(repo, "other", None, here)), Ok(()));
    assert_eq!(head(&fixture), fixture.run(&["rev-parse", "other"]));
    assert_eq!(status(&fixture), "?? untracked");
}

/// A hook that says no is as an error of git, and its commit can still be made later.
#[cfg(unix)]
#[test]
fn a_hook_can_refuse_a_merge() {
    let fixture = with_branches("ops-merge-hook");
    let hook = fixture.repo.join(".git/hooks/pre-merge-commit");
    fs::create_dir_all(hook.parent().unwrap()).unwrap();
    script::write(&hook, "echo no >&2; exit 1");
    let before = fixture.everything();
    let result = fixture.with(|repo| merge(repo, "other", None, None));
    assert!(has_failed(&result), "{result:?}");
    assert_eq!(stopped(&fixture), Some(Stopped::Merge));
    assert!(fixture.kinds().is_empty());
    fs::remove_file(hook).unwrap();
    assert_eq!(go_on(&fixture, Stopped::Merge, Step::Continue), Ok(()));
    assert_eq!(
        message_of(&fixture, "HEAD"),
        "Merge branch 'other' into main"
    );
    assert_eq!(fixture.last().title, "Merge other");
    fixture.with(|repo| step(repo, Direction::Undo)).unwrap();
    assert_eq!(fixture.everything(), before);
}

// MARK: - Stash and rebase

/// `topic` is checked out, with a commit that `main` does not have, and has changes of every sort.
fn with_topic(name: &str) -> Fixture {
    let fixture = Fixture::new(name);
    fixture.write("staged", "1\n");
    fixture.write("edited", "1\n");
    fixture.commit("file", "1\n", "Add");
    fixture.run(&["checkout", "-q", "-b", "topic"]);
    fixture.commit("topic", "1\n", "Topic");
    fixture.commit("topic", "2\n", "Topic 2");
    fixture.run(&["checkout", "-q", "main"]);
    fixture.commit("main", "1\n", "Main");
    fixture.run(&["checkout", "-q", "topic"]);
    fixture.write("new", "2\n");
    fixture.write("staged", "2\n");
    fixture.run(&["add", "new", "staged"]);
    fixture.write("staged", "3\n");
    fixture.write("edited", "2\n");
    fixture.write("untracked", "x\n");
    fixture
}

fn stash_and_rebase(fixture: &Fixture) -> Result<(), OpsError> {
    fixture.with(|repo| rebase(repo, "main", true))
}

fn would_conflict(paths: &[&str], local_changes: bool) -> Result<(), OpsError> {
    Err(OpsError::RebaseWouldConflict {
        paths: owned(paths),
        local_changes,
    })
}

#[test]
fn a_rebase_takes_the_changes_along() {
    let fixture = with_topic("ops-rebase");
    let before = fixture.everything();
    let changes = status(&fixture);
    assert_eq!(stash_and_rebase(&fixture), Ok(()));
    let subjects = fixture.run(&["log", "--format=%s"]);
    assert_eq!(subjects, "Topic 2\nTopic\nMain\nAdd");
    assert_eq!(status(&fixture), changes);
    assert_eq!(fixture.run(&["show", ":staged"]), "2");
    assert_eq!(fixture.run(&["stash", "list"]), "");
    let title = "Rebase onto main".into();
    assert_eq!(recorded(&fixture), (Kind::Rebase, title, Mode::Carry));
    // There is nothing to rebase now.
    let after = fixture.everything();
    assert_eq!(stash_and_rebase(&fixture), Ok(()));
    assert_eq!(fixture.everything(), after);
    fixture.run(&["stash", "push", "-q", "-u"]);
    fixture.with(|repo| step(repo, Direction::Undo)).unwrap();
    assert_eq!(head(&fixture), before.head.lines().next().unwrap());
    // And nothing to stash.
    assert_eq!(stash_and_rebase(&fixture), Ok(()));
    assert_eq!(fixture.run(&["stash", "list"]).lines().count(), 1);
}

/// All goes through, or the branch, the changes and the stashes are as before.
#[test]
fn a_rebase_that_would_conflict_is_taken_back() {
    for with_old_stash in [false, true] {
        let setup = |name: &str| {
            let fixture = with_topic(name);
            if with_old_stash {
                fixture.run(&["stash", "push", "-q", "--", "edited"]);
                fixture.write("edited", "4\n");
            }
            fixture
        };
        // A commit does not fit.
        let fixture = setup("ops-rebase-commit");
        fixture.run(&["branch", "-q", "-f", "other", "main"]);
        fixture.run(&["stash", "push", "-q", "-u"]);
        fixture.run(&["checkout", "-q", "main"]);
        fixture.commit("topic", "main\n", "Same");
        fixture.run(&["checkout", "-q", "topic"]);
        fixture.run(&["stash", "pop", "-q", "--index"]);
        let conflict = would_conflict(&["topic"], false);
        assert_refused(&fixture, &conflict.unwrap_err(), &|repo| {
            rebase(repo, "main", true)
        });

        // The changes do not fit: in a file, beside one that comes, and in the index.
        for (file, text, conflicts) in [
            ("edited", "main\n", &["edited"][..]),
            // Git stops at what is staged, and names nothing.
            ("new", "main\n", &[]),
            ("staged", "main\n", &[]),
        ] {
            let fixture = setup("ops-rebase-changes");
            fixture.run(&["stash", "push", "-q", "-u"]);
            fixture.run(&["checkout", "-q", "main"]);
            fixture.commit(file, text, "Same");
            fixture.run(&["checkout", "-q", "topic"]);
            fixture.run(&["stash", "pop", "-q", "--index"]);
            let before = fixture.everything();
            let result = stash_and_rebase(&fixture);
            assert_eq!(result, would_conflict(conflicts, true), "{file}");
            assert_eq!(fixture.everything(), before, "{file}");
            assert!(fixture.kinds().is_empty());
        }

        // An untracked file is in the way of one that comes.
        let fixture = setup("ops-rebase-untracked");
        fixture.write("main", "mine\n");
        assert_fails(&fixture, &|repo| rebase(repo, "main", true));
        assert_eq!(stopped(&fixture), None);
    }
}

/// The roll-back would end the user's own rebase, with all that was resolved in it.
#[test]
fn a_rebase_that_had_stopped_is_not_taken_back() {
    let fixture = with_topic("ops-rebase-earlier");
    fixture.run(&["stash", "push", "-q", "-u"]);
    fixture.run(&["checkout", "-q", "main"]);
    fixture.commit("topic", "main\n", "Same");
    fixture.run(&["checkout", "-q", "topic"]);
    let result = fixture.with(|repo| rebase(repo, "main", false));
    assert!(has_class(&result, FailureClass::Conflict), "{result:?}");
    fixture.write("topic", "resolved\n");
    fixture.run(&["add", "topic"]);
    let expected = not_stashed("a rebase");
    assert_refused(&fixture, &expected, &|repo| rebase(repo, "main", true));
    assert_eq!(stopped(&fixture), Some(Stopped::Rebase));
    assert_eq!(fixture.run(&["show", ":topic"]), "resolved");
    let result = go_on(&fixture, Stopped::Rebase, Step::Continue);
    // The next commit changes the same line.
    assert!(has_class(&result, FailureClass::Conflict), "{result:?}");
}

fn not_stashed(operation: &str) -> OpsError {
    let what = format!("stashing your changes first while {operation} is in progress");
    OpsError::Unsupported(what)
}

/// A stash would take the other side of a merge away, or the commit that is picked, and only the edits would be left.
#[test]
fn nothing_is_stashed_while_an_operation_has_stopped() {
    let stopping = STOPPING.map(|(operation, _, _, start)| (operation, Some(start)));
    for (operation, start) in stopping.into_iter().chain([(Stopped::Am, None)]) {
        let name = match operation {
            Stopped::Merge => "a merge",
            Stopped::Rebase => "a rebase",
            Stopped::CherryPick => "a cherry-pick",
            Stopped::Revert => "a revert",
            Stopped::Am => "a git am",
        };
        let fixture = with_sequence("ops-stash-stopped");
        fixture.run(&["branch", "same"]);
        if let Some(start) = start {
            stop(&fixture, &start);
        } else {
            stop_patches(&fixture);
        }
        for is_resolved in [false, true] {
            if is_resolved {
                fixture.write("file", "both\n");
                fixture.run(&["add", "file"]);
            }
            for operation in [
                &|repo: &mut Repo| rebase(repo, "other", true) as Result<(), _>,
                &|repo: &mut Repo| checkout(repo, &branch("same"), Changes::Stash),
            ] as [Operation; 2]
            {
                assert_refused(&fixture, &not_stashed(name), operation);
            }
            assert_eq!(stopped(&fixture), Some(operation));
            // Git decides about those that stash nothing.
            assert_fails(&fixture, &|repo| rebase(repo, "other", false));
        }
        let result = go_on(&fixture, operation, Step::Continue);
        assert_eq!(result, Ok(()), "{name}");
        if operation == Stopped::Merge {
            let parents = fixture.run(&["show", "-s", "--format=%P"]);
            let other = fixture.run(&["rev-parse", "other"]);
            assert!(parents.ends_with(&other), "{parents}");
        }
    }
    let fixture = with_sequence("ops-carry-stopped");
    fixture.run(&["branch", "same"]);
    stop(&fixture, &STOPPING[0].3);
    let carry =
        |fixture: &Fixture| fixture.with(|repo| checkout(repo, &branch("same"), Changes::Carry));
    assert!(has_failed(&carry(&fixture)), "There is a conflict.");
    fixture.write("file", "both\n");
    fixture.run(&["add", "file"]);
    assert_eq!(carry(&fixture), Ok(()));
}

/// The changes are in the worktree then, or in a stash that the error names, and never on a rebase that is half done.
#[test]
fn a_rebase_cancelled_at_any_git_loses_nothing() {
    for conflicts in [false, true] {
        let (mut stopped_at, mut finished) = (0, 0);
        for last in 1.. {
            let fixture = with_topic("ops-rebase-cancel");
            if conflicts {
                fixture.run(&["stash", "push", "-q", "-u"]);
                fixture.run(&["checkout", "-q", "main"]);
                fixture.commit("staged", "main\n", "Same");
                fixture.run(&["checkout", "-q", "topic"]);
                fixture.run(&["stash", "pop", "-q", "--index"]);
            }
            let (before, changes) = (fixture.everything(), status(&fixture));
            let gits = Cell::new(0);
            let mut prepare = |_: &mut _| {
                gits.set(gits.get() + 1);
                if gits.get() == last {
                    fixture.cancel.cancel();
                }
            };
            let result = fixture.with_prepared(&mut prepare, |repo| rebase(repo, "main", true));
            let after = fixture.everything();
            assert_eq!(stopped(&fixture), None, "{last}");
            match result {
                Ok(()) => {
                    assert!(!conflicts);
                    assert_eq!(status(&fixture), changes, "{last}");
                    assert_eq!(after.stashes, "", "{last}");
                    assert_ne!(after.head, before.head);
                    finished += 1;
                }
                Err(OpsError::AutostashKept(Some(stash))) => {
                    for (file, text) in [("^2:staged", "2"), (":staged", "3"), (":edited", "2")] {
                        assert_eq!(fixture.run(&["show", &format!("{stash}{file}")]), text);
                    }
                    assert_eq!(status(&fixture), "?? untracked");
                }
                Err(error) => {
                    let cancelled = OpsError::Git(GitError::Cancelled);
                    let is_conflict = Err(error.clone()) == would_conflict(&[], true);
                    assert!(error == cancelled || conflicts && is_conflict, "{error:?}");
                    assert_eq!(after, before, "{last}");
                    assert!(fixture.kinds().is_empty(), "{last}");
                    stopped_at += 1;
                }
            }
            if gits.get() < last {
                break;
            }
        }
        assert!(stopped_at > 5, "{stopped_at}");
        assert_eq!(finished > 0, !conflicts);
    }
}

/// A filter that waits stops git in the middle of what it writes. The gits that lead back do not have it: a user who
/// cancels because a large file does not come would wait for it again.
#[cfg(unix)]
#[test]
fn a_rebase_cancelled_while_it_writes_loses_nothing() {
    // In the rebase itself, with `main` from the new base or `topic` from a commit, and in the trial of the changes.
    for (file, is_first) in [
        ("main", true),
        ("topic", true),
        ("edited", false),
        ("staged", false),
        ("new", false),
    ] {
        for mode in [StopMode::Interrupt, StopMode::KillTree] {
            let mut fixture = with_topic("ops-rebase-filter");
            let before = fixture.everything();
            let ready = fixture.folder.join("ready");
            let seen = fixture.folder.join("seen");
            let filter = fixture.folder.join("filter");
            // Stashing `edited` and `staged` writes them too, and that is let through.
            script::write(
                &filter,
                &format!(
                    "if [ -e '{ready}' ] || {{ [ {is_first} = false ] && ! [ -e '{seen}' ]; }}; then exec cat; fi\n\
                     : > '{ready}'; exec sleep 5",
                    ready = ready.display(),
                    seen = seen.display(),
                ),
            );
            let attributes = fixture.repo.join(".git/info/attributes");
            fs::create_dir_all(attributes.parent().unwrap()).unwrap();
            fs::write(&attributes, format!("{file} filter=wait\n")).unwrap();
            fixture.run(&["config", "filter.wait.smudge", filter.to_str().unwrap()]);
            fixture.run(&["config", "filter.wait.clean", "cat"]);
            fixture.run(&["config", "filter.wait.required", "true"]);
            // The trial of the changes is the only `stash apply` that a cancel stops.
            let git = fixture.program.clone();
            fixture.late_program = Some(git.clone());
            let program = fixture.folder.join("git");
            script::write(
                &program,
                &format!(
                    "case \"$*\" in *'stash apply'*) : > '{}';; esac\nexec '{}' \"$@\"",
                    seen.display(),
                    git.display()
                ),
            );
            fixture.program = program;
            cancel_at(&fixture, ready.clone());
            let result = fixture.with_prepared(&mut |git| git.stop_mode = mode, |repo| {
                rebase(repo, "main", true)
            });
            assert!(ready.exists(), "{file}");
            fixture.program = git;
            let after = fixture.everything();
            assert!(fixture.kinds().is_empty(), "{file}");
            if let Err(OpsError::AutostashKept(Some(stash))) = &result {
                // The lock of a killed git stays, so nothing can lead back. And a new file stays that the trial wrote
                // before this one.
                assert!(mode == StopMode::KillTree || file == "staged", "{file}");
                for (file, text) in [("^2:staged", "2"), (":staged", "3"), (":edited", "2")] {
                    assert_eq!(fixture.run(&["show", &format!("{stash}{file}")]), text);
                }
                assert!(status(&fixture).ends_with("?? untracked"), "{file}");
                continue;
            }
            assert_eq!(result, Err(GitError::Cancelled.into()), "{file}");
            assert_eq!(stopped(&fixture), None, "{file}");
            assert_eq!(after, before, "{file}");
        }
    }
}

/// Such as a git that was killed after its work, before it could say so.
#[cfg(unix)]
#[test]
fn a_rebase_that_went_through_and_failed_names_the_stash() {
    let mut fixture = with_topic("ops-rebase-late");
    let topic = head(&fixture);
    let git = fixture.program.clone();
    let program = fixture.folder.join("git");
    script::write(
        &program,
        &format!(
            "case \"$*\" in *'rebase --end-of-options'*) '{git}' \"$@\"; exit 1;; esac\nexec '{git}' \"$@\"",
            git = git.display()
        ),
    );
    fixture.program = program;
    let result = stash_and_rebase(&fixture);
    fixture.program = git;
    let stash = fixture.run(&["rev-parse", "refs/stash"]);
    assert_eq!(result, Err(OpsError::AutostashKept(Some(stash))));
    assert_ne!(head(&fixture), topic);
    assert_eq!(fixture.run(&["show", "stash@{0}:edited"]), "2");
    assert_eq!(status(&fixture), "?? untracked");
}

// MARK: - Continue, skip and abort

/// `main` and `other` change `file` in two ways, and then each adds a file of its name.
fn with_sequence(name: &str) -> Fixture {
    let fixture = Fixture::with_conflict(name);
    fixture.commit("main", "1\n", "Main 2");
    fixture.run(&["checkout", "-q", "other"]);
    fixture.commit("other", "1\n", "Other 2");
    fixture.run(&["checkout", "-q", "main"]);
    fixture
}

/// Each stops on a conflict in `file`, with its kind and title.
const STOPPING: [(Stopped, Kind, &str, Start); 4] = [
    (Stopped::Merge, Kind::Merge, "Merge other", |repo| {
        merge(repo, "other", None, None)
    }),
    (Stopped::Rebase, Kind::Rebase, "Rebase onto other", |repo| {
        rebase(repo, "other", false)
    }),
    (
        Stopped::CherryPick,
        Kind::CherryPick,
        "Cherry-pick 2 commits",
        |repo| cherry_pick(repo, &owned(&["other~1", "other"]), None),
    ),
    (Stopped::Revert, Kind::Revert, "Revert main~2", |repo| {
        revert(repo, "main~2", None)
    }),
];

/// Stops a `git am` of all that `other` has over `main` on its first patch.
fn stop_patches(fixture: &Fixture) {
    let folder = fixture.folder.join("patches");
    fixture.run(&[
        "format-patch",
        "-q",
        "-o",
        folder.to_str().unwrap(),
        "main..other",
    ]);
    let mut files: Vec<_> = fs::read_dir(&folder)
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .collect();
    files.sort_unstable();
    let files = files.iter().map(|file| file.to_str().unwrap());
    let args: Vec<_> = ["am", "-q"].into_iter().chain(files).collect();
    assert!(fixture.try_run(&args).is_none());
    assert_eq!(stopped(fixture), Some(Stopped::Am));
}

/// An editor would leave the operation hanging.
#[cfg(unix)]
#[test]
fn a_message_opens_no_editor() {
    // The fixture's own editor would come first.
    let mut prepare = |git: &mut histq_core::process::GitCommand| {
        let variables = &mut git.env;
        variables.retain(|(name, _)| name != "GIT_EDITOR");
    };
    for (operation, _, title, start) in STOPPING {
        let fixture = with_sequence("ops-editor");
        let (editor, opened) = (fixture.folder.join("editor"), fixture.folder.join("opened"));
        script::write(&editor, &format!("touch '{}'", opened.display()));
        fixture.run(&["config", "core.editor", editor.to_str().unwrap()]);
        stop(&fixture, &start);
        fixture.write("file", "both\n");
        fixture.run(&["add", "file"]);
        let result = fixture.with_prepared(&mut prepare, |repo| {
            sequencer(repo, Some(operation), Step::Continue)
        });
        assert_eq!(result, Ok(()), "{title}");
        assert!(!opened.exists(), "{title}");
    }
}

#[test]
fn a_stopped_operation_goes_on_or_is_taken_back() {
    for (operation, kind, title, start) in STOPPING {
        for step_taken in [Step::Continue, Step::Skip, Step::Abort] {
            let fixture = with_sequence("ops-stopped");
            let before = fixture.everything();
            stop(&fixture, &start);
            assert_eq!(stopped(&fixture), Some(operation));
            assert!(fixture.state().pending.is_some());
            if step_taken == Step::Skip && operation == Stopped::Merge {
                let expected = OpsError::Unsupported("git merge --skip".into());
                assert_refused(&fixture, &expected, &|repo| {
                    sequencer(repo, Some(operation), Step::Skip)
                });
                continue;
            }
            if step_taken == Step::Continue {
                // Not with a conflict, and it stays as it is.
                assert_fails(&fixture, &|repo| {
                    sequencer(repo, Some(operation), Step::Continue)
                });
                fixture.write("file", "both\n");
                fixture.run(&["add", "file"]);
            }
            let result = go_on(&fixture, operation, step_taken);
            assert_eq!(result, Ok(()), "{title} {step_taken:?}");
            assert_eq!(stopped(&fixture), None);
            assert_eq!(fixture.state().pending, None, "{title}");
            if step_taken == Step::Abort {
                assert_eq!(fixture.everything(), before, "{title}");
                assert!(fixture.kinds().is_empty(), "{title}");
                continue;
            }
            let text = match (step_taken, operation) {
                (Step::Continue, _) => "both\n",
                (_, Stopped::Rebase) => "other\n",
                _ => "main\n",
            };
            assert_eq!(
                fs::read(fixture.repo.join("file")).unwrap(),
                text.as_bytes()
            );
            assert!(fixture.repo.join("main").exists());
            assert_eq!(
                fixture.repo.join("other").exists(),
                operation != Stopped::Revert
            );
            // One entry for all of it, as it began.
            let expected = (kind, title.to_owned(), Mode::Carry);
            assert_eq!((recorded(&fixture), fixture.kinds().len()), (expected, 1));
            fixture.with(|repo| step(repo, Direction::Undo)).unwrap();
            assert_eq!(fixture.everything(), before, "{title}");
        }
    }
}

#[test]
fn patches_that_stopped_go_on_or_are_taken_back() {
    let _turn = one_at_a_time();
    for step in [Step::Continue, Step::Skip, Step::Abort] {
        let fixture = with_sequence("ops-am");
        let before = fixture.everything();
        let patches = fixture.folder.join("patches");
        let folder = patches.to_str().unwrap();
        fixture.run(&["format-patch", "-q", "-o", folder, "main..other"]);
        let mut patches: Vec<_> = fs::read_dir(&patches)
            .unwrap()
            .map(|entry| {
                entry
                    .unwrap()
                    .path()
                    .into_os_string()
                    .into_string()
                    .unwrap()
            })
            .collect();
        patches.sort_unstable();
        let am = [&["am", "-q"][..], &[&patches[0], &patches[1]]].concat();
        assert!(fixture.try_run(&am).is_none());
        assert_eq!(stopped(&fixture), Some(Stopped::Am));
        if step == Step::Continue {
            fixture.write("file", "both\n");
            fixture.run(&["add", "file"]);
        }
        assert_eq!(go_on(&fixture, Stopped::Am, step), Ok(()));
        assert_eq!(stopped(&fixture), None);
        if step == Step::Abort {
            assert_eq!(fixture.everything(), before);
        } else {
            let new = format!("{}..HEAD", before.head.lines().next().unwrap());
            let count = if step == Step::Skip { "1" } else { "2" };
            assert_eq!(fixture.run(&["rev-list", "--count", &new]), count);
            assert_eq!(message_of(&fixture, "HEAD"), "Other 2");
        }
    }
}

#[test]
fn only_what_has_stopped_goes_on() {
    let fixture = with_sequence("ops-not-stopped");
    for step in [Step::Continue, Step::Skip, Step::Abort] {
        assert_refused(&fixture, &OpsError::NoOperation, &|repo| {
            sequencer(repo, None, step)
        });
        for operation in [
            Stopped::Merge,
            Stopped::Rebase,
            Stopped::CherryPick,
            Stopped::Revert,
            Stopped::Am,
        ] {
            if (operation, step) != (Stopped::Merge, Step::Skip) {
                assert_fails(&fixture, &|repo| sequencer(repo, Some(operation), step));
            }
        }
    }
}

/// An abort has done all of it, or nothing is forgotten.
#[cfg(unix)]
#[test]
fn a_cancelled_abort_leaves_no_wrong_entry() {
    let mut fixture = with_sequence("ops-cancelled-abort");
    let before = fixture.everything();
    stop(&fixture, &|repo| merge(repo, "other", None, None));
    let pending = fixture.state().pending;
    let conflict = fixture.everything();
    fixture.cancel.cancel();
    let cancelled = Err(GitError::Cancelled.into());
    assert_eq!(go_on(&fixture, Stopped::Merge, Step::Abort), cancelled);
    assert_eq!(fixture.everything(), conflict);
    assert_eq!(fixture.state().pending, pending);

    fixture.cancel = Default::default();
    fixture.late_program = Some(fixture.program.clone());
    let ready = fixture.folder.join("ready");
    let git = fixture.program.display();
    let script = format!(r#""{git}" "$@"; : > '{}'; exec sleep 60"#, ready.display());
    fixture.program = fixture.folder.join("git");
    script::write(&fixture.program, &script);
    cancel_at(&fixture, ready);
    assert_eq!(go_on(&fixture, Stopped::Merge, Step::Abort), cancelled);
    assert_eq!(fixture.everything(), before);
    assert_eq!(fixture.state().pending, None);
}

/// Cancels what `fixture` runs once the file `ready` is there.
#[cfg(unix)]
fn cancel_at(fixture: &Fixture, ready: std::path::PathBuf) {
    let cancel = fixture.cancel.clone();
    std::thread::spawn(move || {
        while !ready.exists() {
            std::thread::sleep(std::time::Duration::from_millis(5));
        }
        cancel.cancel();
    });
}

// MARK: - Stashes

/// The hashes of the stashes, the newest first.
fn stash_list(fixture: &Fixture) -> Vec<String> {
    let list = fixture.run(&["stash", "list", "--format=%H"]);
    list.lines().map(Into::into).collect()
}

/// What `with_changes` has changed.
fn assert_holds_changes(fixture: &Fixture, stash: &str) {
    for (file, text) in [("^2:staged", "2"), (":edited", "2"), ("^3:untracked", "x")] {
        assert_eq!(fixture.run(&["show", &format!("{stash}{file}")]), text);
    }
}

#[test]
fn all_changes_are_stashed_and_come_back() {
    let fixture = with_changes("ops-push");
    fixture.write(".git/info/exclude", "ignored\n");
    fixture.write("ignored", "x\n");
    fixture.run(&["config", "i18n.commitEncoding", "ISO-8859-2"]);
    let changes = status(&fixture);
    // With a message that is no option, in one line for git.
    let message = Some("-q \"Caf\u{E9}\"\nlater");
    assert_eq!(fixture.with(|repo| push(repo, message, None)), Ok(()));
    assert_eq!(status(&fixture), "");
    assert!(fixture.repo.join("ignored").exists());
    let list = ["stash", "list", "--encoding=UTF-8", "--format=%gs"];
    assert_eq!(fixture.run(&list), "On main: -q \"Caf\u{E9}\" later");
    let subject = ["log", "-1", "--encoding=UTF-8", "--format=%s", "stash@{0}"];
    assert_eq!(fixture.run(&subject), fixture.run(&list));
    let stash = fixture.last().stash.unwrap();
    assert_eq!(stash.message, "On main: -q \"Caf\u{E9}\" later");
    let title = "Stash changes".to_owned();
    assert_eq!(recorded(&fixture), (Kind::StashSave, title, Mode::Index));
    let hash = stash_list(&fixture).remove(0);
    assert_holds_changes(&fixture, &hash);

    // Nothing is left to stash.
    assert_eq!(fixture.with(|repo| push(repo, None, None)), Ok(()));
    assert_eq!((stash_list(&fixture).len(), fixture.kinds().len()), (1, 1));

    // Git puts back what was staged as a plain change.
    let done = Applied {
        applied: true,
        undoable: true,
    };
    for (is_pop, title) in [(false, "Apply stash"), (true, "Pop stash")] {
        assert_eq!(fixture.with(|repo| apply(repo, &hash, is_pop)), Ok(done));
        assert_eq!(status(&fixture), changes.replace("M  staged", " M staged"));
        assert_eq!(fixture.last().title, title);
        assert_eq!(stash_list(&fixture).len(), usize::from(!is_pop));
        if !is_pop {
            fixture.run(&["checkout", "-q", "."]);
            fixture.run(&["clean", "-q", "-f"]);
        }
    }
}

/// From the folder of the tab, also when that is below the top. Git alone takes nothing out of the worktree there.
#[test]
fn some_files_are_stashed() {
    let mut names = owned(&["-n", "[ab].md", "caf\u{E9}", "a file", "folder"]);
    if cfg!(unix) {
        names.extend(owned(&["a\nb", "*.md", ":(glob)*"]));
    }
    for links in [Links::Inside, Links::Refuse] {
        // Nearly as many as a command line of Windows holds, and more.
        for count in [1, 500, 6_000] {
            let mut fixture = Fixture::new("ops-push-some");
            fixture.rules.links = links;
            fs::create_dir_all(fixture.repo.join("sub/folder")).unwrap();
            let files = names.iter().filter(|name| *name != "folder");
            let mut files: Vec<_> = files.map(|name| format!("sub/{name}")).collect();
            files.push("sub/folder/x".into());
            let others = ["sub/a.md", "a file", "staged"];
            for file in files.iter().map(|file| &**file).chain(others) {
                fixture.write(file, "1\n");
            }
            fixture.commit("sub/gone", "1\n", "Add");
            for file in files.iter().map(|file| &**file).chain(others) {
                fixture.write(file, "2\n");
            }
            fixture.run(&["add", "staged"]);
            fs::remove_file(fixture.repo.join("sub/gone")).unwrap();
            fixture.write("sub/new", "x\n");
            fixture.write("sub/other", "x\n");
            let top = fixture.repo.clone();
            fixture.repo = top.join("sub");
            let mut paths = vec![names.clone(); count].concat();
            paths.extend(owned(&["new", "gone"]));
            if cfg!(windows) && count == 6_000 {
                let expected = OpsError::Unsupported("stashing so many files at once".into());
                assert_refused(&fixture, &expected, &|repo| push(repo, None, Some(&paths)));
                continue;
            }
            let result = fixture.with(|repo| push(repo, None, Some(&paths)));
            fixture.repo = top;
            assert_eq!(result, Ok(()), "{links:?} {count}");
            let left = " M \"a file\"\nM  staged\n M sub/a.md\n?? sub/other";
            assert_eq!(status(&fixture), left);
            assert!(fixture.repo.join("sub/gone").exists());
            assert_eq!(fixture.kinds(), [Kind::StashSave]);
        }
    }

    let fixture = with_changes("ops-push-none");
    assert_refused(&fixture, &OpsError::NoPaths, &|repo| {
        push(repo, None, Some(&[]))
    });
    let before = fixture.everything();
    let none = owned(&["no-such-file"]);
    let result = fixture.with(|repo| push(repo, None, Some(&none)));
    assert_eq!((result, fixture.everything()), (Ok(()), before));
    assert!(fixture.kinds().is_empty());
}

#[test]
fn nothing_is_stashed_before_the_first_commit() {
    let fixture = Fixture::new("ops-push-unborn");
    fixture.write("new", "x\n");
    let result = fixture.with(|repo| push(repo, None, None));
    assert!(has_failed(&result), "{result:?}");
    assert!(fixture.repo.join("new").exists() && fixture.kinds().is_empty());
}

/// The push ends the merge, and git puts what it held for that on top of the new stash.
#[test]
fn a_stash_that_ends_a_merge_names_what_git_held() {
    let fixture = Fixture::with_conflict("ops-push-held");
    fixture.commit("own", "1\n", "Own");
    fixture.write("own", "held\n");
    assert!(
        fixture
            .try_run(&["merge", "-q", "--autostash", "other"])
            .is_none()
    );
    fixture.write("file", "both\n");
    fixture.run(&["add", "file"]);
    let result = fixture.with(|repo| push(repo, None, None));
    let stashes = stash_list(&fixture);
    assert_eq!(stashes.len(), 2);
    assert_eq!(
        result,
        Err(OpsError::AutostashKept(Some(stashes[0].clone())))
    );
    assert_eq!(fixture.run(&["show", "stash@{0}:own"]), "held");
    assert_eq!(fixture.run(&["show", "stash@{1}:file"]), "both");
}

/// Cancels at each git of `operation` in turn, and gives each result to `check` until one runs without a cancel.
fn cancel_everywhere<T>(
    make: impl Fn() -> Fixture,
    operation: impl Fn(&mut Repo) -> Result<T, OpsError>,
    check: impl Fn(&Fixture, &Everything, Result<T, OpsError>, i32),
) {
    for last in 1.. {
        let fixture = make();
        let before = fixture.everything();
        let gits = Cell::new(0);
        let mut prepare = |_: &mut _| {
            gits.set(gits.get() + 1);
            if gits.get() == last {
                fixture.cancel.cancel();
            }
        };
        let result = fixture.with_prepared(&mut prepare, &operation);
        check(&fixture, &before, result, last);
        if gits.get() < last {
            assert!(last > 3);
            return;
        }
    }
}

const CANCELLED: OpsError = OpsError::Git(GitError::Cancelled);

#[test]
fn a_stash_cancelled_at_any_git_loses_nothing() {
    let paths = owned(&["edited", "staged", "untracked"]);
    for paths in [None, Some(&*paths)] {
        for links in [Links::Inside, Links::Refuse] {
            cancel_everywhere(
                || {
                    let mut fixture = with_changes("ops-push-cancel");
                    fixture.rules.links = links;
                    fixture
                },
                |repo| push(repo, None, paths),
                |fixture, before, result, last| match result {
                    Ok(()) => {
                        assert_eq!(status(fixture), "", "{last}");
                        assert_holds_changes(fixture, "stash@{0}");
                        assert_eq!(fixture.kinds(), [Kind::StashSave]);
                    }
                    Err(OpsError::AutostashKept(Some(stash))) => {
                        assert_holds_changes(fixture, &stash);
                    }
                    Err(error) => {
                        assert_eq!(error, CANCELLED);
                        assert_eq!(&fixture.everything(), before, "{last}");
                    }
                },
            );
        }
    }
    cancel_everywhere(
        || {
            let fixture = with_changes("ops-pop-cancel");
            fixture.run(&["stash", "push", "-q", "-u"]);
            fixture
        },
        |repo| {
            let hash = find_top(repo);
            apply(repo, &hash, true)
        },
        |fixture, before, result, last| match result {
            Ok(done) => {
                assert!(done.applied, "{last}");
                let changes = " M edited\n M staged\n?? untracked";
                assert_eq!(status(fixture), changes, "{last}");
                assert_eq!(stash_list(fixture).len(), 0, "{last}");
            }
            Err(error) => {
                assert_eq!(error, CANCELLED);
                assert_eq!(&fixture.everything(), before, "{last}");
            }
        },
    );
}

/// The hash of the newest stash, with a git that no cancel stops.
fn find_top(repo: &mut Repo) -> String {
    repo.without_cancel(|gits| stashes(gits).unwrap().remove(0).hash)
}

#[test]
fn a_stash_that_conflicts_stays() {
    for is_pop in [false, true] {
        let fixture = Fixture::with_conflict("ops-apply-conflict");
        fixture.write("file", "stashed\n");
        fixture.run(&["stash", "push", "-q"]);
        let hash = stash_list(&fixture).remove(0);
        let run = || fixture.with(|repo| apply(repo, &hash, is_pop));
        // Git refuses to write over a local change, and that is no conflict.
        fixture.write("file", "local\n");
        assert_fails(&fixture, &|repo| apply(repo, &hash, is_pop).map(drop));
        fixture.commit("file", "main 2\n", "Main 2");
        let conflicts = Applied {
            applied: false,
            undoable: false,
        };
        assert_eq!(run(), Ok(conflicts));
        assert_eq!(status(&fixture), "UU file");
        assert_eq!(stash_list(&fixture), [&*hash]);
        assert!(fixture.kinds().is_empty());
        // Those that are there already are not its own.
        let again = run();
        assert!(has_failed(&again), "{again:?}");
    }
}

/// Another worktree can have dropped or made one since the list was shown.
#[test]
fn a_stash_is_found_by_its_commit() {
    let fixture = Fixture::new("ops-drop");
    fixture.commit("file", "1\n", "Add");
    for number in ["a", "b", "c"] {
        fixture.write("file", number);
        fixture.run(&["stash", "push", "-q", "-m", number]);
    }
    let [c, b, a] = stash_list(&fixture).try_into().unwrap();
    let run = |hash: &str| fixture.with(|repo| drop_stash(repo, hash));
    assert_eq!((run(&c), run(&b)), (Ok(()), Ok(())));
    assert_eq!(stash_list(&fixture), [&*a]);
    let entry = fixture.last();
    assert_eq!((entry.kind, &*entry.title), (Kind::StashDrop, "Drop stash"));
    assert_eq!(entry.stash.unwrap().hash, b);

    for gone in [&*c, "stash@{0}", "-q", &a[..7], ""] {
        let expected = OpsError::StashNotFound(gone.into());
        let operations: [Operation; 3] = [
            &|repo| drop_stash(repo, gone),
            &|repo| apply(repo, gone, false).map(drop),
            &|repo| apply(repo, gone, true).map(drop),
        ];
        for operation in operations {
            assert_refused(&fixture, &expected, operation);
        }
    }
}

#[cfg(unix)]
fn link(fixture: &Fixture, path: &str, target: &str) {
    let path = fixture.repo.join(path);
    let _ = fs::remove_file(&path);
    std::os::unix::fs::symlink(target, path).unwrap();
}

#[test]
fn one_file_of_a_stash_is_restored() {
    let mut fixture = Fixture::new("ops-restore");
    fs::create_dir(fixture.repo.join("sub")).unwrap();
    let names = ["sub/-n", "sub/[ab].md", "sub/caf\u{E9}"];
    names.iter().for_each(|name| fixture.write(name, "1\n"));
    fixture.write("sub/a.md", "1\n");
    #[cfg(unix)]
    link(&fixture, "sub/link", "1");
    fixture.commit("sub/gone", "1\n", "Add");
    #[cfg(unix)]
    link(&fixture, "sub/link", "2");
    names.iter().for_each(|name| fixture.write(name, "2\n"));
    let binary = [0, 159, 146, 150, 0];
    fs::write(fixture.repo.join("sub/new"), binary).unwrap();
    fs::remove_file(fixture.repo.join("sub/gone")).unwrap();
    fixture.run(&["stash", "push", "-q", "-u"]);
    let hash = stash_list(&fixture).remove(0);
    fixture.write("sub/a.md", "local\n");
    fixture.write("sub/new", "local\n");
    fixture.run(&["add", "sub/a.md"]);
    let index = fixture.run(&["ls-files", "-s"]);
    let top = fixture.repo.clone();
    for links in [Links::Inside, Links::Refuse] {
        fixture.rules.links = links;
        fixture.repo = top.join("sub");
        let run = |path: &str, is_untracked| {
            let path = path.to_owned();
            fixture.with(|repo| restore_file(repo, &hash, &path, is_untracked))
        };
        for name in ["-n", "[ab].md", "caf\u{E9}"] {
            fixture.write(name, "local\n");
            assert_eq!(run(name, false), Ok(()), "{name}");
            assert_eq!(fs::read(fixture.repo.join(name)).unwrap(), b"2\n");
        }
        assert_eq!(run("new", true), Ok(()));
        assert_eq!(fs::read(fixture.repo.join("new")).unwrap(), binary);
        #[cfg(unix)]
        {
            link(&fixture, "link", "local");
            assert_eq!(run("link", false), Ok(()));
            let target = fs::read_link(fixture.repo.join("link")).unwrap();
            assert_eq!(target.to_str(), Some("2"));
        }
        for name in ["new", "none"] {
            let result = run(name, false);
            assert!(has_failed(&result), "{name} {result:?}");
        }
        assert_eq!(fs::read(fixture.repo.join("a.md")).unwrap(), b"local\n");
        // The stash says that it is gone.
        fixture.write("gone", "local\n");
        assert_eq!(run("gone", false), Ok(()));
        assert!(!fixture.repo.join("gone").exists());
        fixture.repo.clone_from(&top);
    }
    assert_eq!(fixture.run(&["ls-files", "-s"]), index);
    assert!(fixture.kinds().is_empty());
    for id in ["HEAD", "-q", &hash[..7]] {
        let expected = invalid(NameKind::ObjectId, id);
        assert_refused(&fixture, &expected, &|repo| {
            restore_file(repo, id, &"sub/-n".into(), false)
        });
    }
}

// MARK: - Patches

/// What `side` has over `main`, as a diff.
fn diff(fixture: &Fixture) -> String {
    fixture.run(&["diff", "--binary", "main", "side"])
}

/// The commits of `range`, as mails.
fn mails(fixture: &Fixture, range: &str) -> String {
    fixture.run(&["format-patch", "--stdout", "--binary", range])
}

/// The check of patches that stopped leaves a folder there for a moment, and one test looks for those.
static PATCHES: Mutex<()> = Mutex::new(());

fn one_at_a_time() -> MutexGuard<'static, ()> {
    PATCHES.lock().unwrap_or_else(PoisonError::into_inner)
}

/// `side` has a change of `file` and new files with names that need care.
fn with_patch(name: &str) -> Fixture {
    let fixture = Fixture::new(name);
    fs::create_dir(fixture.repo.join("sub")).unwrap();
    fixture.commit("file", "1\n2\n3\n4\n5\n6\n7\n", "Add");
    fixture.run(&["checkout", "-q", "-b", "side"]);
    for file in ["-n", "sub/caf\u{E9}", "sub/a file"] {
        fixture.write(file, "new\n");
    }
    fs::write(fixture.repo.join("binary"), [0, 159, 146, 150, 0]).unwrap();
    fixture.commit("file", "1\n2\n3\n4\n5\n6\nside\n", "Side \u{1EEF}");
    fixture.run(&["checkout", "-q", "main"]);
    fs::create_dir_all(fixture.repo.join("sub")).unwrap();
    fixture
}

#[test]
fn a_patch_is_applied_merged_or_refused() {
    let _turn = one_at_a_time();
    for links in [Links::Inside, Links::Refuse] {
        let mut fixture = with_patch("ops-patch");
        fixture.rules.links = links;
        let top = fixture.repo.clone();
        // Without its last line feed, and from a folder that the patch goes beyond.
        let patch = diff(&fixture);
        fixture.repo = top.join("sub");
        let run = |fixture: &Fixture, patch: &str| {
            fixture.with(|repo| patch::apply(repo, patch.as_bytes()))
        };
        assert_eq!(run(&fixture, &patch), Ok(Outcome::Applied));
        fixture.repo.clone_from(&top);
        let applied = " M file\n?? -n\n?? binary\n?? \"sub/a file\"\n?? sub/caf\u{E9}";
        let listed = [
            "-c",
            "core.quotePath=false",
            "status",
            "--porcelain",
            "-uall",
        ];
        assert_eq!(fixture.run(&listed), applied);
        assert_eq!(fs::read(top.join("binary")).unwrap(), [0, 159, 146, 150, 0]);
        fixture.run(&["checkout", "-q", "."]);
        fixture.run(&["clean", "-q", "-f", "-d"]);

        fixture.commit("file", "1\n2\n3\n4\nmain\n6\n7\n", "Main");
        assert_eq!(run(&fixture, &patch), Ok(Outcome::Merged));
        assert!(status(&fixture).starts_with("A  -n\nA  binary\nM  file\n"));
        let merged = b"1\n2\n3\n4\nmain\n6\nside\n";
        assert_eq!(fs::read(top.join("file")).unwrap(), merged);
        fixture.run(&["reset", "-q", "--hard"]);

        fixture.commit("file", "1\n2\n3\n4\n5\n6\nmain\n", "Main 2");
        assert_eq!(run(&fixture, &patch), Ok(Outcome::Conflicts));
        assert!(status(&fixture).contains("UU file"));
        // The conflict is not of the second patch, which git refuses.
        let result = run(&fixture, &patch);
        assert!(has_failed(&result), "{result:?}");
        fixture.run(&["reset", "-q", "--hard"]);

        let foreign = patch
            .replace("7\n+side", "8\n+side")
            .replace("index", "similarity");
        let no_diff = || Some(OpsError::Patch(PatchFileError::NoDiff));
        let no_text = Some(OpsError::Patch(PatchFileError::NotText));
        let outside = Some(OpsError::PathInsideLink("../x".into()));
        for (patch, expected) in [
            ("", no_diff()),
            ("no patch\n", no_diff()),
            ("diff --git a/x b/x\0\n", no_text),
            // Git knows nothing to merge it with.
            (&foreign, None),
            ("diff --git a/x b/x\n", None),
            ("--- a/../x\n+++ b/../x\n@@ -0,0 +1 @@\n+x\n", outside),
        ] {
            let bytes = patch.as_bytes();
            match &expected {
                Some(error) => {
                    assert_refused(&fixture, error, &|repo| patch::apply(repo, bytes).map(drop));
                }
                None => assert_fails(&fixture, &|repo| patch::apply(repo, bytes).map(drop)),
            }
            // Git takes one that is no mail for none at all.
            let before = fixture.everything();
            let result = fixture.with(|repo| patch::apply_mails(repo, bytes, 1));
            assert!(result.is_err() && fixture.everything() == before, "{patch}");
            assert_eq!(stopped(&fixture), None, "{patch}");
        }
        assert!(fixture.kinds().is_empty());
    }
}

#[test]
fn mails_become_commits() {
    let _turn = one_at_a_time();
    for links in [Links::Inside, Links::Refuse] {
        let mut fixture = with_patch("ops-mails");
        fixture.rules.links = links;
        fixture.run(&["checkout", "-q", "side"]);
        // One patch goes on with a file that the one before made.
        fixture.commit("sub/caf\u{E9}", "more\n", "Side 2");
        fixture.run(&["checkout", "-q", "main"]);
        fixture.commit("own", "1\n", "Own");
        fixture.write("own", "local\n");
        let before = fixture.everything();
        let top = fixture.repo.clone();
        for (range, count, title) in [
            ("side~2..side~1", 1, "Apply patch"),
            ("side~2..side", 2, "Apply 2 patches"),
        ] {
            let mails = mails(&fixture, range);
            fs::create_dir_all(top.join("sub")).unwrap();
            fixture.repo = top.join("sub");
            let result = fixture.with(|repo| patch::apply_mails(repo, mails.as_bytes(), count));
            fixture.repo.clone_from(&top);
            assert_eq!(result, Ok(()), "{title}");
            assert_eq!(recorded(&fixture), (Kind::Am, title.into(), Mode::Carry));
            let made = format!("{}..HEAD", before.head.lines().next().unwrap());
            let made = fixture.run(&["rev-list", "--count", &made]);
            assert_eq!(made, count.to_string());
            assert_eq!(status(&fixture), " M own");
            assert_eq!(
                message_of(&fixture, &format!("main~{}", count - 1)),
                "Side \u{1EEF}"
            );
            fixture.with(|repo| step(repo, Direction::Undo)).unwrap();
            assert_eq!(fixture.everything(), before);
        }
    }
}

/// A series of which the second patch stops, on a conflict. Git keeps how it was begun.
#[test]
fn mails_that_stop_go_on_or_are_taken_back() {
    let _turn = one_at_a_time();
    for links in [Links::Inside, Links::Refuse] {
        for step_taken in [Step::Continue, Step::Skip, Step::Abort] {
            let mut fixture = Fixture::with_conflict("ops-mails-stop");
            fixture.rules.links = links;
            fixture.run(&["checkout", "-q", "-b", "series", "main~1"]);
            fixture.commit("first", "1\n", "First");
            fixture.commit("file", "series\n", "Second");
            fixture.commit("third", "1\n", "Third");
            let mails = mails(&fixture, "main~1..series");
            fixture.run(&["checkout", "-q", "main"]);
            let before = fixture.everything();
            let result = fixture.with(|repo| patch::apply_mails(repo, mails.as_bytes(), 3));
            assert!(has_class(&result, FailureClass::Conflict), "{result:?}");
            assert_eq!(stopped(&fixture), Some(Stopped::Am));
            assert_eq!(message_of(&fixture, "HEAD"), "First");
            assert!(fixture.state().pending.is_some() && fixture.kinds().is_empty());
            if step_taken == Step::Continue {
                fixture.write("file", "both\n");
                fixture.run(&["add", "file"]);
            }
            assert_eq!(
                go_on(&fixture, Stopped::Am, step_taken),
                Ok(()),
                "{links:?}"
            );
            assert_eq!(stopped(&fixture), None);
            if step_taken != Step::Abort {
                let title = "Apply 3 patches".to_owned();
                assert_eq!(recorded(&fixture), (Kind::Am, title, Mode::Carry));
                assert!(fixture.repo.join("third").exists());
                fixture.with(|repo| step(repo, Direction::Undo)).unwrap();
            }
            assert_eq!(fixture.everything(), before, "{step_taken:?}");
        }
    }
}

/// There is nothing to resolve then, so the patches before it go too. One that somebody else began stays.
#[test]
fn mails_that_do_not_fit_are_taken_back() {
    let _turn = one_at_a_time();
    let fixture = Fixture::with_conflict("ops-mails-foreign");
    fixture.run(&["checkout", "-q", "-b", "series"]);
    fixture.commit("first", "1\n", "First");
    fixture.commit("second", "1\n", "Second");
    fixture.commit("second", "2\n", "Third");
    let series = mails(&fixture, "main..series");
    // Without the second one, and with a blob that nobody has.
    let (first, rest) = series.split_once("\nFrom ").unwrap();
    let (_, third) = rest.split_once("\nFrom ").unwrap();
    let mails = format!("{first}\nFrom {}", third.replace("index ", "index 0"));
    fixture.run(&["checkout", "-q", "main"]);
    fixture.write("own", "local\n");
    let before = fixture.everything();
    let result = fixture.with(|repo| patch::apply_mails(repo, mails.as_bytes(), 2));
    let Err(OpsError::Git(GitError::Failed { stderr_tail, .. })) = &result else {
        panic!("{result:?}");
    };
    // It does not say how to go on.
    assert!(
        stderr_tail.contains("second") && !stderr_tail.contains("hint:"),
        "{stderr_tail}"
    );
    assert_eq!((stopped(&fixture), fixture.everything()), (None, before));
    assert!(fixture.kinds().is_empty() && fixture.state().pending.is_none());

    stop_patches(&fixture);
    fixture.write("file", "main\n");
    fixture.run(&["add", "file"]);
    let result = fixture.with(|repo| patch::apply_mails(repo, mails.as_bytes(), 2));
    assert!(has_failed(&result), "{result:?}");
    assert_eq!(stopped(&fixture), Some(Stopped::Am));
}

/// Git takes the carriage returns out of a mail, unless the config says that they stay.
#[test]
fn mails_keep_their_carriage_returns_as_the_config_says() {
    let _turn = one_at_a_time();
    for (keeps, text) in [("false", "1\n"), ("true", "1\r\n")] {
        let fixture = Fixture::new("ops-mails-cr");
        fixture.commit("file", "1\n", "Add");
        fixture.run(&["checkout", "-q", "-b", "side"]);
        fixture.commit("new", "1\r\n", "Side");
        let mails = mails(&fixture, "main..side").replace("+1\n", "+1\r\n");
        fixture.run(&["checkout", "-q", "main"]);
        fixture.run(&["config", "am.keepcr", keeps]);
        let result = fixture.with(|repo| patch::apply_mails(repo, mails.as_bytes(), 1));
        assert_eq!(result, Ok(()));
        assert_eq!(fs::read(fixture.repo.join("new")).unwrap(), text.as_bytes());
    }
}

#[test]
fn mails_cancelled_at_any_git_lose_nothing() {
    let _turn = one_at_a_time();
    for conflicts in [false, true] {
        cancel_everywhere(
            || {
                let fixture = with_sequence("ops-mails-cancel");
                if !conflicts {
                    fixture.run(&["reset", "-q", "--hard", "main~2"]);
                }
                fixture.write("own", "local\n");
                let mails = mails(&fixture, "other~2..other");
                fs::write(fixture.folder.join("mails"), mails).unwrap();
                fixture
            },
            |repo| {
                let mails = std::path::Path::new(repo.folder).join("../mails");
                patch::apply_mails(repo, &fs::read(mails).unwrap(), 2)
            },
            |fixture, before, result, last| {
                assert!(fixture.repo.join("own").exists());
                if stopped(fixture).is_some() {
                    assert!(conflicts && result.is_err(), "{last}");
                    assert!(fixture.state().pending.is_some(), "{last}");
                    return;
                }
                if result.is_ok() {
                    assert_eq!(fixture.kinds(), [Kind::Am], "{last}");
                    return;
                }
                assert_eq!(result, Err(CANCELLED), "{last}");
                assert_eq!(&fixture.everything(), before, "{last}");
            },
        );
    }
}

// MARK: - Interactive rebases

/// Commits `a` to `e`, each with a file of its name, on top of `base`. `topic` has the same change as `c`, and one of
/// its own.
fn with_line(name: &str) -> Fixture {
    let fixture = Fixture::new(name);
    fixture.commit("base", "1\n", "Base");
    fixture.run(&["branch", "topic"]);
    for name in ["a", "b", "c", "d", "e"] {
        fixture.commit(name, "1\n", &format!("Add {name}"));
    }
    fixture.run(&["checkout", "-q", "topic"]);
    fixture.run(&["cherry-pick", "main~2"]);
    fixture.commit("topic", "1\n", "Topic");
    fixture.run(&["checkout", "-q", "main"]);
    fixture
}

fn read_todo(fixture: &Fixture, source: &Source) -> Result<Todo, OpsError> {
    fixture.with(|repo| rebase_todo::todo(&mut repo.gits, source))
}

fn id(fixture: &Fixture, revision: &str) -> String {
    fixture.run(&["rev-parse", revision])
}

fn from(fixture: &Fixture, revision: &str) -> Todo {
    read_todo(fixture, &Source::From(id(fixture, revision))).unwrap()
}

/// `todo` with the actions and messages of `steps`, a row each. They name the commits by the letter of `with_line`.
fn request(fixture: &Fixture, todo: &Todo, steps: &[(&str, Action, Option<&str>)]) -> Request {
    // A shell takes each of these for something. Windows has no such names.
    let quotes = if cfg!(windows) { "" } else { "\"\\" };
    let name = format!("it's a $HOME `x` & {quotes} folder");
    let folder = fixture.folder.join(name);
    let _ = fs::remove_dir_all(&folder);
    fs::create_dir(&folder).unwrap();
    let rows = steps.iter().map(|&(letter, action, message)| {
        let subject = format!("Add {letter}");
        let mut rows = todo.rows.iter();
        rebase_todo::Step {
            commit: rows
                .find(|row| row.subject == subject)
                .unwrap()
                .commit
                .clone(),
            action,
            new_message: message.map(Into::into),
        }
    });
    Request {
        base: todo.base.clone(),
        title: todo.title.clone(),
        folder,
        rows: rows.collect(),
    }
}

fn run_rows(fixture: &Fixture, request: &Request) -> Result<rebase_todo::Outcome, OpsError> {
    fixture.with(|repo| rebase_todo::rebase(repo, request))
}

const DONE: Result<rebase_todo::Outcome, OpsError> = Ok(rebase_todo::Outcome::Done);
const PENDING: Result<rebase_todo::Outcome, OpsError> = Ok(rebase_todo::Outcome::AutostashPending);

fn subjects(fixture: &Fixture, range: &str) -> Vec<String> {
    let log = ["log", "--reverse", "--encoding=UTF-8", "--format=%s", range];
    fixture.run(&log).lines().map(Into::into).collect()
}

#[test]
fn the_rows_of_an_interactive_rebase_are_read() {
    let fixture = with_line("ops-todo");
    let todo = from(&fixture, "main~2");
    assert_eq!(todo.base, Some(id(&fixture, "main~3")));
    assert_eq!(todo.title, "Interactive rebase");
    let row = |revision: &str, letter: &str| Row {
        commit: id(&fixture, revision),
        subject: format!("Add {letter}"),
        message: format!("Add {letter}\n"),
        action: Action::Pick,
        new_message: None,
    };
    let rows = [row("main~2", "c"), row("main~1", "d"), row("main", "e")];
    assert_eq!(todo.rows, rows);
    let all = from(&fixture, "main~5");
    assert_eq!((all.base, all.rows.len()), (None, 6));
    // A terminal can have another encoding.
    let message = ["commit", "-q", "--amend", "-m", "Caf\u{E9}"];
    fixture.run(&message);
    fixture.run(&["config", "i18n.logOutputEncoding", "ISO-8859-1"]);
    assert_eq!(from(&fixture, "main").rows[0].message, "Caf\u{E9}\n");
    fixture.run(&["reset", "-q", "--hard", "main@{1}"]);

    // Without `c`, whose change is there.
    let onto = |commit: String| {
        let name = "topic".into();
        read_todo(&fixture, &Source::Onto { commit, name })
    };
    let todo = onto(id(&fixture, "topic")).unwrap();
    assert_eq!(todo.base, Some(id(&fixture, "topic")));
    assert_eq!(todo.title, "Interactive rebase onto topic");
    let found: Vec<_> = todo.rows.iter().map(|row| &*row.subject).collect();
    assert_eq!(found, ["Add a", "Add b", "Add d", "Add e"]);

    // In any order, and one of them twice.
    let squash = |revisions: &[&str]| {
        let ids = revisions.iter().map(|revision| id(&fixture, revision));
        read_todo(&fixture, &Source::Squash(ids.collect()))
    };
    let todo = squash(&["main~2", "main~3", "main~1", "main~2"]).unwrap();
    assert_eq!(todo.base, Some(id(&fixture, "main~4")));
    assert_eq!(todo.title, "Squash 3 commits");
    use Action::{Pick, Squash};
    let actions: Vec<_> = todo.rows.iter().map(|row| row.action).collect();
    assert_eq!(actions, [Pick, Squash, Squash, Pick]);
    let message = Some("Add b\n\nAdd c\n\nAdd d");
    assert_eq!(todo.rows[0].new_message.as_deref(), message);

    let from = |id: &str| read_todo(&fixture, &Source::From(id.into()));
    let [main, topic] = ["main", "topic"].map(|name| id(&fixture, name));
    let blob = id(&fixture, "main:a");
    let refused = [
        (from("-q"), TodoError::InvalidObjectId("-q".into())),
        (from("main"), TodoError::InvalidObjectId("main".into())),
        (from(&blob), TodoError::NotACommit(blob)),
        (from("0123abcd"), TodoError::NotACommit("0123abcd".into())),
        (from(&topic), TodoError::NotAncestorOfHead(topic.clone())),
        (squash(&["main", "main"]), TodoError::SelectionTooSmall),
        (
            squash(&["main", "topic"]),
            TodoError::NotAncestorOfHead(topic),
        ),
        (
            squash(&["main", "main~2"]),
            TodoError::NonContiguousSelection,
        ),
        (onto(main), TodoError::NothingToReplay("topic".into())),
    ];
    for (result, expected) in refused {
        assert_eq!(result, Err(OpsError::Todo(expected)));
    }

    // Git would flatten a merge, whichever way the commits go.
    fixture.run(&["merge", "-q", "topic"]);
    let merge = id(&fixture, "main");
    for source in [
        Source::From(merge.clone()),
        Source::From(id(&fixture, "main~1")),
        Source::From(id(&fixture, "topic")),
        Source::Onto {
            commit: id(&fixture, "main~3"),
            name: "x".into(),
        },
    ] {
        let expected = OpsError::Todo(TodoError::MergeCommit(merge.clone()));
        assert_eq!(read_todo(&fixture, &source), Err(expected), "{source:?}");
    }
}

/// Every action, in another order, with messages that a command line or the list could not hold.
#[test]
fn commits_are_arranged_as_the_rows_say() {
    use Action::{Drop, Edit, Fixup, Pick, Reword, Squash};
    let mut fixture = with_line("ops-arrange");
    // Git keeps the encoding of the old message with a commit.
    fixture.run(&["config", "i18n.commitEncoding", "ISO-8859-1"]);
    let before = fixture.everything();
    let new = "Gi\u{1EEF} \"it's\" $HOME `x`\n\n-m other\nexec false\n";
    for links in [Links::Inside, Links::Refuse] {
        fixture.rules.links = links;
        let todo = from(&fixture, "main~4");
        let steps = [
            ("d", Reword, Some(new)),
            ("a", Pick, None),
            ("b", Squash, Some("Not this one")),
            ("e", Fixup, Some("A and more")),
            ("c", Drop, None),
        ];
        assert_eq!(run_rows(&fixture, &request(&fixture, &todo, &steps)), DONE);
        assert_eq!(stopped(&fixture), None);
        let subject = "Gi\u{1EEF} \"it's\" $HOME `x`";
        assert_eq!(subjects(&fixture, "main~2..main"), [subject, "A and more"]);
        let encoded = ["log", "-1", "--encoding=UTF-8", "--format=%B", "main~1"];
        assert_eq!(fixture.run(&encoded), new.trim_end());
        let names = ["show", "--format=", "--name-only", "main"];
        assert_eq!(fixture.run(&names), "a\nb\ne");
        assert!(!fixture.repo.join("c").exists());
        let title = "Interactive rebase".to_owned();
        assert_eq!(recorded(&fixture), (Kind::Rebase, title, Mode::Carry));
        fixture.with(|repo| step(repo, Direction::Undo)).unwrap();
        assert_eq!(fixture.everything(), before);
    }

    // From the first commit of all on.
    let all = from(&fixture, "main~5");
    let mut steps = request(&fixture, &all, &[]);
    steps.rows = (all.rows.iter().rev())
        .map(|row| rebase_todo::Step {
            commit: row.commit.clone(),
            action: Pick,
            new_message: None,
        })
        .collect();
    assert_eq!(run_rows(&fixture, &steps), DONE);
    assert_eq!(subjects(&fixture, "main").last().unwrap(), "Base");
    fixture.with(|repo| step(repo, Direction::Undo)).unwrap();

    // It stops where the user wants to change a commit, and the message comes when it goes on.
    let todo = from(&fixture, "main~1");
    let steps = [("d", Edit, Some("Edited")), ("e", Pick, None)];
    let steps = request(&fixture, &todo, &steps);
    assert_eq!(run_rows(&fixture, &steps), DONE);
    assert_eq!(stopped(&fixture), Some(Stopped::Rebase));
    assert_eq!(subjects(&fixture, "HEAD~1.."), ["Add d"]);
    let expected = OpsError::UndoFailed(UndoError::OperationInProgress);
    assert_refused(&fixture, &expected, &|repo| {
        rebase_todo::rebase(repo, &steps).map(drop)
    });
    assert_eq!(go_on(&fixture, Stopped::Rebase, Step::Continue), Ok(()));
    assert_eq!(subjects(&fixture, "main~2.."), ["Edited", "Add e"]);
}

/// Git goes on without the message when it cannot amend, and nobody would know.
#[test]
fn a_commit_without_changes_gets_its_message() {
    let fixture = with_line("ops-arrange-empty");
    fixture.run(&["commit", "-q", "--allow-empty", "-m", "Empty"]);
    let todo = from(&fixture, "main");
    let mut request = request(&fixture, &todo, &[]);
    request.rows = vec![rebase_todo::Step {
        commit: todo.rows[0].commit.clone(),
        action: Action::Reword,
        new_message: Some("Nothing yet".into()),
    }];
    assert_eq!(run_rows(&fixture, &request), DONE);
    assert_eq!(subjects(&fixture, "main~1.."), ["Nothing yet"]);
}

/// Git puts them back without what was staged. When the files end as they began, the index does too.
#[test]
fn an_interactive_rebase_takes_the_changes_along() {
    use Action::{Drop, Edit, Pick, Squash};
    let change = |name: &str| {
        let fixture = with_line(name);
        fixture.write("a", "staged\n");
        fixture.run(&["add", "a"]);
        fixture.write("a", "edited\n");
        fixture.write("untracked", "x\n");
        fixture
    };
    let fixture = change("ops-arrange-changes");
    let (before, changes) = (fixture.everything(), status(&fixture));
    let todo = from(&fixture, "main~1");
    let run = |fixture: &Fixture, steps| run_rows(fixture, &request(fixture, &todo, steps));
    let squash = [("d", Pick, None), ("e", Squash, None)];
    assert_eq!(run(&fixture, &squash), DONE);
    assert_eq!(fixture.everything().index, before.index);
    assert_eq!(
        (status(&fixture), stash_list(&fixture).len()),
        (changes.clone(), 0)
    );
    fixture.with(|repo| step(repo, Direction::Undo)).unwrap();
    assert_eq!(fixture.everything(), before);

    let drop = [("d", Pick, None), ("e", Drop, None)];
    assert_eq!(run(&fixture, &drop), DONE);
    assert_eq!(status(&fixture), " M a\n?? untracked");

    // Git holds them while it has stopped.
    let fixture = change("ops-arrange-held");
    let edit = [("d", Edit, None), ("e", Pick, None)];
    let todo = from(&fixture, "main~1");
    let result = run_rows(&fixture, &request(&fixture, &todo, &edit));
    assert_eq!((result, status(&fixture)), (PENDING, "?? untracked".into()));
    assert_eq!(go_on(&fixture, Stopped::Rebase, Step::Continue), Ok(()));
    assert_eq!(status(&fixture), " M a\n?? untracked");

    // They do not fit any more.
    let fixture = change("ops-arrange-kept");
    let todo = from(&fixture, "main~4");
    let mut steps: Vec<_> = ["a", "b", "c", "d", "e"]
        .map(|name| (name, Pick, None))
        .into();
    steps[0].1 = Drop;
    let result = run_rows(&fixture, &request(&fixture, &todo, &steps));
    let stash = id(&fixture, "refs/stash");
    assert_eq!(result, Err(OpsError::AutostashKept(Some(stash))));
    assert_eq!(fixture.run(&["show", "stash@{0}:a"]), "edited");
    assert_eq!(fixture.run(&["show", "stash@{0}^2:a"]), "staged");
}

/// The files that a sparse checkout leaves out are not deleted for git afterwards.
#[test]
fn an_interactive_rebase_keeps_a_sparse_checkout() {
    let fixture = with_line("ops-arrange-sparse");
    fs::create_dir(fixture.repo.join("left")).unwrap();
    fixture.commit("left/x", "1\n", "Add left");
    fixture.run(&["sparse-checkout", "set", "--cone", "none"]);
    fixture.write("a", "staged\n");
    fixture.run(&["add", "a"]);
    let todo = from(&fixture, "main~1");
    let steps = [("left", Action::Pick, None), ("e", Action::Pick, None)];
    assert_eq!(run_rows(&fixture, &request(&fixture, &todo, &steps)), DONE);
    assert!(!fixture.repo.join("left").exists());
    assert_eq!(status(&fixture), "M  a");
}

#[test]
fn an_interactive_rebase_is_refused_before_it_changes_anything() {
    use Action::{Pick, Reword, Squash};
    let fixture = with_line("ops-arrange-refused");
    fixture.write("a", "local\n");
    let todo = from(&fixture, "main~1");
    let good = request(&fixture, &todo, &[("d", Pick, None), ("e", Pick, None)]);
    let [d, e] = [0, 1].map(|place: usize| good.rows[place].commit.clone());
    let with = |change: &dyn Fn(&mut Request)| {
        let mut request = good.clone();
        change(&mut request);
        request
    };
    let changed = || OpsError::Todo(TodoError::CommitsChanged);
    let link = fixture.folder.join("link");
    #[cfg(unix)]
    std::os::unix::fs::symlink(&good.folder, &link).unwrap();
    let not_a_folder = |folder: &std::path::Path| OpsError::Disk {
        path: folder.to_str().unwrap().into(),
        error: std::io::Error::from(std::io::ErrorKind::NotADirectory).to_string(),
    };
    let broken = fixture.folder.join("a\nb");
    let list = broken.join("git-rebase-todo");
    for (request, expected) in [
        (with(&|to| drop(to.rows.pop())), changed()),
        (with(&|to| to.rows[1] = to.rows[0].clone()), changed()),
        (with(&|to| to.rows[1].commit = e[..10].into()), changed()),
        (
            with(&|to| to.rows[1].commit = format!("{e}\nexec false")),
            changed(),
        ),
        (with(&|to| to.base = None), changed()),
        (
            with(&|to| to.base = Some("--root".into())),
            invalid(NameKind::ObjectId, "--root"),
        ),
        (
            with(&|to| to.rows[0].action = Squash),
            TodoError::NothingToFoldInto(d.clone()).into(),
        ),
        (
            with(&|to| {
                to.rows[1].action = Reword;
                to.rows[1].new_message = Some(" \n".into());
            }),
            TodoError::EmptyMessage(e.clone()).into(),
        ),
        (
            with(&|to| to.folder.clone_from(&broken)),
            TodoError::UnsafePath(list.to_str().unwrap().into()).into(),
        ),
        (with(&|to| to.folder.clone_from(&link)), not_a_folder(&link)),
    ] {
        assert_refused(&fixture, &expected, &|repo| {
            rebase_todo::rebase(repo, &request).map(drop)
        });
        assert_eq!(fs::read_dir(&good.folder).unwrap().count(), 0);
    }

    // One that is on top by now has no row, and git would drop it.
    fixture.run(&["commit", "-q", "--allow-empty", "-m", "Later"]);
    let run: Operation = &|repo| rebase_todo::rebase(repo, &good).map(drop);
    assert_refused(&fixture, &changed(), run);
    fixture.run(&["reset", "-q", "--soft", "main~1"]);

    // A file of somebody else is not written over.
    let list = good.folder.join("git-rebase-todo");
    fs::write(&list, "x").unwrap();
    let before = fixture.everything();
    let result = fixture.with(run);
    assert!(matches!(result, Err(OpsError::Disk { .. })), "{result:?}");
    assert_eq!(
        (fixture.everything(), fs::read(&list).unwrap()),
        (before, b"x".into())
    );
}

/// The changes are in the worktree then, or git holds them for a rebase that has stopped, or a stash is named.
fn assert_holds_edit(fixture: &Fixture, result: &Result<rebase_todo::Outcome, OpsError>) {
    let held = match result {
        Ok(rebase_todo::Outcome::AutostashPending) => {
            assert_eq!(stopped(fixture), Some(Stopped::Rebase));
            let file = fixture.repo.join(".git/rebase-merge/autostash");
            fs::read_to_string(file).unwrap().trim_end().to_owned()
        }
        Err(OpsError::AutostashKept(Some(stash))) => stash.clone(),
        _ => {
            assert!(matches!(result, Ok(_) | Err(CANCELLED)), "{result:?}");
            assert_eq!(stopped(fixture), None);
            assert_eq!(fs::read(fixture.repo.join("a")).unwrap(), b"edited\n");
            return;
        }
    };
    assert_eq!(fixture.run(&["show", &format!("{held}:a")]), "edited");
}

#[test]
fn an_interactive_rebase_cancelled_at_any_git_loses_nothing() {
    for links in [Links::Inside, Links::Refuse] {
        cancel_everywhere(
            || {
                let mut fixture = with_line("ops-arrange-cancel");
                fixture.write("a", "edited\n");
                fixture.rules.links = links;
                fixture
            },
            |repo| {
                let source = Source::From(repo.without_cancel(|gits| {
                    let mut git = (gits.new)();
                    git.args = ["rev-parse", "main~1"].map(Into::into).into();
                    let id = git.run(gits.cancel).unwrap().stdout;
                    String::from_utf8(id).unwrap().trim_end().into()
                }));
                let todo = repo.without_cancel(|gits| rebase_todo::todo(gits, &source))?;
                let folder = std::path::Path::new(repo.folder).join("../rows");
                fs::create_dir(&folder).unwrap();
                let rows = todo.rows.iter().rev().map(|row| rebase_todo::Step {
                    commit: row.commit.clone(),
                    action: Action::Reword,
                    new_message: Some("New".into()),
                });
                let request = Request {
                    base: todo.base,
                    title: todo.title,
                    folder,
                    rows: rows.collect(),
                };
                rebase_todo::rebase(repo, &request)
            },
            |fixture, before, result, last| {
                assert_holds_edit(fixture, &result);
                if result == Err(CANCELLED) {
                    assert_eq!(&fixture.everything(), before, "{last}");
                }
            },
        );
    }
}

/// A filter that waits stops git in the middle of what it writes: while it stashes the changes, in a pick, and while it
/// puts them back.
#[cfg(unix)]
#[test]
fn an_interactive_rebase_cancelled_while_it_writes_loses_nothing() {
    for (file, count) in [("a", 1), ("d", 1), ("a", 2)] {
        for mode in [StopMode::Interrupt, StopMode::KillTree] {
            let fixture = with_line("ops-arrange-filter");
            fixture.write("a", "edited\n");
            let todo = from(&fixture, "main~1");
            let steps = [("e", Action::Pick, None), ("d", Action::Pick, None)];
            let request = request(&fixture, &todo, &steps);
            let ready = wait_at(&fixture, file, count);
            cancel_at(&fixture, ready.clone());
            let result = fixture.with_prepared(&mut |git| git.stop_mode = mode, |repo| {
                rebase_todo::rebase(repo, &request)
            });
            assert!(ready.exists(), "{file} {count}");
            assert!(result.is_err() || result == PENDING, "{file} {result:?}");
            assert_holds_edit(&fixture, &result);
            if (file, count) == ("a", 1) {
                // Git knows no rebase there, so nothing could lead back.
                assert!(
                    matches!(result, Err(OpsError::AutostashKept(_))),
                    "{result:?}"
                );
                assert_eq!(stopped(&fixture), None);
            }
        }
    }
}

/// Makes git wait when it writes `file` for the time `count`, but only once. Gives a file that is there from then on.
#[cfg(unix)]
fn wait_at(fixture: &Fixture, file: &str, count: usize) -> std::path::PathBuf {
    let [ready, seen, filter] = ["ready", "seen", "filter"].map(|name| fixture.folder.join(name));
    script::write(
        &filter,
        &format!(
            "echo x >> '{seen}'\n\
             if [ -e '{ready}' ] || [ \"$(grep -c x '{seen}')\" != {count} ]; then exec cat; fi\n\
             : > '{ready}'; exec sleep 5",
            ready = ready.display(),
            seen = seen.display(),
        ),
    );
    let attributes = fixture.repo.join(".git/info/attributes");
    fs::create_dir_all(attributes.parent().unwrap()).unwrap();
    fs::write(attributes, format!("{file} filter=wait\n")).unwrap();
    fixture.run(&["config", "filter.wait.smudge", filter.to_str().unwrap()]);
    fixture.run(&["config", "filter.wait.clean", "cat"]);
    fixture.run(&["config", "filter.wait.required", "true"]);
    ready
}

/// The user decides about what has stopped then, and the way back is known.
#[cfg(unix)]
#[test]
fn mails_cancelled_while_git_writes_can_be_taken_back() {
    let _turn = one_at_a_time();
    for mode in [StopMode::Interrupt, StopMode::KillTree] {
        let mut fixture = with_line("ops-mails-filter");
        let mails = mails(&fixture, "main~2..main");
        fixture.run(&["reset", "-q", "--hard", "main~2"]);
        fixture.write("own", "local\n");
        let before = fixture.everything();
        let ready = wait_at(&fixture, "e", 1);
        cancel_at(&fixture, ready);
        let result = fixture.with_prepared(&mut |git| git.stop_mode = mode, |repo| {
            patch::apply_mails(repo, mails.as_bytes(), 2)
        });
        assert_eq!(result, Err(CANCELLED));
        assert_eq!(stopped(&fixture), Some(Stopped::Am), "{mode:?}");
        assert!(fixture.state().pending.is_some());
        // The lock of a killed git stays.
        let _ = fs::remove_file(fixture.repo.join(".git/index.lock"));
        fixture.cancel = histq_core::process::CancelToken::new();
        assert_eq!(go_on(&fixture, Stopped::Am, Step::Abort), Ok(()));
        let _ = fs::remove_file(fixture.repo.join("e"));
        assert_eq!(fixture.everything(), before);
    }
}

/// Git was killed after its work, before it could say so.
#[cfg(unix)]
#[test]
fn a_stash_that_is_gone_was_dropped() {
    let operations: [(Kind, Operation); 2] = [
        (Kind::StashPop, &|repo| {
            let hash = find_top(repo);
            let done = apply(repo, &hash, true)?;
            assert!(done.applied && done.undoable);
            Ok(())
        }),
        (Kind::StashDrop, &|repo| {
            let hash = find_top(repo);
            drop_stash(repo, &hash)
        }),
    ];
    for (kind, operation) in operations {
        let mut fixture = with_changes("ops-stash-late");
        fixture.run(&["stash", "push", "-q", "-u"]);
        let git = fixture.program.clone();
        let (program, ready) = (fixture.folder.join("git"), fixture.folder.join("ready"));
        script::write(
            &program,
            &format!(
                "case \"$*\" in *'stash pop'*|*'stash drop'*) '{git}' \"$@\"; : > '{}'; exec sleep 5;; esac\n\
                 exec '{git}' \"$@\"",
                ready.display(),
                git = git.display()
            ),
        );
        fixture.program = program;
        cancel_at(&fixture, ready);
        assert_eq!(fixture.with(operation), Ok(()), "{kind:?}");
        assert_eq!(stash_list(&fixture).len(), 0);
        assert_eq!(fixture.kinds(), [kind]);
    }
}

/// The stash stays, whatever became of the worktree.
#[cfg(unix)]
#[test]
fn a_stash_cancelled_while_git_writes_is_not_lost() {
    for mode in [StopMode::Interrupt, StopMode::KillTree] {
        for is_pop in [false, true] {
            let fixture = with_changes("ops-stash-filter");
            let mut hash = String::new();
            if is_pop {
                fixture.run(&["stash", "push", "-q", "-u"]);
                hash = stash_list(&fixture).remove(0);
            }
            let ready = wait_at(&fixture, "edited", 1);
            cancel_at(&fixture, ready.clone());
            let result = fixture.with_prepared(&mut |git| git.stop_mode = mode, |repo| {
                if is_pop {
                    apply(repo, &hash, true).map(drop)
                } else {
                    push(repo, None, None)
                }
            });
            assert!(ready.exists());
            let stashes = stash_list(&fixture);
            assert_eq!(stashes.len(), 1);
            assert_holds_changes(&fixture, &stashes[0]);
            let expected = if is_pop {
                CANCELLED
            } else {
                OpsError::AutostashKept(Some(stashes[0].clone()))
            };
            assert_eq!(result, Err(expected), "{mode:?}");
        }
    }
}

// MARK: - Remotes

#[test]
fn remotes_are_added_renamed_and_removed() {
    for listed in [false, true] {
        let mut fixture = with_branches("ops-remotes");
        fixture.rules.listed_remotes = listed;
        let run = |operation: Operation| fixture.with(operation);
        let names = || fixture.run(&["remote"]);
        let urls = |name: &str| fixture.run(&["remote", "get-url", name]);
        let url = "https://example.invalid/a b.git";
        assert_eq!(run(&|repo| remotes::add(repo, "origin", url)), Ok(()));
        assert_eq!(urls("origin"), url);
        assert_fails(&fixture, &|repo| remotes::add(repo, "origin", url));
        let tracked = "refs/remotes/origin/main";
        fixture.run(&["update-ref", tracked, "main"]);
        let set = |branch: &str, upstream: &str| {
            fixture.with(|repo| remotes::set_upstream(repo, branch, upstream))
        };
        assert_eq!(set("other", "origin/main"), Ok(()));
        let upstream = || fixture.run(&["rev-parse", "--symbolic-full-name", "other@{upstream}"]);
        assert_eq!(upstream(), tracked);
        assert_eq!(
            run(&|repo| remotes::rename(repo, "origin", "up.b_c-1")),
            Ok(())
        );
        assert_eq!(names(), "up.b_c-1");
        assert_eq!(upstream(), "refs/remotes/up.b_c-1/main");
        let path = "../other repository";
        assert_eq!(
            run(&|repo| remotes::set_url(repo, "up.b_c-1", path)),
            Ok(())
        );
        assert_eq!(urls("up.b_c-1"), path);

        // No option, and nothing that would show as something else.
        for name in ["-x", "", "a b", "a/b", "caf\u{E9}", "x.lock", "."] {
            let expected = invalid(NameKind::Remote, name);
            assert_refused(&fixture, &expected, &|repo| remotes::add(repo, name, url));
            assert_refused(&fixture, &expected, &|repo| {
                remotes::rename(repo, "up.b_c-1", name)
            });
        }
        for (url, shown) in [
            ("", ""),
            ("-oProxyCommand=x", "-oProxyCommand=x"),
            ("https://a\nb", "https://a\nb"),
            ("https://a\u{202E}b", "https://a\u{202E}b"),
            ("x\u{7F}", "x\u{7F}"),
            ("\u{E0001}x", "\u{E0001}x"),
            // Nobody may read this.
            ("https://ada:secret@host/\u{200B}", "https://host/\u{200B}"),
        ] {
            let expected = invalid(NameKind::RemoteUrl, shown);
            assert_refused(&fixture, &expected, &|repo| remotes::add(repo, "new", url));
            // Before it says that there is no such remote.
            assert_refused(&fixture, &expected, &|repo| {
                remotes::set_url(repo, "none", url)
            });
        }
        for branch in ["-x", "HEAD", "a b"] {
            let expected = invalid(NameKind::Branch, branch);
            assert_refused(&fixture, &expected, &|repo| {
                remotes::set_upstream(repo, branch, "main")
            });
        }
        assert_fails(&fixture, &|repo| {
            remotes::set_upstream(repo, "other", "none")
        });
        assert_fails(&fixture, &|repo| {
            remotes::set_upstream(repo, "none", "main")
        });

        for name in ["none", "-v", "--help", "UP.B_C-1", path] {
            let operations: [Operation; 3] = [
                &|repo| remotes::remove(repo, name),
                &|repo| remotes::rename(repo, name, "new"),
                &|repo| remotes::set_url(repo, name, url),
            ];
            for operation in operations {
                if listed {
                    assert_refused(&fixture, &invalid(NameKind::Remote, name), operation);
                } else {
                    assert_fails(&fixture, operation);
                }
            }
        }
        assert_eq!(run(&|repo| remotes::remove(repo, "up.b_c-1")), Ok(()));
        assert_eq!(names(), "");
        assert_eq!(fixture.run(&["for-each-ref", "refs/remotes"]), "");
        assert!(fixture.kinds().is_empty(), "Nothing of it is recorded.");
    }
}

// MARK: - Conflicts

/// A merge that stopped at `path`, which both sides changed.
fn with_conflict_at(name: &str, path: &str) -> Fixture {
    let fixture = Fixture::new(name);
    if let Some((folders, _)) = path.rsplit_once('/') {
        fs::create_dir_all(fixture.repo.join(folders)).unwrap();
    }
    fixture.commit(path, "base\n", "Add");
    fixture.run(&["checkout", "-q", "-b", "other"]);
    fixture.commit(path, "other\n", "Other");
    fixture.run(&["checkout", "-q", "main"]);
    fixture.commit(path, "main\n", "Main");
    assert!(fixture.try_run(&["merge", "-q", "other"]).is_none());
    fixture
}

/// The titles of the files that can go back into conflict.
fn resolved(fixture: &Fixture) -> Vec<String> {
    let entries = fixture.state().resolves.into_iter();
    let entries = entries.flat_map(|resolves| resolves.undo);
    entries.map(|entry| entry.title).collect()
}

#[test]
fn a_conflict_is_resolved_as_the_user_says() {
    for (content, expected) in [
        (Some(&b"both\n"[..]), "M  file"),
        // Any bytes, and none are not the same as no file.
        (Some(b"a\0\xFF\r\n"), "M  file"),
        (Some(b""), "M  file"),
        (Some(b"main\n"), ""),
        (None, "D  file"),
    ] {
        let fixture = with_conflict_at("ops-resolve", "file");
        let result = fixture.with(|repo| resolve(repo, "file", content));
        assert_eq!(result, Ok(()));
        assert_eq!(fixture.run(&["ls-files", "-u"]), "");
        assert_eq!(status(&fixture), expected);
        assert_eq!(fs::read(fixture.repo.join("file")).ok().as_deref(), content);
        assert_eq!(resolved(&fixture), ["Resolve file"]);
        assert_eq!(fixture.kinds(), []);
    }
}

/// Each name is that file. The last ones cannot be on a Windows disk.
#[test]
fn a_conflict_can_have_any_name() {
    // Git for Windows takes no longer paths than 260 characters unless it is told to.
    let long = format!("{}/{}", "d".repeat(200), "x".repeat(255));
    let names = ["-x", "--", "[f]ile", "d/e/file", "e\u{301}"];
    let names = names.into_iter().chain(
        cfg!(unix)
            .then_some([":(top)file", "*", "a\nb", r"a\b", " ", &long])
            .into_iter()
            .flatten(),
    );
    for name in names {
        let fixture = with_conflict_at("ops-resolve-names", name);
        let result = fixture.with(|repo| resolve(repo, name, Some(b"both\n")));
        assert_eq!(result, Ok(()), "{name}");
        assert_eq!(fixture.run(&["ls-files", "-u"]), "", "{name}");
        assert_eq!(fs::read(fixture.repo.join(name)).unwrap(), b"both\n");
        assert_eq!(resolved(&fixture), [format!("Resolve {name}")]);
    }
}

/// A tab can be open on a folder.
#[test]
fn a_conflict_is_resolved_from_a_folder() {
    let mut fixture = with_conflict_at("ops-resolve-folder", "d/e/file");
    let folder = fixture.repo.join("d");
    let top = std::mem::replace(&mut fixture.repo, folder);
    let result = fixture.with(|repo| resolve(repo, "e/file", Some(b"both\n")));
    assert_eq!(result, Ok(()));
    fixture.repo = top;
    assert_eq!(status(&fixture), "M  d/e/file");
    assert_eq!(resolved(&fixture), ["Resolve e/file"]);
}

/// One side changed the file, the other one deleted it with its folder. Git cannot bring that back.
#[test]
fn a_file_that_one_side_deleted_is_kept_or_deleted() {
    for (content, expected) in [(Some(&b"mine\n"[..]), "A  d/file"), (None, "")] {
        let fixture = Fixture::new("ops-resolve-deleted");
        fs::create_dir(fixture.repo.join("d")).unwrap();
        fixture.commit("d/file", "base\n", "Add");
        fixture.run(&["checkout", "-q", "-b", "other"]);
        fixture.commit("d/file", "other\n", "Other");
        fixture.run(&["checkout", "-q", "main"]);
        fixture.run(&["rm", "-q", "-r", "d"]);
        fixture.run(&["commit", "-q", "-m", "Delete"]);
        assert!(fixture.try_run(&["merge", "-q", "other"]).is_none());
        // Git left the other side there, but the user can take it away.
        fs::remove_dir_all(fixture.repo.join("d")).unwrap();
        let result = fixture.with(|repo| resolve(repo, "d/file", content));
        assert_eq!(result, Ok(()));
        assert_eq!(status(&fixture), expected);
        assert_eq!(fixture.repo.join("d").exists(), content.is_some());
        assert_eq!(resolved(&fixture), [""; 0]);
    }
}

#[test]
fn a_conflict_outside_of_the_worktree_is_refused() {
    let fixture = with_conflict_at("ops-resolve-unsafe", "file");
    for path in ["", "../x", "d/../file", "/x", ".git/config", "d/"] {
        let refused = OpsError::UnsafePath(path.into());
        for content in [Some(&b"x"[..]), None] {
            assert_refused(&fixture, &refused, &|repo| resolve(repo, path, content));
        }
        assert_refused(&fixture, &refused, &|repo| merge_tool(repo, path, None));
        assert_refused(&fixture, &refused, &|repo| {
            write_conflict(repo.folder, path, repo.rules, b"x")
        });
    }
    // A submodule can be in conflict too. Nobody deletes a folder with all that is in it.
    fs::create_dir(fixture.repo.join("d")).unwrap();
    fixture.write("d/kept", "1\n");
    let before = fixture.everything();
    for content in [Some(&b"x"[..]), None] {
        let result = fixture.with(|repo| resolve(repo, "d", content));
        assert!(matches!(result, Err(OpsError::Disk { path, .. }) if path == "d"));
    }
    assert_eq!(fixture.everything(), before);
    assert_eq!(resolved(&fixture), [""; 0]);
}

/// The file and the index change together or not at all, but for a git that cannot stage it.
#[test]
fn a_conflict_resolved_with_a_cancel_loses_nothing() {
    for links in [Links::Inside, Links::Refuse] {
        cancel_everywhere(
            || {
                let mut fixture = with_conflict_at("ops-resolve-cancel", "file");
                fixture.rules.links = links;
                fixture
            },
            |repo| resolve(repo, "file", Some(b"both\n")),
            |fixture, before, result, last| {
                if result.is_ok() {
                    assert_eq!(status(fixture), "M  file");
                    assert_eq!(resolved(fixture), ["Resolve file"]);
                } else {
                    assert_eq!(result, Err(CANCELLED), "{last}");
                    assert_eq!(fixture.everything(), *before, "{last}");
                    assert_eq!(resolved(fixture), [""; 0]);
                }
            },
        );
    }
    // Too late.
    let mut fixture = with_conflict_at("ops-resolve-late", "file");
    fixture.cancels_late = true;
    let result = fixture.with(|repo| resolve(repo, "file", Some(b"both\n")));
    assert_eq!(result, Ok(()));
    assert_eq!(resolved(&fixture), ["Resolve file"]);

    let fixture = with_conflict_at("ops-resolve-locked", "file");
    fs::write(fixture.repo.join(".git/index.lock"), "").unwrap();
    let result = fixture.with(|repo| resolve(repo, "file", Some(b"both\n")));
    assert!(has_class(&result, FailureClass::IndexLock), "{result:?}");
    assert_eq!(fs::read(fixture.repo.join("file")).unwrap(), b"both\n");
    assert_ne!(fixture.run(&["ls-files", "-u"]), "");
    assert_eq!(resolved(&fixture), [""; 0]);
}

/// For the user to go on in another editor.
#[test]
fn a_conflict_is_written_and_stays_one() {
    let fixture = with_conflict_at("ops-write-conflict", "d/file");
    let write = |path: &str| {
        let folder = fixture.repo.to_str().unwrap();
        write_conflict(folder, path, fixture.rules, b"<<<<<<< A\r\n\0")
    };
    let index = fixture.everything().index;
    assert_eq!(write("d/file"), Ok(()));
    assert_eq!(
        fs::read(fixture.repo.join("d/file")).unwrap(),
        b"<<<<<<< A\r\n\0"
    );
    assert_eq!(fixture.everything().index, index);
    fs::remove_dir_all(fixture.repo.join("d")).unwrap();
    assert_eq!(write("d/file"), Ok(()));
    assert!(matches!(write("d"), Err(OpsError::Disk { .. })));
}

#[test]
fn a_merge_tool_gets_the_file_and_nothing_else() {
    for tool in [Some("own.1"), None, Some("")] {
        let fixture = with_conflict_at("ops-tool", "a b");
        fixture.run(&["config", "merge.tool", "own.1"]);
        // Git takes it for resolved then.
        let command = "cat \"$LOCAL\" \"$REMOTE\" > \"$MERGED\"";
        fixture.run(&["config", "mergetool.own.1.cmd", command]);
        fixture.run(&["config", "mergetool.own.1.trustExitCode", "true"]);
        let result = fixture.with(|repo| merge_tool(repo, "a b", tool));
        assert_eq!(result, Ok(()));
        assert_eq!(
            fs::read(fixture.repo.join("a b")).unwrap(),
            b"main\nother\n"
        );
        assert_eq!(status(&fixture), "M  \"a b\"\n?? \"a b.orig\"");
        assert_eq!((fixture.kinds(), resolved(&fixture)), (vec![], vec![]));
    }

    let fixture = with_conflict_at("ops-tool-names", "file");
    for tool in [
        "-x",
        "a b",
        "a/b",
        "$(touch x)",
        "a;b",
        "\u{E9}",
        ".a",
        "a\u{202E}\nb",
    ] {
        let result = fixture.with(|repo| merge_tool(repo, "file", Some(tool)));
        let Err(OpsError::Unsupported(what)) = result else {
            panic!("{tool}: {result:?}");
        };
        assert!(what.starts_with("the merge tool name \"") && !what.contains('\n'));
        assert!(!what.contains('\u{202E}'), "{what}");
    }
}

// MARK: - Ignore

#[test]
fn a_line_is_added_to_the_ignore_file() {
    let mut fixture = Fixture::new("ops-ignore");
    fixture.commit("d", "", "Add");
    fs::remove_file(fixture.repo.join("d")).unwrap();
    fs::create_dir(fixture.repo.join("d")).unwrap();
    let shared = fixture.repo.join(".gitignore");
    let own = fixture.repo.join(".git/info/exclude");
    let add = |fixture: &Fixture, file, pattern: &str| {
        assert_eq!(fixture.with(|repo| ignore(repo, pattern, file)), Ok(()));
    };
    for (before, after) in [
        (None, "/a\n"),
        (Some(&b""[..]), "/a\n"),
        (Some(b"x\n"), "x\n/a\n"),
        (Some(b"x"), "x\n/a\n"),
        (Some(b"x\r\ny\r\n"), "x\r\ny\r\n/a\n"),
        (Some(b"x\r\ny"), "x\r\ny\n/a\n"),
    ] {
        for (kind, file) in [
            (IgnoreFile::Gitignore, &shared),
            (IgnoreFile::InfoExclude, &own),
        ] {
            let _ = fs::remove_file(file);
            if let Some(before) = before {
                fs::write(file, before).unwrap();
            }
            add(&fixture, kind, "/a");
            assert_eq!(fs::read_to_string(file).unwrap(), after, "{before:?}");
        }
    }
    // Nobody says that it is UTF-8.
    fs::write(&shared, b"\xE9").unwrap();
    add(&fixture, IgnoreFile::Gitignore, "/a");
    assert_eq!(fs::read(&shared).unwrap(), b"\xE9\n/a\n");
    fs::remove_file(&shared).unwrap();
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        fs::write(&shared, "").unwrap();
        fs::set_permissions(&shared, fs::Permissions::from_mode(0o640)).unwrap();
        add(&fixture, IgnoreFile::Gitignore, "/a");
        let mode = fs::metadata(&shared).unwrap().permissions().mode();
        assert_eq!(mode & 0o777, 0o640);
        fs::remove_file(&shared).unwrap();
    }

    // Also from a folder, and without the folder of the file.
    fs::remove_dir_all(own.parent().unwrap()).unwrap();
    let folder = fixture.repo.join("d");
    let top = std::mem::replace(&mut fixture.repo, folder);
    add(&fixture, IgnoreFile::Gitignore, "/b");
    add(&fixture, IgnoreFile::InfoExclude, "/c");
    assert_eq!(fs::read(&shared).unwrap(), b"/b\n");
    assert_eq!(fs::read(&own).unwrap(), b"/c\n");
    // Each worktree has its own `.gitignore`, but there is one `info/exclude` for all.
    fixture.repo = top;
    let other = fixture.folder.join("other");
    fixture.run(&["worktree", "add", "-q", other.to_str().unwrap()]);
    let top = std::mem::replace(&mut fixture.repo, other.clone());
    add(&fixture, IgnoreFile::Gitignore, "/d");
    add(&fixture, IgnoreFile::InfoExclude, "/e");
    assert_eq!(fs::read(other.join(".gitignore")).unwrap(), b"/d\n");
    assert_eq!(fs::read(&own).unwrap(), b"/c\n/e\n");
    fixture.repo = top;

    // Also what only an app takes for a line break.
    let breaks = [
        "\n", "\r", "\u{B}", "\u{C}", "\u{85}", "\u{2028}", "\u{2029}",
    ];
    let breaks = breaks.map(|end| format!("a{end}b"));
    for pattern in breaks.iter().map(|pattern| &**pattern).chain([""]) {
        for file in [IgnoreFile::Gitignore, IgnoreFile::InfoExclude] {
            let what = "an ignore pattern that is empty or has a line break";
            assert_refused(&fixture, &OpsError::Unsupported(what.into()), &|repo| {
                ignore(repo, pattern, file)
            });
        }
    }
    assert_eq!(fixture.kinds(), []);
}

#[test]
fn a_pattern_ignores_only_what_it_was_made_for() {
    let file = |name: &str| ignore_pattern(&Ignored::File(name.into()));
    assert_eq!(file("#a*b "), r"/\#a\*b\ ");
    assert_eq!(file(r"!x?[1]\"), r"/\!x\?\[1]\\");
    assert_eq!(file("a#!  b  "), r"/a#!  b\ \ ");
    // The accent is a letter of its own.
    assert_eq!(file("#\u{301}"), "/\\#\u{301}");
    let folder = ignore_pattern(&Ignored::Folder("build/out".into()));
    assert_eq!(folder, "/build/out/");
    let extension = ignore_pattern(&Ignored::Extension("log".into()));
    assert_eq!(extension, "*.log");

    let fixture = Fixture::new("ops-pattern");
    let names = ["#a", "!a", "a b", "[a]", "a", "sub/a", "\u{E9}"];
    let names = names.into_iter().chain(
        cfg!(unix)
            .then_some(["a*", "a?", r"a\", "a ", "a  ", " a"])
            .into_iter()
            .flatten(),
    );
    let names: Vec<_> = names.collect();
    fs::create_dir(fixture.repo.join("sub")).unwrap();
    for name in &names {
        fixture.write(name, "");
    }
    for name in &names {
        let _ = fs::remove_file(fixture.repo.join(".git/info/exclude"));
        let pattern = file(name);
        let result = fixture.with(|repo| ignore(repo, &pattern, IgnoreFile::InfoExclude));
        assert_eq!(result, Ok(()));
        let args = ["ls-files", "-o", "-i", "--exclude-standard", "-z"];
        assert_eq!(fixture.run(&args), format!("{name}\0"), "{pattern}");
    }
}

#[test]
fn a_repository_is_optimized() {
    let fixture = Fixture::with_conflict("ops-optimize");
    assert_eq!(fixture.with(optimize), Ok(()));
    let chain = ".git/objects/info/commit-graphs/commit-graph-chain";
    assert!(fixture.repo.join(chain).is_file());
    assert_eq!(fixture.kinds(), []);
    fixture.cancel.cancel();
    assert_eq!(fixture.with(optimize), Err(CANCELLED));
}

// MARK: - Worktrees

/// `name` beside the repository, as git writes the path.
fn beside(fixture: &Fixture, name: &str) -> String {
    // On Windows git lists no short names, and the folder of the fixture can have some.
    let folder = fs::canonicalize(&fixture.folder).unwrap();
    let folder = folder.to_str().unwrap().trim_start_matches(r"\\?\");
    format!("{folder}{MAIN_SEPARATOR}{name}")
}

/// The path of each worktree and what is checked out there.
fn worktree_list(fixture: &Fixture) -> Vec<(String, String)> {
    let list = fixture.run(&["worktree", "list", "--porcelain"]);
    let worktrees = list.split("\n\n").map(|worktree| {
        let mut lines = worktree.lines();
        let path = lines.next().unwrap().strip_prefix("worktree ").unwrap();
        let path = path.replace('/', MAIN_SEPARATOR_STR);
        (path, lines.nth(1).unwrap_or_default().into())
    });
    worktrees.collect()
}

fn from_branch(name: &str) -> worktrees::Source {
    worktrees::Source::Branch(name.into())
}

fn from_commit(id: &str) -> worktrees::Source {
    worktrees::Source::Commit(id.into())
}

/// Adds the worktree `name` beside the repository, on a new branch. Gives its path.
fn add_worktree(fixture: &Fixture, name: &str) -> String {
    let path = beside(fixture, name);
    let name = &*name.replace(MAIN_SEPARATOR, "-");
    let result = fixture.with(|repo| worktrees::add(repo, &path, &from_branch("main"), Some(name)));
    assert_eq!(result, Ok(()));
    path
}

#[test]
fn a_worktree_is_added() {
    let mut fixture = Fixture::with_conflict("ops-worktree-add");
    // A tag of the same name is not the branch.
    fixture.run(&["tag", "other", "main"]);
    let commit = fixture.run(&["rev-parse", "main~1"]);
    let rows = [
        (
            "-wt series",
            from_branch("other"),
            None,
            "branch refs/heads/other",
        ),
        ("detached", from_commit(&commit[..7]), None, "detached"),
        (
            "e\u{301}",
            from_commit(&commit),
            Some("topic/x"),
            "branch refs/heads/topic/x",
        ),
        (
            "new",
            from_branch("main"),
            Some("new"),
            "branch refs/heads/new",
        ),
    ];
    for links in [Links::Inside, Links::Refuse] {
        for (name, source, new_branch, expected) in &rows {
            fixture.rules.links = links;
            let path = beside(&fixture, name);
            let result = fixture.with(|repo| worktrees::add(repo, &path, source, *new_branch));
            assert_eq!(result, Ok(()), "{name}");
            let added = worktree_list(&fixture).pop().unwrap();
            assert_eq!(added.1, *expected);
            assert!(std::path::Path::new(&path).join("file").is_file());
            fixture.run(&["worktree", "remove", "--", &path]);
            if let Some(branch) = new_branch {
                fixture.run(&["branch", "-q", "-D", branch]);
            }
        }
    }
    assert_eq!(fixture.kinds(), []);
}

#[test]
fn a_worktree_that_would_be_something_else_is_refused() {
    let fixture = Fixture::with_conflict("ops-worktree-refused");
    fixture.run(&["update-ref", "refs/remotes/origin/far", "main"]);
    fixture.run(&["tag", "v1"]);
    let path = beside(&fixture, "new");
    let refused =
        |path: &str, source: &worktrees::Source, new: Option<&str>, expected: &OpsError| {
            assert_refused(&fixture, expected, &|repo| {
                worktrees::add(repo, path, source, new)
            });
            assert_eq!(worktree_list(&fixture).len(), 1);
        };
    // Git would detach at each of the first ones, or make a branch of its own.
    for name in [
        "origin/far",
        "far",
        "v1",
        "refs/heads/other",
        "HEAD",
        "@",
        "",
        "-b",
        "a..b",
    ] {
        let expected = invalid(NameKind::Branch, name);
        refused(&path, &from_branch(name), None, &expected);
        refused(&path, &from_branch(name), Some("new"), &expected);
    }
    for name in ["--force", "", "a b", "HEAD"] {
        let expected = invalid(NameKind::Branch, name);
        refused(&path, &from_branch("other"), Some(name), &expected);
    }
    for id in ["HEAD~1", "main", "abc", "--detach", ""] {
        refused(
            &path,
            &from_commit(id),
            None,
            &invalid(NameKind::ObjectId, id),
        );
    }
    let separator = MAIN_SEPARATOR;
    let there = beside(&fixture, "there");
    fs::write(&there, "").unwrap();
    for path in [
        "relative",
        "-x",
        "",
        &beside(&fixture, &format!("a{separator}..{separator}new")),
        &beside(&fixture, &format!("missing{separator}new")),
        &beside(&fixture, &format!("there{separator}new")),
        &beside(&fixture, "new\nx"),
        &format!("{path}{separator}"),
        &beside(&fixture, &"x".repeat(300)),
        &there,
        fixture.repo.to_str().unwrap(),
    ] {
        let expected = invalid(NameKind::WorktreePath, path);
        refused(path, &from_branch("other"), None, &expected);
    }
    // Git says that somebody has it, or that there is none.
    for (path, source, new) in [
        (&path, from_branch("main"), None),
        (&path, from_branch("main"), Some("other")),
        (&path, from_commit("0123456789"), None),
    ] {
        assert_fails(&fixture, &|repo| worktrees::add(repo, path, &source, new));
        assert_eq!(worktree_list(&fixture).len(), 1);
    }
}

/// The rules of each system on every system.
#[test]
fn the_path_of_a_new_worktree_is_checked_as_text() {
    for (rules, paths) in [
        (
            PathRules::Windows,
            &[r"C:\work\wt", "C:/work/-wt series", r"d:\wt"][..],
        ),
        (
            PathRules::Posix,
            &["/work/wt", "/work/w:t", r"/work/a\b", "/CON"],
        ),
        (PathRules::MacOs, &["/work/wt"]),
    ] {
        for path in paths {
            assert!(is_worktree_path(path, rules), "{path}");
        }
    }
    for path in [
        r"\\server\share\wt",
        "//server/share/wt",
        r"\\?\C:\work\wt",
        r"\\.\pipe\wt",
        r"\??\C:\work\wt",
        r"C:\work\wt:stream",
        r"C:\work\wt::$DATA",
        r"C:\work\CON",
        r"C:\work\nul.txt",
        r"C:\LPT1\wt",
        r"C:\work\wt.",
        r"C:\work\wt ",
        r"C:\work\w?t",
        "C:wt",
        r"\work\wt",
        "/work/wt",
        r"C:\",
        r"C:\work\",
        r"C:\work\\wt",
        r"C:\work\..\wt",
        "C:/work/./wt",
        "C:\\work\\w\u{1}t",
        "C:\\work\\w\u{202E}t",
        "",
    ] {
        assert!(!is_worktree_path(path, PathRules::Windows), "{path}");
    }
    for path in [
        "/",
        "/work/",
        "work/wt",
        "/work//wt",
        "//work/wt",
        "/work/../wt",
        "/work/wt\nx",
        "",
    ] {
        assert!(!is_worktree_path(path, PathRules::Posix), "{path}");
        assert!(!is_worktree_path(path, PathRules::MacOs), "{path}");
    }
}

#[test]
fn a_worktree_is_removed_with_its_folder() {
    for links in [Links::Inside, Links::Refuse] {
        let mut fixture = Fixture::with_conflict("ops-worktree-remove");
        fixture.rules.links = links;
        let remove =
            |path: &str, force: bool| fixture.with(|repo| worktrees::remove(repo, path, force));
        let is_there = |path: &str| std::path::Path::new(path).exists();
        let [clean, dirty, locked, gone] =
            ["-clean e\u{301}", "dirty", "locked", "gone"].map(|name| {
                let path = beside(&fixture, name);
                let source = from_commit(&fixture.run(&["rev-parse", "main"]));
                let result = fixture.with(|repo| worktrees::add(repo, &path, &source, None));
                assert_eq!(result, Ok(()));
                path
            });
        assert_eq!(remove(&clean, false), Ok(()));
        assert!(!is_there(&clean));

        // Only the caller can say that the changes go, and not even then what the user locked.
        fs::write(format!("{dirty}/untracked"), "x").unwrap();
        fixture.run(&["worktree", "lock", "--", &locked]);
        assert!(has_failed(&remove(&dirty, false)));
        for force in [false, true] {
            assert!(has_failed(&remove(&locked, force)));
        }
        assert!(is_there(&format!("{dirty}/untracked")) && is_there(&locked));
        assert_eq!(remove(&dirty, true), Ok(()));
        assert!(!is_there(&dirty));

        // Without its folder there is only what git knows of it.
        fs::remove_dir_all(&gone).unwrap();
        assert_eq!(remove(&gone, false), Ok(()));
        let left: Vec<_> = worktree_list(&fixture)
            .into_iter()
            .map(|(path, _)| path)
            .collect();
        assert_eq!(left, [beside(&fixture, "repo"), locked]);

        let gone = add_worktree(&fixture, "gone");
        fs::remove_dir_all(gone).unwrap();
        assert_eq!(fixture.with(worktrees::prune), Ok(()));
        assert_eq!(worktree_list(&fixture).len(), 2);
        assert_eq!(fixture.kinds(), []);
    }
}

/// Also when it is written in another way, and whatever `force` says.
#[test]
fn only_another_linked_worktree_is_removed() {
    let mut fixture = Fixture::with_conflict("ops-worktree-not-\u{E9}");
    fs::create_dir(fixture.repo.join("folder")).unwrap();
    fixture.write("folder/file", "1\n");
    let linked = add_worktree(&fixture, "linked");
    fs::create_dir(format!("{linked}/folder")).unwrap();
    fs::create_dir(beside(&fixture, "plain")).unwrap();
    let main = beside(&fixture, "repo");
    let top = fixture.repo.clone();
    let not_removed = |fixture: &Fixture, path: &str, expected: &OpsError| {
        for links in [Links::Inside, Links::Refuse] {
            for force in [false, true] {
                let result = fixture.with(|repo| {
                    repo.rules.links = links;
                    worktrees::remove(repo, path, force)
                });
                assert_eq!(result.as_ref(), Err(expected));
            }
        }
        assert!(top.join("folder/file").exists());
        assert!(fs::exists(format!("{linked}/file")).unwrap());
        assert_eq!(worktree_list(fixture).len(), 2);
    };
    not_removed(&fixture, &main, &OpsError::MainWorktree(main.clone()));
    let separator = MAIN_SEPARATOR;
    for path in [
        &beside(&fixture, "plain"),
        &beside(&fixture, "nowhere"),
        &format!("{main}{separator}folder"),
        &format!("{main}{separator}"),
        &format!("{linked}{separator}"),
        &format!("{main}{separator}..{separator}linked"),
        &format!("{main}{separator}..{separator}repo"),
        "../linked",
        "linked",
        "--force",
        "",
    ] {
        not_removed(&fixture, path, &OpsError::NotAWorktree(path.into()));
    }
    // For the Mac the letter is the same with its accent apart.
    if cfg!(target_os = "macos") {
        for path in [
            main.replace('\u{E9}', "e\u{301}"),
            main.replace("e\u{301}", "\u{E9}"),
        ] {
            not_removed(&fixture, &path, &OpsError::MainWorktree(path.clone()));
        }
    }
    // From the worktree itself and from a folder in it, however they are written.
    let current = OpsError::CurrentWorktree(linked.clone());
    let mut folders = vec![linked.clone(), format!("{linked}/folder")];
    let in_capitals = beside(&fixture, "LINKED");
    folders.extend(fs::exists(&in_capitals).unwrap().then_some(in_capitals));
    // The same folder again, without a link that anybody could resolve. No name at all on Windows.
    let on_volume = format!("/System/Volumes/Data{linked}");
    folders.extend(
        std::path::Path::new(&on_volume)
            .exists()
            .then_some(on_volume),
    );
    #[cfg(unix)]
    for (link, target) in [("link", &linked), ("main link", &main)] {
        std::os::unix::fs::symlink(target, beside(&fixture, link)).unwrap();
    }
    #[cfg(unix)]
    folders.push(beside(&fixture, "link/folder"));
    for folder in folders {
        fixture.repo = folder.into();
        not_removed(&fixture, &linked, &current);
        not_removed(&fixture, &main, &OpsError::MainWorktree(main.clone()));
    }

    // Git lists what a file in its folder says, which anybody can write.
    fixture.repo.clone_from(&top);
    let third = add_worktree(&fixture, "third");
    let file = top.join(".git/worktrees/linked/gitdir");
    let mut names = vec![format!("{main}/../repo")];
    let in_capitals = beside(&fixture, "REPO");
    names.extend(fs::exists(&in_capitals).unwrap().then_some(in_capitals));
    if cfg!(unix) {
        names.push(beside(&fixture, "main link"));
    }
    fixture.repo = third.into();
    for name in names {
        fs::write(&file, format!("{name}/.git\n")).unwrap();
        let list = fixture.run(&["worktree", "list", "--porcelain"]);
        assert!(list.contains(&format!("worktree {name}\n")), "{list}");
        let name = name.replace('/', MAIN_SEPARATOR_STR);
        for force in [false, true] {
            let result = fixture.with(|repo| worktrees::remove(repo, &name, force));
            assert_eq!(result, Err(OpsError::MainWorktree(name.clone())));
        }
    }
    assert!(top.join("folder/file").exists());
}

/// Windows can know a folder by a second, short name ("RUNNER~1"). Git lists the long one. The guards see through a short
/// name, but a worktree is only removed by the path that git lists.
#[cfg(windows)]
#[test]
fn a_short_name_leads_around_no_guard_of_a_worktree() {
    let mut fixture = Fixture::with_conflict("ops-worktree-short");
    let main = beside(&fixture, "repo");
    let Some(folder) = short_path(&fixture.folder) else {
        return;
    };
    let short = folder.to_str().unwrap().to_owned();
    fixture.folder = folder;
    fixture.repo = fixture.folder.join("repo");
    let [linked, third] = ["linked", "third"].map(|name| add_worktree(&fixture, name));
    let listed: Vec<_> = worktree_list(&fixture)
        .into_iter()
        .map(|(path, _)| path)
        .collect();
    assert_eq!(listed, [&*main, &*linked, &*third]);

    let not_removed = |fixture: &Fixture, path: &str, expected: &OpsError| {
        for links in [Links::Inside, Links::Refuse] {
            for force in [false, true] {
                let result = fixture.with(|repo| {
                    repo.rules.links = links;
                    worktrees::remove(repo, path, force)
                });
                assert_eq!(result.as_ref(), Err(expected));
            }
        }
        assert!(fs::exists(format!("{main}/file")).unwrap());
        assert!(fs::exists(format!("{linked}/file")).unwrap());
    };
    let in_short = format!(r"{short}\linked");
    not_removed(
        &fixture,
        &in_short,
        &OpsError::NotAWorktree(in_short.clone()),
    );
    not_removed(&fixture, &main, &OpsError::MainWorktree(main.clone()));
    let top = std::mem::replace(&mut fixture.repo, in_short.into());
    not_removed(
        &fixture,
        &linked,
        &OpsError::CurrentWorktree(linked.clone()),
    );

    // Git lists what a file in its folder says, which anybody can write.
    let file = top.join(".git/worktrees/linked/gitdir");
    let old = fs::read(&file).unwrap();
    let name = format!("{short}/repo").replace('\\', "/");
    fs::write(&file, format!("{name}/.git\n")).unwrap();
    fixture.repo = third.clone().into();
    let list = fixture.run(&["worktree", "list", "--porcelain"]);
    assert!(list.contains(&format!("worktree {name}\n")), "{list}");
    let name = name.replace('/', r"\");
    not_removed(&fixture, &name, &OpsError::MainWorktree(name.clone()));
    fs::write(&file, old).unwrap();

    fixture.repo = top;
    for path in [linked, third] {
        let result = fixture.with(|repo| worktrees::remove(repo, &path, false));
        assert_eq!(result, Ok(()));
        assert!(!fs::exists(path).unwrap());
    }
}

/// Git deletes the folder with all that is ignored in it, also another worktree and even the repository itself.
#[test]
fn a_worktree_with_another_one_in_it_is_not_removed() {
    let mut fixture = Fixture::with_conflict("ops-worktree-nested");
    let outer = add_worktree(&fixture, "outer");
    let exclude = |fixture: &Fixture| {
        let result = fixture.with(|repo| ignore(repo, "/inner/", IgnoreFile::InfoExclude));
        assert_eq!(result, Ok(()));
    };
    exclude(&fixture);
    let inner = add_worktree(&fixture, &format!("outer{MAIN_SEPARATOR}inner"));
    fs::write(format!("{inner}/untracked"), "x").unwrap();
    for force in [false, true] {
        let result = fixture.with(|repo| worktrees::remove(repo, &outer, force));
        assert_eq!(result, Err(OpsError::WorktreeInside(inner.clone())));
    }
    assert!(fs::exists(format!("{inner}/untracked")).unwrap());
    // Nobody can look at a name that is not UTF-8.
    #[cfg(unix)]
    {
        let file = fixture.repo.join(".git/worktrees/inner/gitdir");
        let old = fs::read(&file).unwrap();
        fs::write(&file, [outer.as_bytes(), b"/\xE9/.git\n"].concat()).unwrap();
        let result = fixture.with(|repo| worktrees::remove(repo, &outer, true));
        let shown = OpsError::WorktreeInside(format!("{outer}/\u{FFFD}"));
        assert_eq!(result, Err(shown));
        fs::write(&file, old).unwrap();
    }
    // Git may still know it when its folder is gone.
    fs::remove_dir_all(&inner).unwrap();
    assert_eq!(
        fixture.with(|repo| worktrees::remove(repo, &outer, false)),
        Ok(())
    );

    // The repository moves into its worktree.
    let outer = add_worktree(&fixture, "outer2");
    fs::rename(&fixture.repo, inner.replace("outer", "outer2")).unwrap();
    let main = beside(&fixture, &format!("outer2{MAIN_SEPARATOR}inner"));
    fixture.repo = main.clone().into();
    fixture.run(&["worktree", "repair", &outer]);
    let other = add_worktree(&fixture, "third");
    fixture.repo = other.into();
    for force in [false, true] {
        let result = fixture.with(|repo| worktrees::remove(repo, &outer, force));
        assert_eq!(result, Err(OpsError::WorktreeInside(main.clone())));
    }
    assert!(fs::exists(format!("{main}/.git/HEAD")).unwrap());
}

/// Wherever the folder of git is. A repository that has moved needs a repair first, and git says so.
#[test]
fn a_worktree_of_any_repository_is_removed() {
    let remove =
        |fixture: &Fixture, path: &str| fixture.with(|repo| worktrees::remove(repo, path, false));
    for name in ["relative", "apart", "linked", "moved", "submodule"] {
        let mut fixture = Fixture::with_conflict("ops-worktree-place");
        let git_folder = beside(&fixture, "git");
        match name {
            "relative" => {
                fixture.run(&["config", "worktree.useRelativePaths", "true"]);
            }
            "apart" => {
                fixture.run(&["init", "-q", "--separate-git-dir", &git_folder]);
            }
            "linked" => {
                #[cfg(unix)]
                {
                    let old = fixture.repo.join(".git");
                    fs::rename(&old, &git_folder).unwrap();
                    std::os::unix::fs::symlink(&git_folder, old).unwrap();
                }
            }
            "submodule" => {
                let own = fixture.repo.to_str().unwrap().to_owned();
                fixture.repo = fixture.folder.join("super");
                fs::create_dir(&fixture.repo).unwrap();
                fixture.run(&["init", "-q"]);
                let add = ["submodule", "--quiet", "add", &own, "sub"];
                fixture.run(&[&["-c", "protocol.file.allow=always"], &add[..]].concat());
                fixture.repo.push("sub");
                fixture.run(&["branch", "other", "origin/other"]);
            }
            _ => {}
        }
        let [one, two] = ["one", "two"].map(|name| add_worktree(&fixture, name));
        if name == "moved" {
            let moved = fixture.folder.join("elsewhere");
            fs::rename(&fixture.repo, &moved).unwrap();
            fixture.repo = moved;
            assert!(has_failed(&remove(&fixture, &one)));
            assert!(fs::exists(format!("{one}/file")).unwrap());
            fixture.run(&["worktree", "repair", &one, &two]);
        }
        assert_eq!(remove(&fixture, &one), Ok(()), "{name}");
        let top = std::mem::replace(&mut fixture.repo, two.clone().into());
        let three = add_worktree(&fixture, "three");
        assert_eq!(remove(&fixture, &three), Ok(()), "{name}");
        fixture.repo = top;
        assert_eq!(remove(&fixture, &two), Ok(()), "{name}");
        for path in [one, two, three] {
            assert!(!fs::exists(path).unwrap(), "{name}");
        }
    }
}

/// Git forgets the worktree all the same, so the rest of its folder is the user's to delete.
#[cfg(unix)]
#[test]
fn a_worktree_that_cannot_be_deleted_is_forgotten() {
    use std::os::unix::fs::PermissionsExt;

    let fixture = Fixture::with_conflict("ops-worktree-stuck");
    let ignored = fixture.with(|repo| ignore(repo, "/stuck/", IgnoreFile::InfoExclude));
    assert_eq!(ignored, Ok(()));
    let path = add_worktree(&fixture, "linked");
    let stuck = format!("{path}/stuck");
    fs::create_dir(&stuck).unwrap();
    fs::write(format!("{stuck}/x"), "x").unwrap();
    let set_mode = |mode| fs::set_permissions(&stuck, fs::Permissions::from_mode(mode)).unwrap();
    set_mode(0o555);
    let remove = || fixture.with(|repo| worktrees::remove(repo, &path, false));
    let (result, again) = (remove(), remove());
    set_mode(0o755);
    assert!(has_failed(&result), "{result:?}");
    assert_eq!(again, Err(OpsError::NotAWorktree(path.clone())));
    assert_eq!(worktree_list(&fixture).len(), 1);
    assert!(fs::exists(format!("{stuck}/x")).unwrap());
}

/// A cancel before a git leaves everything as it was.
#[test]
fn worktrees_change_nothing_after_a_cancel() {
    for links in [Links::Inside, Links::Refuse] {
        for last in 1..=3 {
            let mut fixture = Fixture::with_conflict("ops-worktree-cancel");
            fixture.rules.links = links;
            let linked = add_worktree(&fixture, "linked");
            let new = beside(&fixture, "new");
            let operations: [(usize, Operation); 2] = [
                (2, &|repo| {
                    worktrees::add(repo, &new, &from_branch("other"), Some("new"))
                }),
                (3, &|repo| worktrees::remove(repo, &linked, true)),
            ];
            for (_, operation) in operations.into_iter().filter(|(count, _)| last <= *count) {
                fixture.cancel = CancelToken::new();
                let before = (fixture.everything(), worktree_list(&fixture));
                let gits = Cell::new(0);
                let mut prepare = |_: &mut _| {
                    gits.set(gits.get() + 1);
                    if gits.get() == last {
                        fixture.cancel.cancel();
                    }
                };
                let result = fixture.with_prepared(&mut prepare, operation);
                assert_eq!((result, gits.get()), (Err(CANCELLED), last));
                assert_eq!((fixture.everything(), worktree_list(&fixture)), before);
                assert!(fs::exists(format!("{linked}/file")).unwrap());
                assert!(!fs::exists(&new).unwrap());
            }
        }
    }
}

// MARK: - Cost

/// The user waits for each git. Those that a cancel stops and the others, without a journal: one asks for what git is
/// in the middle of.
#[test]
fn an_operation_starts_no_git_that_it_does_not_need() {
    let mut fixture = with_changes("ops-gits");
    let head = RefCell::new(String::new());
    let staged = owned(&["staged"]);
    let rows: [(&str, usize, usize, Operation); 13] = [
        ("stage", 2, 2, &|repo| stage(repo, Some(&staged))),
        ("stage all", 2, 2, &|repo| stage(repo, None)),
        ("unstage", 2, 2, &|repo| unstage(repo, Some(&staged))),
        ("commit", 2, 3, &|repo| {
            stage(repo, None)?;
            commit(repo, b"x", Signing::Default)
        }),
        ("amend", 2, 3, &|repo| amend(repo, None, Signing::Default)),
        ("edit", 5, 5, &|repo| {
            edit_message(repo, &head.borrow(), b"x", Signing::Default)
        }),
        ("checkout", 2, 6, &|repo| {
            checkout(repo, &branch("side"), Changes::Carry)
        }),
        ("files", 1, 4, &|repo| checkout_files(repo, &staged, "side")),
        ("create", 2, 2, &|repo| {
            create_branch(repo, "new", "side", false)
        }),
        ("rename", 2, 2, &|repo| rename_branch(repo, "side", "new")),
        ("delete", 2, 2, &|repo| delete_branch(repo, "side", true)),
        ("tag", 2, 2, &|repo| create_tag(repo, "v1", "side", None)),
        ("delete tag", 2, 2, &|repo| delete_tag(repo, "v0")),
    ];
    for (name, inside, refuse, operation) in rows {
        for (links, expected) in [(Links::Inside, inside), (Links::Refuse, refuse)] {
            drop(fixture);
            fixture = with_changes("ops-gits");
            fixture.run(&["tag", "v0"]);
            head.replace(fixture.run(&["rev-parse", "HEAD"]));
            fixture.rules.links = links;
            let gits = Cell::new(0);
            let result = fixture.with_prepared(&mut |_| gits.set(gits.get() + 1), |repo| {
                repo.journal = None;
                operation(repo)
            });
            assert_eq!(result, Ok(()), "{name}");
            let own = if name == "commit" { 2 } else { 0 };
            assert_eq!(gits.get() - own, expected, "{name} {links:?}");
            assert_eq!(fixture.late_gits.get(), 0, "{name}");
        }
    }
}

/// The same for what writes files and worktrees. The git that stages a resolved file runs by itself.
#[test]
fn files_and_worktrees_start_no_git_that_they_do_not_need() {
    type Operation<'a> = &'a dyn Fn(&mut Repo, &str, &str) -> Result<(), OpsError>;
    let rows: [(&str, [usize; 2], usize, Operation); 9] = [
        ("resolve", [0, 2], 1, &|repo, _, _| {
            resolve(repo, "file", None)
        }),
        ("merge tool", [1, 3], 0, &|repo, _, _| {
            merge_tool(repo, "file", None)
        }),
        ("ignore", [1, 1], 0, &|repo, _, _| {
            ignore(repo, "a", IgnoreFile::Gitignore)
        }),
        ("exclude", [1, 1], 0, &|repo, _, _| {
            ignore(repo, "a", IgnoreFile::InfoExclude)
        }),
        ("optimize", [1, 1], 0, &|repo, _, _| optimize(repo)),
        ("add branch", [2, 2], 0, &|repo, new, _| {
            worktrees::add(repo, new, &from_branch("other"), None)
        }),
        ("add commit", [1, 1], 0, &|repo, new, head| {
            worktrees::add(repo, new, &from_commit(head), None)
        }),
        ("remove", [3, 3], 0, &|repo, new, _| {
            worktrees::remove(repo, &new.replace("new", "linked"), false)
        }),
        ("prune", [2, 2], 0, &|repo, _, _| worktrees::prune(repo)),
    ];
    for (name, expected, late, operation) in rows {
        for (links, expected) in [Links::Inside, Links::Refuse].into_iter().zip(expected) {
            let mut fixture = with_conflict_at("ops-files-gits", "file");
            fixture.rules.links = links;
            fixture.run(&["config", "merge.tool", "own"]);
            fixture.run(&["config", "mergetool.own.cmd", "true"]);
            fixture.run(&["config", "mergetool.own.trustExitCode", "true"]);
            let linked = beside(&fixture, "linked");
            fixture.run(&["worktree", "add", "-q", "--detach", &linked]);
            let (new, head) = (beside(&fixture, "new"), fixture.run(&["rev-parse", "HEAD"]));
            let gits = Cell::new(0);
            let result = fixture.with_prepared(&mut |_| gits.set(gits.get() + 1), |repo| {
                repo.journal = None;
                operation(repo, &new, &head)
            });
            assert_eq!(result, Ok(()), "{name}");
            let started = (gits.get(), fixture.late_gits.get());
            assert_eq!(started, (expected, late), "{name} {links:?}");
        }
    }
}

const NEW_FILE: &[u8] = b"diff --git a/new b/new\nnew file mode 100644\n--- /dev/null\n+++ b/new\n\
    @@ -0,0 +1 @@\n+1\n";

/// Each adds a file.
fn mails_of(count: usize) -> Vec<u8> {
    let patch = str::from_utf8(NEW_FILE).unwrap();
    let mails = (0..count).map(|number| {
        let patch = patch.replace("new\n", &format!("new{number}\n"));
        let patch = patch.replace("/new ", &format!("/new{number} "));
        let zeros = "0".repeat(40);
        format!(
            "From {zeros} Mon Sep 17 00:00:00 2001\nFrom: a <a@x>\nSubject: x\n\n---\n{patch}\n"
        )
    });
    mails.collect::<String>().into()
}

/// Reads the rows from `commit` on, and turns them round.
fn arrange(repo: &mut Repo, commit: String) -> Result<(), OpsError> {
    let todo = rebase_todo::todo(&mut repo.gits, &Source::From(commit))?;
    let folder = std::path::Path::new(repo.folder).join("../rows");
    fs::create_dir(&folder).unwrap();
    let rows = todo.rows.iter().rev().map(|row| rebase_todo::Step {
        commit: row.commit.clone(),
        action: Action::Pick,
        new_message: None,
    });
    let request = Request {
        base: todo.base,
        title: todo.title,
        folder,
        rows: rows.collect(),
    };
    let result = rebase_todo::rebase(repo, &request)?;
    assert_eq!(result, rebase_todo::Outcome::Done);
    Ok(())
}

/// The same for what moves the branch, with those that a cancel does not stop.
#[test]
fn history_starts_no_git_that_it_does_not_need() {
    let _turn = one_at_a_time();
    let stopped_by = |fixture: &Fixture, verb: &[&str]| {
        fixture.run(&["checkout", "-q", "-B", "other", "main~2"]);
        fixture.commit("file", "other\n", "Other");
        fixture.run(&["checkout", "-q", "main"]);
        assert!(fixture.try_run(verb).is_none());
    };
    let none: &dyn Fn(&Fixture) = &|_| ();
    let picks = ["cherry-pick", "other", "side"];
    let picks: &dyn Fn(&Fixture) = &|fixture| stopped_by(fixture, &picks);
    let merges: &dyn Fn(&Fixture) = &|fixture| stopped_by(fixture, &["merge", "other"]);
    let rebases: &dyn Fn(&Fixture) = &|fixture| stopped_by(fixture, &["rebase", "other"]);
    let patches: &dyn Fn(&Fixture) = &|fixture| {
        fixture.run(&["config", "rebase.backend", "apply"]);
    };
    let patches_stopped: &dyn Fn(&Fixture) =
        &|fixture| stopped_by(fixture, &["rebase", "--apply", "other"]);
    let changes: &dyn Fn(&Fixture) = &|fixture| fixture.write("file", "changed\n");
    let stashed: &dyn Fn(&Fixture) = &|fixture| {
        fixture.write("file", "changed\n");
        fixture.run(&["stash", "push", "-q"]);
    };
    let ids = RefCell::new((String::new(), String::new()));
    let stash = || ids.borrow().0.clone();
    let commit = || ids.borrow().1.clone();
    let go = |operation, step| move |repo: &mut Repo| sequencer(repo, Some(operation), step);
    type Row<'a> = (&'a str, usize, usize, &'a dyn Fn(&Fixture), Operation<'a>);
    let rows: [Row; 35] = [
        ("merge", 2, 6, none, &|repo| merge(repo, "side", None, None)),
        ("merge here", 3, 7, none, &|repo| {
            merge(repo, "side", None, Some("refs/heads/main"))
        }),
        ("forward", 2, 6, none, &|repo| {
            fast_forward(repo, "main", "refs/heads/main")
        }),
        ("forward other", 2, 2, none, &|repo| {
            fast_forward(repo, "back", "refs/heads/main")
        }),
        ("pick", 2, 8, none, &|repo| {
            cherry_pick(repo, &owned(&["side"]), None)
        }),
        ("revert", 2, 8, none, &|repo| revert(repo, "main", None)),
        ("soft reset", 2, 2, none, &|repo| {
            reset(repo, "side", ResetMode::Soft, None)
        }),
        ("hard reset", 2, 6, none, &|repo| {
            reset(repo, "side", ResetMode::Hard, None)
        }),
        ("rebase", 3, 11, none, &|repo| rebase(repo, "side", false)),
        ("rebase of patches", 6, 13, patches, &|repo| {
            rebase(repo, "side", false)
        }),
        ("rebase, nothing stashed", 6, 15, none, &|repo| {
            rebase(repo, "side", true)
        }),
        ("rebase, stashed", 16, 25, changes, &|repo| {
            rebase(repo, "side", true)
        }),
        (
            "abort a merge",
            1,
            8,
            merges,
            &go(Stopped::Merge, Step::Abort),
        ),
        (
            "abort a rebase",
            1,
            8,
            rebases,
            &go(Stopped::Rebase, Step::Abort),
        ),
        (
            "abort picks",
            1,
            7,
            picks,
            &go(Stopped::CherryPick, Step::Abort),
        ),
        (
            "skip in a rebase",
            3,
            12,
            rebases,
            &go(Stopped::Rebase, Step::Skip),
        ),
        (
            "skip in a rebase of patches",
            6,
            12,
            patches_stopped,
            &go(Stopped::Rebase, Step::Skip),
        ),
        (
            "skip a pick",
            2,
            15,
            picks,
            &go(Stopped::CherryPick, Step::Skip),
        ),
        ("add remote", 1, 1, none, &|repo| {
            remotes::add(repo, "up", "x")
        }),
        ("remove remote", 1, 1, none, &|repo| {
            remotes::remove(repo, "old")
        }),
        ("rename remote", 1, 1, none, &|repo| {
            remotes::rename(repo, "old", "up")
        }),
        ("set url", 1, 1, none, &|repo| {
            remotes::set_url(repo, "old", "y")
        }),
        ("upstream", 1, 1, none, &|repo| {
            remotes::set_upstream(repo, "side", "back")
        }),
        ("moved", 1, 1, none, &|repo| {
            let result = merge(repo, "side", None, Some("HEAD"));
            assert_eq!(result, Err(OpsError::HeadMoved("HEAD".into())));
            Ok(())
        }),
        ("stash", 3, 6, changes, &|repo| push(repo, None, None)),
        ("stash a file", 4, 7, changes, &|repo| {
            push(repo, None, Some(&owned(&["file"])))
        }),
        ("apply", 3, 7, stashed, &|repo| {
            apply(repo, &stash(), false).map(drop)
        }),
        ("pop", 4, 8, stashed, &|repo| {
            apply(repo, &stash(), true).map(drop)
        }),
        ("drop", 2, 2, stashed, &|repo| drop_stash(repo, &stash())),
        ("restore", 1, 5, stashed, &|repo| {
            restore_file(repo, &stash(), &"file".into(), false)
        }),
        ("patch", 6, 6, none, &|repo| {
            patch::apply(repo, NEW_FILE).map(drop)
        }),
        ("mail", 10, 13, none, &|repo| {
            patch::apply_mails(repo, &mails_of(1), 1)
        }),
        ("mails", 13, 16, none, &|repo| {
            patch::apply_mails(repo, &mails_of(2), 2)
        }),
        ("rows", 5, 5, none, &|repo| {
            rebase_todo::todo(&mut repo.gits, &Source::From(commit())).map(drop)
        }),
        ("rows and rebase", 15, 24, changes, &|repo| {
            arrange(repo, commit())
        }),
    ];
    for (name, inside, refuse, prepare, operation) in rows {
        for (links, expected) in [(Links::Inside, inside), (Links::Refuse, refuse)] {
            let mut fixture = Fixture::new("ops-history-gits");
            fixture.commit("file", "1\n", "Add");
            fixture.run(&["checkout", "-q", "-b", "side"]);
            fixture.commit("side", "1\n", "Side");
            fixture.run(&["checkout", "-q", "main"]);
            fixture.run(&["branch", "back"]);
            fixture.commit("main", "1\n", "Main");
            fixture.commit("file", "2\n", "Main 2");
            fixture.run(&["remote", "add", "old", "x"]);
            prepare(&fixture);
            let top = fixture.try_run(&["rev-parse", "-q", "--verify", "refs/stash"]);
            ids.replace((top.unwrap_or_default(), id(&fixture, "main~1")));
            fixture.rules.links = links;
            let gits = Cell::new(0);
            let result = fixture.with_prepared(&mut |_| gits.set(gits.get() + 1), |repo| {
                repo.journal = None;
                operation(repo)
            });
            assert_eq!(result, Ok(()), "{name}");
            let all = gits.get() + fixture.late_gits.get();
            assert_eq!(all, expected, "{name} {links:?}");
        }
    }
}

// MARK: - Links

#[cfg(unix)]
mod links {
    use std::os::unix::fs::symlink;
    use std::path::{Path, PathBuf};

    use serde_json::json;

    use super::*;
    use crate::repository::git_is_before;

    /// Makes `path` in the worktree a link to a folder outside that has a file `x`. Gives that folder.
    fn link_outside(fixture: &Fixture, path: &str) -> PathBuf {
        let link = fixture.repo.join(path);
        if link.is_dir() {
            fs::remove_dir_all(&link).unwrap();
        }
        fs::create_dir_all(link.parent().unwrap()).unwrap();
        let outside = fixture.folder.join("outside");
        fs::create_dir(&outside).unwrap();
        fs::write(outside.join("x"), "OUTSIDE\n").unwrap();
        symlink(&outside, link).unwrap();
        outside
    }

    fn assert_untouched(outside: &Path) {
        let names: Vec<_> = fs::read_dir(outside)
            .unwrap()
            .map(|entry| entry.unwrap().file_name())
            .collect();
        assert_eq!(names, ["x"]);
        assert_eq!(fs::read(outside.join("x")).unwrap(), b"OUTSIDE\n");
    }

    /// `incoming` adds `path`, and `main` has none of its folders.
    fn with_incoming(name: &str, path: &str, links: Links) -> Fixture {
        let mut fixture = Fixture::new(name);
        fixture.rules.links = links;
        fs::create_dir(fixture.repo.join("d")).unwrap();
        fixture.commit("d/x", "1\n", "Add");
        fixture.run(&["checkout", "-q", "-b", "incoming"]);
        let file = fixture.repo.join(path);
        fs::create_dir_all(file.parent().unwrap()).unwrap();
        fixture.commit(path, "INCOMING\n", "Incoming");
        fixture.run(&["checkout", "-q", "main"]);
        fixture
    }

    fn inside_link(path: &str) -> OpsError {
        OpsError::PathInsideLink(path.into())
    }

    /// A conflict in `d/x`, whose folder somebody then swaps for a link.
    fn with_linked_conflict(links: Links) -> (Fixture, PathBuf) {
        let mut fixture = with_conflict_at("ops-link-resolve", "d/x");
        fixture.rules.links = links;
        let outside = link_outside(&fixture, "d");
        (fixture, outside)
    }

    #[test]
    fn a_conflict_is_not_resolved_below_a_link() {
        for links in [Links::Inside, Links::Refuse] {
            let (fixture, outside) = with_linked_conflict(links);
            for path in ["d/x", "d/new/y"] {
                let operations: [Operation; 4] = [
                    &|repo| resolve(repo, path, Some(b"x")),
                    &|repo| resolve(repo, path, None),
                    &|repo| write_conflict(repo.folder, path, repo.rules, b"x"),
                    &|repo| merge_tool(repo, path, None),
                ];
                for operation in operations {
                    assert_refused(&fixture, &inside_link(path), operation);
                    assert_untouched(&outside);
                }
            }
            assert_eq!(resolved(&fixture), [""; 0]);
        }
    }

    /// The file itself became a link: it goes where the Mac app lets it go, and what it leads to stays.
    #[test]
    fn a_link_in_the_place_of_a_conflict_is_not_followed() {
        for links in [Links::Inside, Links::Refuse] {
            for target in ["outside/x", "outside", "nowhere"] {
                for content in [Some(&b"both\n"[..]), None] {
                    let mut fixture = with_conflict_at("ops-link-file", "file");
                    fixture.rules.links = links;
                    let outside = fixture.folder.join("outside");
                    fs::create_dir(&outside).unwrap();
                    fs::write(outside.join("x"), "OUTSIDE\n").unwrap();
                    super::link(&fixture, "file", &format!("../{target}"));
                    let resolve: Operation = &|repo| resolve(repo, "file", content);
                    let refused = OpsError::UnsafePath("file".into());
                    if links == Links::Refuse {
                        assert_refused(&fixture, &refused, resolve);
                        assert_refused(&fixture, &refused, &|repo| {
                            write_conflict(repo.folder, "file", repo.rules, b"x")
                        });
                    }
                    // The program writes through it.
                    assert_refused(&fixture, &refused, &|repo| merge_tool(repo, "file", None));
                    if links == Links::Inside {
                        assert_eq!(fixture.with(resolve), Ok(()));
                        let file = fixture.repo.join("file");
                        assert!(!file.is_symlink());
                        assert_eq!(fs::read(file).ok().as_deref(), content);
                    }
                    assert_untouched(&outside);
                    assert!(!fixture.folder.join("nowhere").exists());
                }
            }
        }
        // The copy that git keeps.
        let fixture = with_conflict_at("ops-link-orig", "file");
        let outside = link_outside(&fixture, "file.orig");
        let refused = OpsError::UnsafePath("file.orig".into());
        assert_refused(&fixture, &refused, &|repo| merge_tool(repo, "file", None));
        assert_untouched(&outside);
    }

    #[test]
    fn a_line_is_not_written_through_a_link() {
        for links in [Links::Inside, Links::Refuse] {
            for (file, path, target) in [
                (IgnoreFile::Gitignore, ".gitignore", "x"),
                (IgnoreFile::Gitignore, ".gitignore", "nowhere"),
                (IgnoreFile::InfoExclude, ".git/info/exclude", "x"),
                (IgnoreFile::InfoExclude, ".git/info", ""),
            ] {
                let mut fixture = Fixture::new("ops-link-ignore");
                fixture.commit("file", "1\n", "Add");
                fixture.rules.links = links;
                let outside = fixture.folder.join("outside");
                fs::create_dir(&outside).unwrap();
                fs::write(outside.join("x"), "OUTSIDE\n").unwrap();
                let link = fixture.repo.join(path);
                if link.is_dir() {
                    fs::remove_dir_all(&link).unwrap();
                }
                super::link(&fixture, path, outside.join(target).to_str().unwrap());
                let before = fixture.everything();
                let result = fixture.with(|repo| ignore(repo, "/a", file));
                assert!(matches!(result, Err(OpsError::UnsafePath(_))), "{result:?}");
                assert_eq!(fixture.everything(), before);
                assert_untouched(&outside);
                assert!(link.is_symlink());
            }
        }
    }

    /// Git follows such a link: it empties the folder that it leads to, or with `Links::Refuse` could go into it.
    #[test]
    fn a_worktree_that_is_a_link_or_holds_one_is_not_removed() {
        for links in [Links::Inside, Links::Refuse] {
            for force in [false, true] {
                let mut fixture = Fixture::with_conflict("ops-link-worktree");
                fixture.rules.links = links;
                let remove = |path: &str| fixture.with(|repo| worktrees::remove(repo, path, force));
                let swapped = add_worktree(&fixture, "swapped");
                let real = beside(&fixture, "real");
                fs::rename(&swapped, &real).unwrap();
                symlink(&real, &swapped).unwrap();
                assert_eq!(remove(&swapped), Err(inside_link(&swapped)));
                assert!(fs::exists(format!("{real}/file")).unwrap());
                assert_eq!(worktree_list(&fixture).len(), 2);

                let holding = add_worktree(&fixture, "holding");
                fixture.run(&["config", "core.excludesFile", ".git/info/exclude"]);
                let own = fixture.with(|repo| ignore(repo, "deep", IgnoreFile::InfoExclude));
                assert_eq!(own, Ok(()));
                fs::create_dir_all(format!("{holding}/deep/er")).unwrap();
                let link = format!("{holding}/deep/er/j");
                let outside = link_outside(&fixture, &link);
                if links == Links::Refuse {
                    assert_eq!(remove(&holding), Err(inside_link(&link)));
                    assert!(fs::exists(format!("{holding}/file")).unwrap());
                } else {
                    // Git removes the link itself.
                    assert_eq!(remove(&holding), Ok(()));
                    assert!(!fs::exists(&holding).unwrap());
                }
                assert_untouched(&outside);
            }
        }
    }

    /// A folder on the way is swapped for a link to where another worktree has the same name. Git looks whether it is
    /// the one that it knows.
    #[test]
    fn a_worktree_of_another_repository_is_not_removed() {
        let fixture = Fixture::with_conflict("ops-link-foreign");
        let other = Fixture::with_conflict("ops-link-foreign-other");
        for fixture in [&fixture, &other] {
            fs::create_dir(beside(fixture, "folder")).unwrap();
            let path = beside(fixture, "folder/wt");
            let add = |repo: &mut Repo| worktrees::add(repo, &path, &from_branch("other"), None);
            assert_eq!(fixture.with(add), Ok(()));
        }
        let folder = beside(&fixture, "folder");
        fs::rename(&folder, beside(&fixture, "moved")).unwrap();
        symlink(beside(&other, "folder"), &folder).unwrap();
        for force in [false, true] {
            let path = format!("{folder}/wt");
            let result = fixture.with(|repo| worktrees::remove(repo, &path, force));
            assert!(has_failed(&result), "{result:?}");
        }
        assert!(fs::exists(beside(&other, "folder/wt/file")).unwrap());
    }

    /// Git takes what such a link leads to for its own: it deletes the worktree of another repository, and when that
    /// folder is away, all that the other one knows of it, such as what is staged there.
    #[test]
    fn no_worktree_is_reached_through_a_link_in_the_folder_of_git() {
        for (link, target) in [
            ("repo/.git/worktrees/x", ".git/worktrees/foreign"),
            ("repo/.git/worktrees", ".git/worktrees"),
        ] {
            for is_away in [false, true] {
                let mut fixture = Fixture::with_conflict("ops-link-record");
                let other = Fixture::with_conflict("ops-link-record-other");
                let foreign = add_worktree(&other, "foreign");
                let away = beside(&other, "away");
                let link = beside(&fixture, link);
                fs::create_dir_all(Path::new(&link).parent().unwrap()).unwrap();
                symlink(other.repo.join(target), &link).unwrap();
                assert_eq!(worktree_list(&fixture)[1].0, foreign);
                if is_away {
                    fs::rename(&foreign, &away).unwrap();
                }
                for links in [Links::Inside, Links::Refuse] {
                    fixture.rules.links = links;
                    let refused = Err(inside_link(&link));
                    assert_eq!(fixture.with(worktrees::prune), refused);
                    for force in [false, true] {
                        let result = fixture.with(|repo| worktrees::remove(repo, &foreign, force));
                        assert_eq!(result, refused);
                    }
                }
                if is_away {
                    fs::rename(&away, &foreign).unwrap();
                }
                assert!(fs::exists(format!("{foreign}/file")).unwrap());
                assert!(other.repo.join(".git/worktrees/foreign/index").exists());
            }
        }
    }

    /// Git leaves what a link further below leads to alone, but it would follow a junction.
    #[test]
    fn a_link_of_the_users_template_is_in_the_way_only_where_git_follows_it() {
        let mut fixture = Fixture::with_conflict("ops-link-template");
        let hooks = fixture.folder.join("hooks");
        fs::create_dir(&hooks).unwrap();
        fs::write(hooks.join("own"), "x").unwrap();
        for links in [Links::Refuse, Links::Inside] {
            fixture.rules.links = links;
            let path = add_worktree(&fixture, "new");
            let submodule = fixture.repo.join(".git/worktrees/new/modules/sub");
            fs::create_dir_all(&submodule).unwrap();
            symlink(&hooks, submodule.join("hooks")).unwrap();
            // Git removes a worktree with submodules only by force.
            let results = [
                fixture.with(worktrees::prune),
                fixture.with(|repo| worktrees::remove(repo, &path, true)),
            ];
            let link = beside(&fixture, "repo/.git/worktrees/new/modules/sub/hooks");
            if links == Links::Refuse {
                assert_eq!(results, [(); 2].map(|()| Err(inside_link(&link))));
                fixture.run(&["worktree", "remove", "--force", "--", &path]);
            } else {
                assert_eq!(results, [Ok(()), Ok(())]);
            }
            assert!(!fs::exists(&path).unwrap() && hooks.join("own").exists());
            fixture.run(&["branch", "-D", "new"]);
        }
    }

    #[test]
    fn a_worktree_goes_below_a_link_only_where_the_rules_let_it() {
        for links in [Links::Inside, Links::Refuse] {
            let mut fixture = Fixture::with_conflict("ops-link-worktree-add");
            fixture.rules.links = links;
            let outside = fixture.folder.join("outside");
            fs::create_dir_all(outside.join("deep")).unwrap();
            symlink(&outside, fixture.folder.join("j")).unwrap();
            for name in ["j/new", "j/deep/new"] {
                let path = beside(&fixture, name);
                let add: Operation =
                    &|repo| worktrees::add(repo, &path, &from_branch("other"), None);
                if links == Links::Refuse {
                    assert_refused(&fixture, &inside_link(&path), add);
                    assert!(!fs::exists(&path).unwrap());
                } else {
                    // Many Macs have a link on the way to the user's projects.
                    assert_eq!(fixture.with(add), Ok(()));
                    fixture.run(&["worktree", "remove", "--", &path]);
                }
            }
            // The link itself is in the way, also one that leads nowhere.
            symlink("nowhere", fixture.folder.join("dangling")).unwrap();
            for name in ["j", "dangling"] {
                let path = beside(&fixture, name);
                let expected = invalid(NameKind::WorktreePath, &path);
                assert_refused(&fixture, &expected, &|repo| {
                    worktrees::add(repo, &path, &from_branch("other"), None)
                });
            }
            assert!(!fixture.folder.join("nowhere").exists());
        }
    }

    /// A link that git does not see as one, such as a junction, would lead it out.
    #[test]
    fn a_checkout_that_would_write_below_a_link_is_refused() {
        let commit = || Target::Commit("incoming".into());
        let new = || Target::Tracking {
            branch: "incoming".into(),
            name: "new".into(),
        };
        // What comes in.
        for changes in [Changes::None, Changes::Carry, Changes::Stash] {
            for target in [branch("incoming"), commit(), new()] {
                let fixture = with_incoming("ops-link-in", "j/x", Links::Refuse);
                // Only the branch comes with something. HEAD of a tag of this name does not.
                fixture.run(&["tag", "incoming", "main"]);
                let outside = link_outside(&fixture, "j");
                assert_refused(&fixture, &inside_link("j/x"), &|repo| {
                    checkout(repo, &target, changes)
                });
                assert_untouched(&outside);
            }
        }
        // What goes along. The target leaves it alone.
        let operations: [Operation; 4] = [
            &|repo| checkout(repo, &branch("incoming"), Changes::Carry),
            &|repo| checkout(repo, &branch("incoming"), Changes::Stash),
            &|repo| checkout(repo, &commit(), Changes::Carry),
            &|repo| create_branch(repo, "new", "incoming", true),
        ];
        for operation in operations {
            let fixture = with_incoming("ops-link-along", "other", Links::Refuse);
            let outside = link_outside(&fixture, "d");
            assert_refused(&fixture, &inside_link("d/x"), operation);
            assert_untouched(&outside);
        }
        // Without a commit there is nothing to compare with.
        let fixture = with_incoming("ops-link-unborn", "j/x", Links::Refuse);
        fixture.run(&["checkout", "-q", "--orphan", "new"]);
        fixture.run(&["rm", "-q", "-r", "-f", "."]);
        let outside = link_outside(&fixture, "j");
        let result = fixture.with(|repo| checkout(repo, &branch("incoming"), Changes::Carry));
        assert_eq!(result, Err(inside_link("j/x")));
        assert_untouched(&outside);
        // Nothing of it is below the link here.
        let fixture = with_incoming("ops-link-beside", "other", Links::Refuse);
        let outside = link_outside(&fixture, "j");
        for changes in [Changes::Carry, Changes::Stash] {
            for name in ["incoming", "main"] {
                let result = fixture.with(|repo| checkout(repo, &branch(name), changes));
                assert_eq!(result, Ok(()));
                assert_untouched(&outside);
                assert!(fixture.repo.join("j").is_symlink());
            }
        }
    }

    #[test]
    fn files_of_a_revision_that_would_replace_a_link_are_refused() {
        for (tracked, link, paths, refused) in [
            // Below it: as a file, as the link itself, and as everything.
            ("j/x", "j", ["j/x", "j", "."], "j/x"),
            // In the place of the file.
            ("d/j", "d/j", ["d/j", "d", "."], "d/j"),
            // In a folder that is in the place of the file.
            ("a", "a/b/j", ["a", ".", "a"], "a/b/j"),
        ] {
            let fixture = with_incoming("ops-link-files", tracked, Links::Refuse);
            fixture.run(&["tag", "incoming", "main"]);
            let outside = link_outside(&fixture, link);
            for path in paths {
                assert_refused(&fixture, &inside_link(refused), &|repo| {
                    checkout_files(repo, &owned(&[path]), "incoming")
                });
                assert_untouched(&outside);
            }
        }
    }

    #[test]
    fn paths_below_a_link_are_refused() {
        let fixture = with_incoming("ops-link-paths", "other", Links::Refuse);
        let outside = link_outside(&fixture, "j");
        for path in ["j/x", "d/../j/x", "j//x", "../x"] {
            let paths = owned(&["d/x", path]);
            let operations: [Operation; 3] = [
                &|repo| stage(repo, Some(&paths)),
                &|repo| unstage(repo, Some(&paths)),
                &|repo| checkout_files(repo, &paths, "HEAD"),
            ];
            for operation in operations {
                assert_refused(&fixture, &inside_link(path), operation);
            }
        }
        // The link itself is an entry of the worktree.
        let link = owned(&["j"]);
        assert_eq!(fixture.with(|repo| stage(repo, Some(&link))), Ok(()));
        assert_eq!(status(&fixture), "A  j");
        assert_untouched(&outside);
    }

    /// Git puts back what it stashed for the merge.
    #[test]
    fn a_commit_that_brings_files_back_below_a_link_is_refused() {
        // Staged, only changed, and untracked is in the third parent of a stash that somebody else put there.
        for with_untracked in [false, true] {
            let mut fixture = Fixture::with_conflict("ops-link-commit");
            fixture.rules.links = Links::Refuse;
            fs::create_dir(fixture.repo.join("j")).unwrap();
            fixture.write("j/x", "STASHED\n");
            if with_untracked {
                fixture.run(&["stash", "push", "-q", "-u"]);
                let stash = fixture.run(&["rev-parse", "refs/stash"]);
                assert!(fixture.try_run(&["merge", "-q", "other"]).is_none());
                fixture.write(".git/MERGE_AUTOSTASH", &format!("{stash}\n"));
            } else {
                fixture.run(&["add", "-A"]);
                let merge = ["merge", "-q", "--autostash", "other"];
                assert!(fixture.try_run(&merge).is_none());
            }
            assert!(fixture.repo.join(".git/MERGE_AUTOSTASH").exists());
            fixture.write("file", "both\n");
            fixture.run(&["add", "file"]);
            let outside = link_outside(&fixture, "j");
            let operations: [Operation; 2] =
                [&|repo| commit(repo, b"Merge", Signing::Default), &|repo| {
                    amend(repo, None, Signing::Default)
                }];
            for operation in operations {
                assert_refused(&fixture, &inside_link("j/x"), operation);
            }
            // Nobody knows what git would do with this one.
            fixture.write(".git/MERGE_AUTOSTASH", "-x\n");
            let expected = invalid(NameKind::ObjectId, "MERGE_AUTOSTASH");
            assert_refused(&fixture, &expected, operations[0]);
            assert_untouched(&outside);
        }
    }

    /// Where git sees every link itself, nothing may lead it out either.
    #[test]
    fn git_does_not_follow_a_link_in_the_way() {
        for changes in [Changes::None, Changes::Carry, Changes::Stash] {
            for (tracked, link) in [("j/x", "j"), ("d/j", "d/j"), ("a", "a/b/j")] {
                let fixture = with_incoming("ops-inside", tracked, Links::Inside);
                let outside = link_outside(&fixture, link);
                let result = fixture.with(|repo| checkout(repo, &branch("incoming"), changes));
                assert_untouched(&outside);
                if changes == Changes::Stash {
                    // The link is in the stash, and does not fit any more.
                    let Err(OpsError::AutostashKept(Some(stash))) = &result else {
                        panic!("{tracked} {result:?}");
                    };
                    let files = ["ls-tree", "-r", "--name-only", &format!("{stash}^3")];
                    assert_eq!(fixture.run(&files), link);
                } else {
                    // Git refuses to lose it, but not a link that leads to the file that comes.
                    let is_link = fixture.repo.join(link).is_symlink();
                    assert!(result.is_ok() || is_link, "{tracked} {result:?}");
                }

                let fixture = with_incoming("ops-inside", tracked, Links::Inside);
                let outside = link_outside(&fixture, link);
                let paths = owned(&[tracked]);
                let result = fixture.with(|repo| checkout_files(repo, &paths, "incoming"));
                assert_untouched(&outside);
                assert_eq!(result, Ok(()));
                let file = fixture.repo.join(tracked);
                assert_eq!(fs::read(&file).unwrap(), b"INCOMING\n");
                assert!(file.symlink_metadata().unwrap().is_file());
                assert!(!fixture.repo.join(link).is_symlink());
            }
        }
    }

    /// Each brings `path` into `main`, where it is not: from `incoming`, or by a revert of the last commit.
    const BRINGING: [(&str, Start); 8] = [
        ("merge", |repo| merge(repo, "incoming", None, None)),
        ("no-ff", |repo| {
            merge(repo, "incoming", Some(MergeMode::NoFastForward), None)
        }),
        ("fast-forward", |repo| {
            fast_forward(repo, "main", "refs/heads/incoming")
        }),
        ("cherry-pick", |repo| {
            cherry_pick(repo, &owned(&["incoming"]), None)
        }),
        ("revert", |repo| revert(repo, "HEAD", None)),
        ("rebase", |repo| rebase(repo, "incoming", false)),
        ("stash and rebase", |repo| rebase(repo, "incoming", true)),
        ("reset", |repo| {
            reset(repo, "incoming", ResetMode::Hard, None)
        }),
    ];

    /// As `with_incoming`, for the operation `name` of `BRINGING`.
    fn before_bringing(name: &str, path: &str, links: Links) -> Fixture {
        let fixture = with_incoming(&format!("ops-bring-{links:?}"), path, links);
        match name {
            "revert" => {
                fixture.run(&["merge", "-q", "incoming"]);
                fixture.run(&["rm", "-q", "-r", path]);
                fixture.run(&["commit", "-q", "-m", "Remove"]);
            }
            "fast-forward" => {}
            // So that a rebase has something to replay.
            _ => drop(fixture.commit("own", "1\n", "Own")),
        }
        if name == "stash and rebase" {
            fixture.write("own", "2\n");
        }
        fixture
    }

    /// Where git sees every link itself: an untracked one in the way, at each place that it can have there.
    #[test]
    fn git_brings_nothing_through_a_link() {
        for (name, operation) in BRINGING {
            for (tracked, link) in [("j/x", "j"), ("d/j", "d/j"), ("a", "a/b/j")] {
                let fixture = before_bringing(name, tracked, Links::Inside);
                let outside = link_outside(&fixture, link);
                let result = fixture.with(operation);
                assert_untouched(&outside);
                if result.is_ok() {
                    let file = fixture.repo.join(tracked);
                    assert_eq!(fs::read(&file).unwrap(), b"INCOMING\n", "{name}");
                    assert!(file.symlink_metadata().unwrap().is_file());
                } else {
                    // Git does not lose what is untracked.
                    assert!(fixture.repo.join(link).is_symlink(), "{name} {result:?}");
                    if name == "stash and rebase" {
                        assert_eq!(status(&fixture).lines().next(), Some(" M own"));
                    }
                }
            }
        }
    }

    /// `incoming` adds two files to a folder that has another name on `main`, and there `d/sub/deep` is a link.
    #[test]
    fn a_folder_that_was_renamed_leads_nothing_through_a_link() {
        let _turn = one_at_a_time();
        let operations: [Operation; 4] = [
            &|repo| merge(repo, "incoming", None, None),
            &|repo| cherry_pick(repo, &owned(&["incoming"]), None),
            // Git merges a patch that does not fit, and never moves its files along.
            &|repo| {
                let mails = std::path::Path::new(repo.folder).join("../mails");
                patch::apply_mails(repo, &fs::read(mails).unwrap(), 1)
            },
            // Onto the commit with the other name.
            &|repo| {
                run_all(repo, &[&["checkout", "-q", "incoming"]])?;
                let todo = std::path::Path::new(repo.folder).join("../todo");
                let request = serde_json::from_slice(&fs::read(todo).unwrap()).unwrap();
                rebase_todo::rebase(repo, &request).map(drop)
            },
        ];
        for (number, operation) in operations.into_iter().enumerate() {
            for follows in [true, false] {
                let mut fixture = Fixture::new("ops-link-renamed");
                fixture.rules.directory_renames = follows;
                fs::create_dir_all(fixture.repo.join("old/sub")).unwrap();
                fixture.write("old/sub/a", "1\n2\n3\n4\n5\n6\n");
                fixture.commit("old/sub/b", "bbbb\n", "Add");
                fixture.run(&["checkout", "-q", "-b", "incoming"]);
                fixture.write("old/sub/a", "1\n2\n3\n4\n5\n6\n7\n");
                fs::create_dir(fixture.repo.join("old/sub/deep")).unwrap();
                fixture.write("old/sub/new", "new\n");
                fixture.commit("old/sub/deep/new", "new\n", "Incoming");
                fixture.run(&["checkout", "-q", "main"]);
                fs::create_dir(fixture.repo.join("d")).unwrap();
                fixture.run(&["mv", "old/sub", "d/sub"]);
                fixture.run(&["commit", "-q", "-m", "Rename"]);
                let mails = mails(&fixture, "main..incoming");
                fs::write(fixture.folder.join("mails"), mails).unwrap();
                let rows = fixture.folder.join("rows");
                fs::create_dir(&rows).unwrap();
                let row = json!({"commit": id(&fixture, "incoming"), "action": "pick",
                    "new_message": null});
                let todo = json!({"base": id(&fixture, "main"), "title": "", "folder": rows,
                    "rows": [row]});
                fs::write(fixture.folder.join("todo"), todo.to_string()).unwrap();
                let outside = link_outside(&fixture, "d/sub/deep");
                let result = fixture.with(operation);
                assert_untouched(&outside);
                assert!(fixture.repo.join("d/sub/deep").is_symlink());
                if follows && number != 2 {
                    assert!(has_failed(&result), "{result:?}");
                } else {
                    assert_eq!(result, Ok(()));
                    for name in ["old/sub/new", "old/sub/deep/new"] {
                        assert_eq!(fs::read(fixture.repo.join(name)).unwrap(), b"new\n");
                    }
                }
            }
        }
    }

    /// The same where git could take the link for a folder.
    #[test]
    fn what_comes_in_below_a_link_is_refused() {
        for (name, operation) in BRINGING {
            let fixture = before_bringing(name, "j/x", Links::Refuse);
            if !matches!(name, "fast-forward" | "revert") {
                // Git takes the tag of this name, not the branch.
                fixture.run(&["tag", "incoming", "incoming"]);
                fixture.run(&["branch", "-q", "-f", "incoming", "main"]);
            }
            let outside = link_outside(&fixture, "j");
            assert_refused(&fixture, &inside_link("j/x"), &operation);
            assert_untouched(&outside);
            fs::remove_file(fixture.repo.join("j")).unwrap();
            assert_eq!(fixture.with(operation), Ok(()), "{name}");
            assert_eq!(fs::read(fixture.repo.join("j/x")).unwrap(), b"INCOMING\n");
        }
    }

    fn commit_in(fixture: &Fixture, path: &str, text: &str) -> String {
        fs::create_dir_all(fixture.repo.join(path).parent().unwrap()).unwrap();
        fixture.commit(path, text, path)
    }

    fn remove(fixture: &Fixture, path: &str) -> String {
        fixture.run(&["rm", "-q", "-r", path]);
        fixture.run(&["commit", "-q", "-m", "Remove"]);
        head(fixture)
    }

    /// A listing of what two ends differ in names none of these.
    #[test]
    fn what_is_written_on_the_way_is_refused_below_a_link() {
        // `main` has the changed file under another name, in a folder that is a link now.
        for picks in [false, true] {
            let mut fixture = Fixture::new("ops-link-our-name");
            fixture.rules.links = Links::Refuse;
            commit_in(&fixture, "old/a", "1\n2\n3\n4\n5\n");
            fixture.run(&["checkout", "-q", "-b", "other"]);
            commit_in(&fixture, "old/a", "1\n2\nthree\n4\n5\n");
            fixture.run(&["checkout", "-q", "main"]);
            fs::create_dir(fixture.repo.join("d")).unwrap();
            fixture.run(&["mv", "old/a", "d/x"]);
            fixture.run(&["commit", "-q", "-m", "Rename"]);
            let outside = link_outside(&fixture, "d");
            assert_refused(&fixture, &inside_link("d/x"), &|repo| {
                if picks {
                    cherry_pick(repo, &owned(&["other"]), None)
                } else {
                    merge(repo, "other", None, None)
                }
            });
            assert_untouched(&outside);
        }
        // One commit adds it, and the next one removes it.
        for stashes in [false, true] {
            let mut fixture = Fixture::new("ops-link-replayed");
            fixture.rules.links = Links::Refuse;
            fixture.commit("file", "1\n", "Add");
            fixture.run(&["branch", "other"]);
            commit_in(&fixture, "j/x", "1\n");
            remove(&fixture, "j/x");
            fixture.run(&["checkout", "-q", "other"]);
            fixture.commit("other", "1\n", "Other");
            fixture.run(&["checkout", "-q", "main"]);
            fixture.write("file", "2\n");
            let outside = link_outside(&fixture, "j");
            assert_refused(&fixture, &inside_link("j/x"), &|repo| {
                rebase(repo, "other", stashes)
            });
            assert_untouched(&outside);
        }
    }

    /// `d/x` is only changed: its folder is a link now.
    #[test]
    fn a_change_below_a_link_is_not_thrown_away() {
        let fixture = with_incoming("ops-link-changes", "other", Links::Refuse);
        let outside = link_outside(&fixture, "d");
        let operations: [Operation; 2] = [
            &|repo| reset(repo, "incoming", ResetMode::Hard, None),
            &|repo| rebase(repo, "incoming", true),
        ];
        for operation in operations {
            assert_refused(&fixture, &inside_link("d/x"), operation);
        }
        // These leave the files alone.
        for mode in [ResetMode::Soft, ResetMode::Mixed] {
            let result = fixture.with(|repo| reset(repo, "incoming", mode, None));
            assert_eq!(result, Ok(()));
        }
        assert_untouched(&outside);
    }

    /// All that can go on, with `file` in conflict and then something with `j/x`.
    #[test]
    fn a_stopped_operation_goes_nowhere_below_a_link() {
        let setup = |name: &str| {
            let mut fixture = Fixture::with_conflict(name);
            fixture.rules.links = Links::Refuse;
            fixture
        };
        let resolve = |fixture: &Fixture| {
            fixture.write("file", "both\n");
            fixture.run(&["add", "file"]);
        };
        let refused = |fixture: &Fixture, operation, steps: &[Step]| {
            assert_eq!(stopped(fixture), Some(operation));
            let outside = link_outside(fixture, "j");
            for &step in steps {
                assert_refused(fixture, &inside_link("j/x"), &|repo| {
                    sequencer(repo, Some(operation), step)
                });
            }
            assert_untouched(&outside);
            fs::remove_file(fixture.repo.join("j")).unwrap();
        };
        let forward = [Step::Continue, Step::Skip];

        // The next pick adds it.
        let fixture = setup("ops-link-picks");
        fixture.run(&["checkout", "-q", "other"]);
        commit_in(&fixture, "j/x", "1\n");
        fixture.run(&["checkout", "-q", "main"]);
        stop(&fixture, &|repo| {
            cherry_pick(repo, &owned(&["other~1", "other"]), None)
        });
        resolve(&fixture);
        refused(&fixture, Stopped::CherryPick, &forward);
        let result = go_on(&fixture, Stopped::CherryPick, Step::Continue);
        assert_eq!(result, Ok(()));
        assert!(fixture.repo.join("j/x").exists());

        // It was only changed, and a skip throws changes away.
        let fixture = setup("ops-link-skip");
        commit_in(&fixture, "j/x", "1\n");
        stop(&fixture, &|repo| {
            cherry_pick(repo, &owned(&["other"]), None)
        });
        refused(&fixture, Stopped::CherryPick, &[Step::Skip]);
        let result = go_on(&fixture, Stopped::CherryPick, Step::Skip);
        assert_eq!(result, Ok(()));

        // The next revert removes it, but only when compared with the second parent of the merge.
        let fixture = setup("ops-link-mainline");
        fixture.run(&["branch", "side"]);
        let merged = |side: &str| {
            fixture.run(&["checkout", "-q", side]);
            fixture.commit(side, "1\n", side);
            fixture.run(&["checkout", "-q", "main"]);
            fixture.run(&["merge", "-q", "--no-ff", "-m", side, side]);
            head(&fixture)
        };
        commit_in(&fixture, "j/x", "1\n");
        let first = merged("side");
        fixture.run(&["branch", "side2"]);
        fixture.commit("file", "again\n", "Again");
        let second = merged("side2");
        fixture.commit("file", "later\n", "Later");
        let reverts = ["revert", "-m", "2", &second, &first];
        assert!(fixture.try_run(&reverts).is_none());
        resolve(&fixture);
        refused(&fixture, Stopped::Revert, &[Step::Continue]);
        let result = go_on(&fixture, Stopped::Revert, Step::Continue);
        assert_eq!(result, Ok(()));
        assert!(!fixture.repo.join("j/x").exists());

        // A later commit adds it, and the last one removes it.
        let fixture = setup("ops-link-rebase");
        commit_in(&fixture, "j/x", "1\n");
        remove(&fixture, "j/x");
        stop(&fixture, &|repo| rebase(repo, "other", false));
        resolve(&fixture);
        refused(&fixture, Stopped::Rebase, &forward);
        assert_eq!(go_on(&fixture, Stopped::Rebase, Step::Continue), Ok(()));

        // What git stashed itself comes back.
        for operation in [Stopped::Merge, Stopped::Rebase] {
            let fixture = setup("ops-link-stashed");
            fs::create_dir(fixture.repo.join("j")).unwrap();
            fixture.write("j/x", "STASHED\n");
            fixture.run(&["add", "-A"]);
            let verb = if operation == Stopped::Merge {
                "merge"
            } else {
                "rebase"
            };
            assert!(fixture.try_run(&[verb, "--autostash", "other"]).is_none());
            resolve(&fixture);
            refused(&fixture, operation, &[Step::Continue, Step::Abort]);
            assert_eq!(go_on(&fixture, operation, Step::Abort), Ok(()));
            assert_eq!(fs::read(fixture.repo.join("j/x")).unwrap(), b"STASHED\n");
        }

        // The merge had added it. Git needs no ORIG_HEAD for the way back.
        let fixture = setup("ops-link-abort-merge");
        fixture.run(&["checkout", "-q", "other"]);
        commit_in(&fixture, "j/x", "1\n");
        fixture.run(&["checkout", "-q", "main"]);
        let main = head(&fixture);
        stop(&fixture, &|repo| merge(repo, "other", None, None));
        fixture.run(&["update-ref", "-d", "ORIG_HEAD"]);
        refused(&fixture, Stopped::Merge, &[Step::Abort]);
        assert_eq!(go_on(&fixture, Stopped::Merge, Step::Abort), Ok(()));
        assert_eq!(head(&fixture), main);

        // The branch had it.
        let fixture = setup("ops-link-abort-rebase");
        let main = commit_in(&fixture, "j/x", "1\n");
        stop(&fixture, &|repo| rebase(repo, "other", false));
        fixture.run(&["update-ref", "-d", "ORIG_HEAD"]);
        refused(&fixture, Stopped::Rebase, &[Step::Abort, Step::Continue]);
        assert_eq!(go_on(&fixture, Stopped::Rebase, Step::Abort), Ok(()));
        assert_eq!(head(&fixture), main);
        assert!(fixture.repo.join("j/x").exists());

        // The first pick removed it, and the second one stopped.
        let fixture = setup("ops-link-abort-picks");
        fixture.run(&["checkout", "-q", "main"]);
        let main = commit_in(&fixture, "j/x", "1\n");
        fixture.run(&["checkout", "-q", "-b", "picks"]);
        let first = remove(&fixture, "j/x");
        let second = fixture.commit("file", "picks\n", "Picks");
        fixture.run(&["checkout", "-q", "main"]);
        let main_again = fixture.commit("file", "again\n", "Again");
        assert_ne!(main, main_again);
        let picks = owned(&[&first, &second]);
        stop(&fixture, &|repo| cherry_pick(repo, &picks, None));
        refused(&fixture, Stopped::CherryPick, &[Step::Abort]);
        assert_eq!(go_on(&fixture, Stopped::CherryPick, Step::Abort), Ok(()));
        assert_eq!(head(&fixture), main_again);
        assert!(fixture.repo.join("j/x").exists());
    }

    /// What cannot be read could write anywhere.
    #[test]
    fn a_list_that_cannot_be_read_is_not_gone_on_with() {
        let mut fixture = with_sequence("ops-link-list");
        fixture.rules.links = Links::Refuse;
        stop(&fixture, &STOPPING[2].3);
        fixture.write("file", "both\n");
        fixture.run(&["add", "file"]);
        let list = fixture.repo.join(".git/sequencer/todo");
        let whole = fs::read_to_string(&list).unwrap();
        let unsupported = |what: &str| OpsError::Unsupported(what.into());
        let unknown = unsupported("a cherry-pick or revert to-do line Histq cannot read");
        let check = |expected: &OpsError| {
            assert_refused(&fixture, expected, &|repo| {
                sequencer(repo, Some(Stopped::CherryPick), Step::Continue)
            });
        };
        for (line, expected) in [
            ("exec x\n", &unknown),
            ("pick\n", &unknown),
            ("pick -x\n", &invalid(NameKind::ObjectId, "-x")),
            ("revert main\n", &invalid(NameKind::ObjectId, "main")),
        ] {
            fs::write(&list, format!("{whole}{line}")).unwrap();
            check(expected);
        }
        fs::remove_file(&list).unwrap();
        check(&unsupported(
            "a cherry-pick or revert without its to-do list",
        ));
        fs::write(&list, &whole).unwrap();
        let options = fixture.repo.join(".git/sequencer/opts");
        fs::write(&options, "[options]\n\tmainline = -1\n").unwrap();
        check(&invalid(NameKind::Mainline, "-1"));
        fs::write(&options, "[options]\n\tallow-ff = true\n").unwrap();
        let result = go_on(&fixture, Stopped::CherryPick, Step::Continue);
        assert_eq!(result, Ok(()));

        // Neither does one of a rebase that lost its files.
        stop(&fixture, &|repo| rebase(repo, "other", false));
        let folder = fixture.repo.join(".git/rebase-merge");
        for (file, step) in [("onto", Step::Continue), ("orig-head", Step::Abort)] {
            let kept = fs::read(folder.join(file)).unwrap();
            fs::write(folder.join(file), "x\n").unwrap();
            assert_refused(&fixture, &invalid(NameKind::ObjectId, file), &|repo| {
                sequencer(repo, Some(Stopped::Rebase), step)
            });
            fs::write(folder.join(file), kept).unwrap();
        }
    }

    const FORWARD: [Step; 2] = [Step::Continue, Step::Skip];

    /// `main` and `other` have a conflict in `file`, and nothing of what `elsewhere` has: `j/x`, a merge that brings
    /// `j/x`, and a change of `old/y`, which is `k/y` for `main` and `other`.
    fn with_foreign(name: &str) -> Fixture {
        let mut fixture = Fixture::new(name);
        fixture.rules.links = Links::Refuse;
        commit_in(&fixture, "old/y", "1\n2\n3\n4\n5\n6\n");
        fixture.run(&["checkout", "-q", "-b", "rename"]);
        fixture.commit("old/y", "1\n2\n3\n4\n5\n7\n", "Change");
        fixture.run(&["checkout", "-q", "main"]);
        fs::create_dir(fixture.repo.join("k")).unwrap();
        fixture.run(&["mv", "old/y", "k/y"]);
        fixture.commit("file", "base\n", "Rename");
        fixture.run(&["checkout", "-q", "-b", "elsewhere"]);
        commit_in(&fixture, "j/x", "1\n");
        fixture.run(&["checkout", "-q", "-b", "merged", "main"]);
        fixture.commit("merged", "1\n", "Merged");
        fixture.run(&["merge", "-q", "--no-edit", "elsewhere"]);
        fixture.run(&["checkout", "-q", "-b", "other", "main"]);
        fixture.commit("file", "other\n", "Other");
        fixture.run(&["checkout", "-q", "main"]);
        fixture.commit("file", "main\n", "Main");
        fixture.commit("last", "1\n", "Last");
        fixture
    }

    fn resolve_all(fixture: &Fixture) {
        fixture.write("file", "both\n");
        fixture.run(&["add", "file"]);
    }

    /// Neither step writes `path` below its folder, which is a link meanwhile.
    fn assert_stays(fixture: &Fixture, operation: Stopped, path: &str) {
        let (folder, _) = path.split_once('/').unwrap();
        let had_one = fixture.repo.join(folder).exists();
        let outside = link_outside(fixture, folder);
        for step in FORWARD {
            assert_refused(fixture, &inside_link(path), &|repo| {
                sequencer(repo, Some(operation), step)
            });
        }
        assert_untouched(&outside);
        fs::remove_file(fixture.repo.join(folder)).unwrap();
        fs::remove_dir_all(&outside).unwrap();
        if had_one {
            fixture.run(&["checkout", "-q", "--", folder]);
        }
    }

    fn assert_unsupported(fixture: &Fixture, operation: Stopped, what: &str) {
        for step in FORWARD {
            assert_refused(fixture, &OpsError::Unsupported(what.into()), &|repo| {
                sequencer(repo, Some(operation), step)
            });
        }
    }

    /// Git reads the list whether or not it knows where the sequence began.
    #[test]
    fn a_sequence_without_its_beginning_goes_nowhere_below_a_link() {
        for (operation, verb) in [
            (Stopped::CherryPick, "cherry-pick"),
            (Stopped::Revert, "revert"),
        ] {
            let fixture = with_foreign("ops-link-headless");
            // Both stop on `file`, and go on with `j/x`.
            let args = if operation == Stopped::Revert {
                commit_in(&fixture, "j/x", "1\n");
                [verb, "other", "main"]
            } else {
                [verb, "other", "elsewhere"]
            };
            assert!(fixture.try_run(&args).is_none());
            resolve_all(&fixture);
            fs::remove_file(fixture.repo.join(".git/sequencer/head")).unwrap();
            assert_stays(&fixture, operation, "j/x");
            // Back to HEAD is all that git does then.
            let before = head(&fixture);
            assert_eq!(go_on(&fixture, operation, Step::Abort), Ok(()));
            assert_eq!(head(&fixture), before);
        }
    }

    /// The list can name any commit, in all these ways.
    #[test]
    fn a_rebase_replays_nothing_below_a_link() {
        let fixture = with_foreign("ops-link-to-do");
        stop(&fixture, &|repo| rebase(repo, "other", false));
        resolve_all(&fixture);
        let list = fixture.repo.join(".git/rebase-merge/git-rebase-todo");
        let whole = fs::read_to_string(&list).unwrap();
        let id = |name: &str| fixture.run(&["rev-parse", name]);
        let (foreign, merge, last) = (id("elsewhere"), id("merged"), id("main"));
        let short = &foreign[..7];
        fixture.run(&["update-ref", "refs/rewritten/made", "elsewhere"]);
        // Its name reads as the label `two`, and git goes to the other one, since there is no such label.
        fixture.run(&["branch", "refs/rewritten/two", "main"]);
        fixture.run(&["branch", "two", "elsewhere"]);
        for (line, path) in [
            (format!("pick {foreign} # j/x"), "j/x"),
            (format!("  p\t{short}"), "j/x"),
            (format!("reword {foreign}"), "j/x"),
            (format!("r {foreign}"), "j/x"),
            (format!("edit {foreign}"), "j/x"),
            (format!("e {foreign}"), "j/x"),
            (format!("squash {foreign}"), "j/x"),
            (format!("s {foreign}"), "j/x"),
            (format!("fixup {foreign}"), "j/x"),
            (format!("f -C {foreign}"), "j/x"),
            (format!("fixup -c{foreign}"), "j/x"),
            // The merge itself, and what it merges.
            (format!("merge -C {merge} onto # Merge"), "j/x"),
            (format!("m -c {last} made # Merge"), "j/x"),
            ("merge onto elsewhere".into(), "j/x"),
            ("reset made".into(), "j/x"),
            ("t elsewhere # j/x".into(), "j/x"),
            ("reset two".into(), "j/x"),
            (format!("reset {short}"), "j/x"),
            ("reset [new root]".into(), "k/y"),
            // It changes `old/y`, and git finds that under its new name.
            (format!("pick {}", id("rename")), "k/y"),
        ] {
            fs::write(&list, format!("{whole}{line}\n")).unwrap();
            println!("{line}");
            assert_stays(&fixture, Stopped::Rebase, path);
        }

        // Git begins anew with the files of this commit.
        fs::write(&list, format!("{whole}reset [new root]\n")).unwrap();
        let anew = fixture.repo.join(".git/rebase-merge/squash-onto");
        fs::write(&anew, format!("{foreign}\n")).unwrap();
        assert_stays(&fixture, Stopped::Rebase, "j/x");
        for (text, what) in [
            ("elsewhere".into(), "a rebase Histq cannot read"),
            // Git would write its files, and only then see that it is no commit.
            (
                id("elsewhere^{tree}"),
                "a rebase to-do line Histq cannot read",
            ),
        ] {
            fs::write(&anew, text).unwrap();
            assert_unsupported(&fixture, Stopped::Rebase, what);
        }
        fs::remove_file(&anew).unwrap();

        for line in [
            "pick".to_owned(),
            "pick main".into(),
            format!("pick {}", "0".repeat(40)),
            format!("revert {foreign}"),
            "merge -C main made".into(),
            "reset :/j".into(),
            "reset made\u{b}x".into(),
            "reset made\u{fffd}".into(),
            "reset -made".into(),
            "reset made..main".into(),
            "reset made?".into(),
            "reset made:j".into(),
            "reset {made".into(),
            "merge made}".into(),
            "reset [new".into(),
            // These can be other commits by the time that git comes to them.
            "reset HEAD".into(),
            "reset HEAD~1".into(),
            "t @".into(),
            "reset main@{1}".into(),
            "merge made^ # Merge".into(),
            "merge onto ORIG_HEAD".into(),
            "reset orig_head".into(),
            "reset main-worktree/head".into(),
            "other x".into(),
            "; a comment of nobody".into(),
            "# hidden\0".into(),
        ] {
            fs::write(&list, format!("{whole}{line}\n")).unwrap();
            println!("{line}");
            let what = "a rebase to-do line Histq cannot read";
            assert_unsupported(&fixture, Stopped::Rebase, what);
        }

        // These write nothing there, and a list can have lines in the marks of the user.
        fixture.run(&["config", "core.commentChar", "auto"]);
        // Before 2.45 git takes only one character.
        let mark = if git_is_before(45) { ";" } else { ";;" };
        fixture.run(&["config", "core.commentChar", mark]);
        let outside = link_outside(&fixture, "j");
        // Nor does it know this command before 2.38.
        let update = if git_is_before(38) {
            "noop"
        } else {
            "update-ref refs/heads/new"
        };
        let harmless = format!(
            "{whole}\n  \n{mark} Lines\nexec true\nx true\nlabel here\n{update}\nnoop\n\
             drop {foreign}\nd {foreign}\nreset here # A label from this list\r\nmerge here\n"
        );
        fs::write(&list, harmless).unwrap();
        let result = go_on(&fixture, Stopped::Rebase, Step::Continue);
        assert_eq!(result, Ok(()));
        assert_eq!(stopped(&fixture), None);
        assert_untouched(&outside);
    }

    /// Git refuses it too, and has changed nothing.
    #[test]
    fn a_rebase_without_its_list_does_not_go_on() {
        let fixture = with_foreign("ops-link-no-list");
        stop(&fixture, &|repo| rebase(repo, "other", false));
        resolve_all(&fixture);
        fs::remove_file(fixture.repo.join(".git/rebase-merge/git-rebase-todo")).unwrap();
        assert_fails(&fixture, &|repo| {
            sequencer(repo, Some(Stopped::Rebase), Step::Continue)
        });
    }

    /// What people begin in a terminal, and what the app begins with a list of its own, goes on.
    #[test]
    fn rebases_of_other_kinds_go_on() {
        let own = |fixture: &Fixture| {
            let id = |name: &str| fixture.run(&["rev-parse", name]);
            let message = fixture.folder.join("a message");
            fs::write(&message, "New\n").unwrap();
            let git = fixture.program.display();
            let exec = format!(
                "exec '{git}' commit --amend --only -F '{}'",
                message.display()
            );
            let (first, second) = (id("main~1"), id("main"));
            let text = format!(
                "pick {first}\nreword {second}\n{exec}\ndrop {}\n",
                id("side")
            );
            let list = fixture.folder.join("list");
            fs::write(&list, text).unwrap();
            format!("sequence.editor=cp '{}'", list.display())
        };
        // Without a branch git makes the label from it, and keeps the blanks that are not ASCII.
        let subject = "Ajout\u{a0}: \u{5168}\u{89d2}\u{3000}\u{7a7a}\u{767d} OVERHEAD fix/HEAD";
        let label = "Ajout\u{a0}-\u{5168}\u{89d2}\u{3000}\u{7a7a}\u{767d}-OVERHEAD-fix-HEAD";
        let kinds: [&[&str]; 6] = [
            &["--rebase-merges"],
            &["--rebase-merges", "-x", "true"],
            &["-x", "true"],
            &["-i"],
            &["-s", "recursive", "-X", "patience"],
            &["--apply", "--whitespace=fix", "-C1", "--ignore-whitespace"],
        ];
        for (kind, step) in kinds
            .iter()
            .flat_map(|kind| FORWARD.map(|step| (kind, step)))
        {
            let fixture = with_foreign("ops-link-kinds");
            fixture.run(&["checkout", "-q", "-b", "side"]);
            fixture.commit("side", "1\n", "Side");
            fixture.run(&["checkout", "-q", "main"]);
            if kind.contains(&"--rebase-merges") {
                fixture.commit("here", "1\n", "Here");
                fixture.run(&["merge", "-q", "-m", subject, "side"]);
            }
            let editor = own(&fixture);
            if kind.contains(&"--rebase-merges") {
                fixture.run(&["branch", "-q", "-D", "side"]);
            }
            let args = [&["-c", &editor, "rebase"], *kind, &["other"]].concat();
            assert!(fixture.try_run(&args).is_none());
            assert_eq!(stopped(&fixture), Some(Stopped::Rebase), "{kind:?}");
            if kind.contains(&"--rebase-merges") {
                let list = fixture.repo.join(".git/rebase-merge/git-rebase-todo");
                let list = fs::read_to_string(list).unwrap();
                assert!(list.contains(&format!(" {label} # {subject}\n")), "{list}");
            }
            if step == Step::Continue {
                resolve_all(&fixture);
            }
            let result = go_on(&fixture, Stopped::Rebase, step);
            assert_eq!(result, Ok(()), "{kind:?} {step:?}");
            assert_eq!(stopped(&fixture), None);
            assert!(fixture.repo.join("last").exists());
            let base = fixture.run(&["merge-base", "other", "main"]);
            let other = fixture.run(&["rev-parse", "other"]);
            assert_eq!(base, other, "{kind:?} {step:?}");
        }
    }

    /// The list goes to an empty commit of git again and again, or to the one that the user chose.
    #[test]
    fn rebases_from_the_root_go_on() {
        for onto in [None, Some("fresh")] {
            let mut fixture = Fixture::new("ops-link-root");
            fixture.rules.links = Links::Refuse;
            fixture.commit("first", "1\n", "First");
            for name in ["side", "fresh"] {
                fixture.run(&["checkout", "-q", "--orphan", name]);
                fixture.run(&["rm", "-q", "-r", "-f", "."]);
                fixture.commit(name, "1\n", name);
            }
            fixture.run(&["checkout", "-q", "main"]);
            let args = ["merge", "-q", "--no-edit", "--allow-unrelated-histories"];
            fixture.run(&[&args[..], &["side"]].concat());
            let files = fixture.run(&["ls-files"]);

            let exec = "test -e .git/may-go-on";
            let mut args = vec!["rebase", "--root", "--rebase-merges", "-x", exec];
            args.extend(onto.iter().flat_map(|onto| ["--onto", onto]));
            assert!(fixture.try_run(&args).is_none());
            assert_eq!(stopped(&fixture), Some(Stopped::Rebase));
            let folder = fixture.repo.join(".git/rebase-merge");
            let list = fs::read_to_string(folder.join("git-rebase-todo")).unwrap();
            let line = if onto.is_none() { "[new root]" } else { "onto" };
            assert!(list.contains(&format!("reset {line}\n")), "{list}");
            assert_eq!(folder.join("squash-onto").exists(), onto.is_none());
            fixture.write(".git/may-go-on", "");
            let result = go_on(&fixture, Stopped::Rebase, Step::Continue);
            assert_eq!(result, Ok(()), "{onto:?}");
            assert_eq!(stopped(&fixture), None);
            let rebased = fixture.run(&["ls-files"]);
            let rebased: Vec<_> = rebased.lines().filter(|&file| file != "fresh").collect();
            assert_eq!(rebased.join("\n"), files, "{onto:?}");
        }
    }

    /// The commits of `main` after the one it shares with `other`, which stops the rebase at `Main`.
    fn with_replay(name: &str, links: Links, commits: &[&dyn Fn(&Fixture)]) -> Fixture {
        let mut fixture = Fixture::with_conflict(name);
        fixture.rules.links = links;
        fixture.run(&["reset", "-q", "--hard", "main~1"]);
        commits.iter().for_each(|commit| commit(&fixture));
        fixture.commit("own", "1\n", "Own");
        fixture
    }

    /// The conflict with `other`.
    fn conflicting(fixture: &Fixture) {
        fixture.commit("file", "main\n", "Main");
    }

    fn adding(fixture: &Fixture) {
        commit_in(fixture, "j/new", "1\n");
    }

    fn removing(fixture: &Fixture) {
        remove(fixture, "j/new");
    }

    /// Git writes a patch through a link that it does not have itself. Only the config says that it works with patches.
    #[test]
    fn a_rebase_that_works_with_patches_goes_nowhere_below_a_link() {
        let set: &dyn Fn(&Fixture) = &|fixture| {
            fixture.run(&["config", "rebase.backend", "apply"]);
        };
        let include: &dyn Fn(&Fixture) = &|fixture| {
            let file = fixture.folder.join("included");
            fs::write(&file, "[Rebase]\n\tBackend = apply\n").unwrap();
            fixture.run(&["config", "include.path", file.to_str().unwrap()]);
        };
        for links in [Links::Inside, Links::Refuse] {
            for stashes in [false, true] {
                for (choose, has_conflict) in [(set, true), (include, true), (set, false)] {
                    let conflict: &dyn Fn(&Fixture) =
                        if has_conflict { &conflicting } else { &|_| () };
                    let fixture =
                        with_replay("ops-link-backend", links, &[&adding, conflict, &removing]);
                    choose(&fixture);
                    if stashes {
                        fixture.write("own", "local\n");
                    }
                    let outside = link_outside(&fixture, "j");
                    assert_refused(&fixture, &inside_link("j/new"), &|repo| {
                        rebase(repo, "other", stashes)
                    });
                    assert_untouched(&outside);
                    assert!(stash_list(&fixture).is_empty());

                    // Without the link it goes on as git does it.
                    fs::remove_file(fixture.repo.join("j")).unwrap();
                    let before = fixture.everything();
                    let result = fixture.with(|repo| rebase(repo, "other", stashes));
                    if !has_conflict {
                        assert_eq!(result, Ok(()));
                    } else if stashes {
                        let paths = owned(&["file"]);
                        let local_changes = false;
                        let expected = OpsError::RebaseWouldConflict {
                            paths,
                            local_changes,
                        };
                        assert_eq!(result, Err(expected));
                        assert_eq!(fixture.everything(), before);
                    } else {
                        assert!(has_failed(&result), "{result:?}");
                        assert!(fixture.repo.join(".git/rebase-apply").exists());
                    }
                }
            }
        }

        // The other backend sees the link.
        let fixture = with_replay("ops-link-backend", Links::Inside, &[&adding, &removing]);
        let outside = link_outside(&fixture, "j");
        let result = fixture.with(|repo| rebase(repo, "other", false));
        assert!(has_failed(&result), "{result:?}");
        assert_untouched(&outside);
    }

    /// Begun in a terminal.
    #[test]
    fn a_stopped_rebase_that_works_with_patches_goes_nowhere_below_a_link() {
        for links in [Links::Inside, Links::Refuse] {
            for step in FORWARD {
                let commits = [&conflicting as &dyn Fn(&Fixture), &adding, &removing];
                let fixture = with_replay("ops-link-backend-on", links, &commits);
                let begin = ["rebase", "--apply", "--whitespace=fix", "-C1", "other"];
                assert!(fixture.try_run(&begin).is_none());
                if step == Step::Continue {
                    resolve_all(&fixture);
                }
                let outside = link_outside(&fixture, "j");
                assert_refused(&fixture, &inside_link("j/new"), &|repo| {
                    sequencer(repo, Some(Stopped::Rebase), step)
                });
                assert_untouched(&outside);

                fs::remove_file(fixture.repo.join("j")).unwrap();
                assert_eq!(go_on(&fixture, Stopped::Rebase, step), Ok(()));
                assert_eq!(stopped(&fixture), None);
                assert!(fixture.repo.join("own").exists());
            }
        }

        // The way back sees the link.
        let add: &dyn Fn(&Fixture) = &|fixture| drop(commit_in(fixture, "j/x", "1\n"));
        let fixture = with_replay("ops-link-backend-back", Links::Inside, &[add, &conflicting]);
        let before = head(&fixture);
        assert!(fixture.try_run(&["rebase", "--apply", "other"]).is_none());
        let outside = link_outside(&fixture, "j");
        assert_eq!(go_on(&fixture, Stopped::Rebase, Step::Abort), Ok(()));
        assert_untouched(&outside);
        assert_eq!(head(&fixture), before);
    }

    /// Git looks for those that it has itself, and a commit may put one in the place of a folder.
    #[test]
    fn a_rebase_that_works_with_patches_goes_on_with_links_of_git() {
        let replace: &dyn Fn(&Fixture) = &|fixture| {
            link_outside(fixture, "j");
            fixture.run(&["add", "-A"]);
            fixture.run(&["commit", "-q", "-m", "Link"]);
        };
        let fixture = with_replay("ops-link-own", Links::Inside, &[&adding, replace]);
        fixture.run(&["config", "rebase.backend", "apply"]);
        // Whether git still finds it there nobody can say with this.
        fixture.run(&["update-index", "--skip-worktree", "j"]);
        assert_refused(&fixture, &inside_link("j/new"), &|repo| {
            rebase(repo, "other", false)
        });
        fixture.run(&["update-index", "--no-skip-worktree", "j"]);
        assert_eq!(fixture.with(|repo| rebase(repo, "other", false)), Ok(()));
        assert_untouched(&fixture.folder.join("outside"));
        assert!(fixture.repo.join("j").is_symlink());

        for step in FORWARD {
            let back: &dyn Fn(&Fixture) = &|fixture| {
                fs::remove_file(fixture.repo.join("j")).unwrap();
                commit_in(fixture, "j/new", "1\n");
            };
            let mut fixture = Fixture::new("ops-link-own-on");
            replace(&fixture);
            fixture.commit("file", "base\n", "Add");
            fixture.run(&["checkout", "-q", "-b", "other"]);
            fixture.commit("file", "other\n", "Other");
            fixture.run(&["checkout", "-q", "main"]);
            conflicting(&fixture);
            back(&fixture);
            fixture.rules.links = Links::Inside;
            assert!(fixture.try_run(&["rebase", "--apply", "other"]).is_none());
            assert!(fixture.repo.join("j").is_symlink());
            if step == Step::Continue {
                resolve_all(&fixture);
            }
            assert_eq!(go_on(&fixture, Stopped::Rebase, step), Ok(()));
            assert_untouched(&fixture.folder.join("outside"));
            assert!(!fixture.repo.join("j").is_symlink());
            assert!(fixture.repo.join("j/new").exists());
        }
    }

    /// `git rebase --apply` keeps mails, and takes only the ids of commits from them.
    #[test]
    fn a_rebase_of_patches_goes_nowhere_below_a_link() {
        let fixture = with_foreign("ops-link-apply");
        assert!(fixture.try_run(&["rebase", "--apply", "other"]).is_none());
        resolve_all(&fixture);
        let folder = fixture.repo.join(".git/rebase-apply");
        let mail = folder.join("0002");
        let whole = fs::read_to_string(&mail).unwrap();
        let (_, rest) = whole.split_once('\n').unwrap();
        let foreign = fixture.run(&["rev-parse", "elsewhere"]);
        fs::write(
            &mail,
            format!("From {foreign} Mon Sep 17 00:00:00 2001\n{rest}"),
        )
        .unwrap();
        assert_stays(&fixture, Stopped::Rebase, "j/x");
        // Git takes this one when there are two, and the other says that there is nothing left to do.
        let other = fixture.repo.join(".git/rebase-merge");
        fs::create_dir(&other).unwrap();
        for file in ["onto", "orig-head", "head-name"] {
            fs::copy(folder.join(file), other.join(file)).unwrap();
        }
        assert_stays(&fixture, Stopped::Rebase, "j/x");
        fs::remove_dir_all(&other).unwrap();
        fs::write(&mail, &whole).unwrap();
        // It may take any file of HEAD for one that was renamed.
        assert_stays(&fixture, Stopped::Rebase, "k/y");

        let unreadable = "a rebase Histq cannot read";
        for (file, text, expected) in [
            ("0002", Some("From main\n"), unreadable),
            ("0002", None, unreadable),
            ("rebasing", None, unreadable),
            ("next", Some("0"), unreadable),
            ("last", Some("3000000000"), unreadable),
            ("apply-opt", None, unreadable),
            (
                "apply-opt",
                Some(" '--whitespace=fix' '--directory=j'"),
                "a rebase begun with apply options Histq does not know",
            ),
        ] {
            let kept = fs::read(folder.join(file)).unwrap();
            if let Some(text) = text {
                fs::write(folder.join(file), text).unwrap();
            } else {
                fs::remove_file(folder.join(file)).unwrap();
            }
            assert_unsupported(&fixture, Stopped::Rebase, expected);
            fs::write(folder.join(file), kept).unwrap();
        }
        let result = go_on(&fixture, Stopped::Rebase, Step::Continue);
        assert_eq!(result, Ok(()));
    }

    /// `subtree` moves all files into a folder, and any program can be a strategy.
    #[test]
    fn a_merge_strategy_does_not_lead_elsewhere() {
        let strategy = "a merge strategy other than ort, recursive or resolve";
        let option = "the merge strategy option subtree";
        let check = |fixture: &Fixture, operation, file: &str, text: &str, expected: &str| {
            let file = fixture.repo.join(".git").join(file);
            let kept = fs::read(&file).ok();
            fs::write(&file, text).unwrap();
            assert_unsupported(fixture, operation, expected);
            if let Some(kept) = kept {
                fs::write(&file, kept).unwrap();
            } else {
                fs::remove_file(&file).unwrap();
            }
        };

        let fixture = with_foreign("ops-link-strategy");
        let picks = ["other", "elsewhere"];
        let args = ["cherry-pick", "--strategy=recursive", "-Xpatience"];
        assert!(fixture.try_run(&[&args[..], &picks].concat()).is_none());
        resolve_all(&fixture);
        for (line, expected) in [
            ("strategy = ours", strategy),
            ("strategy = ort\n\tstrategy = other", strategy),
            ("strategy-option = subtree=j", option),
            (
                "strategy-option = patience\n\tstrategy-option = subtree",
                option,
            ),
        ] {
            let text = format!("[options]\n\t{line}\n");
            check(
                &fixture,
                Stopped::CherryPick,
                "sequencer/opts",
                &text,
                expected,
            );
        }
        let result = go_on(&fixture, Stopped::CherryPick, Step::Continue);
        assert_eq!(result, Ok(()));

        let fixture = with_foreign("ops-link-strategy");
        stop(&fixture, &|repo| rebase(repo, "other", false));
        resolve_all(&fixture);
        for (file, text, expected) in [
            ("strategy", "octopus\n", strategy),
            ("strategy", "\n", strategy),
            ("strategy_opts", " '--subtree=j'\n", option),
            ("strategy_opts", "\"patience\" sub\\tree\n", option),
        ] {
            let file = format!("rebase-merge/{file}");
            check(&fixture, Stopped::Rebase, &file, text, expected);
        }
        let result = go_on(&fixture, Stopped::Rebase, Step::Continue);
        assert_eq!(result, Ok(()));
    }

    /// So does one that the user has in the config.
    #[test]
    fn a_strategy_of_the_config_does_not_lead_elsewhere() {
        let mut fixture = Fixture::new("ops-link-twohead");
        fixture.rules.links = Links::Refuse;
        fixture.rules.directory_renames = false;
        for name in ["a", "b", "c"] {
            fixture.commit(name, &format!("{name}\n"), name);
        }
        fixture.run(&["checkout", "-q", "-b", "other"]);
        fixture.commit("new", "1\n", "New");
        fixture.run(&["checkout", "-q", "main"]);
        fs::create_dir(fixture.repo.join("sub")).unwrap();
        fixture.run(&["mv", "a", "b", "c", "sub"]);
        fixture.run(&["commit", "-q", "-m", "Move"]);
        let expected =
            OpsError::Unsupported("a merge strategy other than ort, recursive or resolve".into());
        let picks = ["other".to_owned()];
        for names in ["subtree", "subtree ort"] {
            fixture.run(&["config", "pull.twohead", names]);
            assert_refused(&fixture, &expected, &|repo| cherry_pick(repo, &picks, None));
            assert_refused(&fixture, &expected, &|repo| revert(repo, "main", None));
            assert_refused(&fixture, &expected, &|repo| rebase(repo, "other", false));
            assert_refused(&fixture, &expected, &|repo| {
                patch::apply_mails(repo, NEW_FILE, 1)
            });
            let todo = from(&fixture, "main");
            let request = request(&fixture, &todo, &[]);
            let rows = todo.rows.iter().map(|row| rebase_todo::Step {
                commit: row.commit.clone(),
                action: Action::Pick,
                new_message: None,
            });
            let request = Request {
                rows: rows.collect(),
                ..request
            };
            assert_refused(&fixture, &expected, &|repo| {
                rebase_todo::rebase(repo, &request).map(drop)
            });
        }
        // A merge does not need the config.
        let before = head(&fixture);
        let result = fixture.with(|repo| merge(repo, "other", None, None));
        assert_eq!(result, Ok(()));
        assert!(fixture.repo.join("new").exists());
        assert!(!fixture.repo.join("sub/new").exists());
        fixture.run(&["reset", "-q", "--hard", &before]);
        // It takes the first name.
        fixture.run(&["config", "pull.twohead", "ort subtree"]);
        let result = fixture.with(|repo| cherry_pick(repo, &picks, None));
        assert_eq!(result, Ok(()));
        assert!(!fixture.repo.join("sub/new").exists());

        // The config can also change while one is stopped.
        for operation in [Stopped::CherryPick, Stopped::Rebase] {
            let fixture = with_foreign("ops-link-twohead-on");
            if operation == Stopped::Rebase {
                stop(&fixture, &|repo| rebase(repo, "other", false));
                fs::remove_file(fixture.repo.join(".git/rebase-merge/strategy")).unwrap_or(());
            } else {
                let picks = ["cherry-pick", "other", "elsewhere"];
                assert!(fixture.try_run(&picks).is_none());
            }
            resolve_all(&fixture);
            fixture.run(&["config", "pull.twohead", "subtree"]);
            let OpsError::Unsupported(what) = &expected else {
                unreachable!()
            };
            assert_unsupported(&fixture, operation, what);
            fixture.run(&["config", "--unset", "pull.twohead"]);
            assert_eq!(go_on(&fixture, operation, Step::Continue), Ok(()));
        }
    }

    /// `main` has its files in `j` and `other` has them at the top, so with `subtree` the new `d/new` of `other` goes to
    /// `j/d/new`, below a link that no listing names.
    fn with_subtree(name: &str) -> (Fixture, PathBuf) {
        let mut fixture = Fixture::new(name);
        fixture.rules.links = Links::Refuse;
        for name in ["a", "b", "c"] {
            fixture.commit(name, &format!("{name}\n"), name);
        }
        fixture.run(&["checkout", "-q", "-b", "other"]);
        fs::create_dir(fixture.repo.join("d")).unwrap();
        fixture.commit("d/new", "1\n", "New");
        fixture.run(&["checkout", "-q", "main"]);
        fs::create_dir(fixture.repo.join("j")).unwrap();
        fixture.run(&["mv", "a", "b", "c", "j"]);
        fixture.run(&["commit", "-q", "-m", "Move"]);
        fs::write(fixture.repo.join(".git/info/exclude"), "j/d\n").unwrap();
        let outside = link_outside(&fixture, "j/d");
        (fixture, outside)
    }

    /// The config of a branch adds options to each merge into it, and those in the arguments do not replace them.
    #[test]
    fn options_of_the_config_lead_no_merge_elsewhere() {
        let refused = OpsError::Unsupported(
            "branch.<name>.mergeOptions with an option that Histq does not know as harmless".into(),
        );
        let (fixture, outside) = with_subtree("ops-link-merge-options");
        let set = |value: &str| fixture.run(&["config", "branch.main.mergeOptions", value]);
        let modes = [
            None,
            Some(MergeMode::FastForward),
            Some(MergeMode::FastForwardOnly),
            Some(MergeMode::NoFastForward),
        ];
        // The second one does not even fast-forward when it is told to do nothing else.
        for value in ["-Xsubtree=j", "-s subtree -Xsubtree=j"] {
            set(value);
            for mode in modes {
                assert_refused(&fixture, &refused, &|repo| merge(repo, "other", mode, None));
            }
            assert_refused(&fixture, &refused, &|repo| {
                fast_forward(repo, "main", "refs/heads/other")
            });
            assert_untouched(&outside);
            assert!(fixture.repo.join("j/d").is_symlink());
        }
        for value in [
            "-X subtree=j",
            "-X ours",
            "--strategy-option=subtree",
            "--strategy-option subtree",
            "--strategy-o=subtree",
            "--no-ff --strategy=subtree",
            "--strategy subtree",
            "--strat subtree",
            "-ssubtree",
            "-s ours",
            "-s",
            "-nXsubtree",
            "--autostash",
            "--autos",
            // One word for git, or none that it can read.
            "'-X'subtree",
            "\"-Xsubtree\"",
            "--no-ff \\-Xsubtree",
            "--log '",
            // The next word belongs to them.
            "-m -Xsubtree",
            "-F x",
            "--cleanup -Xsubtree",
            "--no-ff -- -Xsubtree",
            "other",
        ] {
            set(value);
            assert_refused(&fixture, &refused, &|repo| merge(repo, "other", None, None));
        }
        // Of more than one git takes the last.
        set("--log");
        fixture.run(&["config", "--add", "branch.main.mergeOptions", "-Xsubtree=j"]);
        assert_refused(&fixture, &refused, &|repo| merge(repo, "other", None, None));
        // On no branch git looks for one with the name `HEAD`.
        fixture.run(&["config", "--unset-all", "branch.main.mergeOptions"]);
        fixture.run(&["config", "branch.HEAD.mergeOptions", "-Xsubtree=j"]);
        fixture.run(&["checkout", "-q", "--detach"]);
        assert_refused(&fixture, &refused, &|repo| merge(repo, "other", None, None));
        assert_untouched(&outside);
        assert!(fixture.repo.join("j/d").is_symlink());

        // Those of another branch do not count, and neither does what stays in place.
        fixture.run(&["checkout", "-q", "main"]);
        let before = head(&fixture);
        for value in [
            "--no-ff",
            "--log",
            "--log=5 --signoff",
            "\t-n  --stat -s ort --strategy=recursive\n--strategy resolve -sort --no-autostash",
        ] {
            set(value);
            let result = fixture.with(|repo| merge(repo, "other", None, None));
            assert_eq!(result, Ok(()), "{value}");
            assert!(fixture.repo.join("d/new").exists());
            fixture.run(&["reset", "-q", "--hard", &before]);
        }
        fixture.run(&["config", "pull.octopus", "octopus ort subtree"]);
        // Git reads that one only for more than one target.
        let result = fixture.with(|repo| merge(repo, "other", None, None));
        assert_eq!(result, Ok(()));
        assert_untouched(&outside);
    }

    /// With patches git takes any file that it has for one that was renamed, and no list of what differs names it.
    #[test]
    fn a_rebase_with_patches_writes_nowhere_below_a_link() {
        let mut fixture = Fixture::new("ops-link-apply");
        fixture.rules.links = Links::Refuse;
        fixture.rules.directory_renames = false;
        let lines: String = (0..30).map(|line| format!("{line}\n")).collect();
        fs::create_dir(fixture.repo.join("vendor")).unwrap();
        fs::write(fixture.repo.join("a"), &lines).unwrap();
        fixture.commit("vendor/x", &lines, "Same");
        fixture.run(&["checkout", "-q", "-b", "other"]);
        fixture.run(&["rm", "-q", "a"]);
        fixture.run(&["commit", "-q", "-m", "Delete"]);
        fixture.run(&["checkout", "-q", "main"]);
        fixture.commit("a", &lines.replace("15\n", "own\n"), "Edit");
        fixture.run(&["config", "rebase.backend", "apply"]);
        // The link hides the file from git, which must not see a change.
        fixture.run(&["update-index", "--assume-unchanged", "vendor/x"]);
        fs::remove_dir_all(fixture.repo.join("vendor")).unwrap();
        let outside = link_outside(&fixture, "vendor");
        assert_refused(&fixture, &inside_link("vendor/x"), &|repo| {
            rebase(repo, "other", false)
        });
        assert_untouched(&outside);
    }

    /// Those that a check of patches makes.
    fn patch_folders() -> Vec<std::ffi::OsString> {
        let names = fs::read_dir(std::env::temp_dir()).unwrap();
        let names = names.map(|entry| entry.unwrap().file_name());
        let mut names: Vec<_> = names
            .filter(|name| name.to_string_lossy().starts_with("HistqAm-"))
            .collect();
        names.sort_unstable();
        names
    }

    #[test]
    fn patches_go_nowhere_below_a_link() {
        let _turn = one_at_a_time();
        let folders = patch_folders();
        // The second patch writes `j/x`.
        let mut fixture = Fixture::with_conflict("ops-link-am");
        fixture.rules.links = Links::Refuse;
        fixture.run(&["checkout", "-q", "other"]);
        commit_in(&fixture, "j/x", "1\n");
        fixture.run(&["checkout", "-q", "main"]);
        stop_patches(&fixture);
        fixture.write("file", "both\n");
        fixture.run(&["add", "file"]);
        let outside = link_outside(&fixture, "j");
        for step in [Step::Continue, Step::Skip] {
            assert_refused(&fixture, &inside_link("j/x"), &|repo| {
                sequencer(repo, Some(Stopped::Am), step)
            });
        }
        // The path is not in the mail as it is, only in what git takes out of it.
        let second = fixture.repo.join(".git/rebase-apply/0002");
        let mail = fs::read_to_string(&second).unwrap();
        let (head, body) = mail.split_once("\n\n").unwrap();
        let head = format!("{head}\nContent-Transfer-Encoding: quoted-printable");
        let body = body.replace('=', "=3D").replace("j/x", "=6A/x");
        fs::write(&second, format!("{head}\n\n{body}")).unwrap();
        assert_refused(&fixture, &inside_link("j/x"), &|repo| {
            sequencer(repo, Some(Stopped::Am), Step::Continue)
        });
        assert_untouched(&outside);
        fs::remove_file(fixture.repo.join("j")).unwrap();

        // Each of these could lead the patches elsewhere, or hide one.
        let folder = fixture.repo.join(".git/rebase-apply");
        for (file, text, expected) in [
            (
                "apply-opt",
                Some("--directory=x"),
                "a git am begun with apply options",
            ),
            ("apply-opt", None, "a git am without its options"),
            ("next", Some("3"), "a git am Histq cannot read"),
            ("next", Some("0"), "a git am Histq cannot read"),
            ("last", Some("+2"), "a git am Histq cannot read"),
            ("last", Some("3000000000"), "a git am Histq cannot read"),
            // Git would take the ids of commits from the mails then.
            ("rebasing", Some(""), "a git am Histq cannot read"),
            ("last", None, "a git am Histq cannot read"),
            ("last", Some("3"), "a git am without its patches"),
            ("0002", None, "a git am without its patches"),
        ] {
            let kept = fs::read(folder.join(file)).ok();
            if let Some(text) = text {
                fs::write(folder.join(file), text).unwrap();
            } else {
                fs::remove_file(folder.join(file)).unwrap();
            }
            assert_refused(&fixture, &OpsError::Unsupported(expected.into()), &|repo| {
                sequencer(repo, Some(Stopped::Am), Step::Continue)
            });
            if let Some(kept) = kept {
                fs::write(folder.join(file), kept).unwrap();
            } else {
                fs::remove_file(folder.join(file)).unwrap();
            }
        }

        // A patch that does not fit is merged with HEAD, and so are the files that are staged by then.
        for staged in [false, true] {
            fs::create_dir_all(fixture.repo.join("k")).unwrap();
            fixture.write("k/x", "1\n");
            fixture.run(&["add", "k/x"]);
            if !staged {
                fixture.run(&["commit", "-q", "-m", "Folder", "k/x"]);
            }
            fs::remove_dir_all(&outside).unwrap();
            let outside = link_outside(&fixture, "k");
            assert_refused(&fixture, &inside_link("k/x"), &|repo| {
                sequencer(repo, Some(Stopped::Am), Step::Continue)
            });
            assert_untouched(&outside);
            fs::remove_file(fixture.repo.join("k")).unwrap();
            fixture.run(&["rm", "-q", "--cached", "k/x"]);
        }
        // The folders for the patches do not stay.
        assert_eq!(patch_folders(), folders);

        assert_eq!(go_on(&fixture, Stopped::Am, Step::Continue), Ok(()));
        assert!(fixture.repo.join("j/x").exists());
    }

    /// Git would take HEAD for one without a commit, and delete the branch with all its files.
    #[test]
    fn patches_without_their_beginning_are_not_taken_back() {
        let mut fixture = Fixture::with_conflict("ops-link-am-abort");
        fixture.rules.links = Links::Refuse;
        stop_patches(&fixture);
        let original = fixture.run(&["rev-parse", "ORIG_HEAD"]);
        fixture.run(&["update-ref", "-d", "ORIG_HEAD"]);
        let expected = OpsError::Unsupported("aborting git am without ORIG_HEAD".into());
        assert_refused(&fixture, &expected, &|repo| {
            sequencer(repo, Some(Stopped::Am), Step::Abort)
        });
        assert_eq!(stopped(&fixture), Some(Stopped::Am));
        fixture.run(&["update-ref", "ORIG_HEAD", &original]);
        assert_eq!(go_on(&fixture, Stopped::Am, Step::Abort), Ok(()));
        assert_eq!(head(&fixture), original);
    }

    /// A stash of all changes, one of which is in `j/x`.
    fn with_stash(links: Links, is_untracked: bool) -> (Fixture, String) {
        let mut fixture = Fixture::new("ops-link-stash");
        fixture.rules.links = links;
        fs::create_dir(fixture.repo.join("j")).unwrap();
        fixture.commit("file", "1\n", "Add");
        if !is_untracked {
            fixture.commit("j/x", "1\n", "Folder");
        }
        fs::create_dir_all(fixture.repo.join("j")).unwrap();
        fixture.write("j/x", "2\n");
        fixture.run(&["stash", "push", "-q", "-u"]);
        let hash = stash_list(&fixture).remove(0);
        (fixture, hash)
    }

    #[test]
    fn a_stash_leads_nothing_through_a_link() {
        for links in [Links::Inside, Links::Refuse] {
            for is_untracked in [false, true] {
                for is_pop in [false, true] {
                    let (fixture, hash) = with_stash(links, is_untracked);
                    let outside = link_outside(&fixture, "j");
                    let result = fixture.with(|repo| apply(repo, &hash, is_pop));
                    assert_untouched(&outside);
                    assert!(fixture.repo.join("j").is_symlink(), "{result:?}");
                    assert_eq!(stash_list(&fixture), [&*hash]);
                    if links == Links::Refuse {
                        assert_eq!(result, Err(inside_link("j/x")));
                    }
                }

                let (fixture, hash) = with_stash(links, is_untracked);
                let outside = link_outside(&fixture, "j");
                let path = "j/x".to_owned();
                let result = fixture.with(|repo| restore_file(repo, &hash, &path, is_untracked));
                assert_untouched(&outside);
                if links == Links::Refuse {
                    assert_eq!(result, Err(inside_link("j/x")));
                } else {
                    // Git puts a folder in its place.
                    assert_eq!(result, Ok(()));
                    assert_eq!(fs::read(fixture.repo.join("j/x")).unwrap(), b"2\n");
                    assert!(!fixture.repo.join("j").is_symlink());
                }

                if is_untracked {
                    continue;
                }
                // What is behind the link is not of the worktree.
                for paths in [None, Some(owned(&["j", "file"])), Some(owned(&["j/x"]))] {
                    let (fixture, _) = with_stash(links, false);
                    let outside = link_outside(&fixture, "j");
                    let result = fixture.with(|repo| push(repo, None, paths.as_deref()));
                    assert_untouched(&outside);
                    if links == Links::Refuse {
                        assert_eq!(result, Err(inside_link("j/x")), "{paths:?}");
                    }
                }
            }
        }
    }

    /// `side` adds, moves and copies files below `j`, which `main` does not have. A patch each, with the path that it
    /// is refused for.
    fn with_patches(links: Links) -> (Fixture, Vec<(String, &'static str)>) {
        let mut fixture = Fixture::new("ops-link-patch");
        fixture.rules.links = links;
        fixture.commit("file", "1\n2\n3\n4\n5\n", "Add");
        fixture.run(&["checkout", "-q", "-b", "side"]);
        let mut patches = Vec::new();
        let mut add = |path: &'static str, options: &[&str]| {
            fixture.run(&["add", "-A"]);
            fixture.run(&["commit", "-q", "-m", path]);
            let mail = ["format-patch", "--stdout", "-1"];
            patches.push((fixture.run(&[&mail, options].concat()), path));
            fixture.run(&["reset", "-q", "--hard", "main"]);
            fs::create_dir_all(fixture.repo.join("j")).unwrap();
        };
        fs::create_dir(fixture.repo.join("j")).unwrap();
        fixture.write("j/new", "1\n");
        add("j/new", &[]);
        fixture.write("j/\"caf\u{E9}\"\t", "1\n");
        add("j/\"caf\u{E9}\"\t", &[]);
        fs::rename(fixture.repo.join("file"), fixture.repo.join("j/moved")).unwrap();
        add("j/moved", &["-M"]);
        fs::copy(fixture.repo.join("file"), fixture.repo.join("j/copy")).unwrap();
        add("j/copy", &["-C", "-C"]);
        fixture.run(&["checkout", "-q", "main"]);
        let _ = fs::remove_dir(fixture.repo.join("j"));
        (fixture, patches)
    }

    /// Git writes such a file through the link, also with `--3way`, and says that all went well.
    #[test]
    fn a_patch_goes_nowhere_below_a_link() {
        let _turn = one_at_a_time();
        for links in [Links::Inside, Links::Refuse] {
            let (fixture, patches) = with_patches(links);
            let outside = link_outside(&fixture, "j");
            for (mail, path) in &patches {
                assert_refused(&fixture, &inside_link(path), &|repo| {
                    patch::apply(repo, mail.as_bytes()).map(drop)
                });
                for mail in [mail, &encoded(mail)] {
                    assert_refused(&fixture, &inside_link(path), &|repo| {
                        patch::apply_mails(repo, mail.as_bytes(), 1)
                    });
                    assert_eq!(stopped(&fixture), None);
                }
            }
            // The first one of a series is not applied either.
            let good = "From: a <a@x>\nSubject: x\n\n---\ndiff --git a/ok b/ok\nnew file mode 100644\n\
                        --- /dev/null\n+++ b/ok\n@@ -0,0 +1 @@\n+1\n";
            let zeros = "0".repeat(40);
            let date = "Mon Sep 17 00:00:00 2001";
            let series = format!("From {zeros} {date}\n{good}\n{}", patches[0].0);
            assert_refused(&fixture, &inside_link("j/new"), &|repo| {
                patch::apply_mails(repo, series.as_bytes(), 2)
            });
            assert_untouched(&outside);
        }
    }

    /// No link is there yet when the patches are checked, so git has to see it.
    #[test]
    fn a_patch_that_makes_the_link_goes_nowhere_below_it() {
        let _turn = one_at_a_time();
        for links in [Links::Inside, Links::Refuse] {
            let (fixture, patches) = with_patches(links);
            let outside = link_outside(&fixture, "k");
            fs::remove_file(fixture.repo.join("k")).unwrap();
            let link = "diff --git a/j b/j\nnew file mode 120000\n--- /dev/null\n+++ b/j\n\
                        @@ -0,0 +1 @@\n+../outside\n\\ No newline at end of file\n";
            let file = str::from_utf8(NEW_FILE).unwrap().replace("/new", "/j/new");
            let both = format!("{link}{file}");
            let result = fixture.with(|repo| patch::apply(repo, both.as_bytes()));
            assert!(result.is_err(), "{result:?}");
            assert_untouched(&outside);
            let zeros = "0".repeat(40);
            let head = "Mon Sep 17 00:00:00 2001\nFrom: a <a@x>\nSubject: x\n\n---\n";
            let series = format!("From {zeros} {head}{link}\n{}", patches[0].0);
            let result = fixture.with(|repo| patch::apply_mails(repo, series.as_bytes(), 2));
            assert!(result.is_err(), "{result:?}");
            assert_untouched(&outside);
        }
    }

    /// The mail with its patch in an encoding that hides the path.
    fn encoded(mail: &str) -> String {
        let (head, body) = mail.split_once("\n\n").unwrap();
        let body = body.replace('=', "=3D").replace("j/", "=6A/");
        format!("{head}\nContent-Transfer-Encoding: quoted-printable\n\n{body}")
    }

    /// Of a series that has stopped, what is left is checked again: the link can be new.
    #[test]
    fn mails_that_stopped_go_nowhere_below_a_link() {
        let _turn = one_at_a_time();
        for links in [Links::Inside, Links::Refuse] {
            for options in [None, Some("--directory=k")] {
                let mut fixture = Fixture::with_conflict("ops-link-mails");
                fixture.rules.links = links;
                fixture.run(&["checkout", "-q", "other"]);
                commit_in(&fixture, "j/x", "1\n");
                let mails = mails(&fixture, "main..other");
                fixture.run(&["checkout", "-q", "main"]);
                let path = match options {
                    None => {
                        let result =
                            fixture.with(|repo| patch::apply_mails(repo, mails.as_bytes(), 2));
                        assert!(has_class(&result, FailureClass::Conflict), "{result:?}");
                        "j/x"
                    }
                    // Begun elsewhere, and led to another place.
                    Some(option) => {
                        let file = fixture.folder.join("mails");
                        fs::write(&file, mails + "\n").unwrap();
                        let am = ["am", "-q", "--3way", option, file.to_str().unwrap()];
                        assert!(fixture.try_run(&am).is_none());
                        "k/file"
                    }
                };
                assert_eq!(stopped(&fixture), Some(Stopped::Am));
                fixture.write("file", "both\n");
                fixture.run(&["add", "file"]);
                let outside = link_outside(&fixture, if options.is_none() { "j" } else { "k" });
                for step in [Step::Continue, Step::Skip] {
                    let is_foreign = links == Links::Refuse && options.is_some();
                    let expected = if is_foreign && step == Step::Continue {
                        OpsError::Unsupported("a git am begun with apply options".into())
                    } else {
                        inside_link(path)
                    };
                    assert_refused(&fixture, &expected, &|repo| {
                        sequencer(repo, Some(Stopped::Am), step)
                    });
                }
                assert_untouched(&outside);
                if links == Links::Inside {
                    assert_eq!(go_on(&fixture, Stopped::Am, Step::Abort), Ok(()));
                    assert_untouched(&outside);
                }
            }
        }
    }

    #[test]
    fn an_interactive_rebase_leads_nothing_through_a_link() {
        for links in [Links::Inside, Links::Refuse] {
            for backend in ["merge", "apply"] {
                for (tracked, link) in [("j/x", "j"), ("d/j", "d/j"), ("a", "a/b/j")] {
                    // The new base has the file, or a commit that is replayed adds it and the next one takes it away.
                    for is_onto in [false, true] {
                        let fixture = with_incoming("ops-link-todo", tracked, links);
                        fixture.run(&["config", "rebase.backend", backend]);
                        if !is_onto {
                            fixture.run(&["merge", "-q", "incoming"]);
                            remove(&fixture, tracked);
                        }
                        let own = fixture.commit("own", "1\n", "Own");
                        fixture.write("own", "2\n");
                        let source = if is_onto {
                            Source::Onto {
                                commit: id(&fixture, "incoming"),
                                name: "incoming".into(),
                            }
                        } else {
                            Source::From(id(&fixture, "main~2"))
                        };
                        let todo = read_todo(&fixture, &source).unwrap();
                        assert_eq!(todo.rows.last().unwrap().commit, own);
                        let mut request = request(&fixture, &todo, &[]);
                        // Another order, so that git replays them.
                        let rows = todo.rows.iter().map(|row| rebase_todo::Step {
                            commit: row.commit.clone(),
                            action: Action::Reword,
                            new_message: Some("New".into()),
                        });
                        request.rows = rows.collect();
                        let outside = link_outside(&fixture, link);
                        let result = run_rows(&fixture, &request);
                        assert_untouched(&outside);
                        if links == Links::Refuse && link == "j" {
                            assert_eq!(result, Err(inside_link(tracked)));
                        }
                    }
                }
            }
        }
    }
}
