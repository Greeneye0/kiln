use super::*;
use serde_json::json;
use std::fs;

fn names() -> Names {
    // (read, not embedded: it is an input of the launcher's build, not of this crate's)
    let file = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../launcher/src-tauri/usage/names.json");
    Names::parse(&std::fs::read_to_string(file).unwrap()).expect("the shipped names.json")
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

    fn since(&self, from: SystemTime, wider: bool) -> Option<Counts> {
        let root = self.dir.path().to_path_buf();
        let to_host = move |game: &str| game.strip_prefix("Z:\\").map(|rel| root.join(rel.replace('\\', "/")));
        let fresh = written_between(from, SystemTime::now());
        let session = Session { game_dir: self.dir.path(), to_host: &to_host, fresh: &fresh };
        if wider { summary(&names(), &session, true) } else { summarize(&names(), &session) }
    }

    /// Everything this module can tell, as with [`WIDER`] on.
    fn wider(&self) -> Option<Counts> {
        self.since(SystemTime::now() - Duration::from_secs(60), true)
    }

    /// What the launcher gets.
    fn shipped(&self) -> Option<Counts> {
        self.since(SystemTime::now() - Duration::from_secs(60), false)
    }

    /// A `.kiln` package at `rel` holding `files`.
    #[cfg(feature = "zip")]
    fn package(&self, rel: &str, files: &[(&str, &[u8])]) {
        use std::io::Write;
        let mut zip = zip::ZipWriter::new(std::io::Cursor::new(Vec::new()));
        for (name, bytes) in files {
            zip.start_file(*name, zip::write::SimpleFileOptions::default()).unwrap();
            zip.write_all(bytes).unwrap();
        }
        self.write(rel, &zip.finish().unwrap().into_inner());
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
    let got = game.wider().expect("mods were loaded");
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
    let got = game.wider().expect("mods were loaded");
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
    let got = game.wider().expect("a mod was loaded");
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
    let text = |counts: Option<Counts>| String::from_utf8(message("1.0.0+beta.2", &counts.expect("a mod was loaded")).unwrap()).unwrap();
    let shipped = text(game.shipped());
    assert_eq!(shipped, text(game.wider()));
    for secret in secrets {
        assert!(!shipped.to_lowercase().contains(&secret.to_lowercase()), "{secret} is in {shipped}");
    }
    // what is there: Kiln's own names, and how many there were besides
    assert_eq!(
        serde_json::from_str::<Value>(&shipped).unwrap(),
        json!({"v": 1, "kiln": "1.0.0+beta.2",
            "used": {"api": {"Kiln.Api": 1, "Kiln.Hooks": 1, "Kiln.Sigs": 1}, "events": {"Kiln.PlayerJoinedEvent": 1}, "registries": {"items": 1}},
            "other": {"api": 1, "events": 1, "gameFunctions": 2, "hooks": 3, "registries": 1}})
    );
}

#[test]
fn no_mod_loaded_is_no_message() {
    let game = Game::new();
    assert_eq!(game.wider(), None, "no state at all");
    game.mods(&[("kiln-admin", "loaded"), ("hello", "loaded"), ("off", "skipped"), ("broke", "failed")]);
    game.dll("kiln-admin", "Kiln.Admin.dll", &[("Kiln.Api", "Kiln.PlayerJoinedEvent")], &[]);
    game.state("registry.json", json!({"fields": [{"registry": "items", "writers": [{"kind": "code", "mod": "kiln"}]}]}));
    game.state("hooks.json", json!({"targets": [{"symbol": "items/AttrFind", "links": [{"owner": "service:items"}, {"owner": "kiln"}]}]}));
    assert_eq!(game.wider(), None, "Kiln's own parts only");
    // a mod that was loaded and names nothing of Kiln's is still a game with a mod
    game.mods(&[("quiet", "loaded")]);
    assert_eq!(game.wider(), Some(Counts::default()));
}

#[test]
fn state_files_of_an_earlier_game_are_not_read() {
    let game = Game::new();
    game.mods(&[("one", "loaded")]);
    game.dll("one", "Mod.dll", &[("Kiln.Api", "Kiln.PlayerJoinedEvent")], &[]);
    assert!(game.wider().is_some());
    assert_eq!(game.since(SystemTime::now() + Duration::from_secs(30), true), None);
}

#[test]
fn broken_and_foreign_dlls_are_passed_over() {
    let game = Game::new();
    game.mods(&[("one", "loaded")]);
    game.write("mods/one/broken.dll", b"MZ not a dll");
    game.write("mods/one/native.dll", &crate::pe::build_test_dll(&["x"], b""));
    // a copy of a Kiln assembly in the mod's folder refers to Kiln's own parts
    game.dll("one", "Kiln.Vfx.dll", &[("Kiln.Audio", "Kiln.GameSoundEvent")], &[]);
    assert_eq!(game.wider(), Some(Counts::default()));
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
    let got = game.wider().expect("a mod was loaded");
    assert_eq!(got.used["api"], counts(&[("Kiln.Api", 1)]));
    assert_eq!(got.used["events"], counts(&[("Kiln.PlayerJoinedEvent", 1)]));
}

#[test]
fn a_message_over_the_limit_is_not_made() {
    let mut counts = Counts::default();
    counts.used.insert("events", (0..3000).map(|i| (format!("Kiln.Name{i:032}Event"), 1)).collect());
    assert_eq!(message("1.0.0", &counts), None);
    assert!(message("1.0.0", &Counts::default()).is_some_and(|b| b == br#"{"v":1,"kiln":"1.0.0","used":{}}"#));
}

#[test]
fn an_unknown_names_file_is_refused() {
    assert!(Names::parse(r#"{"v":2,"hooks":[],"gameFunctions":[],"registries":[],"events":[],"api":[]}"#).is_err());
    assert!(Names::parse("{}").is_err());
}

/// A game with a mod that has something of every kind: hooks, game functions, registries, events, areas, and names of its
/// own.
fn a_game_with_everything() -> Game {
    let game = Game::new();
    game.mods(&[("one", "loaded")]);
    game.dll(
        "one",
        "Mod.dll",
        &[
            ("Kiln.Api", "Kiln.PlayerJoinedEvent"),
            ("Kiln.Api", "Kiln.OwnEvent"),
            ("Kiln.Hooks", "Kiln.GameFunctions/Items"),
            ("Kiln.Sigs", "Kiln.Sigs.Items.AttrFind"),
            ("Kiln.Sigs", "Kiln.Sigs.Items.Own"),
        ],
        &[("Kiln.GameFunctions/Items", "EquipItem", true), ("Kiln.GameFunctions/Items", "Own", true)],
    );
    let writer = json!({"kind": "code", "mod": "one"});
    game.state("registry.json", json!({"fields": [{"registry": "items", "writers": [writer]}, {"registry": "one:own", "writers": [writer]}]}));
    game
}

/// The list players are told of (`settings.usage.sendMore` and `docs/kiln/launcher/app.md`): Kiln's own hooks, game
/// functions, registries, events and API areas, how many other names of each kind there were (a number, never the name),
/// and the Kiln version. See [`WIDER`].
#[test]
fn the_shipped_message_holds_what_players_were_told_and_nothing_else() {
    let bytes = message("1.0.0", &a_game_with_everything().shipped().unwrap()).unwrap();
    assert_eq!(
        serde_json::from_slice::<Value>(&bytes).unwrap(),
        json!({"v": 1, "kiln": "1.0.0",
            "used": {
                "hooks": {"items/AttrFind": 1}, "gameFunctions": {"items.equipItem": 1}, "registries": {"items": 1},
                "events": {"Kiln.PlayerJoinedEvent": 1}, "api": {"Kiln.Api": 1, "Kiln.Hooks": 1, "Kiln.Sigs": 1}},
            "other": {"hooks": 1, "gameFunctions": 1, "registries": 1, "events": 1}})
    );
}

#[test]
fn the_wider_message_adds_events_areas_and_how_many_other_names() {
    let game = a_game_with_everything();
    let root = game.dir.path().to_path_buf();
    let to_host = move |p: &str| p.strip_prefix("Z:\\").map(|rel| root.join(rel.replace('\\', "/")));
    let fresh = written_between(SystemTime::now() - Duration::from_secs(60), SystemTime::now());
    let session = Session { game_dir: game.dir.path(), to_host: &to_host, fresh: &fresh };
    let narrow = message("1.0.0", &summary(&names(), &session, false).unwrap()).unwrap();
    assert_eq!(
        String::from_utf8(narrow).unwrap(),
        r#"{"v":1,"kiln":"1.0.0","used":{"gameFunctions":{"items.equipItem":1},"hooks":{"items/AttrFind":1},"registries":{"items":1}}}"#
    );
    let wider = message("1.0.0", &game.wider().unwrap()).unwrap();
    assert_eq!(wider, message("1.0.0", &game.shipped().unwrap()).unwrap());
    assert_eq!(
        serde_json::from_slice::<Value>(&wider).unwrap(),
        json!({"v": 1, "kiln": "1.0.0",
            "used": {
                "hooks": {"items/AttrFind": 1}, "gameFunctions": {"items.equipItem": 1}, "registries": {"items": 1},
                "events": {"Kiln.PlayerJoinedEvent": 1}, "api": {"Kiln.Api": 1, "Kiln.Hooks": 1, "Kiln.Sigs": 1}},
            "other": {"hooks": 1, "gameFunctions": 1, "registries": 1, "events": 1}})
    );
}

/// Names made to look like Kiln's: what leaves is the list's own name, or nothing.
#[test]
fn a_name_that_only_looks_like_kilns_never_leaves() {
    let game = Game::new();
    game.mods(&[("one", "loaded"), ("Kiln.Zz", "loaded")]);
    let types: &[(&str, &str)] = &[
        // Kiln's name plus something, other letters' case, characters no name has
        ("Kiln.Sigs", "Kiln.Sigs.Items.AttrFindZz"),
        ("Kiln.Sigs", "Kiln.Sigs.Items.AttrFind.Zz"),
        ("Kiln.Sigs", "Kiln.Sigs.Items.AttrFind\"zz\u{7}\u{202e}"),
        ("Kiln.Sigs", "Kiln.Sigs.Items/Zz.AttrFind"),
        ("Kiln.Sigs", "Kiln.Sigs.I_T_E_M_S.attr-find`2"),
        ("Kiln.Sigs", "Kiln.Sigs.Items.Zz/AttrFind"),
        ("Kiln.Hooks", "Kiln.GameFunctions/Items"),
        ("Kiln.Hooks", "Kiln.GameFunctions/Zz"),
        ("Kiln.Hooks", "Kiln.GameFunctions/Items/Zz"),
        ("Kiln.HooksZz", "Kiln.GameFunctions/Items"),
        // assemblies of the mod's own under Kiln's names
        ("Kiln.Something", "Kiln.Sigs.Items.AttrFind"),
        ("kiln.sigs", "Kiln.Sigs.Items.AttrFind"),
    ];
    let members: &[(&str, &str, bool)] =
        &[("Kiln.GameFunctions/Items", "EquipItemZz", true), ("Kiln.GameFunctions/Zz", "EquipItem", true), ("Kiln.GameFunctions/Items/Zz", "EquipItem", true)];
    game.dll("one", "Mod.dll", types, members);
    game.dll("one", "Kiln.Something.dll", &[], &[]);
    let who = |who: &str| json!({"kind": "code", "who": who});
    game.state(
        "registry.json",
        json!({
            "fields": [{"registry": "items ", "writers": [who("one")]}, {"registry": "Items", "writers": [who("one")]}, {"registry": "kiln:zz", "writers": [who("one")]}],
            "actions": [{"action": "inventoryState.zz", "writers": [{"who": "one", "calls": 1}]}, {"action": "zz.give", "writers": [{"who": "one", "calls": 1}]}],
            "raw": [{"who": "one", "covered": "worldState[zz].zz"}],
        }),
    );
    game.state(
        "hooks.json",
        json!({"targets": [
            {"symbol": "items/AttrFind#zz", "links": [{"owner": "native:one"}]},
            {"symbol": "ITEMS/ATTRFIND", "links": [{"owner": "native:one"}]},
            {"symbol": "zz", "gameFunction": "items.equipItem+zz", "links": [{"owner": "native:one"}]},
            {"symbol": "zz2", "gameFunction": "items.equipItemZz", "links": [{"owner": "native:one"}]},
        ]}),
    );
    let counts = game.shipped().unwrap();
    assert_eq!(counts.used["hooks"], counts_of(&["items/AttrFind"]), "the odd spelling of a listed name is the listed name");
    assert_eq!(counts.used["gameFunctions"], counts_of(&["items.equipItem"]));
    assert_eq!(counts.used["registries"], counts_of(&["inventoryState", "worldState"]));
    for counts in [counts, game.wider().unwrap()] {
        let listed: BTreeSet<String> = names().lists.into_iter().flatten().collect();
        assert!(counts.used.values().flatten().all(|(name, n)| listed.contains(name) && (1..=3).contains(n)), "{counts:?}");
        assert!(!String::from_utf8(message("1.0.0", &counts).unwrap()).unwrap().to_lowercase().contains("zz"));
    }
}

fn counts_of(names: &[&str]) -> BTreeMap<String, u8> {
    names.iter().map(|n| (n.to_string(), 1)).collect()
}

/// Most mods come as one `.kiln` file: mods.json's `folder` is that file.
#[cfg(feature = "zip")]
#[test]
fn the_dlls_in_a_kiln_package_are_read() {
    let game = Game::new();
    let place = |id: &str| json!({"id": id, "state": "loaded", "folder": format!("Z:\\mods\\{id}.kiln")});
    game.state("mods.json", json!({"mods": [place("one"), place("two"), place("broken"), place("gone")]}));
    let dll = build_test_assembly("Mod", &[("Kiln.Sigs", "Kiln.Sigs.Items.AttrFind")], &[]);
    let native = crate::pe::build_test_dll(&["x"], b"");
    game.package("mods/one.kiln", &[("kiln.mod.json", b"{}"), ("Mod.dll", &dll), ("native.dll", &native), ("a.dll", b"MZ"), ("big.png", &[7; 100_000])]);
    game.package("mods/two.kiln", &[("lib/net/Mod.DLL", &dll), ("a/b/c/d/Deep.dll", &build_test_assembly("Deep", &[("Kiln.Sigs", "Kiln.Sigs.Core.GetComponent")], &[]))]);
    game.write("mods/broken.kiln", b"PK\x03\x04 not a zip");
    assert_eq!(game.shipped().unwrap().used["hooks"], counts(&[("items/AttrFind", 2)]));
}

#[test]
fn only_a_net_dll_is_read_past_its_headers_and_only_up_to_the_limit() {
    struct Endless<'a>(&'a [u8], u64);
    impl Read for Endless<'_> {
        fn read(&mut self, out: &mut [u8]) -> std::io::Result<usize> {
            let n = self.0.read(out)?;
            let n = if n == 0 { out.len() } else { n };
            self.1 += n as u64;
            Ok(n)
        }
    }
    let native = crate::pe::build_test_dll(&["x"], b"");
    let mut r = Endless(&native, 0);
    assert_eq!(managed_dll(&mut r, DLL_MAX), None);
    assert!(r.1 <= HEAD, "a native DLL was read to {}", r.1);
    let dll = build_test_assembly("Mod", &[("Kiln.Api", "Kiln.PlayerJoinedEvent")], &[]);
    let mut r = Endless(&dll, 0);
    assert_eq!(managed_dll(&mut r, 100_000), None, "larger than it may be");
    assert!(r.1 <= 100_001 + 65_536, "read to {}", r.1);
    assert_eq!(managed_dll(&dll[..], dll.len() as u64).as_deref(), Some(&dll[..]));
    assert_eq!(managed_dll(&dll[..], 0), None, "the session's room is used up");
}

#[test]
fn a_summary_that_takes_too_long_is_none() {
    let game = Game::new();
    game.mods(&[("one", "loaded")]);
    game.dll("one", "Mod.dll", &[("Kiln.Sigs", "Kiln.Sigs.Items.AttrFind")], &[]);
    let place = game.dir.path().join("mods/one");
    assert!(mod_references(&place, &mut DLL_TOTAL.clone(), Instant::now()).is_none());
    assert_eq!(mod_references(&place, &mut DLL_TOTAL.clone(), Instant::now() + TIME).unwrap().len(), 1);
}
