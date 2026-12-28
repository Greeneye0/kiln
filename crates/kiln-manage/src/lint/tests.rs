// Unit tests of the lint driver; the file-based suites are in crates/kiln-manage/tests/lint.rs.
use super::*;

#[test]
fn every_schema_of_the_index_is_embedded() {
    let e = embedded();
    assert!(e.index.len() >= 8);
    for row in &e.index {
        assert!(e.schemas.doc(&row.schema).is_some_and(|d| d.is_object()), "{} is not embedded", row.schema);
    }
}

#[test]
fn file_names_map_to_schemas() {
    let k = |p: &str| schema_for(Path::new(p)).map(|e| e.kind);
    assert_eq!(k("mods/x/kiln.mod.json").as_deref(), Some("manifest"));
    assert_eq!(k("mods/x/kiln.programs.json").as_deref(), Some("programs"));
    assert_eq!(k("mods/x/content/a.json").as_deref(), Some("content"));
    assert_eq!(k("mods/x/assets/assets.json").as_deref(), Some("assets"));
    assert_eq!(k("mods/x/assets/cook.json").as_deref(), Some("cook"));
    assert_eq!(k("mods/x/assets/player-states.json").as_deref(), Some("playerstates"));
    assert_eq!(k("mods/x/assets/cooked/player-states.json"), None); // what the cook writes is not the author's file
    assert_eq!(k("mods/x/impact/cook.json").as_deref(), Some("cook"));
    assert_eq!(k("mods/x/impact/natives.json").as_deref(), Some("natives"));
    assert_eq!(k("mods/x/native.json").as_deref(), Some("native"));
    assert_eq!(k("game/kiln/config/native.json"), None);
    assert_eq!(k("hut.kschem").as_deref(), Some("schematic"));
    assert_eq!(k("mods/x/mod-values/fishing.json").as_deref(), Some("mod-values"));
    assert_eq!(k("mods/x/mod-values/sub/fishing.json"), None); // Kiln.ModValues reads the folder itself, not below it
}

/// A mod folder with these mod-values files, linted whole: (file, code, pointer, severity) of each finding at warning or above.
fn mod_values_findings(name: &str, files: &[(&str, String)]) -> Vec<(String, String, String, Severity)> {
    let dir = std::env::temp_dir().join(format!("kiln-lint-mv-{name}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(dir.join("mod-values")).unwrap();
    std::fs::write(dir.join("kiln.mod.json"), r#"{"id":"mv-test","name":"MV test","version":"1.0.0","apiVersion":"0.2","side":"both","clients":"mod","license":"MIT"}"#).unwrap();
    for (f, text) in files {
        std::fs::write(dir.join(f), text).unwrap();
    }
    let r = lint_paths(std::slice::from_ref(&dir), &LintOptions { no_catalog: true, ..Default::default() });
    let out = r
        .diagnostics
        .iter()
        .filter(|d| d.severity >= Severity::Warning)
        .map(|d| (Path::new(&d.file).file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default(), d.code.clone(), d.pointer.clone().unwrap_or_default(), d.severity))
        .collect();
    std::fs::remove_dir_all(&dir).unwrap();
    out
}

fn values(defs: &str) -> String {
    format!(r#"{{"format":1,"values":{{{defs}}}}}"#)
}

fn has(found: &[(String, String, String, Severity)], code: &str, pointer: &str) -> bool {
    found.iter().any(|(_, c, p, s)| c == code && p == pointer && *s == Severity::Error)
}

#[test]
fn mod_values_example_lints_clean() {
    let example = include_str!("../../../../schema/examples/kiln-mod-values.json").to_string();
    assert_eq!(mod_values_findings("example", &[("mod-values/fishing.json", example)]), vec![]);
}

#[test]
fn mod_values_numbers_are_64_bit_strings() {
    let f = mod_values_findings("numbers", &[("mod-values/n.json", values(concat!(
        r#""edges":{"kind":"counter","label":"E","min":"-9223372036854775808","max":"9223372036854775807"},"#,
        r#""over":{"kind":"counter","label":"O","max":"9223372036854775808"},"#,
        r#""under":{"kind":"counter","label":"U","min":"-9223372036854775809"},"#,
        r#""plus":{"kind":"counter","label":"P","max":"+5"},"#,
        r#""zeros":{"kind":"counter","label":"Z","max":"007"},"#,
        r#""number":{"kind":"counter","label":"N","max":5}"#)))]);
    assert!(has(&f, "KL350", "/values/over/max"), "{f:?}");
    assert!(has(&f, "KL350", "/values/under/min"), "{f:?}");
    assert!(has(&f, "KL106", "/values/plus/max"), "{f:?}");
    assert!(has(&f, "KL106", "/values/zeros/max"), "{f:?}");
    assert!(has(&f, "KL101", "/values/number/max"), "{f:?}");
    assert!(!f.iter().any(|x| x.2.starts_with("/values/edges")), "{f:?}");
}

#[test]
fn mod_values_bounds_and_initial() {
    let f = mod_values_findings("bounds", &[("mod-values/b.json", values(concat!(
        r#""upside":{"kind":"counter","label":"A","min":"10","max":"5"},"#,
        r#""below-default":{"kind":"counter","label":"B","max":"-1"},"#,
        r#""init-high":{"kind":"counter","label":"C","max":"10","initial":"11"},"#,
        r#""init-low":{"kind":"counter","label":"D","min":"-5","max":"10","initial":"-6"},"#,
        r#""starts-at-min":{"kind":"counter","label":"E","min":"10","max":"20"},"#,
        r#""init-edge":{"kind":"counter","label":"F","min":"-5","max":"10","initial":"10"}"#)))]);
    assert!(has(&f, "KL351", "/values/upside/min"), "{f:?}");
    assert!(has(&f, "KL351", "/values/below-default/max"), "{f:?}");
    assert!(has(&f, "KL351", "/values/init-high/initial"), "{f:?}");
    assert!(has(&f, "KL351", "/values/init-low/initial"), "{f:?}");
    assert!(!f.iter().any(|x| x.2.starts_with("/values/starts-at-min") || x.2.starts_with("/values/init-edge")), "{f:?}");
}

#[test]
fn mod_values_kind_rules() {
    let f = mod_values_findings("kinds", &[("mod-values/k.json", values(concat!(
        r#""xp-no-steps":{"kind":"experience","label":"A"},"#,
        r#""xp-scaled":{"kind":"experience","label":"B","scale":2,"thresholds":["0","10"]},"#,
        r#""xp-negative":{"kind":"experience","label":"C","min":"-1","thresholds":["0"]},"#,
        r#""xp-from-one":{"kind":"experience","label":"D","thresholds":["1","10"]},"#,
        r#""coins-steps":{"kind":"currency","label":"E","thresholds":["0"]},"#,
        r#""coins-negative":{"kind":"currency","label":"F","min":"-10"},"#,
        r#""coins-carried":{"kind":"currency","label":"G","persistence":"carried","trustClientImports":true},"#,
        r#""carried-untrusted":{"kind":"counter","label":"H","persistence":"carried"},"#,
        r#""carried-negative":{"kind":"counter","label":"I","min":"-1","persistence":"carried","trustClientImports":true},"#,
        r#""readers-public":{"kind":"counter","label":"J","readPolicy":"public","readMods":["other-mod"]},"#,
        r#""readers-ok":{"kind":"counter","label":"K","readPolicy":"allowList","readMods":["other-mod"]},"#,
        r#""carried-ok":{"kind":"experience","label":"L","persistence":"carried","trustClientImports":true,"thresholds":["0","5"]},"#,
        r#""negative-counter":{"kind":"counter","label":"M","min":"-100"},"#,
        r#""format-bad":{"kind":"counter","label":"N","numberFormat":"C2"},"#,
        r#""format-ok":{"kind":"counter","label":"O","scale":3,"numberFormat":{"en":"0.000","*":"F3"}},"#,
        r#""typo":{"kind":"counter","label":"P","intial":"1"},"#,
        r#""Bad_Id":{"kind":"counter","label":"Q"}"#)))]);
    let at = |p: &str| f.iter().any(|x| x.3 == Severity::Error && (x.2 == p || x.2.starts_with(&format!("{p}/"))));
    for p in ["/values/xp-no-steps", "/values/xp-scaled/scale", "/values/xp-negative/min", "/values/xp-from-one/thresholds/0",
              "/values/coins-steps/thresholds", "/values/coins-negative/min", "/values/coins-carried/kind", "/values/carried-untrusted",
              "/values/carried-negative/min", "/values/readers-public/readMods", "/values/format-bad/numberFormat", "/values/typo/intial", "/values/Bad_Id"] {
        assert!(at(p), "no error at {p}: {f:?}");
    }
    for p in ["/values/readers-ok", "/values/carried-ok", "/values/negative-counter", "/values/format-ok"] {
        assert!(!at(p), "an error at {p}: {f:?}");
    }
}

/// A carried value takes the higher of the world's value and the copy a player's client brings: with no explicit "max", a
/// client can raise it to the top of the 64-bit range. A warning (KL356), on counters and experience values (the kinds that
/// can be carried) that trust client imports.
#[test]
fn mod_values_carried_without_max_is_a_warning() {
    let f = mod_values_findings("carried-max", &[("mod-values/c.json", values(concat!(
        r#""open":{"kind":"experience","label":"A","persistence":"carried","trustClientImports":true,"thresholds":["0","10"]},"#,
        r#""open-counter":{"kind":"counter","label":"B","persistence":"carried","trustClientImports":true},"#,
        r#""capped":{"kind":"experience","label":"C","persistence":"carried","trustClientImports":true,"thresholds":["0","10"],"max":"1000000"},"#,
        r#""capped-at-top":{"kind":"counter","label":"D","persistence":"carried","trustClientImports":true,"max":"9223372036854775807"},"#,
        r#""world":{"kind":"counter","label":"E"},"#,
        r#""world-trusting":{"kind":"counter","label":"F","trustClientImports":true},"#,
        r#""untrusted":{"kind":"counter","label":"G","persistence":"carried"}"#)))]);
    let warned = |p: &str| f.iter().any(|x| x.1 == "KL356" && x.2 == p && x.3 == Severity::Warning);
    assert!(warned("/values/open"), "{f:?}");
    assert!(warned("/values/open-counter"), "{f:?}");
    assert_eq!(f.iter().filter(|x| x.1 == "KL356").count(), 2, "an explicit max (any), a World value or an untrusted one: no KL356: {f:?}");
    assert!(!f.iter().any(|x| x.2.starts_with("/values/capped") || x.2.starts_with("/values/world")), "{f:?}");
}

#[test]
fn mod_values_thresholds_increase_as_whole_numbers() {
    let f = mod_values_findings("steps", &[("mod-values/t.json", values(concat!(
        r#""flat":{"kind":"experience","label":"A","thresholds":["0","100","100"]},"#,
        r#""down":{"kind":"experience","label":"B","thresholds":["0","900","400","1000"]},"#,
        r#""text-order":{"kind":"experience","label":"C","thresholds":["0","9","10"]},"#,
        r#""past-double":{"kind":"experience","label":"D","thresholds":["0","9007199254740992","9007199254740993"]}"#)))]);
    assert!(has(&f, "KL352", "/values/flat/thresholds/2"), "{f:?}");
    assert!(has(&f, "KL352", "/values/down/thresholds/2"), "{f:?}");
    assert!(!f.iter().any(|x| x.2.contains("/values/down/thresholds/3")), "{f:?}");
    assert!(!f.iter().any(|x| x.2.starts_with("/values/text-order") || x.2.starts_with("/values/past-double")), "{f:?}");
}

#[test]
fn mod_values_size_limits() {
    let long = "a".repeat(1100);
    let fits = "a".repeat(1000); // with its quotes 1002 bytes
    let formats: Vec<String> = (0..30).map(|i| format!(r#""l{i:02}":"N0""#)).collect();
    let steps: Vec<String> = (0..256).map(|i| format!(r#""{}""#, i as i64 * 1_000_000_000_000)).collect();
    let f = mod_values_findings("sizes", &[("mod-values/s.json", values(&format!(
        r#""long":{{"kind":"counter","label":"{long}"}},"fits":{{"kind":"counter","label":"{fits}"}},"formats":{{"kind":"counter","label":"F","numberFormat":{{{}}}}},"big":{{"kind":"experience","label":"B","thresholds":[{}]}}"#,
        formats.join(","), steps.join(","))))]);
    assert!(has(&f, "KL353", "/values/long/label"), "{f:?}");
    assert!(has(&f, "KL353", "/values/formats/numberFormat"), "{f:?}");
    assert!(has(&f, "KL353", "/values/big"), "{f:?}");
    assert!(!f.iter().any(|x| x.2.starts_with("/values/fits")), "{f:?}");
}

#[test]
fn mod_values_ids_across_files() {
    let a: Vec<String> = (0..100).map(|i| format!(r#""a{i}":{{"kind":"counter","label":"A"}}"#)).collect();
    let b: Vec<String> = (0..40).map(|i| format!(r#""b{i}":{{"kind":"counter","label":"B"}}"#)).collect();
    let f = mod_values_findings("ids", &[
        ("mod-values/a.json", values(&format!(r#"{},"shared":{{"kind":"counter","label":"S"}}"#, a.join(",")))),
        ("mod-values/b.json", values(&format!(r#"{},"shared":{{"kind":"counter","label":"S"}}"#, b.join(",")))),
    ]);
    assert!(f.iter().any(|x| x.0 == "b.json" && x.1 == "KL354" && x.2 == "/values/shared"), "{f:?}");
    assert!(!f.iter().any(|x| x.0 == "a.json" && x.1 == "KL354"), "{f:?}");
    // 101 in a.json, then b0..b26 are values 102..128: b27 is the 129th
    assert!(f.iter().any(|x| x.0 == "b.json" && x.1 == "KL355" && x.2 == "/values/b27"), "{f:?}");
    assert_eq!(f.iter().filter(|x| x.1 == "KL355").count(), 1, "{f:?}");
    // one file over 128 is the schema's (KL108), not said twice
    let many: Vec<String> = (0..129).map(|i| format!(r#""v{i}":{{"kind":"counter","label":"V"}}"#)).collect();
    let g = mod_values_findings("many", &[("mod-values/m.json", values(&many.join(",")))]);
    assert!(g.iter().any(|x| x.1 == "KL108" && x.2 == "/values"), "{g:?}");
    assert!(!g.iter().any(|x| x.1 == "KL355"), "{g:?}");
}

#[test]
fn mod_values_dialect_is_strict() {
    let def = r#""a":{"kind":"counter","label":"A"}"#;
    let f = mod_values_findings("dialect", &[
        ("mod-values/twice.json", format!(r#"{{"format":1,"values":{{{def},{def}}}}}"#)),
        ("mod-values/comment.json", format!("// note
{}", values(r#""b":{"kind":"counter","label":"B"}"#))),
        ("mod-values/comma.json", r#"{"format":1,"values":{"c":{"kind":"counter","label":"C",}}}"#.to_string()),
        ("mod-values/v2.json", r#"{"format":2,"values":{}}"#.to_string()),
    ]);
    assert!(f.iter().any(|x| x.0 == "twice.json" && x.1 == "KL004" && x.3 == Severity::Error), "{f:?}");
    assert!(!f.iter().any(|x| x.1 == "KL354"), "a key twice in one file is KL004 only: {f:?}");
    assert!(f.iter().any(|x| x.0 == "comment.json" && x.1 == "KL002"), "{f:?}");
    assert!(f.iter().any(|x| x.0 == "comma.json" && x.1 == "KL003"), "{f:?}");
    assert!(f.iter().any(|x| x.0 == "v2.json" && x.1 == "KL111"), "{f:?}");
}

#[test]
fn program_access_names_match_native_120_byte_limit() {
    for (length, valid) in [(120, true), (121, false)] {
        let text = serde_json::json!({"format":1,"programs":{"pulse":{"otherRead":["a".repeat(length)]}}}).to_string();
        let root = json::parse("kiln.programs.json", &text, 0, json::Dialect::STRICT).root.unwrap();
        assert_eq!(embedded().schemas.validate("kiln-programs.schema.json", &root).issues.is_empty(), valid);
    }
}

#[test]
fn program_world_is_one_of_the_four_kiln_world_reads() {
    // "world" (0.2.0-dev.29, native/services/world/boot_programs.h): absent means "server", as before
    for (world, valid) in [(None, true), (Some("server"), true), (Some("client"), true), (Some("both"), true),
                           (Some("prediction"), true), (Some("Client"), false), (Some("mars"), false)] {
        let mut entry = serde_json::json!({"otherRead":["Health"]});
        if let Some(w) = world { entry["world"] = serde_json::json!(w); }
        let text = serde_json::json!({"format":1,"programs":{"pulse":entry}}).to_string();
        let root = json::parse("kiln.programs.json", &text, 0, json::Dialect::STRICT).root.unwrap();
        assert_eq!(embedded().schemas.validate("kiln-programs.schema.json", &root).issues.is_empty(), valid, "{world:?}");
    }
}

#[test]
fn block_png_paths_refuse_links_and_windows_aliases_before_opening() {
    let dir = std::env::temp_dir().join(format!("kiln-lint-icon-{}", std::process::id()));
    let root = dir.join("mod");
    std::fs::create_dir_all(root.join("blocks")).unwrap();
    std::fs::create_dir_all(root.join("icons")).unwrap();
    std::fs::write(root.join("kiln.mod.json"), r#"{"format":1,"id":"icon-test","name":"Icon test","version":"1.0.0","clients":"mod","side":"both"}"#).unwrap();
    let png = b"\x89PNG\r\n\x1a\n";
    std::fs::write(root.join("icons/ok.png"), png).unwrap();
    std::fs::write(dir.join("outside.png"), png).unwrap();
    #[cfg(unix)]
    {
        std::os::unix::fs::symlink(dir.join("outside.png"), root.join("icons/link.png")).unwrap();
        std::os::unix::fs::symlink(&dir, root.join("icons/out")).unwrap();
        for part in [".. ", "icons.", "icons "] {
            std::fs::create_dir_all(root.join(part)).unwrap();
            std::fs::write(root.join(part).join("a.png"), png).unwrap();
        }
        std::fs::write(root.join("icons/stream:part.png"), png).unwrap();
    }
    let mut results = Vec::new();
    for (icon, valid) in [("icons/ok.png", true), ("icons\\ok.png", true), ("Icons/OK.PNG", true), ("./icons/ok.png", true), ("icons/link.png", false),
        ("icons/out/outside.png", false), (".. /a.png", false), ("icons./a.png", false),
        ("icons /a.png", false), ("icons/stream:part.png", false)] {
        let text = serde_json::json!({"format":1,"items":{"gem":{"name":"Gem","visual":{"icon":icon}}}}).to_string();
        std::fs::write(root.join("blocks/icons.json"), &text).unwrap();
        let r = lint_paths(&[root.join("blocks/icons.json")], &LintOptions { no_catalog: true, ..Default::default() });
        let errors: Vec<_> = r.diagnostics.iter().filter(|d| d.severity == Severity::Error && d.pointer.as_deref() == Some("/items/gem/visual/icon")).collect();
        results.push((icon.to_string(), valid, errors.is_empty(), r.to_text()));
    }
    std::fs::remove_dir_all(&dir).unwrap();
    for (icon, expected, actual, report) in results {
        assert_eq!(actual, expected, "icon {icon}: {report}");
    }
}

/// A mod folder (clients "mod") with one blocks file and other files, linted whole: (code, pointer, severity) of each finding
/// at warning or above.
fn blocks_findings(name: &str, blocks: &str, files: &[(&str, &[u8])]) -> Vec<(String, String, Severity)> {
    let dir = std::env::temp_dir().join(format!("kiln-lint-ui-{name}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(dir.join("blocks")).unwrap();
    std::fs::write(dir.join("kiln.mod.json"), r#"{"id":"ui-test","name":"UI test","version":"1.0.0","apiVersion":"0.2","side":"both","clients":"mod","license":"MIT"}"#).unwrap();
    std::fs::write(dir.join("blocks/ui.json"), blocks).unwrap();
    for (f, bytes) in files {
        std::fs::create_dir_all(dir.join(f).parent().unwrap()).unwrap();
        std::fs::write(dir.join(f), bytes).unwrap();
    }
    let r = lint_paths(std::slice::from_ref(&dir), &LintOptions { no_catalog: true, ..Default::default() });
    let out = r.diagnostics.iter().filter(|d| d.severity >= Severity::Warning).map(|d| (d.code.clone(), d.pointer.clone().unwrap_or_default(), d.severity)).collect();
    std::fs::remove_dir_all(&dir).unwrap();
    out
}

/// A 1x1 PNG's signature and header chunk (what lint and Kiln.Blocks read before anything is decoded).
const PNG_1X1: &[u8] = b"\x89PNG\r\n\x1a\n\0\0\0\x0dIHDR\0\0\0\x01\0\0\0\x01\x08\x06\0\0\0\x1f\x15\xc4\x89";

fn found(f: &[(String, String, Severity)], code: &str, pointer: &str) -> bool {
    f.iter().any(|(c, p, s)| c == code && p == pointer && *s == Severity::Error)
}

/// Kiln.Blocks refuses a window whose rows share an id (nested rows of tabs and trees included); lint says it first. Two
/// windows may use the same ids, and tab ids are the tabs row's own.
#[test]
fn ui_row_ids_are_unique_in_a_window() {
    let f = blocks_findings("ids", r#"{"format":1,"windows":{
      "a":{"title":"A","state":{"note":{"type":"string"},"open":{"type":"stringSet"}},"rows":[
        {"type":"input","id":"note","label":"Note","bind":"state.note"},
        {"type":"tabs","id":"t","tabs":[{"id":"note","label":"One","rows":[{"type":"image","id":"note","asset":"pic.png"}]}]},
        {"type":"tree","id":"places","nodes":"mod.places","expanded":"state.open","nodeRows":[{"type":"image","id":"t","asset":"pic.png"}]}]},
      "b":{"title":"B","state":{"note":{"type":"string"}},"rows":[{"type":"input","id":"note","label":"Note","bind":"state.note"}]}}}"#,
        &[("pic.png", PNG_1X1)]);
    assert!(found(&f, "KL360", "/windows/a/rows/1/tabs/0/rows/0/id"), "{f:?}");
    assert!(found(&f, "KL360", "/windows/a/rows/2/nodeRows/0/id"), "{f:?}");
    assert_eq!(f.iter().filter(|x| x.0 == "KL360").count(), 2, "a tab's id is not a row's, window b is its own: {f:?}");
}

/// A text field takes the keyboard: only an interactive window or a screen has it (Kiln.Blocks refuses the window otherwise).
#[test]
fn ui_text_field_needs_the_keyboard() {
    let f = blocks_findings("keys", r#"{"format":1,"windows":{
      "panel":{"title":"P","interactive":false,"state":{"n":{"type":"string"}},"rows":[{"type":"input","id":"n","label":"N","bind":"state.n"}]},
      "screen":{"title":"S","kind":"screen","state":{"n":{"type":"string"}},"rows":[{"type":"tabs","id":"t","tabs":[{"id":"a","label":"A","rows":[{"type":"input","id":"n","label":"N","bind":"state.n"}]}]}]},
      "win":{"title":"W","state":{"n":{"type":"string"}},"rows":[{"type":"input","id":"n","label":"N","bind":"state.n"}]}}}"#, &[]);
    assert!(found(&f, "KL360", "/windows/panel/rows/0"), "{f:?}");
    assert_eq!(f.iter().filter(|x| x.0 == "KL360").count(), 1, "a screen and an interactive window take the keyboard: {f:?}");
}

/// A material's PNG lies in any folder of the mod (the build packs what a block names). One that is nowhere is an error that
/// says the path, where paths start and the file that was meant.
#[test]
fn a_materials_png_may_lie_in_any_folder_and_a_wrong_name_says_which_was_meant() {
    let dir = std::env::temp_dir().join(format!("kiln-lint-material-png-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    for d in ["blocks", "textures", "art"] {
        std::fs::create_dir_all(dir.join(d)).unwrap();
    }
    std::fs::write(dir.join("kiln.mod.json"), r#"{"id":"png-test","name":"PNG test","version":"1.0.0","apiVersion":"0.2","side":"both","clients":"mod","license":"MIT"}"#).unwrap();
    std::fs::write(dir.join("textures/steel.png"), PNG_1X1).unwrap();
    std::fs::write(dir.join("art/steel_n.png"), PNG_1X1).unwrap();
    std::fs::write(dir.join("blocks/m.json"), r#"{"format":1,"materials":{"steel":{"albedo":"textures/steel.png","normal":"art/steel_n.png","tintMask":"art/steel_n.png"},
      "typo":{"albedo":"textures/stele.png","normal":{"map":"textures/steel_n.png"},"tintMask":"art/steel_m.png"}}}"#).unwrap();
    let r = lint_paths(std::slice::from_ref(&dir), &LintOptions { no_catalog: true, ..Default::default() });
    let missing: Vec<(String, String)> = r.diagnostics.iter().filter(|d| d.code == "KL501").map(|d| (d.pointer.clone().unwrap_or_default(), d.message.clone())).collect();
    std::fs::remove_dir_all(&dir).unwrap();
    assert_eq!(missing.len(), 3, "{missing:?}");
    assert_eq!(missing[2].0, "/materials/typo/tintMask");
    assert_eq!(missing[0].0, "/materials/typo/albedo");
    assert!(missing[0].1.contains("paths start at the mod's folder") && missing[0].1.contains("did you mean \"textures/steel.png\""), "{missing:?}");
    assert_eq!(missing[1].0, "/materials/typo/normal/map");
    assert!(missing[1].1.contains("did you mean \"art/steel_n.png\""), "{missing:?}");
}

/// An image row's asset is a PNG of the mod's folder: lint checks the path, that the file is there and that it is a PNG.
#[test]
fn ui_image_asset_is_a_png_of_the_mod() {
    let row = |id: &str, asset: &str| format!(r#"{{"type":"image","id":"{id}","asset":"{asset}"}}"#);
    let blocks = format!(r#"{{"format":1,"windows":{{"w":{{"title":"W","rows":[{},{},{},{}]}}}}}}"#,
        row("up", "../pic.png"), row("gone", "missing.png"), row("text", "fake.png"), row("ok", "ui/pic.png"));
    let f = blocks_findings("images", &blocks, &[("ui/pic.png", PNG_1X1), ("fake.png", b"not a png at all, just text")]);
    assert!(found(&f, "KL106", "/windows/w/rows/0/asset"), "{f:?}");
    assert!(found(&f, "KL501", "/windows/w/rows/1/asset"), "{f:?}");
    assert!(found(&f, "KL503", "/windows/w/rows/2/asset"), "{f:?}");
    assert!(!f.iter().any(|x| x.1.starts_with("/windows/w/rows/3")), "{f:?}");
}

/// statImports is a list of "mod:id" names beside the sections, no block kind.
#[test]
fn ui_stat_imports_are_mod_id_names() {
    let f = blocks_findings("stats", r#"{"format":1,"statImports":["fishing:catches","bad"],"windows":{"w":{"title":"W","rows":[{"type":"text","text":"x"}]}}}"#, &[]);
    assert!(found(&f, "KL106", "/statImports/1"), "{f:?}");
    assert!(!f.iter().any(|x| x.1 == "/statImports/0" || x.1 == "/statImports"), "{f:?}");
}

#[test]
fn line_and_column() {
    let t = "ab\ncé d".as_bytes();
    assert_eq!(line_col(t, 0), (1, 1));
    assert_eq!(line_col(t, 3), (2, 1));
    assert_eq!(line_col(t, 6), (2, 3)); // after "cé" (é is 2 bytes)
}

#[test]
fn registry_only_clients_guidance_tracks_the_edited_fields() {
    fn check(name: &str, clients: &str, registry: &str, field: &str, want: Option<&str>) {
        let dir = std::env::temp_dir().join(format!("kiln-lint-registry-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("content")).unwrap();
        std::fs::write(dir.join("kiln.mod.json"), format!(r#"{{"id":"registry-test","name":"Test","version":"1.0.0","apiVersion":"0.2","side":"both","clients":"{clients}","license":"MIT"}}"#)).unwrap();
        let value = if field == "unlock" { "\"always\"" } else if field == "tombstoneMode" { "\"noTombstone\"" } else { "1" };
        std::fs::write(dir.join("content/a.json"), format!(r#"{{"format":1,"registry":{{"alter":[{{"registry":"{registry}","select":{{"id":"*"}},"field":"{field}","op":{value}}}]}}}}"#)).unwrap();
        let r = lint_paths(&[dir.clone()], &LintOptions { no_catalog: true, ..Default::default() });
        let ds: Vec<_> = r.diagnostics.iter().filter(|d| d.code == "KL213").collect();
        if let Some(value) = want {
            assert_eq!(ds.len(), 1, "{name}: {:?}", r.diagnostics);
            assert!(ds[0].message.contains(&format!("\"clients\": \"{value}\"")), "{name}: {:?}", ds);
        } else { assert!(ds.is_empty(), "{name}: {ds:?}"); }
        std::fs::remove_dir_all(dir).unwrap();
    }
    check("loot", "kiln", "loot", "stack.max", Some("none"));
    check("drops", "kiln", "drops", "entries[2].chance", Some("none"));
    check("item", "none", "items", "maxStack", Some("kiln"));
    check("recipe", "none", "recipes", "duration", Some("kiln"));
    check("balance", "kiln", "balance", "levelCap", Some("mod"));
    check("indexed-balance", "kiln", "balance", "xpPerLevel[2]", Some("mod"));
    check("server-item", "kiln", "items", "socket", Some("none"));
    // stamina costs: the server pays them, a client's tooltip and prediction read its own copy (as for mana costs)
    check("stamina-item", "none", "items", "staminaCost", Some("kiln"));
    check("good-stamina-item", "kiln", "items", "staminaCost", None);
    check("client-recipe", "kiln", "recipes", "unlock", Some("mod"));
    check("unproven-item", "kiln", "items", "comfort", None);
    check("good-loot", "none", "loot", "stack.max", None);
    check("good-item", "kiln", "items", "maxStack", None);
    check("good-balance", "mod", "balance", "levelCap", None);
    // dev.32's world rules and limits: restart fields both sides bake (the join compares them)
    check("difficulty", "kiln", "difficulty", "enemyDamageFactor.max", Some("mod"));
    check("world-corner", "none", "world", "noBuildZones[0].min.x", Some("mod"));
    check("limits", "kiln", "limits", "maxAltars", Some("mod"));
    check("good-limits", "mod", "limits", "giftingRange", None);
    check("unknown", "kiln", "unknown", "x", None);
    // dev.32: creatures and arsenals are server-only; a perk's value and armour follow the content sync to Kiln clients; the
    // perk damage bonus (unproven) and a read-only field make no claim
    check("creature", "kiln", "creatures", "sight.range", Some("none"));
    check("arsenal", "kiln", "arsenals", "attacks[1].chance", Some("none"));
    check("perk", "none", "perks", "value", Some("kiln"));
    check("perk-armor", "none", "perks", "armor.shroud", Some("kiln"));
    check("good-creature", "none", "creatures", "level", None);
    check("unproven-perk", "kiln", "perks", "damage.ice", None);
    check("read-only-creature", "kiln", "creatures", "kind", None);
    // dev.32: a skill node's cost follows the content sync to a Kiln client's tree (its screen and its own PointsSpent)
    check("skill-cost", "none", "skills", "cost", Some("kiln"));
    check("good-skill-cost", "kiln", "skills", "cost", None);
    // stations are read-only: an edit of them is refused, so lint makes no claim about it
    check("station", "kiln", "stations", "npc", None);
    // dev.32: a buff's duration and stacking are the server's (serverOnly); an ability's timing reaches Kiln clients (now)
    check("buff", "kiln", "buffs", "duration", Some("none"));
    check("good-buff", "none", "buffs", "stacking", None);
    check("ability", "none", "abilities", "timing.release", Some("kiln"));
    check("good-ability", "kiln", "abilities", "timing.cost", None);
    // dev.32: the loot rules and random loot tables are read by the server world at each roll (serverOnly)
    check("loot-rules", "kiln", "lootRules", "rarityWeights.legendary", Some("none"));
    check("random-loot", "kiln", "randomLoot", "level.value", Some("none"));
    check("good-random-loot", "none", "randomLoot", "rarity.epic.weight", None);
    // 0.2.0-dev.32.1 (EMBER Q2): a field's other name (the schema's "aliases") asks what the field asks: playerLevelMax is
    // xpCurve.levelMax, shroudTime.base is fogResistance.base (restart fields both sides bake)
    check("level-max", "kiln", "balance", "xpCurve.levelMax", Some("mod"));
    check("alias-level-max", "kiln", "balance", "playerLevelMax", Some("mod"));
    check("alias-shroud-time", "kiln", "balance", "shroudTime.base", Some("mod"));
    check("good-alias-shroud-time", "mod", "balance", "shroudTime.perFlameLevel", None);
    // 0.2.0-dev.32.1 (the movement registry): the slope is a start value both sides bake (the join compares it); the step
    // heights, the fall distances and the discovery range follow the content sync to Kiln clients; the slide values (unproven)
    // make no claim
    check("movement-slope", "kiln", "movement", "slope.sliding", Some("mod"));
    check("movement-step", "none", "movement", "stepHeight.voxels", Some("kiln"));
    check("good-movement-fall", "kiln", "movement", "fallDamage.start", None);
    check("good-movement-slope", "mod", "movement", "slope.fallDamage", None);
    check("unproven-movement-slide", "kiln", "movement", "slide.uphillAcceleration", None);
    // 0.2.0-dev.32.2: named presets are boot values only the host needs; the game sends the chosen settings block.
    check("preset-health", "kiln", "difficultyPresets", "playerHealthFactor", Some("none"));
    check("preset-enum", "mod", "difficultyPresets", "tombstoneMode", Some("none"));
    check("preset-time", "kiln", "difficultyPresets", "dayTimeDuration", Some("none"));
    check("good-preset", "none", "difficultyPresets", "playerHealthFactor", None);
    check("read-only-preset-id", "kiln", "difficultyPresets", "presetId", None);
    // 0.2.0-dev.32.2 (client-looks): a registry each player's own game owns (localOnly): in a side-both pack the client's own mod
    // authors it, so it asks for the mod on every client (a side-client look pack gets no advice)
    check("client-look-menu", "kiln", "difficultyUi", "enemyDamage", Some("mod"));
    check("good-client-look-menu", "mod", "difficultyUi", "dayTime", None);
    check("client-look-fog", "none", "fog", "deadly.density", Some("mod"));
    check("client-look-zoom", "kiln", "mapZoom", "levels[2].scale", Some("mod"));
    check("client-look-intro", "none", "intro", "logoFade", Some("mod"));
    check("client-look-markers", "kiln", "mapMarkerLooks", "fastTravelAction", Some("mod"));
}

// G13: Kiln's own declared registries are in KL213's table; a pack that edits another linted mod's declared registry gets the
// advice of that declaration's fields ("joinedClient"); one that names a declared registry nobody declares here gets none.
#[test]
fn registry_clients_knows_declared_registries() {
    let root = std::env::temp_dir().join(format!("kiln-lint-declared-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    let pack = root.join("pack");
    let owner = root.join("workshops");
    std::fs::create_dir_all(pack.join("content")).unwrap();
    std::fs::create_dir_all(owner.join("registries")).unwrap();
    std::fs::write(owner.join("kiln.mod.json"), r#"{"id":"workshop-sample","name":"W","version":"1.0.0","apiVersion":"0.2","side":"server","license":"MIT"}"#).unwrap();
    std::fs::write(owner.join("registries/workshops.json"), r#"{"registrySchema":1,"registry":"workshop-sample:workshops","declaredBy":"workshop-sample","version":"0.1.0","doc":"x","applies":"now",
        "fields":{"speed":{"type":"float","min":0.1,"max":100,"ops":"number","joinedClient":"serverOnly"},"look":{"type":"int","min":0,"max":9,"ops":"number","joinedClient":"restart"}}}"#).unwrap();
    std::fs::write(pack.join("kiln.mod.json"), r#"{"id":"pack","name":"P","version":"1.0.0","apiVersion":"0.2","side":"both","clients":"kiln","license":"MIT"}"#).unwrap();
    let run = |registry: &str, field: &str| -> Vec<String> {
        std::fs::write(pack.join("content/a.json"), format!(r#"{{"format":1,"registry":{{"alter":[{{"registry":"{registry}","select":{{"id":"*"}},"field":"{field}","op":2}}]}}}}"#)).unwrap();
        let r = lint_paths(&[root.clone()], &LintOptions { no_catalog: true, ..Default::default() });
        r.diagnostics.iter().filter(|d| d.code == "KL213" && d.file.contains("pack")).map(|d| d.message.clone()).collect()
    };
    let own = run("kiln:rarityRolls", "weights.legendary");
    assert!(own.len() == 1 && own[0].contains("\"clients\": \"none\""), "Kiln's own kiln:rarityRolls is server-only: {own:?}");
    let theirs = run("workshop-sample:workshops", "speed");
    assert!(theirs.len() == 1 && theirs[0].contains("\"clients\": \"none\""), "another mod's declared field: {theirs:?}");
    let look = run("workshop-sample:workshops", "look");
    assert!(look.len() == 1 && look[0].contains("\"clients\": \"mod\""), "a restart field of a declared registry: {look:?}");
    assert!(run("nobody:things", "x").is_empty(), "a declared registry nobody declares here gives no advice");
    // a declaration without joinedClient: the field counts as serverOnly, and the advice says so
    std::fs::write(owner.join("registries/workshops.json"), r#"{"registrySchema":1,"registry":"workshop-sample:workshops","declaredBy":"workshop-sample","version":"0.1.0","doc":"x","applies":"now",
        "fields":{"speed":{"type":"float","min":0.1,"max":100,"ops":"number"}}}"#).unwrap();
    let plain = run("workshop-sample:workshops", "speed");
    assert!(plain.len() == 1 && plain[0].contains("\"clients\": \"none\"") && plain[0].contains("gives speed no joinedClient: it counts as serverOnly"), "{plain:?}");
    std::fs::remove_dir_all(root).unwrap();
}

// An unknown field suppresses KL213 for the whole pack. Require a positive suggestion for each tool and a mixed pack.
#[test]
fn registry_clients_knows_player_rules_tool_fields() {
    use serde_json::json;
    let root = std::env::temp_dir().join(format!("kiln-lint-player-tools-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    std::fs::create_dir_all(root.join("content")).unwrap();
    std::fs::write(root.join("kiln.mod.json"), r#"{"id":"pack","name":"P","version":"1.0.0","apiVersion":"0.2","side":"both","clients":"mod","license":"MIT"}"#).unwrap();
    let edit = |field: &str, op: serde_json::Value| json!({
        "registry": "kiln:playerRules", "select": {"id": "server:diggers"}, "field": field, "op": op
    });
    let check = |edits: serde_json::Value, want: &str| {
        let doc = json!({"format": 1, "registry": {"alter": edits}});
        std::fs::write(root.join("content/a.json"), doc.to_string()).unwrap();
        let r = lint_paths(std::slice::from_ref(&root), &LintOptions { no_catalog: true, ..Default::default() });
        let advice: Vec<_> = r.diagnostics.iter().filter(|d| d.code == "KL213").collect();
        assert_eq!(advice.len(), 1, "{doc}: {:?}", r.diagnostics);
        assert!(advice[0].message.contains(&format!("\"clients\": \"{want}\"")), "{doc}: {advice:?}");
    };
    for field in ["digRadius", "rakeRadius", "overgrowthRadius", "decayRadius"] {
        check(json!([edit(field, json!({"mul": 2}))]), "none");
    }
    check(json!([edit("mineAnyMaterial", json!(true))]), "none");
    check(json!([edit("digRadius", json!(2)), edit("flyAnywhere", json!(true))]), "kiln");
    std::fs::remove_dir_all(root).unwrap();
}

// kiln:playerRules 0.1.6 (since 1.0): the flight's look and vertical speeds run in the player's game too (joinedClient now).
#[test]
fn registry_clients_knows_player_rules_flight_fields() {
    use serde_json::json;
    let root = std::env::temp_dir().join(format!("kiln-lint-player-flight-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    std::fs::create_dir_all(root.join("content")).unwrap();
    std::fs::write(root.join("kiln.mod.json"), r#"{"id":"pack","name":"P","version":"1.0.0","apiVersion":"0.2","side":"both","clients":"mod","license":"MIT"}"#).unwrap();
    let edit = |field: &str, op: serde_json::Value| json!({
        "registry": "kiln:playerRules", "select": {"id": "server:fliers"}, "field": field, "op": op
    });
    let check = |edits: serde_json::Value, want: &str| {
        let doc = json!({"format": 1, "registry": {"alter": edits}});
        std::fs::write(root.join("content/a.json"), doc.to_string()).unwrap();
        let r = lint_paths(std::slice::from_ref(&root), &LintOptions { no_catalog: true, ..Default::default() });
        let advice: Vec<_> = r.diagnostics.iter().filter(|d| d.code == "KL213").collect();
        assert_eq!(advice.len(), 1, "{doc}: {:?}", r.diagnostics);
        assert!(advice[0].message.contains(&format!("\"clients\": \"{want}\"")), "{doc}: {advice:?}");
    };
    check(json!([edit("flightPose", json!("levitate"))]), "kiln");
    check(json!([edit("flightVerticalSpeed", json!({"mul": 0.5}))]), "kiln");
    check(json!([edit("flightVerticalSprintFactor", json!(1))]), "kiln");
    check(json!([edit("digRadius", json!(2)), edit("flightVerticalSpeed", json!(3))]), "kiln");
    // 0.1.6 too: the flight's mode and take-off, and free crafting (the player's game enables Craft from the rule it gets over
    // kiln:rules), alone and next to a serverOnly field; kept consumables alone stay the server's
    check(json!([edit("characterFlight", json!("unlimited"))]), "kiln");
    check(json!([edit("characterFlightTakeoff", json!("flightKey"))]), "kiln");
    check(json!([edit("freeCrafting", json!(true))]), "kiln");
    check(json!([edit("keepConsumables", json!(true)), edit("freeCrafting", json!(false))]), "kiln");
    check(json!([edit("keepConsumables", json!(true))]), "none");
    std::fs::remove_dir_all(root).unwrap();
}

/// Every registry schema Kiln ships is in KL213's field table (a registry left out gives its packs no guidance at all).
#[test]
fn registry_clients_knows_every_shipped_registry() {
    let dir = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../../schema/registry");
    let known = registry::registries();
    let mut seen = 0;
    for entry in std::fs::read_dir(&dir).unwrap() {
        let path = entry.unwrap().path();
        if path.extension().and_then(|e| e.to_str()) != Some("json") || path.file_name().and_then(|n| n.to_str()) == Some("ids.lock.json") {
            continue;
        }
        let doc: serde_json::Value = serde_json::from_str(&std::fs::read_to_string(&path).unwrap()).unwrap();
        let name = doc["registry"].as_str().expect("a registry schema names its registry");
        // the Gate's registries (instance, assets, function) take no data-pack registry sections: KL213 has nothing to say about them
        if matches!(doc["kind"].as_str(), Some("instance" | "assets" | "function")) {
            continue;
        }
        assert!(known.contains(name), "schema/registry/{name}.json is not in lint/registry.rs's field table: {known:?}");
        seen += 1;
    }
    assert!(seen >= 17, "{seen} registry schemas in {}", dir.display());
}

#[test]
fn registry_clients_knows_game_texts_packs() {
    use serde_json::json;
    let edit = |registry: &str, select: &str, text: &str| {
        let mut e = json!({"registry": registry, "select": select, "gameTexts": true});
        e[text] = json!("New");
        e
    };
    let cases = [
        ("lore", "none", edit("lore", "game:lore_1a2b3c4d", "name"), Some("kiln")),
        ("lore-said", "kiln", edit("lore", "game:lore_1a2b3c4d", "description"), None),
        ("items", "none", edit("items", "game:plank", "name"), Some("kiln")),
        ("no-text", "none", json!({"registry": "lore", "select": "game:lore_1a2b3c4d", "gameTexts": true}), None),
    ];
    for (case, clients, change, want) in cases {
        let dir = std::env::temp_dir().join(format!("kiln-lint-game-texts-{case}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("content")).unwrap();
        let manifest = json!({"id":"text-pack","name":"Text Pack","version":"1.0.0","apiVersion":"0.2","side":"server","clients":clients,"license":"MIT"});
        std::fs::write(dir.join("kiln.mod.json"), manifest.to_string()).unwrap();
        std::fs::write(dir.join("content/notes.json"), json!({"format":1,"registry":{"alter":[change]}}).to_string()).unwrap();
        let r = lint_paths(std::slice::from_ref(&dir), &LintOptions { no_catalog: true, ..Default::default() });
        let advice: Vec<_> = r.diagnostics.iter().filter(|d| d.code == "KL213").collect();
        match want {
            Some(value) => {
                assert_eq!(advice.len(), 1, "{case}: {:?}", r.diagnostics);
                assert!(advice[0].message.contains(&format!("\"clients\": \"{value}\"")), "{case}: {advice:?}");
            }
            None => assert!(advice.is_empty(), "{case}: {advice:?}"),
        }
        std::fs::remove_dir_all(dir).unwrap();
    }
}

#[test]
fn registry_clients_does_not_guess_for_code_mixed_or_raw_packs() {
    use serde_json::json;
    let loot = json!({"registry":"loot","select":{"id":"*"},"field":"stack.max","op":2});
    for (name, code, mixed, edits, expected) in [
        ("code", true, false, vec![loot.clone()], None),
        ("mixed", false, true, vec![loot.clone()], None),
        ("raw", false, false, vec![json!({"registry":"balance","select":{"id":"game:balance"},"raw":{"unknown":1}})], None),
        ("strictest", false, false, vec![loot.clone(),json!({"registry":"balance","select":{"id":"game:balance"},"field":"levelCap","op":60})], Some("mod")),
        ("wrong-side", false, false, vec![json!({"registry":"balance","select":{"id":"game:balance"},"field":"levelCap","op":60})], Some("mod")),
        ("loot-remove", false, false, vec![json!({"registry":"loot","select":{"id":"*"},"entry":"remove"})], Some("none")),
        ("drops-add", false, false, vec![json!({"registry":"drops","entry":"add","id":"registry-test:lily_seedling","like":"game:t5_plant_growth_yellow_gentian_seedling_0"})], Some("none")),
        ("unknown-override", false, false, vec![json!({"registry":"items","entry":"add","id":"registry-test:token","like":"game:x","fields":{"comfort":2}})], None),
    ] {
        let dir = std::env::temp_dir().join(format!("kiln-lint-registry-caution-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("content")).unwrap();
        let mut manifest = json!({"id":"registry-test","name":"Test","version":"1.0.0","apiVersion":"0.2","side":"both","clients":"kiln","license":"MIT"});
        if name == "wrong-side" { manifest["side"] = json!("server"); manifest["clients"] = json!("mod"); }
        if code { manifest["entryAssembly"] = json!("Test.dll"); std::fs::write(dir.join("Test.dll"), []).unwrap(); }
        std::fs::write(dir.join("kiln.mod.json"),manifest.to_string()).unwrap();
        let phase = if name == "drops-add" { "add" } else { "alter" };
        let mut content = json!({"format":1,"registry":{phase:edits}});
        if mixed { content["items"] = json!({"*":{"maxStackSize":20}}); }
        std::fs::write(dir.join("content/a.json"),content.to_string()).unwrap();
        let r = lint_paths(&[dir.clone()], &LintOptions { no_catalog: true, ..Default::default() });
        let found: Vec<_> = r.diagnostics.iter().filter(|d| d.code == "KL213").collect();
        if let Some(value) = expected {
            assert_eq!(found.len(),1,"{name}: {found:?}");
            assert!(found[0].message.contains(&format!("\"clients\": \"{value}\"")),"{name}: {found:?}");
        } else { assert!(found.is_empty(),"{name}: {found:?}"); }
        std::fs::remove_dir_all(dir).unwrap();
    }
}

// ---- lint_isolated: one pasted text, nothing read around it (the MCP server's kiln_validate)

#[test]
fn isolated_lint_checks_the_text_alone() {
    let opts = LintOptions::default();
    // a manifest naming a DLL that exists nowhere: the isolated lint does not look for it
    let r = lint_isolated("kiln.mod.json", r#"{"id": "Bad Id", "version": "1.0.0", "apiVersion": "0.2", "side": "sever", "entryAssembly": "Nowhere.dll", "license": "MIT"}"#, &opts);
    let codes: Vec<&str> = r.diagnostics.iter().map(|d| d.code.as_str()).collect();
    assert!(codes.contains(&"KL106"), "{codes:?}");
    assert!(codes.contains(&"KL105"), "{codes:?}");
    assert!(!codes.iter().any(|c| *c == codes::ENTRY_MISSING), "no file is looked for: {codes:?}");
    assert!(r.catalog.is_none());
    assert_eq!(r.checked, vec!["kiln.mod.json".to_string()]);
    // a clean one
    let r = lint_isolated("kiln.mod.json", r#"{"id": "good", "version": "1.0.0", "apiVersion": "0.2", "license": "MIT"}"#, &opts);
    assert_eq!(r.summary.errors, 0, "{:?}", r.diagnostics);
    // a data pack by its folder name; a broken JSON
    let r = lint_isolated("content/pack.json", "{ \"items\": [ }", &opts);
    assert!(r.summary.errors > 0);
    // an unknown name
    let r = lint_isolated("readme.txt", "hello", &opts);
    assert!(r.diagnostics.iter().any(|d| d.code == codes::NOTHING));
    // the thread's mode is back to normal afterwards
    assert!(!super::isolated());
}

#[test]
fn isolated_lint_reads_no_file_next_to_its_name() {
    // a real mod folder with a locale gap and a referenced DLL missing: lint_paths sees both, the isolated lint of the
    // same manifest text under the same relative name sees neither
    let dir = std::env::temp_dir().join(format!("kiln-lint-isolated-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(dir.join("locales")).unwrap();
    let manifest = r#"{"id": "m", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll", "license": "MIT"}"#;
    std::fs::write(dir.join("kiln.mod.json"), manifest).unwrap();
    std::fs::write(dir.join("locales/en.json"), r#"{"a": "A", "b": "B"}"#).unwrap();
    std::fs::write(dir.join("locales/de.json"), r#"{"a": "A"}"#).unwrap();
    let opts = LintOptions { no_catalog: true, ..Default::default() };
    let on_disk = lint_paths(&[dir.clone()], &opts);
    assert!(on_disk.diagnostics.iter().any(|d| d.code == codes::ENTRY_MISSING), "{:?}", on_disk.diagnostics);
    let name = dir.join("kiln.mod.json");
    let alone = lint_isolated(&name.to_string_lossy(), manifest, &opts);
    assert!(!alone.diagnostics.iter().any(|d| d.code == codes::ENTRY_MISSING || d.file.contains("locales")), "{:?}", alone.diagnostics);
    std::fs::remove_dir_all(&dir).unwrap();
}

/// A mod folder with this kiln.mod.json `icon` (None: none) and files, linted whole: (code, pointer, severity) at warning or above.
fn icon_findings(name: &str, icon: Option<&str>, files: &[(&str, Vec<u8>)]) -> Vec<(String, String, Severity)> {
    let dir = std::env::temp_dir().join(format!("kiln-lint-icon-{name}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();
    let key = icon.map(|i| format!(r#","icon":"{i}""#)).unwrap_or_default();
    std::fs::write(dir.join("kiln.mod.json"), format!(r#"{{"id":"icon-test","name":"Icon test","version":"1.0.0","apiVersion":"0.2","license":"MIT"{key}}}"#)).unwrap();
    for (f, bytes) in files {
        std::fs::create_dir_all(dir.join(f).parent().unwrap()).unwrap();
        std::fs::write(dir.join(f), bytes).unwrap();
    }
    let r = lint_paths(std::slice::from_ref(&dir), &LintOptions { no_catalog: true, ..Default::default() });
    let out = r.diagnostics.iter().filter(|d| d.severity >= Severity::Warning).map(|d| (d.code.clone(), d.pointer.clone().unwrap_or_default(), d.severity)).collect();
    std::fs::remove_dir_all(&dir).unwrap();
    out
}

/// The mod icon: the file "icon" names or mod-icon.png, there (KL501), a PNG (KL503), as the spec asks (KL506 warnings), and a
/// path Kiln.Host does not read (KL103, never an error).
#[test]
fn mod_icons_are_checked_against_the_spec() {
    use crate::mod_icons::tests::header;
    let good = header(256, 256, 6, &[(b"sRGB", &[0])]);
    assert_eq!(icon_findings("good", Some("icons/m.png"), &[("icons/m.png", good.clone())]), vec![]);
    assert_eq!(icon_findings("conv", None, &[("mod-icon.png", good.clone())]), vec![]);
    assert_eq!(icon_findings("none", None, &[]), vec![]);
    let f = icon_findings("gone", Some("icon.png"), &[]);
    assert!(found(&f, "KL501", "/icon"), "{f:?}");
    let f = icon_findings("text", Some("icon.png"), &[("icon.png", b"GIF89a, not a png, long enough to read".to_vec())]);
    assert!(found(&f, "KL503", "/icon"), "{f:?}");
    let f = icon_findings("conv-text", None, &[("mod-icon.png", b"GIF89a, not a png, long enough to read".to_vec())]);
    assert!(found(&f, "KL503", ""), "{f:?}");
    let f = icon_findings("big", Some("icon.png"), &[("icon.png", header(512, 256, 2, &[]))]);
    let kl506: Vec<_> = f.iter().filter(|x| x.0 == "KL506").collect();
    assert_eq!(kl506.len(), 2, "not square, no alpha: {f:?}");
    assert!(kl506.iter().all(|x| x.1 == "/icon" && x.2 == Severity::Warning), "{f:?}");
    let f = icon_findings("conv-big", None, &[("mod-icon.png", header(128, 128, 6, &[]))]);
    assert!(f.iter().any(|x| x.0 == "KL506" && x.2 == Severity::Warning), "{f:?}");
    let f = icon_findings("path", Some("../icon.png"), &[]);
    assert!(f.iter().any(|x| x.0 == "KL103"), "{f:?}");
    assert!(f.iter().all(|x| x.2 != Severity::Error), "a path Kiln does not read is never an error: {f:?}");
}

// kiln#505: a settings text whose setting, section or option the mod's code never names is a hint (a typo); compared without case, as a
// member or a [ConfigKey]; only names, descriptions and options, since a mod may keep other texts under config.*.
#[test]
fn config_texts_naming_nothing_in_the_mods_code_are_hints() {
    let run = |name: &str, code: &[(&str, &[u8])], en: &str| {
        let dir = std::env::temp_dir().join(format!("kiln-lint-cfg-names-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("locales")).unwrap();
        std::fs::write(dir.join("kiln.mod.json"), r#"{"id":"cfg-names","name":"Cfg Names","version":"1.0.0","apiVersion":"0.2","license":"MIT"}"#).unwrap();
        for (f, bytes) in code {
            std::fs::write(dir.join(f), bytes).unwrap();
        }
        std::fs::write(dir.join("locales").join("en.json"), en).unwrap();
        let r = lint_paths(std::slice::from_ref(&dir), &LintOptions { no_catalog: true, ..Default::default() });
        let out: Vec<(Severity, String)> = r.diagnostics.into_iter().filter(|d| d.code == codes::LOCALE_KEY).map(|d| (d.severity, d.message)).collect();
        std::fs::remove_dir_all(&dir).unwrap();
        out
    };
    let source = br#"
        public sealed class PickupConfig
        {
            public bool Enabled { get; set; } = true;
            public Mode Mode { get; set; }
            public LimitsSection Limits { get; set; } = new();
            [ConfigKey("max-stack")] public int MaxStack { get; set; }
        }
        public enum Mode { TakeAll, LeaveRest }
        public sealed class LimitsSection { public int YourLimit { get; set; } }
    "#;
    let en = r#"{ "config": {
        "enabled": { "name": "Pick up" },
        "Enabled": { "description": "Case does not matter." },
        "mode": { "name": "Mode", "options": { "TakeAll": "All", "LeaveRst": "Leave the rest" } },
        "limits": { "name": "Limits", "yourLimt": { "name": "Your limit", "description": "How many." } },
        "max-stack": { "name": "Stack" },
        "server/enabled": { "name": "Pick up" },
        "server/name": "Server",
        "*.yourLimit": { "name": "Your limit" },
        "help": { "intro": "Free text of the mod's own." },
        "colour": { "tooltip": "Free text too." }
    } }"#;
    let found = run("source", &[("PickupConfig.cs", source)], en);
    assert!(found.iter().all(|x| x.0 == Severity::Hint), "{found:?}");
    let mut keys: Vec<&str> = found.iter().map(|x| x.1.split('"').nth(1).unwrap_or("")).collect();
    keys.sort();
    assert_eq!(keys, ["config.limits.yourLimt.description", "config.limits.yourLimt.name", "config.mode.options.LeaveRst"], "{found:?}");
    assert!(found.iter().any(|x| x.1.contains("\"yourLimt\"")) && found.iter().any(|x| x.1.contains("\"LeaveRst\"")), "the hint names the word: {found:?}");

    // a built mod: the member names of its assembly
    let dll = run("dll", &[("Pickup.dll", b"MZ\x90\0\0<Module>\0Enabled\0YourLimit\0Limits\0TakeAll\0\x09max-stack\0")],
        r#"{ "config": { "enabled": { "name": "On" }, "limits": { "yourLimit": { "name": "Limit" } }, "max-stack": { "name": "Stack" }, "ghost": { "name": "Boo" } } }"#);
    assert_eq!(dll.len(), 1, "{dll:?}");
    assert!(dll[0].1.contains("config.ghost.name"), "{dll:?}");

    // an assembly keeps a name that ends another one only as that end: "On" in "AlwaysOn", "Enabled" in "set_Enabled"
    let ends = run("dll-ends", &[("Pickup.dll", b"MZ\x90\0\0<Module>\0set_Enabled\0AlwaysOn\0Mode\0")],
        r#"{ "config": { "enabled": { "name": "On" }, "mode": { "options": { "On": "On", "AlwaysOn": "Always", "Onn": "Typo" } } } }"#);
    assert_eq!(ends.len(), 1, "{ends:?}");
    assert!(ends[0].1.contains("config.mode.options.Onn"), "{ends:?}");
    // in a source the whole word has to be there
    let whole = run("source-ends", &[("PickupConfig.cs", b"enum Mode { AlwaysOn }")], r#"{ "config": { "mode": { "options": { "On": "On" } } } }"#);
    assert_eq!(whole.len(), 1, "{whole:?}");

    // a section called "options", and names lint cannot read out of the code (letters outside ASCII)
    let names = run("names", &[("HudConfig.cs", "class Hud { Options Options; } class Options { float Scale; float Größe; }".as_bytes())],
        r#"{ "config": { "hud": { "options": { "scale": { "name": "Scale" }, "größe": { "name": "Size" }, "scael": { "name": "Typo" } } } } }"#);
    assert_eq!(names.len(), 1, "{names:?}");
    assert!(names[0].1.contains("called \"scael\""), "{names:?}");

    // no code here to compare with (a data-only folder, or code built elsewhere): nothing is said
    assert!(run("none", &[], r#"{ "config": { "ghost": { "name": "Boo" } } }"#).is_empty());
    // a project referencing Kiln's own projects is still read; one referencing another project may keep its settings there
    let ghost = r#"{ "config": { "enabled": { "name": "On" }, "ghost": { "name": "Boo" } } }"#;
    let kiln = br#"<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="../../managed/Kiln.Api/Kiln.Api.csproj" /></ItemGroup></Project>"#;
    assert_eq!(run("kiln-ref", &[("PickupConfig.cs", source), ("Pickup.csproj", kiln)], ghost).len(), 1);
    let shared = br#"<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="..\Shared\Shared.csproj" /></ItemGroup></Project>"#;
    assert!(run("other-ref", &[("PickupConfig.cs", source), ("Pickup.csproj", shared)], ghost).is_empty());
    let items = br#"<Project Sdk="Microsoft.NET.Sdk"><Import Project="..\Shared\Shared.projitems" Label="Shared" /></Project>"#;
    assert!(run("shared-items", &[("PickupConfig.cs", source), ("Pickup.csproj", items)], ghost).is_empty());
}

#[test]
fn locale_keys_allows_config_keys_without_english_entries() {
    let run = |name: &str, files: &[(&str, &str)]| {
        let dir = std::env::temp_dir().join(format!("kiln-lint-loc-cfg-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("locales")).unwrap();
        std::fs::write(dir.join("kiln.mod.json"), r#"{"id":"loc-cfg","name":"Loc Cfg","version":"1.0.0","apiVersion":"0.2","license":"MIT"}"#).unwrap();
        for (f, text) in files {
            std::fs::write(dir.join("locales").join(f), text).unwrap();
        }
        let r = lint_paths(std::slice::from_ref(&dir), &LintOptions { no_catalog: true, ..Default::default() });
        let out: Vec<(Severity, String)> = r.diagnostics.into_iter().filter(|d| d.code == codes::LOCALE_KEY).map(|d| (d.severity, d.message)).collect();
        std::fs::remove_dir_all(&dir).unwrap();
        out
    };

    // Extra config.* keys in a translation (absent from en.json): no stray-key hint.
    let extra = run("extra", &[
        ("en.json", r#"{"hi": "Hi"}"#),
        ("de.json", r#"{"hi": "Hallo", "config": {"enabled": {"name": "Aktiv"}, "server/radius": {"name": "Reichweite"}}}"#),
    ]);
    assert!(extra.is_empty(), "config.* keys absent from en.json should not hint: {extra:?}");

    // A mod whose locales/ only translates config.* keys needs no en.json.
    let only_config = run("only-config", &[
        ("de.json", r#"{"config": {"enabled": {"name": "Aktiv"}}}"#),
    ]);
    assert!(only_config.is_empty(), "config-only locales/ should not warn about missing en.json: {only_config:?}");

    // When en.json DOES list a config.* key, a translation missing it still gets a warning.
    let missing = run("missing", &[
        ("en.json", r#"{"config": {"enabled": {"name": "Auto pick up"}}}"#),
        ("de.json", r#"{}"#),
    ]);
    assert_eq!(missing.len(), 1, "{missing:?}");
    assert_eq!(missing[0].0, Severity::Warning);
    assert!(missing[0].1.contains("config.enabled.name"), "{missing:?}");

    // A star text (a setting in every section) stands for the sections' own keys, in both directions; a file part only for its file.
    for (name, en, de, gaps) in [
        ("star", r#"{"config": {"red.enabled": {"name": "Red on"}, "a.b.enabled": {"name": "On"}}}"#, r#"{"config": {"*.enabled": {"name": "An"}}}"#, 0),
        ("star-en", r#"{"config": {"*.enabled": {"name": "On"}}}"#, r#"{"config": {"red.enabled": {"name": "Rot an"}}}"#, 0),
        ("star-file", r#"{"config": {"server/red.enabled": {"name": "On"}, "client/red.enabled": {"name": "On"}}}"#, r#"{"config": {"server/*.enabled": {"name": "An"}}}"#, 1),
        ("star-top", r#"{"config": {"enabled": {"name": "On"}, "red.disenabled": {"name": "Off"}}}"#, r#"{"config": {"*.enabled": {"name": "An"}}}"#, 2),
        ("star-other", r#"{"config": {"red.enabled": {"description": "Turns it on."}}}"#, r#"{"config": {"*.enabled": {"name": "An"}}}"#, 1),
    ] {
        let found = run(name, &[("en.json", en), ("de.json", de)]);
        assert_eq!(found.len(), usize::from(gaps > 0), "{name}: {found:?}");
        assert!(gaps == 0 || found[0].1.contains(&format!("no text for {gaps} key(s)")), "{name}: {found:?}");
    }

    // Non-config extra keys still get the typo hint.
    let typo = run("typo", &[
        ("en.json", r#"{"hi": "Hi"}"#),
        ("de.json", r#"{"hi": "Hallo", "hii": "Typo"}"#),
    ]);
    assert_eq!(typo.len(), 1, "{typo:?}");
    assert_eq!(typo[0].0, Severity::Hint);
    assert!(typo[0].1.contains("\"hii\""), "{typo:?}");
}

#[test]
fn blocks_recipe_station_allows_npc_block_with_own_workshop() {
    let dir = std::env::temp_dir().join(format!("kiln-lint-npc-ws-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(dir.join("blocks")).unwrap();
    std::fs::write(
        dir.join("kiln.mod.json"),
        r#"{"id":"bakery","name":"Bakery","version":"1.0.0","apiVersion":"1.0","clients":"mod","license":"MIT"}"#,
    )
    .unwrap();
    std::fs::write(
        dir.join("blocks/bakery.json"),
        r#"{
            "format": 1,
            "npcs": {
                "baker": {
                    "name": "Bram",
                    "body": "fisher",
                    "roster": {
                        "ownWorkshop": true,
                        "profession": { "en": "Baker", "de": "Bäcker" },
                        "menu": { "workshop": "0x07ce61f0" },
                        "previewModel": "item:NPC_Townsfolk_Male_Villager_01_Blacksmith"
                    }
                }
            },
            "items": {
                "loaf": {
                    "name": "Loaf",
                    "recipe": {
                        "station": "baker",
                        "needs": { "Material_T1_Wood_Logs": 1 }
                    }
                }
            }
        }"#,
    )
    .unwrap();
    let r = lint_paths(std::slice::from_ref(&dir), &LintOptions { no_catalog: true, ..Default::default() });
    let _ = std::fs::remove_dir_all(&dir);
    let errs: Vec<_> = r
        .diagnostics
        .iter()
        .filter(|d| d.severity == Severity::Error)
        .map(|d| format!("{}: {} ({})", d.code, d.message, d.file))
        .collect();
    assert!(errs.is_empty(), "expected no lint errors for NPC ownWorkshop recipe station, got: {errs:?}");
}

/// A mod folder with this "clients" and these files, linted whole: (file, code, severity, message) of each finding at warning or above.
fn guide_findings(name: &str, clients: &str, files: &[(&str, &str)]) -> Vec<(String, String, Severity, String)> {
    let dir = std::env::temp_dir().join(format!("kiln-lint-guides-{name}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    for (f, text) in files {
        std::fs::create_dir_all(dir.join(f).parent().unwrap()).unwrap();
        std::fs::write(dir.join(f), text).unwrap();
    }
    std::fs::write(dir.join("kiln.mod.json"), format!(r#"{{"id":"guide-test","name":"Guide test","version":"1.0.0","apiVersion":"1.0","side":"both","clients":"{clients}","license":"MIT"}}"#)).unwrap();
    let catalog = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../schema/fixtures/lint/catalog/client.json");
    let r = lint_paths(std::slice::from_ref(&dir), &LintOptions { catalog: Some(catalog), ..Default::default() });
    let out = r
        .diagnostics
        .iter()
        .filter(|d| d.severity >= Severity::Warning)
        .map(|d| (Path::new(&d.file).file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default(), d.code.clone(), d.severity, d.message.clone()))
        .collect();
    std::fs::remove_dir_all(&dir).unwrap();
    out
}

const GUIDE: &str = r#"{"format":1,"guides":{"start":{"title":"Start here","pages":[{"id":"a","title":"A","text":"First."}]}}}"#;

/// Journal guides are client data like a quest in the journal: a player without the mod's files sees none of it.
#[test]
fn a_guide_needs_clients_mod() {
    for file in ["blocks/guides.json", "quests/guides.json"] {
        let f = guide_findings("clients", "kiln", &[(file, GUIDE)]);
        assert_eq!(f.iter().filter(|(_, c, s, m)| c == "KL210" && *s == Severity::Error && m.contains("a guide in the game's journal")).count(), 1, "{file}: {f:?}");
        let f = guide_findings("clients-mod", "mod", &[(file, GUIDE)]);
        assert!(f.is_empty(), "{file}: {f:?}");
    }
}

#[test]
fn a_guide_or_page_defined_twice_is_said_once() {
    let f = guide_findings("twice", "mod", &[("blocks/a.json", GUIDE), ("blocks/b.json", GUIDE)]);
    let twice: Vec<_> = f.iter().filter(|(_, c, s, _)| c == "KL305" && *s == Severity::Error).collect();
    assert!(twice.len() == 1 && twice[0].3.contains("guide \"start\" is defined twice in this mod (the game's journal"), "{f:?}");
    let f = guide_findings("mixed", "mod", &[("blocks/a.json", GUIDE), ("quests/b.json", GUIDE)]);
    assert_eq!(f.iter().filter(|(_, c, _, m)| c == "KL305" && m.contains("guide \"start\"")).count(), 1, "{f:?}");
    let f = guide_findings("page", "mod", &[("quests/a.json", r#"{"format":1,"guides":{"start":{"title":"S","pages":[{"id":"a","title":"A","text":"1"},{"id":"a","title":"B","text":"2"}]}}}"#)]);
    assert_eq!(f.iter().filter(|(_, c, _, m)| c == "KL305" && m.contains("guide start: page \"a\" twice")).count(), 1, "{f:?}");
}

/// A page's "itemIcon" is an item block, an id or a GUID: the journal is built before the game's item names are there.
#[test]
fn a_guide_pages_item_icon_is_checked() {
    let page = |icon: &str| {
        format!(r#"{{"format":1,"weapons":{{"gem":{{"name":"Gem"}}}},"containers":{{"chest":{{"name":"Chest"}}}},"statuses":{{"chill":{{"name":"Chill"}}}},"guides":{{"start":{{"title":"S","pages":[{{"id":"a","title":"A","text":"1","itemIcon":"{icon}"}}]}}}}}}"#)
    };
    let of = |icon: &str| guide_findings("icon", "mod", &[("blocks/a.json", &page(icon))]).into_iter().filter(|(.., m)| m.contains(&format!("\"{icon}\""))).collect::<Vec<_>>();
    for wrong in ["gemm", "Weapon_Fixture_Sword", "chill"] {
        let f = of(wrong);
        assert!(f.len() == 1 && f[0].1 == "KL314" && f[0].3.contains("itemIcon"), "{wrong}: {f:?}");
    }
    for right in ["gem", "chest", "other:gem", "0x11223344", "11111111-2222-4333-8444-555555555555"] {
        assert!(!of(right).iter().any(|(_, c, ..)| c == "KL314"), "{right}: {:?}", of(right));
    }
}
