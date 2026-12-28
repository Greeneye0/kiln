// SPDX-License-Identifier: MIT
//! The knowledge and checking tools (hosted and local): pure functions of the data bundle and the arguments. They
//! never read a file, never run what they are given, and quote pasted input only in short, redacted excerpts.

use super::bundle::{ApiMember, ApiType, Bundle, CapRow, Note, REPO, SITE, page_url};
use super::explain;
use super::text::{self, cut};
use kiln_manage::semver::{self, ApiRequirement, SemVersion, VersionRange};
use serde_json::Value;
use std::collections::HashSet;
use std::fmt::Write as _;

/// A tool's answer: Ok(text) or Err(text the agent reads, with what to do).
pub type Out = Result<String, String>;

/// The longest query or name any tool takes.
pub const MAX_QUERY: usize = 300;
/// kiln_validate's input, at most.
pub const MAX_VALIDATE: usize = 64 * 1024;
/// kiln_request_api: one field, at most.
const MAX_FIELD: usize = 4000;

pub const DISCORD: &str = "https://discord.gg/7pjr8SMTfU";
pub const DISCORD_PAGE: &str = "https://frostdev.io/kiln/discord";

fn s<'a>(a: &'a Value, k: &str) -> Option<&'a str> {
    a.get(k).and_then(Value::as_str).map(str::trim).filter(|x| !x.is_empty())
}

fn n(a: &Value, k: &str, default: usize, max: usize) -> usize {
    a.get(k).and_then(Value::as_u64).map(|v| (v as usize).clamp(1, max)).unwrap_or(default)
}

fn need<'a>(a: &'a Value, k: &str) -> Result<&'a str, String> {
    let v = s(a, k).ok_or_else(|| format!("`{k}` is required"))?;
    if v.chars().count() > MAX_QUERY {
        return Err(format!("`{k}` is longer than {MAX_QUERY} characters: ask a shorter question"));
    }
    Ok(v)
}

fn opt<'a>(a: &'a Value, k: &str) -> Result<Option<&'a str>, String> {
    match s(a, k) {
        Some(v) if v.chars().count() > MAX_QUERY => Err(format!("`{k}` is longer than {MAX_QUERY} characters")),
        v => Ok(v),
    }
}

pub fn footer(b: &Bundle) -> String {
    format!("\n\n(Kiln {} data, mod API {})", b.meta.kiln, b.meta.mod_api)
}

/// Ends an answer with one blank line and the data's version.
fn finish(out: &mut String, b: &Bundle) {
    let keep = out.trim_end().len();
    out.truncate(keep);
    out.push_str(&footer(b));
}

// ------------------------------------------------------------------------------------------------ search ----

pub fn search(b: &Bundle, a: &Value) -> Out {
    let q = need(a, "query")?;
    let limit = n(a, "limit", 6, 15);
    let source = opt(a, "source")?.unwrap_or("all");
    if !matches!(source, "all" | "wiki" | "docs" | "skill" | "releases") {
        return Err("`source` is all, wiki, docs, skill or releases".into());
    }
    if source == "releases" {
        let notes = notes_about(b, q, limit, true);
        if notes.is_empty() {
            return Ok(format!("No point of the newest releases' notes matches \"{q}\".{}", footer(b)));
        }
        let mut out = format!("Release notes about \"{q}\" (what a release changed holds from that release on):\n");
        write_notes(&mut out, &notes, 600);
        finish(&mut out, b);
        return Ok(out);
    }
    let keep = |i: usize| source == "all" || b.docs[b.sections[i].doc].source == source;
    let hits = b.search.query(q, limit * 3, &keep);
    // what a release changed is often said nowhere else
    let notes = if source == "all" { notes_about(b, q, 2, false) } else { vec![] };
    if hits.is_empty() && notes.is_empty() {
        return Ok(format!("Nothing in the wiki, docs or skill matches \"{q}\". Try other words or kiln_api for an API name. If Kiln lacks an API or feature for what the mod needs, strongly suggest reaching out to the Kiln team rather than building a workaround: draft a request with kiln_request_api for {REPO}/issues or ask in #mod-dev ({DISCORD_PAGE}, {DISCORD}).{}", footer(b)));
    }
    let mut out = format!("Results for \"{q}\":\n");
    let mut seen = HashSet::new();
    let mut k = 0;
    for (i, _) in hits {
        let sec = &b.sections[i];
        if !seen.insert((sec.doc, sec.anchor.clone())) {
            continue;
        }
        k += 1;
        let doc = &b.docs[sec.doc];
        let head = if sec.heading.is_empty() || sec.heading == doc.title { doc.title.clone() } else { format!("{} — {}", doc.title, sec.heading) };
        let _ = writeln!(out, "\n{k}. {head} ({}) {}", doc.source, b.link(sec.doc, &sec.anchor));
        for l in text::snippet(&sec.text, q, 320).lines() {
            let _ = writeln!(out, "   {l}");
        }
        if k >= limit {
            break;
        }
    }
    if !notes.is_empty() {
        out.push_str("\nFrom the release notes (a later release overrules an earlier one; `source: releases` gives more):\n");
        write_notes(&mut out, &notes, 300);
    }
    finish(&mut out, b);
    Ok(out)
}

// ------------------------------------------------------------------------------------------- release notes ----

/// Words that say nothing about a point of a release note: nearly every one has them.
const NOTE_NOISE: &[&str] = &["much", "many", "have", "has", "once", "when", "which", "why", "any", "some", "mod", "mods", "kiln", "not", "no", "does", "did", "game", "without", "off"];

/// What the API calls a buff, the release notes often call an effect.
const SAME_IN_NOTES: &[(&str, &str)] = &[("buff", "effect"), ("buffs", "effects")];

fn telling_terms(q: &str) -> Vec<String> {
    text::terms(q).into_iter().filter(|t| !NOTE_NOISE.contains(&t.as_str())).collect()
}

/// The points of the newest releases' notes that hold at least two of the query's words, best first. With one word
/// left in the query it must be a name (a digit, a dot or a capital inside it), unless `lone_word`.
fn notes_about<'a>(b: &'a Bundle, q: &str, limit: usize, lone_word: bool) -> Vec<&'a Note> {
    let terms = telling_terms(q);
    let name = q.split_whitespace().map(|w| w.trim_end_matches(['.', '?', '!', ',']))
        .any(|w| w.contains(|c: char| c.is_ascii_digit() || c == '.') || w.chars().skip(1).any(char::is_uppercase));
    if terms.is_empty() || (terms.len() == 1 && !lone_word && !name) {
        return vec![];
    }
    let need = terms.len().min(2);
    // each word of the query with the word the notes may use for it
    let groups: Vec<Vec<&str>> = terms.iter().map(|t| {
        std::iter::once(t.as_str()).chain(SAME_IN_NOTES.iter().filter_map(|(a, b)| if t == a { Some(*b) } else { (t == b).then_some(*a) })).collect()
    }).collect();
    b.note_index.query(&groups.concat().join(" "), usize::MAX, &|_| true).into_iter()
        .map(|(i, _)| &b.note_list[i])
        .filter(|n| {
            let have: HashSet<String> = text::words(&n.text).into_iter().collect();
            let has = |w: &str| have.contains(w) || text::other_forms(w).iter().any(|o| have.contains(o));
            groups.iter().filter(|g| g.iter().any(|w| has(w))).count() >= need
        })
        .take(limit)
        .collect()
}

/// A point of a note as plain text: no bold marks, a link as its words.
fn plain(s: &str) -> String {
    let s = s.replace("**", "");
    let mut out = String::new();
    let mut rest = s.as_str();
    while let Some(i) = rest.find("](") {
        let (head, tail) = (&rest[..i], &rest[i + 2..]);
        match (head.rfind('['), tail.find(')')) {
            (Some(open), Some(close)) => {
                out.push_str(&head[..open]);
                out.push_str(&head[open + 1..]);
                rest = &tail[close + 1..];
            }
            _ => {
                out.push_str(&rest[..i + 2]);
                rest = tail;
            }
        }
    }
    out.push_str(rest);
    out
}

fn write_notes(out: &mut String, notes: &[&Note], max: usize) {
    for n in notes {
        let _ = writeln!(out, "- {}: {}", n.version, cut(&plain(&n.text), max));
    }
}

// --------------------------------------------------------------------------------------------------- api ----

/// The release and mod API that added a type (`Type`) or member (`Type.Member`), from api-history.tsv.
pub fn since(b: &Bundle, t: &ApiType, key: &str) -> Option<(String, String)> {
    // two services can have a type of the same name (MarkerShape): each has its own record
    let twin = b.types.iter().any(|o| o.name == t.name && o.assembly != t.assembly);
    twin.then(|| b.since.get(&format!("{}/{key}", t.assembly))).flatten().or_else(|| b.since.get(key)).cloned()
}

fn api_ref(asm: &str) -> String {
    format!("{SITE}/kiln/api/api/services/{asm}.html")
}

fn type_links(b: &Bundle, t: &ApiType) -> Vec<String> {
    let mut v = vec![];
    if let Some(pages) = b.wiki_pages.get(&t.assembly) {
        for (slug, title) in pages.iter().take(3) {
            v.push(format!("wiki \"{title}\" {SITE}/kiln/wiki/{slug}"));
        }
    }
    if t.kind == "managed" {
        v.push(format!("API reference {}", api_ref(&t.assembly)));
    }
    if let Some(asm) = b.assemblies.iter().find(|x| x.name == t.assembly) {
        for g in asm.guides.iter().take(2) {
            v.push(format!("skill {SITE}/kiln/agents/kiln-modding/references/{g}"));
        }
        for d in asm.docs.iter().take(2) {
            v.push(format!("docs {}", page_url(&format!("docs/{d}"), "")));
        }
    }
    v.push(format!("index {SITE}/kiln/agents/kiln-modding/references/api-index/{}", t.file));
    v
}

fn caps_of(b: &Bundle, key: &str) -> Vec<String> {
    b.attrs.get(key).into_iter().flatten().filter_map(|a| a.strip_prefix("capability:").map(str::to_string)).collect()
}

fn experimental_of(b: &Bundle, key: &str) -> Option<String> {
    b.attrs.get(key).into_iter().flatten().find_map(|a| a.strip_prefix("experimental:").map(str::to_string))
}

/// Rows whose documentation names the type (`combat.action_speed` says "ActionSpeed scales ...").
fn rows_naming(b: &Bundle, t: &ApiType) -> Vec<String> {
    let w = |c: Option<char>| c.is_none_or(|c| !c.is_alphanumeric() && c != '_');
    b.caps.iter().filter(|r| {
        r.says.match_indices(t.name.as_str()).any(|(i, _)| w(r.says[..i].chars().next_back()) && w(r.says[i + t.name.len()..].chars().next()))
    }).map(|r| r.name.clone()).take(6).collect()
}

fn service_row(b: &Bundle, t: &ApiType) -> Option<String> {
    let short = t.assembly.strip_prefix("Kiln.")?.to_ascii_lowercase();
    let name = format!("kiln.{short}");
    b.caps.iter().any(|r| r.name == name).then_some(name)
}

fn describe_type(b: &Bundle, t: &ApiType, out: &mut String) {
    let services = b.assemblies.iter().find(|x| x.name == t.assembly).map(|x| x.services.clone()).unwrap_or_default();
    let _ = writeln!(out, "## {} ({}{})", t.name, t.assembly, if t.kind == "native" { ", native ABI" } else { "" });
    if !t.summary.is_empty() {
        let _ = writeln!(out, "{}", t.summary);
    }
    let since = since(b, t, &t.name);
    let _ = writeln!(out, "- Mod API: {}{}", t.api.as_deref().unwrap_or("0.2.1 or older"), since.map(|(r, _)| format!(" (Kiln {r})")).unwrap_or_default());
    match experimental_of(b, &t.name) {
        Some(x) => { let _ = writeln!(out, "- Experimental: yes ({x}): a lab or test API, not for released mods"); }
        None => { let _ = writeln!(out, "- Experimental: no"); }
    }
    if !services.is_empty() && t.kind == "managed" {
        let _ = writeln!(out, "- KilnServices: {services}");
    }
    let mut caps = caps_of(b, &t.name);
    caps.extend(rows_naming(b, t));
    if let Some(r) = service_row(b, t) {
        caps.push(format!("{r} (the service)"));
    }
    if !caps.is_empty() {
        let _ = writeln!(out, "- Capability rows: {}", caps.join(", "));
    }
    if let Some(e) = &t.enum_values {
        let _ = writeln!(out, "- Values: {}", cut(e, 600));
    }
    if !t.members.is_empty() {
        let _ = writeln!(out, "- {} member(s): {}", t.members.len(), cut(&t.members.iter().map(|m| m.name.as_str()).collect::<Vec<_>>().join(", "), 500));
    }
    let _ = writeln!(out, "- Links: {}", type_links(b, t).join("; "));
}

fn describe_member(b: &Bundle, t: &ApiType, m: &ApiMember, out: &mut String) {
    let key = format!("{}.{}", t.name, m.name);
    let _ = writeln!(out, "## {key} ({})", t.assembly);
    let _ = writeln!(out, "`{}`", m.signature);
    if !m.summary.is_empty() {
        let _ = writeln!(out, "{}", m.summary);
    }
    let api = m.api.clone().or(t.api.clone()).unwrap_or_else(|| "0.2.1 or older".into());
    let since = since(b, t, &key);
    let _ = writeln!(out, "- Mod API: {api}{}", since.map(|(r, _)| format!(" (Kiln {r})")).unwrap_or_default());
    match experimental_of(b, &key).or_else(|| experimental_of(b, &t.name)) {
        Some(x) => { let _ = writeln!(out, "- Experimental: yes ({x})"); }
        None => { let _ = writeln!(out, "- Experimental: no"); }
    }
    let mut caps = caps_of(b, &key);
    caps.extend(caps_of(b, &t.name));
    caps.extend(rows_naming(b, t));
    if let Some(r) = service_row(b, t) {
        caps.push(format!("{r} (the service)"));
    }
    if !caps.is_empty() {
        let _ = writeln!(out, "- Capability rows: {} (kiln_capabilities explains them)", caps.join(", "));
    }
    let _ = writeln!(out, "- Type: {} — {}", t.name, cut(&t.summary, 200));
    let _ = writeln!(out, "- Links: {}", type_links(b, t).join("; "));
}

pub fn api(b: &Bundle, a: &Value) -> Out {
    let q = need(a, "name")?;
    let q = q.trim_start_matches("Kiln.").split('(').next().unwrap_or(q).trim();
    let (tname, mname) = match q.rsplit_once('.') {
        Some((t, m)) => (Some(t.rsplit('.').next().unwrap_or(t)), m),
        None => (None, q),
    };
    let mut out = String::new();
    let mut found = 0;
    let eq = |x: &str, y: &str| x.eq_ignore_ascii_case(y);
    if let Some(tn) = tname {
        for t in b.types.iter().filter(|t| t.name == tn).chain(b.types.iter().filter(|t| t.name != tn && eq(&t.name, tn))) {
            let ms: Vec<&ApiMember> = t.members.iter().filter(|m| m.name == mname).collect();
            let ms = if ms.is_empty() { t.members.iter().filter(|m| eq(&m.name, mname)).collect() } else { ms };
            for m in ms.into_iter().take(6) {
                if found > 0 {
                    out.push('\n');
                }
                describe_member(b, t, m, &mut out);
                found += 1;
            }
        }
        // `Content.Buffs.GetSlotBudget`: Buffs is a member, and its type holds GetSlotBudget
        if found == 0 {
            let mut done: Vec<&str> = vec![];
            for holder in &b.types {
                for p in holder.members.iter().filter(|p| p.name == tn) {
                    let Some(result) = p.signature.split("-> ").nth(1).and_then(|r| r.split(|c: char| !c.is_alphanumeric() && c != '_').next()) else { continue };
                    if done.contains(&result) {
                        continue;
                    }
                    done.push(result);
                    for t in b.types.iter().filter(|t| t.name == result) {
                        for m in t.members.iter().filter(|m| m.name == mname).take(6) {
                            let _ = writeln!(out, "`{}.{}` is a `{}`; its member:", holder.name, p.name, t.name);
                            describe_member(b, t, m, &mut out);
                            found += 1;
                        }
                    }
                }
            }
        }
    } else {
        for t in b.types.iter().filter(|t| t.name == mname).chain(b.types.iter().filter(|t| t.name != mname && eq(&t.name, mname))).take(4) {
            if found > 0 {
                out.push('\n');
            }
            describe_type(b, t, &mut out);
            found += 1;
        }
        if found == 0 {
            for t in &b.types {
                for m in t.members.iter().filter(|m| m.name == mname) {
                    if found >= 8 {
                        break;
                    }
                    if found > 0 {
                        out.push('\n');
                    }
                    describe_member(b, t, m, &mut out);
                    found += 1;
                }
            }
        }
    }
    if found == 0 {
        // in the API record but not in the index: experimental, a lab member or compiler-made
        let key = q.to_string();
        let recorded = b.history.iter().find(|(e, _, _)| e.contains(&format!("Kiln.{key}")) || e.contains(&format!(".{key}(")) || e.contains(&format!(".{key} ")));
        let mut msg = format!("No public type or member \"{q}\" in the API index of Kiln {}.", b.meta.kiln);
        if let Some((e, r, api)) = recorded {
            let _ = write!(msg, " The API record has `{}` (Kiln {r}, mod API {api}): it is experimental (`[Experimental(\"KILNX...\")]`), a lab member or made by the compiler, so the index leaves it out.", cut(e, 160));
            if let Some(x) = experimental_of(b, &key) {
                let _ = write!(msg, " It is marked {x}.");
            }
        }
        let close = suggestions(b, mname);
        if !close.is_empty() {
            let _ = write!(msg, " Close names: {}.", close.join(", "));
        }
        let _ = write!(msg, " kiln_search finds it by what it does. If Kiln has no API for what the mod needs, strongly suggest reaching out to the Kiln team instead of building a workaround: draft a request with kiln_request_api for {REPO}/issues or ask in Discord #mod-dev ({DISCORD_PAGE}, {DISCORD}).");
        return Err(msg);
    }
    finish(&mut out, b);
    Ok(out)
}

fn suggestions(b: &Bundle, name: &str) -> Vec<String> {
    let l = name.to_ascii_lowercase();
    let mut v: Vec<String> = vec![];
    for t in &b.types {
        if t.name.to_ascii_lowercase().contains(&l) || (l.len() >= 4 && l.contains(&t.name.to_ascii_lowercase()) && t.name.len() >= 4) {
            v.push(t.name.clone());
        }
        for m in &t.members {
            if m.name.to_ascii_lowercase() == l || (l.len() >= 5 && m.name.to_ascii_lowercase().contains(&l)) {
                v.push(format!("{}.{}", t.name, m.name));
            }
        }
        if v.len() > 40 {
            break;
        }
    }
    v.sort();
    v.dedup();
    v.truncate(10);
    v
}

pub fn api_list(b: &Bundle, a: &Value) -> Out {
    let q = need(a, "of")?.trim();
    let limit = n(a, "limit", 80, 400);
    let offset = a.get("offset").and_then(Value::as_u64).unwrap_or(0) as usize;
    let filter = opt(a, "filter")?.map(str::to_ascii_lowercase);
    let qn = q.strip_prefix("Kiln.").unwrap_or(q);
    let asm = b.assemblies.iter().find(|x| x.name == q || x.name.strip_prefix("Kiln.").is_some_and(|s| s.eq_ignore_ascii_case(qn)) || x.services.eq_ignore_ascii_case(qn));
    let mut out = String::new();
    if let Some(asm) = asm {
        let mut types: Vec<&ApiType> = b.types.iter().filter(|t| t.assembly == asm.name).filter(|t| filter.as_ref().is_none_or(|f| t.name.to_ascii_lowercase().contains(f) || t.summary.to_ascii_lowercase().contains(f))).collect();
        types.sort_by(|x, y| x.name.cmp(&y.name));
        let _ = writeln!(out, "{} (KilnServices: {}): {}. {} type(s){}.", asm.name, asm.services, asm.purpose, types.len(), if offset > 0 { format!(", from {offset}") } else { String::new() });
        for t in types.iter().skip(offset).take(limit) {
            let _ = writeln!(out, "- {}{} — {}", t.name, t.api.as_deref().map(|v| format!(" `{v}`")).unwrap_or_default(), cut(&t.summary, 140));
        }
        if types.len() > offset + limit {
            let _ = writeln!(out, "... {} more: offset {}", types.len() - offset - limit, offset + limit);
        }
        let _ = write!(out, "API reference: {}; kiln_api <Type> for one type.", api_ref(&asm.name));
    } else {
        // every type of the name: two services can each have one
        let mut same: Vec<&ApiType> = b.types.iter().filter(|t| t.name == qn).collect();
        if same.is_empty() {
            same.extend(b.types.iter().find(|t| t.name.eq_ignore_ascii_case(qn)));
        }
        if same.is_empty() {
            let names: Vec<String> = b.assemblies.iter().map(|x| x.name.trim_start_matches("Kiln.").to_string()).collect();
            return Err(format!("\"{q}\" is no service, assembly or type. Services: {}. A type: kiln_api_list with its name (ActionSpeed).", names.join(", ")));
        }
        for t in same {
            let ms: Vec<&ApiMember> = t.members.iter().filter(|m| filter.as_ref().is_none_or(|f| m.signature.to_ascii_lowercase().contains(f) || m.summary.to_ascii_lowercase().contains(f))).collect();
            let _ = writeln!(out, "{} ({}): {}. {} member(s).", t.name, t.assembly, cut(&t.summary, 200), ms.len());
            if let Some(e) = &t.enum_values {
                let _ = writeln!(out, "enum: {}", cut(e, 1500));
            }
            for m in ms.iter().skip(offset).take(limit) {
                let _ = writeln!(out, "- `{}`{} — {}", m.signature, m.api.as_deref().map(|v| format!(" `{v}`")).unwrap_or_default(), cut(&m.summary, 160));
            }
            if ms.len() > offset + limit {
                let _ = writeln!(out, "... {} more: offset {}", ms.len() - offset - limit, offset + limit);
            }
        }
    }
    finish(&mut out, b);
    Ok(out)
}

// ---------------------------------------------------------------------------------------------- capabilities ----

/// What to do about an off row, by its reason code.
pub fn reason_fix(code: &str) -> &'static str {
    match code {
        "none" => "nothing: it works",
        "symbol-missing" => "the game build moved a function this feature needs (often after a game patch): update Kiln; until then the mod must degrade (`Capabilities.Is(name)` or the service's `Available` first)",
        "service-missing" => "the service's DLL is not installed, was skipped or failed to load: kiln.log has its load line (kiln_explain_log); Repair the runtime in the launcher; on a client, the player's Kiln lacks it",
        "service-older" => "the installed service is older than the caller needs: update Kiln (the launcher's Runtime page); a planned row stays off until its release",
        "wrong-side" => "server-only on a client, or client-only on a server: run that code on the side that has it (`side` in kiln.mod.json, `Game.IsServer`)",
        "needs-kiln-client" => "works only for players whose client runs Kiln: say `\"clients\": \"kiln\"` in kiln.mod.json, or check per player and degrade for vanilla clients",
        "policy" => "switched off by configuration, the build policy (safe idle on an unverified game build) or held for a game check: update Kiln for a new game build; a held row opens in a release",
        "faulted" => "it was on and faulted, or its hook could not go in (another loader on the same function): kiln.log's hooks lines and kiln/state/hooks.json say which; try without the other loader",
        "offline" => "no game in this process (Kiln.TestKit, a tool): use the TestKit's fakes; in a game the row is decided",
        "session" => "it waits for the world: ask again after `ServerStartedEvent` (a client: in `Client.Tick`), or subscribe to `CapabilityChangedEvent`",
        "unknown" => "no row of this name: check the spelling (kiln_capabilities with a query)",
        "conflict" => "check `Capabilities.Is(name)` before using the feature. Look for the game function and module in the reason text or on the launcher's Conflicts page. If a module is named, try disabling its mod and restarting the game.",
        "not-applicable" => "this game build never reads what the row names (Kiln has per-build evidence that no game code reads the field), so a value set there would change nothing: leave it out; the edit is refused like any unavailable field",
        "reserved" => "not a fault: this version of Kiln does not build the feature on this side, on any game build, so nothing in the install or game needs fixing and the row stays off: check `Capabilities.Is(name)` and degrade, or leave the feature out",
        _ => "a code this Kiln has no name for (`other-<n>`): treat it as unavailable and update the tools",
    }
}

fn describe_row(r: &CapRow, out: &mut String) {
    let _ = writeln!(out, "## {}", r.name);
    if !r.says.is_empty() {
        let _ = writeln!(out, "{}", cut(&r.says, 700));
    }
    if !r.kind.is_empty() {
        let _ = writeln!(out, "- Kind: {}", cut(&r.kind, 300));
    }
    if !r.reported_by.is_empty() {
        let _ = writeln!(out, "- Reported by: {}", cut(&r.reported_by, 400));
    }
    if !r.unconfirmed.is_empty() {
        let _ = writeln!(out, "- Not yet seen: {}", cut(&r.unconfirmed, 300));
    }
    if let Some(sv) = &r.server {
        let _ = writeln!(out, "- On the last checked server build: {sv}{}", r.why.as_deref().map(|w| format!(" ({})", cut(w, 300))).unwrap_or_default());
    }
    if !r.section.is_empty() {
        let _ = writeln!(out, "- Listed under: {} ({})", r.section, page_url("docs/services/caps.md", &text::slug(&r.section)));
    }
}

pub fn capabilities(b: &Bundle, a: &Value) -> Out {
    let name = opt(a, "name")?;
    let query = opt(a, "query")?;
    let reason = opt(a, "reason")?;
    let mut out = String::new();
    if let Some(code) = reason {
        let meaning = b.reasons.iter().find(|(c, _)| c == code).map(|(_, m)| m.clone());
        let Some(meaning) = meaning.or_else(|| (code == "unknown").then(|| "no row of this name".to_string())) else {
            return Err(format!("\"{code}\" is no reason code. Codes: {}", b.reasons.iter().map(|(c, _)| c.as_str()).collect::<Vec<_>>().join(", ")));
        };
        let _ = writeln!(out, "Reason `{code}`: {meaning}\nWhat to do: {}", reason_fix(code));
        finish(&mut out, b);
        return Ok(out);
    }
    if let Some(nm) = name {
        if let Some(r) = b.caps.iter().find(|r| r.name == nm) {
            describe_row(r, &mut out);
            let members: Vec<&String> = b.attrs.iter().filter(|(_, v)| v.iter().any(|x| x == &format!("capability:{nm}"))).map(|(k, _)| k).collect();
            if !members.is_empty() {
                let mut m: Vec<&String> = members;
                m.sort();
                let _ = writeln!(out, "- `[RequiresCapability]` on: {}", cut(&m.iter().map(|s| s.as_str()).collect::<Vec<_>>().join(", "), 600));
            }
            let _ = writeln!(out, "\nAt run time: `Capabilities.Is(\"{nm}\")`, `Capabilities.Why(\"{nm}\")` (one sentence with the reason code), `CapabilityChangedEvent`; kiln/state/capabilities.json on the machine.");
            let _ = writeln!(out, "Reason codes: {}", b.reasons.iter().map(|(c, _)| c.as_str()).collect::<Vec<_>>().join(", "));
            finish(&mut out, b);
            return Ok(out);
        }
        let close: Vec<&str> = b.caps.iter().filter(|r| r.name.contains(nm) || nm.contains(r.name.as_str())).map(|r| r.name.as_str()).take(12).collect();
        let mut msg = format!("No capability row \"{nm}\" is listed in docs/services/caps.md{}.", if close.is_empty() { String::new() } else { format!(" (close: {})", close.join(", ")) });
        // the list can lag behind the code: say where the docs name it
        if nm.contains('.') {
            let mut named: Vec<String> = b.sections.iter().filter(|s| s.text.contains(&format!("`{nm}`"))).map(|s| b.link(s.doc, &s.anchor)).collect();
            named.dedup();
            named.truncate(3);
            if !named.is_empty() {
                let _ = write!(msg, " The docs name it: {}.", named.join(" "));
            }
        }
        msg.push_str(" A name that nothing registers answers Unavailable with reason `unknown` (`Capabilities.Why` says what the game has). kiln_capabilities with a query lists rows by word or prefix.");
        return Err(msg);
    }
    if let Some(q) = query {
        let ql = q.to_ascii_lowercase();
        let prefix: Vec<&CapRow> = b.caps.iter().filter(|r| r.name.starts_with(&ql)).collect();
        let rows: Vec<&CapRow> = if !prefix.is_empty() {
            prefix
        } else {
            rows_about(&b.caps, q)
        };
        if rows.is_empty() {
            return Err(format!("No capability row matches \"{q}\". Try a prefix (`combat.`, `crafting.`, `kiln.`, `ui.`, `visuals.`) or a word of what it does."));
        }
        let limit = n(a, "limit", 30, 200);
        let _ = writeln!(out, "{} row(s) for \"{q}\":", rows.len());
        for r in rows.iter().take(limit) {
            let _ = writeln!(out, "- `{}`{} — {}", r.name, r.server.as_deref().map(|s| format!(" [{s}]")).unwrap_or_default(), cut(&r.says, 150));
        }
        if rows.len() > limit {
            let _ = writeln!(out, "... {} more (limit)", rows.len() - limit);
        }
        let _ = write!(out, "kiln_capabilities with `name` explains one.");
        finish(&mut out, b);
        return Ok(out);
    }
    let _ = writeln!(out, "Capabilities: one table per process of what works here and why not. {} documented rows ({}).", b.caps.len(), page_url("docs/services/caps.md", ""));
    let _ = writeln!(out, "A row is `available`, `unavailable` or `pending` (decided once a world is there), with a reason code:");
    for (c, m) in &b.reasons {
        let _ = writeln!(out, "- `{c}`: {} → {}", cut(m, 160), reason_fix(c));
    }
    let _ = writeln!(out, "\nIn a mod: `if (!Capabilities.Is(\"items.fuel\")) {{ Log.Warn(Capabilities.Why(\"items.fuel\")); return; }}`; an off capability throws `KilnUnavailableException`; a mod that cannot work without a row names it in `features` (kiln.mod.json) so Kiln does not load it where the row is off.");
    let mut areas: Vec<&str> = b.caps.iter().filter_map(|r| r.name.split('.').next()).collect();
    areas.sort();
    areas.dedup();
    let _ = write!(out, "Areas: {}. Ask with `query` (a prefix or words) or `name`.", areas.join(", "));
    finish(&mut out, b);
    Ok(out)
}

/// The rows that say something of the query's words, best first: a rare word counts more, a word of the row's name
/// three times as much, and rows with far less than the best one are left out.
fn rows_about<'a>(caps: &'a [CapRow], q: &str) -> Vec<&'a CapRow> {
    let set = |t: &str| -> HashSet<String> { text::words(t).into_iter().collect() };
    let rows: Vec<(HashSet<String>, HashSet<String>)> = caps.iter().map(|r| (set(&r.name), set(&format!("{} {}", r.says, r.kind)))).collect();
    let mut score = vec![0.0f64; caps.len()];
    for w in text::terms(q) {
        let forms: Vec<String> = std::iter::once(w.clone()).chain(text::other_forms(&w)).collect();
        let has = |s: &HashSet<String>| forms.iter().any(|f| s.contains(f));
        let found: Vec<(usize, f64)> = rows.iter().enumerate().filter_map(|(i, (name, says))| {
            if has(name) { Some((i, 3.0)) } else { has(says).then_some((i, 1.0)) }
        }).collect();
        let rare = ((caps.len() as f64 + 1.0) / (found.len() as f64 + 0.5)).ln();
        for (i, k) in found {
            score[i] += k * rare;
        }
    }
    let best = score.iter().copied().fold(0.0, f64::max);
    let mut out: Vec<(f64, &CapRow)> = score.into_iter().zip(caps).filter(|(s, _)| *s > 0.0 && *s >= best * 0.4).collect();
    out.sort_by(|x, y| y.0.partial_cmp(&x.0).unwrap_or(std::cmp::Ordering::Equal).then(x.1.name.cmp(&y.1.name)));
    out.into_iter().map(|(_, r)| r).collect()
}

// ------------------------------------------------------------------------------------------------ schemas ----

/// What there is where a pointer stops: the names at its last part that exists, those like the missing one first.
fn nothing_at(file: &str, v: &Value, p: &str) -> String {
    let (mut at, mut missing) = (p, "");
    let found = loop {
        let Some((up, last)) = at.rsplit_once('/') else { break None };
        (at, missing) = (up, last);
        if let Some(x) = v.pointer(at) {
            break Some(x);
        }
    };
    let m = missing.to_ascii_lowercase();
    let (like, rest): (Vec<&str>, Vec<&str>) = found.and_then(Value::as_object).into_iter().flat_map(|o| o.keys().map(String::as_str)).partition(|k| {
        let k = k.to_ascii_lowercase();
        !m.is_empty() && (k.contains(&m) || (k.len() >= 3 && m.contains(&k)))
    });
    let mut msg = format!("{file} has nothing at {p} (a JSON pointer: /properties/side, /$defs/<name>).");
    if !like.is_empty() {
        let _ = write!(msg, " Like it there: {}.", like.join(", "));
    }
    if !rest.is_empty() {
        let _ = write!(msg, " At {}: {}", if at.is_empty() { "the top" } else { at }, cut(&rest.join(", "), 2500));
    }
    msg
}

fn schema_row<'a>(b: &'a Bundle, q: &str) -> Option<(String, Option<&'a Value>)> {
    let ql = q.to_ascii_lowercase();
    if b.schemas.contains_key(q) {
        return Some((q.to_string(), b.schema_index.iter().find(|r| r["schema"].as_str() == Some(q))));
    }
    let alias = match ql.as_str() {
        "manifest" | "kiln.mod.json" | "mod" => Some("kiln.mod.schema.json"),
        "blocks" | "block" | "json blocks" => Some("kiln-blocks.schema.json"),
        "content" | "data pack" | "datapack" | "data-pack" | "pack" => Some("content-pack.schema.json"),
        "registry" | "registry section" => Some("registry-section.schema.json"),
        "native" | "native.json" => Some("native.schema.json"),
        "modpack" => Some("kiln-modpack.schema.json"),
        "quests" => Some("kiln-quests.schema.json"),
        "programs" => Some("kiln-programs.schema.json"),
        "mod-values" | "values" => Some("kiln-mod-values.schema.json"),
        "vfx" => Some("kiln-vfx.schema.json"),
        _ => None,
    };
    if let Some(f) = alias.filter(|f| b.schemas.contains_key(*f)) {
        return Some((f.to_string(), b.schema_index.iter().find(|r| r["schema"].as_str() == Some(f))));
    }
    // registry/<name>
    let reg = ql.strip_prefix("registry/").or_else(|| ql.strip_prefix("registry:")).or_else(|| ql.strip_suffix(" registry"));
    if let Some(r) = reg {
        let f = format!("registry/{r}.json");
        if b.schemas.contains_key(&f) {
            return Some((f, None));
        }
    }
    // schemas.json: kind, name or a file the fileMatch globs name
    for r in &b.schema_index {
        let f = r["schema"].as_str().unwrap_or("");
        let hit = r["kind"].as_str().is_some_and(|k| k.eq_ignore_ascii_case(q))
            || r["name"].as_str().is_some_and(|n| n.to_ascii_lowercase().contains(&ql))
            || r["fileMatch"].as_array().into_iter().flatten().filter_map(Value::as_str).any(|g| !g.starts_with('!') && g.trim_start_matches("**/").to_ascii_lowercase() == ql);
        if hit && b.schemas.contains_key(f) {
            return Some((f.to_string(), Some(r)));
        }
    }
    b.schemas.keys().find(|k| k.to_ascii_lowercase().starts_with(&ql)).map(|k| (k.clone(), None))
}

fn type_of(v: &Value) -> String {
    if let Some(t) = v.get("type") {
        return match t {
            Value::Array(a) => a.iter().filter_map(Value::as_str).collect::<Vec<_>>().join("|"),
            _ => t.as_str().unwrap_or("").to_string(),
        };
    }
    if let Some(r) = v.get("$ref").and_then(Value::as_str) {
        return format!("→ {}", r.rsplit('/').next().unwrap_or(r));
    }
    if let Some(e) = v.get("enum").and_then(Value::as_array) {
        return format!("one of {}", cut(&e.iter().map(|x| x.to_string()).collect::<Vec<_>>().join(", "), 120));
    }
    if v.get("const").is_some() {
        return format!("= {}", v["const"]);
    }
    for k in ["oneOf", "anyOf"] {
        if let Some(a) = v.get(k).and_then(Value::as_array) {
            return a.iter().map(type_of).collect::<Vec<_>>().join(" or ");
        }
    }
    String::new()
}

pub fn schema(b: &Bundle, a: &Value) -> Out {
    let mut out = String::new();
    let Some(q) = opt(a, "name")? else {
        let _ = writeln!(out, "Schemas of the files a mod writes (schema/schemas.json):");
        for r in &b.schema_index {
            let f = r["schema"].as_str().unwrap_or("");
            let globs: Vec<&str> = r["fileMatch"].as_array().into_iter().flatten().filter_map(Value::as_str).filter(|g| !g.starts_with('!')).collect();
            let _ = writeln!(out, "- {} (`{f}`, kind {}): {}{}", r["name"].as_str().unwrap_or(f), r["kind"].as_str().unwrap_or("-"), globs.join(", "),
                r["docs"].as_str().map(|d| format!("; {}", page_url(&d.replace("docs/kiln/", "docs/"), ""))).unwrap_or_default());
        }
        let regs: Vec<&str> = b.schemas.keys().filter_map(|k| k.strip_prefix("registry/").and_then(|x| x.strip_suffix(".json"))).collect();
        if !regs.is_empty() {
            let _ = writeln!(out, "Registries (`registry/<name>`): {}", regs.join(", "));
        }
        let _ = write!(out, "kiln_schema with `name` (a file name, a kind, a schema file) shows one; `pointer` a part of it; kiln_validate checks a file.");
        finish(&mut out, b);
        return Ok(out);
    };
    let Some((file, row)) = schema_row(b, q) else {
        return Err(format!("No schema for \"{q}\". kiln_schema without a name lists them."));
    };
    let v = &b.schemas[&file];
    let full = a.get("full").and_then(Value::as_bool).unwrap_or(false);
    if let Some(p) = opt(a, "pointer")? {
        let part = v.pointer(p).ok_or_else(|| nothing_at(&file, v, p))?;
        let text = serde_json::to_string_pretty(part).unwrap_or_default();
        let _ = writeln!(out, "{file}{p}:\n```json\n{}\n```", cut(&text, 24_000));
        finish(&mut out, b);
        return Ok(out);
    }
    if full {
        let text = serde_json::to_string_pretty(v).unwrap_or_default();
        let _ = writeln!(out, "{file}{}:\n```json\n{}\n```", if text.len() > 48_000 { " (cut at 48 KB: use `pointer` for a part)" } else { "" }, cut(&text, 48_000));
        finish(&mut out, b);
        return Ok(out);
    }
    if v.get("registrySchema").is_some() {
        let _ = writeln!(out, "# Registry `{}` (`{file}`): entries of type {}, schema {} ({}{})", v["registry"].as_str().unwrap_or(""), v["typeName"].as_str().unwrap_or("?"),
            v["version"].as_str().unwrap_or("?"), v["stability"].as_str().unwrap_or("?"), v["experimentalId"].as_str().map(|x| format!(", {x}")).unwrap_or_default());
        if let Some(d) = v["doc"].as_str() {
            let _ = writeln!(out, "{}", cut(d, 600));
        }
        if let Some(r) = v["ids"]["rule"].as_str() {
            let _ = writeln!(out, "- Ids: game `{}`, mod `{}`. {}", v["ids"]["game"].as_str().unwrap_or(""), v["ids"]["mod"].as_str().unwrap_or(""), cut(r, 400));
        }
        if let Some(e) = v["entry"].as_object() {
            let _ = writeln!(out, "- Entries: add {}, remove {}", e.get("add").map(|x| x.to_string()).unwrap_or_default(), e.get("remove").map(|x| x.to_string()).unwrap_or_default());
        }
        let _ = writeln!(out, "Fields (type, when an edit applies, operations):");
        for (k, f) in v["fields"].as_object().into_iter().flatten() {
            let mut t = f["type"].as_str().unwrap_or("").to_string();
            if let Some(vals) = f["values"].as_array() {
                t = format!("{t} {}", cut(&vals.iter().filter_map(Value::as_str).collect::<Vec<_>>().join("|"), 80));
            }
            if let (Some(lo), Some(hi)) = (f.get("min"), f.get("max")) {
                t = format!("{t} {lo}..{hi}");
            }
            let _ = writeln!(out, "- `{k}` {t}, applies {}, ops {} — {}", f["applies"].as_str().unwrap_or("?"), f["ops"].as_str().unwrap_or("?"), cut(f["doc"].as_str().unwrap_or(""), 160));
        }
        let _ = writeln!(out, "Docs: {}", page_url(&format!("docs/modding/registries/{}.md", v["registry"].as_str().unwrap_or("README")), ""));
        let _ = write!(out, "`pointer` (/fields/<name>) shows a part; `full` the whole file.");
        finish(&mut out, b);
        return Ok(out);
    }
    let _ = writeln!(out, "# {} (`{file}`)", v["title"].as_str().unwrap_or(&file));
    if let Some(d) = v["description"].as_str() {
        let _ = writeln!(out, "{}", cut(d, 600));
    }
    if let Some(r) = row {
        let d = &r["dialect"];
        let _ = writeln!(out, "- Files: {}; comments {}, trailing commas {}", r["fileMatch"].as_array().into_iter().flatten().filter_map(Value::as_str).collect::<Vec<_>>().join(", "),
            if d["comments"].as_bool() == Some(true) { "allowed" } else { "not allowed" }, if d["trailingCommas"].as_bool() == Some(true) { "allowed" } else { "not allowed" });
        if let Some(rd) = r["reader"].as_str() {
            let _ = writeln!(out, "- Read by: {}", cut(rd, 200));
        }
        if let Some(doc) = r["docs"].as_str() {
            let _ = writeln!(out, "- Docs: {}", page_url(&doc.replace("docs/kiln/", "docs/"), ""));
        }
    }
    if let Some(req) = v["required"].as_array() {
        let _ = writeln!(out, "- Required: {}", req.iter().filter_map(Value::as_str).collect::<Vec<_>>().join(", "));
    }
    if let Some(props) = v["properties"].as_object() {
        let _ = writeln!(out, "Properties:");
        for (k, p) in props {
            let _ = writeln!(out, "- `{k}` {} — {}", type_of(p), cut(p["description"].as_str().unwrap_or(""), 160));
        }
    }
    for key in ["$defs", "definitions"] {
        if let Some(d) = v[key].as_object() {
            let _ = writeln!(out, "Definitions ({}): {}", d.len(), cut(&d.keys().cloned().collect::<Vec<_>>().join(", "), 1200));
        }
    }
    let _ = write!(out, "`pointer` (/properties/<name>, /$defs/<name>) shows a part; `full` the whole schema.");
    finish(&mut out, b);
    Ok(out)
}

// ------------------------------------------------------------------------------------------------ validate ----

/// The pseudo-path kiln_validate lints a text as: a safe relative name the schemas' globs match.
pub fn validate_name(file_name: Option<&str>, kind: Option<&str>, text: &str) -> Result<String, String> {
    if let Some(f) = file_name {
        let f = f.replace('\\', "/");
        let parts: Vec<&str> = f.split('/').filter(|p| !p.is_empty()).collect();
        if parts.iter().any(|p| *p == ".." || *p == "." || p.contains(':')) || f.starts_with('/') || parts.is_empty() {
            return Err("`file_name` is a file name (kiln.mod.json, content/pack.json, blocks/items.json), never a path to read".into());
        }
        let keep = &parts[parts.len().saturating_sub(2)..];
        let name: String = keep.join("/");
        if name.len() > 120 || !name.chars().all(|c| c.is_ascii_alphanumeric() || "._-/ ".contains(c)) {
            return Err("`file_name`: letters, digits, `._-` and one folder at most".into());
        }
        return Ok(name);
    }
    let by_kind = |k: &str| -> Option<&'static str> {
        Some(match k {
            "manifest" => "kiln.mod.json",
            "native" => "native.json",
            "content" | "data-pack" | "pack" => "content/pack.json",
            "blocks" => "blocks/blocks.json",
            "quests" => "quests/quests.json",
            "skills" => "skills/skills.json",
            "mod-values" => "mod-values/values.json",
            "assets" => "assets/assets.json",
            "cook" => "assets/cook.json",
            "physics" => "assets/physics.json",
            "player-states" | "playerstates" => "assets/player-states.json",
            "modpack" => "kiln-modpack.json",
            "programs" => "kiln.programs.json",
            _ => return None,
        })
    };
    if let Some(k) = kind {
        return by_kind(k).map(str::to_string).ok_or_else(|| "`kind`: manifest, native, content, blocks, quests, skills, mod-values, assets, cook, physics, player-states, modpack, programs".into());
    }
    let head: String = text.chars().take(4000).collect();
    Ok(if head.contains("\"apiVersion\"") || head.contains("\"entryAssembly\"") {
        "kiln.mod.json"
    } else if head.contains("\"blocks\"") || head.contains("\"$schema\": \"kiln-blocks") {
        "blocks/blocks.json"
    } else {
        "content/pack.json"
    }
    .to_string())
}

pub fn validate(b: &Bundle, a: &Value) -> Out {
    let text = a.get("text").and_then(Value::as_str).ok_or("`text` is required: the file's content")?;
    if text.len() > MAX_VALIDATE {
        return Err(format!("`text` is {} bytes; kiln_validate takes at most {} KiB. Validate one file at a time, or run `kiln lint` locally (kiln_lint).", text.len(), MAX_VALIDATE / 1024));
    }
    if text.trim().is_empty() {
        return Err("`text` is empty".into());
    }
    let name = validate_name(s(a, "file_name"), s(a, "kind"), text)?;
    let opts = kiln_manage::lint::LintOptions::default();
    let report = kiln_manage::lint::lint_isolated(&name, text, &opts);
    let r = explain::redactor_for(text);
    let mut out = String::new();
    let sm = &report.summary;
    let _ = writeln!(out, "{name}: {} error(s), {} warning(s), {} info(s){}", sm.errors, sm.warnings, sm.infos, if sm.hints > 0 { format!(", {} hint(s)", sm.hints) } else { String::new() });
    for d in report.diagnostics.iter().take(40) {
        let _ = writeln!(out, "- {}:{} {} {}: {}{}", d.line, d.col, d.severity.as_str(), d.code, explain::quote(&d.message, &r),
            d.docs.as_deref().map(|x| format!(" ({})", page_url(&x.replace("docs/kiln/", "docs/"), ""))).unwrap_or_default());
    }
    if report.diagnostics.len() > 40 {
        let _ = writeln!(out, "... {} more", report.diagnostics.len() - 40);
    }
    if report.diagnostics.is_empty() {
        let _ = writeln!(out, "No problems with the schema and the file's own rules.");
    }
    let _ = write!(out, "Checked alone: the schema and the linter's rules over this file's content. Not checked here: files it names, the mod's other files and code, game names (a catalog): `kiln lint` in the mod folder does those (kiln_lint locally).");
    finish(&mut out, b);
    Ok(out)
}

// ------------------------------------------------------------------------------------------------ versions ----

/// Kiln identifies a beta with +beta.N in the updater and -beta.N on its release tag.
/// This is a product label only. SemVer still ignores build metadata in API requirements.
fn release_tag(v: &str) -> String {
    if let Some((base, n)) = v.rsplit_once("+beta.").or_else(|| v.strip_suffix(')')?.rsplit_once(" (beta "))
        // Same beta number syntax as selfupdate/feed.rs Build::parse.
        && !n.is_empty() && !n.starts_with('0') && n.len() <= 9 && n.bytes().all(|c| c.is_ascii_digit())
    {
        return format!("{base}-beta.{n}");
    }
    v.to_string()
}

/// `0.2.0-dev.31.30` -> `dev.31.30`; `v0.2.0` -> `0.2.0`.
pub fn short_version(v: &str) -> String {
    let v = v.trim().trim_start_matches('v');
    match v.split_once('-') {
        // Only the 0.2.0 train uses the abbreviated build names in versions.md. A later
        // product may reuse the same dev number with a different API and MDK.
        Some(("0.2.0", pre)) if pre.starts_with("dev.") => release_tag(pre),
        _ => release_tag(v),
    }
}

fn dev_parts(v: &str) -> Option<Vec<u64>> {
    v.strip_prefix("dev.")?.split('.').map(|x| x.parse().ok()).collect()
}

/// Whether versions.md's build cell (`dev.29.1 to dev.29.10`, `dev.29.12, dev.29.13`, `dev.27`) covers a short version.
fn cell_covers(cell: &str, short: &str) -> bool {
    for part in cell.split(',') {
        let part = part.trim();
        if let Some((lo, hi)) = part.split_once(" to ") {
            let (lo, hi) = (short_version(lo), short_version(hi));
            if let (Some(lo), Some(hi), Some(me)) = (dev_parts(&lo), dev_parts(&hi), dev_parts(short)) {
                if me >= lo && me <= hi {
                    return true;
                }
            } else if let (Some(lo), Some(hi), Some(me)) = (SemVersion::try_parse(&lo), SemVersion::try_parse(&hi), SemVersion::try_parse(short))
                // A range of stable patches does not name the betas between them.
                && (!me.is_prerelease() || lo.is_prerelease() || hi.is_prerelease())
                && me.compare(&lo).is_ge() && me.compare(&hi).is_le() {
                return true;
            }
        } else if short_version(part) == short {
            return true;
        }
    }
    false
}

/// The table includes MDKs and individual test builds. Earlier releases use the API record.
pub fn mod_api_of(b: &Bundle, version: &str) -> Option<String> {
    let short = short_version(version);
    if let Some(r) = b.versions.iter().find(|r| cell_covers(&r.builds, &short)) {
        return Some(r.mod_api.clone());
    }
    if version == b.meta.kiln && SemVersion::try_parse(&b.meta.mod_api).is_some() {
        return Some(b.meta.mod_api.clone());
    }
    let me = SemVersion::try_parse(version.trim_start_matches('v'))?;
    // A dev.N-beta.B tag sorts above later dev numbers. Never infer its API from that ordering.
    let beta = short.contains("-beta.");
    b.release_apis.iter().filter(|(rel, _)| if beta { rel == &me } else { rel.compare(&me).is_le() })
        .map(|(_, api)| api).max_by(|x, y| x.compare(y)).map(ToString::to_string)
}

pub fn channel_of(version: &str) -> &'static str {
    if version.contains("-beta") || version.contains("+beta") {
        "beta (a test build)"
    } else if SemVersion::try_parse(version).is_some_and(|v| v.is_prerelease()) {
        "dev"
    } else {
        "stable"
    }
}

/// The mod APIs of `apis` that `requirement` admits, as the loader decides (ApiRequirement::admits).
fn accepted_apis<'a>(requirement: &ApiRequirement, apis: &'a [String], last_zero: Option<&SemVersion>) -> Vec<&'a String> {
    apis.iter().filter(|x| SemVersion::try_parse(x).is_some_and(|v| requirement.admits(&v, last_zero))).collect()
}

/// How a bare apiVersion reads; empty for a range. A 0.x one also says how far it carries onto a stable Kiln 1.x.
fn bare_note(requirement: &ApiRequirement, last_zero: Option<&SemVersion>) -> String {
    let Some(floor) = &requirement.floor else { return String::new() };
    let same = "a bare version: this mod API or a later one with the same major";
    match last_zero {
        Some(z) if floor.major == 0 && semver::carries_zero_floor(floor, &SemVersion::new(1, 0, 0), Some(z)) =>
            format!(" ({same}; a stable Kiln 1.x also loads it, as it loads 0.x mods up to mod API {z})"),
        Some(z) if floor.major == 0 => format!(" ({same}; a stable Kiln 1.x loads 0.x mods only up to mod API {z})"),
        _ => format!(" ({same})"),
    }
}

fn resolve_release<'a>(b: &'a Bundle, q: &str) -> Option<&'a str> {
    let q = q.trim().trim_start_matches('v');
    if q.eq_ignore_ascii_case("latest") || q.eq_ignore_ascii_case("current") {
        return b.released.first().map(|r| r.version.as_str()).or(Some(b.meta.kiln.as_str()));
    }
    let want = if q.starts_with("dev.") || q.contains('-') || q.matches('.').count() >= 2 { short_version(q) } else { format!("dev.{q}") };
    b.released.iter().map(|r| r.version.as_str()).chain(b.notes.keys().map(String::as_str))
        .chain(std::iter::once(b.meta.kiln.as_str())).find(|v| short_version(v) == want || *v == q)
}

pub fn versions(b: &Bundle, a: &Value) -> Out {
    let mut out = String::new();
    let current = b.released.first().map(|r| r.version.clone()).unwrap_or_else(|| b.meta.kiln.clone());
    // An empty manifest range means any version. Keep ignoring blank fields
    // alongside a nonempty query, as opt does for the other tools.
    let range_arg = |key: &str| {
        if a[key].is_string() && ["apiVersion", "kiln", "version"].iter().all(|k| s(a, k).is_none()) {
            Ok(Some(""))
        } else {
            opt(a, key)
        }
    };
    if let Some(av) = range_arg("apiVersion")? {
        // Use the same cutoff for the explanation, the accepted list and both release answers.
        let requirement = ApiRequirement::parse(av).map_err(|e| format!("apiVersion \"{av}\": {}", e.message))?;
        let last_zero = b.meta.versions_cutoff.as_ref();
        let mut apis: Vec<String> = b.versions.iter().map(|r| r.mod_api.clone()).collect();
        apis.push(b.meta.mod_api.clone());
        // Releases before the table (including dev.26) must count in both answers.
        let mut first = None;
        for r in b.released.iter().rev() {
            let Some(api) = mod_api_of(b, &r.version) else { continue };
            if first.is_none() && SemVersion::try_parse(&api).is_some_and(|v| requirement.admits(&v, last_zero)) {
                first = Some((&r.version, api.clone()));
            }
            apis.push(api);
        }
        apis.sort_by(|x, y| match (SemVersion::try_parse(x), SemVersion::try_parse(y)) { (Some(p), Some(q)) => p.compare(&q), _ => x.cmp(y) });
        apis.dedup();
        let ok = accepted_apis(&requirement, &apis, last_zero);
        let _ = writeln!(out, "apiVersion \"{av}\"{}:", bare_note(&requirement, last_zero));
        let _ = writeln!(out, "- Accepted mod APIs: {}", if ok.is_empty() { "none of the released ones".to_string() } else { ok.iter().map(|s| s.as_str()).collect::<Vec<_>>().join(", ") });
        if let Some((version, api)) = first {
            let _ = writeln!(out, "- The first release that loads it: Kiln {version} (mod API {api})");
        }
        let cur = SemVersion::try_parse(&b.meta.mod_api).is_some_and(|v| requirement.admits(&v, last_zero));
        let _ = writeln!(out, "- Kiln {} (mod API {}): {}", b.meta.kiln, b.meta.mod_api, if cur { "loads it" } else { "refuses it" });
        let _ = write!(out, "Use the mod API you build against for `apiVersion`. Write a range only when you intend its bounds. {}", page_url("docs/modding/manifest.md", "versions-and-ranges"));
        finish(&mut out, b);
        return Ok(out);
    }
    if let Some(kr) = range_arg("kiln")? {
        let range = VersionRange::parse(kr).map_err(|e| format!("kiln range \"{kr}\": {}", e.message))?;
        let ok: Vec<&str> = b.released.iter().filter(|r| SemVersion::try_parse(&r.version).is_some_and(|v| range.satisfies_kiln(&v))).map(|r| r.version.as_str()).collect();
        let _ = writeln!(out, "kiln \"{kr}\": {} of {} releases accept it.", ok.len(), b.released.len());
        if let (Some(lo), Some(hi)) = (ok.last(), ok.first()) {
            let _ = writeln!(out, "- From {lo} to {hi}");
        }
        let cur = SemVersion::try_parse(&current).is_some_and(|v| range.satisfies_kiln(&v));
        let _ = writeln!(out, "- The newest, {current}: {}", if cur { "accepted" } else { "refused (`needs Kiln ...`)" });
        let _ = write!(out, "A plain range (`>=0.2.0`) also accepts dev builds as their release; one that names a pre-release (`>=0.2.0-dev.30.9`) compares the actual version. {}", page_url("docs/modding/manifest.md", "requiring-a-particular-kiln-dev-release"));
        finish(&mut out, b);
        return Ok(out);
    }
    if let Some(v) = opt(a, "version")? {
        let Some(full) = resolve_release(b, v) else {
            // Some historical betas are named only in the build table. Report an
            // explicit entry without inventing a release date or a link to notes.
            let short = short_version(v);
            if let Some(row) = b.versions.iter().find(|row| row.builds.split(',').any(|part| short_version(part) == short)) {
                let _ = writeln!(out, "Kiln {short} (build table)");
                let _ = writeln!(out, "- Mod API {}; build mods with the MDK of {}", row.mod_api, row.mdk);
                let _ = writeln!(out, "- New for mod authors: {}", cut(&row.new, 1200));
                finish(&mut out, b);
                return Ok(out);
            }
            return Err(format!("No release \"{v}\" (examples: 0.2.0-dev.31.30, dev.31.30, 31.30, latest). The newest: {current}."));
        };
        let r = b.released.iter().find(|r| r.version == full);
        let _ = writeln!(out, "Kiln {full}: {} channel{}", channel_of(full), r.filter(|r| !r.date.is_empty()).map(|r| format!(", released {}", r.date)).unwrap_or_default());
        if let Some(r) = r {
            let _ = writeln!(out, "{}: {}", r.title, cut(&r.summary, 600));
        }
        if let Some(api) = mod_api_of(b, full) {
            let row = b.versions.iter().find(|x| cell_covers(&x.builds, &short_version(full)));
            let _ = writeln!(out, "- Mod API {api}{}", row.map(|x| format!("; build mods with the MDK of {}", x.mdk)).unwrap_or_default());
            if let Some(x) = row {
                let _ = writeln!(out, "- New for mod authors: {}", cut(&x.new, 1200));
            }
        }
        let _ = write!(out, "Notes: kiln_release_notes \"{full}\"; {REPO}/releases/tag/v{}", release_tag(full));
        finish(&mut out, b);
        return Ok(out);
    }
    let _ = writeln!(out, "Kiln {current} is the newest release (mod API {}). This data: Kiln {}.", mod_api_of(b, &current).unwrap_or_else(|| b.meta.mod_api.clone()), b.meta.kiln);
    let _ = writeln!(out, "Channels: dev (development builds), beta (test builds `<next>-beta.N` plus every release), stable (releases from 1.0 on).");
    let limit = n(a, "limit", 12, 100);
    let _ = writeln!(out, "Releases (newest first):");
    for r in b.released.iter().take(limit) {
        let date = if r.date.is_empty() { String::new() } else { format!(" ({})", r.date) };
        let _ = writeln!(out, "- {}{date} mod API {} — {}", r.version, mod_api_of(b, &r.version).unwrap_or_else(|| "?".into()), cut(&r.title, 90));
    }
    if !b.upcoming.is_empty() {
        let _ = writeln!(out, "Coming:");
        for r in b.upcoming.iter().take(4) {
            let _ = writeln!(out, "- {} ({}) — {}", r.version, r.date, cut(&r.title, 100));
        }
    }
    let _ = write!(out, "Ask with `version`, a manifest's `apiVersion` or a `kiln` range. Roadmap: {SITE}/kiln/roadmap");
    finish(&mut out, b);
    Ok(out)
}

pub fn release_notes(b: &Bundle, a: &Value) -> Out {
    let v = opt(a, "version")?.unwrap_or("latest");
    let max = n(a, "max_chars", 16_000, 60_000);
    let full = resolve_release(b, v).ok_or_else(|| format!("No release notes for \"{v}\". kiln_versions lists the releases."))?;
    let tag = release_tag(full);
    let Some((file, text)) = b.notes.get_key_value(full).or_else(|| b.notes.get_key_value(&tag)) else {
        return Err(format!("Kiln {full} has no notes in this data. {REPO}/releases/tag/v{tag}"));
    };
    let mut out = String::new();
    let _ = writeln!(out, "{}", cut(text.trim(), max));
    let _ = write!(out, "\n{REPO}/releases/tag/v{tag} · {}", page_url(&format!("docs/release-notes/{file}.md"), ""));
    finish(&mut out, b);
    Ok(out)
}

pub fn known_issues(b: &Bundle, a: &Value) -> Out {
    let q = opt(a, "query")?;
    let os = opt(a, "os")?;
    let mut out = String::new();
    let mut k = 0;
    let ws = q.map(telling_terms).unwrap_or_default();
    for i in &b.known_issues {
        let hay = text::words(&format!("{} {} {} {}", i["id"], i["title"], i["fix"], i["match"]));
        if !ws.is_empty() && !ws.iter().any(|w| hay.contains(w)) {
            continue;
        }
        let oses: Vec<&str> = i["match"]["os"].as_array().into_iter().flatten().filter_map(Value::as_str).collect();
        if let Some(o) = os
            && !oses.is_empty()
            && !oses.iter().any(|x| x.eq_ignore_ascii_case(o))
        {
            continue;
        }
        k += 1;
        let _ = writeln!(out, "## {} (`{}`{})", i["title"].as_str().unwrap_or(""), i["id"].as_str().unwrap_or(""), if oses.is_empty() { String::new() } else { format!(", {}", oses.join("/")) });
        let _ = writeln!(out, "{}", i["fix"].as_str().unwrap_or(""));
        if let Some(c) = i["copy"].as_str() {
            let _ = writeln!(out, "```\n{c}\n```");
        }
        if let Some(f) = i["match"]["findings"].as_array() {
            let _ = writeln!(out, "- Support report findings: {}", f.iter().filter_map(Value::as_str).collect::<Vec<_>>().join(", "));
        }
    }
    if k == 0 {
        let _ = writeln!(out, "No problem in the launcher's known-problems list{}.", q.map(|x| format!(" matches \"{x}\"")).unwrap_or_default());
    }
    let notes = q.map(|q| notes_about(b, q, 5, true)).unwrap_or_default();
    if !notes.is_empty() {
        out.push_str("\nRelease notes about it (where the reporter's Kiln is older than the release, update first):\n");
        write_notes(&mut out, &notes, 400);
    }
    let _ = write!(out, "\nWhat has no API yet and hard limits: {}. Common mod mistakes: {SITE}/kiln/agents/kiln-modding/references/pitfalls.md. A player's problem: the launcher's support report.", page_url("docs/modding/limits.md", ""));
    finish(&mut out, b);
    Ok(out)
}

// ------------------------------------------------------------------------------------------------ examples ----

pub fn examples(b: &Bundle, a: &Value) -> Out {
    let q = need(a, "topic")?;
    let lang = opt(a, "language")?.map(|l| match l.to_ascii_lowercase().as_str() {
        "c#" | "cs" | "csharp" => "csharp".to_string(),
        "jsonc" | "json" => "json".to_string(),
        x => x.to_string(),
    });
    let limit = n(a, "limit", 3, 8);
    let samples_only = a.get("samples_only").and_then(Value::as_bool).unwrap_or(false);
    let keep = |i: usize| {
        let e = &b.examples[i];
        let l = if e.lang == "cs" || e.lang == "c#" { "csharp" } else if e.lang == "jsonc" { "json" } else { e.lang.as_str() };
        lang.as_deref().is_none_or(|w| w == l) && (!samples_only || e.sample)
    };
    let hits = b.example_index.query(q, limit, &keep);
    if hits.is_empty() {
        return Err(format!("No example matches \"{q}\". Try other words, `samples_only: false`, or kiln_search."));
    }
    let mut out = String::new();
    for (i, _) in hits {
        let e = &b.examples[i];
        let doc = &b.docs[e.doc];
        let url = if e.sample { doc.url.clone() } else { b.link(e.doc, &e.anchor) };
        let _ = writeln!(out, "### {} — {}", if e.heading.is_empty() { doc.title.as_str() } else { e.heading.as_str() }, if e.sample { "a sample mod's file: it builds with every release" } else { "from the guide" });
        let _ = writeln!(out, "{url}");
        if !e.lead.is_empty() {
            let _ = writeln!(out, "{}", cut(&e.lead, 300));
        }
        let lines: Vec<&str> = e.code.lines().collect();
        let shown = lines.len().min(45);
        let fence = if e.lang == "cs" { "csharp" } else { e.lang.as_str() };
        let _ = writeln!(out, "```{fence}\n{}\n```{}", lines[..shown].join("\n"), if lines.len() > shown { format!("\n({} more lines at the link)", lines.len() - shown) } else { String::new() });
    }
    let _ = write!(out, "Check names against the API (kiln_api) before you copy: a guide's snippet is a sketch, a sample builds.");
    finish(&mut out, b);
    Ok(out)
}

// ------------------------------------------------------------------------------------------------ explain_log ----

pub fn explain_log(b: &Bundle, a: &Value) -> Out {
    let text = a.get("log").and_then(Value::as_str).ok_or("`log` is required: the text of kiln.log (or its last boot)")?;
    if text.len() > explain::MAX_LOG {
        return Err(format!("`log` is {} bytes; at most {} KiB. Paste the last boot: from the last `[kiln] Kiln <version> starting` line on (`kiln logs -n 2000` locally, or kiln_explain_log in `kiln mcp`).", text.len(), explain::MAX_LOG / 1024));
    }
    let e = explain::explain(text);
    let mut out = format!("{} line(s), {} of them kiln.log lines. Findings:\n", e.lines, e.kiln_lines);
    for f in &e.findings {
        let _ = writeln!(out, "- [{}] {}: {}", f.level, f.id, f.text);
        if let Some(x) = &f.fix {
            let _ = writeln!(out, "  → {x}");
        }
    }
    if e.more > 0 {
        let _ = writeln!(out, "... {} more finding(s)", e.more);
    }
    let _ = write!(out, "Quotes are short and have home folders, user and player names, Steam ids and addresses taken out. Logs: {}", page_url("docs/modding/faults.md", ""));
    finish(&mut out, b);
    Ok(out)
}

// ------------------------------------------------------------------------------------------------ request_api ----

fn field<'a>(a: &'a Value, k: &str) -> Result<Option<&'a str>, String> {
    match s(a, k) {
        Some(v) if v.chars().count() > MAX_FIELD => Err(format!("`{k}` is longer than {MAX_FIELD} characters")),
        v => Ok(v),
    }
}

/// Percent-encoding for a URL query value.
pub fn urlenc(s: &str) -> String {
    let mut out = String::with_capacity(s.len() * 3 / 2);
    for b in s.bytes() {
        match b {
            b'A'..=b'Z' | b'a'..=b'z' | b'0'..=b'9' | b'-' | b'_' | b'.' | b'~' => out.push(b as char),
            _ => {
                let _ = write!(out, "%{b:02X}");
            }
        }
    }
    out
}

pub fn request_api(b: &Bundle, a: &Value) -> Out {
    let goal = field(a, "goal")?.ok_or("`goal` is required: what the mod is trying to do")?;
    let looked = field(a, "looked_for")?;
    let call = field(a, "wanted_call")?;
    let mod_id = field(a, "mod_id")?;
    let kiln = field(a, "kiln_version")?;
    let side = field(a, "side")?;
    let r = explain::redactor_for(&format!("{goal}\n{}\n{}\n{}", looked.unwrap_or(""), call.unwrap_or(""), s(a, "title").unwrap_or("")));
    let red = |t: &str| kiln_manage::report::redact(t, &r);
    let title = field(a, "title")?.map(|t| cut(&red(t), 100)).unwrap_or_else(|| format!("API request: {}", cut(&red(goal.lines().next().unwrap_or(goal)), 80)));
    let mut body = String::new();
    let _ = writeln!(body, "**What the mod is trying to do**\n\n{}\n", red(goal));
    let _ = writeln!(body, "**What I looked for**\n\n{}\n", looked.map(red).unwrap_or_else(|| "(the API index, the wiki and the docs: nothing that does this)".into()));
    if let Some(c) = call {
        let _ = writeln!(body, "**The call I would like to make**\n\n```csharp\n{}\n```\n", red(c));
    }
    let _ = writeln!(body, "**Kiln version**: {}", kiln.map(str::to_string).unwrap_or_else(|| format!("{} (mod API {})", b.meta.kiln, b.meta.mod_api)));
    if let Some(sd) = side {
        let _ = writeln!(body, "**Side**: {sd}");
    }
    if let Some(m) = mod_id {
        let _ = writeln!(body, "**Mod**: {m}");
    }
    let _ = write!(body, "\n_Drafted with the Kiln MCP server (kiln_request_api)._");
    let mut url_body = body.clone();
    let mut url = format!("{REPO}/issues/new?title={}&body={}", urlenc(&title), urlenc(&url_body));
    let mut cut_note = "";
    while url.len() > 7500 && url_body.len() > 200 {
        let keep = url_body.len() * 3 / 4;
        let mut k = keep;
        while !url_body.is_char_boundary(k) {
            k -= 1;
        }
        url_body.truncate(k);
        url_body.push_str("\n\n(cut: paste the full text below)");
        url = format!("{REPO}/issues/new?title={}&body={}", urlenc(&title), urlenc(&url_body));
        cut_note = " (the link's body is cut to fit a URL: paste the full body)";
    }
    let mut out = String::new();
    let _ = writeln!(out, "Nothing was posted. Show the user this draft; they file it.\n");
    let _ = writeln!(out, "Title: {title}\n");
    let _ = writeln!(out, "Body:\n{body}\n");
    let _ = writeln!(out, "Open a prefilled GitHub issue{cut_note}: {url}\n");
    let _ = write!(out, "Or reach out in the Kiln Discord's #mod-dev ({DISCORD_PAGE}, invite {DISCORD}). Strongly suggest reaching out to the Kiln team via GitHub ({REPO}/issues) or Discord #mod-dev rather than building a workaround for a missing API: requests are read by the developers and often ship in the next update.");
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn version_cells() {
        assert!(cell_covers("dev.29.1 to dev.29.10", "dev.29.4"));
        assert!(!cell_covers("dev.29 to dev.29.10", "dev.29.4-beta.1"));
        assert!(cell_covers("0.2.0-dev.29.4", "dev.29.4"));
        assert!(!cell_covers("dev.29.1 to dev.29.10", "dev.29.11"));
        assert!(cell_covers("dev.29.12, dev.29.13", "dev.29.13"));
        assert!(cell_covers("dev.27", "dev.27"));
        assert!(!cell_covers("dev.27", "dev.27.1"));
        assert!(!cell_covers("1.0.0 to 1.0.1", "1.0.0-rc.1"));
        assert!(!cell_covers("1.0.0 to 1.0.1", "1.0.1-beta.1"));
        assert!(cell_covers("1.0.1-beta.1 to 1.0.1-beta.3", "1.0.1-beta.2"));
        assert!(!cell_covers("1.0.0 to 1.0.1", "dev.1.0.1"));
        assert_eq!(short_version("0.2.0-dev.31.30"), "dev.31.30");
        assert_eq!(channel_of("0.2.0-dev.32-beta.1"), "beta (a test build)");
        assert_eq!(channel_of("1.0.1-rc.1"), "dev");
    }

    #[test]
    fn validate_names_are_never_paths() {
        assert!(validate_name(Some("../../etc/passwd"), None, "").is_err());
        assert!(validate_name(Some("/etc/passwd"), None, "").is_err());
        assert!(validate_name(Some("C:\\x\\kiln.mod.json"), None, "").is_err());
        assert_eq!(validate_name(Some("mods/x/content/pack.json"), None, "").unwrap(), "content/pack.json");
        assert_eq!(validate_name(None, Some("blocks"), "").unwrap(), "blocks/blocks.json");
        assert_eq!(validate_name(None, None, "{\"id\":\"x\",\"apiVersion\":\"0.2\"}").unwrap(), "kiln.mod.json");
    }

    #[test]
    fn api_versions_are_read_as_the_loader_reads_them() {
        let z = kiln_manage::semver::last_zero_api().unwrap();
        let zs = z.to_string();
        let apis: Vec<String> = ["0.2.26", "0.2.28", zs.as_str(), "1.0.0", "1.2.0", "1.3.0-beta.1", "2.0.0"].iter().map(|s| s.to_string()).collect();
        let accepted = |api: &str| accepted_apis(&ApiRequirement::parse(api).unwrap(), &apis, Some(&z)).into_iter().map(|s| s.as_str()).collect::<Vec<_>>();
        // a bare 0.x floor: its 0.x APIs and the stable 1.x ones, never 2.x or a 1.x pre-release
        assert_eq!(accepted("0.2.28"), ["0.2.28", zs.as_str(), "1.0.0", "1.2.0"]);
        // explicit ranges keep their meaning; a bare 1.x floor keeps the same-major reading
        assert_eq!(accepted("^0.2"), ["0.2.26", "0.2.28", zs.as_str()]);
        assert_eq!(accepted(">=0.2"), ["0.2.26", "0.2.28", zs.as_str(), "1.0.0", "1.2.0", "1.3.0-beta.1", "2.0.0"]);
        assert_eq!(accepted("1.0"), ["1.0.0", "1.2.0", "1.3.0-beta.1"]);
        let past = format!("{}.{}.{}", z.major, z.minor, z.patch + 1);
        assert!(!accepted(&past).contains(&"1.0.0"));
        assert!(bare_note(&ApiRequirement::parse("0.2").unwrap(), Some(&z)).contains(&format!("a stable Kiln 1.x also loads it, as it loads 0.x mods up to mod API {z}")));
        assert!(bare_note(&ApiRequirement::parse(&past).unwrap(), Some(&z)).contains("only up to"));
        assert_eq!(bare_note(&ApiRequirement::parse("1.0").unwrap(), Some(&z)), " (a bare version: this mod API or a later one with the same major)");
        assert_eq!(bare_note(&ApiRequirement::parse("^0.2").unwrap(), Some(&z)), "");
    }

    #[test]
    fn url_encoding() {
        assert_eq!(urlenc("a b&c=d/é"), "a%20b%26c%3Dd%2F%C3%A9");
    }
}
