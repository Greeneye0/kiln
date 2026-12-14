//! game::graphics_step_aside: the tools in a game folder next to which Kiln's graphics tools (kiln.json "graphics")
//! step aside, each kind, names in any case, the game's own nvngx_dlss.dll, and the order. Temp folders and fake DLLs.

use kiln_manage::game::{graphics_step_aside, graphics_step_aside_with, GraphicsStepAside, KnownUpscalerFile};
use kiln_manage::pe::build_test_dll;
use std::path::{Path, PathBuf};

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}
fn tmp(tag: &str) -> Tmp {
    let p = std::env::temp_dir().join(format!("km-gfx-aside-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p)
}
fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(&p, data).unwrap();
}
fn aside(kind: &str, file: &str, frame_cap: bool) -> GraphicsStepAside {
    // the tools that take the frame cap take Kiln's upscaler swap too (kiln.ui's kAsideUpscale)
    GraphicsStepAside { kind: kind.into(), file: file.into(), frame_cap, upscaler: frame_cap }
}

#[test]
fn an_empty_folder_and_the_games_own_files_give_nothing() {
    let t = tmp("empty");
    assert!(graphics_step_aside(&t.0).is_empty());
    assert!(graphics_step_aside(&t.0.join("missing")).is_empty(), "a folder that is not there");
    // the game ships nvngx_dlss.dll; OptiScaler.ini alone is a leftover; a folder named like a file is not one
    put(&t.0, "nvngx_dlss.dll", b"x");
    put(&t.0, "OptiScaler.ini", b"[Menu]\n");
    std::fs::create_dir_all(t.0.join("nvngx.dll")).unwrap();
    put(&t.0, "Streamline/other.dll", b"x");
    assert!(graphics_step_aside(&t.0).is_empty());
}

#[test]
fn optiscaler_by_its_contents() {
    let t = tmp("optiscaler");
    put(&t.0, "dxgi.dll", &build_test_dll(&["CreateDXGIFactory"], b"ReShade 6.3"));
    assert!(graphics_step_aside(&t.0).is_empty(), "ReShade's dxgi.dll is not OptiScaler");
    put(&t.0, "dxgi.dll", &build_test_dll(&["CreateDXGIFactory"], b"OptiScaler.ini"));
    assert_eq!(graphics_step_aside(&t.0), [aside("optiscaler", "dxgi.dll", true)]);
}

#[test]
fn streamline_in_the_folder_or_its_streamline_folder() {
    let t = tmp("streamline");
    put(&t.0, "streamline/SL.Interposer.DLL", b"x");
    assert_eq!(graphics_step_aside(&t.0), [aside("streamline", "streamline/SL.Interposer.DLL", true)]);
    put(&t.0, "sl.interposer.dll", b"x");
    assert_eq!(graphics_step_aside(&t.0), [aside("streamline", "sl.interposer.dll", true)], "the game folder's first");
}

#[test]
fn vkfg_dlsstweaks_and_nvngx_in_any_case() {
    let t = tmp("cases");
    put(&t.0, "enshroudedvkfg.INI", b"");
    assert_eq!(graphics_step_aside(&t.0), [aside("vkfg", "enshroudedvkfg.INI", true)]);
    std::fs::remove_file(t.0.join("enshroudedvkfg.INI")).unwrap();
    put(&t.0, "DLSSTweaks.ini", b"");
    assert_eq!(graphics_step_aside(&t.0), [aside("dlsstweaks", "DLSSTweaks.ini", false)]);
    std::fs::remove_file(t.0.join("DLSSTweaks.ini")).unwrap();
    put(&t.0, "_NVNGX.dll", b"x");
    put(&t.0, "nvngx_dlss.dll", b"x");
    assert_eq!(graphics_step_aside(&t.0), [aside("nvngx", "_NVNGX.dll", false)]);
    put(&t.0, "NvNgx.Dll", b"x");
    assert_eq!(graphics_step_aside(&t.0), [aside("nvngx", "NvNgx.Dll", false)], "one entry, nvngx.dll first");
}

#[test]
fn every_kind_in_order_and_as_json() {
    let t = tmp("all");
    put(&t.0, "nvngx.dll", b"x");
    put(&t.0, "dlsstweaks.ini", b"");
    put(&t.0, "EnshroudedVKFG.ini", b"");
    put(&t.0, "Streamline/sl.interposer.dll", b"x");
    put(&t.0, "OptiScaler.asi", &build_test_dll(&["x"], b"OptiScaler.log"));
    let all = graphics_step_aside(&t.0);
    assert_eq!(
        all,
        [
            aside("optiscaler", "OptiScaler.asi", true),
            aside("streamline", "Streamline/sl.interposer.dll", true),
            aside("vkfg", "EnshroudedVKFG.ini", true),
            aside("dlsstweaks", "dlsstweaks.ini", false),
            aside("nvngx", "nvngx.dll", false),
        ]
    );
    let json = serde_json::to_value(&all[0]).unwrap();
    assert_eq!(json, serde_json::json!({ "kind": "optiscaler", "file": "OptiScaler.asi", "frameCap": true, "upscaler": true }));
    // a status from before dev.29.18 (no "upscaler") still reads
    let old: GraphicsStepAside = serde_json::from_value(serde_json::json!({ "kind": "nvngx", "file": "nvngx.dll", "frameCap": false })).unwrap();
    assert!(!old.upscaler);
}

#[test]
fn another_tools_upscaler_dlls_next_to_the_game_take_kilns_upscaler_swap() {
    let t = tmp("upscaler");
    // Kiln's own copies live in kiln/vendor/: not another tool's
    put(&t.0, "kiln/vendor/amd/2.4.0/amd_fidelityfx_loader_vk.dll", b"x");
    put(&t.0, "kiln/vendor/intel/3.0.2/libxess.dll", b"x");
    assert!(graphics_step_aside(&t.0).is_empty());
    put(&t.0, "libxess_fg.dll", b"x");
    let up = GraphicsStepAside { kind: "upscaler".into(), file: "libxess_fg.dll".into(), frame_cap: false, upscaler: true };
    assert_eq!(graphics_step_aside(&t.0), [up.clone()]);
    // one entry, the list's first found; after the others
    put(&t.0, "amd_fidelityfx_vk.dll", b"x");
    put(&t.0, "dlsstweaks.ini", b"");
    let all = graphics_step_aside(&t.0);
    assert_eq!(all, [aside("dlsstweaks", "dlsstweaks.ini", false),
        GraphicsStepAside { file: "amd_fidelityfx_vk.dll".into(), ..up }]);
}

/// (0.2.0-dev.33.1) The game ships Intel's libxess.dll itself since its 2026-12-01 patch: Kiln's upscaler does not step aside
/// for the game's copy (known by size and SHA-256), nor for an unknown one alone (a game update of XeSS); next to another
/// tool's upscaler file it does, and names an unknown libxess.dll as before.
#[test]
fn the_games_own_libxess_is_no_other_tools() {
    let t = tmp("game-xess");
    let game_copy: &[u8] = b"the game's libxess.dll";
    let sha = kiln_manage::hash::sha256_hex(game_copy);
    let sha: &'static str = Box::leak(sha.into_boxed_str());
    let known = [KnownUpscalerFile { name: "libxess.dll", size: game_copy.len() as u64, sha256: sha }];
    let up = |file: &str| GraphicsStepAside { kind: "upscaler".into(), file: file.into(), frame_cap: false, upscaler: true };
    // the game's copy alone, in any case
    put(&t.0, "LibXeSS.dll", game_copy);
    assert!(graphics_step_aside_with(&t.0, &known).is_empty());
    // an unknown copy alone (another build of the same size, or another size): taken for the game's own
    let mut other = game_copy.to_vec();
    other[0] = b'T';
    put(&t.0, "LibXeSS.dll", &other);
    assert!(graphics_step_aside_with(&t.0, &known).is_empty());
    put(&t.0, "LibXeSS.dll", b"x");
    assert!(graphics_step_aside(&t.0).is_empty(), "the real list: a tiny libxess.dll alone is no tool either");
    // an unknown copy next to another tool's file: Kiln steps aside, and names libxess.dll (the list's order)
    put(&t.0, "libxess_dx11.dll", b"x");
    assert_eq!(graphics_step_aside_with(&t.0, &known), [up("LibXeSS.dll")]);
    assert_eq!(graphics_step_aside(&t.0), [up("LibXeSS.dll")]);
    // the game's copy next to another tool's file: Kiln steps aside for that tool and names its file only
    put(&t.0, "LibXeSS.dll", game_copy);
    assert_eq!(graphics_step_aside_with(&t.0, &known), [up("libxess_dx11.dll")]);
    // ... and next to OptiScaler (by its DLL's contents): the OptiScaler entry only
    std::fs::remove_file(t.0.join("libxess_dx11.dll")).unwrap();
    put(&t.0, "winmm.dll", &build_test_dll(&["x"], b"OptiScaler.ini"));
    assert_eq!(graphics_step_aside_with(&t.0, &known), [aside("optiscaler", "winmm.dll", true)]);
    // an unknown libxess.dll next to OptiScaler (it ships its own) is not alone: named after OptiScaler's entry
    put(&t.0, "LibXeSS.dll", b"x");
    assert_eq!(graphics_step_aside_with(&t.0, &known), [aside("optiscaler", "winmm.dll", true), up("LibXeSS.dll")]);
    put(&t.0, "LibXeSS.dll", game_copy);
    // replaced by another build of the same size (by rename: a new file, so a new filecache key): read again, no longer
    // the known copy, so named before libxess_dx11.dll
    std::fs::remove_file(t.0.join("winmm.dll")).unwrap();
    put(&t.0, "libxess_dx11.dll", b"x");
    assert_eq!(graphics_step_aside_with(&t.0, &known), [up("libxess_dx11.dll")]);
    put(&t.0, "LibXeSS.dll.new", &other);
    std::fs::rename(t.0.join("LibXeSS.dll.new"), t.0.join("LibXeSS.dll")).unwrap();
    assert_eq!(graphics_step_aside_with(&t.0, &known), [up("LibXeSS.dll")]);
    // the list's order still decides between other tools' files
    put(&t.0, "amd_fidelityfx_dx12.dll", b"x");
    assert_eq!(graphics_step_aside_with(&t.0, &known), [up("amd_fidelityfx_dx12.dll")]);
}

/// The copies Kiln knows are kiln.ui's (`graphics_aside.h` `kKnownUpscalerFiles`), entry for entry, and the game's
/// libxess.dll is Kiln's pinned intel-xess download, byte for byte.
#[test]
fn the_known_upscaler_files_are_kiln_ui_s_and_the_pinned_xess() {
    let h = std::fs::read_to_string(Path::new(env!("CARGO_MANIFEST_DIR")).join("../../native/services/ui/graphics_aside.h")).unwrap();
    let start = h.find("kKnownUpscalerFiles[] = {").expect("graphics_aside.h has kKnownUpscalerFiles");
    let end = start + h[start..].find("};").expect("kKnownUpscalerFiles ends");
    let native: Vec<(String, u64, String)> = h[start..end]
        .lines()
        .filter_map(|l| {
            let l = l.trim();
            let inner = l.strip_prefix('{')?.split('}').next()?;
            let parts: Vec<&str> = inner.split(',').map(str::trim).collect();
            let [name, size, sha] = parts[..] else { return None };
            Some((name.trim_matches('"').to_string(), size.trim_end_matches('u').parse().ok()?, sha.trim_matches('"').to_string()))
        })
        .collect();
    let rust: Vec<(String, u64, String)> =
        kiln_manage::game::KNOWN_UPSCALER_FILES.iter().map(|k| (k.name.to_string(), k.size, k.sha256.to_string())).collect();
    assert!(!rust.is_empty());
    assert_eq!(native, rust);
    let names = h.find("kGameXessFile = \"libxess.dll\"").is_some();
    assert!(names && kiln_manage::game::GAME_XESS_FILE == "libxess.dll");
    // every entry is a name of the step-aside list, and the libxess.dll entry is the pinned intel-xess file
    assert!(kiln_manage::game::KNOWN_UPSCALER_FILES.iter().all(|k| kiln_manage::game::UPSCALER_FILES.contains(&k.name) && k.sha256.len() == 64));
    let m = kiln_manage::vendor::manifest::builtin().unwrap();
    let xess = m.component("intel-xess").unwrap();
    let pin = xess.files.iter().find(|f| f.name == "libxess.dll").unwrap();
    let k = kiln_manage::game::KNOWN_UPSCALER_FILES.iter().find(|k| k.name == "libxess.dll").unwrap();
    assert_eq!((k.size, k.sha256), (pin.size, pin.sha256.as_str()));
}

/// The launcher's list of another tool's upscaler DLLs is kiln.ui's (`native/services/ui/graphics_aside.h`
/// `kUpscalerFiles`), name for name and in order: the Graphics card names what the game steps aside for.
#[test]
fn the_upscaler_files_are_kiln_ui_s_k_upscaler_files() {
    let h = std::fs::read_to_string(Path::new(env!("CARGO_MANIFEST_DIR")).join("../../native/services/ui/graphics_aside.h")).unwrap();
    let start = h.find("kUpscalerFiles[] = {").expect("graphics_aside.h has kUpscalerFiles");
    let end = start + h[start..].find("};").expect("kUpscalerFiles ends");
    let list: Vec<&str> = h[start..end].split('"').skip(1).step_by(2).collect();
    assert!(!list.is_empty());
    assert_eq!(list, kiln_manage::game::UPSCALER_FILES);
}

#[cfg(unix)]
#[test]
fn a_linked_file_or_folder_counts_as_the_game_sees_it() {
    // Linux mod managers deploy by symbolic links; Wine (and kiln.ui's own check in the game) follows them
    let t = tmp("links");
    let store = tmp("links-store");
    put(&store.0, "dlsstweaks.ini", b"");
    put(&store.0, "Streamline/sl.interposer.dll", b"x");
    std::os::unix::fs::symlink(store.0.join("dlsstweaks.ini"), t.0.join("dlsstweaks.ini")).unwrap();
    assert_eq!(graphics_step_aside(&t.0), [aside("dlsstweaks", "dlsstweaks.ini", false)]);
    std::os::unix::fs::symlink(store.0.join("Streamline"), t.0.join("Streamline")).unwrap();
    assert_eq!(
        graphics_step_aside(&t.0),
        [aside("streamline", "Streamline/sl.interposer.dll", true), aside("dlsstweaks", "dlsstweaks.ini", false)]
    );
    // a link to nothing is no tool
    std::fs::remove_file(t.0.join("dlsstweaks.ini")).unwrap();
    std::os::unix::fs::symlink(store.0.join("gone.ini"), t.0.join("dlsstweaks.ini")).unwrap();
    assert_eq!(graphics_step_aside(&t.0), [aside("streamline", "Streamline/sl.interposer.dll", true)]);
}

/// (dev.29.18) kiln/state/graphics.json (Kiln.Ui): read as the schema's example has it; "Now" only while the game that
/// wrote it runs; not read for a server, nor in another format.
#[test]
fn the_graphics_state_file_is_read_and_judged_against_the_running_game() {
    use kiln_manage::game::{graphics_now, GameInstall, GameKind, PathMode, Platform};
    let t = tmp("state");
    let install = |kind: GameKind| GameInstall {
        id: "g".into(), kind, path: t.0.clone(), exe: "enshrouded.exe".into(), app_id: kiln_manage::CLIENT_APP_ID, library: None,
        platform: Platform::Proton, prefix: None, build_id: None, exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy,
        source: "manual".into(),
    };
    assert!(graphics_now(&install(GameKind::Client), None).is_none(), "no file");
    let example = std::fs::read(Path::new(env!("CARGO_MANIFEST_DIR")).join("../../schema/examples/state-graphics.json")).unwrap();
    put(&t.0, "kiln/state/graphics.json", &example);
    let g = graphics_now(&install(GameKind::Client), None).unwrap();
    assert!(!g.current, "the game does not run: the last game's");
    assert_eq!((g.state.upscaler.chosen.as_str(), g.state.upscaler.running.as_str()), ("amd", "amdFsr4"));
    assert_eq!(g.state.upscaler.reason, None);
    assert_eq!(g.state.upscaler.version.as_deref(), Some("4.1.2"));
    assert_eq!(g.state.files["amd"].state, "present");
    assert!(g.state.frame_cap.is_some());
    // the running game's pid: written after it started (this test's own process started before the file was written)
    let me = std::process::id();
    if !cfg!(windows) {
        assert!(graphics_now(&install(GameKind::Client), Some(me)).unwrap().current);
    }
    assert!(graphics_now(&install(GameKind::Server), Some(me)).is_none(), "a server draws no frames");
    // as JSON for the launcher: camelCase, the file as it is
    let json = serde_json::to_value(&g).unwrap();
    assert_eq!(json["state"]["upscaler"]["amdUpscaler"], "auto");
    assert_eq!(json["state"]["frameCap"]["fps"], 141);
    // another format, or not JSON: none
    put(&t.0, "kiln/state/graphics.json", br#"{"format": 2, "pid": 1, "written": "x", "upscaler": {"chosen": "game", "running": "off"}}"#);
    assert!(graphics_now(&install(GameKind::Client), None).is_none());
    put(&t.0, "kiln/state/graphics.json", b"{ half");
    assert!(graphics_now(&install(GameKind::Client), None).is_none());
}
