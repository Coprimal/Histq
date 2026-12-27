//! The questions about a whole log, against plain code that reads every commit. The logs are scripted, for a shell.
#![cfg(unix)]

use std::collections::{HashMap, HashSet};
use std::fmt::{Debug, Write as _};
use std::hash::{BuildHasher, RandomState};
use std::os::unix::fs::DirBuilderExt;
use std::path::PathBuf;
use std::time::{Duration, Instant};
use std::{env, fs, thread};

use histq_core::TextRules;
use histq_core::commit_search::CommitSearch;
use histq_core::graph::LaneColoring;
use histq_core::graph::reach::Cancelled;
use histq_core::log_queries::{Author, Bits};
use histq_core::log_store::{LayoutInput, LogStore};
use histq_core::process::{CancelToken, GitCommand, StopMode};
use histq_core::read::log::{LogOrder, LogQuery};

/// SplitMix64.
struct Random(u64);

impl Random {
    /// A number below `end`.
    fn below(&mut self, end: usize) -> usize {
        self.0 = self.0.wrapping_add(0x9E37_79B9_7F4A_7C15);
        (mixed(self.0) % end as u64) as usize
    }

    fn is_one_in(&mut self, count: usize) -> bool {
        self.below(count) == 0
    }
}

/// Another number for every number, spread over all bits.
fn mixed(number: u64) -> u64 {
    let mixed = (number ^ number >> 30).wrapping_mul(0xBF58_476D_1CE4_E5B9);
    let mixed = (mixed ^ mixed >> 27).wrapping_mul(0x94D0_49BB_1331_11EB);
    mixed ^ mixed >> 31
}

/// A folder that only this user can open, removed at its end.
struct TempFolder(PathBuf);

impl TempFolder {
    fn new() -> Self {
        let number = RandomState::new().hash_one(0);
        let path = env::temp_dir().join(format!("histq-queries-{number:016x}"));
        // Fails when there is something with that name.
        fs::DirBuilder::new().mode(0o700).create(&path).unwrap();
        Self(path)
    }
}

impl Drop for TempFolder {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

struct Commit {
    /// As numbers, which `hash` turns into hashes. The log has the numbers of its rows.
    parents: Vec<usize>,
    name: String,
    email: String,
}

/// The first bytes place a hash in the index, so they must be as different as in real ones.
fn hash(number: usize) -> String {
    format!("{:016x}{number:024x}", mixed(number as u64))
}

/// Every commit above its parents but for a few, some parents outside the log.
fn random_log(random: &mut Random, count: usize) -> Vec<Commit> {
    // Names and emails come together in many ways; two of the names are equal for Swift only.
    let names = ["Ada", "ada", "", "Caf\u{e9}", "Cafe\u{301}", "李", "a@b"];
    let emails = ["a@b", "", "A@b", "e@x", "Ada"];
    let commits = (0..count).map(|row| {
        let parents = [0, 1, 1, 1, 1, 1, 2, 2, 3][random.below(9)];
        let parents = (0..parents).map(|_| match random.below(40) {
            0 => count + random.below(9),
            1 => random.below(count),
            _ => row + 1 + random.below(8),
        });
        Commit {
            parents: parents.collect(),
            name: names[random.below(names.len())].into(),
            email: emails[random.below(emails.len())].into(),
        }
    });
    commits.collect()
}

fn read(commits: &[Commit]) -> LogStore {
    read_with(commits, hash)
}

/// `hash_of` gives the hash of a row.
fn read_with(commits: &[Commit], hash_of: impl Fn(usize) -> String) -> LogStore {
    let mut records = String::new();
    for (row, commit) in commits.iter().enumerate() {
        let parents: Vec<_> = commit.parents.iter().map(|&parent| hash(parent)).collect();
        let (parents, name, email) = (parents.join(" "), &commit.name, &commit.email);
        let hash = hash_of(row);
        write!(
            records,
            "{hash}\x1f{parents}\x1f1\x1f1\x1f{name}\x1f{email}\x1fAda\x1fa@b\x1fCommit {row}\x1f\0"
        )
        .unwrap();
    }
    let folder = TempFolder::new();
    let file = folder.0.join("log");
    fs::write(&file, records).unwrap();
    let mut git = GitCommand::new("/bin/sh", "/", StopMode::KillTree);
    git.args = vec!["-c".into(), "exec /bin/cat \"$0\"".into(), file.into()];
    let query = LogQuery {
        hidden: Vec::new(),
        solo: Vec::new(),
        also_from: Vec::new(),
        order: LogOrder::Date,
    };
    let layout = LayoutInput {
        coloring: LaneColoring::Branch,
        pinned: Vec::new(),
        max_lanes: None,
        top: Vec::new(),
        hung: Vec::new(),
    };
    let mut last = None;
    let publish = |store| last = Some(store);
    let layout = || Ok::<_, ()>(layout);
    LogStore::read(git, &query, layout, &never(), publish).unwrap();
    let store = last.unwrap();
    assert_eq!(store.len(), commits.len());
    store
}

fn never() -> CancelToken {
    CancelToken::new()
}

/// What `CatchUp.select` of the apps gives, with rows and places in `tips`.
#[derive(Debug, PartialEq)]
struct Selection {
    branches: Vec<usize>,
    commits: Vec<usize>,
    legend: Vec<Vec<usize>>,
    total: usize,
}

/// `CatchUp.select`, line by line. The tips are the kept ones, by number.
fn select(
    commits: &[Commit],
    candidates: &[i32],
    tips: &[usize],
    checked_branches: Option<&[usize]>,
    checked_authors: Option<&HashSet<(&str, &str)>>,
    cap: usize,
) -> Selection {
    let mut is_candidate = Vec::new();
    let mut max_index = -1;
    for &index in candidates {
        if index < 0 || index as usize >= commits.len() {
            continue;
        }
        if index as usize >= is_candidate.len() {
            is_candidate.resize(index as usize + 1, false);
        }
        is_candidate[index as usize] = true;
        max_index = max_index.max(index);
    }
    let mut selection = Selection {
        branches: Vec::new(),
        commits: Vec::new(),
        legend: Vec::new(),
        total: 0,
    };
    if max_index < 0 {
        return selection;
    }
    let max_index = max_index as usize;

    let words = tips.len().div_ceil(64).max(1);
    let mut mask = vec![0_u64; (max_index + 1) * words];
    for (bit, &row) in tips.iter().enumerate() {
        if row <= max_index {
            mask[row * words + bit / 64] |= 1 << (bit % 64);
        }
    }
    for row in 0..=max_index {
        for &p in &commits[row].parents {
            if p <= row || p > max_index {
                continue;
            }
            for w in 0..words {
                mask[p * words + w] |= mask[row * words + w];
            }
        }
    }

    let has = |row: usize, bit: usize| mask[row * words + bit / 64] >> (bit % 64) & 1 != 0;
    let rows = || (0..=max_index).filter(|&row| is_candidate[row]);
    selection.branches = (0..tips.len())
        .filter(|&bit| rows().any(|row| has(row, bit)))
        .collect();
    let checked: Vec<_> = (selection.branches.iter().copied())
        .filter(|bit| checked_branches.is_none_or(|checked| checked.contains(bit)))
        .collect();
    let all_checked = checked.len() == selection.branches.len();
    for row in rows() {
        let author = (commits[row].name.as_str(), commits[row].email.as_str());
        if checked_authors.is_some_and(|checked| !checked.contains(&author)) {
            continue;
        }
        if !all_checked && !checked.iter().any(|&bit| has(row, bit)) {
            continue;
        }
        selection.total += 1;
        if selection.commits.len() >= cap {
            continue;
        }
        selection.commits.push(row);
        let legend = checked.iter().copied().filter(|&bit| has(row, bit));
        selection.legend.push(legend.collect());
    }
    selection
}

/// The same from the store.
fn catch_up(
    store: &LogStore,
    candidates: &Bits,
    tips: &[usize],
    checked: Option<&[usize]>,
    authors: Option<&HashSet<(&str, &str)>>,
    cap: usize,
) -> Selection {
    let rows: Vec<_> = tips
        .iter()
        .map(|&tip| Some(tip).filter(|&tip| tip < store.len()))
        .collect();
    let checked = checked.map(|checked| Bits::new(tips.len(), checked.iter().copied()));
    let never = never();
    let found = store
        .catch_up(candidates, &rows, checked.as_ref(), authors, cap, &never)
        .unwrap();
    let is_checked = |tip| checked.as_ref().is_none_or(|checked| checked.contains(tip));
    let rows = rows.iter().enumerate();
    let rows: Vec<_> = rows
        .map(|(tip, row)| row.filter(|_| is_checked(tip)))
        .collect();
    let masks = store.tips_of(&found.picked, &rows, &never).unwrap();
    let words = tips.len().div_ceil(64);
    assert_eq!(masks.len(), found.picked.len() * words);
    let legend = (0..found.picked.len()).map(|at| {
        let mask = &masks[at * words..][..words];
        (0..tips.len())
            .filter(|&tip| mask[tip / 64] >> (tip % 64) & 1 != 0)
            .collect()
    });
    Selection {
        branches: found.reached.iter().collect(),
        legend: legend.collect(),
        commits: found.picked,
        total: found.total,
    }
}

/// Of a random part of the authors, and one that has no commit.
fn random_authors<'a>(random: &mut Random, commits: &'a [Commit]) -> HashSet<(&'a str, &'a str)> {
    let authors = commits
        .iter()
        .map(|it| (it.name.as_str(), it.email.as_str()));
    let all: HashSet<_> = authors.collect();
    let mut all: Vec<_> = all.into_iter().collect();
    all.sort();
    all.retain(|_| random.is_one_in(2));
    all.push(("nobody", "a@b"));
    all.into_iter().collect()
}

#[test]
fn the_answers_equal_those_of_plain_code() {
    let mut random = Random(12);
    // More than one chunk from 501 on, a full one from 8693 on.
    for round in 0..60 {
        let count = [1, 7, 70, 700, 1500][round % 5];
        let count = if round == 59 { 9500 } else { count };
        let commits = random_log(&mut random, count);
        let store = read(&commits);

        for case in 0..12 {
            let what = format!("round {round}, case {case}");
            // The first rows, or a list with duplicates, in any order, with some that the log does not have.
            let (list, rows) = if random.is_one_in(2) {
                let end = random.below(count + 2);
                let list: Vec<_> = (0..end as i32).collect();
                (list, Bits::new(store.len(), 0..end))
            } else {
                let length = random.below(count.min(50) + 1);
                let below = random.below(count) + 3;
                let list = (0..length).map(|_| random.below(below) as i32 - 2);
                let list: Vec<_> = list.collect();
                let rows = list.iter().filter_map(|&row| usize::try_from(row).ok());
                let rows = Bits::new(store.len(), rows);
                (list, rows)
            };
            let tip_count = [0, 1, 5, 64, 65, 200][random.below(6)];
            let tips = (0..tip_count).map(|_| random.below(count + 3));
            let tips: Vec<_> = tips.collect();
            let some_tips: Vec<_> = (0..tip_count).filter(|_| random.is_one_in(2)).collect();
            let some_authors = random_authors(&mut random, &commits);
            for cap in [0, 3, 400] {
                for checked in [None, Some(&some_tips[..]), Some(&[])] {
                    for authors in [None, Some(&some_authors)] {
                        let expected = select(&commits, &list, &tips, checked, authors, cap);
                        let found = catch_up(&store, &rows, &tips, checked, authors, cap);
                        assert_eq!(found, expected, "{what}");
                    }
                }
            }

            let is_in = |row: usize| list.contains(&(row as i32));
            check_authors(&store, &commits, &rows, is_in, &some_authors, &what);
        }
        let all = Bits::new(count, 0..count);
        let some = random_authors(&mut random, &commits);
        check_authors(&store, &commits, &all, |_| true, &some, "all rows");
    }
}

/// The authors of `rows`, and the rows of `some` authors among them.
fn check_authors(
    store: &LogStore,
    commits: &[Commit],
    rows: &Bits,
    is_in: impl Fn(usize) -> bool,
    some: &HashSet<(&str, &str)>,
    what: &str,
) {
    let mut expected = Vec::<Author>::new();
    let mut by_them = Vec::new();
    for (row, commit) in commits.iter().enumerate().filter(|&(row, _)| is_in(row)) {
        let (name, email) = (commit.name.as_str(), commit.email.as_str());
        let known = expected
            .iter_mut()
            .find(|it| (it.name, it.email) == (name, email));
        match known {
            Some(author) => author.commits += 1,
            None => expected.push(Author {
                name,
                email,
                commits: 1,
            }),
        }
        by_them.extend(some.contains(&(name, email)).then_some(row));
    }
    assert_eq!(store.authors(rows, &never()).unwrap(), expected, "{what}");
    let found = store.rows_by(some, rows, &never()).unwrap();
    assert_eq!(found.len(), by_them.len(), "{what}");
    assert!(by_them.iter().all(|&row| found.contains(row)), "{what}");
    assert!(found.iter().eq(by_them), "{what}");
}

/// A damaged repository can list a hash twice. Each of the rows is a commit of its own, and the hash, also as a parent,
/// is the later one.
#[test]
fn a_hash_that_comes_twice_is_the_later_commit() {
    let mut random = Random(5);
    for count in [70, 700, 1500] {
        // The row whose hash each row has: its own, or that of a later one.
        let mut named: Vec<_> = (0..count).collect();
        for row in (0..count - 9).rev() {
            if random.is_one_in(4) {
                named[row] = named[row + 1 + random.below(8)];
            }
        }
        let mut commits = random_log(&mut random, count);
        for parent in commits.iter_mut().flat_map(|commit| &mut commit.parents) {
            *parent = named.get(*parent).copied().unwrap_or(*parent);
        }
        let store = read_with(&commits, |row| hash(named[row]));
        for (row, &later) in named.iter().enumerate() {
            let hash = store.hash(row).unwrap();
            assert_eq!(hash, store.hash(later).unwrap());
            assert_eq!(store.find(&hash), Some(later));
        }

        let all = Bits::new(count, 0..count);
        let list: Vec<_> = (0..count as i32).collect();
        for case in 0..12 {
            let what = format!("{count} commits, case {case}");
            let authors = random_authors(&mut random, &commits);
            check_authors(&store, &commits, &all, |_| true, &authors, &what);
            let tips = (0..70).map(|_| named[random.below(count)]);
            let tips: Vec<_> = tips.collect();
            let some_tips: Vec<_> = (0..70).filter(|_| random.is_one_in(9)).collect();
            for checked in [None, Some(&some_tips[..])] {
                for authors in [None, Some(&authors)] {
                    let expected = select(&commits, &list, &tips, checked, authors, 400);
                    let found = catch_up(&store, &all, &tips, checked, authors, 400);
                    assert_eq!(found, expected, "{what}");
                }
            }
        }
    }
}

/// Two branches from one root, a commit that only a tag has, and a branch below everything.
#[test]
fn a_catch_up_counts_what_no_branch_has_while_all_are_checked() {
    let commit = |parents: &[usize], name: &str| Commit {
        parents: parents.into(),
        name: name.into(),
        email: "a@b".into(),
    };
    let log = [
        commit(&[2], "Ada"),
        commit(&[3], "Eve"),
        commit(&[4], "Ada"),
        commit(&[4], "Bob"),
        commit(&[5], "Ada"),
        commit(&[], "Ada"),
    ];
    let store = read(&log);
    let rows = Bits::new(6, 0..4);
    let find = |tips: &[usize], checked: Option<&[usize]>| {
        let found = catch_up(&store, &rows, tips, checked, None, 9);
        (found.branches, found.commits, found.legend)
    };
    // The third tip is below, the fourth is not in the log.
    let tips = [2, 0, 5, 99];
    let all = (
        vec![0, 1],
        vec![0, 1, 2, 3],
        vec![vec![1], vec![], vec![0, 1], vec![]],
    );
    assert_eq!(find(&tips, None), all);
    // As good as all: the others reach nothing here.
    assert_eq!(find(&tips, Some(&[0, 1])), all);
    let first = (vec![0, 1], vec![2], vec![vec![0]]);
    assert_eq!(find(&tips, Some(&[0, 2])), first);
    assert_eq!(find(&tips, Some(&[])), (vec![0, 1], vec![], vec![]));
    // No branch reaches one, so none is unchecked.
    let none = (vec![], vec![0, 1, 2, 3], vec![vec![]; 4]);
    assert_eq!(find(&[5], Some(&[])), none);
}

#[test]
fn a_cancel_ends_every_question() {
    let commits = random_log(&mut Random(3), 3000);
    let store = read(&commits);
    let cancel = never();
    cancel.cancel();
    let rows = Bits::new(store.len(), 0..store.len());
    assert_eq!(store.authors(&rows, &cancel), Err(Cancelled));
    assert_eq!(
        store.rows_by(&HashSet::new(), &rows, &cancel),
        Err(Cancelled)
    );
    let tips = [Some(0)];
    let found = store.catch_up(&rows, &tips, None, None, 9, &cancel);
    assert_eq!(found, Err(Cancelled));
    assert_eq!(store.tips_of(&[5], &tips, &cancel), Err(Cancelled));
}

/// Cancels `ask` after growing parts of the time it takes. It has the right answer when a cancel comes too late, but one
/// must come in time.
fn check_cancels<T: Debug + PartialEq>(
    what: &str,
    ask: impl Fn(&CancelToken) -> Result<T, Cancelled>,
) {
    let start = Instant::now();
    let expected = ask(&never()).unwrap();
    let mut time = start.elapsed();
    let (mut cancelled, mut step) = (0, 0);
    while step < 8 || cancelled == 0 {
        assert!(step < 2000, "{what}: no cancel came in time");
        let cancel = never();
        let tenths = step % 8 + 1;
        let wait = time * tenths / 10;
        let (answer, took) = thread::scope(|scope| {
            scope.spawn(|| {
                thread::sleep(wait);
                cancel.cancel();
            });
            let start = Instant::now();
            (ask(&cancel), start.elapsed())
        });
        match answer {
            Ok(answer) => {
                assert_eq!(answer, expected, "{what}");
                // The first one can have been slow.
                time = time.min(took);
            }
            // A look at the start would do for an early one.
            Err(Cancelled) => cancelled += u32::from(tenths > 3),
        }
        step += 1;
    }
}

#[test]
fn a_cancel_ends_a_question_that_is_being_answered() {
    let mut random = Random(6);
    let commits = random_log(&mut random, 100_000);
    let store = read(&commits);
    let rows = Bits::new(store.len(), 0..store.len());
    check_cancels("authors", |cancel| store.authors(&rows, cancel));
    let some = random_authors(&mut random, &commits);
    check_cancels("rows_by", |cancel| store.rows_by(&some, &rows, cancel));
    let tips: Vec<_> = (0..200).map(|tip| Some(tip * 500)).collect();
    check_cancels("catch_up", |cancel| {
        store.catch_up(&rows, &tips, None, Some(&some), 9, cancel)
    });
    let list: Vec<_> = rows.iter().collect();
    check_cancels("tips_of", |cancel| store.tips_of(&list, &tips, cancel));
}

/// Wherever the cancel comes, all of the log is added or nothing.
#[test]
fn a_cancelled_search_is_as_before() {
    let commits = random_log(&mut Random(4), 9000);
    let store = read(&commits);
    let (mut cancelled, mut step) = (0, 0);
    // On a busy machine a cancel can come too late.
    while step < 40 || cancelled == 0 {
        assert!(step < 2000, "no cancel came in time");
        let mut search = CommitSearch::new(TextRules::Canonical, None);
        search.add(&hash(123_456), "The first", "");
        let cancel = never();
        let added = thread::scope(|scope| {
            scope.spawn(|| {
                thread::sleep(Duration::from_micros(step % 40 * 50));
                cancel.cancel();
            });
            search.add_log_until(&store, &cancel)
        });
        if added == Err(Cancelled) {
            cancelled += 1;
            assert_eq!(search.len(), 1);
            assert!(search.find("commit").is_empty());
            assert!(search.add_log(&store));
        }
        assert_eq!(search.len(), 9001);
        assert_eq!(search.find("commit 8999"), [9000]);
        assert_eq!(search.find(&hash(123_456)), [0]);
        assert_eq!(search.find(&hash(77)), [78]);
        step += 1;
    }
}

/// `cargo test --release -p histq-core --test log_queries -- --ignored --nocapture`: a million
/// commits by 100,000 authors.
#[test]
#[ignore = "a benchmark: needs a release build"]
fn queries_benchmark() {
    const COUNT: usize = 1_000_000;
    let mut random = Random(1);
    let commits: Vec<_> = (0..COUNT)
        .map(|row| {
            let author = random.below(100_000);
            Commit {
                parents: if row % 10 == 0 {
                    vec![row + 1, row + 2 + random.below(4)]
                } else {
                    vec![row + 1]
                },
                name: format!("Author Number {}", author / 2),
                email: format!("author.{author}@example.invalid"),
            }
        })
        .collect();
    let store = read(&commits);
    let never = never();
    let parents = store.parent_rows(&never).unwrap();
    let bytes = size_of_val(parents.starts) + size_of_val(parents.parents);
    println!("the parents' rows: {} KB", bytes >> 10);

    /// The best of three runs, and the longest wait for a cancel that comes at any time.
    fn timed<T>(name: &str, run: impl Fn(&CancelToken) -> Result<T, Cancelled>) -> T {
        let times = [(); 3].map(|()| {
            let start = Instant::now();
            assert!(run(&CancelToken::new()).is_ok());
            start.elapsed()
        });
        let latest = (1..10).map(|part| {
            let cancel = CancelToken::new();
            thread::scope(|scope| {
                let at = scope.spawn(|| {
                    thread::sleep(times[0] * part / 10);
                    let at = Instant::now();
                    cancel.cancel();
                    at
                });
                let ended = run(&cancel).err().map(|_| Instant::now());
                let at = at.join().unwrap();
                ended.map_or(Duration::ZERO, |ended| ended.saturating_duration_since(at))
            })
        });
        let (time, latest) = (times.iter().min().unwrap(), latest.max().unwrap());
        println!("{name}: {time:.1?}, a cancel after {latest:.1?}");
        run(&CancelToken::new()).unwrap()
    }
    let rows = Bits::new(COUNT, 0..COUNT);
    let authors = timed("authors", |cancel| store.authors(&rows, cancel));
    println!("  {} authors", authors.len());
    for count in [1, 50_000] {
        let some = authors[..count].iter().map(|it| (it.name, it.email));
        let some: HashSet<_> = some.collect();
        timed(&format!("rows_by, {count} authors"), |cancel| {
            store.rows_by(&some, &rows, cancel)
        });
    }
    let some: HashSet<_> = authors[1..].iter().map(|it| (it.name, it.email)).collect();
    for (tips, end) in [
        (1, COUNT),
        (64, COUNT),
        (1000, COUNT),
        (50_000, COUNT),
        (1000, 1000),
    ] {
        let rows = Bits::new(COUNT, 0..end);
        let tips: Vec<_> = (0..tips).map(|at| Some(at * (COUNT / tips))).collect();
        let all_but_one = Bits::new(tips.len(), 1..tips.len());
        for (what, checked, authors) in [
            ("all checked", None, None),
            ("some", Some(&all_but_one), Some(&some)),
        ] {
            let name = format!("catch_up, {} tips, {end} commits, {what}", tips.len());
            timed(&name, |cancel| {
                let found = store.catch_up(&rows, &tips, checked, authors, 400, cancel)?;
                store.tips_of(&found.picked, &tips, cancel)
            });
        }
    }
    let mut index = HashMap::new();
    for row in 0..store.len() {
        index.insert(store.hash(row).unwrap(), row);
    }
    let start = Instant::now();
    assert!(
        index
            .iter()
            .all(|(hash, &row)| store.find(hash) == Some(row))
    );
    println!("find, every hash in any order: {:.1?}", start.elapsed());
    timed("add_log", |cancel| {
        CommitSearch::new(TextRules::Canonical, None).add_log_until(&store, cancel)
    });
}
