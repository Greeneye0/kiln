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
    let mut payload_seen = false;
    loop {
        let magic = u32_at(bytes, at).ok_or_else(|| bad("ends before its end mark"))?;
        at += 4;
        if magic == END {
            break;
        }
        let len = u32_at(bytes, at).ok_or_else(|| bad("a section has no length"))? as usize;
        at += 4;
        let body = bytes.get(at..at.checked_add(len).ok_or_else(|| bad("a section is too long"))?).ok_or_else(|| bad("a section is cut"))?;
        at += len;
        match magic {
            PAYLOAD => {
                payload_seen = true;
                for (field, value) in fields(body).map_err(|e| bad(&e))? {
                    if let (1, Value::Bytes(m)) = (field, value) {
                        let (name, listed) = mapping(m).map_err(|e| bad(&e))?;
                        if let Some(name) = name {
                            out.files.insert(key(&name), listed);
                        }
                    }
                }
            }
            METADATA => {
                for (field, value) in fields(body).map_err(|e| bad(&e))? {
                    if let (4, Value::Varint(v)) = (field, value) {
                        out.encrypted = v != 0;
                    }
                }
            }
            SIGNATURE => {}
            other => return Err(bad(&format!("unknown section {other:#010x}"))),
        }
    }
    if !payload_seen {
        return Err(bad("no file list"));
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
fn fields(mut b: &[u8]) -> std::result::Result<Vec<(u64, Value<'_>)>, String> {
    let mut out = Vec::new();
    while !b.is_empty() {
        let k = varint(&mut b)?;
        let (field, wire) = (k >> 3, k & 7);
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
        out.push((field, v));
    }
    Ok(out)
}

fn varint(b: &mut &[u8]) -> std::result::Result<u64, String> {
    let mut v: u64 = 0;
    for i in 0..10 {
        let (&byte, rest) = b.split_first().ok_or("a number is cut")?;
        *b = rest;
        v |= u64::from(byte & 0x7f) << (7 * i);
        if byte & 0x80 == 0 {
            return Ok(v);
        }
    }
    Err("a number is too long".into())
}

fn mapping(m: &[u8]) -> std::result::Result<(Option<String>, Listed), String> {
    let mut name = None;
    let mut listed = Listed { size: 0, sha1: None };
    for (field, value) in fields(m)? {
        match (field, value) {
            (1, Value::Bytes(n)) => name = Some(String::from_utf8_lossy(n).into_owned()),
            (2, Value::Varint(s)) => listed.size = s,
            (5, Value::Bytes(h)) if h.len() == 20 => {
                let mut a = [0u8; 20];
                a.copy_from_slice(h);
                listed.sha1 = Some(a);
            }
            _ => {}
        }
    }
    Ok((name, listed))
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
    let mut v: Vec<PathBuf> = roots.iter().map(|r| r.path.join("depotcache")).collect();
    v.push(library.join("depotcache"));
    v.push(library.join("steamapps").join("depotcache"));
    v.dedup();
    v
}

/// What Steam installed for `app_id` in `library`, from its appmanifest and the depot manifests it names.
pub fn installed(library: &Path, app_id: u32, roots: &[SteamRoot]) -> Installed {
    let acf = library.join("steamapps").join(format!("appmanifest_{app_id}.acf"));
    let text = match std::fs::read(&acf) {
        Ok(b) => String::from_utf8_lossy(&b).into_owned(),
        Err(e) => return Installed::Unknown(format!("Steam's appmanifest_{app_id}.acf could not be read ({e})")),
    };
    let build = crate::steam::app_manifest_from_text(library, &text).ok().and_then(|m| m.build_id);
    let depots = installed_depots(&text);
    if depots.is_empty() {
        return Installed::Unknown(format!("appmanifest_{app_id}.acf names no installed depot"));
    }
    let dirs = depotcache_dirs(library, roots);
    let mut files = BTreeMap::new();
    let mut read_any = false;
    for (depot, manifest) in &depots {
        let name = format!("{depot}_{manifest}.manifest");
        let Some(path) = dirs.iter().map(|d| d.join(&name)).find(|p| p.is_file()) else { continue };
        if std::fs::metadata(&path).map(|m| m.len() > MAX_MANIFEST).unwrap_or(true) {
            continue;
        }
        let Ok(bytes) = std::fs::read(&path) else { continue };
        match parse(&bytes) {
            Ok(m) if m.encrypted => continue,
            Ok(m) => {
                read_any = true;
                files.extend(m.files);
            }
            Err(_) => continue,
        }
    }
    if !read_any {
        return Installed::Unknown("no readable depot manifest of the installed build in Steam's depotcache".into());
    }
    Installed::Known { build, files }
}

/// Test fixtures: a depot manifest's bytes with these files (name, size, SHA-1).
#[doc(hidden)]
pub fn build_manifest(files: &[(&str, u64, Option<[u8; 20]>)], encrypted: bool) -> Vec<u8> {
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
