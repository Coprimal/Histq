//! The keyboard shortcuts against what the Swift and C# code gave before it moved here. Linux has no old code: it is
//! checked against Windows.

use std::collections::{BTreeMap, HashMap};

use histq_core::shortcuts::{COMMANDS, Command, Group, KeyCombo, Scope, Table};
use serde_json::{Value, json};

/// Their place is that of their results in the fixture.
const APPS: [(&str, Table); 2] = [("macos", Table::MacOs), ("windows", Table::Windows)];

fn fixture() -> Value {
    serde_json::from_str(include_str!("fixtures/shortcuts.json")).unwrap()
}

fn list(value: &Value) -> &[Value] {
    value.as_array().unwrap()
}

fn string(value: &Value) -> &str {
    value.as_str().unwrap()
}

fn strings(value: &Value) -> Vec<&str> {
    list(value).iter().map(string).collect()
}

fn command(id: &Value) -> &'static Command {
    Command::with_id(string(id)).unwrap()
}

/// How the apps show each set of modifiers.
fn lead(modifiers: u8, table: Table) -> String {
    let names: &[(u8, &str)] = match table {
        Table::MacOs => &[(8, "⌃"), (4, "⌥"), (2, "⇧"), (1, "⌘")],
        _ => &[(1, "Ctrl+"), (4, "Alt+"), (2, "Shift+")],
    };
    let names = names.iter().filter(|(bit, _)| modifiers & bit != 0);
    names.map(|(_, name)| *name).collect()
}

/// `^~$@` as the bits of `modifiers`, 8 to 1.
fn prefix(modifiers: u8) -> String {
    let prefixes = [(8, '^'), (4, '~'), (2, '$'), (1, '@')];
    let prefixes = prefixes.iter().filter(|(bit, _)| modifiers & bit != 0);
    prefixes.map(|(_, prefix)| *prefix).collect()
}

/// Every character behind every row of prefixes, and as a token with every set of modifiers. In the fixture the
/// characters with the same results are together; a result is the modifiers of the combo, whose key is the character
/// ("+": the last prefix and the character, which are one to Swift), or "-" for no combo.
#[test]
fn every_character() {
    let fixture = fixture();
    let last = fixture["last"].as_u64().unwrap() as u32;
    // Marks of Unicode 18, which the Swift of the fixture did not know. They join the prefix, as older marks do.
    let newer = list(&fixture["newer"]);
    for (name, table) in APPS {
        let mut uppercase = HashMap::new();
        for key in ["both", name] {
            for pair in string(&fixture["uppercase"][key]).split(' ') {
                let character = pair.chars().next().unwrap();
                uppercase.insert(character, &pair[character.len_utf8()..]);
            }
        }
        let mut others = &Value::Null;
        let mut classes = HashMap::new();
        for class in list(&fixture["characters"][name]) {
            let ranges = string(&class[2]);
            if ranges == "others" {
                others = class;
                continue;
            }
            for range in ranges.split(' ') {
                let (first, last) = range.split_once('-').unwrap_or((range, range));
                let number = |text| u32::from_str_radix(text, 16).unwrap();
                classes.extend((number(first)..=number(last)).map(|one| (one, class)));
            }
        }

        for character in (0..=last).filter_map(char::from_u32) {
            let number = character as u32;
            if table == Table::MacOs && newer.iter().any(|one| one == number) {
                continue;
            }
            let class = classes.get(&number).unwrap_or(&others);
            let text = character.to_string();
            let upper = uppercase.get(&character).copied().unwrap_or(&text);
            let parsed = string(&class[0])
                .split(' ')
                .zip(0..16)
                .map(|(result, given)| {
                    let prefix = prefix(given);
                    let combo = KeyCombo::parse(&format!("{prefix}{text}"), table);
                    (result, prefix, combo)
                });
            let made = string(&class[1])
                .split(' ')
                .zip(0..16)
                .map(|(result, given)| {
                    let combo = KeyCombo::new(&text, given, table);
                    (result, String::new(), combo)
                });
            for (result, given, combo) in parsed.chain(made) {
                let expected = u8::from_str_radix(result.trim_start_matches('+'), 16).ok();
                let expected = expected.map(|modifiers| {
                    let joined = if result.starts_with('+') {
                        &given[given.len() - 1..]
                    } else {
                        ""
                    };
                    let key = format!("{joined}{text}");
                    let stored = format!("{}{key}", prefix(modifiers));
                    let display = format!("{}{joined}{upper}", lead(modifiers, table));
                    (modifiers, key, stored, display)
                });
                let found = combo.map(|combo| {
                    let (stored, display) = (combo.stored(), combo.display(table));
                    (combo.modifiers, combo.key, stored, display)
                });
                assert_eq!(found, expected, "U+{number:04X} behind {given:?}, {name}");
            }
        }
    }
}

#[test]
fn strings_of_more_than_one_character() {
    for case in list(&fixture()["strings"]) {
        let text = string(&case[0]);
        for (place, (name, table)) in APPS.into_iter().enumerate() {
            let combo = KeyCombo::parse(text, table);
            let combo = combo.map(|combo| {
                json!([
                    combo.modifiers,
                    combo.key,
                    combo.stored(),
                    combo.display(table)
                ])
            });
            let made = |modifiers| {
                let combo = KeyCombo::new(text, modifiers, table);
                assert!(combo.as_ref().is_none_or(|combo| combo.key == text));
                combo.map(|combo| combo.modifiers)
            };
            let found = json!([combo, made(0), made(table.modifiers())]);
            assert_eq!(found, case[place + 1], "{text:?} {name}");
        }
    }
}

fn catalog(table: Table) -> Value {
    let id = |name: &dyn std::fmt::Debug| format!("{name:?}").to_lowercase();
    let describe = |combos: Vec<KeyCombo>| -> Vec<_> {
        let combos = combos.iter();
        combos
            .map(|combo| format!("{} {}", combo.stored(), combo.display(table)))
            .collect()
    };
    let groups = Group::ALL.map(|group| json!([id(&group), group.title()]));
    let commands = COMMANDS.iter().map(|command| {
        let (group, scope) = (id(&command.group), id(&command.scope()));
        let defaults = describe(command.defaults(table));
        json!([command.id, command.title(table), group, scope, defaults])
    });
    json!([
        groups,
        describe(table.reserved()),
        commands.collect::<Vec<_>>()
    ])
}

#[test]
fn the_catalog() {
    let fixture = fixture();
    for (name, table) in APPS {
        assert_eq!(catalog(table), fixture["catalog"][name], "{name}");
    }
    let windows = catalog(Table::Windows).to_string();
    let linux = windows.replace("Show in Explorer", "Show in File Manager");
    assert_eq!(catalog(Table::Linux).to_string(), linux);
}

fn describe_override(stored: &[String], table: Table) -> Value {
    let combos = table.combos(stored);
    let combos = combos
        .iter()
        .map(|combo| format!("{} {}", combo.modifiers, combo.key));
    json!({"stored": stored, "combos": combos.collect::<Vec<_>>()})
}

#[test]
fn the_overrides() {
    for case in list(&fixture()["overrides"]) {
        let input = &case[0];
        for (place, (name, table)) in APPS.into_iter().enumerate() {
            let expected = &case[place + 1];
            let mut overrides = BTreeMap::new();
            for (id, stored) in input["overrides"].as_object().unwrap() {
                let command = Command::with_id(id);
                let kept = command.and_then(|command| command.load(&strings(stored), table));
                if let Some(kept) = &kept {
                    let found = describe_override(kept, table);
                    let expected =
                        json!({"stored": expected["stored"][id], "combos": expected["combos"][id]});
                    assert_eq!(found, expected, "{id} of {input} {name}");
                } else {
                    assert_eq!(expected["stored"].get(id), None, "{id} of {input} {name}");
                }
                overrides.extend(command.zip(kept).map(|(command, kept)| (command.id, kept)));
            }

            for (set, expected) in list(&input["sets"]).iter().zip(list(&expected["sets"])) {
                let command = command(&set[0]);
                let kept = command.set(table.combos(&strings(&set[1])), table);
                let found = kept.as_ref().map(|kept| describe_override(kept, table));
                assert_eq!(json!(found), *expected, "{set} {name}");
                match kept {
                    Some(kept) => overrides.insert(command.id, kept),
                    None => overrides.remove(command.id),
                };
            }

            let overrides = overrides.iter().map(|(id, stored)| {
                let stored = stored.iter().map(String::as_str);
                (*id, stored.collect::<Vec<_>>())
            });
            let overrides = overrides.collect();
            let conflicts = list(&input["conflicts"]).iter();
            for (ask, expected) in conflicts.zip(list(&expected["conflicts"])) {
                let found = match KeyCombo::parse(string(&ask[0]), table) {
                    Some(combo) => {
                        let other = command(&ask[1]).conflict(&combo, &overrides, table);
                        json!(other.map(|other| other.id))
                    }
                    None => json!("-"),
                };
                assert_eq!(found, *expected, "{ask} with {overrides:?} {name}");
            }
        }
    }
}

#[test]
fn the_refusals() {
    for case in list(&fixture()["refusals"]) {
        let refusal = |table| match KeyCombo::parse(string(&case[0]), table) {
            Some(combo) => json!(command(&case[1]).refusal(&combo, table)),
            None => json!("-"),
        };
        for (place, (name, table)) in APPS.into_iter().enumerate() {
            assert_eq!(refusal(table), case[place + 2], "{case} {name}");
        }
        let windows = refusal(Table::Windows).to_string();
        let linux = windows.replace("by Windows.", "by the system.");
        assert_eq!(refusal(Table::Linux).to_string(), linux, "{case}");
    }
}

/// What one version wrote, the next one must read as the same keys, or the user's own are gone.
#[test]
fn a_stored_combo_reads_as_itself() {
    for command in &COMMANDS {
        for table in [Table::MacOs, Table::Windows, Table::Linux] {
            let combos = command.defaults(table);
            for combo in &combos {
                assert_eq!(
                    KeyCombo::parse(&combo.stored(), table).as_ref(),
                    Some(combo)
                );
                if command.scope() != Scope::Context {
                    assert_eq!(command.refusal(combo, table), None, "{}", command.id);
                    assert!(command.conflict(combo, &BTreeMap::new(), table).is_none());
                }
            }
            assert_eq!(command.set(combos, table), None);
        }
    }
}
