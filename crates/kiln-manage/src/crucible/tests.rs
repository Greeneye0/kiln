//! The Crucible client against an in-process fake of the service (API, CDN, upload host): share, receive by code,
//! install, the creator's next version with only new files uploaded, the update with its plan, undo; and the refusals
//! (no sign-in, no consent, a tampered file, a file on another host, an index signed with another key).

use super::sign::testing::Signer;
use super::*;
use crate::modpack::pack::kiln_takes;
use crate::net::{Response, WireRequest};
use crate::task::NoProgress;
use std::sync::Mutex;

/// Update checks from Crucible packs for mods with no source of their own (super::mod_updates), against this fake.
pub(super) mod mod_updates;
/// (0.2.0-dev.32.37) A server's pack for its players and a Crucible code put on a server, against this fake.
#[cfg(test)]
mod server_pack;

const KEY: &str = "sessionkeysessionkeysessionkeysessionkey123"; // 43 characters, as a relay session
const OWNER: &str = "195336310146334720";
const API_BASE: &str = "https://api.crucible.test/kiln/crucible/api/v1";
const CDN_BASE: &str = "https://cdn.crucible.test";

#[derive(Default)]
struct State {
    packs: BTreeMap<String, (String, String, String, Option<String>)>, // id -> (code, slug, title, latest)
    versions: BTreeMap<String, (String, u64, Value, String)>,         // id -> (pack, number, index, status)
    files: BTreeMap<String, Vec<u8>>,                                  // role:sha -> bytes
    uploads: BTreeMap<String, (String, String, u64, Option<Vec<u8>>)>, // id -> (role, sha, size, staged)
    puts: Vec<String>,
    installs: u64,
    tamper: Option<String>,
    foreign_url: bool,
    reject_sessions: bool,
    seq: u64,
    public: std::collections::BTreeSet<String>,
    anonymous_keys: BTreeMap<String, String>,
    upload_packs: BTreeMap<String, String>,
    credits: BTreeMap<String, Value>, // version -> the credits PUT
    patches: Vec<Value>,
    fail_credits: u32,                 // the next PUT /credits calls that answer 503
    gone: std::collections::BTreeSet<String>, // packs that answer 410 (deleted or taken down)
    limit_search: bool,                // GET /search answers 429 (slow down)
    completes: std::collections::VecDeque<(u16, &'static str)>, // the next answers to /complete: (status, error); 0: none in time
    over_limit: Option<&'static str>,  // a new version is refused with this message (its size)
    fail: BTreeMap<String, u16>,       // API paths (/codes/EMBE-RRUN) that answer this status (a service in trouble)
}

struct Fake {
    signer: Signer,
    s: Mutex<State>,
    requests: Mutex<Vec<String>>,
    /// A network for the timing test: each CDN download waits this long, then its bytes at this rate (bytes/s).
    net: Mutex<Option<(std::time::Duration, u64)>>,
}

fn json(status: u16, v: Value) -> Result<Response> {
    Ok(Response { status, headers: vec![("Content-Type".into(), "application/json".into())], body: v.to_string().into_bytes() })
}

fn body_bytes(b: Body) -> Vec<u8> {
    use std::io::Read;
    match b {
        Body::Empty => Vec::new(),
        Body::Bytes(b) => b,
        Body::File { file, len } => {
            let mut v = Vec::new();
            file.take(len).read_to_end(&mut v).unwrap();
            v
        }
        Body::Reader { reader, len } => {
            let mut v = Vec::new();
            reader.take(len).read_to_end(&mut v).unwrap();
            v
        }
    }
}

impl Fake {
    fn new() -> Fake {
        Fake { signer: Signer::new(3), s: Mutex::new(State::default()), requests: Mutex::new(Vec::new()), net: Mutex::new(None) }
    }

    fn files_of(index: &Value) -> Vec<(String, String, u64)> {
        let mut v = Vec::new();
        for m in index["mods"].as_array().unwrap() {
            v.push(("mod".into(), m["file"]["sha256"].as_str().unwrap().into(), m["file"]["size"].as_u64().unwrap()));
        }
        if let Some(f) = index.get("layer").and_then(|l| l.get("file")) {
            v.push(("layer".into(), f["sha256"].as_str().unwrap().into(), f["size"].as_u64().unwrap()));
        }
        for o in index.get("overrides").and_then(Value::as_array).cloned().unwrap_or_default() {
            v.push(("blob".into(), o["sha256"].as_str().unwrap().into(), o["size"].as_u64().unwrap()));
        }
        v
    }

    fn pack_view(s: &State, id: &str) -> Value {
        let (code, slug, title, latest) = &s.packs[id];
        serde_json::json!({ "id": id, "slug": slug, "code": show_code(code), "url": format!("https://frostdev.io/kiln/crucible/p/{}", show_code(code)),
            "title": title, "summary": "", "icon": null, "owner": if s.anonymous_keys.contains_key(id) { serde_json::json!({ "id": "", "name": "Anonymous" }) } else { serde_json::json!({ "id": OWNER, "name": "Emberfox" }) }, "visibility": if s.public.contains(id) { "public" } else { "link" },
            "upvotes": 0, "comments": 0, "installs": s.installs, "mods": 0, "builds": [], "latest": latest })
    }

    fn version_view(s: &State, id: &str) -> Value {
        let (_, number, index, status) = &s.versions[id];
        serde_json::json!({ "id": id, "number": number, "version": index["version"], "changes": index.get("changes"), "status": status,
            "size": Self::files_of(index).iter().map(|f| f.2).sum::<u64>(), "published": null,
            "checks": { "state": "done", "full": true, "ok": true, "errors": [], "warnings": ["beta: references networking"], "notes": [],
                "summary": { "errors": 0, "warnings": 1, "notes": 0 } } })
    }

    fn plan(s: &mut State, files: &[(String, String, u64)]) -> (Vec<Value>, Vec<String>) {
        let (mut uploads, mut have) = (Vec::new(), Vec::new());
        for (role, sha, size) in files {
            if s.files.contains_key(&format!("{role}:{sha}")) {
                have.push(sha.clone());
                continue;
            }
            s.seq += 1;
            let id = format!("upl_{}", s.seq);
            s.uploads.insert(id.clone(), (role.clone(), sha.clone(), *size, None));
            uploads.push(serde_json::json!({ "id": id, "sha256": sha, "role": role, "size": size,
                "url": format!("https://up.crucible.test/up/{id}?X-Amz-Signature=abc"), "headers": { "content-type": "application/octet-stream" } }));
        }
        (uploads, have)
    }

    fn finish(s: &mut State) {
        let ready: Vec<String> = s.versions.iter()
            .filter(|(_, v)| v.3 == "uploading" && Self::files_of(&v.2).iter().all(|(r, sha, _)| s.files.contains_key(&format!("{r}:{sha}"))))
            .map(|(k, _)| k.clone()).collect();
        for vid in ready {
            let pack = s.versions[&vid].0.clone();
            s.versions.get_mut(&vid).unwrap().3 = "ready".into();
            s.packs.get_mut(&pack).unwrap().3 = Some(vid);
        }
    }

    fn add_version(s: &mut State, pack: &str, index: Value) -> (String, Vec<Value>, Vec<String>) {
        s.seq += 1;
        let vid = format!("pv{}x", s.seq).replace("pv", "pv_");
        let number = s.versions.values().filter(|v| v.0 == pack).count() as u64 + 1;
        let files = Self::files_of(&index);
        s.versions.insert(vid.clone(), (pack.into(), number, index, "uploading".into()));
        let (uploads, have) = Self::plan(s, &files);
        for u in &uploads { s.upload_packs.insert(u["id"].as_str().unwrap().into(), pack.into()); }
        Self::finish(s);
        (vid, uploads, have)
    }

    fn served(&self, s: &State, vid: &str) -> Vec<u8> {
        let (pack, number, index, _) = &s.versions[vid];
        let (code, slug, _, _) = &s.packs[pack];
        let mut out = index.clone();
        out["crucible"] = serde_json::json!({ "pack": pack, "version": vid, "slug": slug, "code": show_code(code), "number": number });
        let cdn = if s.foreign_url { "https://evil.example" } else { CDN_BASE };
        for m in out["mods"].as_array_mut().unwrap() {
            let sha = m["file"]["sha256"].as_str().unwrap().to_string();
            m["file"]["url"] = format!("{cdn}/f/{sha}.zip").into();
        }
        if let Some(l) = out.get_mut("layer").and_then(|l| l.get_mut("file")) {
            let sha = l["sha256"].as_str().unwrap().to_string();
            l["url"] = format!("{cdn}/l/{sha}.zip").into();
        }
        for o in out.get_mut("overrides").and_then(Value::as_array_mut).map(|v| v.iter_mut().collect::<Vec<_>>()).unwrap_or_default() {
            let sha = o["sha256"].as_str().unwrap().to_string();
            o["url"] = format!("{cdn}/b/{sha}").into();
        }
        self.signer.envelope(out.to_string().as_bytes()).into_bytes()
    }

    fn handle(&self, req: WireRequest) -> Result<Response> {
        let path = req.url.path_and_query.split('?').next().unwrap().to_string();
        // a search is logged with its words (which mod was looked up)
        let logged = if path.ends_with("/search") { req.url.path_and_query.as_str() } else { path.as_str() };
        self.requests.lock().unwrap().push(format!("{} {}{}", req.method.as_str(), req.url.host, logged));
        let authed = req.headers.iter().any(|(k, v)| k.eq_ignore_ascii_case("authorization") && v == &format!("Bearer {KEY}"));
        let mut s = self.s.lock().unwrap();
        let host = req.url.host.as_str();
        let body = body_bytes(req.body);
        let jbody: Value = serde_json::from_slice(&body).unwrap_or(Value::Null);
        if host == "up.crucible.test" {
            let id = path.trim_start_matches("/up/").to_string();
            let u = s.uploads.get_mut(&id).expect("upload");
            match &mut u.3 {
                Some(have) if req.url.path_and_query.contains("partNumber=") => have.extend(body),
                staged => *staged = Some(body),
            }
            s.puts.push(id);
            return Ok(Response { status: 200, headers: vec![("ETag".into(), "\"e\"".into())], body: Vec::new() });
        }
        if host == "cdn.crucible.test" {
            if let Some(vid) = path.strip_prefix("/m/").and_then(|p| p.strip_suffix(".json")) {
                return match s.versions.get(vid) {
                    Some(v) if v.3 == "ready" => Ok(Response { status: 200, headers: vec![], body: self.served(&s, vid) }),
                    _ => Ok(Response { status: 404, headers: vec![], body: Vec::new() }),
                };
            }
            let (role, sha) = if let Some(x) = path.strip_prefix("/f/") { ("mod", x.trim_end_matches(".zip")) }
                else if let Some(x) = path.strip_prefix("/l/") { ("layer", x.trim_end_matches(".zip")) }
                else { ("blob", path.trim_start_matches("/b/")) };
            let mut bytes = s.files.get(&format!("{role}:{sha}")).cloned().unwrap_or_default();
            if bytes.is_empty() {
                return Ok(Response { status: 404, headers: vec![], body: Vec::new() });
            }
            if s.tamper.as_deref() == Some(sha) {
                let n = bytes.len() / 2;
                bytes[n] ^= 0xff;
            }
            return Ok(Response { status: 200, headers: vec![], body: bytes });
        }
        assert_eq!(host, "api.crucible.test", "a host outside the fake");
        let p = path.strip_prefix("/kiln/crucible/api/v1").unwrap().to_string();
        let anonymous = p.starts_with("/anonymous/");
        let p = p.strip_prefix("/anonymous").unwrap_or(&p);
        let parts: Vec<&str> = p.trim_start_matches('/').split('/').collect();
        if let Some(status) = s.fail.get(p).copied() {
            return json(status, serde_json::json!({ "error": "unavailable", "message": "Down for a moment." }));
        }
        let owner_key =req.headers.iter().find(|(k, _)| k.eq_ignore_ascii_case("authorization")).and_then(|(_, v)| v.strip_prefix("CrucibleOwner "));
        if anonymous {
            let pack = match parts.as_slice() {
                ["packs", id, ..] => Some(*id),
                ["versions", vid, ..] => s.versions.get(*vid).map(|v| v.0.as_str()),
                ["uploads", id, ..] => s.upload_packs.get(*id).map(String::as_str),
                _ => None,
            };
            let ok = if parts.as_slice() == ["quickshare"] { owner_key.is_some_and(|k| k.len() == 64) }
                else { pack.and_then(|id| s.anonymous_keys.get(id)).map(String::as_str) == owner_key && owner_key.is_some() };
            if !ok { return json(403, serde_json::json!({ "error": "refused", "message": "Wrong owner key." })); }
        }
        let need_auth = matches!((req.method, parts.as_slice()), (Method::Post, ["quickshare"]) | (Method::Post, ["packs"]) | (Method::Post, ["packs", _, "versions"]) | (Method::Post, ["uploads", ..])
            | (Method::Put, _) | (Method::Patch, _));
        if need_auth && (!authed || s.reject_sessions) && !anonymous {
            return json(401, serde_json::json!({ "error": "signed-out", "message": "Sign in with Discord first." }));
        }
        if let Some(message) = s.over_limit && matches!((req.method, parts.as_slice()), (Method::Post, ["quickshare"] | ["packs"] | ["packs", _, "versions"])) {
            return json(422, serde_json::json!({ "error": "bad-index", "message": format!("The pack index has problems: {message}"), "problems": [message] }));
        }
        if matches!(parts.as_slice(), ["uploads", _, "complete"]) && let Some((status, error)) = s.completes.pop_front() {
            return match (status, error) {
                (0, _) => Err(crate::net::network_error(&req.url).with_detail(serde_json::json!({ "timeout": true }))),
                (_, "") => Ok(Response { status, headers: vec![], body: b"<html>gateway</html>".to_vec() }),
                _ => json(status, serde_json::json!({ "error": error, "message": "Said by the service." })),
            };
        }
        match (req.method, parts.as_slice()) {
            (Method::Post, ["quickshare"]) | (Method::Post, ["packs"]) => {
                s.seq += 1;
                let id = format!("pck_{}", s.seq);
                let code = format!("H7QK3MZ{}", &CODE_ALPHABET[s.packs.len()..s.packs.len() + 1]);
                s.packs.insert(id.clone(), (code, "ember-run".into(), jbody["title"].as_str().unwrap_or("x").into(), None));
                if anonymous { s.anonymous_keys.insert(id.clone(), owner_key.unwrap().into()); }
                let (vid, uploads, have) = Self::add_version(&mut s, &id, jbody["index"].clone());
                json(201, serde_json::json!({ "pack": Self::pack_view(&s, &id), "version": Self::version_view(&s, &vid), "uploads": uploads, "have": have }))
            }
            (Method::Post, ["packs", id, "versions"]) if s.gone.contains(*id) => {
                json(410, serde_json::json!({ "error": "gone", "message": "This pack is no longer on Crucible." }))
            }
            (Method::Post, ["packs", id, "versions"]) => {
                let (vid, uploads, have) = Self::add_version(&mut s, id, jbody["index"].clone());
                json(201, serde_json::json!({ "version": Self::version_view(&s, &vid), "uploads": uploads, "have": have }))
            }
            (Method::Post, ["uploads", id, "complete"]) => {
                let (role, sha, size, staged) = s.uploads.get(*id).cloned().expect("upload");
                let staged = staged.expect("PUT before complete");
                if staged.len() as u64 != size || crate::hash::sha256_hex(&staged) != sha {
                    return json(422, serde_json::json!({ "error": "bad-file", "message": "The uploaded file does not match." }));
                }
                s.files.insert(format!("{role}:{sha}"), staged);
                Self::finish(&mut s);
                json(200, serde_json::json!({ "ok": true }))
            }
            (Method::Get, ["codes", code]) => {
                let c = parse_code(code).unwrap_or_default();
                let Some(id) = s.packs.iter().find(|(_, p)| p.0 == c).map(|(k, _)| k.clone()) else {
                    return json(404, serde_json::json!({ "error": "not-found", "message": "We couldn't find that code. Codes look like H7QK-3MZP." }));
                };
                let latest = s.packs[&id].3.clone();
                let up = s.versions.iter().filter(|(_, v)| v.0 == id && v.3 == "uploading").map(|(k, _)| k.clone()).last();
                json(200, serde_json::json!({ "pack": Self::pack_view(&s, &id), "version": latest.map(|v| Self::version_view(&s, &v)),
                    "uploading": up.map(|v| serde_json::json!({ "version": v, "progress": 0.5 })) }))
            }
            (Method::Get, ["versions", vid]) => {
                let pack = s.versions[*vid].0.clone();
                json(200, serde_json::json!({ "version": Self::version_view(&s, vid), "pack": Self::pack_view(&s, &pack) }))
            }
            // a pack by its id or its name (slug), as Crucible's GET /packs/:idOrSlug
            (Method::Get, ["packs", id]) => match s.packs.iter().find(|(k, p)| k.as_str() == *id || p.1 == *id).map(|(k, _)| k.clone()) {
                Some(k) => json(200, serde_json::json!({ "pack": Self::pack_view(&s, &k) })),
                None => json(404, serde_json::json!({ "error": "not-found", "message": "This pack is not on Crucible." })),
            },
            (Method::Get, ["packs", id, "head"]) => {
                let latest = s.packs[*id].3.clone();
                json(200, serde_json::json!({ "pack": id, "title": "x", "version": latest.map(|v| Self::version_view(&s, &v)) }))
            }
            // public packs whose title or latest index names the words (Crucible's FTS over titles and mod names)
            (Method::Get, ["search"]) => {
                if s.limit_search {
                    return json(429, serde_json::json!({ "error": "rate-limited", "message": "Slow down." }));
                }
                let q = req.url.path_and_query.split_once("?q=").map(|(_, q)| q.split('&').next().unwrap_or("").replace("%20", " ").to_lowercase()).unwrap_or_default();
                let hits: Vec<Value> = s.packs.iter().filter(|(id, p)| s.public.contains(*id) && p.3.is_some()).filter(|(_, p)| {
                    let ix = &s.versions[p.3.as_ref().unwrap()].2;
                    let names: Vec<String> = ix["mods"].as_array().into_iter().flatten()
                        .flat_map(|m| [m["id"].as_str().unwrap_or("").to_lowercase(), m["name"].as_str().unwrap_or("").to_lowercase()]).collect();
                    q.split(' ').filter(|w| !w.is_empty()).all(|w| p.2.to_lowercase().contains(w) || names.iter().any(|n| n.contains(w)))
                }).map(|(id, _)| Self::pack_view(&s, id)).collect();
                json(200, serde_json::json!({ "packs": hits, "page": 1, "more": false }))
            }
            (Method::Post, ["versions", vid, "uploads"]) if anonymous => {
                let pack = s.versions[*vid].0.clone();
                let files = Self::files_of(&s.versions[*vid].2);
                let (uploads, have) = Self::plan(&mut s, &files);
                for u in &uploads { s.upload_packs.insert(u["id"].as_str().unwrap().into(), pack.clone()); }
                json(200, serde_json::json!({ "uploads": uploads, "have": have }))
            }
            (Method::Post, ["uploads"]) => {
                let files: Vec<(String, String, u64)> = jbody["files"].as_array().into_iter().flatten()
                    .map(|f| (f["role"].as_str().unwrap().to_string(), f["sha256"].as_str().unwrap().to_string(), f["size"].as_u64().unwrap_or(0))).collect();
                let (uploads, have) = Self::plan(&mut s, &files);
                json(200, serde_json::json!({ "uploads": uploads, "have": have }))
            }
            (Method::Put, ["versions", vid, "credits"]) => {
                if s.fail_credits > 0 {
                    s.fail_credits -= 1;
                    return json(503, serde_json::json!({ "error": "unavailable", "message": "try again" }));
                }
                s.credits.insert(vid.to_string(), jbody["credits"].clone());
                json(200, serde_json::json!({ "version": Self::version_view(&s, vid), "complete": true }))
            }
            (Method::Patch, ["packs", id]) => {
                s.patches.push(jbody.clone());
                if jbody["visibility"] == "public" {
                    let latest = s.packs[*id].3.clone();
                    let credited = latest.as_ref().and_then(|v| s.credits.get(v)).and_then(Value::as_array).map(|a| a.len()).unwrap_or(0);
                    let mods = latest.as_ref().map(|v| s.versions[v].2["mods"].as_array().map(|a| a.len()).unwrap_or(0)).unwrap_or(usize::MAX);
                    if credited < mods || jbody["summary"].as_str().unwrap_or("").len() < 10 {
                        return json(409, serde_json::json!({ "error": "not-ready", "message": "Before going public: every mod needs a credit.", "needs": ["every mod needs a credit (author and an https link to where it comes from)"] }));
                    }
                    s.public.insert(id.to_string());
                } else if jbody["visibility"] == "link" {
                    s.public.remove(*id);
                }
                json(200, serde_json::json!({ "pack": Self::pack_view(&s, id) }))
            }
            (Method::Post, ["versions", _, "installed"]) => {
                s.installs += 1;
                json(200, serde_json::json!({ "ok": true }))
            }
            other => panic!("the fake has no {other:?}"),
        }
    }

    fn sent(&self) -> Vec<String> {
        self.requests.lock().unwrap().clone()
    }
}

impl Transport for Fake {
    fn exchange(&self, req: WireRequest) -> Result<Response> {
        self.handle(req)
    }
    fn download(&self, req: WireRequest, sink: &mut dyn std::io::Write) -> Result<Response> {
        let max = req.max_response;
        let r = self.handle(req)?;
        if r.status == 200 {
            if r.body.len() as u64 > max {
                return Err(Error::new(ErrorCode::Refused, "too large"));
            }
            if let Some((wait, rate)) = *self.net.lock().unwrap() {
                std::thread::sleep(wait + std::time::Duration::from_secs_f64(r.body.len() as f64 / rate.max(1) as f64));
            }
            sink.write_all(&r.body)?;
        }
        Ok(Response { body: Vec::new(), ..r })
    }
}

fn endpoints(key: &PublicKey) -> Endpoints {
    Endpoints { api: API_BASE.into(), cdn: CDN_BASE.into(), upload_hosts: vec!["up.crucible.test".into()], keys: vec![key.clone()], rewrites: vec![], dev: true }
}

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}
fn tmp(tag: &str) -> Tmp {
    let p = std::env::temp_dir().join(format!("km-crucible-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p.canonicalize().unwrap())
}

fn kiln_mod(root: &Path, id: &str, version: &str) -> PathBuf {
    let d = root.join(format!("src/{id}-{version}"));
    std::fs::create_dir_all(&d).unwrap();
    std::fs::write(d.join("kiln.mod.json"), format!(r#"{{ "id": "{id}", "version": "{version}", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "both" }}"#)).unwrap();
    std::fs::write(d.join("M.dll"), format!("{id} {version} {}", "x".repeat(2000))).unwrap();
    d
}

fn add_mods(dirs: &DataDirs, pid: &str, src: &Path, ids: &[&str]) {
    let paths: Vec<PathBuf> = ids.iter().map(|id| kiln_mod(src, id, "1.0.0")).collect();
    let r = crate::library::import(dirs, &paths, &mut NoProgress).unwrap();
    let mut p = crate::profile::get(dirs, pid).unwrap();
    for lr in r.imported.iter().chain(&r.existing) {
        p.mods.kiln.push(crate::profile::ProfileMod { id: lr.id.clone(), version: lr.version.clone(), hash: lr.hash.clone(), enabled: true });
    }
    crate::profile::save(dirs, &p).unwrap();
}

fn creator(t: &Tmp) -> (DataDirs, String) {
    let dirs = DataDirs::at(t.0.join("creator"));
    let p = crate::profile::create(&dirs, "Ember run", None).unwrap();
    add_mods(&dirs, &p.id, &t.0, &["alpha", "beta"]);
    (dirs, p.id)
}

/// A pack's `kiln` range is read as a mod's is, by this Kiln too: a range without a beta or dev build takes those of its
/// release.
#[test]
fn a_packs_kiln_range_takes_the_betas_of_its_release() {
    let own = crate::semver::SemVersion::parse(crate::version()).unwrap().release().to_string();
    let fit = |range: Option<&str>| {
        let mut index = serde_json::json!({"format": 2, "kind": "pack", "id": "night", "name": "Night", "version": "1.0.0", "mods": []});
        if let Some(range) = range {
            index["kiln"] = range.into();
        }
        kiln_fit(&serde_json::from_value(index).unwrap())
    };
    assert_eq!(fit(Some(&format!(">={own}"))), KilnFit { needs: Some(format!(">={own}")), ok: true }, "this is Kiln {}", crate::version());
    assert!(fit(None).ok && fit(Some(crate::version())).ok && !fit(Some(">=999")).ok && !fit(Some("<0.1")).ok);
    for (range, kiln, ok) in [
        (">=1.0", "1.0.0-beta.1", true),
        ("^1", "1.0.0-beta.1", true),
        (">=1.0.0-beta.1", "1.0.0", true),
        (">=1.0.0-beta.2", "1.0.0-beta.1", false),
        (">=1.0", "0.2.0-dev.33.28", false),
        ("<1.0", "1.0.0-beta.1", false),
    ] {
        assert_eq!(kiln_takes(range, kiln), ok, "{range} on {kiln}");
    }
}

/// A multipart upload whose parts do not cover the file once each (a part 0, a gap, a part twice, one past the end, no
/// part size, no parts) is refused before anything is sent: Crucible's numbers are not trusted to make the offsets.
#[test]
fn an_upload_plan_that_does_not_cover_the_file_sends_nothing() {
    let t = tmp("plan");
    std::fs::create_dir_all(&t.0).unwrap();
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let c = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    let path = t.0.join("f.bin");
    let data = vec![7u8; 25];
    std::fs::write(&path, &data).unwrap();
    let sha = crate::hash::sha256_hex(&data);
    fake.s.lock().unwrap().uploads.insert("u1".into(), ("mod".into(), sha.clone(), 25, None));
    for (part_size, numbers) in [(10, vec![0, 1, 2]), (10, vec![1, 3]), (10, vec![1, 2, 2, 3]), (10, vec![1, 2, 3, 4]), (0, vec![1]), (10, vec![])] {
        let u = Upload { id: "u1".into(), sha256: sha.clone(), size: 25, multipart: true, part_size,
            parts: numbers.iter().map(|&n| UploadPart { part_number: n, url: "https://up.crucible.test/up/u1".into() }).collect(), ..Default::default() };
        let got = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| c.upload(&u, &path, &mut Sending::new(&mut NoProgress, 25, "canceled"))));
        assert!(matches!(got, Ok(Err(_))), "{part_size} {numbers:?}: refused, not sent or a panic");
        assert!(fake.s.lock().unwrap().puts.is_empty(), "{part_size} {numbers:?}: nothing sent");
    }
}

/// One file of 25 bytes sent to the fake (in three parts, or whole), then the /complete answers of `script` before the
/// fake's own: the outcome, how often /complete was asked, and what the task said.
fn finish_after(tag: &str, script: &[(u16, &'static str)], in_parts: bool, finish: (Duration, Duration), stop_at: Option<&'static str>) -> (Result<()>, usize, Vec<String>) {
    struct Said { lines: Vec<String>, stop_at: Option<&'static str> }
    impl Progress for Said {
        fn report(&mut self, _: Option<f32>, message: &str) { self.lines.push(message.into()); }
        fn canceled(&self) -> bool { self.stop_at.is_some_and(|m| self.lines.iter().any(|l| l == m)) }
    }
    let t = tmp(tag);
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let mut c = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    assert_eq!(c.finish, (Duration::from_secs(10), Duration::from_secs(600)));
    c.finish = finish;
    let path = t.0.join("f.bin");
    let data: Vec<u8> = (0..25).collect();
    std::fs::write(&path, &data).unwrap();
    let sha256 = crate::hash::sha256_hex(&data);
    {
        let mut s = fake.s.lock().unwrap();
        s.uploads.insert("u1".into(), ("mod".into(), sha256.clone(), 25, None));
        s.completes = script.iter().copied().collect();
    }
    let u = Upload { id: "u1".into(), sha256, size: 25, multipart: in_parts, part_size: 10, url: Some("https://up.crucible.test/up/u1".into()),
        parts: (1..=3).map(|n| UploadPart { part_number: n, url: format!("https://up.crucible.test/up/u1?partNumber={n}") }).collect(), ..Default::default() };
    let mut said = Said { lines: Vec::new(), stop_at };
    let got = c.upload(&u, &path, &mut Sending::new(&mut said, 25, "canceled: share again"));
    let asked = fake.sent().iter().filter(|r| r.ends_with("/uploads/u1/complete")).count();
    (got, asked, said.lines)
}

const SOON: (Duration, Duration) = (Duration::from_millis(5), Duration::from_secs(20));

#[test]
fn a_large_file_the_service_still_checks_is_asked_about_again() {
    let (got, asked, said) = finish_after("again", &[(0, ""), (504, ""), (502, ""), (409, "incomplete")], true, SOON, None);
    got.unwrap();
    assert_eq!(asked, 5);
    assert_eq!(said.iter().filter(|l| *l == CHECKING).count(), 5, "{said:?}");
    assert_eq!(said[..3], ["uploading 0 B of 25 B", "uploading 10 B of 25 B", "uploading 20 B of 25 B"]);
}

#[test]
fn a_file_the_service_finishes_alone_counts_as_sent() {
    for answer in [(202, "verifying"), (204, "")] {
        let (got, asked, _) = finish_after("accepted", &[answer], true, SOON, None);
        got.unwrap();
        assert_eq!(asked, 1);
    }
}

#[test]
fn any_other_refusal_of_a_finished_upload_is_an_error_at_once() {
    for (answer, in_parts, code) in [((409, "uploading"), true, ErrorCode::Busy), ((409, "conflict"), true, ErrorCode::Network), ((410, "expired"), true, ErrorCode::Refused),
        ((422, "bad-file"), true, ErrorCode::InvalidArgument), ((500, ""), true, ErrorCode::Network), ((504, ""), false, ErrorCode::Network), ((0, ""), false, ErrorCode::Network)] {
        let (got, asked, _) = finish_after("refused", &[answer], in_parts, SOON, None);
        assert_eq!((got.unwrap_err().code, asked), (code, 1), "{answer:?}");
    }
}

#[test]
fn a_share_is_canceled_while_the_service_checks_a_file() {
    let started = Instant::now();
    let (got, asked, _) = finish_after("cancel", &[(409, "incomplete"); 9], true, (Duration::from_secs(60), Duration::from_secs(600)), Some(CHECKING));
    let e = got.unwrap_err();
    assert_eq!((e.code, e.message.as_str(), asked), (ErrorCode::Canceled, "canceled: share again", 1), "asked once, then not waited a minute for");
    // and in the middle of a wait
    struct Later(Instant);
    impl Progress for Later {
        fn report(&mut self, _: Option<f32>, _: &str) {}
        fn canceled(&self) -> bool { self.0.elapsed() > Duration::from_millis(300) }
    }
    let e = Sending::new(&mut Later(Instant::now()), 1, "canceled").wait(Duration::from_secs(60)).unwrap_err();
    assert_eq!(e.code, ErrorCode::Canceled);
    assert!(started.elapsed() < Duration::from_secs(20));
}

#[test]
fn a_file_never_confirmed_ends_with_what_to_do() {
    let (got, asked, _) = finish_after("never", &[(409, "incomplete"); 200], true, (Duration::from_millis(10), Duration::from_millis(60)), None);
    let e = got.unwrap_err();
    assert_eq!(e.code, ErrorCode::Busy);
    assert_eq!(e.detail.unwrap()["uploadUnconfirmed"], true);
    assert!(e.message.contains("Try again") && e.message.contains("only the files it still lacks"), "{}", e.message);
    assert!((2..=7).contains(&asked), "{asked}");
}

#[test]
fn a_pack_over_the_services_size_is_said_before_anything_is_sent() {
    let t = tmp("size");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    let c = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    let req = ShareRequest { profile: pid.clone(), ..Default::default() };
    let limit = |e: Error| { let d = e.detail.clone().unwrap(); (e.code, d["shareLimit"].as_str().unwrap().to_string(), d["bytes"].as_u64().unwrap(), d["limitBytes"].as_u64().unwrap()) };
    fake.s.lock().unwrap().over_limit = Some("the pack is 3221225472 bytes, over the 2147483648-byte limit");
    let e = share(&a, &c, &req, None, &mut NoProgress).unwrap_err();
    assert!(e.message.contains("3.0 GB") && e.message.contains("2.0 GB") && e.message.contains("Save it as a file"), "{}", e.message);
    assert_eq!(limit(e), (ErrorCode::Refused, "pack".into(), 3 << 30, 2 << 30));
    // the next version of a shared pack: refused the same way, and never tried as a new pack
    fake.s.lock().unwrap().over_limit = None;
    share(&a, &c, &req, None, &mut NoProgress).unwrap();
    let puts = fake.s.lock().unwrap().puts.len();
    add_mods(&a, &pid, &t.0, &["gamma"]);
    fake.s.lock().unwrap().over_limit = Some("mods[2]: 805306368 bytes is over the 536870912-byte limit per file");
    let before = fake.sent().len();
    let e = share(&a, &c, &req, None, &mut NoProgress).unwrap_err();
    assert_eq!(limit(e), (ErrorCode::Refused, "file".into(), 768 << 20, 512 << 20));
    assert_eq!((fake.sent().len() - before, fake.s.lock().unwrap().puts.len()), (1, puts));

    let request = format!("/packs/{}/versions", shared(&a, &pid).unwrap().unwrap().pack.id);
    fake.s.lock().unwrap().fail.insert(request, 413);
    let before = fake.sent().len();
    assert!(is_over_limit(&share(&a, &c, &req, None, &mut NoProgress).unwrap_err()));
    assert_eq!(fake.sent().len() - before, 1, "no new pack on a proxy size refusal");

    // without an account
    let index = |sizes: &[u64]| {
        let ix = &shared(&a, &pid).unwrap().unwrap();
        let mut index = shared_all(&a).profiles[&ix.profile].index.clone();
        let one = index.mods[0].clone();
        index.mods = sizes.iter().map(|n| { let mut m = one.clone(); m.file.as_mut().unwrap().size = *n; m }).collect();
        ShareFiles { index, paths: BTreeMap::new(), total: sizes.iter().sum() }
    };
    anonymous_size(&index(&[256 << 20, 256 << 20]), false).unwrap();
    for sizes in [&[(256 << 20) + 1][..], &[200 << 20; 3][..]] {
        let e = anonymous_size(&index(sizes), false).unwrap_err();
        assert_eq!(e.detail.as_ref().unwrap()["fileLimitBytes"], 256 << 20);
        assert_eq!(limit(e).1, "signIn");
        assert_eq!(limit(anonymous_size(&index(sizes), true).unwrap_err()).1, "link");
    }
}

#[test]
fn share_receive_update_and_undo() {
    let t = tmp("flow");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    let ca = Crucible::new(&ep, &fake, "0.2.0-dev").with_session(Some(KEY.into()));
    let r1 = share(&a, &ca, &ShareRequest { profile: pid.clone(), ..Default::default() }, None, &mut NoProgress).unwrap();
    assert_eq!(r1.files, 2);
    assert!(r1.uploaded > 0 && r1.skipped == 0, "{r1:?}");
    assert_eq!(r1.version.status, "ready");
    assert_eq!(r1.pack.code, "H7QK-3MZ2");
    assert_eq!(fake.s.lock().unwrap().puts.len(), 2);
    assert_eq!(shared(&a, &pid).unwrap().unwrap().changed, None);

    // a friend: no sign-in, the code as typed
    let b = DataDirs::at(t.0.join("friend"));
    let cb = Crucible::new(&ep, &fake, "0.2.0-dev");
    let (p, uploading) = preview(&b, &cb, "h7qk 3mz2", None).unwrap();
    assert!(uploading.is_none());
    assert_eq!((p.missing.len(), p.present.len()), (2, 0));
    assert!(p.download > 0 && p.download == p.size, "{} {}", p.download, p.size);
    assert!(p.kiln.ok && p.game.fits && !p.trusted && p.instance.is_none());
    assert_eq!(p.pack.owner.as_ref().unwrap().name, "Emberfox");
    let before = fake.sent().len();
    let e = install(&b, &cb, None, &InstallRequest { target: p.version.id.clone(), consent: false, ..Default::default() }, None, false, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::ConsentRequired);
    assert_eq!(fake.sent().len(), before, "nothing fetched without consent");
    let ir = install(&b, &cb, None, &InstallRequest { target: p.version.id.clone(), consent: true, trust_always: true, ..Default::default() }, p.pack.owner.as_ref(), true, &mut NoProgress).unwrap();
    assert_eq!(ir.instance.crucible.as_ref().unwrap().pack.as_deref(), Some(r1.pack.id.as_str()));
    assert_eq!(ir.profile.mods.kiln.iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), ["alpha", "beta"]);
    assert!(ir.downloaded > 0);
    assert_eq!(fake.s.lock().unwrap().installs, 1);
    assert_eq!(trusted(&b).iter().map(|t| t.id.as_str()).collect::<Vec<_>>(), [OWNER]);
    let pid_b = ir.profile.id.clone();
    // the same pack again: nothing left to download, the instance is named
    let (p2, _) = preview(&b, &cb, &r1.pack.url, None).unwrap();
    assert_eq!((p2.missing.len(), p2.download), (0, 0));
    assert_eq!(p2.instance.as_deref(), Some(pid_b.as_str()));
    assert!(p2.trusted);

    // the creator adds a mod: "Pack changed", then the link's next version uploads only the new file
    add_mods(&a, &pid, &t.0, &["gamma"]);
    assert_eq!(shared(&a, &pid).unwrap().unwrap().changed.unwrap().added, ["gamma"]);
    let puts = fake.s.lock().unwrap().puts.len();
    let r2 = share(&a, &ca, &ShareRequest { profile: pid.clone(), ..Default::default() }, None, &mut NoProgress).unwrap();
    assert_eq!((r2.pack.id.as_str(), r2.pack.code.as_str()), (r1.pack.id.as_str(), r1.pack.code.as_str()), "same link");
    assert_eq!(r2.version.number, 2);
    assert_eq!(fake.s.lock().unwrap().puts.len(), puts + 1, "only gamma went up");
    assert!(r2.skipped > 0);
    assert_eq!(shared(&a, &pid).unwrap().unwrap().changed, None);

    // the friend sees the update, plans it, takes it, undoes it
    let ups = updates(&b, &cb).unwrap();
    assert_eq!(ups.len(), 1);
    assert_eq!(ups[0].to.version_id, r2.version.id);
    assert_eq!(ups[0].by.as_deref(), Some("Emberfox"));
    assert_eq!(ups[0].counts, Some(UpdateCounts { added: 1, updated: 0, removed: 0 }));
    let plan = update_plan(&b, &cb, &pid_b, &mut NoProgress).unwrap();
    assert_eq!(plan.plan.mods.added.iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), ["gamma"]);
    let done = update(&b, &cb, &UpdateRequest { profile: pid_b.clone(), version_id: plan.version_id.clone(), consent: true, ..Default::default() }, &mut NoProgress).unwrap();
    assert_eq!(done.instance.version, "1.0.1");
    assert!(done.profile.mods.kiln.iter().any(|m| m.id == "gamma"));
    assert!(updates(&b, &cb).unwrap().is_empty());
    let back = pack::undo(&b, &pid_b).unwrap();
    assert!(!back.mods.kiln.iter().any(|m| m.id == "gamma"));
}

#[test]
fn a_game_client_downloads_no_server_only_mod() {
    let t = tmp("serveronly");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    add_mods(&a, &pid, &t.0, &["srv"]);
    let ca = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    let shared = share(&a, &ca, &ShareRequest { profile: pid, ..Default::default() }, None, &mut NoProgress).unwrap();
    assert_eq!(shared.files, 3, "Crucible holds the whole pack");
    // the creator marked srv for servers only (Pack Studio's sides): the signed index says so
    {
        let mut s = fake.s.lock().unwrap();
        let ix = &mut s.versions.get_mut(&shared.version.id).unwrap().2;
        for m in ix["mods"].as_array_mut().unwrap() {
            if m["id"] == "srv" {
                m["env"] = serde_json::json!({ "client": "unsupported", "server": "required" });
            }
        }
    }

    let b = DataDirs::at(t.0.join("friend"));
    let cb = Crucible::new(&ep, &fake, "0");
    let (pv, _) = preview(&b, &cb, &shared.pack.code, None).unwrap();
    let srv = pv.index.mods.iter().find(|m| m.id == "srv").unwrap();
    assert_eq!(srv.env().client, pack::Need::Unsupported);
    let srv_sha = srv.file.as_ref().unwrap().sha256.clone();
    assert!(!pv.missing.iter().chain(&pv.present).any(|m| m.id == "srv"), "the preview counts what this PC installs");
    let alpha = pv.index.mods.iter().find(|m| m.id == "alpha").unwrap().file.as_ref().unwrap().size;
    assert!(pv.download < alpha * 2 + srv.file.as_ref().unwrap().size, "the download leaves the server's mod out: {}", pv.download);
    let ir = install(&b, &cb, None, &InstallRequest { target: pv.version.id.clone(), consent: true, ..Default::default() }, None, false, &mut NoProgress).unwrap();
    assert_eq!(ir.profile.mods.kiln.iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), ["alpha", "beta"]);
    assert!(!fake.sent().iter().any(|r| r.contains(&srv_sha)), "the server's mod was not downloaded");
    // an update plan from the same (client) pack reads it too
    assert!(update_plan(&b, &cb, &ir.profile.id, &mut NoProgress).is_ok());
}

/// The same pack installed again by its code after one of its mods changed in its Library folder (0.2.0-dev.31.8: a
/// player's "the library did not take native lootrarityleveler"): the install puts the mod's original files back.
#[test]
fn a_pack_installs_again_by_code_over_a_mod_changed_in_the_library() {
    let t = tmp("changed-entry");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    let ca = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    let shared = share(&a, &ca, &ShareRequest { profile: pid, ..Default::default() }, None, &mut NoProgress).unwrap();
    let b = DataDirs::at(t.0.join("friend"));
    let cb = Crucible::new(&ep, &fake, "0");
    let (pv, _) = preview(&b, &cb, &shared.pack.code, None).unwrap();
    let req = InstallRequest { target: pv.version.id.clone(), consent: true, ..Default::default() };
    let first = install(&b, &cb, None, &req, None, false, &mut NoProgress).unwrap();
    let alpha = first.profile.mods.kiln.iter().find(|m| m.id == "alpha").unwrap();
    let lr = LibraryRef { kind: ModKind::Kiln, id: alpha.id.clone(), version: alpha.version.clone(), hash: alpha.hash.clone() };
    let entry = crate::library::path_of(&b, &lr).unwrap();
    let original = std::fs::read(entry.join("M.dll")).unwrap();
    std::fs::write(entry.join("M.dll"), b"changed in the Library").unwrap();

    let (pv, _) = preview(&b, &cb, &shared.pack.code, None).unwrap();
    let again = install(&b, &cb, None, &InstallRequest { target: pv.version.id.clone(), ..req }, None, false, &mut NoProgress)
        .unwrap_or_else(|e| panic!("{e:?}"));
    assert!(again.profile.mods.kiln.iter().any(|m| m.id == "alpha" && m.hash == lr.hash));
    assert_eq!(std::fs::read(entry.join("M.dll")).unwrap(), original, "the original files are back");
    assert_eq!(crate::hash::of_mod(ModKind::Kiln, &entry).unwrap(), lr.hash);
}

#[test]
fn signed_out_sharing_keeps_a_private_owner_key_and_updates_the_same_link() {
    let t = tmp("anonymous");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    let c = Crucible::new(&ep, &fake, "0");
    let req = ShareRequest { profile: pid.clone(), ..Default::default() };
    let first = share(&a, &c, &req, None, &mut NoProgress).unwrap();
    assert_eq!(first.pack.owner.as_ref().unwrap().id, "");
    let state = shared(&a, &pid).unwrap().unwrap();
    assert!(!state.requires_sign_in);
    let owner = ownership::load(&a, &ep.api, &pid).unwrap().unwrap();
    let visible = serde_json::to_string(&state).unwrap() + &serde_json::to_string(&first).unwrap();
    assert!(!visible.contains(&owner.key));
    #[cfg(unix)] {
        use std::os::unix::fs::PermissionsExt;
        assert_eq!(std::fs::metadata(ownership::path(&a, &ep.api, &pid)).unwrap().permissions().mode() & 0o777, 0o600);
    }
    let b = DataDirs::at(t.0.join("friend"));
    let (pv, _) = preview(&b, &c, &first.pack.code, None).unwrap();
    let installed = install(&b, &c, None, &InstallRequest { target: pv.version.id, consent: true, trust_always: true, ..Default::default() }, pv.pack.owner.as_ref(), false, &mut NoProgress).unwrap();
    assert_eq!(installed.profile.mods.kiln.len(), 2);
    assert!(trusted(&b).is_empty(), "anonymous authors have no account identity to trust permanently");
    add_mods(&a, &pid, &t.0, &["gamma"]);
    let second = share(&a, &c, &req, None, &mut NoProgress).unwrap();
    assert_eq!(second.pack.code, first.pack.code);
    assert_eq!(second.version.number, 2);
    // Simulate an interrupted upload: resume only that version's files, without creating version 3.
    let mut state = shared_all(&a);
    state.profiles.get_mut(&pid).unwrap().pending = true;
    shared_save(&a, &state).unwrap();
    assert_eq!(share(&a, &c, &req, None, &mut NoProgress).unwrap().version.number, 2);
    let mut wrong = owner;
    wrong.key = "f".repeat(64);
    ownership::save(&a, &ep.api, &pid, &wrong).unwrap();
    add_mods(&a, &pid, &t.0, &["delta"]);
    assert_eq!(share(&a, &c, &req, None, &mut NoProgress).unwrap_err().code, ErrorCode::Refused);
    std::fs::remove_file(ownership::path(&a, &ep.api, &pid)).unwrap();
    assert_eq!(share(&a, &c, &req, None, &mut NoProgress).unwrap_err().code, ErrorCode::Refused);
}

#[test]
fn expired_sessions_allow_new_unlisted_links_but_not_account_owned_updates() {
    let t = tmp("expired-session");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    let c = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    // Existing authenticated shares must not silently become anonymous when their session expires.
    let legacy = share(&a, &c, &ShareRequest { profile: pid.clone(), ..Default::default() }, None, &mut NoProgress).unwrap();
    assert!(shared(&a, &pid).unwrap().unwrap().requires_sign_in);
    fake.s.lock().unwrap().reject_sessions = true;
    add_mods(&a, &pid, &t.0, &["gamma"]);
    assert_eq!(share(&a, &c, &ShareRequest { profile: pid, ..Default::default() }, None, &mut NoProgress).unwrap_err().code, ErrorCode::AuthFailed);
    let fresh = crate::profile::create(&a, "New private link", None).unwrap();
    add_mods(&a, &fresh.id, &t.0, &["alpha"]);
    let link = share(&a, &c, &ShareRequest { profile: fresh.id.clone(), ..Default::default() }, None, &mut NoProgress).unwrap();
    assert_eq!(link.pack.owner.unwrap().id, "");
    assert!(!shared(&a, &fresh.id).unwrap().unwrap().requires_sign_in);
    assert_ne!(link.pack.code, legacy.pack.code);
}

#[test]
fn a_tampered_file_installs_nothing() {
    let t = tmp("tamper");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    let ca = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    let r = share(&a, &ca, &ShareRequest { profile: pid, ..Default::default() }, None, &mut NoProgress).unwrap();
    let b = DataDirs::at(t.0.join("friend"));
    let cb = Crucible::new(&ep, &fake, "0");
    let (p, _) = preview(&b, &cb, &r.pack.code, None).unwrap();
    let sha = p.index.mods[0].file.as_ref().unwrap().sha256.clone();
    fake.s.lock().unwrap().tamper = Some(sha);
    let e = install(&b, &cb, None, &InstallRequest { target: p.version.id.clone(), consent: true, ..Default::default() }, None, false, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::HashMismatch, "{e:?}");
    assert!(e.message.contains("didn't download correctly"), "{}", e.message);
    assert!(pack::instances(&b).unwrap().is_empty());
    assert!(crate::library::list(&b, None).unwrap().is_empty());
}

#[test]
fn files_on_another_host_and_other_keys_are_refused() {
    let t = tmp("hosts");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    let ca = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    let r = share(&a, &ca, &ShareRequest { profile: pid, ..Default::default() }, None, &mut NoProgress).unwrap();
    let b = DataDirs::at(t.0.join("friend"));
    // an index signed with a key this launcher does not have
    let other = Signer::new(9);
    let ep2 = endpoints(&other.key);
    let e = preview(&b, &Crucible::new(&ep2, &fake, "0"), &r.pack.code, None).unwrap_err();
    assert_eq!(e.code, ErrorCode::HashMismatch);
    // a signed index naming files elsewhere: refused before anything is fetched from there
    fake.s.lock().unwrap().foreign_url = true;
    let cb = Crucible::new(&ep, &fake, "0");
    let (p, _) = preview(&b, &cb, &r.pack.code, None).unwrap();
    let e = install(&b, &cb, None, &InstallRequest { target: p.version.id, consent: true, ..Default::default() }, None, false, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Refused, "{e:?}");
    assert!(!fake.sent().iter().any(|r| r.contains("evil.example")));
}

#[test]
fn unknown_codes_and_targets() {
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let t = tmp("codes");
    let b = DataDirs::at(t.0.join("friend"));
    let e = preview(&b, &Crucible::new(&ep, &fake, "0"), "ZZZZ-ZZZZ", None).unwrap_err();
    assert_eq!(e.code, ErrorCode::NotFound);
    assert_eq!(e.message, "We couldn't find that code. Codes look like H7QK-3MZP.");
    let e = preview(&b, &Crucible::new(&ep, &fake, "0"), "hello there", None).unwrap_err();
    assert_eq!(e.code, ErrorCode::NotFound);
}

#[test]
fn a_pack_name_that_reads_as_a_code_opens_the_pack() {
    let t = tmp("names");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    let ca = Crucible::new(&ep, &fake, "0.2.0-dev").with_session(Some(KEY.into()));
    let r = share(&a, &ca, &ShareRequest { profile: pid, ..Default::default() }, None, &mut NoProgress).unwrap();
    // the fake's packs are named ember-run: as a code, EMBE-RRUN, which no pack has. The code is asked first, then the name.
    let b = DataDirs::at(t.0.join("friend"));
    let cb = Crucible::new(&ep, &fake, "0.2.0-dev");
    for target in ["kiln://crucible/ember-run", "https://frostdev.io/kiln/crucible/ember-run", "ember-run", "kiln://crucible/pack/ember-run"] {
        let before = fake.sent().len();
        let (p, _) = preview(&b, &cb, target, None).unwrap();
        assert_eq!(p.pack.id, r.pack.id, "{target}");
        let asked = fake.sent()[before..].to_vec();
        assert!(asked.iter().any(|q| q.ends_with("/packs/ember-run")), "{target}: {asked:?}");
    }
    // a code in capitals is only ever a code; a name no pack has gets the code's answer
    for target in ["EMBE-RRUN", "kiln://crucible/EMBERRUN", "kiln://crucible/dark-mage", "dark-mage"] {
        let before = fake.sent().len();
        let e = preview(&b, &cb, target, None).unwrap_err();
        assert_eq!((e.code, e.message.as_str()), (ErrorCode::NotFound, "We couldn't find that code. Codes look like H7QK-3MZP."), "{target}");
        let packs = fake.sent()[before..].iter().filter(|q| q.contains("/packs/")).count();
        assert_eq!(packs, usize::from(target.contains("dark-mage")), "{target}");
    }
    assert_eq!(name_also("https://frostdev.io/kiln/crucible/ember-run?ref=x"), Some("ember-run".into()));
    assert_eq!(name_also("kiln://crucible/23456789"), Some("23456789".into()));
    for never in ["kiln://crucible/p/ember-run", "kiln://crucible/pack/ember-run", "kiln://crucible/EMBE-RRUN", "H7QK-3MZP", "ashen-frontier", "pv_abc123"] {
        assert_eq!(name_also(never), None, "{never}");
    }
}

/// The name fallback never hides a real error: a code lookup in trouble is the answer (no name is asked), and a name
/// lookup in trouble after the code's "not found" is shown, never as "We couldn't find that code".
#[test]
fn the_name_fallback_never_hides_a_service_in_trouble() {
    let t = tmp("names-down");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let b = DataDirs::at(t.0.join("friend"));
    let cb = Crucible::new(&ep, &fake, "0.2.0-dev");
    let trouble = (ErrorCode::Network, "Crucible is having trouble right now. Try again in a minute.");
    fake.s.lock().unwrap().fail.insert("/codes/EMBE-RRUN".into(), 503);
    let before = fake.sent().len();
    let e = preview(&b, &cb, "kiln://crucible/ember-run", None).unwrap_err();
    assert_eq!((e.code, e.message.as_str()), trouble);
    let asked = fake.sent()[before..].to_vec();
    assert!(asked.iter().any(|q| q.ends_with("/codes/EMBE-RRUN")) && !asked.iter().any(|q| q.contains("/packs/")), "{asked:?}");
    {
        let mut s = fake.s.lock().unwrap();
        s.fail.clear();
        s.fail.insert("/packs/ember-run".into(), 502);
    }
    let before = fake.sent().len();
    let e = preview(&b, &cb, "https://frostdev.io/kiln/crucible/ember-run", None).unwrap_err();
    assert_eq!((e.code, e.message.as_str()), trouble);
    let asked = fake.sent()[before..].to_vec();
    assert!(asked.iter().any(|q| q.ends_with("/codes/EMBE-RRUN")) && asked.iter().any(|q| q.ends_with("/packs/ember-run")), "{asked:?}");
}

#[test]
fn targets_are_read_from_codes_and_links() {
    assert_eq!(parse_target("h7qk-3mzp"), Some(Target::Code("H7QK3MZP".into())));
    assert_eq!(parse_target(" H7QK 3MZP "), Some(Target::Code("H7QK3MZP".into())));
    assert_eq!(parse_target("https://frostdev.io/kiln/crucible/p/H7QK-3MZP"), Some(Target::Code("H7QK3MZP".into())));
    assert_eq!(parse_target("kiln://crucible/H7QK-3MZP"), Some(Target::Code("H7QK3MZP".into())));
    assert_eq!(parse_target("kiln://crucible/pack/ashen-frontier"), Some(Target::Pack("ashen-frontier".into())));
    assert_eq!(parse_target("https://frostdev.io/kiln/crucible/ashen-frontier?ref=x"), Some(Target::Pack("ashen-frontier".into())));
    assert_eq!(parse_target("pv_abc123"), Some(Target::Version("pv_abc123".into())));
    for bad in ["", "H7QK-3MZ", "H0QK-3MZP", "https://evil.example/kiln/crucible/p/H7QK-3MZP", "kiln://crucible/../x", "kiln://crucible/api", "javascript:alert(1)"] {
        assert_eq!(parse_target(bad), None, "{bad}");
    }
    assert_eq!(show_code("H7QK3MZP"), "H7QK-3MZP");
}

#[test]
fn dev_rewrites_and_upload_hosts() {
    let mut ep = Endpoints::production();
    assert!(ep.upload_host_ok("abc123.r2.cloudflarestorage.com"));
    assert!(!ep.upload_host_ok("r2.cloudflarestorage.com.evil.com"));
    assert!(!ep.upload_host_ok(".r2.cloudflarestorage.com"));
    assert!(!ep.upload_host_ok("cdn.frostdev.io"));
    assert_eq!(ep.enabled(), !KEYS.is_empty());
    ep.rewrites = vec![("http://127.0.0.1:9000/b".into(), "https://cdn.crucible.test".into())];
    assert_eq!(ep.rewrite("http://127.0.0.1:9000/b/f/x.zip"), "https://cdn.crucible.test/f/x.zip");
    assert_eq!(ep.rewrite("https://cdn.frostdev.io/f/x.zip"), "https://cdn.frostdev.io/f/x.zip");
}

#[test]
fn a_studio_pack_is_published_link_only_then_public_with_its_credits() {
    use crate::modpack::studio::{self, NewPack, Visibility};
    use publish::{PublishRequest, publish};
    let t = tmp("publish");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    let st = studio::create(&a, &NewPack { name: "Ember run".into(), from: Some(pid.clone()), id: None }).unwrap();
    let anon = Crucible::new(&ep, &fake, "0.2.0-dev");
    let req = PublishRequest { version: "1.0.0".into(), changes: Some("first".into()), ..Default::default() };
    assert_eq!(publish(&a, &anon, &st.dir, &req, None, &mut NoProgress).unwrap_err().code, ErrorCode::AuthFailed);
    let c = Crucible::new(&ep, &fake, "0.2.0-dev").with_session(Some(KEY.into()));

    // public needs credits, the attestation and a summary: refused before anything is sent
    let before = fake.sent().len();
    let e = publish(&a, &c, &st.dir, &PublishRequest { visibility: Visibility::Public, ..req.clone() }, None, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Refused);
    assert!(e.message.contains("credits for") && e.message.contains("summary") && e.message.contains("confirm"), "{}", e.message);
    assert_eq!(fake.sent().len(), before);

    // link-only: no credits needed
    let r1 = publish(&a, &c, &st.dir, &req, None, &mut NoProgress).unwrap();
    assert!(!r1.public && r1.needs.is_empty());
    assert_eq!(r1.version.status, "ready");
    assert_eq!(r1.files, 2);
    assert_eq!(r1.file, "ember-run-1.0.0.kilnpack");
    let s = studio::read_source(&st.dir).unwrap();
    assert_eq!(s.version, "1.0.1", "the next version is proposed");
    let p = s.published.clone().unwrap();
    assert_eq!((p.pack.as_str(), p.versions.len()), (r1.pack.id.as_str(), 1));
    assert!(st.dir.join("versions/ember-run-1.0.0.kilnpack").exists());
    // the same version again is refused
    assert_eq!(publish(&a, &c, &st.dir, &req, None, &mut NoProgress).unwrap_err().code, ErrorCode::Refused);

    // credits for both mods, a summary, the attestation: version 2 goes up and the pack goes public
    let mut credits = BTreeMap::new();
    for id in ["alpha", "beta"] {
        credits.insert(id.to_string(), pack::Credit { author: "frostdev".into(), source: format!("https://github.com/frostdev-ops/{id}"), match_kind: Some("kiln".into()) });
    }
    let st = studio::set_credits(&a, &st.dir, &credits).unwrap();
    let mut s = st.source.clone();
    s.summary = Some("A loot run with friends".into());
    studio::save(&a, &st.dir, s).unwrap();
    let puts = fake.s.lock().unwrap().puts.len();
    let r2 = publish(&a, &c, &st.dir, &PublishRequest { version: "1.0.1".into(), visibility: Visibility::Public, attest: true, ..Default::default() }, None, &mut NoProgress).unwrap();
    assert!(r2.public, "{:?}", r2.needs);
    assert_eq!(r2.pack.id, r1.pack.id, "the same pack");
    assert_eq!(r2.version.number, 2);
    assert_eq!(fake.s.lock().unwrap().puts.len(), puts, "nothing new to send");
    let sent = fake.s.lock().unwrap().credits.get(&r2.version.id).cloned().unwrap();
    assert_eq!(sent.as_array().unwrap().len(), 2);
    assert_eq!(sent[0]["author"], "frostdev");
    let s = studio::read_source(&st.dir).unwrap();
    assert_eq!(s.published.as_ref().unwrap().visibility, Visibility::Public);
    assert_eq!(s.published.as_ref().unwrap().versions.len(), 2);
    assert!(fake.sent().iter().any(|r| r.starts_with("PATCH ")));
}

#[test]
fn a_publish_that_stops_midway_resumes_the_same_pack_and_version() {
    use crate::modpack::studio::{self, NewPack, Visibility};
    use publish::{PublishRequest, publish, set_visibility};
    let t = tmp("publish-resume");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    let st = studio::create(&a, &NewPack { name: "Ember run".into(), from: Some(pid), id: None }).unwrap();
    let mut credits = BTreeMap::new();
    for id in ["alpha", "beta"] {
        credits.insert(id.to_string(), pack::Credit { author: "frostdev".into(), source: format!("https://github.com/frostdev-ops/{id}"), match_kind: None });
    }
    studio::set_credits(&a, &st.dir, &credits).unwrap();
    let c = Crucible::new(&ep, &fake, "0.2.0-dev").with_session(Some(KEY.into()));
    // the credits call fails: the pack and the pending version are remembered
    fake.s.lock().unwrap().fail_credits = 1;
    let req = PublishRequest { version: "1.0.0".into(), ..Default::default() };
    assert!(publish(&a, &c, &st.dir, &req, None, &mut NoProgress).is_err());
    let s = studio::read_source(&st.dir).unwrap();
    let p = s.published.clone().expect("remembered at once");
    assert_eq!((p.versions.len(), p.versions[0].pending, s.version.as_str()), (1, true, "1.0.0"));
    // the same version again resumes it: no second pack, no second version
    let r = publish(&a, &c, &st.dir, &req, None, &mut NoProgress).unwrap();
    assert_eq!(r.pack.id, p.pack);
    assert_eq!(r.version.id, p.versions[0].id);
    assert_eq!(fake.s.lock().unwrap().packs.len(), 1);
    assert_eq!(fake.s.lock().unwrap().versions.len(), 1);
    let s = studio::read_source(&st.dir).unwrap();
    assert!(!s.published.as_ref().unwrap().versions[0].pending);
    assert_eq!(s.version, "1.0.1");
    // Make public without a new version (summary + attestation first)
    let mut src = s.clone();
    src.summary = Some("A loot run with friends".into());
    studio::save(&a, &st.dir, src).unwrap();
    assert_eq!(set_visibility(&a, &c, &st.dir, Visibility::Public, false).unwrap_err().code, ErrorCode::Refused);
    let v = set_visibility(&a, &c, &st.dir, Visibility::Public, true).unwrap();
    assert!(v.public && v.needs.is_empty(), "{v:?}");
    assert_eq!(studio::read_source(&st.dir).unwrap().published.unwrap().visibility, Visibility::Public);
    // deleted or taken down on Crucible: refused, never quietly a new pack; fresh makes one
    fake.s.lock().unwrap().gone.insert(p.pack.clone());
    let next = PublishRequest { version: "1.0.1".into(), ..Default::default() };
    let e = publish(&a, &c, &st.dir, &next, None, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Refused);
    assert_eq!(e.detail.as_ref().and_then(|d| d.get("gone")), Some(&serde_json::json!(true)));
    assert_eq!(fake.s.lock().unwrap().packs.len(), 1);
    let r2 = publish(&a, &c, &st.dir, &PublishRequest { fresh: true, ..next }, None, &mut NoProgress).unwrap();
    assert_ne!(r2.pack.id, p.pack);
    let s = studio::read_source(&st.dir).unwrap();
    assert_eq!(s.published.as_ref().unwrap().pack, r2.pack.id);
    assert_eq!(s.published.as_ref().unwrap().versions.len(), 2, "the local history stays");
}

#[test]
fn an_update_from_another_crucible_pack_with_the_same_index_id_is_refused() {
    // review: an instance follows its own Crucible pack, not any pack whose creator picked the same index id
    let t = tmp("samepackid");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    let ca = Crucible::new(&ep, &fake, "0.2.0-dev").with_session(Some(KEY.into()));
    let r1 = share(&a, &ca, &ShareRequest { profile: pid.clone(), ..Default::default() }, None, &mut NoProgress).unwrap();
    let b = DataDirs::at(t.0.join("friend"));
    let cb = Crucible::new(&ep, &fake, "0.2.0-dev");
    let ir = install(&b, &cb, None, &InstallRequest { target: r1.version.id.clone(), consent: true, ..Default::default() }, None, false, &mut NoProgress).unwrap();
    let other = DataDirs::at(t.0.join("other"));
    let op = crate::profile::create(&other, "Ember run", None).unwrap();
    add_mods(&other, &op.id, &t.0.join("o"), &["delta"]);
    let r2 = share(&other, &ca, &ShareRequest { profile: op.id.clone(), ..Default::default() }, None, &mut NoProgress).unwrap();
    assert_ne!(r2.pack.id, r1.pack.id);
    assert_eq!(cb.index(&r2.version.id).unwrap().0.id, cb.index(&r1.version.id).unwrap().0.id, "the same index id");
    let e = update(&b, &cb, &UpdateRequest { profile: ir.profile.id.clone(), version_id: r2.version.id.clone(), consent: true, ..Default::default() }, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Refused, "{e:?}");
    // and the preview of the other pack does not call the friend's instance its own
    let (p, _) = preview(&b, &cb, &r2.pack.url, None).unwrap();
    assert_eq!(p.instance, None);
}

#[test]
fn an_installed_pack_is_named_after_the_pack_and_its_creator_and_never_twice() {
    let t = tmp("naming");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    let ca = Crucible::new(&ep, &fake, "0.2.0-dev").with_session(Some(KEY.into()));
    let r = share(&a, &ca, &ShareRequest { profile: pid, ..Default::default() }, None, &mut NoProgress).unwrap();
    // the friend has a profile of the same name as the sharer's ("My mods" twice was the dev.30 report)
    let b = DataDirs::at(t.0.join("friend"));
    crate::profile::create(&b, "Ember run", None).unwrap();
    let cb = Crucible::new(&ep, &fake, "0.2.0-dev");
    let (p, _) = preview(&b, &cb, &r.pack.code, None).unwrap();
    // the service's check result reaches the preview (the launcher's "Checks: ..." line)
    let checks = p.version.checks.clone().expect("checks");
    assert_eq!((checks["state"].as_str(), checks["warnings"].as_array().map(Vec::len)), (Some("done"), Some(1)));
    assert_eq!(serde_json::to_value(&p).unwrap()["version"]["checks"]["state"], "done");
    let req = InstallRequest { target: p.version.id.clone(), consent: true, play: Some(false), ..Default::default() };
    let one = install(&b, &cb, None, &req, p.pack.owner.as_ref(), false, &mut NoProgress).unwrap();
    assert_eq!(one.profile.name, "Ember run (Emberfox's pack)");
    let two = install(&b, &cb, None, &req, p.pack.owner.as_ref(), false, &mut NoProgress).unwrap();
    assert_eq!(two.profile.name, "Ember run (Emberfox's pack) (2)");
    // a name typed in the install step that a profile has already gets a number too; no owner: the pack's own name
    let typed = install(&b, &cb, None, &InstallRequest { name: Some("ember RUN".into()), ..req.clone() }, None, false, &mut NoProgress).unwrap();
    assert_eq!(typed.profile.name, "ember RUN (2)");
    let bare = install(&b, &cb, None, &req, None, false, &mut NoProgress).unwrap();
    assert_eq!(bare.profile.name, "Ember run (3)");
    let names: Vec<String> = crate::profile::list(&b).unwrap().into_iter().map(|s| s.name.to_lowercase()).collect();
    let unique: std::collections::BTreeSet<&String> = names.iter().collect();
    assert_eq!(unique.len(), names.len(), "{names:?}");
}

#[test]
fn a_lost_share_record_keeps_the_owner_key_of_the_earlier_link() {
    let t = tmp("anonymous-lost-record");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    let c = Crucible::new(&ep, &fake, "0");
    let req = ShareRequest { profile: pid.clone(), ..Default::default() };
    let first = share(&a, &c, &req, None, &mut NoProgress).unwrap();
    let before = ownership::load(&a, &ep.api, &pid).unwrap().unwrap();
    // shared.json is lost or unreadable: the profile looks never shared, so Share makes a new link...
    std::fs::write(root(&a).join("shared.json"), b"{broken").unwrap();
    let second = share(&a, &c, &req, None, &mut NoProgress).unwrap();
    assert_ne!(second.pack.id, first.pack.id);
    let now = ownership::load(&a, &ep.api, &pid).unwrap().unwrap();
    assert_eq!(now.pack.as_deref(), Some(second.pack.id.as_str()));
    // ...but the first link's capability, which nothing else can recover, is kept rather than overwritten
    let kept = ownership::retired(&a, &ep.api, &pid).unwrap();
    assert!(kept.iter().any(|o| o.key == before.key && o.pack.as_deref() == Some(first.pack.id.as_str())),
        "the earlier link's owner key was overwritten");
    assert!(!serde_json::to_string(&shared(&a, &pid).unwrap().unwrap()).unwrap().contains(&before.key));
}

/// The creator's pack for the repair tests: alpha and beta, gamma optional and off by default, srv for servers only
/// (Pack Studio's switches, as the signed index says them). -> (creator, the share, the friend, the friend's client)
fn repair_fixture<'a>(t: &Tmp, fake: &'a Fake, ep: &'a Endpoints) -> (DataDirs, ShareResult, DataDirs, Crucible<'a>) {
    let (a, pid) = creator(t);
    add_mods(&a, &pid, &t.0, &["gamma", "srv"]);
    let ca = Crucible::new(ep, fake, "0.2.0-dev").with_session(Some(KEY.into()));
    let r = share(&a, &ca, &ShareRequest { profile: pid, ..Default::default() }, None, &mut NoProgress).unwrap();
    {
        let mut s = fake.s.lock().unwrap();
        let ix = &mut s.versions.get_mut(&r.version.id).unwrap().2;
        for m in ix["mods"].as_array_mut().unwrap() {
            if m["id"] == "gamma" {
                m["dep"] = "optional".into();
                m["default"] = false.into();
            }
            if m["id"] == "srv" {
                m["env"] = serde_json::json!({ "client": "unsupported", "server": "required" });
            }
        }
    }
    (a, r, DataDirs::at(t.0.join("friend")), Crucible::new(ep, fake, "0.2.0-dev"))
}

fn lib_ref(dirs: &DataDirs, profile: &crate::profile::Profile, id: &str) -> LibraryRef {
    let m = profile.mods.kiln.iter().find(|m| m.id == id).unwrap_or_else(|| panic!("{id} is not in the profile"));
    let _ = dirs;
    LibraryRef { kind: ModKind::Kiln, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() }
}

/// The player report: a pack profile, one of its mods removed from the Library, the same code opened again. The
/// preview names what is missing for the installed version; "Download missing mods" fetches exactly that (an optional
/// mod switched off, the server's mod and what the Library has are not asked for), checks it as an install does, and
/// puts it back in the Library; the profile, the instance and its version stay as they were, also with an update
/// waiting (the update stays the update screen's).
#[test]
fn a_pack_profile_gets_its_missing_mods_back_and_nothing_else_changes() {
    let t = tmp("repair");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, r1, b, cb) = repair_fixture(&t, &fake, &ep);
    let (pv, _) = preview(&b, &cb, &r1.pack.code, None).unwrap();
    assert_eq!(pv.repair, None, "nothing installed: nothing to repair");
    let ir = install(&b, &cb, None, &InstallRequest { target: pv.version.id.clone(), consent: true, play: Some(false), ..Default::default() }, None, false, &mut NoProgress).unwrap();
    let pid = ir.profile.id.clone();
    assert!(!ir.profile.mods.kiln.iter().find(|m| m.id == "gamma").unwrap().enabled, "gamma is off");
    let (fresh, _) = preview(&b, &cb, &r1.pack.code, None).unwrap();
    assert_eq!(fresh.repair.as_ref().map(|l| l.missing.len()), Some(0), "nothing missing after the install");

    // the player removes alpha and the switched-off gamma from the Library (past the profile that lists them)
    let alpha = lib_ref(&b, &ir.profile, "alpha");
    let gamma = lib_ref(&b, &ir.profile, "gamma");
    for r in [&alpha, &gamma] {
        crate::library::remove_with(&b, r, true, &mut |_, _| Ok(None)).unwrap();
    }
    // and the archives Crucible's install kept are gone too (a cleared cache): the repair has to download
    let _ = std::fs::remove_dir_all(root(&b).join("cache"));
    // the creator shares a second version meanwhile: an update waits
    add_mods(&a, &crate::profile::list(&a).unwrap()[0].id, &t.0.join("v2"), &["delta"]);
    let r2 = share(&a, &Crucible::new(&ep, &fake, "0.2.0-dev").with_session(Some(KEY.into())),
        &ShareRequest { profile: crate::profile::list(&a).unwrap()[0].id.clone(), ..Default::default() }, None, &mut NoProgress).unwrap();
    assert_ne!(r2.version.id, r1.version.id);

    let (p, _) = preview(&b, &cb, &r1.pack.code, None).unwrap();
    assert_eq!(p.instance.as_deref(), Some(pid.as_str()));
    assert_eq!(p.version.id, r2.version.id, "the preview shows the newest version");
    let lack = p.repair.clone().expect("the installed version's lacks");
    assert_eq!(lack.version, "1.0.0");
    assert_eq!(lack.missing.iter().map(|r| r.id.as_str()).collect::<Vec<_>>(), ["alpha"], "gamma is off, srv is the server's");
    let alpha_file = pv.index.mods.iter().find(|m| m.id == "alpha").unwrap().file.clone().unwrap();
    assert_eq!(lack.download, alpha_file.size);
    assert_eq!(pack::lacking_of(&b, &pid).unwrap(), lack);

    let profile_before = crate::profile::get(&b, &pid).unwrap();
    let instance_before = pack::instance(&b, &pid).unwrap().unwrap();
    let base_before = std::fs::read(b.profile(&pid).join("pack/base/kiln-modpack.json")).unwrap();
    let profiles_before = crate::profile::list(&b).unwrap().len();
    let sent = fake.sent().len();
    let done = repair(&b, &cb, &pid, &mut NoProgress).unwrap();
    let asked: Vec<String> = fake.sent()[sent..].to_vec();
    assert_eq!(done.imported.iter().map(|r| r.id.as_str()).collect::<Vec<_>>(), ["alpha"], "{done:?}");
    assert_eq!((done.version.as_str(), done.downloaded, done.left.len()), ("1.0.0", alpha_file.size, 0));
    // only the installed version's index and alpha's archive: nothing of gamma, srv, beta, the layer, the overrides or v2
    assert_eq!(asked, [format!("GET cdn.crucible.test/m/{}.json", r1.version.id), format!("GET cdn.crucible.test/f/{}.zip", alpha_file.sha256)], "{asked:?}");
    assert!(crate::library::path_of(&b, &alpha).unwrap().is_dir(), "alpha is back in the Library");
    assert!(!crate::library::path_of(&b, &gamma).unwrap().exists(), "the switched-off gamma was not downloaded");
    assert_eq!(crate::profile::get(&b, &pid).unwrap(), profile_before, "the profile is untouched");
    assert_eq!(pack::instance(&b, &pid).unwrap().unwrap(), instance_before, "the instance keeps its version");
    assert_eq!(std::fs::read(b.profile(&pid).join("pack/base/kiln-modpack.json")).unwrap(), base_before);
    assert_eq!(crate::profile::list(&b).unwrap().len(), profiles_before, "no new profile");
    assert!(crate::profile::list(&b).unwrap().iter().all(|s| s.active.is_empty()), "nothing activated");
    assert!(pack::lacking_of(&b, &pid).unwrap().is_empty());
    assert_eq!(updates(&b, &cb).unwrap().len(), 1, "the update still waits");
    // nothing missing: nothing is asked of Crucible
    let sent = fake.sent().len();
    let again = repair(&b, &cb, &pid, &mut NoProgress).unwrap();
    assert!(again.imported.is_empty() && again.left.is_empty());
    assert_eq!(fake.sent().len(), sent);
}

/// A missing mod's archive that does not match its sha256 puts nothing into the Library (the install's check).
#[test]
fn a_repair_with_a_tampered_download_puts_nothing_in_the_library() {
    let t = tmp("repair-tampered");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (_a, r1, b, cb) = repair_fixture(&t, &fake, &ep);
    let ir = install(&b, &cb, None, &InstallRequest { target: r1.version.id.clone(), consent: true, play: Some(false), ..Default::default() }, None, false, &mut NoProgress).unwrap();
    let alpha = lib_ref(&b, &ir.profile, "alpha");
    crate::library::remove_with(&b, &alpha, true, &mut |_, _| Ok(None)).unwrap();
    let _ = std::fs::remove_dir_all(root(&b).join("cache"));
    let sha = cb.index(&r1.version.id).unwrap().0.mods.iter().find(|m| m.id == "alpha").unwrap().file.clone().unwrap().sha256;
    fake.s.lock().unwrap().tamper = Some(sha);
    let e = repair(&b, &cb, &ir.profile.id, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::HashMismatch, "{e:?}");
    assert!(!crate::library::path_of(&b, &alpha).unwrap().exists());
    assert_eq!(pack::lacking_of(&b, &ir.profile.id).unwrap().missing, [alpha]);
}

/// A pack installed from a file (no Crucible): its missing mods come back from the pack file of the installed version;
/// another version's file is refused and changes nothing.
#[test]
fn a_file_pack_is_repaired_from_its_own_file_only() {
    let t = tmp("repair-file");
    let (a, pid) = creator(&t);
    let built = |version: &str| pack::build(&a, &pack::BuildRequest { profile: pid.clone(), version: version.into(), ..Default::default() }, &t.0.join(format!("out-{version}")), &mut NoProgress).unwrap();
    let v1 = built("1.0.0");
    let b = DataDirs::at(t.0.join("friend"));
    let src = |b: &pack::BuiltPack| ModpackSource::Path { path: b.file.clone(), sha256: Some(b.sha256.clone()) };
    let ir = pack::install(&b, None, &pack::InstallRequest { source: src(&v1), consent: true, allow_http: false, name: None, optional: BTreeMap::new(), activate: None }, &mut NoProgress).unwrap();
    let beta = lib_ref(&b, &ir.profile, "beta");
    crate::library::remove_with(&b, &beta, true, &mut |_, _| Ok(None)).unwrap();
    assert_eq!(pack::lacking_of(&b, &ir.profile.id).unwrap().missing, [beta.clone()]);
    // no file and no address it came from: the player picks the file
    let e = pack::repair(&b, &pack::RepairRequest { profile: ir.profile.id.clone(), source: None, allow_http: false }, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::NotFound, "{e:?}");
    add_mods(&a, &pid, &t.0.join("v2"), &["delta"]);
    let v2 = built("1.1.0");
    // the file preview: what is missing, and whether this file is the installed version that can put it back
    let i1 = pack::inspect(&b, &v1.file, Some(&v1.sha256)).unwrap();
    assert_eq!((i1.instance.as_deref(), i1.installed_version), (Some(ir.profile.id.as_str()), true));
    assert_eq!(i1.repair.map(|l| l.missing), Some(vec![beta.clone()]));
    assert!(!pack::inspect(&b, &v2.file, Some(&v2.sha256)).unwrap().installed_version);
    let e = pack::repair(&b, &pack::RepairRequest { profile: ir.profile.id.clone(), source: Some(src(&v2)), allow_http: false }, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Refused, "{e:?}");
    assert!(!crate::library::path_of(&b, &beta).unwrap().exists());
    let before = (crate::profile::get(&b, &ir.profile.id).unwrap(), pack::instance(&b, &ir.profile.id).unwrap());
    let done = pack::repair(&b, &pack::RepairRequest { profile: ir.profile.id.clone(), source: Some(src(&v1)), allow_http: false }, &mut NoProgress).unwrap();
    assert_eq!(done.imported.iter().map(|r| r.id.as_str()).collect::<Vec<_>>(), ["beta"]);
    assert!(done.left.is_empty());
    assert!(crate::library::path_of(&b, &beta).unwrap().is_dir());
    assert_eq!((crate::profile::get(&b, &ir.profile.id).unwrap(), pack::instance(&b, &ir.profile.id).unwrap()), before);
}

/// "Load it" on a pack profile whose mod left the Library (all the preview offered before Download missing mods):
/// in Copy mode (a game folder Windows cannot name the data folder from) the activation stops with "not in the library";
/// with direct paths (Windows, a Proton prefix that reaches the data folder) it succeeds and writes the game's profile
/// file naming the missing mod's Library folder: the game starts without the mod, the only sign the resolve preview's
/// warning. Hence the preview's "missing" line before Load it.
#[cfg(unix)]
#[test]
fn loading_a_pack_profile_with_a_missing_mod() {
    let t = tmp("repair-load");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (_a, r1, b, cb) = repair_fixture(&t, &fake, &ep);
    let ir = install(&b, &cb, None, &InstallRequest { target: r1.version.id.clone(), consent: true, play: Some(false), ..Default::default() }, None, false, &mut NoProgress).unwrap();
    let alpha = lib_ref(&b, &ir.profile, "alpha");
    crate::library::remove_with(&b, &alpha, true, &mut |_, _| Ok(None)).unwrap();
    let game = t.0.join("game");
    std::fs::create_dir_all(game.join("kiln")).unwrap();
    std::fs::write(game.join("enshrouded.exe"), b"MZ").unwrap();
    let pfx = t.0.join("pfx");
    std::fs::create_dir_all(pfx.join("dosdevices")).unwrap();
    std::os::unix::fs::symlink("/", pfx.join("dosdevices/z:")).unwrap();
    let at = |prefix: Option<PathBuf>, mode| crate::game::GameInstall {
        id: "g-test".into(), kind: crate::game::GameKind::Client, path: game.clone(), exe: "enshrouded.exe".into(),
        app_id: crate::CLIENT_APP_ID, library: None, platform: crate::game::Platform::Proton, prefix, build_id: None,
        exe_sha256: None, steam_flavor: None, path_mode: mode, source: "manual".into(),
    };
    let e = crate::profile::activate(&b, &ir.profile.id, &at(None, crate::game::PathMode::Copy)).unwrap_err();
    assert_eq!(e.code, ErrorCode::NotFound, "{e:?}");
    assert!(e.message.contains("alpha") && e.message.contains("not in the library"), "{e:?}");
    let a = crate::profile::activate(&b, &ir.profile.id, &at(Some(pfx), crate::game::PathMode::Z)).unwrap();
    assert_eq!(a.profile_id, ir.profile.id);
    let f = crate::profile::read_game_profile(&game).unwrap().unwrap();
    assert!(f.mods.kiln.iter().any(|m| m.id == "alpha" && m.enabled), "the game's file names the missing mod: {:?}", f.mods.kiln);
    let rp = crate::profile::resolve_preview(&b, &crate::profile::get(&b, &ir.profile.id).unwrap(), crate::manifest::RunSide::Client).unwrap();
    assert!(rp.warnings.iter().any(|w| w.contains("alpha") && w.contains("not in the library")), "{:?}", rp.warnings);
    // after the repair the same activation has nothing to warn about
    repair(&b, &cb, &ir.profile.id, &mut NoProgress).unwrap();
    let rp = crate::profile::resolve_preview(&b, &crate::profile::get(&b, &ir.profile.id).unwrap(), crate::manifest::RunSide::Client).unwrap();
    assert!(!rp.warnings.iter().any(|w| w.contains("not in the library")), "{:?}", rp.warnings);
}

/// pack_lacking runs for every pack profile Settings lists and with every preview: it reads the Library as the Library's
/// own list does (each entry's record, a full hash only when its manifest is newer than its record), never every file
/// of every mod. A mod file Kiln could not even read leaves the answer as it is; a mod gone, or one whose manifest was
/// edited, is still missing.
#[cfg(unix)]
#[test]
fn lacking_of_reads_the_library_without_hashing_every_mod_file() {
    use std::os::unix::fs::PermissionsExt;
    let t = tmp("repair-cheap");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (_a, r1, b, cb) = repair_fixture(&t, &fake, &ep);
    let ir = install(&b, &cb, None, &InstallRequest { target: r1.version.id.clone(), consent: true, play: Some(false), ..Default::default() }, None, false, &mut NoProgress).unwrap();
    let pid = ir.profile.id.clone();
    let (alpha, beta) = (lib_ref(&b, &ir.profile, "alpha"), lib_ref(&b, &ir.profile, "beta"));
    let dll = crate::library::path_of(&b, &beta).unwrap().join("M.dll");
    std::fs::set_permissions(&dll, std::fs::Permissions::from_mode(0o000)).unwrap();
    // root reads it anyway: then there is nothing to tell
    let unreadable = std::fs::read(&dll).is_err();
    let lack = pack::lacking_of(&b, &pid);
    std::fs::set_permissions(&dll, std::fs::Permissions::from_mode(0o644)).unwrap();
    if unreadable {
        assert_eq!(lack.unwrap().missing, [], "beta's files were not read");
    }
    crate::library::remove_with(&b, &alpha, true, &mut |_, _| Ok(None)).unwrap();
    assert_eq!(pack::lacking_of(&b, &pid).unwrap().missing, [alpha.clone()]);
    // an edited manifest: the Library reads the entry as changed, so it is missing as it was imported
    let manifest = crate::library::path_of(&b, &beta).unwrap().join("kiln.mod.json");
    std::thread::sleep(std::time::Duration::from_millis(20));
    let text = std::fs::read_to_string(&manifest).unwrap().replace("\"side\": \"both\"", "\"side\": \"client\"");
    std::fs::write(&manifest, text).unwrap();
    assert_eq!(pack::lacking_of(&b, &pid).unwrap().missing, [alpha, beta]);
}

/// A pack mod whose files were changed in its Library folder is missing as it was imported: the repair puts its
/// original files back (the import's put back, 0.2.0-dev.31.8) and says it is back, never "nothing is missing".
#[test]
fn a_repair_of_a_mod_changed_in_the_library_says_it_is_back() {
    let t = tmp("repair-changed");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (_a, r1, b, cb) = repair_fixture(&t, &fake, &ep);
    let ir = install(&b, &cb, None, &InstallRequest { target: r1.version.id.clone(), consent: true, play: Some(false), ..Default::default() }, None, false, &mut NoProgress).unwrap();
    let pid = ir.profile.id.clone();
    let beta = lib_ref(&b, &ir.profile, "beta");
    let manifest = crate::library::path_of(&b, &beta).unwrap().join("kiln.mod.json");
    let original = std::fs::read(&manifest).unwrap();
    std::thread::sleep(std::time::Duration::from_millis(20));
    std::fs::write(&manifest, String::from_utf8_lossy(&original).replace("\"side\": \"both\"", "\"side\": \"client\"")).unwrap();
    assert_eq!(pack::lacking_of(&b, &pid).unwrap().missing, [beta.clone()]);
    let done = repair(&b, &cb, &pid, &mut NoProgress).unwrap();
    assert_eq!((done.imported.as_slice(), done.left.len()), (std::slice::from_ref(&beta), 0), "{done:?}");
    assert_eq!(std::fs::read(&manifest).unwrap(), original, "its original files are back");
    assert!(pack::lacking_of(&b, &pid).unwrap().is_empty());
}

/// Two kinds of mod under one id (a Kiln and a SET "alpha"): the repair tells them apart by kind and stored file, so
/// only the one that left the Library is downloaded and imported.
#[test]
fn a_repair_tells_two_kinds_of_mod_with_one_id_apart() {
    let t = tmp("repair-same-id");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    let set = t.0.join("src/set/alpha");
    std::fs::create_dir_all(&set).unwrap();
    std::fs::write(set.join("init.lua"), b"print('alpha')").unwrap();
    let r = crate::library::import(&a, &[set], &mut NoProgress).unwrap();
    let lr = r.imported.iter().chain(&r.existing).next().unwrap().clone();
    let mut p = crate::profile::get(&a, &pid).unwrap();
    p.mods.set.push(crate::profile::ProfileMod { id: lr.id.clone(), version: lr.version.clone(), hash: lr.hash.clone(), enabled: true });
    crate::profile::save(&a, &p).unwrap();
    let ca = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    let shared = share(&a, &ca, &ShareRequest { profile: pid, ..Default::default() }, None, &mut NoProgress).unwrap();
    let b = DataDirs::at(t.0.join("friend"));
    let cb = Crucible::new(&ep, &fake, "0");
    let ir = install(&b, &cb, None, &InstallRequest { target: shared.version.id.clone(), consent: true, play: Some(false), ..Default::default() }, None, false, &mut NoProgress).unwrap();
    let set_alpha = ir.profile.mods.set.iter().find(|m| m.id == "alpha").map(|m| LibraryRef { kind: ModKind::Set, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() }).unwrap();
    let kiln_alpha = lib_ref(&b, &ir.profile, "alpha");
    crate::library::remove_with(&b, &set_alpha, true, &mut |_, _| Ok(None)).unwrap();
    let _ = std::fs::remove_dir_all(root(&b).join("cache"));
    assert_eq!(pack::lacking_of(&b, &ir.profile.id).unwrap().missing, [set_alpha.clone()]);
    let ix = cb.index(&shared.version.id).unwrap().0;
    let set_file = ix.mods.iter().find(|m| m.id == "alpha" && m.kind == ModKind::Set).unwrap().file.clone().unwrap();
    let sent = fake.sent().len();
    let done = repair(&b, &cb, &ir.profile.id, &mut NoProgress).unwrap();
    assert_eq!(done.imported, [set_alpha.clone()], "{done:?}");
    assert_eq!((done.downloaded, done.left.len()), (set_file.size, 0));
    assert_eq!(fake.sent()[sent..], [format!("GET cdn.crucible.test/m/{}.json", shared.version.id), format!("GET cdn.crucible.test/f/{}.zip", set_file.sha256)]);
    assert!(crate::library::path_of(&b, &set_alpha).unwrap().exists() && crate::library::path_of(&b, &kiln_alpha).unwrap().is_dir());
}

/// Two kinds of mod with one id (a player's pack had an EMF and a ShroudLink "expeditions"): each part downloads its own
/// file. Before, the download took the first part's URL with the second part's size and failed "larger than allowed".
#[test]
fn two_mods_of_different_kinds_with_one_id_each_get_their_own_file() {
    let t = tmp("same-id");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    // a SET mod also called "alpha" (init.lua only), smaller than the Kiln "alpha"
    let set = t.0.join("src/set/alpha");
    std::fs::create_dir_all(&set).unwrap();
    std::fs::write(set.join("init.lua"), b"print('alpha')").unwrap();
    let r = crate::library::import(&a, &[set], &mut NoProgress).unwrap();
    let lr = r.imported.iter().chain(&r.existing).next().unwrap().clone();
    assert_eq!((lr.kind, lr.id.as_str()), (ModKind::Set, "alpha"));
    let mut p = crate::profile::get(&a, &pid).unwrap();
    p.mods.set.push(crate::profile::ProfileMod { id: lr.id.clone(), version: lr.version.clone(), hash: lr.hash.clone(), enabled: true });
    crate::profile::save(&a, &p).unwrap();
    let ca = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    let shared = share(&a, &ca, &ShareRequest { profile: pid, ..Default::default() }, None, &mut NoProgress).unwrap();
    let b = DataDirs::at(t.0.join("friend"));
    let cb = Crucible::new(&ep, &fake, "0");
    let (pv, _) = preview(&b, &cb, &shared.pack.code, None).unwrap();
    let alphas: Vec<_> = pv.index.mods.iter().filter(|m| m.id == "alpha").collect();
    assert_eq!(alphas.len(), 2, "{:?}", pv.index.mods);
    assert_ne!(alphas[0].file.as_ref().unwrap().size, alphas[1].file.as_ref().unwrap().size);
    // the preview counts each part's own file once
    let preview_ok = pv.missing.iter().filter(|m| m.id == "alpha").count() == 2
        && pv.download == pv.index.mods.iter().filter_map(|m| m.file.as_ref()).map(|f| f.size).sum::<u64>();
    install(&b, &cb, None, &InstallRequest { target: pv.version.id.clone(), consent: true, ..Default::default() }, None, false, &mut NoProgress).unwrap();
    assert!(preview_ok, "the preview counts each part's own file once: {:?} {}", pv.missing, pv.download);
    let have = crate::library::list(&b, None).unwrap();
    assert!(have.iter().any(|e| e.kind == ModKind::Set && e.id == "alpha"), "{have:?}");
    assert!(have.iter().any(|e| e.kind == ModKind::Kiln && e.id == "alpha"), "{have:?}");
}

#[test]
fn the_creator_opening_their_own_pack_is_offered_their_own_profile() {
    // AlphaNovaLight: installing his own pack made "ShroudScrappersModded (AlphaNovaLight's pack)", a copy whose
    // settings were its own. The preview now names the pack's own profile; installing a copy stays possible.
    use crate::modpack::studio::{self, NewPack};
    use publish::{PublishRequest, publish};
    let t = tmp("ownpack");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    let st = studio::create(&a, &NewPack { name: "Ember run".into(), from: Some(pid.clone()), id: None }).unwrap();
    let c = Crucible::new(&ep, &fake, "0.2.0-dev").with_session(Some(KEY.into()));
    let r1 = publish(&a, &c, &st.dir, &PublishRequest { version: "1.0.0".into(), ..Default::default() }, None, &mut NoProgress).unwrap();

    // the creator opens the code: their own pack, their own profile, the same mods
    let (p, _) = preview(&a, &c, &r1.pack.code, None).unwrap();
    let own = p.own.clone().expect("the creator's own pack");
    assert_eq!((own.studio.as_str(), own.profile.as_str(), own.profile_name.as_str()), ("ember-run", pid.as_str(), "Ember run"));
    assert!(own.differs.is_empty(), "{:?}", own.differs);
    assert_eq!(serde_json::to_value(&p).unwrap()["own"]["profileName"], "Ember run");
    // a friend opening it has no pack of their own
    let b = DataDirs::at(t.0.join("friend"));
    assert!(preview(&b, &Crucible::new(&ep, &fake, "0.2.0-dev"), &r1.pack.code, None).unwrap().0.own.is_none());

    // the creator's profile moves on (gamma added, beta gone, alpha at 2.0.0): the preview says how it differs
    add_mods(&a, &pid, &t.0, &["gamma"]);
    let a2 = crate::library::import(&a, &[kiln_mod(&t.0.join("v2"), "alpha", "2.0.0")], &mut NoProgress).unwrap();
    let alpha2 = a2.imported.iter().chain(&a2.existing).find(|r| r.id == "alpha").unwrap().clone();
    let mut prof = crate::profile::get(&a, &pid).unwrap();
    prof.mods.kiln.retain(|m| m.id != "beta");
    for m in prof.mods.kiln.iter_mut().filter(|m| m.id == "alpha") {
        (m.version, m.hash, m.enabled) = (alpha2.version.clone(), alpha2.hash.clone(), false);
    }
    crate::profile::save(&a, &prof).unwrap();
    let (p, _) = preview(&a, &c, &r1.pack.url, None).unwrap();
    let d: Vec<(&str, Option<&str>, Option<&str>)> = p.own.as_ref().unwrap().differs.iter().map(|x| (x.id.as_str(), x.profile.as_deref(), x.pack.as_deref())).collect();
    assert_eq!(d, [("alpha", Some("2.0.0"), Some("1.0.0")), ("beta", None, Some("1.0.0")), ("gamma", Some("1.0.0"), None)]);

    // Update your profile from the pack: a backup first, then the version's mods (alpha keeps its switch)
    let up = own_update(&a, &c, "ember-run", &p.version.id, &mut NoProgress).unwrap();
    assert_eq!((up.added.as_slice(), up.updated.as_slice(), up.removed.as_slice()), (&["beta".to_string()][..], &["alpha".to_string()][..], &["gamma".to_string()][..]));
    assert!(up.left.is_empty());
    let kiln: Vec<(&str, &str, bool)> = up.profile.mods.kiln.iter().map(|m| (m.id.as_str(), m.version.as_str(), m.enabled)).collect();
    assert_eq!(kiln, [("alpha", "1.0.0", false), ("beta", "1.0.0", true)]);
    let kept: crate::profile::Profile = crate::util::read_json(&up.backup.join(crate::profile::META)).unwrap().unwrap();
    assert!(kept.mods.kiln.iter().any(|m| m.id == "gamma"), "the profile as it was is kept");
    assert!(up.backup.starts_with(a.backups()));
    assert!(pack::instance(&a, &pid).unwrap().is_none(), "still the pack's own profile, no copy");
    assert!(preview(&a, &c, &r1.pack.code, None).unwrap().0.own.unwrap().differs.is_empty());
    // a version for a newer Kiln: said before the profile is copied or changed
    let range = |kiln: Value| fake.s.lock().unwrap().versions.get_mut(&p.version.id).unwrap().2["kiln"] = kiln;
    let (was, copies) = (crate::profile::get(&a, &pid).unwrap(), std::fs::read_dir(up.backup.parent().unwrap()).unwrap().count());
    range(">=999".into());
    let e = own_update(&a, &c, "ember-run", &p.version.id, &mut NoProgress).unwrap_err();
    assert_eq!((e.code, e.message.as_str()), (ErrorCode::Unsupported, "This pack needs Kiln >=999. Update Kiln first."));
    assert_eq!(crate::profile::get(&a, &pid).unwrap(), was);
    assert_eq!(std::fs::read_dir(up.backup.parent().unwrap()).unwrap().count(), copies);
    range(format!(">={}", crate::version()).into());
    // only a version of this pack, only into its own Studio source
    let other = DataDirs::at(t.0.join("other"));
    let op = crate::profile::create(&other, "Ember run", None).unwrap();
    add_mods(&other, &op.id, &t.0.join("o"), &["delta"]);
    let r2 = share(&other, &c, &ShareRequest { profile: op.id.clone(), ..Default::default() }, None, &mut NoProgress).unwrap();
    assert_eq!(own_update(&a, &c, "ember-run", &r2.version.id, &mut NoProgress).unwrap_err().code, ErrorCode::Refused);
    assert_eq!(own_update(&a, &c, "nope", &p.version.id, &mut NoProgress).unwrap_err().code, ErrorCode::NotFound);

    // Install a copy anyway: still the copy it was
    let ir = install(&a, &c, None, &InstallRequest { target: p.version.id.clone(), consent: true, play: Some(false), ..Default::default() }, p.pack.owner.as_ref(), false, &mut NoProgress).unwrap();
    assert_eq!(ir.profile.name, "Ember run (Emberfox's pack)");
    assert_ne!(ir.profile.id, pid);
}

#[test]
fn updating_your_own_profile_waits_for_the_game_and_keeps_its_copy_on_disk_first() {
    // Update your profile from the pack while the game runs with that profile: its saves would be backed up while the
    // game writes them and its mods changed under it. Refused before anything is copied or changed.
    use crate::game::{GameInstall, GameKind, PathMode, Platform};
    use crate::modpack::studio::{self, NewPack};
    let t = tmp("ownrunning");
    let (a, pid) = creator(&t);
    let st = studio::create(&a, &NewPack { name: "Ember run".into(), from: Some(pid.clone()), id: None }).unwrap();
    let built = studio::build(&a, &st.dir, None, &mut NoProgress).unwrap();
    let game_dir = t.0.join("Enshrouded");
    std::fs::create_dir_all(game_dir.join("kiln")).unwrap();
    let g = GameInstall {
        // a server install: no save folder to look for (a client's would be this PC's real Steam saves)
        id: "g-server".into(), kind: GameKind::Server, path: game_dir.clone(), exe: crate::game::SERVER_EXE.into(), app_id: crate::CLIENT_APP_ID,
        library: None, platform: if cfg!(windows) { Platform::Windows } else { Platform::Proton }, prefix: None, build_id: None, exe_sha256: None,
        steam_flavor: None, path_mode: if cfg!(windows) { PathMode::Native } else { PathMode::Z }, source: "manual".into(),
    };
    crate::game::write_record(&a, &g, None).unwrap();
    let loaded = game_dir.join(crate::paths::game::PROFILE);
    std::fs::write(&loaded, format!(r#"{{ "format": 1, "id": "{pid}", "generation": 1, "mods": {{}} }}"#)).unwrap();
    let before = crate::profile::get(&a, &pid).unwrap();
    let mut running = |_: &Path, exe: &str| -> Result<Option<crate::proc::ProcessInfo>> {
        Ok((exe == crate::game::SERVER_EXE).then(|| crate::proc::ProcessInfo { pid: 4242, name: exe.into(), exe: None, cmdline: vec![] }))
    };
    let e = pack::update_own_with(&a, &pid, &built.file, None, &mut running, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::GameRunning, "{e:?}");
    let copies: Vec<String> = std::fs::read_dir(a.backups()).into_iter().flatten().flatten().map(|e| e.file_name().to_string_lossy().into_owned()).collect();
    assert!(!copies.iter().any(|n| n.starts_with("own-pack-")), "{copies:?}");
    assert_eq!(crate::profile::get(&a, &pid).unwrap().generation, before.generation);

    // the game closed (the profile loaded nowhere now): the copy of the profile is on disk before the profile changes
    std::fs::remove_file(&loaded).unwrap();
    let (up, events) = crate::durable::recording(|| pack::update_own_with(&a, &pid, &built.file, None, &mut |_, _| Ok(None), &mut NoProgress));
    let up = up.unwrap();
    let at = |p: PathBuf| events.iter().position(|e| *e == crate::durable::Event::File(p.clone()));
    let kept = at(up.backup.join(crate::profile::META)).expect("the copy of meta.json is flushed");
    let saved = at(a.profile(&pid).join(crate::profile::META)).expect("the profile is written durably");
    assert!(kept < saved, "{events:?}");
}

// ================================================================================================= timing

// ================================================================================================= update without the game

/// A client install this data folder knows (copy mode: no prefix needed), for activations.
fn client_game(t: &Tmp, dirs: &DataDirs) -> GameInstall {
    use crate::game::{GameKind, PathMode, Platform};
    let game = t.0.join("game");
    std::fs::create_dir_all(game.join("kiln")).unwrap();
    std::fs::write(game.join("enshrouded.exe"), b"MZ").unwrap();
    let g = GameInstall {
        id: "g-upd".into(), kind: GameKind::Client, path: game, exe: "enshrouded.exe".into(), app_id: crate::CLIENT_APP_ID,
        library: None, platform: Platform::Proton, prefix: None, build_id: None, exe_sha256: None, steam_flavor: None,
        path_mode: PathMode::Copy, source: "manual".into(),
    };
    crate::game::write_record(dirs, &g, None).unwrap();
    g
}

/// The mod archives fetched from the CDN so far (not the layer's, not the overrides').
fn mod_downloads(fake: &Fake) -> Vec<String> {
    fake.sent().into_iter().filter(|r| r.starts_with("GET cdn.crucible.test/f/")).collect()
}

/// A friend with version 1 (alpha, beta) loaded in a game, and the creator's version 2 that adds gamma (and `more`).
fn loaded_friend<'a>(t: &Tmp, fake: &'a Fake, ep: &'a Endpoints, more: &[&str]) -> (DataDirs, Crucible<'a>, String, GameInstall, String) {
    let (a, pid) = creator(t);
    let ca = Crucible::new(ep, fake, "0.2.0-dev").with_session(Some(KEY.into()));
    let r1 = share(&a, &ca, &ShareRequest { profile: pid.clone(), ..Default::default() }, None, &mut NoProgress).unwrap();
    let b = DataDirs::at(t.0.join("friend"));
    let cb = Crucible::new(ep, fake, "0.2.0-dev");
    let ir = install(&b, &cb, None, &InstallRequest { target: r1.version.id.clone(), consent: true, play: Some(false), ..Default::default() }, None, false, &mut NoProgress).unwrap();
    let g = client_game(t, &b);
    crate::profile::activate(&b, &ir.profile.id, &g).unwrap();
    let mut ids = vec!["gamma"];
    ids.extend_from_slice(more);
    add_mods(&a, &pid, &t.0, &ids);
    let r2 = share(&a, &ca, &ShareRequest { profile: pid, ..Default::default() }, None, &mut NoProgress).unwrap();
    (b, cb, ir.profile.id, g, r2.version.id)
}

fn game_profile(g: &GameInstall) -> String {
    std::fs::read_to_string(g.path.join("kiln").join("profile.json")).unwrap()
}

/// A pack version for a Kiln this one is not: the update says so in the words an install uses, before anything is
/// downloaded or changed, with the game closed and while it runs; what lists the update and what plans it name the range.
#[test]
fn an_update_that_needs_a_newer_kiln_leaves_the_pack_as_it_is() {
    let t = tmp("upkiln");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (b, cb, pid, g, vid) = loaded_friend(&t, &fake, &ep, &[]);
    fake.s.lock().unwrap().versions.get_mut(&vid).unwrap().2["kiln"] = ">=999".into();
    let state = || (serde_json::to_value(crate::profile::get(&b, &pid).unwrap()).unwrap(), pack::instance(&b, &pid).unwrap().unwrap().version,
        crate::library::list(&b, None).unwrap().iter().map(|e| e.versions.len()).sum::<usize>(), game_profile(&g));
    let (before, downloads) = (state(), mod_downloads(&fake).len());

    let words = "This pack needs Kiln >=999. Update Kiln first.";
    let req = UpdateRequest { profile: pid.clone(), version_id: vid.clone(), consent: true, ..Default::default() };
    let install = InstallRequest { target: vid.clone(), consent: true, play: Some(false), ..Default::default() };
    for (what, e) in [
        ("update", update(&b, &cb, &req, &mut NoProgress).err()),
        ("update_now", update_now(&b, &cb, &req, &mut |_| Ok(false), &mut NoProgress).err()),
        ("update_now, the game runs", update_now(&b, &cb, &req, &mut |_| Ok(true), &mut NoProgress).err()),
    ] {
        let e = e.unwrap_or_else(|| panic!("{what} went in"));
        assert_eq!((e.code, e.message.as_str()), (ErrorCode::Unsupported, words), "{what}");
    }
    assert_eq!(mod_downloads(&fake).len(), downloads, "no mod was downloaded");
    assert_eq!(state(), before, "the pack is as it was");
    assert!(pack::queued(&b).unwrap().is_empty(), "nothing waits for the next Play");
    assert_eq!(install_error(&b, &cb, &install), words);

    let fit = serde_json::json!({ "needs": ">=999", "ok": false });
    assert_eq!(serde_json::to_value(updates(&b, &cb).unwrap()).unwrap()[0]["kiln"], fit);
    assert_eq!(serde_json::to_value(update_plan(&b, &cb, &pid, &mut NoProgress).unwrap()).unwrap()["plan"]["kiln"], fit);

    // the same version for this Kiln goes in
    fake.s.lock().unwrap().versions.get_mut(&vid).unwrap().2["kiln"] = format!(">={}", crate::version()).into();
    assert_eq!(update(&b, &cb, &req, &mut NoProgress).unwrap().instance.version, "1.0.1");
}

fn install_error(dirs: &DataDirs, c: &Crucible, req: &InstallRequest) -> String {
    install(dirs, c, None, req, None, false, &mut NoProgress).unwrap_err().message
}

fn has_thin_pack(dirs: &DataDirs, vid: &str, purpose: &str) -> bool {
    let prefix = format!("{vid}.");
    let suffix = format!(".{purpose}.{}", pack::EXTENSION);
    root(dirs).join("packs").read_dir().unwrap().any(|entry| {
        let name = entry.unwrap().file_name();
        let name = name.to_string_lossy();
        name.starts_with(&prefix) && name.ends_with(&suffix)
    })
}

/// (owner 12-06) Update with the game closed: the screen downloads no mod, Update downloads only the new one (the
/// others come from the Library, never copied or imported again), the profile is written into the game it is loaded
/// on, and Play finds nothing left to do.
#[test]
fn an_update_downloads_only_what_changed_and_leaves_play_nothing_to_do() {
    let t = tmp("upnow");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (b, cb, pid, g, vid) = loaded_friend(&t, &fake, &ep, &[]);
    assert!(!game_profile(&g).contains("gamma"));
    let before = mod_downloads(&fake).len();
    let plan = update_plan(&b, &cb, &pid, &mut NoProgress).unwrap();
    assert_eq!(mod_downloads(&fake).len(), before, "the update screen downloads no mod");
    assert_eq!(plan.plan.mods.added.iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), ["gamma"]);
    assert!(plan.download > 0 && plan.download < 10_000, "only gamma's archive: {}", plan.download);
    assert!(!has_thin_pack(&b, &vid, "plan"), "the plan's pack is not kept");

    let mut stages = Stages::default();
    let done = update_now(&b, &cb, &UpdateRequest { profile: pid.clone(), version_id: vid.clone(), consent: true, ..Default::default() }, &mut |_| Ok(false), &mut stages).unwrap();
    let got = mod_downloads(&fake);
    assert_eq!(got.len(), before + 1, "only gamma downloaded: {got:?}");
    let u = done.updated.as_ref().expect("updated");
    assert!(done.waiting.is_none());
    assert_eq!(u.instance.version, "1.0.1");
    assert_eq!(u.imported.iter().filter(|r| !r.id.starts_with("pack.")).map(|r| r.id.as_str()).collect::<Vec<_>>(), ["gamma"], "alpha and beta are not imported again");
    assert!(u.profile.mods.kiln.iter().any(|m| m.id == "gamma"));
    assert_eq!((done.activated.len(), done.not_activated.len()), (1, 0), "{:?}", done.not_activated);
    assert!(done.downloaded > 0);
    assert_eq!(stages.0, ["download", "check", "import", "apply", "game"]);
    // the game folder has the new version now; Play has nothing to write again
    assert!(game_profile(&g).contains("gamma"));
    assert!(crate::profile::refresh_active(&b, &g).unwrap().is_none());
    assert!(pack::queued(&b).unwrap().is_empty());
    assert!(!has_thin_pack(&b, &vid, "update"), "the thin pack is not kept");
    assert!(updates(&b, &cb).unwrap().is_empty());
    // undo still brings version 1 back
    let back = pack::undo(&b, &pid).unwrap();
    assert!(!back.mods.kiln.iter().any(|m| m.id == "gamma"));
}

#[derive(Default)]
struct Stages(Vec<String>);
impl Progress for Stages {
    fn report(&mut self, _: Option<f32>, _: &str) {}
    fn stage(&mut self, id: &str) {
        if self.0.last().map(String::as_str) != Some(id) {
            self.0.push(id.to_string());
        }
    }
}

/// (owner 12-06) Update while the game runs with the profile: only the safe part (the new mod downloaded and checked
/// into the Library); the profile, its instance and the game folder stay as they are, and the update waits. The next
/// Play applies it without downloading anything; while the game still runs it is refused.
#[test]
fn an_update_while_the_game_runs_waits_and_the_next_play_applies_it() {
    let t = tmp("upqueue");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (b, cb, pid, g, vid) = loaded_friend(&t, &fake, &ep, &[]);
    let game_file = game_profile(&g);
    let profile_before = crate::profile::get(&b, &pid).unwrap();
    let gid = g.id.clone();
    let mut runs = |x: &GameInstall| Ok(x.id == gid);
    let mut stages = Stages::default();
    let done = update_now(&b, &cb, &UpdateRequest { profile: pid.clone(), version_id: vid.clone(), consent: true, ..Default::default() }, &mut runs, &mut stages).unwrap();
    assert!(done.updated.is_none());
    let w = done.waiting.as_ref().expect("waiting");
    assert_eq!((w.game.as_str(), w.version.as_str()), ("g-upd", "1.0.1"));
    assert!(w.imported.iter().any(|r| r.id == "gamma"), "{:?}", w.imported);
    assert!(done.activated.is_empty());
    assert_eq!(stages.0, ["download", "check", "import"]);
    // nothing the game holds changed
    assert_eq!(game_profile(&g), game_file);
    assert_eq!(crate::profile::get(&b, &pid).unwrap().mods, profile_before.mods);
    assert_eq!(pack::instance(&b, &pid).unwrap().unwrap().version, "1.0.0");
    let q = pack::queued(&b).unwrap();
    assert_eq!(q.len(), 1);
    assert_eq!((q[0].0.as_str(), q[0].1.version.as_str(), q[0].1.version_id.as_deref()), (pid.as_str(), "1.0.1", Some(vid.as_str())));

    // Play while it still runs: refused, still waiting
    let e = pack::apply_queued(&b, &pid, &mut runs, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::GameRunning);
    assert_eq!(pack::queued(&b).unwrap().len(), 1);
    // the game closed: Play applies it from the Library, nothing downloaded
    let sent = fake.sent().len();
    let applied = pack::apply_queued(&b, &pid, &mut |_| Ok(false), &mut NoProgress).unwrap();
    assert_eq!(fake.sent().len(), sent, "nothing downloaded at Play");
    assert_eq!(applied.updated.as_ref().unwrap().instance.version, "1.0.1");
    assert_eq!(applied.activated.len(), 1);
    assert!(game_profile(&g).contains("gamma"));
    assert!(pack::queued(&b).unwrap().is_empty());
    assert!(!has_thin_pack(&b, &vid, "update"), "the thin pack goes once applied");
}

/// A download that fails part way (one of several at once is corrupted) leaves the version the player had, loaded and
/// usable; a second try downloads only what is still missing.
#[test]
fn a_failed_update_download_leaves_the_old_version() {
    let t = tmp("upfail");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (b, cb, pid, g, vid) = loaded_friend(&t, &fake, &ep, &["delta", "epsilon", "zeta", "eta"]);
    let game_file = game_profile(&g);
    let sha = cb.index(&vid).unwrap().0.mods.iter().find(|m| m.id == "epsilon").unwrap().file.clone().unwrap().sha256;
    fake.s.lock().unwrap().tamper = Some(sha);
    let e = update_now(&b, &cb, &UpdateRequest { profile: pid.clone(), version_id: vid.clone(), consent: true, ..Default::default() }, &mut |_| Ok(false), &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::HashMismatch, "{e:?}");
    assert!(e.message.contains("didn't download correctly"), "{}", e.message);
    assert_eq!(pack::instance(&b, &pid).unwrap().unwrap().version, "1.0.0");
    assert!(!crate::profile::get(&b, &pid).unwrap().mods.kiln.iter().any(|m| m.id == "gamma"));
    assert_eq!(game_profile(&g), game_file);
    assert!(crate::profile::refresh_active(&b, &g).unwrap().is_none(), "the old version still plays as it was");
    assert!(pack::queued(&b).unwrap().is_empty());
    // fixed: the next try finishes
    fake.s.lock().unwrap().tamper = None;
    let done = update_now(&b, &cb, &UpdateRequest { profile: pid.clone(), version_id: vid, consent: true, ..Default::default() }, &mut |_| Ok(false), &mut NoProgress).unwrap();
    assert_eq!(done.updated.unwrap().instance.version, "1.0.1");
}

/// While the game runs, a loaded mod whose Library folder changed (a mod wrote into it; on Windows the game runs mods
/// from the Library) is left alone: the waiting part writes only entries new to the Library, and the apply at Play, with
/// the game closed, puts the rest right. Whether the game runs is asked after the download (it may be started meanwhile).
#[test]
fn an_update_while_the_game_runs_writes_only_new_library_entries() {
    let t = tmp("upheld");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (b, cb, pid, g, vid) = loaded_friend(&t, &fake, &ep, &[]);
    let alpha = crate::profile::get(&b, &pid).unwrap().mods.kiln.iter().find(|m| m.id == "alpha").cloned().unwrap();
    let manifest = b.library_entry(ModKind::Kiln, "alpha", &alpha.version, &alpha.hash).unwrap().join("kiln.mod.json");
    let mut text = std::fs::read_to_string(&manifest).unwrap();
    text.push('\n');
    std::fs::write(&manifest, &text).unwrap();
    std::fs::File::options().write(true).open(&manifest).unwrap().set_modified(std::time::SystemTime::now() + std::time::Duration::from_secs(60)).unwrap();
    assert!(pack::lacking_of(&b, &pid).unwrap().ids().contains("alpha"), "alpha reads as changed in its Library folder");
    let before = mod_downloads(&fake).len();
    let gid = g.id.clone();
    let mut runs = |x: &GameInstall| {
        assert!(mod_downloads(&fake).len() > before, "asked whether the game runs only after the download");
        Ok(x.id == gid)
    };
    let done = update_now(&b, &cb, &UpdateRequest { profile: pid.clone(), version_id: vid, consent: true, ..Default::default() }, &mut runs, &mut NoProgress).unwrap();
    let w = done.waiting.expect("waiting");
    assert!(w.imported.iter().any(|r| r.id == "gamma"), "{:?}", w.imported);
    assert!(w.imported.iter().all(|r| r.id != "alpha"), "{:?}", w.imported);
    assert_eq!(std::fs::read_to_string(&manifest).unwrap(), text, "the folder the game runs alpha from is not written");
    assert!(!b.library().join(crate::library::CHANGED_DIR).exists(), "nothing of alpha was put aside either");
    // the game closed: Play applies it, alpha's own files back from the update's pack
    let applied = pack::apply_queued(&b, &pid, &mut |_| Ok(false), &mut NoProgress).unwrap();
    assert_eq!(applied.updated.unwrap().instance.version, "1.0.1");
    assert!(!pack::lacking_of(&b, &pid).unwrap().ids().contains("alpha"));
}

/// A waiting update that can never apply (its pack file gone, or no longer the one pinned) stops waiting with a plain
/// word instead of failing every Play, and the version the player had stays; a later update replaces a waiting one and
/// takes its thin pack along.
#[test]
fn a_waiting_update_that_can_never_apply_stops_waiting() {
    let t = tmp("upstale");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (b, cb, pid, g, v2) = loaded_friend(&t, &fake, &ep, &[]);
    let gid = g.id.clone();
    let game_file = game_profile(&g);
    let req = |v: &str| UpdateRequest { profile: pid.clone(), version_id: v.into(), consent: true, ..Default::default() };
    let thin = |b: &DataDirs| match pack::queued_of(b, &pid).expect("waiting").source {
        ModpackSource::Path { path, .. } => path,
        other => panic!("{other:?}"),
    };
    update_now(&b, &cb, &req(&v2), &mut |x: &GameInstall| Ok(x.id == gid), &mut NoProgress).unwrap();
    let first = thin(&b);
    assert!(first.is_file());
    // the creator's next version while the game still runs: it replaces the waiting one, whose thin pack goes
    let a = DataDirs::at(t.0.join("creator"));
    let apid = crate::profile::list(&a).unwrap().into_iter().find(|p| p.name == "Ember run").unwrap().id;
    add_mods(&a, &apid, &t.0, &["delta"]);
    let ca = Crucible::new(&ep, &fake, "0.2.0-dev").with_session(Some(KEY.into()));
    let v3 = share(&a, &ca, &ShareRequest { profile: apid, ..Default::default() }, None, &mut NoProgress).unwrap().version;
    let (v3, v3_version) = (v3.id, v3.version);
    update_now(&b, &cb, &req(&v3), &mut |x: &GameInstall| Ok(x.id == gid), &mut NoProgress).unwrap();
    let second = thin(&b);
    assert_ne!(first, second);
    assert!(!first.exists() && second.is_file(), "the replaced update's thin pack goes");
    // A completed retry replaces its predecessor only after its own file is ready.
    update_now(&b, &cb, &req(&v3), &mut |x: &GameInstall| Ok(x.id == gid), &mut NoProgress).unwrap();
    let retry = thin(&b);
    assert_ne!(retry, second);
    assert!(!second.exists() && retry.is_file());
    // its file changed since: Play says so once, the update stops waiting, the old version stays as it was
    std::fs::write(&retry, b"not that pack").unwrap();
    let e = pack::apply_queued(&b, &pid, &mut |_| Ok(false), &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::HashMismatch, "{e:?}");
    assert!(e.message.contains("stopped waiting") && e.message.contains("press Update again"), "{}", e.message);
    assert!(pack::queued_of(&b, &pid).is_none());
    assert!(!retry.exists());
    assert_eq!(pack::instance(&b, &pid).unwrap().unwrap().version, "1.0.0");
    assert_eq!(game_profile(&g), game_file);
    // its file gone: the same
    update_now(&b, &cb, &req(&v3), &mut |x: &GameInstall| Ok(x.id == gid), &mut NoProgress).unwrap();
    std::fs::remove_file(thin(&b)).unwrap();
    let e = pack::apply_queued(&b, &pid, &mut |_| Ok(false), &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::NotFound, "{e:?}");
    assert!(pack::queued(&b).unwrap().is_empty());
    assert_eq!(pack::apply_queued(&b, &pid, &mut |_| Ok(false), &mut NoProgress).unwrap_err().code, ErrorCode::NotFound, "nothing waits any more");
    // Update with the game closed still takes the newest version
    let done = update_now(&b, &cb, &req(&v3), &mut |_| Ok(false), &mut NoProgress).unwrap();
    assert_eq!(done.updated.unwrap().instance.version, v3_version);
}

/// A .kilnpack file of a newer version, updated from the launcher with the game closed and while it runs.
#[test]
fn a_newer_pack_file_updates_now_or_waits_for_the_game() {
    let t = tmp("upfile");
    let (a, pid) = creator(&t);
    let built1 = pack::build(&a, &pack::BuildRequest { profile: pid.clone(), version: "1.0.0".into(), ..Default::default() }, &t.0.join("out1"), &mut NoProgress).unwrap();
    let f = DataDirs::at(t.0.join("friend"));
    let fi = pack::install(&f, None, &pack::InstallRequest { source: ModpackSource::Path { path: built1.file.clone(), sha256: None }, consent: true, allow_http: false,
        name: None, optional: BTreeMap::new(), activate: None }, &mut NoProgress).unwrap();
    let g = client_game(&t, &f);
    crate::profile::activate(&f, &fi.profile.id, &g).unwrap();
    add_mods(&a, &pid, &t.0, &["gamma"]);
    let built2 = pack::build(&a, &pack::BuildRequest { profile: pid.clone(), version: "1.1.0".into(), ..Default::default() }, &t.0.join("out2"), &mut NoProgress).unwrap();
    let preview = pack::inspect(&f, &built2.file, None).unwrap();
    assert_eq!((preview.instance.as_deref(), preview.installed.as_deref(), preview.installed_version), (Some(fi.profile.id.as_str()), Some("1.0.0"), false));
    let req = pack::UpdateRequest { profile: fi.profile.id.clone(), source: ModpackSource::Path { path: built2.file.clone(), sha256: None }, consent: true,
        allow_http: false, optional: BTreeMap::new(), resolve: BTreeMap::new(), all: None, drop: Vec::new() };
    // while the game runs: gamma into the Library, the update waits (the file stays where the player has it)
    let w = pack::update_now(&f, &req, &mut |_| Ok(true), &mut NoProgress).unwrap();
    assert_eq!(w.waiting.as_ref().unwrap().version, "1.1.0");
    assert!(!game_profile(&g).contains("gamma"));
    assert_eq!(pack::queued(&f).unwrap().len(), 1);
    let applied = pack::apply_queued(&f, &fi.profile.id, &mut |_| Ok(false), &mut NoProgress).unwrap();
    assert_eq!(applied.updated.unwrap().instance.version, "1.1.0");
    assert!(game_profile(&g).contains("gamma"));
    assert!(built2.file.exists(), "the player's own file is never removed");
    // undo, then the update with the game closed: done at once, written into the game
    pack::undo(&f, &fi.profile.id).unwrap();
    let done = pack::update_now(&f, &req, &mut |_| Ok(false), &mut NoProgress).unwrap();
    assert_eq!(done.updated.as_ref().unwrap().instance.version, "1.1.0");
    assert!(done.updated.unwrap().imported.iter().all(|r| r.id != "alpha" && r.id != "beta"), "unchanged mods are not imported again");
    assert_eq!(done.activated.len(), 1);
    assert!(crate::profile::refresh_active(&f, &g).unwrap().is_none());
}


/// A mod shaped like a real one: `files` files of `bytes` in all (incompressible, like models and textures), a
/// kiln.mod.json, its first file the entry DLL. `salt` changes every byte (a new build of the mod).
fn shaped_mod(root: &Path, id: &str, version: &str, files: usize, bytes: u64, salt: u64) -> PathBuf {
    let d = root.join(format!("shaped/{id}-{version}"));
    let _ = std::fs::remove_dir_all(&d);
    std::fs::create_dir_all(d.join("assets/models")).unwrap();
    std::fs::write(d.join("kiln.mod.json"), format!(r#"{{ "id": "{id}", "version": "{version}", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "both" }}"#)).unwrap();
    let mut x: u64 = 0x9E37_79B9_7F4A_7C15 ^ salt ^ id.bytes().fold(0u64, |h, b| h.wrapping_mul(31).wrapping_add(b as u64));
    let each = (bytes / files.max(1) as u64).max(1);
    for i in 0..files {
        let name = if i == 0 { "M.dll".to_string() } else { format!("assets/models/part-{i:04}.glb") };
        let mut b = Vec::with_capacity(each as usize);
        while (b.len() as u64) < each {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            b.extend_from_slice(&x.to_le_bytes());
        }
        b.truncate(each as usize);
        std::fs::write(d.join(name), b).unwrap();
    }
    d
}

/// The mods of a big pack: our own mods' shapes (dressed-to-kill, kindred-flame, shaper, storage-terminal, kilnwarden,
/// large-watering-can as their 32.24 .kiln files hold them: files, unpacked bytes) and content mods of the size players'
/// packs carry (models, textures, music), 18 mods, about 118 MB in 880 files.
const SHAPES: &[(&str, usize, u64)] = &[
    ("dressed-to-kill", 11, 1_914_782), ("kiln-kindred-flame", 5, 253_909), ("kiln-shaper", 12, 2_649_230),
    ("kiln-storage-terminal", 30, 4_013_348), ("kilnwarden", 29, 6_571_348), ("large-watering-can", 4, 90_160),
    ("emberwood-models", 120, 24_000_000), ("isle-textures", 200, 30_000_000), ("fauna-pack", 60, 12_000_000),
    ("castle-kit", 80, 16_000_000), ("music-pack", 15, 18_000_000), ("ui-icons", 300, 3_000_000),
    ("tweaks-a", 3, 20_000), ("tweaks-b", 3, 20_000), ("tweaks-c", 3, 20_000), ("tweaks-d", 3, 20_000), ("tweaks-e", 3, 20_000), ("tweaks-f", 3, 20_000),
];

fn shaped_profile(dirs: &DataDirs, pid: &str, root: &Path, mods: &[(&str, &str, usize, u64, u64)]) {
    let paths: Vec<PathBuf> = mods.iter().map(|(id, v, n, b, salt)| shaped_mod(root, id, v, *n, *b, *salt)).collect();
    let r = crate::library::import(dirs, &paths, &mut NoProgress).unwrap();
    let mut p = crate::profile::get(dirs, pid).unwrap();
    p.mods.kiln.clear();
    for (id, v, ..) in mods {
        let lr = r.imported.iter().chain(&r.existing).find(|l| l.id == *id && l.version == *v).unwrap();
        p.mods.kiln.push(crate::profile::ProfileMod { id: lr.id.clone(), version: lr.version.clone(), hash: lr.hash.clone(), enabled: true });
    }
    crate::profile::save(dirs, &p).unwrap();
}

/// Progress that keeps when each step began (the timing test's "where the time goes").
struct Clock {
    t0: std::time::Instant,
    steps: Vec<(f64, String)>,
}
impl Clock {
    fn new() -> Clock {
        Clock { t0: std::time::Instant::now(), steps: Vec::new() }
    }
    fn ms(&self) -> f64 {
        self.t0.elapsed().as_secs_f64() * 1000.0
    }
    fn print(&self, what: &str) {
        eprintln!("TIMING {what}: {:.0} ms", self.ms());
        // each distinct step once, with the time it began (a download's per-mod lines folded into one)
        let mut last = String::new();
        for (at, m) in &self.steps {
            let key: String = m.split_whitespace().take(1).collect();
            if key != last {
                eprintln!("TIMING   {at:>8.0} ms  {m}");
                last = key;
            }
        }
    }
}
impl Progress for Clock {
    fn report(&mut self, _: Option<f32>, message: &str) {
        let at = self.ms();
        self.steps.push((at, message.to_string()));
    }
    fn stage(&mut self, id: &str) {
        let at = self.ms();
        self.steps.push((at, format!("[stage {id}]")));
    }
}

/// Where an update of a big pack spends its time (owner 12-06: "crucible pack updates need to be quicker"). Not a gate:
/// `cargo test -p kiln-manage --features full --lib crucible::tests::timing -- --ignored --nocapture` prints where the
/// time goes (0.2.0-dev.32.25 on win1: screen + Update 34 s before, 2.4 s after; a file's plan + update 23 s before,
/// 8.6 s after). A friend has version 1 of an 18-mod, ~118 MB pack; the
/// creator's version 2 updates two mods, adds one and removes one. Downloads over a modelled network: 60 ms a request,
/// 30 MB/s a connection.
#[test]
#[ignore]
fn timing_an_update_of_a_big_pack() {
    let t = tmp("timing");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let a = DataDirs::at(t.0.join("creator"));
    let pid = crate::profile::create(&a, "Big pack", None).unwrap().id;
    let v1: Vec<(&str, &str, usize, u64, u64)> = SHAPES.iter().map(|(id, n, b)| (*id, "1.0.0", *n, *b, 0)).collect();
    shaped_profile(&a, &pid, &t.0, &v1);
    let ca = Crucible::new(&ep, &fake, "0.2.0-dev").with_session(Some(KEY.into()));
    share(&a, &ca, &ShareRequest { profile: pid.clone(), ..Default::default() }, None, &mut NoProgress).unwrap();
    // the friend installs version 1 (Crucible), a second friend from the .kilnpack file
    let b = DataDirs::at(t.0.join("friend"));
    let cb = Crucible::new(&ep, &fake, "0.2.0-dev");
    *fake.net.lock().unwrap() = Some((std::time::Duration::from_millis(60), 30_000_000));
    let code = fake.s.lock().unwrap().packs.values().next().unwrap().0.clone();
    let (p, _) = preview(&b, &cb, &code, None).unwrap();
    let mut c = Clock::new();
    let ir = install(&b, &cb, None, &InstallRequest { target: p.version.id.clone(), consent: true, ..Default::default() }, None, false, &mut c).unwrap();
    c.print("install v1 from Crucible (reference)");
    let f = DataDirs::at(t.0.join("filefriend"));
    let built1 = pack::build(&a, &pack::BuildRequest { profile: pid.clone(), version: "1.0.0".into(), ..Default::default() }, &t.0.join("out1"), &mut NoProgress).unwrap();
    let fi = pack::install(&f, None, &pack::InstallRequest { source: ModpackSource::Path { path: built1.file.clone(), sha256: None }, consent: true, allow_http: false, name: None, optional: BTreeMap::new(), activate: None }, &mut NoProgress).unwrap();

    // version 2: storage-terminal and kilnwarden rebuilt, a new mod, tweaks-f gone
    let mut v2: Vec<(&str, &str, usize, u64, u64)> = v1.iter().filter(|m| m.0 != "tweaks-f").cloned().collect();
    for m in v2.iter_mut().filter(|m| m.0 == "kiln-storage-terminal" || m.0 == "kilnwarden") {
        m.1 = "1.1.0";
        m.4 = 7;
    }
    v2.push(("kiln-new-thing", "1.0.0", 6, 800_000, 0));
    shaped_profile(&a, &pid, &t.0, &v2);
    *fake.net.lock().unwrap() = None;
    share(&a, &ca, &ShareRequest { profile: pid.clone(), ..Default::default() }, None, &mut NoProgress).unwrap();
    *fake.net.lock().unwrap() = Some((std::time::Duration::from_millis(60), 30_000_000));

    let total = std::time::Instant::now();
    let c = Clock::new();
    let ups = updates(&b, &cb).unwrap();
    assert_eq!(ups.len(), 1);
    c.print("check for updates");
    let mut c = Clock::new();
    let plan = update_plan(&b, &cb, &ir.profile.id, &mut c).unwrap();
    c.print("open the update screen (update_plan)");
    assert_eq!(plan.plan.mods.updated.len(), 2);
    let mut c = Clock::new();
    let done = update(&b, &cb, &UpdateRequest { profile: ir.profile.id.clone(), version_id: plan.version_id.clone(), consent: true, ..Default::default() }, &mut c).unwrap();
    c.print("press Update (update)");
    assert_eq!(done.instance.version, "1.0.1");
    eprintln!("TIMING Crucible update, screen + Update: {:.0} ms", total.elapsed().as_secs_f64() * 1000.0);

    // the same version 2 as a .kilnpack file dropped on the launcher
    let built2 = pack::build(&a, &pack::BuildRequest { profile: pid.clone(), version: "1.0.1".into(), ..Default::default() }, &t.0.join("out2"), &mut NoProgress).unwrap();
    let total = std::time::Instant::now();
    let c = Clock::new();
    let fp = pack::plan_update(&f, &fi.profile.id, &built2.file, None, &BTreeMap::new()).unwrap();
    c.print("file: the update plan");
    assert_eq!(fp.mods.updated.len(), 2);
    let mut c = Clock::new();
    let fd = pack::update(&f, &pack::UpdateRequest { profile: fi.profile.id.clone(), source: ModpackSource::Path { path: built2.file.clone(), sha256: None }, consent: true,
        allow_http: false, optional: BTreeMap::new(), resolve: BTreeMap::new(), all: None, drop: Vec::new() }, &mut c).unwrap();
    c.print("file: the update");
    assert_eq!(fd.instance.version, "1.0.1");
    eprintln!("TIMING file update, plan + update: {:.0} ms", total.elapsed().as_secs_f64() * 1000.0);
    let cache: u64 = walk_size(&b.root.join("crucible/packs"));
    eprintln!("TIMING assembled packs kept in <data>/crucible/packs: {} MB", cache / 1_000_000);
}

fn walk_size(p: &Path) -> u64 {
    std::fs::read_dir(p).into_iter().flatten().flatten().map(|e| {
        let m = e.metadata().unwrap();
        if m.is_dir() { walk_size(&e.path()) } else { m.len() }
    }).sum()
}

#[test]
fn review_refused_download_rename_cleans_its_partial() {
    let t = tmp("download-existing-folder");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let bytes = b"file".to_vec();
    let sha = crate::hash::sha256_hex(&bytes);
    fake.s.lock().unwrap().files.insert(format!("blob:{sha}"), bytes.clone());
    let c = Crucible::new(&ep, &fake, "0");
    let dest = t.0.join("cache").join(&sha);
    std::fs::create_dir_all(&dest).unwrap();
    let f = StoredFile { sha256: sha, size: bytes.len() as u64, url: None };
    assert!(c.download(None, "blob", &f, &dest, &mut |_| {}).is_err());
    assert_eq!(std::fs::read_dir(dest.parent().unwrap()).unwrap().count(), 1);
    assert!(dest.is_dir());
}

/// Two downloads of one file into the content-addressed cache (two launcher processes, or the launcher and kilnctl, share
/// the data folder): neither truncates, takes or deletes the other's partial file. One fixed `<file>.part` let the second
/// download truncate the first one's bytes, rename them away when it finished, or delete them when it failed.
#[test]
fn a_download_leaves_another_download_of_the_same_file_alone() {
    use sha2::Digest;
    let t = tmp("download-part");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let bytes = b"the blob's own bytes, as Crucible's CDN serves them".to_vec();
    let sha = crate::hash::hex(sha2::Sha256::digest(&bytes).as_slice());
    fake.s.lock().unwrap().files.insert(format!("blob:{sha}"), bytes.clone());
    let c = Crucible::new(&ep, &fake, "0");
    let dest = t.0.join("cache").join("b").join(&sha);
    std::fs::create_dir_all(dest.parent().unwrap()).unwrap();
    // the other download, half way: its partial file under the name a download used to take
    let other = crate::util::with_suffix(&dest, ".part");
    std::fs::write(&other, b"the other download's first half").unwrap();
    let f = StoredFile { sha256: sha.clone(), size: bytes.len() as u64, url: None };
    c.download(None, "blob", &f, &dest, &mut |_| {}).unwrap();
    assert_eq!(std::fs::read(&dest).unwrap(), bytes);
    assert_eq!(std::fs::read(&other).ok().as_deref(), Some(&b"the other download's first half"[..]), "the other download's partial file was taken");
    // a failed download cleans up its own partial file only
    std::fs::remove_file(&dest).unwrap();
    fake.s.lock().unwrap().tamper = Some(sha.clone());
    assert_eq!(c.download(None, "blob", &f, &dest, &mut |_| {}).unwrap_err().code, ErrorCode::HashMismatch);
    assert_eq!(std::fs::read(&other).ok().as_deref(), Some(&b"the other download's first half"[..]), "a failed download deleted the other's partial file");
    let left: Vec<_> = std::fs::read_dir(dest.parent().unwrap()).unwrap().map(|e| e.unwrap().file_name()).collect();
    assert_eq!(left.len(), 1, "a download left its own partial file behind: {left:?}");
}

#[test]
fn review_failed_retry_keeps_the_same_profiles_queued_file() {
    let t = tmp("same-queued");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (dirs, c, pid, g, vid) = loaded_friend(&t, &fake, &ep, &[]);
    let req = UpdateRequest { profile: pid.clone(), version_id: vid, consent: true, ..Default::default() };
    let first = update_now(&dirs, &c, &req, &mut |x| Ok(x.id == g.id), &mut NoProgress).unwrap();
    assert!(first.waiting.is_some());
    let retry = update_now(&dirs, &c, &req, &mut |_| Err(Error::invalid("could not check the game")), &mut NoProgress);
    assert!(retry.is_err());
    let applied = pack::apply_queued(&dirs, &pid, &mut |_| Ok(false), &mut NoProgress).unwrap();
    assert_eq!(applied.updated.unwrap().instance.version, "1.0.1");
}

#[test]
fn review_move_a_legacy_queue_can_share_one_file_between_profiles() {
    let t = tmp("legacy-queue");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (b, cb, pid, g, vid) = loaded_friend(&t, &fake, &ep, &[]);
    let v1 = pack::instance(&b, &pid).unwrap().unwrap().crucible.unwrap().version.unwrap();
    let other = install(&b, &cb, None, &InstallRequest { target: v1, consent: true, play: Some(false), ..Default::default() },
        None, false, &mut NoProgress).unwrap().profile.id;
    update_now(&b, &cb, &UpdateRequest { profile: pid.clone(), version_id: vid.clone(), consent: true, ..Default::default() },
        &mut |x| Ok(x.id == g.id), &mut NoProgress).unwrap();
    let mut q = pack::queued_of(&b, &pid).unwrap();
    let shared = root(&b).join("packs").join(format!("{vid}.update.kilnpack"));
    let ModpackSource::Path { path, .. } = &mut q.source else { panic!("expected a local update") };
    std::fs::rename(&*path, &shared).unwrap();
    *path = shared.clone();
    pack::queue(&b, &pid, &q).unwrap();
    pack::queue(&b, &other, &q).unwrap();
    pack::unqueue(&b, &other);
    assert!(shared.is_file(), "33.39 queued this same file for both profiles");
    let applied = pack::apply_queued(&b, &pid, &mut |_| Ok(false), &mut NoProgress).unwrap();
    assert_eq!(applied.updated.unwrap().instance.version, "1.0.1");
    assert!(!shared.exists());
}

#[test]
fn review_move_an_unreadable_queue_is_not_an_abandoned_download() {
    let t = tmp("held-queue");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (b, cb, pid, g, vid) = loaded_friend(&t, &fake, &ep, &[]);
    update_now(&b, &cb, &UpdateRequest { profile: pid.clone(), version_id: vid, consent: true, ..Default::default() },
        &mut |x| Ok(x.id == g.id), &mut NoProgress).unwrap();
    let ModpackSource::Path { path, .. } = pack::queued_of(&b, &pid).unwrap().source else { panic!("expected a local update") };
    let pd = b.profile(&pid).join(pack::INSTANCE_DIR);
    for file in [pack::QUEUED_FILE, pack::INSTANCE_FILE] {
        let record = pd.join(file);
        let bytes = std::fs::read(&record).unwrap();
        std::fs::write(&record, b"{").unwrap();
        drop_leftovers(&b, SystemTime::now() + std::time::Duration::from_secs(90000));
        std::fs::write(&record, bytes).unwrap();
        assert!(path.is_file(), "lost a queued update when {file} could not be read");
    }
    let applied = pack::apply_queued(&b, &pid, &mut |_| Ok(false), &mut NoProgress).unwrap();
    assert_eq!(applied.updated.unwrap().instance.version, "1.0.1");
}

/// A launcher that is killed leaves a partial download or a put-together update under a name nothing uses again. They go
/// after a day; a newer one (another process may be writing it), a stored file and an update a profile waits for stay.
#[test]
fn leftovers_of_a_killed_run_go_after_a_day() {
    let t = tmp("leftovers");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (dirs, c, pid, g, vid) = loaded_friend(&t, &fake, &ep, &[]);
    let waiting = update_now(&dirs, &c, &UpdateRequest { profile: pid.clone(), version_id: vid, consent: true, ..Default::default() },
        &mut |x| Ok(x.id == g.id), &mut NoProgress).unwrap();
    assert!(waiting.waiting.is_some());
    let day = std::time::Duration::from_secs(24 * 3600 + 60);
    let make = |rel: &str, old: bool| {
        let p = root(&dirs).join(rel);
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        std::fs::write(&p, b"half").unwrap();
        if old {
            std::fs::File::options().write(true).open(&p).unwrap().set_modified(SystemTime::now() - day).unwrap();
        }
        p
    };
    let gone = [make("cache/f/a.zip.1.part", true), make("cache/l/a.zip.2.part", true), make("cache/b/a.3.part", true),
        make("packs/v.4.update.kilnpack", true), make("packs/v.5.plan.kilnpack", true)];
    let stay = [make("cache/f/b.zip.6.part", false), make("cache/f/b.zip", true), make("packs/v.7.update.kilnpack", false),
        make("packs/v.client.kilnpack", true)];
    drop_leftovers(&dirs, SystemTime::now());
    assert!(gone.iter().all(|p| !p.exists()), "{gone:?}");
    assert!(stay.iter().all(|p| p.is_file()), "{stay:?}");
    // the update that waits is days old by now, and still there for the next Play
    drop_leftovers(&dirs, SystemTime::now() + day);
    let applied = pack::apply_queued(&dirs, &pid, &mut |_| Ok(false), &mut NoProgress).unwrap();
    assert_eq!(applied.updated.unwrap().instance.version, "1.0.1");
}

/// Two profiles of one pack (a pack installed twice): an update of the second to the version the first waits for (its game
/// runs) leaves the first's waiting update alone. Both used `<version>.update.kilnpack`: the second's update wrote over the
/// first's thin pack and deleted it when done, and the first's next Play found its update gone.
#[test]
fn an_update_of_another_profile_to_the_same_version_leaves_a_waiting_update_alone() {
    let t = tmp("upqueue-two");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (b, cb, pid, g, vid) = loaded_friend(&t, &fake, &ep, &[]);
    let v1 = pack::instance(&b, &pid).unwrap().unwrap().crucible.and_then(|c| c.version).expect("the installed version");
    let second = install(&b, &cb, None, &InstallRequest { target: v1, consent: true, play: Some(false), ..Default::default() }, None, false, &mut NoProgress)
        .unwrap().profile.id;
    assert_ne!(second, pid);
    let gid = g.id.clone();
    let waiting = update_now(&b, &cb, &UpdateRequest { profile: pid.clone(), version_id: vid.clone(), consent: true, ..Default::default() },
        &mut |x| Ok(x.id == gid), &mut NoProgress).unwrap();
    assert!(waiting.waiting.is_some(), "the first profile's game runs: its update waits");
    let now = update_now(&b, &cb, &UpdateRequest { profile: second.clone(), version_id: vid.clone(), consent: true, ..Default::default() },
        &mut |_| Ok(false), &mut NoProgress).unwrap();
    assert_eq!(now.updated.as_ref().unwrap().instance.version, "1.0.1");
    let applied = pack::apply_queued(&b, &pid, &mut |_| Ok(false), &mut NoProgress).unwrap();
    assert_eq!(applied.updated.as_ref().unwrap().instance.version, "1.0.1");
    assert!(pack::queued(&b).unwrap().is_empty());
}

#[test]
fn pack_review_stop_during_confirmation_and_expired_sign_in() {
    let (expired, asked, _) = finish_after("expired-signin", &[(504, ""), (401, "expired")], true, SOON, None);
    assert_eq!((expired.unwrap_err().code, asked), (ErrorCode::AuthFailed, 2));
    let (stopped, asked, _) = finish_after("cancel-confirm", &[(204, "")], true, SOON, Some(CHECKING));
    assert_eq!((stopped.unwrap_err().code, asked), (ErrorCode::Canceled, 1));
}

#[test]
fn pack_review_an_oversized_http_request_is_not_a_deleted_pack() {
    let e = refusal(413, b"");
    assert!(is_over_limit(&e), "{e}");
}

#[test]
fn pack_review_a_bad_upload_total_is_refused() {
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let c = Crucible::new(&ep, &fake, "0");
    let index = serde_json::from_value(serde_json::json!({"format":2, "kind":"pack", "id":"test", "name":"Test", "version":"1.0.0", "mods":[]})).unwrap();
    let files = ShareFiles { index, paths: BTreeMap::new(), total: 1 };
    let plan = [Upload { size: u64::MAX, ..Default::default() }, Upload { size: 1, ..Default::default() }];
    assert_eq!(send(&c, &plan, &files, "stop", &mut NoProgress).unwrap_err().code, ErrorCode::Network);
    assert!(fake.sent().is_empty());
}

#[test]
fn pack_review_expiry_after_upload_resumes_the_same_version() {
    let t = tmp("expired-confirmation");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (dirs, profile) = creator(&t);
    let c = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    let req = ShareRequest { profile, ..Default::default() };
    fake.s.lock().unwrap().completes.push_back((401, "expired"));
    assert_eq!(share(&dirs, &c, &req, None, &mut NoProgress).unwrap_err().code, ErrorCode::AuthFailed);
    let pending = shared(&dirs, &req.profile).unwrap().unwrap();
    assert!(pending.pending);
    let resumed = share(&dirs, &c, &req, None, &mut NoProgress).unwrap();
    assert_eq!((pending.pack.id, pending.version.id), (resumed.pack.id, resumed.version.id));
    let state = fake.s.lock().unwrap();
    assert_eq!((state.packs.len(), state.versions.len()), (1, 1));
}

#[test]
fn pack_review_overrides_are_bounded_before_collecting_cached_bytes() {
    let t = tmp("cached-overrides");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (a, pid) = creator(&t);
    let c = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    share(&a, &c, &ShareRequest { profile: pid.clone(), ..Default::default() }, None, &mut NoProgress).unwrap();
    let mut ix = shared_all(&a).profiles[&pid].index.clone();
    let dir = root(&a).join("cache/b");
    std::fs::create_dir_all(&dir).unwrap();
    let bytes = vec![0u8; pack::MAX_OVERRIDE as usize + 1];
    let sha256 = crate::hash::sha256_hex(&bytes);
    std::fs::write(dir.join(&sha256), bytes).unwrap();
    let entry = pack::PackOverride { path: "mod.ini".into(), side: Default::default(), mode: crate::modpack::merge::OverrideMode::Ini, sha256, size: None };
    ix.overrides = vec![entry.clone()];
    assert!(override_blobs(&a, &c, &ix, &Value::Null, &mut 0).is_err());
    ix.overrides = (0..17).map(|i| pack::PackOverride { path: format!("mod{i}.ini"), size: Some(pack::MAX_OVERRIDE), ..entry.clone() }).collect();
    assert!(pack::check_index(&ix).is_err());
}
