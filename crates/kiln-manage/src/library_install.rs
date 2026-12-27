// SPDX-License-Identifier: MIT
//! Offline selection of local .kiln archives. A preview is a statement about metadata, never
//! a claim that a future host will admit the code. Import immutable versions first, then use
//! the existing generation-checked durable profile save as the only visibility switch.
use crate::community_libraries::{FIXTURE_API, Target};
use crate::engine_mods::refuse_symlink_path;
use crate::library::{self, ImportSource, LibraryRef, TempDir};
use crate::manifest::{self, KilnManifest, ModKind, RunSide};
use crate::paths::DataDirs;
use crate::profile::{self, Profile, ProfileMod};
use crate::resolver::{self, Candidate, Environment, ModState};
use crate::{Error, ErrorCode, Result, durable, hash, mod_package};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::io::Read;
use std::path::{Path, PathBuf};

mod checker;
mod images;
mod registry;
pub use checker::{VerifiedChecker, verify_checker};
pub use registry::{RegistryInput, RegistryKind};
type ImageCheck = fn(&DataDirs, &Profile, Mode, &[String], Option<&Prepared>) -> Result<()>;

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Mode { Server, Client, Hosted }

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Lock {
    format: u32,
    mode: Mode,
    sources: Vec<Source>,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
struct Source {
    label: String,
    id: String,
    version: String,
    origin: String,
    path: String,
    sha256: String,
    #[serde(rename = "registryInput", default)]
    registry_input: Option<RegistryInput>,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Selection {
    pub id: String,
    pub source: String,
    pub file: PathBuf,
    pub version: String,
    pub previous: Option<ProfileMod>,
    pub archive_sha256: String,
    pub storage_hash: String,
    pub content_hash: String,
    pub bytes: u64,
    pub required_by: Vec<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub registry_input: Option<RegistryInput>,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Preview {
    pub profile: String,
    pub generation: u64,
    pub layer: &'static str,
    pub mode: Mode,
    /// The API modeled by the resolver, independent of a running installation.
    pub target: Target,
    pub selection: Vec<Selection>,
    pub order: Vec<String>,
    pub warnings: Vec<String>,
    pub restart_required: bool,
    pub images_checked: bool,
    pub runtime_verified: bool,
    pub confirmation: String,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Receipt {
    pub profile: String,
    pub generation: u64,
    pub mode: Mode,
    pub target: Target,
    pub warnings: Vec<String>,
    pub order: Vec<String>,
    pub restart_required: bool,
    pub images_checked: bool,
    pub runtime_verified: bool,
}

struct Prepared {
    scratch: TempDir,
    before: Profile,
    after: Profile,
    metadata: String,
    preview: Preview,
}

fn conflict(reason: impl Into<String>) -> Error { Error::new(ErrorCode::Conflict, reason.into()) }

/// Create an isolated profile under a brand new data root without touching a launcher's
/// pointer, game records or settings. The name becomes visible only after profile creation.
pub fn new_workspace(path: &Path, name: &str) -> Result<Profile> {
    let parent = path.parent().filter(|p| !p.as_os_str().is_empty()).unwrap_or(Path::new("."));
    if path.file_name().is_none() || path.try_exists()? {
        return Err(conflict("Choose a new folder for this offline workspace."));
    }
    let temp = TempDir::create_new(parent.join(format!(".kiln-workspace-{}",
        hash::hex(&crate::util::random_bytes::<16>()?))))?;
    let p = profile::create(&DataDirs::at(temp.path().to_path_buf()), name, None)?;
    if !crate::util::rename_no_replace(temp.path(), path)? {
        return Err(conflict("The workspace already exists. Choose a new folder."));
    }
    temp.keep();
    Ok(p)
}

fn read_bounded(path: &Path, limit: u64) -> Result<Vec<u8>> {
    let info = fs::symlink_metadata(path)?;
    if !info.is_file() || crate::quick::import_is_link(&info) || info.len() > limit {
        return Err(Error::invalid("Select a regular file within the metadata size limit."));
    }
    let mut bytes = Vec::new();
    fs::File::open(path)?.take(limit + 1).read_to_end(&mut bytes)?;
    if bytes.len() as u64 != info.len() { return Err(conflict("The file changed while reading. Repeat the preview.")); }
    Ok(bytes)
}

fn base(dirs: &DataDirs, id: &str) -> Result<(Profile, String)> {
    if !profile::is_profile_id(id) { return Err(Error::invalid("Select a valid profile.")); }
    let path = dirs.profile(id).join(profile::META);
    refuse_symlink_path(&dirs.root, &dirs.root)?;
    refuse_symlink_path(&dirs.root, &path)?;
    let bytes = read_bounded(&path, 16 * 1024 * 1024)?;
    let profile: Profile = serde_json::from_slice(&bytes)?;
    profile::check_profile(&profile)?;
    if profile.id != id || profile.mod_sets.len() > profile::MOD_SETS_KEPT {
        return Err(conflict("This profile needs a different reader. Review it in the matching launcher before editing."));
    }
    if profile.dropin_kinds().contains(&ModKind::Kiln) {
        return Err(conflict("Managed drop-ins are enabled. Select a closed profile so its local requirements can be checked."));
    }
    Ok((profile, hash::sha256_hex(&bytes)))
}

fn locked(path: &Path, labels: &[String]) -> Result<(Mode, Vec<(Source, PathBuf)>)> {
    let lock: Lock = serde_json::from_slice(&read_bounded(path, 512 * 1024)?)?;
    if lock.format != 1 || lock.sources.len() > 256 || !(1..=64).contains(&labels.len()) {
        return Err(Error::invalid("Select 1 to 64 explicit sources from a format 1 lock with at most 256 entries."));
    }
    let root = fs::canonicalize(path.parent().filter(|p| !p.as_os_str().is_empty()).unwrap_or(Path::new(".")))?;
    let mut by_label = BTreeMap::new();
    for source in lock.sources {
        if !manifest::is_mod_id(&source.label) || source.label.chars().any(char::is_control) ||
            by_label.insert(source.label.clone(), source).is_some() {
            return Err(Error::invalid("Use distinct, valid source labels."));
        }
    }
    let mut owners = BTreeSet::new();
    let mut chosen = Vec::new();
    for label in labels {
        let s = by_label.remove(label).ok_or_else(|| Error::invalid("Unknown or repeated source. Select one locked file per owner."))?;
        if s.origin != "file" || s.sha256.len() != 64 || !s.sha256.bytes().all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b)) {
            return Err(Error::invalid("Only a local file with a locked SHA-256 is supported. Verify its origin first."));
        }
        if !owners.insert(s.id.clone()) { return Err(conflict("Two sources claim one owner. Select only the intended file.")); }
        let file = root.join(crate::bundle::safe_rel_path(&s.path)?);
        refuse_symlink_path(&root, &file)?;
        chosen.push((s, file));
    }
    chosen.sort_by(|a, b| a.0.id.cmp(&b.0.id));
    Ok((lock.mode, chosen))
}

fn reference(row: &ProfileMod) -> LibraryRef {
    LibraryRef { kind: ModKind::Kiln, id: row.id.clone(), version: row.version.clone(), hash: row.hash.clone() }
}

fn installed(dirs: &DataDirs, row: &ProfileMod) -> Result<KilnManifest> {
    let r = reference(row);
    let folder = library::path_of(dirs, &r)?;
    refuse_symlink_path(&dirs.root, &folder)?;
    refuse_symlink_path(&dirs.root, &crate::util::with_suffix(&folder, ".json"))?;
    let rec = library::record(dirs, &r)?;
    if hash::mod_identity(&folder)? != r.hash {
        return Err(library::changed_error(&r, &folder));
    }
    let m = if let Some(name) = mod_package::payload(&rec) {
        let package = folder.join(name);
        crate::quick::validate_tree(&folder, Some(&package))?;
        let actual = mod_package::logical_hash(&package)?;
        if rec.content_hash.as_deref() != Some(&actual) { return Err(library::changed_error(&r, &folder)); }
        mod_package::manifest(&package)?
    } else {
        // An ordinary folder can carry an opaque <id>.kiln file. Only the record
        // distinguishes it from the immutable wrapper used for a selected archive.
        if rec.file.is_some() || rec.content_hash.is_some() {
            return Err(conflict(format!("{} has inconsistent package metadata. Restore its original record.", row.id)));
        }
        manifest::read_kiln(&folder)?
    };
    if m.id != r.id || m.version != r.version {
        return Err(conflict(format!("{} has a different identity. Restore its recorded package.", r.id)));
    }
    Ok(m)
}

struct Closure {
    target: Target,
    order: Vec<String>,
    warnings: Vec<String>,
    required_by: BTreeMap<String, Vec<String>>,
}

struct Staged {
    manifest: KilnManifest,
    archive: PathBuf,
}

fn resolve(dirs: &DataDirs, profile: &Profile, mode: Mode,
    staged: &BTreeMap<String, Staged>) -> Result<Closure> {
    let mut candidates = Vec::new();
    let mut required_by = BTreeMap::<String, Vec<String>>::new();
    let mut unavailable_features = Vec::new();
    for entry in profile.mods.kiln.iter().filter(|m| m.enabled) {
        let m = match staged.get(&entry.id) {
            Some(input) => input.manifest.clone(),
            None => installed(dirs, entry)?,
        };
        for dep in &m.dependencies {
            required_by.entry(dep.id.clone()).or_default().push(format!("{} {} needs {} {}{}",
                m.id, m.version, dep.id, dep.range, if dep.optional { " (optional)" } else { "" }));
        }
        if let Some(library) = &m.libraries {
            for member in library.uses.values() {
                required_by.entry(member.owner.clone()).or_default().push(format!("{} {} needs {} {} {}{}",
                    m.id, m.version, member.kind, member.id, member.range.as_deref().unwrap_or(""),
                    if member.optional { " (optional)" } else { "" }));
            }
        }
        unavailable_features.extend(m.features.iter().cloned());
        candidates.push(Candidate { dir: m.id.clone(), manifest: Some(m), error: None });
    }
    registry::declarations(dirs, profile, staged, &candidates)?;
    let target = Target::offline(candidates.iter().filter_map(|c| c.manifest.as_ref()));
    let mut env = Environment {
        kiln: crate::version().into(), api: target.api.clone(), loaded: vec![], unavailable_features,
        side: if mode == Mode::Server { RunSide::Server } else { RunSide::Client }, hosting: false,
    };
    let mut order = Vec::new();
    let mut warnings = BTreeSet::new();
    if target.api == FIXTURE_API {
        warnings.insert(format!("Test binding {FIXTURE_API} only. The installed host cannot load these packages. Rebuild them with the matching SDK for installation."));
    }
    for hosting in [false, true] {
        if hosting && mode != Mode::Hosted { break; }
        env.hosting = hosting;
        let resolved = resolver::resolve_process(&candidates, &env, Some(&target), mode == Mode::Hosted)?;
        if let Some(r) = resolved.rejected.iter().find(|r| r.state == ModState::Failed) {
            return Err(conflict(format!("{} cannot load. {} Review the selected closure before installing.", r.id, r.reason)));
        }
        warnings.extend(resolved.optional_libraries);
        order = resolved.order;
    }
    if let Some(id) = staged.keys().find(|id| !order.contains(id)) {
        return Err(conflict(format!("{id} is outside the selected role. Choose a compatible package and target.")));
    }
    Ok(Closure { target, order, warnings: warnings.into_iter().collect(), required_by })
}

fn prepare(dirs: &DataDirs, id: &str, lock: &Path, labels: &[String]) -> Result<Prepared> {
    let (before, metadata) = base(dirs, id)?;
    let (mode, chosen) = locked(lock, labels)?;
    // All snapshots coexist with one staged wrapper during review. Publication checks each Library copy again.
    let (mut bytes, mut largest) = (0u64, 0u64);
    for (_, file) in &chosen {
        let size = fs::symlink_metadata(file)?.len();
        crate::mod_size::file_size(size)?;
        bytes = bytes.saturating_add(size);
        largest = largest.max(size);
    }
    let limit = || Error::invalid(format!("The selected packages exceed {} GiB.", crate::mod_size::PACK >> 30));
    if bytes > crate::mod_size::PACK { return Err(limit()); }
    crate::mod_size::room(&dirs.root, bytes + largest, 0, false, chosen.len() as u64 + 1)?;
    let scratch = TempDir::create_new(dirs.root.join(format!(".kiln-review-{}",
        hash::hex(&crate::util::random_bytes::<16>()?))))?;
    let mut after = before.clone();
    let mut selection = Vec::new();
    let mut staged = BTreeMap::new();
    let mut total = 0;
    for (index, (source, file)) in chosen.into_iter().enumerate() {
        let copy = scratch.path().join(format!("{index}.kiln"));
        let (pin, m) = if source.registry_input.is_some() {
            crate::community_offers::package_snapshot(&file, &copy)?
        } else {
            crate::community_offers::snapshot(&file, &copy)?
        };
        total += pin.size;
        if total > crate::mod_size::PACK { return Err(limit()); }
        if pin.sha256 != source.sha256 || pin.version != source.version || m.id != source.id {
            return Err(Error::new(ErrorCode::HashMismatch, format!(
                "Locked file {} no longer matches the expected ID, version or SHA-256. Review the new selection.", source.label)));
        }
        let wrapper = mod_package::stage(&copy, scratch.path())?;
        let storage_hash = hash::mod_identity(wrapper.path())?;
        let content_hash = mod_package::logical_hash(&copy)?;
        let row = ProfileMod { id: m.id.clone(), version: m.version.clone(), hash: storage_hash.clone(), enabled: true };
        let previous = if let Some(at) = after.mods.kiln.iter_mut().find(|item| item.id == m.id) {
            Some(std::mem::replace(at, row))
        } else {
            after.mods.kiln.push(row);
            None
        };
        selection.push(Selection {
            id: m.id.clone(), version: m.version.clone(), file, source: source.label, previous,
            storage_hash, content_hash, archive_sha256: pin.sha256, bytes: pin.size, required_by: Vec::new(),
            registry_input: source.registry_input,
        });
        staged.insert(m.id.clone(), Staged { manifest: m, archive: copy });
    }
    registry::review(&selection, &staged, mode)?;
    profile::check_profile(&after)?;
    let mut closure = resolve(dirs, &after, mode, &staged)?;
    for item in &mut selection {
        item.required_by = closure.required_by.remove(&item.id).unwrap_or_default();
        if let Some(input) = &item.registry_input {
            let role = match input.kind {
                RegistryKind::Declaration => "Data-only registry declaration",
                RegistryKind::Contributor => "Managed registry contributor (runs mod code)",
            };
            item.required_by.push(format!("{role} for {}. Runtime application is unverified.", input.provider));
        }
    }
    let mut preview = Preview {
        profile: id.to_owned(), generation: before.generation, mode, layer: "local", selection,
        target: closure.target, order: closure.order, warnings: closure.warnings, restart_required: before != after,
        images_checked: false, runtime_verified: false,
        confirmation: String::new(),
    };
    // Include the exact metadata and absolute root so a token never authorizes another
    // profile, another source, an intervening edit or a different archive for the same version.
    preview.confirmation = hash::sha256_hex(&serde_json::to_vec(&(
        "kiln/offline-selection/1", fs::canonicalize(&dirs.root)?, &metadata, &preview))?);
    Ok(Prepared { scratch, before, after, metadata, preview })
}

pub fn preview(dirs: &DataDirs, id: &str, lock: &Path, labels: &[String]) -> Result<Preview> {
    Ok(prepare(dirs, id, lock, labels)?.preview)
}

fn receipt(profile: &Profile, mode: Mode, target: Target, order: Vec<String>, warnings: Vec<String>,
    restart_required: bool) -> Receipt {
    Receipt { profile: profile.id.clone(), generation: profile.generation, mode, target, order,
        warnings, restart_required, images_checked: true, runtime_verified: false }
}

/// Works after restart with no original files or network. Validate the entire enabled
/// managed closure, including entries that were already installed before the switch.
pub fn verify(dirs: &DataDirs, id: &str, mode: Mode) -> Result<Receipt> {
    verify_with(dirs, id, mode, images::check)
}

fn verify_with(dirs: &DataDirs, id: &str, mode: Mode, images: ImageCheck) -> Result<Receipt> {
    let (profile, metadata) = base(dirs, id)?;
    let closure = resolve(dirs, &profile, mode, &BTreeMap::new())?;
    images(dirs, &profile, mode, &closure.order, None)?;
    if base(dirs, id)?.1 != metadata { return Err(conflict("The profile changed while verifying. Check it again.")); }
    Ok(receipt(&profile, mode, closure.target, closure.order, closure.warnings, false))
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Point { Approved, Named(usize), Recorded(usize), Verified, Published }

/// Unlike a general re-import this never repairs, replaces or deletes a user's modified
/// Library folder. A previous process may have named an exact wrapper but not its record.
/// In that case verify it against the approved bytes before finishing the record.
fn publish_file(dirs: &DataDirs, index: usize, item: &Selection, copy: &Path, point: &mut impl FnMut(Point)) -> Result<()> {
    let row = ProfileMod { id: item.id.clone(), version: item.version.clone(), hash: item.storage_hash.clone(), enabled: true };
    let r = reference(&row);
    let folder = library::path_of(dirs, &r)?;
    let record_path = crate::util::with_suffix(&folder, ".json");
    refuse_symlink_path(&dirs.root, &folder)?;
    refuse_symlink_path(&dirs.root, &record_path)?;
    if !record_path.try_exists()? {
        durable::ensure_dir(folder.parent().unwrap())?;
        let wrapper = mod_package::stage(copy, &dirs.library())?;
        let source = ImportSource { kind: "file".into(), from: item.file.to_string_lossy().into_owned(), packaged_for: None };
        let rec = mod_package::staged_record(wrapper.path(), &source)?;
        let name = mod_package::filename(&item.id);
        crate::quick::validate_tree(wrapper.path(), Some(&wrapper.path().join(&name)))?;
        if rec.id != item.id || rec.version != item.version || rec.hash != item.storage_hash ||
            rec.content_hash.as_deref() != Some(&item.content_hash) ||
            hash::sha256_file(&wrapper.path().join(&name))?.0 != item.archive_sha256 {
            return Err(conflict("Staged bytes changed. Review the selection again."));
        }
        if !folder.try_exists()? {
            durable::flush_contents(wrapper.path())?;
            durable::rename_dir(wrapper.path(), &folder)?;
        }
        point(Point::Named(index));
        crate::quick::validate_tree(&folder, Some(&folder.join(&name)))?;
        if hash::mod_identity(&folder)? != item.storage_hash || hash::sha256_file(&folder.join(name))?.0 != item.archive_sha256 {
            return Err(library::changed_error(&r, &folder));
        }
        durable::flush_contents(&folder)?;
        durable::json(&record_path, &rec, std::slice::from_ref(&folder))?;
    }
    let rec = library::record(dirs, &r)?;
    if mod_package::payload(&rec).is_none() || rec.content_hash.as_deref() != Some(&item.content_hash) {
        return Err(conflict(format!("{} is already recorded with a different package identity. Review its Library entry.", row.id)));
    }
    installed(dirs, &row)?;
    point(Point::Recorded(index));
    Ok(())
}

/// Authorization covers only this exact offline preview. The resolver runs again on
/// the installed bytes before the sole profile switch. Cached files are immutable and
/// may be reused after interruption. The old profile never references a partial set.
pub fn apply(dirs: &DataDirs, id: &str, lock: &Path, labels: &[String], confirmation: &str) -> Result<Receipt> {
    apply_at(dirs, id, lock, labels, confirmation, images::check, |_| {})
}

fn apply_at(dirs: &DataDirs, id: &str, lock: &Path, labels: &[String], confirmation: &str,
    images: ImageCheck, mut point: impl FnMut(Point)) -> Result<Receipt> {
    let plan = prepare(dirs, id, lock, labels)?;
    if confirmation != plan.preview.confirmation {
        return Err(conflict("This selection has no matching confirmation. Review the exact files and profile again."));
    }
    point(Point::Approved);
    let mode = plan.preview.mode;
    // Keep the bounded external check out of the shared reference lock. Each input
    // is checked again by immutable storage hash under that lock before publication.
    images(dirs, &plan.after, mode, &plan.preview.order, Some(&plan))?;
    refuse_symlink_path(&dirs.root, &dirs.root.join("library-usage.lock"))?;
    let saved = profile::save_checked(dirs, &plan.after, |stored| {
        if stored != &plan.before || base(dirs, id)?.1 != plan.metadata {
            return Err(conflict("The profile changed during review. Repeat the preview."));
        }
        for (index, item) in plan.preview.selection.iter().enumerate() {
            let copy = plan.scratch.path().join(format!("{index}.kiln"));
            publish_file(dirs, index, item, &copy, &mut point)?;
        }
        let checked = resolve(dirs, &plan.after, mode, &BTreeMap::new())?;
        if checked.target != plan.preview.target || checked.order != plan.preview.order || checked.warnings != plan.preview.warnings {
            return Err(conflict("The installed dependencies changed. Review the complete set again."));
        }
        let bytes = read_bounded(&dirs.profile(id).join(profile::META), 16 * 1024 * 1024)?;
        if hash::sha256_hex(&bytes) != plan.metadata {
            return Err(conflict("The profile changed during import. Repeat the preview."));
        }
        let mut raw: serde_json::Value = serde_json::from_slice(&bytes)?;
        // The selection only appends or updates in place. Leave other engines, absent
        // defaulted fields and additional settings on each existing row intact.
        if raw["mods"].get("kiln").is_none() { raw["mods"]["kiln"] = serde_json::Value::Array(Vec::new()); }
        let rows = raw["mods"]["kiln"].as_array_mut().ok_or_else(|| conflict("Invalid profile mod list."))?;
        for (i, row) in plan.after.mods.kiln.iter().enumerate() {
            if plan.before.mods.kiln.get(i) == Some(row) { continue; }
            if let Some(current) = rows.get_mut(i) {
                current["hash"] = row.hash.clone().into();
                current["version"] = row.version.clone().into();
                current["enabled"] = row.enabled.into();
            } else {
                rows.push(serde_json::to_value(row)?);
            }
        }
        point(Point::Verified);
        Ok(Some(raw))
    })?;
    point(Point::Published);
    Ok(receipt(&saved, mode, plan.preview.target, plan.preview.order, plan.preview.warnings, plan.preview.restart_required))
}

#[cfg(test)]
#[path = "library_install_tests.rs"]
mod tests;
