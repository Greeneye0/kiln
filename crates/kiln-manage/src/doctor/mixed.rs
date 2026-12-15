//! Steam can update one archive while leaving Kiln's last output beside it (#306).
//! Never restore the pair, the seal or any containers. The receipt proves one displacement,
//! Steam proves both resulting files, and only a confirmed Doctor repair can write anything.

use super::*;
use crate::engine_mods::refuse_symlink_path;
use crate::hash::{sha256_file, sha256_hex};
use std::fs::{self, File};
use std::io::Read;

const RECEIPT: &str = "kiln/eml/ownership/enshrouded.json";
const BOOT: &str = "kiln/data/boot-gamedata";

fn changed() -> Error {
    Error::new(ErrorCode::Conflict, "The game data or its ownership changed. Check again or verify the game files in Steam.")
}

fn regular(game: &Path, name: &str) -> Result<PathBuf> {
    let p = game_file(game, name)?.ok_or_else(changed)?;
    if !fs::symlink_metadata(&p)?.is_file() {
        return Err(changed());
    }
    Ok(p)
}

fn regular_dir(game: &Path, name: &str) -> Result<PathBuf> {
    let p = game_file(game, name)?.ok_or_else(changed)?;
    if !fs::symlink_metadata(&p)?.is_dir() {
        return Err(changed());
    }
    Ok(p)
}

// Match the byte string used by bootsnap/bootdata/snapshot.py, including non-UTF8 bytes.
fn version(path: &Path) -> Result<Vec<u8>> {
    let mut bytes = Vec::new();
    File::open(path)?.take(65536).read_to_end(&mut bytes)?;
    if bytes.len() < 24 || &bytes[..4] != b"KFC4" { return Err(changed()); }
    let at = 16u64 + u32::from_le_bytes(bytes[16..20].try_into().unwrap()) as u64;
    let len = u32::from_le_bytes(bytes[20..24].try_into().unwrap()) as u64;
    if len == 0 || at + len > bytes.len() as u64 { return Err(changed()); }
    Ok(bytes[at as usize..(at + len) as usize].to_vec())
}

fn baseline_header_differs(game: &Path, steam_sha1: [u8; 20]) -> bool {
    let Some(doc) = quick::small_json::<serde_json::Value>(game, "enshrouded.kfc.baseline.json") else {
        return false;
    };
    if doc["scheme"] != "kiln-sf-baseline 1" || doc["target"] != "enshrouded" {
        return false;
    }
    let Some(recorded) = doc["files"]["header"]["sha1"].as_str().filter(|s| s.len() == 40) else {
        return false;
    };
    let expected: String = steam_sha1.iter().map(|b| format!("{b:02x}")).collect();
    !recorded.eq_ignore_ascii_case(&expected)
}

// A version is a pre-Play hint only. The full page always checks Steam's hashes.
// Normal EML and ShroudForge passes preserve the KFC4 build tag verbatim. Any version difference
// (update, rollback, branch switch) means the backup is stale. When tags match, ShroudForge's
// baseline record can still flag a same-tag hotfix so the caller verifies the backup header hash.
pub(super) fn stale_version(game: &Path, steam_header_sha1: Option<[u8; 20]>) -> Option<bool> {
    let read = |name| regular(game, name).and_then(|p| version(&p)).ok();
    let live = read(DATA_FILES[0])?;
    let saved = read(BACKUP_FILES[0])?;
    if live != saved {
        return Some(true);
    }
    if steam_header_sha1.is_some_and(|sha1| baseline_header_differs(game, sha1)) {
        return None;
    }
    Some(false)
}

fn mods(game: &Path) -> String {
    let Some(profile) = quick::small_json::<crate::profile::ProfileFile>(game, crate::paths::game::PROFILE)
        .filter(|p| p.format == 1) else { return String::new() };
    let mut seen = std::collections::BTreeSet::new();
    let mut names = Vec::new();
    let mut push = |id: &str| {
        if !id.is_empty() && seen.insert(id.to_owned()) {
            names.push(id.to_owned());
        }
    };
    for m in profile.mods.eml.iter().filter(|m| m.enabled) {
        push(&m.id);
    }
    for m in profile.mods.shroudforge.iter().filter(|m| m.enabled) {
        push(&m.id);
    }
    for id in &profile.eml_runtime {
        if !profile.eml_runtime_blocked.contains_key(id) {
            push(id);
        }
    }
    names.join(", ")
}

pub(super) fn add_mods(game: &Path, f: &mut DoctorFinding) {
    include_names(mods(game), f);
}

fn include_names(names: String, f: &mut DoctorFinding) {
    if !names.is_empty() {
        f.text.push_str(&format!(" Affected mods include {names}."));
        f.args.insert("mods".into(), names);
    }
}

pub(super) fn failed_backup(game: &Path) -> bool {
    let Some(state) = quick::small_json::<serde_json::Value>(game, crate::prestart::EML_JSON) else {
        return false;
    };
    if let Some(boot) = quick::small_json::<serde_json::Value>(game, crate::paths::game::BOOT_JSON)
        && let (Some(a), Some(b)) = (boot["pid"].as_u64(), state["pid"].as_u64())
        && a != b
    {
        return false;
    }
    state["phase"] == "failed" && state["error"].as_str()
        .is_some_and(|e| e.contains("create_backup:") && e.contains("Verify the game files in Steam"))
}

#[derive(Deserialize, Serialize, PartialEq, Eq)]
struct Digest { size: u64, sha256: String }

// The completed format-1 receipt written by kiln-eml's ownership.rs. Never consult a legacy
// change cache, a write-ahead generation, an unproven destination or a receipt-supplied path.
#[derive(Deserialize)]
struct Receipt {
    format: u32,
    stem: String,
    files: BTreeMap<String, Digest>,
    backups: BTreeMap<String, Digest>,
    previous: Option<serde_json::Value>,
    #[serde(default)]
    unproven: Vec<String>,
}

fn receipt(game: &Path) -> Result<(Receipt, String)> {
    let bytes = read_bounded(&regular(game, RECEIPT)?, 16 << 20)?.ok_or_else(changed)?;
    let r: Receipt = serde_json::from_slice(&bytes)?;
    if r.format != 1 || r.stem != "enshrouded" || r.previous.is_some() || !r.unproven.is_empty()
        || !DATA_FILES.iter().all(|&n| r.files.contains_key(n)) || !r.backups.contains_key(BACKUP_FILES[0])
        || r.files.keys().any(|n| !DATA_FILES.contains(&n.as_str()) && !n.strip_prefix("enshrouded_")
            .and_then(|s| s.strip_suffix(".dat")).is_some_and(|s| !s.is_empty() && s.bytes().all(|b| b.is_ascii_digit())))
        || r.files.values().chain(r.backups.values()).any(|d| crate::hash::hash8(&d.sha256).is_none() || d.sha256.len() != 64)
    {
        return Err(changed());
    }
    Ok((r, sha256_hex(&bytes)))
}

#[derive(Serialize, PartialEq, Eq)]
struct Steam {
    build: String,
    depots: Vec<(String, String)>,
    pair: [(u64, [u8; 20]); 2],
}

impl Steam {
    fn read(input: &ScanInput<'_>) -> Result<Self> {
        let install = input.install;
        let lib = install.library.as_ref().ok_or_else(changed)?;
        let (app, text) = depot::app_record(lib, crate::CLIENT_APP_ID)?.ok_or_else(changed)?;
        if install.kind != GameKind::Client || install.app_id != app.app_id || app.updating
            || app.state_flags & crate::steam::STATE_FULLY_INSTALLED == 0
            || !crate::winpath::same_folder(&app.install_dir, &install.path)
        {
            return Err(changed());
        }
        let roots;
        let steam = match input.roots {
            Some(s) => s,
            None => { roots = crate::steam::roots()?; &roots }
        };
        let depot::Installed::Known { build: Some(build), files } = depot::installed_all(lib, app.app_id, steam) else {
            return Err(changed());
        };
        if app.build_id.as_ref() != Some(&build) || !build.bytes().all(|b| b.is_ascii_digit())
            || depot::app_record(lib, app.app_id)?.as_ref().map(|(_, t)| t) != Some(&text) {
            return Err(changed());
        }
        let entry = |n: &str| {
            let file = files.get(n).filter(|f| f.size > 0).ok_or_else(changed)?;
            Ok::<_, Error>((file.size, file.sha1.ok_or_else(changed)?))
        };
        Ok(Self { build, depots: depot::installed_depots(&text), pair: [entry(DATA_FILES[0])?, entry(DATA_FILES[1])?] })
    }

    fn verify(&self, game: &Path, name: &str, i: usize) -> Result<()> {
        let (size, hash) = self.pair[i];
        if fs::metadata(regular(game, name)?)?.len() != size || file_facts(game, name, true)? != Some((size, Some(hash))) {
            return Err(changed());
        }
        Ok(())
    }
}

// A cook made before the failed EML start can be reused after repair: the cache key
// contains the executable SHA-256 and header version, but no digest of the resources.
// Bind only that exact key and its index to the preview. Other builds are left alone.
fn snapshot(game: &Path) -> Result<Option<(String, String)>> {
    if game_file(game, BOOT)?.is_none() { return Ok(None); }
    regular_dir(game, BOOT)?;
    let version = version(&regular(game, DATA_FILES[0])?)?;
    let exe = regular(game, "enshrouded.exe")?;
    if fs::metadata(&exe)?.len() > 256 << 20 { return Err(changed()); }
    let hash = sha256_file(&exe)?.0;
    let key = sha256_hex(&[hash.as_bytes(), b"\n", &version].concat())[..32].to_owned();
    let dir = format!("{BOOT}/{key}");
    if game_file(game, &dir)?.is_none() { return Ok(None); }
    regular_dir(game, &dir)?;
    let index = read_bounded(&regular(game, &format!("{dir}/index.json"))?, 16 << 20)?.ok_or_else(changed)?;
    let json: serde_json::Value = serde_json::from_slice(&index)?;
    if json["format"] != 1 || json["key"] != key || json["exeSha256"] != hash {
        return Err(changed());
    }
    Ok(Some((dir, sha256_hex(&index))))
}

#[derive(Serialize)]
pub(super) struct Plan {
    member: usize,
    steam: Steam,
    receipt: String,
    owned: Digest,
    snapshot: Option<(String, String)>,
    mods: String,
}

impl Plan {
    pub(super) fn read(input: &ScanInput<'_>, member: usize) -> Result<Self> {
        let game = &input.install.path;
        let (mut r, receipt) = receipt(game)?;
        let live = DATA_FILES[member];
        let other = 1 - member;
        let owned = r.files.remove(live).ok_or_else(changed)?;
        let file = regular(game, live)?;
        if fs::metadata(&file)?.len() != owned.size || owned.size == 0
            || game_file(game, ".enshrouded.shroudforge-stage/pending.json")?.is_some()
            || game_file(game, "enshrouded.kfc.prepared.json")?.is_some()
            || crate::restore_data::shroudforge_writes(game)?.is_some()
        {
            return Err(changed());
        }
        let steam = Steam::read(input)?;
        steam.verify(game, DATA_FILES[other], other)?;
        // Require exactly one surviving EML output. A matching pair is the normal modded state.
        let peer = &r.files[DATA_FILES[other]];
        let (size, hash) = steam.pair[member];
        if (peer.size == steam.pair[other].0 && sha256_file(&regular(game, DATA_FILES[other])?)?.0 == peer.sha256)
            || (owned.size == size && file_facts(game, live, true)? == Some((size, Some(hash))))
            || sha256_file(&file)? != (owned.sha256.clone(), owned.size)
        {
            return Err(changed());
        }
        steam.verify(game, BACKUP_FILES[member], member)?;
        Ok(Self { member, steam, receipt, owned, snapshot: snapshot(game)?, mods: mods(game) })
    }

    fn token(&self) -> String {
        token_of(&["repair-eml".into(), serde_json::to_string(self).expect("plan serializes")])
    }

    pub(super) fn finding(&self) -> DoctorFinding {
        let name = DATA_FILES[self.member];
        let backup = BACKUP_FILES[self.member];
        let mut changes = vec![Change { op: ChangeOp::RestoreEml, path: name.into(), to: Some(backup.into()), size: Some(self.owned.size), line: None }];
        let mut lines = vec![format!("Keep {name} in Kiln Doctor's backups and copy {backup} to {name}. Check both game files against Steam again.")];
        let mut args = BTreeMap::from([("reason".into(), "mixed".into()), ("file".into(), name.into()), ("backupFile".into(), backup.into())]);
        if let Some((dir, _)) = &self.snapshot {
            changes.push(Change { op: ChangeOp::Move, path: dir.clone(), to: None, size: None, line: None });
            lines.push(format!("Move {dir} to Kiln Doctor's backups so OnBoot can rebuild it."));
            args.insert("snapshot".into(), dir.clone());
        }
        let mut f = DoctorFinding {
            id: "game-data-not-steam".into(), check: Check::GameData, level: Level::Problem,
            title: "One EML file remains after a game update.".into(),
            text: lines.join(" "),
            args,
            fix: Some(Fix { kind: FixKind::Doctor, action: Some("repair-eml".into()), changes, lines,
                undo: false, game_closed: true, version: None, page: None, steps: vec![], token: self.token(), blocked: None }),
        };
        include_names(self.mods.clone(), &mut f);
        f
    }
}

fn writer_lock_at(game: &Path, path: &Path, busy: &str) -> Result<File> {
    refuse_symlink_path(game, path)?;
    let file = fs::OpenOptions::new().read(true).write(true).create(true).truncate(false).open(path)?;
    file.try_lock().map_err(|_| refused(busy))?;
    Ok(file)
}

fn guards(game: &Path) -> Result<Vec<File>> {
    let mut locks = vec![crate::restore_data::guard(game)?];
    if game_file(game, "shroudforge/config")?.is_some() {
        let cfg = regular_dir(game, "shroudforge/config")?;
        locks.push(writer_lock_at(
            game,
            &cfg.join(".shroudforge-write.lock"),
            "Another program is preparing the game's data. Wait for it to finish.",
        )?);
    }
    if game_file(game, BOOT)?.is_some() {
        let dir = regular_dir(game, BOOT)?;
        // Use the producer's own lock (_output_root in bootsnap).
        #[cfg(unix)]
        {
            let folder = File::open(dir)?;
            folder.try_lock().map_err(|_| refused("The OnBoot game data is being prepared."))?;
            locks.push(folder);
        }
        #[cfg(windows)]
        {
            locks.push(writer_lock_at(game, &dir.join(".producer.lock"), "The OnBoot game data is being prepared.")?);
        }
    }
    Ok(locks)
}

fn cleanup_unused_backup(backup_dir: &Path, staged: &Path) {
    let _ = fs::remove_file(staged);
    let _ = fs::remove_dir(backup_dir.join("files"));
    let _ = fs::remove_file(backup_dir.join("record.json"));
    let _ = fs::remove_dir(backup_dir);
}

pub(super) fn repair(input: &ScanInput<'_>, rec: &mut RepairRecord, token: &str) -> Result<()> {
    let game = &input.install.path;
    let _guards = guards(game)?;
    let member = DATA_FILES.iter().position(|&s| rec.changes.first().is_some_and(|c| c.op == ChangeOp::RestoreEml && c.path == s))
        .ok_or_else(changed)?;
    let plan = Plan::read(input, member)?;
    if for_game(input.install, &plan.token()) != token { return Err(changed()); }
    let name = DATA_FILES[member];
    rec.summary = format!("Restored {name} from its verified backup and checked both game files against Steam.");
    rec.files.push(MovedFile {
        from: name.into(), backup: format!("{BACKUPS}/{}/files/{name}", rec.id),
        size: plan.owned.size, sha256: plan.owned.sha256.clone(),
    });
    transaction::store_eml(game, rec)?;
    plan.apply(input, rec)
}

#[cfg(test)]
thread_local! {
    pub(super) static AFTER_PUBLISH: std::cell::Cell<Option<fn(&Path)>> = const { std::cell::Cell::new(None) };
}

impl Plan {
    fn still_current(&self, input: &ScanInput<'_>) -> Result<()> {
        let game = &input.install.path;
        transaction::idle(input.install)?;
        if Steam::read(input)? != self.steam || receipt(game)?.1 != self.receipt || mods(game) != self.mods
            || game_file(game, ".enshrouded.shroudforge-stage/pending.json")?.is_some()
            || game_file(game, "enshrouded.kfc.prepared.json")?.is_some()
            || crate::restore_data::shroudforge_writes(game)?.is_some()
        {
            return Err(changed());
        }
        Ok(())
    }

    fn apply(&self, input: &ScanInput<'_>, rec: &mut RepairRecord) -> Result<()> {
        use transaction::move_new;
        let game = &input.install.path;
        let i = self.member;
        let root = format!("{BACKUPS}/{}", rec.id);
        let backup_dir = game.join(&root);
        let stage = format!("{root}/staged");
        let staged = game.join(&stage);
        let saved = rec.files[0].backup.clone();
        let kept = game.join(&saved);
        let cached = game.join(format!("{root}/boot-gamedata"));

        let preflight = (|| -> Result<(PathBuf, Option<PathBuf>)> {
            let live = regular(game, DATA_FILES[i])?;
            let source = regular(game, BACKUP_FILES[i])?;
            let snap_path = match &self.snapshot {
                Some((name, _)) => Some(regular_dir(game, name)?),
                None => None,
            };
            refuse_symlink_path(game, &staged)?;
            let mut output = File::create_new(&staged)?;
            std::io::copy(&mut File::open(source)?.take(self.steam.pair[i].0.saturating_add(1)), &mut output)?;
            output.sync_all()?;
            drop(output);
            self.steam.verify(game, &stage, i)?;
            self.steam.verify(game, DATA_FILES[1 - i], 1 - i)?;
            if snapshot(game)? != self.snapshot { return Err(changed()); }
            self.still_current(input)?;
            Ok((live, snap_path))
        })();
        let (live, snap_path) = match preflight {
            Ok(paths) => paths,
            Err(e) => {
                cleanup_unused_backup(&backup_dir, &staged);
                rec.files.clear();
                return Err(e);
            }
        };

        let mut archived = false;
        let mut displaced = false;
        let mut published = false;
        let result = (|| {
            if let Some(ref snap) = snap_path {
                refuse_symlink_path(game, &cached)?;
                move_new(snap, &cached)?;
                archived = true;
            }
            // Never replace a new arrival. Check the actual bytes moved before publishing.
            move_new(&live, &kept)?;
            displaced = true;
            if sha256_file(&regular(game, &saved)?)? != (self.owned.sha256.clone(), self.owned.size) { return Err(changed()); }
            move_new(&regular(game, &stage)?, &live)?;
            published = true;
            #[cfg(unix)]
            {
                let _ = crate::durable::flush_dir(game);
                if let Some(parent) = kept.parent() {
                    let _ = crate::durable::flush_dir(parent);
                }
            }
            #[cfg(test)]
            AFTER_PUBLISH.with(|f| { if let Some(hook) = f.take() { hook(game); } });
            for (n, name) in DATA_FILES.iter().enumerate() { self.steam.verify(game, name, n)?; }
            self.still_current(input)?;
            transaction::push_history(game, rec.clone())
        })();
        if let Err(e) = result {
            // Only take our own verified copy back out. Never overwrite a new file or snapshot.
            let mut failed = published && (regular(game, &saved).and_then(|p| sha256_file(&p)).ok()
                != Some((self.owned.sha256.clone(), self.owned.size))
                || self.steam.verify(game, DATA_FILES[i], i).and_then(|_| move_new(&live, &staged)).is_err());
            if displaced && !failed && move_new(&kept, &live).is_err() { failed = true; }
            if archived && let Some(ref snap) = snap_path
                && move_new(&cached, snap).is_err() { failed = true; }
            if failed {
                rec.files.retain(|m| game.join(&m.backup).is_file());
                return Err(refused(format!("Could not put every file back. Check {root} and verify in Steam before playing. {}", e.message)));
            }
            cleanup_unused_backup(&backup_dir, &staged);
            rec.files.clear();
            return Err(e);
        }
        Ok(())
    }
}
