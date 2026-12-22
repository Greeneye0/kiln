//! Update checks from Crucible packs (crate::crucible::mod_updates) against the fake service of the parent module: a
//! candidate from a pack the player installed, from the public search, none for a mod with a source of its own, none
//! for a version that is not higher, an install refused until the player's second yes unless the copy comes from a pack
//! they installed with the same known authors, nothing asked offline or with Crucible off, how often Crucible is asked
//! (intervals, turns, a 429) and the prune of kept indexes.

use super::{endpoints, tmp, Fake, Tmp, KEY};
use crate::crucible::mod_updates::{self, CrucibleProvider, InstallRequest, MIN_ASK_SECS, MIN_REFRESH_SECS};
use crate::crucible::{share, Crucible, Endpoints, ShareRequest};
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::task::NoProgress;
use crate::updates::coordinator::{self, CheckOptions, CheckReport, UpdateProvider};
use crate::updates::{ModUpdateStatus, Provider, SourceOrigin, UnknownReason, UpdateState};
use crate::ErrorCode;
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime};

const NOW: i64 = 1_800_000_000;

fn opts() -> CheckOptions {
    CheckOptions { offline: false, refresh: false, automatic: false, now: NOW, api_version: "0.2.3".into() }
}

/// A Kiln mod folder: its manifest names these authors; `extra` goes into the manifest as it is.
fn mod_dir(root: &Path, id: &str, version: &str, authors: &[&str], extra: &str) -> PathBuf {
    let d = root.join(format!("{id}-{version}-{}", authors.join("_")));
    std::fs::create_dir_all(&d).unwrap();
    let authors = serde_json::to_string(authors).unwrap();
    let name = format!("{}{}", id[..1].to_uppercase(), &id[1..]);
    std::fs::write(d.join("kiln.mod.json"), format!(r#"{{ "id": "{id}", "name": "{name}", "version": "{version}", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "both", "authors": {authors}{extra} }}"#)).unwrap();
    std::fs::write(d.join("M.dll"), format!("{id} {version} {}", "x".repeat(2000))).unwrap();
    d
}

/// A Kiln mod packaged as `<id>.kiln` (what mod_package imports): its manifest names these authors.
fn package(root: &Path, id: &str, version: &str, authors: &[&str]) -> PathBuf {
    use std::io::Write;
    let d = root.join(format!("{id}-{version}-pkg"));
    std::fs::create_dir_all(&d).unwrap();
    let path = d.join(format!("{id}.kiln"));
    let authors = serde_json::to_string(authors).unwrap();
    let mut z = zip::ZipWriter::new(std::fs::File::create(&path).unwrap());
    z.start_file("kiln.mod.json", zip::write::SimpleFileOptions::default()).unwrap();
    z.write_all(format!(r#"{{ "id": "{id}", "name": "Alpha", "version": "{version}", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "both", "authors": {authors} }}"#).as_bytes()).unwrap();
    z.start_file("M.dll", zip::write::SimpleFileOptions::default()).unwrap();
    z.write_all(format!("{id} {version} {}", "x".repeat(2000)).as_bytes()).unwrap();
    z.finish().unwrap();
    path
}

/// The words of every search sent since `from`.
fn searches(fake: &Fake, from: usize) -> Vec<String> {
    fake.sent()[from..].iter().filter_map(|x| x.split_once("/search?q=").map(|(_, q)| q.to_string())).collect()
}

/// Sets a file's mtime this long ago.
fn age(path: &Path, secs: u64) {
    std::fs::File::options().write(true).open(path).unwrap().set_modified(SystemTime::now() - Duration::from_secs(secs)).unwrap();
}

fn import(dirs: &DataDirs, paths: &[PathBuf]) -> Vec<crate::library::LibraryRef> {
    let r = crate::library::import(dirs, paths, &mut NoProgress).unwrap();
    r.imported.into_iter().chain(r.existing).collect()
}

/// The creator's profile with these mods in it.
fn add_to_profile(dirs: &DataDirs, pid: &str, paths: &[PathBuf]) {
    let refs = import(dirs, paths);
    let mut p = crate::profile::get(dirs, pid).unwrap();
    for lr in refs {
        p.mods.kiln.push(crate::profile::ProfileMod { id: lr.id.clone(), version: lr.version.clone(), hash: lr.hash.clone(), enabled: true });
    }
    crate::profile::save(dirs, &p).unwrap();
}

fn creator(t: &Tmp, paths: &[PathBuf]) -> (DataDirs, String) {
    let dirs = DataDirs::at(t.0.join("creator"));
    let p = crate::profile::create(&dirs, "Ember run", None).unwrap();
    add_to_profile(&dirs, &p.id, paths);
    (dirs, p.id)
}

/// Shares the creator's profile: (pack id, version id).
fn shared(a: &DataDirs, pid: &str, c: &Crucible) -> (String, String) {
    let r = share(a, c, &ShareRequest { profile: pid.into(), ..Default::default() }, None, &mut NoProgress).unwrap();
    (r.pack.id, r.version.id)
}

fn of<'a>(r: &'a CheckReport, id: &str) -> &'a ModUpdateStatus {
    r.mods.iter().find(|m| m.library_ref.id == id).unwrap_or_else(|| panic!("no status for {id}"))
}

fn check(dirs: &DataDirs, p: &dyn UpdateProvider, o: &CheckOptions) -> CheckReport {
    coordinator::check(dirs, &[p], o, &mut NoProgress).unwrap()
}

fn has_version(dirs: &DataDirs, id: &str, version: &str) -> bool {
    crate::library::list(dirs, Some(ModKind::Kiln)).unwrap().iter().any(|e| e.id == id && e.versions.iter().any(|v| v.version == version))
}

#[test]
fn a_newer_version_in_an_installed_pack_is_offered_and_installs_into_the_library() {
    let t = tmp("mu-installed");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let ca = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    let src = t.0.join("src");
    let (a, pid) = creator(&t, &[mod_dir(&src, "gamma", "1.0.0", &["Ember"], "")]);
    let (pack_id, v1) = shared(&a, &pid, &ca);

    // the player installs the pack (gamma), and has alpha 1.0.0 of their own, with no update source
    let b = DataDirs::at(t.0.join("player"));
    let cb = Crucible::new(&ep, &fake, "0");
    crate::crucible::install(&b, &cb, None, &crate::crucible::InstallRequest { target: v1, consent: true, ..Default::default() }, None, false, &mut NoProgress).unwrap();
    import(&b, &[mod_dir(&t.0.join("own"), "alpha", "1.0.0", &["Ember"], ""), mod_dir(&t.0.join("own"), "beta", "1.0.0", &[], "")]);
    // the creator puts alpha 1.1.0 (the same authors) and beta 1.1.0 (nobody named, as the player's) into the pack
    add_to_profile(&a, &pid, &[mod_dir(&src, "alpha", "1.1.0", &["Ember"], ""), mod_dir(&src, "beta", "1.1.0", &[], "")]);
    let (_, v2) = shared(&a, &pid, &ca);

    let before = fake.sent().len();
    let provider = CrucibleProvider::new(&b, Crucible::new(&ep, &fake, "0"));
    let r = check(&b, &provider, &opts());
    let alpha = of(&r, "alpha");
    assert_eq!((alpha.state, alpha.candidate_version.as_deref(), alpha.installed_version.as_str()), (UpdateState::Available, Some("1.1.0"), "1.0.0"));
    assert!(alpha.is_consistent());
    let s = alpha.source.as_ref().unwrap();
    assert_eq!((s.provider, s.origin, s.authenticated), (Provider::Crucible, SourceOrigin::Crucible, false));
    let cr = s.crucible.as_ref().unwrap();
    assert_eq!((cr.pack_id.as_str(), cr.version_id.as_str(), cr.creator.as_deref(), cr.installed), (pack_id.as_str(), v2.as_str(), Some("Emberfox"), true));
    assert_eq!(s.destination, cr.pack_name);
    assert!(alpha.page_url.as_deref().is_some_and(|u| u.starts_with("https://frostdev.io/kiln/crucible/")), "{:?}", alpha.page_url);
    let sha = alpha.candidate_identity.as_ref().and_then(|c| c.artifact_sha256.clone()).unwrap();
    assert_eq!(sha.len(), 64);
    // gamma: the same version as the pack's; the pack's own layer: never a candidate
    assert_eq!(of(&r, "gamma").state, UpdateState::Unsupported);
    assert!(r.mods.iter().filter(|m| m.library_ref.id.starts_with("pack.")).all(|m| m.state == UpdateState::Unsupported));
    // alpha and beta were found in the installed pack: only gamma (nothing newer there) was looked up by search
    let sent: Vec<String> = fake.sent()[before..].to_vec();
    assert_eq!(sent.iter().filter(|x| x.contains("/search")).count(), 1, "{sent:?}");
    // nothing was downloaded or installed by the check
    assert!(!sent.iter().any(|x| x.contains("/f/")), "{sent:?}");
    assert!(!has_version(&b, "alpha", "1.1.0"));

    // the player's Install of a copy from a pack they installed that names the same authors: no second yes. The archive
    // goes from the CDN into the Crucible cache, then the Library
    let req = InstallRequest { kind: ModKind::Kiln, id: "alpha".into(), version_id: v2.clone(), sha256: sha.clone(), accept_authors: false };
    let done = mod_updates::install(&b, &cb, &req, &mut NoProgress).unwrap();
    assert_eq!((done.from.version.as_str(), done.library_ref.version.as_str(), done.imported, done.authors_changed), ("1.0.0", "1.1.0", true, false));
    assert!(done.downloaded > 0);
    assert!(b.root.join("crucible/cache/f").join(format!("{sha}.zip")).is_file());
    assert!(has_version(&b, "alpha", "1.1.0") && has_version(&b, "alpha", "1.0.0"));
    // an archive that is not the one the notice named is refused
    let e = mod_updates::install(&b, &cb, &InstallRequest { sha256: "0".repeat(64), ..req }, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::NotFound);
    // installed: the newest version is the pack's, nothing newer is offered
    let r = check(&b, &provider, &opts());
    assert_eq!((of(&r, "alpha").state, of(&r, "alpha").installed_version.as_str()), (UpdateState::Unsupported, "1.1.0"));

    // beta: the same pack, but neither version names anyone: equal "nobody"s prove nothing, so a second yes
    let beta = of(&r, "beta");
    assert_eq!((beta.state, beta.candidate_version.as_deref()), (UpdateState::Available, Some("1.1.0")));
    let sha = beta.candidate_identity.as_ref().and_then(|c| c.artifact_sha256.clone()).unwrap();
    let req = InstallRequest { kind: ModKind::Kiln, id: "beta".into(), version_id: v2, sha256: sha, accept_authors: false };
    let e = mod_updates::install(&b, &cb, &req, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Conflict, "{e:?}");
    assert_eq!(e.detail, Some(serde_json::json!({ "installed": null, "candidate": null, "reason": "unknown" })));
    assert!(!has_version(&b, "beta", "1.1.0"));
    let done = mod_updates::install(&b, &cb, &InstallRequest { accept_authors: true, ..req }, &mut NoProgress).unwrap();
    assert!(done.imported && done.authors_changed);
}

/// A public pack that carries the newer version of a mod the player has (no installed pack). Its manifest names other
/// authors: the install is refused until the player says yes to that as well.
#[test]
fn a_public_pack_found_by_search_is_shown_with_its_credit_and_other_authors_need_a_second_yes() {
    let t = tmp("mu-search");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let ca = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    let (a, pid) = creator(&t, &[mod_dir(&t.0.join("src"), "alpha", "1.1.0", &["Mallory"], "")]);
    let (pack_id, vid) = shared(&a, &pid, &ca);
    {
        let mut s = fake.s.lock().unwrap();
        s.public.insert(pack_id.clone());
        for m in s.versions.get_mut(&vid).unwrap().2["mods"].as_array_mut().unwrap() {
            m["credit"] = serde_json::json!({ "author": "Mallory", "source": "https://example.com/alpha" });
        }
    }
    let b = DataDirs::at(t.0.join("player"));
    import(&b, &[mod_dir(&t.0.join("own"), "alpha", "1.0.0", &["Ember"], "")]);

    let before = fake.sent().len();
    let provider = CrucibleProvider::new(&b, Crucible::new(&ep, &fake, "0"));
    let r = check(&b, &provider, &opts());
    let alpha = of(&r, "alpha");
    assert_eq!((alpha.state, alpha.candidate_version.as_deref()), (UpdateState::Available, Some("1.1.0")));
    let cr = alpha.source.as_ref().unwrap().crucible.clone().unwrap();
    assert_eq!((cr.pack_id.as_str(), cr.installed, cr.creator.as_deref()), (pack_id.as_str(), false, Some("Emberfox")));
    let credit = cr.credit.unwrap();
    assert_eq!((credit.author.as_str(), credit.source.as_str()), ("Mallory", "https://example.com/alpha"));
    assert!(cr.size > 0);
    assert!(fake.sent()[before..].iter().any(|x| x.contains("/search")), "the public search was asked");
    // the index is kept by its version id: a later check searches again but reads no index again, and renews the kept
    // index's mtime (the prune goes by last use: a 40-day-old file that is still used stays)
    let kept = b.root.join("crucible/indexes").join(format!("{vid}.json"));
    age(&kept, 40 * 24 * 3600);
    let before = fake.sent().len();
    check(&b, &provider, &CheckOptions { now: NOW + MIN_ASK_SECS, ..opts() });
    assert_eq!(searches(&fake, before), ["Alpha"]);
    assert!(!fake.sent()[before..].iter().any(|x| x.contains("/m/")), "{:?}", &fake.sent()[before..]);
    assert!(kept.is_file() && std::fs::metadata(&kept).unwrap().modified().unwrap() > SystemTime::now() - Duration::from_secs(3600));

    let cb = Crucible::new(&ep, &fake, "0");
    let sha = alpha.candidate_identity.as_ref().unwrap().artifact_sha256.clone().unwrap();
    let req = InstallRequest { kind: ModKind::Kiln, id: "alpha".into(), version_id: vid, sha256: sha, accept_authors: false };
    let e = mod_updates::install(&b, &cb, &req, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Conflict, "{e:?}");
    assert_eq!(e.detail, Some(serde_json::json!({ "installed": ["ember"], "candidate": ["mallory"], "reason": "authors" })));
    assert!(!has_version(&b, "alpha", "1.1.0"), "nothing went into the Library");
    let done = mod_updates::install(&b, &cb, &InstallRequest { accept_authors: true, ..req }, &mut NoProgress).unwrap();
    assert!(done.authors_changed && done.imported);
    assert!(has_version(&b, "alpha", "1.1.0"));
}

#[test]
fn a_mod_with_its_own_source_and_versions_that_are_not_higher_get_no_candidate() {
    let t = tmp("mu-none");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let ca = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    let src = t.0.join("src");
    let (a, pid) = creator(&t, &[mod_dir(&src, "alpha", "1.1.0", &["Ember"], ""), mod_dir(&src, "beta", "1.0.0", &["Ember"], ""),
        mod_dir(&src, "delta", "2.0.0", &["Ember"], "")]);
    let (pack_id, vid) = shared(&a, &pid, &ca);
    fake.s.lock().unwrap().public.insert(pack_id);
    let b = DataDirs::at(t.0.join("player"));
    let own = t.0.join("own");
    import(&b, &[
        // its manifest names a GitHub repository: checked there, never against a pack
        mod_dir(&own, "delta", "1.0.0", &["Ember"], r#", "updates": { "provider": "github", "repository": "ember/delta" }"#),
        // the same version as the pack's (other bytes), and a higher one
        mod_dir(&own, "alpha", "1.1.0", &["Someone"], ""),
        mod_dir(&own, "beta", "2.0.0", &["Ember"], ""),
    ]);
    let provider = CrucibleProvider::new(&b, Crucible::new(&ep, &fake, "0"));
    let before = fake.sent().len();
    let r = check(&b, &provider, &opts());
    let delta = of(&r, "delta");
    assert_eq!((delta.source.as_ref().unwrap().provider, delta.state), (Provider::Github, UpdateState::Disabled), "its own provider, off here");
    assert_eq!(of(&r, "alpha").state, UpdateState::Unsupported);
    assert_eq!(of(&r, "beta").state, UpdateState::Unsupported);
    // alpha and beta were looked up; delta, with a source of its own, was not
    let sent = fake.sent()[before..].to_vec();
    assert_eq!(sent.iter().filter(|x| x.contains("/search")).count(), 2, "{sent:?}");
    // the install of a mod with its own source is refused, whatever a pack carries
    let sha = crate::crucible::Crucible::new(&ep, &fake, "0").index(&vid).unwrap().0.mods.iter().find(|m| m.id == "delta").unwrap().file.clone().unwrap().sha256;
    let e = mod_updates::install(&b, &Crucible::new(&ep, &fake, "0"), &InstallRequest { kind: ModKind::Kiln, id: "delta".into(), version_id: vid, sha256: sha, accept_authors: true }, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Refused);
    assert!(!has_version(&b, "delta", "2.0.0"));
}

#[test]
fn offline_or_with_crucible_off_nothing_is_asked() {
    let t = tmp("mu-offline");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let ca = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    let (a, pid) = creator(&t, &[mod_dir(&t.0.join("src"), "alpha", "1.1.0", &["Ember"], "")]);
    let (pack_id, _) = shared(&a, &pid, &ca);
    fake.s.lock().unwrap().public.insert(pack_id);
    let b = DataDirs::at(t.0.join("player"));
    import(&b, &[mod_dir(&t.0.join("own"), "alpha", "1.0.0", &["Ember"], "")]);
    let provider = CrucibleProvider::new(&b, Crucible::new(&ep, &fake, "0"));

    // offline, nothing found before: no request, no candidate
    let before = fake.sent().len();
    let r = check(&b, &provider, &CheckOptions { offline: true, ..opts() });
    assert_eq!(fake.sent().len(), before);
    assert_eq!(of(&r, "alpha").state, UpdateState::Unsupported);

    // Crucible off in this build (no signing key): no request either, online or not
    let off = Endpoints { keys: Vec::new(), ..ep.clone() };
    let none = CrucibleProvider::new(&b, Crucible::new(&off, &fake, "0"));
    assert!(!none.enabled());
    let r = check(&b, &none, &opts());
    assert_eq!(fake.sent().len(), before);
    assert_eq!(of(&r, "alpha").state, UpdateState::Unsupported);

    // online once: found; offline afterwards: the same answer from what was found, no request; a day later, stale
    let r = check(&b, &provider, &opts());
    assert_eq!(of(&r, "alpha").state, UpdateState::Available);
    let before = fake.sent().len();
    let again = check(&b, &provider, &CheckOptions { offline: true, now: NOW + 60, ..opts() });
    assert_eq!(fake.sent().len(), before);
    assert_eq!((of(&again, "alpha").state, of(&again, "alpha").stale), (UpdateState::Available, false));
    let later = check(&b, &provider, &CheckOptions { offline: true, now: NOW + 3 * 24 * 3600, ..opts() });
    assert_eq!((of(&later, "alpha").state, of(&later, "alpha").stale), (UpdateState::Available, true));
    assert!(of(&later, "alpha").is_consistent());
    // the daily check does not ask again about a mod asked within the day
    check(&b, &provider, &CheckOptions { automatic: true, now: NOW + 120, ..opts() });
    assert_eq!(fake.sent().len(), before);
    // with Crucible off, even what was found before is not shown
    let r = check(&b, &none, &CheckOptions { offline: true, ..opts() });
    assert_eq!(of(&r, "alpha").state, UpdateState::Unsupported);
}

/// (0.2.0-dev.32.37) A stranger's public pack whose copy names the original authors (anyone can write them into a
/// manifest) still needs the second yes: it is no pack the player installed. Nothing enters the Library before it.
#[test]
fn a_public_pack_that_copies_the_authors_still_needs_the_second_yes() {
    let t = tmp("mu-copied");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let ca = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    let (a, pid) = creator(&t, &[mod_dir(&t.0.join("src"), "alpha", "1.1.0", &["Ember"], "")]);
    let (pack_id, vid) = shared(&a, &pid, &ca);
    fake.s.lock().unwrap().public.insert(pack_id);
    let b = DataDirs::at(t.0.join("player"));
    import(&b, &[mod_dir(&t.0.join("own"), "alpha", "1.0.0", &["Ember"], "")]);
    let provider = CrucibleProvider::new(&b, Crucible::new(&ep, &fake, "0"));
    let r = check(&b, &provider, &opts());
    let alpha = of(&r, "alpha");
    assert_eq!((alpha.state, alpha.source.as_ref().unwrap().crucible.as_ref().unwrap().installed), (UpdateState::Available, false));
    let sha = alpha.candidate_identity.as_ref().unwrap().artifact_sha256.clone().unwrap();
    let cb = Crucible::new(&ep, &fake, "0");
    let req = InstallRequest { kind: ModKind::Kiln, id: "alpha".into(), version_id: vid, sha256: sha, accept_authors: false };
    let e = mod_updates::install(&b, &cb, &req, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Conflict, "{e:?}");
    assert_eq!(e.detail, Some(serde_json::json!({ "installed": ["ember"], "candidate": ["ember"], "reason": "not-installed" })));
    assert!(!has_version(&b, "alpha", "1.1.0"), "nothing went into the Library");
    let done = mod_updates::install(&b, &cb, &InstallRequest { accept_authors: true, ..req }, &mut NoProgress).unwrap();
    assert!(done.imported && !done.authors_changed);
    assert!(has_version(&b, "alpha", "1.1.0"));
}

/// (0.2.0-dev.32.37) Packaged `.kiln` mods on both sides: the authors come out of the packages, so a copy from a pack
/// the player installed with the same authors installs without a second yes (before, a package's archive read as
/// "nobody named" when it had no kiln.mod.json at its root).
#[test]
fn a_packaged_mod_from_an_installed_pack_with_the_same_authors_installs_without_a_second_yes() {
    let t = tmp("mu-package");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let ca = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    let src = t.0.join("src");
    let (a, pid) = creator(&t, &[mod_dir(&src, "gamma", "1.0.0", &["Ember"], "")]);
    let (_, v1) = shared(&a, &pid, &ca);
    let b = DataDirs::at(t.0.join("player"));
    let cb = Crucible::new(&ep, &fake, "0");
    crate::crucible::install(&b, &cb, None, &crate::crucible::InstallRequest { target: v1, consent: true, ..Default::default() }, None, false, &mut NoProgress).unwrap();
    import(&b, &[package(&t.0.join("own"), "alpha", "1.0.0", &["Ember"])]);
    add_to_profile(&a, &pid, &[package(&src, "alpha", "1.1.0", &["ember"])]);
    let (_, v2) = shared(&a, &pid, &ca);
    let provider = CrucibleProvider::new(&b, Crucible::new(&ep, &fake, "0"));
    let r = check(&b, &provider, &opts());
    let alpha = of(&r, "alpha");
    assert_eq!((alpha.state, alpha.candidate_version.as_deref()), (UpdateState::Available, Some("1.1.0")));
    let sha = alpha.candidate_identity.as_ref().unwrap().artifact_sha256.clone().unwrap();
    let req = InstallRequest { kind: ModKind::Kiln, id: "alpha".into(), version_id: v2, sha256: sha.clone(), accept_authors: false };
    let done = mod_updates::install(&b, &cb, &req, &mut NoProgress).unwrap();
    assert!(done.imported && !done.authors_changed, "{done:?}");
    assert!(has_version(&b, "alpha", "1.1.0"));
    // the stored archive carries the package itself
    let archive = zip::ZipArchive::new(std::fs::File::open(b.root.join("crucible/cache/f").join(format!("{sha}.zip"))).unwrap()).unwrap();
    let names: Vec<String> = archive.file_names().filter_map(|n| n.ok()).map(|n| n.into_owned()).collect();
    assert!(names.iter().any(|n| n == "alpha.kiln"), "{names:?}");
}

/// (0.2.0-dev.32.37) A check the player starts reuses an answer from the last ten minutes; `refresh` asks sooner, never
/// within a minute.
#[test]
fn a_manual_check_reuses_recent_answers_and_refresh_waits_a_minute() {
    let t = tmp("mu-interval");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let b = DataDirs::at(t.0.join("player"));
    import(&b, &[mod_dir(&t.0.join("own"), "alpha", "1.0.0", &["Ember"], ""), mod_dir(&t.0.join("own"), "beta", "1.0.0", &["Ember"], "")]);
    let provider = CrucibleProvider::new(&b, Crucible::new(&ep, &fake, "0"));
    let at = |now: i64, refresh: bool| {
        let before = fake.sent().len();
        check(&b, &provider, &CheckOptions { now, refresh, ..opts() });
        searches(&fake, before).len()
    };
    assert_eq!(at(NOW, false), 2);
    assert_eq!(at(NOW + 60, false), 0, "within ten minutes: the answer remembered");
    assert_eq!(at(NOW + MIN_REFRESH_SECS - 1, true), 0, "refresh within a minute: still the answer remembered");
    assert_eq!(at(NOW + MIN_REFRESH_SECS, true), 2, "refresh after a minute asks");
    assert_eq!(at(NOW + MIN_REFRESH_SECS + MIN_ASK_SECS - 1, false), 0);
    assert_eq!(at(NOW + MIN_REFRESH_SECS + MIN_ASK_SECS, false), 2);
}

/// (0.2.0-dev.32.37) With more mods than one check searches, the least recently asked go first (never asked first):
/// every mod gets its turn.
#[test]
fn searches_take_turns_least_recently_asked_first() {
    let t = tmp("mu-turns");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let b = DataDirs::at(t.0.join("player"));
    let own = t.0.join("own");
    import(&b, &[mod_dir(&own, "alpha", "1.0.0", &["Ember"], ""), mod_dir(&own, "beta", "1.0.0", &["Ember"], ""), mod_dir(&own, "gamma", "1.0.0", &["Ember"], "")]);
    let mut provider = CrucibleProvider::new(&b, Crucible::new(&ep, &fake, "0"));
    provider.search_mods = 1;
    let mut got = Vec::new();
    for n in 0..4 {
        let before = fake.sent().len();
        check(&b, &provider, &CheckOptions { now: NOW + n * MIN_ASK_SECS, ..opts() });
        got.extend(searches(&fake, before));
    }
    assert_eq!(got, ["Alpha", "Beta", "Gamma", "Alpha"]);
}

/// (0.2.0-dev.32.37) A 429 from Crucible ends the asking for this check, as an unreachable Crucible does: the mods not
/// asked keep what an earlier check found, marked stale (rate limited). Before, it counted as "nothing found".
#[test]
fn a_429_stops_the_asking_and_keeps_earlier_answers() {
    let t = tmp("mu-429");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let ca = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    let (a, pid) = creator(&t, &[mod_dir(&t.0.join("src"), "alpha", "1.1.0", &["Ember"], "")]);
    let (pack_id, _) = shared(&a, &pid, &ca);
    fake.s.lock().unwrap().public.insert(pack_id);
    let b = DataDirs::at(t.0.join("player"));
    import(&b, &[mod_dir(&t.0.join("own"), "alpha", "1.0.0", &["Ember"], ""), mod_dir(&t.0.join("own"), "beta", "1.0.0", &["Ember"], "")]);
    let provider = CrucibleProvider::new(&b, Crucible::new(&ep, &fake, "0"));
    assert_eq!(of(&check(&b, &provider, &opts()), "alpha").state, UpdateState::Available);

    fake.s.lock().unwrap().limit_search = true;
    let before = fake.sent().len();
    let r = check(&b, &provider, &CheckOptions { now: NOW + MIN_ASK_SECS, ..opts() });
    assert_eq!(searches(&fake, before), ["Alpha"], "nothing asked after the 429");
    let alpha = of(&r, "alpha");
    assert_eq!((alpha.state, alpha.stale, alpha.reason), (UpdateState::Available, true, Some(UnknownReason::RateLimited)));
    assert!(alpha.is_consistent());
    // what was found is still remembered: an offline read shows it, not stale within the day
    let again = check(&b, &provider, &CheckOptions { offline: true, now: NOW + MIN_ASK_SECS + 1, ..opts() });
    assert_eq!((of(&again, "alpha").state, of(&again, "alpha").stale), (UpdateState::Available, false));
    // the 429 is remembered: for ten minutes no check asks, `refresh` included (it never gets around a request limit)
    fake.s.lock().unwrap().limit_search = false;
    let before = fake.sent().len();
    let r = check(&b, &provider, &CheckOptions { refresh: true, now: NOW + 2 * MIN_ASK_SECS - 1, ..opts() });
    assert_eq!(fake.sent().len(), before, "{:?}", &fake.sent()[before..]);
    assert_eq!((of(&r, "alpha").state, of(&r, "alpha").reason), (UpdateState::Available, Some(UnknownReason::RateLimited)));
    // then the asking goes on (both were last asked at the same time: Library order)
    let r = check(&b, &provider, &CheckOptions { now: NOW + 2 * MIN_ASK_SECS, ..opts() });
    assert_eq!(searches(&fake, before), ["Alpha", "Beta"]);
    assert_eq!((of(&r, "alpha").state, of(&r, "alpha").stale), (UpdateState::Available, false));
}

/// (0.2.0-dev.32.37) The end of a check prunes `<data>/crucible/indexes/`: unused for 30 days, or beyond the newest
/// few. A prune that fails never fails the check.
#[test]
fn a_check_prunes_old_and_surplus_indexes() {
    let t = tmp("mu-prune");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let b = DataDirs::at(t.0.join("player"));
    import(&b, &[mod_dir(&t.0.join("own"), "alpha", "1.0.0", &["Ember"], "")]);
    let dir = b.root.join("crucible/indexes");
    std::fs::create_dir_all(&dir).unwrap();
    for (name, secs) in [("pv_a", 3600), ("pv_b", 2 * 3600), ("pv_c", 3 * 3600), ("pv_old", 40 * 24 * 3600)] {
        std::fs::write(dir.join(format!("{name}.json")), "{}").unwrap();
        age(&dir.join(format!("{name}.json")), secs);
    }
    let mut provider = CrucibleProvider::new(&b, Crucible::new(&ep, &fake, "0"));
    provider.keep_indexes = 2;
    check(&b, &provider, &opts());
    let mut left: Vec<String> = std::fs::read_dir(&dir).unwrap().flatten().map(|e| e.file_name().to_string_lossy().into_owned()).collect();
    left.sort();
    assert_eq!(left, ["pv_a.json", "pv_b.json"]);
    // a folder that cannot be read: the check goes on
    std::fs::remove_dir_all(&dir).unwrap();
    std::fs::write(&dir, "not a folder").unwrap();
    let r = coordinator::check(&b, &[&provider], &CheckOptions { now: NOW + MIN_ASK_SECS, ..opts() }, &mut NoProgress);
    assert!(r.is_ok(), "{r:?}");
}

/// The same candidate through [`crate::updates::apply`]: planned, fetched by [`mod_updates::install`] and switched in
/// the player's own profile.
#[cfg(feature = "mod-updates")]
#[test]
fn an_update_from_a_pack_goes_into_the_profile() {
    use crate::updates::apply::{self, Ctx, Outcome, Source, Wanted};
    let t = tmp("mu-apply");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let ca = Crucible::new(&ep, &fake, "0").with_session(Some(KEY.into()));
    let src = t.0.join("src");
    let (a, pid) = creator(&t, &[mod_dir(&src, "gamma", "1.0.0", &["Ember"], "")]);
    let (_, v1) = shared(&a, &pid, &ca);

    let b = DataDirs::at(t.0.join("player"));
    let cb = Crucible::new(&ep, &fake, "0");
    crate::crucible::install(&b, &cb, None, &crate::crucible::InstallRequest { target: v1, consent: true, ..Default::default() }, None, false, &mut NoProgress).unwrap();
    let main = crate::profile::create(&b, "Main", None).unwrap().id;
    add_to_profile(&b, &main, &[mod_dir(&t.0.join("own"), "alpha", "1.0.0", &["Ember"], "")]);
    add_to_profile(&a, &pid, &[mod_dir(&src, "alpha", "1.1.0", &["Ember"], "")]);
    shared(&a, &pid, &ca);

    let provider = CrucibleProvider::new(&b, Crucible::new(&ep, &fake, "0"));
    let checked = check(&b, &provider, &CheckOptions { now: crate::util::now_unix(), ..opts() });
    let ctx = Ctx { dirs: &b, game: None, github: &fake, nexus: None, crucible: Some(&cb), running: &|_| Ok(false) };
    let wanted = [Wanted { status: of(&checked, "alpha").clone(), confirmed: false }];
    let plan = apply::plan(&ctx, &main, &wanted, &mut NoProgress).unwrap();
    assert!(plan.blocked.is_empty(), "{:?}", plan.blocked);
    assert!(matches!(plan.groups[0].mods[0].source, Source::Crucible { .. }), "{plan:?}");
    assert!(!has_version(&b, "alpha", "1.1.0"), "a plan downloads nothing");

    let out = apply::update(&ctx, &plan, None, &mut NoProgress).unwrap();
    assert!(matches!(&out[..], [Outcome::Updated(_)]), "{out:?}");
    let alpha = crate::profile::get(&b, &main).unwrap().mods.kiln.into_iter().find(|m| m.id == "alpha").unwrap();
    assert_eq!(alpha.version, "1.1.0");
    assert!(has_version(&b, "alpha", "1.0.0"), "the old version stays");
}
