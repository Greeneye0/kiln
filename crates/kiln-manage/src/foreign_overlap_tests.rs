use super::*;
use crate::compat::{parse_hooks, parse_rules, RuleSource};
use crate::profile::ProfileMod;

fn repo() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join("../..")
}

fn fixture_bytes() -> Vec<u8> {
    std::fs::read(Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/foreign-overlap/building-tools-transmog.json")).unwrap()
}

fn fixture() -> (HooksState, Functions, HashMap<String, u64>) {
    let b = fixture_bytes();
    let v: serde_json::Value = serde_json::from_slice(&b).unwrap();
    let f = v["testFunctions"].as_array().unwrap().iter()
        .map(|p| (hex_rva(p[0].as_str().unwrap()).unwrap() as u32, hex_rva(p[1].as_str().unwrap()).unwrap() as u32))
        .collect();
    let s = v["testSymbols"].as_object().unwrap().iter().map(|(k, v)| (k.clone(), hex_rva(v.as_str().unwrap()).unwrap())).collect();
    (parse_hooks(&b).unwrap(), Functions(f), s)
}

fn building_tools() -> ForeignFile {
    serde_json::from_slice(&std::fs::read(repo().join("sigdb/foreign/building-tools.json")).unwrap()).unwrap()
}

fn sf(id: &str, on: Option<bool>) -> ClashMod {
    ClashMod { kind: Some(ModKind::ShroudForge), id: Some(id.into()), name: id.into(), modules: Vec::new(), module_path: None, on, version: None, engine_managed: false }
}

/// The fixture's modules as the player's game had them: ShroudForge copies in mods/<id>/, Greeneye's in greeneye/<id>/.
fn by_folder(m: &PatchModule) -> Option<ClashMod> {
    if is_kiln_own(m) {
        return None;
    }
    let p = parts(&m.path);
    let mut o = match p.as_slice() {
        ["mods", id, _] => sf(id, Some(true)),
        ["greeneye", id, _] => ClashMod { kind: Some(ModKind::Greeneye), ..sf(id, Some(true)) },
        _ => ClashMod { kind: None, id: None, name: m.file.clone(), modules: Vec::new(), module_path: None, on: None, version: None, engine_managed: false },
    };
    o.modules.push(m.file.clone());
    Some(o)
}

fn run(hooks: &HooksState, owner_of: &dyn Fn(&PatchModule) -> Option<ClashMod>, functions: Option<&Functions>, symbols: Option<&HashMap<String, u64>>,
       foreign: &[ForeignFile], rules: &[SourcedRule]) -> (Vec<ForeignClash>, Vec<CuratedPair>) {
    let (owners, sites) = sites(&hooks.code_patches.as_ref().unwrap().rows, owner_of);
    let p = clashes(Inputs { owners, sites, functions, symbols, foreign, side: "client", rules, reader: &|_| None });
    (p.clashes, p.curated)
}

fn summary(c: &ForeignClash) -> (String, String, ClashHow, Vec<(ClashHow, String, Option<String>, Option<String>)>) {
    (c.a.name.clone(), c.b.name.clone(), c.how,
     c.places.iter().map(|p| (p.how, p.rva.clone(), p.symbol.clone(), p.scan.clone())).collect())
}

#[test]
fn patch_module_reads_every_form_of_by() {
    let m = patch_module("jmp to transmog_station.dll+0x227f0 [mods/transmog-station/transmog_station.dll]").unwrap();
    assert_eq!((m.file.as_str(), m.path.as_str(), m.call), ("transmog_station.dll", "mods/transmog-station/transmog_station.dll", false));
    let m = patch_module("call redirected to BuildingTools.dll+0x33d80 [mods/building-tools/BuildingTools.dll]").unwrap();
    assert_eq!((m.file.as_str(), m.call), ("BuildingTools.dll", true));
    let m = patch_module("jmp to a relay at 0x7ff79e480000 for transmog_station.dll+0x202c0 [mods/transmog-station/transmog_station.dll]").unwrap();
    assert_eq!((m.file.as_str(), m.path.as_str(), m.call), ("transmog_station.dll", "mods/transmog-station/transmog_station.dll", false));
    let m = patch_module("jmp to IPHLPAPI.DLL+0x1a2b [game folder]").unwrap();
    assert_eq!((m.file.as_str(), m.path.as_str()), ("IPHLPAPI.DLL", "IPHLPAPI.DLL"));
    let m = patch_module("jmp to xhl-core.dll+0x10").unwrap();
    assert_eq!((m.file.as_str(), m.path.as_str()), ("xhl-core.dll", ""), "an older core writes no path");
    let m = patch_module(r"jmp to x.dll+0x10 [C:\Users\p\AppData\Local\Kiln\library\native\x\1.0.0\x.dll]").unwrap();
    assert!(m.path.ends_with(r"\x.dll"));
    for none in ["jmp to 0x162ab0f3cc0", "bytes changed in place", "call redirected (jmp to 0x162ab0f3cc0)", "jmp to a relay at 0x1 for 0x2",
                 "jmp to x.dll", "jmp to x.dll+0xzz", "jmp to +0x10", "", "hooked by x.dll+0x10"] {
        assert_eq!(patch_module(none), None, "{none}");
    }
}

#[test]
fn kiln_own_modules_and_paths() {
    let m = |file: &str, path: &str| PatchModule { file: file.into(), path: path.into(), call: false };
    assert!(is_kiln_own(&m("kiln-items.dll", "kiln/services/kiln-items.dll")));
    assert!(is_kiln_own(&m("KILN-CORE.DLL", "")));
    assert!(is_kiln_own(&m("kfc-runtime.dll", "kiln/plugins/shroudforge/kfc-runtime.dll")));
    assert!(!is_kiln_own(&m("xhl-core.dll", "kiln/chain/xhl-core/xhl-core.dll")), "a DLL Kiln chain-loads for another loader");
    assert!(!is_kiln_own(&m("x.dll", "kiln/profiles/p/native/x/x.dll")), "Copy mode's copy of a mod: by its kind");
    assert!(!is_kiln_own(&m("BuildingTools.dll", "mods/building-tools/BuildingTools.dll")));
    assert!(!is_kiln_own(&m("kiln.dll", r"C:\Games\kiln\kiln.dll")), "a folder named kiln outside the game");
    assert_eq!(kind_id_of_path(r"library\native\building-tools\0.0.0+26bc47c7\dinput8.dll"),
               Some((ModKind::Native, "building-tools".into())));
    assert_eq!(kind_id_of_path(r"Library\greeneye\radiance\1.2.0+ab\radiance.dll"), Some((ModKind::Greeneye, "radiance".into())));
    assert_eq!(kind_id_of_path("kiln/profiles/my-mods/native/fps/fps.dll"), Some((ModKind::Native, "fps".into())));
    assert_eq!(kind_id_of_path("mods/building-tools/BuildingTools.dll"), None);
    assert_eq!(kind_id_of_path(r"C:\library\nonsense\x\1\x.dll"), None);
}

#[test]
fn hooks_json_reads_code_patches_leniently() {
    let s = parse_hooks(&fixture_bytes()).unwrap();
    let cp = s.code_patches.as_ref().unwrap();
    assert_eq!((cp.available, cp.total, cp.rows.len(), s.pid), (true, 252, 17, Some(8740)));
    // an odd row, an odd section or an odd pid never hides the rest of hooks.json
    let s = parse_hooks(br#"{"format":1,"pid":"x","targets":[],"codePatches":{"available":true,"rows":[
        {"rva":"0x10","size":"five","by":"jmp to a.dll+0x1"}, {"rva":"0x20","size":5,"by":"jmp to b.dll+0x1","symbol":null}, 7]}}"#).unwrap();
    let cp = s.code_patches.unwrap();
    assert_eq!((s.pid, cp.rows.len(), cp.rows[0].rva.as_str(), cp.total), (None, 1, "0x20", 1));
    assert_eq!(parse_hooks(br#"{"format":1,"codePatches":"nope"}"#).unwrap().code_patches, None);
    let cp = parse_hooks(br#"{"format":1,"codePatches":{"available":false,"reason":"no file view"}}"#).unwrap().code_patches.unwrap();
    assert_eq!((cp.available, cp.reason.as_deref()), (false, Some("no file view")));
    assert_eq!(parse_hooks(br#"{"format":1,"targets":[]}"#).unwrap().code_patches, None, "a core before 0.2.0-dev.29.8");
}

/// The report that asked for this (Building Tools' menu stayed off next to Transmogrification Station): one warning, for
/// that pair: Transmog's jump on ui/NativeTextLine, which Building Tools' menu finds by its bytes, and both in one
/// function (Transmog's relay jump at 0x2dc500, Building Tools' redirected ApplyMaterials calls). InventoryLock, Radiance
/// and Kiln's own detours meet nobody; Transmog's 18-byte jump on ui/PlayStateUi is one Building Tools accepts.
#[test]
fn the_building_tools_transmog_report() {
    let (h, f, s) = fixture();
    let (c, curated) = run(&h, &by_folder, Some(&f), Some(&s), &[building_tools()], &[]);
    assert!(curated.is_empty());
    assert_eq!(c.iter().map(summary).collect::<Vec<_>>(), [(
        "transmog-station".into(), "building-tools".into(), ClashHow::Needs,
        vec![(ClashHow::Needs, "0xb23c60".into(), Some("ui/NativeTextLine".into()), Some("UI_BEGIN_TEXT".into())),
             (ClashHow::Function, "0x2dbe24".into(), None, None)],
    )]);
    assert_eq!(c[0].key, "shroudforge:building-tools|shroudforge:transmog-station");
    assert_eq!(c[0].places[0].feature.as_deref(), Some("its menu (required)"));
    assert_eq!(c[0].a.modules, ["transmog_station.dll"]);
}

#[test]
fn without_the_exe_or_its_build_record_a_symbol_still_counts() {
    let (h, _, _) = fixture();
    let (c, _) = run(&h, &by_folder, None, None, &[building_tools()], &[]);
    assert_eq!(c.iter().map(summary).collect::<Vec<_>>(), [(
        "transmog-station".into(), "building-tools".into(), ClashHow::Needs,
        vec![(ClashHow::Needs, "0xb23c60".into(), Some("ui/NativeTextLine".into()), Some("UI_BEGIN_TEXT".into()))],
    )]);
    // no registry: the function test alone
    let (_, f, _) = fixture();
    let (c, _) = run(&h, &by_folder, Some(&f), None, &[], &[]);
    assert_eq!(c.iter().map(|c| (c.how, c.places.len())).collect::<Vec<_>>(), [(ClashHow::Function, 1)]);
    // no registry, no function table: nothing overlaps byte for byte in that start
    assert!(run(&h, &by_folder, None, None, &[], &[]).0.is_empty());
}

#[test]
fn a_registry_mod_that_patched_nothing_is_the_profiles() {
    let (mut h, _, s) = fixture();
    // Building Tools found nothing and patched nothing: the profile says it runs
    h.code_patches.as_mut().unwrap().rows.retain(|r| !r.by.contains("BuildingTools.dll"));
    let (owners, sites) = sites(&h.code_patches.as_ref().unwrap().rows, &by_folder);
    let reader = |id: &str| (id == "building-tools").then(|| sf("building-tools", Some(true)));
    let c = clashes(Inputs { owners: owners.clone(), sites: sites.clone(), functions: None, symbols: Some(&s), foreign: &[building_tools()], side: "client", rules: &[], reader: &reader }).clashes;
    assert_eq!(c.iter().map(|c| (c.a.name.as_str(), c.b.name.as_str(), c.how)).collect::<Vec<_>>(), [("transmog-station", "building-tools", ClashHow::Needs)]);
    // not in the profile (or off there): nobody looks for those bytes
    let c = clashes(Inputs { owners: owners.clone(), sites: sites.clone(), functions: None, symbols: Some(&s), foreign: &[building_tools()], side: "client", rules: &[], reader: &|_| None }).clashes;
    assert!(c.is_empty());
    // a server reads only the registry's server scans (UI_BEGIN_TEXT is the client's)
    let c = clashes(Inputs { owners, sites, functions: None, symbols: Some(&s), foreign: &[building_tools()], side: "server", rules: &[], reader: &reader }).clashes;
    assert!(c.is_empty());
}

#[test]
fn one_mods_patches_never_pair_and_kiln_never_counts() {
    let row = |rva: &str, size: u64, by: &str| CodePatchRow { rva: rva.into(), size, by: by.into(), ..Default::default() };
    let f = Functions(vec![(0x1000, 0x2000)]);
    let rows = vec![
        row("0x1000", 5, "jmp to a.dll+0x10 [mods/a/a.dll]"),
        row("0x1002", 14, "jmp to a2.dll+0x10 [mods/a/a2.dll]"), // the same mod's second DLL, on the same bytes
        row("0x1100", 5, "jmp to kiln-items.dll+0x10 [kiln/services/kiln-items.dll]"),
        row("0x1200", 5, "jmp to 0x7ff00000"),
        row("0x1300", 5, "jmp to k.dll+0x10 [kiln/plugins/k.dll]"),
    ];
    let (owners, sites) = sites(&rows, &by_folder);
    assert_eq!(owners.len(), 1, "{owners:?}");
    assert_eq!(owners[0].modules, ["a.dll", "a2.dll"]);
    assert_eq!(sites.len(), 2);
    let c = clashes(Inputs { owners, sites, functions: Some(&f), symbols: None, foreign: &[], side: "client", rules: &[], reader: &|_| None }).clashes;
    assert!(c.is_empty(), "{c:?}");
}

#[test]
fn bytes_overlap_between_two_dlls_kiln_does_not_know() {
    let row = |rva: &str, size: u64, by: &str, symbol: Option<&str>| CodePatchRow { rva: rva.into(), size, by: by.into(), symbol: symbol.map(Into::into), ..Default::default() };
    let rows = vec![
        row("0x5000", 14, "jmp to trainer.dll+0x10 [C:\\Tools\\trainer.dll]", Some("combat/RegenAdd")),
        row("0x5005", 5, "call redirected to overlay.dll+0x20 [overlay.dll]", None),
        row("0x5013", 5, "jmp to third.dll+0x30 [third.dll]", None), // right after: no byte in common
    ];
    let (owners, sites) = sites(&rows, &by_folder);
    let c = clashes(Inputs { owners, sites, functions: None, symbols: None, foreign: &[], side: "client", rules: &[], reader: &|_| None }).clashes;
    assert_eq!(c.iter().map(summary).collect::<Vec<_>>(), [(
        "trainer.dll".into(), "overlay.dll".into(), ClashHow::Bytes, vec![(ClashHow::Bytes, "0x5005".into(), Some("combat/RegenAdd".into()), None)],
    )]);
    assert_eq!((c[0].a.on, c[0].a.kind, c[0].key.as_str()), (None, None, "dll:overlay.dll|dll:trainer.dll"));
}

#[test]
fn a_compat_rule_that_names_both_keeps_the_pair() {
    let (h, f, s) = fixture();
    let rules = |text: &str| parse_rules(format!(r#"{{"format":1,"rules":[{text}]}}"#).as_bytes(), RuleSource::Kiln).0;
    for (text, deduped) in [
        (r#"{"id":"bt-tm","when":[{"module":"BuildingTools.dll"},{"module":"transmog_station.dll"}],"action":"warn","message":"m"}"#, true),
        (r#"{"id":"bt-tm","when":[{"module":"transmog_*.dll"},{"mod":"shroudforge:building-tools"}],"action":"warn","message":"m"}"#, true),
        (r#"{"id":"bt-tm","when":[{"mod":"shroudforge:transmog-station"},{"mod":"shroudforge:building-tools"}],"action":"late","subject":{"mod":"shroudforge:x"}}"#, true),
        // one side only, one glob for both, the wrong engine: not that pair
        (r#"{"id":"bt","when":[{"module":"BuildingTools.dll"}],"action":"warn","message":"m"}"#, false),
        (r#"{"id":"any","when":[{"module":"*.dll"}],"action":"warn","message":"m"}"#, false),
        (r#"{"id":"emf","when":[{"mod":"emf:building-tools"},{"module":"transmog_station.dll"}],"action":"warn","message":"m"}"#, false),
    ] {
        let r = rules(text);
        assert_eq!(r.len(), 1, "{text}");
        let (c, curated) = run(&h, &by_folder, Some(&f), Some(&s), &[building_tools()], &r);
        assert_eq!((c.is_empty(), curated.len()), (deduped, deduped as usize), "{text}");
        if deduped {
            assert_eq!(curated[0], CuratedPair { rule: r[0].rule.id.clone(), key: "shroudforge:building-tools|shroudforge:transmog-station".into() });
        }
    }
}

#[test]
fn switching_one_off_ends_the_pair() {
    let (h, f, s) = fixture();
    let off = |m: &PatchModule| by_folder(m).map(|mut o| {
        if o.id.as_deref() == Some("transmog-station") {
            o.on = Some(false);
        }
        o
    });
    assert!(run(&h, &off, Some(&f), Some(&s), &[building_tools()], &[]).0.is_empty());
}

#[test]
fn function_table_from_the_exception_directory() {
    let exe = crate::pe::build_test_exe_with_functions(&[(0x3000, 0x3100), (0x1000, 0x1200), (0x2000, 0x2000), (0x1200, 0x1300)]);
    let d = std::env::temp_dir().join(format!("km-foreign-pe-{}", std::process::id()));
    std::fs::create_dir_all(&d).unwrap();
    std::fs::write(d.join("a.exe"), &exe).unwrap();
    let t = crate::pe::function_table(&d.join("a.exe")).unwrap();
    assert_eq!(t, [(0x1000, 0x1200), (0x1200, 0x1300), (0x3000, 0x3100)], "sorted, empty ranges dropped");
    let f = Functions(t);
    assert_eq!((f.at(0xfff), f.at(0x1000), f.at(0x11ff), f.at(0x1200), f.at(0x1300), f.at(0x30ff)),
               (None, Some((0x1000, 0x1200)), Some((0x1000, 0x1200)), Some((0x1200, 0x1300)), None, Some((0x3000, 0x3100))));
    std::fs::write(d.join("b.dll"), crate::pe::build_test_dll(&["X"], b"")).unwrap();
    assert_eq!(crate::pe::function_table(&d.join("b.dll")).unwrap(), [], "no exception directory");
    std::fs::write(d.join("c.exe"), b"MZ").unwrap();
    assert!(crate::pe::function_table(&d.join("c.exe")).is_err());
    let _ = std::fs::remove_dir_all(&d);
}

// ---- attribution and the launcher's view, on a game folder

struct Scratch(PathBuf);
impl Drop for Scratch {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn scratch(tag: &str) -> (Scratch, DataDirs, GameInstall, Profile) {
    let t = Scratch(std::env::temp_dir().join(format!("km-foreign-{tag}-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&t.0);
    std::fs::create_dir_all(t.0.join("game/kiln/state")).unwrap();
    std::fs::write(t.0.join("game/enshrouded.exe"), b"MZ").unwrap();
    let install = GameInstall {
        id: "g".into(), kind: GameKind::Client, path: t.0.join("game"), exe: "enshrouded.exe".into(),
        app_id: crate::CLIENT_APP_ID, library: None, platform: crate::game::Platform::Proton, prefix: None, build_id: None,
        exe_sha256: None, steam_flavor: None, path_mode: crate::game::PathMode::Copy, source: "manual".into(),
    };
    let dirs = DataDirs::at(t.0.join("data"));
    let mut p = crate::profile::create(&dirs, "Foreign", None).unwrap();
    for id in ["building-tools", "transmog-station", "inventorylock"] {
        p.mods.shroudforge.push(ProfileMod { id: id.into(), version: "1.0.0".into(), hash: format!("kdh1:{}", "a".repeat(64)), enabled: true });
    }
    p.mods.greeneye.push(ProfileMod { id: "radiance".into(), version: "1.2.0".into(), hash: format!("kdh1:{}", "b".repeat(64)), enabled: true });
    (t, dirs, install, p)
}

fn marker(game: &Path, folder: &str, kind: ModKind, id: &str) {
    std::fs::create_dir_all(game.join(folder)).unwrap();
    let m = crate::engine_mods::Marker { format: 1, kind, id: id.into(), version: "1.0.0".into(), hash: format!("kdh1:{}", "a".repeat(64)) };
    std::fs::write(game.join(folder).join(crate::engine_mods::MARKER), serde_json::to_vec(&m).unwrap()).unwrap();
}

#[test]
fn attribution_by_marker_folder_library_and_dll() {
    let (_t, dirs, install, mut p) = scratch("who");
    let game = &install.path;
    marker(game, "mods/transmog-station", ModKind::ShroudForge, "transmog-station");
    marker(game, "greeneye/radiance", ModKind::Greeneye, "radiance");
    marker(game, "mods/own-kiln-copy", ModKind::Kiln, "x");
    p.mods.native.push(ProfileMod { id: "fps".into(), version: "1.0.0".into(), hash: format!("kdh1:{}", "c".repeat(64)), enabled: false });
    let lib = |kind, id: &str, name: &str| LibraryEntry { kind, id: id.into(), name: name.into(), versions: Vec::new() };
    let mut library = vec![lib(ModKind::ShroudForge, "transmog-station", "Transmogrification Station"), lib(ModKind::ShroudForge, "building-tools", " ")];
    let mut native = lib(ModKind::Native, "fps", "FPS Unlock");
    native.versions.push(serde_json::from_value(serde_json::json!({
        "version": "1.0.0", "hash": format!("kdh1:{}", "c".repeat(64)), "folder": dirs.root.join("none"), "imported": "now", "side": null,
        "clients": null, "size": 1, "source": null, "manifestId": null, "manifest": {"dlls": ["bin/fps_unlock.dll"]}
    })).unwrap());
    library.push(native);
    let who = Attribution { dirs: Some(&dirs), game, library: &library, profile: &p, pid: None };
    let m = |by: &str| who.owner(&patch_module(by).unwrap());

    let o = m("jmp to transmog_station.dll+0x1 [mods/transmog-station/transmog_station.dll]").unwrap();
    assert_eq!((o.kind, o.id.as_deref(), o.name.as_str(), o.on), (Some(ModKind::ShroudForge), Some("transmog-station"), "Transmogrification Station", Some(true)));
    let o = m("call redirected to radiance.dll+0x1 [greeneye/radiance/radiance.dll]").unwrap();
    assert_eq!((o.kind, o.name.as_str()), (Some(ModKind::Greeneye), "radiance"));
    // no marker (the player's own folder): the profile's mod of that folder's name; a blank Library name reads as the id
    let o = m("jmp to BuildingTools.dll+0x1 [mods/building-tools/BuildingTools.dll]").unwrap();
    assert_eq!((o.kind, o.id.as_deref(), o.name.as_str()), (Some(ModKind::ShroudForge), Some("building-tools"), "building-tools"));
    // a Library native by its DLL's name, switched off in the profile
    let o = m("jmp to fps_unlock.dll+0x1 [kiln/chain/fps_unlock.dll]").unwrap();
    assert_eq!((o.kind, o.id.as_deref(), o.name.as_str(), o.on), (Some(ModKind::Native), Some("fps"), "FPS Unlock", Some(false)));
    // a Library path names its mod; Kiln mods and plugins and Kiln's own files are not foreign
    let o = m(&format!("jmp to x.dll+0x1 [{}]", dirs.library().join("eml/quick-stack/1.1.0+aa/x.dll").display())).unwrap();
    assert_eq!((o.kind, o.id.as_deref(), o.on), (Some(ModKind::Eml), Some("quick-stack"), None));
    assert_eq!(m(&format!("jmp to y.dll+0x1 [{}]", dirs.library().join("plugin/y/1.0.0/y.dll").display())), None);
    assert_eq!(m("jmp to own.dll+0x1 [mods/own-kiln-copy/own.dll]"), None);
    assert_eq!(m("jmp to kiln-ui.dll+0x1 [kiln/services/kiln-ui.dll]"), None);
    // a DLL no mod is known for
    let o = m("jmp to d3d11.dll+0x1 [game folder]").unwrap();
    assert_eq!((o.kind, o.name.as_str(), o.modules.as_slice(), o.on), (None, "d3d11.dll", &["d3d11.dll".to_string()][..], None));
    let absolute = game.join("MODS/BUILDING-TOOLS/BuildingTools.dll");
    let o = m(&format!("jmp to BuildingTools.dll+0x1 [{}]", absolute.display())).unwrap();
    assert_eq!((o.kind, o.id.as_deref(), o.on), (Some(ModKind::ShroudForge), Some("building-tools"), Some(true)));
    let o = m("jmp to BuildingTools.dll+0x1 [kiln/profiles/another/shroudforge/building-tools/BuildingTools.dll]").unwrap();
    assert_eq!(o.on, None, "another profile's copy never borrows this profile's switch");
    assert_eq!(who.profile_mod("building-tools").and_then(|o| o.kind), Some(ModKind::ShroudForge));
    assert_eq!(who.profile_mod("fps"), None, "off in the profile");
}

fn put_start(game: &Path, exe: &[u8], hooks: &[u8], boot_pid: u64, profile: &Profile) -> String {
    std::fs::write(game.join("enshrouded.exe"), exe).unwrap();
    std::fs::write(game.join(compat::HOOKS_JSON), hooks).unwrap();
    let sha = crate::hash::sha256_hex(exe);
    std::fs::write(game.join(BOOT_JSON), serde_json::to_vec(&serde_json::json!({"pid": boot_pid, "exe": {"name": "enshrouded.exe", "sha256": sha.to_uppercase()}, "profile":{"id":profile.id}, "paths":{"game":game}})).unwrap()).unwrap();
    sha
}

#[test]
fn the_view_on_a_game_folder() {
    let (_t, dirs, install, p) = scratch("view");
    let game = &install.path;
    // no hooks.json yet: nothing, quietly
    assert_eq!(view(&dirs, &p, &install).unwrap(), ForeignClashes::default());
    // a broken one: nothing, with why
    std::fs::write(game.join(compat::HOOKS_JSON), b"{").unwrap();
    let v = view(&dirs, &p, &install).unwrap();
    assert!(v.clashes.is_empty() && v.off[0].starts_with("hooks.json did not read"), "{v:?}");
    // a core before codePatches
    std::fs::write(game.join(compat::HOOKS_JSON), br#"{"format":1,"generated":"2026-11-01T00:00:00Z","targets":[]}"#).unwrap();
    let v = view(&dirs, &p, &install).unwrap();
    assert_eq!((v.session.as_deref(), v.clashes.len()), (Some("2026-11-01T00:00:00Z"), 0));
    assert!(v.off[0].contains("no patch map"), "{v:?}");

    // the report's start: the exe it ran (its function table), boot.json of the same pid, the build record, the registry
    let (_, f, s) = fixture();
    marker(game, "mods/transmog-station", ModKind::ShroudForge, "transmog-station");
    let exe = crate::pe::build_test_exe_with_functions(&f.0);
    let sha = put_start(game, &exe, &fixture_bytes(), 8740, &p);
    let rec = game.join("kiln/sigdb/builds/client");
    std::fs::create_dir_all(&rec).unwrap();
    let symbols: serde_json::Map<String, serde_json::Value> = s.iter().map(|(k, v)| (k.clone(), format!("{v:#x}").into())).collect();
    std::fs::write(rec.join(format!("{sha}.json")), serde_json::to_vec(&serde_json::json!({"sha256": sha, "symbols": symbols})).unwrap()).unwrap();
    std::fs::create_dir_all(game.join(FOREIGN_DIR)).unwrap();
    std::fs::copy(repo().join("sigdb/foreign/building-tools.json"), game.join(FOREIGN_DIR).join("building-tools.json")).unwrap();
    std::fs::write(game.join(FOREIGN_DIR).join("broken.json"), b"{").unwrap();
    let v = view(&dirs, &p, &install).unwrap();
    assert!(v.off.is_empty(), "{:?}", v.off);
    assert_eq!(v.clashes.iter().map(summary).collect::<Vec<_>>(), [(
        "transmog-station".into(), "building-tools".into(), ClashHow::Needs,
        vec![(ClashHow::Needs, "0xb23c60".into(), Some("ui/NativeTextLine".into()), Some("UI_BEGIN_TEXT".into())),
             (ClashHow::Function, "0x2dbe24".into(), None, None)],
    )]);
    assert_eq!((v.clashes[0].a.on, v.clashes[0].b.on), (Some(true), Some(true)));

    // the shipped compat rules name the pair: theirs, not this warning
    std::fs::write(game.join(compat::SHIPPED_RULES), br#"{"format":1,"rules":[{"id":"bt-tm","when":[{"module":"BuildingTools.dll"},{"module":"transmog_station.dll"}],"action":"warn","message":"m"}]}"#).unwrap();
    let v = view(&dirs, &p, &install).unwrap();
    assert_eq!((v.clashes.len(), v.curated.len()), (0, 1));
    std::fs::remove_file(game.join(compat::SHIPPED_RULES)).unwrap();

    // boot.json of another start: no attribution, exe read or profile switch from this stale snapshot
    put_start(game, &exe, &fixture_bytes(), 1, &p);
    let v = view(&dirs, &p, &install).unwrap();
    assert!(v.clashes.is_empty());
    assert!(v.off.iter().any(|o| o.starts_with("snapshot:")), "{:?}", v.off);
    // the game updated since: the function test is off
    put_start(game, &exe, &fixture_bytes(), 8740, &p);
    std::fs::write(game.join("enshrouded.exe"), crate::pe::build_test_exe_with_functions(&[(1, 2)])).unwrap();
    let v = view(&dirs, &p, &install).unwrap();
    assert!(v.off.iter().any(|o| o.contains("exe changed")), "{:?}", v.off);
    // an older Kiln without the registry in the game
    std::fs::remove_dir_all(game.join(FOREIGN_DIR)).unwrap();
    let v = view(&dirs, &p, &install).unwrap();
    assert!(v.off.iter().any(|o| o.starts_with("needs: no kiln/sigdb/foreign")), "{:?}", v.off);
}

#[test]
fn hostile_patch_ranges_are_rejected() {
    let rows = [CodePatchRow { rva: "0xffffffffffffffff".into(), size: 5, by: "jmp to x.dll+0x1".into(), ..Default::default() }];
    assert!(sites(&rows, &by_folder).1.is_empty());
    let rows = [CodePatchRow { rva: "0xffffffff".into(), size: 5, by: "jmp to x.dll+0x1".into(), ..Default::default() }];
    assert!(sites(&rows, &by_folder).1.is_empty(), "PE RVAs are 32 bit");
}

#[test]
fn boot_identity_requires_both_pids() {
    let (_t, _dirs, install, p) = scratch("missing-pid");
    put_start(&install.path, b"MZ", &fixture_bytes(), 8740, &p);
    let mut h = fixture().0;
    h.pid = None;
    assert_eq!(boot_sha(&read_boot(&install.path).unwrap(), &h), None);
    std::fs::write(install.path.join(BOOT_JSON), serde_json::to_vec(&serde_json::json!({"exe":{"sha256":"a".repeat(64)}})).unwrap()).unwrap();
    h.pid = Some(8740);
    assert_eq!(boot_sha(&read_boot(&install.path).unwrap(), &h), None);
}

#[test]
fn another_profiles_snapshot_has_no_warning_or_switch() {
    let (_t, dirs, install, p) = scratch("other-profile");
    std::fs::create_dir_all(install.path.join(FOREIGN_DIR)).unwrap();
    std::fs::copy(repo().join("sigdb/foreign/building-tools.json"), install.path.join(FOREIGN_DIR).join("building-tools.json")).unwrap();
    put_start(&install.path, b"MZ", &fixture_bytes(), 8740, &p);
    std::fs::write(install.path.join(BOOT_JSON), serde_json::to_vec(&serde_json::json!({
        "pid":8740, "exe":{"sha256":"a".repeat(64)}, "profile":{"id":"other-profile"},
        "paths":{"game":install.path}
    })).unwrap()).unwrap();
    let v = view(&dirs, &p, &install).unwrap();
    assert!(v.clashes.is_empty(), "{v:?}");
    assert!(v.off.iter().any(|s| s.contains("profile")), "{v:?}");
}

#[test]
fn chain_and_profile_dll_names_do_not_make_them_kiln() {
    let (_t, dirs, install, p) = scratch("prefix");
    let who = Attribution { dirs: Some(&dirs), game: &install.path, library: &[], profile: &p, pid: None };
    for path in ["kiln/chain/kiln-foreign.dll", "kiln/profiles/p/native/foreign/kiln-foreign.dll"] {
        let m = patch_module(&format!("jmp to kiln-foreign.dll+0x1 [{path}]")).unwrap();
        assert!(who.owner(&m).is_some(), "{path}");
    }
    let m = patch_module(r"jmp to x.dll+0x1 [C:\unrelated\library\kiln\not-ours\1\x.dll]").unwrap();
    assert!(who.owner(&m).is_some(), "an arbitrary Library substring is not Kiln ownership");
    let path = dirs.library().join("native/foreign/1/library/kiln/not-ours/x.dll");
    let m = patch_module(&format!("jmp to x.dll+0x1 [{}]", path.display())).unwrap();
    assert_eq!(who.owner(&m).unwrap().kind, Some(ModKind::Native), "only the first Library layout identifies the mod");

}

#[cfg(unix)]
#[test]
fn marker_symlinks_cannot_read_outside_roots() {
    let (t, dirs, install, p) = scratch("escape");
    marker(&t.0, "outside", ModKind::Kiln, "hidden");
    std::fs::create_dir_all(install.path.join("mods")).unwrap();
    std::os::unix::fs::symlink(t.0.join("outside"), install.path.join("mods/escape")).unwrap();
    let who = Attribution { dirs: Some(&dirs), game: &install.path, library: &[], profile: &p, pid: None };
    let m = patch_module("jmp to x.dll+0x1 [mods/escape/x.dll]").unwrap();
    assert!(who.owner(&m).is_some(), "an external marker must not hide the foreign DLL");
}

#[test]
fn curated_dedupes_by_mod_id_without_module_names() {
    let rules = parse_rules(br#"{"format":1,"rules":[{"id":"pair","when":[{"mod":"SHROUDFORGE:building-tools"},{"mod":"shroudforge:transmog-station"}],"action":"warn","message":"m"}]}"#, RuleSource::Kiln).0;
    assert_eq!(curated_rule(&rules, &sf("building-tools", Some(true)), &sf("transmog-station", Some(true))), Some("pair"));
}

#[test]
fn exception_directory_is_x64_only_and_malformed_headers_are_bounded() {
    let (t, _dirs, _install, _p) = scratch("malformed-pe");
    let mut exe = crate::pe::build_test_exe_with_functions(&[(0x1000, 0x1100)]);
    exe[0x84..0x86].copy_from_slice(&0xaa64u16.to_le_bytes()); // ARM64 has a different exception format
    let path = t.0.join("arm.exe");
    std::fs::write(&path, &exe).unwrap();
    assert!(crate::pe::function_table(&path).is_err());
    let exe = crate::pe::build_test_exe_with_functions(&[(0x1000, 0x1100)]);
    for len in [0, 2, 63, 128, 150, 260, 511, 515] {
        std::fs::write(&path, &exe[..len]).unwrap();
        assert!(crate::pe::function_table(&path).is_err(), "truncated at {len}");
    }
    let mut exe = exe;
    exe[0x3c..0x40].copy_from_slice(&u32::MAX.to_le_bytes());
    std::fs::write(&path, &exe).unwrap();
    assert!(crate::pe::function_table(&path).is_err());
}

#[test]
fn wildcard_bytes_are_not_required_scan_bytes() {
    let scan = ForeignFile { format: 1, id: "reader".into(), scans: vec![ForeignScan {
        name: "read".into(), pattern: "48 8B ?? ?? 89".into(), kiln: BTreeMap::from([("ui/Test".into(), serde_json::Value::Null)]), ..Default::default()
    }], ..Default::default() };
    let symbols = HashMap::from([("ui/Test".into(), 0x1000)]);
    let c = clashes(Inputs { owners: vec![sf("patcher", Some(true)), sf("reader", Some(true))],
        sites: vec![Site { rva: 0x1002, end: 0x1004, symbol: None, jump: false, owner: 0 }], functions: None,
        symbols: Some(&symbols), foreign: &[scan], side: "client", rules: &[], reader: &|_| None }).clashes;
    assert!(c.is_empty(), "wildcard-only changes do not prevent a signature match: {c:?}");
}

#[test]
fn repeated_sites_keep_only_bounded_module_and_symbol_labels() {
    let rows: Vec<_> = (0..100).map(|i| CodePatchRow {
        rva: format!("{:#x}", 0x1000 + i * 16), size: 5,
        by: format!("jmp to m{i}.dll+0x1 [mods/a/m{i}.dll]"), symbol: Some("x".repeat(1000)), ..Default::default()
    }).collect();
    let (owners, sites) = sites(&rows, &by_folder);
    assert!(owners[0].modules.len() <= MAX_DLLS);
    assert!(sites.iter().all(|s| s.symbol.as_ref().is_none_or(|s| s.len() <= 260)));
}

#[test]
fn marker_reads_are_capped_and_windows_aliases_are_not_relative_paths() {
    let (_t, dirs, install, p) = scratch("large-marker");
    marker(&install.path, "mods/large", ModKind::Kiln, "hidden");
    let file = install.path.join("mods/large").join(crate::engine_mods::MARKER);
    let mut value: serde_json::Value = serde_json::from_slice(&std::fs::read(&file).unwrap()).unwrap();
    value["padding"] = "x".repeat((1 << 20) + 1).into();
    std::fs::write(file, serde_json::to_vec(&value).unwrap()).unwrap();
    let who = Attribution { dirs: Some(&dirs), game: &install.path, library: &[], profile: &p, pid: None };
    assert!(who.owner(&patch_module("jmp to x.dll+0x1 [mods/large/x.dll]").unwrap()).is_some());
    for path in ["mods/.. /x.dll", "mods/../x.dll", "mods/NUL/x.dll", "mods/folder./x.dll"] {
        assert!(!game_relative(path), "{path}");
    }
}

#[test]
fn a_conditional_rule_does_not_hide_a_pair_without_its_other_conditions() {
    let rules = parse_rules(br#"{"format":1,"rules":[{"id":"pair","when":[{"mod":"shroudforge:a"},{"mod":"shroudforge:b"},{"mod":"shroudforge:absent"}],"action":"warn","message":"m"}]}"#, RuleSource::Kiln).0;
    assert_eq!(curated_rule(&rules, &sf("a", Some(true)), &sf("b", Some(true))), None);
}

#[test]
fn place_accumulation_is_bounded_and_keeps_the_most_important_places() {
    let mut places = Vec::new();
    for i in 0..200 {
        add_place(&mut places, ClashPlace { how: ClashHow::Function, rva: format!("{i:#x}"), symbol: None, scan: None, feature: None });
        assert!(places.len() <= MAX_PLACES);
    }
    add_place(&mut places, ClashPlace { how: ClashHow::Needs, rva: "0x1000".into(), symbol: None, scan: None, feature: None });
    assert_eq!(places[0].how, ClashHow::Needs);
    assert_eq!(places.len(), MAX_PLACES);
}

#[test]
fn distinct_unmanaged_dlls_with_one_filename_are_not_one_module() {
    let (_t, dirs, install, p) = scratch("same-filename");
    let who = Attribution { dirs: Some(&dirs), game: &install.path, library: &[], profile: &p, pid: None };
    let row = |rva: &str, path: &str| CodePatchRow { rva: rva.into(), size: 5, by: format!("jmp to addon.dll+0x1 [{path}]"), ..Default::default() };
    let rows = [row("0x1000", "mods/unmanaged-a/addon.dll"), row("0x1100", "mods/unmanaged-b/addon.dll")];
    let (owners, sites) = sites(&rows, &|m| who.owner(m));
    assert_eq!(owners.len(), 2, "different module paths, not just different rows of the same DLL");
    let c = clashes(Inputs { owners, sites, functions: Some(&Functions(vec![(0x1000, 0x2000)])), symbols: None,
        foreign: &[], side: "client", rules: &[], reader: &|_| None }).clashes;
    assert_eq!(c.len(), 1);
    assert_ne!(c[0].a.name, c[0].b.name, "the notice must tell the folders apart");
    let rows = [row("0x1000", "mods/unmanaged-a/addon.dll"), row("0x1100", "MODS\\UNMANAGED-A\\addon.dll")];
    assert_eq!(super::sites(&rows, &|m| who.owner(m)).0.len(), 1, "one Windows module, with a different spelling");
    let rows = [row("0x1000", r"\\server\share\addon.dll"), row("0x1100", r"\\?\UNC\SERVER\SHARE\addon.dll")];
    assert_eq!(super::sites(&rows, &|m| who.owner(m)).0.len(), 1, "one UNC module, with a verbatim spelling");
    let rows = [row("0x1000", r"\\server\share\addon.dll"), row("0x1100", "server/share/addon.dll")];
    assert_eq!(super::sites(&rows, &|m| who.owner(m)).0.len(), 2, "an external UNC module is not a game-relative module");
}

#[test]
fn two_way_scan_conflicts_keep_the_feature_with_its_reader() {
    let scan = |id: &str, symbol: &str| ForeignFile { format: 1, id: id.into(), scans: vec![ForeignScan {
        name: format!("{id}Scan"), feature: format!("{id} feature"), pattern: "48 89".into(),
        kiln: BTreeMap::from([(symbol.into(), serde_json::Value::Null)]), ..Default::default()
    }], ..Default::default() };
    let c = clashes(Inputs { owners: vec![sf("a", Some(true)), sf("b", Some(true))],
        sites: vec![Site { rva: 0x2000, end: 0x2005, symbol: Some("ui/ForB".into()), jump: true, owner: 0 },
                    Site { rva: 0x1000, end: 0x1005, symbol: Some("ui/ForA".into()), jump: true, owner: 1 }],
        functions: None, symbols: None, foreign: &[scan("a", "ui/ForA"), scan("b", "ui/ForB")],
        side: "client", rules: &[], reader: &|_| None }).clashes;
    assert_eq!(c.len(), 1);
    assert_eq!(c[0].places[0].feature.as_deref(), Some(format!("{} feature", c[0].b.name).as_str()));
}

#[test]
fn acknowledged_pair_normalizes_order_persists_per_profile_and_invalidates_on_version_change() {
    let (_t, dirs, _install, p1) = scratch("ack-persist");
    let p2 = crate::profile::create(&dirs, "Other", None).unwrap();

    // Order-independent normalization regardless of argument order or casing
    let a = AcknowledgedClash::new("ShroudForge:Quiver-Spellbook", "1.2.0", "EML:Unified-Tweaks", "3.4.0").unwrap();
    let b = AcknowledgedClash::new("eml:unified-tweaks", "3.4.0", "shroudforge:quiver-spellbook", "1.2.0").unwrap();
    assert_eq!(a, b);
    assert_eq!(a.key, "eml:unified-tweaks|shroudforge:quiver-spellbook");
    assert_eq!((a.a_id.as_str(), a.a_version.as_str()), ("eml:unified-tweaks", "3.4.0"));
    assert_eq!((a.b_id.as_str(), a.b_version.as_str()), ("shroudforge:quiver-spellbook", "1.2.0"));

    // Persisted per profile
    let list = acknowledge_pair(&dirs, &p1.id, "shroudforge:quiver-spellbook", "1.2.0", "eml:unified-tweaks", "3.4.0").unwrap();
    assert_eq!(list, vec![a.clone()]);
    assert_eq!(list_acknowledged(&dirs, &p1.id).unwrap(), vec![a.clone()]);
    assert!(list_acknowledged(&dirs, &p2.id).unwrap().is_empty(), "other profile must stay unaffected");

    // Matches exact versions even when ForeignClash swaps a/b orientation
    let mk_clash = |v_quiver: &str, v_unified: &str| ForeignClash {
        key: "eml:unified-tweaks|shroudforge:quiver-spellbook".into(),
        a: ClashMod { kind: Some(ModKind::ShroudForge), id: Some("quiver-spellbook".into()), name: "Quiver".into(), modules: vec![], module_path: None, on: Some(true), version: Some(v_quiver.into()), engine_managed: false },
        b: ClashMod { kind: Some(ModKind::Eml), id: Some("unified-tweaks".into()), name: "Unified".into(), modules: vec![], module_path: None, on: Some(true), version: Some(v_unified.into()), engine_managed: false },
        how: ClashHow::Needs,
        places: vec![],
    };
    assert!(is_acknowledged(&mk_clash("1.2.0", "3.4.0"), &list));
    assert!(!is_acknowledged(&mk_clash("1.2.1", "3.4.0"), &list), "re-shows when mod A updates");
    assert!(!is_acknowledged(&mk_clash("1.2.0", "3.5.0"), &list), "re-shows when mod B updates");

    // A third mod clashing with one of the pair is NOT suppressed
    let third = ForeignClash {
        key: "eml:third-mod|shroudforge:quiver-spellbook".into(),
        a: ClashMod { kind: Some(ModKind::ShroudForge), id: Some("quiver-spellbook".into()), name: "Quiver".into(), modules: vec![], module_path: None, on: Some(true), version: Some("1.2.0".into()), engine_managed: false },
        b: ClashMod { kind: Some(ModKind::Eml), id: Some("third-mod".into()), name: "Third".into(), modules: vec![], module_path: None, on: Some(true), version: Some("1.0.0".into()), engine_managed: false },
        how: ClashHow::Bytes,
        places: vec![],
    };
    assert!(!is_acknowledged(&third, &list));

    // Re-acknowledging after version bump replaces the old entry without duplicates
    let updated = acknowledge_pair(&dirs, &p1.id, "eml:unified-tweaks", "3.5.0", "shroudforge:quiver-spellbook", "1.2.0").unwrap();
    assert_eq!(updated.len(), 1);
    assert!(is_acknowledged(&mk_clash("1.2.0", "3.5.0"), &updated));
    assert!(!is_acknowledged(&mk_clash("1.2.0", "3.4.0"), &updated));

    // Unacknowledge one pair, then clear all
    let with_two = acknowledge_pair(&dirs, &p1.id, "shroudforge:quiver-spellbook", "1.2.0", "eml:third-mod", "1.0.0").unwrap();
    assert_eq!(with_two.len(), 2);
    let after_one = unacknowledge_pair(&dirs, &p1.id, "eml:unified-tweaks|shroudforge:quiver-spellbook").unwrap();
    assert_eq!(after_one.len(), 1);
    assert_eq!(after_one[0].key, "eml:third-mod|shroudforge:quiver-spellbook");
    clear_acknowledged(&dirs, &p1.id).unwrap();
    assert!(list_acknowledged(&dirs, &p1.id).unwrap().is_empty());
}

#[test]
fn acknowledged_pair_validates_inputs_and_recovers_from_corrupt_file() {
    let (_t, dirs, _install, p) = scratch("ack-guard");
    for bad_pid in ["", "../escape", "a/b", "UPPER"] {
        assert!(list_acknowledged(&dirs, bad_pid).is_err(), "{bad_pid}");
        assert!(acknowledge_pair(&dirs, bad_pid, "eml:a", "1", "eml:b", "1").is_err(), "{bad_pid}");
        assert!(unacknowledge_pair(&dirs, bad_pid, "eml:a|eml:b").is_err(), "{bad_pid}");
        assert!(clear_acknowledged(&dirs, bad_pid).is_err(), "{bad_pid}");
    }
    assert!(AcknowledgedClash::new("", "1", "eml:b", "1").is_err());
    assert!(AcknowledgedClash::new("eml:a", "1", "eml:a", "1").is_err());
    assert!(AcknowledgedClash::new("eml:a|x", "1", "eml:b", "1").is_err());
    assert!(AcknowledgedClash::new("eml:a", "1\n2", "eml:b", "1").is_err());

    // Corrupt JSON on disk recovers cleanly as empty
    std::fs::write(dirs.profile(&p.id).join(ACK_FILE), b"{not valid json").unwrap();
    assert!(list_acknowledged(&dirs, &p.id).unwrap().is_empty());
    let saved = acknowledge_pair(&dirs, &p.id, "eml:a", "1.0", "eml:b", "2.0").unwrap();
    assert_eq!(saved.len(), 1);
}

#[test]
fn view_populates_clash_mod_versions_and_acknowledged_pairs() {
    let (_t, dirs, install, mut p) = scratch("ack-view");
    p.mods.shroudforge.push(crate::profile::ProfileMod { id: "quiver".into(), version: "1.0.0".into(), hash: format!("kdh1:{}", "a".repeat(64)), enabled: true });
    p.mods.eml.push(crate::profile::ProfileMod { id: "tweaks".into(), version: "2.0.0".into(), hash: format!("kdh1:{}", "b".repeat(64)), enabled: true });
    p = crate::profile::save(&dirs, &p).unwrap();

    let who = Attribution { dirs: Some(&dirs), game: &install.path, library: &[], profile: &p, pid: None };
    let q = who.known(ModKind::ShroudForge, "quiver", Some("quiver.dll")).unwrap();
    assert_eq!(q.version.as_deref(), Some("1.0.0"));
    let u = who.known(ModKind::Eml, "tweaks", Some("tweaks.dll")).unwrap();
    assert_eq!(u.version.as_deref(), Some("2.0.0"));

    acknowledge_pair(&dirs, &p.id, "shroudforge:quiver", "1.0.0", "eml:tweaks", "2.0.0").unwrap();
    let v = view(&dirs, &p, &install).unwrap();
    assert_eq!(v.acknowledged.len(), 1);
    assert_eq!(v.acknowledged[0].key, "eml:tweaks|shroudforge:quiver");
}

#[test]
fn acknowledged_pair_handles_none_vs_empty_version_case_self_pair_reversed_key_and_profile_delete() {
    let (_t, dirs, _install, p) = scratch("ack-edge");

    // Case-differing self-pair is rejected
    assert!(AcknowledgedClash::new("ShroudForge:Foo", "1.0", "shroudforge:foo", "2.0").is_err());
    assert!(AcknowledgedClash::new(" eml:bar ", "1.0", "EML:bar", "1.0").is_err());

    // None vs Some("") match equivalently; None -> Some("1.0") and Some("1.0") -> None/Some("") re-show
    let list = acknowledge_pair(&dirs, &p.id, "dll:a.dll", "", "eml:b", "1.0").unwrap();
    let mk_opt = |va: Option<&str>, vb: Option<&str>| ForeignClash {
        key: "dll:a.dll|eml:b".into(),
        a: ClashMod { kind: None, id: None, name: "a.dll".into(), modules: vec!["a.dll".into()], module_path: Some("a.dll".into()), on: None, version: va.map(Into::into), engine_managed: false },
        b: ClashMod { kind: Some(ModKind::Eml), id: Some("b".into()), name: "B".into(), modules: vec![], module_path: None, on: Some(true), version: vb.map(Into::into), engine_managed: false },
        how: ClashHow::Bytes,
        places: vec![],
    };
    assert!(is_acknowledged(&mk_opt(None, Some("1.0")), &list), "None matches empty acked version");
    assert!(is_acknowledged(&mk_opt(Some(""), Some("1.0")), &list), "Some(\"\") matches empty acked version");
    assert!(!is_acknowledged(&mk_opt(Some("0.1"), Some("1.0")), &list), "None -> Some(0.1) invalidates ack");
    assert!(!is_acknowledged(&mk_opt(None, None), &list), "Some(1.0) -> None invalidates ack");
    assert!(!is_acknowledged(&mk_opt(None, Some("")), &list), "Some(1.0) -> Some(\"\") invalidates ack");

    // Reversed key unacknowledges the normalized pair
    let after_rev = unacknowledge_pair(&dirs, &p.id, "eml:b|dll:a.dll").unwrap();
    assert!(after_rev.is_empty());
    assert!(!dirs.profile(&p.id).join(ACK_FILE).exists(), "ack file is removed when empty");

    // Missing profile cannot be unacked/cleared and leaves no orphan profile directory or .lock file
    assert!(unacknowledge_pair(&dirs, "nonexistent", "eml:a|eml:b").is_err());
    assert!(clear_acknowledged(&dirs, "nonexistent").is_err());
    assert!(!dirs.profile("nonexistent").exists(), "must not create orphan dir for missing profile");

    // Deleting the profile cleans up foreign-clashes-ok.json and rejects later ack ops without recreating the folder
    acknowledge_pair(&dirs, &p.id, "dll:a.dll", "", "eml:b", "1.0").unwrap();
    assert!(dirs.profile(&p.id).join(ACK_FILE).is_file());
    crate::profile::delete(&dirs, &p.id).unwrap();
    assert!(!dirs.profile(&p.id).exists(), "profile delete removes foreign-clashes-ok.json with profile folder");
    assert!(list_acknowledged(&dirs, &p.id).unwrap().is_empty());
    assert!(acknowledge_pair(&dirs, &p.id, "dll:a.dll", "", "eml:b", "1.0").is_err());
    assert!(unacknowledge_pair(&dirs, &p.id, "dll:a.dll|eml:b").is_err());
    assert!(clear_acknowledged(&dirs, &p.id).is_err());
    assert!(!dirs.profile(&p.id).exists(), "must not recreate deleted profile dir");
}

// ---- #343: pairs left to their engine; a Greeneye mod's own mod.json and its hot-reload shadow copies

const HOT_PID: u64 = 49220;
const OPT_IN: &str = r#", "kilnSharedFunctions": "engine""#;

/// A Greeneye mod.json as its author writes it; `extra` goes in at the top level.
fn greeneye_json(id: &str, name: &str, extra: &str) -> String {
    format!(r#"{{"id": "{id}", "name": "{name}", "version": "1.4.0", "dll": "{id}.dll", "side": "client"{extra}}}"#)
}

fn greeneye_folder(root: &Path, rel: &str, json: &str) -> PathBuf {
    let d = root.join(rel);
    std::fs::create_dir_all(&d).unwrap();
    std::fs::write(d.join("mod.json"), json).unwrap();
    d
}

fn who_at<'a>(dirs: &'a DataDirs, install: &'a GameInstall, p: &'a Profile, pid: Option<u64>) -> Attribution<'a> {
    Attribution { dirs: Some(dirs), game: &install.path, library: &[], profile: p, pid }
}

/// The owner of a module at `path` (game-relative or absolute), named as kiln-core writes a jump into it.
fn owner_at(who: &Attribution, path: &str) -> Option<ClashMod> {
    let file = path.rsplit(['/', '\\']).next().unwrap();
    who.owner(&patch_module(&format!("jmp to {file}+0x10 [{path}]")).unwrap())
}

fn ge(id: &str, managed: bool) -> ClashMod {
    ClashMod { kind: Some(ModKind::Greeneye), name: id.into(), modules: vec![format!("{id}.dll")], engine_managed: managed, ..sf(id, Some(true)) }
}

fn site(owner: usize, rva: u64, size: u64) -> Site {
    Site { rva, end: rva + size, symbol: None, jump: true, owner }
}

/// The pairs of `owners` and `sites` with one game function at 0x1000..0x2000 and another at 0x3000..0x4000.
fn pairs_of(owners: Vec<ClashMod>, sites: Vec<Site>, foreign: &[ForeignFile], symbols: Option<&HashMap<String, u64>>, rules: &[SourcedRule]) -> Pairs {
    let f = Functions(vec![(0x1000, 0x2000), (0x3000, 0x4000)]);
    clashes(Inputs { owners, sites, functions: Some(&f), symbols, foreign, side: "client", rules, reader: &|_| None })
}

#[test]
fn shadow_copy_names_and_greeneyes_flat_key_search() {
    assert_eq!(hot_name("air-time.49220.1.dll"), Some(("air-time", 49220, 1)));
    assert_eq!(hot_name("Air.Time.4294967295.4294967295.DLL"), Some(("Air.Time", u32::MAX as u64, u32::MAX)), "a dotted stem; 32-bit numbers");
    for bad in ["air-time.dll", "air-time.49220.dll", "air-time.49220.0.dll", "air-time.0.1.dll", "air-time.49220.01.dll",
                "air-time.049220.1.dll", "air-time.49220.x.dll", "air-time.49220.-1.dll", "air-time.+49220.1.dll",
                "air-time.4294967296.1.dll", "air-time.49220.4294967296.dll", "air-time.49220.1.exe", ".49220.1.dll",
                "air-time.49220.1.dll.bak", "air-time..1.dll", ""] {
        assert_eq!(hot_name(bad), None, "{bad}");
    }
    let flat = |json: &[u8], key: &str| greeneye_flat(json, key).map(|v| String::from_utf8(v).unwrap());
    assert_eq!(flat(br#"{"id": "air-time"}"#, "id").as_deref(), Some("air-time"));
    assert_eq!(flat(b"{\"id\"\n :\t\r\n\"x\"}", "id").as_deref(), Some("x"));
    assert_eq!(flat(br#"{"id": "a\"b\\c\n"}"#, "id").as_deref(), Some("a\"b\\cn"), "\\x reads as x, as Greeneye's loop does");
    assert_eq!(flat(b"{\"id\": \"ab\0cd\"}", "id").as_deref(), Some("ab"), "a NUL ends the C string");
    assert_eq!(flat(br#"{"about": {"id": "town-portals"}, "id": "air-time"}"#, "id").as_deref(), Some("town-portals"), "the first anywhere");
    assert_eq!(flat(br#"{"name": "id", "id": "z"}"#, "id").as_deref(), Some("z"), "a value \"id\" then the next ':'");
    assert_eq!(flat(br#"{"id": 5}"#, "id"), None);
    assert_eq!(flat(br#"{"dll": "x.dll"}"#, "id"), None);
    assert_eq!(flat(br#"{"id" "x"}"#, "id"), None);
    assert_eq!(flat(br#"{"id": "unterminated"#, "id").as_deref(), Some("unterminated"));
    for (name, ok) in [("air-time.dll", true), ("AIR.DLL", true), ("x.dll", true), (".dll", false), ("air-time", false),
                       ("bin/air-time.dll", false), ("bin\\air-time.dll", false), ("C:air.dll", false), ("air.dll.", false),
                       ("nul.dll", false), ("a\u{1}.dll", false)] {
        assert_eq!(is_dll_file_name(name), ok, "{name}");
    }
}

#[test]
fn a_greeneye_shadow_copy_is_its_mod_across_starts() {
    let (_t, dirs, install, mut p) = scratch("hot-own");
    let game = install.path.clone();
    greeneye_folder(&game, "greeneye/air-time", &greeneye_json("air-time", "Air Time", OPT_IN));
    let seen = |o: &ClashMod| (o.key(), o.name.clone(), o.version.clone(), o.on, o.engine_managed);
    let want = ("greeneye:air-time".to_string(), "Air Time".to_string(), Some("1.4.0".to_string()), None, true);
    {
        let who = who_at(&dirs, &install, &p, Some(HOT_PID));
        let o = owner_at(&who, "greeneye/air-time/.hot/air-time.49220.1.dll").unwrap();
        assert_eq!(seen(&o), want);
        assert_eq!(o.modules, ["air-time.dll", "air-time.49220.1.dll"], "compat rules' module globs still see the real DLL");
        assert_eq!(o.module_path, None);
        // the DLL itself (hot reload off): the same mod
        let o = owner_at(&who, "greeneye/air-time/air-time.dll").unwrap();
        assert_eq!((seen(&o), o.modules.clone()), (want.clone(), vec!["air-time.dll".to_string()]));
        // the path as kiln-core writes it for a module below the game, absolute
        let abs = game.join("greeneye").join("air-time").join(".hot").join("air-time.49220.1.dll");
        assert_eq!(seen(&owner_at(&who, &abs.display().to_string()).unwrap()), want);
    }
    // the next launch: another process, a later generation: the same mod, the same key
    let who = who_at(&dirs, &install, &p, Some(51004));
    assert_eq!(seen(&owner_at(&who, "greeneye/air-time/.hot/air-time.51004.3.dll").unwrap()), want);
    // a mod the profile has: its switch and its version, still the engine's
    p.mods.greeneye.push(ProfileMod { id: "air-time".into(), version: "1.3.9".into(), hash: format!("kdh1:{}", "d".repeat(64)), enabled: true });
    let who = who_at(&dirs, &install, &p, Some(HOT_PID));
    let o = owner_at(&who, "greeneye/air-time/.hot/air-time.49220.2.dll").unwrap();
    assert_eq!((o.key(), o.on, o.version.as_deref(), o.engine_managed), ("greeneye:air-time".into(), Some(true), Some("1.3.9"), true));
    assert_eq!(o.modules, ["air-time.dll", "air-time.49220.2.dll"]);
    // no opt-in: the same mod, by name, but nothing is left to the engine
    std::fs::write(game.join("greeneye/air-time/mod.json"), greeneye_json("air-time", "Air Time", "")).unwrap();
    let o = owner_at(&who, "greeneye/air-time/.hot/air-time.49220.2.dll").unwrap();
    assert_eq!((o.key(), o.engine_managed), ("greeneye:air-time".into(), false));
}

#[test]
fn an_uncertain_greeneye_module_keeps_its_warning() {
    let (t, dirs, install, p) = scratch("hot-reject");
    let game = install.path.clone();
    let outside = t.0.join("outside");
    let folder = greeneye_folder(&game, "greeneye/air-time", &greeneye_json("air-time", "Air Time", OPT_IN));
    let unknown_at = |who: &Attribution, path: &str| {
        let o = owner_at(who, path).unwrap();
        assert_eq!((o.kind, o.engine_managed), (None, false), "{path}: {o:?}");
        o
    };
    let who = who_at(&dirs, &install, &p, Some(HOT_PID));
    for path in [
        "greeneye/air-time/.hot/air-time.1234.1.dll",          // another process's copy
        "greeneye/air-time/.hot/town-portals.49220.1.dll",     // another stem
        "greeneye/air-time/.hot/air-time.49220.dll",           // malformed generations
        "greeneye/air-time/.hot/air-time.49220.0.dll",
        "greeneye/air-time/.hot/air-time.49220.01.dll",
        "greeneye/air-time/.hot/air-time.49220.x.dll",
        "greeneye/air-time/.hot/air-time.49220.4294967296.dll",
        "greeneye/air-time/.hot/air-time.dll",                 // the DLL's own name in .hot is no shadow copy
        "greeneye/air-time/helper.dll",                        // a helper DLL: not the one mod.json names
        "greeneye/air-time/bin/air-time.dll",                  // not in the mod's folder
    ] {
        let o = unknown_at(&who, path);
        assert!(o.name.starts_with(path.rsplit('/').next().unwrap()), "{o:?}");
    }
    // a start without a process id cannot own a shadow copy
    unknown_at(&who_at(&dirs, &install, &p, None), "greeneye/air-time/.hot/air-time.49220.1.dll");
    // the manifest does not name this folder: the folder's name guesses nothing (no profile mod of that name)
    greeneye_folder(&game, "greeneye/airtime", &greeneye_json("air-time", "Air Time", OPT_IN));
    unknown_at(&who, "greeneye/airtime/air-time.dll");
    unknown_at(&who, "greeneye/airtime/.hot/air-time.49220.1.dll");
    // a manifest whose id is no Kiln id, even though it names its folder
    greeneye_folder(&game, "greeneye/Air Time", &greeneye_json("Air Time", "Air Time", OPT_IN));
    unknown_at(&who, "greeneye/Air Time/Air Time.dll");
    // what Greeneye's flat key search reads differs from the top-level value: whose mod this is is uncertain
    for json in [
        format!(r#"{{"about": {{"id": "town-portals"}}, "id": "air-time", "dll": "air-time.dll"{OPT_IN}}}"#),
        format!("{{ /* \"id\": \"town-portals\" */ \"id\": \"air-time\", \"dll\": \"air-time.dll\"{OPT_IN}}}"),
        format!(r#"{{"id": "air-time", "id": "town-portals", "dll": "air-time.dll"{OPT_IN}}}"#),
        format!(r#"{{"id": "air-time", "build": {{"dll": "debug.dll"}}, "dll": "air-time.dll"{OPT_IN}}}"#),
        format!(r#"{{"name": "x", "dll": "air-time.dll"{OPT_IN}}}"#),                          // no id (Greeneye: the folder's)
        format!(r#"{{"id": "air-time", "dll": "bin/air-time.dll"{OPT_IN}}}"#),                // no bare file name
        format!(r#"{{"id": "air-time", "dll": "air-time"{OPT_IN}}}"#),
        // Kiln wrote it (a bare DLL's import)
        format!(r#"{{"id": "air-time", "dll": "air-time.dll", "description": "Generated by Kiln from air-time.dll"{OPT_IN}}}"#),
        // larger than 64 KiB
        format!(r#"{{"id": "air-time", "dll": "air-time.dll", "pad": "{}"{OPT_IN}}}"#, "x".repeat(64 << 10)),
        "[1]".to_string(),
        "{".to_string(),
    ] {
        std::fs::write(folder.join("mod.json"), &json).unwrap();
        unknown_at(&who, "greeneye/air-time/air-time.dll");
        unknown_at(&who, "greeneye/air-time/.hot/air-time.49220.1.dll");
    }
    // UTF-16 text: Kiln could parse it, Greeneye's byte search finds no "id" in it
    let utf16: Vec<u8> = [0xFF, 0xFE].into_iter().chain(greeneye_json("air-time", "Air Time", OPT_IN).encode_utf16().flat_map(u16::to_le_bytes)).collect();
    std::fs::write(folder.join("mod.json"), utf16).unwrap();
    unknown_at(&who, "greeneye/air-time/air-time.dll");
    // a UTF-8 BOM is no problem for either
    std::fs::write(folder.join("mod.json"), format!("\u{feff}{}", greeneye_json("air-time", "Air Time", OPT_IN))).unwrap();
    assert!(owner_at(&who, "greeneye/air-time/air-time.dll").unwrap().engine_managed);
    let _ = &outside;
    // opt-ins that are not: another value, another type, another case, one of two
    for extra in [r#", "kilnSharedFunctions": "Engine""#, r#", "kilnSharedFunctions": "engine ""#, r#", "kilnSharedFunctions": true"#,
                  r#", "kilnSharedFunctions": ["engine"]"#, r#", "kilnsharedfunctions": "engine""#, r#", "kilnSharedFunctions": "kiln""#,
                  r#", "kilnSharedFunctions": "engine", "kilnSharedFunctions": "none""#, r#", "options": {"kilnSharedFunctions": "engine"}"#] {
        std::fs::write(folder.join("mod.json"), greeneye_json("air-time", "Air Time", extra)).unwrap();
        let o = owner_at(&who, "greeneye/air-time/air-time.dll").unwrap();
        assert_eq!((o.key(), o.engine_managed), ("greeneye:air-time".into(), false), "{extra}");
    }
    #[cfg(unix)]
    {
        // a linked folder: out of the game, or inside it
        greeneye_folder(&outside, "linked", &greeneye_json("linked", "Linked", OPT_IN));
        std::os::unix::fs::symlink(outside.join("linked"), game.join("greeneye/linked")).unwrap();
        unknown_at(&who, "greeneye/linked/linked.dll");
        greeneye_folder(&game, "elsewhere/inner", &greeneye_json("inner", "Inner", OPT_IN));
        std::os::unix::fs::symlink(game.join("elsewhere/inner"), game.join("greeneye/inner")).unwrap();
        unknown_at(&who, "greeneye/inner/inner.dll");
        // a linked mod.json, even to the mod's own text inside the game
        std::fs::create_dir_all(game.join("greeneye/linkfile")).unwrap();
        std::fs::write(game.join("elsewhere/linkfile.json"), greeneye_json("linkfile", "L", OPT_IN)).unwrap();
        std::os::unix::fs::symlink(game.join("elsewhere/linkfile.json"), game.join("greeneye/linkfile/mod.json")).unwrap();
        unknown_at(&who, "greeneye/linkfile/linkfile.dll");
        // the greeneye folder itself linked out of the game
        std::fs::remove_dir_all(game.join("greeneye")).unwrap();
        greeneye_folder(&outside, "greeneye/air-time", &greeneye_json("air-time", "Air Time", OPT_IN));
        std::os::unix::fs::symlink(outside.join("greeneye"), game.join("greeneye")).unwrap();
        unknown_at(&who, "greeneye/air-time/air-time.dll");
    }
}

#[test]
fn kilns_copies_of_a_greeneye_mod_and_their_shadow_copies() {
    let (_t, dirs, install, mut p) = scratch("hot-certain");
    p.mods.greeneye.push(ProfileMod { id: "air-time".into(), version: "1.4.0".into(), hash: format!("kdh1:{}", "e".repeat(64)), enabled: true });
    let game = install.path.clone();
    let who = who_at(&dirs, &install, &p, Some(HOT_PID));
    let seen = |o: Option<ClashMod>| o.map(|o| (o.key(), o.on, o.engine_managed, o.modules.iter().any(|m| m == "air-time.dll")));
    let managed = Some(("greeneye:air-time".to_string(), Some(true), true, true));
    // Kiln's copy in greeneye/ (its marker)
    let copy = greeneye_folder(&game, "greeneye/air-time", &greeneye_json("air-time", "Air Time", OPT_IN));
    marker(&game, "greeneye/air-time", ModKind::Greeneye, "air-time");
    assert_eq!(seen(owner_at(&who, "greeneye/air-time/.hot/air-time.49220.1.dll")), managed);
    assert_eq!(seen(owner_at(&who, "greeneye/air-time/air-time.dll")), managed);
    let o = owner_at(&who, "greeneye/air-time/.hot/air-time.49220.1.dll").unwrap();
    assert_eq!(o.modules, ["air-time.49220.1.dll", "air-time.dll"]);
    // the marker says whose: named the same, but another process's copy and helper DLLs are never left to the engine
    for path in ["greeneye/air-time/.hot/air-time.1234.1.dll", "greeneye/air-time/helper.dll", "greeneye/air-time/bin/air-time.dll",
                 "greeneye/air-time/.hot/air-time.49220.x.dll"] {
        let o = owner_at(&who, path).unwrap();
        assert_eq!((o.key(), o.engine_managed), ("greeneye:air-time".into(), false), "{path}");
    }
    // Copy mode's copy
    let cm = format!("kiln/profiles/{}/greeneye/air-time", p.id);
    greeneye_folder(&game, &cm, &greeneye_json("air-time", "Air Time", OPT_IN));
    assert_eq!(seen(owner_at(&who, &format!("{cm}/.hot/air-time.49220.2.dll"))), managed);
    assert_eq!(seen(owner_at(&who, &format!("{cm}/air-time.dll"))), managed);
    assert_eq!(owner_at(&who, &format!("{cm}/sub/air-time.dll")).map(|o| o.engine_managed), Some(false));
    // the Library entry
    let lib = greeneye_folder(&dirs.library(), "greeneye/air-time/1.4.0+eeeeeeee", &greeneye_json("air-time", "Air Time", OPT_IN));
    assert_eq!(seen(owner_at(&who, &lib.join(".hot").join("air-time.49220.1.dll").display().to_string())), managed);
    assert_eq!(seen(owner_at(&who, &lib.join("air-time.dll").display().to_string())), managed);
    assert_eq!(owner_at(&who, &lib.join(".hot").join("air-time.7.1.dll").display().to_string()).map(|o| o.engine_managed), Some(false));
    // a manifest Greeneye reads another id from: the copy is still Kiln's mod, nothing is left to the engine
    std::fs::write(copy.join("mod.json"), format!(r#"{{"x": {{"id": "y"}}, "id": "air-time", "dll": "air-time.dll"{OPT_IN}}}"#)).unwrap();
    let o = owner_at(&who, "greeneye/air-time/.hot/air-time.49220.1.dll").unwrap();
    assert_eq!((o.key(), o.engine_managed, o.modules.clone()), ("greeneye:air-time".into(), false, vec!["air-time.49220.1.dll".to_string()]));
    // other kinds never read a mod.json for this
    marker(&game, "mods/sf-mod", ModKind::ShroudForge, "sf-mod");
    greeneye_folder(&game, "mods/sf-mod", &greeneye_json("sf-mod", "SF", OPT_IN));
    assert_eq!(owner_at(&who, "mods/sf-mod/sf-mod.dll").map(|o| o.engine_managed), Some(false));
}

#[test]
fn pairs_left_to_their_engine_and_pairs_that_stay() {
    let one_fn = |a: ClashMod, b: ClashMod| pairs_of(vec![a, b], vec![site(0, 0x1000, 5), site(1, 0x1010, 5)], &[], None, &[]);
    // both opted in, disjoint, one function: left to Greeneye
    let p = one_fn(ge("air-time", true), ge("town-portals", true));
    assert!(p.clashes.is_empty() && p.curated.is_empty(), "{p:?}");
    assert_eq!(p.engine_managed.iter().map(|c| (c.key.as_str(), c.how)).collect::<Vec<_>>(), [("greeneye:air-time|greeneye:town-portals", ClashHow::Function)]);
    // one side not opted in (or uncertain): the warning
    for (a, b) in [(true, false), (false, true), (false, false)] {
        let p = one_fn(ge("air-time", a), ge("town-portals", b));
        assert_eq!((p.clashes.len(), p.engine_managed.len()), (1, 0), "{a} {b}");
    }
    // two engines, even both opted in; DLLs of no known engine
    let sf_on = ClashMod { engine_managed: true, ..sf("better-chests", Some(true)) };
    assert_eq!(one_fn(ge("air-time", true), sf_on).clashes.len(), 1);
    let dll = |n: &str| ClashMod { kind: None, id: None, name: n.into(), modules: vec![n.into()], module_path: None, on: None, version: None, engine_managed: true };
    assert_eq!(one_fn(dll("a.dll"), dll("b.dll")).clashes.len(), 1);
    // overlapping bytes besides the shared function: the warning, with every place
    let p = pairs_of(vec![ge("air-time", true), ge("town-portals", true)],
        vec![site(0, 0x1000, 5), site(1, 0x1002, 5), site(0, 0x3000, 5), site(1, 0x3010, 5)], &[], None, &[]);
    assert_eq!((p.clashes.len(), p.engine_managed.len()), (1, 0));
    assert_eq!(p.clashes[0].how, ClashHow::Bytes);
    assert!(p.clashes[0].places.iter().any(|x| x.how == ClashHow::Function));
    // a patch on bytes the other looks for when it starts: the warning
    let scan = ForeignFile { format: 1, id: "town-portals".into(), scans: vec![ForeignScan {
        name: "PortalUi".into(), pattern: "48 89 5C 24 08".into(), feature: "its portal list".into(),
        kiln: BTreeMap::from([("ui/PortalList".into(), serde_json::Value::Null)]), ..Default::default()
    }], ..Default::default() };
    let symbols = HashMap::from([("ui/PortalList".to_string(), 0x1000u64)]);
    let p = pairs_of(vec![ge("air-time", true), ge("town-portals", true)], vec![site(0, 0x1000, 5), site(1, 0x1010, 5)], &[scan], Some(&symbols), &[]);
    assert_eq!((p.clashes.len(), p.engine_managed.len(), p.clashes[0].how), (1, 0, ClashHow::Needs));
    // a compat rule's pair: the rule says it
    let rules = parse_rules(br#"{"format":1,"rules":[{"id":"ge","when":[{"mod":"greeneye:air-time"},{"mod":"greeneye:town-portals"}],"action":"warn","message":"m"}]}"#, RuleSource::Kiln).0;
    let p = pairs_of(vec![ge("air-time", true), ge("town-portals", true)], vec![site(0, 0x1000, 5), site(1, 0x1010, 5)], &[], None, &rules);
    assert_eq!((p.clashes.len(), p.engine_managed.len(), p.curated.len()), (0, 0, 1));
    // switched off since: neither list
    let p = one_fn(ge("air-time", true), ClashMod { on: Some(false), ..ge("town-portals", true) });
    assert_eq!(p, Pairs::default());
}

#[test]
fn one_uncertain_module_makes_its_mod_uncertain_whatever_the_order() {
    let row = |rva: &str, path: &str| CodePatchRow { rva: rva.into(), size: 5, by: format!("jmp to {}+0x10 [{path}]", path.rsplit('/').next().unwrap()), ..Default::default() };
    let owner = |m: &PatchModule| {
        let id = parts(&m.path)[1].to_string();
        Some(ClashMod { modules: vec![m.file.clone()], ..ge(&id, m.file != "helper.dll") })
    };
    for rows in [
        vec![row("0x1000", "greeneye/air-time/air-time.dll"), row("0x1100", "greeneye/air-time/helper.dll"), row("0x1200", "greeneye/town-portals/town-portals.dll")],
        vec![row("0x1100", "greeneye/air-time/helper.dll"), row("0x1000", "greeneye/air-time/air-time.dll"), row("0x1200", "greeneye/town-portals/town-portals.dll")],
    ] {
        let (owners, sites) = sites(&rows, &owner);
        assert_eq!(owners.iter().map(|o| (o.id.as_deref().unwrap(), o.engine_managed)).collect::<Vec<_>>(), [("air-time", false), ("town-portals", true)]);
        let p = pairs_of(owners, sites, &[], None, &[]);
        assert_eq!((p.clashes.len(), p.engine_managed.len()), (1, 0));
    }
}

#[test]
fn two_generations_of_one_mod_are_one_owner() {
    let (_t, dirs, install, p) = scratch("hot-generations");
    greeneye_folder(&install.path, "greeneye/air-time", &greeneye_json("air-time", "Air Time", OPT_IN));
    greeneye_folder(&install.path, "greeneye/town-portals", &greeneye_json("town-portals", "Town Portals", OPT_IN));
    let who = who_at(&dirs, &install, &p, Some(HOT_PID));
    let row = |rva: &str, path: &str| CodePatchRow { rva: rva.into(), size: 5, by: format!("jmp to {}+0x10 [{path}]", path.rsplit('/').next().unwrap()), ..Default::default() };
    let rows = [
        row("0x1000", "greeneye/air-time/.hot/air-time.49220.1.dll"),
        row("0x1002", "greeneye/air-time/.hot/air-time.49220.2.dll"), // the reload's generation, over the first one's bytes
        row("0x1100", "greeneye/town-portals/town-portals.dll"),
    ];
    let (owners, sites) = sites(&rows, &|m| who.owner(m));
    assert_eq!(owners.len(), 2, "{owners:?}");
    assert_eq!(owners[0].modules, ["air-time.dll", "air-time.49220.1.dll", "air-time.49220.2.dll"]);
    let p = pairs_of(owners, sites, &[], None, &[]);
    assert!(p.clashes.is_empty(), "no pair with itself: {p:?}");
    assert_eq!(p.engine_managed.iter().map(|c| (c.a.name.as_str(), c.b.name.as_str())).collect::<Vec<_>>(), [("Air Time", "Town Portals")]);
}

#[test]
fn pairs_left_to_their_engine_never_crowd_out_warnings() {
    // 13 opted-in Greeneye mods in one function and 13 ShroudForge mods in another: 78 pairs each
    let mut owners: Vec<ClashMod> = (0..13).map(|i| ge(&format!("ge-{i:02}"), true)).collect();
    owners.extend((0..13).map(|i| sf(&format!("sf-{i:02}"), Some(true))));
    let sites = (0..26).map(|i| site(i, (if i < 13 { 0x1000 } else { 0x3000 }) + 8 * i as u64, 4)).collect();
    let p = pairs_of(owners, sites, &[], None, &[]);
    assert_eq!((p.clashes.len(), p.engine_managed.len()), (MAX_CLASHES, MAX_CLASHES));
    assert!(p.clashes.iter().all(|c| c.key.starts_with("shroudforge:")), "every warning is a ShroudForge pair");
    assert!(p.engine_managed.iter().all(|c| c.a.kind == Some(ModKind::Greeneye) && c.b.kind == Some(ModKind::Greeneye)));
}

#[test]
fn the_view_leaves_a_greeneye_pair_to_greeneye_until_a_mod_stops_saying_so() {
    let (_t, dirs, install, mut p) = scratch("engine-view");
    p.mods.greeneye.push(ProfileMod { id: "town-portals".into(), version: "2.0.1".into(), hash: format!("kdh1:{}", "f".repeat(64)), enabled: true });
    let game = install.path.clone();
    greeneye_folder(&game, "greeneye/air-time", &greeneye_json("air-time", "Air Time", OPT_IN));
    let tp = greeneye_folder(&game, "greeneye/town-portals", &greeneye_json("town-portals", "Town Portals", OPT_IN));
    let hooks = serde_json::json!({"format": 1, "generated": "2026-12-18T05:00:00Z", "pid": HOT_PID, "targets": [], "codePatches": {
        "available": true, "total": 3, "rows": [
            {"rva": "0x1000", "size": 5, "by": "jmp to air-time.49220.1.dll+0x10 [greeneye/air-time/.hot/air-time.49220.1.dll]"},
            {"rva": "0x1040", "size": 14, "by": "jmp to town-portals.dll+0x20 [greeneye/town-portals/town-portals.dll]", "symbol": "ui/PortalList"},
            {"rva": "0x1080", "size": 5, "by": "call redirected to town-portals.dll+0x30 [greeneye/town-portals/town-portals.dll]"},
        ]}});
    let exe = crate::pe::build_test_exe_with_functions(&[(0x1000, 0x1100)]);
    put_start(&game, &exe, &serde_json::to_vec(&hooks).unwrap(), HOT_PID, &p);
    let v = view(&dirs, &p, &install).unwrap();
    assert!(v.clashes.is_empty(), "{v:?}");
    assert_eq!(v.engine_managed.len(), 1);
    let c = &v.engine_managed[0];
    assert_eq!((c.key.as_str(), c.how, c.a.name.as_str(), c.b.name.as_str()), ("greeneye:air-time|greeneye:town-portals", ClashHow::Function, "Air Time", "town-portals"));
    assert_eq!((c.a.on, c.b.on, c.b.version.as_deref()), (None, Some(true), Some("2.0.1")));
    let json = serde_json::to_value(&v).unwrap();
    assert_eq!(json["engineManaged"][0]["a"]["engineManaged"], true);
    assert_eq!(json["engineManaged"][0]["b"]["engineManaged"], true);
    assert_eq!(json["clashes"], serde_json::json!([]));
    assert!(json.get("engine_managed").is_none() && !json.to_string().contains("engine_managed"));
    // the launcher's line for it
    let line = engine_managed_note(Some("note-test-1"), &v.engine_managed).unwrap();
    assert!(line.starts_with("left to greeneye: Air Time + town-portals (0x1000)"), "{line}");
    assert_eq!(engine_managed_note(Some("note-test-1"), &v.engine_managed), None, "once per start");
    assert!(engine_managed_note(Some("note-test-2"), &v.engine_managed).is_some());
    assert_eq!(engine_managed_note(Some("note-test-3"), &[]), None);
    // Town Portals no longer says so: the warning is back, nothing left to the engine
    std::fs::write(tp.join("mod.json"), greeneye_json("town-portals", "Town Portals", "")).unwrap();
    let v = view(&dirs, &p, &install).unwrap();
    assert!(v.engine_managed.is_empty());
    assert_eq!(v.clashes.iter().map(|c| (c.key.as_str(), c.how)).collect::<Vec<_>>(), [("greeneye:air-time|greeneye:town-portals", ClashHow::Function)]);
    let json = serde_json::to_value(&v).unwrap();
    assert!(json.get("engineManaged").is_none(), "left out when empty");
    assert_eq!(json["clashes"][0]["a"]["engineManaged"], true);
    assert!(json["clashes"][0]["b"].get("engineManaged").is_none(), "false is left out");
    // a later start's process: the old shadow copy is no longer certainly Air Time's, so the warning names the DLL
    std::fs::write(tp.join("mod.json"), greeneye_json("town-portals", "Town Portals", OPT_IN)).unwrap();
    let mut later = hooks.clone();
    later["pid"] = 51004.into();
    put_start(&game, &exe, &serde_json::to_vec(&later).unwrap(), 51004, &p);
    let v = view(&dirs, &p, &install).unwrap();
    assert!(v.engine_managed.is_empty());
    assert_eq!(v.clashes.len(), 1);
    assert_eq!(v.clashes[0].a.kind.or(v.clashes[0].b.kind), Some(ModKind::Greeneye));
    assert!([&v.clashes[0].a, &v.clashes[0].b].iter().any(|m| m.kind.is_none() && m.name.starts_with("air-time.49220.1.dll")));
}

#[test]
fn the_launcher_line_is_one_bounded_line() {
    let c = |a: &str, b: &str, sym: Option<&str>| ForeignClash {
        key: format!("greeneye:{a}|greeneye:{b}"), a: ClashMod { name: format!("{a}\nInjected"), ..ge(a, true) }, b: ge(b, true), how: ClashHow::Function,
        places: vec![ClashPlace { how: ClashHow::Function, rva: "0x2dbe24".into(), symbol: sym.map(Into::into), scan: None, feature: None }],
    };
    let many: Vec<_> = (0..40).map(|i| c(&format!("m{i:02}"), &"n".repeat(300), Some("ui/X"))).collect();
    let line = engine_managed_note(Some("note-test-bounded"), &many).unwrap();
    assert!(!line.contains('\n') && line.chars().count() <= MAX_NOTE, "{}", line.len());
    assert!(line.starts_with("left to greeneye: m00 Injected + "));
    let few = [c("air-time", "town-portals", Some("ui/PortalList"))];
    let line = engine_managed_note(Some("note-test-few"), &few).unwrap();
    assert_eq!(line, "left to greeneye: air-time Injected + town-portals (ui/PortalList) (start of note-test-few)");
}
