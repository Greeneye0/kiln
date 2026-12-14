//! Known problems (PLAN 7.5): a public list the support session keeps in the site repo, served by the relay at
//! `GET /known-issues`. The launcher keeps the last copy for offline use and matches it against a report's findings on
//! the player's PC, so the fix shows before anything is sent (and sending stays possible).
//!
//! ```json
//! { "format": 1, "issues": [ {
//!     "id": "proton-override", "title": "Steam's launch option is missing",
//!     "fix": "Your Proton build needs one line in Enshrouded's launch options before Kiln can load. ...",
//!     "copy": "WINEDLLOVERRIDES=\"dinput8=n,b\" %command%",
//!     "match": { "findings": ["proton-override", "not-loaded"], "all": false, "text": ["dinput8"], "os": ["linux", "deck"], "kiln": ">=0.2.0-dev.29" },
//!     "added": "2026-11-18", "until": null } ] }
//! ```
//!
//! An entry matches a report ([`best`]) when every part of its `match` that is given holds: one of its finding ids is
//! among the report's findings (all of them with `all`), one of its words is in the text of one of those findings (any
//! one of them, with `all` too; an entry that names no findings reads every finding's text), the system is one of `os`
//! (a Steam Deck counts as `deck` and `linux`), Kiln's version is in the `kiln` range (the manifests' range syntax), and
//! `until` (a date) has not passed. An entry that names neither findings nor words never matches: the list cannot put a
//! fix in front of every report. The first matching entry in the list's order wins.

use serde::{Deserialize, Serialize};

/// The fix's own button: where it takes the player.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum KnownAction {
    /// Play's mod list ("Show my mods"; the relay's `play`).
    Mods,
    /// The Runtime page.
    Runtime,
    /// The Logs page.
    Logs,
    /// The Settings page.
    Settings,
}

/// When an entry applies.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Match {
    /// Finding ids (`report::Finding::id`); any one is enough unless `all`.
    #[serde(default)]
    pub findings: Vec<String>,
    #[serde(default)]
    pub all: bool,
    /// Words that must appear in the text of one of the `findings` the report has (any one of them, with `all` too), or
    /// of any finding when `findings` is empty (case-insensitive); any one word is enough. A single string is one word.
    #[serde(default, deserialize_with = "one_or_many")]
    pub text: Vec<String>,
    /// `windows`, `linux`, `deck`; empty: every system.
    #[serde(default)]
    pub os: Vec<String>,
    /// A Kiln version range (`>=0.2.0-dev.29, <0.2.0-dev.30`), or `{min, max}` (both kept: `>=min <=max`); absent:
    /// every version.
    #[serde(default, deserialize_with = "range")]
    pub kiln: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct KnownIssue {
    pub id: String,
    pub title: String,
    pub fix: String,
    /// A line to copy (a launch option).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub copy: Option<String>,
    /// The fix's button: `"mods"`, or `{label, to}` with `to` `play` (the mods on Play), `runtime`, `logs` or
    /// `settings`.
    #[serde(default, skip_serializing_if = "Option::is_none", deserialize_with = "action")]
    pub action: Option<KnownAction>,
    /// The button's words from the list (`action.label`, at most 40 characters); absent: the launcher's own.
    #[serde(skip)]
    pub label: Option<String>,
    #[serde(rename = "match", default)]
    pub matches: Match,
    /// Also a banner on Play (an idea for later; kept, not shown yet).
    #[serde(default)]
    pub notice: bool,
    #[serde(default)]
    pub added: Option<String>,
    /// After this date the entry no longer applies.
    #[serde(default)]
    pub until: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct KnownList {
    /// 1 (absent: 1).
    #[serde(default = "one")]
    pub format: u32,
    #[serde(default)]
    pub issues: Vec<KnownIssue>,
}

fn one() -> u32 {
    1
}

fn one_or_many<'de, D: serde::Deserializer<'de>>(d: D) -> Result<Vec<String>, D::Error> {
    Ok(match serde_json::Value::deserialize(d)? {
        serde_json::Value::String(s) => vec![s],
        serde_json::Value::Array(a) => a.into_iter().filter_map(|v| v.as_str().map(str::to_string)).collect(),
        _ => Vec::new(),
    })
}

fn range<'de, D: serde::Deserializer<'de>>(d: D) -> Result<Option<String>, D::Error> {
    Ok(match serde_json::Value::deserialize(d)? {
        serde_json::Value::String(s) => Some(s),
        serde_json::Value::Object(o) => {
            let part = |k: &str, op: &str| o.get(k).and_then(|v| v.as_str()).map(|v| format!("{op}{v}"));
            let r: Vec<String> = [part("min", ">="), part("max", "<=")].into_iter().flatten().collect();
            (!r.is_empty()).then(|| r.join(" "))
        }
        _ => None,
    })
}

fn action<'de, D: serde::Deserializer<'de>>(d: D) -> Result<Option<KnownAction>, D::Error> {
    let v = serde_json::Value::deserialize(d)?;
    let to = match &v {
        serde_json::Value::String(s) => s.as_str(),
        serde_json::Value::Object(o) => o.get("to").and_then(|t| t.as_str()).unwrap_or(""),
        _ => "",
    };
    Ok(match to {
        "mods" | "play" => Some(KnownAction::Mods),
        "runtime" => Some(KnownAction::Runtime),
        "logs" => Some(KnownAction::Logs),
        "settings" => Some(KnownAction::Settings),
        _ => None,
    })
}

/// `action.label` when the action is an object.
fn action_label(e: &serde_json::Value) -> Option<String> {
    let l = e.get("action")?.get("label")?.as_str()?.trim();
    (!l.is_empty() && l.chars().count() <= 40 && !l.chars().any(char::is_control)).then(|| l.to_string())
}

impl KnownList {
    /// Parses the list; entries that break the format's limits are left out (one bad entry never hides the rest).
    /// Every shape the relay serves is read (docs/relay-api.md, relay/known.mjs: `{issues}` or a bare list, `text` as
    /// one string, `kiln: {min, max}`, `action: {label, to}`), and the launcher's own (`format`, `text` as a list,
    /// `all`). An entry that doesn't fit is left out on its own.
    pub fn parse(bytes: &[u8]) -> crate::Result<KnownList> {
        let doc: serde_json::Value = serde_json::from_slice(bytes).map_err(|e| crate::Error::new(crate::ErrorCode::Parse, format!("known-issues.json: {e}")))?;
        let (format, entries) = match &doc {
            serde_json::Value::Array(a) => (1, a.clone()),
            serde_json::Value::Object(o) => (o.get("format").and_then(|f| f.as_u64()).unwrap_or(1) as u32, o.get("issues").and_then(|i| i.as_array()).cloned().unwrap_or_default()),
            _ => return Err(crate::Error::new(crate::ErrorCode::Parse, "known-issues.json: not a list")),
        };
        if format != 1 {
            return Err(crate::Error::new(crate::ErrorCode::Parse, "known-issues.json: unknown format"));
        }
        let issues = entries.iter().filter_map(|e| {
            let mut i: KnownIssue = serde_json::from_value(e.clone()).ok()?;
            i.label = action_label(e);
            Some(i)
        }).collect();
        let mut list = KnownList { format, issues };
        let short = |s: &str, n: usize| !s.trim().is_empty() && s.chars().count() <= n && !s.chars().any(|c| c.is_control() && c != '\n');
        // the relay's limits (relay/known.mjs knownEntry): title 120, fix 1000, a one-line copy of 300, 20 findings
        list.issues.retain(|i| {
            super::relay::check_id(&i.id).is_ok() && short(&i.title, 120) && short(&i.fix, 1000)
                && i.copy.as_deref().is_none_or(|c| short(c, 300) && !c.contains('\n')) && i.matches.findings.len() <= 20 && i.matches.text.len() <= 20
        });
        list.issues.truncate(200);
        Ok(list)
    }
}

/// The systems a report's facts count as.
fn systems(f: &crate::report::PublicFacts) -> Vec<&'static str> {
    if f.deck {
        vec!["deck", "linux"]
    } else if f.runner.as_deref() == Some("Windows") || f.os.to_ascii_lowercase().starts_with("windows") {
        vec!["windows"]
    } else {
        vec!["linux"]
    }
}

/// `until` ("2026-12-01" or RFC 3339) has passed at `now` (unix seconds).
fn expired(until: Option<&str>, now: i64) -> bool {
    let Some(u) = until.map(str::trim).filter(|u| !u.is_empty()) else { return false };
    let secs = crate::util::parse_rfc3339(u).or_else(|| crate::util::parse_rfc3339(&format!("{u}T23:59:59Z")));
    secs.is_some_and(|s| s < now)
}

impl KnownIssue {
    /// Whether this entry is about the report.
    pub fn matches(&self, r: &crate::report::Report, now: i64) -> bool {
        let m = &self.matches;
        if m.findings.is_empty() && m.text.is_empty() {
            return false;
        }
        if expired(self.until.as_deref(), now) {
            return false;
        }
        if !m.findings.is_empty() {
            let has = |id: &String| r.findings.iter().any(|f| &f.id == id);
            let ok = if m.all { m.findings.iter().all(has) } else { m.findings.iter().any(has) };
            if !ok {
                return false;
            }
        }
        if !m.text.is_empty() {
            // only the named findings' text (with `all` too, any one of them): another finding's words are not this
            // entry's (KR-KQS8: an EML note's "ShroudForge" put the ShroudForge fix on an Ultimate ASI Loader report)
            let named = |f: &&crate::report::Finding| m.findings.is_empty() || m.findings.contains(&f.id);
            let texts: Vec<String> = r.findings.iter().filter(named).map(|f| f.text.to_lowercase()).collect();
            if !m.text.iter().any(|w| { let w = w.trim().to_lowercase(); !w.is_empty() && texts.iter().any(|t| t.contains(&w)) }) {
                return false;
            }
        }
        if !m.os.is_empty() {
            let sys = systems(&r.facts);
            if !m.os.iter().any(|o| sys.contains(&o.to_ascii_lowercase().as_str())) {
                return false;
            }
        }
        if let Some(range) = m.kiln.as_deref().map(str::trim).filter(|x| !x.is_empty()) {
            let (Ok(range), Some(v)) = (crate::semver::VersionRange::try_parse(range), r.facts.kiln.as_deref().and_then(crate::semver::SemVersion::try_parse)) else { return false };
            if !range.satisfies(&v) {
                return false;
            }
        }
        true
    }
}

/// The known problem the report is about, if any: the first matching entry.
pub fn best<'a>(list: &'a KnownList, r: &crate::report::Report, now: i64) -> Option<&'a KnownIssue> {
    list.issues.iter().find(|i| i.matches(r, now))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::report::{Finding, Level, PublicFacts, Report};

    const NOW: i64 = 1_763_480_000; // 2025-11-18

    fn report(ids: &[(&str, &str)], deck: bool) -> Report {
        Report {
            findings: ids.iter().map(|(id, text)| Finding { id: id.to_string(), level: Level::Problem, text: text.to_string() }).collect(),
            facts: PublicFacts { kiln: Some("0.2.0-dev.29.18".into()), os: if deck { "SteamOS 3.7".into() } else { "Arch Linux".into() }, deck, runner: Some("GE-Proton10-3".into()), ..Default::default() },
            ..Default::default()
        }
    }

    fn list(json: &str) -> KnownList {
        KnownList::parse(json.as_bytes()).unwrap()
    }

    const LIST: &str = r#"{ "format": 1, "issues": [
        { "id": "night-sky-weather-plus", "title": "Night Sky and Weather Plus crash together", "fix": "Turn one of them off until Night Sky 0.4 is out.", "action": "mods",
          "match": { "findings": ["mod-failed", "crash"], "all": true, "text": ["night-sky"] } },
        { "id": "proton-override", "title": "Steam's launch option is missing", "fix": "Copy the line into Steam's launch options.", "copy": "WINEDLLOVERRIDES=\"dinput8=n,b\" %command%",
          "match": { "findings": ["proton-override", "not-loaded"], "os": ["linux"] } },
        { "id": "old-runtime", "title": "This Kiln is too old", "fix": "Update Kiln.", "match": { "findings": ["newer-mods"], "kiln": "<0.2.0-dev.29" } },
        { "id": "gone", "title": "Fixed long ago", "fix": "x", "until": "2025-01-01", "match": { "findings": ["crash"] } },
        { "id": "everything", "title": "Catch-all", "fix": "x", "match": { "os": ["linux"] } }
    ] }"#;

    #[test]
    fn a_report_meets_the_first_entry_whose_findings_and_words_it_has() {
        let l = list(LIST);
        let r = report(&[("mod-failed", "night-sky 0.3.1 failed at the last start"), ("crash", "Kiln wrote a crash report")], false);
        assert_eq!(best(&l, &r, NOW).unwrap().id, "night-sky-weather-plus");
        // all: one of the two findings is not enough
        let r = report(&[("mod-failed", "night-sky failed")], false);
        assert!(best(&l, &r, NOW).is_none());
        // the word must be in a named finding's text
        let r = report(&[("mod-failed", "big-stacks failed"), ("crash", "x")], false);
        assert!(best(&l, &r, NOW).is_none());
    }

    /// Support report KR-KQS8: the proxy-not-kiln finding said Ultimate ASI Loader, and a separate EML note said
    /// ShroudForge. The ShroudForge entry's words were found in the note, so the player was shown the ShroudForge fix.
    /// An entry's words count only in the findings it names.
    #[test]
    fn an_entrys_words_count_only_in_the_findings_it_names() {
        let l = list(r#"{ "issues": [
            { "id": "sf-over-kiln", "title": "ShroudForge replaced Kiln", "fix": "x", "match": { "findings": ["proxy-not-kiln"], "text": "ShroudForge" } },
            { "id": "ual-over-kiln", "title": "Ultimate ASI Loader replaced Kiln", "fix": "x", "match": { "findings": ["proxy-not-kiln"], "text": "Ultimate ASI Loader" } }
        ] }"#);
        let eml = ("eml-under-shroudforge", "kiln-eml handed your 2 EML packs to Kiln's ShroudForge at the last start: a, b");
        let proxy = |name: &str| format!("Kiln is installed, but dinput8.dll is now {name}, 412 KB: another mod's installer replaced Kiln's. \
            Reinstall Kiln on the launcher's Runtime page; it keeps the other DLL and loads it after Kiln.");
        let ual = proxy("Ultimate ASI Loader 9.6.0");
        let r = report(&[("proxy-not-kiln", ual.as_str()), eml], false);
        assert!(!l.issues[0].matches(&r, NOW), "ShroudForge is only in the EML note, not in the proxy-not-kiln finding");
        assert_eq!(best(&l, &r, NOW).map(|i| i.id.as_str()), Some("ual-over-kiln"));
        // the real ShroudForge wording still meets it, with the EML note there or not
        let sf = proxy("ShroudForge 1.4.2");
        assert_eq!(best(&l, &report(&[("proxy-not-kiln", sf.as_str()), eml], false), NOW).map(|i| i.id.as_str()), Some("sf-over-kiln"));
        assert_eq!(best(&l, &report(&[("proxy-not-kiln", sf.as_str())], false), NOW).map(|i| i.id.as_str()), Some("sf-over-kiln"));
        let not_installed = "Kiln is not installed: dinput8.dll is ShroudForge 1.4.2, 3.1 MB, not Kiln. Install Kiln on the launcher's Runtime page; it keeps that DLL and loads it after Kiln.";
        assert_eq!(best(&l, &report(&[("proxy-not-kiln", not_installed)], false), NOW).map(|i| i.id.as_str()), Some("sf-over-kiln"));
        // with `all`, the words may be in any of the named findings, never in one it doesn't name
        let l = list(LIST);
        let r = report(&[("mod-failed", "big-stacks failed"), ("crash", "Kiln wrote a crash report after night-sky")], false);
        assert_eq!(best(&l, &r, NOW).map(|i| i.id.as_str()), Some("night-sky-weather-plus"), "the second named finding has the words");
        let r = report(&[("mod-failed", "big-stacks failed"), ("crash", "x"), ("mod-loaded", "night-sky 0.3.1 loaded")], false);
        assert!(best(&l, &r, NOW).is_none(), "night-sky is only in a finding the entry does not name");
        // an entry that names no findings still reads every finding's text
        let l = list(r#"{ "issues": [ { "id": "kiln-menu-steam-screenshot", "title": "x", "fix": "x", "match": { "text": "steam screenshot" } } ] }"#);
        let r = report(&[("not-loaded", "x"), ("mod-conflict", "The Kiln menu key is also the Steam screenshot key")], false);
        assert_eq!(best(&l, &r, NOW).map(|i| i.id.as_str()), Some("kiln-menu-steam-screenshot"));
    }

    /// The live list's entries that name findings and words (frostdev.io/kiln/known-issues.json, 14 December 2026, their
    /// `match` as it is) still meet the reports they are for: their words are in the finding they name (report.rs's
    /// wording), and an EML note's "ShroudForge" no longer makes an Ultimate ASI Loader report a ShroudForge one.
    #[test]
    fn the_live_lists_worded_entries_still_meet_their_reports() {
        let l = list(r#"{ "issues": [
            { "id": "sf-over-kiln", "title": "x", "fix": "x", "match": { "findings": ["proxy-not-kiln"], "text": "dinput8.dll is now ShroudForge" } },
            { "id": "sf-instead-of-kiln", "title": "x", "fix": "x", "match": { "findings": ["proxy-not-kiln"], "text": "dinput8.dll is ShroudForge" } },
            { "id": "ual-over-kiln", "title": "x", "fix": "x", "match": { "findings": ["proxy-not-kiln"], "text": "Ultimate ASI Loader" } },
            { "id": "sf-unlimited-flight-old", "title": "x", "fix": "x", "match": { "findings": ["sf-mod-bundled-newer"], "text": "sf-unlimited-flight" } }
        ] }"#);
        let eml = ("eml-under-shroudforge", "kiln-eml handed your 2 EML packs to Kiln's ShroudForge at the last start: a, b");
        let at = |f: &[(&str, &str)]| best(&l, &report(f, false), NOW).map(|i| i.id.clone());
        let now = |name: &str| format!("Kiln is installed, but dinput8.dll is now {name}, 412 KB: another mod's installer replaced Kiln's.");
        let is = |name: &str| format!("Kiln is not installed: dinput8.dll is {name}, 412 KB, not Kiln.");
        assert_eq!(at(&[("proxy-not-kiln", now("ShroudForge 1.4.2").as_str()), eml]).as_deref(), Some("sf-over-kiln"));
        assert_eq!(at(&[("proxy-not-kiln", is("ShroudForge 1.4.2").as_str()), eml]).as_deref(), Some("sf-instead-of-kiln"));
        assert_eq!(at(&[("proxy-not-kiln", now("Ultimate ASI Loader 9.6.0").as_str()), eml]).as_deref(), Some("ual-over-kiln"));
        assert_eq!(at(&[("proxy-not-kiln", is("Ultimate ASI Loader").as_str()), eml]).as_deref(), Some("ual-over-kiln"));
        assert_eq!(at(&[("sf-mod-bundled-newer", "sf-unlimited-flight 1.2.0 is older than the 1.3.0 Kiln brings.")]).as_deref(), Some("sf-unlimited-flight-old"));
        // another bundled mod's note is not Unlimited Flight's, whatever else names it
        assert_eq!(at(&[("sf-mod-bundled-newer", "sf-fast-travel 1.0.0 is older than the 1.1.0 Kiln brings."), ("mod-loaded", "sf-unlimited-flight 1.3.0")]), None);
    }

    #[test]
    fn the_system_counts_and_a_deck_is_linux_too() {
        let l = list(LIST);
        assert_eq!(best(&l, &report(&[("not-loaded", "Kiln did not start")], false), NOW).unwrap().id, "proton-override");
        assert_eq!(best(&l, &report(&[("not-loaded", "Kiln did not start")], true), NOW).unwrap().id, "proton-override");
        let mut w = report(&[("not-loaded", "Kiln did not start")], false);
        w.facts.runner = Some("Windows".into());
        w.facts.os = "Windows 11".into();
        assert!(best(&l, &w, NOW).is_none(), "the Proton fix is not shown on Windows");
    }

    #[test]
    fn a_kiln_range_a_passed_date_and_an_entry_without_findings_never_match_wrongly() {
        let l = list(LIST);
        assert!(best(&l, &report(&[("newer-mods", "x")], false), NOW).is_none(), "0.2.0-dev.29.18 is not below 0.2.0-dev.29");
        let mut old = report(&[("newer-mods", "x")], false);
        old.facts.kiln = Some("0.2.0-dev.27".into());
        assert_eq!(best(&l, &old, NOW).unwrap().id, "old-runtime");
        // "gone" is past its date; "everything" names no finding
        assert!(best(&l, &report(&[("crash", "x")], false), NOW).is_none());
        assert!(l.issues.iter().find(|i| i.id == "gone").unwrap().matches(&report(&[("crash", "x")], false), 1_700_000_000), "before its date it did");
    }

    #[test]
    fn the_relays_shapes_read_too_a_single_word_a_min_max_range_an_action_object() {
        let l = list(r#"{ "issues": [
            { "id": "settings", "title": "A setting", "fix": "Change it.", "action": { "label": "Open Settings", "to": "settings" }, "match": { "findings": ["crash"] } },
        { "id": "night", "title": "Night Sky", "fix": "Turn it off.", "action": { "label": "Show my mods", "to": "play" },
              "match": { "findings": ["mod-failed"], "text": "night-sky", "kiln": { "min": "0.2.0-dev.29" } } }
        ], "updated": "2026-11-18T12:00:00Z" }"#);
        assert_eq!((l.issues[0].action, l.issues[0].label.as_deref()), (Some(KnownAction::Settings), Some("Open Settings")));
        let i = &l.issues[1];
        assert_eq!((l.format, i.action, i.matches.text.clone(), i.matches.kiln.clone()), (1, Some(KnownAction::Mods), vec!["night-sky".to_string()], Some(">=0.2.0-dev.29".to_string())));
        assert!(i.matches(&report(&[("mod-failed", "night-sky failed")], false), NOW));
    }

    /// The support session's first list (dev29/out/known-issues/known-issues.json, 18 November 2026), as it is:
    /// every entry is read, and each one matches a report that has its finding on its system and Kiln version.
    #[test]
    fn the_support_sessions_list_reads_whole_and_each_entry_meets_its_report() {
        let l = KnownList::parse(include_bytes!("known-issues.example.json")).unwrap();
        assert_eq!(l.issues.len(), 6, "an entry was left out");
        for i in &l.issues {
            let f: Vec<(&str, &str)> = i.matches.findings.iter().map(|id| (id.as_str(), "x")).collect();
            let deck_only = !i.matches.os.is_empty() && !i.matches.os.iter().any(|o| o == "linux");
            let mut r = report(&f, deck_only);
            if let Some(max) = i.matches.kiln.as_deref().and_then(|k| k.strip_prefix("<=")) {
                assert_eq!(max, "0.2.0-dev.29.17");
                r.facts.kiln = Some("0.2.0-dev.29.16".into());
            }
            assert_eq!(best(&l, &r, NOW).map(|x| x.id.as_str()), Some(i.id.as_str()), "{}", i.id);
        }
        let at = |id: &str| l.issues.iter().find(|i| i.id == id).unwrap();
        assert_eq!((at("antivirus-files-missing").action, at("antivirus-files-missing").label.as_deref()), (Some(KnownAction::Runtime), Some("Open Runtime")));
        assert!(at("proton-override").copy.as_deref().is_some_and(|c| c.starts_with("WINEDLLOVERRIDES=")));
        // the live site's text: Repair (or Install) on the Runtime page, not the old reinstall steps
        assert_eq!(at("files-changed").fix, "Another installer or a manual copy changed Kiln's files in the game folder. Press Repair (or Install) on the Runtime page of the Kiln Launcher to put them back. Your kiln folder with your mods, profiles and settings is kept.");
        // the OptiScaler entry is for Kiln up to 0.2.0-dev.29.17 only
        let mut new = report(&[("optiscaler", "x")], false);
        new.facts.kiln = Some("0.2.0-dev.29.18".into());
        assert!(best(&l, &new, NOW).is_none());
        // the Proton entries are not for Windows
        let mut w = report(&[("proton-override", "x")], false);
        w.facts.os = "Windows 11".into();
        w.facts.runner = Some("Windows".into());
        assert!(best(&l, &w, NOW).is_none());
    }

    /// The Linux launcher's own finding (`ReportInput::findings`, the WebKit sandbox) goes through the report like the
    /// report's own, so the send dialog's known problem finds it.
    #[test]
    fn the_launchers_webkit_sandbox_finding_reaches_the_known_problem() {
        let input = crate::report::ReportInput {
            tool: "kiln-launcher 0.2.0-dev.29.18".into(),
            roots: Some(Vec::new()),
            deck: Some(false),
            redactor: Some(crate::report::Redactor::new(None, None, None)),
            launcher_log: Some(super::super::testing::tmp("known-webkit").path().join("none.log")),
            findings: vec![Finding { id: "webkit-sandbox".into(), level: Level::Problem, text: "WebKit's sandbox cannot start on this system.".into() }],
            ..Default::default()
        };
        let r = crate::report::build(&input);
        assert!(r.findings.iter().any(|f| f.id == "webkit-sandbox"), "{:?}", r.findings);
        let l = KnownList::parse(include_bytes!("known-issues.example.json")).unwrap();
        let hit = best(&l, &r, NOW).map(|i| i.id.clone());
        // the entry is for Linux and the Deck: on those it matches; elsewhere nothing does
        if crate::report::os_info().name.to_ascii_lowercase().contains("windows") {
            assert_eq!(hit, None);
        } else {
            assert_eq!(hit.as_deref(), Some("webkit-sandbox"));
        }
    }

    /// (0.2.0-dev.32.17) The launcher's finding for a server that runs without the Kiln in its folder reaches a known
    /// problem that names it (on every system: a list entry may narrow it to Windows).
    #[test]
    fn the_launchers_server_kiln_silent_finding_reaches_the_known_problem() {
        let silent = crate::server::KilnSilent { pid: 4242, installed: "0.2.0-dev.32.16".into(), started: None, proxy_log: None,
            server_prefers_system32: Some(true), launcher_prefers_system32: Some(true) };
        let input = crate::report::ReportInput {
            tool: "kiln-launcher 0.2.0-dev.32.17".into(),
            roots: Some(Vec::new()),
            deck: Some(false),
            redactor: Some(crate::report::Redactor::new(None, None, None)),
            launcher_log: Some(super::super::testing::tmp("known-silent").path().join("none.log")),
            findings: vec![crate::server::run::kiln_silent_finding("steam", &silent)],
            ..Default::default()
        };
        let r = crate::report::build(&input);
        assert!(r.findings.iter().any(|f| f.id == "server-kiln-silent" && f.level == Level::Problem), "{:?}", r.findings);
        let l = list(r#"{ "format": 1, "issues": [
            { "id": "proton-override", "title": "Steam's launch option is missing", "fix": "x", "match": { "findings": ["proton-override"] } },
            { "id": "server-kiln-silent", "title": "Kiln did not load on your server", "fix": "Start the launcher from the Start menu, then Repair.",
              "match": { "findings": ["server-kiln-silent"], "text": ["prefer system images"] } }
        ] }"#);
        assert_eq!(best(&l, &r, NOW).map(|i| i.id.as_str()), Some("server-kiln-silent"));
    }

    #[test]
    fn the_list_keeps_good_entries_and_drops_broken_ones() {
        let l = list(r#"{ "format": 1, "issues": [
            { "id": "ok", "title": "Fine", "fix": "Do this.", "match": { "findings": ["crash"] } },
            { "id": "bad id!", "title": "x", "fix": "y", "match": { "findings": ["crash"] } },
            { "id": "notitle", "title": "", "fix": "y", "match": { "findings": ["crash"] } }
        ] }"#);
        assert_eq!(l.issues.iter().map(|i| i.id.as_str()).collect::<Vec<_>>(), ["ok"]);
        // the relay's limits: a title of 120 and a fix of 1000 are kept, longer ones are left out
        let at = |t: usize, f: usize| format!(r#"{{ "issues": [{{ "id": "x", "title": "{}", "fix": "{}", "match": {{ "findings": ["crash"] }} }}] }}"#, "t".repeat(t), "f".repeat(f));
        assert_eq!(KnownList::parse(at(120, 1000).as_bytes()).unwrap().issues.len(), 1);
        assert_eq!(KnownList::parse(at(121, 10).as_bytes()).unwrap().issues.len(), 0);
        assert_eq!(KnownList::parse(at(10, 1001).as_bytes()).unwrap().issues.len(), 0);
        assert!(KnownList::parse(br#"{ "format": 2, "issues": [] }"#).is_err());
        assert!(KnownList::parse(b"not json").is_err());
    }
}
