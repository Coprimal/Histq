//! Diffs, patches of some of their lines and patch files, with a real git: what is in the index and the worktree
//! afterwards, byte for byte.
//!
//! No "patch" in the name of this file: Windows takes such a program for an installer and does not start it.

#[cfg(unix)]
mod script;

use std::collections::HashSet;
use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::{env, fs, process};

use histq_core::base::paths::PathRules;
use histq_core::diff::parse::parse;
#[cfg(unix)]
use histq_core::diff::patch::ApplyError;
use histq_core::diff::patch::{Action, BuildError, apply, build};
use histq_core::diff::patch_file::{
    FileSource, MAX_BYTES, Part, PatchFileError, Verdict, commits, file, listing, paths, preview,
    validate, working_tree,
};
use histq_core::diff::read::{DiffError, Query, Source, read_changed_files, read_diff, read_file};
#[cfg(unix)]
use histq_core::diff::read::{PatchSource, read_patch};
use histq_core::git_env::guard::Guard;
use histq_core::process::{CancelToken, GitCommand, GitError, StopMode};
use histq_core::repo_paths::LinkGuard;

/// A folder of this test, removed at its end.
struct TempFolder(PathBuf);

impl TempFolder {
    fn new(name: &str) -> Self {
        let path = env::temp_dir().join(format!("histq-patch-{name}-{}", process::id()));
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

/// Git in `repo`, without a config of the user or the system, and without a way to fetch what a partial clone lacks.
fn git(repo: &Path) -> GitCommand {
    let mut variables: Vec<(OsString, OsString)> = [
        ("GIT_CONFIG_GLOBAL", "/dev/null"),
        ("GIT_CONFIG_NOSYSTEM", "1"),
        ("GIT_TERMINAL_PROMPT", "0"),
        ("GIT_NO_LAZY_FETCH", "1"),
        ("LC_ALL", "C"),
        ("GIT_AUTHOR_NAME", "Ada"),
        ("GIT_AUTHOR_EMAIL", "ada@histq.invalid"),
        ("GIT_COMMITTER_NAME", "Ada"),
        ("GIT_COMMITTER_EMAIL", "ada@histq.invalid"),
    ]
    .map(|(name, value)| (name.into(), value.into()))
    .into();
    variables.push(("HOME".into(), repo.into()));
    if cfg!(windows) {
        let own = ["PATH", "SystemRoot"];
        variables.extend(own.map(|name| (name.into(), env::var_os(name).unwrap())));
    } else {
        variables.push(("PATH".into(), "/usr/bin:/bin:/usr/sbin:/sbin".into()));
    }
    let mut git = GitCommand::new(git_program(), repo, StopMode::KillTree);
    git.env = variables;
    git
}

fn run_with(repo: &Path, args: &[&str], stdin: &[u8]) -> String {
    let mut git = git(repo);
    git.args = args.iter().map(Into::into).collect();
    git.stdin = Some(stdin.into());
    let output = git.run(&CancelToken::new()).unwrap();
    String::from_utf8(output.stdout).unwrap().trim_end().into()
}

fn run(repo: &Path, args: &[&str]) -> String {
    run_with(repo, args, b"")
}

/// Adds every change and gives the hash of the new commit.
fn commit(repo: &Path, message: &str) -> String {
    run(repo, &["add", "-A"]);
    run(repo, &["commit", "-q", "--no-gpg-sign", "-m", message]);
    run(repo, &["rev-parse", "HEAD"])
}

/// A repository that keeps every byte, unless a test sets it otherwise.
fn new_repository(folder: &TempFolder, name: &str) -> PathBuf {
    let repo = folder.0.join(name);
    fs::create_dir(&repo).unwrap();
    run(&repo, &["init", "-q", "-b", "main"]);
    run(&repo, &["config", "core.autocrlf", "false"]);
    repo
}

fn query(source: Source) -> Query {
    Query {
        source,
        paths: Vec::new(),
        context: None,
        ignores_whitespace: false,
    }
}

/// Applies the lines of the only file of a diff whose text is one of `texts`.
fn apply_lines(repo: &Path, source: Source, action: Action, texts: &[&str]) {
    let never = &CancelToken::new();
    let output = read_diff(&mut || git(repo), &query(source), never).unwrap();
    let files = parse(&output, false);
    let [file] = &files[..] else {
        panic!("{files:?}");
    };
    let mut selected = HashSet::new();
    for (hunk, number) in file.hunks.iter().zip(0..) {
        for (line, place) in hunk.lines.iter().zip(0..) {
            let text = str::from_utf8(line.content).unwrap().trim_end();
            if texts.contains(&text) {
                selected.insert((number, place));
            }
        }
    }
    let patch = build(file, &selected, action).unwrap();
    apply(&mut || git(repo), action, patch, &[], None, never).unwrap();
}

fn in_index(repo: &Path, path: &str) -> String {
    let blob = read_file(&mut || git(repo), "", path, &CancelToken::new()).unwrap();
    String::from_utf8(blob).unwrap()
}

fn in_worktree(repo: &Path, path: &str) -> String {
    fs::read_to_string(repo.join(path)).unwrap()
}

/// The exit of the milestone: one of two changed lines goes into the index, and no other byte changes anywhere.
#[test]
fn one_line_is_staged_byte_for_byte() {
    let folder = TempFolder::new("stage");
    let both: &[&str] = &["false", "true"];
    // What separates the lines in the index and in the worktree, what ends the last one there, and `core.autocrlf`.
    let cases = [
        ("lf", ["\n", "\n"], ["\n", "\n"], both),
        ("crlf", ["\r\n", "\r\n"], ["\r\n", "\r\n"], both),
        ("no-newline", ["\n", "\n"], ["", ""], both),
        ("no-newline-crlf", ["\r\n", "\r\n"], ["", ""], both),
        // As Git for Windows checks a file out.
        ("converted", ["\n", "\r\n"], ["\n", "\r\n"], &["true"]),
        ("converted-no-newline", ["\n", "\r\n"], ["", ""], &["true"]),
    ];
    for (name, separators, ends, settings) in cases {
        for setting in settings {
            let repo = &new_repository(&folder, &format!("{name}-{setting}"));
            let text = |lines: [&str; 3], side: usize| lines.join(separators[side]) + ends[side];
            fs::write(repo.join("a b"), text(["one", "two", "three"], 0)).unwrap();
            commit(repo, "Add");
            run(repo, &["config", "core.autocrlf", setting]);
            let changed = text(["ONE", "two", "THREE"], 1);
            fs::write(repo.join("a b"), &changed).unwrap();

            apply_lines(repo, Source::Unstaged, Action::Stage, &["three", "THREE"]);
            let expected = text(["one", "two", "THREE"], 0);
            assert_eq!(in_index(repo, "a b"), expected, "{name}, {setting}");
            assert_eq!(in_worktree(repo, "a b"), changed, "{name}, {setting}");
        }
    }
}

#[test]
fn lines_are_unstaged_discarded_and_reverted() {
    let folder = TempFolder::new("reverse");
    let repo = &new_repository(&folder, "repo");
    fs::write(repo.join("file"), "one\ntwo\nthree\n").unwrap();
    commit(repo, "Add");
    fs::write(repo.join("file"), "ONE\ntwo\nTHREE\n").unwrap();
    run(repo, &["add", "-A"]);

    apply_lines(repo, Source::Staged, Action::Unstage, &["one", "ONE"]);
    assert_eq!(in_index(repo, "file"), "one\ntwo\nTHREE\n");
    assert_eq!(in_worktree(repo, "file"), "ONE\ntwo\nTHREE\n");

    apply_lines(repo, Source::Unstaged, Action::Discard, &["one", "ONE"]);
    assert_eq!(in_index(repo, "file"), "one\ntwo\nTHREE\n");
    assert_eq!(in_worktree(repo, "file"), "one\ntwo\nTHREE\n");

    let hash = commit(repo, "Edit");
    let lines = ["three", "THREE"];
    apply_lines(repo, Source::Commit(hash), Action::Revert, &lines);
    assert_eq!(in_index(repo, "file"), "one\ntwo\nTHREE\n");
    assert_eq!(in_worktree(repo, "file"), "one\ntwo\nthree\n");

    // A new file goes into the index as one, but to revert its lines leaves it there.
    fs::write(repo.join("file"), "one\ntwo\nTHREE\n").unwrap();
    fs::write(repo.join("new"), "text\n").unwrap();
    run(repo, &["add", "-N", "new"]);
    apply_lines(repo, Source::Unstaged, Action::Stage, &["text"]);
    assert_eq!(in_index(repo, "new"), "text\n");
    let hash = commit(repo, "New");
    apply_lines(repo, Source::Commit(hash), Action::Revert, &["text"]);
    assert_eq!(in_worktree(repo, "new"), "");
}

/// Numbers that do not fit, more lines than a header counts, and every cut: an error or less of a diff, never a panic.
#[test]
fn a_hostile_diff_is_only_data() {
    let file = |rest: &str| format!("diff --git a/f b/f\n--- a/f\n+++ b/f\n{rest}\n-a\n+b\n");
    let hunks = |header: &str| parse(file(header).as_bytes(), false)[0].hunks.len();
    for (header, count) in [
        ("@@ -2147483646 +1 @@", 1),
        ("@@ -2147483647 +1 @@", 0),
        ("@@ -1 +1,2147483647 @@", 0),
        ("@@ --2147483648,-1 +1 @@", 0),
        ("@@ -2147483648,0 +1 @@", 0),
    ] {
        assert_eq!(hunks(header), count, "{header}");
    }

    // The line before the first one does not fit.
    let output = file("@@ --2147483648 +1 @@");
    let first = &parse(output.as_bytes(), false)[0];
    let removed = HashSet::from([(0, 0)]);
    let patch = build(first, &removed, Action::Stage);
    assert_eq!(patch, Err(BuildError::HunkOutOfRange));

    // The counts do not bound the lines of a combined hunk.
    let combined =
        b"diff --cc f\nsimilarity index 2147483648%\n@@@ -2147483647,0 -1 +1 @@@\n  a\n  b\n";
    let combined = &parse(combined, false)[0];
    let lines = combined.hunks[0].lines.iter().map(|line| line.old_line);
    assert!(lines.eq([Some(i32::MAX); 2]));
    assert_eq!(combined.similarity, None);

    let whole = [
        file("rename from \"\\303\\251\"\n@@ -1 +1 @@ x"),
        file("@@ -1,2 +1 @@\n\\ No newline"),
        "diff --cc \"a\\tb\"\n@@@ -1 -1 +1,2 @@@\n +a\n+ b\n--c\n".into(),
    ];
    let whole = whole.concat();
    let all: HashSet<_> = (0..4).map(|line| (0, line)).collect();
    for end in 0..=whole.len() {
        for file in parse(&whole.as_bytes()[..end], false) {
            let _ = build(&file, &all, Action::Stage);
            let _ = build(&file, &removed, Action::Unstage);
        }
    }
}

/// Git would write through the link. Nothing starts, else there would be another error.
#[test]
#[cfg(unix)]
fn a_patch_below_a_link_is_refused() {
    let folder = TempFolder::new("link");
    let repo = folder.0.join("repo");
    fs::create_dir(&repo).unwrap();
    std::os::unix::fs::symlink("..", repo.join("link")).unwrap();
    let apply = |path: &str, checks_links: bool| {
        let cwd = repo.to_str().unwrap();
        let links = checks_links.then(|| LinkGuard::new(cwd, false, PathRules::Posix));
        let paths = ["plain".into(), path.into()];
        let mut no_git = || GitCommand::new("/no/git", &repo, StopMode::KillTree);
        let never = &CancelToken::new();
        apply(
            &mut no_git,
            Action::Discard,
            Vec::new(),
            &paths,
            links,
            never,
        )
        .unwrap_err()
    };
    let refused = ApplyError::PathInsideLink("link/file".into());
    assert_eq!(apply("link/file", true), refused);
    let is_git = |error| matches!(error, ApplyError::Git(GitError::LaunchFailed(_)));
    assert!(is_git(apply("link/file", false)));
    assert!(is_git(apply("link", true)), "a link itself is fine");
}

#[test]
fn a_partial_clone_says_what_it_lacks() {
    let folder = TempFolder::new("partial");
    let repo = &new_repository(&folder, "repo");
    fs::write(repo.join("file"), "text\n").unwrap();
    commit(repo, "Add");
    run(repo, &["config", "uploadpack.allowFilter", "true"]);
    let path = repo.to_str().unwrap().replace('\\', "/");
    let url = format!("file:///{}", path.trim_start_matches('/'));
    let clone = &folder.0.join("clone");
    let to = clone.to_str().unwrap();
    let args = [
        "clone",
        "-q",
        "--filter=blob:none",
        "--no-checkout",
        &url,
        to,
    ];
    run(&folder.0, &args);

    let never = &CancelToken::new();
    // As the apps read: a git before 2.45 does not know GIT_NO_LAZY_FETCH.
    let offline = |repo: &Path| {
        let mut git = git(repo);
        git.env.push(("GIT_ALLOW_PROTOCOL".into(), "".into()));
        git
    };
    let file = |repo: &Path, path| read_file(&mut || offline(repo), "HEAD", path, never);
    let is_missing = |result: Result<_, DiffError>| match result {
        Err(DiffError::MissingObjects { stderr_tail }) => !stderr_tail.is_empty(),
        _ => false,
    };
    assert!(is_missing(file(clone, "file")));
    let source = query(Source::Commit("HEAD".into()));
    let diff = read_diff(&mut || offline(clone), &source, never);
    assert!(is_missing(diff));
    assert_eq!(file(repo, "file").unwrap(), b"text\n");

    // Without an object a whole repository is asked whether it is a partial clone. `second` changes that git.
    let missing = query(Source::Commit("0".repeat(39) + "1"));
    let read = |cancel: &CancelToken, second: &dyn Fn(&mut GitCommand)| {
        let mut count = 0;
        let mut gits = || {
            count += 1;
            let mut git = git(repo);
            if count == 2 {
                second(&mut git);
            }
            git
        };
        let error = read_diff(&mut gits, &missing, cancel).unwrap_err();
        assert_eq!(count, 2, "{error:?}");
        error
    };
    let is_failed = |error: &DiffError| matches!(error, DiffError::Git(GitError::Failed { .. }));
    let error = read(never, &|_| {});
    assert!(is_failed(&error), "{error:?}");
    // It cannot tell: that is no other error. Only a cancel is.
    let error = read(never, &|git| git.program = "/no/git".into());
    assert!(is_failed(&error), "{error:?}");
    let cancel = CancelToken::new();
    let error = read(&cancel, &|_| cancel.cancel());
    assert_eq!(error, DiffError::Git(GitError::Cancelled));
}

/// The index and a tree of a downloaded repository can name a commit as a file. Git would check its signature with the
/// repository's own program when it prints one.
#[test]
#[cfg(unix)]
fn a_commit_in_place_of_a_file_runs_nothing() {
    let folder = TempFolder::new("signed");
    let repo = &new_repository(&folder, "repo");
    fs::write(repo.join("file"), "text\n").unwrap();
    commit(repo, "Add");
    let (program, ran) = (folder.0.join("gpg"), folder.0.join("ran"));
    script::write(&program, &format!("echo x > '{}'", ran.display()));
    run(repo, &["config", "gpg.program", program.to_str().unwrap()]);
    run(repo, &["config", "format.pretty", "format:%G?"]);
    let tree = run(repo, &["rev-parse", "HEAD^{tree}"]);
    let who = "A <a@histq.invalid> 1700000000 +0000";
    let signature = "gpgsig -----BEGIN PGP SIGNATURE-----\n \n =x\n -----END PGP SIGNATURE-----";
    let signed = format!("tree {tree}\nauthor {who}\ncommitter {who}\n{signature}\n\nSigned\n");
    let args = ["hash-object", "-t", "commit", "-w", "--stdin"];
    let signed = &run_with(repo, &args, signed.as_bytes());
    let entries = format!("100644 {signed} 2\tfile\n100644 {signed} 0\tother\n");
    run(repo, &["update-index", "--force-remove", "file"]);
    run_with(repo, &["update-index", "--index-info"], entries.as_bytes());

    run(repo, &["show", signed]);
    assert!(ran.exists(), "git does not run it any more");
    fs::remove_file(&ran).unwrap();
    for (revision, path) in [(":2", "file"), ("", "other")] {
        let read = read_file(&mut || git(repo), revision, path, &CancelToken::new());
        assert!(read.is_err(), "{read:?}");
    }
    assert!(!ran.exists());
}

#[test]
fn a_preview_says_whether_a_patch_applies() {
    let folder = TempFolder::new("preview");
    let repo = &new_repository(&folder, "repo");
    fs::write(repo.join("file"), "1\n2\n3\n4\n5\n").unwrap();
    commit(repo, "Add");
    fs::write(repo.join("file"), "1\n2\nx\n4\n5\n").unwrap();
    let never = &CancelToken::new();
    let patch = working_tree(&mut || git(repo), Part::Unstaged, &[], never).unwrap();
    let ask = |patch: &[u8]| preview(&mut || git(repo), patch, None, never).unwrap();
    run(repo, &["checkout", "-q", "--", "file"]);

    // One path comes once, with the sum.
    let other = b"--- a/other\n+++ b/other\n@@ -1 +1 @@\n-a\n+b\n";
    let files = ask(&[&patch[..], other, &patch].concat()).files.into_iter();
    let files = files.map(|file| {
        let counts = (file.additions, file.deletions);
        (file.path, counts, file.is_binary)
    });
    let expected = [
        ("file".into(), (2, 2), false),
        ("other".into(), (1, 1), false),
    ];
    assert_eq!(files.collect::<Vec<_>>(), expected);

    let clean = ask(&patch);
    assert_eq!(clean.verdict, Verdict::Clean);
    assert_eq!((clean.mails.is_mailbox, clean.mails.mail_count), (false, 0));
    // The lines around it changed, but git still has the file from before.
    fs::write(repo.join("file"), "1\ny\n3\n4\n5\n").unwrap();
    commit(repo, "Edit");
    assert_eq!(ask(&patch).verdict, Verdict::ThreeWay);
    fs::remove_file(repo.join("file")).unwrap();
    commit(repo, "Remove");
    let Verdict::Fails(reason) = ask(&patch).verdict else {
        panic!("it applies");
    };
    assert!(reason.starts_with("error: "), "{reason}");

    let cut = &patch[..patch.len() - 1];
    assert_eq!((validate(&patch), validate(cut)), (Ok(false), Ok(true)));
    assert_eq!(validate(b"--- a\n+++ b"), Ok(true));
    let mode = b"diff --git a/f b/f\nold mode 100644\nnew mode 100755\n";
    assert_eq!(validate(mode), Ok(false));
    let apart = validate(b"--- a\n\n+++ b\n");
    assert_eq!(apart, Err(PatchFileError::NoDiff));
    let zero = [cut, b"\0"].concat();
    assert_eq!(validate(&zero), Err(PatchFileError::NotText));
    let long = vec![0; MAX_BYTES + 1];
    assert_eq!(validate(&long), Err(PatchFileError::TooLarge));
    let refused = preview(&mut || git(repo), b"text\n", None, never).unwrap_err();
    assert_eq!(refused, PatchFileError::NoDiff);
}

/// Git looks at the place before it refuses the path. Here a look does no harm, so the test counts the gits.
#[test]
fn a_preview_does_not_look_outside() {
    let folder = TempFolder::new("outside");
    let repo = &new_repository(&folder, "repo");
    fs::write(repo.join("file"), "a\n").unwrap();
    commit(repo, "Add");
    let cwd = repo.to_str().unwrap();
    let never = &CancelToken::new();
    let ask = |patch: &str| {
        let mut gits = 0;
        let mut new_git = || {
            gits += 1;
            git(repo)
        };
        let links = LinkGuard::new(cwd, false, PathRules::Windows);
        let shown = preview(&mut new_git, patch.as_bytes(), Some(links), never).unwrap();
        (shown.verdict, gits)
    };
    let refused = |path: &str| (Verdict::Fails(format!("error: invalid path '{path}'")), 2);
    let hunk = "@@ -1 +1 @@\n-a\n+b\n";
    let change = |path: &str| {
        let names =
            format!("diff --git \"a/{path}\" \"b/{path}\"\n--- \"a/{path}\"\n+++ \"b/{path}\"\n");
        names + hunk
    };
    let server = r"\\\\server.invalid\\share\\x";
    assert_eq!(ask(&change(server)), refused(&format!("\"{server}\"")));
    let behind_share = r"\\\\server.invalid\\share/x";
    let quoted = format!("\"{behind_share}\"");
    assert_eq!(ask(&change(behind_share)), refused(&quoted));
    assert_eq!(ask(&change("C:/x")), refused("C:/x"));
    assert_eq!(ask(&change("../x")), refused("../x"));
    // Only the old path leads away, and only in the second file.
    let from = format!("rename from \"{server}\"\nrename to new\n");
    let rename = format!("diff --git \"a/{server}\" b/new\nsimilarity index 100%\n{from}");
    let both = change("file") + &rename;
    assert_eq!(ask(&both), refused(&format!("\"{server}\"")));
    assert_eq!(ask(&change("file")), (Verdict::Clean, 3));
}

/// For the whitespace rules git opens the `.gitattributes` beside each path, and says that this one is wrong.
#[test]
fn a_listing_looks_at_no_path() {
    let folder = TempFolder::new("listing");
    let repo = &new_repository(&folder, "repo");
    fs::create_dir(folder.0.join("outside")).unwrap();
    fs::write(folder.0.join("outside/.gitattributes"), "[attr]foo text\n").unwrap();
    let old_and_new = "--- a/../outside/old\n+++ b/../outside/new\n@@ -1 +1 @@\n-a\n+b\n";
    let names = "rename from ../outside/old\nrename to ../outside/new\n";
    let patch = format!("diff --git a/../outside/old b/../outside/new\n{names}{old_and_new}");
    let patch = patch.as_bytes();
    let never = &CancelToken::new();
    // The guard would refuse the first two, and with them git finds the repository. The last is a user's own config.
    let gits = &mut || {
        let mut git = git(repo);
        for name in ["GIT_DIR", "GIT_COMMON_DIR"] {
            git.env.push((name.into(), repo.join(".git").into()));
        }
        let not_bare = "'core.bare'='false'";
        git.env
            .push(("GIT_CONFIG_PARAMETERS".into(), not_bare.into()));
        git.guard = Some(Arc::new(Guard::new(PathRules::Windows, None)));
        git
    };
    for (is_reversed, path) in [(false, "../outside/new"), (true, "../outside/old")] {
        let listed = listing(gits, patch, &[], is_reversed, never).unwrap();
        assert_eq!(listed.stderr_tail, "", "{is_reversed}");
        assert_eq!(listed.stdout, format!("1\t1\t{path}\0").as_bytes());

        // Git alone does look.
        let mut git = git(repo);
        let options = ["apply", "--numstat", if is_reversed { "-R" } else { "-z" }];
        git.args = options.map(Into::into).into();
        git.stdin = Some(patch.into());
        let looked = git.run(never).unwrap().stderr_tail;
        assert!(looked.contains("outside/.gitattributes"), "{looked}");
    }
    let listed = paths(gits, patch, &[], never).unwrap();
    assert_eq!(listed, b"../outside/new\0../outside/old\0");
}

/// The listing knows no repository, so also not how long its ids are.
#[test]
fn a_preview_works_with_sha256() {
    let folder = TempFolder::new("sha256");
    let repo = &folder.0.join("repo");
    fs::create_dir(repo).unwrap();
    run(
        repo,
        &["init", "-q", "-b", "main", "--object-format=sha256"],
    );
    run(repo, &["config", "core.autocrlf", "false"]);
    fs::write(repo.join("binary"), b"\0a\n").unwrap();
    fs::write(repo.join("text"), "a\n").unwrap();
    commit(repo, "Add");
    fs::write(repo.join("binary"), b"\0b\n").unwrap();
    fs::write(repo.join("text"), "b\n").unwrap();
    let never = &CancelToken::new();
    let patch = working_tree(&mut || git(repo), Part::Unstaged, &[], never).unwrap();
    run(repo, &["checkout", "-q", "--", "."]);

    let links = LinkGuard::new(repo.to_str().unwrap(), false, PathRules::HOST);
    let shown = preview(&mut || git(repo), &patch, Some(links), never).unwrap();
    assert_eq!(shown.verdict, Verdict::Clean);
    let files = shown.files.iter();
    let files = files.map(|file| (&file.path[..], file.additions, file.is_binary));
    let expected = [("binary", 0, true), ("text", 1, false)];
    assert_eq!(files.collect::<Vec<_>>(), expected);
}

/// `git apply --3way` runs them even for a check, but a preview is a read.
#[test]
fn a_preview_runs_no_merge_driver() {
    let folder = TempFolder::new("drivers");
    let repo = &new_repository(&folder, "repo");
    let write = |text: &str| {
        for name in ["one", "two"] {
            fs::write(repo.join(name), text).unwrap();
        }
    };
    fs::write(
        repo.join(".gitattributes"),
        "one merge=a=b.c'!\ntwo merge=two\n",
    )
    .unwrap();
    write("1\n2\n3\n");
    commit(repo, "Add");
    write("1\n2\nx\n");
    let never = &CancelToken::new();
    let patch = working_tree(&mut || git(repo), Part::Unstaged, &[], never).unwrap();
    write("y\n2\n3\n");
    commit(repo, "Edit");

    // One in the repository's config, and one in the environment, as the config of a profile is.
    run(repo, &["config", "merge.a=b.c'!.driver", "echo >ran-one"]);
    let gits = &mut || {
        let mut git = git(repo);
        let config = [
            ("GIT_CONFIG_COUNT", "1"),
            ("GIT_CONFIG_KEY_0", "merge.two.driver"),
            ("GIT_CONFIG_VALUE_0", "echo >ran-two"),
        ];
        let config = config.map(|(name, value)| (name.into(), value.into()));
        git.env.extend(config);
        git
    };
    let ran = || ["ran-one", "ran-two"].map(|name| repo.join(name).exists());
    let shown = preview(gits, &patch, None, never).unwrap();
    assert_eq!((shown.verdict, ran()), (Verdict::ThreeWay, [false; 2]));

    // No variable can hold this name, so nothing merges.
    let config = repo.join(".git/config");
    let before = fs::read(&config).unwrap();
    let odd = b"[merge \"\xff\"]\n\tdriver = false\n";
    fs::write(&config, [&before[..], odd].concat()).unwrap();
    let Verdict::Fails(reason) = preview(gits, &patch, None, never).unwrap().verdict else {
        panic!("it merged");
    };
    assert!(reason.starts_with("error: "), "{reason}");
    assert_eq!(ran(), [false; 2]);

    // Git alone does run them.
    let mut git = gits();
    git.args = ["apply", "--check", "--3way"].map(Into::into).into();
    git.stdin = Some(patch);
    git.run(never).unwrap();
    assert_eq!(ran(), [true; 2]);
}

/// Git looks for changes in a submodule with that one's own config, and so with its filters.
#[test]
fn a_comparison_runs_no_filter_of_a_submodule() {
    let folder = TempFolder::new("filter");
    let repo = &new_repository(&folder, "repo");
    let sub = &new_repository(&folder, "repo/sub");
    fs::write(sub.join(".gitattributes"), "* filter=own\n").unwrap();
    fs::write(sub.join("file"), "text\n").unwrap();
    commit(sub, "Add");
    commit(repo, "Add");
    run(sub, &["config", "filter.own.clean", "echo >../ran; cat"]);
    // As long as before, else git does not need the content.
    fs::write(sub.join("file"), "TEXT\n").unwrap();

    let never = &CancelToken::new();
    let gits = &mut || git(repo);
    let source = query(Source::Compare {
        base: "HEAD".into(),
        head: None,
    });
    let diff = read_diff(gits, &source, never).unwrap();
    assert!(!repo.join("ran").exists());
    let mut names = || read_changed_files(gits, "HEAD", None, never).unwrap();
    let changed = names();
    assert!(!repo.join("ran").exists());
    assert_eq!((&diff[..], &changed[..]), (&b""[..], &b""[..]));
    // Git alone does run it.
    run(repo, &["diff", "HEAD"]);
    assert!(repo.join("ran").exists());
    commit(sub, "Edit");
    assert_eq!(names(), b"M\0sub\0");
}

/// What is exported does the same again somewhere else, whatever the user set for their mails.
#[test]
fn exports_apply_again() {
    let folder = TempFolder::new("export");
    let repo = &new_repository(&folder, "repo");
    let never = &CancelToken::new();
    let gits = &mut || git(repo);
    let tree = |repo: &Path| run(repo, &["rev-parse", "HEAD^{tree}"]);

    // On a branch without a commit, against nothing.
    fs::write(repo.join("file"), "1\n2\n3\n").unwrap();
    run(repo, &["add", "-A"]);
    let patch = working_tree(gits, Part::All, &[], never).unwrap();
    let copy = &new_repository(&folder, "copy");
    run_with(copy, &["apply", "--index"], &patch);
    commit(repo, "Add");
    commit(copy, "Add");
    assert_eq!(tree(copy), tree(repo));

    fs::write(repo.join("file"), "1\nx\n3\n").unwrap();
    let edit = commit(repo, "Edit");
    fs::write(repo.join("binary"), b"\0\xff\n").unwrap();
    fs::rename(repo.join("file"), repo.join("new name")).unwrap();
    let rename = commit(repo, "Rename");
    for (name, value) in [
        ("format.coverLetter", "true"),
        ("format.signature", "Ada"),
        ("format.attach", "true"),
        ("diff.noprefix", "true"),
    ] {
        run(repo, &["config", name, value]);
    }
    let am = |patch: &[u8]| run_with(copy, &["am", "-q", "--no-gpg-sign"], patch);
    let series = commits(gits, &[rename.clone(), edit.clone()], never).unwrap();
    let shown = preview(&mut || git(copy), &series, None, never).unwrap();
    assert_eq!((shown.mails.is_mailbox, shown.mails.mail_count), (true, 2));
    let is_binary = |path| {
        shown
            .files
            .iter()
            .find(|file| file.path == path)
            .unwrap()
            .is_binary
    };
    assert_eq!((is_binary("binary"), is_binary("file")), (true, false));
    am(&series);
    assert_eq!(tree(copy), tree(repo));
    let subjects = run(copy, &["log", "--format=%s"]);
    assert_eq!(subjects, "Rename\nEdit\nAdd");

    // One of them alone, and of the other one file after another.
    run(copy, &["reset", "-q", "--hard", "HEAD~2"]);
    am(&commits(gits, std::slice::from_ref(&edit), never).unwrap());
    let source = FileSource::Commit(rename);
    am(&file(gits, "new name", Some("file"), &source, never).unwrap());
    assert!(!copy.join("binary").exists());
    am(&file(gits, "binary", None, &source, never).unwrap());
    assert_eq!(tree(copy), tree(repo));

    // Staged, unstaged and untracked at once.
    fs::write(repo.join("new name"), "1\nstaged\n3\n").unwrap();
    run(repo, &["add", "-A"]);
    fs::write(repo.join("binary"), b"\0\xfe\n").unwrap();
    fs::write(repo.join("a new"), "text").unwrap();
    let patch = working_tree(gits, Part::All, &["a new".into()], never).unwrap();
    run_with(copy, &["apply", "--index"], &patch);
    commit(repo, "All");
    commit(copy, "All");
    assert_eq!(tree(copy), tree(repo));

    let nothing = Err(PatchFileError::NothingToExport);
    assert_eq!(working_tree(gits, Part::Staged, &[], never), nothing);
    assert_eq!(commits(gits, &[], never), nothing);
    let invalid = commits(gits, &[edit, "--all".into()], never);
    assert_eq!(invalid, Err(PatchFileError::InvalidObjectId { index: 1 }));
    let source = FileSource::Commit("HEAD".into());
    let invalid = file(gits, "binary", None, &source, never);
    assert_eq!(invalid, Err(PatchFileError::InvalidObjectId { index: 0 }));
    let gone = file(gits, "gone", None, &FileSource::Untracked, never);
    let is_failed = matches!(gone, Err(PatchFileError::Git(GitError::Failed { .. })));
    assert!(is_failed, "{gone:?}");
}

/// The exact commands, which are those of both apps before: what a repository names, as a path or a revision, is never
/// an option or a pattern, and nothing but git itself runs for a read.
#[test]
#[cfg(unix)]
fn each_command_is_as_it_was() {
    let folder = TempFolder::new("commands");
    let program = folder.0.join("git");
    // `rev-parse` finds nothing once there is a file `unborn`.
    let script = r#"printf '%s|' "$@" >> log; echo >> log; /bin/cat > /dev/null
        case "$1" in
            rev-parse) [ ! -e unborn ] || exit 1; echo ' parent ';;
            hash-object) echo tree;;
            *) echo x;;
        esac"#;
    script::write(&program, script);
    let gits = &mut || GitCommand::new(&program, &folder.0, StopMode::KillTree);
    let never = &CancelToken::new();
    let check = |expected: &[&str]| {
        let log = fs::read_to_string(folder.0.join("log")).unwrap();
        fs::remove_file(folder.0.join("log")).unwrap();
        assert_eq!(log.lines().collect::<Vec<_>>(), expected);
    };
    let format =
        "--no-color|--no-ext-diff|--no-textconv|--src-prefix=a/|--dst-prefix=b/|--no-relative|-M";
    let clean = "--ignore-submodules=dirty";

    let mut read = |source, path: Option<&str>, context, ignores_whitespace| {
        let query = Query {
            source,
            paths: path.into_iter().map(Into::into).collect(),
            context,
            ignores_whitespace,
        };
        read_diff(gits, &query, never).unwrap();
    };
    let compare = |head: Option<&str>| Source::Compare {
        base: "--output=x".into(),
        head: head.map(Into::into),
    };
    let diff = &format!("--literal-pathspecs|diff|{format}");
    let cached = &format!("--literal-pathspecs|diff|--cached|{format}");
    let tree = &format!(
        "--literal-pathspecs|diff-tree|-r|-p|--root|--diff-merges=first-parent|--no-commit-id|{format}"
    );
    read(Source::Unstaged, Some("-rf"), Some(0), true);
    check(&[&format!("{diff}|-U1|-w|{clean}|--|-rf|")]);
    read(Source::Unstaged, None, None, false);
    check(&[&format!("{diff}|{clean}|--|")]);
    read(Source::Staged, Some("*"), Some(10_000_000), true);
    check(&[&format!("{cached}|-U10000000|-w|{clean}|--|*|")]);
    read(Source::Commit("--all".into()), Some("a"), Some(3), true);
    check(&[&format!("{tree}|-U3|-w|--end-of-options|--all|--|a|")]);
    read(compare(Some("b")), Some("a"), Some(-1), true);
    check(&[&format!(
        "{diff}|-U1|-w|--end-of-options|--output=x|b|--|a|"
    )]);
    // The one place that is not as it was: git looked for changes in submodules, with their own filters.
    read(compare(None), None, None, false);
    check(&[&format!("{diff}|{clean}|--end-of-options|--output=x|--|")]);

    let mut read = |source| read_patch(gits, &source, never).unwrap();
    read(PatchSource::Unstaged);
    check(&[&format!("{diff}|{clean}|--|")]);
    read(PatchSource::Staged);
    check(&[&format!("{cached}|{clean}|--|")]);
    read(PatchSource::Commit("a".into()));
    check(&[&format!("{tree}|--end-of-options|a|--|")]);
    let (base, head) = ("-a".into(), "b".into());
    read(PatchSource::Branch { base, head });
    check(&[&format!("{diff}|{clean}|--end-of-options|-a...b|--|")]);
    let parent = "rev-parse|-q|--verify|HEAD^^{commit}|";
    let empty_tree = "hash-object|-t|tree|--stdin|";
    let against = |id| format!("{cached}|{clean}|--end-of-options|{id}|--|");
    read(PatchSource::StagedAgainstParent);
    check(&[parent, &against("parent")]);
    fs::write(folder.0.join("unborn"), "").unwrap();
    read(PatchSource::StagedAgainstParent);
    check(&[parent, empty_tree, &against("tree")]);

    let names = "diff|--no-color|--no-ext-diff|--no-textconv|--no-relative|--name-status|-z|-M";
    read_changed_files(gits, "-a", Some("b"), never).unwrap();
    check(&[&format!("{names}|--end-of-options|-a|b|--|")]);
    read_changed_files(gits, "-a", None, never).unwrap();
    check(&[&format!("{names}|{clean}|--end-of-options|-a|--|")]);
    for (revision, object) in [("", ":0:2:a"), (":2", ":2:2:a"), ("-x", "-x:2:a")] {
        read_file(gits, revision, "2:a", never).unwrap();
        check(&[&format!("cat-file|blob|--end-of-options|{object}|")]);
    }

    for (action, options) in [
        (Action::Stage, "--cached"),
        (Action::Unstage, "--cached|-R"),
        (Action::Discard, "-R"),
        (Action::Revert, "-R"),
    ] {
        apply(gits, action, Vec::new(), &[], None, never).unwrap();
        check(&[&format!("apply|{options}|--whitespace=nowarn|")]);
    }

    let mail = "--no-cover-letter|--no-base|--no-signoff|--no-thread|--no-attach|--no-signature";
    let series = format!("format-patch|--stdout|--binary|{mail}|{format}");
    let (first, second) = ("a".repeat(40), "B".repeat(4));
    commits(gits, &[first.clone(), second.clone()], never).unwrap();
    check(&[&format!(
        "{series}|--no-walk=unsorted|--end-of-options|{first}|{second}|"
    )]);
    commits(gits, std::slice::from_ref(&first), never).unwrap();
    check(&[&format!("{series}|-1|--end-of-options|{first}|")]);

    let whole = &format!("{diff}|--binary|{clean}");
    let new_file = &format!("diff|--no-index|{format}|--binary|--|/dev/null|-n|");
    let mut export = |part| working_tree(gits, part, &["-n".into()], never).unwrap();
    export(Part::Unstaged);
    check(&[&format!("{whole}|--|"), new_file]);
    export(Part::Staged);
    check(&[&format!("{whole}|--cached|--|")]);
    export(Part::All);
    let head = "rev-parse|-q|--verify|HEAD^{commit}|";
    let all = &format!("{whole}|--end-of-options|tree|--|");
    check(&[head, empty_tree, all, new_file]);

    let mut export = |source, original_path| {
        file(gits, "-n", original_path, &source, never).unwrap();
    };
    export(FileSource::Unstaged, None);
    check(&[&format!("{whole}|--|-n|")]);
    export(FileSource::Staged, Some("-o"));
    check(&[&format!("{whole}|--cached|--|-o|-n|")]);
    export(FileSource::Untracked, None);
    check(&[new_file]);
    export(FileSource::Commit(first.clone()), Some("-o"));
    let one = "--literal-pathspecs|format-patch|-1|--no-walk|--stdout|--binary";
    check(&[&format!(
        "{one}|{mail}|{format}|--end-of-options|{first}|--|-o|-n|"
    )]);

    // A patch that applies costs no listing of the merge drivers.
    preview(gits, b"diff --git a/a b/a\n", None, never).unwrap();
    let listing = "-c|core.bare=true|apply|--numstat|-z|";
    check(&[listing, "apply|--check|--whitespace=nowarn|"]);
}
