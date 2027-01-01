//! What the undo journal records of an operation, with a real git, and what a repository is in the middle of. The
//! operations are plain git commands here.

mod repository;
#[cfg(unix)]
mod script;

use std::fs;
use std::time::Duration;

use histq_core::base::paths::PathRules;
use histq_core::git_env::listings::ListingError;
use histq_core::ops::OpsError;
use histq_core::ops::guards::{listed_paths, require_safe};
use histq_core::ops::journal::record::{Plan, begin, clear_pending, finish};
use histq_core::ops::journal::stash::{begin_resolve, begin_save, finish_resolve, record_drop};
use histq_core::ops::journal::{
    Date, Head, Kind, Mode, OperationKey, PathState, StashRef, State, Upstream,
};
use histq_core::ops::repo_state::{self, Operation, RepoState};
use serde_json::json;

use repository::{Fixture, continuing, discard, plan, whole_worktree};

/// Records the gits of `body`, which end at the first one that fails, and gives whether none did.
fn operation(fixture: &Fixture, plan: &Plan, body: &[&[&str]]) -> bool {
    fixture.with(|repo| {
        let start = begin(repo, plan, false).unwrap();
        let succeeded = body.iter().all(|args| fixture.try_run(args).is_some());
        if let Some(start) = start {
            finish(repo, plan, start, succeeded);
        }
        succeeded
    })
}

fn read(fixture: &Fixture) -> RepoState {
    let folder = fixture.repo.to_str().unwrap();
    fixture.with(|repo| repo_state::read(&mut repo.gits, folder, true, true).unwrap())
}

const MERGE: &[&[&str]] = &[&["merge", "-q", "other"]];

// MARK: - Entries

#[test]
fn an_operation_becomes_an_entry() {
    let fixture = Fixture::new("entry");
    let first = fixture.commit("file", "1\n", "Add");
    let old_tree = fixture.run(&["write-tree"]);
    fixture.write("file", "2\n");
    fixture.run(&["add", "-A"]);
    let staged = fixture.run(&["write-tree"]);
    let commit = plan(Kind::Commit, "Commit \"Edit\"", Mode::Index);
    assert!(operation(
        &fixture,
        &commit,
        &[&["commit", "-q", "-m", "Edit"]]
    ));

    let entry = fixture.last();
    let second = fixture.run(&["rev-parse", "HEAD"]);
    let head = |commit: &str| Head {
        reference: Some("refs/heads/main".into()),
        commit: Some(commit.into()),
    };
    assert_eq!(
        (&entry.before.head, &entry.after.head),
        (&head(&first), &head(&second))
    );
    // The branch of HEAD counts without being named.
    assert_eq!(entry.before.refs[0].name, "refs/heads/main");
    assert_eq!(entry.before.refs[0].oid.as_ref(), Some(&first));
    assert_eq!(
        (&entry.before.index, &entry.after.index),
        (&staged, &staged)
    );
    assert_ne!(old_tree, staged);
    assert_eq!(
        (&*entry.title, entry.mode),
        ("Commit \"Edit\"", Mode::Index)
    );
    let committed = fixture.run(&[
        "log",
        "-1",
        "--date=format-local:%Y-%m-%dT%H:%M:%SZ",
        "--format=%cd",
    ]);
    assert!(committed <= entry.date.to_string() && entry.date <= Date::now());

    // Neither what fails nor what changes nothing is worth an entry.
    let checkout = plan(Kind::Checkout, "Checkout", Mode::Carry);
    assert!(!operation(
        &fixture,
        &checkout,
        &[&["checkout", "-q", "none"]]
    ));
    assert!(operation(
        &fixture,
        &checkout,
        &[&["checkout", "-q", "main"]]
    ));
    assert_eq!(fixture.kinds(), [Kind::Commit]);

    // A branch that goes keeps its upstream, unless that is a URL.
    for (remote, is_kept) in [("origin", true), ("https://histq.invalid/x", false)] {
        fixture.run(&["branch", "gone"]);
        fixture.run(&["config", "branch.gone.remote", remote]);
        fixture.run(&["config", "branch.gone.merge", "refs/heads/there"]);
        let delete = Plan {
            refs: &["refs/heads/gone"],
            ..plan(Kind::DeleteBranch, "Delete", Mode::Index)
        };
        assert!(operation(
            &fixture,
            &delete,
            &[&["branch", "-q", "-D", "gone"]]
        ));
        let entry = fixture.last();
        let upstream = Upstream {
            remote: "origin".into(),
            merge: "refs/heads/there".into(),
        };
        assert_eq!(entry.before.refs[0].upstream, is_kept.then_some(upstream));
        assert_eq!(
            (entry.after.refs[0].oid.as_ref(), entry.after.refs.len()),
            (None, 2)
        );
    }
    let ids = fixture.state().undo.into_iter().map(|entry| entry.id);
    let mut ids: Vec<_> = ids.collect();
    ids.dedup();
    assert_eq!(ids.len(), 3);
}

#[cfg(unix)]
#[test]
fn a_discard_keeps_what_it_throws_away() {
    use std::os::unix::fs::{PermissionsExt, symlink};

    use histq_core::ops::journal::FileKind;
    use histq_core::ops::journal::record::Scope;

    let mut fixture = Fixture::new("discard");
    fs::create_dir_all(fixture.repo.join("sub/nested")).unwrap();
    fixture.commit("sub/file", "1\n", "Add");
    fixture.write("sub/file", "2\n");
    fixture.write("sub/run", "#!/bin/sh\r\n");
    fs::set_permissions(
        fixture.repo.join("sub/run"),
        PermissionsExt::from_mode(0o755),
    )
    .unwrap();
    symlink("../../secret", fixture.repo.join("sub/link")).unwrap();
    // The path of a clean from the folder does not reach this one.
    fixture.write("other", "x");
    // `clean` leaves a repository alone.
    fixture.run(&["init", "-q", "sub/nested"]);
    fixture.write("sub/nested/file", "x");

    let top = fixture.repo.clone();
    fixture.repo = top.join("sub");
    let discard = discard(Scope {
        paths: vec!["file".into()],
        is_whole_worktree: false,
        ..whole_worktree()
    });
    let body: &[&[&str]] = &[&["restore", "file"], &["clean", "-q", "-f", "-d"]];
    assert!(operation(&fixture, &discard, body));
    fixture.repo = top;

    let content = fixture.last().content.unwrap();
    assert_eq!(
        (&content.paths[..], content.removes_untracked),
        (&["sub/file".to_owned()][..], true)
    );
    let stash = format!("{}:sub/file", content.stash.unwrap());
    assert_eq!(fixture.run(&["cat-file", "blob", &stash]), "2");
    let untracked: Vec<_> = (content.untracked.iter())
        .map(|file| {
            (
                &*file.path,
                file.kind,
                fixture.run(&["cat-file", "blob", &file.blob]),
            )
        })
        .collect();
    let expected = [
        ("sub/link", FileKind::Symlink, "../../secret".to_owned()),
        ("sub/run", FileKind::Executable, "#!/bin/sh".to_owned()),
    ];
    assert_eq!(untracked, expected);
    // Its bytes, whatever a filter would make of them.
    assert_eq!(
        content.untracked[1].blob,
        "077480850a536777514d1d8f56e55edef74bbc48"
    );
}

#[test]
fn stage_and_unstage_record_only_the_index() {
    let fixture = Fixture::new("stage");
    fixture.commit("file", "1\n", "Add");
    fixture.write("file", "2\n");
    let before = fixture.run(&["write-tree"]);
    for (kind, args) in [
        (Kind::Stage, ["add", "-A"]),
        (Kind::Unstage, ["reset", "-q"]),
    ] {
        fixture.late_gits.set(0);
        assert!(operation(
            &fixture,
            &plan(kind, "Index", Mode::Index),
            &[&args]
        ));
        // One `write-tree`: people stage often.
        assert_eq!(fixture.late_gits.get(), 1);
        let (entry, now) = (fixture.last(), fixture.run(&["write-tree"]));
        assert_eq!((entry.kind, &entry.after.index), (kind, &now));
        assert_eq!(
            (entry.before.index == before, now == before),
            match kind {
                Kind::Stage => (true, false),
                _ => (false, true),
            }
        );
        assert_eq!(
            (&entry.before.head, &entry.before.refs),
            (&entry.after.head, &entry.after.refs)
        );
    }
    assert!(operation(
        &fixture,
        &plan(Kind::Unstage, "Index", Mode::Index),
        &[&["reset", "-q"]]
    ));
    assert_eq!(fixture.kinds(), [Kind::Stage, Kind::Unstage]);
}

// MARK: - Operations that stop

#[test]
fn a_stopped_operation_is_one_entry_once_it_is_done() {
    let fixture = Fixture::with_conflict("pending");
    let before = fixture.run(&["rev-parse", "HEAD"]);
    let merge = plan(Kind::Merge, "Merge other", Mode::Carry);
    assert!(!operation(&fixture, &merge, MERGE));
    let state = fixture.state();
    let pending = state.pending.unwrap();
    assert_eq!((state.undo.len(), &*pending.operation), (0, "merge"));
    assert_eq!(pending.before.head.commit.as_ref(), Some(&before));

    // Still in the middle of it.
    fixture.write("file", "both\n");
    operation(
        &fixture,
        &plan(Kind::Stage, "Stage", Mode::Index),
        &[&["add", "-A"]],
    );
    assert_eq!(fixture.state().pending.as_ref(), Some(&pending));

    assert!(operation(
        &fixture,
        &continuing(),
        &[&["merge", "--continue"]]
    ));
    let state = fixture.state();
    let [entry] = &state.undo[..] else {
        panic!("{:?}", state.undo);
    };
    assert_eq!((entry.kind, &*entry.title), (Kind::Merge, "Merge other"));
    assert_eq!(entry.before, pending.before);
    let now = fixture.run(&["rev-parse", "HEAD"]);
    assert_eq!(entry.after.head.commit.as_ref(), Some(&now));
    assert!(state.pending.is_none());
}

/// An operation that ends in another way has nothing to undo.
#[test]
fn an_operation_that_was_thrown_away_is_forgotten() {
    let fixture = Fixture::with_conflict("aborted");
    let stop = || {
        let merge = plan(Kind::Merge, "Merge other", Mode::Carry);
        assert!(!operation(&fixture, &merge, MERGE));
        assert!(fixture.state().pending.is_some());
    };
    stop();
    fixture.run(&["merge", "--abort"]);
    fixture.with(|repo| clear_pending(repo));
    assert_eq!(fixture.state(), State::default());

    stop();
    let reset = plan(Kind::Reset, "Reset", Mode::Discard);
    assert!(operation(&fixture, &reset, &[&["reset", "-q", "--hard"]]));
    assert_eq!(fixture.state(), State::default());

    // Nor has a commit that ends one of another kind.
    stop();
    fixture.run(&["merge", "--abort"]);
    assert!(fixture.try_run(&["cherry-pick", "other"]).is_none());
    fixture.write("file", "both\n");
    let pick: &[&[&str]] = &[&["add", "-A"], &["cherry-pick", "--continue"]];
    assert!(operation(&fixture, &continuing(), pick));
    assert_eq!(fixture.state(), State::default());
}

#[test]
fn a_pending_of_0_9_1_is_completed() {
    let fixture = Fixture::with_conflict("0.9.1");
    let before = fixture.run(&["rev-parse", "HEAD"]);
    let index = fixture.run(&["write-tree"]);
    assert!(fixture.try_run(MERGE[0]).is_none());
    // As Swift wrote it.
    let journal = json!({"redo": [], "version": 1, "undo": [], "pending": {
        "kind": "merge", "operation": "merge", "mode": "carry", "title": "Merge other",
        "before": {
            "refs": [{"oid": before, "name": "refs/heads/main"}], "index": index,
            "head": {"commit": before, "ref": "refs/heads/main"},
        },
    }});
    fs::write(fixture.journal(), journal.to_string().replace('/', "\\/")).unwrap();
    fixture.write("file", "both\n");
    let body: &[&[&str]] = &[&["add", "-A"], &["merge", "--continue"]];
    assert!(operation(&fixture, &continuing(), body));

    let entry = fixture.last();
    let mut recorded = serde_json::to_value(&entry.before).unwrap();
    assert_eq!(recorded, journal["pending"]["before"]);
    let after = fixture.run(&["rev-parse", "HEAD"]);
    recorded["head"]["commit"] = json!(after);
    recorded["refs"][0]["oid"] = json!(after);
    recorded["index"] = json!(fixture.run(&["write-tree"]));
    assert_eq!(serde_json::to_value(&entry.after).unwrap(), recorded);
    assert_eq!((entry.kind, &*entry.title), (Kind::Merge, "Merge other"));
}

#[test]
fn a_cancel_or_a_bad_journal_stops_no_recording_halfway() {
    let fixture = Fixture::with_conflict("cancel");
    // Nobody can stop those gits.
    let timeout = fixture.with(|repo| repo.without_cancel(|gits| (gits.new)().timeout));
    assert_eq!(timeout, Some(Duration::from_secs(30)));
    let merge = plan(Kind::Merge, "Merge other", Mode::Carry);
    fixture.with(|repo| {
        let start = begin(repo, &merge, true).unwrap().unwrap();
        assert!(fixture.try_run(MERGE[0]).is_none());
        fixture.cancel.cancel();
        finish(repo, &merge, start, false);
        assert!(begin(repo, &merge, false).unwrap().is_none());
    });
    assert!(fixture.state().pending.is_some());

    // One that is there but cannot be read stays, and the operation runs.
    let fixture = Fixture::with_conflict("journal");
    fs::create_dir(fixture.journal()).unwrap();
    let commit = plan(Kind::Commit, "Commit", Mode::Index);
    assert!(operation(
        &fixture,
        &commit,
        &[&["commit", "-q", "--allow-empty", "-m", "x"]]
    ));
    assert!(fixture.journal().is_dir());
}

// MARK: - Stashes and resolved files

#[test]
fn a_stash_is_recorded_with_the_paths_it_touches() {
    let fixture = Fixture::new("stash");
    fixture.commit("file", "1\n", "Add");
    fixture.write("file", "2\n");
    fixture.write("new", "x\n");
    fixture.save_stash();
    let hash = fixture.run(&["rev-parse", "stash@{0}"]);
    let stash = StashRef {
        hash: hash.clone(),
        message: "On main: wip \"1\"".into(),
    };
    let save = fixture.last();
    assert_eq!(
        (save.kind, save.stash.as_ref()),
        (Kind::StashSave, Some(&stash))
    );
    assert_eq!((&save.before, &save.before.index), (&save.after, &hash));
    let paths = save.paths.unwrap();
    let names: Vec<_> = paths.iter().map(|path| &*path.path).collect();
    assert_eq!(names, ["file", "new"]);
    let [file, new] = &paths[..] else { panic!() };
    let blob = |state: &PathState| {
        let blob = |blob: &str| fixture.run(&["cat-file", "blob", blob]);
        let index = state.index.as_ref().map(|index| blob(&index.blob));
        (index, state.file.as_ref().map(|file| blob(&file.blob)))
    };
    let text = |text: &str| Some(text.to_owned());
    assert_eq!(blob(&file.before), (text("1"), text("2")));
    assert_eq!(blob(&file.after), (text("1"), text("1")));
    assert_eq!(blob(&new.before), (None, text("x")));
    assert_eq!(new.after, PathState::default());
    // Nothing to save, so there is no new stash.
    fixture.save_stash();

    assert!(fixture.apply_stash("apply"));
    fixture.run(&["reset", "-q", "--hard"]);
    fixture.run(&["clean", "-q", "-f"]);
    assert!(fixture.apply_stash("pop"));
    // Dropped by the pop, so a stash of the same commit goes on the list again.
    fixture.run(&["stash", "store", "--message", &stash.message, &hash]);
    fixture.run(&["stash", "drop", "-q"]);
    assert!(fixture.with(|repo| record_drop(repo, stash.clone())));
    let mut odd = stash;
    odd.message = "two\u{2028}lines".into();
    assert!(!fixture.with(|repo| record_drop(repo, odd)));

    let undo = fixture.state().undo;
    let recorded: Vec<_> = (undo.iter())
        .map(|entry| {
            (
                entry.kind,
                &*entry.title,
                entry.dropped,
                entry.paths.is_some(),
            )
        })
        .collect();
    let expected = [
        (Kind::StashSave, "Stash changes", None, true),
        (Kind::StashApply, "Apply stash", None, true),
        (Kind::StashPop, "Pop stash", Some(true), true),
        (Kind::StashDrop, "Drop stash", None, false),
    ];
    assert_eq!(recorded, expected);
    let apply = undo[1].paths.as_ref().unwrap();
    assert_eq!(
        (&apply[0].before, &apply[0].after),
        (&file.after, &file.before)
    );

    // The edit lands in a file with another name, which no undo would find.
    let lines: String = (0..20).map(|number| format!("{number}\n")).collect();
    fixture.commit("long", &lines, "Long");
    fixture.write("long", &lines.replace("7\n", "x\n"));
    fixture.save_stash();
    fixture.run(&["mv", "long", "moved"]);
    fixture.run(&["commit", "-q", "-m", "Move"]);
    assert!(!fixture.apply_stash("apply"));
    assert!(
        fs::read_to_string(fixture.repo.join("moved"))
            .unwrap()
            .contains('x')
    );
}

#[test]
fn a_resolved_file_belongs_to_its_stop() {
    let fixture = Fixture::with_conflict("resolve");
    let resolve = |content: &str| {
        fixture.with(|repo| {
            let start = begin_resolve(repo, "file");
            fixture.write("file", content);
            fixture.run(&["add", "-A"]);
            let is_recorded = start.is_some();
            if let Some(start) = start {
                finish_resolve(repo, start, "Resolve file");
            }
            is_recorded
        })
    };
    assert!(!resolve("main\n"));
    let merge = plan(Kind::Merge, "Merge other", Mode::Carry);
    assert!(!operation(&fixture, &merge, MERGE));
    let pending = fixture.state().pending;
    assert!(resolve("both\n"));
    // It is not in conflict any more.
    assert!(!resolve("both\n"));

    let state = fixture.state();
    assert!(state.undo.is_empty() && state.pending == pending);
    let resolves = state.resolves.unwrap();
    let key = OperationKey {
        operation: "merge".into(),
        stop: Some(fixture.run(&["rev-parse", "other"])),
        head: Some(fixture.run(&["rev-parse", "HEAD"])),
    };
    assert_eq!((resolves.operation, resolves.undo.len()), (key, 1));
    let path = &resolves.undo[0].paths.as_ref().unwrap()[0];
    assert_eq!((&*path.path, &path.before), ("file", &PathState::default()));
    let blob = &path.after.index.as_ref().unwrap().blob;
    assert_eq!(fixture.run(&["cat-file", "blob", blob]), "both");
    fixture.with(|repo| clear_pending(repo));
    assert_eq!(fixture.state(), State::default());
}

// MARK: - Limits and hostile listings

#[test]
fn what_is_over_a_limit_runs_without_an_entry() {
    let mut fixture = Fixture::with_conflict("limits");
    let mut limit = |entry, content_paths| {
        fixture.limits.entry = entry;
        fixture.limits.content_paths = content_paths;
        fixture.write("a", "x");
        fixture.write("b", "x");
        let clean: &[&[&str]] = &[&["clean", "-q", "-f"]];
        assert!(operation(&fixture, &discard(whole_worktree()), clean));
        let discards = fixture.kinds().len();
        fixture.write("a", "x");
        fixture.write("b", "x");
        let start = fixture.with(|repo| begin_save(repo).is_some());
        fixture.run(&["clean", "-q", "-f"]);
        (discards, start)
    };
    assert_eq!(limit(None, Some(1)), (0, false));
    assert_eq!(limit(Some(100), None), (0, true));
    assert_eq!(limit(Some(10_000), Some(2)), (1, true));

    // The one that stopped is over, whether it is recorded or not.
    let merge = plan(Kind::Merge, "Merge other", Mode::Carry);
    assert!(!operation(&fixture, &merge, MERGE));
    assert!(fixture.state().pending.is_some());
    fixture.limits.entry = Some(100);
    fixture.write("file", "both\n");
    let body: &[&[&str]] = &[&["add", "-A"], &["merge", "--continue"]];
    assert!(operation(&fixture, &continuing(), body));
    assert!(fixture.state().pending.is_none());
    assert_eq!(fixture.kinds(), [Kind::Discard]);
}

#[test]
fn a_listing_is_read_strictly() {
    let paths = |paths: &[&str]| {
        paths
            .iter()
            .map(|&path| path.into())
            .collect::<Vec<String>>()
    };
    assert_eq!(listed_paths(b""), Ok(Vec::new()));
    assert_eq!(
        listed_paths(b"a b\n\0\xC3\xA9/x\0"),
        Ok(paths(&["a b\n", "é/x"]))
    );
    let cut = Err(OpsError::Listing(ListingError::Malformed));
    assert_eq!(listed_paths(b"a\0b"), cut);
    let unreadable = Err(OpsError::UnreadablePath(r"x\\\206/y".into()));
    assert_eq!(listed_paths(b"a\0x\\\x86/y\0"), unreadable);

    for (path, rules) in [
        ("../out", PathRules::Posix),
        ("a/.GIT/config", PathRules::Posix),
        ("/etc/x", PathRules::Posix),
        ("", PathRules::Posix),
        ("a:b", PathRules::Windows),
        (r"a\..\..\b", PathRules::Windows),
    ] {
        let refused = Err(OpsError::UnsafePath(path.into()));
        assert_eq!(require_safe(&paths(&["a", path]), rules), refused);
    }
    assert_eq!(
        require_safe(&paths(&["a:b", r"a\b"]), PathRules::Posix),
        Ok(())
    );
}

#[cfg(unix)]
#[test]
fn no_link_and_no_name_leads_out() {
    use histq_core::ops::Rules;
    use histq_core::ops::guards::require_writes_inside;
    use histq_core::ops::journal::{record::Scope, stash::begin_apply};
    use histq_core::read::submodules::Links;

    use repository::RULES;

    let mut fixture = Fixture::new("hostile");
    let outside = fixture.folder.join("outside");
    for folder in [&outside, &fixture.repo.join("dir")] {
        fs::create_dir(folder).unwrap();
        fs::write(folder.join("x"), "secret").unwrap();
    }
    fixture.commit("file", "1\n", "Add");
    fixture.write("dir/x", "changed");
    fixture.run(&["stash", "-q"]);
    let can_apply = |fixture: &Fixture| {
        let stash = fixture.run(&["rev-parse", "stash"]);
        fixture.with(|repo| begin_apply(repo, &stash).is_some())
    };
    assert!(can_apply(&fixture));
    fs::remove_dir_all(fixture.repo.join("dir")).unwrap();
    std::os::unix::fs::symlink(&outside, fixture.repo.join("dir")).unwrap();
    fixture.write("new", "x");

    // Git itself guards what it writes when the host says so.
    let top = fixture.repo.to_str().unwrap().to_owned();
    for (links, expected) in [
        (Links::Refuse, Err(OpsError::PathInsideLink("dir/x".into()))),
        (Links::Inside, Ok(())),
    ] {
        let rules = Rules { links, ..RULES };
        let found = fixture
            .with(|repo| require_writes_inside(&mut repo.gits, &top, &["ls-files", "-z"], rules));
        assert_eq!(found, expected);
    }

    // What this process itself reads never does.
    let git = fixture.program.clone();
    fixture.program = fixture.folder.join("git");
    let untracked = Scope {
        is_whole_worktree: false,
        ..whole_worktree()
    };
    let untracked = discard(untracked);
    let listed = |fixture: &Fixture, listing: &str| {
        let script = format!(
            r#"case "$*" in *--others*) printf '{listing}';; *) exec '{}' "$@";; esac"#,
            git.display()
        );
        script::write(&fixture.program, &script);
        let start = fixture.with(|repo| begin(repo, &untracked, false));
        matches!(start, Ok(Some(_)))
    };
    assert!(listed(&fixture, r"new\0dir\0nested/\0"));
    for listing in [
        r"new\0../outside/x\0",
        r"new\0dir/x\0",
        r"new\0sub/.git/config\0",
        r"new\0\377\0",
        r"new\0new",
    ] {
        assert!(!listed(&fixture, listing), "{listing}");
    }

    fixture.program = git;
    assert!(!can_apply(&fixture));
    assert_eq!(fs::read_to_string(outside.join("x")).unwrap(), "secret");
}

// MARK: - The state of a repository

#[test]
fn tells_what_a_repository_is_in_the_middle_of() {
    let mut fixture = Fixture::with_conflict("state");
    let short = |revision: &str| fixture.run(&["rev-parse", "--short", revision]);
    let (main, other, base) = (short("main"), short("other"), short("main~1"));
    let patches = fixture.folder.to_str().unwrap();
    fixture.run(&["format-patch", "-q", "-1", "-o", patches, "other"]);
    let patch = format!("{patches}/0001-Other.patch");

    let operations: [(&[&str], Operation, &str, &str); 5] = [
        (&["merge", "other"], Operation::Merge, "main", "other"),
        (
            &["rebase", "other"],
            Operation::Rebase,
            "other",
            &format!("{main} Main"),
        ),
        (
            &["cherry-pick", "other"],
            Operation::CherryPick,
            "main",
            &format!("{other} Other"),
        ),
        (
            &["revert", "main~1"],
            Operation::Revert,
            "main",
            &format!("Revert {base} Add"),
        ),
        (
            &["am", "-3", &patch],
            Operation::Am,
            "main",
            "Patch 1/1: Other",
        ),
    ];
    for (args, operation, a, b) in operations {
        assert!(fixture.try_run(args).is_none(), "{args:?}");
        if operation == Operation::Rebase {
            // Not every git writes the whole hash there.
            fixture.write(".git/rebase-merge/stopped-sha", &main);
        }
        let state = read(&fixture);
        let labels = state.labels.unwrap();
        assert_eq!(state.operation, Some(operation));
        assert_eq!((&*labels.a, &*labels.b), (a, b));
        assert_eq!(state.conflicted_paths, ["file"]);
        let verb = args[0];
        fixture.run(&[verb, "--abort"]);
        assert_eq!(read(&fixture).operation, None);
    }

    // A stash can leave conflicts without an operation. From a folder they are named from the top.
    fixture.write("file", "stash\n");
    fixture.run(&["stash", "-q"]);
    fixture.run(&["checkout", "-q", "--detach", "other"]);
    fs::create_dir(fixture.repo.join("sub")).unwrap();
    fixture.try_run(&["stash", "apply"]);
    fixture.repo.push("sub");
    let state = read(&fixture);
    let labels = state.labels.unwrap();
    assert_eq!(
        (state.operation, state.conflicted_paths),
        (None, vec!["file".to_owned()])
    );
    assert_eq!((labels.a, &*labels.b), (other, "Incoming"));
}
