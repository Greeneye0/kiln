use super::*;
use crate::library::TempDir;
use std::fs;

fn text(t: &Texts, lang: &str, key: &str) -> Option<String> {
    t.get(lang).and_then(|m| m.get(key)).cloned()
}

fn write_mod(dir: &Path, id: &str) {
    fs::create_dir_all(dir).unwrap();
    fs::write(dir.join("kiln.mod.json"), format!(r#"{{"id":"{id}","name":"{id}","version":"1.0.0","apiVersion":"0.2","entry":"Pickup.dll","license":"MIT"}}"#)).unwrap();
    fs::write(dir.join("Pickup.dll"), b"managed fixture").unwrap();
}

#[test]
fn the_config_texts_of_a_folder_are_read_as_kiln_reads_locale_files() {
    let temp = TempDir::new(&std::env::temp_dir(), "kiln-config-texts").unwrap();
    let loc = temp.path().join("locales");
    fs::create_dir_all(loc.join("deep")).unwrap();
    fs::write(loc.join("en.json"), r#"{
        // comments and trailing commas, as Kiln reads them
        "config": {
            "enabled": { "name": "Pick up", "description": "Line one\nline two" },
            "server/radius": { "name": "Reach" },
            "blank": { "name": "   " },
            "count": { "name": 3 },
        },
        "config.limits.name": "Limits",
        "shop": { "buy": "Buy" },
    }"#).unwrap();
    fs::write(loc.join("de.json"), "\u{feff}{ \"config\": { \"enabled\": { \"name\": \"Aufheben\" } } }").unwrap();
    fs::write(loc.join("pt_BR.json"), r#"{ "config.enabled.name": "Pegar" }"#).unwrap();
    fs::write(loc.join("notes.json"), r#"{ "config.enabled.name": "not a language" }"#).unwrap();
    fs::write(loc.join("deep/fr.json"), r#"{ "config.enabled.name": "too deep" }"#).unwrap();
    fs::write(loc.join("big.json"), "x").unwrap();  // not a language either
    fs::write(loc.join("it.json"), format!(r#"{{ "config.enabled.name": "Prendi", "pad": "{}" }}"#, "x".repeat(MAX_FILE_BYTES as usize))).unwrap();
    fs::write(loc.join("es.json"), "{ not json").unwrap();
    let t = of_mod(temp.path());
    assert_eq!(t.keys().collect::<Vec<_>>(), ["de", "en", "pt-br"], "{t:?}");
    assert_eq!(text(&t, "en", "config.enabled.name").as_deref(), Some("Pick up"));
    assert_eq!(text(&t, "en", "config.enabled.description").as_deref(), Some("Line one\nline two"), "kept as written: the launcher cleans it");
    assert_eq!(text(&t, "en", "config.server/radius.name").as_deref(), Some("Reach"));
    assert_eq!(text(&t, "en", "config.limits.name").as_deref(), Some("Limits"), "a dotted key");
    assert_eq!(text(&t, "en", "config.count.name").as_deref(), Some("3"), "a number is a text");
    assert_eq!(text(&t, "en", "config.blank.name"), None, "a blank text is missing");
    assert_eq!(text(&t, "en", "shop.buy"), None, "only config.* keys");
    assert_eq!(text(&t, "de", "config.enabled.name").as_deref(), Some("Aufheben"), "a byte order mark is fine");
    assert_eq!(text(&t, "pt-br", "config.enabled.name").as_deref(), Some("Pegar"));
}

#[cfg(feature = "zip")]
#[test]
fn the_config_texts_of_a_package_are_read_from_it() {
    use std::io::Write;
    let temp = TempDir::new(&std::env::temp_dir(), "kiln-config-texts-kiln").unwrap();
    let path = temp.path().join("pickup.kiln");
    let mut zip = zip::ZipWriter::new(fs::File::create(&path).unwrap());
    for (name, data) in [
        ("kiln.mod.json", r#"{"id":"pickup","name":"Pickup","version":"1.0.0","apiVersion":"0.2","entry":"Pickup.dll","license":"MIT"}"#),
        ("locales/de.json", r#"{ "config": { "enabled": { "name": "Aufheben" } }, "other": "x" }"#),
        ("locales/sub/fr.json", r#"{ "config.enabled.name": "too deep" }"#),
        ("content/de.json", r#"{ "config.enabled.name": "not locales" }"#),
    ] {
        zip.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
        zip.write_all(data.as_bytes()).unwrap();
    }
    drop(zip.finish().unwrap());
    let t = of_mod(&path);
    assert_eq!(t.keys().collect::<Vec<_>>(), ["de"], "{t:?}");
    assert_eq!(text(&t, "de", "config.enabled.name").as_deref(), Some("Aufheben"));
    assert_eq!(t["de"].len(), 1);
}

#[test]
fn a_mod_in_kiln_mods_is_found_by_its_id_a_folder_before_a_package() {
    let temp = TempDir::new(&std::env::temp_dir(), "kiln-config-texts-mods").unwrap();
    let mods = temp.path().join("kiln/mods");
    write_mod(&mods.join("Pickup-1.2"), "pickup");
    write_mod(&mods.join("other"), "other");
    fs::write(mods.join("pickup.kiln"), b"not opened: the folder wins").unwrap();
    assert_eq!(in_mods_dir(&mods, "Pickup"), Some(mods.join("Pickup-1.2")));
    assert_eq!(in_mods_dir(&mods, "missing"), None);
    assert_eq!(in_mods_dir(&temp.path().join("nowhere"), "pickup"), None);
}

#[test]
fn a_profiles_mod_is_its_listed_version_in_the_library_on_or_off() {
    use crate::task::NoProgress;
    let temp = TempDir::new(&std::env::temp_dir(), "kiln-config-texts-profile").unwrap();
    let dirs = DataDirs::at(temp.path().join("data"));
    let src = temp.path().join("pickup");
    write_mod(&src, "pickup");
    fs::create_dir_all(src.join("locales")).unwrap();
    fs::write(src.join("locales/de.json"), r#"{ "config.enabled.name": "Aufheben" }"#).unwrap();
    let imported = crate::library::import(&dirs, &[src], &mut NoProgress).unwrap();
    assert_eq!(imported.imported.len(), 1, "{imported:#?}");
    let entry = &imported.imported[0];
    let mut profile = crate::profile::create(&dirs, "Texts", None).unwrap();
    profile.mods.kiln.push(crate::profile::ProfileMod { id: entry.id.clone(), version: entry.version.clone(), hash: entry.hash.clone(), enabled: false });
    let profile = crate::profile::save(&dirs, &profile).unwrap();
    let root = in_profile(&dirs, &profile.id, "PICKUP").expect("the listed version, though it is switched off");
    assert_eq!(text(&of_mod(&root), "de", "config.enabled.name").as_deref(), Some("Aufheben"));
    assert_eq!(in_profile(&dirs, &profile.id, "other"), None);
    assert_eq!(in_profile(&dirs, "no-such-profile", "pickup"), None);
}

#[test]
fn the_texts_of_a_config_are_its_mods_with_the_files_name_within_the_mod() {
    let temp = TempDir::new(&std::env::temp_dir(), "kiln-config-texts-read").unwrap();
    let cfg = temp.path().join("config");
    fs::create_dir_all(cfg.join(".schema")).unwrap();
    let snapshot = |id: &str, mod_id: &str, source: &str| {
        format!(r#"{{"format":1,"source":"{source}","file":"{id}.json","id":"{id}","mod":"{mod_id}","entries":[],"sections":[]}}"#)
    };
    fs::write(cfg.join(".schema/pickup-server.json"), snapshot("pickup-server", "pickup", "kiln")).unwrap();
    fs::write(cfg.join(".schema/rules.json"), snapshot("rules", "kiln", "kiln")).unwrap();
    fs::create_dir_all(cfg.join(".schema/emf")).unwrap();
    fs::write(cfg.join(".schema/emf/pickup.json"), snapshot("pickup", "pickup", "emf")).unwrap();
    let modd = temp.path().join("mods/pickup");
    write_mod(&modd, "pickup");
    fs::create_dir_all(modd.join("locales")).unwrap();
    fs::write(modd.join("locales/en.json"), r#"{ "config.server/enabled.name": "Pick up" }"#).unwrap();
    let mut asked = vec![];
    let found = read(&cfg, "pickup-server.json", |id| { asked.push(id.to_string()); Some(modd.clone()) });
    assert_eq!(asked, ["pickup"]);
    assert_eq!((found.mod_id.as_deref(), found.file.as_str()), (Some("pickup"), "server"));
    assert_eq!(text(&found.languages, "en", "config.server/enabled.name").as_deref(), Some("Pick up"));
    // the mod is not here: no texts, and no error
    assert_eq!(read(&cfg, "pickup-server.json", |_| None), ConfigTexts { mod_id: None, file: "server".into(), languages: Texts::new() });
    // Kiln's own config, EMF's, one without a snapshot and a path out of the folder: nothing is looked for
    for file in ["rules.json", "emf/pickup.ini", "sky.json", "../pickup-server.json"] {
        assert_eq!(read(&cfg, file, |_| panic!("{file}: no mod to find")), ConfigTexts::default(), "{file}");
    }
}

#[test]
fn a_configs_name_within_its_mod_is_its_id_without_the_mods() {
    assert_eq!(file_part("pickup-server", "pickup"), "server");
    assert_eq!(file_part("Pickup-Menus-Client", "pickup"), "Menus-Client");
    assert_eq!(file_part("pickup", "Pickup"), "");
    assert_eq!(file_part("weather", "pickup"), "weather");
}
