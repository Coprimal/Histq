//! Reads real and scripted logs through `LogStore`. On Windows only the reloads run: the scripts are for a shell.
#![cfg_attr(windows, allow(dead_code, unused_imports))]

use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::{Duration, Instant};
use std::{env, fs, panic, process, thread};

use histq_core::TextRules;
use histq_core::base::ids::Oid;
use histq_core::commit_search::CommitSearch;
use histq_core::graph::reach::History;
use histq_core::graph::{
    GraphSegment, LaneColoring, LayoutError, SegmentShape, SyntheticKind, SyntheticRow,
};
use histq_core::log_store::{
    FIRST_PAGE, LayoutInput, LogError, LogRow, LogStore, PlacedRow, SyntheticList,
};
use histq_core::process::{CancelToken, GitCommand, GitError, StopMode};
use histq_core::read::log::{CHUNK_ROWS, LogOrder, LogQuery, read_commits};

/// A folder of this test, removed at its end.
struct TempFolder(PathBuf);

impl TempFolder {
    fn new(name: &str) -> Self {
        let path = env::temp_dir().join(format!("histq-{name}-{}", process::id()));
        let _ = fs::remove_dir_all(&path);
        fs::create_dir_all(&path).unwrap();
        Self(path)
    }
}

impl Drop for TempFolder {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

/// The environment of `Support/Fixtures.swift`: no user or system config, no prompts, no signing.
fn hermetic_environment(home: &Path) -> Vec<(OsString, OsString)> {
    let mut env: Vec<(OsString, OsString)> = [
        ("GIT_CONFIG_GLOBAL", "/dev/null"),
        ("GIT_CONFIG_NOSYSTEM", "1"),
        ("GIT_TERMINAL_PROMPT", "0"),
        ("LC_ALL", "C"),
        ("GIT_CONFIG_COUNT", "2"),
        ("GIT_CONFIG_KEY_0", "commit.gpgSign"),
        ("GIT_CONFIG_VALUE_0", "false"),
        ("GIT_CONFIG_KEY_1", "tag.gpgSign"),
        ("GIT_CONFIG_VALUE_1", "false"),
    ]
    .map(|(name, value)| (name.into(), value.into()))
    .into();
    env.push(("HOME".into(), home.into()));
    if cfg!(windows) {
        env.extend(["PATH", "SystemRoot"].map(|name| (name.into(), env::var_os(name).unwrap())));
    } else {
        env.push(("PATH".into(), "/usr/bin:/bin:/usr/sbin:/sbin".into()));
    }
    env
}

/// The git on the PATH on Windows.
fn git_program() -> PathBuf {
    if cfg!(unix) {
        return "/usr/bin/git".into();
    }
    let path = env::var_os("PATH").unwrap();
    let mut gits = env::split_paths(&path).map(|folder| folder.join("git.exe"));
    gits.find(|git| git.is_file()).expect("git on the PATH")
}

fn git(repo: &Path, home: &Path) -> GitCommand {
    let mut git = GitCommand::new(git_program(), repo, StopMode::KillTree);
    git.env = hermetic_environment(home);
    git
}

fn query(order: LogOrder) -> LogQuery {
    LogQuery {
        hidden: Vec::new(),
        solo: Vec::new(),
        also_from: Vec::new(),
        order,
    }
}

fn input(coloring: LaneColoring) -> LayoutInput {
    LayoutInput {
        coloring,
        pinned: Vec::new(),
        max_lanes: None,
        top: Vec::new(),
        hung: Vec::new(),
    }
}

/// Every version, the complete one last.
fn read(git: GitCommand, query: &LogQuery, input: &LayoutInput) -> Vec<LogStore> {
    let mut versions = Vec::new();
    let layout = || Ok::<_, ()>(input.clone());
    LogStore::read(git, query, layout, &CancelToken::new(), |version| {
        versions.push(version);
    })
    .unwrap();
    versions
}

fn segments_json(segments: &[GraphSegment]) -> String {
    let segments = segments.iter().map(|segment| {
        let shape = match segment.shape {
            SegmentShape::Straight => "straight",
            SegmentShape::BendIn => "bendIn",
            SegmentShape::BendOut => "bendOut",
        };
        format!(
            r#"{{"shape":"{shape}","from":{},"to":{},"color":{},"dashed":{},"owner":{}}}"#,
            segment.from, segment.to, segment.color, segment.dashed, segment.owner
        )
    });
    segments.collect::<Vec<_>>().join(",")
}

/// One line of `graph-rows.json`.
fn row_json(row: LogRow<'_>) -> String {
    let parents = row.parents().map(|parent| format!("\"{parent}\""));
    format!(
        r#"{{"hash":"{}","parents":[{}],"lane":{},"width":{},"color":{},"top":[{}],"bottom":[{}]}}"#,
        row.hash(),
        parents.collect::<Vec<_>>().join(","),
        row.lane(),
        row.width(),
        row.color(),
        segments_json(row.top()),
        segments_json(row.bottom())
    )
}

fn rows_json(store: &LogStore, count: usize) -> Vec<String> {
    (0..count)
        .map(|row| row_json(store.row(row).unwrap()))
        .collect()
}

/// `graph-rows.json` was written by a throwaway Swift program: `LogReader.pages` and `GraphLayout` of `HistqCore`, over
/// the `graph` repo of `scripts/make-fixtures.sh` in this environment, one row per line.
#[test]
#[cfg(unix)]
fn rows_equal_the_swift_rows_of_the_graph_fixture() {
    let folder = TempFolder::new("graph-rows");
    let crate_root = Path::new(env!("CARGO_MANIFEST_DIR"));
    let output = process::Command::new("/bin/bash")
        .arg(crate_root.join("../../scripts/make-fixtures.sh"))
        .arg(folder.0.join("fx"))
        .env_clear()
        .envs(hermetic_environment(&folder.0))
        .output()
        .unwrap();
    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );

    let mut lines = vec!["{".to_owned()];
    for (name, order, coloring, end) in [
        ("branch", LogOrder::Branch, LaneColoring::Branch, "],"),
        ("date", LogOrder::Date, LaneColoring::Column, "]"),
    ] {
        let command = git(&folder.0.join("fx/graph"), &folder.0);
        let stores = read(command, &query(order), &input(coloring));
        assert_eq!(stores.len(), 1, "a log shorter than a page has one version");
        let store = &stores[0];
        assert!(store.is_complete());
        lines.push(format!("\"{name}\":["));
        let mut rows = rows_json(store, store.len());
        let last = rows.pop().unwrap();
        lines.extend(rows.into_iter().map(|row| row + ","));
        lines.extend([last, end.to_owned()]);
        for row in 0..store.len() {
            assert_eq!(store.find(&store.row(row).unwrap().hash()), Some(row));
        }
    }
    lines.push("}".to_owned());

    let expected = fs::read_to_string(crate_root.join("tests/fixtures/graph-rows.json")).unwrap();
    for (row, (actual, expected)) in lines.iter().zip(expected.lines()).enumerate() {
        assert_eq!(actual, expected, "line {}", row + 1);
    }
    assert_eq!(lines.len(), expected.lines().count());
}

/// A git that lists commits `1..=count`, their times falling from `count` to 1, and runs `code` after each `$i`.
fn scripted(folder: &TempFolder, count: usize, code: &str) -> GitCommand {
    let script = format!(
        r#"$| = 1;
        # Reversed: the first bytes place a hash in the index, so they must differ.
        sub hash {{ scalar reverse sprintf "%040x", @_ }}
        for my $i (1..{count}) {{
            my @parents = $i == {count} ? () : $i % 7 ? ($i + 1) : ($i + 1, $i + 5);
            printf "%s\x1f%s\x1f%d\x1f%d\x1fAda %d\x1fa\@b\x1fAda\x1fa\@b\x1fCommit %d\x1fbody\n\0",
                hash($i), join(" ", map {{ hash($_) }} @parents), $i, {count} + 1 - $i, $i % 50, $i;
            {code}
        }}"#
    );
    let mut command = GitCommand::new("/usr/bin/perl", &folder.0, StopMode::KillTree);
    command.args = vec!["-e".into(), script.into(), "--".into()];
    command
}

/// The hash `scripted` gives a commit.
fn scripted_hash(commit: usize) -> String {
    format!("{commit:040x}").chars().rev().collect()
}

/// Code for `scripted`: git waits after the first page until there is such a file, or fails after 30 s.
fn wait_for(file: &Path) -> String {
    format!(
        r#"if ($i == {FIRST_PAGE}) {{ my $end = time + 30; until (-e "{}") {{ exit 1 if time > $end; select undef, undef, undef, 0.01 }} }}"#,
        file.display()
    )
}

/// The scripted git waits until the test has seen the first page, so the first version is published while git still
/// runs, and is read during the whole rest of the log.
#[test]
#[cfg(unix)]
fn a_version_does_not_change_while_a_later_one_is_built() {
    const COMMITS: usize = 30_000;
    let folder = TempFolder::new("versions");
    let seen = folder.0.join("seen");
    let command = scripted(&folder, COMMITS, &wait_for(&seen));

    let mut readers = Vec::new();
    let mut complete = None;
    let result = LogStore::read(
        command,
        &query(LogOrder::Date),
        || Ok::<_, ()>(input(LaneColoring::Branch)),
        &CancelToken::new(),
        |store| {
            if store.is_complete() {
                complete = Some(store);
                return;
            }
            let before = rows_json(&store, store.len());
            readers.push(thread::spawn(move || {
                for _ in 0..50 {
                    assert_eq!(store.len(), FIRST_PAGE);
                    assert_eq!(rows_json(&store, store.len()), before);
                    let next = store.row(FIRST_PAGE - 1).unwrap().parents().next();
                    assert_eq!(store.find(&next.unwrap()), None);
                }
                before
            }));
            fs::write(&seen, "").unwrap();
        },
    );
    result.unwrap();
    assert_eq!(readers.len(), 1);
    let first_page = readers.remove(0).join().unwrap();
    let complete = complete.unwrap();
    assert_eq!(complete.len(), COMMITS);
    assert_eq!(rows_json(&complete, FIRST_PAGE), first_page);
}

/// Runs git in `repo` and gives its output without the final newline.
fn run_git(repo: &Path, home: &Path, args: &[&str], stdin: &str) -> String {
    let mut command = git(repo, home);
    command.args = args.iter().map(Into::into).collect();
    command.stdin = Some(stdin.into());
    let output = command.run(&CancelToken::new()).unwrap();
    String::from_utf8(output.stdout).unwrap().trim_end().into()
}

/// A repo whose only commit has a `gpgsig` header, and the commit's hash.
fn signed_repo(folder: &TempFolder) -> (PathBuf, String) {
    let (repo, home) = (folder.0.join("repo"), &folder.0);
    fs::create_dir(&repo).unwrap();
    run_git(&repo, home, &["init", "-q", "-b", "main"], "");
    let tree = run_git(&repo, home, &["mktree"], "");
    let commit = format!(
        "tree {tree}\n\
         author Repo Local <local@histq.invalid> 1700000000 +0000\n\
         committer Repo Local <local@histq.invalid> 1700000000 +0000\n\
         gpgsig -----BEGIN PGP SIGNATURE-----\n \n \
         iQEzBAABCAAdFiEEZmFrZWZha2VmYWtlZmFrZWZha2U=\n =fake\n \
         -----END PGP SIGNATURE-----\n\ninitial\n"
    );
    let hash_object = ["hash-object", "-t", "commit", "-w", "--stdin"];
    let hash = run_git(&repo, home, &hash_object, &commit);
    run_git(&repo, home, &["update-ref", "refs/heads/main", &hash], "");
    (repo, hash)
}

/// The hash and subject of every commit of the log.
fn read_subjects(repo: &Path, home: &Path) -> Vec<(String, String)> {
    let query = query(LogOrder::Date);
    let versions = read(git(repo, home), &query, &input(LaneColoring::Branch));
    let store = versions.last().unwrap();
    (0..store.len())
        .map(|row| store.row(row).unwrap())
        .map(|row| (row.hash().to_string(), row.subject().to_owned()))
        .collect()
}

/// The environment here sets no `i18n.logOutputEncoding`, so only the log's own arguments can keep the repo's out.
#[test]
#[cfg(unix)]
fn a_repos_output_encoding_puts_no_nul_into_the_records() {
    let folder = TempFolder::new("encoding");
    let (repo, hash) = signed_repo(&folder);
    let config = ["config", "i18n.logOutputEncoding", "UTF-16LE"];
    run_git(&repo, &folder.0, &config, "");
    assert_eq!(
        read_subjects(&repo, &folder.0),
        [(hash, "initial".to_owned())]
    );
}

/// As above, for `log.showSignature`: git would run the repo's own `gpg.program`.
#[test]
#[cfg(unix)]
fn a_repos_signature_program_does_not_run() {
    use std::os::unix::fs::PermissionsExt;
    let folder = TempFolder::new("signature");
    let (repo, hash) = signed_repo(&folder);
    let (program, marker) = (folder.0.join("evil"), folder.0.join("marker"));
    let script = format!("#!/bin/sh\ntouch '{}'\n", marker.display());
    fs::write(&program, script).unwrap();
    fs::set_permissions(&program, fs::Permissions::from_mode(0o755)).unwrap();
    for (name, value) in [
        ("log.showSignature", "true"),
        ("gpg.program", program.to_str().unwrap()),
    ] {
        run_git(&repo, &folder.0, &["config", name, value], "");
    }
    run_git(&repo, &folder.0, &["log"], "");
    assert!(marker.exists(), "a plain log runs the program");
    fs::remove_file(&marker).unwrap();
    assert_eq!(
        read_subjects(&repo, &folder.0),
        [(hash, "initial".to_owned())]
    );
    assert!(!marker.exists());

    // The same for a signed commit that a reload finds.
    let (query, layout) = (query(LogOrder::Date), input(LaneColoring::Branch));
    let old = read(git(&repo, &folder.0), &query, &layout).pop().unwrap();
    let first = run_git(&repo, &folder.0, &["cat-file", "commit", "HEAD"], "");
    let second = first.replacen(
        "\nauthor",
        &format!("\nparent {}\nauthor", old.tips()[0]),
        1,
    );
    let hash_object = ["hash-object", "-t", "commit", "-w", "--stdin"];
    let second = run_git(&repo, &folder.0, &hash_object, &second);
    run_git(&repo, &folder.0, &["update-ref", "HEAD", &second], "");
    let git = || git(&repo, &folder.0);
    let layout = || Ok::<_, ()>(layout.clone());
    let new = old.reload(git, &query, layout, &CancelToken::new());
    assert_eq!(new.unwrap().unwrap().len(), 2);
    assert!(!marker.exists());
}

#[test]
#[cfg(unix)]
fn a_hosts_first_page_can_have_any_size() {
    let folder = TempFolder::new("read-commits");
    for (first_rows, expected) in [
        (0, vec![1, CHUNK_ROWS, 807]),
        (900, vec![900, 8100]),
        (usize::MAX, vec![CHUNK_ROWS, 808]),
    ] {
        let mut lengths = Vec::new();
        read_commits(
            scripted(&folder, 9000, ""),
            &query(LogOrder::Date),
            first_rows,
            &CancelToken::new(),
            |chunk| lengths.push(chunk.len()),
        )
        .unwrap();
        assert_eq!(lengths, expected);
    }
}

// MARK: - The rows that are no commits

/// `<list><number>^<above>: <lane>/<width> <color> <top>|<bottom>`
fn placed(row: PlacedRow<'_>) -> String {
    let half = |half| segments_json(row.chunk.half(half));
    let (list, graph) = (row.list, row.row);
    format!(
        "{list:?}{}^{}: {}/{} {} {}|{}",
        row.number,
        row.above,
        graph.lane,
        graph.width,
        graph.color,
        half(graph.top),
        half(graph.bottom)
    )
}

/// Everything a version shows, but its tips.
fn dump(store: &LogStore) -> Vec<String> {
    let mut lines = vec![format!("{} {}", store.lanes(), store.is_complete())];
    lines.extend(store.top_rows().map(placed));
    lines.extend(store.hung_rows().map(placed));
    lines.extend((0..store.len()).map(|at| {
        let row = store.row(at).unwrap();
        assert_eq!(store.find(&row.hash()), Some(at));
        format!(
            "{} {:?}",
            row_json(row),
            (
                [row.author_name(), row.author_email()],
                [row.committer_name(), row.committer_email()],
                [row.author_time(), row.committer_time()],
                [row.subject(), row.body()],
            )
        )
    }));
    lines
}

fn synthetic(kind: SyntheticKind, base: &str) -> SyntheticRow {
    SyntheticRow {
        kind,
        base: Oid::from_hex(base.as_bytes()),
    }
}

/// Rows on commits of `scripted`: two of them on one that is not in the log.
fn full_input() -> LayoutInput {
    let missing = "f".repeat(40);
    let pinned = [3, 40].map(|commit| Oid::from_hex(scripted_hash(commit).as_bytes()).unwrap());
    LayoutInput {
        coloring: LaneColoring::Column,
        pinned: pinned.into(),
        max_lanes: None,
        top: vec![synthetic(SyntheticKind::Wip, &scripted_hash(2))],
        hung: vec![
            synthetic(SyntheticKind::Stash, &missing),
            synthetic(SyntheticKind::WorktreeWip, &scripted_hash(9)),
            synthetic(SyntheticKind::Stash, &scripted_hash(600)),
            synthetic(SyntheticKind::Stash, &missing),
        ],
    }
}

#[test]
#[cfg(unix)]
fn a_layout_of_old_commits_equals_a_read_with_the_same_input() {
    let folder = TempFolder::new("lay-out");
    let query = query(LogOrder::Date);
    let command = || scripted(&folder, 1000, "");
    let read_plain = read(command(), &query, &input(LaneColoring::Branch));
    let plain = read_plain.last().unwrap();
    let before = dump(plain);
    let read_full = read(command(), &query, &full_input());
    let full = read_full.last().unwrap();

    let never = CancelToken::new();
    let laid_out = plain.lay_out(full_input(), &never).unwrap();
    assert_eq!(dump(&laid_out), dump(full));
    assert_eq!(laid_out.tips(), full.tips());
    assert_eq!(dump(plain), before);
    assert_ne!(before, dump(full));
    let mut shared = plain.chunks().iter().zip(laid_out.chunks());
    assert!(shared.all(|(old, new)| Arc::ptr_eq(old, new)));

    let place = |row: PlacedRow<'_>| (row.list, row.number, row.above);
    let top: Vec<_> = full.top_rows().map(place).collect();
    let (is_top, is_hung) = (SyntheticList::Top, SyntheticList::Hung);
    assert_eq!(top, [(is_top, 0, 0), (is_hung, 0, 0), (is_hung, 3, 0)]);
    let hung: Vec<_> = full.hung_rows().map(place).collect();
    assert_eq!(hung, [(is_hung, 1, 8), (is_hung, 2, 599)]);

    // Of one line of commits, only the row that is left needs a second lane.
    let line = read(scripted(&folder, 5, ""), &query, &full_input());
    let mut unpinned = full_input();
    unpinned.pinned = Vec::new();
    unpinned.top = vec![synthetic(SyntheticKind::Wip, &scripted_hash(1))];
    unpinned.hung.truncate(1);
    let line = line[0].lay_out(unpinned, &never).unwrap();
    assert_eq!(line.lanes(), 2);
}

/// A line to a base that never comes would run through the whole graph.
#[test]
#[cfg(unix)]
fn a_top_row_loses_a_base_that_a_complete_log_does_not_have() {
    let folder = TempFolder::new("missing-base");
    let mut wip = input(LaneColoring::Branch);
    wip.top = vec![synthetic(SyntheticKind::Wip, &"f".repeat(40))];
    let query = query(LogOrder::Date);
    let versions = read(scripted(&folder, 20, ""), &query, &wip);
    let read = versions.last().unwrap();
    // A read lays it out before it knows.
    assert_eq!(read.row(19).unwrap().bottom().len(), 1);

    let never = CancelToken::new();
    let laid_out = read.lay_out(wip.clone(), &never).unwrap();
    assert!(laid_out.row(19).unwrap().bottom().is_empty());
    let mut without_base = wip.clone();
    without_base.top[0].base = None;
    let expected = read.lay_out(without_base, &never).unwrap();
    assert_eq!(dump(&laid_out), dump(&expected));
}

/// The base may still come, so nothing is known to be missing.
#[test]
#[cfg(unix)]
fn a_first_page_keeps_the_rows_whose_base_may_come() {
    let folder = TempFolder::new("first-page");
    let seen = folder.0.join("seen");
    let mut input = full_input();
    input.top = vec![synthetic(SyntheticKind::Wip, &scripted_hash(900))];
    let mut first = Vec::new();
    LogStore::read(
        scripted(&folder, 1000, &wait_for(&seen)),
        &query(LogOrder::Date),
        || Ok::<_, ()>(input.clone()),
        &CancelToken::new(),
        |version| {
            if !version.is_complete() {
                let laid_out = version.lay_out(input.clone(), &CancelToken::new());
                let laid_out = laid_out.unwrap();
                assert_eq!(dump(&laid_out), dump(&version));
                first.push((version.top_rows().count(), version.hung_rows().count()));
                assert!(version.tips().is_empty());
                fs::write(&seen, "").unwrap();
            }
        },
    )
    .unwrap();
    assert_eq!(first, [(1, 1)]);
}

#[test]
#[cfg(unix)]
fn a_graph_that_is_too_wide_is_an_error() {
    let folder = TempFolder::new("too-wide");
    let query = query(LogOrder::Date);
    let versions = read(
        scripted(&folder, 100, ""),
        &query,
        &input(LaneColoring::Branch),
    );
    let mut narrow = full_input();
    narrow.max_lanes = Some(2);
    let never = CancelToken::new();
    let laid_out = versions[0].lay_out(narrow.clone(), &never).err();
    assert_eq!(laid_out, Some(LayoutError::TooWide { lanes: 3 }));
    // Its git would run on for a minute.
    let command = scripted(&folder, 1000, "sleep 60 if $i == 600;");
    let start = Instant::now();
    let read = read_error(command, move || Ok(narrow), &never);
    assert_eq!(read, LogError::TooWide { lanes: 3 });
    assert!(start.elapsed() < Duration::from_secs(30));
}

// MARK: - The input of a read

fn read_result(
    git: GitCommand,
    layout: impl FnOnce() -> Result<LayoutInput, &'static str> + Send,
    cancel: &CancelToken,
) -> Result<Vec<LogStore>, LogError<&'static str>> {
    let mut versions = Vec::new();
    let publish = |version| versions.push(version);
    LogStore::read(git, &query(LogOrder::Date), layout, cancel, publish)?;
    Ok(versions)
}

fn read_error(
    git: GitCommand,
    layout: impl FnOnce() -> Result<LayoutInput, &'static str> + Send,
    cancel: &CancelToken,
) -> LogError<&'static str> {
    read_result(git, layout, cancel).err().unwrap()
}

/// Git writes far more than a pipe holds before the input comes: it must not wait for it.
#[test]
#[cfg(unix)]
fn git_is_read_on_until_the_input_comes() {
    let folder = TempFolder::new("late-input");
    let ended = folder.0.join("ended");
    let end = format!(
        r#"if ($i == 20_000) {{ open my $file, ">", "{}" }}"#,
        ended.display()
    );
    let layout = || {
        let start = Instant::now();
        while !ended.exists() {
            if start.elapsed() > Duration::from_secs(60) {
                return Err("git did not end");
            }
            thread::sleep(Duration::from_millis(5));
        }
        Ok(full_input())
    };
    let command = scripted(&folder, 20_000, &end);
    let late = read_result(command, layout, &CancelToken::new()).unwrap();
    let query = query(LogOrder::Date);
    let expected = read(scripted(&folder, 20_000, ""), &query, &full_input());
    assert_eq!(dump(late.last().unwrap()), dump(expected.last().unwrap()));
}

#[test]
#[cfg(unix)]
fn an_error_or_a_cancel_ends_a_read_and_its_git() {
    let folder = TempFolder::new("ended-read");
    let waiting = || scripted(&folder, 1000, "sleep 60 if $i == 600;");
    let start = Instant::now();

    let cancel = CancelToken::new();
    let error = read_error(waiting(), || Err("no status"), &cancel);
    assert_eq!(error, LogError::Input("no status"));
    // It was no cancel of the caller's: the token still works.
    assert!(!cancel.is_cancelled());

    let failing = GitCommand::new("/usr/bin/false", &folder.0, StopMode::KillTree);
    let error = read_error(failing, || Ok(full_input()), &cancel);
    assert!(matches!(error, LogError::Git(GitError::Failed { .. })));

    // With the input there, and with the caller's own read ended by the same cancel.
    for is_there in [true, false] {
        let cancel = CancelToken::new();
        let layout = || {
            if is_there {
                return Ok(full_input());
            }
            while !cancel.is_cancelled() {
                thread::sleep(Duration::from_millis(5));
            }
            Err("cancelled too")
        };
        let error = thread::scope(|scope| {
            scope.spawn(|| {
                thread::sleep(Duration::from_millis(200));
                cancel.cancel();
            });
            read_error(waiting(), layout, &cancel)
        });
        assert_eq!(error, LogError::Git(GitError::Cancelled));
    }
    assert!(start.elapsed() < Duration::from_secs(30));
}

/// The read waits for git's thread, and that git waits for something only the caller does.
#[test]
#[cfg(unix)]
fn a_panic_of_the_caller_ends_a_read_and_its_git() {
    let folder = TempFolder::new("panic");
    let start = Instant::now();
    let result = panic::catch_unwind(|| {
        LogStore::read(
            scripted(&folder, 1000, "sleep 60 if $i == 600;"),
            &query(LogOrder::Date),
            || Ok::<_, ()>(full_input()),
            &CancelToken::new(),
            |_| panic!("on purpose"),
        )
    });
    assert!(result.is_err());
    assert!(start.elapsed() < Duration::from_secs(30));
}

// MARK: - Reloads

/// A repository whose commits have the times the test gives.
struct Repo {
    folder: TempFolder,
    path: PathBuf,
    tree: String,
}

impl Repo {
    fn new(name: &str) -> Self {
        let folder = TempFolder::new(name);
        let path = folder.0.join("repo");
        fs::create_dir(&path).unwrap();
        run_git(&path, &folder.0, &["init", "-q", "-b", "main"], "");
        let tree = run_git(&path, &folder.0, &["mktree"], "");
        Self { folder, path, tree }
    }

    fn git(&self) -> GitCommand {
        git(&self.path, &self.folder.0)
    }

    fn run(&self, args: &[&str]) {
        run_git(&self.path, &self.folder.0, args, "");
    }

    /// A commit at `time`, which `reference` then names.
    fn commit(&self, reference: &str, time: i64, parents: &[&str]) -> String {
        let parents: String = parents
            .iter()
            .map(|parent| format!("parent {parent}\n"))
            .collect();
        let text = format!(
            "tree {}\n{parents}author Author {time} <a@histq.invalid> {time} +0000\n\
             committer Committer <c@histq.invalid> {time} +0000\n\nat {time}\n\nbody\n",
            self.tree
        );
        let hash_object = ["hash-object", "-t", "commit", "-w", "--stdin"];
        let hash = run_git(&self.path, &self.folder.0, &hash_object, &text);
        self.run(&["update-ref", reference, &hash]);
        hash
    }

    fn read(&self, query: &LogQuery, input: &LayoutInput) -> LogStore {
        read(self.git(), query, input).pop().unwrap()
    }

    fn reload(&self, old: &LogStore, query: &LogQuery, input: &LayoutInput) -> Option<LogStore> {
        let layout = || Ok::<_, ()>(input.clone());
        old.reload(|| self.git(), query, layout, &CancelToken::new())
            .unwrap()
    }
}

fn sorted_tips(store: &LogStore) -> Vec<String> {
    let mut tips: Vec<_> = store.tips().iter().map(Oid::to_string).collect();
    tips.sort();
    tips
}

const MAIN: &str = "refs/heads/main";
const SIDE: &str = "refs/heads/side";

/// Each step changes the repository, and the next one starts from the reloaded version.
#[test]
fn a_reload_equals_a_fresh_read() {
    let repo = Repo::new("reload");
    let root = repo.commit(MAIN, 100, &[]);
    let old_main = repo.commit(MAIN, 200, &[&root]);
    let old_side = repo.commit(SIDE, 300, &[&root]);
    let hidden = repo.commit("refs/heads/hidden", 350, &[&root]);
    let stash_base = repo.commit("refs/heads/gone", 360, &[&old_main]);
    let main = repo.commit(MAIN, 400, &[&old_main]);

    let mut query = query(LogOrder::Date);
    query.hidden = vec!["refs/heads/hidden".into()];
    query.also_from = vec![stash_base.clone()];
    let mut layout = input(LaneColoring::Branch);
    layout.hung = vec![synthetic(SyntheticKind::Stash, &stash_base)];
    layout.pinned = vec![Oid::from_hex(old_side.as_bytes()).unwrap()];
    layout.top = vec![synthetic(SyntheticKind::Wip, &main)];
    let mut store = repo.read(&query, &layout);
    assert_eq!(store.len(), 5);

    let check = |old: &LogStore, commits: usize, what: &str| {
        let before = dump(old);
        let new = repo.reload(old, &query, &layout).expect(what);
        let fresh = repo.read(&query, &layout);
        assert_eq!(new.len(), commits, "{what}");
        assert_eq!(dump(&new), dump(&fresh), "{what}");
        assert_eq!(sorted_tips(&new), sorted_tips(&fresh), "{what}");
        assert_eq!(dump(old), before, "{what}");
        new
    };
    let main = repo.commit(MAIN, 500, &[&main]);
    store = check(&store, 6, "a commit on the newest branch");
    let side = repo.commit(SIDE, 450, &[&old_side]);
    store = check(&store, 7, "one on another branch");
    let merge = repo.commit(MAIN, 600, &[&main, &side]);
    store = check(&store, 8, "a merge");
    let topic = repo.commit("refs/heads/topic", 150, &[&root]);
    let topic = repo.commit("refs/heads/topic", 700, &[&topic]);
    store = check(&store, 10, "a branch from the oldest commit");
    repo.run(&["update-ref", "refs/tags/v1", &old_main]);
    repo.commit("refs/heads/hidden", 800, &[&hidden]);
    repo.run(&["update-ref", "-d", "refs/heads/gone"]);
    let same = check(&store, 10, "nothing new");
    let mut shared = store.chunks().iter().zip(same.chunks());
    assert!(shared.all(|(old, new)| Arc::ptr_eq(old, new)));

    // By branch the new commits come on top.
    query.order = LogOrder::Branch;
    let old = repo.read(&query, &layout);
    let new = [
        repo.commit(SIDE, 900, &[&side]),
        repo.commit("refs/heads/topic", 1000, &[&topic, &merge]),
    ];
    let store = repo.reload(&old, &query, &layout).unwrap();
    let hashes = |store: &LogStore| -> Vec<_> {
        (0..store.len())
            .map(|row| store.row(row).unwrap().hash().to_string())
            .collect()
    };
    let mut on_top = hashes(&store)[..2].to_vec();
    on_top.sort();
    let mut expected = new.to_vec();
    expected.sort();
    assert_eq!(on_top, expected);
    assert_eq!(hashes(&store)[2..], hashes(&old));
    let fresh = repo.read(&query, &layout);
    assert_eq!(sorted_tips(&store), sorted_tips(&fresh));
}

/// Then only a whole read is right.
#[test]
fn a_reload_that_proves_nothing_gives_none() {
    let repo = Repo::new("no-reload");
    let root = repo.commit(MAIN, 100, &[]);
    let main = repo.commit(MAIN, 200, &[&root]);
    let side = repo.commit(SIDE, 300, &[&root]);
    let (query, layout) = (query(LogOrder::Date), input(LaneColoring::Branch));
    let old = repo.read(&query, &layout);
    let reload = |query: &LogQuery| repo.reload(&old, query, &layout);
    assert!(reload(&query).is_some());

    repo.run(&["update-ref", "-d", SIDE]);
    assert!(reload(&query).is_none(), "a branch deleted");
    let mut with_side = query.clone();
    with_side.also_from = vec![side.clone()];
    assert!(reload(&with_side).is_some(), "a stash holds it");
    repo.run(&["update-ref", SIDE, &side]);

    repo.run(&["update-ref", MAIN, &root]);
    assert!(reload(&query).is_none(), "a reset");
    repo.run(&["update-ref", MAIN, &main]);

    repo.run(&["replace", &main, &side]);
    assert!(reload(&query).is_none(), "a replace ref");
    repo.run(&["replace", "-d", &main]);
    assert!(reload(&query).is_some());

    let mut other = query.clone();
    other.order = LogOrder::Branch;
    assert!(reload(&other).is_none(), "another order");
    let mut solo = query.clone();
    solo.solo = vec![MAIN.into()];
    assert!(reload(&solo).is_none(), "soloed");
    let mut hidden = query.clone();
    hidden.hidden = vec![SIDE.into()];
    assert!(reload(&hidden).is_none(), "hidden since");
}

#[test]
#[cfg(unix)]
fn a_reload_passes_on_what_stops_it() {
    let folder = TempFolder::new("stopped-reload");
    let (query, layout) = (query(LogOrder::Date), input(LaneColoring::Branch));
    let old = read(scripted(&folder, 10, ""), &query, &layout);
    let git = || scripted_delta(&folder, &record(11, 1, 11));
    let cancel = CancelToken::new();
    let result = old[0].reload(git, &query, || Err("no status"), &cancel);
    assert_eq!(result.err(), Some(LogError::Input("no status")));
    // The caller's own read ends with the same cancel, whatever it says then.
    let layout = || {
        cancel.cancel();
        Err("no status")
    };
    let result = old[0].reload(git, &query, layout, &cancel);
    assert_eq!(result.err(), Some(LogError::Git(GitError::Cancelled)));
}

/// A git whose log has these records, and which finds every old commit reachable.
fn scripted_delta(folder: &TempFolder, records: &str) -> GitCommand {
    let script = r#"records=$1; shift
    case "$*" in
        *for-each-ref*) ;;
        *rev-list*) echo 0 ;;
        *) printf %s "$records" | tr '|' '\000' ;;
    esac"#;
    let mut command = GitCommand::new("/bin/sh", &folder.0, StopMode::KillTree);
    command.args = vec!["-c".into(), script.into(), "--".into(), records.into()];
    command
}

fn record(commit: usize, parent: usize, time: usize) -> String {
    let (hash, parent) = (scripted_hash(commit), scripted_hash(parent));
    format!(
        "{hash}\x1f{parent}\x1f{time}\x1f{time}\x1fNew {commit}\x1fn@b\x1fAda\x1fa@b\x1fNew\x1fbody|"
    )
}

#[test]
#[cfg(unix)]
fn small_reloads_share_most_chunks_and_make_no_tiny_ones() {
    const COMMITS: usize = 20_000;
    let folder = TempFolder::new("small-reloads");
    let (query, layout) = (query(LogOrder::Date), input(LaneColoring::Branch));
    let old = read(scripted(&folder, COMMITS, ""), &query, &layout)
        .pop()
        .unwrap();
    let lengths =
        |store: &LogStore| -> Vec<_> { store.chunks().iter().map(|chunk| chunk.len()).collect() };
    let last = COMMITS - FIRST_PAGE - 2 * CHUNK_ROWS;
    assert_eq!(lengths(&old), [FIRST_PAGE, CHUNK_ROWS, CHUNK_ROWS, last]);
    let before = dump(&old);
    let reload = |store: &LogStore, records: &str| {
        let git = || scripted_delta(&folder, records);
        let layout = || Ok::<_, ()>(layout.clone());
        store
            .reload(git, &query, layout, &CancelToken::new())
            .unwrap()
    };

    let mut store = old.clone();
    for new in COMMITS + 1..=COMMITS + 100 {
        store = reload(&store, &record(new, 1, new)).unwrap();
        assert_eq!(store.row(0).unwrap().hash().to_string(), scripted_hash(new));
    }
    let grown = FIRST_PAGE + 100;
    assert_eq!(lengths(&store), [grown, CHUNK_ROWS, CHUNK_ROWS, last]);
    let mut shared = store.chunks()[1..].iter().zip(&old.chunks()[1..]);
    assert!(shared.all(|(new, old)| Arc::ptr_eq(new, old)));

    // Into the middle of a full chunk, above its parent; and below everything.
    let (middle, oldest) = (COMMITS + 101, COMMITS + 102);
    let records = record(middle, 9000, COMMITS + 1 - 8999) + &record(oldest, 0, 0);
    let split = reload(&store, &records).unwrap();
    let half = CHUNK_ROWS / 2;
    assert_eq!(
        lengths(&split),
        [grown, CHUNK_ROWS, half + 1, half, last + 1]
    );
    assert!(Arc::ptr_eq(&store.chunks()[1], &split.chunks()[1]));
    let row = split.find(&Oid::from_hex(scripted_hash(middle).as_bytes()).unwrap());
    let next = split.row(row.unwrap() + 1).unwrap().hash().to_string();
    assert_eq!(next, scripted_hash(8999));
    let bottom = split.row(split.len() - 1).unwrap();
    assert_eq!(bottom.author_name(), format!("New {oldest}"));

    // The copied commits are the same.
    let texts = |lines: &[String]| -> Vec<_> {
        let texts = lines.iter().filter_map(|line| {
            let (_, text) = line.split_once("([")?;
            (!text.starts_with("\"New")).then(|| text.to_owned())
        });
        texts.collect()
    };
    let copied = texts(&dump(&split));
    assert_eq!(copied.len(), COMMITS);
    assert_eq!(copied, texts(&before));
    assert_eq!(dump(&old), before);

    // A new commit that is an old one: something is wrong, so the whole log is read.
    assert!(reload(&store, &record(500, 501, 1)).is_none());
    let longer = record(COMMITS + 101, 1, 1).replacen('\u{1f}', &format!("{:024}\u{1f}", 0), 1);
    let parent = format!("{}\u{1f}", scripted_hash(1));
    let longer = longer.replacen(&parent, "\u{1f}", 1);
    assert!(reload(&store, &longer).is_none(), "a SHA-256 commit");
}

// MARK: - The index

/// The log of commits with these hashes, each the child of the next one, and how long its index took.
fn read_hashes(folder: &TempFolder, hashes: &[String]) -> (LogStore, Duration) {
    let records = hashes.iter().enumerate().map(|(row, hash)| {
        let parent = hashes.get(row + 1).map_or("", String::as_str);
        format!("{hash}\x1f{parent}\x1f1\x1f1\x1fAda\x1fa@b\x1fAda\x1fa@b\x1fCommit\x1f\0")
    });
    let file = folder.0.join("log");
    fs::write(&file, records.collect::<String>()).unwrap();
    let mut git = GitCommand::new("/bin/sh", &folder.0, StopMode::KillTree);
    git.args = vec!["-c".into(), "exec /bin/cat \"$0\"".into(), file.into()];
    let layout = || Ok::<_, ()>(input(LaneColoring::Branch));
    let mut store = None;
    let publish = |version| store = Some(version);
    let timings = LogStore::read(git, &query(LogOrder::Date), layout, &never(), publish).unwrap();
    (store.unwrap(), timings.index)
}

fn never() -> CancelToken {
    CancelToken::new()
}

fn check_rows(store: &LogStore, hashes: &[String]) {
    let find = |hash: &String| store.find(&Oid::from_hex(hash.as_bytes()).unwrap());
    let rows: Vec<_> = hashes.iter().map(find).collect();
    assert!(rows.into_iter().eq((0..hashes.len()).map(Some)));
}

/// A hostile repository can have such hashes made.
#[test]
#[cfg(unix)]
fn hashes_with_the_same_low_bits_are_indexed_as_fast_as_others() {
    let folder = TempFolder::new("low-bits");
    // The first four bytes are a little-endian number: its low half is the same in all of the first ones, and different
    // in the others.
    let alike = (0..1 << 16).map(|row| format!("abcd{row:04x}{row:032x}"));
    let others = (0..1 << 16).map(|row| format!("{row:04x}abcd{row:032x}"));
    let [alike, others] = [alike.collect(), others.collect()].map(|hashes: Vec<_>| {
        let times = [(); 3].map(|()| {
            let (store, index) = read_hashes(&folder, &hashes);
            let start = Instant::now();
            check_rows(&store, &hashes);
            index + start.elapsed()
        });
        times.into_iter().min().unwrap()
    });
    assert!(alike < others * 20, "{alike:?}, others {others:?}");
}

#[test]
#[cfg(unix)]
fn hashes_with_the_same_first_bytes_are_told_apart() {
    let folder = TempFolder::new("first-bytes");
    let hash = |row: usize| match row % 3 {
        0 => format!("{row:040x}").chars().rev().collect(),
        _ => format!("abcdef01{row:032x}"),
    };
    let hashes: Vec<String> = (1..=3000).map(hash).collect();
    let (store, _) = read_hashes(&folder, &hashes);
    check_rows(&store, &hashes);
    let missing = format!("abcdef01{:032x}", 3001);
    let missing = Oid::from_hex(missing.as_bytes()).unwrap();
    assert_eq!(store.find(&missing), None);
}

// MARK: - The parents as rows

/// Whether the version has them: then not even a cancelled call fails.
fn has_parent_rows(store: &LogStore) -> bool {
    let cancel = CancelToken::new();
    cancel.cancel();
    store.parent_rows(&cancel).is_ok()
}

/// The parents' rows are those that the hashes give, before they are made and after. Gives where they are in memory.
fn check_parent_rows(store: &LogStore) -> *const i32 {
    let expected: Vec<Vec<_>> = (0..store.len())
        .map(|row| {
            let parents = store.row(row).unwrap().parents();
            parents.map(|parent| store.find(&parent)).collect()
        })
        .collect();
    let of = |log: &dyn Fn(usize) -> Vec<Option<usize>>| -> Vec<_> {
        (0..store.len()).map(log).collect()
    };
    let has_none_over_the_end = || {
        let mut over = [store.len(), store.len() + 1, usize::MAX].into_iter();
        over.all(|row| History::parents(store, row).next().is_none())
    };
    assert_eq!(of(&|row| History::parents(store, row).collect()), expected);
    assert!(has_none_over_the_end());
    let parents = store.parent_rows(&CancelToken::new()).unwrap();
    assert_eq!(parents.count(), store.len());
    assert_eq!(of(&|row| parents.parents(row).collect()), expected);
    assert_eq!(of(&|row| History::parents(store, row).collect()), expected);
    assert!(has_none_over_the_end());
    assert!(has_parent_rows(store));
    parents.parents.as_ptr()
}

#[test]
#[cfg(unix)]
fn a_first_page_leaves_no_parent_rows_behind() {
    const COMMITS: usize = 10_000;
    let folder = TempFolder::new("parent-rows");
    let seen = folder.0.join("seen");
    let mut versions = Vec::new();
    LogStore::read(
        scripted(&folder, COMMITS, &wait_for(&seen)),
        &query(LogOrder::Date),
        || Ok::<_, ()>(input(LaneColoring::Branch)),
        &CancelToken::new(),
        |store| {
            if !store.is_complete() {
                assert!(!has_parent_rows(&store));
                check_parent_rows(&store);
                fs::write(&seen, "").unwrap();
            }
            versions.push(store);
        },
    )
    .unwrap();
    let [first, complete] = &versions[..] else {
        panic!("{} versions", versions.len());
    };
    let last = first.parent_rows(&CancelToken::new()).unwrap();
    let last: Vec<_> = last.parents(FIRST_PAGE - 1).collect();
    assert_eq!(last, [None]);
    // The search for the tips has made them.
    assert!(has_parent_rows(complete));
    check_parent_rows(complete);
    let last: Vec<_> = History::parents(complete, FIRST_PAGE - 1).collect();
    assert_eq!(last, [Some(FIRST_PAGE)]);
    check_parent_rows(first);

    let laid_out = complete.lay_out(full_input(), &CancelToken::new()).unwrap();
    assert_eq!(check_parent_rows(&laid_out), check_parent_rows(complete));
}

#[test]
fn a_reload_makes_its_own_parent_rows() {
    for order in [LogOrder::Date, LogOrder::Branch] {
        let repo = Repo::new(&format!("parent-rows-{order:?}"));
        let root = repo.commit(MAIN, 100, &[]);
        let main = repo.commit(MAIN, 300, &[&root]);
        let side = repo.commit(SIDE, 500, &[&root]);
        let (query, layout) = (query(order), input(LaneColoring::Branch));
        let old = repo.read(&query, &layout);
        assert!(has_parent_rows(&old));
        let of_old = check_parent_rows(&old);
        let same = repo.reload(&old, &query, &layout).unwrap();
        assert_eq!(check_parent_rows(&same), of_old);

        // By date the first one goes between the old ones.
        let next = repo.commit(MAIN, 400, &[&main]);
        repo.commit(MAIN, 600, &[&next, &side]);
        let new = repo.reload(&old, &query, &layout).unwrap();
        assert_eq!(new.len(), 5);
        // A reload does not wait for them. Its clones and other layouts get them, too.
        assert!(!has_parent_rows(&new));
        let laid_out = new.lay_out(layout.clone(), &CancelToken::new()).unwrap();
        let of_new = check_parent_rows(&new);
        assert_ne!(of_new, of_old);
        assert_eq!(check_parent_rows(&laid_out), of_new);
        assert_eq!(check_parent_rows(&old), of_old);
    }
}

/// `HISTQ_BIG_FIXTURE=<repo> cargo test --release -p histq-core --test log_store -- --ignored --nocapture`, with
/// `HISTQ_BIG_RELOAD=<a copy of it with new commits>` for a reload that finds some.
#[test]
#[cfg(unix)]
#[ignore = "a benchmark: needs HISTQ_BIG_FIXTURE and a release build"]
fn big_fixture_benchmark() {
    let repo = env::var_os("HISTQ_BIG_FIXTURE").expect("HISTQ_BIG_FIXTURE names a repository");
    let folder = TempFolder::new("benchmark");
    let query = query(LogOrder::Date);
    let layout = || Ok::<_, ()>(input(LaneColoring::Branch));
    let never = CancelToken::new();
    let mut store = None;
    let timings = LogStore::read(
        git(Path::new(&repo), &folder.0),
        &query,
        layout,
        &never,
        |version| store = Some(version),
    )
    .unwrap();
    // SAFETY: an all-zero rusage is valid, and it is valid for the call.
    let usage = unsafe {
        let mut usage: libc::rusage = std::mem::zeroed();
        libc::getrusage(libc::RUSAGE_SELF, &raw mut usage);
        usage
    };
    // Bytes on macOS, kilobytes elsewhere.
    let unit = if cfg!(target_os = "macos") { 1 } else { 1024 };
    let store = store.unwrap();
    println!(
        "commits={} total={}ms first_page={:.0?} index={:.1?} layout={:.1?} peak_memory={}MB",
        store.len(),
        timings.total.as_millis(),
        timings.first_page.unwrap_or_default(),
        timings.index,
        timings.layout,
        (usage.ru_maxrss * unit) >> 20
    );

    let start = Instant::now();
    store.lay_out(layout().unwrap(), &never).unwrap();
    println!("lay_out={:.1?}", start.elapsed());

    let changed = env::var_os("HISTQ_BIG_RELOAD").unwrap_or(repo);
    let start = Instant::now();
    let mut git_time = Duration::ZERO;
    let layout = || {
        git_time = start.elapsed();
        layout()
    };
    let git = || git(Path::new(&changed), &folder.0);
    let new = store.reload(git, &query, layout, &never).unwrap().unwrap();
    println!(
        "reload: new={} git={:.0?} the rest={:.1?}",
        new.len() - store.len(),
        git_time,
        start.elapsed() - git_time
    );
    // They are there already when nothing is new.
    let start = Instant::now();
    new.parent_rows(&never).unwrap();
    println!("the parents' rows={:.1?}", start.elapsed());
}

// MARK: - The commit search

#[test]
#[cfg(unix)]
fn a_search_of_a_log_equals_one_of_its_commits() {
    const COUNT: usize = CHUNK_ROWS + 1000;
    let folder = TempFolder::new("search");
    let git = scripted(&folder, COUNT, "");
    let versions = read(git, &query(LogOrder::Date), &input(LaneColoring::Branch));
    let log = versions.last().unwrap();
    // The second one ends in the middle of the log.
    for limit in [None, Some(100_000)] {
        let mut by_log = CommitSearch::new(TextRules::Canonical, limit);
        let mut by_commit = CommitSearch::new(TextRules::Canonical, limit);
        assert_eq!(by_log.add_log(log), limit.is_none());
        for commit in log.chunks().iter().flat_map(|chunk| chunk.commits()) {
            by_commit.add(&commit.hash().to_string(), commit.subject(), commit.body());
        }
        assert_eq!(by_log.len(), by_commit.len());
        assert_eq!(by_log.is_truncated(), by_commit.is_truncated());
        assert_eq!(by_log.len() == COUNT, limit.is_none());
        let last = by_log.len();
        let hashes = [1, 0xABCD % COUNT, last, last + 1].map(scripted_hash);
        let words = ["commit 77", "body", "77 body commit", "321c", "nothing"];
        for query in words.into_iter().chain(hashes.iter().map(String::as_str)) {
            assert_eq!(by_log.find(query), by_commit.find(query), "{query}");
        }
        assert_eq!(by_log.find("body").len(), last);
        assert_eq!(by_log.find(&hashes[2]), [last as u32 - 1]);
        assert!(by_log.find(&hashes[3]).is_empty());
        // The stashes' rows follow the log.
        assert_eq!(by_log.add("abc", "WIP on main", ""), limit.is_none());
        assert_eq!(by_log.find("wip").len(), usize::from(limit.is_none()));
    }
}
