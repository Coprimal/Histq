//! The pure parts of a log read against what the Swift code gave before it moved here (`log.json`).

use std::collections::HashMap;

use histq_core::base::ids::Oid;
use histq_core::graph::reach::ParentPositions;
use histq_core::read::log::{LogOrder, LogQuery, merge_by_date, tips, tips_adding};
use serde_json::Value;

fn golden(section: &str) -> Vec<Value> {
    let mut golden: Value = serde_json::from_str(include_str!("fixtures/log.json")).unwrap();
    serde_json::from_value(golden[section].take()).unwrap()
}

fn strings(list: &Value) -> Vec<String> {
    serde_json::from_value(list.clone()).unwrap()
}

fn text(value: &Value) -> &str {
    value.as_str().unwrap()
}

/// The arguments without the two options that Swift does not have, which must stand right behind `log`.
fn swift_arguments(query: &LogQuery) -> Vec<String> {
    let mut arguments = query.arguments();
    let own: Vec<_> = arguments.drain(1..3).collect();
    assert_eq!(own, ["--no-show-signature", "--encoding=UTF-8"]);
    arguments
}

fn plain() -> LogQuery {
    LogQuery {
        hidden: Vec::new(),
        solo: Vec::new(),
        also_from: Vec::new(),
        order: LogOrder::Branch,
    }
}

#[test]
fn the_arguments_are_as_before() {
    for case in golden("arguments") {
        let query = LogQuery {
            hidden: strings(&case["hidden"]),
            solo: strings(&case["solo"]),
            also_from: strings(&case["also_from"]),
            order: match text(&case["order"]) {
                "date" => LogOrder::Date,
                _ => LogOrder::Branch,
            },
        };
        assert_eq!(
            swift_arguments(&query),
            strings(&case["arguments"]),
            "{case}"
        );
    }
    // Swift's `isHexDigit` takes full-width digits too, which are no hash.
    let mut query = plain();
    query.also_from = vec!["\u{FF11}\u{FF12}".into(), "a\u{FF11}".into()];
    assert_eq!(query.arguments(), plain().arguments());
}

/// Nothing else in a name may reach git: a glob would hide every branch, a dash is an option.
#[test]
fn only_full_ref_names_are_passed_on() {
    for case in golden("refs") {
        let name = text(&case[0]).to_owned();
        let mut hidden = plain();
        hidden.hidden.push(name.clone());
        let is_hidden = hidden.arguments() != plain().arguments();
        assert!(!is_hidden || hidden.arguments().contains(&format!("--exclude={name}")));
        let mut solo = plain();
        solo.solo.push(name);
        let is_soloed = solo.arguments() != plain().arguments();
        let mut found = String::new();
        found.extend(is_hidden.then_some('h'));
        found.extend(is_soloed.then_some('s'));
        assert_eq!(found, text(&case[1]), "{case}");
    }
}

/// `"m@450 a b;a@3"`, or without the seconds: names, each with its parents, and the seconds.
fn read(text: &str) -> (Vec<Vec<&str>>, Vec<i64>) {
    let commits = text.split_terminator(';').map(|commit| {
        let mut names: Vec<_> = commit.split(' ').collect();
        let (name, time) = names[0].split_once('@').unwrap_or((names[0], "0"));
        names[0] = name;
        (names, time.parse::<i64>().unwrap())
    });
    commits.unzip()
}

/// Where the index has each name: of two commits with one name the last one, or the first.
fn index<'a>(commits: &[Vec<&'a str>], is_first: bool) -> HashMap<&'a str, usize> {
    let mut index = HashMap::new();
    for (at, commit) in commits.iter().enumerate() {
        let entry = index.entry(commit[0]).or_insert(at);
        if !is_first {
            *entry = at;
        }
    }
    index
}

fn tip_names<'a>(commits: &[Vec<&'a str>], is_first: bool) -> Vec<&'a str> {
    let index = index(commits, is_first);
    let (mut starts, mut parents) = (vec![0], Vec::new());
    for commit in commits {
        let positions = commit[1..].iter().map(|name| index.get(name));
        parents.extend(positions.map(|at| at.map_or(-1, |&at| at as i32)));
        starts.push(parents.len() as u32);
    }
    let history = ParentPositions {
        starts: &starts,
        parents: &parents,
    };
    tips(&history)
        .into_iter()
        .map(|at| commits[at][0])
        .collect()
}

#[test]
fn the_tips_are_as_before() {
    for case in golden("tips") {
        let (commits, _) = read(text(&case[0]));
        let names = tip_names(&commits, case[1].as_bool().unwrap());
        assert_eq!(names.join(" "), text(&case[2]), "{case}");
    }
}

#[test]
fn new_commits_join_the_old_ones_as_before() {
    for case in golden("merges") {
        let ((delta, delta_times), (old, old_times)) = (read(text(&case[0])), read(text(&case[1])));
        let ids = |names: &[&str]| -> Vec<_> {
            names
                .iter()
                .map(|name| Oid::from_text(name.as_bytes()))
                .collect()
        };

        let delta_names: Vec<_> = delta.iter().map(|commit| commit[0]).collect();
        let previous = tip_names(&old, false);
        let parents: Vec<_> = delta.iter().flat_map(|commit| ids(&commit[1..])).collect();
        let tips = tips_adding(&ids(&delta_names), parents, &ids(&previous));
        let names = [delta_names.clone(), previous].concat();
        let tips: Vec<_> = tips.into_iter().map(|tip| names[tip]).collect();
        assert_eq!(tips.join(" "), text(&case[2]), "{case}");

        let old_index = index(&old, false);
        // One outside the old log is ignored, wherever a host says it is.
        let parents = |at: usize| {
            let names = delta[at][1..].iter();
            names.map(|name| old_index.get(name).copied().unwrap_or(usize::MAX))
        };
        let above = merge_by_date(&delta_times, parents, old.len(), old_times.iter().copied());
        assert_eq!(above.len(), delta.len());
        let mut names: Vec<_> = old.iter().map(|commit| commit[0]).collect();
        for (placed, (above, name)) in above.iter().zip(delta_names).enumerate() {
            names.insert(above + placed, name);
        }
        assert_eq!(names.join(" "), text(&case[3]), "{case}");
    }
}
