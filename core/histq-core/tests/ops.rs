//! The operations on the index, commits, branches and tags, with a real git: what each does and records, what it
//! refuses, and that a name or a path is never an option or a pattern.

mod repository;
#[cfg(unix)]
mod script;

use std::cell::{Cell, RefCell};
use std::fs;

use histq_core::ops::frame::journaled;
use histq_core::ops::index::{Signing, amend, commit, edit_message, stage, unstage};
use histq_core::ops::journal::step::{Direction, step};
use histq_core::ops::journal::{Entry, Kind, Mode};
use histq_core::ops::refs::{
    Changes, Target, checkout, checkout_files, create_branch, create_tag, delete_branch,
    delete_tag, rename_branch,
};
use histq_core::ops::{NameKind, OpsError, Repo, is_valid_name};

use repository::{Fixture, has_failed, run_all};

type Operation<'a> = &'a dyn Fn(&mut Repo) -> Result<(), OpsError>;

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
    fixture.rules.links = histq_core::read::submodules::Links::Refuse;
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
        for (links, expected) in [
            (histq_core::read::submodules::Links::Inside, inside),
            (histq_core::read::submodules::Links::Refuse, refuse),
        ] {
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

// MARK: - Links

#[cfg(unix)]
mod links {
    use std::os::unix::fs::symlink;
    use std::path::{Path, PathBuf};

    use histq_core::read::submodules::Links;

    use super::*;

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
                let link = fixture.repo.join(link);
                if changes == Changes::Stash {
                    // The link is in the stash, and does not fit any more.
                    let Err(OpsError::AutostashKept(Some(stash))) = &result else {
                        panic!("{tracked} {result:?}");
                    };
                    let files = ["ls-tree", "-r", "--name-only", &format!("{stash}^3")];
                    let name = link.strip_prefix(&fixture.repo).unwrap().to_str().unwrap();
                    assert_eq!(fixture.run(&files), name);
                } else {
                    // Git refuses to lose it, but not a link that leads to the file that comes.
                    assert!(result.is_ok() || link.is_symlink(), "{tracked} {result:?}");
                }

                let fixture = with_incoming("ops-inside", tracked, Links::Inside);
                let name = link.strip_prefix(&fixture.repo).unwrap().to_str().unwrap();
                let outside = link_outside(&fixture, name);
                let paths = owned(&[tracked]);
                let result = fixture.with(|repo| checkout_files(repo, &paths, "incoming"));
                assert_untouched(&outside);
                assert_eq!(result, Ok(()));
                let file = fixture.repo.join(tracked);
                assert_eq!(fs::read(&file).unwrap(), b"INCOMING\n");
                assert!(file.symlink_metadata().unwrap().is_file());
                assert!(!fixture.repo.join(name).is_symlink());
            }
        }
    }
}
