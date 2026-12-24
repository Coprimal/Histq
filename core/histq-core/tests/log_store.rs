//! Reads real and scripted logs through `LogStore`.
#![cfg(unix)]

use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::{env, fs, process, thread};

use histq_core::log_store::{
    FIRST_PAGE, GraphSegment, LaneColoring, LogOrder, LogRow, LogStore, SegmentShape,
};
use histq_core::process::{CancelToken, GitCommand, StopMode};

/// A folder of this test, removed at its end.
struct TempFolder(PathBuf);

impl TempFolder {
    fn new(name: &str) -> Self {
        let path = env::temp_dir().join(format!("histq-{name}-{}", process::id()));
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
        ("PATH", "/usr/bin:/bin:/usr/sbin:/sbin"),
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
    env
}

fn git(repo: &Path, home: &Path) -> GitCommand {
    let mut git = GitCommand::new("/usr/bin/git", repo, StopMode::KillTree);
    git.env = hermetic_environment(home);
    git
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
        let mut stores = Vec::new();
        let command = git(&folder.0.join("fx/graph"), &folder.0);
        LogStore::read(command, order, coloring, &CancelToken::new(), |store| {
            stores.push(store);
        })
        .unwrap();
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

/// The scripted git waits after the first page until the test has seen it, so the first version is published while git
/// still runs, and is read during the whole rest of the log.
#[test]
fn a_version_does_not_change_while_a_later_one_is_built() {
    const COMMITS: usize = 30_000;
    let folder = TempFolder::new("versions");
    let seen = folder.0.join("seen");
    let script = format!(
        r#"$| = 1;
        # Reversed: the first bytes place a hash in the index, so they must differ.
        sub hash {{ scalar reverse sprintf "%040x", @_ }}
        for my $i (1..{COMMITS}) {{
            my @parents = $i == {COMMITS} ? () : $i % 7 ? ($i + 1) : ($i + 1, $i + 5);
            printf "%s\x1f%s\x1f%d\x1f%d\x1fAda %d\x1fa\@b\x1fAda\x1fa\@b\x1fCommit %d\x1fbody\n\0",
                hash($i), join(" ", map {{ hash($_) }} @parents), $i, $i, $i % 50, $i;
            if ($i == {FIRST_PAGE}) {{ select undef, undef, undef, 0.01 until -e "{}" }}
        }}"#,
        seen.display()
    );
    let mut command = GitCommand::new("/usr/bin/perl", &folder.0, StopMode::KillTree);
    command.args = vec!["-e".into(), script.into(), "--".into()];

    let mut readers = Vec::new();
    let mut complete = None;
    let result = LogStore::read(
        command,
        LogOrder::Date,
        LaneColoring::Branch,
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

/// `HISTQ_BIG_FIXTURE=<repo> cargo test --release -p histq-core --test log_store -- --ignored --nocapture`
#[test]
#[ignore = "a benchmark: needs HISTQ_BIG_FIXTURE and a release build"]
fn big_fixture_benchmark() {
    let repo = env::var_os("HISTQ_BIG_FIXTURE").expect("HISTQ_BIG_FIXTURE names a repository");
    let folder = TempFolder::new("benchmark");
    let mut store = None;
    let timings = LogStore::read(
        git(Path::new(&repo), &folder.0),
        LogOrder::Branch,
        LaneColoring::Branch,
        &CancelToken::new(),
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
    println!(
        "commits={} total={}ms first_page={:.0?} index={:.0?} layout={:.0?} peak_memory={}MB",
        store.unwrap().len(),
        timings.total.as_millis(),
        timings.first_page.unwrap_or_default(),
        timings.index,
        timings.layout,
        (usage.ru_maxrss * unit) >> 20
    );
}
