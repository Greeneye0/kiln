//! (0.2.0-dev.32.37, Pawz) A server's pack for its players (crate::server::players_pack, [`share_server`]) and a Crucible
//! code put on a server ([`server_preview`], [`put_on_server`]), against the fake service.

use super::*;
use crate::server::instance::{InstanceKind, ServerInstance, ServerRunner};
use crate::server::players_pack::{self, ModPick};

/// A server folder under `root/<name>` with its settings file (game settings, a password that must never travel).
fn server(root: &Path, name: &str) -> ServerInstance {
    let dir = root.join(name);
    std::fs::create_dir_all(dir.join("logs")).unwrap();
    std::fs::write(dir.join(crate::server::game::EXE), []).unwrap();
    std::fs::write(dir.join(crate::server::game::CONFIG), r#"{
  "name": "Pawz test", "password": "", "saveDirectory": "./savegame", "logDirectory": "./logs", "ip": "0.0.0.0", "queryPort": 15637, "slotCount": 4,
  "gameSettingsPreset": "Custom",
  "gameSettings": { "playerHealthFactor": 2, "enemyDamageFactor": 0.5 },
  "userGroups": [ { "name": "Admin", "password": "hunter2-admin", "canKickBan": true } ],
  "bannedAccounts": []
}
"#).unwrap();
    ServerInstance {
        id: name.into(), name: format!("Pawz {name}"), kind: InstanceKind::Local, dir: Some(dir), port: 15637, query_port: 15637, wine: None,
        policy: "any".into(), source: "launcher".into(), remote: None, runner: ServerRunner::Windows, prefix: None, backup_dir: None, kilnctl: None,
        stop_timeout_s: 90,
    }
}

/// A Kiln mod of this side into the Library.
fn lib_mod(dirs: &DataDirs, src: &Path, id: &str, side: &str) -> LibraryRef {
    let d = src.join(format!("src/{id}"));
    std::fs::create_dir_all(&d).unwrap();
    std::fs::write(d.join("kiln.mod.json"), format!(r#"{{ "id": "{id}", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "{side}" }}"#)).unwrap();
    std::fs::write(d.join("M.dll"), format!("{id} {}", "x".repeat(1500))).unwrap();
    let r = crate::library::import(dirs, &[d], &mut NoProgress).unwrap();
    r.imported.into_iter().chain(r.existing).next().unwrap()
}

fn write(p: PathBuf, text: &str) {
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, text).unwrap();
}

/// The owner's PC: a server with alpha (both sides) and srvonly (server only) from the Library, a mod put there by hand,
/// hud (client only) picked for players, and settings files of each kind.
fn owner_server(t: &Tmp) -> (DataDirs, ServerInstance) {
    let dirs = DataDirs::at(t.0.join("owner"));
    let alpha = lib_mod(&dirs, &t.0, "alpha", "both");
    let srv = lib_mod(&dirs, &t.0, "srvonly", "server");
    lib_mod(&dirs, &t.0, "hud", "client");
    lib_mod(&dirs, &t.0, "beta", "both");
    let inst = server(&t.0, "pawz");
    crate::server::control::sync_add(&dirs, &inst, &[alpha, srv], &mut NoProgress).unwrap();
    let dir = inst.dir.clone().unwrap();
    write(dir.join("kiln/mods/handmade/kiln.mod.json"), r#"{ "id": "handmade", "version": "0.1.0", "apiVersion": "0.2", "side": "both" }"#);
    players_pack::set_client_mods(&dirs, &inst.id, vec![ModPick { kind: ModKind::Kiln, id: "hud".into() }]).unwrap();
    let cfg = dir.join("kiln/config");
    write(cfg.join("alpha.json"), "{ \"range\": 5 }\n");
    write(cfg.join("alpha-server.json"), "{ \"cap\": 3 }\n");
    write(cfg.join("hud-client.json"), "{ \"scale\": 1.5 }\n");
    write(cfg.join("locked-settings.json"), "{ \"lockAll\": true }\n");
    write(cfg.join("beta.json"), "{ \"a\": 1 }\n");
    write(cfg.join("alpha-bot.json"), "{ \"token\": \"abc\" }\n");
    (dirs, inst)
}

#[test]
fn a_servers_pack_carries_its_mods_the_players_mods_and_every_setting() {
    let t = tmp("server-pack");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (dirs, inst) = owner_server(&t);

    let plan = players_pack::plan(&dirs, &inst).unwrap();
    let ids: Vec<(&str, &str, &str)> = plan.mods.iter().map(|m| (m.id.as_str(), m.from.as_str(), m.needs.as_str())).collect();
    assert_eq!(ids, [("alpha", "server", "both"), ("srvonly", "server", "server"), ("hud", "players", "players")]);
    assert_eq!(plan.left_out.iter().map(|m| (m.id.as_str(), m.why.as_str())).collect::<Vec<_>>(), [("handmade", "by-hand")]);
    use pack::PartSide::{Both, Client, Server};
    let sides: Vec<(&str, pack::PartSide)> = plan.settings.iter().map(|s| (s.path.as_str(), s.side)).collect();
    // hud is picked for players only: its file goes to players only
    assert_eq!(sides, [("alpha-server.json", Server), ("alpha.json", Both), ("hud-client.json", Client), ("locked-settings.json", Server)]);
    let out: BTreeMap<&str, &str> = plan.settings_left_out.iter().map(|s| (s.path.as_str(), s.why.as_str())).collect();
    assert_eq!(out.get("beta.json"), Some(&"not-in-pack"));
    assert!(out.get("alpha-bot.json").is_some_and(|w| w.contains("private")), "{out:?}");
    assert!(plan.game_settings);

    // shared: a link-only pack whose index carries all of it, never the server's passwords
    let c = Crucible::new(&ep, &fake, "0.2.0-dev").with_session(Some(KEY.into()));
    let r1 = share_server(&dirs, &c, &inst, None, None, &mut NoProgress).unwrap();
    let ix: PackIndex = serde_json::from_value(fake.s.lock().unwrap().versions[&r1.version.id].2.clone()).unwrap();
    assert_eq!(ix.name, "Server pack", "never named after the server");
    assert!(!serde_json::to_string(&ix).unwrap().contains("Pawz"), "the server's name does not travel");
    let env = |id: &str| ix.mods.iter().find(|m| m.id == id).unwrap().env();
    assert_eq!((env("alpha").client, env("alpha").server), (pack::Need::Required, pack::Need::Required));
    assert_eq!((env("srvonly").client, env("srvonly").server), (pack::Need::Unsupported, pack::Need::Required));
    assert_eq!((env("hud").client, env("hud").server), (pack::Need::Required, pack::Need::Unsupported));
    assert_eq!(ix.overrides.len(), 4);
    let game = ix.server.as_ref().unwrap().settings.as_ref().unwrap();
    assert_eq!(game["gameSettings"]["playerHealthFactor"], 2);
    assert!(!serde_json::to_string(&ix).unwrap().contains("hunter2"), "no password travels");
    assert_eq!(shared_server(&dirs, &inst).unwrap().unwrap().changed, None);

    // a setting changes on the server: the pack says so, and the next share is version 2 under the same code
    write(inst.dir.clone().unwrap().join("kiln/config/alpha.json"), "{ \"range\": 9 }\n");
    let ch = shared_server(&dirs, &inst).unwrap().unwrap().changed.unwrap();
    assert!(ch.settings && ch.added.is_empty(), "{ch:?}");
    let r2 = share_server(&dirs, &c, &inst, None, None, &mut NoProgress).unwrap();
    assert_eq!((r2.pack.code.as_str(), r2.version.number), (r1.pack.code.as_str(), 2));
    assert_eq!(r2.version.changes.as_deref(), Some("settings changed"));
    assert!(shared(&dirs, "pawz").unwrap().is_none(), "a server's share is not a profile's");

    // a player: the code installs alpha and hud (not the server's own mod) with the server's settings as defaults
    let b = DataDirs::at(t.0.join("player"));
    let cb = Crucible::new(&ep, &fake, "0.2.0-dev");
    let (pv, _) = preview(&b, &cb, &r2.pack.code, None).unwrap();
    let ir = install(&b, &cb, None, &InstallRequest { target: pv.version.id.clone(), consent: true, ..Default::default() }, None, false, &mut NoProgress).unwrap();
    let got: Vec<&str> = ir.profile.mods.kiln.iter().map(|m| m.id.as_str()).filter(|id| !id.starts_with("pack.")).collect();
    assert_eq!(got, ["alpha", "hud"]);
    let cfg = b.profile(&ir.profile.id).join("config");
    assert!(std::fs::read_to_string(cfg.join("alpha.json")).unwrap().contains('9'));
    assert!(std::fs::read_to_string(cfg.join("hud-client.json")).unwrap().contains("1.5"));
    assert!(!cfg.join("alpha-server.json").exists() && !cfg.join("locked-settings.json").exists(), "server-only files stay off clients");
}

/// 0.2.0-dev.33.17: a side client mod on the server's own list (a dedicated server never runs it) travels for players only,
/// its settings with it, and the Mods page says players need nothing of it unless it states `clients` (what the server
/// advertises); one that states `"clients": "mod"` says so.
#[test]
fn a_client_mod_on_the_servers_list_travels_for_players_only() {
    let t = tmp("server-pack-client-mod");
    let dirs = DataDirs::at(t.0.join("owner"));
    let menu = lib_mod(&dirs, &t.0, "menu", "client");
    let inst = server(&t.0, "pawz");
    crate::server::control::sync_add(&dirs, &inst, &[menu], &mut NoProgress).unwrap();
    write(inst.dir.clone().unwrap().join("kiln/config/menu.json"), "{ \"steps\": 32 }\n");
    let listed = crate::server::control::mods(&inst).unwrap();
    let m = listed.iter().find(|m| m.id == "menu").expect("menu on the server's list");
    assert_eq!((m.side, m.clients), (Some(crate::manifest::Side::Client), Some(crate::manifest::Clients::None)));
    let plan = players_pack::plan(&dirs, &inst).unwrap();
    let ids: Vec<(&str, &str, &str)> = plan.mods.iter().map(|m| (m.id.as_str(), m.from.as_str(), m.needs.as_str())).collect();
    assert_eq!(ids, [("menu", "server", "players")]);
    let sides: Vec<(&str, pack::PartSide)> = plan.settings.iter().map(|s| (s.path.as_str(), s.side)).collect();
    assert_eq!(sides, [("menu.json", pack::PartSide::Client)]);
    // the same mod stating clients "mod": players need it, and it still travels for players only
    let d = inst.dir.clone().unwrap().join("kiln/mods").join(&m.folder);
    let text = std::fs::read_to_string(d.join("kiln.mod.json")).unwrap().replace(r#""side": "client""#, r#""side": "client", "clients": "mod""#);
    std::fs::write(d.join("kiln.mod.json"), text).unwrap();
    let m = crate::server::control::mods(&inst).unwrap().into_iter().find(|m| m.id == "menu").unwrap();
    assert_eq!(m.clients, Some(crate::manifest::Clients::Mod));
}

#[test]
fn a_crucible_code_goes_onto_another_server() {
    let t = tmp("code-server");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (dirs, inst) = owner_server(&t);
    let c = Crucible::new(&ep, &fake, "0.2.0-dev").with_session(Some(KEY.into()));
    let shared = share_server(&dirs, &c, &inst, None, None, &mut NoProgress).unwrap();
    let hud_sha = {
        let s = fake.s.lock().unwrap();
        let ix: PackIndex = serde_json::from_value(s.versions[&shared.version.id].2.clone()).unwrap();
        ix.mods.iter().find(|m| m.id == "hud").unwrap().file.as_ref().unwrap().sha256.clone()
    };

    // another PC's server takes the pack by its code: the server's part only
    let b = DataDirs::at(t.0.join("host"));
    let other = server(&t.0, "other");
    let cfg = other.dir.clone().unwrap().join(crate::server::game::CONFIG);
    std::fs::write(&cfg, std::fs::read_to_string(&cfg).unwrap().replace("\"playerHealthFactor\": 2", "\"playerHealthFactor\": 1")).unwrap();
    let cb = Crucible::new(&ep, &fake, "0.2.0-dev");
    let before = fake.sent().len();
    let pv = server_preview(&b, &cb, &other, &shared.pack.code, &mut NoProgress).unwrap();
    let adds: Vec<&str> = pv.plan.plan.add.iter().map(|a| a.entry.id.as_str()).filter(|id| !id.starts_with("pack.")).collect();
    assert_eq!(adds, ["alpha", "srvonly"]);
    assert!(pv.game_settings);
    assert_eq!(pv.settings, ["alpha-server.json", "alpha.json", "locked-settings.json"], "a players-only file is not for a server");
    assert!(!fake.sent()[before..].iter().any(|r| r.contains(&hud_sha)), "a client-only mod is not downloaded for a server");
    assert!(!other.dir.clone().unwrap().join("kiln/mods/alpha").exists(), "the preview changes nothing on the server");

    let r = put_on_server(&b, &cb, &other, &pv.preview.version.id, Default::default(), &mut NoProgress).unwrap();
    assert!(r.settings);
    let dir = other.dir.clone().unwrap();
    assert!(dir.join("kiln/mods/alpha").is_dir() && dir.join("kiln/mods/srvonly").is_dir() && !dir.join("kiln/mods/hud").exists());
    assert!(std::fs::read_to_string(dir.join("kiln/config/alpha-server.json")).unwrap().contains('3'));
    assert!(std::fs::read_to_string(dir.join("kiln/config/locked-settings.json")).unwrap().contains("lockAll"));
    let settings = std::fs::read_to_string(dir.join(crate::server::game::CONFIG)).unwrap();
    assert!(settings.contains("\"playerHealthFactor\": 2") && settings.contains("hunter2-admin"), "game settings merged, its own groups kept: {settings}");
}


/// (review) What looks private on a server stays home, whatever file it is in: keys that name addresses, ports, hosts,
/// bans, admins, owners, ids or passwords, and values shaped like an IP or e-mail address, a Steam id or a webhook. The
/// rest of each file travels; a file that is not JSON or INI with something private in it is left out whole; game
/// settings the game does not have are left out. A server-only mod's settings never reach players. The owner's pack name
/// is used, never the server's.
#[test]
fn a_servers_pack_never_carries_what_looks_private() {
    let t = tmp("server-pack-private");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (dirs, inst) = owner_server(&t);
    let dir = inst.dir.clone().unwrap();
    let cfg = dir.join("kiln/config");
    std::fs::remove_file(cfg.join("alpha-bot.json")).unwrap();
    write(cfg.join("alpha.json"), r#"{ "range": 5, "serverIp": "203.0.113.7", "rconPort": 25575, "listen": "198.51.100.4:15636",
  "bans": ["Mallory"], "admins": ["76561198000000001"], "maxAdmins": 3, "banOnKick": true, "contact": "owner@example.com",
  "motd": "Welcome to Pawz place", "discord": { "enabled": true, "webhook": "https://discord.com/api/webhooks/1/abc" },
  "bind": "0.0.0.0", "local": "127.0.0.1", "nested": { "speed": 2, "ownerName": "Pawz" }, "adminPin": 1234 }
"#);
    write(cfg.join("alpha-net.ini"), "[net]\nhost = pawz.example.org\nspeed = 3\n[game]\nmode = coop\n");
    write(cfg.join("srvonly.json"), r#"{ "level": 2 }"#);
    let gcfg = dir.join(crate::server::game::CONFIG);
    let text = std::fs::read_to_string(&gcfg).unwrap().replace("\"enemyDamageFactor\": 0.5", "\"enemyDamageFactor\": 0.5, \"serverIp\": \"203.0.113.7\", \"weatherFrequency\": \"Hurricane\", \"tombstoneMode\": \"Everything\"");
    std::fs::write(&gcfg, text).unwrap();
    players_pack::set_setup(&dirs, &inst.id, vec![ModPick { kind: ModKind::Kiln, id: "hud".into() }], Some("  Friday night  ".into())).unwrap();
    assert!(players_pack::set_setup(&dirs, &inst.id, vec![], Some("a\nb".into())).is_err(), "one line");

    let plan = players_pack::plan(&dirs, &inst).unwrap();
    assert_eq!(plan.name, "Friday night");
    let out: Vec<(String, Option<String>, String)> = plan.settings_left_out.iter().map(|s| (s.path.clone(), s.key.clone(), s.why.clone())).collect();
    let private = |p: &str, k: &str| out.iter().any(|(path, key, why)| path == p && key.as_deref() == Some(k) && why == "private");
    for k in ["serverIp", "rconPort", "listen", "bans", "admins", "contact", "motd", "discord.webhook", "nested.ownerName", "adminPin"] {
        assert!(private("alpha.json", k), "{k} left out: {out:?}");
    }
    assert!(private("alpha-net.ini", "net.host"), "{out:?}");
    assert!(private("enshrouded_server.json", "gameSettings.serverIp"), "{out:?}");
    assert!(out.iter().any(|(p, k, w)| p == "enshrouded_server.json" && k.as_deref() == Some("gameSettings.weatherFrequency") && w == "unknown"), "{out:?}");
    let side = |p: &str| plan.settings.iter().find(|s| s.path == p).map(|s| s.side);
    assert_eq!(side("srvonly.json"), Some(pack::PartSide::Server), "a server-only mod's settings are the server's");

    let c = Crucible::new(&ep, &fake, "0.2.0-dev").with_session(Some(KEY.into()));
    let r = share_server(&dirs, &c, &inst, None, None, &mut NoProgress).unwrap();
    let ix: PackIndex = serde_json::from_value(fake.s.lock().unwrap().versions[&r.version.id].2.clone()).unwrap();
    assert_eq!(ix.name, "Friday night");
    let game = &ix.server.as_ref().unwrap().settings.as_ref().unwrap()["gameSettings"];
    assert_eq!(game.as_object().unwrap().keys().cloned().collect::<Vec<_>>(), ["enemyDamageFactor", "playerHealthFactor", "tombstoneMode"]);

    // a player gets the clean keys and nothing private
    let b = DataDirs::at(t.0.join("player"));
    let cb = Crucible::new(&ep, &fake, "0.2.0-dev");
    let (pv, _) = preview(&b, &cb, &r.pack.code, None).unwrap();
    let ir = install(&b, &cb, None, &InstallRequest { target: pv.version.id.clone(), consent: true, ..Default::default() }, None, false, &mut NoProgress).unwrap();
    let pcfg = b.profile(&ir.profile.id).join("config");
    let alpha = std::fs::read_to_string(pcfg.join("alpha.json")).unwrap();
    let v: serde_json::Value = serde_json::from_str(&alpha).unwrap();
    assert_eq!((v["range"].as_i64(), v["maxAdmins"].as_i64(), v["banOnKick"].as_bool(), v["nested"]["speed"].as_i64()), (Some(5), Some(3), Some(true), Some(2)));
    assert_eq!(v["discord"]["enabled"].as_bool(), Some(true));
    let ini = std::fs::read_to_string(pcfg.join("alpha-net.ini")).unwrap();
    assert!(ini.contains("speed") && ini.contains("coop"), "{ini}");
    assert!(!pcfg.join("srvonly.json").exists());
    for k in ["rconPort", "adminPin", "serverIp", "listen", "bans", "admins", "contact", "motd"] {
        assert!(v.get(k).is_none(), "{k}: {alpha}");
    }
    let mut all = String::new();
    for f in walk_files(&pcfg) {
        all.push_str(&std::fs::read_to_string(&f).unwrap_or_default());
    }
    all.push_str(&serde_json::to_string(&ix).unwrap());
    for bad in ["203.0.113", "198.51.100", "Mallory", "76561198000000001", "owner@example.com", "webhooks", "Welcome to Pawz",
                "pawz.example.org", "\"Pawz\"", "hunter2", "Hurricane"] {
        assert!(!all.contains(bad), "{bad} reached the pack: {all}");
    }
}

fn walk_files(dir: &Path) -> Vec<PathBuf> {
    let mut out = Vec::new();
    for e in std::fs::read_dir(dir).into_iter().flatten().flatten() {
        if e.path().is_dir() { out.extend(walk_files(&e.path())); } else { out.push(e.path()); }
    }
    out
}

/// (review) A put-on whose game settings cannot be written leaves the server's settings files as they were (the pack's
/// overrides are put back), not half the pack's.
#[cfg(unix)]
#[test]
fn a_failed_put_on_puts_the_servers_settings_files_back() {
    use std::os::unix::fs::PermissionsExt;
    let t = tmp("code-server-rollback");
    let fake = Fake::new();
    let ep = endpoints(&fake.signer.key);
    let (dirs, inst) = owner_server(&t);
    let c = Crucible::new(&ep, &fake, "0.2.0-dev").with_session(Some(KEY.into()));
    let shared = share_server(&dirs, &c, &inst, None, None, &mut NoProgress).unwrap();
    let b = DataDirs::at(t.0.join("host"));
    let other = server(&t.0, "other");
    let dir = other.dir.clone().unwrap();
    write(dir.join("kiln/config/alpha.json"), "{ \"range\": 1 }\n");
    let cfg = dir.join(crate::server::game::CONFIG);
    std::fs::write(&cfg, std::fs::read_to_string(&cfg).unwrap().replace("\"playerHealthFactor\": 2", "\"playerHealthFactor\": 1")).unwrap();
    let cb = Crucible::new(&ep, &fake, "0.2.0-dev");
    let pv = server_preview(&b, &cb, &other, &shared.pack.code, &mut NoProgress).unwrap();
    // the server folder read-only: enshrouded_server.json cannot be replaced (kiln/ below it stays writable)
    std::fs::set_permissions(&dir, std::fs::Permissions::from_mode(0o555)).unwrap();
    let root = std::fs::write(dir.join("probe"), b"").is_ok();
    let r = put_on_server(&b, &cb, &other, &pv.preview.version.id, Default::default(), &mut NoProgress);
    std::fs::set_permissions(&dir, std::fs::Permissions::from_mode(0o755)).unwrap();
    if root {
        return;  // running as root: permissions do not stop the write, nothing to show
    }
    assert!(r.is_err(), "{r:?}");
    assert_eq!(std::fs::read_to_string(dir.join("kiln/config/alpha.json")).unwrap(), "{ \"range\": 1 }\n", "put back");
    assert!(!dir.join("kiln/config/alpha-server.json").exists() && !dir.join("kiln/config/locked-settings.json").exists(), "new ones gone");
    assert!(std::fs::read_to_string(&cfg).unwrap().contains("\"playerHealthFactor\": 1"));
}
