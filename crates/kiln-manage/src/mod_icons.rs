// SPDX-License-Identifier: MIT
//! Mod icons: which picture a mod shows in the launcher's list and Kiln's in-game menus. A mod's own icon when its
//! manifest names one that can be read, else the default emblem of its engine (Kiln's own art, one 256 x 256 sRGB PNG per
//! family in launcher/src/assets/mod-icons/; tools/mod-icons/make-emblems.py made them).
//!
//! The same rules as Kiln.Ui's ModIcons (managed/services/Kiln.Ui/ModIcons.cs); schema/fixtures/mod-icons/cases.json
//! holds the cases both are tested on (docs/kiln/modding/mod-icons.md is the spec for mod authors):
//! - **Every framework:** a [`CONVENTION`] file (`mod-icon.png`) at the root of the mod's folder (or archive) is its
//!   icon. No manifest needed: ShroudLink, native DLL mods, Greeneye, Shroudtopia, EMF, EML, XHL, ShroudForge, Kiln and
//!   any engine Kiln does not know yet. The name is no file any of those frameworks reads.
//! - On top of it, a manifest may name another file (it wins when it can be read):
//! - `kiln`: `kiln.mod.json` `"icon"` (manifest::parse_icon: a `.png` path in the mod folder).
//! - `shroudforge`, `eml`, `xhl`, `emf`, `shroudtopia`: their `mod.json` `"icon"` (ShroudForge's and EML's manifest have
//!   one: a file in the package root or under `assets/`); any path whose names follow Kiln's rule (no `..`, no hidden
//!   file, no root), whatever its extension: the file must be a PNG all the same.
//! - every other engine: none of its own.
//!
//! A named file counts when it is a regular file inside the mod folder (no link out of it), at most [`MAX_BYTES`], and
//! starts with a PNG header of at most [`MAX_EDGE`] px a side. Anything else shows the emblem: a mod never loses its row
//! or its loading for its icon. kiln lint checks the rest of the spec (256 x 256, sRGB, alpha: KL506).
//!
//! The launcher alone looks at one more file first: [`LAUNCHER_ICON`] (`launcher-icon.png`, kiln#345) at the root of the
//! mod's folder or package, art for the launcher's lists only, with the same checks; Kiln.Ui and the game never read it.
//! [`read_launcher`] reads it for a Library folder, [`read_package`] from a Library `.kiln` itself (never mirrored into its
//! wrapper, whose hash stays what every launcher stages) and [`read_found`] for a mod folder found in the game folder,
//! where no file or folder may be a link (the loaders follow none there: found::scan).
//!
//! One rule is the game's alone: Kiln.Ui also refuses a PNG whose IDAT data inflates past what a picture of its size can
//! hold (ModIcons.InflatesWithinSize), because the overlay decodes it with stb_image, whose zlib output grows as the data
//! asks. The launcher reads no pixels here: its WebView decodes into a buffer the header's size bounds.

use crate::jsonc::{self, Node};
use std::path::{Path, PathBuf};

/// The file name of a mod's icon in every framework: `mod-icon.png` at the root of the mod's folder.
pub const CONVENTION: &str = "mod-icon.png";
/// Optional launcher-only art at the root of a mod's folder or package (kiln#345): the launcher shows it before the mod's
/// own icon; Kiln's in-game Mods and Settings pages keep the shared one.
pub const LAUNCHER_ICON: &str = "launcher-icon.png";

/// The icon's side in px (DESIGN: a 256 x 256 sRGB PNG with straight alpha).
pub const SIZE: u32 = 256;
/// The square in the middle of the icon that holds its silhouette (21 px free on each side).
pub const SAFE: u32 = 214;
/// The largest icon file read, in bytes: a larger one shows the emblem.
pub const MAX_BYTES: u64 = 2 * 1024 * 1024;
/// The longest side read, in px: a larger icon shows the emblem.
pub const MAX_EDGE: u32 = 1024;

/// The default emblem families: one die per engine family, Other for every engine without its own.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum Emblem {
    Kiln,
    ShroudForge,
    Eml,
    Xhl,
    Other,
}

impl Emblem {
    /// Every family, in the order of the design's sheet.
    pub const ALL: [Emblem; 5] = [Emblem::Kiln, Emblem::ShroudForge, Emblem::Eml, Emblem::Xhl, Emblem::Other];

    /// The family's name: kiln, shroudforge, eml, xhl, other (its master is `default-<name>.png`).
    pub fn as_str(self) -> &'static str {
        match self {
            Emblem::Kiln => "kiln",
            Emblem::ShroudForge => "shroudforge",
            Emblem::Eml => "eml",
            Emblem::Xhl => "xhl",
            Emblem::Other => "other",
        }
    }

    /// The family of an engine kind (the launcher's ModKind, ModCatalog's engine): Kiln's own kinds (kiln, native,
    /// plugin) the Kiln flame, shroudforge, eml and xhl their own, every other engine the compass rose.
    pub fn of_kind(kind: &str) -> Emblem {
        match kind {
            "kiln" | "native" | "plugin" => Emblem::Kiln,
            "shroudforge" => Emblem::ShroudForge,
            "eml" => Emblem::Eml,
            "xhl" => Emblem::Xhl,
            _ => Emblem::Other,
        }
    }
}

/// What a PNG's header chunks say (the chunks before the first IDAT).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct PngHeader {
    pub width: u32,
    pub height: u32,
    pub depth: u8,
    /// IHDR colour type: 0 grey, 2 RGB, 3 palette, 4 grey + alpha, 6 RGBA.
    pub colour: u8,
    /// Tagged sRGB (an sRGB or iCCP chunk, or gAMA 1/2.2).
    pub srgb: bool,
    /// Tagged linear (gAMA 1.0).
    pub linear: bool,
    /// The pixels can be transparent: an alpha channel, or a tRNS chunk.
    pub alpha: bool,
}

const SIGNATURE: &[u8; 8] = b"\x89PNG\r\n\x1a\n";

/// The header of a PNG file's bytes (as many as there are; the chunks before IDAT are enough). None: not a PNG.
pub fn png_header(data: &[u8]) -> Option<PngHeader> {
    if data.len() < 33 || &data[..8] != SIGNATURE || &data[12..16] != b"IHDR" {
        return None;
    }
    let be = |at: usize| u32::from_be_bytes([data[at], data[at + 1], data[at + 2], data[at + 3]]);
    let mut h = PngHeader { width: be(16), height: be(20), depth: data[24], colour: data[25], srgb: false, linear: false, alpha: false };
    if h.width == 0 || h.height == 0 {
        return None;
    }
    h.alpha = matches!(h.colour, 4 | 6);
    let mut at = 8;
    while at + 12 <= data.len() {
        let len = be(at) as usize;
        let kind = &data[at + 4..at + 8];
        if kind == b"IDAT" || at + 12 + len > data.len() {
            break;
        }
        match kind {
            b"sRGB" | b"iCCP" => h.srgb = true,
            b"tRNS" => h.alpha = true,
            // gAMA is 1/gamma x 100000: 45455 is sRGB's, 100000 linear
            b"gAMA" if len == 4 => match be(at + 8) {
                40000..=50000 => h.srgb = true,
                90000..=110000 => h.linear = true,
                _ => {}
            },
            _ => {}
        }
        at += 12 + len;
    }
    Some(h)
}

/// What a mod's icon is: its own file, or none (show [`Emblem`]).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ModIcon {
    pub emblem: Emblem,
    /// The icon the mod's manifest names, when it names one (not checked: [`read`] does).
    pub declared: Option<PathBuf>,
    /// The files that may be the icon, in order: the declared one, then [`CONVENTION`] (not checked).
    pub candidates: Vec<PathBuf>,
}

/// The icon path a mod's manifest names, relative to its folder: `kiln.mod.json` for `kind` kiln, `mod.json` for the
/// engines whose manifests have one; None when it names none or a path that breaks the rules.
pub fn declared_path(kind: &str, folder: &Path) -> Option<String> {
    let (file, own) = match kind {
        "kiln" => (crate::manifest::KILN_MANIFEST, true),
        "shroudforge" | "eml" | "xhl" | "emf" | "shroudtopia" => ("mod.json", false),
        _ => return None,
    };
    let bytes = std::fs::read(folder.join(file)).ok()?;
    let (_, root) = jsonc::parse_tree_bytes(&bytes).ok()?;
    declared_in(&root, own)
}

/// [`declared_path`] over a parsed manifest: Kiln's rule for `kiln.mod.json` (`own`), the relaxed one (no extension
/// needed) for another engine's `mod.json`.
pub fn declared_in(root: &Node, own: bool) -> Option<String> {
    if own {
        return crate::manifest::parse_icon(root).0;
    }
    let path = root.get("icon")?.as_str()?;
    let names_ok = path.encode_utf16().count() <= crate::manifest::MAX_ICON_PATH
        && path.split('/').all(|n| {
            n.as_bytes().first().is_some_and(|c| c.is_ascii_alphanumeric() || matches!(c, b'_' | b'-'))
                && n.bytes().all(|c| c.is_ascii_alphanumeric() || matches!(c, b'.' | b'_' | b'-'))
        });
    names_ok.then(|| path.to_string())
}

/// The icon of the mod of engine `kind` in `folder` (`folder` may be a file for engines whose mod is one DLL: then it
/// has no icon of its own).
pub fn resolve(kind: &str, folder: &Path) -> ModIcon {
    let dir = folder.is_dir();
    let declared = if dir { declared_path(kind, folder).map(|p| folder.join(p)) } else { None };
    let mut candidates: Vec<PathBuf> = declared.iter().cloned().collect();
    if dir {
        candidates.push(folder.join(CONVENTION));
    }
    ModIcon { emblem: Emblem::of_kind(kind), declared, candidates }
}

/// The mod's own icon when one can be shown: the first of [`ModIcon::candidates`] that is a lexically folder-relative regular file
/// (folder deployment links followed), at most [`MAX_BYTES`], a PNG of at most [`MAX_EDGE`] px a side. -> (that file, its bytes).
/// None: show the emblem.
pub fn read_file(kind: &str, folder: &Path) -> Option<(PathBuf, Vec<u8>)> {
    resolve(kind, folder).candidates.into_iter().find_map(|f| readable(&f).map(|b| (f, b)))
}

/// The bytes of [`read_file`].
pub fn read(kind: &str, folder: &Path) -> Option<Vec<u8>> {
    read_file(kind, folder).map(|(_, b)| b)
}

/// The launcher's picture of a Library folder: its [`LAUNCHER_ICON`] when it can be shown, else [`read`]'s icon. The same
/// size and PNG checks as the shared icon.
pub fn read_launcher(kind: &str, folder: &Path) -> Option<Vec<u8>> {
    readable(&folder.join(LAUNCHER_ICON)).or_else(|| read(kind, folder))
}

/// [`read_launcher`] for a mod folder found in the game folder (found::launcher_icons): the folder and each file it
/// reads must not be links, as [`read_package_mirror`] asks of a Library wrapper (the game's loaders follow no links
/// there, found::scan).
pub fn read_found(kind: &str, folder: &Path) -> Option<Vec<u8>> {
    let plain = |file: &Path| crate::engine_mods::refuse_symlink_path(folder, file).is_ok();
    if !plain(folder) { return None; }
    std::iter::once(folder.join(LAUNCHER_ICON)).chain(resolve(kind, folder).candidates)
        .filter(|file| plain(file)).find_map(|file| readable(&file))
}

/// The launcher's picture of a Library `.kiln` (its wrapper `folder`, the package file `package` in it): the package's own
/// [`LAUNCHER_ICON`] read straight from the ZIP (bounded by [`MAX_BYTES`]), else [`read_package_mirror`]'s icon.
pub(crate) fn read_package(folder: &Path, package: Option<&str>) -> Option<Vec<u8>> {
    let plain = |file: &Path| crate::engine_mods::refuse_symlink_path(folder, file).is_ok();
    package.filter(|_| plain(folder)).map(|name| folder.join(name)).filter(|file| plain(file) && file.is_file())
        .and_then(|file| crate::mod_package::small_entry(&file, LAUNCHER_ICON, MAX_BYTES)).and_then(checked)
        .or_else(|| read_package_mirror(folder))
}

// Package metadata lives beside the ZIP in a Library wrapper. Its manifest and display copies are not a folder mod.
pub(crate) fn read_package_mirror(folder: &Path) -> Option<Vec<u8>> {
    let plain = |file: &Path| crate::engine_mods::refuse_symlink_path(folder, file).is_ok();
    if !plain(folder) { return None; }
    let declared = plain(&folder.join(crate::manifest::KILN_MANIFEST)).then(|| declared_path("kiln", folder)).flatten();
    declared.as_deref().into_iter().chain([CONVENTION]).map(|name| folder.join(name))
        .filter(|file| plain(file)).find_map(|file| readable(&file))
}

fn readable(file: &Path) -> Option<Vec<u8>> {
    use std::io::Read;
    if !file.is_file() { return None; }
    let input = std::fs::File::open(file).ok()?;
    let meta = input.metadata().ok()?;
    if !meta.is_file() || meta.len() > MAX_BYTES {
        return None;
    }
    let mut data = Vec::new();
    input.take(MAX_BYTES + 1).read_to_end(&mut data).ok()?;
    checked(data)
}

/// Bytes an icon may be: at most [`MAX_BYTES`], a PNG of at most [`MAX_EDGE`] px a side.
fn checked(data: Vec<u8>) -> Option<Vec<u8>> {
    if data.len() as u64 > MAX_BYTES { return None; }
    let h = png_header(&data)?;
    (h.width <= MAX_EDGE && h.height <= MAX_EDGE).then_some(data)
}

/// What a mod icon's header says against the spec (256 x 256, sRGB, straight alpha), one line per finding; empty when
/// it meets it. kiln lint reports them (KL506).
pub fn spec_findings(h: &PngHeader) -> Vec<String> {
    let mut out = Vec::new();
    if h.width > MAX_EDGE || h.height > MAX_EDGE {
        out.push(format!("it is {} x {} px: Kiln shows the default emblem for an icon over {MAX_EDGE} px a side; make it {SIZE} x {SIZE}", h.width, h.height));
    } else if h.width != h.height {
        out.push(format!("it is {} x {} px, not square: Kiln fits it into a square slot; make it {SIZE} x {SIZE}", h.width, h.height));
    } else if h.width != SIZE {
        out.push(format!("it is {} x {} px: make it {SIZE} x {SIZE} (lists draw it at 56 units, the detail larger)", h.width, h.height));
    }
    if h.linear {
        out.push("it is tagged linear (gAMA 1.0): Kiln draws icons as sRGB, so it will look too dark; save it as sRGB".into());
    }
    if !h.alpha {
        out.push("it has no alpha: the slot behind it is hidden by its square edges; keep its background transparent".into());
    }
    if h.depth == 16 {
        out.push("it has 16 bits a channel: save it with 8 (the menus draw 8)".into());
    }
    out
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;

    /// A PNG header of `w` x `h` px, colour type `colour`, with `chunks` before IDAT.
    pub fn header(w: u32, h: u32, colour: u8, chunks: &[(&[u8; 4], &[u8])]) -> Vec<u8> {
        let mut v = SIGNATURE.to_vec();
        let mut chunk = |kind: &[u8; 4], body: &[u8]| {
            v.extend_from_slice(&(body.len() as u32).to_be_bytes());
            v.extend_from_slice(kind);
            v.extend_from_slice(body);
            v.extend_from_slice(&[0; 4]); // the CRC is not read
        };
        let mut ihdr = w.to_be_bytes().to_vec();
        ihdr.extend_from_slice(&h.to_be_bytes());
        ihdr.extend_from_slice(&[8, colour, 0, 0, 0]);
        chunk(b"IHDR", &ihdr);
        for (k, b) in chunks {
            chunk(k, b);
        }
        chunk(b"IDAT", &[]);
        v
    }

    #[test]
    fn families_follow_the_engine() {
        for (kind, e) in [("kiln", "kiln"), ("native", "kiln"), ("plugin", "kiln"), ("shroudforge", "shroudforge"), ("eml", "eml"), ("xhl", "xhl"),
            ("emf", "other"), ("shroudtopia", "other"), ("chain", "other"), ("set", "other"), ("", "other"), ("Kiln", "other")] {
            assert_eq!(Emblem::of_kind(kind).as_str(), e, "{kind}");
        }
    }

    #[test]
    fn every_emblem_master_is_a_256_srgb_png_with_alpha() {
        let dir = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../launcher/src/assets/mod-icons");
        for e in Emblem::ALL {
            let data = std::fs::read(dir.join(format!("default-{}.png", e.as_str()))).unwrap();
            let h = png_header(&data).unwrap();
            assert_eq!((h.width, h.height, h.depth, h.colour, h.srgb), (SIZE, SIZE, 8, 6, true), "{}", e.as_str());
            assert!(spec_findings(&h).is_empty(), "{}", e.as_str());
            assert!(data.len() as u64 <= MAX_BYTES);
        }
    }

    #[test]
    fn header_reads_size_colour_and_tags() {
        let h = png_header(&header(256, 256, 6, &[(b"sRGB", &[0])])).unwrap();
        assert_eq!((h.width, h.height, h.colour, h.srgb, h.linear, h.alpha), (256, 256, 6, true, false, true));
        let h = png_header(&header(64, 32, 2, &[(b"gAMA", &100000u32.to_be_bytes()), (b"tRNS", &[0, 0, 0, 0, 0, 0])])).unwrap();
        assert_eq!((h.width, h.height, h.linear, h.alpha, h.srgb), (64, 32, true, true, false));
        assert!(png_header(b"GIF89a....").is_none());
        assert!(png_header(&header(0, 256, 6, &[])).is_none());
    }

    #[test]
    fn spec_findings_name_each_problem() {
        let ok = png_header(&header(256, 256, 6, &[(b"sRGB", &[0])])).unwrap();
        assert!(spec_findings(&ok).is_empty());
        let f = spec_findings(&png_header(&header(128, 64, 2, &[(b"gAMA", &100000u32.to_be_bytes())])).unwrap());
        assert_eq!(f.len(), 3, "{f:?}");
        assert!(f[0].contains("not square") && f[1].contains("linear") && f[2].contains("no alpha"), "{f:?}");
        assert!(spec_findings(&png_header(&header(2048, 2048, 6, &[])).unwrap())[0].contains("default emblem"));
        assert!(spec_findings(&png_header(&header(512, 512, 6, &[])).unwrap())[0].contains("make it 256 x 256"));
    }

    /// Writes a fixture's `files` into `dir` (see schema/fixtures/mod-icons/cases.json, "about").
    pub(crate) fn write_files(dir: &Path, files: &serde_json::Map<String, serde_json::Value>) {
        for (name, v) in files {
            let p = dir.join(name);
            std::fs::create_dir_all(p.parent().unwrap()).unwrap();
            let v = v.as_str().unwrap();
            let bytes = if let Some(spec) = v.strip_prefix("png ") {
                let mut parts = spec.split(' ');
                let (w, h) = parts.next().unwrap().split_once('x').unwrap();
                let mut b = header(w.parse().unwrap(), h.parse().unwrap(), 6, &[(b"sRGB", &[0])]);
                if parts.next() == Some("pad") {
                    b.resize(parts.next().unwrap().parse().unwrap(), 0);
                }
                b
            } else {
                v.strip_prefix("text ").unwrap_or(v).as_bytes().to_vec()
            };
            std::fs::write(p, bytes).unwrap();
        }
    }

    #[test]
    fn fixture_cases() {
        let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../schema/fixtures/mod-icons");
        let doc: serde_json::Value = serde_json::from_str(&std::fs::read_to_string(root.join("cases.json")).unwrap()).unwrap();
        let base = std::env::temp_dir().join(format!("km-mod-icons-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);
        let cases = doc["cases"].as_array().unwrap();
        assert!(cases.len() >= 20);
        for (i, c) in cases.iter().enumerate() {
            let name = c["name"].as_str().unwrap();
            let dir = base.join(i.to_string());
            std::fs::create_dir_all(&dir).unwrap();
            write_files(&dir, c["files"].as_object().unwrap());
            let kind = c["engine"].as_str().unwrap();
            let icon = resolve(kind, &dir);
            let want = &c["expect"];
            assert_eq!(icon.emblem.as_str(), want["emblem"], "{name}");
            assert_eq!(icon.declared.as_ref().map(|p| p.strip_prefix(&dir).unwrap().to_string_lossy().replace('\\', "/")), want["declared"].as_str().map(str::to_string), "{name}");
            let shown = read_file(kind, &dir).map(|(p, _)| p.strip_prefix(&dir).unwrap().to_string_lossy().replace('\\', "/"));
            assert_eq!(shown, want["shown"].as_str().map(str::to_string), "{name}");
        }
        let _ = std::fs::remove_dir_all(&base);
    }

    #[cfg(unix)]
    #[test]
    fn a_folder_mod_can_link_its_icon_from_outside() {
        let base = std::env::temp_dir().join(format!("km-mod-icons-link-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);
        let (outside, dir) = (base.join("outside.png"), base.join("mod"));
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(&outside, header(256, 256, 6, &[])).unwrap();
        std::fs::write(dir.join("kiln.mod.json"), r#"{"id":"m","version":"1.0.0","apiVersion":"0.2","icon":"icon.png"}"#).unwrap();
        std::os::unix::fs::symlink(&outside, dir.join("icon.png")).unwrap();
        assert!(read("kiln", &dir).is_some());
        // a link that stays inside the folder is fine
        std::fs::write(dir.join("real.png"), header(256, 256, 6, &[])).unwrap();
        std::fs::remove_file(dir.join("icon.png")).unwrap();
        std::os::unix::fs::symlink(dir.join("real.png"), dir.join("icon.png")).unwrap();
        assert!(read("kiln", &dir).is_some());
        let _ = std::fs::remove_dir_all(&base);
    }

    #[cfg(unix)]
    #[test]
    fn a_found_mod_folder_shows_no_linked_art() {
        let base = std::env::temp_dir().join(format!("km-mod-icons-found-link-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);
        let (outside, dir) = (base.join("outside.png"), base.join("mod"));
        std::fs::create_dir_all(&dir).unwrap();
        let (art, shared) = (header(128, 128, 6, &[]), header(256, 256, 6, &[]));
        std::fs::write(&outside, &art).unwrap();
        std::fs::write(dir.join(CONVENTION), &shared).unwrap();
        // a linked launcher-icon.png is passed over for the plain mod-icon.png; a Library folder still follows it
        std::os::unix::fs::symlink(&outside, dir.join(LAUNCHER_ICON)).unwrap();
        assert_eq!(read_found("greeneye", &dir), Some(shared.clone()));
        assert_eq!(read_launcher("greeneye", &dir), Some(art.clone()));
        // a linked mod-icon.png too: nothing to show
        std::fs::remove_file(dir.join(CONVENTION)).unwrap();
        std::os::unix::fs::symlink(&outside, dir.join(CONVENTION)).unwrap();
        assert_eq!(read_found("greeneye", &dir), None);
        // plain files in a linked mod folder: nothing either
        std::fs::remove_file(dir.join(LAUNCHER_ICON)).unwrap();
        std::fs::remove_file(dir.join(CONVENTION)).unwrap();
        std::fs::write(dir.join(LAUNCHER_ICON), &art).unwrap();
        assert_eq!(read_found("greeneye", &dir), Some(art.clone()));
        let linked = base.join("linked");
        std::os::unix::fs::symlink(&dir, &linked).unwrap();
        assert_eq!(read_found("greeneye", &linked), None);
        let _ = std::fs::remove_dir_all(&base);
    }

    #[cfg(unix)]
    #[test]
    fn a_found_mod_folder_reads_no_icon_through_a_linked_subfolder() {
        let base = std::env::temp_dir().join(format!("km-mod-icons-found-subfolder-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);
        let (outside, dir) = (base.join("outside"), base.join("mod"));
        std::fs::create_dir_all(&outside).unwrap();
        std::fs::create_dir_all(&dir).unwrap();
        let (art, shared) = (header(128, 128, 6, &[]), header(256, 256, 6, &[]));
        std::fs::write(outside.join("icon.png"), &art).unwrap();
        std::fs::write(dir.join("kiln.mod.json"), r#"{"id":"m","version":"1.0.0","apiVersion":"0.2","icon":"assets/icon.png"}"#).unwrap();
        std::fs::write(dir.join(CONVENTION), &shared).unwrap();
        // the manifest's icon through a linked assets/ folder is passed over for the plain mod-icon.png (every part of the
        // path below the mod folder is looked at); a Library folder still follows it
        std::os::unix::fs::symlink(&outside, dir.join("assets")).unwrap();
        assert_eq!(read_found("kiln", &dir), Some(shared.clone()));
        assert_eq!(read_launcher("kiln", &dir), Some(art.clone()));
        // the same file in a real assets/ folder is the icon
        std::fs::remove_file(dir.join("assets")).unwrap();
        std::fs::create_dir_all(dir.join("assets")).unwrap();
        std::fs::write(dir.join("assets/icon.png"), &art).unwrap();
        assert_eq!(read_found("kiln", &dir), Some(art));
        let _ = std::fs::remove_dir_all(&base);
    }

    #[cfg(feature = "zip")]
    #[test]
    fn a_package_launcher_icon_that_cannot_be_shown_falls_back_to_the_wrapper_icon() {
        enum Art<'a> { File(&'a [u8]), Folder, Link }
        // the wrapper's p.kiln with `art` as its root launcher-icon.png (None: no such entry) -> what the launcher shows
        fn shown(dir: &std::path::Path, art: Option<Art<'_>>) -> Option<Vec<u8>> {
            use std::io::Write;
            let options = zip::write::SimpleFileOptions::default();
            let mut z = zip::ZipWriter::new(std::fs::File::create(dir.join("p.kiln")).unwrap());
            z.start_file(crate::manifest::KILN_MANIFEST, options).unwrap();
            z.write_all(br#"{"id":"p","version":"1.0.0","apiVersion":"0.2"}"#).unwrap();
            match art {
                Some(Art::File(bytes)) => {
                    z.start_file(LAUNCHER_ICON, options).unwrap();
                    z.write_all(bytes).unwrap();
                }
                Some(Art::Folder) => z.add_directory(LAUNCHER_ICON, options).unwrap(),
                Some(Art::Link) => z.add_symlink(LAUNCHER_ICON, "../outside.png", options).unwrap(),
                None => {}
            }
            z.finish().unwrap();
            read_package(dir, Some("p.kiln"))
        }
        let dir = std::env::temp_dir().join(format!("km-mod-icons-package-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let (art, shared) = (header(128, 128, 6, &[]), header(256, 256, 6, &[]));
        std::fs::write(dir.join(CONVENTION), &shared).unwrap();
        assert_eq!(shown(&dir, Some(Art::File(&art))), Some(art.clone()));
        assert_eq!(shown(&dir, None), Some(shared.clone()));
        // art the launcher cannot show (not a PNG, too large a side, over MAX_BYTES, a folder, a link) leaves the wrapper's
        // own icon: never an error, never no icon
        let mut big = art.clone();
        big.resize(MAX_BYTES as usize + 1, 0);
        for bad in [b"bad".to_vec(), header(MAX_EDGE + 1, 64, 6, &[]), big] {
            assert_eq!(shown(&dir, Some(Art::File(&bad))), Some(shared.clone()), "{} bytes", bad.len());
        }
        assert_eq!(shown(&dir, Some(Art::Folder)), Some(shared.clone()));
        assert_eq!(shown(&dir, Some(Art::Link)), Some(shared.clone()));
        // no package, a missing one, or one that is not a ZIP: the wrapper's icon too
        assert_eq!(read_package(&dir, None), Some(shared.clone()));
        assert_eq!(read_package(&dir, Some("missing.kiln")), Some(shared.clone()));
        std::fs::write(dir.join("p.kiln"), b"not a zip").unwrap();
        assert_eq!(read_package(&dir, Some("p.kiln")), Some(shared));
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn foreign_manifests_take_any_safe_name() {
        for (json, want) in [
            (r#"{"icon": "icon.png"}"#, Some("icon.png")),
            (r#"{"icon": "assets/x/y"}"#, Some("assets/x/y")),
            (r#"{"icon": "assets/../x.png"}"#, None),
            (r#"{"icon": "../x.png"}"#, None),
            (r#"{"icon": ".hidden"}"#, None),
            (r#"{"icon": null}"#, None),
            (r#"{"icon": 1}"#, None),
            (r#"{}"#, None),
        ] {
            let root = jsonc::parse_tree(json).unwrap();
            assert_eq!(declared_in(&root, false).as_deref(), want, "{json}");
        }
        // kiln.mod.json takes the manifest's own rule (a .png)
        assert_eq!(declared_in(&jsonc::parse_tree(r#"{"icon": "assets/x/y"}"#).unwrap(), true), None);
    }
}
