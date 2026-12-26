// SPDX-License-Identifier: MIT
//! Opt-in per-profile worlds & characters (`Profile::isolated_saves`, default false).
//!
//! When a profile opts in, switching profiles snapshots the outgoing save owner's managed world/character files and Kiln
//! sidecars into a verified stash, writes a safety backup (`BackupReason::ProfileSwap`), commits a durable swap journal
//! (`<data>/installs/<gameId>.saves-swap.journal.json`), and atomically swaps in the incoming owner's verified stash.
//! Settings files (`global.ksd`, `user_settings.json`, local settings) always stay shared and untouched.
//! If a crash or interruption occurs mid-swap, recovery runs on the next launcher start or save/profile call and
//! restores a consistent save set with zero data loss.

use super::archive::{ArchiveKind, SlotFormat, classify_save_file, is_managed_save_file, read_sv2c_guid};
use super::{
    BackupReason, CHARACTER_ITEMS, SaveDir, WORLD_FILE_SPAWN, WORLD_FILE_TRANSIENT, active_profile, backup_into,
    backup_lock, backup_relative, client_store, collect_world_files, copy_verified, files_of, kiln_restore_folder,
    new_build_lock, normalize_world_id, preserve_original, prune_in, restore_path, rfc3339, verify_transient_pairs,
    with_kiln_world_dirs, world_file_id, world_file_restore_folder,
};
use crate::engine_mods::refuse_symlink_path;
use crate::game::{GameInstall, GameKind, check_install_id};
use crate::hash;
use crate::paths::DataDirs;
use crate::profile::{self, Profile};
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::BTreeSet;
use std::path::{Path, PathBuf};
use std::time::SystemTime;

pub const SET_JSON: &str = "set.json";

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case", tag = "kind")]
pub enum SaveOwner {
    Shared,
    #[serde(rename_all = "camelCase")]
    Profile { profile_id: String },
}

impl SaveOwner {
    pub fn label(&self) -> String {
        match self {
            SaveOwner::Shared => "shared".into(),
            SaveOwner::Profile { profile_id } => format!("profile:{profile_id}"),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum SeedMode {
    CopyCurrent,
    Empty,
    KeepExisting,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SavesOwnerState {
    pub format: u32,
    pub game_id: String,
    pub active: SaveOwner,
    pub updated: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last_backup_id: Option<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum SwapPhase {
    Swapping,
    Committed,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SwapJournal {
    pub format: u32,
    pub game_id: String,
    pub from: SaveOwner,
    pub to: SaveOwner,
    pub from_stash_dir: String,
    pub to_stash_dir: String,
    pub backup_id: String,
    pub phase: SwapPhase,
    pub started: String,
    /// Manual backup of live saves changed between the interruption and recovery, recorded so a second interruption
    /// or backward clock jump still names the exact backup without making duplicates.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub played_backup_id: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SaveSetEntry {
    pub dir: String,
    pub rel: String,
    pub size: u64,
    pub sha256: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SaveSetManifest {
    pub format: u32,
    pub game_id: String,
    pub owner: SaveOwner,
    pub updated: String,
    pub files: u32,
    pub bytes: u64,
    pub manifest_sha256: String,
    /// (1.0.0) The set holds the item values that travel with its characters (`kiln-characters/items/`): none in it means
    /// there are none. Without this mark an earlier Kiln made it, which left those files where they were.
    #[serde(default)]
    pub character_items: bool,
    pub entries: Vec<SaveSetEntry>,
    /// (1.0.0) Per-world Kiln files (`kiln-transient`, `kiln-spawn`) stashed with this save set. Present even when
    /// empty (`Some([])`) on sets made since 1.0.0; absent (`None`) on older sets, which leave live files as they are.
    /// Kept outside `entries`, `files`, `bytes`, and `manifest_sha256` so 33.x still verifies and swaps the stash.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub world_files: Option<Vec<SaveSetEntry>>,
    /// (1.0.0) SHA-256 digest of `world_files`, verified alongside `manifest_sha256`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub world_files_sha256: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StashedProfileInfo {
    pub profile_id: String,
    pub profile_name: String,
    pub files: u32,
    pub bytes: u64,
    pub updated: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProfileSavesStatus {
    pub game_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub active_profile_id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub active_profile_name: Option<String>,
    pub isolated: bool,
    pub live_owner: SaveOwner,
    pub steam_cloud: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub recovery_note: Option<String>,
    pub pending_recovery: bool,
    #[serde(default)]
    pub stashed_profiles: Vec<StashedProfileInfo>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SetIsolationResult {
    pub profile: Profile,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub status: Option<ProfileSavesStatus>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub backup_id: Option<String>,
    pub steam_cloud_warning: bool,
    /// True when switching to a stash made by an earlier Kiln without `worldFiles` left matching live
    /// `kiln.build/transient` and `spawn` files as they were.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub world_files_omitted: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SwapReport {
    pub swapped: bool,
    pub from: SaveOwner,
    pub to: SaveOwner,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub backup_id: Option<String>,
    pub steam_cloud_warning: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub recovery_note: Option<String>,
    /// True when the incoming stash was made by an earlier Kiln without `worldFiles`, so live
    /// `kiln.build/transient` and `spawn` files were left as they are.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub world_files_omitted: bool,
}

// ---- paths & helpers ----

pub fn owner_state_path(dirs: &DataDirs, game_id: &str) -> PathBuf {
    dirs.installs().join(format!("{game_id}.saves-owner.json"))
}

pub fn journal_path(dirs: &DataDirs, game_id: &str) -> PathBuf {
    dirs.installs().join(format!("{game_id}.saves-swap.journal.json"))
}

pub fn stash_dir(dirs: &DataDirs, game_id: &str, owner: &SaveOwner) -> PathBuf {
    match owner {
        SaveOwner::Shared => dirs.backups().join("save-sets").join(game_id).join("shared"),
        SaveOwner::Profile { profile_id } => dirs.profile(profile_id).join("saves").join(game_id),
    }
}

fn validate_owner(owner: &SaveOwner) -> Result<()> {
    match owner {
        SaveOwner::Shared => Ok(()),
        SaveOwner::Profile { profile_id } => {
            if profile::is_profile_id(profile_id) {
                Ok(())
            } else {
                Err(Error::new(
                    ErrorCode::Schema,
                    format!("invalid save owner profile id: {profile_id:?}"),
                ))
            }
        }
    }
}

pub fn owner_for_profile(profile: Option<&Profile>) -> SaveOwner {
    match profile {
        Some(p) if p.isolated_saves => SaveOwner::Profile { profile_id: p.id.clone() },
        _ => SaveOwner::Shared,
    }
}

pub fn read_owner_state(dirs: &DataDirs, game_id: &str) -> Result<SavesOwnerState> {
    check_install_id(game_id)?;
    let p = owner_state_path(dirs, game_id);
    refuse_symlink_path(&dirs.root, &p)?;
    match crate::util::read_json::<SavesOwnerState>(&p)? {
        Some(st) if st.format == 1 => {
            if st.game_id != game_id {
                return Err(Error::new(
                    ErrorCode::Schema,
                    format!("saves-owner gameId {} does not match {game_id}", st.game_id),
                ));
            }
            validate_owner(&st.active)?;
            Ok(st)
        }
        Some(st) => Err(Error::new(
            ErrorCode::Unsupported,
            format!("saves-owner format {} (this Kiln reads format 1)", st.format),
        )),
        None => Ok(SavesOwnerState {
            format: 1,
            game_id: game_id.to_string(),
            active: SaveOwner::Shared,
            updated: String::new(),
            last_backup_id: None,
        }),
    }
}

fn write_owner_state(dirs: &DataDirs, state: &SavesOwnerState) -> Result<()> {
    check_install_id(&state.game_id)?;
    validate_owner(&state.active)?;
    let p = owner_state_path(dirs, &state.game_id);
    refuse_symlink_path(&dirs.root, &p)?;
    if let Some(parent) = p.parent() {
        crate::durable::ensure_dir(parent)?;
    }
    let mut bytes = serde_json::to_vec_pretty(state)?;
    bytes.push(b'\n');
    crate::durable::replace(&p, &bytes)
}

fn read_journal(dirs: &DataDirs, game_id: &str) -> Result<Option<SwapJournal>> {
    check_install_id(game_id)?;
    let p = journal_path(dirs, game_id);
    refuse_symlink_path(&dirs.root, &p)?;
    match crate::util::read_json::<SwapJournal>(&p)? {
        Some(j) if j.format == 1 => {
            if j.game_id != game_id {
                return Err(Error::new(
                    ErrorCode::Schema,
                    format!("saves-swap journal gameId {} does not match {game_id}", j.game_id),
                ));
            }
            validate_owner(&j.from)?;
            validate_owner(&j.to)?;
            Ok(Some(j))
        }
        Some(j) => Err(Error::new(
            ErrorCode::Unsupported,
            format!("saves-swap journal format {} (this Kiln reads format 1)", j.format),
        )),
        None => Ok(None),
    }
}

fn write_journal(dirs: &DataDirs, journal: &SwapJournal) -> Result<()> {
    check_install_id(&journal.game_id)?;
    validate_owner(&journal.from)?;
    validate_owner(&journal.to)?;
    let p = journal_path(dirs, &journal.game_id);
    refuse_symlink_path(&dirs.root, &p)?;
    if let Some(parent) = p.parent() {
        crate::durable::ensure_dir(parent)?;
    }
    let mut bytes = serde_json::to_vec_pretty(journal)?;
    bytes.push(b'\n');
    crate::durable::replace(&p, &bytes)
}

fn remove_journal(dirs: &DataDirs, game_id: &str) -> Result<()> {
    check_install_id(game_id)?;
    let p = journal_path(dirs, game_id);
    refuse_symlink_path(&dirs.root, &p)?;
    match std::fs::remove_file(&p) {
        Ok(()) => {
            if let Some(parent) = p.parent() {
                let _ = crate::durable::flush_dir(parent);
            }
            Ok(())
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
        Err(e) => Err(e.into()),
    }
}

fn game_is_running(install: &GameInstall) -> Result<bool> {
    Ok(crate::proc::check_game(install)?.is_some())
}

fn compute_set_sha256(entries: &[SaveSetEntry]) -> String {
    let mut rows: Vec<(&str, &str, u64, &str)> = entries
        .iter()
        .map(|e| (e.dir.as_str(), e.rel.as_str(), e.size, e.sha256.as_str()))
        .collect();
    rows.sort();
    let mut buf = String::new();
    for (dir, rel, size, sha) in rows {
        buf.push_str(&format!("{dir}|{rel}|{size}|{sha}\n"));
    }
    hash::sha256_hex(buf.as_bytes())
}

/// Lists every managed world/character save file and Kiln sidecar across `all_dirs` (`with_kiln_world_dirs`).
/// Non-world/non-character files in Steam/local folders (`global.ksd`, `user_settings.json`, etc.) stay untouched.
fn collect_managed_files(install: &GameInstall, saves: &[SaveDir]) -> Result<Vec<(String, String, PathBuf)>> {
    let all_dirs = with_kiln_world_dirs(install, saves);
    let mut out = Vec::new();
    for d in &all_dirs {
        let is_kiln = kiln_restore_folder(&d.label).is_some();
        for (rel, abs) in files_of(d)? {
            // Steam's old copies are in no set and no switch touches them (a set has no sub folder of Steam's remote/)
            if d.steam_id.is_some() && super::is_old_copy(d, &rel) {
                continue;
            }
            let basename = rel.rsplit('/').next().unwrap_or(&rel);
            if is_kiln || is_managed_save_file(basename) {
                out.push((d.label.clone(), rel, abs));
            }
        }
    }
    out.sort();
    Ok(out)
}

fn refuse_symlink_leaf(path: &Path) -> Result<()> {
    if let Some(parent) = path.parent() {
        refuse_symlink_path(parent, path)?;
    }
    Ok(())
}

fn verify_set_dir(dir: &Path) -> Result<SaveSetManifest> {
    refuse_symlink_leaf(dir)?;
    let set_json = dir.join(SET_JSON);
    refuse_symlink_path(dir, &set_json)?;
    let text = std::fs::read_to_string(&set_json)?;
    let m: SaveSetManifest = serde_json::from_str(&text)?;
    if m.format != 1 {
        return Err(Error::new(
            ErrorCode::Unsupported,
            format!("save set format {} (this Kiln reads format 1)", m.format),
        ));
    }
    check_install_id(&m.game_id)?;
    validate_owner(&m.owner)?;
    if m.files as usize != m.entries.len()
        || m.bytes != m.entries.iter().map(|e| e.size).sum::<u64>()
    {
        return Err(Error::new(
            ErrorCode::Schema,
            format!("stashed save set at {} has mismatched summary counts", dir.display()),
        ));
    }
    let want = compute_set_sha256(&m.entries);
    if !m.manifest_sha256.eq_ignore_ascii_case(&want) {
        return Err(Error::new(
            ErrorCode::HashMismatch,
            format!("stashed save set at {} failed manifest checksum", dir.display()),
        ));
    }
    for e in &m.entries {
        backup_relative(&e.dir)?;
        if e.dir.contains('/') {
            return Err(Error::new(ErrorCode::Schema, "bad save set folder label"));
        }
        backup_relative(&e.rel)?;
        let is_kiln = kiln_restore_folder(&e.dir).is_some();
        let basename = e.rel.rsplit('/').next().unwrap_or(&e.rel);
        if !is_kiln && !is_managed_save_file(basename) {
            return Err(Error::new(
                ErrorCode::Schema,
                format!("unmanaged save set entry: {}/{}", e.dir, e.rel),
            ));
        }
        let p = restore_path(dir, &format!("{}/{}", e.dir, e.rel))?;
        refuse_symlink_path(dir, &p)?;
        let md = std::fs::symlink_metadata(&p)?;
        if !md.file_type().is_file() {
            return Err(Error::new(ErrorCode::Refused, format!("stashed entry is not a regular file: {}", e.rel)));
        }
        let (got_sha, got_size) = hash::sha256_file(&p)?;
        if got_size != e.size || !got_sha.eq_ignore_ascii_case(&e.sha256) {
            return Err(Error::new(
                ErrorCode::HashMismatch,
                format!("stashed save set entry {}/{} is damaged", e.dir, e.rel),
            ));
        }
    }
    if m.world_files.is_none() && m.world_files_sha256.is_some() {
        return Err(Error::new(
            ErrorCode::Schema,
            format!("stashed save set at {} has worldFilesSha256 without worldFiles", dir.display()),
        ));
    }
    if let Some(wf) = &m.world_files {
        let want_wf = m.world_files_sha256.as_deref().ok_or_else(|| {
            Error::new(
                ErrorCode::Schema,
                format!("stashed save set at {} is missing worldFilesSha256", dir.display()),
            )
        })?;
        let got_wf = compute_set_sha256(wf);
        if !want_wf.eq_ignore_ascii_case(&got_wf) {
            return Err(Error::new(
                ErrorCode::HashMismatch,
                format!("stashed save set at {} failed worldFiles checksum", dir.display()),
            ));
        }
        let mut seen_wf = BTreeSet::new();
        for e in wf {
            backup_relative(&e.dir)?;
            backup_relative(&e.rel)?;
            if world_file_restore_folder(&e.dir).is_none() || world_file_id(&e.dir, &e.rel).is_none() {
                return Err(Error::new(
                    ErrorCode::Schema,
                    format!("unmanaged world file entry in save set: {}/{}", e.dir, e.rel),
                ));
            }
            if !seen_wf.insert((e.dir.clone(), e.rel.to_ascii_lowercase())) {
                return Err(Error::new(
                    ErrorCode::Schema,
                    format!("stashed save set has duplicate world file {}/{}", e.dir, e.rel),
                ));
            }
            let p = restore_path(dir, &format!("{}/{}", e.dir, e.rel))?;
            refuse_symlink_path(dir, &p)?;
            let md = std::fs::symlink_metadata(&p)?;
            if !md.file_type().is_file() {
                return Err(Error::new(ErrorCode::Refused, format!("stashed world file is not a regular file: {}", e.rel)));
            }
            let (got_sha, got_size) = hash::sha256_file(&p)?;
            if got_size != e.size || !got_sha.eq_ignore_ascii_case(&e.sha256) {
                return Err(Error::new(
                    ErrorCode::HashMismatch,
                    format!("stashed save set world file {}/{} is damaged", e.dir, e.rel),
                ));
            }
        }
    }
    Ok(m)
}

fn verify_set_dir_for(
    dirs: &DataDirs,
    install: &GameInstall,
    owner: &SaveOwner,
    dir: &Path,
) -> Result<SaveSetManifest> {
    check_install_id(&install.id)?;
    validate_owner(owner)?;
    refuse_symlink_path(&dirs.root, dir)?;
    let m = verify_set_dir(dir)?;
    if m.game_id != install.id || m.owner != *owner {
        return Err(Error::new(
            ErrorCode::Schema,
            format!(
                "stashed save set at {} does not belong to {} / {}",
                dir.display(),
                install.id,
                owner.label()
            ),
        ));
    }
    Ok(m)
}

fn publish_staged_dir(staging: &Path, dst: &Path) -> Result<()> {
    let parent = dst.parent().ok_or_else(|| Error::invalid("stash dir has no parent"))?;
    let leaf = dst.file_name().ok_or_else(|| Error::invalid("stash dir has no name"))?.to_string_lossy();
    let tag = hash::hex(&crate::util::random_bytes::<8>()?);
    let old = parent.join(format!(".{leaf}.old.{tag}"));
    let had_old = match std::fs::symlink_metadata(dst) {
        Ok(md) => {
            if crate::util::is_link_path(dst, &md) {
                return Err(Error::new(
                    ErrorCode::Refused,
                    format!("{}: symlinks are not allowed", dst.display()),
                ));
            }
            true
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => false,
        Err(e) => return Err(e.into()),
    };
    if had_old {
        crate::durable::rename_dir(dst, &old)?;
    }
    if let Err(e) = crate::durable::rename_dir(staging, dst) {
        if had_old {
            let _ = crate::durable::rename_dir(&old, dst);
        }
        return Err(e);
    }
    if had_old {
        let _ = std::fs::remove_dir_all(&old);
    }
    let _ = crate::durable::flush_dir(parent);
    Ok(())
}

/// Atomically snapshots all live managed saves into `dst` (verified before and after publishing).
fn stash_live_saves(
    install: &GameInstall,
    saves: &[SaveDir],
    owner: &SaveOwner,
    dst: &Path,
) -> Result<SaveSetManifest> {
    check_install_id(&install.id)?;
    validate_owner(owner)?;
    let parent = dst.parent().ok_or_else(|| Error::invalid("stash dir has no parent"))?;
    let leaf = dst.file_name().ok_or_else(|| Error::invalid("stash dir has no name"))?.to_string_lossy();
    crate::durable::ensure_dir(parent)?;
    refuse_symlink_path(parent, dst)?;
    let tag = hash::hex(&crate::util::random_bytes::<8>()?);
    let staging = parent.join(format!(".{leaf}.staging.{tag}"));
    std::fs::create_dir_all(&staging)?;

    let mut entries = Vec::new();
    let mut world_files = Vec::new();
    let copy_res = (|| -> Result<()> {
        for (label, rel, abs) in collect_managed_files(install, saves)? {
            backup_relative(&label)?;
            backup_relative(&rel)?;
            let out_path = staging.join(&label).join(&rel);
            let (size, sha256) = copy_verified(&abs, &out_path)?;
            crate::durable::flush_file(&out_path)?;
            entries.push(SaveSetEntry { dir: label, rel, size, sha256 });
        }
        let mut copied_wf = Vec::new();
        for (label, rel, abs) in collect_world_files(Some(&install.path), &[], None, true)? {
            backup_relative(&label)?;
            backup_relative(&rel)?;
            let out_path = staging.join(&label).join(&rel);
            let (size, sha256) = copy_verified(&abs, &out_path)?;
            crate::durable::flush_file(&out_path)?;
            copied_wf.push((label.clone(), rel.clone(), abs, size, sha256.clone()));
            world_files.push(SaveSetEntry { dir: label, rel, size, sha256 });
        }
        verify_transient_pairs(&copied_wf)?;
        Ok(())
    })();
    if let Err(e) = copy_res {
        let _ = std::fs::remove_dir_all(&staging);
        return Err(e);
    }

    let wf_sha = compute_set_sha256(&world_files);
    let manifest = SaveSetManifest {
        format: 1,
        game_id: install.id.clone(),
        owner: owner.clone(),
        updated: rfc3339(SystemTime::now()),
        files: entries.len() as u32,
        bytes: entries.iter().map(|e| e.size).sum(),
        manifest_sha256: compute_set_sha256(&entries),
        character_items: true,
        entries,
        world_files: Some(world_files),
        world_files_sha256: Some(wf_sha),
    };
    let mut json = serde_json::to_vec_pretty(&manifest)?;
    json.push(b'\n');

    let finish = (|| -> Result<SaveSetManifest> {
        crate::durable::replace(&staging.join(SET_JSON), &json)?;
        crate::durable::flush_tree(&staging)?;
        verify_set_dir(&staging)?;
        publish_staged_dir(&staging, dst)?;
        verify_set_dir(dst)
    })();
    if finish.is_err() {
        let _ = std::fs::remove_dir_all(&staging);
    }
    finish
}

/// A profile set up again with a copy or with empty slots replaces the worlds and characters it kept from last time:
/// they go into a backup of their own first, one that is never pruned (the automatic ones that held them may be gone).
/// None when such a backup of the very same files is there and whole: switching the setting off and on makes no pile.
fn keep_replaced_set(dirs: &DataDirs, install: &GameInstall, prof: &Profile, set: &Path) -> Result<()> {
    let folders = match std::fs::read_dir(set) {
        Ok(rd) => rd,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(()),
        Err(e) => return Err(e.into()),
    };
    let mut sources = Vec::new();
    let mut files = Vec::new();
    let mut wf_files = Vec::new();
    for e in folders {
        let e = e?;
        if std::fs::symlink_metadata(e.path()).is_ok_and(|m| m.is_dir()) {
            let label = e.file_name().to_string_lossy().into_owned();
            if world_file_restore_folder(&label).is_some() {
                for entry in std::fs::read_dir(e.path())? {
                    let entry = entry?;
                    let name = entry.file_name().to_string_lossy().into_owned();
                    if world_file_id(&label, &name).is_none() {
                        continue;
                    }
                    let path = entry.path();
                    if std::fs::symlink_metadata(&path).is_ok_and(|m| m.is_file()) {
                        wf_files.push((label.clone(), name, hash::sha256_file(&path)?.0));
                    }
                }
                continue;
            }
            let source = SaveDir { label, path: e.path(), steam_id: None, recursive: true };
            for (rel, abs) in files_of(&source)? {
                files.push((source.label.clone(), rel, hash::sha256_file(&abs)?.0));
            }
            sources.push(source);
        }
    }
    if files.is_empty() && wf_files.is_empty() {
        return Ok(());
    }
    files.sort();
    wf_files.sort();
    let set_omitted_wf = wf_files.is_empty()
        && crate::util::read_json::<SaveSetManifest>(&set.join(SET_JSON))
            .ok()
            .flatten()
            .is_some_and(|m| m.world_files.is_none());
    let mut store = client_store(dirs, install, Some(prof.id.clone()));
    let kept = super::backups_in(&store).into_iter().any(|(dir, m)| {
        let mut held: Vec<_> = m.entries.iter().map(|e| (e.dir.clone(), e.rel.clone(), e.sha256.clone())).collect();
        held.sort();
        let mut held_wf: Vec<_> = m
            .world_files
            .iter()
            .flatten()
            .map(|e| (e.dir.clone(), e.rel.clone(), e.sha256.clone()))
            .collect();
        held_wf.sort();
        let wf_match = if set_omitted_wf {
            m.world_files.is_none()
        } else {
            m.world_files.is_some() && held_wf == wf_files
        };
        m.backup.reason == BackupReason::Manual
            && held == files
            && wf_match
            && files
                .iter()
                .all(|(d, rel, sha)| hash::sha256_file(&dir.join(d).join(rel)).is_ok_and(|(got, _)| got == *sha))
            && wf_files
                .iter()
                .all(|(d, rel, sha)| hash::sha256_file(&dir.join(d).join(rel)).is_ok_and(|(got, _)| got == *sha))
    });
    if kept {
        return Ok(());
    }
    store.kiln_root = None; // Kiln's records are in the set too: not the ones in the game folder
    if set_omitted_wf {
        store.world_files_root = None;
        store.omit_world_files = true;
    } else {
        store.world_files_root = Some(set); // Per-world transient/spawn files come from the set's labeled folders
    }
    let note = format!("saves of profile \"{}\" before they were replaced", prof.name);
    backup_into(&store, &sources, BackupReason::Manual, Some(&note), None, None)?;
    Ok(())
}

fn write_empty_stash(game_id: &str, owner: &SaveOwner, dst: &Path) -> Result<SaveSetManifest> {
    check_install_id(game_id)?;
    validate_owner(owner)?;
    let parent = dst.parent().ok_or_else(|| Error::invalid("stash dir has no parent"))?;
    let leaf = dst.file_name().ok_or_else(|| Error::invalid("stash dir has no name"))?.to_string_lossy();
    crate::durable::ensure_dir(parent)?;
    refuse_symlink_path(parent, dst)?;
    let tag = hash::hex(&crate::util::random_bytes::<8>()?);
    let staging = parent.join(format!(".{leaf}.staging.{tag}"));
    std::fs::create_dir_all(&staging)?;

    let manifest = SaveSetManifest {
        format: 1,
        game_id: game_id.to_string(),
        owner: owner.clone(),
        updated: rfc3339(SystemTime::now()),
        files: 0,
        bytes: 0,
        manifest_sha256: compute_set_sha256(&[]),
        character_items: true,
        entries: Vec::new(),
        world_files: Some(Vec::new()),
        world_files_sha256: Some(compute_set_sha256(&[])),
    };
    let mut json = serde_json::to_vec_pretty(&manifest)?;
    json.push(b'\n');

    let finish = (|| -> Result<SaveSetManifest> {
        crate::durable::replace(&staging.join(SET_JSON), &json)?;
        crate::durable::flush_tree(&staging)?;
        publish_staged_dir(&staging, dst)?;
        verify_set_dir(dst)
    })();
    if finish.is_err() {
        let _ = std::fs::remove_dir_all(&staging);
    }
    finish
}

/// Removes `.kiln-swap-*.kiln-tmp` files left by a hard crash in `all_dirs`: with `staged_only` only the incoming
/// copies (copies of a stash), never a replaced or moved-aside file.
fn cleanup_swap_temps(install: &GameInstall, saves: &[SaveDir], staged_only: bool) {
    fn sweep(dir: &Path, recursive: bool, staged_only: bool) {
        let Ok(rd) = std::fs::read_dir(dir) else { return };
        for e in rd.flatten() {
            let p = e.path();
            let Ok(md) = std::fs::symlink_metadata(&p) else { continue };
            let ft = md.file_type();
            let name = e.file_name().to_string_lossy().into_owned();
            let old = name.ends_with(".orig.kiln-tmp") || name.contains("-rm-");
            if ft.is_file() && name.starts_with(".kiln-swap-") && name.ends_with(".kiln-tmp") && !(staged_only && old) {
                let _ = crate::util::make_writable(&p);
                let _ = std::fs::remove_file(&p);
            } else if ft.is_dir() && recursive {
                sweep(&p, true, staged_only);
            }
        }
    }
    for d in with_kiln_world_dirs(install, saves) {
        sweep(&d.path, d.recursive, staged_only);
    }
    for label in [WORLD_FILE_TRANSIENT, WORLD_FILE_SPAWN] {
        if let Some(rel) = world_file_restore_folder(label)
            && let Ok(dir) = restore_path(&install.path, rel)
        {
            sweep(&dir, false, staged_only);
        }
    }
}

/// Extracts normalized world IDs present in an older stash (`world_files: None`). Returns `(ids, has_unknown_world)`,
/// where `has_unknown_world` is true if any world save entry's ID could not be determined (caller keeps all live files).
fn worlds_in_set(stash: &Path, entries: &[SaveSetEntry]) -> (BTreeSet<String>, bool) {
    let mut ids = BTreeSet::new();
    let mut has_unknown = false;
    for e in entries {
        match e.dir.as_str() {
            "kiln-worlds" | "kiln-terrain" => {
                if let Some(first) = e.rel.split('/').next()
                    && let Some(id) = normalize_world_id(first)
                {
                    ids.insert(id);
                }
            }
            "kiln-worldtables" | "kiln-build-regions" => {
                if let Some(stem) = e.rel.strip_suffix(".json").or_else(|| e.rel.strip_suffix(".JSON"))
                    && let Some(id) = normalize_world_id(stem)
                {
                    ids.insert(id);
                }
            }
            dir if !dir.starts_with("kiln-") && !super::is_old_copy_entry(dir, &e.rel) => {
                let basename = e.rel.rsplit('/').next().unwrap_or(&e.rel);
                if let Some(ident) = classify_save_file(basename)
                    && ident.kind == ArchiveKind::World
                {
                    let mut found = false;
                    if ident.format == SlotFormat::LegacyHex
                        && let Some(id) = normalize_world_id(&ident.slot_key)
                    {
                        ids.insert(id);
                        found = true;
                    }
                    if let Ok(src) = restore_path(stash, &format!("{}/{}", e.dir, e.rel))
                        && let Some(guid) = read_sv2c_guid(&src)
                        && let Some(id) = normalize_world_id(&guid)
                    {
                        ids.insert(id);
                        found = true;
                    }
                    if !found {
                        has_unknown = true;
                    }
                }
            }
            _ => {}
        }
    }
    (ids, has_unknown)
}

fn prune_empty_subdirs(root: &Path) {
    let Ok(rd) = std::fs::read_dir(root) else { return };
    for e in rd.flatten() {
        let p = e.path();
        if std::fs::symlink_metadata(&p).is_ok_and(|m| m.file_type().is_dir()) {
            prune_empty_subdirs(&p);
            let _ = std::fs::remove_dir(&p);
        }
    }
}

struct StagedSwapFile {
    target: PathBuf,
    staged: PathBuf,
    original: PathBuf,
    moved: bool,
    installed: bool,
    original_needed_for_recovery: bool,
    #[cfg(windows)]
    was_readonly: bool,
}

struct RemovedLiveFile {
    target: PathBuf,
    backup: PathBuf,
    moved: bool,
}

/// Replaces all live managed save files with the exact verified contents of `to_manifest` (or empty if `to_manifest`
/// has 0 entries). Stages and hashes all incoming files BEFORE renaming/moving any live file; rolls back on I/O error.
/// An incoming file replaces the live one of its name in one rename, so that name holds a file at every moment.
/// `rollback_failed` is set when not everything could be put back: the caller keeps the journal then.
/// `before_first_change` runs once everything is staged, right before the first live file is touched: an error from it
/// changes nothing.
fn apply_set_to_live(
    install: &GameInstall,
    saves: &[SaveDir],
    to_stash_dir: Option<&Path>,
    to_manifest: Option<&SaveSetManifest>,
    from_worlds: Option<&BTreeSet<String>>,
    rollback_failed: &mut bool,
    before_first_change: &dyn Fn() -> Result<()>,
) -> Result<()> {
    let mut plan: Vec<(PathBuf, PathBuf, String, u64)> = Vec::new();
    let mut target_keys = BTreeSet::new();

    if let (Some(stash), Some(m)) = (to_stash_dir, to_manifest) {
        for e in &m.entries {
            let src = restore_path(stash, &format!("{}/{}", e.dir, e.rel))?;
            refuse_symlink_path(stash, &src)?;
            let target = if let Some(kiln_rel) = kiln_restore_folder(&e.dir) {
                restore_path(&install.path, &format!("{kiln_rel}/{}", e.rel))?
            } else {
                let d = saves
                    .iter()
                    .find(|d| d.label == e.dir)
                    .ok_or_else(|| {
                        Error::new(
                            ErrorCode::Refused,
                            format!("stashed save folder {} has no current save folder", e.dir),
                        )
                    })?;
                if !d.recursive && e.rel.contains('/') {
                    return Err(Error::new(
                        ErrorCode::Schema,
                        format!("unexpected nested save path in {}: {}", e.dir, e.rel),
                    ));
                }
                // No link below the save folder is followed. The folder may be one (its saves were taken out through it),
                // and OneDrive or a deduplicated drive may hold its files: what a switch took away it also puts back.
                restore_path(&d.path, &e.rel)?
            };
            let key = path_key(&target);
            if !target_keys.insert(key) {
                return Err(Error::new(ErrorCode::Schema, "duplicate swap target path"));
            }
            plan.push((src, target, e.sha256.clone(), e.size));
        }
        if let Some(wf) = &m.world_files {
            for e in wf {
                let src = restore_path(stash, &format!("{}/{}", e.dir, e.rel))?;
                refuse_symlink_path(stash, &src)?;
                let kiln_rel = world_file_restore_folder(&e.dir)
                    .ok_or_else(|| Error::new(ErrorCode::Schema, format!("bad world file folder {}", e.dir)))?;
                let target = restore_path(&install.path, &format!("{kiln_rel}/{}", e.rel))?;
                let key = path_key(&target);
                if !target_keys.insert(key) {
                    return Err(Error::new(ErrorCode::Schema, "duplicate swap target path"));
                }
                plan.push((src, target, e.sha256.clone(), e.size));
            }
        }
    }

    // Collect currently live managed files that are NOT overwritten by `plan` (they must be removed so the incoming
    // profile doesn't see the outgoing profile's worlds/characters). The item values of characters stay where they are
    // unless the incoming set says it holds its own: they may be the incoming characters', and nothing else reads them.
    // Old copies are no profile's worlds: the game never loads them, so they stay. They are in the sets all the same: two
    // profiles can have old copies of one name (the game names them by slot), and the one written over here is whole in
    // the set of the profile that is left.
    let has_items = to_manifest.is_some_and(|m| m.character_items);
    let has_world_files = to_manifest.is_none() || to_manifest.is_some_and(|m| m.world_files.is_some());
    let live = collect_managed_files(install, saves)?;
    let old_copy = |label: &str, rel: &str| saves.iter().any(|d| d.label == label && super::is_old_copy(d, rel));
    let mut to_remove: Vec<PathBuf> = live
        .into_iter()
        .filter(|(label, rel, _)| has_items || label != "kiln-characters" || !rel.starts_with(CHARACTER_ITEMS))
        .filter(|(label, rel, _)| !old_copy(label, rel))
        .map(|(_, _, abs)| abs)
        .filter(|abs| !target_keys.contains(&path_key(abs)))
        .collect();
    if has_world_files {
        for (_, _, abs) in collect_world_files(Some(&install.path), &[], None, true)? {
            if !target_keys.contains(&path_key(&abs)) {
                to_remove.push(abs);
            }
        }
    } else if let (Some(stash), Some(m), Some(outgoing)) = (to_stash_dir, to_manifest, from_worlds) {
        // Older 33.x stash without `worldFiles`: keep live worldFiles for worlds in the incoming stash AND any
        // other un-migrated 33.x profile, removing only files belonging to the outgoing owner's worlds (already
        // safely stashed in `from_stash`) so outgoing worlds do not leak without deleting a third profile's files.
        let (keep_worlds, has_unknown) = worlds_in_set(stash, &m.entries);
        if !has_unknown {
            for (wf_label, wf_name, abs) in collect_world_files(Some(&install.path), &[], None, true)? {
                let is_outgoing = world_file_id(&wf_label, &wf_name)
                    .is_some_and(|wid| outgoing.contains(&wid) && !keep_worlds.contains(&wid));
                if is_outgoing && !target_keys.contains(&path_key(&abs)) {
                    to_remove.push(abs);
                }
            }
        }
    }

    let tag = hash::hex(&crate::util::random_bytes::<12>()?);
    let mut staged_files: Vec<StagedSwapFile> = Vec::new();
    let mut removed_files: Vec<RemovedLiveFile> = Vec::new();
    let mut created_dirs: Vec<PathBuf> = Vec::new();
    let mut touched_parents: BTreeSet<PathBuf> = BTreeSet::new();

    let run = (|| -> Result<()> {
        // 1. Stage + fsync + SHA-256 verify ALL incoming files before touching a single live file.
        for (i, (src, target, sha, size)) in plan.iter().enumerate() {
            let parent = target.parent().ok_or_else(|| Error::invalid("swap target has no parent"))?;
            let mut missing = Vec::new();
            let mut p = parent;
            while !p.exists() {
                missing.push(p.to_path_buf());
                p = p.parent().ok_or_else(|| Error::invalid("swap target has no root"))?;
            }
            for d in missing.into_iter().rev() {
                std::fs::create_dir(&d)?;
                created_dirs.push(d);
            }
            let staged = parent.join(format!(".kiln-swap-{tag}-{i}.kiln-tmp"));
            let original = parent.join(format!(".kiln-swap-{tag}-{i}.orig.kiln-tmp"));
            let mut out = std::fs::OpenOptions::new().write(true).create_new(true).open(&staged)?;
            staged_files.push(StagedSwapFile {
                target: target.clone(),
                staged: staged.clone(),
                original,
                moved: false,
                installed: false,
                original_needed_for_recovery: false,
                #[cfg(windows)]
                was_readonly: false,
            });
            #[cfg(test)]
            super::tests::check_fault(super::tests::RestoreStep::StageWrite(i))?;
            std::io::copy(&mut std::fs::File::open(src)?, &mut out)?;
            #[cfg(test)]
            super::tests::check_fault(super::tests::RestoreStep::StageFlush(i))?;
            out.sync_all()?;
            drop(out);
            let (got_sha, got_size) = hash::sha256_file(&staged)?;
            if got_size != *size || !got_sha.eq_ignore_ascii_case(sha) {
                return Err(Error::new(
                    ErrorCode::HashMismatch,
                    "staged save swap file differs from stashed manifest",
                ));
            }
        }

        #[cfg(test)]
        super::tests::check_fault(super::tests::RestoreStep::SwapStaged)?;
        before_first_change()?;

        // 2. Move aside outgoing-only live files.
        for (i, target) in to_remove.iter().enumerate() {
            #[cfg(test)]
            super::tests::check_fault(super::tests::RestoreStep::AsideMove(i))?;
            let parent = target.parent().ok_or_else(|| Error::invalid("live file has no parent"))?;
            let backup = parent.join(format!(".kiln-swap-{tag}-rm-{i}.kiln-tmp"));
            removed_files.push(RemovedLiveFile { target: target.clone(), backup: backup.clone(), moved: false });
            if std::fs::symlink_metadata(target).is_ok_and(|m| m.is_file()) {
                crate::util::rename_no_replace_new(target, &backup)?;
                removed_files.last_mut().unwrap().moved = true;
                touched_parents.insert(parent.to_path_buf());
            }
        }

        #[cfg(test)]
        if tests::consume_mid_swap_crash() {
            // Simulate hard process kill mid-swap (leave moved/temp files & journal on disk without rollback!).
            return Err(Error::new(ErrorCode::Io, "SIMULATED_MID_SWAP_CRASH"));
        }

        // 3. Rename incoming staged files into place with zero missing-file window.
        for (_i, f) in staged_files.iter_mut().enumerate() {
            #[cfg(test)]
            if super::tests::RESTORE_FAIL_AT.with(|n| n.get() == Some(_i)) {
                return Err(Error::new(ErrorCode::Io, "injected swap replacement failure"));
            }
            #[cfg(test)]
            super::tests::check_fault(super::tests::RestoreStep::EntryMoveOrig(_i))?;
            if let Some(p) = f.target.parent() {
                touched_parents.insert(p.to_path_buf());
            }
            match std::fs::symlink_metadata(&f.target) {
                Ok(m) if m.is_file() => {
                    preserve_original(&f.target, &f.original)?;
                    f.moved = true;
                    #[cfg(windows)]
                    if m.permissions().readonly() {
                        f.was_readonly = true;
                        crate::util::make_writable(&f.target)?;
                    }
                }
                Ok(_) => return Err(Error::new(ErrorCode::Refused, "swap target is not a regular file")),
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
                Err(e) => return Err(e.into()),
            }
            #[cfg(test)]
            super::tests::check_fault(super::tests::RestoreStep::EntryInstall(_i))?;
            crate::util::rename_replace_new(&f.staged, &f.target)?;
            f.installed = true;
            #[cfg(test)]
            super::tests::check_fault(super::tests::RestoreStep::EntryInstalled(_i))?;
        }
        Ok(())
    })();

    #[cfg(test)]
    if run.as_ref().is_err_and(|e| e.message == "SIMULATED_MID_SWAP_CRASH" || super::tests::is_power_cut(e)) {
        // Hard crash: do NOT roll back so the test can exercise journal crash recovery on next open!
        return run;
    }

    let mut rollback_err: Option<String> = None;
    if run.is_err() {
        for f in staged_files.iter_mut().rev() {
            let undo = if f.installed && f.moved {
                let res = crate::util::rename_replace_new(&f.original, &f.target).map_err(|e| e.message);
                #[cfg(test)]
                let res = if super::tests::ROLLBACK_FAILS.with(|x| x.get()) { Err("held".to_string()) } else { res };
                match res {
                    Ok(()) => {
                        #[cfg(windows)]
                        if f.was_readonly {
                            super::restore_readonly(&f.target);
                        }
                        Ok(())
                    }
                    Err(e) => {
                        f.original_needed_for_recovery = true;
                        Err(e)
                    }
                }
            } else if f.installed {
                #[cfg(windows)]
                let _ = crate::util::make_writable(&f.target);
                std::fs::remove_file(&f.target).map_err(|e| e.to_string())
            } else {
                Ok(())
            };
            if let Err(e) = undo {
                rollback_err = Some(e);
            }
        }
        for r in removed_files.iter().rev() {
            if r.moved
                && let Err(e) = crate::util::rename_no_replace_new(&r.backup, &r.target)
            {
                rollback_err = Some(e.message);
            }
        }
    }

    // the live folders' new names are on disk before a copy of the old content goes, and before the journal says so
    for d in &created_dirs {
        if let Some(p) = d.parent() {
            touched_parents.insert(p.to_path_buf());
        }
    }
    let flushed = touched_parents.iter().fold(true, |ok, p| (!p.is_dir() || crate::durable::flush_dir(p).is_ok()) && ok);
    for f in &staged_files {
        let _ = crate::util::make_writable(&f.staged);
        let _ = std::fs::remove_file(&f.staged);
        if !f.original_needed_for_recovery && flushed {
            let _ = crate::util::make_writable(&f.original);
            let _ = std::fs::remove_file(&f.original);
            #[cfg(windows)]
            if run.is_err() && !f.installed && f.was_readonly {
                super::restore_readonly(&f.target);
            }
        }
    }
    if run.is_ok() {
        if flushed {
            for r in &removed_files {
                if r.moved {
                    let _ = crate::util::make_writable(&r.backup);
                    let _ = std::fs::remove_file(&r.backup);
                }
            }
        }
        for label in ["kiln-worlds", "kiln-terrain"] {
            if let Some(rel) = kiln_restore_folder(label) {
                let dir = install.path.join(rel);
                if dir.is_dir() {
                    prune_empty_subdirs(&dir);
                }
            }
        }
    } else {
        for d in created_dirs.iter().rev() {
            let _ = std::fs::remove_dir(d);
        }
    }

    if let Some(e) = rollback_err {
        *rollback_failed = true;
        return Err(Error::new(
            ErrorCode::Io,
            format!("save swap failed and rollback needs recovery: {e}"),
        ));
    }
    run
}

fn path_key(p: &Path) -> String {
    if cfg!(windows) {
        p.to_string_lossy().to_lowercase()
    } else {
        p.to_string_lossy().into_owned()
    }
}

// ---- crash recovery ----

/// What recoveries said since this program started, by data folder and game: the launcher's start and a launch settle a
/// switch before any page asks ([`status_in`]).
static SAID: std::sync::Mutex<std::collections::BTreeMap<(PathBuf, String), String>> =
    std::sync::Mutex::new(std::collections::BTreeMap::new());

/// The note of the backup of what was played between the interruption and the recovery.
const PLAYED_NOTE: &str = "before finishing an interrupted save switch";

pub(super) fn recover_pending_locked(
    dirs: &DataDirs,
    install: &GameInstall,
    saves: &[SaveDir],
    running: &dyn Fn() -> Result<bool>,
) -> Result<Option<String>> {
    recover_pending_locked_protect(dirs, install, saves, running, None)
}

pub(super) fn recover_pending_locked_protect(
    dirs: &DataDirs,
    install: &GameInstall,
    saves: &[SaveDir],
    running: &dyn Fn() -> Result<bool>,
    protect_backup: Option<&str>,
) -> Result<Option<String>> {
    let mut journal_readable = true;
    let mut journal = match read_journal(dirs, &install.id) {
        Ok(Some(j)) => j,
        Ok(None) => return Ok(None),
        // Not a journal any more (a damaged disk). The owner state changes only once a switch is through and that
        // owner's set was stashed right before the journal was written: its saves go back.
        Err(e) if e.code == ErrorCode::Parse => {
            journal_readable = false;
            let owner = read_owner_state(dirs, &install.id)?.active;
            let before = format!("before switching saves from {} to ", owner.label());
            let safety = super::backups_in(&client_store(dirs, install, None))
                .into_iter()
                .find(|(_, m)| m.backup.note.as_deref().is_some_and(|n| n.starts_with(&before)));
            SwapJournal {
                format: 1,
                game_id: install.id.clone(),
                from: owner.clone(),
                to: owner,
                from_stash_dir: String::new(),
                to_stash_dir: String::new(),
                backup_id: safety.map(|(_, m)| m.backup.id).unwrap_or_default(),
                phase: SwapPhase::Swapping,
                started: String::new(),
                played_backup_id: None,
            }
        }
        Err(e) => return Err(e),
    };
    let still_stopped = || {
        if running()? {
            return Err(Error::new(
                ErrorCode::GameRunning,
                "An earlier profile save switch was interrupted. Close Enshrouded so Kiln can finish recovering your saves.",
            ));
        }
        Ok(())
    };
    still_stopped()?;

    cleanup_swap_temps(install, saves, journal.phase != SwapPhase::Committed);

    if journal.phase == SwapPhase::Committed {
        let state = SavesOwnerState {
            format: 1,
            game_id: install.id.clone(),
            active: journal.to.clone(),
            updated: rfc3339(SystemTime::now()),
            last_backup_id: Some(journal.backup_id.clone()).filter(|id| !id.is_empty()),
        };
        write_owner_state(dirs, &state)?;
        remove_journal(dirs, &install.id)?;
        let note = format!(
            "Finished committing an interrupted save switch to {} (safety backup: {}).",
            journal.to.label(),
            journal.backup_id
        );
        if let Ok(mut said) = SAID.lock() {
            said.insert((dirs.root.clone(), install.id.clone()), note.clone());
        }
        return Ok(Some(note));
    }

    // Phase::Swapping: decide whether to roll forward (if profile.json already points to `journal.to`)
    // or roll back cleanly to `journal.from` (default, safest).
    let active_game_owner = active_profile(dirs, install)
        .and_then(|pid| profile::get(dirs, &pid).ok())
        .map(|p| owner_for_profile(Some(&p)))
        .unwrap_or(SaveOwner::Shared);

    let to_path = stash_dir(dirs, &install.id, &journal.to);
    let from_path = stash_dir(dirs, &install.id, &journal.from);
    refuse_symlink_path(&dirs.root, &to_path)?;
    refuse_symlink_path(&dirs.root, &from_path)?;

    let from_set = verify_set_dir_for(dirs, install, &journal.from, &from_path);
    let to_set = if to_path.join(SET_JSON).is_file() {
        verify_set_dir_for(dirs, install, &journal.to, &to_path).map(Some)
    } else {
        Ok(None)
    };
    // forward only with a readable set to go forward to
    let forward = active_game_owner == journal.to && journal.to != journal.from && to_set.is_ok();
    let (chosen_owner, direction) = if forward { (journal.to.clone(), "completed") } else { (journal.from.clone(), "restored") };
    let store = client_store(dirs, install, active_profile(dirs, install));
    let all_dirs = with_kiln_world_dirs(install, saves);

    // Since the crash the game may have run without Kiln: what neither set holds is copied before it is replaced, into a
    // backup that is never pruned, for it is the only copy. A retry reuses an existing intact backup by verified file
    // hashes (never making duplicate backups on repeated failed retries, unreadable journals, or backward clock jumps,
    // and never trusting a damaged earlier backup on disk).
    let set_held: BTreeSet<(String, String, String)> = from_set
        .iter()
        .chain(to_set.iter().flatten())
        .flat_map(|m| m.entries.iter().chain(m.world_files.iter().flatten()))
        .map(|e| (e.dir.clone(), e.rel.clone(), e.sha256.to_ascii_lowercase()))
        .collect();
    let check_world_files = from_set.as_ref().map_or(true, |m| m.world_files.is_some())
        || to_set.as_ref().ok().and_then(Option::as_ref).is_some_and(|m| m.world_files.is_some());
    let missing_live: Vec<(String, String, String)> = collect_live_hashes(install, saves, check_world_files)?
        .into_iter()
        .filter(|item| !set_held.contains(item))
        .collect();
    let played = if missing_live.is_empty() {
        find_verified_played_backup(&store, &[], journal.played_backup_id.as_deref(), &journal.started)
    } else if let Some(reused) =
        find_verified_played_backup(&store, &missing_live, journal.played_backup_id.as_deref(), &journal.started)
    {
        Some(reused)
    } else {
        still_stopped()?;
        Some(backup_into(&store, &all_dirs, BackupReason::Manual, Some(PLAYED_NOTE), None, None)?.id)
    };
    if journal_readable && played.is_some() && journal.played_backup_id != played {
        journal.played_backup_id = played.clone();
        let _ = write_journal(dirs, &journal);
    }

    let from_whole = match (&from_set, forward) {
        // The outgoing set is damaged: the safety backup made right before the switch holds the same saves. What is
        // live now stays where the safety backup has no file.
        (Err(damaged), false) => {
            still_stopped()?;
            super::restore_in_protect(&store, &all_dirs, &journal.backup_id, protect_backup).map_err(|e| {
                Error::new(
                    e.code,
                    format!(
                        "An earlier profile save switch was interrupted and the saves it kept cannot be read ({}). Kiln could \
                         not restore the safety backup {:?} made before it either: {}. Restore another save backup, then \
                         delete {}",
                        damaged.message,
                        journal.backup_id,
                        e.message,
                        journal_path(dirs, &install.id).display()
                    ),
                )
            })?;
            true
        }
        _ => {
            let from_worlds_opt = if forward {
                from_set.as_ref().ok().and_then(|fm| {
                    let (ids, unknown) = worlds_in_set(&from_path, &fm.entries);
                    (!unknown).then_some(ids)
                })
            } else {
                None
            };
            let (dir, set) = if forward {
                (Some(to_path.as_path()), to_set.as_ref().ok().and_then(Option::as_ref))
            } else {
                (Some(from_path.as_path()), from_set.as_ref().ok())
            };
            apply_set_to_live(
                install,
                saves,
                dir.filter(|_| set.is_some()),
                set,
                from_worlds_opt.as_ref(),
                &mut false,
                &still_stopped,
            )?;
            from_set.is_ok()
        }
    };
    // what the switch moved aside is the outgoing owner's: removed only when that owner's saves are whole elsewhere
    cleanup_swap_temps(install, saves, !from_whole);
    let state = SavesOwnerState {
        format: 1,
        game_id: install.id.clone(),
        active: chosen_owner.clone(),
        updated: rfc3339(SystemTime::now()),
        last_backup_id: Some(journal.backup_id.clone()).filter(|id| !id.is_empty()),
    };
    write_owner_state(dirs, &state)?;
    remove_journal(dirs, &install.id)?;

    let mut note = format!(
        "Recovered an interrupted profile save switch and {direction} {} saves cleanly (safety backup: {}).",
        chosen_owner.label(),
        journal.backup_id
    );
    if let Some(id) = played {
        note.push_str(&format!(" Saves changed since the interruption are in backup {id}."));
    }
    if let Ok(mut said) = SAID.lock() {
        said.insert((dirs.root.clone(), install.id.clone()), note.clone());
    }
    Ok(Some(note))
}

/// Hashes of every live managed file (and, for 1.0 sets, every live world file): `(dir_label, rel, sha256_lower)`.
fn collect_live_hashes(
    install: &GameInstall,
    saves: &[SaveDir],
    check_world_files: bool,
) -> Result<Vec<(String, String, String)>> {
    let mut out = Vec::new();
    for (label, rel, abs) in collect_managed_files(install, saves)? {
        out.push((label, rel, hash::sha256_file(&abs)?.0.to_ascii_lowercase()));
    }
    if check_world_files {
        for (label, rel, abs) in collect_world_files(Some(&install.path), &[], None, false)? {
            out.push((label, rel, hash::sha256_file(&abs)?.0.to_ascii_lowercase()));
        }
    }
    Ok(out)
}

/// Checks that a `PLAYED_NOTE` backup on disk actually holds verified bytes matching `required` (or, when `required`
/// is empty, that every manifest entry is still intact on disk).
fn played_backup_intact(dir: &Path, m: &super::BackupManifest, required: &[(String, String, String)]) -> bool {
    let file_ok = |d: &str, rel: &str, want_sha: &str| -> bool {
        let p = dir.join(d).join(rel);
        std::fs::symlink_metadata(&p).is_ok_and(|md| md.is_file() && !crate::util::is_link_path(&p, &md))
            && hash::sha256_file(&p).is_ok_and(|(got, _)| got.eq_ignore_ascii_case(want_sha))
    };
    if required.is_empty() {
        return m.entries.iter().chain(m.world_files.iter().flatten()).all(|e| file_ok(&e.dir, &e.rel, &e.sha256));
    }
    required.iter().all(|(d, rel, sha)| {
        m.entries
            .iter()
            .chain(m.world_files.iter().flatten())
            .any(|e| e.dir == *d && e.rel == *rel && e.sha256.eq_ignore_ascii_case(sha))
            && file_ok(d, rel, sha)
    })
}

/// Finds an intact manual `PLAYED_NOTE` backup in `store`: when `required` is non-empty, any intact backup covering
/// every required live file (preferring `preferred_id`); when `required` is empty (retry after live files were already
/// replaced), `preferred_id` if intact, else the newest intact one made at or after `started`.
fn find_verified_played_backup(
    store: &super::Store<'_>,
    required: &[(String, String, String)],
    preferred_id: Option<&str>,
    started: &str,
) -> Option<String> {
    let candidates: Vec<(PathBuf, super::BackupManifest)> = super::backups_in(store)
        .into_iter()
        .filter(|(_, m)| m.backup.reason == BackupReason::Manual && m.backup.note.as_deref() == Some(PLAYED_NOTE))
        .collect();
    if let Some(pid) = preferred_id
        && let Some((dir, m)) = candidates.iter().find(|(_, m)| m.backup.id == pid)
        && played_backup_intact(dir, m, required)
    {
        return Some(m.backup.id.clone());
    }
    if required.is_empty() {
        if started.is_empty() {
            return None;
        }
        return candidates
            .iter()
            .find(|(dir, m)| m.backup.created.as_str() >= started && played_backup_intact(dir, m, &[]))
            .map(|(_, m)| m.backup.id.clone());
    }
    candidates
        .iter()
        .find(|(dir, m)| played_backup_intact(dir, m, required))
        .map(|(_, m)| m.backup.id.clone())
}

pub fn recover_pending_in(
    dirs: &DataDirs,
    install: &GameInstall,
    saves: &[SaveDir],
    running: &dyn Fn() -> Result<bool>,
) -> Result<Option<String>> {
    if install.kind != GameKind::Client {
        return Ok(None);
    }
    check_install_id(&install.id)?;
    let jp = journal_path(dirs, &install.id);
    refuse_symlink_path(&dirs.root, &jp)?;
    if !jp.is_file() {
        return Ok(None);
    }
    let _lock = backup_lock(dirs, install)?;
    let _core = new_build_lock(&install.path)?;
    recover_pending_locked(dirs, install, saves, running)
}

pub fn recover_pending(dirs: &DataDirs, install: &GameInstall) -> Result<Option<String>> {
    if install.kind != GameKind::Client {
        return Ok(None);
    }
    check_install_id(&install.id)?;
    let jp = journal_path(dirs, &install.id);
    refuse_symlink_path(&dirs.root, &jp)?;
    if !jp.is_file() {
        return Ok(None);
    }
    let saves = super::save_dirs(install)?;
    recover_pending_in(dirs, install, &saves, &|| game_is_running(install))
}

/// Runs at launcher startup across all known client installs so any interrupted swap is settled before the player plays.
pub fn recover_all(dirs: &DataDirs) -> Vec<String> {
    let mut notes = Vec::new();
    for g in crate::game::known(dirs).unwrap_or_default() {
        if g.kind != GameKind::Client {
            continue;
        }
        match recover_pending(dirs, &g) {
            Ok(Some(note)) => notes.push(format!("{}: {note}", g.id)),
            Ok(None) => {}
            Err(e) => notes.push(format!("{}: save recovery deferred: {}", g.id, e.message)),
        }
    }
    notes
}

fn canonical_save_key(p: &Path) -> String {
    let resolved = std::fs::canonicalize(p).unwrap_or_else(|_| p.to_path_buf());
    path_key(&resolved)
}

fn check_no_conflicting_install(
    dirs: &DataDirs,
    install: &GameInstall,
    saves: &[SaveDir],
    check_dormant_stashes: bool,
) -> Result<()> {
    let mine: BTreeSet<String> = saves.iter().map(|d| canonical_save_key(&d.path)).collect();
    if mine.is_empty() {
        return Ok(());
    }
    for other in crate::game::known(dirs).unwrap_or_default() {
        if other.id == install.id || other.kind != GameKind::Client {
            continue;
        }
        let Ok(other_saves) = super::save_dirs(&other) else {
            continue;
        };
        if !other_saves
            .iter()
            .any(|d| mine.contains(&canonical_save_key(&d.path)))
        {
            continue;
        }
        let other_owner = read_owner_state(dirs, &other.id)?.active;
        let other_pending = journal_path(dirs, &other.id).is_file();
        let conflict = if check_dormant_stashes {
            let other_isolated_active = active_profile(dirs, &other)
                .and_then(|pid| profile::get(dirs, &pid).ok())
                .is_some_and(|p| p.isolated_saves);
            other_owner != SaveOwner::Shared
                || other_pending
                || other_isolated_active
                || !list_stashed_profiles(dirs, &other.id).is_empty()
                || stash_dir(dirs, &other.id, &SaveOwner::Shared).join(SET_JSON).is_file()
        } else {
            other_owner != SaveOwner::Shared || other_pending
        };
        if conflict {
            return Err(Error::new(
                ErrorCode::Conflict,
                format!(
                    "Install \"{}\" shares a save folder with \"{}\" which already uses isolated profile saves.",
                    install.id, other.id
                ),
            ));
        }
    }
    Ok(())
}

// ---- core journaled swap ----

fn execute_swap_locked(
    dirs: &DataDirs,
    install: &GameInstall,
    saves: &[SaveDir],
    from: &SaveOwner,
    to: &SaveOwner,
    running: &dyn Fn() -> Result<bool>,
) -> Result<SwapReport> {
    check_install_id(&install.id)?;
    validate_owner(from)?;
    validate_owner(to)?;
    if running()? {
        return Err(Error::new(
            ErrorCode::GameRunning,
            "Quit Enshrouded before switching to a profile with its own worlds and characters.",
        ));
    }
    check_no_conflicting_install(dirs, install, saves, *to != SaveOwner::Shared)?;
    // what a switch cut short before its journal left: copies of a set, the live files were not touched yet
    cleanup_swap_temps(install, saves, true);

    let from_stash = stash_dir(dirs, &install.id, from);
    let to_stash = stash_dir(dirs, &install.id, to);
    refuse_symlink_path(&dirs.root, &from_stash)?;
    refuse_symlink_path(&dirs.root, &to_stash)?;

    // Verify incoming stash BEFORE touching anything!
    let to_manifest = if to_stash.join(SET_JSON).is_file() {
        Some(verify_set_dir_for(dirs, install, to, &to_stash)?)
    } else {
        None
    };

    // Phase 1: Automatic pre-swap safety backup (never lost even if disk fails mid-swap).
    let store = client_store(dirs, install, active_profile(dirs, install));
    let all_backup_dirs = with_kiln_world_dirs(install, saves);
    let note = format!("before switching saves from {} to {}", from.label(), to.label());
    let backup = backup_into(&store, &all_backup_dirs, BackupReason::ProfileSwap, Some(&note), None, None)?;
    let _ = prune_in(&store, Some(&backup.id));

    // Phase 2: Snapshot & verify outgoing owner's live saves into `from_stash` BEFORE mutating live folders.
    let from_manifest = stash_live_saves(install, saves, from, &from_stash)?;
    let (from_worlds, from_unknown) = worlds_in_set(&from_stash, &from_manifest.entries);
    let from_worlds_opt = (!from_unknown).then_some(from_worlds);

    // Re-check game didn't start while we were backing up & stashing.
    if running()? {
        return Err(Error::new(
            ErrorCode::GameRunning,
            "Enshrouded started during profile save preparation; active saves were not changed.",
        ));
    }

    // Phase 3: The durable swap journal (from & to stashes + backup are all complete and verified on disk), written once
    // the incoming files are staged and right before the first live file changes. A cut during the staging, which takes
    // as long as the worlds are big, leaves nothing to recover: whoever plays on then keeps what they play.
    let mut journal = SwapJournal {
        format: 1,
        game_id: install.id.clone(),
        from: from.clone(),
        to: to.clone(),
        from_stash_dir: from_stash.display().to_string(),
        to_stash_dir: to_stash.display().to_string(),
        backup_id: backup.id.clone(),
        phase: SwapPhase::Swapping,
        started: rfc3339(SystemTime::now()),
        played_backup_id: None,
    };
    let first_change = || {
        if running()? {
            return Err(Error::new(
                ErrorCode::GameRunning,
                "Enshrouded started during profile save preparation; active saves were not changed.",
            ));
        }
        write_journal(dirs, &journal)
    };

    // Phase 4: Atomically apply incoming save set to live save folders.
    let mut rollback_failed = false;
    let apply_res = apply_set_to_live(
        install,
        saves,
        to_manifest.as_ref().map(|_| to_stash.as_path()),
        to_manifest.as_ref(),
        from_worlds_opt.as_ref(),
        &mut rollback_failed,
        &first_change,
    );
    if let Err(e) = apply_res {
        #[cfg(test)]
        if e.message == "SIMULATED_MID_SWAP_CRASH" || super::tests::is_power_cut(&e) {
            return Err(e);
        }
        // Half put back: the journal stays, so the next start finishes it, and no later switch stashes the mix over
        // the outgoing owner's verified set.
        if rollback_failed {
            return Err(Error::new(
                e.code,
                format!("{}; safety backup: {}. Kiln puts your saves back at its next start", e.message, backup.id),
            ));
        }
        // Ordinary error was rolled back inside apply_set_to_live: clear journal and report safety backup.
        let _ = remove_journal(dirs, &install.id);
        return Err(Error::new(
            e.code,
            format!("{}; safety backup: {}", e.message, backup.id),
        ));
    }

    let world_files_omitted = to_manifest.as_ref().is_some_and(|m| m.world_files.is_none());

    // Phase 5: Mark committed, update live owner pointer durably, then remove journal.
    journal.phase = SwapPhase::Committed;
    write_journal(dirs, &journal)?;
    let next_state = SavesOwnerState {
        format: 1,
        game_id: install.id.clone(),
        active: to.clone(),
        updated: rfc3339(SystemTime::now()),
        last_backup_id: Some(backup.id.clone()),
    };
    write_owner_state(dirs, &next_state)?;
    remove_journal(dirs, &install.id)?;

    Ok(SwapReport {
        swapped: true,
        from: from.clone(),
        to: to.clone(),
        backup_id: Some(backup.id),
        steam_cloud_warning: saves.iter().any(|d| d.steam_id.is_some()),
        recovery_note: None,
        world_files_omitted,
    })
}

pub fn sync_for_owner_in(
    dirs: &DataDirs,
    install: &GameInstall,
    saves: &[SaveDir],
    target: &SaveOwner,
    running: &dyn Fn() -> Result<bool>,
) -> Result<SwapReport> {
    if install.kind != GameKind::Client {
        return Ok(SwapReport {
            swapped: false,
            from: SaveOwner::Shared,
            to: target.clone(),
            backup_id: None,
            steam_cloud_warning: false,
            recovery_note: None,
            world_files_omitted: false,
        });
    }
    check_install_id(&install.id)?;
    validate_owner(target)?;
    let jp = journal_path(dirs, &install.id);
    refuse_symlink_path(&dirs.root, &jp)?;

    // Fast path for default shared profiles: when no journal exists, live owner is Shared, and target is Shared,
    // do zero save I/O.
    if *target == SaveOwner::Shared
        && !jp.is_file()
        && read_owner_state(dirs, &install.id)?.active == SaveOwner::Shared
    {
        return Ok(SwapReport {
            swapped: false,
            from: SaveOwner::Shared,
            to: SaveOwner::Shared,
            backup_id: None,
            steam_cloud_warning: false,
            recovery_note: None,
            world_files_omitted: false,
        });
    }

    let _lock = backup_lock(dirs, install)?;
    let _core = new_build_lock(&install.path)?;
    let recovery_note = recover_pending_locked(dirs, install, saves, running)?;
    let current = read_owner_state(dirs, &install.id)?.active;
    if current == *target {
        return Ok(SwapReport {
            swapped: false,
            from: current,
            to: target.clone(),
            backup_id: None,
            steam_cloud_warning: false,
            recovery_note,
            world_files_omitted: false,
        });
    }
    let mut report = execute_swap_locked(dirs, install, saves, &current, target, running)?;
    report.recovery_note = recovery_note;
    Ok(report)
}

pub fn sync_for_owner(dirs: &DataDirs, install: &GameInstall, target: &SaveOwner) -> Result<SwapReport> {
    if install.kind != GameKind::Client {
        return Ok(SwapReport {
            swapped: false,
            from: SaveOwner::Shared,
            to: target.clone(),
            backup_id: None,
            steam_cloud_warning: false,
            recovery_note: None,
            world_files_omitted: false,
        });
    }
    check_install_id(&install.id)?;
    validate_owner(target)?;
    let jp = journal_path(dirs, &install.id);
    refuse_symlink_path(&dirs.root, &jp)?;
    if *target == SaveOwner::Shared
        && !jp.is_file()
        && read_owner_state(dirs, &install.id)?.active == SaveOwner::Shared
    {
        return Ok(SwapReport {
            swapped: false,
            from: SaveOwner::Shared,
            to: SaveOwner::Shared,
            backup_id: None,
            steam_cloud_warning: false,
            recovery_note: None,
            world_files_omitted: false,
        });
    }
    let saves = super::save_dirs(install)?;
    sync_for_owner_in(dirs, install, &saves, target, &|| game_is_running(install))
}

pub(crate) fn needs_sync(
    dirs: &DataDirs,
    install: &GameInstall,
    profile: Option<&Profile>,
) -> Result<bool> {
    if install.kind != GameKind::Client {
        return Ok(false);
    }
    check_install_id(&install.id)?;
    let jp = journal_path(dirs, &install.id);
    refuse_symlink_path(&dirs.root, &jp)?;
    if jp.is_file() {
        return Ok(true);
    }
    let target = owner_for_profile(profile);
    Ok(read_owner_state(dirs, &install.id)?.active != target)
}

/// Called from `profile::activate_inner` / `sfi::activate` right before committing `profile.json`.
pub(crate) fn sync_for_profile_activation(
    dirs: &DataDirs,
    install: &GameInstall,
    profile: &Profile,
) -> Result<(Vec<String>, bool)> {
    if install.kind != GameKind::Client {
        return Ok((Vec::new(), false));
    }
    let target = owner_for_profile(Some(profile));
    let report = sync_for_owner(dirs, install, &target)?;
    let mut notes = Vec::new();
    if let Some(rec) = report.recovery_note {
        notes.push(rec);
    }
    if report.swapped && report.steam_cloud_warning {
        notes.push(
            "Switched isolated worlds and characters in a Steam Cloud folder. If Steam asks about a cloud conflict on next launch, choose Local."
                .into(),
        );
    }
    if report.swapped && report.world_files_omitted {
        notes.push(super::WORLD_FILES_OMITTED_NOTE.into());
    }
    Ok((notes, report.swapped))
}

/// True if `profile_id` currently owns live saves or is referenced by a pending swap journal on any install (blocks `profile::delete`).
pub fn is_live_owner(dirs: &DataDirs, profile_id: &str) -> Result<bool> {
    if !profile::is_profile_id(profile_id) {
        return Ok(false);
    }
    let want = SaveOwner::Profile { profile_id: profile_id.to_string() };
    for g in crate::game::known(dirs).unwrap_or_default() {
        if g.kind != GameKind::Client {
            continue;
        }
        if read_owner_state(dirs, &g.id)?.active == want {
            return Ok(true);
        }
        if read_journal(dirs, &g.id)?.is_some_and(|j| j.from == want || j.to == want) {
            return Ok(true);
        }
    }
    // Also inspect any `*.saves-owner.json` / `*.saves-swap.journal.json` files directly (in case an install isn't in `known()`).
    for e in std::fs::read_dir(dirs.installs()).into_iter().flatten().flatten() {
        let name = e.file_name().to_string_lossy().into_owned();
        if let Some(gid) = name.strip_suffix(".saves-owner.json")
            && check_install_id(gid).is_ok()
            && read_owner_state(dirs, gid).is_ok_and(|st| st.active == want)
        {
            return Ok(true);
        }
        if let Some(gid) = name.strip_suffix(".saves-swap.journal.json")
            && check_install_id(gid).is_ok()
            && read_journal(dirs, gid).is_ok_and(|j| j.is_some_and(|j| j.from == want || j.to == want))
        {
            return Ok(true);
        }
    }
    Ok(false)
}

// ---- status & toggling isolation ----

fn list_stashed_profiles(dirs: &DataDirs, game_id: &str) -> Vec<StashedProfileInfo> {
    if check_install_id(game_id).is_err() {
        return Vec::new();
    }
    let mut out = Vec::new();
    for e in std::fs::read_dir(dirs.profiles()).into_iter().flatten().flatten() {
        let pid = e.file_name().to_string_lossy().into_owned();
        if !profile::is_profile_id(&pid) {
            continue;
        }
        let Ok(p) = profile::get(dirs, &pid) else { continue };
        let owner = SaveOwner::Profile { profile_id: pid.clone() };
        let set_dir = stash_dir(dirs, game_id, &owner);
        let set_file = set_dir.join(SET_JSON);
        if refuse_symlink_path(&dirs.root, &set_file).is_err() {
            continue;
        }
        let Ok(text) = std::fs::read_to_string(&set_file) else { continue };
        let Ok(m) = serde_json::from_str::<SaveSetManifest>(&text) else { continue };
        if m.format != 1 || m.game_id != game_id || m.owner != owner {
            continue;
        }
        out.push(StashedProfileInfo {
            profile_id: p.id,
            profile_name: p.name,
            files: m.files,
            bytes: m.bytes,
            updated: m.updated,
        });
    }
    out.sort_by(|a, b| a.profile_name.to_lowercase().cmp(&b.profile_name.to_lowercase()));
    out
}

pub fn status_in(
    dirs: &DataDirs,
    install: &GameInstall,
    saves: &[SaveDir],
    running: &dyn Fn() -> Result<bool>,
) -> Result<ProfileSavesStatus> {
    let mut recovery_note = None;
    let mut pending_recovery = false;
    if install.kind == GameKind::Client && journal_path(dirs, &install.id).is_file() {
        if running()? {
            pending_recovery = true;
        } else {
            recovery_note = recover_pending_in(dirs, install, saves, running)?;
        }
    }
    let active_id = active_profile(dirs, install);
    let active_prof = active_id.as_deref().and_then(|id| profile::get(dirs, id).ok());
    let live_owner = read_owner_state(dirs, &install.id)?.active;
    Ok(ProfileSavesStatus {
        game_id: install.id.clone(),
        active_profile_id: active_id,
        active_profile_name: active_prof.as_ref().map(|p| p.name.clone()),
        isolated: active_prof.as_ref().is_some_and(|p| p.isolated_saves),
        live_owner,
        steam_cloud: saves.iter().any(|d| d.steam_id.is_some()),
        recovery_note: recovery_note
            .or_else(|| SAID.lock().ok()?.get(&(dirs.root.clone(), install.id.clone())).cloned()),
        pending_recovery,
        stashed_profiles: list_stashed_profiles(dirs, &install.id),
    })
}

pub fn status(dirs: &DataDirs, install: &GameInstall) -> Result<ProfileSavesStatus> {
    let saves = super::save_dirs(install)?;
    status_in(dirs, install, &saves, &|| game_is_running(install))
}

pub fn set_profile_isolation(
    dirs: &DataDirs,
    profile_id: &str,
    install: Option<&GameInstall>,
    isolated: bool,
    seed_mode: Option<SeedMode>,
) -> Result<SetIsolationResult> {
    match install {
        Some(inst) => {
            let saves = super::save_dirs(inst)?;
            set_profile_isolation_in(
                dirs,
                profile_id,
                Some((inst, saves.as_slice())),
                isolated,
                seed_mode,
                &|| game_is_running(inst),
            )
        }
        None => set_profile_isolation_in(dirs, profile_id, None, isolated, seed_mode, &|| Ok(false)),
    }
}

pub fn set_profile_isolation_in(
    dirs: &DataDirs,
    profile_id: &str,
    install: Option<(&GameInstall, &[SaveDir])>,
    isolated: bool,
    seed_mode: Option<SeedMode>,
    running: &dyn Fn() -> Result<bool>,
) -> Result<SetIsolationResult> {
    let _quick = crate::quick::hold(dirs)?;
    let _one = profile::one_at_a_time();
    let _references = profile::references_lock(dirs)?;

    let mut prof = profile::get(dirs, profile_id)?;
    let prof_owner = SaveOwner::Profile { profile_id: prof.id.clone() };
    let mut backup_id = None;
    let mut live_modified = false;
    let mut has_steam_cloud = false;
    let mut world_files_omitted = false;

    let client_install = install.filter(|(i, _)| i.kind == GameKind::Client);
    if isolated && seed_mode == Some(SeedMode::CopyCurrent) && client_install.is_none() {
        return Err(Error::invalid(
            "Copying current worlds and characters requires selecting a game installation.",
        ));
    }

    let passed_id = client_install.map(|(inst, _)| inst.id.as_str());
    if let Some((inst, saves)) = client_install {
        check_install_id(&inst.id)?;
        let _lock = backup_lock(dirs, inst)?;
        let _core = new_build_lock(&inst.path)?;
        let _ = recover_pending_locked(dirs, inst, saves, running)?;

        let active_here = active_profile(dirs, inst).as_deref() == Some(prof.id.as_str());
        let live = read_owner_state(dirs, &inst.id)?.active;
        let p_stash = stash_dir(dirs, &inst.id, &prof_owner);
        refuse_symlink_path(&dirs.root, &p_stash)?;

        if isolated && (!prof.isolated_saves || (active_here && live != prof_owner)) {
            check_no_conflicting_install(dirs, inst, saves, true)?;
            let seed = seed_mode.unwrap_or_else(|| {
                if p_stash.join(SET_JSON).is_file() {
                    SeedMode::KeepExisting
                } else {
                    SeedMode::CopyCurrent
                }
            });

            if active_here {
                if live != prof_owner {
                    if running()? {
                        return Err(Error::new(
                            ErrorCode::GameRunning,
                            "Quit Enshrouded before enabling isolated saves on the active profile.",
                        ));
                    }
                    if seed != SeedMode::KeepExisting {
                        keep_replaced_set(dirs, inst, &prof, &p_stash)?;
                    }
                    match seed {
                        SeedMode::CopyCurrent => {
                            // Safety backup + stash Shared (so switching back to shared keeps a verified copy),
                            // while current live saves remain in place and become owned by this profile!
                            let store = client_store(dirs, inst, Some(prof.id.clone()));
                            let all_dirs = with_kiln_world_dirs(inst, saves);
                            let note = format!("before isolating saves for profile \"{}\"", prof.name);
                            let bk = backup_into(&store, &all_dirs, BackupReason::ProfileSwap, Some(&note), None, None)?;
                            let _ = prune_in(&store, Some(&bk.id));
                            backup_id = Some(bk.id.clone());

                            let prev_stash = stash_dir(dirs, &inst.id, &live);
                            refuse_symlink_path(&dirs.root, &prev_stash)?;
                            stash_live_saves(inst, saves, &live, &prev_stash)?;
                            stash_live_saves(inst, saves, &prof_owner, &p_stash)?;
                            write_owner_state(
                                dirs,
                                &SavesOwnerState {
                                    format: 1,
                                    game_id: inst.id.clone(),
                                    active: prof_owner.clone(),
                                    updated: rfc3339(SystemTime::now()),
                                    last_backup_id: Some(bk.id),
                                },
                            )?;
                        }
                        SeedMode::Empty => {
                            write_empty_stash(&inst.id, &prof_owner, &p_stash)?;
                            let rep = execute_swap_locked(dirs, inst, saves, &live, &prof_owner, running)?;
                            backup_id = rep.backup_id;
                            live_modified |= rep.swapped;
                            has_steam_cloud |= rep.steam_cloud_warning;
                            world_files_omitted |= rep.world_files_omitted;
                        }
                        SeedMode::KeepExisting => {
                            if p_stash.join(SET_JSON).is_file() {
                                verify_set_dir_for(dirs, inst, &prof_owner, &p_stash)?;
                            } else {
                                write_empty_stash(&inst.id, &prof_owner, &p_stash)?;
                            }
                            let rep = execute_swap_locked(dirs, inst, saves, &live, &prof_owner, running)?;
                            backup_id = rep.backup_id;
                            live_modified |= rep.swapped;
                            has_steam_cloud |= rep.steam_cloud_warning;
                            world_files_omitted |= rep.world_files_omitted;
                        }
                    }
                }
            } else if !prof.isolated_saves {
                // Inactive profile: always take an automatic safety backup before preparing its Own saves stash
                // (whether copying current saves or starting empty, and whether or not it will be loaded right away),
                // without touching live saves.
                if running()? {
                    return Err(Error::new(
                        ErrorCode::GameRunning,
                        match seed {
                            SeedMode::CopyCurrent => "Quit Enshrouded before copying active saves into another profile.",
                            SeedMode::Empty | SeedMode::KeepExisting => {
                                "Quit Enshrouded before preparing isolated saves for another profile."
                            }
                        },
                    ));
                }
                let store = client_store(dirs, inst, active_profile(dirs, inst));
                let all_dirs = with_kiln_world_dirs(inst, saves);
                let note = format!("before isolating saves for profile \"{}\"", prof.name);
                let bk = backup_into(&store, &all_dirs, BackupReason::ProfileSwap, Some(&note), None, None)?;
                let _ = prune_in(&store, Some(&bk.id));
                backup_id = Some(bk.id);
                if seed != SeedMode::KeepExisting {
                    keep_replaced_set(dirs, inst, &prof, &p_stash)?;
                }

                match seed {
                    SeedMode::CopyCurrent => {
                        if running()? {
                            return Err(Error::new(
                                ErrorCode::GameRunning,
                                "Enshrouded started during profile save preparation; active saves were not changed.",
                            ));
                        }
                        stash_live_saves(inst, saves, &prof_owner, &p_stash)?;
                    }
                    SeedMode::Empty => {
                        write_empty_stash(&inst.id, &prof_owner, &p_stash)?;
                    }
                    SeedMode::KeepExisting => {
                        if p_stash.join(SET_JSON).is_file() {
                            verify_set_dir_for(dirs, inst, &prof_owner, &p_stash)?;
                        } else {
                            write_empty_stash(&inst.id, &prof_owner, &p_stash)?;
                        }
                    }
                }
            }
        } else if !isolated && (prof.isolated_saves || live == prof_owner) && live == prof_owner {
            if running()? {
                return Err(Error::new(
                    ErrorCode::GameRunning,
                    "Quit Enshrouded before switching this profile back to shared saves.",
                ));
            }
            // Stashes this profile's live saves (never deletes them!) and restores Shared.
            let rep = execute_swap_locked(dirs, inst, saves, &prof_owner, &SaveOwner::Shared, running)?;
            backup_id = rep.backup_id;
            live_modified |= rep.swapped;
            has_steam_cloud |= rep.steam_cloud_warning;
            world_files_omitted |= rep.world_files_omitted;
        }
    }

    if !isolated {
        let known = crate::game::known(dirs).unwrap_or_default();
        let known_ids: BTreeSet<&str> = known.iter().map(|g| g.id.as_str()).collect();
        for other in &known {
            if other.kind != GameKind::Client || Some(other.id.as_str()) == passed_id {
                continue;
            }
            if journal_path(dirs, &other.id).is_file() {
                let _ = recover_pending(dirs, other)?;
            }
            if read_owner_state(dirs, &other.id)?.active == prof_owner {
                let rep = sync_for_owner(dirs, other, &SaveOwner::Shared)?;
                if backup_id.is_none() {
                    backup_id = rep.backup_id;
                }
                live_modified |= rep.swapped;
                has_steam_cloud |= rep.steam_cloud_warning;
                world_files_omitted |= rep.world_files_omitted;
            }
        }
        for e in std::fs::read_dir(dirs.installs()).into_iter().flatten().flatten() {
            let name = e.file_name().to_string_lossy().into_owned();
            if let Some(gid) = name.strip_suffix(".saves-owner.json")
                && Some(gid) != passed_id
                && !known_ids.contains(gid)
                && check_install_id(gid).is_ok()
                && read_owner_state(dirs, gid)?.active == prof_owner
            {
                return Err(Error::new(
                    ErrorCode::Conflict,
                    format!("Install \"{gid}\" still uses live saves for this profile; reconnect that install before disabling isolation."),
                ));
            }
            if let Some(gid) = name.strip_suffix(".saves-swap.journal.json")
                && Some(gid) != passed_id
                && !known_ids.contains(gid)
                && check_install_id(gid).is_ok()
                && read_journal(dirs, gid)?.is_some_and(|j| j.from == prof_owner || j.to == prof_owner)
            {
                return Err(Error::new(
                    ErrorCode::Conflict,
                    format!("Install \"{gid}\" has an interrupted save switch for this profile; reconnect that install before disabling isolation."),
                ));
            }
        }
    }

    if prof.isolated_saves != isolated {
        prof = profile::set_isolated_saves_locked(dirs, &prof.id, isolated)?;
    }

    let status = match install {
        Some((inst, saves)) => Some(status_in(dirs, inst, saves, running)?),
        None => None,
    };

    Ok(SetIsolationResult {
        profile: prof,
        status,
        backup_id,
        steam_cloud_warning: live_modified && has_steam_cloud,
        world_files_omitted,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::game::{PathMode, Platform};
    use std::cell::Cell;
    use std::sync::atomic::{AtomicU64, Ordering};

    thread_local! {
        static CRASH_MID_SWAP: Cell<bool> = const { Cell::new(false) };
    }

    pub(super) fn consume_mid_swap_crash() -> bool {
        CRASH_MID_SWAP.with(|c| c.replace(false))
    }

    struct TempEnv {
        root: PathBuf,
        dirs: DataDirs,
        install: GameInstall,
        remote: PathBuf,
        saves: Vec<SaveDir>,
    }

    impl TempEnv {
        fn new(name: &str) -> Self {
            static NEXT: AtomicU64 = AtomicU64::new(0);
            let root = std::env::temp_dir().join(format!(
                "kiln-prof-saves-unit-{name}-{}-{}",
                std::process::id(),
                NEXT.fetch_add(1, Ordering::Relaxed)
            ));
            let _ = std::fs::remove_dir_all(&root);
            let dirs = DataDirs::at(root.join("data"));
            let game = root.join("game");
            let remote = root.join("steam/userdata/12345/1203620/remote");
            std::fs::create_dir_all(game.join("kiln")).unwrap();
            std::fs::write(game.join("enshrouded.exe"), b"MZ").unwrap();
            std::fs::create_dir_all(&remote).unwrap();
            let install = GameInstall {
                id: format!("ps-{name}"),
                kind: GameKind::Client,
                path: game,
                exe: "enshrouded.exe".into(),
                app_id: crate::CLIENT_APP_ID,
                library: None,
                platform: Platform::Proton,
                prefix: None,
                build_id: None,
                exe_sha256: None,
                steam_flavor: None,
                path_mode: PathMode::Copy,
                source: "manual".into(),
            };
            let saves = vec![SaveDir {
                label: "steam-12345".into(),
                path: remote.clone(),
                steam_id: Some("12345".into()),
                recursive: false,
            }];
            Self { root, dirs, install, remote, saves }
        }
    }

    impl Drop for TempEnv {
        fn drop(&mut self) {
            crate::saves::set_test_save_dirs(None);
            let _ = std::fs::remove_dir_all(&self.root);
        }
    }

    #[test]
    fn simulated_mid_swap_crash_recovers_all_files_on_next_open() {
        let env = TempEnv::new("mid-crash");
        let creative = profile::create(&env.dirs, "Creative", None).unwrap();
        let regular = profile::create(&env.dirs, "Regular", None).unwrap();
        profile::activate(&env.dirs, &regular.id, &env.install).unwrap();

        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-shared-world-bytes").unwrap();
        std::fs::write(env.remote.join("character0.ksd"), b"SV2C-shared-char-bytes").unwrap();
        std::fs::write(env.remote.join("user_settings.json"), b"{\"keep\":true}").unwrap();

        // Seed creative (inactive) with empty saves
        set_profile_isolation_in(
            &env.dirs, &creative.id, Some((&env.install, &env.saves)), true, Some(SeedMode::Empty), &|| Ok(false),
        ).unwrap();

        // Inject hard crash mid-swap from Shared -> Creative
        CRASH_MID_SWAP.with(|c| c.set(true));
        let err = sync_for_owner_in(
            &env.dirs, &env.install, &env.saves,
            &SaveOwner::Profile { profile_id: creative.id.clone() }, &|| Ok(false),
        ).unwrap_err();
        assert_eq!(err.message, "SIMULATED_MID_SWAP_CRASH");
        // Live saves were moved away mid-crash and journal stays on disk!
        assert!(!env.remote.join("world0.ksd").exists());
        assert!(journal_path(&env.dirs, &env.install.id).is_file());

        // Recovery on next open restores EVERY shared save file byte-identically!
        let note = recover_pending_in(&env.dirs, &env.install, &env.saves, &|| Ok(false))
            .unwrap()
            .expect("recovery note");
        assert!(note.contains("restored"));
        assert!(!journal_path(&env.dirs, &env.install.id).exists());
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), b"SV2C-shared-world-bytes");
        assert_eq!(std::fs::read(env.remote.join("character0.ksd")).unwrap(), b"SV2C-shared-char-bytes");
        assert_eq!(std::fs::read(env.remote.join("user_settings.json")).unwrap(), b"{\"keep\":true}");
    }

    #[test]
    fn corrupted_target_stash_refuses_before_mutating_live_saves() {
        let env = TempEnv::new("corrupt-stash");
        let creative = profile::create(&env.dirs, "Creative", None).unwrap();
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-live-shared").unwrap();

        set_profile_isolation_in(
            &env.dirs, &creative.id, Some((&env.install, &env.saves)), true, Some(SeedMode::CopyCurrent), &|| Ok(false),
        ).unwrap();
        let stashed = stash_dir(&env.dirs, &env.install.id, &SaveOwner::Profile { profile_id: creative.id.clone() })
            .join("steam-12345/world0.ksd");
        std::fs::write(&stashed, b"CORRUPTED").unwrap();

        let err = sync_for_owner_in(
            &env.dirs, &env.install, &env.saves,
            &SaveOwner::Profile { profile_id: creative.id.clone() }, &|| Ok(false),
        ).unwrap_err();
        assert_eq!(err.code, ErrorCode::HashMismatch);
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), b"SV2C-live-shared");
        assert!(!journal_path(&env.dirs, &env.install.id).exists());
    }

    #[test]
    fn profile_activate_and_deactivate_swap_isolated_saves_end_to_end() {
        let env = TempEnv::new("activate-swap");
        crate::saves::set_test_save_dirs(Some(env.saves.clone()));

        let regular = profile::create(&env.dirs, "Regular", None).unwrap();
        let creative = profile::create(&env.dirs, "Creative", None).unwrap();
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-regular-world").unwrap();

        profile::activate(&env.dirs, &regular.id, &env.install).unwrap();
        // Enable isolated saves on inactive Creative with SeedMode::CopyCurrent -> then switch to Creative!
        set_profile_isolation(&env.dirs, &creative.id, Some(&env.install), true, Some(SeedMode::CopyCurrent)).unwrap();
        // Verify ProfileSummary exposes isolated_saves
        let summaries = profile::list(&env.dirs).unwrap();
        assert!(summaries.iter().find(|s| s.id == creative.id).unwrap().isolated_saves);
        assert!(!summaries.iter().find(|s| s.id == regular.id).unwrap().isolated_saves);

        // Activate Creative via profile::activate -> live owner switches to Creative!
        let act = profile::activate(&env.dirs, &creative.id, &env.install).unwrap();
        assert!(act.warnings.iter().any(|w| w.contains("Steam Cloud")), "Steam Cloud reminder in activation notes: {:?}", act.warnings);
        assert_eq!(read_owner_state(&env.dirs, &env.install.id).unwrap().active, SaveOwner::Profile { profile_id: creative.id.clone() });
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), b"SV2C-regular-world");

        // Player edits Creative's world
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-creative-castle").unwrap();

        // Activate Regular -> Creative stashed, Regular restored!
        profile::activate(&env.dirs, &regular.id, &env.install).unwrap();
        assert_eq!(read_owner_state(&env.dirs, &env.install.id).unwrap().active, SaveOwner::Shared);
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), b"SV2C-regular-world");

        // Activate Creative again -> Creative castle comes back!
        profile::activate(&env.dirs, &creative.id, &env.install).unwrap();
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), b"SV2C-creative-castle");

        // Deactivate ("No profile") -> Creative stashed, Shared restored!
        profile::deactivate(&env.dirs, &env.install).unwrap();
        assert_eq!(read_owner_state(&env.dirs, &env.install.id).unwrap().active, SaveOwner::Shared);
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), b"SV2C-regular-world");
    }

    #[test]
    fn conflicting_install_sharing_save_dir_and_tampered_set_manifest_are_refused() {
        let env = TempEnv::new("conflict-shared-dir");
        crate::saves::set_test_save_dirs(Some(env.saves.clone()));
        let creative = profile::create(&env.dirs, "Creative", None).unwrap();
        let other_prof = profile::create(&env.dirs, "Other", None).unwrap();

        let mut install_b = env.install.clone();
        install_b.id = "ps-second-install".into();
        install_b.path = env.root.join("game-b");
        std::fs::create_dir_all(install_b.path.join("kiln")).unwrap();
        std::fs::write(install_b.path.join("enshrouded.exe"), b"MZ").unwrap();

        crate::game::write_record(&env.dirs, &env.install, None).unwrap();
        crate::game::write_record(&env.dirs, &install_b, None).unwrap();
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-shared").unwrap();

        // Install A isolates Creative on the shared Steam remote/ directory.
        set_profile_isolation_in(
            &env.dirs, &creative.id, Some((&env.install, &env.saves)), true, Some(SeedMode::Empty), &|| Ok(false),
        ).unwrap();

        // Install B (pointing at the SAME steam-12345 save directory) must REFUSE to swap/isolate!
        let err = set_profile_isolation_in(
            &env.dirs, &other_prof.id, Some((&install_b, &env.saves)), true, Some(SeedMode::Empty), &|| Ok(false),
        ).unwrap_err();
        assert_eq!(err.code, ErrorCode::Conflict);

        // Tampered set.json trying to write non-managed file user_settings.json must be refused by verify_set_dir!
        let stash = stash_dir(&env.dirs, &env.install.id, &SaveOwner::Profile { profile_id: creative.id });
        std::fs::create_dir_all(stash.join("steam-12345")).unwrap();
        std::fs::write(stash.join("steam-12345/user_settings.json"), b"EVIL").unwrap();
        let entry = SaveSetEntry {
            dir: "steam-12345".into(),
            rel: "user_settings.json".into(),
            size: 4,
            sha256: hash::sha256_hex(b"EVIL"),
        };
        let manifest = SaveSetManifest {
            format: 1,
            game_id: env.install.id.clone(),
            owner: SaveOwner::Profile { profile_id: "creative".into() },
            updated: "2026-12-08T00:00:00Z".into(),
            files: 1,
            bytes: 4,
            manifest_sha256: compute_set_sha256(std::slice::from_ref(&entry)),
            character_items: false,
            entries: vec![entry],
            world_files: None,
            world_files_sha256: None,
        };
        std::fs::write(stash.join(SET_JSON), serde_json::to_vec_pretty(&manifest).unwrap()).unwrap();
        let tamper_err = verify_set_dir(&stash).unwrap_err();
        assert_eq!(tamper_err.code, ErrorCode::Schema);
    }

    #[test]
    fn failed_profile_activation_rolls_back_save_swap_and_profile_save_preserves_isolated_saves() {
        let env = TempEnv::new("rollback-save-preserve");
        crate::saves::set_test_save_dirs(Some(env.saves.clone()));

        let regular = profile::create(&env.dirs, "Regular", None).unwrap();
        let creative = profile::create(&env.dirs, "Creative", None).unwrap();
        profile::activate(&env.dirs, &regular.id, &env.install).unwrap();

        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-regular-survival").unwrap();

        set_profile_isolation_in(
            &env.dirs, &creative.id, Some((&env.install, &env.saves)), true, Some(SeedMode::Empty), &|| Ok(false),
        ).unwrap();

        // Verify profile::save preserves stored isolated_saves if caller passes false (e.g. partial client).
        let mut creative_loaded = profile::get(&env.dirs, &creative.id).unwrap();
        assert!(creative_loaded.isolated_saves);
        creative_loaded.isolated_saves = false;
        creative_loaded.notes = "updated notes".into();
        let saved_back = profile::save(&env.dirs, &creative_loaded).unwrap();
        assert!(saved_back.isolated_saves, "profile::save must preserve isolated_saves flag");

        // Force durable::json(&pj, ...) to fail after sync_for_profile_activation by putting a directory at kiln/profile.json.
        std::fs::remove_file(env.install.path.join("kiln/profile.json")).unwrap();
        std::fs::create_dir_all(env.install.path.join("kiln/profile.json")).unwrap();

        let err = profile::activate(&env.dirs, &creative.id, &env.install).unwrap_err();
        assert_ne!(err.code, ErrorCode::GameRunning);
        assert_eq!(
            read_owner_state(&env.dirs, &env.install.id).unwrap().active,
            SaveOwner::Shared,
            "failed profile activation MUST roll back saves-owner.json to previous owner"
        );
        assert_eq!(
            std::fs::read(env.remote.join("world0.ksd")).unwrap(),
            b"SV2C-regular-survival",
            "failed profile activation MUST roll back live save files"
        );
    }

    #[test]
    fn isolation_disable_without_game_restores_shared_and_refresh_active_syncs_out_of_sync_owner() {
        let env = TempEnv::new("iso-nogame-refresh");
        crate::saves::set_test_save_dirs(Some(env.saves.clone()));
        crate::game::write_record(&env.dirs, &env.install, None).unwrap();

        let creative = profile::create(&env.dirs, "Creative", None).unwrap();
        profile::activate(&env.dirs, &creative.id, &env.install).unwrap();
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-shared-world").unwrap();

        // CopyCurrent without a game install must refuse rather than silently skipping the copy.
        let no_game_copy = set_profile_isolation(&env.dirs, &creative.id, None, true, Some(SeedMode::CopyCurrent)).unwrap_err();
        assert_eq!(no_game_copy.code, ErrorCode::InvalidArgument);

        // Enable isolation with Empty on active Creative (with Kiln sidecar + Steam world).
        let (shared_k_guid, creative_k_guid) = ("11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222");
        let shared_sidecar = env.install.path.join(format!("kiln/data/worlds/{shared_k_guid}/m.json"));
        let creative_sidecar = env.install.path.join(format!("kiln/data/worlds/{creative_k_guid}/m.json"));
        std::fs::create_dir_all(shared_sidecar.parent().unwrap()).unwrap();
        std::fs::write(&shared_sidecar, b"{\"side\":\"shared\"}").unwrap();

        set_profile_isolation(&env.dirs, &creative.id, Some(&env.install), true, Some(SeedMode::Empty)).unwrap();
        assert!(!env.remote.join("world0.ksd").exists());
        assert!(!shared_sidecar.exists());
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-creative-world").unwrap();
        std::fs::create_dir_all(creative_sidecar.parent().unwrap()).unwrap();
        std::fs::write(&creative_sidecar, b"{\"side\":\"creative\"}").unwrap();

        // Disable isolation with install = None: must still stash Creative's world & sidecar and restore Shared on known installs!
        let res = set_profile_isolation(&env.dirs, &creative.id, None, false, None).unwrap();
        assert!(!res.profile.isolated_saves);
        assert_eq!(
            read_owner_state(&env.dirs, &env.install.id).unwrap().active,
            SaveOwner::Shared,
            "disabling isolation without passing game_id must still swap known live installs back to Shared"
        );
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), b"SV2C-shared-world");
        assert_eq!(std::fs::read(&shared_sidecar).unwrap(), b"{\"side\":\"shared\"}");
        assert!(!creative_sidecar.exists());

        // Re-enable isolation on Creative without passing an install (so live_owner stays Shared while profile.isolated_saves = true),
        // then verify profile::refresh_active detects and syncs the save ownership!
        set_profile_isolation(&env.dirs, &creative.id, None, true, Some(SeedMode::Empty)).unwrap();
        assert_eq!(read_owner_state(&env.dirs, &env.install.id).unwrap().active, SaveOwner::Shared);
        let refreshed = profile::refresh_active(&env.dirs, &env.install).unwrap();
        assert!(refreshed.is_some());
        assert_eq!(
            read_owner_state(&env.dirs, &env.install.id).unwrap().active,
            SaveOwner::Profile { profile_id: creative.id }
        );
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), b"SV2C-creative-world");
        assert_eq!(std::fs::read(&creative_sidecar).unwrap(), b"{\"side\":\"creative\"}");
    }

    #[test]
    fn inactive_isolation_always_takes_automatic_backup_for_copy_and_empty_and_refuses_while_running() {
        let env = TempEnv::new("inactive-auto-backup");
        crate::saves::set_test_save_dirs(Some(env.saves.clone()));

        let main_prof = profile::create(&env.dirs, "Main", None).unwrap();
        let copy_prof = profile::create(&env.dirs, "Copy With Saves", Some(&main_prof.id)).unwrap();
        let empty_prof = profile::create(&env.dirs, "Empty Isolated", None).unwrap();
        profile::activate(&env.dirs, &main_prof.id, &env.install).unwrap();
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-main-world").unwrap();

        // While game is running, both CopyCurrent and Empty refuse before taking a backup.
        for (pid, mode) in [(&copy_prof.id, SeedMode::CopyCurrent), (&empty_prof.id, SeedMode::Empty)] {
            let err = set_profile_isolation_in(
                &env.dirs, pid, Some((&env.install, &env.saves)), true, Some(mode), &|| Ok(true),
            ).unwrap_err();
            assert_eq!(err.code, ErrorCode::GameRunning);
        }
        assert!(crate::saves::backups(&env.dirs, &env.install).unwrap().is_empty());

        // CopyCurrent on inactive profile takes an automatic ProfileSwap backup and returns backup_id.
        let res_copy = set_profile_isolation_in(
            &env.dirs, &copy_prof.id, Some((&env.install, &env.saves)), true, Some(SeedMode::CopyCurrent), &|| Ok(false),
        ).unwrap();
        assert!(res_copy.profile.isolated_saves);
        let bk_copy_id = res_copy.backup_id.expect("CopyCurrent on inactive profile must return backup_id");

        // Empty on inactive profile ALSO takes an automatic ProfileSwap backup and returns backup_id.
        let res_empty = set_profile_isolation_in(
            &env.dirs, &empty_prof.id, Some((&env.install, &env.saves)), true, Some(SeedMode::Empty), &|| Ok(false),
        ).unwrap();
        assert!(res_empty.profile.isolated_saves);
        let bk_empty_id = res_empty.backup_id.expect("Empty on inactive profile must return backup_id");
        assert_ne!(bk_copy_id, bk_empty_id);

        // Both backups exist in the game's backups list with BackupReason::ProfileSwap and live saves are untouched.
        let bks = crate::saves::backups(&env.dirs, &env.install).unwrap();
        assert!(bks.iter().any(|b| b.id == bk_copy_id && b.reason == BackupReason::ProfileSwap));
        assert!(bks.iter().any(|b| b.id == bk_empty_id && b.reason == BackupReason::ProfileSwap));
        assert_eq!(read_owner_state(&env.dirs, &env.install.id).unwrap().active, SaveOwner::Shared);
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), b"SV2C-main-world");
    }

    #[test]
    fn inactive_isolation_handles_missing_and_empty_save_dirs_and_never_mutates_on_backup_failure() {
        let env = TempEnv::new("inactive-edges");
        crate::saves::set_test_save_dirs(Some(env.saves.clone()));

        let main_prof = profile::create(&env.dirs, "Main", None).unwrap();
        profile::activate(&env.dirs, &main_prof.id, &env.install).unwrap();

        // 1. Missing save directory (brand-new install that has never created saves): both CopyCurrent and Empty succeed cleanly.
        let missing_dir = env.root.join("does-not-exist-yet");
        let missing_saves = vec![SaveDir {
            label: "steam-12345".into(),
            path: missing_dir.clone(),
            steam_id: Some("12345".into()),
            recursive: false,
        }];
        let p_copy_missing = profile::create(&env.dirs, "Missing Copy", Some(&main_prof.id)).unwrap();
        let res_copy = set_profile_isolation_in(
            &env.dirs, &p_copy_missing.id, Some((&env.install, &missing_saves)), true, Some(SeedMode::CopyCurrent), &|| Ok(false),
        ).unwrap();
        assert!(res_copy.profile.isolated_saves);
        assert!(res_copy.backup_id.is_some());

        let p_empty_missing = profile::create(&env.dirs, "Missing Empty", None).unwrap();
        let res_empty = set_profile_isolation_in(
            &env.dirs, &p_empty_missing.id, Some((&env.install, &missing_saves)), true, Some(SeedMode::Empty), &|| Ok(false),
        ).unwrap();
        assert!(res_empty.profile.isolated_saves);
        assert!(res_empty.backup_id.is_some());

        // 2. Empty save dir (0 files) also succeeds cleanly.
        let p_empty_dir = profile::create(&env.dirs, "Zero Files", None).unwrap();
        let res_zero = set_profile_isolation_in(
            &env.dirs, &p_empty_dir.id, Some((&env.install, &env.saves)), true, Some(SeedMode::CopyCurrent), &|| Ok(false),
        ).unwrap();
        assert!(res_zero.profile.isolated_saves);
        assert!(res_zero.backup_id.is_some());

        // 3. Backup failure (block backup root with a regular file — fails deterministically on Linux & Windows):
        // must NOT be swallowed, must NOT create a stash, and must NOT flip isolated_saves to true.
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-untouched").unwrap();
        let fail_prof = profile::create(&env.dirs, "Backup Blocked", Some(&main_prof.id)).unwrap();
        let backup_root = env.dirs.profile(&main_prof.id).join("save-backups");
        let _ = std::fs::remove_dir_all(&backup_root);
        std::fs::write(&backup_root, b"not-a-directory").unwrap();

        let err = set_profile_isolation_in(
            &env.dirs, &fail_prof.id, Some((&env.install, &env.saves)), true, Some(SeedMode::CopyCurrent), &|| Ok(false),
        ).unwrap_err();
        assert_ne!(err.code, ErrorCode::GameRunning);
        assert!(!profile::get(&env.dirs, &fail_prof.id).unwrap().isolated_saves);
        let fail_stash = stash_dir(&env.dirs, &env.install.id, &SaveOwner::Profile { profile_id: fail_prof.id.clone() });
        assert!(!fail_stash.join(SET_JSON).exists());
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), b"SV2C-untouched");
        assert_eq!(read_owner_state(&env.dirs, &env.install.id).unwrap().active, SaveOwner::Shared);

        // 4. Mid-preparation game launch (running() becomes true after backup, before stash_live_saves):
        // must return GameRunning, must NOT create a stash, and must NOT flip isolated_saves to true.
        let _ = std::fs::remove_file(&backup_root);
        let mid_prof = profile::create(&env.dirs, "Mid Launch Copy", Some(&main_prof.id)).unwrap();
        let checks = std::cell::Cell::new(0u32);
        let mid_err = set_profile_isolation_in(
            &env.dirs,
            &mid_prof.id,
            Some((&env.install, &env.saves)),
            true,
            Some(SeedMode::CopyCurrent),
            &|| {
                let n = checks.get();
                checks.set(n + 1);
                Ok(n >= 1)
            },
        ).unwrap_err();
        assert_eq!(mid_err.code, ErrorCode::GameRunning);
        assert!(checks.get() >= 2, "must re-check running() before stash_live_saves");
        assert!(!profile::get(&env.dirs, &mid_prof.id).unwrap().isolated_saves);
        let mid_stash = stash_dir(&env.dirs, &env.install.id, &SaveOwner::Profile { profile_id: mid_prof.id.clone() });
        assert!(!mid_stash.join(SET_JSON).exists());
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), b"SV2C-untouched");
        assert_eq!(read_owner_state(&env.dirs, &env.install.id).unwrap().active, SaveOwner::Shared);
    }

    #[test]
    fn inactive_isolation_then_immediate_activate_keeps_distinct_clean_backups_and_expected_saves() {
        let env = TempEnv::new("inactive-then-activate");
        crate::saves::set_test_save_dirs(Some(env.saves.clone()));

        let main_prof = profile::create(&env.dirs, "Main", None).unwrap();
        profile::activate(&env.dirs, &main_prof.id, &env.install).unwrap();
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-main-world").unwrap();

        // Flow A: CopyCurrent -> immediate activate ("Load this profile now")
        let copy_now = profile::create(&env.dirs, "Copy Load Now", Some(&main_prof.id)).unwrap();
        let iso = set_profile_isolation_in(
            &env.dirs, &copy_now.id, Some((&env.install, &env.saves)), true, Some(SeedMode::CopyCurrent), &|| Ok(false),
        ).unwrap();
        let bk1 = iso.backup_id.expect("isolation backup");
        profile::activate(&env.dirs, &copy_now.id, &env.install).unwrap();

        assert_eq!(
            read_owner_state(&env.dirs, &env.install.id).unwrap().active,
            SaveOwner::Profile { profile_id: copy_now.id.clone() }
        );
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), b"SV2C-main-world");

        let bks = crate::saves::backups(&env.dirs, &env.install).unwrap();
        let swap_bks: Vec<_> = bks.iter().filter(|b| b.reason == BackupReason::ProfileSwap).collect();
        assert_eq!(swap_bks.len(), 2);
        assert_ne!(swap_bks[0].id, swap_bks[1].id);
        assert!(swap_bks.iter().any(|b| b.id == bk1 && b.note.as_deref().unwrap_or("").contains("Copy Load Now")));
        assert!(swap_bks.iter().any(|b| b.id != bk1 && b.note.as_deref().unwrap_or("").contains(&copy_now.id)));

        // Flow B: Empty -> immediate activate clears live world while preserving Main in Shared stash
        profile::activate(&env.dirs, &main_prof.id, &env.install).unwrap();
        let empty_now = profile::create(&env.dirs, "Empty Load Now", None).unwrap();
        let iso_e = set_profile_isolation_in(
            &env.dirs, &empty_now.id, Some((&env.install, &env.saves)), true, Some(SeedMode::Empty), &|| Ok(false),
        ).unwrap();
        assert!(iso_e.backup_id.is_some());
        profile::activate(&env.dirs, &empty_now.id, &env.install).unwrap();
        assert!(!env.remote.join("world0.ksd").exists());

        // Switching back to Main restores original world cleanly.
        profile::activate(&env.dirs, &main_prof.id, &env.install).unwrap();
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), b"SV2C-main-world");
    }

    // ---- power cuts and switch recovery ----

    use super::super::tests::{
        RESTORE_FAIL_AT, ROLLBACK_FAILS, RestoreFaultKind, RestoreStep, clear_restore_fault, is_power_cut,
        set_restore_fault,
    };

    const SHARED_WORLD: &[u8] = b"SV2C-shared-world";
    const OWN_WORLD: &[u8] = b"SV2C-creative-world";

    fn cut_after(step: RestoreStep) {
        set_restore_fault(step, RestoreFaultKind::PowerCut);
    }

    /// Shared's world and character live, another world and character of the same names in Creative's set.
    fn two_worlds(name: &str) -> (TempEnv, SaveOwner) {
        let env = TempEnv::new(name);
        let creative = profile::create(&env.dirs, "Creative", None).unwrap();
        let regular = profile::create(&env.dirs, "Regular", None).unwrap();
        profile::activate(&env.dirs, &regular.id, &env.install).unwrap();
        std::fs::write(env.remote.join("world0.ksd"), SHARED_WORLD).unwrap();
        std::fs::write(env.remote.join("character0.ksd"), b"SV2C-shared-char").unwrap();
        set_profile_isolation_in(
            &env.dirs,
            &creative.id,
            Some((&env.install, &env.saves)),
            true,
            Some(SeedMode::CopyCurrent),
            &|| Ok(false),
        )
        .unwrap();
        let own = SaveOwner::Profile { profile_id: creative.id };
        switch(&env, &own).unwrap();
        std::fs::write(env.remote.join("world0.ksd"), OWN_WORLD).unwrap();
        std::fs::write(env.remote.join("character0.ksd"), b"SV2C-creative-char").unwrap();
        switch(&env, &SaveOwner::Shared).unwrap();
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), SHARED_WORLD);
        (env, own)
    }

    fn switch(env: &TempEnv, to: &SaveOwner) -> Result<SwapReport> {
        let res = sync_for_owner_in(&env.dirs, &env.install, &env.saves, to, &|| Ok(false));
        clear_restore_fault();
        res
    }

    fn recover(env: &TempEnv) -> Result<Option<String>> {
        let res = recover_pending_in(&env.dirs, &env.install, &env.saves, &|| Ok(false));
        clear_restore_fault();
        res
    }

    /// Whether any file under `dir` holds exactly `content`.
    fn found_in(dir: &Path, content: &[u8]) -> bool {
        std::fs::read_dir(dir).into_iter().flatten().flatten().any(|e| {
            let p = e.path();
            if p.is_dir() { found_in(&p, content) } else { std::fs::read(&p).is_ok_and(|c| c == content) }
        })
    }

    fn count_backups(env: &TempEnv) -> usize {
        crate::saves::backups(&env.dirs, &env.install).unwrap().len()
    }

    #[test]
    fn a_power_cut_at_any_step_of_a_save_switch_leaves_the_world_under_its_name() {
        let steps = [
            RestoreStep::EntryInstall(0),
            RestoreStep::EntryInstalled(0),
            RestoreStep::EntryInstall(1),
            RestoreStep::EntryInstalled(1),
        ];
        for (n, step) in steps.into_iter().enumerate() {
            let (env, own) = two_worlds(&format!("power-{n}"));
            cut_after(step);
            assert!(is_power_cut(&switch(&env, &own).unwrap_err()), "{step:?}");
            let world = std::fs::read(env.remote.join("world0.ksd"))
                .unwrap_or_else(|e| panic!("{step:?}: the world is gone: {e}"));
            assert!(world == SHARED_WORLD || world == OWN_WORLD, "{step:?}: {world:?}");
            let character = std::fs::read(env.remote.join("character0.ksd"))
                .unwrap_or_else(|e| panic!("{step:?}: the character is gone: {e}"));
            assert!(character.starts_with(b"SV2C-"), "{step:?}");
            let backups = count_backups(&env);
            assert!(recover(&env).unwrap().is_some(), "{step:?}");
            assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), SHARED_WORLD, "{step:?}");
            assert_eq!(count_backups(&env), backups, "{step:?}");
            switch(&env, &own).unwrap();
            assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), OWN_WORLD, "{step:?}");
        }
    }

    /// The old copies in the game's `migrated` folder stay through a switch; one the incoming set holds in another
    /// version is written over. A cut at any step leaves both versions on disk, and the next start puts the first back.
    #[test]
    fn a_power_cut_at_any_step_of_a_save_switch_keeps_both_versions_of_an_old_copy() {
        // the incoming set by place: three files of `local`, then the character and the world in Steam's folder
        let steps = (0..5).flat_map(|i| [RestoreStep::EntryInstall(i), RestoreStep::EntryInstalled(i)]);
        for (n, step) in steps.into_iter().enumerate() {
            let (mut env, own) = two_worlds(&format!("old-power-{n}"));
            let old = env.root.join("Saved Games/keen games/Enshrouded/default/migrated");
            env.saves.push(SaveDir { label: "local".into(), path: env.root.join("Saved Games/keen games/Enshrouded"), steam_id: None, recursive: true });
            let put = |name: &str, bytes: &[u8]| {
                std::fs::create_dir_all(&old).unwrap();
                std::fs::write(old.join(name), bytes).unwrap();
            };
            for name in ["3ad85aea", "3ad85aea-1", "characters"] { put(name, format!("own {name}").as_bytes()); }
            switch(&env, &own).unwrap(); // Creative's set gets them at the way back
            switch(&env, &SaveOwner::Shared).unwrap();
            for name in ["3ad85aea", "3ad85aea-1", "characters", "36d8549e"] { put(name, format!("shared {name}").as_bytes()); }

            cut_after(step);
            assert!(is_power_cut(&switch(&env, &own).unwrap_err()), "{step:?}");
            for name in ["3ad85aea", "3ad85aea-1", "characters"] {
                let now = std::fs::read(old.join(name)).unwrap_or_else(|e| panic!("{step:?}: {name} is gone: {e}"));
                assert!(now == format!("own {name}").as_bytes() || now == format!("shared {name}").as_bytes(), "{step:?}: {name}");
            }
            assert_eq!(std::fs::read(old.join("36d8549e")).unwrap(), b"shared 36d8549e", "{step:?}");
            assert!(recover(&env).unwrap().is_some(), "{step:?}");
            for name in ["3ad85aea", "3ad85aea-1", "characters", "36d8549e"] {
                assert_eq!(std::fs::read(old.join(name)).unwrap(), format!("shared {name}").as_bytes(), "{step:?}");
            }
            assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), SHARED_WORLD, "{step:?}");
            switch(&env, &own).unwrap();
            for name in ["3ad85aea", "3ad85aea-1", "characters"] {
                assert_eq!(std::fs::read(old.join(name)).unwrap(), format!("own {name}").as_bytes(), "{step:?}");
            }
            let left: Vec<_> = std::fs::read_dir(&old).unwrap().flatten().map(|e| e.file_name())
                .filter(|n| n.to_string_lossy().ends_with(".kiln-tmp")).collect();
            assert!(left.is_empty(), "{step:?}: {left:?}");
        }
    }

    #[test]
    fn recovery_keeps_what_was_played_after_the_crash() {
        let (env, own) = two_worlds("played-on");
        cut_after(RestoreStep::EntryInstalled(1));
        switch(&env, &own).unwrap_err();
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-hours-of-play").unwrap();
        let said = recover(&env).unwrap().unwrap();
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), SHARED_WORLD);
        let kept = crate::saves::backups(&env.dirs, &env.install)
            .unwrap()
            .into_iter()
            .find(|b| b.note.as_deref() == Some(PLAYED_NOTE))
            .expect("the hours played are in a backup");
        assert!(said.contains(&kept.id), "{said}");
        assert!(found_in(&env.dirs.root, b"SV2C-hours-of-play"), "the hours played are on disk");
    }

    #[test]
    fn a_world_file_changed_after_an_interrupted_switch_is_kept_in_the_played_backup() {
        let (env, own) = two_worlds("played-wf");
        cut_after(RestoreStep::EntryInstalled(1));
        switch(&env, &own).unwrap_err();
        let spawn = env.install.path.join("kiln/data/spawn/3ad85aea.json");
        std::fs::create_dir_all(spawn.parent().unwrap()).unwrap();
        std::fs::write(&spawn, br#"{"spawned":["after-cut"]}"#).unwrap();
        let said = recover(&env).unwrap().unwrap();
        assert!(!spawn.exists(), "shared set had no spawn file");
        let kept = crate::saves::backups(&env.dirs, &env.install)
            .unwrap()
            .into_iter()
            .find(|b| b.note.as_deref() == Some(PLAYED_NOTE))
            .unwrap_or_else(|| panic!("{said}"));
        assert_eq!(kept.reason, BackupReason::Manual);
        assert!(said.contains(&kept.id), "{said}");
        crate::saves::restore_to(&env.dirs, &env.install, &env.saves, &kept.id).unwrap();
        assert_eq!(std::fs::read(&spawn).unwrap(), br#"{"spawned":["after-cut"]}"#);
    }

    #[test]
    fn a_save_switch_that_cannot_roll_back_is_finished_at_the_next_start() {
        let (env, own) = two_worlds("stuck");
        RESTORE_FAIL_AT.with(|n| n.set(Some(1)));
        ROLLBACK_FAILS.with(|f| f.set(true));
        let failed = switch(&env, &own).unwrap_err();
        RESTORE_FAIL_AT.with(|n| n.set(None));
        ROLLBACK_FAILS.with(|f| f.set(false));
        assert!(failed.message.contains("needs recovery"), "{failed:?}");
        assert!(journal_path(&env.dirs, &env.install.id).is_file(), "the switch is still to be undone");
        recover(&env).unwrap().unwrap();
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), SHARED_WORLD);
        assert_eq!(std::fs::read(env.remote.join("character0.ksd")).unwrap(), b"SV2C-shared-char");
        switch(&env, &own).unwrap();
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), OWN_WORLD);
    }

    /// A switch to a profile without saves cut after Shared's world was moved aside, and Shared's stashed copy damaged.
    fn cut_and_damaged(name: &str) -> TempEnv {
        let env = TempEnv::new(name);
        let creative = profile::create(&env.dirs, "Creative", None).unwrap();
        std::fs::write(env.remote.join("world0.ksd"), SHARED_WORLD).unwrap();
        set_profile_isolation_in(
            &env.dirs,
            &creative.id,
            Some((&env.install, &env.saves)),
            true,
            Some(SeedMode::Empty),
            &|| Ok(false),
        )
        .unwrap();
        CRASH_MID_SWAP.with(|c| c.set(true));
        switch(&env, &SaveOwner::Profile { profile_id: creative.id.clone() }).unwrap_err();
        assert!(!env.remote.join("world0.ksd").exists());
        let stashed = stash_dir(&env.dirs, &env.install.id, &SaveOwner::Shared).join("steam-12345/world0.ksd");
        std::fs::write(&stashed, b"damaged").unwrap();
        env
    }

    #[test]
    fn a_damaged_set_is_replaced_by_the_safety_backup() {
        let env = cut_and_damaged("set-damaged");
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-new-world").unwrap();
        let said = recover(&env).unwrap().unwrap();
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), SHARED_WORLD, "{said}");
        assert!(found_in(&env.dirs.root, b"SV2C-new-world"), "the new world is in a backup");
        assert!(!journal_path(&env.dirs, &env.install.id).exists());
        assert_eq!(read_owner_state(&env.dirs, &env.install.id).unwrap().active, SaveOwner::Shared);
    }

    #[test]
    fn recovery_removes_no_moved_aside_file_that_is_whole_nowhere_else() {
        let env = cut_and_damaged("aside-kept");
        for b in crate::saves::backups(&env.dirs, &env.install).unwrap() {
            crate::saves::delete(&env.dirs, &env.install, &b.id).unwrap();
        }
        let failed = recover(&env).unwrap_err();
        assert!(failed.message.contains(&journal_path(&env.dirs, &env.install.id).display().to_string()), "{failed:?}");
        assert!(found_in(&env.remote, SHARED_WORLD));
    }

    #[test]
    fn an_unreadable_journal_puts_the_live_owners_saves_back() {
        for (n, left) in [&b""[..], b"{\"format\":1,\"gameId\":\"ps", &[0; 64]].into_iter().enumerate() {
            let (env, own) = two_worlds(&format!("bad-journal-{n}"));
            cut_after(RestoreStep::EntryInstalled(1));
            switch(&env, &own).unwrap_err();
            assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), OWN_WORLD);
            std::fs::write(journal_path(&env.dirs, &env.install.id), left).unwrap();
            let said = recover(&env).unwrap().unwrap();
            assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), SHARED_WORLD, "{said}");
            assert_eq!(std::fs::read(env.remote.join("character0.ksd")).unwrap(), b"SV2C-shared-char");
            assert_eq!(recover(&env).unwrap(), None);
            switch(&env, &own).unwrap();
            assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), OWN_WORLD);
        }
    }

    #[test]
    fn a_game_started_during_the_recovery_keeps_its_files() {
        let (env, own) = two_worlds("recovery-started");
        cut_after(RestoreStep::EntryInstalled(1));
        switch(&env, &own).unwrap_err();
        let asked = Cell::new(0);
        let running = || {
            asked.set(asked.get() + 1);
            Ok(asked.get() > 1)
        };
        let refused = recover_pending_in(&env.dirs, &env.install, &env.saves, &running).unwrap_err();
        assert_eq!(refused.code, ErrorCode::GameRunning, "{refused:?}");
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), OWN_WORLD);
        recover(&env).unwrap().unwrap();
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), SHARED_WORLD);
    }

    #[test]
    fn a_recovery_cut_short_is_done_again_and_still_names_what_was_played() {
        let (env, own) = two_worlds("recover-twice");
        cut_after(RestoreStep::EntryInstalled(1));
        switch(&env, &own).unwrap_err();
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-hours-of-play").unwrap();
        std::fs::write(env.remote.join("world3.ksd"), b"SV2C-a-new-world").unwrap();
        for step in [RestoreStep::SwapStaged, RestoreStep::EntryInstall(1), RestoreStep::EntryInstalled(1)] {
            cut_after(step);
            assert!(is_power_cut(&recover(&env).unwrap_err()), "{step:?}");
        }
        let said = recover(&env).unwrap().unwrap();
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), SHARED_WORLD);
        assert!(!env.remote.join("world3.ksd").exists());
        let kept: Vec<_> = crate::saves::backups(&env.dirs, &env.install)
            .unwrap()
            .into_iter()
            .filter(|b| b.note.as_deref() == Some(PLAYED_NOTE))
            .collect();
        assert_eq!(kept.len(), 1, "one copy of what was played, not one for each try: {kept:?}");
        assert!(said.contains(&kept[0].id), "{said}");
        crate::saves::restore_to(&env.dirs, &env.install, &env.saves, &kept[0].id).unwrap();
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), b"SV2C-hours-of-play");
        assert_eq!(std::fs::read(env.remote.join("world3.ksd")).unwrap(), b"SV2C-a-new-world");
    }

    #[test]
    fn what_was_played_since_an_interrupted_switch_is_never_pruned() {
        let (env, own) = two_worlds("played-kept");
        cut_after(RestoreStep::EntryInstalled(1));
        switch(&env, &own).unwrap_err();
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-hours-of-play").unwrap();
        recover(&env).unwrap().unwrap();
        for n in 0..crate::saves::KEEP + 2 {
            std::fs::write(env.remote.join("world0.ksd"), format!("SV2C-later-{n}")).unwrap();
            crate::saves::backup_from(&env.dirs, &env.install, &env.saves, BackupReason::Launch, None, None).unwrap();
        }
        assert!(found_in(&env.dirs.root, b"SV2C-hours-of-play"), "the only copy of the hours played was pruned");
    }

    #[test]
    fn a_damaged_set_replaced_by_the_safety_backup_names_what_was_played() {
        let env = cut_and_damaged("set-damaged-said");
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-new-world").unwrap();
        let said = recover(&env).unwrap().unwrap();
        let played = crate::saves::backups(&env.dirs, &env.install)
            .unwrap()
            .into_iter()
            .find(|b| b.note.as_deref() == Some(PLAYED_NOTE))
            .unwrap_or_else(|| panic!("{said}"));
        assert!(said.contains(&format!("are in backup {}", played.id)), "{said}");
    }

    #[test]
    fn a_power_cut_before_the_first_live_change_leaves_nothing_to_undo() {
        let (env, own) = two_worlds("staged-cut");
        cut_after(RestoreStep::SwapStaged);
        assert!(is_power_cut(&switch(&env, &own).unwrap_err()));
        // the player starts the game without Kiln and plays on in their own world: it was never switched
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-hours-of-play").unwrap();
        assert_eq!(recover(&env).unwrap(), None);
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), b"SV2C-hours-of-play");
        // the next switch clears the half-made copies and takes the hours played along
        switch(&env, &own).unwrap();
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), OWN_WORLD);
        let left: Vec<_> = std::fs::read_dir(&env.remote)
            .unwrap()
            .flatten()
            .map(|e| e.file_name())
            .filter(|n| n.to_string_lossy().ends_with(".kiln-tmp"))
            .collect();
        assert!(left.is_empty(), "{left:?}");
        switch(&env, &SaveOwner::Shared).unwrap();
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), b"SV2C-hours-of-play");
    }

    #[test]
    fn a_game_started_while_the_switch_was_staged_keeps_its_files() {
        let (env, own) = two_worlds("started-meanwhile");
        // asked at the start, after the set was stashed, and right before the first live file changes
        let asked = Cell::new(0);
        let running = || {
            asked.set(asked.get() + 1);
            Ok(asked.get() > 2)
        };
        let refused = sync_for_owner_in(&env.dirs, &env.install, &env.saves, &own, &running).unwrap_err();
        assert_eq!(refused.code, ErrorCode::GameRunning, "{refused:?}");
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), SHARED_WORLD);
        assert!(!journal_path(&env.dirs, &env.install.id).is_file());
    }

    #[test]
    fn a_restore_after_an_interrupted_switch_is_not_undone_by_its_recovery() {
        let (env, own) = two_worlds("restore-pending");
        let wanted =
            crate::saves::backup_from(&env.dirs, &env.install, &env.saves, BackupReason::Manual, None, None).unwrap();
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-shared-later").unwrap();
        cut_after(RestoreStep::EntryInstalled(1));
        switch(&env, &own).unwrap_err();
        // the player restores a backup before anything settled the switch
        crate::saves::restore_to_outcome(&env.dirs, &env.install, &env.saves, &wanted.id).unwrap();
        assert_eq!(recover(&env).unwrap(), None, "settled before the restore");
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), SHARED_WORLD);
        assert_eq!(read_owner_state(&env.dirs, &env.install.id).unwrap().active, SaveOwner::Shared);
    }

    #[test]
    fn archiving_after_an_interrupted_switch_takes_the_live_owners_world() {
        let (env, own) = two_worlds("archive-pending");
        cut_after(RestoreStep::EntryInstalled(1));
        switch(&env, &own).unwrap_err();
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), OWN_WORLD);
        let world = env.remote.join("world0.ksd").display().to_string();
        crate::saves::archive::archive_slot_in(
            &env.dirs,
            &env.install,
            &env.saves,
            &world,
            "Mine",
            None,
            false,
            &|| Ok(false),
        )
        .unwrap();
        assert!(found_in(&crate::saves::archive::archives_root(&env.dirs, &env.install), SHARED_WORLD));
        assert_eq!(recover(&env).unwrap(), None);
    }

    #[test]
    fn restoring_an_archive_after_an_interrupted_switch_is_not_undone() {
        let (env, own) = two_worlds("restore-archive-pending");
        let world = env.remote.join("world0.ksd").display().to_string();
        let archived = crate::saves::archive::archive_slot_in(
            &env.dirs,
            &env.install,
            &env.saves,
            &world,
            "SharedCopy",
            None,
            false,
            &|| Ok(false),
        )
        .unwrap();
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-shared-later").unwrap();
        cut_after(RestoreStep::EntryInstalled(1));
        switch(&env, &own).unwrap_err();
        crate::saves::archive::restore_archive_in(
            &env.dirs,
            &env.install,
            &env.saves,
            &archived.archive.id,
            Some(&archived.archive.original_slot),
            true,
            &|| Ok(false),
        )
        .unwrap();
        assert_eq!(recover(&env).unwrap(), None, "settled before the archive restore");
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), SHARED_WORLD);
    }

    #[test]
    fn the_saves_page_says_what_the_start_recovered() {
        let (env, own) = two_worlds("said");
        let status = || status_in(&env.dirs, &env.install, &env.saves, &|| Ok(false)).unwrap();
        assert_eq!(status().recovery_note, None);
        cut_after(RestoreStep::EntryInstalled(1));
        switch(&env, &own).unwrap_err();
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-hours-of-play").unwrap();
        // the launcher's start, before the page is opened
        let said = recover(&env).unwrap();
        assert!(said.as_deref().is_some_and(|s| s.contains("in backup")), "{said:?}");
        assert_eq!(status().recovery_note, said);
        assert_eq!(status().recovery_note, said, "also when the page asks again");
    }

    #[test]
    fn settling_a_switch_does_not_prune_the_backup_the_player_restores() {
        let (env, own) = two_worlds("keep-to-restore");
        let wanted =
            crate::saves::backup_from(&env.dirs, &env.install, &env.saves, BackupReason::Launch, None, None).unwrap();
        for n in 0..crate::saves::KEEP - 2 {
            std::fs::write(env.remote.join("world0.ksd"), format!("SV2C-later-{n}")).unwrap();
            crate::saves::backup_from(&env.dirs, &env.install, &env.saves, BackupReason::Launch, None, None).unwrap();
        }
        cut_after(RestoreStep::EntryInstalled(1));
        switch(&env, &own).unwrap_err();
        std::fs::write(env.remote.join("world0.ksd"), b"SV2C-hours-of-play").unwrap();
        // `wanted` is now the oldest automatic backup: settling the switch must not prune it before restoring it
        crate::saves::restore_to_outcome(&env.dirs, &env.install, &env.saves, &wanted.id).unwrap();
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), SHARED_WORLD);
    }

    /// The save folder leads to another disk: the switch away took the worlds out through the link, and the switch back was
    /// refused for it, with the worlds in the kept set.
    #[cfg(unix)]
    #[test]
    fn a_switch_puts_back_what_it_took_out_of_a_linked_save_folder() {
        let env = TempEnv::new("linked-saves");
        let creative = profile::create(&env.dirs, "Creative", None).unwrap();
        std::fs::rename(&env.remote, env.root.join("other-disk")).unwrap();
        std::os::unix::fs::symlink(env.root.join("other-disk"), &env.remote).unwrap();
        std::fs::write(env.remote.join("world0.ksd"), SHARED_WORLD).unwrap();
        set_profile_isolation_in(
            &env.dirs,
            &creative.id,
            Some((&env.install, &env.saves)),
            true,
            Some(SeedMode::Empty),
            &|| Ok(false),
        )
        .unwrap();
        switch(&env, &SaveOwner::Profile { profile_id: creative.id.clone() }).unwrap();
        assert!(!env.remote.join("world0.ksd").exists());
        switch(&env, &SaveOwner::Shared).unwrap();
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), SHARED_WORLD);
        // a link in the folder is still never written through
        std::fs::write(env.root.join("outside"), b"not a save").unwrap();
        switch(&env, &SaveOwner::Profile { profile_id: creative.id.clone() }).unwrap();
        std::os::unix::fs::symlink(env.root.join("outside"), env.remote.join("world0.ksd")).unwrap();
        assert_eq!(switch(&env, &SaveOwner::Shared).unwrap_err().code, ErrorCode::Refused);
        assert_eq!(std::fs::read(env.root.join("outside")).unwrap(), b"not a save");
    }

    #[test]
    fn saves_a_profile_kept_from_last_time_go_into_a_backup_before_they_are_replaced() {
        for (n, seed) in [SeedMode::Empty, SeedMode::CopyCurrent].into_iter().enumerate() {
            let (env, own) = two_worlds(&format!("reseed-{n}"));
            let SaveOwner::Profile { profile_id } = &own else { unreachable!() };
            // Also give the profile's own world 1.0 transient/spawn worldFiles so the backup carries and restores them.
            switch(&env, &own).unwrap();
            let tr = env.install.path.join("kiln/data/kiln.build/transient");
            let sp = env.install.path.join("kiln/data/spawn");
            std::fs::create_dir_all(&tr).unwrap();
            std::fs::create_dir_all(&sp).unwrap();
            std::fs::write(tr.join("3ad85aea.bin"), b"own-transient").unwrap();
            std::fs::write(sp.join("3ad85aea.json"), b"{\"own\":true}").unwrap();
            switch(&env, &SaveOwner::Shared).unwrap();
            let isolate = |on: bool, seed: Option<SeedMode>| {
                set_profile_isolation_in(
                    &env.dirs,
                    profile_id,
                    Some((&env.install, &env.saves)),
                    on,
                    seed,
                    &|| Ok(false),
                )
                .unwrap()
            };
            isolate(false, None);
            // the automatic backups that held the profile's world have been pruned since: its set is the only copy
            for b in crate::saves::backups(&env.dirs, &env.install).unwrap() {
                crate::saves::delete(&env.dirs, &env.install, &b.id).unwrap();
            }
            isolate(true, Some(seed));
            let kept = crate::saves::backups(&env.dirs, &env.install)
                .unwrap()
                .into_iter()
                .find(|b| b.reason == BackupReason::Manual)
                .unwrap_or_else(|| panic!("{seed:?}: the replaced saves are in no backup"));
            assert!(kept.note.as_deref().unwrap_or_default().contains("Creative"), "{:?}", kept.note);
            crate::saves::restore_to(&env.dirs, &env.install, &env.saves, &kept.id).unwrap();
            assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), OWN_WORLD, "{seed:?}");
            assert_eq!(std::fs::read(env.remote.join("character0.ksd")).unwrap(), b"SV2C-creative-char", "{seed:?}");
            assert_eq!(std::fs::read(tr.join("3ad85aea.bin")).unwrap(), b"own-transient", "{seed:?}");
            assert_eq!(std::fs::read(sp.join("3ad85aea.json")).unwrap(), b"{\"own\":true}", "{seed:?}");
        }
    }

    #[test]
    fn saves_kept_from_last_time_are_backed_up_once_not_at_every_set_up() {
        let (env, own) = two_worlds("reseed-again");
        let SaveOwner::Profile { profile_id } = &own else { unreachable!() };
        let isolate = |on: bool, seed: Option<SeedMode>| {
            set_profile_isolation_in(
                &env.dirs,
                profile_id,
                Some((&env.install, &env.saves)),
                on,
                seed,
                &|| Ok(false),
            )
            .unwrap()
        };
        let kept = || {
            crate::saves::backups(&env.dirs, &env.install)
                .unwrap()
                .into_iter()
                .filter(|b| b.reason == BackupReason::Manual)
                .map(|b| b.id)
                .collect::<Vec<_>>()
        };
        // Creative's world, then three times the copy of Shared's saves
        for _ in 0..4 {
            isolate(false, None);
            isolate(true, Some(SeedMode::CopyCurrent));
        }
        let two = kept();
        assert_eq!(two.len(), 2, "{two:?}");
        // a kept backup that is damaged is no copy
        for id in &two {
            let world = env.dirs.profile(profile_id).join("save-backups").join(id).join("steam-12345/world0.ksd");
            std::fs::write(&world, b"damaged").unwrap();
        }
        isolate(false, None);
        isolate(true, Some(SeedMode::Empty));
        assert_eq!(kept().len(), 3, "{:?}", kept());
    }

    #[test]
    fn repeated_failed_recovery_with_unreadable_journal_or_backward_clock_makes_only_one_played_backup() {
        let (env, own) = two_worlds("no-disk-fill");
        let _ = switch(&env, &own).unwrap();
        // Cut a switch back to Shared, then corrupt both the journal and the from-stash (with no safety backup),
        // so recovery repeatedly fails after taking the played-saves backup.
        let jp = journal_path(&env.dirs, &env.install.id);
        std::fs::write(&jp, b"{broken journal").unwrap();
        let own_stash = stash_dir(&env.dirs, &env.install.id, &own);
        std::fs::remove_dir_all(&own_stash).unwrap();
        for b in crate::saves::backups(&env.dirs, &env.install).unwrap() {
            crate::saves::delete(&env.dirs, &env.install, &b.id).unwrap();
        }
        std::fs::write(env.remote.join("world0.ksd"), b"played after broken journal").unwrap();

        for _ in 0..4 {
            assert!(recover_pending_in(&env.dirs, &env.install, &env.saves, &|| Ok(false)).is_err());
        }
        let played: Vec<_> = crate::saves::backups(&env.dirs, &env.install)
            .unwrap()
            .into_iter()
            .filter(|b| b.reason == BackupReason::Manual && b.note.as_deref() == Some(PLAYED_NOTE))
            .collect();
        assert_eq!(played.len(), 1, "repeated failed retries must not pile up played backups: {played:?}");

        // Now corrupt the played backup on disk: next retry must NOT trust it and must make a fresh intact copy.
        let store = client_store(&env.dirs, &env.install, active_profile(&env.dirs, &env.install));
        let bad_dir = super::super::backups_in(&store).into_iter().find(|(_, m)| m.backup.id == played[0].id).unwrap().0;
        std::fs::write(bad_dir.join("steam-12345/world0.ksd"), b"corrupt").unwrap();
        assert!(recover_pending_in(&env.dirs, &env.install, &env.saves, &|| Ok(false)).is_err());
        let played2: Vec<_> = crate::saves::backups(&env.dirs, &env.install)
            .unwrap()
            .into_iter()
            .filter(|b| b.reason == BackupReason::Manual && b.note.as_deref() == Some(PLAYED_NOTE))
            .collect();
        assert_eq!(played2.len(), 2, "damaged earlier backup must trigger a fresh copy: {played2:?}");
    }

    #[test]
    fn recovery_after_backward_clock_jump_and_second_cut_reuses_and_names_played_backup() {
        let (env, own) = two_worlds("backward-clock-rec");
        let shared_stash = stash_dir(&env.dirs, &env.install.id, &SaveOwner::Shared);
        let own_stash = stash_dir(&env.dirs, &env.install.id, &own);
        // Journal claims `started` is far in the future (clock jumped backward after the cut).
        let journal = SwapJournal {
            format: 1,
            game_id: env.install.id.clone(),
            from: SaveOwner::Shared,
            to: own.clone(),
            from_stash_dir: shared_stash.display().to_string(),
            to_stash_dir: own_stash.display().to_string(),
            backup_id: "safety-bk".into(),
            phase: SwapPhase::Swapping,
            started: "2099-01-01T00:00:00Z".into(),
            played_backup_id: None,
        };
        write_journal(&env.dirs, &journal).unwrap();
        std::fs::write(env.remote.join("world0.ksd"), b"played while clock was back").unwrap();

        // First recovery pass fails mid-apply after saving the played backup and persisting `played_backup_id`.
        let err_run = std::cell::Cell::new(0u32);
        let flip_running = || {
            let n = err_run.get() + 1;
            err_run.set(n);
            // Passes initial still_stopped() and backup still_stopped(), fails at apply_set_to_live's check.
            Ok(n >= 3)
        };
        assert_eq!(
            recover_pending_in(&env.dirs, &env.install, &env.saves, &flip_running).unwrap_err().code,
            ErrorCode::GameRunning
        );
        let persisted = read_journal(&env.dirs, &env.install.id).unwrap().unwrap();
        let first_id = persisted.played_backup_id.expect("journal must persist played_backup_id");

        // Simulate a second cut that already overwrote live world0.ksd with Shared's bytes before failing:
        std::fs::write(env.remote.join("world0.ksd"), SHARED_WORLD).unwrap();
        let note = recover_pending_in(&env.dirs, &env.install, &env.saves, &|| Ok(false))
            .unwrap()
            .expect("recovery note");
        assert!(note.contains(&first_id), "recovery note must still name {first_id}: {note}");
        let played: Vec<_> = crate::saves::backups(&env.dirs, &env.install)
            .unwrap()
            .into_iter()
            .filter(|b| b.reason == BackupReason::Manual && b.note.as_deref() == Some(PLAYED_NOTE))
            .collect();
        assert_eq!(played.len(), 1, "must not duplicate played backup after backward clock jump");
    }

    #[test]
    fn restore_to_propagates_running_game_during_recovery_and_protects_target_backup() {
        let (env, own) = two_worlds("restore-running-protect");
        let shared_stash = stash_dir(&env.dirs, &env.install.id, &SaveOwner::Shared);
        let own_stash = stash_dir(&env.dirs, &env.install.id, &own);
        for b in crate::saves::backups(&env.dirs, &env.install).unwrap() {
            crate::saves::delete(&env.dirs, &env.install, &b.id).unwrap();
        }
        let chosen = crate::saves::backup_from(
            &env.dirs, &env.install, &env.saves, BackupReason::Launch, Some("target"), None,
        ).unwrap();
        // Fill automatic backups up to KEEP so `chosen` is the oldest surviving automatic backup and would be pruned
        // by recovery's safety-backup restore unless explicitly protected.
        for i in 0..crate::saves::KEEP.saturating_sub(2) {
            std::fs::write(env.remote.join("world0.ksd"), format!("world-gen-{i}")).unwrap();
            let _ = crate::saves::backup_from(
                &env.dirs, &env.install, &env.saves, BackupReason::Launch, Some(&format!("gen-{i}")), None,
            ).unwrap();
        }
        std::fs::write(env.remote.join("world0.ksd"), b"before-safety").unwrap();
        let safety = crate::saves::backup_from(
            &env.dirs, &env.install, &env.saves, BackupReason::Launch, Some("safety"), None,
        ).unwrap();
        assert!(
            crate::saves::backups(&env.dirs, &env.install).unwrap().iter().any(|b| b.id == chosen.id),
            "chosen backup must be present before restore_to"
        );
        // Damage `shared_stash` so recovery takes the `restore_in_protect(..., &journal.backup_id, Some(&chosen.id))` path.
        std::fs::write(shared_stash.join(SET_JSON), b"{damaged").unwrap();
        let journal = SwapJournal {
            format: 1,
            game_id: env.install.id.clone(),
            from: SaveOwner::Shared,
            to: own.clone(),
            from_stash_dir: shared_stash.display().to_string(),
            to_stash_dir: own_stash.display().to_string(),
            backup_id: safety.id.clone(),
            phase: SwapPhase::Swapping,
            started: rfc3339(SystemTime::now()),
            played_backup_id: None,
        };
        write_journal(&env.dirs, &journal).unwrap();

        // 1. If the game starts during recovery, restore_to_outcome_checked MUST abort with GameRunning.
        let calls = std::cell::Cell::new(0u32);
        let starts_midway = || {
            let n = calls.get() + 1;
            calls.set(n);
            Ok(n >= 2)
        };
        let err = super::super::restore_to_outcome_checked(&env.dirs, &env.install, &env.saves, &chosen.id, &starts_midway)
            .unwrap_err();
        assert_eq!(err.code, ErrorCode::GameRunning, "{}", err.message);
        assert!(journal_path(&env.dirs, &env.install.id).is_file(), "journal must remain pending when aborted");

        // 2. With the game stopped, recovery's safety-backup restore must NOT prune `chosen.id` before restoring it.
        super::super::restore_to_outcome_checked(&env.dirs, &env.install, &env.saves, &chosen.id, &|| Ok(false)).unwrap();
        assert_eq!(std::fs::read(env.remote.join("world0.ksd")).unwrap(), SHARED_WORLD);
    }

    #[test]
    fn keep_replaced_set_preserves_omitted_world_files_for_pre_1_0_stash() {
        let (env, own) = two_worlds("pre10-reseed");
        let SaveOwner::Profile { profile_id } = &own else { unreachable!() };
        // Strip `worldFiles` / `worldFilesSha256` from the profile's stash manifest to simulate a 33.x stash.
        let own_stash = stash_dir(&env.dirs, &env.install.id, &own);
        let set_json = own_stash.join(SET_JSON);
        let mut val: serde_json::Value = crate::util::read_json(&set_json).unwrap().unwrap();
        val.as_object_mut().unwrap().remove("worldFiles");
        val.as_object_mut().unwrap().remove("worldFilesSha256");
        crate::util::write_json_atomic(&set_json, &val).unwrap();
        // Give live game a transient file that a pre-1.0 backup must leave untouched on restore.
        let tr = env.install.path.join("kiln/data/kiln.build/transient");
        std::fs::create_dir_all(&tr).unwrap();
        std::fs::write(tr.join("3ad85aea.bin"), b"live-transient").unwrap();

        set_profile_isolation_in(
            &env.dirs, profile_id, Some((&env.install, &env.saves)), false, None, &|| Ok(false),
        ).unwrap();
        set_profile_isolation_in(
            &env.dirs, profile_id, Some((&env.install, &env.saves)), true, Some(SeedMode::Empty), &|| Ok(false),
        ).unwrap();
        let kept = crate::saves::backups(&env.dirs, &env.install)
            .unwrap()
            .into_iter()
            .find(|b| b.reason == BackupReason::Manual)
            .expect("replaced pre-1.0 set must be backed up");
        let outcome = crate::saves::restore_to_outcome(&env.dirs, &env.install, &env.saves, &kept.id).unwrap();
        assert!(outcome.world_files_omitted, "backup of a pre-1.0 stash must keep worldFiles omitted");
        assert!(outcome.world_files_aside.is_empty(), "live worldFiles must not be moved aside");
        assert_eq!(std::fs::read(tr.join("3ad85aea.bin")).unwrap(), b"live-transient");
    }
}

#[cfg(all(test, not(windows)))]
#[test]
fn process_table_unknown_stops_changes() {
    crate::proc::without_table(|g| {
        let error = game_is_running(g).err().expect("the game could still be running");
        assert_eq!(error.code, crate::ErrorCode::ConsentRequired);
    });
}
