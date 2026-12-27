//! The readers' ops and calls: their packed layouts, read by the offsets of `histq_core.h`, on every system.

mod host;

use std::collections::HashMap;
use std::io::Write as _;
use std::path::{Path, PathBuf};
use std::process::{self, Command, Stdio};
use std::sync::Arc;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::{env, fs};

use histq_ffi::hc_cancel;
use serde_json::{Value, json};

use host::{CANCELLED, Probe, call_core, reply, run, set_host, start_op};

// MARK: - Git

/// A folder of this test, removed at its end.
struct TempFolder(PathBuf);

impl TempFolder {
    fn new(name: &str) -> Self {
        let path = env::temp_dir().join(format!("histq-ffi-{name}-{}", process::id()));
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

/// The git on the PATH on Windows.
fn git_program() -> PathBuf {
    if cfg!(unix) {
        // The Linux build VM's own git is too old for Histq.
        return env::var_os("HISTQ_TEST_GIT").map_or_else(|| "/usr/bin/git".into(), PathBuf::from);
    }
    let path = env::var_os("PATH").unwrap();
    let mut gits = env::split_paths(&path).map(|folder| folder.join("git.exe"));
    gits.find(|git| git.is_file()).expect("git on the PATH")
}

/// Without a config of the user or the system.
fn environment(home: &Path) -> HashMap<String, String> {
    let variables = [
        ("GIT_CONFIG_GLOBAL", "/dev/null"),
        ("GIT_CONFIG_NOSYSTEM", "1"),
        ("GIT_TERMINAL_PROMPT", "0"),
        ("LC_ALL", "C"),
        ("GIT_AUTHOR_NAME", "Ada"),
        ("GIT_AUTHOR_EMAIL", "ada@histq.invalid"),
        ("GIT_AUTHOR_DATE", "1700000000 +0000"),
        ("GIT_COMMITTER_NAME", "Ada"),
        ("GIT_COMMITTER_EMAIL", "ada@histq.invalid"),
        ("GIT_COMMITTER_DATE", "1700000001 +0000"),
        ("HOME", home.to_str().unwrap()),
    ];
    let variables = variables.map(|(name, value)| (name.into(), value.into()));
    let mut variables = HashMap::from(variables);
    if cfg!(windows) {
        let own = ["PATH", "SystemRoot"];
        variables.extend(own.map(|name| (name.into(), env::var(name).unwrap())));
    } else {
        variables.insert("PATH".into(), "/usr/bin:/bin:/usr/sbin:/sbin".into());
    }
    variables
}

/// Runs git with `input` and gives its output without the final newline.
fn git_with(repo: &Path, args: &[&str], input: &str) -> String {
    let mut git = Command::new(git_program())
        .args(args)
        .current_dir(repo)
        .env_clear()
        .envs(environment(repo))
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .spawn()
        .unwrap();
    let mut stdin = git.stdin.take().unwrap();
    stdin.write_all(input.as_bytes()).unwrap();
    drop(stdin);
    let output = git.wait_with_output().unwrap();
    assert!(output.status.success(), "{args:?}");
    String::from_utf8(output.stdout).unwrap().trim_end().into()
}

fn git(repo: &Path, args: &[&str]) -> String {
    git_with(repo, args, "")
}

/// Adds every change and gives the hash of the new commit.
fn commit(repo: &Path, message: &str) -> String {
    git(repo, &["add", "-A"]);
    git(repo, &["commit", "-q", "--no-gpg-sign", "-m", message]);
    git(repo, &["rev-parse", "HEAD"])
}

/// The `GIT` of a request.
fn ready(repo: &Path) -> Value {
    json!({"program": git_program(), "args": [], "cwd": repo, "env": environment(repo),
        "stop_mode": "kill_tree"})
}

// MARK: - Layouts

/// A byte section.
struct Packed<'a>(&'a [u8]);

impl Packed<'_> {
    fn u32(&self, at: usize) -> usize {
        u32::from_le_bytes(self.0[at..at + 4].try_into().unwrap()) as usize
    }

    fn u32s<const N: usize>(&self, at: usize) -> [usize; N] {
        std::array::from_fn(|index| self.u32(at + index * 4))
    }

    fn i64(&self, at: usize) -> i64 {
        i64::from_le_bytes(self.0[at..at + 8].try_into().unwrap())
    }

    /// The text of the range at `at`, `-` without one.
    fn text(&self, at: usize) -> String {
        let [start, count] = self.u32s(at);
        if start == 0 {
            assert_eq!(count, 0);
            return "-".into();
        }
        self.0[start..start + count].escape_ascii().to_string()
    }

    fn texts<const N: usize>(&self, at: [usize; N]) -> String {
        at.map(|at| self.text(at)).join(" ")
    }
}

/// The bytes of an op's final message, which has no JSON.
fn read(request: &Value) -> Vec<u8> {
    let probe = run(request);
    assert_eq!(probe.end(), (1, String::new()), "{request}");
    let mut events = probe.events.lock().unwrap();
    assert_eq!(events.len(), 1);
    events.pop().unwrap().bytes
}

/// The items of an op that has its results in them.
fn items(request: &Value) -> Vec<(Value, Vec<u8>)> {
    let probe = run(request);
    assert_eq!(probe.end(), (1, "{}".into()), "{request}");
    let mut events = probe.events.lock().unwrap();
    events.pop();
    let items = events.drain(..);
    items
        .map(|event| (serde_json::from_str(&event.json).unwrap(), event.bytes))
        .collect()
}

/// A repository with one of each: a rename, a branch ahead of its upstream, an annotated tag, a stash and a linked
/// worktree. The hashes are named after their commits in what is expected.
#[test]
fn a_real_repository_is_packed() {
    let folder = TempFolder::new("readers");
    let repo = &folder.0.join("repo");
    fs::create_dir(repo).unwrap();
    let ready = ready(repo);
    git(repo, &["init", "-q", "-b", "main"]);
    let unborn = read(&json!({"refs.read": {"git": ready}}));
    let unborn = Packed(&unborn);
    assert_eq!(unborn.u32s(0), [0, 0, 0, 2]);
    assert_eq!(unborn.texts([16, 24]), "main -");

    fs::write(repo.join("old name"), "1\n2\n3\n4\n5\n").unwrap();
    let first = commit(repo, "Add");
    fs::rename(repo.join("old name"), repo.join("new")).unwrap();
    let rename = commit(repo, "Rename");
    fs::write(repo.join("new"), "1\n2\nx\n4\n5\n").unwrap();
    let edit = commit(repo, "Edit");
    let origin = "refs/remotes/origin/main";
    git(repo, &["update-ref", origin, &first]);
    for (name, value) in [
        ("remote.origin.url", "nowhere"),
        ("remote.origin.fetch", "+refs/heads/*:refs/remotes/origin/*"),
        ("branch.main.remote", "origin"),
        ("branch.main.merge", "refs/heads/main"),
    ] {
        git(repo, &["config", name, value]);
    }
    git(repo, &["tag", "-a", "--no-sign", "v1", "-m", "v1", &first]);
    git(repo, &["tag", "light", &first]);
    let tag = git(repo, &["rev-parse", "v1"]);
    fs::write(repo.join("new"), "stashed\n").unwrap();
    git(repo, &["stash", "push", "-q", "-m", "tweaks"]);
    let [stash, index] = ["stash", "stash^2"].map(|name| git(repo, &["rev-parse", name]));
    git(
        repo,
        &["worktree", "add", "-q", "-b", "linked", "../linked", &first],
    );
    git(repo, &["worktree", "lock", "../linked"]);
    let named = |text: String| {
        let names = [
            (&first, "FIRST"),
            (&rename, "RENAME"),
            (&edit, "EDIT"),
            (&tag, "TAG"),
            (&stash, "STASH"),
            (&index, "INDEX"),
        ];
        names
            .iter()
            .fold(text, |text, (hash, name)| text.replace(*hash, name))
    };

    // Three gits at once: each one asks the host, and their reports are items after that.
    set_host();
    let started = Arc::new(AtomicUsize::new(0));
    let count = started.clone();
    let probe = Probe {
        on_request: Some(Box::new(move |request, _, json| {
            assert!(json.starts_with(r#"{"process_started":"#), "{json}");
            count.fetch_add(1, Ordering::Relaxed);
            reply(request, 0, "{}");
        })),
        ..Probe::default()
    };
    let probe = probe.leak();
    let mut reported = ready.clone();
    reported["report_start"] = true.into();
    reported["report_finish"] = true.into();
    let request = json!({"refs.read": {"git": reported}});
    start_op(&request.to_string(), &[], probe);
    assert_eq!(probe.end(), (1, String::new()));
    assert_eq!(started.load(Ordering::Relaxed), 3);
    let events = probe.events.lock().unwrap();
    let (last, finished) = events.split_last().unwrap();
    let mut verbs: Vec<_> = finished
        .iter()
        .map(|event| {
            let item: Value = serde_json::from_str(&event.json).unwrap();
            assert!(event.bytes.is_empty());
            item["finished"]["verb"].as_str().unwrap().to_owned()
        })
        .collect();
    verbs.sort();
    assert_eq!(verbs, ["for-each-ref", "rev-parse", "symbolic-ref"]);

    let refs = Packed(&last.bytes);
    // The linked worktree has a branch of its own.
    assert_eq!(refs.u32s(0), [2, 1, 2, 0]);
    assert_eq!(named(refs.texts([16, 24])), "main EDIT");
    let local = |at: usize| {
        let numbers = [at, at + 8, at + 16].map(|at| refs.i64(at));
        let texts = named(refs.texts([24, 32, 40, 48].map(|field| at + field)));
        (numbers, texts, refs.u32s(at + 56))
    };
    let time = 1_700_000_001;
    let linked = "refs/heads/linked linked FIRST -".into();
    assert_eq!(local(32), ([0, 0, time], linked, [1, 0]));
    let main = "refs/heads/main main EDIT origin/main".into();
    assert_eq!(local(96), ([2, 0, time], main, [1 | 4, 0]));
    assert_eq!(refs.i64(160), time);
    assert_eq!(
        named(refs.texts([168, 176, 184, 192])),
        "refs/remotes/origin/main origin/main origin FIRST"
    );
    assert_eq!(refs.u32s(200), [1, 0]);
    let tag = |at: usize| {
        let texts = refs.texts([0, 8, 16, 24].map(|field| at + field));
        (named(texts), refs.u32(at + 32))
    };
    assert_eq!(tag(208), ("refs/tags/light light FIRST FIRST".into(), 0));
    assert_eq!(tag(244), ("refs/tags/v1 v1 TAG FIRST".into(), 1));

    let reflog = read(&json!({"reflog.read": {"git": ready}}));
    let reflog = Packed(&reflog);
    let count = reflog.u32(0);
    let last = 8 + (count - 1) * 40;
    assert_eq!(
        [reflog.i64(last), reflog.i64(last + 8)],
        [time, count as i64 - 1]
    );
    assert_eq!(
        named(reflog.texts([16, 24, 32].map(|field| last + field))),
        "FIRST commit (initial) Add"
    );

    let stashes = read(&json!({"stashes.read": {"git": ready}}));
    let stashes = Packed(&stashes);
    assert_eq!(stashes.u32s(0), [1, 0]);
    assert_eq!(stashes.i64(8), time);
    assert_eq!(
        named(stashes.texts([16, 24, 32])),
        "STASH EDIT On main: tweaks"
    );
    assert_eq!(stashes.u32s(40), [48, 1]);
    assert_eq!(named(stashes.text(48)), "INDEX");

    let refuse = if cfg!(windows) { "windows" } else { "posix" };
    let worktrees = read(&json!({"worktrees.read": {"git": ready, "refuse": refuse}}));
    let worktrees = Packed(&worktrees);
    assert_eq!(worktrees.u32s(0), [2, 0]);
    assert!(worktrees.text(8).ends_with("/repo"));
    let rest = |at: usize| named(worktrees.texts([8, 16, 24, 32].map(|field| at + field)));
    assert_eq!(rest(8), "EDIT refs/heads/main - -");
    assert_eq!(worktrees.u32(48), 4);
    assert!(worktrees.text(52).ends_with("/linked"));
    // Locked without a reason.
    assert_eq!(rest(52), "FIRST refs/heads/linked  -");
    assert_eq!(worktrees.u32(92), 0);

    let hashes = [&edit, "--all", &rename];
    let stats = read(&json!({"commit_stats.read": {"git": ready, "hashes": hashes}}));
    let stats = Packed(&stats);
    assert_eq!(stats.u32s(0), [2, 2]);
    assert_eq!(named(stats.texts([8, 28])), "EDIT RENAME");
    assert_eq!(stats.u32s(16), [48, 1, 0]);
    assert_eq!(stats.u32s(36), [88, 1, 0]);
    let file = |at: usize| (stats.i64(at), stats.i64(at + 8), stats.u32s(at + 32));
    assert_eq!((file(48), file(88)), ((1, 1, [0, 0]), (0, 0, [0, 0])));
    assert_eq!(stats.texts([64, 72]), "new -");
    assert_eq!(stats.texts([104, 112]), "new old name");

    let pages = items(&json!({"file_history.pages":
        {"git": ready, "path": "new", "follow": true, "page": 200, "first_ms": 3_600_000}}));
    let [(item, page)] = &pages[..] else {
        panic!("{} pages", pages.len());
    };
    let page = Packed(page);
    let files = item["files"][0].as_u64().unwrap() as usize;
    let size = item["files"][1].as_u64().unwrap() as usize;
    assert_eq!((&item["commits"], files + size), (&json!(3), page.0.len()));
    // COMMITS, with a name and an email.
    assert_eq!(page.u32s(0), [3, 2, 40, 0]);
    let history = (0..3).map(|at| {
        let (commit, file) = (16 + at * 64, files + at * 20);
        assert_eq!([page.i64(commit), page.i64(commit + 8)], [time - 1, time]);
        let commit = page.texts([commit + 16, commit + 32]);
        let status = char::from(page.u32(file + 16) as u8);
        named(format!(
            "{commit} {status} {}",
            page.texts([file, file + 8])
        ))
    });
    assert_eq!(
        history.collect::<Vec<_>>(),
        [
            "EDIT Edit M new -",
            "RENAME Rename R new old name",
            "FIRST Add A old name -"
        ]
    );

    // The same blame in both forms, with a line that is in no commit.
    fs::write(repo.join("new"), "1\n2\nx\n4\n5\nmore\n").unwrap();
    let request = json!({"git": ready, "path": "new"});
    // A line in no commit has the time of the blame, and the second one can come a second later.
    let blamed = |packed: &Packed, at: usize| {
        let texts = packed.texts([at + 8, at + 16, at + 24]);
        let time = packed.i64(at);
        (if texts.starts_with("0000") { 0 } else { time }, texts)
    };
    let mut commits = Vec::new();
    let mut streamed = vec![String::new(); 6];
    for (item, batch) in items(&json!({"blame.lines": request})) {
        let batch = Packed(&batch);
        let [commit_count, run_count] = batch.u32s(0);
        assert_eq!(item, json!({"runs": run_count}));
        commits.extend((0..commit_count).map(|at| blamed(&batch, 8 + at * 32)));
        for run in 0..run_count {
            let run = batch.u32s(8 + commit_count * 32 + run * 16);
            let [final_line, original_line, count, commit] = run;
            for at in 0..count {
                let line = format!("{} {:?}", original_line + at, commits[commit]);
                streamed[final_line + at - 1] = line;
            }
        }
    }
    assert_eq!(commits.len(), 3, "each commit once");
    let blame = read(&json!({"blame.read": request}));
    let blame = Packed(&blame);
    assert_eq!(blame.u32s(0), [3, 6]);
    let lines = (0..6).map(|line| {
        let line = 8 + 3 * 32 + line * 20;
        let [_, original_line, commit] = blame.u32s(line);
        let commit = blamed(&blame, 8 + commit * 32);
        (format!("{original_line} {commit:?}"), blame.text(line + 12))
    });
    let (whole, texts): (Vec<_>, Vec<_>) = lines.unzip();
    assert_eq!(streamed, whole);
    assert_eq!(texts, ["1", "2", "x", "4", "5", "more"]);
    assert_eq!(
        named(whole[2].clone()),
        r#"3 (1700000000, "EDIT Ada Edit")"#
    );

    git(repo, &["checkout", "-q", "--", "new"]);
    git(repo, &["mv", "new", "a b"]);
    fs::write(repo.join("-rf"), "").unwrap();
    let status = read(&json!({"status.read": {"git": ready}}));
    let status = Packed(&status);
    assert_eq!([status.i64(0), status.i64(8)], [2, 0]);
    assert_eq!(named(status.texts([16, 24, 32])), "EDIT main origin/main");
    assert_eq!(status.u32s(40), [3, 2]);
    let entry = |at: usize| {
        let texts = status.texts([at + 8, at + 16]);
        let changes = status.0[at + 24..at + 28].to_vec();
        (status.i64(at), texts, changes, status.u32(at + 28))
    };
    assert_eq!(entry(48), (100, "a b new".into(), b"\x01R.\0".into(), 2));
    assert_eq!(entry(80), (0, "-rf -".into(), b"\x04..\0".into(), 0));
}

fn u32s<const N: usize>(numbers: [u32; N]) -> Vec<u8> {
    numbers.into_iter().flat_map(u32::to_le_bytes).collect()
}

fn i64s<const N: usize>(numbers: [i64; N]) -> Vec<u8> {
    numbers.into_iter().flat_map(i64::to_le_bytes).collect()
}

/// The bytes themselves, as Swift and C# read them: also numbers over 32 bits, and texts that are no UTF-8.
#[test]
fn the_calls_keep_their_layout() {
    let parse = |request: Value, output: &[u8]| {
        let (status, json, bytes) = call_core(&request, output);
        assert_eq!((status, json.as_str()), (0, ""), "{request}");
        bytes
    };

    // The first one is refused, so no other one is the main one.
    let output =
        b"worktree //share/x\0\0worktree C:/\xff\0bare\0locked\0\0worktree D:/b\0detached\0\0";
    let request = json!({"worktrees.parse": {"refuse": "windows"}});
    let expected = [
        u32s([2, 1]),
        u32s([96, 4, 0, 0, 0, 0, 100, 0, 0, 0, 2]),
        u32s([100, 4, 0, 0, 0, 0, 0, 0, 0, 0, 1]),
        b"C:/\xffD:/b".into(),
    ];
    assert_eq!(parse(request, output), expected.concat());
    let all = parse(json!({"worktrees.parse": {"refuse": "none"}}), output);
    assert_eq!(all[..8], u32s([3, 0]));

    // A binary file, and a merge.
    let output = b"\x1eab\x1fcd\0\n-\t-\tx\xff\0\x35000000000\t1\t\0old\0new\0\x1ecd\x1fa b\0";
    let expected = [
        u32s([2, 2]),
        u32s([128, 2, 48, 2, 0]),
        u32s([130, 2, 128, 0, 1]),
        i64s([0, 0]),
        u32s([132, 2, 0, 0, 3, 0]),
        i64s([5_000_000_000, 1]),
        u32s([134, 3, 137, 3, 0, 0]),
        b"abcdx\xffnewold".into(),
    ];
    let request = json!({"commit_stats.parse": {}});
    assert_eq!(parse(request, output), expected.concat());

    let hash = "a".repeat(40);
    let output = [
        format!("{hash} 7 1 2\nauthor A").into(),
        b"\xcc\nauthor-time -5\nsummary S\nfilename f\n\t\xffx\r\n".to_vec(),
        format!("{hash} 8 2\n\t\n").into(),
    ];
    let expected = [
        u32s([1, 2]),
        i64s([-5]),
        u32s([80, 40, 120, 2, 122, 1]),
        u32s([1, 7, 0, 123, 3]),
        u32s([2, 8, 0, 126, 0]),
        hash.into(),
        b"A\xccS\xffx\r".into(),
    ];
    let request = json!({"blame.parse": {}});
    assert_eq!(parse(request, &output.concat()), expected.concat());
}

/// Git has more to write than its pipe and the core hold while the host is busy with the first page. So it has to run
/// still when that comes, and its report says that the cancel stopped it.
#[test]
fn the_first_page_comes_while_git_runs() {
    let folder = TempFolder::new("readers-early");
    let repo = &folder.0;
    git(repo, &["init", "-q", "-b", "main"]);
    let subject = "s".repeat(1000);
    let commits = (0..5000).map(|number| {
        format!(
            "commit refs/heads/main\ncommitter Ada <a@b> {number} +0000\ndata 1000\n{subject}\n\
             M 100644 inline file\ndata 4\n{number:04}\n"
        )
    });
    let commits: String = commits.collect();
    git_with(repo, &["fast-import", "--quiet"], &commits);

    let probe = Probe {
        on_item: Some(|op| hc_cancel(op)),
        ..Probe::default()
    };
    let probe = probe.leak();
    let mut ready = ready(repo);
    ready["report_finish"] = true.into();
    let request = json!({"file_history.pages":
        {"git": ready, "path": "file", "page": 200, "first_ms": 3_600_000}});
    start_op(&request.to_string(), &[], probe);
    assert_eq!(probe.end(), (2, CANCELLED.into()));
    let events = probe.events.lock().unwrap();
    let items = events.iter().filter(|event| event.kind == 0);
    let items: Vec<Value> = items
        .map(|event| serde_json::from_str(&event.json).unwrap())
        .collect();
    assert_eq!(items.len(), 2, "one page and the report");
    assert_eq!(items[0]["commits"], 200);
    let report = &items[1]["finished"];
    assert_eq!(report["verb"], "log");
    assert_ne!(report["exit_code"], 0, "git had ended before");
}

#[test]
fn a_wrong_request_is_an_error() {
    let ready = ready(&env::temp_dir());
    let mut with_stdin = ready.clone();
    with_stdin["stdin"] = json!([0, 0]);
    let mut relative = ready.clone();
    relative["cwd"] = "secret".into();
    let history = |field: &str, value: Value| {
        let mut request = json!({"git": ready, "path": "a", "page": 1, "first_ms": 1});
        request[field] = value;
        json!({"file_history.pages": request})
    };
    let blame = json!({"git": with_stdin, "path": "secret"});
    let error = |request: &Value| {
        let (kind, json) = run(request).end();
        assert_eq!(kind, 2, "{request}");
        assert!(!json.contains("secret"), "{json}");
        let error: Value = serde_json::from_str(&json).unwrap();
        assert_eq!(error["kind"], "invalid_message", "{request}");
        error["fields"]["field"].clone()
    };
    for (request, field) in [
        (json!({"status.read": {"git": with_stdin}}), "stdin"),
        (json!({"blame.lines": blame}), "stdin"),
        (json!({"blame.read": blame}), "stdin"),
        (json!({"refs.read": {"git": relative}}), "cwd"),
    ] {
        assert_eq!(error(&request), field, "{request}");
    }
    for request in [
        json!({"stashes.read": {}}),
        json!({"reflog.read": {"git": ready, "secret": 1}}),
        json!({"worktrees.read": {"git": ready}}),
        json!({"worktrees.read": {"git": ready, "refuse": "secret"}}),
        json!({"commit_stats.read": {"git": ready, "hashes": [1]}}),
        history("page", json!(-1)),
        history("first_ms", json!("secret")),
        history("secret", json!(1)),
        json!({"blame.read": {"git": ready}}),
    ] {
        assert_eq!(error(&request), Value::Null, "{request}");
    }
    for request in [
        json!({"worktrees.parse": {}}),
        json!({"commit_stats.parse": {"secret": 1}}),
        json!({"blame.parse": {"secret": 1}}),
        // Only for `hc_start`.
        json!({"status.read": {"git": ready}}),
    ] {
        let (status, json, _) = call_core(&request, b"secret");
        assert_eq!(status, 1, "{request}");
        assert!(json.starts_with(r#"{"kind":"invalid_message""#), "{json}");
        assert!(!json.contains("secret"), "{json}");
    }
}
