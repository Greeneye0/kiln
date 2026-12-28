//! Add mods on the Deck: no drag and drop with a controller, so the Deck UI lists the mods it finds in a folder
//! (Downloads by default). ZIP listings use names and a bounded root manifest. Adding checks the actual contents.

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
    pub library: PathBuf,
    /// XDG download dir, when set.
    pub downloads: Option<PathBuf>,
    /// `/run/media` (SD cards and USB drives on SteamOS and most desktops).
    pub media: PathBuf,
    pub user: Option<String>,
}

impl Env {
    pub fn current(library: PathBuf) -> Env {
        let home = kiln_manage::util::home();
        Env { library, downloads: xdg_download_dir(&home), home, media: PathBuf::from("/run/media"), user: std::env::var("USER").ok() }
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
/// A candidate must fit the same limit as an import.
pub const MAX_ZIP: u64 = kiln_manage::quick::MAX_IMPORT_FILE;
/// DLLs bigger than this are not read.
pub const MAX_DLL: u64 = 512 << 20;
/// Keep directory listings cheap even when a small download expands into a large tree.
const LARGE_PREVIEW_BYTES: u64 = 64 << 20;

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
            match detect_cached(&path, &meta, true, &env.library) {
                Some(d) => mods.push(FoundMod { path: path.display().to_string(), file, folder: true, size: 0, modified, detected: d }),
                None => folders.push(Entry { name: file, path: path.display().to_string() }),
            }
            continue;
        }
        match detect_cached(&path, &meta, false, &env.library) {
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

/// A candidate for Add. Cache file previews by path, size and time.
fn detect_cached(path: &Path, meta: &std::fs::Metadata, dir: bool, scratch: &Path) -> Option<Detected> {
    let key = (path.to_path_buf(), meta.len(), meta.modified().ok());
    if !dir {
        if let Some(hit) = CACHE.lock().unwrap().get(&key) {
            return hit.clone();
        }
    }
    // Validate before even opening the central directory or recursively detecting a folder.
    let safe = kiln_manage::quick::preflight_import_path(path).is_ok();
    let found = safe && if dir { folder_candidate(path) } else { file_candidate(path, meta.len()) };
    let d = found.then(|| {
        let ext = path.extension().and_then(|x| x.to_str()).unwrap_or_default();
        if !dir && ext.eq_ignore_ascii_case("zip") {
            return zip_preview(path);
        }
        // Solid archives can require decoding the whole stream to find one manifest. Bound that work.
        if !dir && ext.eq_ignore_ascii_case("7z")
            && (meta.len() > LARGE_PREVIEW_BYTES || kiln_manage::archive::validate_sevenz(path).ok()? > LARGE_PREVIEW_BYTES) {
            return Some(candidate(path, DetectKind::Unknown));
        }
        if !dir && ext.eq_ignore_ascii_case("rar") {
            // Do not start an external extractor just to display a directory.
            use std::io::Read;
            let mut header = [0; 7];
            std::fs::File::open(path).ok()?.read_exact(&mut header).ok()?;
            return (&header[..6] == b"Rar!\x1a\x07" && header[6] <= 1).then(|| candidate(path, DetectKind::Unknown));
        }
        kiln_manage::library::detect_in(path, scratch).ok().filter(recognised)
    }).flatten();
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
    std::fs::read_dir(dir).into_iter().flatten().flatten().take(kiln_manage::quick::MAX_IMPORT_ENTRIES).any(|e| {
        kiln_manage::mod_package::is_package(&e.path()) && e.file_type().is_ok_and(|t| t.is_file())
    })
}

fn folder_candidate(dir: &Path) -> bool {
    if has_manifest(dir) {
        return true;
    }
    std::fs::read_dir(dir).into_iter().flatten().flatten().take(kiln_manage::quick::MAX_IMPORT_ENTRIES).any(|e| {
        let p = e.path();
        (p.is_dir() && (has_manifest(&p) || has_package(&p)))
            || p.extension().is_some_and(|x| x.eq_ignore_ascii_case("dll"))
            || kiln_manage::mod_package::is_package(&p)
    })
}

fn file_candidate(path: &Path, size: u64) -> bool {
    if kiln_manage::mod_package::is_package(path) { return size <= MAX_ZIP; }
    let lower = path.to_string_lossy().to_lowercase();
    if lower.ends_with(".dll") {
        return size <= MAX_DLL;
    }
    if size <= MAX_DLL && kiln_manage::engines::detect_file(path).is_some() { return true; }
    size <= MAX_ZIP && [".zip", ".7z", ".rar"].iter().any(|ext| lower.ends_with(ext))
}

fn candidate(path: &Path, kind: DetectKind) -> Detected {
    Detected { kind, path: path.display().to_string(), id: None, version: None, name: None,
        reason: "Kiln will check the archive when you add it.".into(), items: vec![], engine: None, asi_omit: vec![], inventory: None }
}

fn zip_preview(path: &Path) -> Option<Detected> {
    let mut zip = zip::ZipArchive::new(std::fs::File::open(path).ok()?).ok()?;
    if zip.file_names().any(|n| n.is_ok_and(|n| n == "kiln-modpack.json")) {
        return Some(candidate(path, DetectKind::Modpack));
    }
    if zip.file_names().any(|n| n.is_ok_and(|n| n == "kiln.mod.json")) {
        let expanded = (0..zip.len()).try_fold(0u64, |n, i| n.checked_add(zip.by_index_data(i).ok()?.size()))?;
        if expanded > LARGE_PREVIEW_BYTES {
            return Some(candidate(path, DetectKind::Kiln));
        }
        let m = kiln_manage::mod_package::preview_zip_manifest(&mut zip).ok()?;
        return Some(Detected { id: Some(m.id), name: Some(m.name), version: Some(m.version), ..candidate(path, DetectKind::Kiln) });
    }
    // A release ZIP often has a generic name and one named package. Leave its bytes sealed until Add.
    let mut packages = zip.file_names().flatten().filter(|n| kiln_manage::mod_package::is_package(Path::new(n.as_ref())));
    if let Some(package) = packages.next() {
        let mut d = candidate(path, DetectKind::Unknown);
        if packages.next().is_none() {
            let file = package.rsplit(['/', '\\']).next()?;
            d.name = Path::new(file).file_stem().map(|s| s.to_string_lossy().into_owned());
        }
        return Some(d);
    }
    let likely = zip.file_names().filter_map(|n| n.ok()).any(|n| {
        let base = n.rsplit(['/', '\\']).next().unwrap_or(&n).to_lowercase();
        MANIFESTS.contains(&base.as_str()) || base.ends_with(".dll")
            || kiln_manage::engines::detect_file(Path::new(&base)).is_some()
    });
    likely.then(|| candidate(path, DetectKind::Unknown))
}

/// Kinds the Deck adds after full detection.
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
        Env { library: t.0.join("data/library"), home: t.0.join("home"), downloads: None, media: t.0.join("media"), user: Some("deck".into()) }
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
        let release = f.mods.iter().find(|m| m.file == "release.zip").unwrap();
        assert_eq!(release.detected.name.as_deref(), Some("night-sky-0.9.0"));
        assert_eq!(f.folders.iter().map(|x| x.name.as_str()).collect::<Vec<_>>(), vec!["Screenshots"]);
        assert_eq!(f.other, 3);
        assert!(!f.has_game);
        assert_eq!(f.places[0].kind, "downloads");
        // the cache answers the same the second time
        let again = browse(Some(&dl), &e).unwrap();
        assert_eq!(again.mods.len(), f.mods.len());
    }

    #[test]
    fn listing_an_archive_uses_names_without_inflating_the_payload() {
        let t = Tmp::new("listing");
        let e = env(&t);
        let dl = e.home.join("Downloads");
        std::fs::create_dir_all(&dl).unwrap();
        let src = t.0.join("src");
        kiln_mod(&src, "sky", "1.0.0");
        let zip = dl.join("sky.zip");
        zip_dir(&src, &zip);
        let mut b = std::fs::read(&zip).unwrap();
        let at = b.windows(2).position(|w| w == b"MZ").unwrap();
        b[at] ^= 1;
        std::fs::write(&zip, &b).unwrap();
        std::fs::write(dl.join("sky.kiln"), b).unwrap();
        assert!(kiln_manage::quick::validate_import_path(&zip).is_err());
        let f = browse(None, &e).unwrap();
        assert_eq!(f.mods.len(), 2);
        assert!(f.mods.iter().all(|m| m.detected.name.as_deref() == Some("sky mod")));
        assert!(file_candidate(&zip, 10 << 30));
        assert!(file_candidate(&dl.join("sky.kiln"), 10 << 30));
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
        let preview = detect_cached(&pkg, &pkg.metadata().unwrap(), false, &t.0).expect("valid large package");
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
    fn folder_holding_kiln_package_and_large_zip_preview_respect_import_limits() {
        assert_eq!(MAX_ZIP, 64 << 30);
        assert!(file_candidate(Path::new("large.kiln"), 10 << 30));
        assert!(!file_candidate(Path::new("huge.kiln"), MAX_ZIP + 1));
        assert!(file_candidate(Path::new("large.dll"), MAX_DLL));
        assert!(!file_candidate(Path::new("huge.dll"), MAX_DLL + 1));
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

        // Use the real browse preflight. A tiny ZIP still has the expansion floor.
        let preview = |p: &Path| detect_cached(p, &p.metadata().unwrap(), false, &e.library);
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
        let d = preview(&ok_1_2_gib).expect("1.2 GiB .kiln zip must preview");
        assert_eq!(d.name.as_deref(), Some("large-mod"));

        let over_ratio = make_patched_zip("over-ratio.zip", &[("a.kiln", 3u32 << 30), ("b.bin", 3u32 << 30)]);
        assert!(preview(&over_ratio).is_none(), "the declared sum exceeds the expansion allowance");

        let huge_dll = make_patched_zip("huge-dll.zip", &[("mod.dll", (512u32 << 20) + 1)]);
        assert!(preview(&huge_dll).is_none(), ">512 MiB loose DLL zip must not preview");

        let zip64 = t.0.join("zip64.zip");
        {
            let mut z = zip::ZipWriter::new(std::fs::File::create(&zip64).unwrap());
            z.set_raw_zip64_extensible_data_sector(Box::new([]));
            z.start_file("a.kiln", zip::write::SimpleFileOptions::default()).unwrap();
            z.write_all(b"x").unwrap();
            z.finish().unwrap();
        }
        assert!(preview(&zip64).is_some(), "ZIP64 can be previewed");
    }
}
