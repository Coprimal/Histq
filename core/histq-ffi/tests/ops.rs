//! The ops on what Histq does to a repository, with a real git and a journal as the apps write it.
//!
//! Each request here has a token in its environment and in an argument, and no event may ever hold it.

mod host;

use std::collections::BTreeMap;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::sync::atomic::{AtomicUsize, Ordering};

use histq_core::diff::patch_file::PatchFileError;
use histq_core::git_env::listings::ListingError;
use histq_core::ops::clone::Left;
use histq_core::ops::demo::NoDemo;
use histq_core::ops::init::Unfit;
use histq_core::ops::journal::step::UndoError;
use histq_core::ops::network::{RemoteFailure, Withheld};
use histq_core::ops::rebase_todo::TodoError;
use histq_core::ops::submodules::{Failure, Invalid, Skipped};
use histq_core::ops::{NameKind, OpsError};
use histq_core::process::GitError;
use histq_ffi::{Error, hc_cancel};
use serde_json::{Value, json};

use host::{
    Probe, TempFolder, call_core, commit, environment, git, git_program, ready, reply, set_host,
    start_op,
};

const TOKEN: &str = "planted-0123456789";
const COMMIT: &str = "2A6E0C0F-6B1D-4C57-9E0B-2D7F5C0E9A11";
const STAGE: &str = "7C1B7F62-2F0E-4B57-8E0D-9A4B6D3C5E22";

struct Fixture {
    /// Removes it at the end.
    _folder: TempFolder,
    repo: PathBuf,
    journal: PathBuf,
}

impl Fixture {
    /// `main` has two commits, and the journal the one entry that says so.
    fn new(name: &str) -> Self {
        let folder = TempFolder::new(&format!("ops-{name}"));
        let repo = folder.0.join("repo");
        fs::create_dir(&repo).unwrap();
        git(&repo, &["init", "-q", "-b", "main"]);
        fs::write(repo.join("file"), "1\n").unwrap();
        let before = commit(&repo, "Add");
        fs::write(repo.join("file"), "2\n").unwrap();
        fs::write(repo.join("new"), "x\n").unwrap();
        let after = commit(&repo, "Edit");
        let fixture = Self {
            journal: folder.0.join("undo.json"),
            repo,
            _folder: folder,
        };
        let (before, after) = (fixture.snapshot(&before), fixture.snapshot(&after));
        // Such as the one of a merge: with the files.
        fixture.write_journal(&[entry(COMMIT, "commit", "carry", &before, &after)]);
        fixture
    }

    fn snapshot(&self, commit: &str) -> Value {
        let tree = git(&self.repo, &["rev-parse", &format!("{commit}^{{tree}}")]);
        let branch = "refs/heads/main";
        json!({"head": {"ref": branch, "commit": commit}, "refs": [{"name": branch, "oid": commit}],
            "index": tree})
    }

    fn write_journal(&self, undo: &[Value]) {
        let state = json!({"version": 1, "undo": undo, "redo": []});
        fs::write(&self.journal, state.to_string()).unwrap();
    }

    fn change_entry(&self, pointer: &str, value: Value) {
        let mut state: Value = serde_json::from_slice(&fs::read(&self.journal).unwrap()).unwrap();
        *state.pointer_mut(&format!("/undo/0/{pointer}")).unwrap() = value;
        fs::write(&self.journal, state.to_string()).unwrap();
    }

    /// A conflict in `file` with `side`.
    fn stop_merge(&self) {
        git(&self.repo, &["checkout", "-q", "-b", "side", "HEAD~1"]);
        fs::write(self.repo.join("file"), "side\n").unwrap();
        commit(&self.repo, "Side");
        git(&self.repo, &["checkout", "-q", "main"]);
        let merge = Command::new(git_program())
            .args(["merge", "-q", "side"])
            .current_dir(&self.repo)
            .env_clear()
            .envs(environment(&self.repo))
            .output();
        assert_eq!(merge.unwrap().status.code(), Some(1));
    }

    fn request(&self, name: &str, fields: &Value) -> Value {
        let mut git = ready(&self.repo);
        git["args"] = json!(["-c", format!("http.extraHeader=Authorization: {TOKEN}")]);
        git["env"]["HISTQ_GIT_TOKEN_0"] = TOKEN.into();
        let mut all = json!({
            "git": git,
            "journal": self.journal,
            "limits": {"file": null, "entry": null, "content_paths": null, "entries": 50},
            "rules": {"path": if cfg!(windows) { "windows" } else { "posix" }, "links": "inside",
                "directory_renames": true, "autostash_config": true, "listed_remotes": false,
                "protocol_from_user": true},
        });
        let fields = fields.as_object().unwrap().clone();
        all.as_object_mut().unwrap().extend(fields);
        json!({ name: all })
    }

    fn step(&self, direction: &str) -> Value {
        self.request("undo.step", &json!({"direction": direction}))
    }

    /// All that a step changes.
    fn everything(&self) -> (String, String, String, Vec<u8>, Vec<u8>) {
        let refs = ["for-each-ref", "--format=%(refname) %(objectname) %(HEAD)"];
        (
            git(&self.repo, &refs),
            git(&self.repo, &["ls-files", "-s"]),
            git(&self.repo, &["status", "--porcelain", "-uall"]),
            fs::read(self.repo.join("file")).unwrap(),
            fs::read(&self.journal).unwrap(),
        )
    }
}

fn entry(id: &str, kind: &str, mode: &str, before: &Value, after: &Value) -> Value {
    json!({"id": id, "kind": kind, "title": "Commit \"Edit\"", "date": "2026-12-29T10:11:12Z",
        "mode": mode, "before": before, "after": after})
}

/// The final event: its kind, its JSON and its bytes. No event has the token.
fn end(probe: &Probe) -> (i32, Value, Vec<u8>) {
    let (kind, json) = probe.end();
    let events = probe.events.lock().unwrap();
    for event in events.iter() {
        let bytes = String::from_utf8_lossy(&event.bytes);
        assert!(!event.json.contains(TOKEN) && !bytes.contains(TOKEN));
    }
    let json = serde_json::from_str(&json).unwrap_or_default();
    (kind, json, events.last().unwrap().bytes.clone())
}

fn run(request: &Value) -> (i32, Value, Vec<u8>) {
    run_with(request, &[])
}

fn run_with(request: &Value, bytes: &[u8]) -> (i32, Value, Vec<u8>) {
    let probe = Probe::default().leak();
    start_op(&request.to_string(), bytes, probe);
    end(probe)
}

/// The JSON of an op that ends well and gives no bytes.
fn done(request: &Value) -> Value {
    let (kind, json, bytes) = run(request);
    assert_eq!((kind, bytes.len()), (1, 0), "{json}");
    json
}

/// The error of an op that fails.
fn failure(request: &Value) -> Value {
    let (kind, json, bytes) = run(request);
    assert_eq!((kind, bytes.len()), (2, 0), "{json}");
    json
}

fn error(kind: &str, fields: &Value) -> Value {
    json!({"kind": kind, "fields": fields})
}

fn undo_failed(reason: &str, path: Option<&str>) -> Value {
    error("undo_failed", &json!({"reason": reason, "path": path}))
}

// MARK: - The state of a repository

#[test]
fn the_state_of_a_repository_is_told() {
    let fixture = Fixture::new("state");
    let request =
        |all: bool| fixture.request("repo_state.read", &json!({"conflicts": all, "labels": all}));
    let read = |all: bool| done(&request(all));
    assert_eq!(
        read(false),
        json!({"operation": null, "conflicted_paths": [], "labels": null})
    );
    let labels = json!({"a": "main", "b": "Incoming"});
    assert_eq!(read(true)["labels"], labels);
    fixture.stop_merge();
    let labels = json!({"a": "main", "b": "side"});
    assert_eq!(
        read(true),
        json!({"operation": "merge", "conflicted_paths": ["file"], "labels": labels})
    );
    // What nobody asks for costs no git.
    let mut operation = request(false);
    operation["repo_state.read"]["git"]["report_finish"] = true.into();
    let probe = Probe::default().leak();
    start_op(&operation.to_string(), &[], probe);
    assert_eq!(
        end(probe).1,
        json!({"operation": "merge", "conflicted_paths": [], "labels": null})
    );
    let events = probe.events.lock().unwrap();
    let finished = |event: &&host::Event| event.json.starts_with(r#"{"finished":"#);
    assert_eq!(events.iter().filter(finished).count(), 1);
    // The name that the journal has for it.
    git(&fixture.repo, &["reset", "-q", "--hard"]);
    let head = git(&fixture.repo, &["rev-parse", "side"]);
    fs::write(fixture.repo.join(".git/CHERRY_PICK_HEAD"), head).unwrap();
    assert_eq!(read(false)["operation"], "cherryPick");
}

#[test]
fn an_ancestor_is_told_from_other_commits() {
    let fixture = Fixture::new("ancestor");
    let before = fixture.everything();
    let request = |ancestor: &str, descendant: &str| {
        let fields = json!({"ancestor": ancestor, "descendant": descendant});
        fixture.request("ops.is_ancestor", &fields)
    };
    for (ancestor, descendant, is_ancestor) in [
        ("HEAD~1", "main", true),
        ("main", "HEAD", true),
        ("main", "HEAD~1", false),
    ] {
        let answer = done(&request(ancestor, descendant));
        assert_eq!(answer, json!({"is_ancestor": is_ancestor}));
    }
    let unknown = failure(&request("nothing", "main"));
    assert_eq!(unknown["kind"], "git_failed");
    assert_eq!(unknown["fields"]["exit_code"], 128);
    assert_eq!(fixture.everything(), before);
}

// MARK: - Operations

/// Of each op a request that is right, with the ops before it done, and its message.
fn operations(head: &str) -> Vec<(&'static str, Value, String)> {
    let default = "default";
    let mut rows = vec![
        ("ops.stage", json!({"paths": ["a file"]})),
        ("ops.unstage", json!({"paths": ["a file"]})),
        ("ops.stage", json!({"paths": null})),
        ("ops.unstage", json!({"paths": null})),
        (
            "ops.edit_message",
            json!({"commit": head, "signing": default}),
        ),
        ("ops.stage", json!({"paths": null})),
        ("ops.commit", json!({"signing": "no_sign"})),
        (
            "ops.amend",
            json!({"has_message": false, "signing": default}),
        ),
        (
            "ops.amend",
            json!({"has_message": true, "signing": default}),
        ),
        (
            "ops.create_branch",
            json!({"name": "topic", "from": "HEAD~1", "checkout": false}),
        ),
        (
            "ops.create_branch",
            json!({"name": "new", "from": "topic", "checkout": true}),
        ),
    ];
    let targets = [
        json!({"branch": "main"}),
        json!({"tracking": {"branch": "main", "name": "local"}}),
        json!({"commit": "topic"}),
    ];
    let checkouts = targets.into_iter().zip(["none", "carry", "stash"]);
    rows.extend(checkouts.map(|(target, autostash)| {
        let fields = json!({"target": target, "autostash": autostash});
        ("ops.checkout", fields)
    }));
    rows.extend([
        (
            "ops.checkout_files",
            json!({"paths": ["file"], "revision": "main"}),
        ),
        (
            "ops.rename_branch",
            json!({"name": "topic", "new_name": "other"}),
        ),
        ("ops.delete_branch", json!({"name": "other", "force": true})),
        (
            "ops.create_tag",
            json!({"name": "v1", "at": "main", "has_message": false}),
        ),
        (
            "ops.create_tag",
            json!({"name": "v2", "at": "main", "has_message": true}),
        ),
        ("ops.delete_tag", json!({"name": "v1"})),
    ]);
    let with_message = |(number, (name, fields))| {
        let message = format!("Subject {TOKEN}\n\nBody {number}\n");
        (name, fields, message)
    };
    rows.into_iter().enumerate().map(with_message).collect()
}

/// The same for what moves the branch, and for remotes. `other` has a commit that `main` does not have, and `back` is
/// behind `main`.
fn history_operations() -> Vec<(&'static str, Value)> {
    let main = "refs/heads/main";
    let url = format!("https://ada:{TOKEN}@histq.invalid/a");
    let merge = |mode: Option<&str>, head: Option<&str>| {
        let fields = json!({"revision": "other", "mode": mode, "expected_head": head});
        ("ops.merge", fields)
    };
    let reset = |mode: &str, head: Option<&str>| {
        let fields = json!({"revision": "HEAD~1", "mode": mode, "expected_head": head});
        ("ops.reset", fields)
    };
    vec![
        (
            "ops.fast_forward",
            json!({"branch": "back", "source": main}),
        ),
        merge(Some("no_fast_forward"), Some(main)),
        reset("hard", Some(main)),
        merge(Some("fast_forward"), None),
        reset("hard", None),
        merge(None, None),
        merge(Some("fast_forward_only"), None),
        reset("hard", None),
        (
            "ops.cherry_pick",
            json!({"commits": ["other~1"], "mainline": null}),
        ),
        ("ops.revert", json!({"commit": "HEAD", "mainline": null})),
        reset("soft", None),
        ("ops.rebase", json!({"onto": "other", "autostash": true})),
        reset("hard", None),
        ("ops.rebase", json!({"onto": "other", "autostash": false})),
        reset("mixed", None),
        ("remote.add", json!({"name": "origin", "url": url})),
        ("remote.set_url", json!({"name": "origin", "url": url})),
        ("remote.rename", json!({"name": "origin", "new_name": "up"})),
        (
            "ops.set_upstream",
            json!({"branch": "back", "upstream": "main"}),
        ),
        ("remote.remove", json!({"name": "up"})),
    ]
}

#[test]
fn the_branch_is_moved_as_the_request_says() {
    let fixture = Fixture::new("history");
    fixture.write_journal(&[]);
    let now = |args: &[&str]| git(&fixture.repo, args);
    now(&["branch", "back", "HEAD~1"]);
    now(&["checkout", "-q", "-b", "other", "HEAD~1"]);
    fs::write(fixture.repo.join("first"), "x\n").unwrap();
    commit(&fixture.repo, "First");
    fs::write(fixture.repo.join("second"), "x\n").unwrap();
    commit(&fixture.repo, "Second");
    now(&["checkout", "-q", "main"]);
    for (name, fields) in history_operations() {
        let request = fixture.request(name, &fields);
        assert_eq!(done(&request), json!({}), "{name} {fields}");
    }
    assert_eq!(now(&["remote"]), "");
    assert_eq!(
        now(&["rev-parse", "--abbrev-ref", "back@{upstream}"]),
        "main"
    );

    // A conflict is an error, and the way on or back is another request.
    now(&["reset", "-q", "--hard", "back"]);
    now(&["clean", "-q", "-f"]);
    fixture.stop_merge();
    let step = |operation: Option<&str>, step: &str| {
        let fields = json!({"operation": operation, "step": step});
        fixture.request("ops.sequencer", &fields)
    };
    assert_eq!(done(&step(Some("merge"), "abort")), json!({}));
    let merge = json!({"revision": "side", "mode": null, "expected_head": null});
    let conflict = failure(&fixture.request("ops.merge", &merge));
    assert_eq!(conflict["kind"], "git_failed");
    assert_eq!(conflict["fields"]["class"], "conflict");
    let state = failure(&step(None, "continue"));
    assert_eq!(state, error("no_operation", &json!({})));
    let state = failure(&step(Some("merge"), "skip"));
    let what = json!({"value": "git merge --skip"});
    assert_eq!(state, error("unsupported", &what));
    let what = "stashing your changes first while a merge is in progress";
    let what = error("unsupported", &json!({"value": what}));
    let checkout = json!({"target": {"branch": "back"}, "autostash": "stash"});
    assert_eq!(failure(&fixture.request("ops.checkout", &checkout)), what);
    let rebase = json!({"onto": "back", "autostash": true});
    assert_eq!(failure(&fixture.request("ops.rebase", &rebase)), what);
    fs::write(fixture.repo.join("file"), "both\n").unwrap();
    now(&["add", "-A"]);
    assert_eq!(done(&step(Some("merge"), "continue")), json!({}));

    // `file` is changed in both.
    now(&["checkout", "-q", "-b", "topic", "side"]);
    fs::write(fixture.repo.join("first"), "local\n").unwrap();
    now(&["add", "-A"]);
    let fields = json!({"onto": "back", "autostash": true});
    let refused = failure(&fixture.request("ops.rebase", &fields));
    let fields = json!({"paths": ["file"], "local_changes": false});
    assert_eq!(refused, error("rebase_would_conflict", &fields));

    let state: Value = serde_json::from_slice(&fs::read(&fixture.journal).unwrap()).unwrap();
    let entries = state["undo"].as_array().unwrap().iter();
    let titles: Vec<_> = entries
        .map(|entry| entry["title"].as_str().unwrap())
        .collect();
    // One that changed nothing is not there.
    let expected = [
        "Merge other",
        "Reset to HEAD~1",
        "Merge other",
        "Reset to HEAD~1",
        "Merge other",
        "Reset to HEAD~1",
        "Cherry-pick other~1",
        "Revert HEAD",
        "Reset to HEAD~1",
        "Rebase onto other",
        "Reset to HEAD~1",
        "Reset to HEAD~1",
        "Merge side",
    ];
    assert_eq!(titles, expected);
}

/// The same for stashes, patches and interactive rebases. `id` is the hash of the stash and of the commits.
fn other_operations(id: &str, folder: &str) -> Vec<(&'static str, Value)> {
    let row = json!({"commit": id, "action": "reword", "new_message": "New"});
    vec![
        (
            "ops.stash_push",
            json!({"message": "Later", "paths": ["file"]}),
        ),
        ("ops.stash_push", json!({"message": null, "paths": null})),
        ("ops.stash_apply", json!({"hash": id, "pop": false})),
        ("ops.stash_drop", json!({"hash": id})),
        (
            "ops.stash_restore_file",
            json!({"hash": id, "path": "file", "untracked": false}),
        ),
        ("ops.apply_patch", json!({})),
        ("ops.apply_mail", json!({"count": 1})),
        ("rebase.todo", json!({"commits": {"from": id}})),
        ("rebase.todo", json!({"commits": {"squash": [id, id]}})),
        (
            "rebase.todo",
            json!({"commits": {"onto": {"commit": id, "name": "main"}}}),
        ),
        (
            "ops.rebase_todo",
            json!({"base": null, "title": "T", "folder": folder, "rows": [row]}),
        ),
    ]
}

/// The message has a token as well: nobody may be told what is in it, also not when a git starts or ends.
#[test]
fn each_operation_is_done_and_recorded() {
    set_host();
    let fixture = Fixture::new("all");
    fixture.write_journal(&[]);
    fs::write(fixture.repo.join("a file"), "x\n").unwrap();
    let head = git(&fixture.repo, &["rev-parse", "HEAD"]);
    for (name, fields, message) in operations(&head) {
        let mut request = fixture.request(name, &fields);
        for report in ["report_start", "report_finish"] {
            request[name]["git"][report] = true.into();
        }
        let on_request = |request, _, json: &str| {
            assert!(!json.contains(TOKEN));
            reply(request, 0, "{}");
        };
        let probe = Probe {
            on_request: Some(Box::new(on_request)),
            ..Probe::default()
        };
        let probe = probe.leak();
        start_op(&request.to_string(), message.as_bytes(), probe);
        assert_eq!(end(probe), (1, json!({}), vec![]), "{name} {fields}");
    }
    let state = state(&fs::read(&fixture.journal).unwrap());
    let entries = state["undo"].as_array().unwrap().iter();
    let titles: Vec<_> = entries
        .map(|entry| entry["title"].as_str().unwrap().replace(TOKEN, "x"))
        .collect();
    let expected = [
        "Stage changes",
        "Unstage changes",
        "Stage all changes",
        "Unstage all changes",
        "Edit message of \"Subject x\"",
        "Stage all changes",
        "Commit \"Subject x\"",
        // The one with the old message made the same commit again.
        "Amend last commit",
        "Create branch topic",
        "Create branch new",
        "Checkout main",
        "Checkout local",
        "Checkout topic",
        "Rename branch topic to other",
        "Delete branch other",
        "Create tag v1",
        "Create tag v2",
        "Delete tag v1",
    ];
    assert_eq!(titles, expected);
    let now = |args: &[&str]| git(&fixture.repo, args);
    let subject = format!("Subject {TOKEN}");
    let subjects = format!("{subject}\n{subject}\nAdd");
    assert_eq!(now(&["log", "--format=%s", "main"]), subjects);
    let of_tag = ["tag", "--list", "--format=%(contents:subject)", "v*"];
    assert_eq!(now(&of_tag), subject);
    let branches = ["for-each-ref", "--format=%(refname:short)", "refs/heads"];
    assert_eq!(now(&branches), "local\nmain\nnew");
}

#[test]
fn stashes_and_patches_are_applied() {
    let fixture = Fixture::new("stashes");
    fixture.write_journal(&[]);
    let now = |args: &[&str]| git(&fixture.repo, args);
    let ask = |name: &str, fields: Value| done(&fixture.request(name, &fields));
    fs::write(fixture.repo.join("file"), "3\n").unwrap();
    let message = json!({"message": "Later", "paths": ["file"]});
    assert_eq!(ask("ops.stash_push", message), json!({}));
    let hash = now(&["rev-parse", "refs/stash"]);
    assert_eq!(now(&["stash", "list", "--format=%gs"]), "On main: Later");
    let fields = json!({"hash": hash, "path": "file", "untracked": false});
    assert_eq!(ask("ops.stash_restore_file", fields), json!({}));
    assert_eq!(now(&["status", "--porcelain"]), " M file");
    now(&["checkout", "-q", "."]);
    let applied = json!({"applied": true, "undoable": true});
    let fields = json!({"hash": hash, "pop": false});
    assert_eq!(ask("ops.stash_apply", fields.clone()), applied);
    now(&["commit", "-q", "-a", "-m", "Mine"]);
    let patch = now(&["format-patch", "--stdout", "-1"]);
    now(&["reset", "-q", "--hard", "HEAD~1"]);
    fs::write(fixture.repo.join("file"), "4\n").unwrap();
    now(&["commit", "-q", "-a", "-m", "Other"]);
    let conflicts = json!({"applied": false, "undoable": false});
    assert_eq!(ask("ops.stash_apply", fields), conflicts);
    now(&["reset", "-q", "--hard"]);
    assert_eq!(ask("ops.stash_drop", json!({"hash": hash})), json!({}));
    let gone = fixture.request("ops.stash_drop", &json!({"hash": hash}));
    let expected = error("stash_not_found", &json!({"hash": hash}));
    assert_eq!(failure(&gone), expected);

    // From 2 to 3, and `Other` has a 4.
    let outcome = |request: &Value| run_with(request, patch.as_bytes());
    let request = fixture.request("ops.apply_patch", &json!({}));
    let replies = [("HEAD~1", "applied"), ("HEAD", "conflicts")];
    for (revision, expected) in replies {
        now(&["checkout", "-q", "-f", "--detach", revision]);
        let expected = json!({"outcome": expected});
        assert_eq!(outcome(&request), (1, expected, vec![]));
        now(&["reset", "-q", "--hard"]);
        now(&["checkout", "-q", "main"]);
    }
    now(&["checkout", "-q", "HEAD~1"]);
    let request = fixture.request("ops.apply_mail", &json!({"count": 1}));
    assert_eq!(outcome(&request), (1, json!({}), vec![]));
    assert_eq!(now(&["log", "-1", "--format=%s"]), "Mine");
    for (bytes, kind) in [
        (&b"x"[..], "no_diff"),
        (b"diff --git a/x b/x\0", "not_text"),
    ] {
        let (code, json, _) = run_with(&request, bytes);
        assert_eq!((code, json), (2, error(kind, &json!({}))));
    }
}

#[test]
fn an_interactive_rebase_goes_through() {
    let fixture = Fixture::new("rows");
    fixture.write_journal(&[]);
    let now = |args: &[&str]| git(&fixture.repo, args);
    fs::write(fixture.repo.join("third"), "x\n").unwrap();
    commit(&fixture.repo, "Third");
    let [first, second, third] =
        ["HEAD~2", "HEAD~1", "HEAD"].map(|revision| now(&["rev-parse", revision]));
    let ask = |commits: Value| {
        let fields = json!({ "commits": commits });
        fixture.request("rebase.todo", &fields)
    };
    let row = |commit: &str, subject: &str, action: &str, new: Option<&str>| {
        json!({"commit": commit, "subject": subject, "message": format!("{subject}\n"),
            "action": action, "new_message": new})
    };
    let squash = json!({
        "base": first,
        "title": "Squash 2 commits",
        "rows": [row(&second, "Edit", "pick", Some("Edit\n\nThird")),
            row(&third, "Third", "squash", None)],
    });
    assert_eq!(done(&ask(json!({"squash": [third, second]}))), squash);
    let all = done(&ask(json!({"from": first})));
    assert_eq!(
        (&all["base"], &all["title"]),
        (&json!(null), &json!("Interactive rebase"))
    );
    let onto = |id: &str| json!({"onto": {"commit": id, "name": "topic"}});
    let onto_first = done(&ask(onto(&first)));
    assert_eq!(onto_first["title"], "Interactive rebase onto topic");
    let refused = |reason: &str, value: Option<&str>| {
        error("invalid_todo", &json!({"reason": reason, "value": value}))
    };
    let result = failure(&ask(onto(&third)));
    assert_eq!(result, refused("nothing_to_replay", Some("topic")));
    let result = failure(&ask(json!({"squash": [third]})));
    assert_eq!(result, refused("selection_too_small", None));

    let folder = fixture.journal.with_file_name("rows");
    fs::create_dir(&folder).unwrap();
    let run_rows = |actions: [&str; 2], folder: &std::path::Path| {
        let steps = [&second, &third].into_iter().zip(actions);
        let steps = steps.map(|(commit, action)| {
            let message = (action == "reword").then_some(TOKEN);
            json!({"commit": commit, "action": action, "new_message": message})
        });
        let fields = json!({"base": first, "title": "Rows", "folder": folder,
            "rows": steps.collect::<Vec<_>>()});
        fixture.request("ops.rebase_todo", &fields)
    };
    let request = run_rows(["pick", "pick"], std::path::Path::new("rows"));
    let expected = error("invalid_message", &json!({"field": "folder"}));
    assert_eq!(failure(&request), expected);
    let request = run_rows(["fixup", "pick"], &folder);
    assert_eq!(
        failure(&request),
        refused("nothing_to_fold_into", Some(&second))
    );
    fs::write(fixture.repo.join("file"), "local\n").unwrap();
    let result = done(&run_rows(["edit", "drop"], &folder));
    assert_eq!(result, json!({"outcome": "autostash_pending"}));
    now(&["rebase", "--abort"]);
    fs::remove_dir_all(&folder).unwrap();
    fs::create_dir(&folder).unwrap();
    let result = done(&run_rows(["reword", "drop"], &folder));
    assert_eq!(result, json!({"outcome": "done"}));
    assert_eq!(now(&["log", "-1", "--format=%s"]), TOKEN);
    assert_eq!(fs::read(fixture.repo.join("file")).unwrap(), b"local\n");
}

/// The same for files and worktrees. `file` is in conflict, and `new` is where a worktree can be.
fn file_operations(new: &str) -> Vec<(&'static str, Value)> {
    vec![
        ("ops.resolve", json!({"path": "file", "delete": false})),
        ("ops.merge_tool", json!({"path": "file", "tool": "own"})),
        ("ops.ignore", json!({"pattern": "/a", "file": "gitignore"})),
        (
            "ops.ignore",
            json!({"pattern": "/b", "file": "info_exclude"}),
        ),
        ("ops.optimize", json!({})),
        (
            "worktree.add",
            json!({"path": new, "source": {"branch": "main"}, "new_branch": "topic"}),
        ),
        ("worktree.remove", json!({"path": new, "force": false})),
        ("worktree.prune", json!({})),
    ]
}

#[test]
fn files_and_worktrees_are_changed_as_the_request_says() {
    let fixture = Fixture::new("files");
    fixture.stop_merge();
    let now = |args: &[&str]| git(&fixture.repo, args);
    now(&["config", "mergetool.own.cmd", "cp \"$REMOTE\" \"$MERGED\""]);
    now(&["config", "mergetool.own.trustExitCode", "true"]);
    let folder = fs::canonicalize(fixture.repo.parent().unwrap()).unwrap();
    let folder = folder
        .to_str()
        .unwrap()
        .trim_start_matches(r"\\?\")
        .to_owned();
    let new = PathBuf::from(folder).join("new worktree");
    let new = new.to_str().unwrap();
    let read = |path: &str| fs::read(fixture.repo.join(path)).unwrap();
    let journaled = || {
        let state = state(&fs::read(&fixture.journal).unwrap());
        state["resolves"]["undo"].as_array().map_or(0, Vec::len)
    };
    let content = b"\0a\r\n";
    for (name, fields) in file_operations(new) {
        let bytes = if name == "ops.resolve" {
            &content[..]
        } else {
            b""
        };
        let reply = run_with(&fixture.request(name, &fields), bytes);
        assert_eq!(reply, (1, json!({}), vec![]), "{name} {fields}");
        match (name, fields["file"].as_str()) {
            ("ops.resolve", _) => {
                assert_eq!((&read("file")[..], journaled()), (&content[..], 1));
                assert_eq!(now(&["ls-files", "-u"]), "");
                now(&["checkout", "-q", "-m", "file"]);
            }
            ("ops.merge_tool", _) => assert_eq!(read("file"), b"side\n"),
            (_, Some("gitignore")) => assert_eq!(read(".gitignore"), b"/a\n"),
            (_, Some("info_exclude")) => assert!(read(".git/info/exclude").ends_with(b"/b\n")),
            ("worktree.add", _) => {
                assert_eq!(git(new.as_ref(), &["branch", "--show-current"]), "topic")
            }
            ("worktree.remove", _) => assert!(!fs::exists(new).unwrap()),
            _ => {}
        }
    }

    // No bytes are an empty file, and no file has its own word.
    let ask = |delete: bool, bytes: &[u8]| {
        let fields = json!({"path": "file", "delete": delete});
        run_with(&fixture.request("ops.resolve", &fields), bytes)
    };
    assert_eq!(ask(false, b""), (1, json!({}), vec![]));
    assert_eq!(read("file"), b"");
    let refused = error("invalid_message", &json!({"field": "delete"}));
    assert_eq!(ask(true, b"x"), (2, refused, vec![]));
    assert_eq!(read("file"), b"");
    assert_eq!(ask(true, b""), (1, json!({}), vec![]));
    assert!(!fixture.repo.join("file").exists());
}

#[test]
fn a_file_or_a_worktree_that_is_refused_says_why() {
    let fixture = Fixture::new("files-why");
    let before = fixture.everything();
    let listed = git(&fixture.repo, &["worktree", "list", "--porcelain"]);
    let main = listed
        .lines()
        .next()
        .unwrap()
        .strip_prefix("worktree ")
        .unwrap();
    let main = if cfg!(windows) {
        main.replace('/', r"\")
    } else {
        main.into()
    };
    let with_path = |kind: &str, path: &str| error(kind, &json!({"path": path}));
    let invalid =
        |what: &str, value: &str| error("invalid_name", &json!({"what": what, "value": value}));
    let unsupported = |value: &str| error("unsupported", &json!({"value": value}));
    let add =
        |path: &str, source: Value| json!({"path": path, "source": source, "new_branch": null});
    for (name, fields, expected) in [
        (
            "ops.resolve",
            json!({"path": "../x", "delete": true}),
            with_path("unsafe_path", "../x"),
        ),
        (
            "ops.merge_tool",
            json!({"path": "file", "tool": "-x"}),
            unsupported("the merge tool name \"-x\""),
        ),
        (
            "ops.ignore",
            json!({"pattern": "", "file": "gitignore"}),
            unsupported("an ignore pattern that is empty or has a line break"),
        ),
        (
            "worktree.add",
            add("wt", json!({"branch": "main"})),
            invalid("worktree_path", "wt"),
        ),
        (
            "worktree.add",
            add("wt", json!({"commit": "HEAD"})),
            invalid("object_id", "HEAD"),
        ),
        (
            "worktree.remove",
            json!({"path": "wt", "force": true}),
            with_path("not_a_worktree", "wt"),
        ),
        (
            "worktree.remove",
            json!({"path": main, "force": true}),
            with_path("main_worktree", &main),
        ),
    ] {
        assert_eq!(failure(&fixture.request(name, &fields)), expected, "{name}");
    }
    assert_eq!(fixture.everything(), before);
}

#[test]
fn files_are_written_and_checked_without_git() {
    let fixture = Fixture::new("files-calls");
    fixture.stop_merge();
    let index = git(&fixture.repo, &["ls-files", "-s"]);
    let request = fixture.request("ops.write_conflict", &json!({}));
    let rules = &request["ops.write_conflict"]["rules"];
    let host = &rules["path"];
    let write = json!({"cwd": fixture.repo, "path": "file", "rules": rules});
    let call = |request: &Value, bytes: &[u8]| {
        let (code, json, _) = call_core(request, bytes);
        (code, serde_json::from_str::<Value>(&json).unwrap())
    };
    assert_eq!(
        call(&json!({"ops.write_conflict": write}), b"\0x"),
        (0, json!({}))
    );
    assert_eq!(fs::read(fixture.repo.join("file")).unwrap(), b"\0x");
    assert_eq!(git(&fixture.repo, &["ls-files", "-s"]), index);
    let mut below = write.clone();
    below["path"] = "../x".into();
    let refused = error("unsafe_path", &json!({"path": "../x"}));
    assert_eq!(
        call(&json!({"ops.write_conflict": below}), b"x"),
        (1, refused)
    );

    for (ignored, pattern) in [
        (json!({"file": "#a "}), r"/\#a\ "),
        (json!({"extension": "log"}), "*.log"),
        (json!({"folder": "a/b"}), "/a/b/"),
    ] {
        let request = json!({"ops.ignore_pattern": ignored});
        assert_eq!(call(&request, b""), (0, json!({"pattern": pattern})));
    }
    for (path, rules, valid) in [
        ("/work/wt", "posix", true),
        ("/work/wt", "windows", false),
        (r"C:\work\wt", "windows", true),
    ] {
        let fields = json!({"kind": "worktree", "path": path, "rules": rules});
        let request = json!({"ops.check_path": fields});
        assert_eq!(call(&request, b""), (0, json!({"valid": valid})));
    }
    for (name, field, kind, value, rules, valid) in [
        (
            "ops.check_path",
            "path",
            "submodule",
            "libs/a",
            "posix",
            true,
        ),
        (
            "ops.check_path",
            "path",
            "submodule",
            "../a",
            "posix",
            false,
        ),
        ("ops.check_path", "path", "submodule", "a\\b", "posix", true),
        (
            "ops.check_path",
            "path",
            "submodule",
            "a\\b",
            "windows",
            false,
        ),
        ("ops.check_url", "url", "submodule", "../a", "posix", true),
        ("ops.check_url", "url", "submodule", "/a", "posix", false),
        ("ops.check_url", "url", "submodule", "c:a", "posix", true),
        ("ops.check_url", "url", "submodule", "c:a", "windows", false),
        ("ops.check_url", "url", "remote", "/a", "posix", true),
        ("ops.check_url", "url", "remote", "-a", "posix", false),
    ] {
        let request = json!({ name: {"kind": kind, field: value, "rules": rules} });
        let reply = (0, json!({"valid": valid}));
        assert_eq!(call(&request, b""), reply, "{request}");
    }

    // What another version of a host could send.
    let check = json!({"kind": "worktree", "path": "/a", "rules": host});
    let check_url = json!({"kind": "submodule", "url": "./a", "rules": host});
    for (name, fields) in [
        ("ops.write_conflict", write),
        ("ops.check_path", check),
        ("ops.check_url", check_url),
    ] {
        let fails = |fields: &Value| {
            let (code, json) = call(&json!({ name: fields }), b"");
            assert_eq!(
                (code, &json["kind"]),
                (1, &json!("invalid_message")),
                "{fields}"
            );
        };
        let mut other = fields.clone();
        other["other"] = json!(1);
        fails(&other);
        for field in fields.as_object().unwrap().keys() {
            let mut fields = fields.clone();
            fields.as_object_mut().unwrap().remove(field);
            fails(&fields);
        }
    }
    for ignored in [
        json!({}),
        json!({"path": "a"}),
        json!({"file": "a", "folder": "a"}),
    ] {
        let (code, _) = call(&json!({"ops.ignore_pattern": ignored}), b"");
        assert_eq!(code, 1);
    }
}

/// Each says why, and a message that nobody can use is not in it.
#[test]
fn an_operation_that_is_refused_says_why() {
    let fixture = Fixture::new("why");
    let before = fixture.everything();
    let head = git(&fixture.repo, &["rev-parse", "HEAD"]);
    let invalid = |what: &str, value: &str| {
        let fields = json!({"what": what, "value": value});
        error("invalid_name", &fields)
    };
    let unsupported = |value: &str| error("unsupported", &json!({"value": value}));
    let no_paths = error("no_paths", &json!({}));
    let default = "default";
    let rows = [
        ("ops.stage", json!({"paths": []}), no_paths.clone()),
        ("ops.unstage", json!({"paths": []}), no_paths.clone()),
        (
            "ops.checkout_files",
            json!({"paths": [], "revision": "HEAD"}),
            no_paths,
        ),
        (
            "ops.checkout_files",
            json!({"paths": ["file"], "revision": "@{-1}"}),
            unsupported("@{-1}"),
        ),
        (
            "ops.edit_message",
            json!({"commit": "HEAD", "signing": default}),
            invalid("object_id", "HEAD"),
        ),
        (
            "ops.edit_message",
            json!({"commit": head, "signing": default}),
            unsupported("an empty commit message"),
        ),
        (
            "ops.checkout",
            json!({"target": {"branch": "-"}, "autostash": "none"}),
            invalid("branch", "-"),
        ),
        (
            "ops.create_branch",
            json!({"name": "a b", "from": "main", "checkout": false}),
            invalid("branch", "a b"),
        ),
        (
            "ops.rename_branch",
            json!({"name": "main", "new_name": "HEAD"}),
            invalid("branch", "HEAD"),
        ),
        (
            "ops.delete_branch",
            json!({"name": "-D", "force": false}),
            invalid("branch", "-D"),
        ),
        (
            "ops.create_tag",
            json!({"name": "-d", "at": "main", "has_message": false}),
            invalid("tag", "-d"),
        ),
        (
            "ops.delete_tag",
            json!({"name": "a..b"}),
            invalid("tag", "a..b"),
        ),
        (
            "ops.merge",
            json!({"revision": "HEAD", "mode": null, "expected_head": "refs/heads/old"}),
            error("head_moved", &json!({"expected": "refs/heads/old"})),
        ),
        (
            "ops.reset",
            json!({"revision": "HEAD", "mode": "hard", "expected_head": "HEAD"}),
            error("head_moved", &json!({"expected": "HEAD"})),
        ),
        (
            "ops.fast_forward",
            json!({"branch": "main", "source": "main"}),
            invalid("branch", "main"),
        ),
        (
            "ops.cherry_pick",
            json!({"commits": [], "mainline": null}),
            unsupported("cherry-pick without commits"),
        ),
        (
            "ops.cherry_pick",
            json!({"commits": ["HEAD"], "mainline": 0}),
            invalid("mainline", "0"),
        ),
        (
            "ops.revert",
            json!({"commit": "HEAD", "mainline": -1}),
            invalid("mainline", "-1"),
        ),
        (
            "ops.set_upstream",
            json!({"branch": "-u", "upstream": "main"}),
            invalid("branch", "-u"),
        ),
        (
            "remote.add",
            json!({"name": "-f", "url": "x"}),
            invalid("remote", "-f"),
        ),
        (
            "remote.rename",
            json!({"name": "a", "new_name": "a b"}),
            invalid("remote", "a b"),
        ),
        (
            "remote.set_url",
            json!({"name": "a", "url": format!("https://ada:{TOKEN}@histq.invalid/\n")}),
            invalid("remote_url", "https://histq.invalid/\n"),
        ),
    ];
    for (name, fields, expected) in rows {
        assert_eq!(failure(&fixture.request(name, &fields)), expected, "{name}");
    }
    // Nothing is staged. Git knows the message then, and no error may have it.
    let commit = fixture.request("ops.commit", &json!({"signing": default}));
    let (kind, json, _) = run_with(&commit, TOKEN.as_bytes());
    assert_eq!((kind, &json["kind"]), (2, &json!("git_failed")));
    assert_eq!(json["fields"]["exit_code"], 1);
    assert_eq!(fixture.everything(), before);

    // The changes do not fit, so they stay where the error says.
    git(&fixture.repo, &["branch", "old", "HEAD~1"]);
    fs::write(fixture.repo.join("file"), "local\n").unwrap();
    let fields = json!({"target": {"branch": "old"}, "autostash": "stash"});
    let kept = failure(&fixture.request("ops.checkout", &fields));
    let stash = git(&fixture.repo, &["rev-parse", "refs/stash"]);
    assert_eq!(kept, error("autostash_kept", &json!({"hash": stash})));
}

/// One that git would read as another must not come from a caller of another version.
#[test]
fn an_operation_with_something_else_is_refused() {
    let fixture = Fixture::new("invalid-ops");
    let before = fixture.everything();
    let refused = |request: &Value| {
        let error = failure(request);
        assert_eq!(error["kind"], "invalid_message", "{request} {error}");
    };
    let mut rows = operations(&"0".repeat(40));
    let name = json!({"kind": "branch", "name": "a"});
    rows.push(("ops.check_name", name, String::new()));
    let ancestry = json!({"ancestor": "main", "descendant": "main"});
    rows.push(("ops.is_ancestor", ancestry, String::new()));
    let sequencer = json!({"operation": "cherryPick", "step": "abort"});
    let history = history_operations().into_iter();
    let history = history.chain([("ops.sequencer", sequencer)]);
    let id = "0".repeat(40);
    let folder = fixture.journal.with_file_name("rows");
    let others = other_operations(&id, folder.to_str().unwrap());
    let history = history.chain(others).chain(file_operations("/new"));
    let history = history.chain(submodule_operations());
    let discards = discards();
    let history = history.chain(discards.map(|(name, fields, ..)| (name, fields)));
    rows.extend(history.map(|(name, fields)| (name, fields, String::new())));
    for (name, fields, _) in rows {
        let with = |field: &str, value: Value| {
            let mut fields = fields.clone();
            fields[field] = value;
            fixture.request(name, &fields)
        };
        refused(&with("other", json!(1)));
        for field in fields.as_object().unwrap().keys() {
            // Only these take a number.
            let is_number = ["mainline", "count"].contains(&&**field);
            refused(&with(field, if is_number { json!("1") } else { json!(1) }));
            let mut request = fixture.request(name, &fields);
            let all = request[name].as_object_mut().unwrap();
            all.remove(field).unwrap();
            refused(&request);
        }
    }
    let with_row = |row: Value| {
        let fields = json!({"base": null, "title": "T", "folder": folder, "rows": [row]});
        ("ops.rebase_todo", fields)
    };
    for (name, fields) in [
        ("ops.commit", json!({"signing": "yes"})),
        (
            "ops.checkout",
            json!({"target": {"branch": "a"}, "autostash": "yes"}),
        ),
        (
            "ops.checkout",
            json!({"target": {"tag": "a"}, "autostash": "none"}),
        ),
        (
            "ops.checkout",
            json!({"target": {"branch": "a", "commit": "b"}, "autostash": "none"}),
        ),
        (
            "ops.checkout",
            json!({"target": {"tracking": {"branch": "a", "name": "b", "other": 1}},
                "autostash": "none"}),
        ),
        ("ops.check_name", json!({"kind": "object_id", "name": "a"})),
        (
            "ops.reset",
            json!({"revision": "HEAD", "mode": "keep", "expected_head": null}),
        ),
        (
            "ops.sequencer",
            json!({"operation": "cherry_pick", "step": "abort"}),
        ),
        (
            "ops.sequencer",
            json!({"operation": "merge", "step": "quit"}),
        ),
        ("ops.apply_mail", json!({"count": -1})),
        ("ops.ignore", json!({"pattern": "a", "file": "exclude"})),
        (
            "worktree.add",
            json!({"path": "/a", "source": {"tag": "v1"}, "new_branch": null}),
        ),
        ("rebase.todo", json!({"commits": {"root": id}})),
        ("rebase.todo", json!({"commits": {"onto": {"commit": id}}})),
        with_row(json!({"commit": id, "action": "exec", "new_message": null})),
        with_row(json!({"commit": id, "action": "pick"})),
        with_row(json!({"commit": id, "action": "pick", "new_message": null, "other": 1})),
        ("ops.other", json!({})),
    ] {
        refused(&fixture.request(name, &fields));
    }
    assert_eq!(fixture.everything(), before);
}

// MARK: - Remotes that are asked

impl Fixture {
    /// The `NETWORK` of the header, with an account that is on no remote here.
    fn network(&self) -> Value {
        let env = environment(&self.repo);
        json!({
            "env": env, "base": env, "profile": null,
            "credentials": [{"kind": "github", "host": "git.histq.invalid", "username": "ada", "token": TOKEN}],
            "platform": {
                "hooks_off": if cfg!(windows) { "NUL" } else { "/dev/null" }, "ssh_program": "ssh",
                "ask_pass": "/usr/bin/false", "unc_rules": "posix", "path_rules": "posix",
                "ignore_env_case": cfg!(windows), "clone_protocols": null,
                "root_folder": if cfg!(windows) { r"C:\" } else { "/" }, "git_folder": null,
            },
            "timeout_ms": 600_000,
            "hooks_folder": self.journal.with_file_name("hooks"),
        })
    }
}

/// Of each op that goes to a remote a request that is right, with the ops before it done, and its reply. The remote is
/// a path. `id` is what its `main` and the tag `v1` there are on.
fn remote_operations(id: &str) -> Vec<(&'static str, Value, Value)> {
    let tags = json!({"tags": {"v1": id}});
    let tag = json!({"remote": "origin", "tag": "v1"});
    let delete = |kind: &str, name: &str| json!({"remote": "origin", "kind": kind, "name": name});
    let push = |branch: Option<&str>, lease: Option<&str>| {
        json!({"remote": "origin", "branch": "main", "remote_branch": branch,
            "set_upstream": lease.is_some(), "lease": lease})
    };
    let rename = json!({"remote": "origin", "name": "old", "new_name": "new"});
    let pull_branch = json!({"branch": "pr/1", "remote": "origin", "remote_branch": "main",
        "mode": "rebase", "git_version": [2, 54, 0]});
    let pull_request = json!({"remote": "origin", "source_branch": "main", "target_branch": "main",
        "source_commit": id, "target_commit": id});
    vec![
        ("fetch.remotes", json!({}), json!({"remotes": ["origin"]})),
        ("remote_tags.read", json!({"remote": "origin"}), tags),
        ("fetch.all", json!({"prune": false}), json!({})),
        (
            "fetch.remote",
            json!({"remote": "origin", "prune": true}),
            json!({}),
        ),
        ("fetch.tag", tag.clone(), json!({})),
        ("push.delete", delete("tag", "v1"), json!({})),
        ("push.tag", tag, json!({})),
        ("push.branch", push(None, Some(id)), json!({})),
        ("push.branch", push(Some("old"), None), json!({})),
        ("push.rename_branch", rename, json!({})),
        ("push.delete", delete("branch", "new"), json!({})),
        (
            "fetch.refspec",
            json!({"remote": "origin", "refspec": "heads/main:pr/1"}),
            json!({}),
        ),
        (
            "fetch.prune_branch",
            json!({"remote": "origin", "branch": "main"}),
            json!({"pruned": false}),
        ),
        (
            "pull.run",
            json!({"mode": "fast_forward_only", "autostash": false, "plain_pull": true}),
            json!({"outcome": "done"}),
        ),
        ("pull.branch", pull_branch, json!({})),
        // The bytes are the diff of a commit with itself.
        ("fetch.pull_request", pull_request, Value::Null),
        ("push.mirror", json!({"remote": "origin"}), json!({})),
    ]
}

/// Those that nobody clicked, for a repository without a remote.
fn background_operations() -> [(&'static str, Value, Value); 2] {
    let nothing = json!({"tags": {}});
    [
        ("fetch.background", json!({"prune": true}), nothing.clone()),
        ("remote_tags.background", json!({}), nothing),
    ]
}

impl Fixture {
    fn remote_request(&self, name: &str, fields: &Value) -> Value {
        let mut request = self.request(name, fields);
        if name != "fetch.remotes" {
            request[name]["network"] = self.network();
        }
        request
    }

    /// The bare repository `origin` with the commit before `main`, on which this gives the tag `v1`.
    fn add_origin(&self) -> String {
        let origin = self.repo.with_file_name("origin.git");
        let path = origin.to_str().unwrap();
        git(&self.repo, &["init", "-q", "--bare", "-b", "main", path]);
        let refs = ["HEAD~1:refs/heads/main", "HEAD~1:refs/tags/v1"];
        git(&self.repo, &["push", "-q", path, refs[0], refs[1]]);
        git(&self.repo, &["remote", "add", "origin", path]);
        git(&self.repo, &["rev-parse", "HEAD~1"])
    }
}

#[test]
fn each_operation_on_a_remote_has_its_reply() {
    let fixture = Fixture::new("remote");
    for (name, fields, expected) in background_operations() {
        let reply = done(&fixture.remote_request(name, &fields));
        assert_eq!(reply, expected, "{name}");
    }
    let id = fixture.add_origin();
    for (name, fields, expected) in remote_operations(&id) {
        let reply = done(&fixture.remote_request(name, &fields));
        assert_eq!(reply, expected, "{name} {fields}");
        if name == "push.rename_branch" {
            let names = git(&fixture.repo, &["ls-remote", "--heads", "origin"]);
            assert!(names.contains("refs/heads/new") && !names.contains("refs/heads/old"));
        }
    }
    let head = git(&fixture.repo, &["rev-parse", "HEAD"]);
    let fields = json!({"remote": "origin", "source_branch": "main", "target_branch": "main",
        "source_commit": head, "target_commit": id});
    let (kind, json, bytes) = run(&fixture.remote_request("fetch.pull_request", &fields));
    assert_eq!((kind, json), (1, Value::Null));
    assert!(bytes.starts_with(b"diff --git a/file b/file\n"));
    let upstream = ["rev-parse", "--symbolic-full-name", "main@{u}"];
    assert_eq!(git(&fixture.repo, &upstream), "refs/remotes/origin/main");
    // A push goes elsewhere, so they say nothing.
    let elsewhere = ["config", "remote.origin.pushurl", "./elsewhere"];
    git(&fixture.repo, &elsewhere);
    let read = fixture.remote_request("remote_tags.read", &json!({"remote": "origin"}));
    assert_eq!(done(&read), json!({"tags": null}));
}

#[test]
fn an_operation_on_a_remote_that_is_refused_says_why() {
    let fixture = Fixture::new("remote-why");
    let id = fixture.add_origin();
    let before = fixture.everything();
    let invalid = |what: &str, value: &str| {
        let fields = json!({"what": what, "value": value});
        error("invalid_name", &fields)
    };
    let push = |branch: &str, lease: Option<&str>| {
        json!({"remote": "origin", "branch": branch, "remote_branch": null,
            "set_upstream": false, "lease": lease})
    };
    for (name, fields, expected) in [
        (
            "fetch.remote",
            json!({"remote": "--all", "prune": true}),
            invalid("remote", "--all"),
        ),
        (
            "fetch.tag",
            json!({"remote": "origin", "tag": "-d"}),
            invalid("tag", "-d"),
        ),
        (
            "remote_tags.read",
            json!({"remote": "other"}),
            invalid("remote", "other"),
        ),
        ("push.branch", push("-f", None), invalid("branch", "-f")),
        (
            "push.branch",
            push("main", Some(&id[..12])),
            invalid("object_id", &id[..12]),
        ),
    ] {
        let failure = failure(&fixture.remote_request(name, &fields));
        assert_eq!(failure, expected, "{name}");
    }

    let rejected =
        failure(&fixture.remote_request("push.branch", &push("main", Some(&"1".repeat(40)))));
    assert_eq!(rejected["kind"], "git_failed");
    assert_eq!(rejected["fields"]["class"], "non_fast_forward");

    // A path is none of the transports of what nobody clicked.
    let background = fixture.remote_request("fetch.background", &json!({"prune": true}));
    let failed = failure(&background);
    assert_eq!(failed["kind"], "remotes_failed");
    assert_eq!(failed["fields"]["tags"], json!({}));
    let failures = failed["fields"]["failures"].as_array().unwrap();
    assert_eq!(failures.len(), 1);
    assert_eq!(failures[0]["remote"], "origin");
    assert_eq!(failures[0]["error"]["kind"], "git_failed");
    git(&fixture.repo, &["config", "http.proxy", "x"]);
    let expected = json!({"keys": ["http.proxy"]});
    assert_eq!(
        failure(&background),
        error("repo_sets_network_config", &expected)
    );
    git(&fixture.repo, &["config", "--unset", "http.proxy"]);
    assert_eq!(fixture.everything(), before);
}

/// Nothing of the request is in the error: serde's own quotes what it stumbles over.
#[test]
fn an_operation_on_a_remote_with_something_else_is_refused() {
    let fixture = Fixture::new("remote-invalid");
    let id = fixture.add_origin();
    let before = fixture.everything();
    let refused = |request: &Value| {
        let error = failure(request);
        assert_eq!(error["kind"], "invalid_message", "{request} {error}");
        error
    };
    let rows = remote_operations(&id).into_iter();
    let discard = ("ops.discard", json!({"paths": ["file"]}), json!({}));
    let rows = rows
        .chain(submodule_remote_operations(&id))
        .chain([discard]);
    for (name, fields, _) in rows.chain(background_operations()) {
        let right = fixture.remote_request(name, &fields);
        let mut with_other = right.clone();
        with_other[name]["other"] = json!(1);
        refused(&with_other);
        let network = (name != "fetch.remotes").then_some("network");
        let own = fields.as_object().unwrap().keys().map(String::as_str);
        for field in own.chain(network) {
            let mut request = right.clone();
            request[name][field] = json!(1);
            refused(&request);
            request[name].as_object_mut().unwrap().remove(field);
            // Then git is asked.
            if field != "git_version" {
                refused(&request);
            }
        }
    }

    let fields = json!({"remote": "origin", "tag": "v1"});
    let right = fixture.remote_request("push.tag", &fields);
    let own = fixture.network();
    for field in own.as_object().unwrap().keys() {
        let mut request = right.clone();
        let network = request["push.tag"]["network"].as_object_mut().unwrap();
        network.remove(field).unwrap();
        refused(&request);
    }
    for (place, wrong) in [
        ("credentials", json!(TOKEN)),
        ("credentials/0", json!({TOKEN: TOKEN})),
        ("credentials/0/kind", json!(TOKEN)),
        ("credentials/0/token", json!([TOKEN])),
        ("timeout_ms", json!(TOKEN)),
        ("timeout_ms", json!(-1)),
        ("profile", json!(TOKEN)),
        ("env", json!([TOKEN])),
    ] {
        let mut request = right.clone();
        let place = format!("/push.tag/network/{place}");
        *request.pointer_mut(&place).unwrap() = wrong;
        refused(&request);
    }
    for (place, wrong, field) in [
        ("hooks_folder", json!("hooks"), "hooks_folder"),
        // The hook of the repository could not run without the token.
        ("hooks_folder", json!(null), "hooks_folder"),
        ("platform/root_folder", json!("."), "root_folder"),
    ] {
        let mut request = right.clone();
        let place = format!("/push.tag/network/{place}");
        *request.pointer_mut(&place).unwrap() = wrong;
        assert_eq!(refused(&request)["fields"], json!({"field": field}));
    }
    assert_eq!(fixture.everything(), before);

    // Without an account no push has a token.
    let mut request = right;
    request["push.tag"]["network"]["hooks_folder"] = json!(null);
    request["push.tag"]["network"]["credentials"] = json!([]);
    git(&fixture.repo, &["tag", "v1", &id]);
    assert_eq!(done(&request), json!({}));
}

// MARK: - Submodules

impl Fixture {
    /// The submodule `lib`, which rebases by itself, on the commit before the one in the index. Gives both.
    fn add_submodule(&self) -> [String; 2] {
        let source = self.repo.with_file_name("lib");
        fs::create_dir(&source).unwrap();
        git(&source, &["init", "-q", "-b", "main"]);
        fs::write(source.join("file"), "1\n").unwrap();
        let old = commit(&source, "One");
        let allowed = ["-c", "protocol.file.allow=always", "submodule", "add", "-q"];
        git(&self.repo, &[&allowed[..], &["../lib", "lib"]].concat());
        git(&self.repo.join("lib"), &["checkout", "-q", "--detach"]);
        fs::write(source.join("file"), "2\n").unwrap();
        let new = commit(&source, "Two");
        let pointer = format!("160000,{new},lib");
        git(&self.repo, &["update-index", "--cacheinfo", &pointer]);
        git(&self.repo, &["config", "submodule.lib.update", "rebase"]);
        [old, new]
    }

    /// Git may use a path as a submodule only when the user says so.
    fn submodule_request(&self, name: &str, fields: &Value) -> Value {
        let mut request = self.remote_request(name, fields);
        for env in ["env", "base"] {
            let env = &mut request[name]["network"][env];
            env["GIT_CONFIG_COUNT"] = "1".into();
            env["GIT_CONFIG_KEY_0"] = "protocol.file.allow".into();
            env["GIT_CONFIG_VALUE_0"] = "always".into();
        }
        request
    }
}

/// As `remote_operations`, with `lib` as `add_submodule` leaves it, on `old`.
fn submodule_remote_operations(old: &str) -> Vec<(&'static str, Value, Value)> {
    let update = |restoring: bool| {
        json!({"paths": ["lib"], "initialize": !restoring, "recursive": true,
            "restoring": restoring})
    };
    vec![
        (
            "submodule.update",
            update(false),
            json!({"skipped": [{"path": "lib", "mode": "rebase"}]}),
        ),
        (
            "submodule.auto_update",
            json!({"before": {"lib": old}}),
            json!({"updated": [], "failed": [],
                "skipped": [{"path": "lib", "reason": "update_mode", "mode": "rebase"}]}),
        ),
        ("submodule.update", update(true), json!({"skipped": []})),
        (
            "submodule.add",
            json!({"url": "../lib", "path": "more", "branch": "main", "recursive": true}),
            json!({}),
        ),
    ]
}

fn submodule_operations() -> Vec<(&'static str, Value)> {
    vec![
        ("submodule.remove", json!({"path": "more", "force": true})),
        ("submodule.sync", json!({"paths": ["lib"]})),
        (
            "submodule.set_url",
            json!({"path": "lib", "url": "./other"}),
        ),
        (
            "submodule.set_branch",
            json!({"path": "lib", "branch": "main"}),
        ),
    ]
}

#[test]
fn each_operation_on_submodules_has_its_reply() {
    let fixture = Fixture::new("submodules");
    let [old, new] = fixture.add_submodule();
    let now = |args: &[&str]| git(&fixture.repo, args);
    for (name, fields, expected) in submodule_remote_operations(&old) {
        let reply = done(&fixture.submodule_request(name, &fields));
        assert_eq!(reply, expected, "{name} {fields}");
    }
    let head = git(&fixture.repo.join("lib"), &["rev-parse", "HEAD"]);
    assert_eq!(head, new);
    let entry = |key: &str| now(&["config", "--file", ".gitmodules", key]);
    assert_eq!(entry("submodule.more.branch"), "main");
    assert!(now(&["ls-files", "-s", "more"]).starts_with("160000 "));

    for (name, fields) in submodule_operations() {
        let reply = done(&fixture.request(name, &fields));
        assert_eq!(reply, json!({}), "{name} {fields}");
    }
    assert_eq!(now(&["ls-files", "-s", "more"]), "");
    assert_eq!(entry("submodule.lib.url"), "./other");
    assert_eq!(entry("submodule.lib.branch"), "main");
    let default = json!({"path": "lib", "branch": null});
    let default = fixture.request("submodule.set_branch", &default);
    assert_eq!(done(&default), json!({}));
    assert!(!now(&["config", "--file", ".gitmodules", "--list"]).contains("branch"));
    // None of these is recorded.
    assert_eq!(
        state(&fs::read(&fixture.journal).unwrap())["undo"]
            .as_array()
            .unwrap()
            .len(),
        1
    );
}

#[test]
fn an_operation_on_submodules_that_is_refused_says_why() {
    let fixture = Fixture::new("submodules-why");
    let before = fixture.everything();
    let invalid = |what: &str, value: &str| {
        let fields = json!({"what": what, "value": value});
        error("invalid_submodule", &fields)
    };
    let url = format!("https://ada:{TOKEN}@histq.invalid/\n");
    let update = |path: &str| json!({"paths": [path], "initialize": true, "recursive": true, "restoring": false});
    let missing = json!({"path": "lib", "message": "No submodule at lib."});
    for (name, fields, expected) in [
        (
            "submodule.add",
            json!({"url": url, "path": "lib", "branch": null, "recursive": true}),
            invalid("url", "https://histq.invalid/\n"),
        ),
        ("submodule.update", update("../a"), invalid("path", "../a")),
        (
            "submodule.update",
            update("lib"),
            error(
                "submodules_failed",
                &json!({"failures": [missing], "skipped": []}),
            ),
        ),
    ] {
        let failure = failure(&fixture.submodule_request(name, &fields));
        assert_eq!(failure, expected, "{name}");
    }
    let remove = fixture.request("submodule.remove", &json!({"path": "lib", "force": true}));
    assert_eq!(failure(&remove), invalid("not_a_submodule", "lib"));
    assert_eq!(fixture.everything(), before);
}

// MARK: - Discard

/// The discards that go to no remote, with their titles and what git says is changed after them.
fn discards() -> [(&'static str, Value, &'static str, &'static str); 4] {
    let all = |untracked: bool, unstaged_only: bool| {
        let fields = json!({"untracked": untracked, "unstaged_only": unstaged_only});
        ("ops.discard_all", fields)
    };
    let rows = [
        ("ops.remove_untracked", json!({"paths": ["b"]})),
        all(false, true),
        all(false, false),
        all(true, false),
    ];
    let [untracked, unstaged, changes, everything] = rows;
    [
        (untracked, "Delete untracked files", "M  file\n M new\n?? a"),
        (
            unstaged,
            "Discard all unstaged changes",
            "M  file\n?? a\n?? b",
        ),
        (changes, "Discard all changes", "?? a\n?? b"),
        (everything, "Discard all changes", ""),
    ]
    .map(|((name, fields), title, left)| (name, fields, title, left))
}

#[test]
fn changes_are_thrown_away_as_the_request_says() {
    let fixture = Fixture::new("discard");
    let last = || {
        let state = state(&fs::read(&fixture.journal).unwrap());
        let last = state["undo"].as_array().unwrap().last().unwrap().clone();
        (last["kind"].clone(), last["title"].clone())
    };
    let status = || git(&fixture.repo, &["status", "--porcelain"]);
    fs::write(fixture.repo.join("file"), "3\n").unwrap();
    git(&fixture.repo, &["add", "file"]);
    for path in ["new", "a", "b"] {
        fs::write(fixture.repo.join(path), "mine\n").unwrap();
    }
    let before = status();
    for (name, fields, title, left) in discards() {
        let reply = done(&fixture.request(name, &fields));
        assert_eq!(reply, json!({}), "{name} {fields}");
        assert_eq!(status(), left, "{name} {fields}");
        assert_eq!(last(), (json!("discard"), json!(title)));
        done(&fixture.step("undo"));
        assert_eq!(status(), before, "{name} {fields}");
    }

    let [old, new] = fixture.add_submodule();
    let head = || git(&fixture.repo.join("lib"), &["rev-parse", "HEAD"]);
    assert_eq!(head(), old);
    let discard = fixture.submodule_request("ops.discard", &json!({"paths": ["new", "lib"]}));
    assert_eq!(done(&discard), json!({}));
    assert_eq!(head(), new);
    assert_eq!(last(), (json!("discard"), json!("Discard changes")));
    assert_eq!(fs::read(fixture.repo.join("new")).unwrap(), b"x\n");
}

#[test]
fn a_discard_that_is_refused_says_why() {
    let fixture = Fixture::new("discard-why");
    let [old, _] = fixture.add_submodule();
    // Then git says that it is not initialized.
    git(
        &fixture.repo,
        &["config", "--remove-section", "submodule.lib"],
    );
    fs::write(fixture.repo.join("file"), "mine\n").unwrap();
    fs::write(fixture.repo.join("announced"), "mine\n").unwrap();
    let before = fixture.everything();
    let paths = |path: &str| json!({ "paths": [path] });
    let unsafe_path = |path: &str| error("unsafe_path", &json!({"path": path}));
    let nothing = json!({"paths": []});
    let no_paths = error("no_paths", &json!({}));
    for (name, fields, expected) in [
        ("ops.discard", nothing.clone(), no_paths.clone()),
        ("ops.discard", paths("../x"), unsafe_path("../x")),
        ("ops.remove_untracked", nothing, no_paths),
        (
            "ops.remove_untracked",
            paths(".git/x"),
            unsafe_path(".git/x"),
        ),
    ] {
        let request = if name == "ops.discard" {
            fixture.submodule_request(name, &fields)
        } else {
            fixture.request(name, &fields)
        };
        let failure = failure(&request);
        assert_eq!(failure, expected, "{name} {fields}");
        assert_eq!(fixture.everything(), before, "{name} {fields}");
    }

    git(
        &fixture.repo,
        &["update-index", "--assume-unchanged", "file"],
    );
    let all = json!({"untracked": false, "unstaged_only": false});
    let failed = failure(&fixture.request("ops.discard_all", &all));
    let what = "discarding the changes of file, which git was told to overlook";
    assert_eq!(failed, error("unsupported", &json!({"value": what})));
    git(
        &fixture.repo,
        &["update-index", "--no-assume-unchanged", "file"],
    );
    assert_eq!(fixture.everything(), before);

    let journal = fs::read(&fixture.journal).unwrap();
    // The files are done by then, without an entry: git cannot save them with this one.
    git(&fixture.repo, &["add", "-N", "announced"]);
    let message = "The submodule at lib is not initialized.";
    let failures = json!([{"path": "lib", "message": message}]);
    let expected = json!({"failures": failures, "skipped": []});
    let fields = json!({"paths": ["file", "lib"]});
    let failed = failure(&fixture.submodule_request("ops.discard", &fields));
    assert_eq!(failed, error("submodules_failed", &expected));
    assert_eq!(fs::read(&fixture.journal).unwrap(), journal);
    assert_eq!(fs::read(fixture.repo.join("file")).unwrap(), b"2\n");
    let head = git(&fixture.repo.join("lib"), &["rev-parse", "HEAD"]);
    assert_eq!(head, old);
}

// MARK: - Clone

impl Fixture {
    /// A clone of this repository.
    fn clone_request(&self, git: &Value, folder: &str, refuse: bool) -> Value {
        let mut git = git.clone();
        git["cwd"] = json!(self.repo.parent());
        json!({"clone.run": {"git": git, "url": self.repo, "folder": folder, "refuse_existing": refuse}})
    }
}

#[test]
fn a_clone_shows_its_progress_and_then_ends() {
    let fixture = Fixture::new("clone");
    let folder = fixture.repo.with_file_name("new");
    let folder = folder.to_str().unwrap();
    let git = &fixture.request("x", &json!({}))["x"]["git"];
    let request = fixture.clone_request(git, folder, true);
    let probe = Probe::default().leak();
    start_op(&request.to_string(), &[], probe);
    let (kind, json, bytes) = end(probe);
    assert_eq!((kind, json, bytes.len()), (1, json!({}), 0));
    {
        let events = probe.events.lock().unwrap();
        let (_, items) = events.split_last().unwrap();
        assert!(!items.is_empty() && items.iter().all(|item| item.kind == 0));
        let said: Vec<u8> = items.iter().flat_map(|item| item.bytes.clone()).collect();
        assert!(String::from_utf8_lossy(&said).contains("Cloning into"));
        for item in &events[..events.len() - 1] {
            let json: Value = serde_json::from_str(&item.json).unwrap();
            assert!(json["lines"].as_u64().is_some_and(|lines| lines > 0));
        }
    }
    assert_eq!(fs::read(format!("{folder}/file")).unwrap(), b"2\n");
    let exists = error("folder_exists", &json!({"path": folder}));
    assert_eq!(failure(&request), exists);

    let refused = |change: &dyn Fn(&mut Value)| {
        let mut request = request.clone();
        change(&mut request["clone.run"]);
        let error = failure(&request);
        assert_eq!(error["kind"], "invalid_message", "{request} {error}");
        error["fields"].clone()
    };
    for key in ["git", "url", "folder", "refuse_existing"] {
        refused(&|clone| drop(clone.as_object_mut().unwrap().remove(key)));
        refused(&|clone| clone[key] = json!(1));
    }
    refused(&|clone| clone["network"] = fixture.network());
    refused(&|clone| clone["timeout_ms"] = json!(-1));
    let field = json!({"field": "folder"});
    assert_eq!(refused(&|clone| clone["folder"] = json!("new")), field);

    // No time is not "no limit".
    let other = fixture.repo.with_file_name("other");
    let mut late = fixture.clone_request(git, other.to_str().unwrap(), true);
    late["clone.run"]["timeout_ms"] = json!(0);
    assert_eq!(failure(&late), error("timeout", &json!({})));
    assert!(!other.exists());
    late["clone.run"]["timeout_ms"] = json!(null);
    assert_eq!(done_after_items(&late), json!({}));
}

/// The final JSON of an op that ends well after its items.
fn done_after_items(request: &Value) -> Value {
    let (kind, json, _) = run(request);
    assert_eq!(kind, 1, "{json}");
    json
}

/// The lines before the cancel have arrived, and the final event says what is on the disk.
#[cfg(unix)]
#[test]
fn a_clone_that_is_cancelled_says_what_it_leaves() {
    let fixture = Fixture::new("clone-cancel");
    let folder = fixture.repo.with_file_name("new");
    let folder = folder.to_str().unwrap();
    for refuse in [true, false] {
        // The arguments are those of the clone.
        let script =
            "mkdir -p \"$5/.git\"; echo 'https://ada:secret@a.invalid/x' >&2; exec sleep 60";
        let mut git = ready(&fixture.repo);
        git["program"] = "/bin/sh".into();
        git["args"] = json!(["-c", script, "sh"]);
        let request = fixture.clone_request(&git, folder, refuse);
        let probe = Probe {
            on_item: Some(|op| hc_cancel(op)),
            ..Probe::default()
        };
        let probe = probe.leak();
        start_op(&request.to_string(), &[], probe);
        let (kind, json, _) = end(probe);
        let cancelled = error("cancelled", &json!({}));
        let left = json!({"path": folder, "reason": "by_git", "error": cancelled});
        let expected = if refuse {
            cancelled
        } else {
            error("clone_left", &left)
        };
        assert_eq!((kind, json), (2, expected), "{refuse}");
        assert_eq!(fs::exists(folder).unwrap(), !refuse);
        assert!(probe.events.lock().unwrap().len() > 1);
    }
}

// MARK: - New repositories

/// The fields of the error that `request` has as an invalid message once `change` was done to it.
fn refused_fields(
    request: &Value,
    fail: impl Fn(&Value) -> Value,
    change: impl FnOnce(&mut Value),
) -> Value {
    let mut request = request.clone();
    change(
        request
            .as_object_mut()
            .unwrap()
            .values_mut()
            .next()
            .unwrap(),
    );
    let error = fail(&request);
    assert_eq!(error["kind"], "invalid_message", "{request} {error}");
    error["fields"].clone()
}

/// `request` without each of its `keys`, with another type for it, and with one more.
fn assert_exact(request: &Value, keys: &[&str], fail: impl Fn(&Value) -> Value) {
    for key in keys {
        refused_fields(request, &fail, |all| {
            all.as_object_mut().unwrap().remove(*key).unwrap();
        });
        refused_fields(request, &fail, |all| all[key] = json!(1));
    }
    refused_fields(request, &fail, |all| all["x"] = json!(1));
}

#[test]
fn a_folder_becomes_a_repository_unless_it_is_protected() {
    let fixture = Fixture::new("init");
    let git = &fixture.request("x", &json!({}))["x"]["git"];
    let top = fixture.repo.parent().unwrap();
    let request = |name: &str, protected: Value| json!({"init.run": {"git": git, "folder": top.join(name), "protected": protected}});
    assert_eq!(done(&request("new", json!(null))), json!({}));
    let protected = json!({"home": top.join("me"), "roots": [top.join("system")], "exact": []});
    assert_eq!(done(&request("other", protected.clone())), json!({}));
    for name in ["new", "other"] {
        assert!(top.join(name).join(".git/HEAD").is_file(), "{name}");
    }
    for (name, reason) in [
        ("me", "home"),
        ("system/new", "protected_folder"),
        ("none/new", "no_parent"),
    ] {
        let fields = json!({"reason": reason, "path": top.join(name)});
        let result = failure(&request(name, protected.clone()));
        assert_eq!(result, error("init_refused", &fields));
    }

    // These would count from the folder of this process. There is no git that could do it.
    for folder in ["new", ""] {
        let fields = refused_fields(&request("last", json!(null)), failure, |init| {
            init["folder"] = json!(folder);
            init["git"]["program"] = json!(top.join("no-git"));
        });
        assert_eq!(fields, json!({"field": "folder"}));
    }

    let valid = request("last", protected);
    assert_exact(&valid, &["git", "folder", "protected"], failure);
    for key in ["home", "roots", "exact"] {
        refused_fields(&valid, failure, |init| {
            let protected = init["protected"].as_object_mut().unwrap();
            protected.remove(key).unwrap();
        });
    }
    refused_fields(&valid, failure, |init| init["protected"]["x"] = json!(1));
    assert!(!top.join("last").exists());
}

#[test]
fn a_demo_is_made_with_the_dates_of_the_request() {
    let fixture = Fixture::new("demo");
    let new_git = &fixture.request("x", &json!({}))["x"]["git"];
    let parent = fixture.repo.with_file_name("demos");
    let dates: Vec<_> = (0..18)
        .map(|at| format!("{} +0100", 1_700_000_000 + at))
        .collect();
    let request = json!({"demo.create": {"git": new_git, "parent": parent, "dates": dates}});

    assert_exact(&request, &["git", "parent", "dates"], failure);
    let refused = |change: &dyn Fn(&mut Value)| refused_fields(&request, failure, change);
    let field = |name: &str| json!({"field": name});
    assert_eq!(
        refused(&|demo| demo["parent"] = json!("demos")),
        field("parent")
    );
    assert_eq!(
        refused(&|demo| demo["dates"][17] = json!("now")),
        field("dates")
    );
    refused(&|demo| demo["dates"] = json!(dates[1..]));
    refused(&|demo| demo["dates"].as_array_mut().unwrap().push(json!(dates[0])));
    assert!(!parent.exists());

    let reply = done(&request);
    let folder = reply["folder"].as_str().unwrap();
    assert_eq!(Path::new(folder).parent(), Some(&*parent));
    let repo = Path::new(folder).join("histq-demo");
    assert_eq!(reply, json!({"folder": folder, "repo": repo}));
    let log = ["log", "--format=%at", "main"];
    let last = git(&repo, &log);
    assert!(last.starts_with("1700000016\n"), "{last}");
}

#[test]
fn a_demo_is_removed_only_when_it_is_one() {
    let fixture = Fixture::new("demo-remove");
    let top = fixture.repo.parent().unwrap();
    let demos = top.join("demos");
    let mark = |name: &str| {
        fs::create_dir_all(demos.join(name)).unwrap();
        fs::write(demos.join(name).join(".histq-demo"), "").unwrap();
    };
    mark("demo-1");
    mark("demo-2");
    fs::create_dir(demos.join("demo-3")).unwrap();
    let call = |request: &Value| {
        let (code, json, bytes) = call_core(request, &[]);
        assert!(bytes.is_empty());
        (code, serde_json::from_str::<Value>(&json).unwrap())
    };
    let fail = |request: &Value| {
        let (code, error) = call(request);
        assert_eq!(code, 1, "{request} {error}");
        error
    };
    let homes = json!([top.join("me")]);
    let remove = |name: &str| json!({"demo.remove": {"folder": demos.join(name), "parent": demos, "homes": homes}});
    let sweep = json!({"demo.sweep": {"parent": demos, "homes": homes}});

    let refused = remove("demo-1");
    assert_exact(&refused, &["folder", "parent", "homes"], fail);
    assert_exact(&sweep, &["parent", "homes"], fail);
    for (request, keys) in [(&refused, &["folder", "parent"][..]), (&sweep, &["parent"])] {
        for key in keys {
            let fields = refused_fields(request, fail, |all| all[key] = json!("demos"));
            assert_eq!(fields, json!({"field": key}));
        }
        for homes in [json!([]), json!(["me"]), json!([top, ""])] {
            let fields = refused_fields(request, fail, |all| all["homes"] = homes);
            assert_eq!(fields, json!({"field": "homes"}));
        }
    }
    let not_a_demo = error(
        "demo_refused",
        &json!({"reason": "not_a_demo", "path": demos.join("demo-3")}),
    );
    assert_eq!(fail(&remove("demo-3")), not_a_demo);
    assert!(demos.join("demo-1/.histq-demo").is_file());

    assert_eq!(call(&remove("demo-1")), (0, json!({})));
    assert!(!demos.join("demo-1").exists() && demos.join("demo-2").exists());
    let left = json!({"left": [{"path": demos.join("demo-3"), "error": not_a_demo}]});
    assert_eq!(call(&sweep), (0, left));
    assert!(!demos.join("demo-2").exists() && demos.join("demo-3").exists());
}

/// A git of our own says that it could not sign in, with a token in the URL.
#[cfg(unix)]
#[test]
fn a_token_that_is_withheld_is_told_with_its_reason() {
    let fixture = Fixture::new("withheld");
    let failed = format!(
        "echo \"fatal: Authentication failed for 'https://ada:{TOKEN}@a.invalid/x'\" >&2; exit 128"
    );
    let fetch = |script: &str| {
        let script =
            format!("case \"$*\" in {script} remote) echo origin;; fetch*) {failed};; esac");
        let mut request = fixture.remote_request("fetch.all", &json!({"prune": true}));
        let git = &mut request["fetch.all"]["git"];
        git["program"] = "/bin/sh".into();
        git["args"] = json!(["-c", script, "sh"]);
        failure(&request)
    };
    let stderr = "fatal: Authentication failed for 'https://a.invalid/x'\n";
    let own = error(
        "git_failed",
        &json!({"class": "auth", "exit_code": 128, "signal": null, "stderr_tail": stderr}),
    );
    let urls = "remote\\ get-url*) echo https://git.histq.invalid/x;;";
    let config = r"config\ -z\ --show-scope*) printf 'local\0http.proxy\nx\0';;";
    let unknown = "remote\\ get-url*) echo https://a.invalid/x;;";
    for (script, reason) in [
        (
            [urls, config].concat(),
            json!({"reason": "repo_network_config", "keys": ["http.proxy"]}),
        ),
        (
            unknown.into(),
            json!({"reason": "no_account", "host": "a.invalid"}),
        ),
    ] {
        let mut fields = reason;
        fields["error"] = own.clone();
        assert_eq!(fetch(&script), error("token_withheld", &fields));
    }
    // No real git here: it would never end.
    let group = r"config\ -z\ --get-regexp\ *remotes*) printf 'remotes.origin\norigin x\0';;";
    let expected = error("remote_group_loop", &json!({"name": "origin"}));
    assert_eq!(fetch(group), expected);
    // One of two remotes.
    let two = "remote) echo gone; echo origin;; fetch*gone) echo x >&2; exit 1;;";
    let gone = json!({"class": "other", "exit_code": 1, "signal": null, "stderr_tail": "x\n"});
    let failures = json!([
        {"remote": "gone", "error": error("git_failed", &gone)},
        {"remote": "origin", "error": error("token_withheld", &json!({
            "reason": "no_account", "host": "a.invalid", "error": own}))},
    ]);
    let expected = json!({"failures": failures, "tags": {}});
    let result = fetch(&[two, unknown].concat());
    assert_eq!(result, error("remotes_failed", &expected));
}

#[test]
fn a_name_is_checked_without_git() {
    let fixture = Fixture::new("check-name");
    for (kind, name, is_valid) in [
        ("branch", "a/b", true),
        ("branch", "HEAD", false),
        ("branch", "-a", false),
        ("tag", "HEAD", true),
        ("tag", "a b", false),
        ("remote", "origin", true),
        ("remote", "a/b", false),
    ] {
        let mut request = fixture.request("ops.check_name", &json!({"kind": kind, "name": name}));
        let missing = fixture.journal.with_file_name("no-git");
        request["ops.check_name"]["git"]["program"] = json!(missing);
        assert_eq!(done(&request), json!({"valid": is_valid}), "{kind} {name}");
    }
}

// MARK: - The history

/// The history that a reply has as its bytes.
fn state(bytes: &[u8]) -> Value {
    serde_json::from_slice(bytes).unwrap()
}

fn ids(state: &Value) -> Vec<&str> {
    let undo = state["undo"].as_array().unwrap();
    undo.iter()
        .map(|entry| entry["id"].as_str().unwrap())
        .collect()
}

#[test]
fn a_load_leaves_out_what_a_step_would_skip() {
    let fixture = Fixture::new("load");
    let recorded: Value = serde_json::from_slice(&fs::read(&fixture.journal).unwrap()).unwrap();
    let commit = &recorded["undo"][0];
    // The index is not as this one left it.
    let stage = entry(STAGE, "stage", "index", &commit["after"], &commit["before"]);
    fixture.write_journal(&[commit.clone(), stage]);
    let load = |skip_stale: bool| {
        let request = fixture.request("undo.load", &json!({"skip_stale": skip_stale}));
        let (kind, json, bytes) = run(&request);
        assert_eq!((kind, json), (1, Value::Null));
        state(&bytes)
    };
    assert_eq!(load(true), recorded);
    let all = load(false);
    assert_eq!(ids(&all), [COMMIT, STAGE]);
    // As the file has it.
    assert_eq!(all, state(&fs::read(&fixture.journal).unwrap()));

    let nothing = json!({"version": 1, "undo": [], "redo": []});
    for skip_stale in [true, false] {
        let fields = json!({"skip_stale": skip_stale, "journal": null});
        let (_, _, bytes) = run(&fixture.request("undo.load", &fields));
        assert_eq!(state(&bytes), nothing);
    }
}

#[test]
fn a_journal_is_read_without_git() {
    let fixture = Fixture::new("read");
    let read = |journal: Value, limits: Value| {
        let request = json!({"undo.read": {"journal": journal, "limits": limits}});
        call_core(&request, &[])
    };
    let limits = |entries| json!({"file": 10, "entry": 10, "content_paths": 0, "entries": entries});
    // The limits are for what is recorded, so a larger file is read all the same.
    let (status, json, bytes) = read(json!(fixture.journal), limits(50));
    assert_eq!((status, json), (0, String::new()));
    assert_eq!(state(&bytes), state(&fs::read(&fixture.journal).unwrap()));
    let (_, _, bytes) = read(json!(fixture.journal), limits(0));
    assert!(ids(&state(&bytes)).is_empty());

    let missing = fixture.journal.with_file_name("missing.json");
    let (status, _, bytes) = read(json!(missing), limits(50));
    let nothing = json!({"version": 1, "undo": [], "redo": []});
    assert_eq!((status, state(&bytes)), (0, nothing));

    let refused = |journal: Value, expected: &Value, why: &str| {
        let (status, json, bytes) = read(journal, limits(50));
        let json: Value = serde_json::from_str(&json).unwrap();
        assert_eq!((status, &json, bytes.len()), (1, expected, 0), "{why}");
    };
    let unreadable = undo_failed("unreadable_journal", None);
    refused(json!(fixture.repo), &unreadable, "a folder");
    for (text, why) in [
        ("no JSON", "no JSON"),
        (r#"{"version":2,"undo":[],"redo":[]}"#, "another version"),
        (r#"{"version":1}"#, "without its lists"),
    ] {
        fs::write(&fixture.journal, text).unwrap();
        refused(json!(fixture.journal), &unreadable, why);
        // The same for the ops.
        assert_eq!(failure(&fixture.step("undo")), unreadable, "{why}");
        for skip_stale in [true, false] {
            let load = fixture.request("undo.load", &json!({"skip_stale": skip_stale}));
            assert_eq!(failure(&load), unreadable, "{why}");
        }
    }
    let file = fs::File::create(&fixture.journal).unwrap();
    file.set_len(256 * 1024 * 1024 + 1).unwrap();
    refused(json!(fixture.journal), &unreadable, "too big");
    let relative = error("invalid_message", &json!({"field": "journal"}));
    refused(json!("undo.json"), &relative, "a relative path");
}

// MARK: - Steps

#[test]
fn a_step_tells_what_it_undid() {
    let fixture = Fixture::new("step");
    let after = fixture.everything();
    let undone = json!({"id": COMMIT, "kind": "commit", "title": "Commit \"Edit\"",
        "date": "2026-12-29T10:11:12Z"});
    assert_eq!(done(&fixture.step("undo")), undone);
    let before = fixture.everything();
    assert_eq!((&*before.2, &*before.3), ("", &b"1\n"[..]));
    assert!(!fixture.repo.join("new").exists());
    assert_eq!(git(&fixture.repo, &["log", "--format=%s"]), "Add");
    assert_eq!(done(&fixture.step("redo")), undone);
    let again = fixture.everything();
    assert_eq!((again.0, again.1, again.3), (after.0, after.1, after.3));
}

/// A cancel before anything moves stops the step, and a later one does not. Tried at each git that it starts.
#[test]
fn a_cancelled_step_is_done_or_did_nothing() {
    set_host();
    let fixture = Fixture::new("cancel");
    let mut request = fixture.step("undo");
    request["undo.step"]["git"]["report_start"] = true.into();
    let (mut stopped, mut finished) = (0, 0);
    for last in 1.. {
        let before = fixture.everything();
        let gits: &'static AtomicUsize = Box::leak(Box::default());
        let on_request = move |request, op, _: &str| {
            if gits.fetch_add(1, Ordering::Relaxed) + 1 == last {
                hc_cancel(op);
            }
            reply(request, 0, "{}");
        };
        let probe = Probe {
            on_request: Some(Box::new(on_request)),
            ..Probe::default()
        };
        let probe = probe.leak();
        start_op(&request.to_string(), &[], probe);
        let (kind, json, _) = end(probe);
        if kind == 2 {
            assert_eq!(json, error("cancelled", &json!({})), "{last}");
            assert_eq!(fixture.everything(), before, "{last}");
            // Nothing is cancelled any more once the first one has moved something.
            assert_eq!(finished, 0, "{last}");
            stopped += 1;
            continue;
        }
        assert_eq!(json["id"], COMMIT, "{last}");
        let now = fixture.everything();
        assert_eq!((&*now.2, &*now.3), ("", &b"1\n"[..]), "{last}");
        assert_eq!(git(&fixture.repo, &["log", "--format=%s"]), "Add", "{last}");
        done(&fixture.step("redo"));
        if gits.load(Ordering::Relaxed) < last {
            break;
        }
        finished += 1;
    }
    // `read-tree` and `update-ref`.
    assert!(stopped > 3 && finished >= 2, "{stopped} {finished}");
}

// MARK: - Refusals

#[test]
fn a_request_with_something_else_is_refused() {
    let fixture = Fixture::new("invalid");
    let before = fixture.everything();
    let step = fixture.step("undo");
    let with = |pointer: &str, name: &str, value: Value| {
        let mut request = step.clone();
        let place = request["undo.step"].pointer_mut(pointer).unwrap();
        place[name] = value;
        request
    };
    let without = |pointer: &str, name: &str| {
        let mut request = step.clone();
        let place = request["undo.step"].pointer_mut(pointer).unwrap();
        place.as_object_mut().unwrap().remove(name).unwrap();
        request
    };
    let mut invalid = vec![
        with("", "other", json!(1)),
        with("", "labels", json!(true)),
        with("/git", "other", json!(1)),
        with("/limits", "other", json!(1)),
        with("/limits", "entries", json!(-1)),
        with("/rules", "other", json!(true)),
        with("/rules", "path", json!("other")),
        with("/rules", "links", json!("follow")),
        with("", "direction", json!("back")),
    ];
    let fields = ["git", "journal", "limits", "rules", "direction"];
    invalid.extend(fields.map(|name| without("", name)));
    invalid
        .extend(["file", "entry", "content_paths", "entries"].map(|name| without("/limits", name)));
    let rules = step["undo.step"]["rules"].as_object().unwrap();
    invalid.extend(rules.keys().map(|name| without("/rules", name)));
    for request in invalid {
        let error = failure(&request);
        assert_eq!(error["kind"], "invalid_message", "{error}");
        assert!(error["fields"]["line"].is_u64(), "{error}");
    }
    for (request, field) in [
        (with("", "journal", json!("undo.json")), "journal"),
        (with("/git", "cwd", json!("repo")), "cwd"),
        (with("/git", "program", json!("git")), "program"),
        (with("/git", "stdin", json!([0, 0])), "stdin"),
        (with("/git", "delimiter", json!(0)), "delimiter"),
        (
            with("/git", "max_stdout_bytes", json!(1)),
            "max_stdout_bytes",
        ),
    ] {
        let expected = error("invalid_message", &json!({"field": field}));
        assert_eq!(failure(&request), expected);
    }
    let limits = json!({"file": null, "entry": null, "content_paths": null, "entries": 50});
    for read in [
        json!({"journal": fixture.journal, "limits": limits, "other": 1}),
        json!({"journal": null, "limits": limits}),
        json!({"journal": fixture.journal}),
    ] {
        let (status, json, _) = call_core(&json!({ "undo.read": read }), &[]);
        assert!(status == 1 && json.contains("invalid_message"), "{json}");
    }
    assert_eq!(fixture.everything(), before);
}

/// Each reason why a step is refused that a repository or its journal can cause. Nothing has changed then.
#[test]
fn a_step_that_is_refused_says_why() {
    let gone = "0123456789012345678901234567890123456789";
    type Row<'a> = (&'a str, Option<&'a str>, &'a str, &'a dyn Fn(&Fixture));
    let rows: [Row; 8] = [
        ("nothing_to_undo", None, "undo", &|fixture| {
            fixture.write_journal(&[]);
        }),
        ("nothing_to_redo", None, "redo", &|_| ()),
        ("repository_changed", None, "undo", &|fixture| {
            git(&fixture.repo, &["reset", "-q", "--soft", "HEAD~1"]);
        }),
        ("operation_in_progress", None, "undo", &|fixture| {
            fixture.stop_merge();
        }),
        ("objects_missing", None, "undo", &|fixture| {
            fixture.change_entry("before/index", json!(gone));
        }),
        ("unreadable_journal", None, "undo", &|fixture| {
            fixture.change_entry("before/index", json!("HEAD"));
        }),
        ("unsafe_path", Some("../x"), "undo", &|fixture| {
            let content = json!({"paths": ["."], "removesUntracked": true,
                "untracked": [{"path": "../x", "blob": gone, "kind": "regular"}]});
            let mut state = state(&fs::read(&fixture.journal).unwrap());
            state["undo"][0]["mode"] = "discard".into();
            state["undo"][0]["content"] = content;
            fs::write(&fixture.journal, state.to_string()).unwrap();
        }),
        // Git forgets a conflict that was resolved once the index is made anew.
        ("conflict_gone", None, "undo", &|fixture| {
            fixture.stop_merge();
            fs::write(fixture.repo.join("file"), "both\n").unwrap();
            git(&fixture.repo, &["add", "file"]);
            let id = |name: &str| git(&fixture.repo, &["rev-parse", name]);
            let tree = git(&fixture.repo, &["write-tree"]);
            git(&fixture.repo, &["read-tree", &tree]);
            let unused = json!({"head": {}, "refs": [], "index": "0".repeat(40)});
            let mut resolve = entry(STAGE, "resolve", "index", &unused, &unused);
            let blob = id(":file");
            let after = json!({"index": {"mode": "100644", "blob": blob},
                "file": {"blob": blob, "kind": "regular"}});
            resolve["paths"] = json!([{"path": "file", "before": {}, "after": after}]);
            let key = json!({"operation": "merge", "stop": id("MERGE_HEAD"), "head": id("HEAD")});
            let mut state = state(&fs::read(&fixture.journal).unwrap());
            state["resolves"] = json!({"operation": key, "undo": [resolve], "redo": []});
            fs::write(&fixture.journal, state.to_string()).unwrap();
        }),
    ];
    for (reason, path, direction, change) in rows {
        let fixture = Fixture::new("refused");
        change(&fixture);
        let before = fixture.everything();
        let expected = undo_failed(reason, path);
        assert_eq!(failure(&fixture.step(direction)), expected, "{reason}");
        assert_eq!(fixture.everything(), before, "{reason}");
    }
}

#[test]
fn a_git_that_does_not_run_or_fails_is_told() {
    let fixture = Fixture::new("git");
    let state = |name: &str, value: Value| {
        let mut request = fixture.request(
            "repo_state.read",
            &json!({"conflicts": false, "labels": false}),
        );
        request["repo_state.read"]["git"][name] = value;
        failure(&request)
    };
    let missing = fixture.journal.with_file_name("no-git");
    assert_eq!(state("program", json!(missing))["kind"], "launch_failed");
    let folder = fixture.journal.parent().unwrap();
    let error = state("cwd", json!(folder));
    let fields = &error["fields"];
    assert_eq!(
        (&error["kind"], &fields["class"], &fields["exit_code"]),
        (&json!("git_failed"), &json!("other"), &json!(128))
    );

    set_host();
    let mut request = fixture.step("undo");
    request["undo.step"]["git"]["report_start"] = true.into();
    let on_request = |request, _, _: &str| reply(request, 1, r#"{"kind":"locked","fields":{}}"#);
    let probe = Probe {
        on_request: Some(Box::new(on_request)),
        ..Probe::default()
    };
    let probe = probe.leak();
    start_op(&request.to_string(), &[], probe);
    let expected = json!({"kind": "host_failed", "fields": {"cause": "locked"}});
    assert_eq!(end(probe).1, expected);
}

/// The errors that only a git of our own, or a file that is locked away, can cause.
#[cfg(unix)]
#[test]
fn what_git_says_and_the_disk_is_told_without_a_token() {
    use std::os::unix::fs::PermissionsExt;

    let fixture = Fixture::new("fake");
    let state = |script: &str, timeout: Option<u64>| {
        let mut request = fixture.request(
            "repo_state.read",
            &json!({"conflicts": false, "labels": false}),
        );
        let git = &mut request["repo_state.read"]["git"];
        git["program"] = "/bin/sh".into();
        git["args"] = json!(["-c", script, "sh", TOKEN]);
        if let Some(timeout) = timeout {
            git["timeout_ms"] = timeout.into();
        }
        failure(&request)
    };
    // The user part of a URL is where a token stands.
    let url = "echo \"fatal: https://ada:$HISTQ_GIT_TOKEN_0@histq.invalid/x\" >&2; exit 128";
    let failed = json!({"class": "other", "exit_code": 128, "signal": null,
        "stderr_tail": "fatal: https://histq.invalid/x\n"});
    assert_eq!(state(url, None), error("git_failed", &failed));
    assert_eq!(
        state("echo x", None),
        error("listing_malformed", &json!({}))
    );
    let path = json!({"path": r"/\377"});
    assert_eq!(
        state(r"printf '/\377\n'", None),
        error("unreadable_path", &path)
    );
    assert_eq!(
        state("exec sleep 60", Some(100)),
        error("timeout", &json!({}))
    );

    // The step works, and then its journal cannot be saved.
    let folder = fixture.journal.parent().unwrap();
    let set = |mode| fs::set_permissions(folder, PermissionsExt::from_mode(mode)).unwrap();
    set(0o555);
    let result = failure(&fixture.step("undo"));
    set(0o755);
    let fields = json!({"path": fixture.journal, "error": "Permission denied (os error 13)"});
    assert_eq!(result, error("disk", &fields));
    assert_eq!(git(&fixture.repo, &["log", "--format=%s"]), "Add");
}

/// Every kind has one row here: the matches below do not compile without the new ones.
#[test]
fn every_error_has_its_kind() {
    fn kind_of(error: &OpsError) -> &'static str {
        match error {
            OpsError::Git(_) => "git_failed",
            OpsError::Listing(_) => "listing_malformed",
            OpsError::PathInsideLink(_) => "path_inside_link",
            OpsError::UnreadablePath(_) => "unreadable_path",
            OpsError::UnsafePath(_) => "unsafe_path",
            OpsError::AutostashKept(_) => "autostash_kept",
            OpsError::UndoFailed(_) => "undo_failed",
            OpsError::InvalidName { .. } => "invalid_name",
            OpsError::NoPaths => "no_paths",
            OpsError::RebaseWouldConflict { .. } => "rebase_would_conflict",
            OpsError::HeadMoved(_) => "head_moved",
            OpsError::StashNotFound(_) => "stash_not_found",
            // The kinds of the patch are those of its own table.
            OpsError::Patch(_) => "no_diff",
            OpsError::Todo(_) => "invalid_todo",
            OpsError::NoOperation => "no_operation",
            OpsError::Unsupported(_) => "unsupported",
            OpsError::GitDirOnShare(_) => "git_dir_on_share",
            OpsError::NotAWorktree(_) => "not_a_worktree",
            OpsError::MainWorktree(_) => "main_worktree",
            OpsError::CurrentWorktree(_) => "current_worktree",
            OpsError::WorktreeInside(_) => "worktree_inside",
            OpsError::Disk { .. } => "disk",
            OpsError::PullWouldConflict { .. } => "pull_would_conflict",
            OpsError::PullNeedsCheckout { .. } => "pull_needs_checkout",
            OpsError::PullRequestChanged => "pull_request_changed",
            OpsError::NoCommonHistory => "no_common_history",
            OpsError::FolderExists(_) => "folder_exists",
            OpsError::CloneLeft { .. } => "clone_left",
            OpsError::TokenWithheld { .. } => "token_withheld",
            OpsError::RemotesFailed { .. } => "remotes_failed",
            OpsError::RemoteGroupLoop(_) => "remote_group_loop",
            OpsError::SubmodulesFailed { .. } => "submodules_failed",
            OpsError::InvalidSubmodule { .. } => "invalid_submodule",
            OpsError::AskPassMissing => "ask_pass_missing",
            OpsError::DemoRefused { .. } => "demo_refused",
            OpsError::InitRefused { .. } => "init_refused",
        }
    }
    fn reason_of(error: &UndoError) -> &'static str {
        match error {
            UndoError::NothingToUndo => "nothing_to_undo",
            UndoError::NothingToRedo => "nothing_to_redo",
            UndoError::RepositoryChanged => "repository_changed",
            UndoError::OperationInProgress => "operation_in_progress",
            UndoError::ObjectsMissing => "objects_missing",
            UndoError::UnsafePath(_) => "unsafe_path",
            UndoError::UnreadableJournal => "unreadable_journal",
            UndoError::SymlinkNotAllowed(_) => "symlink_not_allowed",
            UndoError::ConflictGone => "conflict_gone",
        }
    }
    let path = || "a/b".to_owned();
    let invalid_name = |what| OpsError::InvalidName {
        what,
        value: "-".into(),
    };
    let named = |what: &str| json!({"what": what, "value": "-"});
    let failed = GitError::Failed {
        class: histq_core::process::FailureClass::Conflict,
        exit_code: 1,
        signal: None,
        stderr_tail: "x".into(),
    };
    let fields_of_git =
        json!({"class": "conflict", "exit_code": 1, "signal": null, "stderr_tail": "x"});
    let rows = [
        (OpsError::Git(failed), fields_of_git),
        (OpsError::Listing(ListingError::Malformed), json!({})),
        (OpsError::PathInsideLink(path()), json!({"path": "a/b"})),
        (OpsError::UnreadablePath(path()), json!({"path": "a/b"})),
        (OpsError::UnsafePath(path()), json!({"path": "a/b"})),
        (
            OpsError::AutostashKept(Some("ab".into())),
            json!({"hash": "ab"}),
        ),
        (OpsError::AutostashKept(None), json!({"hash": null})),
        (OpsError::NoPaths, json!({})),
        (
            OpsError::RebaseWouldConflict {
                paths: vec![path()],
                local_changes: true,
            },
            json!({"paths": ["a/b"], "local_changes": true}),
        ),
        (OpsError::HeadMoved("-".into()), json!({"expected": "-"})),
        (OpsError::StashNotFound("ab".into()), json!({"hash": "ab"})),
        (OpsError::Patch(PatchFileError::NoDiff), json!({})),
        (OpsError::NoOperation, json!({})),
        (OpsError::Unsupported("-".into()), json!({"value": "-"})),
        (OpsError::GitDirOnShare(path()), json!({"path": "a/b"})),
        (OpsError::NotAWorktree(path()), json!({"path": "a/b"})),
        (OpsError::MainWorktree(path()), json!({"path": "a/b"})),
        (OpsError::CurrentWorktree(path()), json!({"path": "a/b"})),
        (OpsError::WorktreeInside(path()), json!({"path": "a/b"})),
        (invalid_name(NameKind::Branch), named("branch")),
        (invalid_name(NameKind::Tag), named("tag")),
        (invalid_name(NameKind::Remote), named("remote")),
        (invalid_name(NameKind::ObjectId), named("object_id")),
        (invalid_name(NameKind::RemoteUrl), named("remote_url")),
        (invalid_name(NameKind::Refspec), named("refspec")),
        (invalid_name(NameKind::Mainline), named("mainline")),
        (
            OpsError::PullWouldConflict {
                branch: "a".into(),
                paths: vec![path()],
            },
            json!({"branch": "a", "paths": ["a/b"]}),
        ),
        (
            OpsError::PullNeedsCheckout {
                branch: "a".into(),
                reason: "x".into(),
            },
            json!({"branch": "a", "reason": "x"}),
        ),
        (OpsError::PullRequestChanged, json!({})),
        (OpsError::NoCommonHistory, json!({})),
        (OpsError::FolderExists(path()), json!({"path": "a/b"})),
        (invalid_name(NameKind::WorktreePath), named("worktree_path")),
        (
            OpsError::Disk {
                path: path(),
                error: "x".into(),
            },
            json!({"path": "a/b", "error": "x"}),
        ),
        (OpsError::RemoteGroupLoop("-".into()), json!({"name": "-"})),
        (OpsError::AskPassMissing, json!({})),
        (
            OpsError::RemotesFailed {
                failures: vec![RemoteFailure {
                    remote: "a".into(),
                    error: OpsError::Git(GitError::Timeout),
                }],
                tags: BTreeMap::from([("b".into(), BTreeMap::from([("v1".into(), "ab".into())]))]),
            },
            json!({"failures": [{"remote": "a", "error": error("timeout", &json!({}))}],
                "tags": {"b": {"v1": "ab"}}}),
        ),
        (
            OpsError::SubmodulesFailed {
                failures: vec![Failure {
                    path: path(),
                    message: "x".into(),
                }],
                skipped: vec![Skipped {
                    path: "c".into(),
                    mode: "none".into(),
                }],
            },
            json!({"failures": [{"path": "a/b", "message": "x"}],
                "skipped": [{"path": "c", "mode": "none"}]}),
        ),
    ];
    let submodules = [
        (Invalid::Url, "url"),
        (Invalid::Path, "path"),
        (Invalid::Name, "name"),
        (Invalid::NotASubmodule, "not_a_submodule"),
        (Invalid::NotOwnRepository, "not_own_repository"),
    ];
    let submodules = submodules.map(|(what, name)| {
        let value = "-".into();
        (OpsError::InvalidSubmodule { what, value }, named(name))
    });
    let refused = |reason: &str| json!({"reason": reason, "path": "a/b"});
    let demos = [
        (NoDemo::NotADemo, "not_a_demo"),
        (NoDemo::WrongParent, "wrong_parent"),
        (NoDemo::ProtectedFolder, "protected_folder"),
        (NoDemo::LinkOnPath, "link_on_path"),
    ];
    let demos = demos.map(|(reason, name)| {
        let path = path();
        (OpsError::DemoRefused { reason, path }, refused(name))
    });
    let inits = [
        (Unfit::NetworkOrDevicePath, "network_or_device_path"),
        (Unfit::NotAFullPath, "not_a_full_path"),
        (Unfit::Root, "root"),
        (Unfit::Home, "home"),
        (Unfit::ProtectedFolder, "protected_folder"),
        (Unfit::NoParent, "no_parent"),
    ];
    let inits = inits.map(|(reason, name)| {
        let path = path();
        (OpsError::InitRefused { reason, path }, refused(name))
    });
    let keys = || vec!["a.b".to_owned()];
    let name = || "a".to_owned();
    let reasons = [
        (
            Withheld::RepoNetworkConfig { keys: keys() },
            json!({"reason": "repo_network_config", "keys": ["a.b"]}),
        ),
        (
            Withheld::SubmoduleRecursion { keys: keys() },
            json!({"reason": "submodule_recursion", "keys": ["a.b"]}),
        ),
        (
            Withheld::RemoteGroup { name: name() },
            json!({"reason": "remote_group", "name": "a"}),
        ),
        (
            Withheld::NoAccount { host: name() },
            json!({"reason": "no_account", "host": "a"}),
        ),
    ];
    let withheld = reasons.map(|(reason, mut fields)| {
        fields["error"] = error("timeout", &json!({}));
        let error = Box::new(OpsError::Git(GitError::Timeout));
        (OpsError::TokenWithheld { reason, error }, fields)
    });
    let left = [
        (Left::ByGit, json!({"reason": "by_git"})),
        (Left::NotAFolder, json!({"reason": "not_a_folder"})),
        (
            Left::HoldsLink { link: path() },
            json!({"reason": "holds_link", "link": "a/b"}),
        ),
        (Left::Replaced, json!({"reason": "replaced"})),
        (Left::NotAClone, json!({"reason": "not_a_clone"})),
        (
            Left::Disk { text: "x".into() },
            json!({"reason": "disk", "text": "x"}),
        ),
    ];
    let left = left.map(|(left, mut fields)| {
        fields["path"] = "a/b".into();
        fields["error"] = error("timeout", &json!({}));
        let error = Box::new(OpsError::Git(GitError::Timeout));
        let path = path();
        (OpsError::CloneLeft { path, left, error }, fields)
    });
    let rows = rows.into_iter().chain(submodules).chain(demos).chain(inits);
    for (row, fields) in rows.chain(withheld).chain(left) {
        let expected = error(kind_of(&row), &fields);
        assert_eq!(json!(Error::from(row)), expected);
    }
    for row in [
        UndoError::NothingToUndo,
        UndoError::NothingToRedo,
        UndoError::RepositoryChanged,
        UndoError::OperationInProgress,
        UndoError::ObjectsMissing,
        UndoError::UnsafePath(path()),
        UndoError::UnreadableJournal,
        UndoError::SymlinkNotAllowed(path()),
        UndoError::ConflictGone,
    ] {
        let has_path = matches!(
            row,
            UndoError::UnsafePath(_) | UndoError::SymlinkNotAllowed(_)
        );
        let expected = undo_failed(reason_of(&row), has_path.then_some("a/b"));
        assert_eq!(json!(Error::from(OpsError::from(row))), expected);
    }
    let value = || "-".to_owned();
    for (row, reason, value) in [
        (
            TodoError::InvalidObjectId(value()),
            "invalid_object_id",
            Some("-"),
        ),
        (TodoError::NotACommit(value()), "not_a_commit", Some("-")),
        (
            TodoError::NotAncestorOfHead(value()),
            "not_ancestor_of_head",
            Some("-"),
        ),
        (TodoError::MergeCommit(value()), "merge_commit", Some("-")),
        (
            TodoError::NonContiguousSelection,
            "non_contiguous_selection",
            None,
        ),
        (TodoError::SelectionTooSmall, "selection_too_small", None),
        (
            TodoError::NothingToFoldInto(value()),
            "nothing_to_fold_into",
            Some("-"),
        ),
        (TodoError::EmptyMessage(value()), "empty_message", Some("-")),
        (TodoError::CommitsChanged, "commits_changed", None),
        (TodoError::UnsafePath(value()), "unsafe_path", Some("-")),
        (
            TodoError::NothingToReplay(value()),
            "nothing_to_replay",
            Some("-"),
        ),
    ] {
        let expected = error("invalid_todo", &json!({"reason": reason, "value": value}));
        assert_eq!(json!(Error::from(OpsError::from(row))), expected);
    }
}
