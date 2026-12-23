use super::*;
use serde_json::json;
use std::fs;

const NAMES: &str = include_str!("../../../../launcher/src-tauri/usage/names.json");

fn names() -> Names {
    Names::parse(NAMES).expect("the shipped names.json")
}

struct Game {
    dir: crate::library::TempDir,
}

impl Game {
    fn new() -> Game {
        let dir = crate::library::TempDir::new(&std::env::temp_dir(), "kiln-usage-test").unwrap();
        fs::create_dir_all(dir.path().join("kiln/state")).unwrap();
        Game { dir }
    }

    fn write(&self, rel: &str, bytes: &[u8]) {
        let path = self.dir.path().join(rel);
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(path, bytes).unwrap();
    }

    fn state(&self, name: &str, doc: Value) {
        self.write(&format!("kiln/state/{name}"), doc.to_string().as_bytes());
    }

    /// mods.json of `(id, state)`, each mod's folder under mods/<id>.
    fn mods(&self, mods: &[(&str, &str)]) {
        let mods: Vec<Value> = mods.iter().map(|(id, state)| json!({"id": id, "state": state, "folder": format!("Z:\\mods\\{id}")})).collect();
        self.state("mods.json", json!({"format": 1, "mods": mods}));
    }

    fn dll(&self, mod_id: &str, file: &str, types: &[(&str, &str)], members: &[(&str, &str, bool)]) {
        let stem = file.trim_end_matches(".dll");
        self.write(&format!("mods/{mod_id}/{file}"), &build_test_assembly(stem, types, members));
    }

    fn summarize_since(&self, from: SystemTime) -> Option<Counts> {
        let root = self.dir.path().to_path_buf();
        let to_host = move |game: &str| game.strip_prefix("Z:\\").map(|rel| root.join(rel.replace('\\', "/")));
        let fresh = written_between(from, SystemTime::now());
        summarize(&names(), &Session { game_dir: self.dir.path(), to_host: &to_host, fresh: &fresh })
    }

    fn summarize(&self) -> Option<Counts> {
        self.summarize_since(SystemTime::now() - Duration::from_secs(60))
    }
}

fn counts(pairs: &[(&str, u8)]) -> BTreeMap<String, u8> {
    pairs.iter().map(|&(n, c)| (n.to_string(), c)).collect()
}

#[test]
fn each_name_with_the_number_of_loaded_mods_that_have_it_in_their_code() {
    let game = Game::new();
    game.mods(&[("one", "loaded"), ("two", "disabled"), ("three", "unloaded"), ("four", "loaded"), ("off", "skipped"), ("broke", "failed")]);
    let joined = ("Kiln.Api", "Kiln.PlayerJoinedEvent");
    for id in ["one", "two", "three", "four", "off", "broke"] {
        game.dll(id, "Mod.dll", &[joined, ("System.Runtime", "System.Object")], &[]);
    }
    // two DLLs of one mod count once
    game.dll("one", "lib/Extra.dll", &[joined, ("Kiln.Vfx", "Kiln.Vfx"), ("Kiln.Abilities", "Kiln.ImpactStartedEvent")], &[]);
    game.dll(
        "two",
        "Hooks.dll",
        &[("Kiln.Hooks", "Kiln.GameFunctions/Items"), ("Kiln.Sigs", "Kiln.Sigs.Items.AttrFind"), ("Kiln.Sigs", "Kiln.Sigs.Core.GetComponent")],
        &[("Kiln.GameFunctions/Items", "EquipItem", true)],
    );
    let got = game.summarize().expect("mods were loaded");
    assert_eq!(got.used["events"], counts(&[("Kiln.ImpactStartedEvent", 1), ("Kiln.PlayerJoinedEvent", 3)]), "three or more is 3");
    assert_eq!(got.used["api"], counts(&[("Kiln.Abilities", 1), ("Kiln.Api", 3), ("Kiln.Hooks", 1), ("Kiln.Sigs", 1), ("Kiln.Vfx", 1)]));
    assert_eq!(got.used["gameFunctions"], counts(&[("items.equipItem", 1)]));
    assert_eq!(got.used["hooks"], counts(&[("GetComponent", 1), ("items/AttrFind", 1)]));
    assert!(!got.used.contains_key("registries"));
    assert_eq!(got.other, BTreeMap::new());
}

#[test]
fn registries_a_mod_added_or_changed_something_in_and_native_mods_hooks() {
    let game = Game::new();
    game.mods(&[("blades", "loaded"), ("kiln-admin", "loaded")]);
    let writer = |kind: &str, who: &str| json!({"kind": kind, "mod": who});
    game.state(
        "registry.json",
        json!({
            "format": 1,
            "fields": [
                {"registry": "items", "writers": [writer("registry", "blades"), writer("registry", "bigstacks"), writer("drift", "x"), writer("check", "y")]},
                {"registry": "balance", "writers": [{"kind": "archiveWriter", "who": "shroudforge:stacks"}, writer("code", "kiln-admin")]},
                {"registry": "loot", "writers": [writer("check", "blades")]},
            ],
            "added": [{"registry": "items", "id": "blades:edge", "mod": "blades"}, {"registry": "blades:sheaths", "id": "blades:a", "mod": "blades"}],
            "removed": [{"registry": "recipes", "id": "game:x", "mod": "tidy"}],
            "gameTexts": [{"registry": "buffs", "id": "game:y", "mods": ["blades", "tidy"]}],
            "declared": [{"registry": "kiln:clearance", "declaredBy": "kiln"}, {"registry": "blades:sheaths", "declaredBy": "blades"}],
            "instance": [{"registry": "creatureState", "writers": [{"who": "pin"}, {"who": "kiln.combat"}]}],
            "actions": [{"action": "inventoryState.give", "writers": [{"who": "pin", "calls": 2}, {"who": "idle", "calls": 0}]}],
            "raw": [{"ref": "addr:0x1", "who": "tick", "covered": "worldState.timeScale"}, {"ref": "addr:0x2", "who": "tick"}],
            "refused": [{"registry": "spawns", "mod": "blades"}],
        }),
    );
    game.state(
        "hooks.json",
        json!({"format": 1, "targets": [
            {"rva": "0x10", "symbol": "items/AttrFind", "gameFunction": "items.attrFind#tap", "links": [{"owner": "native:fast"}, {"owner": "kiln"}]},
            {"rva": "0x20", "symbol": "items/GetItemVolume", "links": [{"owner": "service:items"}, {"owner": "plugin:kiln-set"}]},
            {"rva": "0x30", "symbol": null, "links": [{"owner": "emf:bags"}]},
            {"rva": "0x40", "symbol": "fast/Own", "links": [{"owner": "native:fast"}]},
        ]}),
    );
    let got = game.summarize().expect("mods were loaded");
    assert_eq!(
        got.used["registries"],
        counts(&[("balance", 1), ("buffs", 2), ("creatureState", 1), ("inventoryState", 1), ("items", 2), ("recipes", 1), ("worldState", 1)])
    );
    assert_eq!(got.used["hooks"], counts(&[("items/AttrFind", 1)]));
    assert_eq!(got.used["gameFunctions"], counts(&[("items.attrFind", 1)]));
    // blades:sheaths is a registry the mod made up; the unnamed place and fast/Own are no names of Kiln's
    assert_eq!(got.other, BTreeMap::from([("hooks", 2), ("registries", 1)]));
}

#[test]
fn one_mod_under_the_names_the_report_gives_it_counts_once() {
    let game = Game::new();
    game.mods(&[("blades", "loaded")]);
    let who = |who: &str| json!({"who": who, "kind": "code"});
    game.state(
        "registry.json",
        json!({
            "format": 1,
            "fields": [{"registry": "items", "writers": [{"kind": "registry", "mod": "blades"}, who("blades/edges"), who("blades: content/a.json")]}],
            "instance": [
                {"registry": "creatureState", "writers": [who("mod:blades"), who("blades/aura"), who("native:blades")]},
                // Kiln's services, an admin's own command and an owner that is gone are no mods
                {"registry": "playerState", "writers": [who("service:kiln-items"), who("mod:kiln-admin"), who("console"), who("(revoked)")]},
            ],
        }),
    );
    let got = game.summarize().expect("a mod was loaded");
    assert_eq!(got.used["registries"], counts(&[("creatureState", 1), ("items", 1)]));
}

/// Everything about a player's mods that must never leave: the message is searched for each word of it.
#[test]
fn no_word_of_the_players_mods_is_in_the_bytes() {
    let secrets = [
        "zzsecretmod", "ZzSecretName", "ZzAuthor", "9.8.7-zz", "ZzAssembly", "zzfolder", "zzuser", "zzworld", "zzserver", "zzcharacter",
        "zzentry", "zzregistry", "zzchannel", "ZzOwnEvent", "ZzOwnType", "zzhook", "zzerror", "zzfield", "Zz", "zz", "0x1f2e3d",
    ];
    let game = Game::new();
    game.state(
        "mods.json",
        json!({"format": 1, "profile": {"id": "zzprofile"}, "mods": [
            {"id": "zzsecretmod", "name": "ZzSecretName", "version": "9.8.7-zz", "author": "ZzAuthor", "state": "loaded",
             "folder": "Z:\\mods\\zzfolder", "reason": "zzerror in Z:\\home\\zzuser\\zzworld"},
            {"id": "zzother", "name": "ZzOther", "state": "failed", "reason": "zzerror"},
        ]}),
    );
    game.dll(
        "zzfolder",
        "ZzAssembly.dll",
        &[
            ("Kiln.Api", "Kiln.PlayerJoinedEvent"),
            ("Kiln.Api", "Kiln.ZzOwnEvent"),
            ("Kiln.ZzOwnType", "Kiln.ZzOwnType"),
            ("ZzLibrary", "ZzLibrary.ZzOwnEvent"),
            ("Kiln.Hooks", "Kiln.GameFunctions/ZzOwnType"),
            ("Kiln.Sigs", "Kiln.Sigs.ZzArea.ZzOwnType"),
        ],
        &[("Kiln.GameFunctions/ZzOwnType", "zzfield", true), ("Kiln.PlayerJoinedEvent", "zzchannel", false)],
    );
    game.state(
        "registry.json",
        json!({"format": 1,
            "fields": [{"registry": "items", "id": "zzsecretmod:zzentry", "field": "zzfield", "writers": [{"kind": "registry", "mod": "zzsecretmod", "source": "content/zzfolder.json", "value": "zzcharacter"}]}],
            "added": [{"registry": "zzsecretmod:zzregistry", "id": "zzsecretmod:zzentry", "mod": "zzsecretmod", "displayName": "ZzSecretName"}],
            "declared": [{"registry": "zzsecretmod:zzregistry", "declaredBy": "zzsecretmod", "source": "zzfolder"}],
            "server": "zzserver", "world": "zzworld",
        }),
    );
    game.state(
        "hooks.json",
        json!({"format": 1, "targets": [
            {"rva": "0x1f2e3d", "symbol": null, "label": "zzhook", "links": [{"owner": "native:zzsecretmod", "label": "zzhook"}]},
            {"rva": "0x2", "symbol": "zzsecretmod/zzhook", "gameFunction": "zzsecretmod.zzhook", "links": [{"owner": "emf:zzsecretmod"}]},
        ]}),
    );
    let counts = game.summarize().expect("a mod was loaded");
    let bytes = message("1.0.0+beta.2", &counts).unwrap();
    let text = String::from_utf8(bytes).unwrap();
    for secret in secrets {
        assert!(!text.to_lowercase().contains(&secret.to_lowercase()), "{secret} is in {text}");
    }
    // what is there: Kiln's own names, and how many there were besides
    assert_eq!(
        serde_json::from_str::<Value>(&text).unwrap(),
        json!({"v": 1, "kiln": "1.0.0+beta.2",
            "used": {"api": {"Kiln.Api": 1, "Kiln.Hooks": 1, "Kiln.Sigs": 1}, "events": {"Kiln.PlayerJoinedEvent": 1}, "registries": {"items": 1}},
            "other": {"api": 1, "events": 1, "gameFunctions": 2, "hooks": 3, "registries": 1}})
    );
}

#[test]
fn no_mod_loaded_is_no_message() {
    let game = Game::new();
    assert_eq!(game.summarize(), None, "no state at all");
    game.mods(&[("kiln-admin", "loaded"), ("hello", "loaded"), ("off", "skipped"), ("broke", "failed")]);
    game.dll("kiln-admin", "Kiln.Admin.dll", &[("Kiln.Api", "Kiln.PlayerJoinedEvent")], &[]);
    game.state("registry.json", json!({"fields": [{"registry": "items", "writers": [{"kind": "code", "mod": "kiln"}]}]}));
    game.state("hooks.json", json!({"targets": [{"symbol": "items/AttrFind", "links": [{"owner": "service:items"}, {"owner": "kiln"}]}]}));
    assert_eq!(game.summarize(), None, "Kiln's own parts only");
    // a mod that was loaded and names nothing of Kiln's is still a game with a mod
    game.mods(&[("quiet", "loaded")]);
    assert_eq!(game.summarize(), Some(Counts::default()));
}

#[test]
fn state_files_of_an_earlier_game_are_not_read() {
    let game = Game::new();
    game.mods(&[("one", "loaded")]);
    game.dll("one", "Mod.dll", &[("Kiln.Api", "Kiln.PlayerJoinedEvent")], &[]);
    assert!(game.summarize().is_some());
    assert_eq!(game.summarize_since(SystemTime::now() + Duration::from_secs(30)), None);
}

#[test]
fn broken_and_foreign_dlls_are_passed_over() {
    let game = Game::new();
    game.mods(&[("one", "loaded")]);
    game.write("mods/one/broken.dll", b"MZ not a dll");
    game.write("mods/one/native.dll", &crate::pe::build_test_dll(&["x"], b""));
    // a copy of a Kiln assembly in the mod's folder refers to Kiln's own parts
    game.dll("one", "Kiln.Vfx.dll", &[("Kiln.Audio", "Kiln.GameSoundEvent")], &[]);
    assert_eq!(game.summarize(), Some(Counts::default()));
}

/// A build's output folder holds copies of the Kiln assemblies it was built against: the mod's use of them counts.
#[test]
fn a_copy_of_kilns_assembly_beside_the_mod_changes_nothing() {
    let game = Game::new();
    game.mods(&[("one", "loaded")]);
    game.dll("one", "Mod.dll", &[("Kiln.Api", "Kiln.PlayerJoinedEvent")], &[]);
    game.dll("one", "Kiln.Api.dll", &[("Kiln.Audio", "Kiln.GameSoundEvent")], &[]);
    // and Kiln's assemblies that are no API area (the host, the build's tools): what they refer to is not the mod's
    game.dll("one", "Kiln.Host.dll", &[("Kiln.Api", "Kiln.ModsLoadedEvent"), ("Kiln.Vfx", "Kiln.Vfx")], &[]);
    game.dll("one", "Kiln.Analyzers.dll", &[("Kiln.Api", "Kiln.ServerStartedEvent")], &[]);
    let got = game.summarize().expect("a mod was loaded");
    assert_eq!(got.used["api"], counts(&[("Kiln.Api", 1)]));
    assert_eq!(got.used["events"], counts(&[("Kiln.PlayerJoinedEvent", 1)]));
}

#[test]
fn a_message_over_the_limit_is_not_made() {
    let mut counts = Counts::default();
    counts.used.insert("events", (0..3000).map(|i| (format!("Kiln.Name{i:032}Event"), 1)).collect());
    assert_eq!(message("1.0.0", &counts), None);
    assert!(message("1.0.0", &Counts::default()).is_some_and(|b| b == br#"{"v":1,"kiln":"1.0.0","used":{},"other":{}}"#));
}

#[test]
fn an_unknown_names_file_is_refused() {
    assert!(Names::parse(r#"{"v":2,"hooks":[],"gameFunctions":[],"registries":[],"events":[],"api":[]}"#).is_err());
    assert!(Names::parse("{}").is_err());
}
