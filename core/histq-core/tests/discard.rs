//! Discards, with a real git: whatever has an entry comes back with undo, and what the user was not asked about is not
//! deleted without one.

mod repository;
#[cfg(unix)]
mod script;

use std::cell::Cell;
use std::collections::BTreeMap;
use std::fs;
use std::path::PathBuf;
use std::sync::{Arc, Mutex};

use histq_core::ops::discard::{discard, discard_all, remove_untracked};
use histq_core::ops::history::{ResetMode, merge, reset};
use histq_core::ops::journal::Kind;
use histq_core::ops::journal::step::{Direction, step};
use histq_core::ops::{OpsError, Repo};
use histq_core::process::{CancelToken, GitCommand, GitError};
use histq_core::read::submodules::Links;

use repository::{Everything, Fixture, has_failed, link_folder, network};

type Done = Result<(), OpsError>;
type Change<'a> = &'a dyn Fn(&Fixture);
type Files = BTreeMap<String, (u32, Vec<u8>)>;

fn owned(paths: &[&str]) -> Vec<String> {
    paths.iter().map(|&path| path.into()).collect()
}

/// Writes `path` and makes the folders on the way.
fn put(fixture: &Fixture, path: &str, text: &str) {
    if let Some((folder, _)) = path.rsplit_once('/') {
        fs::create_dir_all(fixture.repo.join(folder)).unwrap();
    }
    fixture.write(path, text);
}

fn put_away(fixture: &Fixture, path: &str) {
    let full = fixture.repo.join(path);
    if full.is_dir() {
        fs::remove_dir_all(full).unwrap();
    } else {
        fs::remove_file(full).unwrap();
    }
}

/// Puts a file with `text` in the place of all that is at `path`.
fn swap(fixture: &Fixture, path: &str, text: &str) {
    put_away(fixture, path);
    put(fixture, path, text);
}

fn make_repository(fixture: &Fixture, path: &str) {
    fs::create_dir_all(fixture.repo.join(path)).unwrap();
    fixture.run(&["-C", path, "init", "-q"]);
    fixture.run(&["-C", path, "commit", "-q", "--allow-empty", "-m", "Sub"]);
}

/// Files, and the submodules `sub` and `a/sub`.
fn with_files(name: &str) -> Fixture {
    let fixture = Fixture::new(name);
    for path in ["f", "d/x", "d/y", "e/z", "a/b"] {
        put(&fixture, path, "1\n");
    }
    for path in ["sub", "a/sub"] {
        make_repository(&fixture, path);
    }
    fs::write(fixture.repo.join(".git/info/exclude"), "*.log\n").unwrap();
    fixture.commit("g", "1\n", "Add");
    fixture
}

const PATHS: usize = 0;
const UNSTAGED: usize = 1;
const ALL: usize = 2;
const ALL_AND_UNTRACKED: usize = 3;
const REMOVE: usize = 4;

/// Discards `paths`, all that is not staged, or all.
fn run(fixture: &Fixture, operation: usize, paths: &[&str]) -> Done {
    let network = network(fixture);
    fixture.with(|repo| match operation {
        PATHS => discard(repo, &network, &owned(paths)),
        UNSTAGED => discard_all(repo, false, true),
        _ => discard_all(repo, operation == ALL_AND_UNTRACKED, false),
    })
}

fn remove(fixture: &Fixture, paths: &[&str]) -> Done {
    fixture.with(|repo| remove_untracked(repo, &owned(paths)))
}

fn go(fixture: &Fixture, direction: Direction) -> Done {
    fixture.with(|repo| step(repo, direction)).map(drop)
}

/// The one entry of the journal is undone, redone and undone again.
fn assert_comes_back(fixture: &Fixture, before: &Everything, why: &str) {
    assert_eq!(fixture.kinds(), [Kind::Discard], "{why}");
    let after = fixture.everything();
    for (direction, expected) in [
        (Direction::Undo, before),
        (Direction::Redo, &after),
        (Direction::Undo, before),
    ] {
        assert_eq!(go(fixture, direction), Ok(()), "{direction:?}, {why}");
        assert_eq!(&fixture.everything(), expected, "{direction:?}, {why}");
    }
}

fn assert_refused(fixture: &Fixture, before: &Everything, why: &str) {
    assert_eq!(&fixture.everything(), before, "{why}");
    assert!(fixture.kinds().is_empty(), "{why}");
}

fn unsupported(what: &str) -> Done {
    Err(OpsError::Unsupported(what.into()))
}

fn title(fixture: &Fixture) -> String {
    fixture.last().title
}

// MARK: - Every state of a file

/// What a row of the table expects.
const BACK: &str = "undo brings all back";
/// There was nothing to discard.
const SAME: &str = "nothing changes";
/// Git itself refuses.
const FAILS: &str = "an error of git";
/// `.gitmodules` has none there.
const NO_SUBMODULE: &str = "no submodule";

type Row<'a> = (&'a str, &'a [&'a str], Change<'a>, [&'a str; 4]);

/// Runs each row for the paths, for all that is not staged, for all, and for all with the untracked files.
fn check(rows: &[Row]) {
    for (name, paths, change, expected) in rows {
        for (operation, expected) in expected.iter().enumerate() {
            let fixture = with_files("discard");
            change(&fixture);
            let before = fixture.everything();
            let result = run(&fixture, operation, paths);
            let why = format!("{name}, {operation}: {result:?}");
            match *expected {
                BACK => {
                    assert_eq!(result, Ok(()), "{why}");
                    assert_ne!(fixture.everything(), before, "{why}");
                    assert_comes_back(&fixture, &before, &why);
                }
                SAME => {
                    assert_eq!(result, Ok(()), "{why}");
                    assert_refused(&fixture, &before, &why);
                }
                expected => {
                    if expected == FAILS {
                        assert!(has_failed(&result), "{why}");
                    } else if expected == NO_SUBMODULE {
                        let is_failure = matches!(result, Err(OpsError::SubmodulesFailed { .. }));
                        assert!(is_failure, "{why}");
                    } else {
                        assert_eq!(result, unsupported(expected), "{why}");
                    }
                    assert_refused(&fixture, &before, &why);
                }
            }
        }
    }
}

fn overlook(fixture: &Fixture, path: &str) {
    fixture.run(&["update-index", "--assume-unchanged", path]);
}

/// Commits a link that is a file with its text on the disk, as on Windows.
fn commit_link_as_file(fixture: &Fixture) {
    fixture.run(&["config", "core.symlinks", "false"]);
    fixture.write("link", "d/x");
    let id = fixture.run(&["hash-object", "-w", "--no-filters", "link"]);
    let entry = format!("120000,{id},link");
    fixture.run(&["update-index", "--add", "--cacheinfo", &entry]);
    fixture.run(&["commit", "-q", "-m", "Link"]);
}

fn ignore(fixture: &Fixture, pattern: &str) {
    fs::write(fixture.repo.join(".git/info/exclude"), pattern).unwrap();
}

/// Whether the stash of an entry has the file depends on what else has changed, so each comes with and without an edit.
#[test]
fn a_file_in_the_place_of_a_submodule_is_not_thrown_away() {
    const SUB: &str = "discarding what is at sub, a file in the place of a submodule";
    const A_SUB: &str = "discarding what is at a/sub, a file in the place of a submodule";
    let rows: [Row; 10] = [
        (
            "a staged folder",
            &["g"],
            &|f| {
                put_away(f, "sub");
                f.run(&["rm", "-q", "--cached", "sub"]);
                put(f, "sub/mine", "mine\n");
                f.run(&["add", "sub"]);
                f.write("g", "mine\n");
            },
            [BACK; 4],
        ),
        ("a file", &["sub"], &|f| swap(f, "sub", "mine\n"), [SUB; 4]),
        (
            "a file and an edit",
            &["sub"],
            &|f| {
                swap(f, "sub", "mine\n");
                f.write("g", "mine\n");
            },
            [SUB; 4],
        ),
        (
            "in a folder",
            &["a/sub"],
            &|f| swap(f, "a/sub", "mine\n"),
            [A_SUB; 4],
        ),
        (
            "in a folder, by the folder",
            &["a"],
            &|f| {
                swap(f, "a/sub", "mine\n");
                f.write("g", "mine\n");
            },
            [A_SUB; 4],
        ),
        // The config or a mark keep it out of every listing.
        (
            "hidden",
            &["sub"],
            &|f| {
                swap(f, "sub", "mine\n");
                f.run(&["config", "diff.ignoreSubmodules", "all"]);
            },
            [SUB; 4],
        ),
        (
            "overlooked",
            &["sub"],
            &|f| {
                swap(f, "sub", "mine\n");
                overlook(f, "sub");
            },
            [
                SUB,
                "discarding the changes of sub, which git was told to overlook",
                "discarding the changes of sub, which git was told to overlook",
                "discarding the changes of sub, which git was told to overlook",
            ],
        ),
        (
            "no longer tracked",
            &["sub"],
            &|f| {
                f.run(&["rm", "-q", "--cached", "sub"]);
                swap(f, "sub", "mine\n");
            },
            [FAILS, SAME, SUB, SUB],
        ),
        // Now the index has it, and so has the stash.
        (
            "staged",
            &["a/sub"],
            &|f| {
                swap(f, "a/sub", "mine\n");
                f.run(&["add", "a/sub"]);
                f.write("a/sub", "again\n");
            },
            [BACK; 4],
        ),
        // Git leaves the folder alone.
        (
            "a folder",
            &["sub"],
            &|f| {
                put_away(f, "sub");
                put(f, "sub/mine", "mine\n");
            },
            [SAME; 4],
        ),
    ];
    check(&rows);
}

/// It goes itself, and not what it leads to. On Windows git takes a junction for a folder.
#[cfg(unix)]
#[test]
fn a_link_is_thrown_away_as_a_file_is() {
    const SUB: &str = "discarding what is at sub, a file in the place of a submodule";
    let link = |fixture: &Fixture, path: &str| {
        put_away(fixture, path);
        let outside = fixture.folder.join("outside");
        fs::create_dir_all(&outside).unwrap();
        fs::write(outside.join("x"), "OUTSIDE\n").unwrap();
        link_folder(&outside, &fixture.repo.join(path));
    };
    let below = "discarding what is at f/mine, because undo could not bring it back";
    let commit_link = |fixture: &Fixture| {
        link(fixture, "f");
        fixture.run(&["add", "f"]);
        fixture.run(&["commit", "-q", "-m", "Link"]);
        put_away(fixture, "f");
    };
    let rows: [Row; 5] = [
        ("for a submodule", &["sub"], &|f| link(f, "sub"), [SUB; 4]),
        ("for a file", &["f"], &|f| link(f, "f"), [BACK; 4]),
        (
            "made a file",
            &["f"],
            &|f| {
                commit_link(f);
                f.write("f", "mine\n");
            },
            [BACK; 4],
        ),
        // An undo would find the link on the way.
        (
            "made a folder",
            &["f"],
            &|f| {
                commit_link(f);
                put(f, "f/mine", "mine\n");
            },
            [below; 4],
        ),
        (
            "made a folder that is staged",
            &["g"],
            &|f| {
                commit_link(f);
                put(f, "f/mine", "mine\n");
                f.run(&["add", "-A", "f"]);
                f.write("g", "mine\n");
            },
            [BACK; 4],
        ),
    ];
    check(&rows);
}

/// Git makes room for what it writes, whatever is there.
#[test]
fn what_is_in_the_way_of_a_discard_comes_back_or_stays() {
    const NO_WAY: &str = "discarding what is at f/in/.git, because undo could not bring it back";
    let in_f = "discarding what is at f/.git, because undo could not bring it back";
    let empty = "discarding what is at f, because undo could not bring it back";
    let rows: [Row; 12] = [
        (
            "a folder",
            &["f"],
            &|f| {
                put_away(f, "f");
                put(f, "f/in/mine", "mine\n");
                put(f, "f/mine.log", "ignored\n");
            },
            [BACK; 4],
        ),
        (
            "an empty folder",
            &["f"],
            &|f| {
                put_away(f, "f");
                fs::create_dir(f.repo.join("f")).unwrap();
            },
            [empty; 4],
        ),
        (
            "a repository",
            &["f"],
            &|f| {
                put_away(f, "f");
                make_repository(f, "f");
            },
            ["discarding f, which is a repository now"; 4],
        ),
        // Git does not call it one yet.
        (
            "a repository without a commit",
            &["f"],
            &|f| {
                put_away(f, "f");
                fs::create_dir(f.repo.join("f")).unwrap();
                f.run(&["-C", "f", "init", "-q"]);
            },
            [in_f; 4],
        ),
        (
            "a repository in a folder",
            &["f"],
            &|f| {
                put_away(f, "f");
                make_repository(f, "f/in");
                put(f, "f/mine", "mine\n");
            },
            [NO_WAY; 4],
        ),
        // To the index it is a submodule that has not changed.
        (
            "a staged repository",
            &["f"],
            &|f| {
                put_away(f, "f");
                make_repository(f, "f");
                f.run(&["add", "f"]);
                f.write("g", "mine\n");
            },
            [NO_SUBMODULE, BACK, in_f, in_f],
        ),
        (
            "a file for a folder",
            &["d/x"],
            &|f| swap(f, "d", "mine\n"),
            [BACK; 4],
        ),
        (
            "an ignored file for a folder",
            &["d"],
            &|f| {
                swap(f, "d", "mine\n");
                ignore(f, "d\n");
            },
            [BACK; 4],
        ),
        (
            "a staged file for a folder",
            &["d"],
            &|f| {
                swap(f, "d", "mine\n");
                f.run(&["add", "-A", "d"]);
                f.write("d", "again\n");
            },
            [BACK; 4],
        ),
        (
            "a file for a folder with a submodule",
            &["a/b"],
            &|f| swap(f, "a", "mine\n"),
            [BACK; 4],
        ),
        (
            "a file for what is no longer tracked",
            &["g"],
            &|f| {
                f.run(&["rm", "-q", "-r", "--cached", "d"]);
                swap(f, "d", "mine\n");
                f.write("g", "mine\n");
            },
            [BACK; 4],
        ),
        (
            "a folder for what is no longer tracked",
            &["g"],
            &|f| {
                f.run(&["rm", "-q", "--cached", "f"]);
                put_away(f, "f");
                put(f, "f/mine.log", "ignored\n");
                f.write("g", "mine\n");
            },
            [BACK; 4],
        ),
    ];
    check(&rows);
}

/// `sub` with another commit on each side, and `f` too.
fn stop_in_a_conflict(fixture: &Fixture) {
    let commit = |text: &str| {
        fixture.run(&["-C", "sub", "commit", "-q", "--allow-empty", "-m", text]);
        fixture.commit("f", text, text);
    };
    fixture.run(&["checkout", "-q", "-b", "side"]);
    commit("side\n");
    fixture.run(&["checkout", "-q", "main"]);
    fixture.run(&["-C", "sub", "reset", "-q", "--hard", "HEAD~1"]);
    commit("main\n");
    assert!(fixture.try_run(&["merge", "-q", "side"]).is_none());
    assert_eq!(fixture.run(&["ls-files", "-u"]).lines().count(), 6);
}

/// No stash can have the changes then, but these would go without a word.
#[test]
fn a_conflict_changes_nothing_of_what_is_refused() {
    const SUB: &str = "discarding what is at sub, a file in the place of a submodule";
    let rows: [Row; 4] = [
        (
            "a file for a submodule",
            &["sub"],
            &|f| {
                stop_in_a_conflict(f);
                swap(f, "sub", "mine\n");
            },
            [SUB; 4],
        ),
        // Only they still have it, and the reset deletes what is there.
        (
            "a file for a submodule that we deleted",
            &["sub"],
            &|f| {
                f.run(&["checkout", "-q", "-b", "side"]);
                f.run(&["-C", "sub", "commit", "-q", "--allow-empty", "-m", "Two"]);
                f.commit("side", "1\n", "Side");
                f.run(&["checkout", "-q", "main"]);
                f.run(&["rm", "-q", "--cached", "sub"]);
                f.run(&["commit", "-q", "-m", "No sub"]);
                put_away(f, "sub");
                assert!(f.try_run(&["merge", "-q", "side"]).is_none());
                assert_eq!(f.run(&["ls-files", "-u"]).lines().count(), 2);
                let _ = fs::remove_dir(f.repo.join("sub"));
                f.write("sub", "mine\n");
            },
            [FAILS, FAILS, SUB, SUB],
        ),
        (
            "a folder for a file",
            &["f"],
            &|f| {
                stop_in_a_conflict(f);
                put_away(f, "f");
                put(f, "f/mine.log", "ignored\n");
            },
            ["discarding what is at f/mine.log, because undo could not bring it back"; 4],
        ),
        (
            "a repository for a file",
            &["f"],
            &|f| {
                stop_in_a_conflict(f);
                put_away(f, "f");
                make_repository(f, "f");
            },
            ["discarding f, which is a repository now"; 4],
        ),
    ];
    check(&rows);
}

#[test]
fn a_file_that_git_was_told_to_overlook_or_skip_is_not_thrown_away_by_mistake() {
    let edits = ["discarding the changes of f, which git was told to overlook"; 4];
    let rows: [Row; 12] = [
        (
            "overlooked",
            &["f", "g"],
            &|f| {
                f.write("f", "mine\n");
                overlook(f, "f");
                f.write("g", "mine\n");
            },
            edits,
        ),
        (
            "overlooked and gone",
            &["f"],
            &|f| {
                put_away(f, "f");
                overlook(f, "f");
            },
            edits,
        ),
        // With line ends that git stores in another way.
        (
            "overlooked and as it was",
            &["f", "g"],
            &|f| {
                f.run(&["config", "core.autocrlf", "true"]);
                f.write("f", "1\r\n");
                overlook(f, "f");
                f.write("g", "mine\r\n");
            },
            [BACK; 4],
        ),
        (
            "overlooked and committed with other line ends",
            &["f", "g"],
            &|f| {
                f.commit("f", "1\r\n", "Lines");
                f.run(&["config", "core.autocrlf", "true"]);
                overlook(f, "f");
                f.write("g", "mine\r\n");
            },
            [BACK; 4],
        ),
        (
            "an overlooked link that is a file",
            &["link", "g"],
            &|f| {
                commit_link_as_file(f);
                overlook(f, "link");
                f.write("g", "mine\n");
            },
            [BACK; 4],
        ),
        (
            "an overlooked link that is a file with an edit",
            &["link", "g"],
            &|f| {
                commit_link_as_file(f);
                f.write("link", "mine");
                overlook(f, "link");
            },
            ["discarding the changes of link, which git was told to overlook"; 4],
        ),
        (
            "a link that is a file",
            &["link", "g"],
            &|f| {
                commit_link_as_file(f);
                f.write("g", "mine\n");
            },
            [BACK; 4],
        ),
        (
            "a link that is a file with an edit",
            &["link"],
            &|f| {
                commit_link_as_file(f);
                f.write("link", "mine");
            },
            [BACK; 4],
        ),
        (
            "a folder in the place of a link that is a file",
            &["link"],
            &|f| {
                commit_link_as_file(f);
                put_away(f, "link");
                put(f, "link/mine", "mine\n");
            },
            ["discarding what is at link/mine, because undo could not bring it back"; 4],
        ),
        // Git leaves it alone, and refuses to move it.
        (
            "skipped",
            &["f"],
            &|f| {
                f.write("f", "mine\n");
                f.run(&["update-index", "--skip-worktree", "f"]);
                f.write("g", "mine\n");
            },
            [FAILS, BACK, BACK, BACK],
        ),
        (
            "skipped and staged",
            &["g"],
            &|f| {
                f.write("f", "staged\n");
                f.run(&["add", "f"]);
                f.write("f", "mine\n");
                f.run(&["update-index", "--skip-worktree", "f"]);
                f.write("g", "mine\n");
            },
            [BACK, BACK, FAILS, FAILS],
        ),
        (
            "no longer tracked",
            &["g"],
            &|f| {
                f.run(&["rm", "-q", "--cached", "f"]);
                f.write("f", "mine\n");
                f.write("g", "mine\n");
            },
            [BACK; 4],
        ),
    ];
    check(&rows);

    // A reset takes the link for unchanged too.
    let fixture = with_files("discard-link-file");
    commit_link_as_file(&fixture);
    for path in ["link", "g"] {
        let before = fixture.everything();
        fixture.write(path, "mine");
        let changed = fixture.everything();
        let reset = fixture.with(|repo| reset(repo, "HEAD", ResetMode::Hard, None));
        assert_eq!((reset, fixture.everything()), (Ok(()), before));
        assert_eq!(go(&fixture, Direction::Undo), Ok(()));
        assert_eq!(fixture.everything(), changed);
        fixture.run(&["reset", "-q", "--hard"]);
    }

    // Nothing is stored for a look.
    let fixture = with_files("discard-look");
    fixture.write("f", "mine\n");
    overlook(&fixture, "f");
    assert!(run(&fixture, PATHS, &["f"]).is_err());
    let id = fixture.run(&["hash-object", "f"]);
    assert_eq!(fixture.try_run(&["cat-file", "-e", &id]), None);
}

/// The apps have asked: "This cannot be undone." So it runs as git alone would, and nothing says that it can be undone.
#[test]
fn what_git_cannot_save_is_discarded_without_an_entry() {
    let stop = |fixture: &Fixture, theirs: &str| {
        fixture.run(&["checkout", "-q", "-b", "side"]);
        fixture.commit(theirs, "side\n", "Side");
        fixture.run(&["checkout", "-q", "main"]);
        fixture.commit("f", "main\n", "Main");
        fixture.try_run(&["merge", "-q", "--no-commit", "side"])
    };
    let states: [(&str, Change); 5] = [
        ("a merge", &|f| assert!(stop(f, "side").is_some())),
        ("a conflict", &|f| assert!(stop(f, "f").is_none())),
        ("a rebase", &|f| {
            f.commit("f", "2\n", "Two");
            let stops = ["rebase", "-q", "-x", "false", "HEAD~1"];
            assert!(f.try_run(&stops).is_none());
        }),
        ("announced", &|f| {
            f.write("n", "mine\n");
            f.run(&["add", "-N", "n"]);
        }),
        ("no commit", &|f| {
            f.run(&["checkout", "-q", "--orphan", "new"]);
        }),
    ];
    let make = |change: Change, in_the_way: bool| {
        let fixture = Fixture::new("discard-unsaved");
        for path in ["f", "d/x"] {
            put(&fixture, path, "1\n");
        }
        fixture.commit("g", "1\n", "Add");
        change(&fixture);
        for path in ["g", "u"] {
            fixture.write(path, "mine\n");
        }
        if in_the_way {
            swap(&fixture, "d", "mine\n");
        }
        fixture
    };
    let discard = |fixture: &Fixture, operation, path: &str| match operation {
        REMOVE => remove(fixture, &["u"]),
        _ => run(fixture, operation, &[path]),
    };
    let by_git = |fixture: &Fixture, operation, path: &str| {
        let gits: &[&[&str]] = match operation {
            PATHS => &[&["restore", "--", path]],
            UNSTAGED => &[&["restore", "--", "."]],
            ALL => &[&["reset", "-q", "--hard"]],
            ALL_AND_UNTRACKED => &[&["reset", "-q", "--hard"], &["clean", "-q", "-f", "-d"]],
            _ => &[&["clean", "-q", "-f", "-d", "--", "u"]],
        };
        gits.iter().all(|args| fixture.try_run(args).is_some())
    };
    // Without what has the time of a commit in it.
    let outcome = |fixture: &Fixture| {
        let all = fixture.everything();
        let markers = ["MERGE_HEAD", "rebase-merge"];
        let markers = markers.map(|name| fixture.repo.join(".git").join(name).exists());
        (all.files, all.index, all.stashes, markers)
    };
    for (name, change) in states {
        for in_the_way in [false, true] {
            for operation in [PATHS, UNSTAGED, ALL, ALL_AND_UNTRACKED, REMOVE] {
                let path = if in_the_way { "d/x" } else { "g" };
                let fixture = make(change, in_the_way);
                let before = fixture.everything();
                let result = discard(&fixture, operation, path);
                let why = format!("{name}, {in_the_way}, {operation}: {result:?}");
                // A reset to no commit writes nothing.
                let is_written = operation != REMOVE
                    && (name != "no commit" || [PATHS, UNSTAGED].contains(&operation));
                if in_the_way && is_written {
                    let expected = "discarding what is at d, because undo could not bring it back";
                    assert_eq!(result, unsupported(expected), "{why}");
                    assert_refused(&fixture, &before, &why);
                    continue;
                }
                let plain = make(change, in_the_way);
                let is_done = by_git(&plain, operation, path);
                // Only a file in conflict stops git.
                let expected = (name, operation) != ("a conflict", UNSTAGED);
                assert_eq!((result.is_ok(), is_done), (expected, expected), "{why}");
                assert_eq!(outcome(&fixture), outcome(&plain), "{why}");
                // Untracked files need no stash.
                if operation == REMOVE && ["announced", "no commit"].contains(&name) {
                    assert_comes_back(&fixture, &before, &why);
                } else {
                    assert!(fixture.kinds().is_empty(), "{why}");
                    assert_eq!(fixture.state().pending, None, "{why}");
                }
            }
        }
    }
}

/// The merge is still to be recorded when it ends, but not after a reset has thrown it away.
#[test]
fn a_discard_in_a_merge_that_is_to_be_recorded_leaves_the_rest_of_it() {
    let rows = [(PATHS, true), (ALL, false)];
    for (operation, is_pending) in rows {
        let fixture = Fixture::with_conflict("discard-pending");
        fixture.commit("g", "1\n", "More");
        let merged = fixture.with(|repo| merge(repo, "other", None, None));
        assert!(merged.is_err());
        let pending = fixture.state().pending;
        assert!(pending.is_some());
        fixture.write("g", "mine\n");
        assert_eq!(run(&fixture, operation, &["g"]), Ok(()));
        let state = fixture.state();
        assert_eq!(state.pending, pending.filter(|_| is_pending), "{operation}");
        assert!(state.undo.is_empty());
    }
}

/// What the entry before it has is still true, or it is refused.
#[test]
fn a_discard_without_an_entry_leaves_the_one_before_it_right() {
    let announce = |fixture: &Fixture| {
        fixture.write("n", "mine\n");
        fixture.run(&["add", "-N", "n"]);
    };
    type Operation<'a> = &'a dyn Fn(&Fixture) -> Done;
    let of_g: Operation = &|f| run(f, PATHS, &["g"]);
    let all: Operation = &|f| run(f, ALL_AND_UNTRACKED, &[]);
    let of_u: Operation = &|f| remove(f, &["u"]);
    let soft: Operation = &|f| f.with(|repo| reset(repo, "HEAD~1", ResetMode::Soft, None));
    let hard: Operation = &|f| f.with(|repo| reset(repo, "HEAD~1", ResetMode::Hard, None));
    // What the user writes between the two, and what the undo of the first one brings back, unless it is refused.
    type Row<'a> = (
        &'a str,
        Operation<'a>,
        Operation<'a>,
        &'a [&'a str],
        Option<&'a [&'a str]>,
    );
    let rows: [Row; 10] = [
        ("one, one", of_g, of_g, &["g"], Some(&["g"])),
        ("one, all", of_g, all, &["g", "u"], Some(&["g"])),
        ("all, one", all, of_g, &["g"], Some(&["g", "u"])),
        // This `u` is still there.
        ("all, one of two", all, of_g, &["g", "u"], None),
        ("all, all", all, all, &["g", "u"], Some(&["g", "u"])),
        ("untracked twice", of_u, of_u, &["u"], Some(&["u"])),
        ("all, untracked", all, of_u, &["u"], Some(&["g", "u"])),
        ("a soft reset, one", soft, of_g, &["g"], Some(&[])),
        ("a hard reset, one", hard, of_g, &["g"], Some(&["f", "g"])),
        (
            "a hard reset, all",
            hard,
            all,
            &["g", "u"],
            Some(&["f", "g"]),
        ),
    ];
    for (name, first, second, written, back) in rows {
        for by_limit in [false, true] {
            let why = format!("{name} {by_limit}");
            let mut fixture = with_files("discard-before");
            fixture.commit("f", "2\n", "Two");
            for path in ["g", "u"] {
                fixture.write(path, "mine\n");
            }
            let before = fixture.everything();
            assert_eq!(first(&fixture), Ok(()), "{why}");
            let state = fixture.state();
            for path in written {
                fixture.write(path, "again\n");
            }
            if by_limit {
                fixture.limits.content_paths = Some(0);
            } else {
                // Untracked files need no stash, so another operation is in the way of their entry.
                announce(&fixture);
                fs::write(
                    fixture.repo.join(".git/CHERRY_PICK_HEAD"),
                    &before.head[..41],
                )
                .unwrap();
            }
            assert_eq!(second(&fixture), Ok(()), "{why}");
            fixture.limits.content_paths = None;
            let _ = fs::remove_file(fixture.repo.join(".git/CHERRY_PICK_HEAD"));
            assert_eq!(fixture.state().undo, state.undo, "{why}");
            let mut expected = fixture.everything();
            let result = go(&fixture, Direction::Undo);
            // While a file is announced, an undo can refuse more.
            let is_undone = back.is_some() && (by_limit || result.is_ok());
            assert_eq!(result.is_ok(), is_undone, "{why}: {result:?}");
            if let Some(back) = back.filter(|_| is_undone) {
                let announced = (expected.index.lines()).filter(|line| line.ends_with("\tn"));
                let mut index: Vec<_> = before.index.lines().chain(announced).collect();
                index.sort_by_key(|line| line.split('\t').nth(1));
                expected.index = index.join("\n");
                expected.head.clone_from(&before.head);
                expected.refs.clone_from(&before.refs);
                for &path in back {
                    let file = before.files[path].clone();
                    expected.files.insert(path.into(), file);
                }
            }
            assert_eq!(fixture.everything(), expected, "{why}");
        }
    }
}

/// A redo would delete it, although this did not.
#[test]
fn an_untracked_file_that_git_leaves_is_in_no_entry() {
    let fixture = with_files("discard-left");
    // `git clean` takes this folder for the file that the index has.
    put_away(&fixture, "f");
    put(&fixture, "f/mine", "mine\n");
    fixture.write("u", "mine\n");
    let before = fixture.everything();
    assert_eq!(remove(&fixture, &["f"]), Ok(()));
    assert_refused(&fixture, &before, "nothing went");
    assert_eq!(remove(&fixture, &["f", "u"]), Ok(()));
    assert!(fixture.repo.join("f/mine").exists() && !fixture.repo.join("u").exists());
    assert_comes_back(&fixture, &before, "one went");
}

// MARK: - What goes

#[test]
fn a_discard_takes_what_it_was_asked_for() {
    let change = |name: &str| {
        let fixture = with_files(name);
        for path in ["f", "g", "d/x"] {
            fixture.write(path, "staged\n");
        }
        fixture.run(&["add", "-A"]);
        for path in ["g", "d/x", "d/new", "new", "new.log"] {
            put(&fixture, path, "mine\n");
        }
        fixture
    };
    // From the folder `d`: a reset takes the whole worktree, all else only the folder.
    type Operation<'a> = &'a dyn Fn(&Fixture) -> Done;
    let rows: [(&str, &str, Operation, &[&str]); 9] = [
        (
            "Discard changes",
            "",
            &|f| run(f, PATHS, &["g", "d"]),
            &["M  d/x", "M  f", "M  g", "?? d/new", "?? new"],
        ),
        (
            "Discard changes",
            "d",
            &|f| run(f, PATHS, &["x"]),
            &["M  d/x", "M  f", "MM g", "?? d/new", "?? new"],
        ),
        (
            "Discard all unstaged changes",
            "",
            &|f| run(f, UNSTAGED, &[]),
            &["M  d/x", "M  f", "M  g", "?? d/new", "?? new"],
        ),
        (
            "Discard all unstaged changes",
            "d",
            &|f| run(f, UNSTAGED, &[]),
            &["M  d/x", "M  f", "MM g", "?? d/new", "?? new"],
        ),
        (
            "Discard all changes",
            "d",
            &|f| run(f, ALL, &[]),
            &["?? d/new", "?? new"],
        ),
        (
            "Discard all changes",
            "",
            &|f| run(f, ALL_AND_UNTRACKED, &[]),
            &[],
        ),
        (
            "Discard all changes",
            "d",
            &|f| run(f, ALL_AND_UNTRACKED, &[]),
            &["?? new"],
        ),
        (
            "Delete untracked files",
            "",
            &|f| remove(f, &["d/", "new", "new.log", "f"]),
            &["M  f", "MM d/x", "MM g"],
        ),
        (
            "Delete untracked files",
            "d",
            &|f| remove(f, &["new"]),
            &["M  f", "MM d/x", "MM g", "?? new"],
        ),
    ];
    for (expected, folder, operation, left) in rows {
        let mut fixture = change("discard-scope");
        let before = fixture.everything();
        let top = fixture.repo.clone();
        fixture.repo = top.join(folder);
        assert_eq!(operation(&fixture), Ok(()), "{expected}");
        assert_eq!(title(&fixture), expected);
        fixture.repo = top;
        let status = fixture.run(&["status", "--porcelain", "-uall"]);
        let mut status: Vec<_> = status.lines().map(str::trim_end).collect();
        status.sort_by_key(|line| line.trim_start().to_owned());
        let mut left: Vec<_> = left.to_vec();
        left.sort_by_key(|line| line.trim_start().to_owned());
        assert_eq!(status, left, "{expected} in {folder}");
        assert!(fixture.repo.join("new.log").exists());
        assert_comes_back(&fixture, &before, expected);
    }
}

/// The discard takes the edit of a `.gitignore` too, and what it ignored was in no question and is in no entry.
#[test]
fn a_file_that_only_the_changes_ignore_stays() {
    for operation in [UNSTAGED, ALL] {
        let fixture = with_files("discard-ignore");
        fixture.commit(".gitignore", "*.old\n", "Ignore");
        fixture.write(".gitignore", "*.tmp\n");
        for path in ["mine.tmp", "mine.old", "w/mine.tmp", "g"] {
            put(&fixture, path, "mine\n");
        }
        let before = fixture.everything();
        let unstaged_only = operation == UNSTAGED;
        let result = fixture.with(|repo| discard_all(repo, true, unstaged_only));
        assert_eq!(result, Ok(()));
        let left = ["mine.tmp", "w/mine.tmp", "mine.old"];
        let left = left.map(|path| fixture.repo.join(path).exists());
        assert_eq!(left, [true, true, false], "{operation}");
        assert_comes_back(&fixture, &before, "an edit of what is ignored");
    }
    // Nor does a `.git` go that only a staged file keeps.
    let fixture = with_files("discard-uncovered");
    put(&fixture, "w/.git/notes", "mine\n");
    put(&fixture, "w/new", "mine\n");
    fixture.run(&["add", "w/new"]);
    fixture.write("w/mine", "mine\n");
    let before = fixture.everything();
    assert_eq!(run(&fixture, ALL_AND_UNTRACKED, &[]), Ok(()));
    let left = fixture.everything().files;
    assert!(left.contains_key("w/.git/notes") && !left.contains_key("w/new"));
    assert_comes_back(&fixture, &before, "a repository beside a staged file");
    // Here git cleans only after the reset, and then `mine.tmp` would go too.
    let fixture = with_files("discard-ignore-folder");
    fixture.write(".gitignore", "*.tmp\n");
    fixture.write("n", "mine\n");
    fixture.run(&["add", "-A"]);
    put_away(&fixture, "n");
    for path in ["n/mine", "n/mine.tmp"] {
        put(&fixture, path, "mine\n");
    }
    let before = fixture.everything();
    let expected = unsupported("discarding what is at n, because undo could not bring it back");
    assert_eq!(run(&fixture, ALL_AND_UNTRACKED, &[]), expected);
    assert_refused(&fixture, &before, "a folder for a staged file");
}

/// What the user sets for the output of git changes nothing here.
#[test]
fn the_config_of_the_user_does_not_stop_a_discard() {
    for operation in [PATHS, UNSTAGED, ALL, ALL_AND_UNTRACKED, REMOVE] {
        let fixture = with_files("discard-config");
        fixture.write("f", "stash\n");
        fixture.run(&["stash", "-q"]);
        for (key, value) in [
            ("status.showStash", "true"),
            ("status.branch", "true"),
            ("status.short", "true"),
            ("status.renames", "copies"),
            ("status.relativePaths", "false"),
            ("status.showUntrackedFiles", "no"),
            ("status.submoduleSummary", "true"),
            ("diff.noprefix", "true"),
            ("diff.mnemonicPrefix", "true"),
            ("diff.relative", "true"),
            ("diff.renames", "copies"),
            ("diff.submodule", "log"),
            ("diff.ignoreSubmodules", "all"),
            ("diff.external", "false"),
            ("diff.wsErrorHighlight", "all"),
            ("core.quotePath", "true"),
            ("core.abbrev", "5"),
            ("color.ui", "always"),
            ("color.status", "always"),
            ("color.diff", "always"),
            ("column.ui", "always"),
            ("clean.requireForce", "true"),
            ("advice.statusHints", "true"),
            ("stash.showIncludeUntracked", "true"),
        ] {
            fixture.run(&["config", key, value]);
        }
        // One has to move from `d` too.
        fixture.run(&["mv", "d/x", "moved"]);
        for path in ["g", "u", "w/\u{e9} \"q\"", "w/in/u"] {
            if cfg!(unix) || !path.contains('"') {
                put(&fixture, path, "mine\n");
            }
        }
        let before = fixture.everything();
        let result = match operation {
            REMOVE => remove(&fixture, &["u", "w"]),
            _ => run(&fixture, operation, &["g"]),
        };
        assert_eq!(result, Ok(()), "{operation}");
        assert_ne!(fixture.everything(), before, "{operation}");
        assert_comes_back(&fixture, &before, "with a config");
    }
}

/// Git would read these names as patterns, and a `-` as an option.
#[test]
fn the_paths_of_a_discard_are_literal() {
    let fixture = Fixture::new("discard-literal");
    for path in ["[ab]", "a", "-f"] {
        put(&fixture, path, "1\n");
    }
    fixture.commit("g", "1\n", "Add");
    let text = |path: &str| fs::read_to_string(fixture.repo.join(path)).ok();
    for path in ["[ab]", "a", "-f"] {
        fixture.write(path, "2\n");
    }
    assert_eq!(run(&fixture, PATHS, &["[ab]", "-f"]), Ok(()));
    let texts = ["[ab]", "-f", "a"].map(|path| text(path).unwrap());
    assert_eq!(texts, ["1\n", "1\n", "2\n"]);
    for path in ["[xy]", "x", "-n"] {
        fixture.write(path, "1\n");
    }
    assert_eq!(remove(&fixture, &["[xy]", "-n"]), Ok(()));
    assert_eq!(
        ["[xy]", "-n", "x"].map(|path| text(path).is_some()),
        [false, false, true]
    );
}

/// More than a command line of Windows holds, in one entry.
#[test]
fn many_paths_are_one_discard() {
    let fixture = Fixture::new("discard-many");
    let long = "x".repeat(100);
    let tracked: Vec<_> = (0..300)
        .map(|number| format!("d/{number}-{long}"))
        .collect();
    let untracked: Vec<_> = (0..300)
        .map(|number| format!("new/{number}-{long}"))
        .collect();
    for path in &tracked {
        put(&fixture, path, "1\n");
    }
    fixture.commit("other", "1\n", "Add");
    let network = network(&fixture);
    for path in tracked.iter().chain(&untracked) {
        put(&fixture, path, "mine\n");
    }
    // Neither the discard nor its undo touches this one.
    fixture.write("other", "mine\n");
    let before = fixture.everything();
    let discarded = fixture.with(|repo| discard(repo, &network, &tracked));
    assert_eq!(discarded, Ok(()));
    assert_eq!(fixture.run(&["diff", "--name-only"]), "other");
    assert_comes_back(&fixture, &before, "tracked");
    let removed = fixture.with(|repo| remove_untracked(repo, &untracked));
    assert_eq!((removed, fixture.kinds().len()), (Ok(()), 1));
    assert_eq!(fixture.run(&["ls-files", "--others"]), "");
    assert_comes_back(&fixture, &before, "untracked");
}

/// The first part can take the `.gitignore` that the others need.
#[test]
fn many_paths_take_no_ignored_file() {
    let fixture = Fixture::new("discard-many-ignored");
    fixture.commit("f", "1\n", "Add");
    let long = "x".repeat(100);
    let mut paths = vec![".gitignore".to_owned(), "w".into()];
    paths.extend((0..300).map(|number| format!("new/{number}-{long}")));
    paths.extend(["z".into(), "w/in".into()]);
    for path in &paths[2..303] {
        put(&fixture, path, "mine\n");
    }
    for folder in ["z", "w/in"] {
        let _ = fs::remove_file(fixture.repo.join(folder));
        put(&fixture, &format!("{folder}/mine"), "mine\n");
        put(&fixture, &format!("{folder}/mine.tmp"), "ignored\n");
    }
    fixture.write(".gitignore", "z/*.tmp\n");
    put(&fixture, "w/.gitignore", "*.tmp\n");
    let before = fixture.everything();
    let removed = fixture.with(|repo| remove_untracked(repo, &paths));
    assert_eq!(removed, Ok(()));
    for path in ["z/mine.tmp", "w/in/mine.tmp"] {
        assert!(fixture.repo.join(path).exists(), "{path}");
    }
    assert_comes_back(&fixture, &before, "in parts");
}

// MARK: - What is refused

#[test]
fn a_path_that_leads_out_is_refused() {
    let fixture = with_files("discard-paths");
    fixture.write("f", "mine\n");
    fs::write(fixture.folder.join("x"), "OUTSIDE\n").unwrap();
    let before = fixture.everything();
    let both = |paths: &[&str]| [run(&fixture, PATHS, paths), remove(&fixture, paths)];
    assert_eq!(both(&[]), [Err(OpsError::NoPaths), Err(OpsError::NoPaths)]);
    for path in ["../x", "d/../f", "d//x", "", ".git/config", "/x"] {
        for result in both(&["f", path]) {
            assert_eq!(result, Err(OpsError::UnsafePath(path.into())));
        }
    }
    assert_refused(&fixture, &before, "paths");
    let mut fixture = fixture;
    fixture.rules.links = Links::Refuse;
    for path in ["../x", "d//x"] {
        for result in [run(&fixture, PATHS, &[path]), remove(&fixture, &[path])] {
            assert_eq!(result, Err(OpsError::PathInsideLink(path.into())));
        }
    }
    assert_eq!(
        fs::read_to_string(fixture.folder.join("x")).unwrap(),
        "OUTSIDE\n"
    );
}

/// The names come from an index that somebody made by hand: git itself refuses to add them.
#[test]
fn a_discard_writes_no_name_of_the_index_that_leads_out() {
    let absolute = |fixture: &Fixture| {
        fixture
            .folder
            .join("y")
            .to_str()
            .unwrap()
            .replace('\\', "/")
    };
    let names: [&dyn Fn(&Fixture) -> String; 3] =
        [&|_| "../x".into(), &|_| ".git/hooks/x".into(), &absolute];
    for name in names {
        for operation in [PATHS, UNSTAGED, ALL, ALL_AND_UNTRACKED] {
            let fixture = with_files("discard-index");
            let name = name(&fixture);
            let id = fixture.run(&["hash-object", "-w", "f"]);
            let stand_in = "z".repeat(name.len());
            let entry = format!("100644,{id},{stand_in}");
            fixture.run(&["update-index", "--add", "--cacheinfo", &entry]);
            let index = fixture.repo.join(".git/index");
            let mut bytes = fs::read(&index).unwrap();
            let at = bytes
                .windows(name.len())
                .position(|part| part == stand_in.as_bytes());
            let at = at.unwrap();
            bytes[at..at + name.len()].copy_from_slice(name.as_bytes());
            fs::write(&index, &bytes).unwrap();
            fixture.write("g", "mine\n");
            let result = run(&fixture, operation, &["."]);
            let expected = Err(OpsError::UnsafePath(name.clone()));
            if cfg!(windows) {
                assert!(result.is_err(), "{name} {operation}");
            } else {
                assert_eq!(result, expected, "{name} {operation}");
            }
            let written = [fixture.folder.join("x"), fixture.folder.join("y")];
            let written = written
                .into_iter()
                .chain([fixture.repo.join(".git/hooks/x")]);
            assert!(
                !written.into_iter().any(|file| file.exists()),
                "{name} {operation}"
            );
            assert_eq!(
                fs::read_to_string(fixture.repo.join("g")).unwrap(),
                "mine\n"
            );
            assert!(fixture.kinds().is_empty());
        }
    }
}

/// `d` becomes a link to a folder outside that has the files of `d`. Gives that folder.
fn link_outside(fixture: &Fixture) -> PathBuf {
    put_away(fixture, "d");
    let outside = fixture.folder.join("outside");
    fs::create_dir(&outside).unwrap();
    for name in ["x", "y", "other"] {
        fs::write(outside.join(name), "OUTSIDE\n").unwrap();
    }
    link_folder(&outside, &fixture.repo.join("d"));
    outside
}

fn assert_untouched(outside: &PathBuf) {
    let names = fs::read_dir(outside).unwrap();
    let mut names: Vec<_> = names.map(|entry| entry.unwrap().file_name()).collect();
    names.sort_unstable();
    assert_eq!(names, ["other", "x", "y"]);
    for name in names {
        assert_eq!(fs::read(outside.join(name)).unwrap(), b"OUTSIDE\n");
    }
}

#[test]
fn nothing_is_discarded_behind_a_link() {
    let rules: &[Links] = if cfg!(windows) {
        &[Links::Refuse]
    } else {
        &[Links::Inside, Links::Refuse]
    };
    for &links in rules {
        let mut fixture = with_files("discard-link");
        fixture.rules.links = links;
        let outside = link_outside(&fixture);
        fixture.write("g", "mine\n");
        let before = fixture.everything();
        for operation in [PATHS, UNSTAGED, ALL, ALL_AND_UNTRACKED] {
            let result = run(&fixture, operation, &["g", "d/x"]);
            if links == Links::Refuse {
                assert_eq!(result, Err(OpsError::PathInsideLink("d/x".into())));
            } else {
                // Git would delete the link, and it cannot save the changes then.
                let expected = "discarding what is at d, because undo could not bring it back";
                assert_eq!(result, unsupported(expected));
            }
            assert_refused(&fixture, &before, "a link");
            assert_untouched(&outside);
        }
        // Behind the link git finds nothing to delete, or it may not look.
        for path in ["d/other", "d/"] {
            let result = remove(&fixture, &[path]);
            if links == Links::Refuse {
                // Git for Windows takes the link for the folder that the index has, and would delete `other`.
                let below = if path == "d/" { "d/x" } else { path };
                assert_eq!(result, Err(OpsError::PathInsideLink(below.into())));
            }
            assert_untouched(&outside);
        }
        // No change is listed there, as when the files behind the link are the same.
        if links == Links::Refuse {
            fixture.run(&["update-index", "--skip-worktree", "d/x", "d/y"]);
            let refused = Err(OpsError::PathInsideLink("d/x".into()));
            assert_eq!(run(&fixture, ALL_AND_UNTRACKED, &[]), refused);
            assert_untouched(&outside);
            fixture.run(&["update-index", "--no-skip-worktree", "d/x", "d/y"]);
        }
        // On Windows a stash goes through it. Elsewhere there is no stash, and no entry.
        if cfg!(unix) {
            assert_eq!(run(&fixture, PATHS, &["g"]), Ok(()));
            assert!(fixture.kinds().is_empty());
            assert_untouched(&outside);
        }
        // The rest of the worktree has none.
        fixture.run(&["rm", "-q", "-r", "--cached", "d"]);
        fixture.run(&["commit", "-q", "-m", "No d"]);
        assert_eq!(run(&fixture, ALL_AND_UNTRACKED, &[]), Ok(()));
        assert_untouched(&outside);
        assert!(!fixture.repo.join("d").exists());
    }
}

/// Only Windows tells a link of a folder from one of a file.
#[cfg(windows)]
#[test]
fn a_link_of_a_folder_comes_back_as_one() {
    use std::os::windows::fs::{FileTypeExt, symlink_dir};

    let fixture = with_files("discard-folder-link");
    let link = fixture.repo.join("link");
    if symlink_dir("d", &link).is_err() {
        return; // Not in developer mode.
    }
    let before = fixture.everything();
    assert_eq!(run(&fixture, ALL_AND_UNTRACKED, &[]), Ok(()));
    assert!(fs::symlink_metadata(&link).is_err());
    assert_eq!(go(&fixture, Direction::Undo), Ok(()));
    let kind = fs::symlink_metadata(&link).unwrap().file_type();
    assert!(kind.is_symlink_dir());
    assert_eq!(fixture.everything(), before);
    assert_eq!(go(&fixture, Direction::Redo), Ok(()));
    assert!(fs::symlink_metadata(&link).is_err() && fixture.repo.join("d/x").exists());
}

/// Without a way back these stay: what is in the way of a file was not in the question of the app.
#[test]
fn what_no_entry_holds_does_not_make_room() {
    let refused = |path: &str| {
        unsupported(&format!(
            "discarding what is at {path}, because undo could not bring it back"
        ))
    };
    let mut fixture = with_files("discard-limit");
    put_away(&fixture, "f");
    for path in ["f/1", "f/2"] {
        put(&fixture, path, "mine\n");
    }
    let before = fixture.everything();
    let network = network(&fixture);
    let result = fixture.with(|repo| {
        repo.journal = None;
        discard(repo, &network, &owned(&["f"]))
    });
    assert_eq!(result, refused("f/1"));
    fixture.limits.content_paths = Some(1);
    assert_eq!(run(&fixture, PATHS, &["f"]), refused("f/1"));
    assert_refused(&fixture, &before, "a limit");
    fixture.limits.content_paths = None;
    // Nothing can be added to a journal that is a folder.
    fs::create_dir(fixture.journal()).unwrap();
    assert_eq!(run(&fixture, PATHS, &["f"]), refused("f/1"));
    assert_eq!(fixture.everything(), before);
    fs::remove_dir(fixture.journal()).unwrap();

    // Those that the user has named go all the same. This is the rule of the apps for too many files.
    fixture.run(&["checkout", "-q", "-f", "--", "f"]);
    for path in ["1", "2"] {
        fixture.write(path, "mine\n");
    }
    fixture.limits.content_paths = Some(1);
    assert_eq!(remove(&fixture, &["1", "2"]), Ok(()));
    assert!(!fixture.repo.join("1").exists() && fixture.kinds().is_empty());
}

/// Git lists nothing of a `.git` that is no repository, and deletes it with its folder.
#[test]
fn a_broken_repository_is_not_deleted_with_its_folder() {
    let mut fixture = with_files("discard-broken");
    fixture.commit("f", "2\n", "Two");
    put(&fixture, "new/mine", "mine\n");
    put(&fixture, "new/.git/objects/x", "mine\n");
    let before = fixture.everything();
    let expected = unsupported("discarding what is at new, because undo could not bring it back");
    let operations: [&dyn Fn(&mut Repo) -> Done; 2] =
        [&|repo| remove_untracked(repo, &owned(&["new"])), &|repo| {
            discard_all(repo, true, false)
        }];
    // Whether or not it would be recorded.
    let assert_stays = |fixture: &Fixture, before: &Everything, why: &str| {
        for operation in operations {
            assert_eq!(fixture.with(operation), expected, "{why}");
            assert_refused(fixture, before, why);
        }
    };
    assert_stays(&fixture, &before, "recorded");
    fixture.limits.content_paths = Some(0);
    assert_stays(&fixture, &before, "over a limit");
    fixture.limits.content_paths = None;
    for operation in operations {
        let result = fixture.with(|repo| {
            repo.journal = None;
            operation(repo)
        });
        assert_eq!(result, expected);
    }
    assert_refused(&fixture, &before, "no journal");
    let stops = ["rebase", "-q", "-x", "false", "HEAD~1"];
    assert!(fixture.try_run(&stops).is_none());
    assert_stays(&fixture, &fixture.everything(), "a rebase");
    fixture.run(&["rebase", "--abort"]);
    // Then the folder stays.
    assert_eq!(remove(&fixture, &["new/mine"]), Ok(()));
    assert_comes_back(&fixture, &before, "one file of it");
}

/// Git leaves it alone, so it is in the way of no discard.
#[test]
fn a_repository_in_an_untracked_folder_stays() {
    let operations: [&dyn Fn(&mut Repo) -> Done; 2] = [
        &|repo| remove_untracked(repo, &owned(&["new", "nested"])),
        &|repo| discard_all(repo, true, false),
    ];
    let mut fixture = with_files("discard-nested");
    for path in ["nested", "new/nested"] {
        make_repository(&fixture, path);
    }
    put(&fixture, "new/mine", "mine\n");
    let before = fixture.everything();
    for limit in [None, Some(0)] {
        for operation in operations {
            fixture.limits.content_paths = limit;
            assert_eq!(fixture.with(operation), Ok(()), "{limit:?}");
            let mut left = before.clone();
            left.files.remove("new/mine");
            assert_eq!(fixture.everything(), left, "{limit:?}");
            put(&fixture, "new/mine", "mine\n");
        }
    }
}

/// A reset takes a path out of the index that was only staged. Then `git clean` would take all that is there, and no
/// listing had it: git says nothing about the files of a submodule.
#[test]
fn what_is_in_the_folder_of_a_staged_path_is_not_deleted() {
    for broken in [None, Some("new/.git/notes"), Some("new/.git")] {
        let fixture = with_files("discard-staged-folder");
        make_repository(&fixture, "new");
        fixture.run(&["add", "new"]);
        put_away(&fixture, "new/.git");
        if let Some(path) = broken {
            put(&fixture, path, "nowhere\n");
        }
        put(&fixture, "new/mine", "mine\n");
        fixture.write("f", "mine\n");
        let result = run(&fixture, ALL_AND_UNTRACKED, &[]);
        let mine = fixture.repo.join("new/mine");
        assert!(mine.exists(), "{broken:?} {result:?}");
    }

    let fixture = with_files("discard-staged-folder");
    fixture.write("x", "staged\n");
    fixture.run(&["add", "x"]);
    put_away(&fixture, "x");
    put(&fixture, "x/y", "mine\n");
    put(&fixture, "x/.git/notes", "mine\n");
    let before = fixture.everything();
    let result = run(&fixture, ALL_AND_UNTRACKED, &[]);
    let what = "discarding what is at x, because undo could not bring it back";
    assert_eq!(result, unsupported(what));
    assert_refused(&fixture, &before, "a file");

    // Without a `.git` all of it is recorded.
    put_away(&fixture, "x/.git");
    let before = fixture.everything();
    assert_eq!(run(&fixture, ALL_AND_UNTRACKED, &[]), Ok(()));
    assert_comes_back(&fixture, &before, "a folder");
}

/// Each `.git` that `git clean` would delete stops the discard, and no other one does.
#[test]
fn only_a_broken_repository_that_goes_is_refused() {
    let broken = |fixture: &Fixture, path: &str| {
        put(fixture, &format!("{path}/.git/notes"), "mine\n");
    };
    let mine = |fixture: &Fixture, paths: &[&str]| {
        for path in paths {
            put(fixture, path, "mine\n");
        }
    };
    // The folder of the gits, the path to remove, and what the refusal names.
    type Row<'a> = (&'a str, Change<'a>, &'a str, &'a str, Option<&'a str>);
    let rows: [Row; 27] = [
        ("alone", &|f| broken(f, "only"), "", "only", Some("only")),
        (
            "beside a file",
            &|f| {
                mine(f, &["nest/f"]);
                broken(f, "nest/sub");
            },
            "",
            "nest",
            Some("nest/sub"),
        ),
        ("deep", &|f| broken(f, "a/x/y"), "", "a", Some("a/x/y")),
        (
            "a file that leads nowhere",
            &|f| put(f, "dot/.git", "gitdir: nowhere\n"),
            "",
            "dot",
            Some("dot"),
        ),
        (
            "a name that git quotes",
            &|f| broken(f, "\u{e9}"),
            "",
            "\u{e9}",
            Some("\u{e9}"),
        ),
        // These git leaves alone.
        (
            "of a tracked folder",
            &|f| {
                broken(f, "d");
                mine(f, &["d/mine"]);
            },
            "",
            "d",
            None,
        ),
        (
            "real, of a tracked folder",
            &|f| {
                make_repository(f, "d");
                mine(f, &["d/mine"]);
            },
            "",
            "d/mine",
            None,
        ),
        (
            "real",
            &|f| {
                make_repository(f, "w/in");
                mine(f, &["w/mine"]);
            },
            "",
            "w",
            None,
        ),
        (
            "real, without a commit",
            &|f| {
                mine(f, &["w/mine"]);
                f.run(&["-C", "w", "init", "-q"]);
            },
            "",
            "w",
            None,
        ),
        (
            "beside an ignored file",
            &|f| {
                broken(f, "w");
                mine(f, &["w/mine.log", "w/in/mine"]);
            },
            "",
            "w",
            None,
        ),
        (
            "with only an ignored file",
            &|f| {
                broken(f, "w");
                mine(f, &["w/in/mine.log"]);
            },
            "",
            "w",
            None,
        ),
        (
            "ignored",
            &|f| {
                broken(f, "w/x.log");
                mine(f, &["w/mine"]);
            },
            "",
            "w",
            None,
        ),
        // A folder in one that stays goes as a whole.
        (
            "below an ignored file",
            &|f| {
                broken(f, "w/in/x");
                mine(f, &["w/mine.log"]);
            },
            "",
            "w",
            Some("w/in/x"),
        ),
        (
            "beside a real one",
            &|f| {
                broken(f, "w/b");
                make_repository(f, "w/in");
            },
            "",
            "w",
            Some("w/b"),
        ),
        (
            "around a real one",
            &|f| {
                broken(f, "w");
                make_repository(f, "w/in");
            },
            "",
            "w",
            Some("w"),
        ),
        (
            "an empty folder",
            &|f| fs::create_dir_all(f.repo.join("w/in")).unwrap(),
            "",
            "w",
            None,
        ),
        // What goes depends on the path.
        (
            "a file of it",
            &|f| {
                broken(f, "w");
                mine(f, &["w/mine"]);
            },
            "",
            "w/mine",
            None,
        ),
        (
            "a folder of it",
            &|f| {
                broken(f, "w");
                mine(f, &["w/in/mine"]);
            },
            "",
            "w/in",
            None,
        ),
        (
            "a folder with it",
            &|f| {
                broken(f, "w/in");
                mine(f, &["w/in/mine", "w/mine"]);
            },
            "",
            "w/in/",
            Some("w/in"),
        ),
        ("all", &|f| broken(f, "w/in"), "", ".", Some("w/in")),
        (
            "from a folder",
            &|f| broken(f, "d/w"),
            "d",
            "w",
            Some("d/w"),
        ),
        (
            "all of a folder",
            &|f| broken(f, "d/w"),
            "d",
            ".",
            Some("d/w"),
        ),
        ("not of a folder", &|f| broken(f, "w"), "d", ".", None),
        // No clean of its own, but what makes room for it would take it too.
        (
            "in the place of a file, by its name",
            &|f| {
                put_away(f, "f");
                broken(f, "f");
            },
            "",
            "f",
            None,
        ),
        ("a bare one", &|f| mine(f, &["w/b.git/HEAD"]), "", "w", None),
        (
            "a name in letters of another case",
            &|f| put(f, "w/.GIT/notes", "mine\n"),
            "",
            "w",
            Some("w"),
        ),
        ("nothing", &|f| mine(f, &["w/mine"]), "", "w", None),
    ];
    let has_repository = |path: &String| {
        let mut parts = path.split('/');
        parts.any(|part| part.eq_ignore_ascii_case(".git"))
    };
    let gone_from = |before: &Files, left: &Files| -> Vec<String> {
        let gone = before.keys().filter(|path| !left.contains_key(*path));
        gone.cloned().collect()
    };
    for (name, change, folder, path, refused) in rows {
        for by_path in [true, false] {
            // All takes more than these rows say.
            let is_all = !by_path
                && ["of it", "by its name", "not of"]
                    .iter()
                    .any(|part| name.contains(part));
            if is_all {
                continue;
            }
            let make = || {
                let mut fixture = with_files("discard-dot-git");
                change(&fixture);
                fixture.repo = fixture.repo.join(folder);
                fixture
            };
            let at_top = |fixture: &Fixture| {
                let mut files = Files::new();
                repository::read_files(&fixture.folder.join("repo"), "", &mut files);
                files
            };
            let (fixture, plain) = (make(), make());
            let (before, plain_before) = (at_top(&fixture), at_top(&plain));
            let result = if by_path {
                remove(&fixture, &[path])
            } else {
                run(&fixture, ALL_AND_UNTRACKED, &[])
            };
            let scope = if by_path { path } else { "." };
            if !by_path {
                plain.run(&["reset", "-q", "--hard"]);
            }
            plain.run(&["clean", "-q", "-f", "-d", "--", scope]);
            let why = format!("{name} {by_path}: {result:?}");
            // The ids of its commits are its own.
            let gone = gone_from(&plain_before, &at_top(&plain));
            let loses_one = gone.iter().any(has_repository);
            assert_eq!(loses_one, refused.is_some(), "{why} {gone:?}");
            match refused {
                Some(path) => {
                    let what = format!(
                        "discarding what is at {path}, because undo could not bring it back"
                    );
                    assert_eq!(result, unsupported(&what), "{why}");
                    assert_eq!(at_top(&fixture), before, "{why}");
                }
                None => {
                    assert_eq!(result, Ok(()), "{why}");
                    assert_eq!(gone_from(&before, &at_top(&fixture)), gone, "{why}");
                }
            }
        }
    }
}

/// Such as Windows cannot have. An undo would refuse them, so they are in no entry.
#[cfg(unix)]
#[test]
fn a_name_that_windows_cannot_have_is_removed_without_an_entry() {
    use histq_core::base::paths::PathRules;

    for name in ["a.", "CON"] {
        let mut fixture = with_files("discard-names");
        fixture.rules.path = PathRules::Windows;
        fixture.write(name, "mine\n");
        assert_eq!(remove(&fixture, &[name]), Ok(()));
        assert!(!fixture.repo.join(name).exists() && fixture.kinds().is_empty());
    }
}

// MARK: - After a failure

/// Nothing has changed, or an entry says what has.
fn assert_nothing_is_lost(fixture: &Fixture, before: &Everything, why: &str) {
    if fixture.kinds().is_empty() {
        assert_eq!(&fixture.everything(), before, "{why}");
    } else {
        assert_eq!(fixture.kinds(), [Kind::Discard], "{why}");
        assert_eq!(go(fixture, Direction::Undo), Ok(()), "{why}");
        assert_eq!(&fixture.everything(), before, "{why}");
    }
}

#[test]
fn a_discard_cancelled_at_any_git_loses_nothing() {
    let long = "x".repeat(100);
    let many: Vec<_> = (0..300)
        .map(|number| format!("new/{number}-{long}"))
        .collect();
    let make = |is_many: bool, links| {
        let mut fixture = with_files("discard-cancel");
        fixture.rules.links = links;
        fixture.write("f", "staged\n");
        fixture.run(&["add", "f"]);
        put_away(&fixture, "d");
        for path in ["f", "g", "d", "u"] {
            put(&fixture, path, "mine\n");
        }
        for path in many.iter().filter(|_| is_many) {
            put(&fixture, path, "mine\n");
        }
        fixture
    };
    let paths = owned(&["f", "d/x"]);
    type Operation<'a> = &'a dyn Fn(&mut Repo, &histq_core::ops::network::Network) -> Done;
    let operations: [Operation; 5] = [
        &|repo, network| discard(repo, network, &paths),
        &|repo, _| discard_all(repo, false, true),
        &|repo, _| discard_all(repo, true, false),
        &|repo, _| remove_untracked(repo, &owned(&["u"])),
        // In two parts.
        &|repo, _| remove_untracked(repo, &many),
    ];
    for (number, operation) in operations.into_iter().enumerate() {
        for links in [Links::Inside, Links::Refuse] {
            let mut recorded = 0;
            for last in 1.. {
                let mut fixture = make(number == 4, links);
                let before = fixture.everything();
                let network = network(&fixture);
                let gits = Cell::new(0);
                let mut prepare = |_: &mut _| {
                    gits.set(gits.get() + 1);
                    if gits.get() == last {
                        fixture.cancel.cancel();
                    }
                };
                let result = fixture.with_prepared(&mut prepare, |repo| operation(repo, &network));
                let why = format!("{number} {links:?} {last}");
                if gits.get() < last {
                    assert_eq!(
                        (result, fixture.kinds()),
                        (Ok(()), vec![Kind::Discard]),
                        "{why}"
                    );
                    break;
                }
                assert_eq!(result, Err(OpsError::Git(GitError::Cancelled)), "{why}");
                recorded += fixture.kinds().len();
                fixture.cancel = CancelToken::new();
                assert_nothing_is_lost(&fixture, &before, &why);
            }
            // The first of two writes was done.
            assert_eq!(
                recorded,
                usize::from([2, 4].contains(&number)),
                "{number} {links:?}"
            );
        }
    }
}

/// The reset is done, and half of the untracked files are gone.
#[cfg(unix)]
#[test]
fn a_discard_that_fails_halfway_can_be_undone() {
    use std::os::unix::fs::PermissionsExt;

    let fixture = with_files("discard-half");
    fixture.write("f", "mine\n");
    for path in ["1", "locked/2", "z"] {
        put(&fixture, path, "mine\n");
    }
    let before = fixture.everything();
    let set_mode = |mode| {
        let folder = fixture.repo.join("locked");
        fs::set_permissions(folder, PermissionsExt::from_mode(mode)).unwrap();
    };
    set_mode(0o555);
    let result = run(&fixture, ALL_AND_UNTRACKED, &[]);
    set_mode(0o755);
    assert!(has_failed(&result), "{result:?}");
    let left = fixture.everything().files;
    assert!(!left.contains_key("1") && left.contains_key("locked/2"));
    assert_eq!(title(&fixture), "Discard all changes");
    assert_nothing_is_lost(&fixture, &before, "half");

    // These changed nothing, so there is nothing to undo.
    fs::remove_file(fixture.journal()).unwrap();
    assert!(has_failed(&run(&fixture, PATHS, &["f", "missing"])));
    let lock = fixture.repo.join(".git/index.lock");
    fs::write(&lock, "").unwrap();
    assert!(run(&fixture, ALL, &[]).is_err());
    fs::remove_file(lock).unwrap();
    assert_refused(&fixture, &before, "no such file, and a lock");
}

/// A reset writes the index last, so the files that it was done with are as HEAD has them.
#[cfg(unix)]
mod halfway {
    use std::os::unix::fs::PermissionsExt;

    use histq_core::ops::journal::step::UndoError;

    use super::*;

    /// A change of each kind, staged and not. `locked/b` comes before `new` in the index.
    fn change(autocrlf: bool) -> Fixture {
        let fixture = Fixture::new("discard-halfway");
        let (one, staged, mine) = if autocrlf {
            fixture.run(&["config", "core.autocrlf", "true"]);
            ("1\r\n", "staged\r\n", "mine\r\n")
        } else {
            ("1\n", "staged\n", "mine\n")
        };
        for path in ["a", "b", "gone", "kept", "locked/b", "m", "z"] {
            put(&fixture, path, one);
        }
        make_repository(&fixture, "d");
        fixture.run(&["add", "-A"]);
        fixture.run(&["commit", "-q", "-m", "Add"]);
        put_away(&fixture, "d");
        for path in ["a", "d", "new", "z"] {
            fixture.write(path, staged);
        }
        fixture.run(&["add", "a", "d", "new", "z"]);
        fixture.run(&["rm", "-q", "gone"]);
        fixture.run(&["rm", "-q", "--cached", "kept"]);
        for path in ["a", "b", "kept", "locked/b", "m", "u"] {
            fixture.write(path, mine);
        }
        fixture
    }

    fn lock(fixture: &Fixture, mode: u32) {
        let folder = fixture.repo.join("locked");
        fs::set_permissions(folder, PermissionsExt::from_mode(mode)).unwrap();
    }

    /// The next gits run the `cases` of a shell first, each by the arguments.
    fn replace_git(fixture: &mut Fixture, cases: &str) {
        let git = fixture.program.clone();
        fixture.program = fixture.folder.join("git");
        let script = format!(
            "case \"$*\" in {cases} esac\nexec '{}' \"$@\"",
            git.display()
        );
        script::write(&fixture.program, &script);
    }

    #[derive(Clone, Copy, Debug, PartialEq)]
    enum Stop {
        Locked,
        LockedWithAutocrlf,
        /// Git dies in the middle of the reset, when one file is gone.
        Killed,
        /// Also with three files that are half there.
        KilledInAFile,
    }

    fn halfway(stop: Stop, operation: usize) -> (Fixture, Everything) {
        let mut fixture = change(stop == Stop::LockedWithAutocrlf);
        let before = fixture.everything();
        let git = fixture.program.clone();
        let torn = match stop {
            Stop::Locked | Stop::LockedWithAutocrlf => None,
            Stop::Killed => Some("echo 1 > kept"),
            Stop::KilledInAFile => Some(": > b; : > gone; : > kept"),
        };
        if let Some(torn) = torn {
            let case =
                format!("*--hard*) echo 1 > a; rm d m new; mkdir d; {torn}; kill -TERM $$;;");
            replace_git(&mut fixture, &case);
        } else {
            lock(&fixture, 0o555);
        }
        let result = run(&fixture, operation, &[]);
        lock(&fixture, 0o755);
        fixture.program = git;
        assert!(has_failed(&result), "{result:?}");
        let now = fixture.everything();
        assert_eq!(now.index, before.index);
        assert!(now.files["a"].1.starts_with(b"1"));
        assert!(!now.files.contains_key("new"));
        assert_eq!(fixture.kinds(), [Kind::Discard]);
        (fixture, before)
    }

    #[test]
    fn a_reset_that_stopped_is_undone() {
        for stop in [
            Stop::Locked,
            Stop::LockedWithAutocrlf,
            Stop::Killed,
            Stop::KilledInAFile,
        ] {
            for operation in [ALL, ALL_AND_UNTRACKED] {
                let (fixture, before) = halfway(stop, operation);
                let why = format!("{stop:?} {operation}");
                if stop == Stop::KilledInAFile {
                    // Nobody knows who wrote the files that are only half there. Another discard ends the first one.
                    let now = fixture.everything();
                    let changed = Err(UndoError::RepositoryChanged.into());
                    assert_eq!(go(&fixture, Direction::Undo), changed, "{why}");
                    assert_eq!(fixture.everything(), now, "{why}");
                    fixture.run(&["reset", "-q", "--hard"]);
                }
                assert_eq!(go(&fixture, Direction::Undo), Ok(()), "{why}");
                assert_eq!(fixture.everything(), before, "{why}");
                // Now all of it goes.
                assert_eq!(go(&fixture, Direction::Redo), Ok(()), "{why}");
                assert_eq!(fixture.run(&["status", "--porcelain", "-uno"]), "");
                assert_eq!(go(&fixture, Direction::Undo), Ok(()), "{why}");
                assert_eq!(fixture.everything(), before, "{why}");
            }
        }
    }

    #[test]
    fn what_came_after_a_reset_that_stopped_stays() {
        let changes: [Change; 5] = [
            &|f| f.write("a", "later\n"),
            &|f| f.write("locked/b", "later\n"),
            &|f| f.write("new", "later\n"),
            &|f| put(f, "new/later", "later\n"),
            &|f| f.write("gone", "later\n"),
        ];
        for (number, change) in changes.into_iter().enumerate() {
            let (fixture, _) = halfway(Stop::Locked, ALL);
            change(&fixture);
            let before = fixture.everything();
            let changed = Err(UndoError::RepositoryChanged.into());
            assert_eq!(go(&fixture, Direction::Undo), changed, "{number}");
            assert_eq!(fixture.everything(), before, "{number}");
        }
    }

    /// Then the one before it can still be redone.
    #[test]
    fn a_discard_that_changed_nothing_is_in_no_entry() {
        for operation in [UNSTAGED, ALL, ALL_AND_UNTRACKED] {
            let mut fixture = change(false);
            fixture.run(&["add", "u"]);
            assert_eq!(run(&fixture, PATHS, &["b"]), Ok(()));
            assert_eq!(go(&fixture, Direction::Undo), Ok(()));
            // Only the stash still has it.
            put_away(&fixture, "u");
            let (before, state) = (fixture.everything(), fixture.state());
            let git = fixture.program.clone();
            replace_git(&mut fixture, "*--hard*|*restore*) exit 1;;");
            let result = run(&fixture, operation, &[]);
            assert!(has_failed(&result), "{operation}: {result:?}");
            fixture.program = git;
            assert_eq!(fixture.everything(), before, "{operation}");
            assert_eq!(fixture.state(), state, "{operation}");
        }
    }
}

// MARK: - Cost

/// The user waits for each git. Without a journal, as in `ops.rs`.
#[test]
fn a_discard_starts_no_git_that_it_does_not_need() {
    let fixture = with_files("discard-gits");
    let network = network(&fixture);
    type Operation<'a> = &'a dyn Fn(&mut Repo) -> Done;
    // The top, the entries, the changes, what git is in the middle of, and the discard itself. Without an entry also the
    // top and the untracked files, for a `.git` among them.
    let rows: [(&str, [usize; 2], Operation); 7] = [
        ("paths", [5, 5], &|repo| {
            discard(repo, &network, &owned(&["f", "d"]))
        }),
        // No submodule is in the config, and none has moved.
        ("unstaged", [5, 5], &|repo| discard_all(repo, false, true)),
        ("all", [5, 5], &|repo| discard_all(repo, false, false)),
        ("all and untracked", [8, 8], &|repo| {
            discard_all(repo, true, false)
        }),
        ("untracked", [3, 3], &|repo| {
            remove_untracked(repo, &owned(&["u"]))
        }),
        // A folder can have become a link, so the top and the entries again.
        ("an untracked folder", [4, 6], &|repo| {
            remove_untracked(repo, &owned(&["w"]))
        }),
        ("a submodule that is gone", [2, 2], &|repo| {
            discard(repo, &network, &owned(&["sub"]))
        }),
    ];
    put_away(&fixture, "sub");
    for (name, expected, operation) in rows {
        for (links, expected) in [Links::Inside, Links::Refuse].into_iter().zip(expected) {
            for path in ["f", "g", "u", "w/u"] {
                put(&fixture, path, "mine\n");
            }
            let gits = Cell::new(0);
            let result = fixture.with_prepared(&mut |_| gits.set(gits.get() + 1), |repo| {
                repo.journal = None;
                repo.rules.links = links;
                operation(repo)
            });
            assert_eq!(result, Ok(()), "{name}");
            assert_eq!(gits.get(), expected, "{name} {links:?}");
        }
    }
    assert_eq!(fixture.late_gits.get(), 0);

    // With a journal, because only the recording looks for what is in the way of a reset. `u` is untracked here.
    fixture.commit("u", "1\n", "More");
    fixture.run(&["reset", "-q", "--hard", "HEAD~1"]);
    let verbs = || {
        let verbs = Arc::new(Mutex::new(Vec::new()));
        let mut prepare = |git: &mut GitCommand| {
            let verbs = Arc::clone(&verbs);
            git.on_finished = Some(Box::new(move |git| verbs.lock().unwrap().push(git.verb)));
        };
        let result = fixture.with_prepared(&mut prepare, |repo| {
            reset(repo, "ORIG_HEAD", ResetMode::Hard, None)
        });
        assert_eq!(result, Ok(()));
        verbs.lock().unwrap().clone()
    };
    let recording = [
        "rev-parse",
        "rev-parse",
        "for-each-ref",
        "write-tree",
        "rev-parse",
        "stash",
        "diff-index",
    ];
    assert_eq!(verbs(), [&recording[..], &["reset"]].concat());
    fixture.run(&["reset", "-q", "--hard", "HEAD~1"]);
    fixture.write("u", "mine\n");
    let more = ["ls-files", "hash-object", "reset"];
    assert_eq!(verbs(), [&recording[..], &more].concat());
    assert_eq!(fixture.last().content.unwrap().untracked.len(), 1);
}
