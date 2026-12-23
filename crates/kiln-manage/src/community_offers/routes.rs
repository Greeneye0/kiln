// SPDX-License-Identifier: MIT
//! Exercise the real folder and Crucible builders against a previously approved selection.
//! Staged bytes stay private to the check. A caller gets a local report, never a share code or build record.
use super::{Offer, bad};
use crate::library::{LibraryRef, TempDir};
use crate::manifest::{ModKind, Side};
use crate::modpack::{self, pack};
use crate::paths::DataDirs;
use crate::server::{instance::ServerInstance, players_pack};
use crate::task::Progress;
use crate::Result;
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

#[derive(Debug, serde::Serialize)]
pub struct CheckedRoute {
    pub revision: String,
    pub sha256: String,
    pub size: u64,
}

fn sandbox() -> Result<TempDir> {
    TempDir::create_new(std::env::temp_dir().join(format!("kiln-offer-{}", crate::hash::hex(&crate::util::random_bytes::<16>()?))))
}

// A proof covers a closed, local, managed selection. Mixed engines, loose folders, optional downloads
// and profiles containing overrides or layers need their own identity and application proofs.
fn server_files(dir: &Path) -> Result<Vec<PathBuf>> {
    let mut server = Vec::new();
    for entry in std::fs::read_dir(dir.join("kiln/mods"))? {
        let path = entry?.path();
        if path.is_dir() && !path.join(".disabled").exists() && path.join(crate::manifest::KILN_MANIFEST).exists() {
            return Err(bad("offline qualification requires .kiln files, including the server packages"));
        }
        if crate::mod_package::is_package(&path) && crate::mod_package::manifest(&path)?.side != Side::Client {
            server.push(path);
        }
    }
    Ok(server)
}

impl Offer {
    /// Test the folder export in isolation, without starting a server, writing its identity or
    /// publishing a pack. Collect the active selection again after the last builder callback.
    pub fn check_folder(&self, dir: &Path, progress: &mut dyn Progress) -> Result<CheckedRoute> {
        self.folder(dir, progress, |p| Ok(CheckedRoute { revision: self.revision.clone(), sha256: p.sha256.clone(), size: p.size }))
    }

    fn folder<T>(&self, dir: &Path, progress: &mut dyn Progress,
        finish: impl FnOnce(&modpack::BuiltModpack) -> Result<T>) -> Result<T> {
        let select = || {
            let mods = modpack::collect_client_mods(dir)?;
            if mods.iter().any(|m| m.kind != ModKind::Kiln || !m.dir.is_file()) {
                return Err(bad("the folder offer requires exact managed .kiln files"));
            }
            let files = mods.iter().map(|m| m.dir.clone()).collect::<Vec<_>>();
            self.recheck(&server_files(dir)?, &files)?;
            Ok((mods, files))
        };
        let (mods, files) = select()?;
        let out = sandbox()?;
        let expected = self.storage(&files, out.path())?;
        let server = modpack::ModpackServer { id: "srv-library-check".into(), name: Some("Library check".into()) };
        let built = modpack::build_archive(dir, out.path(), "Library check", "1.0.0", server, &mods, progress)?;
        let verified = modpack::verify(&built.file, Some(&built.sha256))?;
        let actual = verified.mods.iter().map(|m| (m.id.clone(), (m.hash.clone(), m.identity.clone()))).collect::<BTreeMap<_, _>>();
        if verified.mods.len() != expected.len() || actual != expected {
            return Err(bad("the folder archive differs from the selected client files"));
        }
        select()?;
        finish(&built)
    }

    /// Test the owner's player choices with the same source assembly and side filtering as a
    /// Crucible share. A newly selected Library version cannot replace the agreed HUD.
    pub fn check_players(&self, dirs: &DataDirs, instance: &ServerInstance, progress: &mut dyn Progress) -> Result<CheckedRoute> {
        self.players(dirs, instance, progress, |p| Ok(CheckedRoute { revision: self.revision.clone(), sha256: p.sha256.clone(), size: p.size }))
    }

    fn players<T>(&self, dirs: &DataDirs, instance: &ServerInstance, progress: &mut dyn Progress,
        finish: impl FnOnce(&pack::BuiltPack) -> Result<T>) -> Result<T> {
        use pack::Need;
        let dir = instance.local_dir()?;
        let select = || {
            let mut source = players_pack::assemble(dirs, instance, dir)?;
            if source.request.layer.is_some() || !source.request.overrides.is_empty() || source.request.server_settings.is_some()
                || !source.request.optional.is_empty() || source.plan.mods.iter().any(|m| m.kind != ModKind::Kiln)
            {
                return Err(bad("this check covers managed packages only. Remove unsupported settings, layers or optional choices."));
            }
            // Build just the delivered part. No server implementation in the client archive.
            let env = &source.request.env;
            source.profile.mods.kiln.retain(|m| env.get(&m.id).is_none_or(|e| e.client != Need::Unsupported));
            let mut files = Vec::new();
            let _asked = crate::give_way::ask(&dirs.root);
            for m in &source.profile.mods.kiln {
                if !m.enabled || env.get(&m.id).is_some_and(|e| e.client != Need::Required) {
                    return Err(bad(format!("{} must be enabled and required on clients", m.id)));
                }
                let r = LibraryRef { kind: ModKind::Kiln, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() };
                let wrapper = crate::library::path_of(dirs, &r)?;
                if crate::hash::mod_identity(&wrapper)? != r.hash || self.client.get(&m.id).is_none_or(|p| p.version != m.version) {
                    return Err(bad(format!("{} changed in the Library. Review the exact package version and hash.", m.id)));
                }
                files.push(wrapper.join(crate::mod_package::filename(&r.id)));
            }
            self.recheck(&server_files(dir)?, &files)?;
            source.request.env.retain(|id, _| self.client.contains_key(id));
            source.request.version = "1.0.0".into();
            Ok((source, files))
        };
        let (source, files) = select()?;
        let out = sandbox()?;
        let expected = self.storage(&files, out.path())?;
        let built = pack::build_from(dirs, &source.profile, &source.config_dir, &source.request, out.path(), progress)?;
        let verified = pack::verify(&built.file, Some(&built.sha256))?;
        let actual = verified.mods.iter().map(|m| (m.id.clone(), (m.hash.clone(), m.content_hash.clone()))).collect::<BTreeMap<_, _>>();
        if verified.mods.len() != expected.len() || actual != expected || verified.mods.iter()
            .any(|m| m.kind != ModKind::Kiln || m.dep != pack::Dep::Required || m.env.unwrap_or_default().client != Need::Required)
        {
            return Err(bad("the player archive differs from the selected client files"));
        }
        select()?;
        finish(&built)
    }

    // The two file formats store the Library wrapper hash and the logical runtime hash.
    // Rebuild that pair from each pinned .kiln and check it against the emitted archive.
    fn storage(&self, files: &[PathBuf], scratch: &Path) -> Result<BTreeMap<String, (String, Option<String>)>> {
        let mut expected = BTreeMap::new();
        for file in files {
            let wrapper = crate::mod_package::stage(file, scratch)?;
            let m = crate::manifest::read_kiln(wrapper.path())?;
            let copy = wrapper.path().join(crate::mod_package::filename(&m.id));
            let (sha, size) = crate::hash::sha256_file(&copy)?;
            if self.client.get(&m.id).is_none_or(|pin| pin.sha256 != sha || pin.size != size || pin.version != m.version) {
                return Err(bad(format!("{} was replaced while building the offer", m.id)));
            }
            expected.insert(m.id, (crate::hash::mod_identity(wrapper.path())?, Some(crate::mod_package::logical_hash(&copy)?)));
        }
        if expected.len() != self.client.len() { return Err(bad("the client closure changed during selection")); }
        Ok(expected)
    }
}

#[cfg(test)]
mod tests;
