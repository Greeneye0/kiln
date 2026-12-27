//! Add mods on the Deck: no drag and drop with a controller, so the Deck UI lists the mods it finds in a folder
//! (Downloads by default) and browses folders without the desktop's file dialog (`deck_browse`). What counts as a
//! mod is the library's own detection (`kiln_manage::library::detect`); zips are looked into (their file list) before
//! they are unpacked for it, and results are cached by path, size and time.

use kiln_manage::library::{DetectKind, Detected};
use kiln_manage::{Error, ErrorCode};
use serde::Serialize;
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::{LazyLock, Mutex};
use std::time::SystemTime;

/// `deck_browse`'s answer: one folder.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Folder {
    pub dir: String,
    /// The folder's own name ("Downloads").
    pub name: String,
    /// null at an allowed browsing root.
    pub parent: Option<String>,
    /// Sub-folders that are not mods themselves (to open), by name; hidden ones left out.
    pub folders: Vec<Entry>,
    /// What the library recognises here: Kiln, native, plugin, EMF mods, DLL mods, modpacks, folders and zips holding
    /// mods; newest first.
    pub mods: Vec<FoundMod>,
    /// Other files left out (not mods, too big, unreadable).
    pub other: usize,
    /// Only the newest entries were looked at.
    pub truncated: bool,
    /// `enshrouded.exe` is in this folder (Home's "Find game").
    pub has_game: bool,
    /// Where to start browsing: Downloads, Home, Desktop, SD cards and USB drives, Steam's game folders.
    pub places: Vec<Place>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Entry {
    pub name: String,
    pub path: String,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct FoundMod {
    pub path: String,
    /// The file or folder name.
    pub file: String,
    pub folder: bool,
    pub size: u64,
    /// RFC 3339.
    pub modified: Option<String>,
    pub detected: Detected,
}

#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct Place {
    pub name: String,
    pub path: String,
    /// `downloads` | `home` | `desktop` | `card` | `games`
    pub kind: String,
}

/// The user's folders (tests give fake ones).
pub struct Env {
    pub home: PathBuf,
    /// XDG download dir, when set.
    pub downloads: Option<PathBuf>,
    /// `/run/media` (SD cards and USB drives on SteamOS and most desktops).
    pub media: PathBuf,
    pub user: Option<String>,
}

impl Env {
    pub fn current() -> Env {
        let home = kiln_manage::util::home();
        Env { downloads: xdg_download_dir(&home), home, media: PathBuf::from("/run/media"), user: std::env::var("USER").ok() }
    }

    fn downloads_dir(&self) -> PathBuf {
        self.downloads.clone().filter(|d| d.is_dir()).unwrap_or_else(|| self.home.join("Downloads"))
    }
}

/// `XDG_DOWNLOAD_DIR` from `~/.config/user-dirs.dirs` (`"$HOME/Downloads"`).
fn xdg_download_dir(home: &Path) -> Option<PathBuf> {
    let cfg = std::env::var_os("XDG_CONFIG_HOME").map(PathBuf::from).unwrap_or_else(|| home.join(".config"));
    let text = std::fs::read_to_string(cfg.join("user-dirs.dirs")).ok()?;
    let line = text.lines().find_map(|l| l.trim().strip_prefix("XDG_DOWNLOAD_DIR="))?;
    let v = line.trim().trim_matches('"');
    let p = if let Some(rest) = v.strip_prefix("$HOME") { home.join(rest.trim_start_matches('/')) } else { PathBuf::from(v) };
    (p.is_absolute() && p != home).then_some(p)
}

/// At most this many entries of a folder are looked at (the newest).
pub const MAX_ENTRIES: usize = 400;
/// Zips, 7z and rar archives bigger than this are not opened (matches the 4 GiB import limit).
pub const MAX_ZIP: u64 = kiln_manage::quick::MAX_IMPORT_FILE;
/// DLLs bigger than this are not read.
pub const MAX_DLL: u64 = 96 * 1024 * 1024;
/// Archives and packages larger than this are previewed from their headers/directory when browsing so listing
/// Downloads never unpacks or hashes gigabytes into `/tmp`. Full checks run when the player adds the mod.
const LARGE_PREVIEW_BYTES: u64 = 64 * 1024 * 1024;
/// Loose DLL/ASI cap inside previewed archives (matches kiln_manage's 512 MiB loose-DLL bound).
const MAX_ARCHIVE_DLL: u64 = 512 * 1024 * 1024;

/// The manifests that make a folder (or a zip) a mod.
const MANIFESTS: &[&str] = &["kiln.mod.json", "native.json", "mod.json", "kiln-modpack.json", "flame.json", "pack.toml", "init.lua", "shroudtopia.json"];

type CacheKey = (PathBuf, u64, Option<SystemTime>);
static CACHE: LazyLock<Mutex<HashMap<CacheKey, Option<Detected>>>> = LazyLock::new(|| Mutex::new(HashMap::new()));

/// A resolved path (`std::fs::canonicalize`) as the player reads it: on Windows without the `\\?\` prefix canonicalizing
/// adds (`C:\Users\...`, not `\\?\C:\Users\...`), kept only where Win32 would read the plain spelling as something
/// else (`winpath::plain`: a name ending in a dot or space, `NUL`). What this module shows and returns, and what it opens
/// and detects a listed entry by. The folder itself is read, and paths are compared with the places' roots, in their
/// resolved spelling: a child's path joined to a plain folder path would lose such a name.
fn shown(resolved: PathBuf) -> PathBuf {
    kiln_manage::winpath::plain(resolved)
}

/// One folder: `dir` null is Downloads (Home when there is no Downloads folder).
pub fn browse(dir: Option<&Path>, env: &Env) -> Result<Folder, Error> {
    let dir = match dir {
        Some(d) if !d.as_os_str().is_empty() => kiln_manage::util::expand(d.to_str().ok_or_else(|| Error::invalid("Folder paths must be valid UTF-8."))?, &env.home),
        _ => {
            let d = env.downloads_dir();
            if d.is_dir() { d } else { env.home.clone() }
        }
    };
    let places = places(env);
    let roots: Vec<PathBuf> = places.iter().filter_map(|p| std::fs::canonicalize(&p.path).ok()).collect();
    let dir = std::fs::canonicalize(&dir).map_err(kiln_manage::util::io_at(&dir, "opening"))?;
    let allowed = |p: &Path| roots.iter().any(|r| p.starts_with(r));
    if dir.to_str().is_none() || !allowed(&dir) {
        return Err(Error::new(ErrorCode::Refused, "Browse within Home, Downloads, Steam games or a mounted card."));
    }
    let rd = std::fs::read_dir(&dir).map_err(|e| {
        let code = if e.kind() == std::io::ErrorKind::NotFound { ErrorCode::NotFound } else if e.kind() == std::io::ErrorKind::PermissionDenied { ErrorCode::Permission } else { ErrorCode::Io };
        Error::new(code, format!("Can't open {}.", shown(dir.clone()).display())).with_detail(e.to_string())
    })?;
    let mut items: Vec<(PathBuf, std::fs::Metadata)> = Vec::new();
    let mut count = 0;
    for e in rd {
        let e = e.map_err(kiln_manage::util::io_at(&dir, "reading"))?;
        if e.file_name().to_str().is_none_or(|s| s.starts_with('.')) { continue; }
        let Ok(resolved) = std::fs::canonicalize(e.path()) else { continue };
        if !allowed(&resolved) { continue; }
        let path = shown(resolved);
        let Ok(meta) = std::fs::metadata(&path) else { continue };
        if !meta.is_file() && !meta.is_dir() { continue; }
        count += 1;
        items.push((path, meta));
        // Keep memory bounded even in a folder with millions of entries.
        if items.len() >= MAX_ENTRIES * 2 {
            items.sort_by(|a, b| b.1.modified().ok().cmp(&a.1.modified().ok()).then_with(|| a.0.cmp(&b.0)));
            items.truncate(MAX_ENTRIES);
        }
    }
    items.sort_by(|a, b| b.1.modified().ok().cmp(&a.1.modified().ok()).then_with(|| a.0.cmp(&b.0)));
    let truncated = count > MAX_ENTRIES;
    items.truncate(MAX_ENTRIES);

    let mut folders = Vec::new();
    let mut mods = Vec::new();
    let mut other = 0;
    for (path, meta) in items {
        let file = path.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
        let modified = meta.modified().ok().map(|t| kiln_manage::util::rfc3339(kiln_manage::util::unix(t)));
        if meta.is_dir() {
            match detect_cached(&path, &meta, true) {
                Some(d) => mods.push(FoundMod { path: path.display().to_string(), file, folder: true, size: 0, modified, detected: d }),
                None => folders.push(Entry { name: file, path: path.display().to_string() }),
            }
            continue;
        }
        match detect_cached(&path, &meta, false) {
            Some(d) => mods.push(FoundMod { path: path.display().to_string(), file, folder: false, size: meta.len(), modified, detected: d }),
            None => other += 1,
        }
    }
    folders.sort_by_key(|f| f.name.to_lowercase());
    Ok(Folder {
        name: dir.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_else(|| shown(dir.clone()).display().to_string()),
        parent: dir.parent().filter(|p| allowed(p)).map(|p| shown(p.to_path_buf()).display().to_string()),
        has_game: dir.join("enshrouded.exe").is_file(),
        dir: shown(dir.clone()).display().to_string(),
        folders,
        mods,
        other,
        truncated,
        places,
    })
}

/// A recognised mod, or None. Folders: only those with a manifest, a `.kiln` package, or a child folder holding one
/// (an unpacked zip) go to detection; zips: only those listing a manifest, a `.kiln` or a DLL; 7z and rar files up to
/// [`MAX_ZIP`] (large archives/packages over [`LARGE_PREVIEW_BYTES`] are previewed from their headers so browsing never
/// unpacks gigabytes into `/tmp`; results are cached per file, size and time).
fn detect_cached(path: &Path, meta: &std::fs::Metadata, dir: bool) -> Option<Detected> {
    let key = (path.to_path_buf(), meta.len(), meta.modified().ok());
    if !dir {
        if let Some(hit) = CACHE.lock().unwrap().get(&key) {
            return hit.clone();
        }
    }
    let d = if dir {
        let safe = kiln_manage::quick::validate_import_path(path).is_ok();
        if safe && folder_candidate(path) {
            preview_large_folder(path)
                .or_else(|| kiln_manage::library::detect(path).ok())
                .filter(recognised)
        } else {
            None
        }
    } else if kiln_manage::library::is_archive(path) || kiln_manage::mod_package::is_package(path) {
        preview_large_file(path, meta.len()).filter(recognised)
    } else {
        // Detection validates the input before opening it.
        file_candidate(path, meta.len()).then(|| kiln_manage::library::detect(path).ok()).flatten().filter(recognised)
    };
    if !dir {
        let mut c = CACHE.lock().unwrap();
        if c.len() > 2000 {
            c.clear();
        }
        c.insert(key, d.clone());
    }
    d
}

fn has_manifest(dir: &Path) -> bool {
    MANIFESTS.iter().any(|m| dir.join(m).is_file())
}

fn has_package(dir: &Path) -> bool {
    std::fs::read_dir(dir).into_iter().flatten().flatten().take(64).any(|e| {
        kiln_manage::mod_package::is_package(&e.path()) && e.file_type().is_ok_and(|t| t.is_file())
    })
}

fn folder_candidate(dir: &Path) -> bool {
    if has_manifest(dir) {
        return true;
    }
    std::fs::read_dir(dir).into_iter().flatten().flatten().take(64).any(|e| {
        let p = e.path();
        (p.is_dir() && (has_manifest(&p) || has_package(&p)))
            || p.extension().is_some_and(|x| x.eq_ignore_ascii_case("dll"))
            || kiln_manage::mod_package::is_package(&p)
    })
}

fn preview_large_folder(dir: &Path) -> Option<Detected> {
    if has_manifest(dir) {
        return None;
    }
    let mut pkgs: Vec<PathBuf> = Vec::new();
    let mut has_large = false;
    for e in std::fs::read_dir(dir).into_iter().flatten().flatten().take(64) {
        let p = e.path();
        if kiln_manage::mod_package::is_package(&p) && let Ok(m) = std::fs::symlink_metadata(&p) && m.is_file() {
            has_large |= m.len() > LARGE_PREVIEW_BYTES;
            pkgs.push(p);
        } else if p.is_dir() {
            for sub in std::fs::read_dir(&p).into_iter().flatten().flatten().take(64) {
                let sp = sub.path();
                if kiln_manage::mod_package::is_package(&sp) && let Ok(m) = std::fs::symlink_metadata(&sp) && m.is_file() {
                    has_large |= m.len() > LARGE_PREVIEW_BYTES;
                    pkgs.push(sp);
                }
            }
        }
    }
    if !has_large || pkgs.is_empty() {
        return None;
    }
    let items: Vec<Detected> = pkgs.iter().filter_map(|p| preview_kiln_package(p)).collect();
    Some(Detected {
        kind: DetectKind::Unknown,
        path: dir.display().to_string(),
        id: None,
        version: None,
        name: dir.file_name().map(|n| n.to_string_lossy().into_owned()),
        reason: "folder containing packaged Kiln mod".into(),
        items,
        asi_omit: vec![],
        engine: None,
        inventory: None,
    })
}

fn preview_large_file(path: &Path, size: u64) -> Option<Detected> {
    if path.to_str().is_none() {
        return None;
    }
    let m = std::fs::symlink_metadata(path).ok()?;
    if m.file_type().is_symlink() || !m.is_file() {
        return None;
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        if m.file_attributes() & 0x400 != 0 {
            return None;
        }
    }
    if kiln_manage::mod_package::is_package(path) {
        return preview_kiln_package(path);
    }
    if size > MAX_ZIP {
        return None;
    }
    let lower = path.to_string_lossy().to_lowercase();
    if lower.ends_with(".zip") {
        return preview_large_zip(path);
    }
    if lower.ends_with(".7z") {
        // A tiny solid archive can still fill the Deck's temporary drive. Match the
        // Library's decoder memory limit and use the actual list before extracting.
        let r = sevenz_rust2::ArchiveReader::new_with_memory_limit(
            std::fs::File::open(path).ok()?, sevenz_rust2::Password::empty(), 256 * 1024,
        ).ok()?;
        let total = r.archive().files.iter().fold(0u64, |sum, entry| sum.saturating_add(entry.size));
        drop(r);
        if size <= LARGE_PREVIEW_BYTES && total <= LARGE_PREVIEW_BYTES {
            return kiln_manage::library::detect(path).ok();
        }
        kiln_manage::quick::validate_import_path(path).ok()?;
        return Some(preview_archive(path, DetectKind::Kiln, "a 7z mod archive"));
    }
    if lower.ends_with(".rar") {
        use std::io::Read;
        // No expanded length is available without running an external tool. Leave that to Add.
        let mut head = [0u8; 7];
        std::fs::File::open(path).ok()?.read_exact(&mut head).ok()?;
        if &head[..6] != b"Rar!\x1a\x07" || head[6] > 1 {
            return None;
        }
        return Some(preview_archive(path, DetectKind::Kiln, "a RAR mod archive"));
    }
    None
}

fn preview_archive(path: &Path, kind: DetectKind, reason: &str) -> Detected {
    Detected {
        kind,
        path: path.display().to_string(),
        id: None,
        version: None,
        name: path.file_stem().map(|n| n.to_string_lossy().into_owned()),
        reason: reason.into(),
        items: vec![],
        asi_omit: vec![],
        engine: None,
        inventory: None,
    }
}

fn preview_kiln_package(path: &Path) -> Option<Detected> {
    use std::io::Read;
    let f = std::fs::File::open(path).ok()?;
    let mut a = zip::ZipArchive::new(f).ok()?;
    let entry = a.by_name("kiln.mod.json").ok()?;
    let size = entry.size();
    if entry.is_dir() || entry.is_symlink() || size > 4 * 1024 * 1024 {
        return None;
    }
    let mut raw = Vec::with_capacity(size.min(64 * 1024) as usize);
    entry.take(size + 1).read_to_end(&mut raw).ok()?;
    if raw.len() as u64 != size {
        return None;
    }
    // Match Add's JSONC rules. The Library also knows how to decode UTF-16 and UTF-32 BOMs.
    let text = String::from_utf8_lossy(raw.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&raw));
    let (id, version, name) = match kiln_manage::manifest::parse_kiln(&text) {
        Ok(m) => (m.id, Some(m.version), Some(m.name)),
        Err(_) => (kiln_manage::mod_package::id_of(path)?, None, None),
    };
    Some(Detected {
        kind: DetectKind::Kiln,
        path: path.display().to_string(),
        id: Some(id),
        version,
        name,
        reason: "a packaged Kiln mod".into(),
        items: vec![],
        asi_omit: vec![],
        engine: None,
        inventory: None,
    })
}

fn preview_large_zip(path: &Path) -> Option<Detected> {
    use std::io::{Read, Seek, SeekFrom};
    let mut file = std::fs::File::open(path).ok()?;
    let len = file.metadata().ok()?.len();
    if len > MAX_ZIP { return None; }
    let tail_len = len.min(65557 + 20) as usize;
    file.seek(SeekFrom::End(-(tail_len as i64))).ok()?;
    let mut tail = vec![0u8; tail_len];
    file.read_exact(&mut tail).ok()?;
    let footer = (0..tail.len().saturating_sub(21)).rev().find(|&i| {
        tail[i..].starts_with(b"PK\x05\x06") && i + 22 + u16::from_le_bytes([tail[i + 20], tail[i + 21]]) as usize == tail.len()
    })?;
    let count = u16::from_le_bytes([tail[footer + 10], tail[footer + 11]]) as usize;
    let zip64 = footer >= 20 && tail[footer - 20..].starts_with(b"PK\x06\x07");
    if zip64 || count > kiln_manage::quick::MAX_IMPORT_ENTRIES {
        return None;
    }
    file.rewind().ok()?;
    let a = zip::ZipArchive::new(file).ok()?;
    if a.len() > kiln_manage::quick::MAX_IMPORT_ENTRIES {
        return None;
    }
    let mut total = 0u64;
    let mut kind: Option<DetectKind> = None;
    let mut modpack_root = false;
    for i in 0..a.len() {
        let e = a.by_index_data(i).ok()?;
        let name = e.name().ok()?.replace('\\', "/");
        let trimmed = kiln_manage::bundle::safe_rel_path(name.strip_suffix('/').unwrap_or(&name)).ok()?;
        if e.encrypted() || e.is_symlink() || (e.is_dir() && e.size() != 0)
            || e.unix_mode().is_some_and(|mode| !matches!(mode & 0o170000, 0 | 0o040000 | 0o100000)) {
            return None;
        }
        let parts: Vec<&str> = trimmed.split('/').collect();
        if parts.len() > kiln_manage::quick::MAX_IMPORT_DEPTH { return None; }
        if e.is_dir() { continue; }
        let base = parts.last().copied().unwrap_or("").to_ascii_lowercase();
        if base == "kiln-modpack.json" {
            if parts.len() != 1 {
                return None;
            }
            modpack_root = true;
        }
        if !e.is_dir() {
            if (base.ends_with(".dll") || base.ends_with(".asi")) && e.size() > MAX_ARCHIVE_DLL {
                return None;
            }
            if e.size() > kiln_manage::quick::MAX_IMPORT_FILE
                || total.saturating_add(e.size()) > kiln_manage::quick::MAX_IMPORT_BYTES
            {
                return None;
            }
            total += e.size();
        }
        if kind.is_none() {
            if kiln_manage::mod_package::is_package(Path::new(&base)) || base == "kiln.mod.json" {
                kind = Some(DetectKind::Kiln);
            } else if base == "native.json" {
                kind = Some(DetectKind::Native);
            } else if base == "mod.json" {
                kind = Some(DetectKind::Emf);
            } else if base.ends_with(".dll") {
                kind = Some(DetectKind::BareDll);
            } else if let Some(d) = kiln_manage::engines::detect_file(Path::new(&base)) {
                kind = Some(d.kind);
            } else if MANIFESTS.contains(&base.as_str()) {
                kind = Some(DetectKind::Kiln);
            }
        }
    }
    // A small download may still expand to gigabytes. Only unpack a small mod for exact details.
    if len <= LARGE_PREVIEW_BYTES && total <= LARGE_PREVIEW_BYTES && (kind.is_some() || modpack_root) {
        drop(a);
        return kiln_manage::library::detect(path).ok();
    }
    if modpack_root {
        return Some(preview_archive(path, DetectKind::Modpack, "a Kiln modpack"));
    }
    kind.map(|k| preview_archive(path, k, "a large mod archive"))
}

fn file_candidate(path: &Path, size: u64) -> bool {
    let lower = path.to_string_lossy().to_lowercase();
    if lower.ends_with(".dll") {
        return size <= MAX_DLL;
    }
    if size <= MAX_DLL && kiln_manage::engines::detect_file(path).is_some() { return true; }
    // The Deck checks archive headers before handing a small mod to the Library.
    if lower.ends_with(".7z") || lower.ends_with(".rar") {
        return size <= MAX_ZIP;
    }
    false
}

/// Kinds the Deck adds: everything the library imports, modpacks (their own consent flow) and a zip or folder holding
/// mods. Not runtime bundles, not unknown files.
fn recognised(d: &Detected) -> bool {
    match d.kind {
        DetectKind::Kiln | DetectKind::Native | DetectKind::Plugin | DetectKind::Emf | DetectKind::Modpack | DetectKind::BareDll => true,
        // files for another mod's folder: added as that mod's add-on (or told which mod to install first)
        DetectKind::Addon => true,
        DetectKind::Runtime => false,
        DetectKind::Unknown => d.items.iter().any(recognised),
        // another engine's mod: listed, so adding it shows why it can't load yet (or loads, once supported)
        k => k.is_engine(),
    }
}

/// Downloads, Home, Desktop, each SD card or USB drive under /run/media, and Steam's game folders.
pub fn places(env: &Env) -> Vec<Place> {
    let mut v = Vec::new();
    let mut add = |name: &str, p: PathBuf, kind: &str| {
        if p.is_dir() && !v.iter().any(|x: &Place| x.path == p.display().to_string()) {
            v.push(Place { name: name.into(), path: p.display().to_string(), kind: kind.into() });
        }
    };
    add("Downloads", env.downloads_dir(), "downloads");
    add("Home", env.home.clone(), "home");
    add("Desktop", env.home.join("Desktop"), "desktop");
    let mut cards: Vec<PathBuf> = Vec::new();
    for e in std::fs::read_dir(&env.media).into_iter().flatten().flatten() {
        let p = e.path();
        if !e.file_type().is_ok_and(|t| t.is_dir()) {
            continue;
        }
        // /run/media/<user>/<label> (udisks) or /run/media/<device> (SteamOS' SD card)
        if env.user.as_deref().is_some_and(|u| e.file_name().to_string_lossy() == u) {
            cards.extend(std::fs::read_dir(&p).into_iter().flatten().flatten().filter(|x| x.file_type().is_ok_and(|t| t.is_dir())).map(|x| x.path()));
        } else {
            cards.push(p);
        }
    }
    cards.sort();
    for c in &cards {
        let label = c.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
        add(&if label.starts_with("mmcblk") { "SD card".to_string() } else { label }, c.clone(), "card");
    }
    add("Steam games", env.home.join(".local/share/Steam/steamapps/common"), "games");
    for c in &cards {
        add("Games on card", c.join("steamapps/common"), "games");
    }
    v
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;

    struct Tmp(PathBuf);
    impl Tmp {
        fn new(tag: &str) -> Tmp {
            let p = std::env::temp_dir().join(format!("kiln-deck-browse-{tag}-{}", std::process::id()));
            let _ = std::fs::remove_dir_all(&p);
            std::fs::create_dir_all(&p).unwrap();
            Tmp(p)
        }
    }
    impl Drop for Tmp {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    fn kiln_mod(dir: &Path, id: &str, version: &str) {
        std::fs::create_dir_all(dir).unwrap();
        let m = format!(
            r#"{{"id":"{id}","name":"{id} mod","version":"{version}","apiVersion":"0.2","entryAssembly":"{id}.dll","side":"both"}}"#
        );
        std::fs::write(dir.join("kiln.mod.json"), m).unwrap();
        std::fs::write(dir.join(format!("{id}.dll")), b"MZ").unwrap();
    }

    fn zip_dir(src: &Path, out: &Path) {
        let f = std::fs::File::create(out).unwrap();
        let mut z = zip::ZipWriter::new(f);
        let opts = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
        let mut stack = vec![src.to_path_buf()];
        while let Some(d) = stack.pop() {
            for e in std::fs::read_dir(&d).unwrap().flatten() {
                let p = e.path();
                let rel = p.strip_prefix(src).unwrap().to_string_lossy().replace('\\', "/");
                if p.is_dir() {
                    stack.push(p);
                } else {
                    z.start_file(rel, opts).unwrap();
                    z.write_all(&std::fs::read(&p).unwrap()).unwrap();
                }
            }
        }
        z.finish().unwrap();
    }

    fn env(t: &Tmp) -> Env {
        Env { home: t.0.join("home"), downloads: None, media: t.0.join("media"), user: Some("deck".into()) }
    }

    #[test]
    fn engine_manifests_dll_folders_and_non_mod_files_are_listed_with_reasons() {
        let t = Tmp::new("engines");
        let e = env(&t);
        let dl = e.home.join("Downloads");
        std::fs::create_dir_all(&dl).unwrap();
        for (name, file, kind) in [("set", "init.lua", DetectKind::Set), ("enshwick", "pack.toml", DetectKind::Enshwick),
            ("flame", "flame.json", DetectKind::Flame), ("topia", "shroudtopia.json", DetectKind::Shroudtopia)] {
            let d = dl.join(name);
            std::fs::create_dir_all(&d).unwrap();
            std::fs::write(d.join(file), "{}").unwrap();
            zip_dir(&d, &dl.join(format!("{name}.zip")));
            assert_eq!(kiln_manage::library::detect(&d).unwrap().kind, kind);
        }
        let greeneye = dl.join("greeneye");
        std::fs::create_dir_all(&greeneye).unwrap();
        std::fs::write(greeneye.join("mod.dll"), kiln_manage::pe::build_test_dll(&["GreeneyeModStart"], b"")).unwrap();
        for file in ["world.ksd", "preset-reshade.ini", "patch.kfc", "plugin.asi", "cheat.ct"] {
            std::fs::write(dl.join(file), "x").unwrap();
        }
        let found = browse(None, &e).unwrap();
        assert_eq!(found.mods.len(), 14, "{:?}", found.mods);
        assert!(found.mods.iter().all(|m| !m.detected.reason.is_empty()));
        assert!(!found.mods.iter().any(|m| m.detected.kind == DetectKind::BareDll));
    }

    #[test]
    fn downloads_lists_only_mods() {
        let t = Tmp::new("dl");
        let e = env(&t);
        let dl = e.home.join("Downloads");
        std::fs::create_dir_all(&dl).unwrap();
        // a Kiln mod zip, an unpacked mod folder, a folder holding a mod one level down, junk
        let src = t.0.join("src/night-sky");
        kiln_mod(&src, "night-sky", "0.9.0");
        zip_dir(&src, &dl.join("night-sky-0.9.0.zip"));
        zip_dir(&src, &dl.join("night-sky-0.9.0.kiln"));
        // The same bytes under Crucible's extension must never become a managed-mod picker entry.
        zip_dir(&src, &dl.join("not-a-mod.kilnpack"));
        let release = t.0.join("release");
        std::fs::create_dir_all(&release).unwrap();
        std::fs::copy(dl.join("night-sky-0.9.0.kiln"), release.join("night-sky-0.9.0.kiln")).unwrap();
        zip_dir(&release, &dl.join("release.zip"));
        kiln_mod(&dl.join("big-stacks"), "big-stacks", "0.3.1");
        kiln_mod(&dl.join("Pack-1.0/weather-plus"), "weather-plus", "1.4.2");
        std::fs::write(dl.join("notes.txt"), "hi").unwrap();
        std::fs::write(dl.join("photos.zip"), b"PK\x05\x06\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0").unwrap();
        std::fs::create_dir_all(dl.join("Screenshots")).unwrap();
        std::fs::create_dir_all(dl.join(".cache")).unwrap();

        let f = browse(None, &e).unwrap();
        assert_eq!(f.name, "Downloads");
        assert_eq!(f.dir, dl.display().to_string());
        let mut ids: Vec<(String, DetectKind)> = f.mods.iter().map(|m| (m.file.clone(), m.detected.kind)).collect();
        ids.sort_by(|a, b| a.0.cmp(&b.0));
        assert_eq!(ids, vec![
            ("Pack-1.0".into(), DetectKind::Unknown),
            ("big-stacks".into(), DetectKind::Kiln),
            ("night-sky-0.9.0.kiln".into(), DetectKind::Kiln),
            ("night-sky-0.9.0.zip".into(), DetectKind::Kiln),
            ("release.zip".into(), DetectKind::Unknown),
        ]);
        let zip = f.mods.iter().find(|m| m.file == "night-sky-0.9.0.zip").unwrap();
        assert_eq!(zip.detected.id.as_deref(), Some("night-sky"));
        assert!(!zip.folder && zip.size > 0);
        let pack = f.mods.iter().find(|m| m.file == "Pack-1.0").unwrap();
        assert_eq!(pack.detected.items.len(), 1);
        assert_eq!(f.folders.iter().map(|x| x.name.as_str()).collect::<Vec<_>>(), vec!["Screenshots"]);
        assert_eq!(f.other, 3);
        assert!(!f.has_game);
        assert_eq!(f.places[0].kind, "downloads");
        // the cache answers the same the second time
        let again = browse(Some(&dl), &e).unwrap();
        assert_eq!(again.mods.len(), f.mods.len());
    }

    #[test]
    fn seven_zip_and_rar_files_are_candidates() {
        assert!(file_candidate(Path::new("Hoarders Helper.7z"), 1000));
        assert!(file_candidate(Path::new("ShroudHud.RAR"), 1000));
        assert!(!file_candidate(Path::new("huge.7z"), MAX_ZIP + 1), "too large to open for a listing");
        assert!(!file_candidate(Path::new("notes.txt"), 10));
        // a real 7z of a Kiln mod is listed with what it holds; a 7z of junk is not
        let t = Tmp::new("sevenz");
        let e = env(&t);
        let dl = e.home.join("Downloads");
        std::fs::create_dir_all(&dl).unwrap();
        let src = t.0.join("src/night-sky");
        kiln_mod(&src, "night-sky", "0.9.0");
        let seven = |dir: &Path, out: &Path| {
            let mut w = sevenz_rust2::ArchiveWriter::create(out).unwrap();
            for f in std::fs::read_dir(dir).unwrap().flatten().map(|e| e.path()).filter(|p| p.is_file()) {
                let name = f.file_name().unwrap().to_string_lossy().into_owned();
                let data = std::fs::read(&f).unwrap();
                w.push_archive_entry(sevenz_rust2::ArchiveEntry::new_file(&name), Some(&data[..])).unwrap();
            }
            w.finish().unwrap();
        };
        seven(&src, &dl.join("night-sky-0.9.0.7z"));
        let preview = preview_large_file(&dl.join("night-sky-0.9.0.7z"), LARGE_PREVIEW_BYTES + 1).unwrap();
        assert_eq!(preview.id, None, "opening a large archive should wait for Add");
        let junk = t.0.join("src/junk");
        std::fs::create_dir_all(&junk).unwrap();
        std::fs::write(junk.join("readme.txt"), "hi").unwrap();
        seven(&junk, &dl.join("photos.7z"));
        let f = browse(None, &e).unwrap();
        let ids: Vec<(String, DetectKind, Option<String>)> = f.mods.iter().map(|m| (m.file.clone(), m.detected.kind, m.detected.id.clone())).collect();
        assert_eq!(ids, vec![("night-sky-0.9.0.7z".into(), DetectKind::Kiln, Some("night-sky".into()))]);
        assert_eq!(f.other, 1);
    }

    #[test]
    fn rar_listing_leaves_the_external_extractor_to_add() {
        let t = Tmp::new("rar-signature");
        let e = env(&t);
        let dl = e.home.join("Downloads");
        std::fs::create_dir_all(&dl).unwrap();
        std::fs::write(dl.join("candidate.rar"), b"Rar!\x1a\x07\x01\x00").unwrap();
        std::fs::write(dl.join("notes.rar"), b"Rar! text").unwrap();
        let f = browse(None, &e).unwrap();
        assert_eq!((f.mods.len(), f.other), (1, 1));
        assert_eq!(f.mods[0].file, "candidate.rar");
    }

    #[test]
    fn browsing_finds_the_game_and_the_parent() {
        let t = Tmp::new("game");
        let e = env(&t);
        let g = e.home.join("lib/steamapps/common/Enshrouded");
        std::fs::create_dir_all(&g).unwrap();
        std::fs::write(g.join("enshrouded.exe"), b"MZ").unwrap();
        let f = browse(Some(&g), &e).unwrap();
        assert!(f.has_game);
        // compared as a path: the expected one is joined with '/', which Windows reads as a separator too
        assert_eq!(f.parent.as_deref().map(Path::new), Some(e.home.join("lib/steamapps/common").as_path()));
        assert!(!f.dir.starts_with(r"\\?\") && !f.parent.as_deref().unwrap().starts_with(r"\\?\"), "shown as the player reads it: {f:?}");
        assert!(f.mods.is_empty());
        assert!(matches!(browse(Some(&t.0.join("nope")), &e), Err(err) if err.code == ErrorCode::NotFound));
    }

    #[test]
    fn no_downloads_folder_starts_at_home() {
        let t = Tmp::new("home");
        let e = env(&t);
        std::fs::create_dir_all(e.home.join("Desktop")).unwrap();
        let f = browse(None, &e).unwrap();
        assert_eq!(f.dir, e.home.display().to_string());
        assert_eq!(f.folders.iter().map(|x| x.name.as_str()).collect::<Vec<_>>(), vec!["Desktop"]);
        assert_eq!(f.parent, None);
    }

    /// Folders whose names Windows reaches only through the `\\?\` prefix (a trailing dot or space; `NUL`, a device name
    /// to Win32) are listed, opened and detected like any other, and hand back a path that opens them again; the others
    /// are shown without the prefix. (Ordinary names on Linux.)
    #[test]
    fn folders_only_the_verbatim_prefix_reaches_are_listed_and_opened() {
        let verbatim = |p: &Path| if cfg!(windows) { PathBuf::from(format!(r"\\?\{}", p.display())) } else { p.to_path_buf() };
        let t = Tmp::new("verbatim");
        let e = env(&t);
        let dl = e.home.join("Downloads");
        std::fs::create_dir_all(&dl).unwrap();
        let names = ["ends-with-dot.", "ends-with-space ", "nul", "plain"];
        for n in names {
            std::fs::create_dir(verbatim(&dl.join(n))).unwrap();
        }
        kiln_mod(&verbatim(&dl.join("dotted-mod.")), "dotted", "1.0.0");
        let f = browse(None, &e).unwrap();
        assert_eq!(f.folders.iter().map(|x| x.name.as_str()).collect::<Vec<_>>(), names, "{f:?}");
        assert_eq!(f.mods.iter().map(|m| (m.file.as_str(), m.detected.id.as_deref())).collect::<Vec<_>>(), vec![("dotted-mod.", Some("dotted"))], "{f:?}");
        for entry in &f.folders {
            let inner = browse(Some(Path::new(&entry.path)), &e).unwrap_or_else(|err| panic!("{entry:?}: {err}"));
            assert_eq!(inner.name, entry.name);
            assert_eq!(inner.dir, entry.path, "the same spelling comes back");
            assert_eq!(inner.parent.as_deref(), Some(f.dir.as_str()));
            assert!(inner.folders.is_empty() && inner.mods.is_empty() && inner.other == 0, "{inner:?}");
        }
        let plain = &f.folders.iter().find(|x| x.name == "plain").unwrap().path;
        assert!(!plain.starts_with(r"\\?\") && !f.dir.starts_with(r"\\?\"), "{f:?}");
    }

    #[test]
    fn traversal_and_links_cannot_escape_places() {
        let t = Tmp::new("roots");
        let e = env(&t);
        std::fs::create_dir_all(&e.home).unwrap();
        let outside = t.0.join("outside");
        std::fs::create_dir_all(&outside).unwrap();
        assert_eq!(browse(Some(&outside), &e).unwrap_err().code, ErrorCode::Refused);
        assert_eq!(browse(Some(&e.home.join("../outside")), &e).unwrap_err().code, ErrorCode::Refused);
        #[cfg(unix)]
        {
            std::os::unix::fs::symlink(&outside, e.home.join("escape")).unwrap();
            assert_eq!(browse(Some(&e.home.join("escape")), &e).unwrap_err().code, ErrorCode::Refused);
            assert!(browse(Some(&e.home), &e).unwrap().folders.is_empty());
        }
    }

    #[test]
    fn places_include_cards_and_steam_games() {
        let t = Tmp::new("places");
        let e = env(&t);
        std::fs::create_dir_all(e.home.join("Downloads")).unwrap();
        std::fs::create_dir_all(e.home.join(".local/share/Steam/steamapps/common")).unwrap();
        std::fs::create_dir_all(e.media.join("mmcblk0p1/steamapps/common")).unwrap();
        std::fs::create_dir_all(e.media.join("deck/USBSTICK")).unwrap();
        let p = places(&e);
        let names: Vec<(&str, &str)> = p.iter().map(|x| (x.name.as_str(), x.kind.as_str())).collect();
        assert_eq!(names, vec![
            ("Downloads", "downloads"), ("Home", "home"), ("USBSTICK", "card"), ("SD card", "card"), ("Steam games", "games"), ("Games on card", "games"),
        ]);
    }

    #[test]
    fn xdg_download_dir_is_read() {
        let t = Tmp::new("xdg");
        let home = t.0.join("home");
        std::fs::create_dir_all(home.join(".config")).unwrap();
        std::fs::write(home.join(".config/user-dirs.dirs"), "XDG_DESKTOP_DIR=\"$HOME/Desktop\"\nXDG_DOWNLOAD_DIR=\"$HOME/Telechargements\"\n").unwrap();
        // XDG_CONFIG_HOME may be set in the test's environment: only check the parser through a home without it
        if std::env::var_os("XDG_CONFIG_HOME").is_none() {
            assert_eq!(xdg_download_dir(&home), Some(home.join("Telechargements")));
        }
    }

    #[test]
    fn package_preview_accepts_the_same_commented_manifest_as_add() {
        let t = Tmp::new("commented");
        let src = t.0.join("src");
        kiln_mod(&src, "commented", "1.0.0");
        let m = src.join("kiln.mod.json");
        let text = std::fs::read_to_string(&m).unwrap();
        std::fs::write(m, format!("// release\n{text}")).unwrap();
        let pkg = t.0.join("commented.kiln");
        zip_dir(&src, &pkg);
        let exact = kiln_manage::library::detect(&pkg).unwrap();
        let preview = preview_large_file(&pkg, LARGE_PREVIEW_BYTES + 1).expect("valid large package");
        assert_eq!((preview.id, preview.version, preview.name), (exact.id, exact.version, exact.name));
    }

    #[test]
    fn browsing_two_hundred_archives_finds_mods_and_reuses_the_listing() {
        let t = Tmp::new("many-archives");
        let e = env(&t);
        let dl = e.home.join("Downloads");
        std::fs::create_dir_all(&dl).unwrap();
        let src = t.0.join("src");
        kiln_mod(&src, "sample", "1.0.0");
        let docs = t.0.join("docs");
        std::fs::create_dir_all(&docs).unwrap();
        std::fs::write(docs.join("notes.txt"), [b'x'; 65536]).unwrap();
        for i in 0..200 {
            zip_dir(if i % 2 == 0 { &src } else { &docs }, &dl.join(format!("{i}.zip")));
        }
        for pass in 1..=2 {
            let start = std::time::Instant::now();
            let f = browse(None, &e).unwrap();
            eprintln!("200 archives, pass {pass} took {:?}", start.elapsed());
            assert_eq!((f.mods.len(), f.other), (100, 100));
            assert!(f.mods.iter().all(|m| m.detected.id.as_deref() == Some("sample")));
        }
    }

    #[test]
    fn compressed_large_archives_are_browsed_from_the_directory_too() {
        let t = Tmp::new("packed");
        let e = env(&t);
        let dl = e.home.join("Downloads");
        std::fs::create_dir_all(&dl).unwrap();
        let pkg = dl.join("packed.zip");
        let mut z = zip::ZipWriter::new(std::fs::File::create(&pkg).unwrap());
        let opts = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated);
        z.start_file("kiln.mod.json", opts).unwrap();
        z.write_all(br#"{"id":"packed","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Mod.dll"}"#).unwrap();
        z.start_file("Mod.dll", opts).unwrap();
        z.write_all(b"MZ").unwrap();
        z.start_file("data.bin", opts).unwrap();
        std::io::copy(&mut std::io::Read::take(std::io::repeat(0), LARGE_PREVIEW_BYTES + 1), &mut z).unwrap();
        drop(z.finish().unwrap());
        assert!(std::fs::metadata(&pkg).unwrap().len() < LARGE_PREVIEW_BYTES);
        let f = browse(None, &e).unwrap();
        assert_eq!(f.mods.len(), 1);
        assert_eq!(f.mods[0].detected.id, None, "no manifest read or full unpack just to list a large mod");
    }

    #[test]
    fn folder_holding_kiln_package_and_large_zip_preview_respect_4gib_limits() {
        assert_eq!(MAX_ZIP, u64::from(u32::MAX));
        assert!(file_candidate(Path::new("large-mod.7z"), 1200 * 1024 * 1024));
        assert!(!file_candidate(Path::new("huge.7z"), MAX_ZIP + 1));

        let t = Tmp::new("big-zip-deck");
        let e = env(&t);
        let dl = e.home.join("Downloads");
        std::fs::create_dir_all(&dl).unwrap();

        // 1. A folder holding only a .kiln (what "Extract all" produces) must show up as a mod, not a plain folder.
        let src = t.0.join("src/big-mod");
        kiln_mod(&src, "big-mod", "1.0.0");
        let extracted = dl.join("big-mod-extracted");
        std::fs::create_dir_all(&extracted).unwrap();
        zip_dir(&src, &extracted.join("big-mod-1.0.0.kiln"));

        let f = browse(None, &e).unwrap();
        assert!(f.mods.iter().any(|m| m.file == "big-mod-extracted" && m.folder), "extracted .kiln folder must be listed: {:?}", f.mods);
        assert!(f.folders.is_empty(), "must not be demoted to plain folder: {:?}", f.folders);

        // 2. Large-zip header preview accepts a zip declaring a 1.2 GiB .kiln, refuses >4 GiB, ZIP64, and >512 MiB DLL.
        let make_patched_zip = |name: &str, entries: &[(&str, u32)]| -> PathBuf {
            let p = t.0.join(name);
            {
                let mut z = zip::ZipWriter::new(std::fs::File::create(&p).unwrap());
                for (en, _) in entries {
                    z.start_file(*en, zip::write::SimpleFileOptions::default()).unwrap();
                    z.write_all(b"x").unwrap();
                }
                z.finish().unwrap();
            }
            let mut raw = std::fs::read(&p).unwrap();
            let cds: Vec<usize> = raw.windows(4).enumerate().filter(|(_, w)| *w == b"PK\x01\x02").map(|(i, _)| i).collect();
            for (cd, (_, sz)) in cds.into_iter().zip(entries.iter()) {
                raw[cd + 24..cd + 28].copy_from_slice(&sz.to_le_bytes());
            }
            std::fs::write(&p, raw).unwrap();
            p
        };

        let ok_1_2_gib = make_patched_zip("large-mod.zip", &[("large-mod.kiln", 1_225_280_727)]);
        let d = preview_large_zip(&ok_1_2_gib).expect("1.2 GiB .kiln zip must preview");
        assert_eq!(d.kind, DetectKind::Kiln);

        let over_4_gib = make_patched_zip("over-4gib.zip", &[("a.kiln", 3u32 << 30), ("b.bin", 3u32 << 30)]);
        assert!(preview_large_zip(&over_4_gib).is_none(), ">4 GiB total zip must not preview");

        let huge_dll = make_patched_zip("huge-dll.zip", &[("mod.dll", (512u32 << 20) + 1)]);
        assert!(preview_large_zip(&huge_dll).is_none(), ">512 MiB loose DLL zip must not preview");

        let zip64 = t.0.join("zip64.zip");
        {
            let mut z = zip::ZipWriter::new(std::fs::File::create(&zip64).unwrap());
            z.set_raw_zip64_extensible_data_sector(Box::new([]));
            z.start_file("a.kiln", zip::write::SimpleFileOptions::default()).unwrap();
            z.write_all(b"x").unwrap();
            z.finish().unwrap();
        }
        assert!(preview_large_zip(&zip64).is_none(), "ZIP64 must not preview");
    }
}
