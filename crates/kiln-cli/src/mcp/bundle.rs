// SPDX-License-Identifier: MIT
//! The MCP server's data bundle (docs/kiln/modding/mcp.md "The data bundle"): plain files from the repository plus
//! `bundle.json`, read from a zip or a folder into memory, then parsed once into what the knowledge tools look up.
//! [`build`] makes the zip from a checkout (`kiln mcp bundle`, tools/release/release.sh).

use super::text;
use anyhow::{Context, Result, bail};
use kiln_manage::semver::{self, SemVersion};
use serde_json::{Value, json};
use std::collections::{BTreeMap, HashMap};
use std::io::{Read, Write};
use std::path::{Path, PathBuf};

/// The bundle format this kiln reads and writes.
pub const FORMAT: u64 = 1;
/// A bundle file larger than this is refused (a release's is about 5 MB).
pub const MAX_ZIP: u64 = 96 << 20;
/// One file inside it: a reader leaves a larger one out, so [`collect`] refuses to put one in.
const MAX_FILE: u64 = 32 << 20;
/// [`Bundle::note_list`] holds the bullets of this many releases, the newest.
const NOTE_RELEASES: usize = 40;

pub const REPO: &str = "https://github.com/Kiln-Team/kiln";
pub const SITE: &str = "https://frostdev.io";

/// The raw files: bundle path -> bytes.
pub type Files = BTreeMap<String, Vec<u8>>;

/// Reads a bundle zip or folder into memory.
pub fn read_files(path: &Path) -> Result<Files> {
    let mut files = Files::new();
    if path.is_dir() {
        let mut stack = vec![path.to_path_buf()];
        while let Some(d) = stack.pop() {
            for e in std::fs::read_dir(&d).with_context(|| format!("reading {}", d.display()))?.flatten() {
                let p = e.path();
                let ft = e.file_type()?;
                if ft.is_dir() {
                    stack.push(p);
                } else if ft.is_file() && e.metadata()?.len() <= MAX_FILE {
                    let rel = p.strip_prefix(path).unwrap_or(&p).to_string_lossy().replace('\\', "/");
                    files.insert(rel, std::fs::read(&p)?);
                }
            }
        }
    } else {
        let len = std::fs::metadata(path).with_context(|| format!("no data bundle at {}", path.display()))?.len();
        if len > MAX_ZIP {
            bail!("{}: {len} bytes, more than a data bundle may be", path.display());
        }
        files = read_zip(&std::fs::read(path)?)?;
    }
    if !files.contains_key("bundle.json") {
        bail!("{} is not a Kiln MCP data bundle (no bundle.json)", path.display());
    }
    Ok(files)
}

pub fn read_zip(bytes: &[u8]) -> Result<Files> {
    let mut a = zip::ZipArchive::new(std::io::Cursor::new(bytes)).context("not a zip")?;
    let mut files = Files::new();
    for i in 0..a.len() {
        let mut f = a.by_index(i)?;
        if !f.is_file() || f.size() > MAX_FILE {
            continue;
        }
        let Some(name) = f.enclosed_name().map(|p| p.to_string_lossy().replace('\\', "/")) else { continue };
        let mut b = Vec::with_capacity(f.size() as usize);
        f.by_ref().take(MAX_FILE).read_to_end(&mut b)?;
        files.insert(name, b);
    }
    Ok(files)
}

// ------------------------------------------------------------------------------------------------- parsed ----

/// `bundle.json`.
#[derive(Debug, Clone, Default)]
pub struct Meta {
    pub format: u64,
    pub kiln: String,
    pub mod_api: String,
    /// Cutoff for this bundle's informational answers only. A server can reload data from a newer release.
    pub versions_cutoff: Option<SemVersion>,
    pub commit: String,
    pub built: String,
}

fn post_zero(meta: &Value) -> bool {
    ["kiln", "modApi"].iter().all(|k| meta[*k].as_str().and_then(SemVersion::try_parse).is_some_and(|v| v.major >= 1))
}

/// The release CLI exports its own recorded value. Older format-1 readers ignore the optional key.
fn project_cutoff(meta: &mut Value, recorded: Option<&str>) {
    if let Some(value) = recorded && post_zero(meta) {
        meta["finalZeroApi"] = json!(value);
    }
}

/// Only a process with a provisional 0.x stamp can learn a later cutoff from the data. Ignore malformed
/// metadata and conflicts with the bundle's version table. A frozen binary always knows its own cutoff.
fn versions_cutoff(meta: &Value, rows: &[VersionRow], recorded: Option<&str>, stamp: &str) -> Option<SemVersion> {
    let local = semver::zero_api_cutoff(recorded, stamp)?;
    // The 0.x train may record its current stamp and then ship another 0.x patch.
    // zero_api_cutoff already rejects nonzero records and unrecorded post-0.x stamps.
    if recorded.is_none_or(|value| value == stamp) && post_zero(meta)
        && let Some(text) = meta["finalZeroApi"].as_str()
        && let Some(v) = semver::zero_api_cutoff(Some(text), stamp)
        && v.to_string() == text && v.compare(&local).is_gt()
        && rows.iter().filter_map(|row| SemVersion::try_parse(&row.mod_api))
            .filter(|api| api.major == 0 && !api.is_prerelease()).max_by(SemVersion::compare)
            .is_none_or(|last| last.compare(&v).is_eq())
    {
        return Some(v);
    }
    Some(local)
}

/// One assembly of the API index (INDEX.md's table).
#[derive(Debug, Clone, Default)]
pub struct Assembly {
    pub name: String,
    /// The `KilnServices` entry, or what INDEX.md says instead (`(always)`).
    pub services: String,
    pub purpose: String,
    pub guides: Vec<String>,
    pub docs: Vec<String>,
}

#[derive(Debug, Clone, Default)]
pub struct ApiMember {
    pub signature: String,
    /// The member's name (`SetDefault`, a constructor: the type's name, a property: its name).
    pub name: String,
    pub api: Option<String>,
    pub summary: String,
}

#[derive(Debug, Clone, Default)]
pub struct ApiType {
    pub name: String,
    pub assembly: String,
    /// `managed` or `native` (an ABI table).
    pub kind: String,
    pub api: Option<String>,
    pub summary: String,
    pub enum_values: Option<String>,
    pub members: Vec<ApiMember>,
    /// The index file it is in (`Combat.md`).
    pub file: String,
}

/// One capability row (docs/kiln/services/caps.md's row tables; the state from docs/kiln/status.generated.md).
#[derive(Debug, Clone, Default)]
pub struct CapRow {
    pub name: String,
    pub kind: String,
    pub reported_by: String,
    pub says: String,
    pub unconfirmed: String,
    /// The section of caps.md it is listed in (`Rows added in dev.29`).
    pub section: String,
    pub server: Option<String>,
    pub why: Option<String>,
}

/// One section of a Markdown page, for search.
#[derive(Debug, Clone, Default)]
pub struct Section {
    pub doc: usize,
    pub heading: String,
    pub anchor: String,
    pub text: String,
}

#[derive(Debug, Clone, Default)]
pub struct Doc {
    /// The bundle path (`docs/modding/manifest.md`, `wiki/manifest.md`, `skill/references/api.md`).
    pub path: String,
    pub title: String,
    pub url: String,
    /// wiki, skill, docs
    pub source: &'static str,
}

/// One code example: a fenced block of a guide, or a sample mod's file.
#[derive(Debug, Clone, Default)]
pub struct Example {
    pub doc: usize,
    pub heading: String,
    pub anchor: String,
    pub lang: String,
    pub code: String,
    /// The sentence before the block (what it shows).
    pub lead: String,
    /// A sample mod's file: it builds with every release.
    pub sample: bool,
}

/// One bullet of a release's notes: what that release changed.
#[derive(Debug, Clone, Default)]
pub struct Note {
    pub version: String,
    pub text: String,
}

/// A row of skill/references/versions.md's table.
#[derive(Debug, Clone, Default)]
pub struct VersionRow {
    pub builds: String,
    pub mod_api: String,
    pub mdk: String,
    pub new: String,
}

#[derive(Debug, Clone, Default)]
pub struct Release {
    pub version: String,
    pub date: String,
    pub title: String,
    pub summary: String,
}

pub struct Bundle {
    pub meta: Meta,
    pub assemblies: Vec<Assembly>,
    pub types: Vec<ApiType>,
    /// api-history.tsv: the entry as written there -> (release, mod API).
    pub history: Vec<(String, String, String)>,
    /// Distinct release and API pairs for builds outside the versions.md table.
    pub release_apis: Vec<(SemVersion, SemVersion)>,
    /// `Type` / `Type.Member`, and `Assembly/Type` / `Assembly/Type.Member` -> (release, mod API) that added it (the
    /// earliest overload).
    pub since: HashMap<String, (String, String)>,
    /// capability-members.tsv / member-attrs: `Type.Member` -> attributes (`capability:x`, `experimental:KILNX031`).
    pub attrs: HashMap<String, Vec<String>>,
    pub caps: Vec<CapRow>,
    /// caps.md "States and reasons": code -> meaning.
    pub reasons: Vec<(String, String)>,
    pub docs: Vec<Doc>,
    pub sections: Vec<Section>,
    pub examples: Vec<Example>,
    pub search: text::Index,
    pub example_index: text::Index,
    pub notes: BTreeMap<String, String>,
    /// The bullets of the newest releases' notes, newest release first, and their index.
    pub note_list: Vec<Note>,
    pub note_index: text::Index,
    /// schema file name -> parsed schema
    pub schemas: BTreeMap<String, Value>,
    /// schema/schemas.json's rows
    pub schema_index: Vec<Value>,
    pub versions: Vec<VersionRow>,
    pub released: Vec<Release>,
    pub upcoming: Vec<Release>,
    pub known_issues: Vec<Value>,
    /// tools/docs-site/wiki.json: assembly -> [(slug, title)]
    pub wiki_pages: HashMap<String, Vec<(String, String)>>,
    pub skill_md: String,
    /// The zip as read, for the hosted server's `data.zip` (None for a folder); each download shares these bytes.
    pub zip: Option<bytes::Bytes>,
}

fn utf8(b: &[u8]) -> String {
    String::from_utf8_lossy(b).replace("\r\n", "\n")
}

impl Bundle {
    pub fn load(path: &Path) -> Result<Bundle> {
        let files = read_files(path)?;
        let mut b = Bundle::from_files(&files)?;
        if !path.is_dir() {
            b.zip = Some(bytes::Bytes::from(std::fs::read(path)?));
        }
        Ok(b)
    }

    pub fn from_files(files: &Files) -> Result<Bundle> {
        let meta_v: Value = serde_json::from_slice(files.get("bundle.json").context("no bundle.json")?).context("bundle.json")?;
        let versions = files.get("skill/references/versions.md").map(|t| parse_versions(&utf8(t))).unwrap_or_default();
        let meta = Meta {
            format: meta_v["format"].as_u64().unwrap_or(0),
            kiln: meta_v["kiln"].as_str().unwrap_or("?").to_string(),
            mod_api: meta_v["modApi"].as_str().unwrap_or("?").to_string(),
            versions_cutoff: versions_cutoff(&meta_v, &versions, semver::FINAL_ZERO_API, kiln_manage::profile::KILN_API),
            commit: meta_v["commit"].as_str().unwrap_or("").to_string(),
            built: meta_v["built"].as_str().unwrap_or("").to_string(),
        };
        if meta.format != FORMAT {
            bail!("data bundle format {} (this kiln reads format {FORMAT}): use a kiln of the same release", meta.format);
        }
        let mut b = Bundle {
            meta,
            assemblies: vec![],
            types: vec![],
            history: vec![],
            release_apis: vec![],
            since: HashMap::new(),
            attrs: HashMap::new(),
            caps: vec![],
            reasons: vec![],
            docs: vec![],
            sections: vec![],
            examples: vec![],
            search: text::Index::default(),
            example_index: text::Index::default(),
            notes: BTreeMap::new(),
            note_list: vec![],
            note_index: text::Index::default(),
            schemas: BTreeMap::new(),
            schema_index: vec![],
            versions,
            released: vec![],
            upcoming: vec![],
            known_issues: vec![],
            wiki_pages: HashMap::new(),
            skill_md: files.get("skill/SKILL.md").map(|t| utf8(t)).unwrap_or_default(),
            zip: None,
        };
        if let Some(t) = files.get("api-index/INDEX.md") {
            b.assemblies = parse_index(&utf8(t));
        }
        for (path, bytes) in files.range("api-index/".to_string().."api-index0".to_string()) {
            let name = &path["api-index/".len()..];
            if name == "INDEX.md" || name.contains('/') || !name.ends_with(".md") {
                continue;
            }
            parse_api_file(name, &utf8(bytes), &mut b.types);
        }
        if let Some(t) = files.get("api-history.tsv") {
            for line in utf8(t).lines().skip(1) {
                let c: Vec<&str> = line.split('\t').collect();
                if c.len() >= 5 {
                    b.history.push((c[2].to_string(), c[3].to_string(), c[4].to_string()));
                    if let Some(k) = history_key(c[2]) {
                        since_put(&mut b.since, format!("{}/{k}", c[1]), c[3], c[4]);
                        since_put(&mut b.since, k, c[3], c[4]);
                    }
                }
            }
        }
        // Many members share one release. Parse each distinct pair once per bundle.
        b.release_apis = b.history.iter().map(|(_, release, api)| (release, api))
            .collect::<std::collections::BTreeSet<_>>().into_iter()
            .filter_map(|(release, api)| {
                let release = SemVersion::try_parse(release.trim_start_matches("<="))?;
                let api = SemVersion::try_parse(api.trim_start_matches("<="))?;
                Some((release, api))
            })
            .collect();
        if let Some(t) = files.get("member-attrs.tsv") {
            for line in utf8(t).lines() {
                if let Some((m, a)) = line.split_once('\t') {
                    b.attrs.entry(m.to_string()).or_default().push(a.to_string());
                }
            }
        }
        if let Some(t) = files.get("docs/services/caps.md") {
            let (rows, reasons) = parse_caps(&utf8(t));
            b.caps = rows;
            b.reasons = reasons;
        }
        if let Some(t) = files.get("docs/status.generated.md") {
            merge_status(&utf8(t), &mut b.caps);
        }
        // pages for search and examples
        for (path, bytes) in files {
            let source = if path.starts_with("wiki/") {
                "wiki"
            } else if path.starts_with("skill/") {
                "skill"
            } else if path.starts_with("docs/") {
                "docs"
            } else if path.starts_with("samples/") {
                "sample"
            } else {
                continue;
            };
            if source == "sample" {
                b.add_sample(path, &utf8(bytes));
                continue;
            }
            if !path.ends_with(".md") || path == "docs/status.generated.md" {
                continue;
            }
            b.add_page(path, source, &utf8(bytes));
        }
        b.search = text::Index::build(b.sections.iter().map(|s| (s.heading.as_str(), s.text.as_str(), boost(b.docs[s.doc].source))));
        let bodies: Vec<String> = b.examples.iter().map(|e| format!("{} {} {}", b.docs[e.doc].title, e.lead, e.code)).collect();
        b.example_index = text::Index::build(b.examples.iter().zip(&bodies).map(|(e, body)| (e.heading.as_str(), body.as_str(), if e.sample { 1.1 } else { 1.0 })));
        for (path, bytes) in files.range("release-notes/".to_string().."release-notes0".to_string()) {
            if let Some(v) = path["release-notes/".len()..].strip_suffix(".md") {
                b.notes.insert(v.to_string(), utf8(bytes));
            }
        }
        for (path, bytes) in files.range("schema/".to_string().."schema0".to_string()) {
            let name = &path["schema/".len()..];
            if !name.ends_with(".json") || name.starts_with("examples/") || name.starts_with("fixtures/") || name.starts_with("tests/") {
                continue;
            }
            if let Ok(v) = serde_json::from_slice::<Value>(bytes) {
                if name == "schemas.json" {
                    b.schema_index = v["schemas"].as_array().cloned().unwrap_or_default();
                } else {
                    b.schemas.insert(name.to_string(), v);
                }
            }
        }
        if let Some(v) = files.get("roadmap.json").and_then(|t| serde_json::from_slice::<Value>(t).ok()) {
            let rel = |x: &Value| Release {
                version: x["version"].as_str().unwrap_or("").to_string(),
                date: x["date"].as_str().unwrap_or("").to_string(),
                title: x["title"].as_str().unwrap_or("").to_string(),
                summary: x["summary"].as_str().or(x["status"].as_str()).unwrap_or("").to_string(),
            };
            b.released = v["released"].as_array().into_iter().flatten().map(rel).collect();
            b.upcoming = v["upcoming"].as_array().into_iter().flatten().map(|x| {
                let mut r = rel(x);
                r.date = x["status"].as_str().unwrap_or("").to_string();
                r.summary = x["summary"].as_str().unwrap_or("").to_string();
                r
            }).collect();
        }
        if let Some(v) = files.get("known-issues.json").and_then(|t| serde_json::from_slice::<Value>(t).ok()) {
            b.known_issues = v["issues"].as_array().cloned().unwrap_or_default();
        }
        if let Some(v) = files.get("wiki.json").and_then(|t| serde_json::from_slice::<Value>(t).ok()) {
            for (asm, pages) in v["assemblies"].as_object().into_iter().flatten() {
                let list = pages.as_array().into_iter().flatten().filter_map(|p| Some((p[0].as_str()?.to_string(), p[1].as_str()?.to_string()))).collect();
                b.wiki_pages.insert(asm.clone(), list);
            }
        }
        b.count_this_release();
        b.note_list = note_bullets(&b.notes);
        b.note_index = text::Index::build(b.note_list.iter().map(|n| ("", n.text.as_str(), 1.0)));
        b.note_index.plural = true;
        Ok(b)
    }

    /// A release's bundle is built before the roadmap moves that release from "upcoming" to "released". The release
    /// this data is of counts as released when it has notes and is newer than every released one.
    fn count_this_release(&mut self) {
        let Some(me) = SemVersion::try_parse(&self.meta.kiln) else { return };
        let newest = self.released.first().and_then(|r| SemVersion::try_parse(&r.version));
        if !self.notes.contains_key(&self.meta.kiln) || newest.is_none_or(|n| me.compare(&n) != std::cmp::Ordering::Greater) {
            return;
        }
        let at = self.upcoming.iter().position(|r| r.version == self.meta.kiln);
        let mut r = at.map(|i| self.upcoming.remove(i)).unwrap_or_default();
        r.version = self.meta.kiln.clone();
        r.date = String::new();
        self.released.insert(0, r);
    }

    fn add_page(&mut self, path: &str, source: &'static str, text: &str) {
        let (front, body) = split_front_matter(text);
        let mut title = front.get("title").cloned().unwrap_or_default();
        let doc = self.docs.len();
        let url = page_url(path, "");
        let mut heading = String::new();
        let mut anchor = String::new();
        let mut buf = String::new();
        let mut fence: Option<(String, String)> = None; // (lang, code)
        let mut last_para = String::new();
        let mut code_buf = String::new();
        for line in body.lines() {
            if let Some((lang, _)) = &fence {
                if line.trim_start().starts_with("```") {
                    let lang = lang.clone();
                    if matches!(lang.as_str(), "csharp" | "cs" | "c#" | "json" | "jsonc" | "xml" | "sh" | "bash" | "c" | "cpp" | "toml" | "ini") && code_buf.lines().count() >= 2 {
                        self.examples.push(Example { doc, heading: heading.clone(), anchor: anchor.clone(), lang, code: code_buf.trim_end().to_string(), lead: last_para.clone(), sample: false });
                    }
                    code_buf.clear();
                    fence = None;
                } else {
                    code_buf.push_str(line);
                    code_buf.push('\n');
                }
                buf.push_str(line);
                buf.push('\n');
                continue;
            }
            if let Some(rest) = line.trim_start().strip_prefix("```") {
                fence = Some((rest.trim().to_ascii_lowercase(), String::new()));
                buf.push_str(line);
                buf.push('\n');
                continue;
            }
            if let Some(h) = heading_of(line) {
                if h.0 == 1 && title.is_empty() {
                    title = h.1.clone();
                }
                self.push_section(doc, &heading, &anchor, &buf);
                buf.clear();
                heading = h.1.clone();
                anchor = text::slug(&h.1);
                last_para.clear();
                continue;
            }
            if !line.trim().is_empty() {
                last_para = line.trim().to_string();
            }
            buf.push_str(line);
            buf.push('\n');
        }
        self.push_section(doc, &heading, &anchor, &buf);
        if title.is_empty() {
            title = path.rsplit('/').next().unwrap_or(path).trim_end_matches(".md").to_string();
        }
        // a page's text before its first heading is found by the page's title
        for sec in self.sections.iter_mut().rev().take_while(|x| x.doc == doc) {
            if sec.heading.is_empty() {
                sec.heading = title.clone();
            }
        }
        self.docs.push(Doc { path: path.to_string(), title, url, source });
    }

    fn push_section(&mut self, doc: usize, heading: &str, anchor: &str, text: &str) {
        if text.trim().is_empty() && heading.is_empty() {
            return;
        }
        self.sections.push(Section { doc, heading: heading.to_string(), anchor: anchor.to_string(), text: text.to_string() });
    }

    fn add_sample(&mut self, path: &str, text: &str) {
        let lang = match path.rsplit('.').next() {
            Some("cs") => "csharp",
            Some("json") => "json",
            _ => return,
        };
        let doc = self.docs.len();
        let rel = &path["samples/".len()..];
        let name = rel.split('/').next().unwrap_or(rel).to_string();
        let lead = text.lines().filter(|l| l.trim_start().starts_with("//")).map(|l| l.trim_start().trim_start_matches('/').trim()).filter(|l| !l.starts_with("SPDX")).take(3).collect::<Vec<_>>().join(" ");
        self.docs.push(Doc { path: path.to_string(), title: format!("Sample mod {name}"), url: format!("{REPO}/blob/main/mods/samples/{rel}"), source: "sample" });
        self.examples.push(Example { doc, heading: format!("{name}: {}", rel.rsplit('/').next().unwrap_or(rel)), anchor: String::new(), lang: lang.into(), code: text.trim_end().to_string(), lead, sample: true });
    }

    /// The public URL of a page and anchor.
    pub fn link(&self, doc: usize, anchor: &str) -> String {
        page_url(&self.docs[doc].path, anchor)
    }
}

/// The top-level `- ` bullets (with their indented lines) of the newest [`NOTE_RELEASES`] releases' notes.
fn note_bullets(notes: &BTreeMap<String, String>) -> Vec<Note> {
    let mut releases: Vec<(&String, &String)> = notes.iter().collect();
    releases.sort_by(|a, b| match (SemVersion::try_parse(a.0), SemVersion::try_parse(b.0)) {
        (Some(x), Some(y)) => y.compare(&x),
        _ => b.0.cmp(a.0),
    });
    let mut out: Vec<Note> = vec![];
    for (version, body) in releases.into_iter().take(NOTE_RELEASES) {
        let mut open = false;
        for line in body.lines() {
            if let Some(rest) = line.strip_prefix("- ") {
                out.push(Note { version: version.clone(), text: rest.trim().to_string() });
                open = true;
            } else if open && line.starts_with("  ") && !line.trim().is_empty() {
                if let Some(n) = out.last_mut() {
                    n.text.push(' ');
                    n.text.push_str(line.trim());
                }
            } else {
                open = false;
            }
        }
    }
    out
}

fn boost(source: &str) -> f64 {
    match source {
        "wiki" => 1.25,
        "skill" => 1.15,
        _ => 1.0,
    }
}

/// The public address of a bundle page: the wiki on frostdev.io, the skill on frostdev.io/kiln/agents, the docs in the
/// repository on GitHub.
pub fn page_url(path: &str, anchor: &str) -> String {
    let hash = if anchor.is_empty() { String::new() } else { format!("#{anchor}") };
    if let Some(slug) = path.strip_prefix("wiki/").and_then(|p| p.strip_suffix(".md")) {
        format!("{SITE}/kiln/wiki/{slug}{hash}")
    } else if let Some(rel) = path.strip_prefix("skill/") {
        format!("{SITE}/kiln/agents/kiln-modding/{rel}")
    } else if let Some(rel) = path.strip_prefix("docs/") {
        format!("{REPO}/blob/main/docs/kiln/{rel}{hash}")
    } else if let Some(rel) = path.strip_prefix("samples/") {
        format!("{REPO}/blob/main/mods/samples/{rel}")
    } else {
        format!("{REPO}/blob/main/{path}")
    }
}

fn split_front_matter(text: &str) -> (HashMap<String, String>, &str) {
    let mut m = HashMap::new();
    if let Some(rest) = text.strip_prefix("---\n")
        && let Some(end) = rest.find("\n---\n")
    {
        for line in rest[..end].lines() {
            if let Some((k, v)) = line.split_once(':') {
                m.insert(k.trim().to_string(), v.trim().trim_matches('"').to_string());
            }
        }
        return (m, &rest[end + 5..]);
    }
    (m, text)
}

fn heading_of(line: &str) -> Option<(usize, String)> {
    let n = line.bytes().take_while(|&c| c == b'#').count();
    if (1..=4).contains(&n) && line.as_bytes().get(n) == Some(&b' ') {
        return Some((n, line[n + 1..].trim().to_string()));
    }
    None
}

// ------------------------------------------------------------------------------------------- api index ----

fn cells(line: &str) -> Vec<String> {
    let t = line.trim();
    let t = t.strip_prefix('|').unwrap_or(t);
    let t = t.strip_suffix('|').unwrap_or(t);
    // split on | not escaped
    let mut out = vec![];
    let mut cur = String::new();
    let mut prev = ' ';
    let mut tick = false;
    for c in t.chars() {
        if c == '`' {
            tick = !tick;
        }
        if c == '|' && prev != '\\' && !tick {
            out.push(cur.trim().to_string());
            cur.clear();
        } else {
            cur.push(c);
        }
        prev = c;
    }
    out.push(cur.trim().to_string());
    out
}

fn unmd(s: &str) -> String {
    let mut out = String::new();
    let mut chars = s.chars().peekable();
    while let Some(c) = chars.next() {
        match c {
            '`' => {}
            '[' => {
                // [text](link) -> text
                let mut inner = String::new();
                for d in chars.by_ref() {
                    if d == ']' {
                        break;
                    }
                    inner.push(d);
                }
                if chars.peek() == Some(&'(') {
                    for d in chars.by_ref() {
                        if d == ')' {
                            break;
                        }
                    }
                }
                out.push_str(&inner);
            }
            '\\' => {
                if let Some(d) = chars.next() {
                    out.push(d);
                }
            }
            _ => out.push(c),
        }
    }
    out.trim().to_string()
}

fn ticked(s: &str) -> Vec<String> {
    s.split('`').skip(1).step_by(2).map(str::to_string).collect()
}

fn parse_index(text: &str) -> Vec<Assembly> {
    let mut out = vec![];
    for line in text.lines() {
        if !line.starts_with("| Kiln.") && !line.starts_with("| Native") {
            continue;
        }
        let c = cells(line);
        if c.len() < 5 {
            continue;
        }
        out.push(Assembly {
            name: c[0].clone(),
            services: unmd(&c[1]),
            purpose: unmd(&c[2]),
            guides: c[3].split(", ").filter(|g| *g != "-").map(|g| unmd(g).trim_start_matches("../").to_string()).collect(),
            docs: ticked(&c[4]),
        });
    }
    out
}

/// `- `signature` `0.2.28` — summary` -> (signature, api, summary).
fn member_line(line: &str) -> Option<(String, Option<String>, String)> {
    let rest = line.strip_prefix("- `")?;
    let end = rest.find('`')?;
    let sig = rest[..end].to_string();
    let mut tail = rest[end + 1..].trim_start();
    let mut api = None;
    if let Some(r) = tail.strip_prefix('`')
        && let Some(e) = r.find('`')
        && r[..e].chars().all(|c| c.is_ascii_digit() || c == '.')
    {
        api = Some(r[..e].to_string());
        tail = r[e + 1..].trim_start();
    }
    let summary = tail.strip_prefix('—').or_else(|| tail.strip_prefix("--")).unwrap_or(tail).trim().to_string();
    Some((sig, api, summary))
}

/// A member's name from its signature: `static SetDefault(ActionKind kind, ...) -> void` -> SetDefault.
pub fn member_name(sig: &str) -> String {
    let s = sig.split(" -> ").next().unwrap_or(sig);
    let head = s.split('(').next().unwrap_or(s);
    let head = head.split(" {").next().unwrap_or(head);
    let head = head.split(" = ").next().unwrap_or(head);
    let w = head.split_whitespace().last().unwrap_or(head);
    // extension members are written on their receiver: `Creature.IsInCombat`
    let w = w.rsplit('.').next().unwrap_or(w);
    w.split('<').next().unwrap_or(w).trim_matches(|c: char| !c.is_alphanumeric() && c != '_').to_string()
}

fn parse_api_file(file: &str, text: &str, types: &mut Vec<ApiType>) {
    let mut lines = text.lines();
    let Some(title) = lines.next() else { return };
    let native = file.starts_with("native");
    if title.ends_with(": map") {
        return;
    }
    let assembly = if native {
        "Native ABI".to_string()
    } else {
        title.split('(').nth(1).and_then(|r| r.split(')').next()).unwrap_or(file.trim_end_matches(".md")).to_string()
    };
    let mut header = String::new();
    for line in lines {
        if native {
            if let Some(h) = line.strip_prefix("## ") {
                header = h.trim().to_string();
            } else if let Some(t) = line.strip_prefix("### ") {
                let (name, summary) = t.split_once(" — ").map(|(a, b)| (a.trim().to_string(), b.trim().to_string())).unwrap_or((t.trim().to_string(), String::new()));
                types.push(ApiType { name, assembly: assembly.clone(), kind: "native".into(), summary: format!("{summary} ({header})"), file: file.into(), ..Default::default() });
            } else if let Some(rest) = line.strip_prefix("- ") {
                // - kiln_action_speed.h `KilnActionSpeedApi.set_rates` @8 `0.2.28` — text
                let t = ticked(rest);
                let Some(full) = t.first() else { continue };
                let api = t.get(1).filter(|v| v.chars().all(|c| c.is_ascii_digit() || c == '.')).cloned();
                let summary = rest.split_once(" — ").map(|x| x.1.trim().to_string()).unwrap_or_default();
                let (tname, mname) = full.rsplit_once('.').unwrap_or((full.as_str(), ""));
                let at = rest.split_whitespace().find(|w| w.starts_with('@')).unwrap_or("");
                let m = ApiMember { signature: format!("{} {full} {at}", rest.split_whitespace().next().unwrap_or("")), name: mname.to_string(), api, summary };
                match types.iter_mut().rev().find(|x| x.kind == "native" && x.name == tname) {
                    Some(ty) => ty.members.push(m),
                    None => types.push(ApiType { name: tname.to_string(), assembly: assembly.clone(), kind: "native".into(), summary: header.clone(), file: file.into(), members: vec![m], ..Default::default() }),
                }
            }
            continue;
        }
        if let Some(t) = line.strip_prefix("## ") {
            // ## ActionSpeed `0.2.28` — summary
            let name = t.split([' ', '`']).next().unwrap_or(t).to_string();
            let rest = t[name.len()..].trim_start();
            let mut api = None;
            let mut tail = rest;
            if let Some(r) = rest.strip_prefix('`')
                && let Some(e) = r.find('`')
            {
                api = Some(r[..e].to_string());
                tail = r[e + 1..].trim_start();
            }
            let summary = tail.strip_prefix('—').unwrap_or(tail).trim().to_string();
            types.push(ApiType { name, assembly: assembly.clone(), kind: "managed".into(), api, summary, file: file.into(), ..Default::default() });
        } else if let Some(v) = line.strip_prefix("enum: ") {
            if let Some(ty) = types.last_mut() {
                ty.enum_values = Some(v.trim().to_string());
            }
        } else if let Some((sig, api, summary)) = member_line(line)
            && let Some(ty) = types.last_mut()
        {
            let name = member_name(&sig);
            ty.members.push(ApiMember { signature: sig, name, api, summary });
        }
    }
}

/// `Type` and `Type.Member` of an API-record entry: `static Kiln.ActionSpeed.SetDefault(Kiln.ActionKind kind) -> void`
/// gives ActionSpeed.SetDefault, `Kiln.ActionSpeedChanged.Kind.get -> ...` ActionSpeedChanged.Kind, `Kiln.ActionSpeed`
/// ActionSpeed; a native row `kiln_api.h:KilnApi:log` gives KilnApi.log.
pub fn history_key(entry: &str) -> Option<String> {
    if entry.contains(".h:") {
        let mut p = entry.split(':').skip(1);
        let t = p.next()?;
        return Some(match p.next() { Some(m) => format!("{t}.{m}"), None => t.to_string() });
    }
    let mut e = entry;
    for m in ["static ", "const ", "abstract ", "virtual ", "override ", "readonly ", "sealed ", "event "] {
        while let Some(r) = e.strip_prefix(m) {
            e = r;
        }
    }
    let head = e.split('(').next().unwrap_or(e);
    let head = head.split(" -> ").next().unwrap_or(head);
    let head = head.split(" = ").next().unwrap_or(head).trim();
    let head = head.strip_suffix(".get").or_else(|| head.strip_suffix(".set")).or_else(|| head.strip_suffix(".init")).unwrap_or(head);
    let head = head.split('<').next().unwrap_or(head);
    let parts: Vec<&str> = head.split('.').filter(|p| !p.is_empty()).collect();
    if parts.len() < 2 {
        return None;
    }
    // a type: every part from Kiln on starts upper case; a member: the last part follows its type
    let last = parts[parts.len() - 1];
    let prev = parts[parts.len() - 2];
    if e.contains('(') || e.contains(" -> ") || e.contains(" = ") {
        Some(format!("{prev}.{last}"))
    } else {
        Some(last.to_string())
    }
}

fn older(a: &str, b: &str) -> bool {
    let p = |v: &str| SemVersion::try_parse(v.trim_start_matches("<="));
    match (p(a), p(b)) {
        (Some(x), Some(y)) => x.compare(&y) == std::cmp::Ordering::Less || (x.compare(&y) == std::cmp::Ordering::Equal && a.starts_with("<=")),
        _ => false,
    }
}

/// Keeps the earliest release of a key.
fn since_put(m: &mut HashMap<String, (String, String)>, key: String, rel: &str, api: &str) {
    if m.get(&key).is_none_or(|(r, _)| older(rel, r)) {
        m.insert(key, (rel.to_string(), api.to_string()));
    }
}

// ------------------------------------------------------------------------------------------ capabilities ----

fn parse_caps(text: &str) -> (Vec<CapRow>, Vec<(String, String)>) {
    let mut rows: Vec<CapRow> = vec![];
    let mut reasons = vec![];
    let mut section = String::new();
    let mut header: Vec<String> = vec![];
    for line in text.lines() {
        if let Some((_, h)) = heading_of(line) {
            section = h;
            header.clear();
            continue;
        }
        if !line.starts_with('|') {
            header.clear();
            continue;
        }
        let c = cells(line);
        if c.iter().all(|x| x.chars().all(|ch| ch == '-' || ch == ':')) {
            continue;
        }
        if header.is_empty() {
            header = c;
            continue;
        }
        if header[0] == "Reason" && c.len() >= 2 {
            reasons.push((unmd(&c[0]), unmd(&c[1])));
            continue;
        }
        if !(header[0] == "Row" || header[0] == "Capability" || header[0] == "Name") {
            continue;
        }
        let mut names = ticked(&c[0]);
        if let Some(first) = names.first().cloned() {
            for n in names.iter_mut().skip(1) {
                if let Some(tail) = n.strip_prefix('.') {
                    *n = short_name(&first, tail);
                }
            }
        }
        let col = |want: &str| header.iter().position(|h| h.eq_ignore_ascii_case(want)).and_then(|i| c.get(i)).map(|s| unmd(s)).unwrap_or_default();
        let says = { let s = col("What it says"); if s.is_empty() { c.last().map(|s| unmd(s)).unwrap_or_default() } else { s } };
        for name in names {
            if name.is_empty() || name.contains(' ') || !name.chars().all(|ch| ch.is_ascii_alphanumeric() || "._/-<>".contains(ch)) {
                continue;
            }
            if rows.iter().any(|r| r.name == name) {
                continue;
            }
            rows.push(CapRow {
                name,
                kind: col("Kind"),
                reported_by: col("Reported by"),
                says: says.clone(),
                unconfirmed: { let u = col("Unconfirmed"); if u.is_empty() { col("Held by") } else { u } },
                section: section.clone(),
                server: None,
                why: None,
            });
        }
    }
    (rows, reasons)
}

/// A row written short, after the first of its cell: `blocks.apply.item`, `.weapon` is `blocks.apply.weapon` and
/// `players.action_hold_input`, `.action_hold_dodge` is `players.action_hold_dodge` (the last part changes), while
/// `players.input`, `.jump` is `players.input.jump` (a part of the first).
fn short_name(first: &str, tail: &str) -> String {
    let Some((head, last)) = first.rsplit_once('.') else { return format!("{first}.{tail}") };
    let sibling = head.contains('.') || (last.contains('_') && last.split('_').next() == tail.split('_').next());
    if sibling { format!("{head}.{tail}") } else { format!("{first}.{tail}") }
}

fn merge_status(text: &str, rows: &mut Vec<CapRow>) {
    for line in text.lines() {
        if !line.starts_with("| `") {
            continue;
        }
        let c = cells(line);
        if c.len() < 3 {
            continue;
        }
        let name = unmd(&c[0]);
        let server = unmd(&c[1]);
        let why = c.get(3).map(|s| unmd(s)).filter(|s| !s.is_empty());
        match rows.iter_mut().find(|r| r.name == name) {
            Some(r) => {
                r.server = Some(server);
                r.why = why;
            }
            None => rows.push(CapRow { name, server: Some(server), why, section: "status page".into(), ..Default::default() }),
        }
    }
}

fn parse_versions(text: &str) -> Vec<VersionRow> {
    let mut out = vec![];
    for line in text.lines() {
        // The first build can be a dev shorthand or a full release, alone or starting a list or range.
        let Some(build) = line.strip_prefix("| ").and_then(|s| s.split([' ', ',']).next()) else { continue };
        if !build.starts_with("dev.") && SemVersion::try_parse(build).is_none() {
            continue;
        }
        let c = cells(line);
        if c.len() < 4 {
            continue;
        }
        out.push(VersionRow { builds: c[0].clone(), mod_api: c[1].clone(), mdk: c[2].clone(), new: c[3..].join(" | ") });
    }
    out
}

// ------------------------------------------------------------------------------------------------ build ----

/// What `kiln mcp bundle` puts in, from a checkout. `site`: a frostdev.io checkout (the wiki pages, known issues).
pub struct BuildInput<'a> {
    pub repo: &'a Path,
    pub site: Option<&'a Path>,
    pub version: &'a str,
}

/// Collects the bundle's files from a checkout.
pub fn collect(inp: &BuildInput) -> Result<Files> {
    let repo = inp.repo;
    let need = |rel: &str| -> Result<PathBuf> {
        let p = repo.join(rel);
        if !p.exists() {
            bail!("{} has no {rel}: not a Kiln checkout", repo.display());
        }
        Ok(p)
    };
    let mut files = Files::new();
    let skill = need("agent/skills/kiln-modding")?;
    add_tree(&mut files, &skill.join("references/api-index"), "api-index", &|p| p.ends_with(".md"))?;
    files.insert("skill/SKILL.md".into(), std::fs::read(skill.join("SKILL.md"))?);
    add_tree(&mut files, &skill.join("references"), "skill/references", &|p| p.ends_with(".md") && !p.contains("api-index/"))?;
    files.insert("api-history.tsv".into(), std::fs::read(need("managed/api-history.tsv")?)?);
    let docs = need("docs/kiln")?;
    add_tree(&mut files, &docs, "docs", &|p| p.ends_with(".md") && !p.starts_with("release-notes/") && !p.starts_with("translations/") && !p.starts_with("wiki-notes/"))?;
    // a release's notes (0.2.0-dev.31.30.md), not a lane's draft for the next one (0.2.0-dev.31.next-<lane>.md)
    add_tree(&mut files, &docs.join("release-notes"), "release-notes", &|p| p.ends_with(".md") && !p.contains('/') && !p.contains(".next"))?;
    let schema = need("schema")?;
    add_tree(&mut files, &schema, "schema", &|p| p.ends_with(".json") && (!p.contains('/') || p.starts_with("registry/")))?;
    if let Ok(b) = std::fs::read(repo.join("tools/release/roadmap/roadmap.json")) {
        files.insert("roadmap.json".into(), b);
    }
    if let Ok(b) = std::fs::read(repo.join("tools/docs-site/wiki.json")) {
        files.insert("wiki.json".into(), b);
    }
    let samples = repo.join("mods/samples");
    if samples.is_dir() {
        add_tree(&mut files, &samples, "samples", &|p| {
            let skip = p.split('/').any(|c| matches!(c, "bin" | "obj" | "node_modules" | "cooked" | "tests"));
            !skip && (p.ends_with(".cs") || p.ends_with("kiln.mod.json") || (p.ends_with(".json") && (p.contains("/blocks/") || p.contains("/content/"))))
        })?;
    }
    files.insert("member-attrs.tsv".into(), member_attrs(&repo.join("managed")).into_bytes());
    if let Some(site) = inp.site {
        let wiki = site.join("src/content/kiln-wiki");
        if wiki.is_dir() {
            add_tree(&mut files, &wiki, "wiki", &|p| p.ends_with(".md") && !p.contains('/'))?;
        }
        if let Ok(b) = std::fs::read(site.join("public/kiln/known-issues.json")) {
            files.insert("known-issues.json".into(), b);
        }
    }
    let mod_api = files.get("api-index/INDEX.md").map(|b| utf8(b)).and_then(|t| t.lines().next().and_then(|l| l.rsplit("mod API ").next()).map(|v| v.trim_end_matches(')').trim().to_string())).unwrap_or_default();
    // a release's export has no .git of its own (it may sit inside another checkout): KILN_GIT names the commit
    let commit = std::env::var("KILN_GIT").ok().filter(|v| !v.is_empty())
        .or_else(|| std::process::Command::new("git").arg("-C").arg(repo).args(["rev-parse", "HEAD"]).output().ok().filter(|o| o.status.success()).map(|o| String::from_utf8_lossy(&o.stdout).trim().to_string()))
        .unwrap_or_default();
    let built = std::env::var("SOURCE_DATE_EPOCH").ok().and_then(|s| s.parse::<i64>().ok()).map(kiln_manage::util::rfc3339).unwrap_or_else(kiln_manage::util::now_rfc3339);
    if let Some((name, bytes)) = files.iter().find(|(_, b)| b.len() as u64 > MAX_FILE) {
        bail!("{name} is {} bytes: a file of the data bundle may be {MAX_FILE} at most, and a reader leaves a larger one out", bytes.len());
    }
    let mut meta = json!({"format": FORMAT, "kiln": inp.version, "modApi": mod_api, "commit": commit, "built": built, "files": files.len() + 1,
        "site": inp.site.is_some() && files.keys().any(|k| k.starts_with("wiki/"))});
    project_cutoff(&mut meta, semver::FINAL_ZERO_API);
    files.insert("bundle.json".into(), serde_json::to_vec_pretty(&meta)?);
    Ok(files)
}

fn add_tree(files: &mut Files, dir: &Path, prefix: &str, keep: &dyn Fn(&str) -> bool) -> Result<()> {
    if !dir.is_dir() {
        return Ok(());
    }
    let mut stack = vec![dir.to_path_buf()];
    while let Some(d) = stack.pop() {
        for e in std::fs::read_dir(&d)?.flatten() {
            let p = e.path();
            let ft = e.file_type()?;
            let rel = p.strip_prefix(dir).unwrap_or(&p).to_string_lossy().replace('\\', "/");
            if ft.is_dir() {
                stack.push(p);
            } else if ft.is_file() && keep(&rel) {
                files.insert(format!("{prefix}/{rel}"), std::fs::read(&p)?);
            }
        }
    }
    Ok(())
}

/// Writes the zip: sorted names, one fixed time (SOURCE_DATE_EPOCH, else 2026-01-01), so a commit gives the same bytes.
pub fn write_zip(files: &Files, out: &Path) -> Result<u64> {
    if let Some(d) = out.parent().filter(|d| !d.as_os_str().is_empty()) {
        std::fs::create_dir_all(d)?;
    }
    let epoch = std::env::var("SOURCE_DATE_EPOCH").ok().and_then(|s| s.parse::<i64>().ok()).unwrap_or(1_767_225_600);
    let (y, mo, d, h, mi, s) = kiln_manage::util::utc_secs(epoch);
    let when = zip::DateTime::from_date_and_time(y.clamp(1980, 2107) as u16, mo as u8, d as u8, h as u8, mi as u8, s as u8).unwrap_or_else(|_| zip::DateTime::default_for_write());
    let opts = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated).compression_level(Some(9)).last_modified_time(when).unix_permissions(0o644);
    let tmp = out.with_extension("zip.part");
    {
        let f = std::fs::File::create(&tmp).with_context(|| format!("creating {}", tmp.display()))?;
        let mut w = zip::ZipWriter::new(std::io::BufWriter::new(f));
        for (name, bytes) in files {
            w.start_file(name.as_str(), opts)?;
            w.write_all(bytes)?;
        }
        w.finish()?.flush()?;
    }
    std::fs::rename(&tmp, out)?;
    Ok(std::fs::metadata(out)?.len())
}

/// `Type.Member\tcapability:<row>` and `Type.Member\texperimental:<id>` (a type alone: `Type`), from the
/// `[RequiresCapability(...)]` and `[Experimental("KILNX...")]` attributes of managed/'s public sources (tests and
/// spikes left out). A capability given as a constant is resolved as C# reads it: the `const string` of the type the
/// member is in, then of the types around it, by the qualifier written (many services have a `Caps.Service`). One
/// that no enclosing type holds is taken when every constant of that name says the same; otherwise it is written as
/// it stands. An attribute on an accessor counts for its property. The values of an enum are not in the table.
pub fn member_attrs(managed: &Path) -> String {
    let mut sources = vec![];
    let mut stack = vec![managed.to_path_buf()];
    while let Some(d) = stack.pop() {
        let Ok(rd) = std::fs::read_dir(&d) else { continue };
        for e in rd.flatten() {
            let p = e.path();
            let name = e.file_name().to_string_lossy().into_owned();
            if p.is_dir() {
                if !matches!(name.as_str(), "tests" | "spikes" | "bin" | "obj" | "Kiln.Analyzers") {
                    stack.push(p);
                }
            } else if name.ends_with(".cs")
                && let Ok(t) = std::fs::read_to_string(&p)
            {
                sources.push(t);
            }
        }
    }
    member_attrs_of(&sources)
}

pub fn member_attrs_of(sources: &[String]) -> String {
    let mut consts = Consts::new();
    // (Type.Member, the type path the attribute is read in, the attribute): resolved once every constant is known
    let mut found: Vec<(String, Vec<String>, String)> = vec![];
    for s in sources {
        // the public types around a line (they name the members of the table), and every type (constants live in
        // `internal static class Caps` too): name, depth of its body, whether the body has opened
        let mut stack: Vec<(String, i64, bool)> = vec![];
        let mut types: Vec<(String, i64, bool)> = vec![];
        let mut depth: i64 = 0;
        let mut pending: Vec<String> = vec![];
        let mut in_comment = false;
        // the member declared last and its type path: an attribute on `get` or `set` is that property's
        let mut last_member: Option<(String, Vec<String>)> = None;
        // a `const string` statement not yet at its `;`, and the type path that declares it
        let mut open_const: Option<(Vec<String>, String)> = None;
        for raw in s.lines() {
            let line = raw.trim();
            if in_comment {
                if line.contains("*/") {
                    in_comment = false;
                }
                continue;
            }
            if line.starts_with("/*") && !line.contains("*/") {
                in_comment = true;
                continue;
            }
            // (a `#pragma` may stand between an attribute and its member)
            if line.starts_with("//") || line.starts_with('#') || line.is_empty() {
                continue;
            }
            let code = strip_strings(line);
            let any_type = type_name(&code);
            if let Some((_, text)) = &mut open_const {
                text.push('\n');
                text.push_str(line);
            } else if code.contains("const string ")
                && let Some(i) = line.find("const string ")
            {
                // (`class Caps { const string ... }` on one line: the constant is that class's)
                let path = types.iter().map(|(n, _, _)| n.clone()).chain(any_type.clone()).collect();
                open_const = Some((path, line[i + "const string ".len()..].to_string()));
            }
            if let Some((path, text)) = &open_const
                && let Some(constants) = const_statements(text)
            {
                for (name, value) in constants {
                    consts.entry(name).or_default().insert((path.clone(), value));
                }
                open_const = None;
            }
            if line.starts_with('[') {
                pending.extend(attrs_in(line));
                // an attribute line may hold the declaration after it: `[Experimental("X")] public void M()`
                if after_attributes(&code).is_empty() {
                    depth += brace_delta(&code);
                    continue;
                }
            }
            let decl = declared(&code);
            if let Some((kind, name)) = &decl {
                let owner: Vec<&str> = stack.iter().map(|(n, _, _)| n.as_str()).collect();
                let full = {
                    let mut v = owner.clone();
                    v.push(name);
                    v.join(".")
                };
                for a in pending.drain(..) {
                    if !owner.is_empty() || *kind == "type" {
                        let mut scope: Vec<String> = types.iter().map(|(n, _, _)| n.clone()).collect();
                        if *kind == "type" {
                            scope.push(name.clone());
                        }
                        found.push((full.clone(), scope, a));
                    }
                }
                if *kind == "type" {
                    // the type's body opens on this line or a later one
                    stack.push((name.clone(), depth + 1, false));
                    last_member = None;
                } else {
                    last_member = (!owner.is_empty()).then(|| (full, types.iter().map(|(n, _, _)| n.clone()).collect()));
                }
            } else if let Some((full, scope)) = &last_member
                && is_accessor(&code)
            {
                found.extend(pending.drain(..).map(|a| (full.clone(), scope.clone(), a)));
            } else if !line.starts_with('[') {
                pending.clear();
            }
            if decl.is_none() && !is_accessor(&code) && matches!(after_attributes(&code).split_whitespace().next(), Some("internal" | "private")) {
                last_member = None;
            }
            if let Some(name) = &any_type {
                types.push((name.clone(), depth + 1, false));
            }
            depth += brace_delta(&code);
            // a type with no body ends at the `;` of its declaration, on this line or a later one (`record X(...);`),
            // or has both its braces here
            let ends = code.trim_end().ends_with(';') || (any_type.is_some() && code.contains('{') && brace_delta(&code) == 0);
            close_types(&mut stack, depth, ends);
            close_types(&mut types, depth, ends);
        }
    }
    let out: std::collections::BTreeSet<String> = found
        .into_iter()
        .map(|(full, scope, a)| {
            let (tag, v) = a.split_once(':').unwrap_or((a.as_str(), ""));
            format!("{full}\t{tag}:{}\n", constant(&consts, &scope, v, 8).unwrap_or_else(|| v.to_string()))
        })
        .collect();
    out.into_iter().collect()
}

/// Every `const string` by name: the type path that declares it and its value as written, a `"literal"` or the name of
/// another constant.
type Consts = HashMap<String, std::collections::BTreeSet<(Vec<String>, String)>>;

/// The constants of the `const string` statements in `text` (it begins after the first of those two words), or None
/// while the `;` of one is not in it yet.
fn const_statements(mut text: &str) -> Option<Vec<(String, String)>> {
    let mut all = vec![];
    loop {
        let (parts, rest) = const_parts(text)?;
        all.extend(parts);
        match rest.find("const string ") {
            Some(i) if strip_strings(rest).contains("const string ") => text = &rest[i + "const string ".len()..],
            _ => return Some(all),
        }
    }
}

/// The `NAME = value` parts of one `const string` statement and the text after its `;`, or None while that is missing.
/// Commas and `;` inside a string do not divide; a `//` comment outside one ends its line.
fn const_parts(text: &str) -> Option<(Vec<(String, String)>, &str)> {
    let (mut parts, mut part, mut in_s, mut prev) = (vec![], String::new(), false, ' ');
    let mut chars = text.char_indices().peekable();
    while let Some((at, c)) = chars.next() {
        if in_s {
            in_s = c != '"' || prev == '\\';
            // `\\"` ends a string: the second backslash does not escape the quote
            prev = if prev == '\\' { ' ' } else { c };
            part.push(c);
            continue;
        }
        match c {
            '"' => {
                in_s = true;
                part.push(c);
            }
            '/' if chars.peek().is_some_and(|(_, c)| *c == '/') => {
                for (_, c) in chars.by_ref() {
                    if c == '\n' {
                        break;
                    }
                }
            }
            ',' | ';' => {
                if let Some((n, v)) = part.split_once('=') {
                    parts.push((n.trim().to_string(), v.trim().to_string()));
                }
                if c == ';' {
                    return Some((parts, &text[at + 1..]));
                }
                part.clear();
            }
            _ => part.push(c),
        }
        prev = c;
    }
    None
}

/// The text of the constant `written` (`Caps.Service`, `Capability` or a `"literal"`) as C# reads it inside the types
/// `scope`; None when it cannot be told.
fn constant(consts: &Consts, scope: &[String], written: &str, depth: u8) -> Option<String> {
    if let Some(v) = written.strip_prefix('"') {
        return v.split('"').next().map(str::to_string);
    }
    let depth = depth.checked_sub(1)?;
    let mut qualifier: Vec<&str> = written.trim_start_matches("global::").split('.').map(str::trim).collect();
    let named = consts.get(qualifier.pop()?)?;
    let only = |hits: Vec<&(Vec<String>, String)>| -> Option<String> {
        let mut values: Vec<Option<String>> = hits.iter().map(|(p, v)| constant(consts, p, v, depth)).collect();
        values.dedup();
        match values.as_slice() {
            [one] => one.clone(),
            _ => None,
        }
    };
    // the qualifier as written, then without its leading parts (a namespace is not part of a type path)
    let tails: Vec<&[&str]> = (0..qualifier.len().max(1)).map(|i| &qualifier[i.min(qualifier.len())..]).collect();
    for tail in &tails {
        for outer in (0..=scope.len()).rev() {
            let hits: Vec<_> = named.iter().filter(|(p, _)| p.len() == outer + tail.len() && p[..outer] == scope[..outer] && p[outer..] == **tail).collect();
            if !hits.is_empty() {
                return only(hits);
            }
        }
    }
    // inherited or imported: every constant of that name under that qualifier has to say the same
    tails.iter().map(|tail| named.iter().filter(|(p, _)| p.len() >= tail.len() && p[p.len() - tail.len()..] == **tail).collect::<Vec<_>>()).find(|hits| !hits.is_empty()).and_then(only)
}

/// Marks the innermost type's body as open and drops the types whose body has closed at `depth`; `ends`: a type whose
/// body has not opened is over.
fn close_types(stack: &mut Vec<(String, i64, bool)>, depth: i64, ends: bool) {
    if let Some(top) = stack.last_mut()
        && depth >= top.1
    {
        top.2 = true;
    }
    while stack.last().is_some_and(|(_, d, opened)| *opened && depth < *d) {
        stack.pop();
    }
    if ends && stack.last().is_some_and(|(_, d, opened)| !*opened && depth < *d) {
        stack.pop();
    }
}

/// The type a line declares, whatever its access.
fn type_name(code: &str) -> Option<String> {
    let mut words = after_attributes(code).split_whitespace();
    while let Some(w) = words.next() {
        match w {
            "public" | "internal" | "private" | "protected" | "file" | "static" | "sealed" | "abstract" | "partial" | "readonly" | "ref" | "unsafe" | "new" => {}
            "class" | "struct" | "interface" | "enum" | "record" => {
                let mut n = words.next()?;
                if matches!(n, "struct" | "class") {
                    n = words.next()?;
                }
                let name: String = n.chars().take_while(|ch| ch.is_alphanumeric() || *ch == '_').collect();
                return (!name.is_empty()).then_some(name);
            }
            _ => return None,
        }
    }
    None
}

fn strip_strings(line: &str) -> String {
    let mut out = String::new();
    let mut in_s = false;
    let mut prev = ' ';
    for c in line.chars() {
        if c == '"' && prev != '\\' {
            in_s = !in_s;
            out.push('"');
        } else if !in_s {
            if c == '/' && prev == '/' {
                out.pop();
                break;
            }
            out.push(c);
        }
        prev = c;
    }
    out
}

fn brace_delta(code: &str) -> i64 {
    code.chars().map(|c| match c {
        '{' => 1,
        '}' => -1,
        _ => 0,
    }).sum()
}

fn attrs_in(line: &str) -> Vec<String> {
    let mut v = vec![];
    for (key, tag) in [("RequiresCapability(", "capability"), ("Experimental(", "experimental")] {
        let mut rest = line;
        while let Some(i) = rest.find(key) {
            let after = &rest[i + key.len()..];
            // the first argument (`UrlFormat = ...` may follow) with its quotes: `"mods.boot"` is the row itself,
            // `Caps.Service` names a constant
            let end = after.char_indices().scan(false, |in_s, (i, c)| {
                *in_s ^= c == '"';
                Some((i, !*in_s && matches!(c, ',' | ')')))
            });
            let arg = after[..end.filter(|(_, e)| *e).map(|(i, _)| i).next().unwrap_or(after.len())].trim();
            if !arg.is_empty() {
                v.push(format!("{tag}:{arg}"));
            }
            rest = after;
        }
    }
    v
}

/// `code` without the attributes it begins with; empty when they are not closed on this line.
fn after_attributes(code: &str) -> &str {
    let mut c = code.trim();
    while c.starts_with('[') {
        let mut open = 0;
        let Some(end) = c.char_indices().find_map(|(i, ch)| {
            open += i32::from(ch == '[') - i32::from(ch == ']');
            (open == 0).then_some(i)
        }) else {
            return "";
        };
        c = c[end + 1..].trim_start();
    }
    c
}

/// A `get`, `set` or `init` line of a property's body.
fn is_accessor(code: &str) -> bool {
    let c = after_attributes(code);
    let word = c.split(|ch: char| !ch.is_alphanumeric() && ch != '_').find(|w| !matches!(*w, "private" | "protected" | "internal" | "readonly"));
    matches!(word, Some("get" | "set" | "init"))
}

/// What a line declares: ("type", name) or ("member", name).
fn declared(code: &str) -> Option<(&'static str, String)> {
    let c = after_attributes(code);
    if is_accessor(c) || !c.split_whitespace().any(|w| matches!(w, "public" | "protected")) {
        return None;
    }
    if let Some(name) = type_name(c) {
        return Some(("type", name));
    }
    if c.contains(" this[") {
        return Some(("member", "this[]".to_string()));
    }
    // a member: the identifier before its '(', '{', '=' or ';'. What stands in `<...>` and in the brackets of a tuple
    // is a part of its type.
    let (mut head, mut angle, mut round) = (String::new(), 0, 0);
    for ch in c.chars() {
        match ch {
            '<' => angle += 1,
            '>' => angle -= 1,
            '(' if angle == 0 && round == 0 && !head.split_whitespace().last().is_none_or(is_modifier) => break,
            '(' => round += 1,
            ')' => round -= 1,
            '{' | '=' | ';' if angle == 0 && round == 0 => break,
            _ if angle == 0 && round == 0 => head.push(ch),
            _ => {}
        }
    }
    let name: String = head.split_whitespace().last()?.chars().filter(|ch| ch.is_alphanumeric() || *ch == '_').collect();
    (!name.is_empty() && !is_modifier(&name) && name != "operator").then_some(("member", name))
}

fn is_modifier(word: &str) -> bool {
    matches!(
        word,
        "public" | "protected" | "internal" | "private" | "static" | "readonly" | "override" | "virtual" | "abstract" | "sealed" | "new" | "unsafe" | "extern" | "partial"
            | "async" | "required" | "const" | "volatile" | "ref" | "event" | "delegate"
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn versions_cutoff_is_provisional_while_the_record_is_the_zero_stamp() {
        let rows = parse_versions("| dev.33.99 | 0.2.71 | dev.33.99 | last API |\n| 1.0.0 | 1.0.0 | 1.0.0 | freeze |");
        let meta = json!({"kiln":"1.0.0","modApi":"1.0.0","finalZeroApi":"0.2.71"});
        let cutoff = |stamp| versions_cutoff(&meta, &rows, Some("0.2.69"), stamp);
        let local = SemVersion::try_parse("0.2.69");
        // A matching record can be present on a train that continues. A contradictory
        // record or a post-cutover binary must never take a replacement from a bundle.
        assert_eq!(cutoff("0.2.70"), local);
        assert_eq!(cutoff("1.0.0"), local);
        assert_eq!(cutoff("0.2.69"), SemVersion::try_parse("0.2.71"));
    }

    #[test]
    fn versions_cutoff_respects_the_frozen_binary_and_validates_bundle_metadata() {
        let rows = parse_versions("| dev.33.99 | 0.2.71 | dev.33.99 | last API |\n| 1.0.0 | 1.0.0 | 1.0.0 | freeze |");
        let provisional = SemVersion::try_parse("0.2.69");
        let frozen = SemVersion::try_parse("0.2.71");
        let resolve = |m: &Value| versions_cutoff(m, &rows, None, "0.2.69");
        let mut old = json!({"kiln":"0.2.0-dev.33.19","modApi":"0.2.69"});
        let mut new = json!({"kiln":"1.0.0","modApi":"1.0.0"});
        project_cutoff(&mut old, Some("0.2.71"));
        project_cutoff(&mut new, None);
        assert!(old.get("finalZeroApi").is_none() && new.get("finalZeroApi").is_none());
        assert_eq!(resolve(&new), provisional);
        project_cutoff(&mut new, Some("0.2.71"));
        assert_eq!(resolve(&new), frozen);
        assert_eq!(versions_cutoff(&new, &rows, Some("0.2.69"), "1.0.0"), provisional);
        assert_eq!(versions_cutoff(&new, &rows, Some("0.2.72"), "1.1.0"), SemVersion::try_parse("0.2.72"));
        assert_eq!(versions_cutoff(&new, &rows, None, "1.0.0"), None);
        old["finalZeroApi"] = json!("0.2.71");
        assert_eq!(resolve(&old), provisional);
        old["kiln"] = json!("1.0.0");
        assert_eq!(resolve(&old), provisional);
        for bad in [json!(null), json!(7), json!("bad"), json!("1.0.0"), json!("v0.2.71"), json!("0.3"),
                    json!("0.2.71-rc.1"), json!("0.2.71+b"), json!("0.2.68")] {
            new["finalZeroApi"] = bad;
            assert_eq!(versions_cutoff(&new, &[], None, "0.2.69"), provisional, "{new}");
        }
        for conflict in ["0.2.70", "0.2.72"] {
            new["finalZeroApi"] = json!(conflict);
            assert_eq!(resolve(&new), provisional, "{new}");
        }
    }

    #[test]
    fn member_names() {
        assert_eq!(member_name("static SetDefault(ActionKind kind, double multiplier) -> void"), "SetDefault");
        assert_eq!(member_name("Amount { get; init; } -> ClientTransferAmount"), "Amount");
        assert_eq!(member_name("const Max = 10 -> double"), "Max");
        assert_eq!(member_name("static Changed -> Action<ActionSpeedChanged>?"), "Changed");
        assert_eq!(member_name("ClientTransfer(EntityId Source, EntityId Target)"), "ClientTransfer");
        assert_eq!(member_name("static Get<T>(EntityId e) -> T"), "Get");
    }

    #[test]
    fn attributes_of_members_and_types() {
        let src = r#"
namespace Kiln;
public static class Tasks
{
    public const string Capability = "tasks.pool";
    [AnyThread, RequiresCapability(Capability)]
    public static void Run(Action a) => X();
    [Experimental("KILNX031")]
    public static int Lab { get; }
    public static void Plain() { }
}
[Experimental("KILNX031")]
public sealed record LabThing(int A);
public static class Other
{
    [RequiresCapability("mods.boot")]
    public static void Boot() { }
}
"#;
        let t = member_attrs_of(&[src.to_string()]);
        assert!(t.contains("Tasks.Run\tcapability:tasks.pool\n"), "{t}");
        assert!(t.contains("Tasks.Lab\texperimental:KILNX031\n"), "{t}");
        assert!(t.contains("LabThing\texperimental:KILNX031\n"), "{t}");
        assert!(t.contains("Other.Boot\tcapability:mods.boot\n"), "{t}");
        assert!(!t.contains("Plain"), "{t}");
    }

    #[test]
    fn attributes_of_members_with_arrays_tuples_and_accessors() {
        let src = r#"
internal static class LookApi { internal const string Id = "KILNX037"; internal const string Url = "https://x/y#z"; }
public static class Assets
{
    [RequiresCapability("a.one")]
    public static AssetKey[] List(uint type) => X();
    [RequiresCapability("a.two")]
#pragma warning disable KILNX028
    public static void Register(AssetKey key, byte[] bytes, bool? mustBeNew = null)
    {
    }
    [RequiresCapability("a.three")]
    public static (int A, List<(int, string)> B)? Pair(int a) => null;
    [RequiresCapability("a.four")]
    public static IReadOnlyList<(string Name, int N)> All => _all;
    [RequiresCapability("a.five")]
    public static T Find<T1, T2>(T1 a, T2 b) where T : class
    {
    }
    [RequiresCapability("a.six")] public static void Log([CallerMemberName] string? who = null) { }
    public static int Power
    {
        [TickThreadOnly]
        [RequiresCapability("a.seven")]
        get => 1;
        [RequiresCapability("a.eight")] private set { }
    }
    public static int Plain { get; set; }
    [RequiresCapability("a.nine")]
    internal static void Hidden() { }
    public static void After() { }
    internal static int Inner
    {
        [RequiresCapability("a.ten")]
        get => 1;
    }
}
[Experimental("KILNX031", UrlFormat = "https://x/(a),b#c")]
public sealed record Entry(byte[] Bytes);
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record Look(int A);
"#;
        let t = member_attrs_of(&[src.to_string()]);
        let want = [
            "Assets.All\tcapability:a.four",
            "Assets.Find\tcapability:a.five",
            "Assets.List\tcapability:a.one",
            "Assets.Log\tcapability:a.six",
            "Assets.Pair\tcapability:a.three",
            "Assets.Power\tcapability:a.eight",
            "Assets.Power\tcapability:a.seven",
            "Assets.Register\tcapability:a.two",
            "Entry\texperimental:KILNX031",
            "Look\texperimental:KILNX037",
        ];
        assert_eq!(t.lines().collect::<Vec<_>>(), want);
    }

    #[test]
    fn a_constant_is_the_one_of_the_enclosing_type() {
        // the first file holds constants of the same names as the later ones, as the services do
        let first = r#"
public readonly record struct ChatStatus(bool Hooked,
    int Players);
public static partial class Chat
{
    internal static class Caps { internal const string Service = "kiln.chat"; }
    public const string ReadCapability = "chat.read";
    [RequiresCapability(Caps.Service)]
    public static void Say() { }
    [RequiresCapability(ReadCapability)]
    public static void Read() { }
}
"#;
        let second = r#"
public static partial class Items
{
    public const string ReadCapability = "items.read", MoveCapability = "items.move",
        NamedCapability = "a,b;c"; // not ReadCapability = "no", really
    public const string SameCapability = Elsewhere.TransformCapability;
    [RequiresCapability(Caps.Service)]
    public static void Count() { }
    [RequiresCapability(MoveCapability)]
    public static void Move() { }
    [RequiresCapability(NamedCapability)]
    public static void Name() { }
    [RequiresCapability(SameCapability)]
    public static void Turn() { }
    [RequiresCapability(Kiln.Chat.ReadCapability)]
    public static void Other() { }
    [RequiresCapability(Inherited)]
    public static void Base() { }
    [RequiresCapability(Twice)]
    public static void Unknown() { }
    internal static class Caps
    {
        internal const string Service =
            "kiln.items";
    }
}
"#;
        let third = r#"
public static class Elsewhere { public const string TransformCapability = "world.transform"; }
public class A { protected const string Inherited = "base.row"; protected const string Twice = "one"; }
public class B { protected const string Twice = "two"; }
"#;
        let t = member_attrs_of(&[first.to_string(), second.to_string(), third.to_string()]);
        for want in [
            "Chat.Say\tcapability:kiln.chat",
            "Chat.Read\tcapability:chat.read",
            "Items.Count\tcapability:kiln.items",
            "Items.Move\tcapability:items.move",
            "Items.Name\tcapability:a,b;c",
            "Items.Turn\tcapability:world.transform",
            "Items.Other\tcapability:chat.read",
            "Items.Base\tcapability:base.row",
            "Items.Unknown\tcapability:Twice",
        ] {
            assert!(t.lines().any(|l| l == want), "{want} in {t}");
        }
    }

    #[test]
    fn history_keys() {
        assert_eq!(history_key("static Kiln.ActionSpeed.SetDefault(Kiln.ActionKind kind, double multiplier) -> void").as_deref(), Some("ActionSpeed.SetDefault"));
        assert_eq!(history_key("Kiln.ActionSpeedChanged.Kind.get -> Kiln.ActionKind").as_deref(), Some("ActionSpeedChanged.Kind"));
        assert_eq!(history_key("const Kiln.ActionSpeed.Max = 10 -> double").as_deref(), Some("ActionSpeed.Max"));
        assert_eq!(history_key("Kiln.ActionSpeed").as_deref(), Some("ActionSpeed"));
        assert_eq!(history_key("kiln_api.h:KilnApi:log").as_deref(), Some("KilnApi.log"));
        assert!(older("<=0.2.0-dev.26", "0.2.0-dev.31.30"));
        assert!(!older("0.2.0-dev.31.30", "0.2.0-dev.29"));
    }

    #[test]
    fn api_file_lines() {
        let mut types = vec![];
        parse_api_file("Combat.md", "# Combat (Kiln.Combat)\n\n## ActionSpeed `0.2.28` — Per-player speed.\n- `static SetDefault(ActionKind kind, double multiplier) -> void` — Sets this mod's multiplier.\n- `const Max = 10 -> double` `0.2.29` — The largest.\n\n## Kind — What.\nenum: A, B\n", &mut types);
        assert_eq!(types.len(), 2);
        assert_eq!(types[0].assembly, "Kiln.Combat");
        assert_eq!(types[0].api.as_deref(), Some("0.2.28"));
        assert_eq!(types[0].members[0].name, "SetDefault");
        assert_eq!(types[0].members[1].api.as_deref(), Some("0.2.29"));
        assert_eq!(types[1].enum_values.as_deref(), Some("A, B"));
    }
}
