//! The tab arrangement against what the Swift and C# code gave before it moved here. Both gave the same, but for places
//! and moves in an order that `normalized` never gives (an archived tab before a pinned one), where Swift stopped the
//! app; there the results are C#'s.

use histq_core::tabs::{Tab, Unit, archive_ids, destinations, moved, normalized, segments};
use serde_json::Value;

fn join<T: ToString>(items: impl IntoIterator<Item = T>) -> String {
    let items: Vec<_> = items.into_iter().map(|item| item.to_string()).collect();
    items.join(" ")
}

fn number(text: &str) -> Option<u32> {
    (text != "-").then(|| text.parse().unwrap())
}

/// `id.repo.group.flags` for each tab, with "-" for none.
fn read(text: &str) -> Vec<Tab> {
    let tabs = text.split_whitespace().zip(0..).map(|(tab, place)| {
        let fields: Vec<_> = tab.split('.').map(number).collect();
        let flags = fields[3].unwrap();
        Tab {
            place,
            id: fields[0].unwrap(),
            repo: fields[1],
            group: fields[2],
            is_pinned: flags & 1 != 0,
            is_archived: flags & 2 != 0,
        }
    });
    tabs.collect()
}

fn describe(tabs: &[Tab]) -> String {
    let dash = |number: Option<u32>| number.map_or("-".into(), |number| number.to_string());
    join(tabs.iter().map(|tab| {
        let flags = u32::from(tab.is_pinned) + 2 * u32::from(tab.is_archived);
        format!("{}.{}.{}.{flags}", tab.id, dash(tab.repo), dash(tab.group))
    }))
}

/// `g1(b0[0 1] 2) 3`: a group with a box and a tab, then a tab.
fn describe_segments(tabs: &[Tab]) -> String {
    let mut rest = tabs;
    let segments = segments(tabs);
    let groups = segments.chunk_by(|one, next| one.group.is_some() && one.group == next.group);
    let text = join(groups.map(|group| {
        let inside = join(group.iter().map(|segment| {
            let (tabs, behind) = rest.split_at(segment.tabs as usize);
            rest = behind;
            match tabs {
                [tab] => tab.id.to_string(),
                _ => {
                    let ids = join(tabs.iter().map(|tab| tab.id));
                    format!("b{}[{ids}]", tabs[0].repo.unwrap())
                }
            }
        }));
        group[0]
            .group
            .map_or(inside.clone(), |group| format!("g{group}({inside})"))
    }));
    assert!(rest.is_empty());
    text
}

#[test]
fn the_arrangement_is_as_before() {
    let fixture: Value = serde_json::from_str(include_str!("fixtures/tabs.json")).unwrap();
    for case in fixture["cases"].as_array().unwrap() {
        let text = |place: usize| case[place].as_str().unwrap();
        let context = text(0);
        let tabs = read(context);
        assert_eq!(
            describe(&normalized(&tabs)),
            text(1),
            "normalized {context}"
        );
        assert_eq!(describe_segments(&tabs), text(2), "segments {context}");
        let mut archive: Vec<_> = archive_ids(&tabs).into_iter().collect();
        archive.sort_unstable();
        assert_eq!(join(archive), text(3), "archive {context}");

        for ask in case[4].as_array().unwrap() {
            let (unit, group) = ask[0].as_str().unwrap().split_once(' ').unwrap();
            let context = format!("{} in {context}", ask[0]);
            let id = unit[1..].parse().unwrap();
            let unit = match unit.as_bytes()[0] {
                b't' => Unit::Tab(id),
                b'b' => Unit::Box(id),
                _ => Unit::Group(id),
            };
            let group = number(group);
            let places = join(destinations(unit, group, &tabs));
            assert_eq!(places, ask[1].as_str().unwrap(), "places of {context}");
            for expected in ask[2].as_array().unwrap() {
                let index = expected[0].as_i64().unwrap();
                let order = describe(&moved(unit, index, group, &tabs));
                // "=" for the order without a move.
                let expected = match expected[1].as_str().unwrap() {
                    "=" => text(1),
                    order => order,
                };
                assert_eq!(order, expected, "to {index}: {context}");
            }
        }
    }
}
