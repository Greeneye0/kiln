//! The `kiln-asset` protocol: serves local game assets. They are game files: never bundled, never
//! committed. URL `kiln-asset://localhost/<prefix>/<rel>` (Windows: `http://kiln-asset.localhost/<prefix>/<rel>`).
//! - `editor/`: the save editor's fonts, icons, UI textures. Roots: `$KILN_EDITOR_ASSETS`, `<data>/editor-assets/`,
//!   debug builds `launcher/assets-local/editor/` (tools/launcher/fetch-editor-assets.sh).
//! - `admin/`: the admin map and catalogs (`map/…`, `data/…`). Roots: `$KILN_ADMIN_ASSETS`,
//!   `<data>/admin-assets/`, debug builds `launcher/assets-local/`.
//! - `character/`: the 3D character preview's art (`index.json`, `geo/…`, `tex/…`, `grad/…`; FORMAT:
//!   docs/kiln/launcher/character-art.md). Roots: `$KILN_CHARACTER_ASSETS`, `<data>/character-assets/`, debug builds
//!   `launcher/assets-local/character/`.
//! `app_assets_import` fills the `<data>` folders: the editor's art extracted from the user's own client
//! (kiln_manage::gameart; docs/kiln/launcher/gameart.md) or copied from local checkouts; never downloaded. A missing
//! file answers 404. `KILN_ASSETS_NO_DEV=1` drops the debug-build roots (tests of the missing-art path).
//! Note: WebKitGTK does not load custom-scheme images into a page served from http://localhost (`tauri dev`), so dev
//! builds should read assets from the vite dev server (`/assets-local/…`); fetch() works either way.
//! WebKitGTK also plays no media from a custom scheme (GStreamer "FormatError", with or without Range answers), so the
//! editor fetch()es its voice clips and plays them from object URLs (src/editor/kiln/Appearance.jsx useVoice).

use std::borrow::Cow;
use std::path::{Component, Path, PathBuf};
use tauri::http::Response;

/// Folders that may hold `<prefix>` assets, in lookup order.
pub fn roots(prefix: &str) -> Vec<PathBuf> {
    let (env, data, dev) = match prefix {
        "editor" => ("KILN_EDITOR_ASSETS", "editor-assets", "../../assets-local/editor"),
        "admin" => ("KILN_ADMIN_ASSETS", "admin-assets", "../../assets-local"),
        "character" => ("KILN_CHARACTER_ASSETS", "character-assets", "../../assets-local/character"),
        _ => return Vec::new(),
    };
    let mut v = Vec::new();
    if let Some(d) = std::env::var_os(env).filter(|d| !d.is_empty()) {
        v.push(PathBuf::from(d));
    }
    if let Ok(d) = crate::state::dirs() {
        v.push(d.root.join(data));
    }
    if cfg!(debug_assertions) && std::env::var_os("KILN_ASSETS_NO_DEV").is_none_or(|x| x.is_empty()) {
        v.push(Path::new(env!("CARGO_MANIFEST_DIR")).join(dev));
    }
    v
}

fn mime(path: &str) -> &'static str {
    match path.rsplit('.').next().unwrap_or("").to_ascii_lowercase().as_str() {
        "webp" => "image/webp",
        "png" => "image/png",
        "otf" => "font/otf",
        "ttf" => "font/ttf",
        "woff2" => "font/woff2",
        "json" => "application/json",
        // the character creator's voice clips (gameart looks/voice/): WebKit plays audio only with its type
        "wav" => "audio/wav",
        // the character preview's textures (KTX2 container, BCn levels) and geometry
        "ktx2" => "image/ktx2",
        "bin" => "application/octet-stream",
        _ => "application/octet-stream",
    }
}

fn decode(s: &str) -> String {
    let b = s.as_bytes();
    let mut out = Vec::with_capacity(b.len());
    let mut i = 0;
    while i < b.len() {
        if b[i] == b'%' && i + 2 < b.len() {
            if let Ok(v) = u8::from_str_radix(&s[i + 1..i + 3], 16) {
                out.push(v);
                i += 3;
                continue;
            }
        }
        out.push(b[i]);
        i += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}

/// The file for a URL path (`/editor/ui/x.webp`, `/admin/map/tiles/3/1_2.webp`), or None (unknown prefix, `..`,
/// missing).
pub fn resolve(url_path: &str) -> Option<PathBuf> {
    let rel = decode(url_path.trim_start_matches('/'));
    let (prefix, rel) = rel.split_once('/')?;
    let rel = Path::new(rel);
    if rel.as_os_str().is_empty() || rel.components().any(|c| !matches!(c, Component::Normal(_))) {
        return None;
    }
    roots(prefix).into_iter().map(|r| r.join(rel)).find(|p| p.is_file())
}

pub fn serve(url_path: &str) -> Response<Cow<'static, [u8]>> {
    let not_found = || Response::builder().status(404).body(Cow::Borrowed(&[][..])).unwrap();
    match resolve(url_path).and_then(|p| std::fs::read(&p).ok().map(|b| (p, b))) {
        Some((p, bytes)) => Response::builder()
            .header("Content-Type", mime(&p.to_string_lossy()))
            .header("Access-Control-Allow-Origin", "*")
            .header("Cache-Control", "max-age=3600")
            .body(Cow::Owned(bytes))
            .unwrap_or_else(|_| not_found()),
        None => not_found(),
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn refuses_traversal_and_other_prefixes() {
        assert!(super::resolve("/editor/../Cargo.toml").is_none());
        assert!(super::resolve("/editor/%2e%2e/Cargo.toml").is_none());
        assert!(super::resolve("/other/x.webp").is_none());
        assert!(super::resolve("/admin/").is_none());
        assert!(super::resolve("/admin/../../x").is_none());
        assert_eq!(super::decode("a%20b"), "a b");
    }

    #[test]
    fn types_the_editor_art_it_serves() {
        // WebKit plays the character creator's voice clips (gameart looks/voice/) only with an audio type
        assert_eq!(super::mime("/editor/looks/voice/28c5c26c.wav"), "audio/wav");
        assert_eq!(super::mime("/editor/looks/voice/28C5C26C.WAV"), "audio/wav");
        assert_eq!(super::mime("/editor/looks/preset/8dda1c5c.webp"), "image/webp");
        assert_eq!(super::mime("/editor/names/names.json"), "application/json");
        assert_eq!(super::mime("/editor/x"), "application/octet-stream");
        assert_eq!(super::mime("/character/tex/100a200a.ktx2"), "image/ktx2");
        assert_eq!(super::mime("/character/geo/1a2b3c4d.bin"), "application/octet-stream");
    }

    #[test]
    fn serves_the_character_art_from_its_own_roots() {
        let d = std::env::temp_dir().join(format!("kiln-asset-character-{}", std::process::id()));
        std::fs::create_dir_all(d.join("geo")).unwrap();
        std::fs::write(d.join("geo/1a2b3c4d.bin"), b"g").unwrap();
        // SAFETY: this test alone sets this variable
        unsafe { std::env::set_var("KILN_CHARACTER_ASSETS", &d) };
        assert_eq!(super::roots("character").first(), Some(&d));
        assert_eq!(super::resolve("/character/geo/1a2b3c4d.bin"), Some(d.join("geo/1a2b3c4d.bin")));
        assert!(super::resolve("/character/../geo/1a2b3c4d.bin").is_none());
        assert!(super::resolve("/editor/geo/1a2b3c4d.bin").is_none_or(|p| !p.starts_with(&d)), "another prefix never reads it");
        unsafe { std::env::remove_var("KILN_CHARACTER_ASSETS") };
        let _ = std::fs::remove_dir_all(&d);
    }
}
