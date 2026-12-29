//! The readers' ops and calls: their packed layouts, read by the offsets of `histq_core.h`, on every system.

mod host;

use std::path::Path;
use std::sync::Arc;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::{env, fs};

use histq_ffi::hc_cancel;
use serde_json::{Value, json};

use host::{
    CANCELLED, Probe, TempFolder, call_core, commit, git, git_with, ready, reply, run, set_host,
    start_op,
};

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

/// The final JSON of an op that ended well.
fn answer(request: &Value) -> Value {
    let (kind, json) = run(request).end();
    assert_eq!(kind, 1, "{json}");
    serde_json::from_str(&json).unwrap()
}

#[test]
fn the_submodule_messages_keep_their_shape() {
    let folder = TempFolder::new("readers-submodules");
    let (repo, checkout) = (&folder.0, folder.0.join("libs/a"));
    fs::create_dir_all(&checkout).unwrap();
    git(&checkout, &["init", "-q", "-b", "main"]);
    let old = commit_empty(&checkout, "old");
    git(&checkout, &["tag", "v1"]);
    let new = commit_empty(&checkout, "new");
    git(repo, &["init", "-q", "-b", "main"]);
    let modules = "[submodule \"a\"]\n\tpath = libs/a\n\turl = ../a\n";
    fs::write(repo.join(".gitmodules"), modules).unwrap();
    let link = format!("160000,{old},libs/a");
    git(repo, &["update-index", "--add", "--cacheinfo", &link]);
    commit_empty(repo, "one");

    let no_hooks = if cfg!(windows) { "NUL" } else { "/dev/null" };
    let rules = if cfg!(windows) { "windows" } else { "posix" };
    let platform = json!({
        "hooks_off": no_hooks, "ssh_program": "ssh", "ask_pass": null, "unc_rules": rules, "path_rules": rules,
        "ignore_env_case": cfg!(windows), "clone_protocols": null, "root_folder": "/", "git_folder": null,
    });
    let list = json!({"submodules.list": {
        "git": ready(repo), "platform": platform, "links": "refuse",
    }});
    let submodule = json!({
        "name": "a", "path": "libs/a", "url": "../a", "branch": null, "recorded": old, "state": "checked_out",
        "head": new, "head_branch": "main", "changes": 0,
    });
    assert_eq!(answer(&list), json!({"submodules": [submodule]}));
    let recorded = json!({"submodules.recorded": {
        "git": ready(repo), "platform": platform, "revision": "HEAD",
    }});
    assert_eq!(answer(&recorded), json!({"recorded": {"libs/a": old}}));

    // Back to the old commit, from the new one.
    let change = |from: Value, to: &str, limit: u32| {
        answer(&json!({"submodules.change": {
            "git": ready(&checkout), "platform": platform, "links": "refuse", "from": from, "to": to, "limit": limit,
        }}))
    };
    let shown = |hash: &str, subject: &str, refs: Value, is_new: bool| {
        json!({
            "hash": hash, "subject": subject, "author": "Ada", "time": 1_700_000_000, "refs": refs, "is_new": is_new,
        })
    };
    let head = shown(&new, "new", json!(["HEAD -> main"]), false);
    assert_eq!(
        change(json!(new), &old, 9),
        json!({"change": {"ahead": 0, "behind": 1, "commits": [head]}})
    );
    let head = shown(&new, "new", json!(["HEAD -> main"]), true);
    assert_eq!(
        change(json!(null), &new, 1),
        json!({"change": {"ahead": 2, "behind": 0, "commits": [head]}})
    );
    let gone = "1".repeat(40);
    for (from, to) in [(json!(gone), &*old), (json!(old), "HEAD")] {
        assert_eq!(change(from, to, 9), json!({"change": null}));
    }

    let commits = |hashes: Value| {
        answer(&json!({"submodules.commits": {
            "git": ready(&checkout), "platform": platform, "links": "inside", "hashes": hashes,
        }}))
    };
    let both = json!([
        shown(&old, "old", json!([]), true),
        shown(&new, "new", json!([]), true),
    ]);
    assert_eq!(commits(json!([old, gone, new])), json!({"commits": both}));
    assert_eq!(commits(json!([old, "HEAD"])), json!({"commits": []}));

    let request = json!({"submodules.is_checkout": {
        "folder": checkout, "parent": repo, "links": "refuse", "path_rules": rules,
    }});
    assert_eq!(call_core(&request, b"").1, r#"{"is_checkout":true}"#);
}

/// The messages alone: what they find is tested in the core.
#[test]
fn the_guards_of_paths_answer_as_the_header_says() {
    let folder = TempFolder::new("paths");
    fs::create_dir_all(folder.0.join("src")).unwrap();
    let cwd = folder.0.to_str().unwrap();
    let rules = if cfg!(windows) { "windows" } else { "posix" };
    let call = |request: Value, bytes: &[u8]| {
        let (status, json, _) = call_core(&request, bytes);
        (status, serde_json::from_str::<Value>(&json).unwrap())
    };
    let link = [
        &[0x0C, 0, 0, 0xA0, 14, 0, 0, 0][..],
        &[0, 0, 2, 0, 0, 0, 0, 0, 1, 0, 0, 0, b'a', 0],
    ];
    let new_file = folder.0.join("src").join("n").join("x");
    let folders = |path: &str| {
        json!({"paths.checked_folders": {
            "cwd": cwd, "path": path, "create": false, "rules": rules,
        }})
    };
    for (request, bytes, status, reply) in [
        (
            json!({"paths.kind": {"path": cwd}}),
            vec![],
            0,
            json!({"kind": "folder"}),
        ),
        (
            json!({"paths.kind": {"path": "src"}}),
            vec![],
            0,
            json!({"kind": "other"}),
        ),
        (
            json!({"paths.safe": {"path": "a/../b", "rules": rules}}),
            vec![],
            0,
            json!({"safe": false}),
        ),
        (
            json!({"paths.below_link": {
                "cwd": cwd, "paths": ["../a", "src/a"], "leaf": true, "rules": rules,
            }}),
            vec![],
            0,
            json!({"below_link": [true, false]}),
        ),
        (folders("src/n/x"), vec![], 0, json!({"path": new_file})),
        (
            folders("../x"),
            vec![],
            1,
            json!({"kind": "unsafe_path", "fields": {}}),
        ),
        (
            json!({"paths.reparse": {}}),
            link.concat(),
            0,
            json!({"kind": "link", "target": "a"}),
        ),
        (
            json!({"paths.reparse": {}}),
            vec![0x1A, 0, 0, 0x90, 0, 0, 0, 0],
            0,
            json!({"kind": "plain"}),
        ),
        (
            json!({"paths.reparse": {}}),
            vec![],
            0,
            json!({"kind": "refused"}),
        ),
    ] {
        assert_eq!(call(request.clone(), &bytes), (status, reply), "{request}");
    }

    let first = json!({"paths.first_link_in": {"folder": cwd, "allow_true_symlinks": false}});
    assert_eq!(run(&first).end(), (1, r#"{"link":null}"#.into()));
    #[cfg(unix)]
    {
        let link = folder.0.join("src/link");
        std::os::unix::fs::symlink("..", &link).unwrap();
        let kind = json!({"kind": "link", "is_windows_symlink": false, "is_folder": true});
        let request = json!({"paths.kind": {"path": link}});
        assert_eq!(call(request, b""), (0, kind));
        let found = json!({"link": link}).to_string();
        assert_eq!(run(&first).end(), (1, found));
    }
}

/// The messages alone: what is refused and how a save goes is tested in the core.
#[test]
fn editable_files_answer_as_the_header_says() {
    let folder = TempFolder::new("editable");
    let cwd = folder.0.to_str().unwrap();
    let rules = if cfg!(windows) { "windows" } else { "posix" };
    fs::write(folder.0.join("crlf"), "\u{FEFF}a\r\n").unwrap();
    fs::write(folder.0.join("lf"), "\u{FEFF}a\n").unwrap();
    let read = |path: &str, limit: u64| {
        json!({"editable.read": {
            "cwd": cwd, "path": path, "path_rules": rules, "limit": limit,
        }})
    };
    let write = |path: &str, base: Value| {
        json!({"editable.write": {
            "cwd": cwd, "path": path, "path_rules": rules,
            "has_bom": true, "line_ending": "crlf", "base": base,
        }})
    };
    let encode = json!({"editable.encode": {"has_bom": false, "line_ending": "crlf"}});
    let decode = json!({"editable.decode": {}});

    for (request, bytes, reply, answer) in [
        (
            &decode,
            &b"\xEF\xBB\xBFa\r\n"[..],
            r#"{"text":[0,2],"has_bom":true,"line_ending":"crlf"}"#,
            &b"a\n"[..],
        ),
        (
            &decode,
            b"\xFF",
            r#"{"text":null,"has_bom":false,"line_ending":"verbatim"}"#,
            b"",
        ),
        (&encode, b"a\nb", "", b"a\r\nb"),
        // The changed text comes behind the data, the other one lies in it.
        (
            &read("crlf", 6),
            b"",
            r#"{"data":[0,6],"text":[6,2],"has_bom":true,"line_ending":"crlf"}"#,
            b"\xEF\xBB\xBFa\r\na\n",
        ),
        (
            &read("lf", 6),
            b"",
            r#"{"data":[0,5],"text":[3,2],"has_bom":true,"line_ending":"verbatim"}"#,
            b"\xEF\xBB\xBFa\n",
        ),
        (
            &write("crlf", json!(6)),
            b"\xEF\xBB\xBFa\r\nb\n",
            "",
            b"\xEF\xBB\xBFb\r\n",
        ),
        (&write("crlf", json!(null)), b"c", "", b"\xEF\xBB\xBFc"),
    ] {
        let expected = (0, reply.into(), answer.to_vec());
        assert_eq!(call_core(request, bytes), expected, "{request}");
    }

    for (request, bytes, kind, fields) in [
        (&read("lf", 4), &b""[..], "too_large", json!({"size": 5})),
        (&write("crlf", json!(1)), b"ab", "modified", json!({})),
        (&write("gone", json!(null)), b"c", "deleted", json!({})),
        (
            &write("crlf", json!(3)),
            b"ab",
            "invalid_message",
            json!({"field": "base"}),
        ),
        (
            &write("crlf", json!(null)),
            b"\xFF",
            "invalid_message",
            json!({"field": "bytes"}),
        ),
    ] {
        let (status, json, _) = call_core(request, bytes);
        let error: Value = serde_json::from_str(&json).unwrap();
        let expected = json!({"kind": kind, "fields": fields});
        assert_eq!((status, error), (1, expected), "{request}");
    }

    // A base that was forgotten must not overwrite what is there.
    let mut forgotten = write("crlf", json!(null));
    let fields = forgotten["editable.write"].as_object_mut().unwrap();
    fields.remove("base");
    for request in [forgotten, json!({"editable.decode": {"x": 1}})] {
        let (status, json, _) = call_core(&request, b"x");
        assert!(status == 1 && json.contains("invalid_message"), "{json}");
    }
    let saved = fs::read(folder.0.join("crlf")).unwrap();
    assert_eq!(saved, b"\xEF\xBB\xBFc");
}

fn commit_empty(repo: &Path, message: &str) -> String {
    git(repo, &["commit", "-q", "--allow-empty", "-m", message]);
    git(repo, &["rev-parse", "HEAD"])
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
