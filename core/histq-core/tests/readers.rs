//! The readers of git's output: hostile records, which no git writes, and a small real repository.

#[cfg(unix)]
mod script;

use std::ffi::OsString;
use std::fmt::Debug;
use std::path::{Path, PathBuf};
use std::time::Duration;
use std::{env, fs, process};

use histq_core::base::paths::PathRules;
use histq_core::process::{CancelToken, GitCommand, GitError, StopMode};
use histq_core::read::history::{
    BlameBatch, BlameParser, HistoryPage, HistoryParser, HistoryQuery, parse_blame, read_blame,
    read_blame_batches, read_history,
};
use histq_core::read::refs::{
    Head, RefsOutput, Worktrees, parse_reflog, parse_refs, parse_stashes, parse_worktrees,
    read_reflog, read_refs, read_stashes, read_worktrees,
};
use histq_core::read::stats::{parse_commit_stats, read_commit_stats};
use histq_core::read::status::{Status, parse_status, read_status};

/// Never passes in a test.
const LONG: Duration = Duration::from_secs(3600);

/// What is no printable ASCII goes as `\xcc` and the like, so that nothing is lost.
fn text(bytes: impl AsRef<[u8]>) -> String {
    bytes.as_ref().escape_ascii().to_string()
}

fn text_or(bytes: Option<impl AsRef<[u8]>>) -> String {
    bytes.map_or("-".into(), text)
}

fn number_or(number: Option<i64>) -> String {
    number.map_or("-".into(), |number| number.to_string())
}

fn assert_all<T: Debug>(cases: &[(T, &[&str])], read: impl Fn(&T) -> Vec<String>) {
    for (input, expected) in cases {
        assert_eq!(read(input), *expected, "{input:?}");
    }
}

/// `bytes` with a hash for every `A` and `B`.
fn with_hashes(bytes: &[u8]) -> Vec<u8> {
    let mut output = Vec::new();
    for &byte in bytes {
        match byte {
            b'A' | b'B' => output.extend([byte.to_ascii_lowercase(); 40]),
            _ => output.push(byte),
        }
    }
    output
}

/// `text` with the letters of `with_hashes` for its hashes.
fn short(text: String) -> String {
    text.replace(&"a".repeat(40), "A")
        .replace(&"b".repeat(40), "B")
}

// MARK: - Hostile records

fn status_lines(status: &Status<'_>) -> Vec<String> {
    let branch = &status.branch;
    let mut lines = vec![format!(
        "{} {} {} {} {}",
        text_or(branch.commit),
        text_or(branch.name),
        text_or(branch.upstream),
        number_or(branch.ahead),
        number_or(branch.behind)
    )];
    lines.extend(status.entries.iter().map(|entry| {
        format!(
            "{:?} {}{} {} from {} {} {}",
            entry.kind,
            char::from(entry.index),
            char::from(entry.worktree),
            text(entry.path),
            text_or(entry.original_path),
            number_or(entry.similarity),
            entry.is_submodule
        )
    }));
    lines
}

#[test]
fn a_status_takes_hostile_records() {
    let cases: [(&[u8], &[&str]); 7] = [
        (b"", &["- - - - -"]),
        (
            b"# branch.oid (initial)\0# branch.head \xcc\x81x\0# branch.upstream \xff/a\r\n\0\
              # branch.ab +3 -0\0",
            &[r"- \xcc\x81x \xff/a\r\n 3 0"],
        ),
        // Without a value, and with a number that is too big for 64 bits.
        (
            b"# branch.head\0# branch.oid \0# branch.ab +99999999999999999999 -4294967296\0",
            &["- - - - 4294967296"],
        ),
        (
            b"# branch.head (detached)\0# branch.ab +1 -2 -3\0#\0",
            &["- - - - -"],
        ),
        (
            b"1 .M N... 1 1 1 a a \xcc\x81 b\xff\0\x31 M. S.M. 1 1 1 a a\0\
              1 MM? S.M. 1 1 1 a a -rf\r\n\0u UZ N... 1 1 1 1 a a a c\0",
            &[
                "- - - - -",
                r"Ordinary .M \xcc\x81 b\xff from - - false",
                r"Ordinary .. -rf\r\n from - - true",
                "Unmerged U. c from - - false",
            ],
        ),
        // The old path belongs to its record also when that is cut, and may look like one.
        (
            b"2 R. N... 1 1 1 a a R100 new\0? old\0\x32 R. N...\0? old\0\
              2 .C N... 1 1 1 a a C99999999999999999999 c",
            &[
                "- - - - -",
                "Renamed R. new from ? old 100 false",
                "Copied .C c from - - false",
            ],
        ),
        (
            b"? \0?\0! \xcc\x81\0x y\0? \n",
            &[
                "- - - - -",
                r"Ignored .. \xcc\x81 from - - false",
                r"Untracked .. \n from - - false",
            ],
        ),
    ];
    assert_all(&cases, |output| status_lines(&parse_status(output)));
}

fn ref_lines(refs: &[u8]) -> Vec<String> {
    let output = RefsOutput {
        refs: with_hashes(refs),
        head_ref: b"refs/heads/\xcc\x81\r\n".into(),
        head_commit: Vec::new(),
    };
    let refs = parse_refs(&output);
    assert_eq!(refs.head, Head::Unborn { name: b"\xcc\x81" });
    let locals = refs.local_branches.iter().map(|branch| {
        format!(
            "{} {} {} {}/{} {} {} {}",
            text(branch.name),
            text(branch.commit),
            text_or(branch.upstream),
            branch.ahead,
            branch.behind,
            branch.is_upstream_gone,
            branch.is_head,
            number_or(branch.tip_time)
        )
    });
    let remotes = refs.remote_branches.iter().map(|branch| {
        let (name, remote) = (text(branch.name), text(branch.remote));
        format!("{name} of {remote} {}", number_or(branch.tip_time))
    });
    let tags = refs.tags.iter().map(|tag| {
        let (name, target) = (text(tag.name), text(tag.target));
        let (is_annotated, commit) = (tag.is_annotated, text_or(tag.commit));
        format!("tag {name} {target} {is_annotated} {commit}")
    });
    locals.chain(remotes).chain(tags).map(short).collect()
}

#[test]
fn refs_take_hostile_records() {
    let cases: [(&[u8], &[&str]); 4] = [
        (
            b"refs/heads/\xcc\x81\x1fA\x1fcommit\x1f\x1f\x1f\xcc\x81\x1fahead 4294967296, behind 2\x1f\x1f-5\n\
              refs/heads/\xff\x1fA\x1fcommit\x1f\x1f\x1f\x1fgone\x1f\x1f99999999999999999999\r\n",
            &[
                r"\xcc\x81 A \xcc\x81 4294967296/2 false true -5",
                r"\xff A - 0/0 true false -",
            ],
        ),
        // Cut, and one without a date and with counts that are none.
        (
            b"refs/heads/cut\x1fA\x1fcommit\x1f\x1f\x1f\x1f\n\
              refs/heads/b\x1f\x1f\x1f\x1f\x1f\x1fahead 99999999999999999999, behind x,,\x1f\n\n",
            &["b  - 0/0 false false -"],
        ),
        (
            b"refs/remotes/\xcc\x81/a/b\x1fA\x1fcommit\x1f\x1f\x1f\x1f\x1f\x1f0x1\n\
              refs/remotes/o/b\x1fA\x1fcommit\x1f\x1f\x1f\x1f\x1frefs/remotes/o/a\x1f1\n\
              refs/remotes/\x1fA\x1fcommit\x1f\x1f\x1f\x1f\x1f\x1f99999999999999999999\n",
            &[
                r"\xcc\x81/a/b of \xcc\x81 -",
                " of  9223372036854775807",
            ],
        ),
        (
            b"refs/tags/a\x1fA\x1ftag\x1fB\x1fcommit\x1f\x1f\x1f\n\
              refs/tags/t\x1fA\x1ftag\x1fB\x1ftree\x1f\x1f\x1f\n\
              refs/tags/l\x1fA\x1fcommit\x1f\x1f\x1f\x1f\x1f\n\
              refs/notes/n\x1fA\x1fcommit\x1f\x1f\x1f\x1f\x1f\n",
            &["tag a A true B", "tag t A true -", "tag l A false A"],
        ),
    ];
    assert_all(&cases, |output| ref_lines(output));
}

#[test]
fn a_reflog_and_stashes_take_hostile_records() {
    let reflog: [(&[u8], &[&str]); 1] = [(
        b"A\x1f@{7}\x1fcommit: \xcc\x81: \xff\x1f\r\n\0\0A\x1f@{7}\0a1\x1f@{7}\x1fx: y\0\
          A\x1f@{nan}\x1fx: y\0B\x1f}{{-99999999999999999999}\x1f:\xcc\x81 x\0A\x1f@7\x1fx\0A\x1f7}\x1fx",
        &[
            r"0 A 7 [commit] \xcc\x81: \xff\x1f\r\n",
            r"4 B -9223372036854775807 [] :\xcc\x81 x",
        ],
    )];
    assert_all(&reflog, |output| {
        let output = with_hashes(output);
        let entries = parse_reflog(&output).into_iter().map(|entry| {
            let (hash, action) = (text(entry.hash), text(entry.action));
            let (index, time, message) = (entry.index, entry.time, text(entry.message));
            short(format!("{index} {hash} {time} [{action}] {message}"))
        });
        entries.collect()
    });

    let stashes: [(&[u8], &[&str]); 1] = [(
        b"A\x1fB  x \xff\x1f1e3\x1f\xcc\x81 a\x1fb\r\nA\x1f \x1f1\x1fno parent\nA\x1fB\x1f1\n\
          x\x1fB\x1f1\x1fno hash\nB\x1fA\x1f5\x1f",
        &[r"A on B x,\xff 0 \xcc\x81 a\x1fb\r", "B on A  5 "],
    )];
    assert_all(&stashes, |output| {
        let output = with_hashes(output);
        let stashes = parse_stashes(&output).into_iter().map(|stash| {
            let (hash, base, message) = (text(stash.hash), text(stash.base), text(stash.message));
            let others: Vec<_> = stash.other_parents.iter().map(text).collect();
            let (others, time) = (others.join(","), stash.time);
            short(format!("{hash} on {base} {others} {time} {message}"))
        });
        stashes.collect()
    });
}

fn worktree_lines(worktrees: &Worktrees<'_>) -> Vec<String> {
    let lines = worktrees.list.iter().map(|worktree| {
        format!(
            "{} {} {} {} {} {} {} {}",
            text(worktree.path),
            text_or(worktree.head),
            text_or(worktree.branch),
            worktree.is_detached,
            worktree.is_bare,
            text_or(worktree.lock_reason),
            text_or(worktree.prunable_reason),
            worktree.is_main
        )
    });
    lines.chain([worktrees.refused.to_string()]).collect()
}

#[test]
fn worktrees_take_hostile_records() {
    let cases: [(&[u8], &[&str]); 3] = [
        (b"", &["0"]),
        (
            b"HEAD 1\0\0worktree \xcc\x81 \xff\r\n\0HEAD 000\0bare\0locked\0\0\0\
              worktree b\0HEAD 01\0branch \xcc\x81\0locked \xcc\x81 x\0prunable y\0detached\0what",
            &[
                r"\xcc\x81 \xff\r\n - - false true  - true",
                r"b 01 \xcc\x81 true false \xcc\x81 x y false",
                "0",
            ],
        ),
        (
            b"worktree\0\0worktree b",
            &[
                " - - false false - - true",
                "b - - false false - - false",
                "0",
            ],
        ),
    ];
    assert_all(&cases, |output| {
        worktree_lines(&parse_worktrees(output, None))
    });

    let paths = [
        r"\\server\share",
        "C:/main",
        "//server/share",
        r"\\?\C:\wt",
        r"\\.\pipe\wt",
        r"\??\C:\wt",
        "relative",
        "/rooted",
        "C:relative",
        "",
        r"d:\ok",
    ];
    let output = paths.map(|path| format!("worktree {path}\0\0")).concat();
    for (rules, expected) in [
        (PathRules::Windows, ["C:/main", r"d:\ok"]),
        (PathRules::Posix, ["//server/share", "/rooted"]),
    ] {
        let worktrees = parse_worktrees(output.as_bytes(), Some(rules));
        let kept = worktrees.list.iter().map(|worktree| worktree.path);
        assert!(kept.eq(expected.map(str::as_bytes)), "{rules:?}");
        assert_eq!(worktrees.refused, paths.len() - expected.len());
        // The first one was refused.
        assert!(worktrees.list.iter().all(|worktree| !worktree.is_main));
    }
}

#[test]
fn commit_stats_take_hostile_records() {
    let cases: [(&[u8], &[&str]); 4] = [
        (b"1\t2\tno commit\0", &[]),
        (
            b"\x1ea\x1fp\0\n-\t-\timg\0\x33\t1\t\0\x1eold\0\xcc\x81new\0\x31\t0\ta\tb\xff\r\n\0\
              \x1eb\x1fp\x1f q\0\x1ec",
            &[
                r"a false: -/- img from -; 3/1 \xcc\x81new from \x1eold; 1/0 a\tb\xff\r\n from -; ",
                "b true: ",
                "c false: ",
            ],
        ),
        (
            b"\x1ea\0\n4294967296\t99999999999999999999\tx\0\x31\t2\0\x31 2 y\0",
            &["a false: 4294967296/- x from -; "],
        ),
        // A rename without its new path.
        (
            b"\x1ea\0\n1\t2\ty\0\x31\t2\t\0old",
            &["a false: 1/2 y from -; "],
        ),
    ];
    assert_all(&cases, |output| {
        let commits = parse_commit_stats(output);
        let lines = commits.iter().map(|commit| {
            let files = commit.files.iter().map(|file| {
                let (added, deleted) = (number_or(file.added), number_or(file.deleted));
                let (path, old_path) = (text(file.path), text_or(file.old_path));
                format!("{added}/{deleted} {path} from {old_path}; ")
            });
            let files: String = files.collect();
            format!("{} {}: {files}", text(commit.hash), commit.is_merge)
        });
        lines.collect()
    });
}

/// `<subject> <author time> <status> <path> from <old path>` of every commit.
fn history_lines(pages: &[HistoryPage]) -> Vec<String> {
    let mut lines = Vec::new();
    for page in pages {
        assert_eq!(page.commits.len(), page.files.len());
        for (commit, file) in page.commits.commits().zip(&page.files) {
            lines.push(format!(
                "{} {} {} {} from {}",
                commit.subject(),
                commit.author_time(),
                file.status.map_or('-', char::from),
                text(&file.path),
                text_or(file.old_path.as_ref())
            ));
        }
    }
    lines
}

#[test]
fn a_file_history_takes_hostile_records() {
    let cases: [(&[u8], &[&str]); 4] = [
        (b"", &[]),
        // The path of a rename may look like a commit. A merge keeps the path, below the rename the old one.
        (
            b"\x1eA\x1fB B\x1f1\x1f1\x1f\x1f\x1f\x1f\x1fmerge\0\
              \x1eB\x1fA\x1f2\x1f2\x1f\x1f\x1f\x1f\x1frename\0\nR100\0\x1e\xcc\x81\xff\0new\r\n\0M\0other\0\
              \x1eA\x1f\x1f3\x1f3\x1f\x1f\x1f\x1f\x1fold\0",
            &[
                "merge 1 - now from -",
                r"rename 2 R new\r\n from \x1e\xcc\x81\xff",
                r"old 3 - \x1e\xcc\x81\xff from -",
            ],
        ),
        // No hash, no date, and the files of both; then a date that is too big, and an empty record before a file.
        (
            b"\x1ea1\x1f\x1f1\x1f1\0\nM\0lost\0\x1eA\x1f\x1fnan\x1f1\0\nM\0lost\0\
              \x1eA\x1f\x1f99999999999999999999\x1f1\x1fname\0\0M\0not a file",
            &[" 9223372036854775807 - now from -"],
        ),
        (
            b"\x1eA\x1f\x1f1\x1f1\x1f\x1f\x1f\x1f\x1f\xff\r\n\0\nC1\0cut",
            &["\u{fffd}\r\n 1 C cut from -"],
        ),
    ];
    assert_all(&cases, |output| {
        let output = with_hashes(output);
        let mut pages = Vec::new();
        let mut parser = HistoryParser::new("now", 1, LONG, |page| pages.push(page));
        for token in output.split(|&byte| byte == 0) {
            parser.feed(token);
        }
        parser.finish();
        // The first page is full, all else waits for the end.
        let sizes: Vec<_> = pages.iter().map(|page| page.files.len()).collect();
        assert!(matches!(sizes[..], [] | [1] | [1, _]), "{sizes:?}");
        history_lines(&pages)
    });
}

/// `<final line>+<count> <original line> <hash> <author> <author time> <summary>` of every run.
fn blame_lines(batches: &[BlameBatch]) -> Vec<String> {
    let mut commits = Vec::new();
    let mut lines = Vec::new();
    for batch in batches {
        commits.extend(&batch.commits);
        for run in &batch.runs {
            let commit = commits[run.commit as usize];
            let (hash, author) = (commit.hash, text(&commit.author));
            let (time, summary) = (commit.author_time, text(&commit.summary));
            let (line, count, original) = (run.final_line, run.count, run.original_line);
            lines.push(short(format!(
                "{line}+{count} {original} {hash} {author} {time} {summary}"
            )));
        }
    }
    lines
}

#[test]
fn a_blame_takes_hostile_records() {
    let cases: [(&[u8], &[&str]); 5] = [
        // The third run is of a known commit, whose details came once and stay.
        (
            b"A 1 2 3\nauthor \xcc\x81\nauthor-time 7\nsummary B 1 1 1\nboundary\nfilename \xcc\x81x\n\
              B 1 9 1\nauthor \xff\r\nfilename x\nA 4 5 1\nauthor other\nfilename x\n",
            &[
                r"2+3 1 A \xcc\x81 7 B 1 1 1",
                r"9+1 1 B \xff\r 0 ",
                r"5+1 4 A \xcc\x81 7 B 1 1 1",
            ],
        ),
        // Numbers over 32 bits, a last line over them, a sign, and not three numbers.
        (
            b"A 1 2147483648 1\nfilename x\nA 2147483647 1 2\nfilename x\n\
              A 1 99999999999999999999 1\nfilename x\nA 1 -1 1\nfilename x\n\
              A 1 1\nfilename x\nA 1 1 1\r\nfilename x\n",
            &[],
        ),
        (
            b"A 2147483647 1 1\nauthor-time 99999999999999999999\nfilename x\n",
            &["1+1 2147483647 A  9223372036854775807 "],
        ),
        (b"A 1 1 1\nauthor cut\nfilename", &[]),
        (b"filename x\nx 1 1 1\nfilename x\n", &[]),
    ];
    assert_all(&cases, |output| {
        let output = with_hashes(output);
        let mut batches = Vec::new();
        let mut parser = BlameParser::new(LONG, |batch| batches.push(batch));
        for line in output.split(|&byte| byte == b'\n') {
            parser.feed(line);
        }
        parser.finish();
        assert!(batches.len() <= 1);
        blame_lines(&batches)
    });

    let output = with_hashes(
        b"A 1 1 2\nauthor \xcc\x81\nfilename x\n\t\xff\r\nA 2 2\n\t\nB 2147483648 3 1\nauthor lost\n\tlost\n\
          B 5 3 1\nsummary late\n\tA 1 1 1\nA 9 4 1\n",
    );
    let blame = parse_blame(&output);
    let lines = blame.lines.iter().map(|line| {
        let commit = &blame.commits[line.commit as usize];
        let (hash, author, summary) = (commit.hash, text(&commit.author), text(&commit.summary));
        let (at, original, text) = (line.final_line, line.original_line, text(line.text));
        short(format!("{at} {original} {hash} {author} {summary} {text}"))
    });
    let expected = [
        r"1 1 A \xcc\x81  \xff\r",
        r"2 2 A \xcc\x81  ",
        "3 5 B  late A 1 1 1",
    ];
    assert_eq!(lines.collect::<Vec<_>>(), expected);
}

// MARK: - A real repository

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

/// Git in `repo`, without a config of the user or the system.
fn git(repo: &Path) -> GitCommand {
    let mut variables: Vec<(OsString, OsString)> = [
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

/// Runs git and gives its output without the final newline.
fn run(repo: &Path, args: &[&str]) -> String {
    let mut git = git(repo);
    git.args = args.iter().map(Into::into).collect();
    let output = git.run(&CancelToken::new()).unwrap();
    String::from_utf8(output.stdout).unwrap().trim_end().into()
}

/// Adds every change and gives the hash of the new commit.
fn commit(repo: &Path, message: &str) -> String {
    run(repo, &["add", "-A"]);
    run(repo, &["commit", "-q", "--no-gpg-sign", "-m", message]);
    run(repo, &["rev-parse", "HEAD"])
}

fn read_status_lines(repo: &Path) -> Vec<String> {
    let output = read_status(git(repo), &CancelToken::new()).unwrap();
    status_lines(&parse_status(&output))
}

/// Every reader that runs git, on a repository with one of each: a rename, a branch ahead of its upstream, an annotated
/// tag, a stash and a linked worktree.
#[test]
fn a_real_repository_is_read() {
    let folder = TempFolder::new("readers");
    let repo = &folder.0.join("repo");
    fs::create_dir(repo).unwrap();
    let never = &CancelToken::new();
    let git = || git(repo);

    // On a branch without a commit.
    run(repo, &["init", "-q", "-b", "main"]);
    let refs = read_refs(git, never).unwrap();
    assert_eq!(parse_refs(&refs).head, Head::Unborn { name: b"main" });
    assert_eq!(read_status_lines(repo), ["- main - - -"]);

    fs::write(repo.join("old name"), "1\n2\n3\n4\n5\n").unwrap();
    let first = commit(repo, "Add");
    fs::rename(repo.join("old name"), repo.join("new")).unwrap();
    let rename = commit(repo, "Rename");
    fs::write(repo.join("new"), "1\n2\nx\n4\n5\n").unwrap();
    let edit = commit(repo, "Edit");
    let origin = "refs/remotes/origin/main";
    run(repo, &["update-ref", origin, &first]);
    run(repo, &["symbolic-ref", "refs/remotes/origin/HEAD", origin]);
    for (name, value) in [
        ("remote.origin.url", "nowhere"),
        ("remote.origin.fetch", "+refs/heads/*:refs/remotes/origin/*"),
        ("branch.main.remote", "origin"),
        ("branch.main.merge", "refs/heads/main"),
    ] {
        run(repo, &["config", name, value]);
    }
    run(repo, &["tag", "-a", "--no-sign", "v1", "-m", "v1", &first]);
    fs::write(repo.join("new"), "stashed\n").unwrap();
    run(repo, &["stash", "push", "-q", "-m", "tweaks"]);
    run(
        repo,
        &["worktree", "add", "-q", "--detach", "../linked", &first],
    );

    let refs = read_refs(git, never).unwrap();
    let refs = parse_refs(&refs);
    let commit = edit.as_bytes();
    assert_eq!(
        refs.head,
        Head::Branch {
            name: b"main",
            commit
        }
    );
    let [main] = &refs.local_branches[..] else {
        panic!("{:?}", refs.local_branches);
    };
    assert_eq!((main.name, main.commit), (&b"main"[..], commit));
    assert_eq!(main.upstream, Some(&b"origin/main"[..]));
    assert_eq!((main.ahead, main.behind, main.is_head), (2, 0, true));
    assert_eq!(main.tip_time, Some(1_700_000_001));
    let remotes = refs.remote_branches.iter().map(|branch| branch.ref_name);
    assert!(remotes.eq([origin.as_bytes()]), "without HEAD");
    let tag = &refs.tags[0];
    assert!(tag.is_annotated && tag.target != first.as_bytes());
    assert_eq!(tag.commit, Some(first.as_bytes()));

    let reflog = read_reflog(git(), never).unwrap();
    let reflog = parse_reflog(&reflog);
    let last = reflog.last().unwrap();
    assert_eq!((last.index, last.time), (reflog.len() - 1, 1_700_000_001));
    assert_eq!(last.hash, first.as_bytes());
    assert_eq!(
        (last.action, last.message),
        (&b"commit (initial)"[..], &b"Add"[..])
    );

    let stashes = read_stashes(git(), never).unwrap();
    let stashes = parse_stashes(&stashes);
    assert_eq!(stashes.len(), 1);
    assert_eq!((stashes[0].base, stashes[0].time), (commit, 1_700_000_001));
    assert_eq!(stashes[0].message, b"On main: tweaks");
    assert_eq!(stashes[0].other_parents.len(), 1);

    let output = read_worktrees(git(), never).unwrap();
    let rules = if cfg!(windows) {
        PathRules::Windows
    } else {
        PathRules::Posix
    };
    let worktrees = parse_worktrees(&output, Some(rules));
    assert_eq!((worktrees.list.len(), worktrees.refused), (2, 0));
    let (main, linked) = (&worktrees.list[0], &worktrees.list[1]);
    assert!(main.is_main && main.path.ends_with(b"/repo"));
    assert_eq!(main.branch, Some(&b"refs/heads/main"[..]));
    assert!(!linked.is_main && linked.is_detached && linked.path.ends_with(b"/linked"));
    assert_eq!((linked.head, linked.branch), (Some(first.as_bytes()), None));

    // What is no hash does not reach git, and a commit that is not there is skipped.
    let hashes = [rename, "--all".into(), "0".repeat(39) + "1", edit.clone()];
    let output = read_commit_stats(git(), &hashes, never).unwrap();
    let stats = parse_commit_stats(&output);
    let read: Vec<_> = stats.iter().map(|commit| commit.hash).collect();
    assert_eq!(read, [hashes[0].as_bytes(), hashes[3].as_bytes()]);
    let file = &stats[0].files[0];
    assert_eq!(
        (file.path, file.old_path),
        (&b"new"[..], Some(&b"old name"[..]))
    );
    assert_eq!((file.added, file.deleted), (Some(0), Some(0)));
    let file = &stats[1].files[0];
    assert_eq!((file.added, file.deleted), (Some(1), Some(1)));
    let no_git = GitCommand::new("/no/git", repo, StopMode::KillTree);
    let nothing = read_commit_stats(no_git, &hashes[1..2], never);
    assert_eq!(nothing.unwrap(), b"");

    let history = |path: &str, revision: Option<&str>, follow| {
        let query = HistoryQuery {
            path: path.into(),
            revision: revision.map(Into::into),
            follow,
        };
        let mut pages = Vec::new();
        let add = |page| pages.push(page);
        read_history(git(), &query, 200, Duration::ZERO, never, add).unwrap();
        // That interval has always passed.
        assert!(pages.iter().all(|page| page.files.len() == 1));
        history_lines(&pages)
    };
    let whole = [
        "Edit 1700000000 M new from -",
        "Rename 1700000000 R new from old name",
        "Add 1700000000 A old name from -",
    ];
    assert_eq!(history("new", None, true), whole);
    let renamed = ["Rename 1700000000 A new from -"];
    assert_eq!(history("new", Some("HEAD~"), false), renamed);
    // A name, not a pattern.
    assert_eq!(history("ne*", None, false), [""; 0]);

    // The blame is the same in both forms, also of a line that is in no commit.
    fs::write(repo.join("new"), "1\n2\nx\n4\n5\nmore\n").unwrap();
    for (revision, count) in [(None, 6), (Some("main"), 5)] {
        let mut batches = Vec::new();
        let add = |batch| batches.push(batch);
        read_blame_batches(git, "new", revision, Duration::ZERO, never, add).unwrap();
        assert!(batches.iter().all(|batch| batch.runs.len() == 1));
        let commits: Vec<_> = batches.iter().flat_map(|batch| &batch.commits).collect();
        assert_eq!(commits.len(), count - 3, "each commit once");
        let mut streamed = vec![None; count];
        for run in batches.iter().flat_map(|batch| &batch.runs) {
            for at in 0..run.count {
                let hash = commits[run.commit as usize].hash;
                let line = (run.original_line + at, hash);
                streamed[(run.final_line + at) as usize - 1] = Some(line);
            }
        }

        let output = read_blame(git, "new", revision, never).unwrap();
        let blame = parse_blame(&output);
        assert_eq!(blame.lines[2].text, b"x");
        let commit_of = |line: usize| &blame.commits[blame.lines[line].commit as usize];
        assert_eq!(
            (&commit_of(2).summary[..], commit_of(2).author_time),
            (&b"Edit"[..], 1_700_000_000)
        );
        let whole =
            (0..count).map(|line| Some((blame.lines[line].original_line, commit_of(line).hash)));
        assert_eq!(streamed, whole.collect::<Vec<_>>());
    }
    let refused = read_blame(git, "new", Some("--output=x"), never);
    assert!(
        matches!(refused, Err(GitError::Failed { .. })),
        "{refused:?}"
    );

    run(repo, &["checkout", "-q", "--", "new"]);
    run(repo, &["mv", "new", "a b"]);
    fs::write(repo.join("-rf"), "").unwrap();
    let expected = [
        format!("{edit} main origin/main 2 0"),
        "Renamed R. a b from new 100 false".into(),
        "Untracked .. -rf from - - false".into(),
    ];
    assert_eq!(read_status_lines(repo), expected);
}

/// Git writes a commit or run, another one after the interval, and the last one only when the test has the first two.
#[test]
#[cfg(unix)]
fn the_first_page_and_batch_come_while_git_runs() {
    let folder = TempFolder::new("readers-early");
    let (seen, program) = (folder.0.join("seen"), folder.0.join("git"));
    let scripted = |record: &str| {
        let _ = fs::remove_file(&seen);
        let seen = seen.display();
        let wait = format!(
            "n=0; until [ -e '{seen}' ]; do n=$((n+1)); [ $n -lt 1000 ] || exit 1; /bin/sleep 0.01; done"
        );
        let write = format!("printf '{record}'");
        script::write(
            &program,
            &format!("{write}; /bin/sleep 0.2; {write}; {wait}; {write}"),
        );
        GitCommand::new(&program, &folder.0, StopMode::KillTree)
    };
    let interval = Duration::from_millis(100);
    let never = &CancelToken::new();
    let hash = "a".repeat(40);

    let git = scripted(&format!(r"\036{hash}\037\0371\0371\0\nM\0file\0"));
    let query = HistoryQuery {
        path: "file".into(),
        revision: None,
        follow: false,
    };
    let mut commits = Vec::new();
    read_history(git, &query, 200, interval, never, |page| {
        commits.push(page.files.len());
        fs::write(&seen, "").unwrap();
    })
    .unwrap();
    assert_eq!(commits.iter().sum::<usize>(), 3);

    let mut git = Some(scripted(&format!(r"{hash} 1 1 1\nfilename x\n")));
    let (mut runs, mut commits) = (0, 0);
    let git = || git.take().unwrap();
    read_blame_batches(git, "x", None, interval, never, |batch| {
        runs += batch.runs.len();
        commits += batch.commits.len();
        fs::write(&seen, "").unwrap();
    })
    .unwrap();
    assert_eq!((runs, commits), (3, 1));
}

/// The exact git commands of every reader: what a repository names, as a path or a revision, is never an option or a
/// pattern, and nothing but git itself runs for a read.
#[test]
#[cfg(unix)]
fn each_reader_runs_these_commands() {
    let folder = TempFolder::new("readers-commands");
    let program = folder.0.join("git");
    let hash = "a".repeat(40);
    // `rev-parse --verify --end-of-options <revision>` gets a hash, all else nothing.
    let script = format!(
        r#"printf '%s|' "$@" > run.$$; /bin/cat > /dev/null; [ "$3" != --end-of-options ] || echo {hash}"#
    );
    script::write(&program, &script);
    let git = || GitCommand::new(&program, &folder.0, StopMode::KillTree);
    let never = &CancelToken::new();
    let check = |expected: &[&str]| {
        let mut runs = Vec::new();
        for entry in fs::read_dir(&folder.0).unwrap() {
            let path = entry.unwrap().path();
            if path != program {
                runs.push(fs::read_to_string(&path).unwrap());
                fs::remove_file(path).unwrap();
            }
        }
        runs.sort();
        assert_eq!(runs, expected);
    };

    read_status(git(), never).unwrap();
    check(&["status|--porcelain=v2|-z|--branch|--untracked-files=all|--ignore-submodules=dirty|"]);

    read_refs(git, never).unwrap();
    check(&[
        "for-each-ref|--format=%(refname)%1f%(objectname)%1f%(objecttype)%1f%(*objectname)%1f%(*objecttype)%1f\
         %(upstream:short)%1f%(upstream:track,nobracket)%1f%(symref)%1f%(committerdate:unix)|refs/heads|refs/remotes|\
         refs/tags|",
        "rev-parse|-q|--verify|HEAD|",
        "symbolic-ref|-q|HEAD|",
    ]);

    read_reflog(git(), never).unwrap();
    check(&[
        "log|-g|-z|--no-show-signature|--date=unix|--format=%H%x1f%gd%x1f%gs|--end-of-options|HEAD|--|",
    ]);

    read_stashes(git(), never).unwrap();
    check(&["stash|list|--no-show-signature|--format=%H%x1f%P%x1f%ct%x1f%gs|"]);

    read_worktrees(git(), never).unwrap();
    check(&["worktree|list|--porcelain|-z|"]);

    read_commit_stats(git(), std::slice::from_ref(&hash), never).unwrap();
    check(&[
        "log|--no-show-signature|--ignore-missing|--no-walk=unsorted|--stdin|--no-ext-diff|--no-textconv|--root|-M|\
             --numstat|-z|--format=%x1e%H%x1f%P|",
    ]);

    let history = |path: &str, revision: Option<&str>, follow| {
        let query = HistoryQuery {
            path: path.into(),
            revision: revision.map(Into::into),
            follow,
        };
        read_history(git(), &query, 200, LONG, never, |_| {}).unwrap();
    };
    let log = "--literal-pathspecs|log|--no-show-signature|--encoding=UTF-8|-z|--no-ext-diff|--no-textconv|\
               --format=%x1e%H%x1f%P%x1f%at%x1f%ct%x1f%an%x1f%ae%x1f%cn%x1f%ce%x1f%s|--name-status";
    history("-rf", Some("--all"), false);
    check(&[&format!("{log}|--no-follow|--end-of-options|--all|--|-rf|")]);
    history(":(glob)*", None, true);
    check(&[&format!(
        "{log}|--follow|--end-of-options|HEAD|--|:(glob)*|"
    )]);

    let resolve = "rev-parse|--verify|--end-of-options|--output=x^{commit}|";
    for format in ["--incremental", "--porcelain"] {
        let blame = |path, revision| {
            if format == "--porcelain" {
                read_blame(git, path, revision, never).unwrap();
            } else {
                read_blame_batches(git, path, revision, LONG, never, |_| {}).unwrap();
            }
        };
        blame("-rf", None);
        check(&[&format!("blame|{format}|--no-textconv|--|-rf|")]);
        blame("docs/*.md", Some("--output=x"));
        check(&[
            &format!("blame|{format}|--no-textconv|{hash}|--|docs/*.md|"),
            resolve,
        ]);
    }
}
