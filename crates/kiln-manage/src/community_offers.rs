// SPDX-License-Identifier: MIT
//! Offline companion offers. The ordinary resolver decides every local edge. An offer only checks
//! what has to agree between the already resolved installations. No code is loaded by this reader.
//! CLR pins and live admission remain the host's responsibility.
use crate::community_libraries::FIXTURE_API;
use crate::manifest::{Clients, KilnManifest, RunSide, Side};
use crate::resolver::{Candidate, Environment, resolve_for_offer};
use crate::semver::{SemVersion, VersionRange};
use crate::{Error, ErrorCode, Result};
use serde::Serialize;
use std::collections::{BTreeMap, BTreeSet, VecDeque};
use std::path::{Path, PathBuf};

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct Pin {
    pub version: String,
    /// SHA-256 of the entire .kiln, distinct from its logical payload hash and Library storage key.
    pub sha256: String,
    pub size: u64,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Offer {
    server: BTreeMap<String, Pin>,
    client: BTreeMap<String, Pin>,
    protocols: BTreeMap<String, u16>,
    revision: String,
    client_digest: String,
}

fn bad(why: impl std::fmt::Display) -> Error {
    Error::new(ErrorCode::Refused, format!("Library offer unavailable. {why}"))
}

impl Offer {
    pub fn server(&self) -> &BTreeMap<String, Pin> { &self.server }
    pub fn client(&self) -> &BTreeMap<String, Pin> { &self.client }
    pub fn revision(&self) -> &str { &self.revision }
    pub fn client_digest(&self) -> &str { &self.client_digest }
    pub fn protocols(&self) -> &BTreeMap<String, u16> { &self.protocols }

    /// Reopen the selected artifacts. An operator's choice cannot be replaced with a newer or
    /// repackaged archive between preview and use, even if a version range still matches.
    pub fn recheck(&self, server: &[PathBuf], client: &[PathBuf]) -> Result<()> {
        let actual = Self::read(server, client)?;
        if *self != actual {
            return Err(bad("the selected package bytes or requirements changed. Review a fresh offer."));
        }
        Ok(())
    }

    pub fn read(server: &[PathBuf], client: &[PathBuf]) -> Result<Self> {
        let (server, s) = selection(server, "dedicated server")?;
        let (client, c) = selection(client, "joined client")?;
        check("dedicated server", s.values(), RunSide::Server, false, &[])?;
        let mut required = BTreeSet::new();
        let mut protocols = BTreeMap::new();
        for (id, m) in &s {
            if m.clients == Clients::Mod {
                if m.side == Side::Server || client.get(id) != server.get(id) {
                    return Err(bad(format!("{id} {} requires the same client-capable package on both sides. Keep this requirement alongside any companion.", m.version)));
                }
                required.insert(id.clone());
            }
            for peer in m.libraries.iter().flat_map(|l| l.peers.values()) {
                if let Some(why) = peer.mismatch(m, c.get(&peer.id)) { return Err(bad(why)); }
                if protocols.insert(peer.protocol.clone(), peer.wire).is_some() {
                    return Err(bad(format!("ambiguous protocol {}", peer.protocol)));
                }
                required.insert(peer.id.clone());
            }
        }
        if !(1..=16).contains(&protocols.len()) { return Err(bad("select 1 to 16 mandatory protocols for a companion offer")); }
        check("joined client", c.values(), RunSide::Client, false, &[])?;
        let mut work = VecDeque::from_iter(required.iter().cloned());
        while let Some(id) = work.pop_front() {
            for dep in &c[&id].dependencies {
                if let Some(provider) = c.get(&dep.id)
                    && SemVersion::try_parse(&provider.version).is_some_and(|v| VersionRange::try_parse(&dep.range).is_ok_and(|r| r.satisfies(&v)))
                    && required.insert(dep.id.clone())
                {
                    work.push_back(dep.id.clone());
                }
            }
        }
        if let Some(extra) = c.keys().find(|k| !required.contains(*k)) {
            return Err(bad(format!("{extra} is outside the selected client closure. Keep personal mods separate.")));
        }
        let mut combined = c;
        for (id, m) in s {
            if combined.insert(id.clone(), m).is_some() && server[&id] != client[&id] {
                return Err(bad(format!("two sources for {id} change identity between menu and host. Pin one exact package.")));
            }
        }
        let menu: Vec<_> = combined.values().filter(|m| m.side != Side::Server).cloned().collect();
        check("menu", menu.iter(), RunSide::Client, false, &[])?;
        check("hosted", combined.values(), RunSide::Client, true, &[])?;
        check("host activation", combined.values().filter(|m| m.side == Side::Server), RunSide::Client, true, &menu)?;

        let revision = digest(&server, &client);
        let client_digest = digest(&BTreeMap::new(), &client);
        Ok(Self { server, client, protocols, revision, client_digest })
    }
}

// Read metadata and hash the *same* private copy. No extraction or discovery-time import. A source
// writer cannot swap a different .kiln between reading the manifest and hashing its bytes.
pub(crate) fn snapshot(source: &Path, dest: &Path) -> Result<(Pin, KilnManifest)> {
    let selected = package_snapshot(source, dest)?;
    if selected.1.libraries.is_none() { return Err(bad("select verified binding 1 packages")); }
    Ok(selected)
}

/// A local registry input can be a separate non-library package. Its role and
/// owning provider are checked by the installer. Peer selections stay library-only.
pub(crate) fn package_snapshot(source: &Path, dest: &Path) -> Result<(Pin, KilnManifest)> {
    use std::io::Read;
    const MAX_PACKAGE: u64 = crate::quick::MAX_IMPORT_FILE;
    if !crate::mod_package::is_package(source) || !source.symlink_metadata()?.is_file() {
        return Err(bad("select a regular .kiln file"));
    }
    let input = std::fs::File::open(source)?;
    let metadata = input.metadata()?;
    if !metadata.is_file() { return Err(bad("select a regular .kiln file")); }
    if metadata.len() > MAX_PACKAGE { return Err(bad("expected a package under 4 GiB").with_detail(serde_json::json!({"importLimit": "modSize"}))); }
    if let Some(parent) = dest.parent() {
        crate::quick::check_free_space(parent, metadata.len())?;
    }
    let mut output = std::fs::File::create_new(dest)?;
    let size = std::io::copy(&mut input.take(MAX_PACKAGE + 1), &mut output)?;
    if size != metadata.len() { return Err(bad("package changed while reading")); }
    drop(output);
    let m = crate::mod_package::manifest(dest)?;
    let (sha256, size) = crate::hash::sha256_file(dest)?;
    Ok((Pin { version: m.version.clone(), sha256, size }, m))
}

fn selection(paths: &[PathBuf], role: &str) -> Result<(BTreeMap<String, Pin>, BTreeMap<String, KilnManifest>)> {
    if paths.len() > 64 { return Err(bad(format!("{role} supports at most 64 packages"))); }
    let mut pins = BTreeMap::new();
    let mut manifests = BTreeMap::new();
    for path in paths {
        let temp = crate::library::TempDir::create_new(std::env::temp_dir().join(format!("kiln-peer-{}",
            crate::hash::hex(&crate::util::random_bytes::<16>()?))))?;
        let (pin, m) = snapshot(path, &temp.path().join("checked.kiln"))?;
        if pins.insert(m.id.clone(), pin).is_some() {
            return Err(bad(format!("duplicate {role} selection for {}. Choose one package.", m.id)));
        }
        manifests.insert(m.id.clone(), m);
    }
    Ok((pins, manifests))
}

fn check<'a>(role: &str, manifests: impl Iterator<Item = &'a KilnManifest>, side: RunSide, hosting: bool, loaded: &[KilnManifest]) -> Result<()> {
    let mut unavailable_features = Vec::new();
    let candidates: Vec<_> = manifests.map(|m| {
        unavailable_features.extend(m.features.iter().cloned());
        Candidate { dir: m.id.clone(), manifest: Some(m.clone()), error: None }
    }).collect();
    let env = Environment { kiln: "0.2".into(), api: FIXTURE_API.into(), side, hosting, loaded: loaded.to_vec(), unavailable_features };
    if let Some(first) = resolve_for_offer(&candidates, &env)?.rejected.first() {
        return Err(bad(format!("{role} cannot load {}. {}", first.id, first.reason)));
    }
    Ok(())
}

// Same restricted ASCII transcript as LibraryPeerPlan.cs. The archive binds the version and public
// and private declarations. Paths, game state and arbitrary mod settings never go on the wire.
fn digest(server: &BTreeMap<String, Pin>, client: &BTreeMap<String, Pin>) -> String {
    let mut text = String::from("kiln/peers/1\n");
    for (role, entries) in [("s", server), ("c", client)] {
        for (id, pin) in entries {
            text.push_str(&format!("{role}\t{id}\t{}\n", pin.sha256));
        }
    }
    crate::hash::sha256_hex(text.as_bytes())
}

mod routes;
pub use routes::CheckedRoute;
