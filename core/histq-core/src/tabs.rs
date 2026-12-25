//! The order rules of a window's tabs: worktree tabs of one repo sit side by side in a box, manual groups hold whole
//! boxes and plain tabs, pinned tabs come first and are never grouped, and the archive's tabs (the popped-out archived
//! tab, then every tab of its repo, one box) stay last.
//!
//! The rules only ask whether two ids, repos or groups are equal, so the host numbers them by its own equality.

use std::collections::{HashMap, HashSet};

/// One tab as the rules see it.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Tab {
    /// Its place in the list the host sent, by which a result names it. The rules never read it: two tabs may have the
    /// same id, and one tab may come twice in a result.
    pub place: u32,
    pub id: u32,
    /// What its worktree tabs share; `None` for a tab with no repository.
    pub repo: Option<u32>,
    /// The manual group it is in.
    pub group: Option<u32>,
    pub is_pinned: bool,
    /// The popped-out archived tab; the tabs of its repo join it in the archive (`normalized`).
    pub is_archived: bool,
}

impl Tab {
    /// The group the tab is drawn in: none for a pinned or archived tab.
    fn shown_group(&self) -> Option<u32> {
        self.group.filter(|_| !self.is_pinned && !self.is_archived)
    }
}

/// A box (two or more tabs of one repo) or a plain tab. The segments of a row follow each other without a gap.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Segment {
    /// Neighbors with the same group are one group in the row.
    pub group: Option<u32>,
    /// The number of tabs, 1 for a plain tab.
    pub tabs: u32,
}

/// What a drag moves: one tab, a whole worktree box (the tabs of its repo), or a whole manual group.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Unit {
    Tab(u32),
    Box(u32),
    Group(u32),
}

/// Puts `tabs` in order, with their group and pin updated. The archive's tabs go last, ungrouped and unpinned: the
/// archived tab, then the other tabs of its repo, those after it first, then those before it, each in their order (a
/// repo's tabs always stay together; a new one, added before it, comes last). Each repo's tabs gather right after its
/// first tab, the others keeping their order; a box with a pinned tab is pinned whole, else it takes the group of its
/// first grouped tab. Each group's boxes and tabs gather right after its first one. Pinned tabs lose their group and
/// come first, each side keeping its order.
pub fn normalized(tabs: &[Tab]) -> Vec<Tab> {
    let archive = archive_ids(tabs);
    let is_out = |tab: &&Tab| archive.contains(&tab.id);
    let archived_at = tabs.iter().position(|tab| tab.is_archived);
    let (before, after) = tabs.split_at(archived_at.unwrap_or(tabs.len()));
    let archived = tabs.iter().filter(|tab| tab.is_archived);
    let others = after.iter().filter(|tab| !tab.is_archived);
    let archived = archived
        .chain(others.chain(before).filter(is_out))
        .map(|tab| Tab {
            group: None,
            is_pinned: false,
            ..*tab
        });

    let rest = tabs.iter().filter(|tab| !is_out(tab)).copied();
    let mut boxes = gathered(rest, |tab| tab.repo);
    for tabs in &mut boxes {
        let is_pinned = tabs.iter().any(|tab| tab.is_pinned);
        let group = tabs.iter().find_map(|tab| tab.group);
        for tab in tabs {
            tab.is_pinned = is_pinned;
            tab.group = group.filter(|_| !is_pinned);
        }
    }
    let (pinned, unpinned): (Vec<_>, Vec<_>) =
        boxes.into_iter().partition(|tabs| tabs[0].is_pinned);
    let groups = gathered(unpinned, |tabs| tabs[0].group);
    let boxes = pinned.into_iter().chain(groups.into_iter().flatten());
    boxes.flatten().chain(archived).collect()
}

/// The items with the same key together, where the first one of them is. An item without a key stays alone.
fn gathered<T>(items: impl IntoIterator<Item = T>, key: impl Fn(&T) -> Option<u32>) -> Vec<Vec<T>> {
    let mut lists: Vec<Vec<T>> = Vec::new();
    let mut places = HashMap::new();
    for item in items {
        let new = lists.len();
        let place = key(&item).map_or(new, |key| *places.entry(key).or_insert(new));
        if place == new {
            lists.push(Vec::new());
        }
        lists[place].push(item);
    }
    lists
}

/// The row's parts in order, read from neighbors only (pass tabs in `normalized` order): a run of two or more tabs of
/// one repo is a box (the archive's tabs too, the archived tab first), a run of one group's boxes and tabs is a group.
/// Pinned and archived tabs are in no group.
pub fn segments(tabs: &[Tab]) -> Vec<Segment> {
    let runs = tabs.chunk_by(|one, next| one.shown_group() == next.shown_group());
    let boxes =
        runs.flat_map(|run| run.chunk_by(|one, next| one.repo.is_some() && one.repo == next.repo));
    boxes
        .map(|tabs| Segment {
            group: tabs[0].shown_group(),
            tabs: tabs.len() as u32,
        })
        .collect()
}

/// The allowed places for `unit` once moved (pass `tabs` in `normalized` order). A place is the index of the unit's
/// first tab in the resulting order, that is where its tabs go among the other tabs. The unit stays in the pinned or
/// unpinned area, before the archive's tabs; it never splits a box, nor a group other than `target`; with a `target` it
/// stays inside that group's tabs (either edge joins it), without one it stays out of every group. A box tab's own unit
/// only reorders inside its box. `target` is ignored for a pinned unit, a box tab's own unit and a `Group` unit (always
/// among top-level places), and when the move leaves the target group with no other tab (the unit then keeps it, at any
/// top-level place). Empty for the archive's tabs.
pub fn destinations(unit: Unit, target: Option<u32>, tabs: &[Tab]) -> Vec<u32> {
    let (moved, rest) = taken_out(unit, tabs);
    let archive = archive_ids(tabs);
    if moved.is_empty() || moved.iter().any(|tab| archive.contains(&tab.id)) {
        return Vec::new();
    }
    let places: Vec<_> = if let Some(start) = box_start(unit, moved[0], &rest) {
        let is_in_box = |tab: &&Tab| tab.repo == moved[0].repo && !tab.is_archived;
        let length = rest[start..].iter().take_while(is_in_box).count();
        (start..=start + length).collect()
    } else {
        let pinned_end = rest.iter().take_while(|tab| tab.is_pinned).count();
        let archive_start = rest.iter().position(|tab| tab.is_archived);
        let is_pinned = moved[0].is_pinned;
        // Empty when an archived tab stands before a pinned one.
        let area = if is_pinned {
            0..=pinned_end
        } else {
            pinned_end..=archive_start.unwrap_or(rest.len())
        };
        let target = target.filter(|_| !is_pinned && !matches!(unit, Unit::Group(_)));
        let is_in_target = |tab: &Tab| target.is_some() && tab.shown_group() == target;
        let first = rest.iter().position(is_in_target);
        let span = first.zip(rest.iter().rposition(is_in_target));
        let is_allowed = |&index: &usize| {
            !splits_box(index, &rest)
                && match span {
                    Some((first, last)) => (first..=last + 1).contains(&index),
                    None => !splits_group(index, &rest),
                }
        };
        area.filter(is_allowed).collect()
    };
    places.into_iter().map(|place| place as u32).collect()
}

/// Moves `unit` to `index`, one of `destinations` with `target` = `group` (pass `tabs` in `normalized` order; any other
/// index leaves the order as it is). The unit's tabs take `group`, except a pinned tab (never in a group), a `Group`
/// unit (keeps its own) and a box tab's own unit (keeps its box's group).
pub fn moved(unit: Unit, index: i64, group: Option<u32>, tabs: &[Tab]) -> Vec<Tab> {
    let allowed = destinations(unit, group, tabs);
    if !allowed.iter().any(|&place| i64::from(place) == index) {
        return normalized(tabs);
    }
    let (mut moved, mut rest) = taken_out(unit, tabs);
    if !matches!(unit, Unit::Group(_)) && box_start(unit, moved[0], &rest).is_none() {
        for tab in &mut moved {
            tab.group = group.filter(|_| !tab.is_pinned);
        }
    }
    let index = index as usize;
    rest.splice(index..index, moved);
    normalized(&rest)
}

/// The ids of the archive's tabs: the archived tab and every other tab of its repo.
pub fn archive_ids(tabs: &[Tab]) -> HashSet<u32> {
    let Some(archived) = tabs.iter().find(|tab| tab.is_archived) else {
        return HashSet::new();
    };
    if archived.repo.is_none() {
        return HashSet::from([archived.id]);
    }
    let is_out = |tab: &&Tab| tab.is_archived || tab.repo == archived.repo;
    tabs.iter().filter(is_out).map(|tab| tab.id).collect()
}

/// The tabs `unit` stands for, and the others.
fn taken_out(unit: Unit, tabs: &[Tab]) -> (Vec<Tab>, Vec<Tab>) {
    let is_moved = |tab: &&Tab| match unit {
        Unit::Tab(id) => tab.id == id,
        Unit::Box(repo) => tab.repo == Some(repo),
        Unit::Group(group) => tab.shown_group() == Some(group),
    };
    let moved: Vec<_> = tabs.iter().filter(is_moved).copied().collect();
    let ids: HashSet<_> = moved.iter().map(|tab| tab.id).collect();
    let rest = tabs.iter().filter(|tab| !ids.contains(&tab.id));
    (moved, rest.copied().collect())
}

/// For a tab's own unit: where the rest of its box starts in `rest`, or `None` when no other tab shares its box.
fn box_start(unit: Unit, tab: Tab, rest: &[Tab]) -> Option<usize> {
    if !matches!(unit, Unit::Tab(_)) || tab.repo.is_none() || tab.is_archived {
        return None;
    }
    rest.iter()
        .position(|other| other.repo == tab.repo && !other.is_archived)
}

/// The tabs on both sides of a place between two tabs.
fn neighbors(index: usize, tabs: &[Tab]) -> Option<(&Tab, &Tab)> {
    Some((tabs.get(index.checked_sub(1)?)?, tabs.get(index)?))
}

/// A place between two tabs of one box.
fn splits_box(index: usize, tabs: &[Tab]) -> bool {
    neighbors(index, tabs).is_some_and(|(one, next)| {
        next.repo.is_some() && one.repo == next.repo && !one.is_archived && !next.is_archived
    })
}

/// A place between two tabs of one group.
fn splits_group(index: usize, tabs: &[Tab]) -> bool {
    neighbors(index, tabs).is_some_and(|(one, next)| {
        next.shown_group().is_some() && one.shown_group() == next.shown_group()
    })
}
