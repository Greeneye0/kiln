//! What Steam installed, by Steam's own record (read only; nothing is written, Steam is not asked).
//!
//! `steamapps/appmanifest_<app>.acf` names the depot manifests of the installed build (`InstalledDepots`, each with its
//! `manifest` id). Steam keeps each one as `<depot>_<manifest>.manifest` in a `depotcache` folder: the Steam root's,
//! or (a library on another drive) the library's own. A manifest lists every file of the depot with its size and
//! SHA-1: what Steam's "Verify integrity of game files" checks. This reader is written from Steam's public manifest
//! format (SteamKit's `DepotManifest`): sections of `<magic u32><length u32><protobuf>`, ended by an end magic.
//! The payload (`ContentManifestPayload`) holds `FileMapping`s: `filename` (1), `size` (2), `flags` (3),
//! `sha_filename` (4), `sha_content` (5), `chunks` (6), `linktarget` (7). The metadata says whether the names are
//! encrypted (`filenames_encrypted`, 4); a Steam client's local copies have them in clear.

use crate::steam::SteamRoot;
use crate::{Error, ErrorCode, Result};
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

/// A manifest larger than this is not read (a client's has some 2 MiB).
const MAX_MANIFEST: u64 = 64 * 1024 * 1024;
const PAYLOAD: u32 = 0x71F6_17D0;
const METADATA: u32 = 0x1F48_12BE;
const SIGNATURE: u32 = 0x1B81_B817;
const END: u32 = 0x32C4_15AB;

/// One file a depot manifest lists.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Listed {
    pub size: u64,
    /// SHA-1 of the content (None: the manifest gives none).
    pub sha1: Option<[u8; 20]>,
}

/// The files one manifest lists, by name: lower case, '/' separated, as Steam stores them relative to the app's folder.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Manifest {
    pub files: BTreeMap<String, Listed>,
    /// The names are encrypted (a manifest straight from Steam's servers): nothing can be matched by name.
    pub encrypted: bool,
    depot: Option<u32>,
    gid: Option<u64>,
}

/// The key a file name is listed under: lower case, '/' separated, no leading separator.
pub fn key(name: &str) -> String {
    name.replace('\\', "/").trim_start_matches('/').to_lowercase()
}

/// `InstalledDepots` of an appmanifest's text: (depot id, manifest id), in the file's order.
pub fn installed_depots(acf: &str) -> Vec<(String, String)> {
    let Ok(v) = crate::vdf::parse(acf) else { return Vec::new() };
    let Some(app) = v.get("AppState") else { return Vec::new() };
    let Some(depots) = app.get("InstalledDepots") else { return Vec::new() };
    depots
        .entries()
        .into_iter()
        .filter_map(|(depot, d)| d.str_at(&["manifest"]).map(|m| (depot.to_string(), m.trim().to_string())))
        .filter(|(d, m)| !d.is_empty() && !m.is_empty() && d.bytes().all(|b| b.is_ascii_digit()) && m.bytes().all(|b| b.is_ascii_digit()))
        .collect()
}

/// Reads a depot manifest's bytes.
pub fn parse(bytes: &[u8]) -> Result<Manifest> {
    let bad = |why: &str| Error::new(ErrorCode::Parse, format!("Steam depot manifest: {why}"));
    let mut out = Manifest::default();
    let mut at = 0usize;
    if bytes.len() as u64 > MAX_MANIFEST {
        return Err(bad("too large"));
    }
    let mut sections = [PAYLOAD, METADATA, SIGNATURE].into_iter().peekable();
    loop {
        let magic = u32_at(bytes, at).ok_or_else(|| bad("ends before its end mark"))?;
        at += 4;
        if magic == END {
            if sections.peek().is_some_and(|&m| m != SIGNATURE) || at != bytes.len() {
                return Err(bad("missing section or trailing data"));
            }
            break;
        }
        if sections.next() != Some(magic) {
            return Err(bad("unexpected section"));
        }
        let len = u32_at(bytes, at).ok_or_else(|| bad("a section has no length"))? as usize;
        at += 4;
        let body = bytes.get(at..at.checked_add(len).ok_or_else(|| bad("a section is too long"))?).ok_or_else(|| bad("a section is cut"))?;
        at += len;
        match magic {
            PAYLOAD => visit(body, |field, value| {
                if field == 1 {
                    let Value::Bytes(m) = value else { return Err("invalid file mapping".into()) };
                    let (name, listed) = mapping(m)?;
                    if out.files.len() >= 250_000 || out.files.insert(key(&name), listed).is_some() {
                        return Err("too many or duplicate files".into());
                    }
                }
                Ok(())
            }),
            METADATA => visit(body, |field, value| {
                match (field, value) {
                    (1, Value::Varint(v)) if out.depot.is_none() => out.depot = Some(v.try_into().map_err(|_| "invalid depot")?),
                    (2, Value::Varint(v)) if out.gid.is_none() => out.gid = Some(v),
                    (4, Value::Varint(v)) => out.encrypted |= v != 0,
                    (1 | 2 | 4, _) => return Err("invalid metadata".into()),
                    _ => {}
                }
                Ok(())
            }),
            _ => Ok(()), // Signature contents are opaque. This is a local comparison, not a signature check.
        }.map_err(|e| bad(&e))?;
    }
    Ok(out)
}

fn u32_at(b: &[u8], at: usize) -> Option<u32> {
    b.get(at..at + 4).map(|s| u32::from_le_bytes([s[0], s[1], s[2], s[3]]))
}

enum Value<'a> {
    Varint(u64),
    Bytes(&'a [u8]),
    Fixed,
}

/// The top-level fields of one protobuf message: (field number, value). Groups are refused.
// Consume fields in place. A stream of tiny unknown fields must not allocate a Vec per field.
fn visit(mut b: &[u8], mut accept: impl FnMut(u64, Value<'_>) -> std::result::Result<(), String>) -> std::result::Result<(), String> {
    while !b.is_empty() {
        let k = varint(&mut b)?;
        let (field, wire) = (k >> 3, k & 7);
        if !(1..=0x1fff_ffff).contains(&field) {
            return Err("invalid field number".into());
        }
        let v = match wire {
            0 => Value::Varint(varint(&mut b)?),
            1 => {
                b = b.get(8..).ok_or("a 64-bit field is cut")?;
                Value::Fixed
            }
            2 => {
                let n = usize::try_from(varint(&mut b)?).map_err(|_| "a length is too large")?;
                let (head, rest) = (b.get(..n).ok_or("a field is cut")?, &b[n..]);
                b = rest;
                Value::Bytes(head)
            }
            5 => {
                b = b.get(4..).ok_or("a 32-bit field is cut")?;
                Value::Fixed
            }
            w => return Err(format!("wire type {w} is not read")),
        };
        accept(field, v)?;
    }
    Ok(())
}

fn varint(b: &mut &[u8]) -> std::result::Result<u64, String> {
    let mut v: u64 = 0;
    for i in 0..10 {
        let (&byte, rest) = b.split_first().ok_or("a number is cut")?;
        if i == 9 && byte > 1 {
            return Err("number exceeds 64 bits".into());
        }
        *b = rest;
        v |= u64::from(byte & 0x7f) << (7 * i);
        if byte & 0x80 == 0 {
            return Ok(v);
        }
    }
    Err("a number is too long".into())
}

fn mapping(m: &[u8]) -> std::result::Result<(String, Listed), String> {
    let (mut name, mut size, mut sha1) = (None, None, None);
    visit(m, |field, value| {
        match (field, value) {
            (1, Value::Bytes(n)) if name.is_none() && !n.is_empty() && n.len() <= 32768 => {
                name = Some(std::str::from_utf8(n).map_err(|_| "invalid file name")?.to_owned());
            }
            (2, Value::Varint(s)) if size.is_none() => size = Some(s),
            (5, Value::Bytes(h)) if sha1.is_none() => sha1 = Some(h.try_into().map_err(|_| "invalid content hash")?),
            (1 | 2 | 5, _) => return Err("invalid file entry".into()),
            _ => {}
        }
        Ok(())
    })?;
    // Directories can omit their length. An empty file cannot be one of the data files.
    Ok((name.ok_or("missing file name")?, Listed { size: size.unwrap_or(0), sha1 }))
}

/// Steam's word about the files of one installed app.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Installed {
    /// The manifests of the installed build were read; files by [`key`].
    Known { build: Option<String>, files: BTreeMap<String, Listed> },
    /// Nothing to compare with (why, in English).
    Unknown(String),
}

/// Folders a depot manifest may be in: each Steam root's `depotcache`, then the library's own.
pub fn depotcache_dirs(library: &Path, roots: &[SteamRoot]) -> Vec<PathBuf> {
    let mut v: Vec<PathBuf> = roots.iter().flat_map(|r| [r.path.join("depotcache"), r.path.join("steamapps/depotcache")]).collect();
    v.push(library.join("depotcache"));
    v.push(library.join("steamapps").join("depotcache"));
    let mut seen = std::collections::HashSet::new();
    v.retain(|p| seen.insert(p.clone()));
    v
}

pub(super) fn app_record(library: &Path, app_id: u32) -> Result<Option<(crate::steam::AppManifest, String)>> {
    let acf = library.join("steamapps").join(format!("appmanifest_{app_id}.acf"));
    let Some(bytes) = super::read_bounded(&acf, 4 << 20)? else { return Ok(None) };
    let text = String::from_utf8(bytes).map_err(|_| super::refused("Steam's app record is unreadable."))?;
    let app = crate::steam::app_manifest_from_text(library, &text)?;
    Ok((app.app_id == app_id).then_some((app, text)))
}

/// What Steam installed for the app in this library, from its appmanifest and the depot manifests it names: the game's
/// data files ([`super::DATA_FILES`]) only.
pub fn installed(library: &Path, app_id: u32, roots: &[SteamRoot]) -> Installed {
    installed_with(library, app_id, roots, false, &|key| super::DATA_FILES.contains(&key))
}

/// [`installed`] with every file the manifests list (a dedicated server's whole folder, [`super::server`]).
pub fn installed_all(library: &Path, app_id: u32, roots: &[SteamRoot]) -> Installed {
    installed_with(library, app_id, roots, true, &|_| true)
}

fn installed_with(library: &Path, app_id: u32, roots: &[SteamRoot], all: bool, wanted: &dyn Fn(&str) -> bool) -> Installed {
    let Ok(Some((app, text))) = app_record(library, app_id) else {
        return Installed::Unknown("Steam's app record is unavailable or belongs to another game.".into());
    };
    let build = app.build_id;
    let depots = installed_depots(&text);
    if depots.is_empty() {
        return Installed::Unknown(format!("appmanifest_{app_id}.acf names no installed depot"));
    }
    if all {
        let count = crate::vdf::parse(&text).ok().and_then(|v| Some(v.get("AppState")?.get("InstalledDepots")?.entries().len()));
        if count != Some(depots.len()) || app.state_flags == 0
            || depots.iter().any(|(id, manifest)| id.parse::<u32>().unwrap_or_default() == 0 || manifest.parse::<u64>().unwrap_or_default() == 0)
        {
            return Installed::Unknown("SteamCMD's installation record is incomplete.".into());
        }
    }
    let dirs = depotcache_dirs(library, roots);
    let mut files = BTreeMap::new();
    let mut read_any = false;
    for (depot, manifest) in &depots {
        let mut found = false;
        let name = format!("{depot}_{manifest}.manifest");
        for dir in &dirs {
            let path = dir.join(&name);
            let Ok(Some(bytes)) = super::read_bounded(&path, MAX_MANIFEST) else { continue };
            let Ok(m) = parse(&bytes) else { continue };
            if m.encrypted || m.depot != depot.parse().ok() || m.gid != manifest.parse().ok() || m.gid.is_none() || m.depot.is_none() {
                continue;
            }
            found |= !m.files.is_empty();
            read_any = true;
            for (key, record) in m.files.iter().filter(|(k, _)| wanted(k)) {
                if files.insert(key.clone(), record.clone()).is_some_and(|prior| prior != *record) {
                    return Installed::Unknown("Steam's depots disagree about the installed files.".into());
                }
            }
        }
        if all && !found {
            return Installed::Unknown("A depot manifest of the installed build is unavailable.".into());
        }
    }
    if !read_any {
        return Installed::Unknown("no readable depot manifest of the installed build in Steam's depotcache".into());
    }
    Installed::Known { build, files }
}

/// Test fixtures: a depot manifest's bytes with these files (name, size, SHA-1).
#[cfg(test)]
pub(super) fn build_manifest(files: &[(&str, u64, Option<[u8; 20]>)], encrypted: bool) -> Vec<u8> {
    fn var(mut v: u64, out: &mut Vec<u8>) {
        loop {
            let b = (v & 0x7f) as u8;
            v >>= 7;
            if v == 0 {
                out.push(b);
                return;
            }
            out.push(b | 0x80);
        }
    }
    fn bytes_field(field: u64, data: &[u8], out: &mut Vec<u8>) {
        var(field << 3 | 2, out);
        var(data.len() as u64, out);
        out.extend_from_slice(data);
    }
    let mut payload = Vec::new();
    for (name, size, sha1) in files {
        let mut m = Vec::new();
        bytes_field(1, name.as_bytes(), &mut m);
        var(2 << 3, &mut m);
        var(*size, &mut m);
        if let Some(h) = sha1 {
            bytes_field(5, h, &mut m);
        }
        // a chunk entry, as real manifests carry: skipped by the reader
        bytes_field(6, &[0x0a, 0x02, 0xab, 0xcd], &mut m);
        bytes_field(1, &m, &mut payload);
    }
    let mut meta = Vec::new();
    var(1 << 3, &mut meta);
    var(1_203_621, &mut meta);
    var(2 << 3, &mut meta);
    var(5_550_001_112_223_334_445, &mut meta);
    var(4 << 3, &mut meta);
    var(u64::from(encrypted), &mut meta);
    let mut out = Vec::new();
    for (magic, body) in [(PAYLOAD, &payload), (METADATA, &meta)] {
        out.extend_from_slice(&magic.to_le_bytes());
        out.extend_from_slice(&(body.len() as u32).to_le_bytes());
        out.extend_from_slice(body);
    }
    out.extend_from_slice(&SIGNATURE.to_le_bytes());
    out.extend_from_slice(&0u32.to_le_bytes());
    out.extend_from_slice(&END.to_le_bytes());
    out
}
