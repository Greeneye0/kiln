//! Three-way merge of a pack's config overrides (Crucible, docs/kiln/launcher/crucible.md "Updates").
//!
//! An override is a set of leaves: a key path and the value the pack gives it (None: the pack removes the key). JSON
//! overrides are merge patches (RFC 7386: objects recurse, null removes, anything else is a leaf), INI overrides set
//! keys (`section.key` or a key before any section), a "replace" override is one leaf, the whole file. The live file is
//! the player's. Per key: the pack changed it and the player did not -> take the pack's; the player changed it and the
//! pack did not -> keep the player's; both, differently -> a conflict the player decides.
//!
//! Edits keep comments and layout (crate::jsonc, crate::config::ini).

use crate::jsonc::{self, PathSeg};
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::BTreeMap;

/// How an override applies to its file.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum OverrideMode {
    /// A JSON merge patch (RFC 7386) onto a JSON/JSONC file.
    MergePatch,
    /// INI keys onto an INI file (other keys, comments and order stay).
    Ini,
    /// The whole file.
    Replace,
}

impl OverrideMode {
    /// The mode for a settings file by its extension: .json -> merge-patch, .ini -> ini, anything else -> replace.
    pub fn for_path(path: &str) -> OverrideMode {
        let lower = path.to_ascii_lowercase();
        if lower.ends_with(".json") {
            OverrideMode::MergePatch
        } else if lower.ends_with(".ini") {
            OverrideMode::Ini
        } else {
            OverrideMode::Replace
        }
    }
}

/// A key path (JSON: member names; INI: [section, key] or [key]; replace: empty).
pub type Key = Vec<String>;
/// The leaves of an override: what the pack sets each key to (None: removes it).
pub type Leaves = BTreeMap<Key, Option<Value>>;

fn folded(key: &[String]) -> Key {
    key.iter().map(|s| s.to_lowercase()).collect()
}

/// Shown to people: `a.b`, `section.key`, `(whole file)`.
pub fn key_text(k: &[String]) -> String {
    if k.is_empty() { "(whole file)".into() } else { k.join(".") }
}

fn parse_err(file: &str, e: impl std::fmt::Display) -> Error {
    Error::new(ErrorCode::Parse, format!("{file}: {e}"))
}

/// The leaves of an override file's text.
pub fn leaves(mode: OverrideMode, file: &str, text: &str) -> Result<Leaves> {
    let mut out = Leaves::new();
    match mode {
        OverrideMode::MergePatch => {
            let v = jsonc::parse_tree(text).map_err(|e| parse_err(file, e))?.to_value();
            let Value::Object(_) = v else { return Err(Error::new(ErrorCode::Schema, format!("{file}: a merge patch must be one {{ ... }} object"))) };
            fn walk(v: &Value, at: &mut Key, out: &mut Leaves) {
                match v {
                    Value::Object(m) if !m.is_empty() => {
                        for (k, x) in m {
                            at.push(k.clone());
                            walk(x, at, out);
                            at.pop();
                        }
                    }
                    Value::Null => {
                        out.insert(at.clone(), None);
                    }
                    other => {
                        out.insert(at.clone(), Some(other.clone()));
                    }
                }
            }
            walk(&v, &mut Vec::new(), &mut out);
            out.remove(&Vec::new());
        }
        OverrideMode::Ini => {
            // Same last value as get_in, before the sort by key loses line order.
            let mut last = BTreeMap::new();
            for (key, value) in crate::config::ini::entries(text) {
                last.insert(folded(&key), (key, Some(Value::String(value))));
            }
            out.extend(last.into_values());
        }
        OverrideMode::Replace => {
            out.insert(Vec::new(), Some(Value::String(text.to_string())));
        }
    }
    Ok(out)
}

/// The value a live file holds at a key (None: absent, or the file is missing).
pub fn value_at(mode: OverrideMode, text: Option<&str>, key: &[String]) -> Option<Value> {
    let text = text?;
    match mode {
        OverrideMode::MergePatch => {
            let root = jsonc::parse_tree(text).ok()?;
            let segs: Vec<PathSeg> = key.iter().map(|k| PathSeg::Key(k.clone())).collect();
            root.at_ci(&segs).map(|n| n.to_value())
        }
        // as apply finds it: names in any letter case (Kiln reads settings so)
        OverrideMode::Ini => match key {
            [s, k] => crate::config::ini::get_in(text, Some(s), k).map(Value::String),
            [k] => crate::config::ini::get_in(text, None, k).map(Value::String),
            _ => {
                let v = crate::config::ini::values(text);
                let mut at = &v;
                for k in key {
                    at = at.get(k)?;
                }
                Some(at.clone())
            }
        },
        OverrideMode::Replace => Some(Value::String(text.to_string())),
    }
}

/// `text` (None: no file yet) with the edits applied, comments and layout kept.
pub fn apply(mode: OverrideMode, file: &str, text: Option<&str>, edits: &[(Key, Option<Value>)]) -> Result<String> {
    match mode {
        OverrideMode::MergePatch => {
            let t = match text {
                Some(t) if !t.trim().is_empty() => t.to_string(),
                _ => "{\n}\n".to_string(),
            };
            // names in any letter case, as Kiln.Api and value_at read them: a pack's `range` changes the
            // player's `Range`, no second member beside it
            let mut doc = jsonc::ConfigDoc::parse_ci(t).map_err(|e| parse_err(file, e))?;
            if !doc.root().is_object() {
                return Err(Error::new(ErrorCode::Schema, format!("{file}: the file must hold one {{ ... }} object")));
            }
            for (k, v) in edits {
                let segs: Vec<PathSeg> = k.iter().map(|k| PathSeg::Key(k.clone())).collect();
                match v {
                    // RFC 7386: `{}` keeps an object that is there, with its members
                    Some(Value::Object(m)) if m.is_empty() && doc.get(&segs).is_some_and(|n| n.is_object()) => {}
                    Some(v) => doc.set(&segs, v)?,
                    None => {
                        // An older spelling would become visible again.
                        while doc.remove(&segs)? {}
                    }
                }
            }
            Ok(doc.into_text())
        }
        OverrideMode::Ini => {
            let mut t = text.unwrap_or_default().to_string();
            for (k, v) in edits {
                // [section, key] or [key]: the parts as they are (a dot can be part of a name)
                let (sec, key) = match k.as_slice() {
                    [s, key] => (Some(s.as_str()), key.as_str()),
                    [key] => (None, key.as_str()),
                    _ => return Err(Error::new(ErrorCode::Schema, format!("{file}: {} is no INI key", key_text(k)))),
                };
                t = match v {
                    Some(v) => crate::config::ini::set_in(&t, sec, key, &crate::config::ini::text_of(v)),
                    None => crate::config::ini::remove_in(&t, sec, key),
                };
            }
            Ok(t)
        }
        OverrideMode::Replace => {
            let mut t = text.unwrap_or_default().to_string();
            for (_, v) in edits {
                t = match v {
                    Some(Value::String(s)) => s.clone(),
                    Some(other) => other.to_string(),
                    None => String::new(),
                };
            }
            Ok(t)
        }
    }
}

/// Which side a conflict takes.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Pick {
    /// The pack's new value.
    Pack,
    /// The player's value (as the file holds it now).
    Mine,
}

/// A key both the pack and the player changed, differently.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct KeyConflict {
    /// `a.b` / `section.key` / `(whole file)`.
    pub key: String,
    /// What the pack's installed version set (None: removed it).
    pub base: Option<Value>,
    /// What the new version sets (None: removes it).
    pub pack: Option<Value>,
    /// What the file holds now (None: absent).
    pub mine: Option<Value>,
}

/// The outcome of one key-by-key merge.
#[derive(Debug, Clone, Default, PartialEq)]
pub struct Merged {
    /// Keys to write with the pack's new value.
    pub take: Vec<(Key, Option<Value>)>,
    /// Keys the pack changed and the player had not (shown as "updated by the pack").
    pub taken: Vec<String>,
    /// Keys the player changed and the pack did not touch, or the pack no longer sets (shown as "your change kept").
    pub kept: Vec<String>,
    pub conflicts: Vec<(Key, KeyConflict)>,
}

/// The three-way merge of one file: `base` = the installed version's leaves (None: it had no override for the file),
/// `theirs` = the new version's (None: it has none), `mine` = the live value at a key.
pub fn three_way(base: Option<&Leaves>, theirs: Option<&Leaves>, mine: &dyn Fn(&[String]) -> Option<Value>) -> Merged {
    three_way_since(base, theirs, mine, None)
}

/// [`three_way`] that also knows what Kiln itself wrote into the file (`written`: Some(value) a key Kiln wrote, as it
/// left it, None: a key Kiln never wrote). A key the pack sets for the first time is then taken only when the file
/// holds what Kiln left there (or nothing); a value Kiln did not put there (the player's, or a default the mod wrote)
/// that differs from the pack's is a conflict: the player decides instead of losing it.
pub fn three_way_since(
    base: Option<&Leaves>, theirs: Option<&Leaves>, mine: &dyn Fn(&[String]) -> Option<Value>, written: Option<&dyn Fn(&[String]) -> Option<Option<Value>>>,
) -> Merged {
    let empty = Leaves::new();
    let (b, t) = (base.unwrap_or(&empty), theirs.unwrap_or(&empty));
    // Only settings in the new pack can change. A spelling change alone
    // does not introduce a setting.
    let base: BTreeMap<_, _> = b.iter().map(|(k, v)| (folded(k), v)).collect();
    let mut out = Merged::default();
    for (k, tv) in t {
        let m = mine(k);
        match base.get(&folded(k)).copied() {
            // a key the pack sets for the first time
            None => {
                let changed_since = written.is_some_and(|f| match f(k) {
                    Some(then) => m != then,
                    None => m.is_some(),
                });
                if m == *tv {
                } else if changed_since {
                    out.conflicts.push((k.clone(), KeyConflict { key: key_text(k), base: None, pack: tv.clone(), mine: m }));
                } else {
                    out.take.push((k.clone(), tv.clone()));
                    out.taken.push(key_text(k));
                }
            }
            Some(bv) => {
                if bv == tv {
                    if m != *tv {
                        out.kept.push(key_text(k));
                    }
                } else if m == *bv {
                    out.take.push((k.clone(), tv.clone()));
                    out.taken.push(key_text(k));
                } else if m != *tv {
                    out.conflicts.push((k.clone(), KeyConflict { key: key_text(k), base: bv.clone(), pack: tv.clone(), mine: m }));
                }
            }
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn l(mode: OverrideMode, text: &str) -> Leaves {
        leaves(mode, "f", text).unwrap()
    }

    #[test]
    fn review_case_variants_read_and_change_the_same_value() {
        let live = r#"{"Range":1,"range":2}"#;
        let key = vec!["Range".to_owned()];
        assert_eq!(value_at(OverrideMode::MergePatch, Some(live), &key), Some(json!(2)));
        let out = apply(OverrideMode::MergePatch, "x.json", Some(live), &[(key.clone(), None)]).unwrap();
        assert_eq!(value_at(OverrideMode::MergePatch, Some(&out), &key), None);
        let edits = l(OverrideMode::Ini, "[A]\nkey=1\nKEY=2\n");
        let out = apply(OverrideMode::Ini, "x.ini", None, &edits.into_iter().collect::<Vec<_>>()).unwrap();
        assert_eq!(value_at(OverrideMode::Ini, Some(&out), &["a".into(), "Key".into()]), Some(json!("2")));
    }

    #[test]
    fn review_keys_and_sections_can_share_a_name() {
        let leaves = l(OverrideMode::Ini, "loot=on\n[loot]\na=1\n");
        assert_eq!(leaves.len(), 2);
        assert_eq!(leaves[&vec!["loot".to_owned(), "a".to_owned()]], Some(json!("1")));
    }

    #[test]
    fn review_key_case_changes_in_an_update_keep_player_edits() {
        let base = l(OverrideMode::Ini, "[loot]\nRange=1\n");
        let next = l(OverrideMode::Ini, "[Loot]\nrange=2\n");
        let m = three_way(Some(&base), Some(&next), &|_| Some(json!("3")));
        assert_eq!(m.conflicts.len(), 1);
        assert!(m.take.is_empty());
    }

    #[test]
    fn merge_patch_leaves_and_apply_keep_comments() {
        let p = l(OverrideMode::MergePatch, r#"{ "range": 12, "loot": { "smash": false, "old": null }, "list": [1, 2] }"#);
        assert_eq!(p.get(&vec!["range".to_string()]), Some(&Some(json!(12))));
        assert_eq!(p.get(&vec!["loot".to_string(), "old".to_string()]), Some(&None));
        assert_eq!(p.get(&vec!["list".to_string()]), Some(&Some(json!([1, 2]))));
        let live = r#"{
  // the player's note
  "range": 20,
  "loot": { "old": 1 }
}
"#;
        let edits: Vec<(Key, Option<Value>)> = p.into_iter().collect();
        let out = apply(OverrideMode::MergePatch, "f.json", Some(live), &edits).unwrap();
        assert!(out.contains("// the player's note"), "{out}");
        let v = jsonc::parse_tree(&out).unwrap().to_value();
        assert_eq!(v, json!({"range": 12, "loot": {"smash": false}, "list": [1, 2]}));
        // no file yet
        let out = apply(OverrideMode::MergePatch, "f.json", None, &[(vec!["a".into(), "b".into()], Some(json!(true)))]).unwrap();
        assert_eq!(jsonc::parse_tree(&out).unwrap().to_value(), json!({"a": {"b": true}}));
    }

    #[test]
    fn ini_leaves_and_apply() {
        let p = l(OverrideMode::Ini, "top = 1\n[Loot]\nrange = 12\n");
        assert_eq!(p.len(), 2);
        let live = "; comment\ntop = 0\n[Loot]\nrange = 20\nother = x\n";
        let out = apply(OverrideMode::Ini, "f.ini", Some(live), &p.into_iter().collect::<Vec<_>>()).unwrap();
        assert!(out.contains("; comment") && out.contains("other = x"), "{out}");
        assert_eq!(value_at(OverrideMode::Ini, Some(&out), &["Loot".into(), "range".into()]), Some(json!("12")));
        assert_eq!(value_at(OverrideMode::Ini, Some(&out), &["top".into()]), Some(json!("1")));
    }

    /// A section or key with a dot in its name ([Better.Loot], a JSON member "a.b") is applied where it is, not split
    /// at the dot into another section and key.
    #[test]
    fn dotted_names_are_applied_where_they_are() {
        let p = l(OverrideMode::Ini, "[Better.Loot]\nrange = 12\n");
        let live = "[Better]\nLoot.range = 1\n[Better.Loot]\nrange = 20\n";
        let out = apply(OverrideMode::Ini, "f.ini", Some(live), &p.into_iter().collect::<Vec<_>>()).unwrap();
        assert_eq!(out, "[Better]\nLoot.range = 1\n[Better.Loot]\nrange = 12\n");
        let gone = apply(OverrideMode::Ini, "f.ini", Some(live), &[(vec!["Better.Loot".into(), "range".into()], None)]).unwrap();
        assert_eq!(gone, "[Better]\nLoot.range = 1\n[Better.Loot]\n");
        // a key before any section, with a dot in its name
        let top = apply(OverrideMode::Ini, "f.ini", Some("a.b = 1\n[a]\nb = 2\n"), &[(vec!["a.b".into()], Some(json!("3")))]).unwrap();
        assert_eq!(top, "a.b = 3\n[a]\nb = 2\n");

        let p = l(OverrideMode::MergePatch, r#"{ "a.b": 3 }"#);
        let out = apply(OverrideMode::MergePatch, "f.json", Some(r#"{ "a.b": 1, "a": { "b": 2 } }"#), &p.into_iter().collect::<Vec<_>>()).unwrap();
        assert_eq!(jsonc::parse_tree(&out).unwrap().to_value(), json!({"a.b": 3, "a": {"b": 2}}));
    }

    /// Kiln reads settings with any letter case: a pack's `range` is the player's `Range`, when it is read (the merge
    /// compares it) and when it is written (no second member or line beside it).
    #[test]
    fn a_key_in_other_letters_is_the_same_setting() {
        let ini = "[loot]\nRange = 20\n";
        assert_eq!(value_at(OverrideMode::Ini, Some(ini), &["Loot".into(), "range".into()]), Some(json!("20")));
        let out = apply(OverrideMode::Ini, "f.ini", Some(ini), &[(vec!["Loot".into(), "range".into()], Some(json!("12")))]).unwrap();
        assert_eq!(out, "[loot]\nRange = 12\n");

        let live = r#"{ "Loot": { "Range": 20 } }"#;
        assert_eq!(value_at(OverrideMode::MergePatch, Some(live), &["loot".into(), "range".into()]), Some(json!(20)));
        let out = apply(OverrideMode::MergePatch, "f.json", Some(live), &[(vec!["loot".into(), "range".into()], Some(json!(12)))]).unwrap();
        assert_eq!(jsonc::parse_tree(&out).unwrap().to_value(), json!({"Loot": {"Range": 12}}));
        let out = apply(OverrideMode::MergePatch, "f.json", Some(live), &[(vec!["loot".into(), "range".into()], None)]).unwrap();
        assert_eq!(jsonc::parse_tree(&out).unwrap().to_value(), json!({"Loot": {}}));
    }

    /// RFC 7386, as the pack format says: `{}` in a merge patch keeps an object that is there (the player's own members
    /// stay) and makes one where there is none or another value.
    #[test]
    fn an_empty_object_in_a_patch_keeps_the_players_members() {
        let p = l(OverrideMode::MergePatch, r#"{ "loot": {}, "x": {}, "new": {} }"#);
        let live = r#"{ "Loot": { "b": 1 }, "x": 5 }"#;
        let out = apply(OverrideMode::MergePatch, "f.json", Some(live), &p.into_iter().collect::<Vec<_>>()).unwrap();
        assert_eq!(jsonc::parse_tree(&out).unwrap().to_value(), json!({"Loot": {"b": 1}, "x": {}, "new": {}}));
    }

    #[test]
    fn three_way_takes_keeps_and_reports_conflicts() {
        let base = l(OverrideMode::MergePatch, r#"{ "a": 1, "b": 1, "c": 1, "d": 1, "e": 1 }"#);
        let theirs = l(OverrideMode::MergePatch, r#"{ "a": 2, "b": 1, "c": 2, "d": 2, "f": 5 }"#);
        let live = json!({ "a": 1, "b": 9, "c": 7, "d": 2, "e": 4 });
        let mine = |k: &[String]| live.get(&k[0]).cloned();
        let m = three_way(Some(&base), Some(&theirs), &mine);
        // a: only the pack changed it; f: new from the pack
        assert_eq!(m.taken, ["a", "f"]);
        // b: only the player changed it
        assert_eq!(m.kept, ["b"]);
        // c: both, differently; d: both, the same way (nothing to do); e: the pack stopped setting it
        assert_eq!(m.conflicts.len(), 1);
        let (_, c) = &m.conflicts[0];
        assert_eq!((c.key.as_str(), c.base.clone(), c.pack.clone(), c.mine.clone()), ("c", Some(json!(1)), Some(json!(2)), Some(json!(7))));
        assert_eq!(m.take, vec![(vec!["a".to_string()], Some(json!(2))), (vec!["f".to_string()], Some(json!(5)))]);
    }

    /// The merge matrix: removal vs edit, both removing, the pack no longer managing a key, the player deleting a key or
    /// the whole file, the same change on both sides, INI settings in conflict, a key new to the pack.
    #[test]
    fn merge_matrix_removal_edit_and_settings() {
        let k = |s: &str| -> Key { s.split('.').map(str::to_string).collect() };
        let base = l(OverrideMode::MergePatch, r#"{ "rm": 1, "rm_edit": 1, "unmanaged": 1, "both_rm": 1, "del_mine": 1, "del_unchanged": 1, "same": 1 }"#);
        let theirs = l(OverrideMode::MergePatch, r#"{ "rm": null, "rm_edit": null, "both_rm": null, "del_mine": 2, "del_unchanged": 1, "same": 3 }"#);
        let live = json!({ "rm": 1, "rm_edit": 5, "unmanaged": 7, "del_unchanged": null, "same": 3 });
        let mine = |key: &[String]| live.get(&key[0]).cloned().filter(|v| !v.is_null());
        let m = three_way(Some(&base), Some(&theirs), &mine);
        // the pack removes a key the player left alone: removed
        assert!(m.take.contains(&(k("rm"), None)), "{:?}", m.take);
        // the pack removes a key the player edited: the player decides
        let c: BTreeMap<String, &KeyConflict> = m.conflicts.iter().map(|(_, c)| (c.key.clone(), c)).collect();
        assert_eq!((c["rm_edit"].pack.clone(), c["rm_edit"].mine.clone()), (None, Some(json!(5))));
        // the pack no longer manages a key: the player's value stays, nothing written
        assert!(!m.take.iter().any(|(x, _)| x == &k("unmanaged")) && !c.contains_key("unmanaged"));
        // both removed it: nothing to do
        assert!(!c.contains_key("both_rm") && !m.take.iter().any(|(x, _)| x == &k("both_rm")));
        // the player deleted a key the pack changes: a conflict with "mine" absent
        assert_eq!((c["del_mine"].pack.clone(), c["del_mine"].mine.clone()), (Some(json!(2)), None));
        // the player deleted a key the pack leaves as it was: their deletion is kept
        assert!(m.kept.contains(&"del_unchanged".to_string()));
        // both made the same change: nothing to ask
        assert!(!c.contains_key("same"));
        assert_eq!(m.conflicts.len(), 2);

        // the player deleted the whole file: every key the pack changes asks, the rest stays deleted
        let gone = |_: &[String]| None;
        let m = three_way(Some(&base), Some(&theirs), &gone);
        assert_eq!(m.conflicts.iter().map(|(_, c)| c.key.as_str()).collect::<Vec<_>>(), ["del_mine", "same"]);

        // INI settings changed on both sides differently, and the same way
        let base = l(OverrideMode::Ini, "[Loot]\nrange = 10\nchance = 5\n");
        let theirs = l(OverrideMode::Ini, "[Loot]\nrange = 12\nchance = 6\n");
        let live = "[Loot]\nrange = 20\nchance = 6\n";
        let m = three_way(Some(&base), Some(&theirs), &|key| value_at(OverrideMode::Ini, Some(live), key));
        assert_eq!(m.conflicts.len(), 1);
        let (_, c) = &m.conflicts[0];
        assert_eq!((c.key.as_str(), c.base.clone(), c.pack.clone(), c.mine.clone()), ("Loot.range", Some(json!("10")), Some(json!("12")), Some(json!("20"))));
        assert!(m.take.is_empty(), "chance: both 6");
    }

    #[test]
    fn a_key_new_to_the_pack_asks_when_the_player_changed_it_since_the_install() {
        let theirs = l(OverrideMode::MergePatch, r#"{ "hotkey": "F10", "fresh": 1 }"#);
        let live = json!({ "hotkey": "F5", "fresh": 0 });
        let mine = |k: &[String]| live.get(&k[0]).cloned();
        // without the installed state: the pack's value is written (old instances)
        let m = three_way(None, Some(&theirs), &mine);
        assert_eq!(m.taken, ["fresh", "hotkey"]);
        // Kiln wrote hotkey F9 once (an earlier version managed it) and the player made it F5: ask; "fresh" holds 0, a
        // value Kiln never wrote (the player's or the mod's): ask too
        let then = json!({ "hotkey": "F9" });
        let written = |k: &[String]| then.get(&k[0]).map(|v| Some(v.clone()));
        let m = three_way_since(None, Some(&theirs), &mine, Some(&written));
        assert!(m.taken.is_empty(), "{:?}", m.taken);
        assert_eq!(m.conflicts.iter().map(|(_, c)| c.key.as_str()).collect::<Vec<_>>(), ["fresh", "hotkey"]);
        assert_eq!(m.conflicts[0].1.base, None);
        // as Kiln left it (F9), and a key the file does not hold: taken
        let live = json!({ "hotkey": "F9" });
        let mine = |k: &[String]| live.get(&k[0]).cloned();
        let m = three_way_since(None, Some(&theirs), &mine, Some(&written));
        assert_eq!(m.taken, ["fresh", "hotkey"]);
        assert!(m.conflicts.is_empty());
    }

    #[test]
    fn replace_is_one_leaf() {
        let base = l(OverrideMode::Replace, "x");
        let theirs = l(OverrideMode::Replace, "y");
        let m = three_way(Some(&base), Some(&theirs), &|_| Some(json!("x")));
        assert_eq!(m.taken, ["(whole file)"]);
        let m = three_way(Some(&base), Some(&theirs), &|_| Some(json!("mine")));
        assert_eq!(m.conflicts.len(), 1);
        assert_eq!(apply(OverrideMode::Replace, "a.txt", Some("old"), &m.take).unwrap(), "old");
    }
}
