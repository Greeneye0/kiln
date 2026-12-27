//! Run one confirmed repair. Keep the original INI out of the scan, MCP and support report.
//! A record id binds Undo to the exact changes shown, even if history is edited while a dialog is open.

use super::*;
use crate::engine_mods::refuse_symlink_path;
use crate::util::{io_at, write_atomic_exclusive};
use std::fs;

const MAX_SNAPSHOT: u64 = 8 << 20;
const MAX_HISTORY: u64 = 32 << 20;

fn write_record(path: &Path, bytes: &[u8], max: u64) -> Result<()> {
    if bytes.len() as u64 > max {
        return Err(refused("This repair record is too large. Kiln Doctor cannot save it safely."));
    }
    write_atomic_exclusive(path, bytes)
}

fn read_record<T: serde::de::DeserializeOwned>(path: &Path, max: u64) -> Result<Option<T>> {
    let Some(bytes) = read_bounded(path, max)? else { return Ok(None) };
    Ok(Some(serde_json::from_slice(bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&bytes))?))
}

fn changed() -> Error {
    Error::new(ErrorCode::Conflict, "Something changed since the check. Check again and review the changes.")
}

pub(super) fn idle(install: &GameInstall) -> Result<()> {
    if let Some(p) = crate::proc::check_game(install)? {
        return Err(Error::new(ErrorCode::GameRunning, format!("Close {} (pid {}) first.", install.exe, p.pid)));
    }
    if steam_state(install)? {
        return Err(Error::new(ErrorCode::SteamUpdating, "Wait for Steam to finish updating or checking the game's files."));
    }
    Ok(())
}

fn lock(install: &GameInstall) -> Result<crate::state::HeldLock> {
    idle(install)?;
    let guard = crate::state::lock_game(&install.path, std::time::Duration::from_secs(3), &|| false)?
        .ok_or_else(|| refused("Kiln's game folder is missing. Check the installation on Runtime."))?;
    idle(install)?;
    Ok(guard)
}

#[derive(Default, Serialize, Deserialize)]
struct Backup {
    nonce: String,
    chain: Option<(String, String)>,
    // Only R2 has live chain targets. R3 requires them to be absent, including at Undo.
    targets: BTreeMap<String, String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    registry: Vec<compat::RegistryBackup>,
}

impl Backup {
    fn id(&self, install: &GameInstall, rec: &RepairRecord) -> Result<String> {
        let mut plan = rec.clone();
        plan.id.clear();
        for file in &mut plan.files {
            file.backup.clear(); // derived from id, checked separately
        }
        let hash = crate::hash::sha256_hex(&serde_json::to_vec(&(&install.id, &install.path, plan, self))?);
        let at = crate::util::parse_rfc3339(&rec.at).ok_or_else(changed)?;
        Ok(format!("{}-{}-{}", crate::util::ts_compact(at), rec.action, &hash[..32]))
    }

    fn store(&self, game: &Path, rec: &RepairRecord) -> Result<()> {
        let root = game.join(BACKUPS);
        let dir = root.join(&rec.id);
        refuse_symlink_path(game, &dir)?;
        fs::create_dir_all(&root).map_err(io_at(&root, "creating"))?;
        // Never reuse a directory, even for two identical requests in the same second.
        fs::create_dir(&dir).map_err(io_at(&dir, "creating"))?;
        if !rec.files.is_empty() {
            fs::create_dir(dir.join("files")).map_err(io_at(&dir, "creating"))?;
        }
        write_record(&dir.join("record.json"), &serde_json::to_vec(&(rec, self))?, MAX_SNAPSHOT)
    }

    fn load(install: &GameInstall, rec: &RepairRecord) -> Result<Self> {
        if !matches!(rec.action.as_str(), "chain-off" | "set-aside-loader" | "compat-layers")
            || rec.id.len() > 96 || !rec.id.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-')
        {
            return Err(changed());
        }
        let path = install.path.join(BACKUPS).join(&rec.id).join("record.json");
        refuse_symlink_path(&install.path, &path)?;
        let (original, data): (RepairRecord, Self) = read_record(&path, MAX_SNAPSHOT)?
            .ok_or_else(|| Error::not_found("The repair's backup record is missing."))?;
        if &original != rec || rec.id != data.id(install, rec)? {
            return Err(changed());
        }
        Ok(data)
    }
}

pub(super) fn store_eml(game: &Path, rec: &RepairRecord) -> Result<()> {
    Backup::default().store(game, rec)
}

pub(super) fn has_snapshot(install: &GameInstall, rec: &RepairRecord) -> bool {
    Backup::load(install, rec).is_ok()
}

fn lines(rec: &RepairRecord) -> Vec<String> {
    rec.changes.iter().filter(|c| c.op == ChangeOp::SwitchOff).filter_map(|c| c.line.clone()).collect()
}

fn prepare(
    input: &ScanInput<'_>,
    compat_regs: Option<&CompatRegistries<'_>>,
    rec: &mut RepairRecord,
    token: &str,
) -> Result<Backup> {
    let install = input.install;
    let game = &install.path;
    let mut data = Backup { nonce: crate::hash::hex(&crate::util::random_bytes::<16>()?), ..Default::default() };
    let entries = lines(rec);
    let mut chain_hash = None;
    match rec.action.as_str() {
        "set-aside-loader" => {
            let profile = crate::profile::read_game_profile(game)?;
            let plan = loader_plans(input, profile.as_ref()).into_iter()
                .find(|p| format!("outside-loader-{}", engine_word(p.engine)) == rec.finding)
                .ok_or_else(changed)?;
            // The plan we actually consume must match, including hashes of chained loaders and the mods that stop.
            if for_game(install, &loader_finding(&plan).fix.ok_or_else(changed)?.token) != token {
                return Err(changed());
            }
            rec.summary = format!("Set {}'s loader aside.", plan.engine.name());
            for (from, size, sha256) in plan.files {
                rec.files.push(MovedFile { from, size, sha256, backup: String::new() });
            }
            data.targets = plan.targets;
            chain_hash = Some(plan.chain_hash);
        }
        "chain-off" if !entries.is_empty() => {
            rec.summary = "Switched off missing files in kiln/chain.ini.".into();
        }
        "compat-layers" => {
            let Some(regs) = compat_regs else {
                return Err(refused("Windows compatibility settings can only be changed on Windows."));
            };
            let current = compat::read_entries(regs.hkcu, install, regs.launcher)?;
            if current.is_empty() || for_game(install, &compat::plan_token(&current)) != token {
                return Err(changed());
            }
            rec.summary = "Cleared Windows compatibility settings for this account.".into();
            data.registry = current
                .into_iter()
                .map(|e| compat::RegistryBackup {
                    name: e.name,
                    before: e.before,
                    after: e.after,
                })
                .collect();
        }
        _ => return Err(refused("This repair is unavailable.")),
    }
    if !entries.is_empty() {
        let bytes = chain_bytes(game)?.ok_or_else(changed)?;
        let current = match chain_hash {
            Some(expected) => crate::hash::sha256_hex(&bytes) == expected,
            None => for_game(install, &chain_token(&bytes, &entries)) == token,
        };
        if !current {
            return Err(changed());
        }
        let ini = crate::chain::parse(&bytes);
        if ini.chain.iter().chain(&ini.late).any(|e| e.status == crate::chain::EntryStatus::Refused) {
            return Err(refused("There are too many lines in kiln/chain.ini. Switching one off could enable another file."));
        }
        let before = String::from_utf8(bytes).map_err(|_| refused("Kiln Doctor can only change a UTF-8 chain.ini file."))?;
        let after = switch_off_lines(&before, &entries);
        if after == before {
            return Err(changed());
        }
        if after.len() > crate::chain::MAX_BYTES {
            return Err(refused("This change would make kiln/chain.ini too large for Kiln to read."));
        }
        data.chain = Some((before, after));
    }
    rec.id = data.id(install, rec)?;
    for file in &mut rec.files {
        file.backup = format!("{BACKUPS}/{}/files/{}", rec.id, file.from);
    }
    Ok(data)
}

// A backup id detects stale consent. It is not a signature, so independently check what would be restored.
fn verified_loader(path: &Path, rec: &RepairRecord) -> Result<(String, u64)> {
    let (engine, hash, size) = loader_bytes(path).ok_or_else(changed)?;
    if rec.action != "set-aside-loader" || rec.finding != format!("outside-loader-{}", engine_word(engine)) {
        return Err(changed());
    }
    Ok((hash, size))
}

fn check_chain(game: &Path, rec: &RepairRecord, data: &Backup, undo: bool) -> Result<()> {
    let entries = lines(rec);
    let Some((before, after)) = &data.chain else {
        return if entries.is_empty() { Ok(()) } else { Err(changed()) };
    };
    let expected = if undo { after } else { before };
    if before.len() > crate::chain::MAX_BYTES || after.len() > crate::chain::MAX_BYTES
        || chain_bytes(game)?.as_deref() != Some(expected.as_bytes())
        || before == after || switch_off_lines(before, &entries) != *after
    {
        return Err(Error::new(ErrorCode::Conflict, "kiln/chain.ini changed. Kiln Doctor will leave it alone."));
    }
    for entry in entries {
        if rec.action == "chain-off" {
            if !missing(game, &entry) {
                return Err(changed());
            }
        } else {
            let path = game_file(game, &chain_file(&entry))?.ok_or_else(changed)?;
            if Some(&verified_loader(&path, rec)?.0) != data.targets.get(&entry) {
                return Err(changed());
            }
        }
    }
    Ok(())
}

fn check_file(game: &Path, rec: &RepairRecord, m: &MovedFile, undo: bool) -> Result<(PathBuf, PathBuf)> {
    let live = game.join(&m.from);
    let kept = game.join(&m.backup);
    refuse_symlink_path(game, &kept)?;
    let current = game_file(game, &m.from)?;
    let (from, to) = if undo {
        if current.is_some() {
            return Err(Error::new(ErrorCode::Conflict, format!("{} is back in the game folder. Both files will stay where they are.", m.from)));
        }
        (kept, live)
    } else {
        if current.as_ref() != Some(&live) {
            return Err(changed());
        }
        (live, kept)
    };
    let (sha, size) = verified_loader(&from, rec)?;
    if sha != m.sha256 || size != m.size {
        return Err(changed());
    }
    Ok((from, to))
}

pub(super) fn move_new(from: &Path, to: &Path) -> Result<()> {
    if !crate::util::rename_no_replace(from, to).map_err(io_at(from, "moving"))? {
        return Err(changed());
    }
    Ok(())
}

/// All paths are derived from the validated id and known proxy slots. Every error after
/// the first move, including a failed history commit, goes through the same unwind.
fn apply(
    install: &GameInstall,
    compat_regs: Option<&mut CompatRegistriesMut<'_>>,
    rec: &RepairRecord,
    data: &Backup,
    undo: bool,
    commit: impl FnOnce() -> Result<()>,
) -> Result<()> {
    if rec.action == "compat-layers" {
        if !rec.files.is_empty() || data.chain.is_some() {
            return Err(changed());
        }
        let Some(regs) = compat_regs else {
            return Err(refused("Windows compatibility settings can only be changed on Windows."));
        };
        compat::validate_backup(install, regs.launcher, &data.registry)?;
        idle(install)?;
        return compat::apply_registry(regs.hkcu, &rec.id, &data.registry, undo, commit);
    }
    if !data.registry.is_empty() {
        return Err(changed());
    }
    let game = &install.path;
    check_chain(game, rec, data, undo)?;
    for m in &rec.files {
        if !movable(&m.from) || m.backup != format!("{BACKUPS}/{}/files/{}", rec.id, m.from) {
            return Err(changed());
        }
        check_file(game, rec, m, undo)?;
    }
    idle(install)?;
    let mut moved = 0;
    let mut wrote = false;
    let chain = game.join(crate::paths::game::CHAIN);
    let result = (|| {
        for m in &rec.files {
            let (from, to) = check_file(game, rec, m, undo)?;
            move_new(&from, &to)?;
            moved += 1;
            check_file(game, rec, m, !undo)?;
        }
        if let Some((before, after)) = &data.chain {
            check_chain(game, rec, data, undo)?;
            write_atomic_exclusive(&chain, if undo { before } else { after }.as_bytes())?;
            wrote = true;
        }
        commit()
    })();
    if let Err(error) = result {
        let mut incomplete = false;
        if wrote && let Some((before, after)) = &data.chain {
            incomplete = check_chain(game, rec, data, !undo)
                .and_then(|_| write_atomic_exclusive(&chain, if undo { after } else { before }.as_bytes())).is_err();
        }
        for m in rec.files[..moved].iter().rev() {
            if check_file(game, rec, m, !undo).and_then(|(from, to)| move_new(&from, &to)).is_err() {
                incomplete = true;
            }
        }
        if incomplete {
            return Err(Error::new(ErrorCode::Conflict, format!("Could not put every file back. Check {BACKUPS}/{} before playing. {}", rec.id, error.message)));
        }
        return Err(error);
    }
    Ok(())
}

#[cfg(test)]
pub(super) fn check_unwind(install: &GameInstall, rec: &RepairRecord) {
    let data = Backup::load(install, rec).unwrap();
    let e = apply(install, None, rec, &data, true, || Err(Error::new(ErrorCode::Io, "history unavailable"))).unwrap_err();
    assert_eq!(e.message, "history unavailable");
}

/// Run the previewed repair under the same lock as Play.
pub fn repair(input: &ScanInput<'_>, id: &str, token: &str, by: By, open: &dyn Fn(&str) -> Result<()>) -> Result<RepairRecord> {
    repair_with_compat(input, None, id, token, by, open)
}

/// Run the previewed repair under the same lock as Play, with optional Windows compatibility-layer registry access.
pub fn repair_with_compat(
    input: &ScanInput<'_>,
    mut compat_regs: Option<&mut CompatRegistriesMut<'_>>,
    id: &str,
    token: &str,
    by: By,
    open: &dyn Fn(&str) -> Result<()>,
) -> Result<RepairRecord> {
    let install = input.install;
    let game = &install.path;
    let _lock = lock(install)?;
    let finding = find_with_compat(input, compat_regs.as_ref().map(|c| c.as_ref()).as_ref(), id)
        .ok_or_else(|| Error::not_found("This problem is no longer present. Check again."))?;
    let fix = finding.fix.ok_or_else(|| refused("There is no repair for this problem."))?;
    if fix.kind != FixKind::Doctor {
        return Err(refused(format!("Use {} for this repair.", kind_words(fix.kind))));
    }
    if let Some(why) = fix.blocked {
        return Err(refused(why));
    }
    if fix.token != token {
        return Err(changed());
    }
    let action = fix.action.ok_or_else(changed)?;
    let now = crate::util::now_unix();
    let mut rec = RepairRecord {
        id: format!("{}-{action}-{}", crate::util::ts_compact(now), crate::hash::hex(&crate::util::random_bytes::<16>()?)),
        action, finding: id.into(), at: crate::util::rfc3339(now), by: by.word().into(),
        state: RecordState::Done, summary: String::new(), changes: fix.changes,
        files: Vec::new(), undone_at: None, error: None,
    };
    let result = (|| {
        if rec.action == "repair-eml" {
            mixed::repair(input, &mut rec, token)
        } else if rec.action == "steam-verify" {
            idle(install)?;
            rec.state = RecordState::Waiting;
            rec.summary = "Asked Steam to check the game's files.".into();
            push_history(game, rec.clone())?;
            open(&format!("steam://validate/{}", install.app_id))
        } else {
            let data = prepare(input, compat_regs.as_ref().map(|c| c.as_ref()).as_ref(), &mut rec, token)?;
            data.store(game, &rec)?;
            apply(install, compat_regs.as_deref_mut(), &rec, &data, false, || push_history(game, rec.clone()))
        }
    })();
    if let Err(e) = result {
        let waiting = rec.state == RecordState::Waiting;
        rec.state = RecordState::Failed;
        rec.error = Some(e.message.clone());
        rec.summary = format!("{} failed.", action_words(&rec.action));
        let logged = if waiting {
            replace_record(game, &rec, RecordState::Waiting)
        } else {
            push_history(game, rec)
        };
        if let Err(log) = logged {
            return Err(Error::new(e.code, format!("{} The repair history could not be saved. {}", e.message, log.message)));
        }
        return Err(e);
    }
    Ok(rec)
}

/// Restore the confirmed snapshot only while the game, backups and chain targets still agree.
pub fn undo(install: &GameInstall, record_id: &str, by: By) -> Result<RepairRecord> {
    undo_with_compat(install, None, record_id, by)
}

/// Restore the confirmed snapshot, with optional Windows HKCU registry access for `compat-layers` repairs.
pub fn undo_with_compat(
    install: &GameInstall,
    mut compat_regs: Option<&mut CompatRegistriesMut<'_>>,
    record_id: &str,
    by: By,
) -> Result<RepairRecord> {
    let game = &install.path;
    let _lock = lock(install)?;
    let rec = read_history(game)?.records.into_iter().find(|r| r.id == record_id)
        .ok_or_else(|| Error::not_found("This repair is no longer in the history."))?;
    if !rec.can_undo() {
        return Err(refused("There is nothing to undo for this repair."));
    }
    let data = Backup::load(install, &rec)?;
    let mut out = rec.clone();
    out.state = RecordState::Undone;
    out.undone_at = Some(crate::util::now_rfc3339());
    out.summary = format!("{} Undone via {}.", rec.summary, by.word());
    apply(install, compat_regs.as_deref_mut(), &rec, &data, true, || replace_record(game, &out, RecordState::Done))?;
    Ok(out)
}

pub(super) fn read_history(game: &Path) -> Result<History> {
    let path = game.join(HISTORY);
    refuse_symlink_path(game, &path)?;
    let Some(history) = read_record::<History>(&path, MAX_HISTORY)? else {
        return Ok(History { format: 1, records: Vec::new() });
    };
    let mut ids = std::collections::HashSet::new();
    if history.format != 1 || history.records.len() > HISTORY_MAX || history.records.iter().any(|r| !ids.insert(&r.id)) {
        return Err(refused("Kiln Doctor cannot use this version of the repair history."));
    }
    Ok(history)
}

fn write_history(game: &Path, h: &History) -> Result<()> {
    let path = game.join(HISTORY);
    refuse_symlink_path(game, &path)?;
    write_record(&path, &serde_json::to_vec_pretty(h)?, MAX_HISTORY)
}

pub(super) fn push_history(game: &Path, rec: RepairRecord) -> Result<()> {
    let mut h = read_history(game)?;
    if h.records.iter().any(|r| r.id == rec.id) {
        return Err(changed());
    }
    h.records.insert(0, rec);
    h.records.truncate(HISTORY_MAX);
    write_history(game, &h)
}

fn replace_record(game: &Path, rec: &RepairRecord, state: RecordState) -> Result<()> {
    let mut h = read_history(game)?;
    let slot = h.records.iter_mut().find(|r| r.id == rec.id && r.state == state).ok_or_else(changed)?;
    *slot = rec.clone();
    write_history(game, &h)
}

#[cfg(all(test, not(windows)))]
#[test]
fn process_table_unknown_stops_changes() {
    crate::proc::without_table(|g| {
        let error = idle(g).err().expect("the game could still be running");
        assert_eq!(error.code, crate::ErrorCode::ConsentRequired);
    });
}
