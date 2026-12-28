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
fn of_a_key_written_twice_the_later_one_counts_in_the_files_order() {
    let of = |json: &str| config_keys(json.as_bytes()).unwrap();
    let name = |json: &str| of(json).get("config.a.name").cloned();
    // the names' order in the alphabet says the other way round in each of these
    assert_eq!(name(r#"{ "config.a.name": "dotted", "config": { "a": { "name": "nested" } } }"#).as_deref(), Some("nested"));
    assert_eq!(name(r#"{ "config": { "a.name": "short", "a": { "name": "long" } } }"#).as_deref(), Some("long"));
    // two objects of one name: both count, as in Kiln
    let both = of(r#"{ "config": { "a": { "name": "A" } }, "config": { "b": { "name": "B" } } }"#);
    assert_eq!(both.into_iter().collect::<Vec<_>>(), [("config.a.name".to_string(), "A".to_string()), ("config.b.name".to_string(), "B".to_string())]);
    // a later blank one hides the earlier text
    assert_eq!(name(r#"{ "config.a.name": "dotted", "config": { "a": { "name": " " } } }"#), None);
    // a number is written as the file has it
    assert_eq!(name(r#"{ "config.a.name": 1.50 }"#).as_deref(), Some("1.50"));
}

#[test]
fn a_byte_that_is_not_utf_8_costs_its_letter_and_not_the_file() {
    let t = config_keys(b"{ \"config.a.name\": \"Gr\xF6\xDFe\", \"config.b.name\": \"Farbe\" }").expect("read, as Kiln reads it");
    assert_eq!(t.get("config.a.name").map(String::as_str), Some("Gr\u{fffd}\u{fffd}e"));
    assert_eq!(t.get("config.b.name").map(String::as_str), Some("Farbe"));
    let utf16: Vec<u8> = "\u{feff}{ \"config.a.name\": \"Größe\" }".encode_utf16().flat_map(u16::to_le_bytes).collect();
    assert_eq!(config_keys(&utf16).unwrap().get("config.a.name").map(String::as_str), Some("Größe"));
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
#[test]
fn a_file_made_to_grow_costs_only_its_own_texts() {
    let temp = TempDir::new(&std::env::temp_dir(), "kiln-config-texts-grow").unwrap();
    let loc = temp.path().join("locales");
    fs::create_dir_all(&loc).unwrap();
    // under 1 MiB, but its keys written out are 400 KB for each of 50,000 texts: 20 GB
    let bomb = format!(r#"{{ "config": {{ "{}": {{ {} }} }} }}"#, "a".repeat(400_000), vec![r#""b": 1"#; 50_000].join(","));
    assert!((bomb.len() as u64) < MAX_FILE_BYTES);
    fs::write(loc.join("de.json"), bomb).unwrap();
    fs::write(loc.join("fr.json"), "[".repeat(500_000)).unwrap();
    fs::write(loc.join("en.json"), r#"{ "config.enabled.name": "Pick up" }"#).unwrap();
    let t = of_mod(temp.path());
    assert_eq!(t.keys().collect::<Vec<_>>(), ["en"]);
    // each file is fine alone, together they are more than one mod gets
    let long = format!(r#"{{ "config.enabled.name": "{}" }}"#, "x".repeat(1_000_000));
    for c in 'a'..='z' {
        fs::write(loc.join(format!("x{c}.json")), &long).unwrap();
    }
    let t = of_mod(temp.path());
    assert_eq!(text(&t, "en", "config.enabled.name").as_deref(), Some("Pick up"));
    assert_eq!(t.len(), 17, "en and 16 of the 26");
}

#[cfg(unix)]
#[test]
fn a_link_in_the_mods_folder_is_not_followed_out_of_it() {
    use std::os::unix::fs::symlink;
    let temp = TempDir::new(&std::env::temp_dir(), "kiln-config-texts-links").unwrap();
    let (outside, a, b) = (temp.path().join("outside"), temp.path().join("a"), temp.path().join("b"));
    fs::create_dir_all(&outside).unwrap();
    fs::write(outside.join("de.json"), r#"{ "config.enabled.name": "not the mod's" }"#).unwrap();
    fs::create_dir_all(a.join("locales")).unwrap();
    symlink(outside.join("de.json"), a.join("locales/de.json")).unwrap();
    fs::write(a.join("locales/en.json"), r#"{ "config.enabled.name": "Pick up" }"#).unwrap();
    assert_eq!(of_mod(&a).keys().collect::<Vec<_>>(), ["en"], "a linked file");
    fs::create_dir_all(&b).unwrap();
    symlink(&outside, b.join("locales")).unwrap();
    assert_eq!(of_mod(&b), Texts::new(), "a linked locales folder");
    // the mod's folder itself may be a link: an author's own, into the project
    symlink(&a, temp.path().join("linked")).unwrap();
    assert_eq!(of_mod(&temp.path().join("linked")).keys().collect::<Vec<_>>(), ["en"]);
}

#[cfg(feature = "zip")]
#[test]
fn a_package_in_kiln_mods_is_found_by_the_id_inside_it_whatever_it_is_called() {
    use std::io::Write;
    let temp = TempDir::new(&std::env::temp_dir(), "kiln-config-texts-packages").unwrap();
    let package = |file: &str, id: &str| {
        let mut zip = zip::ZipWriter::new(fs::File::create(temp.path().join(file)).unwrap());
        zip.start_file("kiln.mod.json", zip::write::SimpleFileOptions::default()).unwrap();
        zip.write_all(format!(r#"{{"id":"{id}","name":"{id}","version":"1.0.0","apiVersion":"0.2","entry":"Pickup.dll","license":"MIT"}}"#).as_bytes()).unwrap();
        drop(zip.finish().unwrap());
    };
    package("a-other.kiln", "other");
    package("pickup-1.2.0.kiln", "pickup");
    package("sky.kiln", "weather");  // called after another mod's id
    fs::write(temp.path().join("notes.txt"), "no mod").unwrap();
    let find = |id: &str| in_mods_dir(temp.path(), id);
    assert_eq!(find("Pickup"), Some(temp.path().join("pickup-1.2.0.kiln")));
    assert_eq!(find("weather"), Some(temp.path().join("sky.kiln")));
    assert_eq!(find("sky"), None, "the id inside counts, not the file's name");
    package("pickup.kiln", "pickup");
    assert_eq!(find("pickup"), Some(temp.path().join("pickup.kiln")), "the one called after the id is opened first");
}
